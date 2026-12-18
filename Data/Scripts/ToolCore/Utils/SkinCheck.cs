using System;
using System.Collections.Generic;
using Sandbox.ModAPI;
using ToolCore.Session;
using VRage.Game;
using VRage.Game.ModAPI;
using VRage.Utils;
using VRageMath;

namespace ToolCore.Utils
{
    /// <summary>
    /// Skins that are Steam items (a skin with no DLC). The game keeps one on a block it builds only when the builder owns the
    /// item (MySessionComponentGameInventory.ValidateItem), which a mod cannot call. So the game of the tool's owner asks to skin
    /// the block (IMyCubeGrid.SkinBlocks), as a player who paints a skin does: the server's game for an owner who plays on the
    /// server's computer, the owner's own game otherwise (once the grid has reached it). The server's game keeps the skin only
    /// when the owner has the item, and only when the owner may paint the grid (MyCubeGrid.ColorGridOrBlockRequestValidation).
    /// The owner's game always answers: it has asked, or it declines (the grid is not one it may paint, the block changed).
    /// What the server sees after an ask is remembered for a while: later blocks with a skin the owner has are built with it at
    /// once, and a skin that was asked for on a grid and not kept is not asked for again on that grid for a minute.
    /// </summary>
    internal class SkinCheck
    {
        /// <summary>After the owner's game has asked, how long the server waits for the skin to show</summary>
        private const int AckWaitTicks = 600;
        /// <summary>How long the owner's game keeps an ask for a grid or block it has not got yet (10 minutes)</summary>
        private const int WaitTicks = 36000;
        /// <summary>How long a skin seen kept for an owner is used without asking again (2 minutes: an item can be traded away)</summary>
        private const int KnownTicks = 7200;
        /// <summary>How long an owner is not asked again about a skin on a grid where it was asked for and not kept (1 minute)</summary>
        private const int FailedTicks = 3600;
        /// <summary>Asks out at once per owner; more wait in the owner's queue (one owner's asks cannot hold up another's)</summary>
        private const int MaxAsksPerOwner = 64;
        private const int MaxQueuedPerOwner = 256;
        private const int MaxWaiting = 512;
        /// <summary>The game's own ReputationFriendlyMin (Data/Game/SessionComponents_Economy.sbc)</summary>
        private const int FriendlyReputation = 500;

        private struct Ask
        {
            internal IMyCubeGrid Grid;
            internal Vector3I Position;
            internal MyStringHash Skin;
            /// <summary>When the server stops waiting for the owner's game to answer</summary>
            internal int Until;
            /// <summary>0 until the owner's game has asked; then when the server stops waiting for the skin</summary>
            internal int AckUntil;
        }

        private struct Failed : IEquatable<Failed>
        {
            internal long Grid;
            internal MyStringHash Skin;
            public bool Equals(Failed other) => Grid == other.Grid && Skin == other.Skin;
            public override bool Equals(object obj) => obj is Failed && Equals((Failed)obj);
            public override int GetHashCode() => Grid.GetHashCode() * 397 ^ Skin.GetHashCode();
        }

        private struct Waiting
        {
            internal SkinPacket Packet;
            internal int Until;
        }

        private readonly ToolSession _session;
        private readonly Dictionary<ulong, Dictionary<MyStringHash, int>> _owned = new Dictionary<ulong, Dictionary<MyStringHash, int>>();
        private readonly Dictionary<ulong, Dictionary<Failed, int>> _failed = new Dictionary<ulong, Dictionary<Failed, int>>();
        private readonly Dictionary<ulong, List<Ask>> _asks = new Dictionary<ulong, List<Ask>>();
        private readonly Dictionary<ulong, List<Ask>> _queued = new Dictionary<ulong, List<Ask>>();
        private readonly List<ulong> _owners = new List<ulong>();
        private readonly List<Failed> _expired = new List<Failed>();
        private readonly List<MyStringHash> _expiredSkins = new List<MyStringHash>();
        private readonly List<Waiting> _waiting = new List<Waiting>();

        internal SkinCheck(ToolSession session)
        {
            _session = session;
        }

