using Sandbox.ModAPI;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Text;
using VRage.ModAPI;
using IMyTerminalBlock = Sandbox.ModAPI.Ingame.IMyTerminalBlock;
using IMyCubeGrid = VRage.Game.ModAPI.Ingame.IMyCubeGrid;
using ToolCore.Session;
using VRage.Game.Entity;
using ToolCore.Comp;
using VRage.Game;
using VRage.Utils;

namespace ToolCore.API
{
    internal class APIBackend
    {
        /// <summary>The mod API's methods: immutable; each mod that asks gets its own copy (ModApiCopy)</summary>
        internal readonly ImmutableDictionary<string, Delegate> ModApiMethods;

        /// <summary>A copy for one mod, of the type mods have always been sent (Dictionary), so no mod can change what another gets</summary>
        internal Dictionary<string, Delegate> ModApiCopy() => new Dictionary<string, Delegate>(ModApiMethods);
        /// <summary>Programmable blocks that asked for the API, by entity id</summary>
        private readonly Dictionary<long, PbClient> _pbClients = new Dictionary<long, PbClient>();
        /// <summary>Programmable blocks with events to be run with</summary>
        private readonly List<PbClient> _pbDue = new List<PbClient>();

        /// <summary>
        /// Registrations for tools not started yet (a script's constructor or a mod at world load or paste runs before ToolCore
        /// starts the tool): kept by the tool's entity id for up to PendingTicks, and attached when the tool starts (AttachPending)
        /// </summary>
        private struct Pending
        {
            internal PbClient Client;
            internal string Program;
            internal Action<int, bool> Callback;
            internal int Until;
        }

        private const int PendingTicks = 600;
        private const int MaxPending = 2048;
        private readonly Dictionary<long, List<Pending>> _pending = new Dictionary<long, List<Pending>>();
        private readonly List<long> _pendingDrop = new List<long>();
        private int _pendingCount;

        /// <summary>A ToolCore tool whose component has not been added yet</summary>
        private bool IsToolNotStarted(MyEntity entity)
        {
            if (entity == null || entity.MarkedForClose || entity.Components.Get<ToolComp>() != null)
                return false;
            // As SessionLogic.StartComp: a sorter on a grid with physics that is not a preview (a projection's blocks never start)
            var block = entity as Sandbox.ModAPI.IMyTerminalBlock;
            if (block != null)
                return block is Sandbox.ModAPI.IMyConveyorSorter && block.CubeGrid?.Physics != null
                    && !((Sandbox.Game.Entities.MyCubeGrid)block.CubeGrid).IsPreview && _session.DefinitionMap.ContainsKey(block.BlockDefinition);
            return entity.DefinitionId.HasValue && _session.DefinitionMap.ContainsKey(entity.DefinitionId.Value);
        }

        private bool AddPending(long toolId, Pending pending)
        {
            PrunePending();
            if (_pendingCount >= MaxPending)
                return false;
            List<Pending> list;
            if (!_pending.TryGetValue(toolId, out list))
                _pending[toolId] = list = new List<Pending>();
            pending.Until = _session.Tick + PendingTicks;
            list.Add(pending);
            _pendingCount++;
            return true;
        }

        private void RemovePending(long toolId, PbClient client, Action<int, bool> callback)
        {
            List<Pending> list;
            if (!_pending.TryGetValue(toolId, out list))
                return;
            for (int i = list.Count - 1; i >= 0; i--)
            {
                if (client != null && list[i].Client == client || callback != null && list[i].Callback == callback)
                {
                    list.RemoveAtFast(i);
                    _pendingCount--;
                }
            }
            if (list.Count == 0)
                _pending.Remove(toolId);
        }

        private void PrunePending()
        {
            if (_pendingCount == 0)
                return;
            var tick = _session.Tick;
            _pendingDrop.Clear();
            foreach (var pair in _pending)
            {
                var list = pair.Value;
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    if (tick >= list[i].Until || list[i].Client != null && list[i].Client.Block.MarkedForClose)
                    {
                        list.RemoveAtFast(i);
                        _pendingCount--;
                    }
                }
                if (list.Count == 0)
                    _pendingDrop.Add(pair.Key);
            }
            for (int i = 0; i < _pendingDrop.Count; i++)
                _pending.Remove(_pendingDrop[i]);
        }

