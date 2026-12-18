using ProtoBuf;
using Sandbox.ModAPI;
using System;
using System.Collections.Generic;
using ToolCore.Comp;
using ToolCore.Definitions;
using ToolCore.Utils;
using VRage.Game.ModAPI;
using VRageMath;
using static ToolCore.Comp.ToolComp;

namespace ToolCore.Session
{
    internal class Networking
    {
        internal const ushort ServerPacketId = 65351;
        internal const ushort ClientPacketId = 65352;

        /// <summary>
        /// Every packet the server sends a client starts with that client's token.
        /// </summary>
        private const int TokenSize = 8;

        /// <summary>
        /// Server: the packets one client may send per second; the rest are dropped.
        /// </summary>
        private const int MaxPacketsPerSecond = 300;

        /// <summary>
        /// Server: after a log line about a client, further lines about it wait this long.
        /// </summary>
        private const int LogQuietTicks = 3600;

        internal readonly ToolSession Session;

        /// <summary>
        /// Client: this client's token. A packet that a client broadcasts is relayed by the server, and the other
        /// clients receive it as if the server sent it. Only the server knows this token, so a packet without it
        /// did not come from the server.
        /// </summary>
        private long _token;

        /// <summary>
        /// Server: each client's token, from its config request.
        /// </summary>
        private readonly Dictionary<ulong, long> _clientTokens = new Dictionary<ulong, long>();
        /// <summary>When each client last asked for the config: one request a second is answered.</summary>
        private readonly Dictionary<ulong, int> _configRequestTicks = new Dictionary<ulong, int>();
        private const int ConfigRequestTicks = 60;
        private readonly List<ulong> _broadcastList = new List<ulong>();
        private readonly Dictionary<ulong, int> _packetCounts = new Dictionary<ulong, int>();
        /// <summary>Server: tools whose state a client gets again, because a change it sent was dropped.</summary>
        private readonly Dictionary<ulong, HashSet<long>> _resync = new Dictionary<ulong, HashSet<long>>();
        private int _resyncCount;
        private const int MaxResync = 4096;
        private const int MaxResyncPerClient = 512;
        private readonly HashSet<ulong> _loggedSenders = new HashSet<ulong>();
        private int _countStartTick;
        private int _logStartTick;
        private byte[] _settingsData;
        private bool _loggedForeignPacket;

        internal Networking(ToolSession session)
        {
            Session = session;
        }

        private static long NewToken()
        {
            long token = 0;
            while (token == 0)
            {
                var bytes = Guid.NewGuid().ToByteArray();
                token = BitConverter.ToInt64(bytes, 0) ^ BitConverter.ToInt64(bytes, 8);
            }
            return token;
        }

        public void SendPacketToServer(Packet packet)
        {
            var rawData = MyAPIGateway.Utilities.SerializeToBinary(packet);
            MyModAPIHelper.MyMultiplayer.Static.SendMessageToServer(ServerPacketId, rawData, true);
        }

        /// <summary>The client's game is connected and has sent its token (the server can send it packets)</summary>
        internal bool HasClient(ulong client) => _clientTokens.ContainsKey(client);

        /// <summary>
        /// Server: sends to one client. Nothing is sent before the client has sent its token; it gets its state then.
        /// </summary>
        public void SendPacketToClient(Packet packet, ulong client)
        {
            long token;
            if (!_clientTokens.TryGetValue(client, out token))
                return;

            SendDataToClient(MyAPIGateway.Utilities.SerializeToBinary(packet), client, token);
        }

        public void SendPacketToClients(Packet packet, HashSet<ulong> clients, ulong source)
        {
            if (clients.Count == 0)
                return;

            byte[] rawData = null;
            foreach (var client in clients)
            {
                if (client == source)
                    continue;

                long token;
                if (!_clientTokens.TryGetValue(client, out token))
                    continue;

                if (rawData == null)
                    rawData = MyAPIGateway.Utilities.SerializeToBinary(packet);

                SendDataToClient(rawData, client, token);
            }
        }

        private void SendDataToClient(byte[] rawData, ulong client, long token)
        {
            var data = new byte[rawData.Length + TokenSize];
            for (int i = 0; i < TokenSize; i++)
                data[i] = (byte)(token >> (8 * i));
            Buffer.BlockCopy(rawData, 0, data, TokenSize, rawData.Length);

            MyModAPIHelper.MyMultiplayer.Static.SendMessageTo(ClientPacketId, data, client, true);
        }