        /// <summary>Server: the owner's game was seen keeping this skin a short while ago</summary>
        internal bool Owned(ulong steamId, MyStringHash skin)
        {
            Dictionary<MyStringHash, int> skins;
            int until;
            return _owned.TryGetValue(steamId, out skins) && skins.TryGetValue(skin, out until) && _session.Tick < until;
        }

        private bool HasFailed(ulong steamId, long grid, MyStringHash skin)
        {
            Dictionary<Failed, int> failed;
            int until;
            return _failed.TryGetValue(steamId, out failed) && failed.TryGetValue(new Failed { Grid = grid, Skin = skin }, out until) && _session.Tick < until;
        }

        private bool IsLocal(ulong steamId) => !_session.IsDedicated && steamId == MyAPIGateway.Multiplayer.MyId;

        /// <summary>The owner's game can be asked: it is this game, or a connected client that has sent its token</summary>
        private bool CanAsk(ulong steamId) => IsLocal(steamId) || _session.IsMultiPlayer && _session.Networking.HasClient(steamId);

        private static List<Ask> ListFor(Dictionary<ulong, List<Ask>> map, ulong steamId)
        {
            List<Ask> list;
            if (!map.TryGetValue(steamId, out list))
                map[steamId] = list = new List<Ask>();
            return list;
        }

        /// <summary>Server: a block was built without its Steam item skin; the owner's game asks for it</summary>
        internal void AskOwner(ulong steamId, IMySlimBlock block, MyStringHash skin)
        {
            if (steamId == 0 || block == null || skin == MyStringHash.NullOrEmpty || !CanAsk(steamId) || HasFailed(steamId, block.CubeGrid.EntityId, skin))
                return;

            var ask = new Ask { Grid = block.CubeGrid, Position = block.Position, Skin = skin };
            var asks = ListFor(_asks, steamId);
            if (asks.Count >= MaxAsksPerOwner)
            {
                var queued = ListFor(_queued, steamId);
                if (queued.Count < MaxQueuedPerOwner)
                    queued.Add(ask);
                return;
            }
            Send(steamId, ask, block, asks);
        }

        private void Send(ulong steamId, Ask ask, IMySlimBlock block, List<Ask> asks)
        {
            var tick = _session.Tick;
            if (IsLocal(steamId))
            {
                // The owner plays here: the request is the local player's own, checked against their items, at once
                ask.Grid.SkinBlocks(block.Min, block.Max, null, ask.Skin.String);
                ask.AckUntil = tick + AckWaitTicks;
            }
            else
            {
                _session.Networking.SendPacketToClient(new SkinPacket
                {
                    EntityId = ask.Grid.EntityId,
                    PacketType = (byte)PacketType.Skin,
                    X = ask.Position.X,
                    Y = ask.Position.Y,
                    Z = ask.Position.Z,
                    Block = block.BlockDefinition.Id.ToString(),
                    Skin = ask.Skin.String,
                }, steamId);
            }
            ask.Until = tick + WaitTicks + AckWaitTicks;
            asks.Add(ask);
        }

        /// <summary>Server: the owner's game has asked to skin the block, or declined</summary>
        internal void OnAck(SkinPacket packet, ulong sender)
        {
            List<Ask> asks;
            if (packet == null || !_asks.TryGetValue(sender, out asks))
                return;
            var position = new Vector3I(packet.X, packet.Y, packet.Z);
            for (int i = 0; i < asks.Count; i++)
            {
                var ask = asks[i];
                if (ask.AckUntil != 0 || ask.Position != position || ask.Grid.EntityId != packet.EntityId)
                    continue;
                if (packet.Declined)
                    asks.RemoveAtFast(i); // nothing to wait for: the slot is free, and no failure is recorded
                else
                {
                    ask.AckUntil = _session.Tick + AckWaitTicks;
                    asks[i] = ask;
                }
                return;
            }
        }

        /// <summary>Server: the owner has left; asks to their game can no longer be answered</summary>
        internal void RemoveOwner(ulong steamId)
        {
            _asks.Remove(steamId);
            _queued.Remove(steamId);
        }