        /// <summary>A tool has started: registrations made for it before then take effect</summary>
        internal void AttachPending(ToolComp comp)
        {
            PrunePending();
            List<Pending> list;
            if (_pendingCount == 0 || !_pending.TryGetValue(comp.ToolEntity.EntityId, out list))
                return;
            _pending.Remove(comp.ToolEntity.EntityId);
            _pendingCount -= list.Count;
            var tick = _session.Tick;
            for (int i = 0; i < list.Count; i++)
            {
                var pending = list[i];
                if (tick >= pending.Until)
                    continue;
                if (pending.Callback != null)
                {
                    if (!comp.EventMonitors.Contains(pending.Callback))
                        comp.EventMonitors.Add(pending.Callback);
                    continue;
                }
                var client = pending.Client;
                // The block's script must be the one that registered
                var program = client.Block.ProgramData;
                if (client.Block.MarkedForClose || !ReferenceEquals(program, pending.Program) && program != pending.Program)
                    continue;
                if (!comp.PbClients.Contains(client))
                {
                    comp.PbClients.Add(client);
                    client.Tools.Add(comp);
                }
            }
        }

        private readonly ToolSession _session;

        internal APIBackend(ToolSession session)
        {
            _session = session;

            var methods = ImmutableDictionary.CreateBuilder<string, Delegate>();
            methods["RegisterEventMonitor"] = new Action<MyEntity, Action<int, bool>>(RegisterEventMonitorCallback);
            methods["UnRegisterEventMonitor"] = new Action<MyEntity, Action<int, bool>>(UnRegisterEventMonitorCallback);
            methods["GetTCDefs"] = new Action<ICollection<MyStringHash>>(TCGetDefs);
            ModApiMethods = methods.ToImmutable();
        }


        /// <summary>
        /// The programmable block API: the property "ToolCorePbAPI" on every programmable block (server only, where scripts run).
        /// A script gets its own copy, a read-only dictionary of string to Delegate, with
        /// Me.GetProperty("ToolCorePbAPI").As(...).GetValue(Me). Its methods:
        ///   "RegisterEventMonitor", a Func of IMyTerminalBlock to bool: the tool's events run this programmable block; false when
        ///   the block is not a ToolCore tool. A tool that has not started yet (the first tick after a world load or a paste) is
        ///   registered when it starts, within 10 seconds
        ///   "UnRegisterEventMonitor", an Action of IMyTerminalBlock: no new events of that tool (ones already queued this tick are
        ///   still sent; UnRegisterAll drops those too)
        ///   "UnRegisterAll", an Action: no more events of any tool (call it first in the script's constructor: a recompile of the
        ///   same script keeps the earlier registrations)
        /// Only the block's own script can use them, while it runs; another block's script gets false or nothing done (except a
        /// script that this block's script runs itself, with TryRun, while it runs: the game cannot tell them apart).
        /// Events are not sent as calls into the script: a script's code counts its instructions only while the game runs it, so a
        /// call from a mod at another time fails at random. Instead, once per tick when there were events, the block is run
        /// (UpdateType.Mod) with the argument "ToolCore" followed by ";toolEntityId,state,on" for each event, oldest first: state
        /// is the one state that began or ended (a single ToolCore Trigger value), on is 1 when it began and 0 when it ended.
        /// Only the states the tool's definition has events for are sent. A mode change also sends begin/end for states that hold
        /// when only the new mode's definition, or only the old one's, has events for them. A block that is off or not working
        /// gets no events. RayHit (the tool's ray touching something) is known for a Ray or Hit tool while it works. For other tools it is
        /// sent only when the server is also a game (single player or a player-hosted game) and its own player's camera is near the
        /// tool: never on a dedicated server, and a remote player's game does not send it to scripts.
        /// Registrations end when the block is removed, when its script is changed (a new script registers again) or by UnRegisterAll.
        /// </summary>
        internal void PbInit()
        {
            if (_session.PbApiInited)
                return;
            _session.PbApiInited = true;
            var pb = MyAPIGateway.TerminalControls.CreateProperty<IReadOnlyDictionary<string, Delegate>, Sandbox.ModAPI.IMyTerminalBlock>("ToolCorePbAPI");
            pb.Getter = PbApiFor;
            MyAPIGateway.TerminalControls.AddControl<IMyProgrammableBlock>(pb);
        }