        /// <summary>
        /// Sends a change made on this machine: clients send it to the server, the server sends it to the clients that have the tool.
        /// </summary>
        internal void SendUpdate(ToolComp comp, UpdatePacket packet)
        {
            if (!Session.IsMultiPlayer)
                return;

            if (Session.IsServer)
                SendPacketToClients(packet, comp.ReplicatedClients, 0);
            else
                SendPacketToServer(packet);
        }

        internal void RequestServerConfig()
        {
            if (_token == 0)
                _token = NewToken();

            SendPacketToServer(new ConfigRequestPacket { EntityId = 0L, PacketType = (byte)PacketType.ConfigRequest, Token = _token });
        }

        internal void RemoveClient(ulong steamId)
        {
            if (steamId == 0)
                return;

            _clientTokens.Remove(steamId);
            _configRequestTicks.Remove(steamId);
            _packetCounts.Remove(steamId);
            HashSet<long> pending;
            if (_resync.TryGetValue(steamId, out pending))
            {
                _resyncCount -= pending.Count;
                _resync.Remove(steamId);
            }
            for (int i = 0; i < Session.ToolList.Count; i++)
                Session.ToolList[i].ReplicatedClients.Remove(steamId);
        }

        /// <summary>
        /// The game's fourth argument is true when the game's sender is the server. That includes packets another
        /// client broadcast, which the server relays: clients check their token too.
        /// </summary>
        internal void ProcessPacket(ushort id, byte[] rawData, ulong sender, bool fromServer)
        {
            if (Session.IsServer)
                ProcessClientPacket(rawData, sender);
            else
                ProcessServerPacket(id, rawData, fromServer);
        }

        /// <summary>
        /// Client: a packet the server sent. It must carry this client's token.
        /// </summary>
        private void ProcessServerPacket(ushort id, byte[] rawData, bool fromServer)
        {
            try
            {
                if (_token == 0 || id != ClientPacketId || !fromServer || rawData == null || rawData.Length <= TokenSize)
                    return;

                long token = 0;
                for (int i = 0; i < TokenSize; i++)
                    token |= (long)rawData[i] << (8 * i);

                if (token != _token)
                {
                    if (!_loggedForeignPacket)
                    {
                        _loggedForeignPacket = true;
                        Session.Logs.WriteLine("Dropped a ToolCore packet that the server did not send (another client's broadcast); later ones are not logged");
                    }
                    return;
                }

                var payload = new byte[rawData.Length - TokenSize];
                Buffer.BlockCopy(rawData, TokenSize, payload, 0, payload.Length);
                var packet = MyAPIGateway.Utilities.SerializeFromBinary<Packet>(payload);
                if (packet == null)
                    return;

                switch ((PacketType)packet.PacketType)
                {
                    case PacketType.Settings:
                        var sPacket = packet as SettingsPacket;
                        if (sPacket?.Settings != null)
                            Session.LoadSettings(sPacket.Settings);
                        return;
                    case PacketType.Admin:
                        Session.Admin?.OnPacket(packet as AdminPacket);
                        return;
                    case PacketType.Skin:
                        Session.Skins.OnAsk(packet as SkinPacket);
                        return;
                    case PacketType.State:
                    case PacketType.Update:
                        break;
                    default:
                        return;
                }

                ToolComp comp;
                if (!Session.ToolMap.TryGetValue(packet.EntityId, out comp) || comp.Closed)
                    return; // The tool is not streamed to this machine (yet), or it has been removed

                var statePacket = packet as StatePacket;
                if (statePacket?.Repo != null)
                {
                    comp.ApplyServerState(statePacket.Repo);
                    comp.StateReceived = true;
                    return;
                }

                var uPacket = packet as UpdatePacket;
                if (uPacket != null)
                    UpdateComp(uPacket, comp, true);
            }
            catch (Exception ex)
            {
                Session.Logs.LogException(ex);
            }
        }