        /// <summary>The owner's game: the server built a block without the skin; ask for it as the player would</summary>
        internal void OnAsk(SkinPacket packet)
        {
            if (packet == null || string.IsNullOrEmpty(packet.Skin))
                return;
            if (TryApply(packet))
                return;
            if (_waiting.Count < MaxWaiting)
                _waiting.Add(new Waiting { Packet = packet, Until = _session.Tick + WaitTicks });
            else
                Answer(packet, true);
        }

        private void Answer(SkinPacket packet, bool declined)
        {
            _session.Networking.SendPacketToServer(new SkinPacket
            {
                EntityId = packet.EntityId,
                PacketType = (byte)PacketType.SkinAck,
                X = packet.X,
                Y = packet.Y,
                Z = packet.Z,
                Declined = declined,
            });
        }

        /// <summary>False while the grid or the block has not reached this game yet; otherwise it has answered the server</summary>
        private bool TryApply(SkinPacket packet)
        {
            var grid = MyAPIGateway.Entities.GetEntityById(packet.EntityId) as IMyCubeGrid;
            if (grid == null)
                return false;
            if (grid.MarkedForClose)
            {
                Answer(packet, true);
                return true;
            }

            var block = grid.GetCubeBlock(new Vector3I(packet.X, packet.Y, packet.Z));
            if (block == null)
                return false;
            // Another block there now, a skin on it already, or a grid the server would not let this player paint
            // (where the game would show "cannot paint"): nothing to ask for
            if (block.BlockDefinition.Id.ToString() != packet.Block || block.SkinSubtypeId != MyStringHash.NullOrEmpty || !MayPaint(grid))
            {
                Answer(packet, true);
                return true;
            }

            grid.SkinBlocks(block.Min, block.Max, null, packet.Skin);
            Answer(packet, false); // the server now waits a short while for the skin, and remembers whether it was kept
            return true;
        }

        /// <summary>
        /// As the server checks a paint request (MyCubeGrid.ColorGridOrBlockRequestValidation, MyIDModule.GetRelationPlayerPlayer):
        /// true for no owners, an admin or space master, or an owner who is the player, in the player's faction or in a friendly
        /// faction, or (where exactly one side has a faction) friendly by reputation.
        /// </summary>
        private static bool MayPaint(IMyCubeGrid grid)
        {
            var player = MyAPIGateway.Session.Player;
            if (player == null)
                return false;
            var owners = grid.BigOwners;
            if (owners == null || owners.Count == 0 || MyAPIGateway.Session.GetUserPromoteLevel(player.SteamUserId) >= MyPromoteLevel.SpaceMaster)
                return true;
            var factions = MyAPIGateway.Session.Factions;
            var playerFaction = factions.TryGetPlayerFaction(player.IdentityId);
            for (int i = 0; i < owners.Count; i++)
            {
                if (owners[i] == player.IdentityId)
                    return true;
                var ownerFaction = factions.TryGetPlayerFaction(owners[i]);
                if (playerFaction == null && ownerFaction == null)
                    continue; // the game's default between players with no faction: enemies
                if (playerFaction == ownerFaction)
                    return true;
                // One side has a faction: the game goes by the other's reputation with it, friendly from the economy's
                // ReputationFriendlyMin (500 in the game's own settings; a world that changes it may differ)
                if (playerFaction == null || ownerFaction == null)
                {
                    var reputation = playerFaction == null
                        ? factions.GetReputationBetweenPlayerAndFaction(player.IdentityId, ownerFaction.FactionId)
                        : factions.GetReputationBetweenPlayerAndFaction(owners[i], playerFaction.FactionId);
                    if (reputation >= FriendlyReputation)
                        return true;
                    continue;
                }
                var relation = player.GetRelationTo(owners[i]);
                if (relation == MyRelationsBetweenPlayerAndBlock.FactionShare || relation == MyRelationsBetweenPlayerAndBlock.Friends)
                    return true;
            }
            return false;
        }