        /// <summary>The block's own copy of the API: its methods know which block registers</summary>
        private IReadOnlyDictionary<string, Delegate> PbApiFor(Sandbox.ModAPI.IMyTerminalBlock block)
        {
            var pb = block as IMyProgrammableBlock;
            if (pb == null || pb.MarkedForClose)
                return null;

            PbClient client;
            if (!_pbClients.TryGetValue(pb.EntityId, out client))
            {
                client = new PbClient(pb);
                var methods = ImmutableDictionary.CreateBuilder<string, Delegate>();
                methods["RegisterEventMonitor"] = new Func<IMyTerminalBlock, bool>(tool => PbRegister(client, tool));
                methods["UnRegisterEventMonitor"] = new Action<IMyTerminalBlock>(tool => PbUnRegister(client, tool));
                methods["UnRegisterAll"] = new Action(() => { if (client.Block.IsRunning) DropTools(client); });
                client.Api = methods.ToImmutable();
                _pbClients[pb.EntityId] = client;
                pb.OnMarkForClose += PbClosed;
            }
            return client.Api;
        }

        private bool PbRegister(PbClient client, IMyTerminalBlock tool)
        {
            // Only the block's own script, while it runs: another block's script can get this block's copy too
            if (!client.Block.IsRunning)
                return false;
            if (client.Block.MarkedForClose)
                return false;
            var comp = (tool as MyEntity)?.Components.Get<ToolComp>();
            if (comp == null)
            {
                // Not started yet (world load, paste): it takes effect when the tool starts
                if (!IsToolNotStarted(tool as MyEntity))
                    return false;
                SameScript(client);
                RemovePending(((MyEntity)tool).EntityId, client, null);
                return AddPending(((MyEntity)tool).EntityId, new Pending { Client = client, Program = client.Block.ProgramData });
            }
            if (comp.Closed)
                return false;
            SameScript(client);
            if (!comp.PbClients.Contains(client))
            {
                comp.PbClients.Add(client);
                client.Tools.Add(comp);
            }
            return true;
        }

        private void PbUnRegister(PbClient client, IMyTerminalBlock tool)
        {
            if (!client.Block.IsRunning)
                return;
            if (tool != null)
                RemovePending(tool.EntityId, client, null);
            var comp = (tool as MyEntity)?.Components.Get<ToolComp>();
            if (comp == null)
                return;
            comp.PbClients.Remove(client);
            client.Tools.Remove(comp);
        }

        /// <summary>False when the block's script changed since its tools were registered: the registrations are dropped</summary>
        private bool SameScript(PbClient client)
        {
            var program = client.Block.ProgramData;
            if (ReferenceEquals(program, client.Program))
                return true;
            var same = client.Program == null || program == client.Program;
            if (!same)
                DropTools(client);
            client.Program = program;
            return same;
        }

        private void DropTools(PbClient client)
        {
            for (int i = 0; i < client.Tools.Count; i++)
                client.Tools[i].PbClients.Remove(client);
            client.Tools.Clear();
            client.ClearEvents();
            // and its registrations for tools not started yet
            if (_pendingCount == 0)
                return;
            _pendingDrop.Clear();
            foreach (var pair in _pending)
                _pendingDrop.Add(pair.Key);
            for (int i = 0; i < _pendingDrop.Count; i++)
                RemovePending(_pendingDrop[i], client, null);
        }

        private void PbClosed(IMyEntity entity)
        {
            entity.OnMarkForClose -= PbClosed;
            PbClient client;
            if (!_pbClients.TryGetValue(entity.EntityId, out client))
                return;
            DropTools(client);
            _pbClients.Remove(entity.EntityId);
        }

        /// <summary>A tool is gone: its registrations go with it</summary>
        internal void ToolClosed(ToolComp comp)
        {
            for (int i = 0; i < comp.PbClients.Count; i++)
                comp.PbClients[i].Tools.Remove(comp);
            comp.PbClients.Clear();
        }