        /// <summary>
        /// Server: a packet from a client. The game gives the true sender.
        /// </summary>
        private void ProcessClientPacket(byte[] rawData, ulong sender)
        {
            try
            {
                var packet = MyAPIGateway.Utilities.SerializeFromBinary<Packet>(rawData);
                if (packet == null)
                {
                    if (TakePacketBudget(sender))
                        LogFromSender(sender, "Invalid packet");
                    return;
                }

                var type = (PacketType)packet.PacketType;
                // Subscribing to a tool is not counted: joining near hundreds of tools sends one each, all at once.
                // It sends state only on a new subscription, and unsubscribing is counted, so it cannot be repeated freely.
                // The config request has its own limit.
                var counted = type != PacketType.ConfigRequest && !(type == PacketType.Replicate && (packet as ReplicationPacket)?.Add == true);
                if (counted && !TakePacketBudget(sender))
                {
                    // The client already shows its change: it gets the server's state once the second is over
                    if (type == PacketType.Update)
                        QueueResync(sender, packet.EntityId);
                    return;
                }
                if (type == PacketType.ConfigRequest)
                {
                    var cPacket = packet as ConfigRequestPacket;
                    if (cPacket == null || cPacket.Token == 0)
                        return;

                    int lastTick;
                    if (_configRequestTicks.TryGetValue(sender, out lastTick) && Session.Tick >= lastTick && Session.Tick - lastTick < ConfigRequestTicks)
                        return;
                    _configRequestTicks[sender] = Session.Tick;

                    long oldToken;
                    var firstToken = !_clientTokens.TryGetValue(sender, out oldToken);
                    _clientTokens[sender] = cPacket.Token;
                    SendServerConfig(sender);

                    // Tools that streamed in before the token arrived get their state now. A client picks its token once per
                    // session, so only its first one does this; a new token later is not a reason to resend every tool.
                    if (firstToken)
                    {
                        for (int i = 0; i < Session.ToolList.Count; i++)
                        {
                            var tool = Session.ToolList[i];
                            if (!tool.Closed && tool.ReplicatedClients.Contains(sender))
                                SendState(tool, sender);
                        }
                    }
                    return;
                }

                if (type == PacketType.Admin)
                {
                    Session.HandleAdmin(packet as AdminPacket, sender);
                    return;
                }

                if (type == PacketType.SkinAck)
                {
                    Session.Skins.OnAck(packet as SkinPacket, sender);
                    return;
                }

                ToolComp comp;
                if (!Session.ToolMap.TryGetValue(packet.EntityId, out comp) || comp.Closed)
                {
                    // The tool has been removed. A subscription to it is not an accepted one: it is counted
                    if (type == PacketType.Replicate && (packet as ReplicationPacket)?.Add == true)
                        TakePacketBudget(sender);
                    return;
                }

                switch (type)
                {
                    case PacketType.Replicate:
                        var rPacket = packet as ReplicationPacket;
                        if (rPacket == null)
                            return;

                        if (rPacket.Add)
                        {
                            // As the game's own streaming of blocks: only a client near enough to have the tool gets its state
                            if (!comp.ReplicatedClients.Contains(sender) && (OverBudget(sender) || !InSyncRange(comp, sender)))
                            {
                                // A refused request is counted: only accepted ones are free (a repeat of one does nothing)
                                if (TakePacketBudget(sender))
                                    LogFromSender(sender, $"Refused state of {packet.EntityId}: out of sync range");
                                break;
                            }
                            // The client's copy comes from the block's saved data, which can be older than the
                            // tool's state now: send the current state, once per subscription
                            // A repeat (the server kept the client listed: its remove was dropped) is answered too, counted
                            if (comp.ReplicatedClients.Add(sender) || TakePacketBudget(sender))
                                SendState(comp, sender);
                        }
                        else
                            comp.ReplicatedClients.Remove(sender);
                        break;
                    case PacketType.Update:
                        var uPacket = packet as UpdatePacket;
                        if (uPacket == null)
                            return;

                        long identityId;
                        if (!HasAccess(comp, sender, out identityId))
                        {
                            LogFromSender(sender, $"Rejected update {(FieldType)uPacket.Field} for {packet.EntityId}: no access");
                            SendState(comp, sender); // the sender already shows its change
                            return;
                        }

                        var result = UpdateComp(uPacket, comp, false);
                        if (result == UpdateResult.Changed)
                        {
                            // Everyone with the tool gets the change; when two players change the same value
                            // at once, everyone ends with the value the server applied last
                            SendPacketToClients(uPacket, comp.ReplicatedClients, 0);
                            if (!comp.ReplicatedClients.Contains(sender))
                                SendPacketToClient(uPacket, sender);
                        }
                        else if (result == UpdateResult.Invalid)
                        {
                            // Not a value this tool takes: the sender gets the tool's real state back
                            SendState(comp, sender);
                        }
                        else if (result == UpdateResult.Unchanged && uPacket.Field == (byte)FieldType.Activated)
                        {
                            // A refused switch-on (no power, not functional): only the sender shows the wrong value
                            var requested = uPacket as BoolUpdatePacket;
                            if (requested != null && requested.Value != comp.SyncActivated)
                                SendPacketToClient(new BoolUpdatePacket(comp.ToolEntity.EntityId, FieldType.Activated, comp.SyncActivated), sender);
                        }
                        break;
                    default:
                        LogFromSender(sender, $"Invalid packet type {packet.PacketType}");
                        break;
                }
            }
            catch (Exception ex)
            {
                // Counted, so a client cannot send packets that fail without limit
                if (TakePacketBudget(sender))
                    LogFromSender(sender, $"Packet failed: {ex}");
            }
        }