        /// <summary>Once a second: the server looks at the blocks it asked about, the owner's game retries asks it could not do yet</summary>
        internal void Tick60()
        {
            var tick = _session.Tick;
            _owners.Clear();
            foreach (var owner in _asks.Keys)
                _owners.Add(owner);
            foreach (var owner in _queued.Keys)
                if (!_asks.ContainsKey(owner))
                    _owners.Add(owner);

            for (int o = 0; o < _owners.Count; o++)
            {
                var steamId = _owners[o];
                if (!CanAsk(steamId))
                {
                    RemoveOwner(steamId); // left without the disconnect being seen: nothing can answer
                    continue;
                }

                var asks = ListFor(_asks, steamId);
                for (int i = asks.Count - 1; i >= 0; i--)
                {
                    var ask = asks[i];
                    var block = ask.Grid.MarkedForClose ? null : ask.Grid.GetCubeBlock(ask.Position);
                    // Owned only when the owner's own game asked (another player may paint the block meanwhile)
                    if (block != null && block.SkinSubtypeId == ask.Skin && ask.AckUntil != 0)
                    {
                        Dictionary<MyStringHash, int> skins;
                        if (!_owned.TryGetValue(steamId, out skins))
                            _owned[steamId] = skins = new Dictionary<MyStringHash, int>();
                        skins[ask.Skin] = tick + KnownTicks;
                    }
                    else if (block != null && ask.AckUntil != 0)
                    {
                        if (tick < ask.AckUntil)
                            continue;
                        // Asked for and not kept: the owner lacks the item, or may not paint this grid; not asked again here for a while
                        Dictionary<Failed, int> failed;
                        if (!_failed.TryGetValue(steamId, out failed))
                            _failed[steamId] = failed = new Dictionary<Failed, int>();
                        failed[new Failed { Grid = ask.Grid.EntityId, Skin = ask.Skin }] = tick + FailedTicks;
                    }
                    else if (block != null && tick < ask.Until)
                        continue;
                    asks.RemoveAtFast(i);
                }

                // Queued asks go out as the owner's asks are answered, oldest first
                List<Ask> queued;
                if (_queued.TryGetValue(steamId, out queued))
                {
                    while (queued.Count > 0 && asks.Count < MaxAsksPerOwner)
                    {
                        var ask = queued[0];
                        queued.RemoveAt(0);
                        var block = ask.Grid.MarkedForClose ? null : ask.Grid.GetCubeBlock(ask.Position);
                        if (block == null || block.SkinSubtypeId != MyStringHash.NullOrEmpty || HasFailed(steamId, ask.Grid.EntityId, ask.Skin))
                            continue;
                        Send(steamId, ask, block, asks);
                    }
                    if (queued.Count == 0)
                        _queued.Remove(steamId);
                }
                if (asks.Count == 0)
                    _asks.Remove(steamId);
            }

            // Expired memories are let go, and an owner's empty tables with them
            _owners.Clear();
            foreach (var pair in _failed)
            {
                _expired.Clear();
                foreach (var entry in pair.Value)
                    if (tick >= entry.Value)
                        _expired.Add(entry.Key);
                for (int i = 0; i < _expired.Count; i++)
                    pair.Value.Remove(_expired[i]);
                if (pair.Value.Count == 0)
                    _owners.Add(pair.Key);
            }
            for (int i = 0; i < _owners.Count; i++)
                _failed.Remove(_owners[i]);

            _owners.Clear();
            foreach (var pair in _owned)
            {
                _expiredSkins.Clear();
                foreach (var entry in pair.Value)
                    if (tick >= entry.Value)
                        _expiredSkins.Add(entry.Key);
                for (int i = 0; i < _expiredSkins.Count; i++)
                    pair.Value.Remove(_expiredSkins[i]);
                if (pair.Value.Count == 0)
                    _owners.Add(pair.Key);
            }
            for (int i = 0; i < _owners.Count; i++)
                _owned.Remove(_owners[i]);

            for (int i = _waiting.Count - 1; i >= 0; i--)
            {
                var waiting = _waiting[i];
                if (TryApply(waiting.Packet))
                    _waiting.RemoveAtFast(i);
                else if (tick >= waiting.Until)
                {
                    Answer(waiting.Packet, true);
                    _waiting.RemoveAtFast(i);
                }
            }
        }

        internal void Clean()
        {
            _owned.Clear();
            _failed.Clear();
            _asks.Clear();
            _queued.Clear();
            _owners.Clear();
            _expired.Clear();
            _expiredSkins.Clear();
            _waiting.Clear();
        }
    }
}