        /// <summary>One event of a tool for a programmable block that registered it: sent with the block's next run</summary>
        internal void QueuePbEvent(PbClient client, ToolComp comp, int state, bool add)
        {
            if (client.EventCount >= PbClient.MaxEvents)
            {
                if (!client.Overflowed)
                {
                    client.Overflowed = true;
                    _session.Logs.WriteLine($"Programmable block {client.Block.EntityId}: over {PbClient.MaxEvents} ToolCore events in one tick, later ones dropped");
                }
                return;
            }
            if (client.EventCount == 0)
            {
                client.Events.Append("ToolCore");
                _pbDue.Add(client);
            }
            client.Events.Append(';').Append(comp.ToolEntity.EntityId).Append(',').Append(state).Append(',').Append(add ? '1' : '0');
            client.EventCount++;
        }

        /// <summary>Once per tick on the server: each programmable block with events is run once with them</summary>
        internal void FlushPbEvents()
        {
            PrunePending(); // registrations for tools that never started let go (nothing when none wait)
            for (int i = _pbDue.Count - 1; i >= 0; i--)
            {
                var client = _pbDue[i];
                var pb = client.Block;
                // Its script is running (it changed a tool itself): next tick
                if (client.EventCount != 0 && !pb.MarkedForClose && pb.IsRunning)
                    continue;
                _pbDue.RemoveAtFast(i);
                if (client.EventCount == 0)
                    continue;

                var argument = client.Events.ToString();
                client.ClearEvents();
                if (pb.MarkedForClose || !pb.IsWorking || !SameScript(client))
                    continue;
                try
                {
                    pb.TryRun(argument);
                }
                catch (Exception ex)
                {
                    _session.Logs.LogException(ex);
                }
            }
        }

        internal void Unload()
        {
            foreach (var client in _pbClients.Values)
            {
                client.Block.OnMarkForClose -= PbClosed;
                client.Tools.Clear();
            }
            _pbClients.Clear();
            _pbDue.Clear();
            _pending.Clear();
            _pendingDrop.Clear();
            _pendingCount = 0;
        }

        private void TCGetDefs(ICollection<MyStringHash> collection)
        {
            if (collection == null)
                return;
            foreach (var def in _session.DefinitionMap)
                collection.Add(MyStringHash.GetOrCompute(def.Key.SubtypeId));
        }

        private void RegisterEventMonitorCallback(MyEntity tool, Action<int, bool> callBack)
        {
            if (tool == null || callBack == null)
                return;
            var comp = tool.Components.Get<ToolComp>();
            if (comp == null)
            {
                // Not started yet (world load, paste): it takes effect when the tool starts
                if (IsToolNotStarted(tool))
                {
                    RemovePending(tool.EntityId, null, callBack);
                    if (!AddPending(tool.EntityId, new Pending { Callback = callBack }))
                        _session.Logs.WriteLine($"RegisterEventMonitor: too many registrations wait for tools to start; the one for {tool.EntityId} is dropped");
                }
                return;
            }

            if (!comp.EventMonitors.Contains(callBack))
                comp.EventMonitors.Add(callBack);
        }

        private void UnRegisterEventMonitorCallback(MyEntity tool, Action<int, bool> callBack)
        {
            if (tool == null)
                return;
            RemovePending(tool.EntityId, null, callBack);
            var comp = tool.Components.Get<ToolComp>();
            if (comp == null)
                return;

            comp.EventMonitors.Remove(callBack);
        }

    }
    /// <summary>A programmable block that asked for the ToolCore API: its tools and its events not yet sent</summary>
    internal class PbClient
    {
        internal const int MaxEvents = 256;

        internal readonly IMyProgrammableBlock Block;
        internal ImmutableDictionary<string, Delegate> Api;
        /// <summary>The script its tools were registered by</summary>
        internal string Program;
        internal readonly List<ToolComp> Tools = new List<ToolComp>();
        internal readonly StringBuilder Events = new StringBuilder();
        internal int EventCount;
        internal bool Overflowed;

        internal PbClient(IMyProgrammableBlock block)
        {
            Block = block;
        }

        internal void ClearEvents()
        {
            Events.Clear();
            EventCount = 0;
            Overflowed = false;
        }
    }
}