        private void SendState(ToolComp comp, ulong client)
        {
            var repo = new ToolRepo();
            repo.Sync(comp);
            // A saved On or Track targets that waits for the tool's first setup is what the client should show
            repo.Activated = comp.SyncActivated;
            repo.TrackTargets = comp.SyncTrackTargets;
            SendPacketToClient(new StatePacket { EntityId = comp.ToolEntity.EntityId, PacketType = (byte)PacketType.State, Repo = repo }, client);
        }

        /// <summary>Server: true when the client has used its packets this second (nothing is counted)</summary>
        private bool OverBudget(ulong sender)
        {
            if (Session.Tick - _countStartTick >= 60 || Session.Tick < _countStartTick)
                return false;
            int count;
            return _packetCounts.TryGetValue(sender, out count) && count >= MaxPacketsPerSecond;
        }

        /// <summary>
        /// Server: counts a client's packets; false when it has sent too many this second.
        /// </summary>
        private bool TakePacketBudget(ulong sender)
        {
            if (Session.Tick - _countStartTick >= 60 || Session.Tick < _countStartTick)
            {
                _packetCounts.Clear();
                _countStartTick = Session.Tick;
            }

            int count;
            _packetCounts.TryGetValue(sender, out count);
            _packetCounts[sender] = ++count;
            if (count <= MaxPacketsPerSecond)
                return true;

            if (count == MaxPacketsPerSecond + 1)
                LogFromSender(sender, $"Dropping packets: more than {MaxPacketsPerSecond} in a second");
            return false;
        }

        private void QueueResync(ulong sender, long entityId)
        {
            if (_resyncCount >= MaxResync || !Session.ToolMap.ContainsKey(entityId))
                return;
            HashSet<long> ids;
            if (!_resync.TryGetValue(sender, out ids))
            {
                ids = new HashSet<long>();
                _resync[sender] = ids;
            }
            // One client over its limit cannot take every slot from the others
            if (ids.Count < MaxResyncPerClient && ids.Add(entityId))
                _resyncCount++;
        }

        /// <summary>
        /// Server, once a second: the state of each tool whose change was dropped, to the client that sent it.
        /// </summary>
        internal void SendResyncs()
        {
            if (_resyncCount == 0)
                return;
            foreach (var pair in _resync)
            {
                foreach (var id in pair.Value)
                {
                    ToolComp comp;
                    if (Session.ToolMap.TryGetValue(id, out comp) && !comp.Closed)
                        SendState(comp, pair.Key);
                }
            }
            _resync.Clear();
            _resyncCount = 0;
        }

        /// <summary>
        /// Server: logs a line about a client, at most once a minute per client, so no client can fill the log.
        /// The client is named by its identity id.
        /// </summary>
        private void LogFromSender(ulong sender, string text)
        {
            if (Session.Tick - _logStartTick >= LogQuietTicks || Session.Tick < _logStartTick)
            {
                _loggedSenders.Clear();
                _logStartTick = Session.Tick;
            }

            if (!_loggedSenders.Add(sender))
                return;

            var identityId = MyAPIGateway.Multiplayer.Players.TryGetIdentityId(sender);
            Session.Logs.WriteLine($"Client identity {identityId}: {text} (further lines about this client wait up to a minute)");
        }

        /// <summary>Beyond the sync distance, for the margin the game's streaming keeps entities a little longer.</summary>
        private const double SyncMargin = 500;

        /// <summary>
        /// True when the tool is within the world's sync distance (per axis, as the game's box) of where the game streams for the client (MyClientState): the
        /// top of what it controls (a grid's origin, not its cockpit), or the world's origin when it controls nothing. Players
        /// who may use creative tools are streamed around their spectator position, which the server cannot see: not refused.
        /// </summary>
        private bool InSyncRange(ToolComp comp, ulong sender)
        {
            if (MyAPIGateway.Session.CreativeMode || MyAPIGateway.Session.GetUserPromoteLevel(sender) >= MyPromoteLevel.SpaceMaster)
                return true;
            var identityId = MyAPIGateway.Multiplayer.Players.TryGetIdentityId(sender);
            if (identityId == 0)
                return false;
            IMyPlayer player;
            if (!Session.PlayerMap.TryGetValue(identityId, out player) || player == null)
            {
                // A player who joined a moment ago may not be listed yet
                _players.Clear();
                MyAPIGateway.Players.GetPlayers(_players, p => p.IdentityId == identityId);
                player = _players.Count > 0 ? _players[0] : null;
                _players.Clear();
                if (player == null)
                    return false;
                // (not added to PlayerMap: PlayerConnected sets the player up when it is added there)
            }
            var reach = MyAPIGateway.Session.SessionSettings.SyncDistance + SyncMargin;
            var centre = Vector3D.Zero;
            var watcher = player.Controller?.ControlledEntity?.Entity;
            if (watcher != null && !watcher.MarkedForClose)
            {
                var top = watcher.GetTopMostParent();
                centre = top.WorldMatrix.Translation;
                reach += top.WorldVolume.Radius;
            }
            // The game streams what lies in a box of the sync distance around that point (MyReplicationServer, GetReplicablesInBox)
            var grid = comp.IsBlock ? comp.BlockTool.CubeGrid : null;
            if (InBox(comp.ToolEntity.PositionComp.WorldAABB.Center, centre, reach + (grid?.WorldVolume.Radius ?? 0)))
                return true;
            if (grid != null)
            {
                // A grid docked or joined to one in the box is streamed with it (MyCubeGridReplicable.GetCriticalDependencies)
                _groupGrids.Clear();
                MyAPIGateway.GridGroups.GetGroup(grid, VRage.Game.ModAPI.GridLinkTypeEnum.Physical, _groupGrids);
                var near = false;
                for (int i = 0; i < _groupGrids.Count && !near; i++)
                {
                    var other = _groupGrids[i];
                    near = other != grid && InBox(other.WorldVolume.Center, centre, reach + other.WorldVolume.Radius);
                }
                _groupGrids.Clear();
                if (near)
                    return true;
            }
            // Grids a player reaches by antenna (remote terminal, cameras) are streamed farther: a tool the player may use (their
            // faction's, a friend's or an unowned one) is not refused
            return comp.IsBlock && comp.BlockTool.HasPlayerAccess(identityId);
        }

        private readonly List<IMyCubeGrid> _groupGrids = new List<IMyCubeGrid>();
        private readonly List<IMyPlayer> _players = new List<IMyPlayer>();

        private static bool InBox(Vector3D point, Vector3D centre, double reach)
        {
            var d = Vector3D.Abs(point - centre);
            return d.X <= reach && d.Y <= reach && d.Z <= reach;
        }

        internal const int ReplicationRetryTicks = 600;

        /// <summary>
        /// Client: asks again for the state of the tools the server has not sent (it refuses a tool it finds out of sync range)
        /// </summary>
        internal void RetryReplication()
        {
            // At most RetryBatch a time, well inside the server's packet budget, the next ones first on the next try
            var count = Session.ToolList.Count;
            var sent = 0;
            for (int n = 0; n < count && sent < RetryBatch; n++)
            {
                var comp = Session.ToolList[(_retryStart + n) % count];
                // Each tool is asked again at most every ReplicationRetryTicks
                if (comp.Closed || comp.StateReceived || comp.ToolEntity == null || Session.Tick - comp.LastReplicateAsk < ReplicationRetryTicks)
                    continue;
                comp.LastReplicateAsk = Session.Tick;
                SendPacketToServer(new ReplicationPacket { EntityId = comp.ToolEntity.EntityId, Add = true, PacketType = (byte)PacketType.Replicate });
                sent++;
                if (sent == RetryBatch)
                    _retryStart = (_retryStart + n + 1) % count;
            }
            // Looked at once a second: a full batch leaves the rest for the next look, well inside the server's packet budget
            if (sent < RetryBatch)
                _retryStart = 0;
            NextRetryTick = Session.Tick + 60;
        }

        internal int NextRetryTick = ReplicationRetryTicks;

        private const int RetryBatch = 100;
        private int _retryStart;

        /// <summary>
        /// Only players with terminal access to a block tool, or the holder of a hand tool, may change it.
        /// </summary>
        private bool HasAccess(ToolComp comp, ulong sender, out long identityId)
        {
            identityId = MyAPIGateway.Multiplayer.Players.TryGetIdentityId(sender);
            if (identityId == 0)
                return false;

            if (comp.IsBlock)
                return comp.BlockTool.HasPlayerAccess(identityId);

            return comp.HandTool.OwnerIdentityId == identityId;
        }

        private enum UpdateResult
        {
            Invalid,
            Unchanged,
            Changed,
        }

        /// <summary>
        /// Applies a change. fromServer: a client applying the server's value, which is taken as it is.
        /// </summary>
        private UpdateResult UpdateComp(UpdatePacket packet, ToolComp comp, bool fromServer)
        {
            var boolPacket = packet as BoolUpdatePacket;
            var sbytePacket = packet as SbyteUpdatePacket;
            var uintPacket = packet as UintUpdatePacket;
            bool changed;
            switch ((FieldType)packet.Field)
            {
                case FieldType.Activated:
                    if (boolPacket == null) return UpdateResult.Invalid;
                    // Compared as saved and sent: an Off before the first setup changes nothing now but cancels the saved On
                    var wasActivated = comp.SyncActivated;
                    comp.SetActivated(boolPacket.Value, fromServer);
                    changed = wasActivated != comp.SyncActivated;
                    break;
                case FieldType.Mode:
                    if (sbytePacket == null) return UpdateResult.Invalid;
                    var mode = (ToolMode)sbytePacket.Value;
                    if (!comp.IsValidMode(mode)) return UpdateResult.Invalid;
                    changed = comp.Mode != mode;
                    comp.SetMode(mode);
                    break;
                case FieldType.Action:
                    if (sbytePacket == null) return UpdateResult.Invalid;
                    var action = (ToolAction)sbytePacket.Value;
                    if (!comp.IsValidAction(comp.Mode, action)) return UpdateResult.Invalid;
                    changed = comp.Action != action;
                    comp.Action = action;
                    break;
                case FieldType.Draw:
                    if (boolPacket == null) return UpdateResult.Invalid;
                    changed = comp.Draw != boolPacket.Value;
                    comp.Draw = boolPacket.Value;
                    break;
                case FieldType.TrackTargets:
                    if (boolPacket == null) return UpdateResult.Invalid;
                    // Track targets is a turret setting: not in a mode without a turret
                    // (a client takes the server's value: its own mode can be a step ahead of the server's)
                    if (!fromServer && boolPacket.Value && !comp.ModeMap[comp.Mode].Definition.IsTurret) return UpdateResult.Invalid;
                    var wasTracking = comp.SyncTrackTargets;
                    comp.TrackTargets = boolPacket.Value;
                    changed = wasTracking != comp.SyncTrackTargets;
                    break;
                case FieldType.TargetType:
                    if (sbytePacket == null) return UpdateResult.Invalid;
                    var value = sbytePacket.Value;
                    var target = (TargetTypes)Math.Abs((int)value);
                    // One known target flag at a time
                    if (target == TargetTypes.None || (target & TargetTypes.All) != target || ((int)target & ((int)target - 1)) != 0)
                        return UpdateResult.Invalid;
                    var oldTargets = comp.Targets;
                    if (value > 0) comp.Targets |= target;
                    else comp.Targets &= ~target;
                    changed = oldTargets != comp.Targets;
                    if (changed) comp.TargetsDirty = true;
                    break;
                case FieldType.UseColour:
                    if (boolPacket == null) return UpdateResult.Invalid;
                    changed = comp.UseWorkColour != boolPacket.Value;
                    if (changed)
                    {
                        comp.UseWorkColour = boolPacket.Value;
                        comp.TargetsDirty = true;
                        comp.RefreshTerminal(); // The colour controls show or hide with this
                    }
                    break;
                case FieldType.Colour:
                    if (uintPacket == null) return UpdateResult.Invalid;
                    var hsv = ColorExtensions.UnpackHSVFromUint(uintPacket.Value);
                    var packed = hsv.PackHSVToUint();
                    changed = comp.WorkColourPacked != packed;
                    comp.WorkColour = hsv;
                    comp.WorkColourPacked = packed;
                    if (changed) comp.TargetsDirty = true;
                    break;
                default:
                    return UpdateResult.Invalid;
            }

            return changed ? UpdateResult.Changed : UpdateResult.Unchanged;
        }

        /// <summary>
        /// Server: the settings changed (an admin, or an event started or ended): every client gets them again.
        /// </summary>
        internal void BroadcastSettings()
        {
            _settingsData = null;
            _broadcastList.Clear();
            _broadcastList.AddRange(_clientTokens.Keys);
            for (int i = 0; i < _broadcastList.Count; i++)
                SendServerConfig(_broadcastList[i]);
            _broadcastList.Clear();
        }

        internal void ClearSettingsCache()
        {
            _settingsData = null;
        }

        internal void LogRefused(ulong sender, string text)
        {
            LogFromSender(sender, text);
        }

        /// <summary>
        /// Server: sends its settings to one client. They are serialised once, and again after an admin or an event changes them.
        /// </summary>
        internal void SendServerConfig(ulong steamId)
        {
            long token;
            if (!_clientTokens.TryGetValue(steamId, out token))
                return;

            if (_settingsData == null)
            {
                var packet = new SettingsPacket()
                {
                    EntityId = 0L,
                    PacketType = (byte)PacketType.Settings,
                    Settings = Session.Settings.ClientView(Session.Rates.Effective)
                };
                _settingsData = MyAPIGateway.Utilities.SerializeToBinary(packet);
            }

            SendDataToClient(_settingsData, steamId, token);
        }

    }

    [ProtoContract]
    [ProtoInclude(4, typeof(UpdatePacket))]
    [ProtoInclude(6, typeof(ReplicationPacket))]
    [ProtoInclude(7, typeof(SettingsPacket))]
    [ProtoInclude(8, typeof(StatePacket))]
    [ProtoInclude(9, typeof(ConfigRequestPacket))]
    [ProtoInclude(10, typeof(AdminPacket))]
    [ProtoInclude(11, typeof(SkinPacket))]
    public class Packet
    {
        [ProtoMember(1)] internal long EntityId;
        [ProtoMember(2)] internal byte PacketType;
    }

    [ProtoContract]
    [ProtoInclude(4, typeof(BoolUpdatePacket))]
    [ProtoInclude(6, typeof(SbyteUpdatePacket))]
    [ProtoInclude(7, typeof(UintUpdatePacket))]
    public class UpdatePacket : Packet
    {
        [ProtoMember(1)] internal byte Field;
    }

    [ProtoContract]
    public class BoolUpdatePacket : UpdatePacket
    {
        [ProtoMember(2)] internal bool Value;

        public BoolUpdatePacket(long entityId, FieldType field, bool value)
        {
            EntityId = entityId;
            PacketType = (byte)Session.PacketType.Update;
            Field = (byte)field;
            Value = value;
        }

        public BoolUpdatePacket()
        {

        }
    }

    [ProtoContract]
    public class SbyteUpdatePacket : UpdatePacket
    {
        [ProtoMember(2)] internal sbyte Value;

        public SbyteUpdatePacket(long entityId, FieldType field, int value)
        {
            EntityId = entityId;
            PacketType = (byte)Session.PacketType.Update;
            Field = (byte)field;
            Value = (sbyte)value;
        }

        public SbyteUpdatePacket()
        {

        }
    }

    [ProtoContract]
    public class UintUpdatePacket : UpdatePacket
    {
        [ProtoMember(2)] internal uint Value;

        public UintUpdatePacket(long entityId, FieldType field, uint value)
        {
            EntityId = entityId;
            PacketType = (byte)Session.PacketType.Update;
            Field = (byte)field;
            Value = value;
        }

        public UintUpdatePacket()
        {

        }
    }

    //[ProtoContract]
    //public class ValidationPacket : Packet
    //{
    //    public class DefinitionValues
    //    {
    //        public byte ToolType;
    //        public byte EffectShape;
    //        public byte WorkOrder;
    //        public byte WorkOrigin;

    //        public string Emitter;

    //        public SerializableVector3 Offset;
    //        public SerializableVector3 HalfExtent;

    //        public float Radius;
    //        public float Length;
    //        public float Speed;
    //        public float HarvestRatio;
    //        public float IdlePower;
    //        public float ActivePower;

    //        public ushort WorkRate;
    //        public ushort UpdateInterval;

    //        public bool DamageCharacters;
    //        public bool AffectOwnGrid;
    //        public bool CacheBlocks;
    //    }
    //}

    [ProtoContract]
    public class ReplicationPacket : Packet
    {
        [ProtoMember(1)] internal bool Add;
    }

    [ProtoContract]
    public class SettingsPacket : Packet
    {
        [ProtoMember(1)] internal ToolCoreSettings Settings;
    }

    /// <summary>
    /// Client to server: asks for the server's settings, and gives the token the server puts on every packet it sends this client.
    /// </summary>
    [ProtoContract]
    public class ConfigRequestPacket : Packet
    {
        [ProtoMember(1)] internal long Token;
    }

    /// <summary>
    /// Server to client: a tool's whole state, sent when the tool streams in to that client.
    /// </summary>
    [ProtoContract]
    public class StatePacket : Packet
    {
        [ProtoMember(1)] internal ToolRepo Repo;
    }

    /// <summary>
    /// Between an admin's panel and the server. The server checks the sender's promote level on every one.
    /// </summary>
    [ProtoContract]
    public class AdminPacket : Packet
    {
        [ProtoMember(1)] internal byte Kind;
        [ProtoMember(2)] internal ToolCoreSettings Settings;
        [ProtoMember(3)] internal string Text;
        [ProtoMember(4)] internal bool Ok;
        /// <summary>The server's clock, UTC ticks, when it sent the packet.</summary>
        [ProtoMember(5)] internal long ServerTicks;
        [ProtoMember(6)] internal AdminStatus Status;
        /// <summary>The server's settings revision: sent with every copy, and with a save to show which copy it was made from.</summary>
        [ProtoMember(7)] internal int Revision;
        /// <summary>The panel's number for a save, echoed in the answer: a late answer to an older save is told apart.</summary>
        [ProtoMember(8)] internal int RequestId;
    }

    /// <summary>
    /// Server to the tool owner's game (Skin): ask for the Steam item skin of a block the tool built. The owner's game to the
    /// server (SkinAck): it has asked (Utils.SkinCheck)
    /// </summary>
    [ProtoContract]
    public class SkinPacket : Packet
    {
        [ProtoMember(1)] internal int X;
        [ProtoMember(2)] internal int Y;
        [ProtoMember(3)] internal int Z;
        [ProtoMember(4)] internal string Block;
        [ProtoMember(5)] internal string Skin;
        /// <summary>SkinAck: the owner's game did not ask (the grid is not one it may paint, or the block changed)</summary>
        [ProtoMember(6)] internal bool Declined;
    }

    public enum AdminKind : byte
    {
        Get,
        Submit,
        Status,
        Data,
        Reply,
    }

    public enum PacketType : byte
    {
        Replicate,
        Settings,
        Update,
        ConfigRequest,
        State,
        Admin,
        Skin,
        SkinAck,
    }

    public enum FieldType : byte
    {
        Invalid = 0,
        Activated = 1,
        Mode = 2,
        Action = 3,
        Draw = 4,
        TrackTargets = 5,
        TargetType = 6,
        UseColour = 7,
        Colour = 8,
    }

}
