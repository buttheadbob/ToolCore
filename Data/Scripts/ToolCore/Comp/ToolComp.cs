using ParallelTasks;
using Sandbox.Definitions;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.Game.EntityComponents;
using Sandbox.ModAPI;
using Sandbox.ModAPI.Interfaces.Terminal;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using ToolCore.Definitions;
using ToolCore.Definitions.Serialised;
using ToolCore.Session;
using ToolCore.Utils;
using VRage;
using VRage.Collections;
using VRage.Game;
using VRage.Game.Components;
using VRage.Game.Entity;
using VRage.Game.ModAPI;
using VRage.ModAPI;
using VRage.ObjectBuilders;
using VRage.Utils;
using VRage.Voxels;
using VRageMath;
using static ToolCore.Definitions.ToolDefinition;
using static VRage.Game.ObjectBuilders.Definitions.MyObjectBuilder_GameDefinition;

namespace ToolCore.Comp
{
    /// <summary>
    /// Holds all thrust block data
    /// </summary>
    internal partial class ToolComp : MyEntityComponentBase
    {
        internal readonly ToolSession Session;
        internal readonly CoreGun GunBase;
        internal MyInventory Inventory;
        internal readonly GridData GridData = new GridData();

        internal MyEntity ToolEntity;
        internal MyEntity Parent;
        internal IMyConveyorSorter BlockTool;
        internal IMyHandheldGunObject<MyDeviceBase> HandTool;
        internal MyResourceSinkComponent Sink;
        internal MyEntity3DSoundEmitter SoundEmitter;
        internal MyCubeGrid Grid;
        internal GridComp GridComp;
        internal ToolRepo Repo;

        internal Task GridsTask = new Task();
        internal IMyTerminalControlOnOffSwitch ShowInToolbarSwitch;

        internal ToolMode Mode;
        internal ToolAction Action;
        internal Trigger State;
        internal Trigger AvState;
        internal TargetTypes Targets = TargetTypes.All;

        internal readonly Dictionary<string, float> Yields = new Dictionary<string, float>();
        private readonly List<string> _yieldKeys = new List<string>();
        private readonly List<MyPhysicalInventoryItem> _tmpItems = new List<MyPhysicalInventoryItem>();
        internal readonly List<MyTuple<Vector3I, MyCubeGrid>> ClientWorkSet = new List<MyTuple<Vector3I, MyCubeGrid>>();
        internal readonly Dictionary<int, List<IMySlimBlock>> HitBlockLayers = new Dictionary<int, List<IMySlimBlock>>();

        internal readonly Dictionary<ToolMode, ModeSpecificData> ModeMap = new Dictionary<ToolMode, ModeSpecificData>();

        internal readonly Dictionary<string, IMyModelDummy> Dummies = new Dictionary<string, IMyModelDummy>();
        internal readonly Dictionary<string, MyEntitySubpart> Subparts = new Dictionary<string, MyEntitySubpart>();
        internal readonly Dictionary<IMyModelDummy, MyEntity> DummyMap = new Dictionary<IMyModelDummy, MyEntity>();

        internal readonly ConcurrentCachingList<MyTuple<MyOrientedBoundingBoxD, Color>> DrawBoxes = new ConcurrentCachingList<MyTuple<MyOrientedBoundingBoxD, Color>>();
        internal readonly List<Effects> ActiveEffects = new List<Effects>();
        internal readonly List<Action<int, bool>> EventMonitors = new List<Action<int, bool>>();
        /// <summary>Programmable blocks that registered for this tool's events (API.APIBackend.PbInit)</summary>
        internal readonly List<API.PbClient> PbClients = new List<API.PbClient>();
        internal readonly HashSet<ulong> ReplicatedClients = new HashSet<ulong>();
        /// <summary>Client: the server's state of this tool has arrived (until then the request is sent again)</summary>
        internal bool StateReceived;
        /// <summary>Client: the tick it last asked the server for this tool's state</summary>
        internal int LastReplicateAsk = LongAgo;
        internal readonly BlockCache WorkSet = new BlockCache();
        internal readonly List<IMySlimBlock> CacheLayer = new List<IMySlimBlock>();
        internal readonly HashSet<IMySlimBlock> Processed = new HashSet<IMySlimBlock>();
        internal readonly Dictionary<IMyCubeGrid, bool> GridActionAllowed = new Dictionary<IMyCubeGrid, bool>();

        internal readonly HashSet<string> FailedPushes = new HashSet<string>();

        /// <summary>
        /// Work slots taken from the session's scheduler, by interval; given back on close.
        /// </summary>
        private readonly Dictionary<int, int> _tickSlots = new Dictionary<int, int>();

        /// <summary>
        /// The ticks between work passes for the mode in use (its definition times the admin rate), and this tool's slot in
        /// that cycle from the tick scheduler. Worked out again when the mode, the definition or the rates change.
        /// </summary>
        internal int WorkInterval = 1;
        internal int WorkSlot;
        private int _rateVersion = -1;
        private ToolMode _rateMode;
        private ToolDefinition _rateDef;

        internal int SyncWorkInterval(ModeSpecificData modeData)
        {
            var def = modeData.Definition;
            var rates = Session.Rates;
            if (_rateVersion == rates.Version && _rateMode == Mode && _rateDef == def)
                return WorkInterval;

            _rateVersion = rates.Version;
            _rateMode = Mode;
            _rateDef = def;

            var interval = rates.Interval(def.UpdateInterval, Mode);
            if (interval != WorkInterval || !_tickSlots.ContainsKey(interval))
            {
                // Only the slot in use is held, so the scheduler counts this tool once
                foreach (var slot in _tickSlots)
                    Session.Scheduler.Release(slot.Key, slot.Value);
                _tickSlots.Clear();

                var workSlot = Session.Scheduler.Take(interval);
                _tickSlots[interval] = workSlot;
                WorkSlot = workSlot;
                WorkInterval = interval;
            }
            return WorkInterval;
        }

        internal readonly bool IsBlock;
        internal readonly bool HasTargetControls;

        internal bool Enabled = true;
        internal bool Functional = true;
        internal bool Powered = true;
        internal bool FullInit;
        internal bool Dirty;
        internal bool TargetsDirty;
        internal bool AvActive;
        internal bool UpdatePower;
        internal bool LastPushSucceeded = true;
        internal bool Broken;
        internal bool Closed;

        /// <summary>
        /// Set by events (enabled, functional, power, grid, effects) so an idle tool is updated on the next tick.
        /// </summary>
        internal bool Wake = true;
        internal bool EffectsVisible;
        internal float LastRequiredInput = -1f;
        internal readonly RayCaster Ray = new RayCaster();

        internal bool Draw;
        internal bool _trackTargets;
        internal bool TrackTargets
        {
            get { return _trackTargets; }
            set
            {
                // A change while the saved value waits counts even when it matches the value now: the saved one must not undo it
                if (_savedSwitches)
                    _trackTargetsChanged = true;
                if (_trackTargets == value)
                    return;

                _trackTargets = value;

                // A tool that is on or shooting already has its On state. Tracking alone holds it only while the block works
                // (UpdateAvState brings it back with power and Enabled), and its Firing state follows the aim
                if (!_activated && !GunBase.Shooting)
                {
                    if (!value)
                        UpdateAvState(Trigger.Activated, false);
                    else if (TrackingActive && (!IsBlock || Functional && Powered && Enabled))
                        UpdateAvState(Trigger.Activated, true);
                }
                if (!value)
                {
                    //WasHitting = false;
                    UpdateHitInfo(false);
                }
            }
        }
        internal bool UseWorkColour;
        internal bool EmitterWarned;

        internal bool Working;
        /// <summary>The last tick the tool did work (Working is cleared at the end of each work tick or drill job)</summary>
        internal int LastWorkTick = LongAgo;
        internal bool WasHitting;

        internal readonly Hit HitInfo = new Hit();
        internal MyStringHash HitMaterial = MyStringHash.GetOrCompute("Metal");

        internal int CompTick10;
        internal int CompTick20;
        internal int CompTick60;
        internal int CompTick120;
        internal int LastPushTick;
        internal int LastPartsPushTick;
        internal bool PushedWhileFull;
        /// <summary>A part to pull did not fit this pass: the welder counts as full for its push</summary>
        internal bool PartsFull;
        private readonly Dictionary<string, int> _blockParts = new Dictionary<string, int>();

        /// <summary>True when one more of this part fits the tool's inventory; when not, the tool counts as full</summary>
        internal bool Fits(MyDefinitionId defId)
        {
            if (Inventory.ComputeAmountThatFits(defId) >= 1)
                return true;
            PartsFull = true;
            return false;
        }
        private readonly Dictionary<string, int> _neededParts = new Dictionary<string, int>();
        private readonly HashSet<IMySlimBlock> _neededSeen = new HashSet<IMySlimBlock>();
        internal int ActiveThreads;
        internal int BrokenTick;
        /// <summary>A tick long ago, far enough from int.MinValue that Tick minus it cannot overflow in any uptime.</summary>
        internal const int LongAgo = -1000000;

        internal int SafeZoneCheckTick = LongAgo;
        internal bool SafeZoneAllowed = true;
        internal int LastWorldVectorCalcTick;
        internal int LastGridsTaskTick;
        /// <summary>The mode the running block scan was started in: its grids were picked for that mode only.</summary>
        internal ToolMode GridsTaskMode;

        internal volatile bool CallbackComplete = true;
        internal volatile int MaxLayer;

        internal uint WorkColourPacked;
        internal Vector3 WorkColour;

        internal bool _activated;
        private bool _savedSwitches;
        private bool _savedActivated;
        private bool _savedTrackTargets;
        /// <summary>On, or Track targets, was set after the tool was added: that saved value no longer applies.</summary>
        private bool _activatedChanged;
        private bool _trackTargetsChanged;

        internal bool Activated
        {
            get { return _activated; }
            set { SetActivated(value, false); }
        }

        /// <summary>
        /// Turns the tool on or off. Only a working tool can be turned on, unless force is set:
        /// clients apply the server's value as it is, since their own power and enabled state can lag behind.
        /// </summary>
        internal void SetActivated(bool value, bool force)
        {
            // An Off while the saved On waits counts even though the tool is still off: the saved On must not undo it
            if (_savedSwitches && (!value || force))
                _activatedChanged = true;
            if (_activated == value)
                return;

            if (value && !force && !(Functional && Powered && Enabled))
                return;

            Wake = true;
            _activated = value;
            if (_savedSwitches)
                _activatedChanged = true;

            // A client taking the server's On while its copy of the block does not work yet: the On effects come with
            // function, power and Enabled (UpdateAvState), as for a saved On
            if (value && IsBlock && !(Functional && Powered && Enabled))
                return;

            UpdateAvState(Trigger.Activated, value);
            if (!value)
            {
                //WasHitting = false;
                Working = false; // a pass set it after the last tick that checked; an idle tool draws idle power
                UpdateHitInfo(false);
                ClearWorkCache();
                Ray.Clear();
            }
        }

        /// <summary>Track targets is on and the current mode is a working turret.</summary>
        internal bool TrackingActive
        {
            get
            {
                if (!_trackTargets)
                    return false;
                ModeSpecificData data;
                return ModeMap.TryGetValue(Mode, out data) && data.Definition.IsTurret && data.Turret != null && data.Turret.IsValid;
            }
        }

        /// <summary>
        /// The On and Track targets values to save or send: a saved value that waits for the first setup and that nobody changed counts.
        /// </summary>
        internal bool SyncActivated => _savedSwitches && !_activatedChanged ? _savedActivated : _activated;
        internal bool SyncTrackTargets => _savedSwitches && !_trackTargetsChanged ? _savedTrackTargets : _trackTargets;

        /// <summary>
        /// Client: applies the server's full state for this tool (sent when the tool streams in to this client).
        /// </summary>
        internal void ApplyServerState(ToolRepo repo)
        {
            var mode = (ToolMode)repo.Mode;
            if (IsValidMode(mode))
                SetMode(mode);
            var action = (ToolAction)repo.Action;
            if (IsValidAction(Mode, action))
                Action = action;

            SetActivated(repo.Activated, true);
            Draw = repo.Draw;
            Targets = (TargetTypes)(repo.Targets & (int)TargetTypes.All);
            UseWorkColour = repo.UseWorkColour;
            WorkColour = repo.WorkColour;
            WorkColourPacked = WorkColour.PackHSVToUint();
            TrackTargets = repo.TrackTargets;
            TargetsDirty = true;
            Wake = true;
            RefreshTerminal();
        }

        internal ToolComp(ToolSession session, MyEntity tool, List<ToolDefinition> defs)
        {
            Session = session;
            ToolEntity = tool;
            BlockTool = tool as IMyConveyorSorter;
            HandTool = tool as IMyHandheldGunObject<MyDeviceBase>;
            GunBase = new CoreGun(this);

            var debug = false;
            foreach (var def in defs)
            {
                var data = new ModeSpecificData(def);

                foreach (var mode in def.ToolModes)
                {
                    ModeMap[mode] = data;
                }

                HasTargetControls |= def.ShowTargetControls ?? (def.IsTurret || def.EffectSphere.Radius >= 50);
                debug |= def.Debug;
            }

            Mode = ModeMap.Keys.FirstOrDefault();
            // Saved settings now, before anything can change them: read later, they would undo a change made in between
            ReadSavedSettings();

            CompTick10 = (int)(ToolEntity.EntityId % 10);
            CompTick20 = (int)(ToolEntity.EntityId % 20);
            CompTick60 = Session.Scheduler.Take(60);
            CompTick120 = (int)(ToolEntity.EntityId % 120);

            if (!MyAPIGateway.Session.IsServer)
            {
                LastReplicateAsk = Session.Tick;
                Session.Networking.SendPacketToServer(new ReplicationPacket { EntityId = ToolEntity.EntityId, Add = true, PacketType = (byte)PacketType.Replicate });
            }

            IsBlock = BlockTool != null;
            if (!IsBlock)
            {
                Parent = MyEntities.GetEntityById(HandTool.OwnerId);
                if (Parent == null)
                {
                    Session.Logs.WriteLine("Hand tool owner null on init");
                    return;
                }

                Inventory = Parent.GetInventory(0);
                if (Inventory == null)
                    Session.Logs.WriteLine("Hand tool owner inventory null on init");

                Draw = debug;

                return;
            }
            Inventory = (MyInventory)ToolEntity.GetInventoryBase();
            Parent = Grid = BlockTool.CubeGrid as MyCubeGrid;
            Session.GridMap.TryGetValue(BlockTool.CubeGrid, out GridComp);

            BlockTool.EnabledChanged += EnabledChanged;
            BlockTool.IsWorkingChanged += IsWorkingChanged;

            Enabled = BlockTool.Enabled;
            Functional = BlockTool.IsFunctional;

            SinkInit();
            SubscribeSink();

            if (!Session.IsDedicated)
            {
                GetShowInToolbarSwitch();
                BlockTool.AppendingCustomInfo += AppendingCustomData;
                RefreshTerminal();
            }
        }

        internal void FunctionalInit()
        {
            FullInit = true;

            var hasSound = false;
            foreach (var item in ModeMap)
            {
                var data = item.Value;
                if (data.FullInit)
                    continue;

                data.FullInit = true;
                var def = data.Definition;

                var effectsMap = data.EffectsMap;
                foreach (var pair in def.EventEffectDefs)
                {
                    var trigger = pair.Key;
                    var effectLists = pair.Value;

                    var effects = new Effects(effectLists.Item1, effectLists.Item2, effectLists.Item3, effectLists.Item4, this);
                    effectsMap[trigger] = effects;

                    hasSound |= effects.HasSound;
                }

                if (!def.IsTurret)
                    continue;

                foreach (var other in ModeMap.Values)
                {
                    if (other.Turret?.Part1 == null)
                        continue;

                    var same = true;
                    foreach (var subpart in def.Turret.Subparts)
                    {
                        // Shared only when the parts also turn about the same axis: UseMode swaps limits, not the axis
                        var isPart1 = subpart.Name == other.Turret.Part1.Definition.Name && subpart.RotationAxis == other.Turret.Part1.Definition.RotationAxis;
                        var isPart2 = other.Turret.HasTwoParts && subpart.Name == other.Turret.Part2.Definition.Name
                            && subpart.RotationAxis == other.Turret.Part2.Definition.RotationAxis;
                        if (!isPart1 && !isPart2)
                        {
                            same = false;
                            break;
                        }
                    }
                    // ... and names all of the turret's parts (UseMode gives each part this mode's limits)
                    if (same && def.Turret.Subparts.Count != (other.Turret.HasTwoParts ? 2 : 1))
                        same = false;
                    if (same)
                    {
                        data.Turret = other.Turret;
                        break;
                    }
                }

                if (data.Turret == null)
                {
                    data.Turret = new TurretComp(def, this);
                }
            }

            LoadModels(true);

            if (hasSound)
                SoundEmitter = new MyEntity3DSoundEmitter(ToolEntity);

            UpdateAvState(Trigger.Functional, true);
            ApplySavedSwitches();
        }

        internal void LoadModels(bool init = false)
        {
            GetDummiesAndSubpartsRecursive(ToolEntity);

            var functional = !IsBlock || BlockTool.IsFunctional;
            foreach (var entity in Subparts.Values)
            {
                entity.OnClose -= OnSubpartClose;
                entity.OnClose += OnSubpartClose;
                entity.NeedsWorldMatrix = true;
            }
            ToolEntity.NeedsWorldMatrix = true;

            foreach (var mode in ModeMap.Values)
            {
                mode.UpdateModelData(this, init);
            }
            // Every part is back in its model pose: the current mode's turret is the one that turns them from here (SetMode)
            ModeSpecificData current;
            _lastTurret = ModeMap.TryGetValue(Mode, out current) ? current.Turret : null;

            Dirty = false;
            Subparts.Clear();
            Dummies.Clear();
            DummyMap.Clear();
        }

        private void OnSubpartClose(MyEntity entity)
        {
            Dirty = true;
            Wake = true;
        }

        private void GetDummiesAndSubpartsRecursive(MyEntity entity)
        {
            var model = ((IMyEntity)entity).Model;
            if (model == null)
            {
                Session.Logs.WriteLine($"Model for {Logs.Clean(BlockTool?.DisplayNameText ?? HandTool.DefinitionId.SubtypeName)} was null!");
                return;
            }

            try
            {
                model.GetDummies(Dummies);
            }
            catch (Exception ex)
            {
                var modelName = model.AssetName;
                if (!string.IsNullOrEmpty(modelName))
                {
                    var lastSlash = modelName.LastIndexOf('\\');
                    Session.Logs.WriteLine($"Failed to get dummies from {modelName.Substring(lastSlash + 1)} - probably a duplicate empty name in another scene!");
                }
                Session.Logs.LogException(ex);
            }

            foreach (var dummy in Dummies.Values)
            {
                if (dummy == null)
                {
                    Session.Logs.WriteLine("Somehow, a dummy was null...");
                    continue;
                }

                if (DummyMap.ContainsKey(dummy))
                    continue;

                DummyMap.Add(dummy, entity);
            }

            var subparts = entity.Subparts;
            if (subparts == null || subparts.Count == 0)
                return;

            foreach (var item in subparts)
            {
                var subpart = item.Value;
                if (subpart == null)
                {
                    Session.Logs.WriteLine("Somehow, a subpart was null...");
                    continue;
                }

                // Two subparts with the same name (at different depths): the first found is used
                if (Subparts.ContainsKey(item.Key))
                    continue;
                Subparts.Add(item.Key, item.Value);

                GetDummiesAndSubpartsRecursive(item.Value);
            }
        }

        /// <summary>
        /// Hand tools can be created before their owner is found; look again.
        /// </summary>
        internal bool ResolveHandToolOwner()
        {
            if (Parent == null)
                Parent = MyEntities.GetEntityById(HandTool.OwnerId);

            if (Parent == null)
                return false;

            if (Inventory == null)
                Inventory = Parent.GetInventory(0);

            return Inventory != null;
        }

        /// <summary>
        /// The block moved to another grid (split, merge) or its grid component was not ready yet.
        /// </summary>
        internal void ChangeGrid()
        {
            var newGrid = (MyCubeGrid)BlockTool.CubeGrid;
            if (newGrid != Grid)
            {
                Grid = newGrid;
                Parent = newGrid;
                ClearWorkCache();
                SafeZoneCheckTick = LongAgo;
            }

            GridComp newGridComp;
            Session.GridMap.TryGetValue(newGrid, out newGridComp);
            if (GridComp != null && GridComp != newGridComp)
                GridComp.RemoveComp(this);

            if (newGridComp != null)
                newGridComp.AddComp(this);
            else
                GridComp = null;
        }

        private void AppendingCustomData(IMyTerminalBlock block, StringBuilder builder)
        {
            var modeData = ModeMap[Mode];
            if (modeData.Turret == null)
                return;

            var turret = modeData.Turret;
            var target = turret.HasTarget ? turret.ActiveTarget.FatBlock?.DisplayNameText ?? turret.ActiveTarget.BlockDefinition.DisplayNameText : "None";

            builder.Append($"Target: {target}\n");
            if (Inventory.VolumeFillFactor > 0.85f)
                builder.Append($"Check Inventory for Jams!\n");
        }

        internal class ModeSpecificData
        {
            internal readonly ToolDefinition Definition;
            internal readonly Dictionary<Trigger, Effects> EffectsMap = new Dictionary<Trigger, Effects>();

            internal TurretComp Turret;
            internal MyEntity MuzzlePart;
            internal IMyModelDummy Muzzle;
            internal MatrixD cachedDummyMatrix;
            internal bool FullInit;
            internal bool HasEmitter;

            internal ModeSpecificData(ToolDefinition def)
            {
                Definition = def;
            }

            internal void UpdateModelData(ToolComp comp, bool init = false)
            {
                if (!init)
                {
                    if (!comp.Session.IsDedicated)
                    {
                        foreach (var effects in EffectsMap.Values)
                        {
                            effects.UpdateModelData(comp);
                        }
                    }
                }

                if (Definition.IsTurret)
                    Turret.UpdateModelData(comp);

                // The definition is shared by every tool of this type, so never change it here.
                // Without an emitter dummy the work origin falls back to the tool centre (see CalculateWorldVectors).
                MyEntity muzzlePart;
                if (!string.IsNullOrEmpty(Definition.EmitterName) && comp.Dummies.TryGetValue(Definition.EmitterName, out Muzzle) && comp.DummyMap.TryGetValue(Muzzle, out muzzlePart))
                {
                    HasEmitter = true;
                    MuzzlePart = muzzlePart;
                    cachedDummyMatrix = MatrixD.Normalize(Muzzle.Matrix);
                    return;
                }

                var needsEmitter = Definition.Location == Location.Emitter || Definition.Location == Location.Hit || Definition.Location == Location.Forward;
                if (HasEmitter || needsEmitter && !comp.EmitterWarned)
                {
                    comp.EmitterWarned = true;
                    comp.Session.Logs.WriteLine($"Emitter '{Definition.EmitterName}' not found on {Logs.Clean(comp.ToolEntity.DisplayName)} - using the tool centre as work origin");
                }

                HasEmitter = false;
                MuzzlePart = null;
                Muzzle = null;
            }
        }

        /// <summary>
        /// Runs the tool's hit ray on the physics worker threads (CastRayParallel) instead of the main thread.
        /// The callback runs on a worker thread: it only stores the result, which the main thread takes on a later tick.
        /// </summary>
        internal class RayCaster
        {
            /// <summary>
            /// Cancelled ray casts never call back: after this many ticks a new request is allowed anyway.
            /// </summary>
            private const int PendingTimeoutTicks = 10;

            private readonly Action<IHitInfo> _onResult;
            private readonly object _lock = new object();
            private bool _pending;
            private bool _ready;
            private bool _dropNext;
            private IHitInfo _result;
            private int _requestTick;

            internal IHitInfo Last;

            /// <summary>
            /// Read once, on the main thread, when the result is taken.
            /// </summary>
            internal IMyEntity LastEntity;
            internal MyStringHash LastMaterial;
            internal int LastTick = LongAgo;

            internal RayCaster()
            {
                _onResult = OnResult;
            }

            /// <summary>
            /// Physics worker thread. The lock makes the hand-over to the main thread whole: no result is lost or torn.
            /// </summary>
            private void OnResult(IHitInfo hit)
            {
                lock (_lock)
                {
                    _pending = false;
                    if (_dropNext)
                    {
                        _dropNext = false;
                        return;
                    }
                    _result = hit;
                    _ready = true;
                }
            }

            internal void Request(ref Vector3D from, ref Vector3D to, int tick)
            {
                lock (_lock)
                {
                    if (_pending && tick - _requestTick < PendingTimeoutTicks)
                        return;

                    _pending = true;
                    _requestTick = tick;
                    _dropNext = false; // a request that timed out never calls back; this one is wanted
                }
                MyAPIGateway.Physics.CastRayParallel(ref from, ref to, 0, _onResult);
            }

            internal bool TryTake(out IHitInfo hit)
            {
                lock (_lock)
                {
                    if (!_ready)
                    {
                        hit = null;
                        return false;
                    }

                    hit = _result;
                    _result = null;
                    _ready = false;
                    return true;
                }
            }

            /// <summary>
            /// Drops the last result, so no reference to a hit body or entity is kept.
            /// </summary>
            internal void Clear()
            {
                Last = null;
                LastEntity = null;
                LastTick = LongAgo;
                lock (_lock)
                {
                    // A result waiting to be taken, or one still on its way, belongs to before the stop: it is not used
                    _ready = false;
                    _result = null;
                    _dropNext = _pending;
                }
            }
        }

        internal struct PositionData
        {
            internal int Index;
            internal float Distance;
            internal float Distance2;
            internal bool Contained;
            internal Vector3D Position;
            internal StorageInfo StorageInfo;

            public PositionData(int index, float distance, StorageInfo info) : this()
            {
                Index = index;
                Distance = distance;
                StorageInfo = info;
            }

            public PositionData(int index, float distance, float distance2) : this()
            {
                Index = index;
                Distance = distance;
                Distance2 = distance2;
            }

            public PositionData(int index, float distance, float distance2, StorageInfo info) : this()
            {
                Index = index;
                Distance = distance;
                Distance2 = distance2;
                StorageInfo = info;
            }

            public PositionData(int index, float distance, Vector3D position, bool contained) : this()
            {
                Index = index;
                Distance = distance;
                Position = position;
                Contained = contained;
            }
        }

        internal class StorageInfo
        {
            internal Vector3I Min;
            internal Vector3I Max;
            internal bool Dirty;

            public StorageInfo(Vector3I min, Vector3I max, bool dirty = false)
            {
                Min = min;
                Max = max;
                Dirty = dirty;
            }
        }

        internal enum ToolMode
        {
            Drill = 4,
            Weld = 8,
            Grind = 16,
        }

        internal enum ToolAction
        {
            Primary = 0,
            Secondary = 1,
            Tertiary = 2,
        }

        [Flags]
        internal enum TargetTypes : byte
        {
            None = 0,
            Own = 1,
            Friendly = 2,
            Neutral = 4,
            Hostile = 8,
            All = 15,
        }

        internal class Hit
        {
            internal Vector3D Position;
            internal MyStringHash Material;
            internal bool IsValid;
        }

        internal void UpdateHitInfo(bool valid, Vector3D? pos = null, MyStringHash? material = null)
        {
            if (valid)
            {
                HitInfo.Position = pos.Value;
                HitInfo.Material = material.Value;

                if (HitInfo.IsValid)
                    return;

                UpdateAvState(Trigger.RayHit, true);
                HitInfo.IsValid = true;
                return;
            }

            if (!HitInfo.IsValid)
                return;

            UpdateAvState(Trigger.RayHit, false);
            HitInfo.IsValid = false;
        }

        internal TargetTypes GetRelationToPlayer(long playerId, IMyFaction toolFaction)
        {
            var ownerId = IsBlock ? BlockTool.OwnerId : HandTool.OwnerIdentityId;
            if (ownerId == playerId)
            {
                return TargetTypes.Own;
            }

            if (ownerId == 0 || playerId == 0)
            {
                return TargetTypes.Neutral;
            }

            if (toolFaction == null)
            {
                return TargetTypes.Hostile;
            }

            var targetFaction = MyAPIGateway.Session.Factions.TryGetPlayerFaction(playerId);
            if (targetFaction == null)
            {
                return TargetTypes.Hostile;
            }

            if (toolFaction == targetFaction)
            {
                return TargetTypes.Friendly;
            }

            var factionRelation = MyAPIGateway.Session.Factions.GetRelationBetweenFactions(toolFaction.FactionId, targetFaction.FactionId);
            if (factionRelation == MyRelationsBetweenFactions.Enemies)
            {
                return TargetTypes.Hostile;
            }

            if (factionRelation == MyRelationsBetweenFactions.Friends)
            {
                return TargetTypes.Friendly;
            }

            return TargetTypes.Neutral;
        }

        /// <summary>The turret that last turned this tool's subparts (SetMode)</summary>
        private TurretComp _lastTurret;

        internal void SetMode(ToolMode newMode)
        {
            BeginNotes();
            try
            {
                SetModeCore(newMode);
            }
            finally
            {
                EndNotes();
            }
        }

        private void SetModeCore(ToolMode newMode)
        {
            Wake = true;
            var wasTracking = TrackingActive;
            ModeSpecificData oldData;
            ModeSpecificData newData;
            if (!ModeMap.TryGetValue(Mode, out oldData) || !ModeMap.TryGetValue(newMode, out newData))
                return;

            if (Mode != newMode)
            {
                ClearWorkCache();
                // Targets were picked for the old mode (a weld target can be a projected block)
                oldData.Turret?.ClearTargets();
                if (newData.Turret != oldData.Turret)
                    newData.Turret?.ClearTargets();
                SafeZoneCheckTick = LongAgo; // the zone check is per action: ask again for the new mode
            }

            var modeChanged = Mode != newMode;
            Mode = newMode;
            if (!IsValidAction(newMode, Action))
                Action = newData.Definition.ToolActions[0];
            if (modeChanged && IsBlock)
                RefreshTerminal(); // the action list and the turret controls depend on the mode

            if (oldData == newData)
                return;

            // Another turret takes over subparts the last one to turn them may have left turned (also across modes with no
            // turret between them): both start from the model pose
            if (newData.Turret != null && _lastTurret != null && _lastTurret != newData.Turret)
            {
                _lastTurret.ResetParts();
                newData.Turret.ResetParts();
            }
            if (newData.Turret != null)
                _lastTurret = newData.Turret;

            // Listeners hear of the states that hold now: the new definition's events they had not heard of begin, the old
            // definition's events the new one lacks end (each event they hear of comes in begin/end pairs)
            foreach (var t in Session.Triggers)
            {
                if (t == 0 || (_activeTriggers & TriggerBit(t)) == 0)
                    continue;
                var inOld = oldData.EffectsMap.ContainsKey(t);
                var inNew = newData.EffectsMap.ContainsKey(t);
                if (inOld != inNew)
                    NotifyListeners(t, inNew);
            }

            foreach (var effects in oldData.EffectsMap.Values)
            {
                effects.Expired = effects.Active;
            }

            foreach (var map in newData.EffectsMap)
            {
                var trigger = map.Key;
                // Only triggers that were added themselves: State's bits overlap (Firing holds the On and click bits, a click
                // adds Firing), and AvState holds only the old definition's event flags
                if ((_activeTriggers & TriggerBit(trigger)) == 0)
                    continue;

                var effects = map.Value;
                if (!effects.Active)
                {
                    ActiveEffects.Add(effects);
                    effects.Active = true;
                    continue;
                }

                if (effects.Expired)
                {
                    effects.Expired = false;
                    effects.SoundStopped = false;
                    effects.Restart = true;
                }
            }

            // The effects gate (UpdateTool) reads AvState: the active triggers with the new definition's event flags
            AvState = 0;
            foreach (var t in Session.Triggers)
                if (t != 0 && (_activeTriggers & TriggerBit(t)) != 0 && (t & newData.Definition.EventFlags) != 0)
                    AvState |= t;

            // Track targets holds the On state only in a turret mode: moving into or out of one moves the state
            var tracking = TrackingActive;
            if (tracking != wasTracking && !_activated && !GunBase.Shooting)
            {
                if (!tracking)
                    UpdateAvState(Trigger.Activated, false);
                else if (!IsBlock || Functional && Powered && Enabled)
                    UpdateAvState(Trigger.Activated, true);
            }
            // A new turret starts without aim: Firing from the old one's aim goes (the On state stays)
            else if (tracking && !_activated && !GunBase.Shooting && (State & Trigger.Firing) == Trigger.Firing && !TurretAimed)
                UpdateAvState(Trigger.LeftClick, false);
        }

        /// <summary>
        /// Other mods' callbacks and scripts hear that a state began or ended. An error in one callback must not stop this tool
        /// or reach the game's event. They are called from a copy of the list: a callback may unregister itself or another.
        /// </summary>
        private void NotifyListeners(Trigger flag, bool add)
        {
            if (EventMonitors.Count == 0 && PbClients.Count == 0)
                return;
            _notes.Add(new Note { Flag = flag, Add = add });
            if (_noteDepth == 0)
                FlushNotes();
        }

        private struct Note
        {
            internal Trigger Flag;
            internal bool Add;
        }

        private readonly List<Note> _notes = new List<Note>();
        private const int MaxNotesPerFlush = 256;
        private int _noteDepth;
        private bool _flushingNotes;

        private void BeginNotes() => _noteDepth++;

        private void EndNotes()
        {
            if (--_noteDepth == 0)
                FlushNotes();
        }

        /// <summary>
        /// Tells the listeners, oldest first. A callback that changes the tool adds its own notes to the end of the list, and they
        /// are told in this same pass.
        /// </summary>
        private void FlushNotes()
        {
            if (_flushingNotes || _notes.Count == 0)
                return;
            _flushingNotes = true;
            try
            {
                for (int n = 0; n < _notes.Count; n++)
                {
                    // A callback that keeps undoing its own change would add notes for ever: told no further
                    if (n >= MaxNotesPerFlush)
                    {
                        Session.Logs.WriteLine($"Tool {ToolEntity.EntityId}: event callbacks kept changing the tool; {_notes.Count - n} further event(s) not told");
                        break;
                    }
                    var note = _notes[n];
                    if (EventMonitors.Count > 0)
                    {
                        var monitors = EventMonitors.ToArray();
                        for (int i = 0; i < monitors.Length; i++)
                        {
                            try
                            {
                                monitors[i].Invoke((int)note.Flag, note.Add);
                            }
                            catch (Exception ex)
                            {
                                Session.Logs.LogException(ex);
                            }
                        }
                    }
                    for (int i = 0; i < PbClients.Count; i++)
                        Session.API.QueuePbEvent(PbClients[i], this, (int)note.Flag, note.Add);
                }
            }
            finally
            {
                _notes.Clear();
                _flushingNotes = false;
            }
        }

        /// <summary>The triggers added and not removed since, one bit each (TriggerBit): State's bits overlap.</summary>
        private int _activeTriggers;

        private static int TriggerBit(Trigger t)
        {
            switch (t)
            {
                case Trigger.Functional: return 1 << 0;
                case Trigger.Powered: return 1 << 1;
                case Trigger.Enabled: return 1 << 2;
                case Trigger.Activated: return 1 << 3;
                case Trigger.LeftClick: return 1 << 4;
                case Trigger.RightClick: return 1 << 5;
                case Trigger.Click: return 1 << 6;
                case Trigger.Firing: return 1 << 7;
                case Trigger.Hit: return 1 << 8;
                case Trigger.RayHit: return 1 << 9;
                default: return 0;
            }
        }

        /// <summary>The current mode's turret has a target and points at it.</summary>
        private bool TurretAimed
        {
            get
            {
                ModeSpecificData data;
                var turret = ModeMap.TryGetValue(Mode, out data) ? data.Turret : null;
                return turret != null && turret.HasTarget && turret.Aligned;
            }
        }

        internal void UpdateAvState(Trigger state, bool add)
        {
            Wake = true;
            // Before the first setup there are no effects to run; FunctionalInit adds the states that hold then
            if (!FullInit)
                return;
            // Listeners are told once the whole change is done (a callback that changes the tool then sees a settled state)
            BeginNotes();
            try
            {
                UpdateAvStateCore(state, add);
            }
            finally
            {
                EndNotes();
            }
        }

        private void UpdateAvStateCore(Trigger state, bool add)
        {
            //Session.Logs.WriteLine($"UpdateAvState() {state} {add} {force}");
            var data = ModeMap[Mode];

            // A tool that is still on or shooting keeps its On and Firing states. A turret that only tracks (not on, not
            // shooting) holds its On state while the block works, and its Firing state follows its aim (SessionLogic.UpdateTurret)
            var tracking = TrackingActive;
            var trackOnly = tracking && !_activated && !GunBase.Shooting;
            // (the aim counts only while the block works: its turret is not updated while it is down, so the flag can be stale)
            var aimed = trackOnly && TurretAimed && (!IsBlock || Functional && Powered && Enabled);
            // (an aimed tracking turret keeps firing too: the player letting go of fire, or switching it Off, changes nothing)
            var keepFiring = !add && (state & Trigger.Firing) > 0 && (_activated || GunBase.Shooting || trackOnly && aimed);
            // Kept only by the turret's aim: the player's click states still end (the turret's Firing bits are put back below)
            var clickEnds = keepFiring && !_activated && !GunBase.Shooting && (state == Trigger.LeftClick || state == Trigger.RightClick);

            foreach (var flag in Session.Triggers)
            {
                if (add && (flag & state) == 0)
                    continue;

                // (an aimed tracking turret's let-go ends all the player's click states, LeftClick, RightClick and Click)
                var clickFlag = clickEnds && flag >= Trigger.LeftClick && flag < Trigger.Firing;
                if (flag < state && !clickFlag)
                    continue;
                if (keepFiring && !clickFlag)
                    continue;

                if (trackOnly && state == Trigger.Activated)
                {
                    if (!add && flag == Trigger.Activated)
                        continue;
                    if (add && flag == Trigger.Firing && !aimed)
                        continue;
                }

                var was = (_activeTriggers & TriggerBit(flag)) != 0;
                if (add) State |= flag;
                else State &= ~flag;
                if (add) _activeTriggers |= TriggerBit(flag);
                else _activeTriggers &= ~TriggerBit(flag);

                if ((flag & data.Definition.EventFlags) == 0)
                    continue;

                if (add) AvState |= flag;
                else AvState &= ~flag;

                // Other mods' callbacks and scripts hear of each state that began or ended, once, and only of the states the
                // definition has events for (Click and Firing share bits with others: the test on EventFlags alone is not enough)
                if (was != add && data.EffectsMap.ContainsKey(flag))
                    NotifyListeners(flag, add);

                UpdateEffects(flag, add);

                if (!add) // maybe remove this later :|
                {
                    if (flag == Trigger.Hit) WasHitting = false;
                    if (flag == Trigger.RayHit) HitInfo.IsValid = false;
                }
            }

            // The click states' bits are part of Firing's: an aimed tracking turret still fires, and is On
            if (clickEnds)
            {
                State |= Trigger.Firing;
                if ((Trigger.Firing & data.Definition.EventFlags) != 0)
                    AvState |= Trigger.Firing;
                if (!IsBlock || Functional && Powered && Enabled)
                    RestoreOn(data);
            }

            // Removing a state clears every state above it, and adding one adds only that one. So when function, power or
            // Enabled comes back, the states above it that still hold come back too, one step at a time
            // (Functional, Powered, Enabled, then On for a tool that is still on or tracking)
            if (add && IsBlock && state < Trigger.Activated && (State & state) != 0)
            {
                if (state == Trigger.Functional && Powered && (State & Trigger.Powered) == 0)
                    UpdateAvState(Trigger.Powered, true);
                else if (state == Trigger.Powered && Enabled && (State & Trigger.Enabled) == 0)
                    UpdateAvState(Trigger.Enabled, true);
                // Fire held through the loss: its click states come back (the game calls Shoot only while it can shoot,
                // and Shoot changes nothing while Shooting is still set)
                else if (state == Trigger.Enabled && GunBase.Shooting && !_activated && Functional && Powered
                    && (State & Trigger.Firing) != Trigger.Firing)
                    UpdateAvState(GunBase.GunAction == ToolAction.Primary ? Trigger.LeftClick : Trigger.RightClick, true);
                else if (state == Trigger.Enabled && (_activated || tracking) && (State & Trigger.Activated) == 0 && Functional && Powered)
                    UpdateAvState(Trigger.Activated, true);
            }

            // Firing includes the On bit: a turret that only tracks is still on when it stops firing or is switched off
            if (!add && (state & Trigger.Firing) > 0 && trackOnly && (State & Trigger.Activated) == 0
                && (!IsBlock || Functional && Powered && Enabled))
            {
                RestoreOn(data);
            }
        }

        /// <summary>
        /// A turret that only tracks is On. The On state usually never ended (Firing holds its bit, and removing Firing cleared it
        /// from State only): then only the bits are put back. When it had ended, it begins: its effects start and listeners hear of it.
        /// </summary>
        private void RestoreOn(ModeSpecificData data)
        {
            var wasOn = (_activeTriggers & TriggerBit(Trigger.Activated)) != 0;
            State |= Trigger.Activated;
            _activeTriggers |= TriggerBit(Trigger.Activated);
            if ((Trigger.Activated & data.Definition.EventFlags) == 0)
                return;
            AvState |= Trigger.Activated;
            if (wasOn)
                return;
            if (data.EffectsMap.ContainsKey(Trigger.Activated))
                NotifyListeners(Trigger.Activated, true);
            UpdateEffects(Trigger.Activated, true);
        }

        internal void UpdateEffects(Trigger state, bool add)
        {
            if (Session.IsDedicated) return; //TEMPORARY!!! or not?

            Effects effects;
            if (!ModeMap[Mode].EffectsMap.TryGetValue(state, out effects))
                return;

            if (!add)
            {
                effects.Expired = effects.Active;
                return;
            }

            if (!effects.Active)
            {
                ActiveEffects.Add(effects);
                effects.Active = true;
                return;
            }

            if (effects.Expired)
            {
                effects.Expired = false;
                effects.SoundStopped = false;
                effects.Restart = true;
            }
        }

        internal bool IsPowered()
        {
            if (Sink == null)
            {
                return Powered = false;
            }

            // Sink.Update() is called by the update loop when the required input changes (see ToolSession.UpdateSinkInput)
            var required = RequiredInput();
            var elec = MyResourceDistributorComponent.ElectricityId;
            var distributor = (MyResourceDistributorComponent)(BlockTool.CubeGrid).ResourceDistributor;
            var isPowered = MyUtils.IsEqual(required, 0f) || Sink.IsPoweredByType(elec) && (Sink.ResourceAvailableByType(elec) >= required || distributor != null && distributor.MaxAvailableResourceByType(elec) >= required);

            return Powered = isPowered;
        }

        private void EnabledChanged(IMyTerminalBlock block)
        {
            Enabled = (block as IMyFunctionalBlock).Enabled;
            Wake = true;

            Sink.Update();
            LastRequiredInput = RequiredInput();
            UpdatePower = true;

            if (!Enabled)
            {
                WasHitting = false;
                UpdateHitInfo(false);
            }

            if (!Powered) return;
            // Switched on while broken or unpowered: Enabled comes back with them, in order (UpdateAvState)
            if (Enabled && (State & Trigger.Powered) == 0) return;

            UpdateAvState(Trigger.Enabled, Enabled);
        }

        private void IsWorkingChanged(IMyCubeBlock block)
        {
            Wake = true;
        }

        private void OnSinkPoweredChanged()
        {
            UpdatePower = true;
            Wake = true;
        }

        private void OnSinkInputChanged(MyDefinitionId resourceTypeId, float oldInput, MyResourceSinkComponent sink)
        {
            UpdatePower = true;
            Wake = true;
        }

        /// <summary>
        /// Idle block tools are only updated once a second, unless something wakes them.
        /// Hand tools are always updated: the owner can start using them at any time.
        /// </summary>
        internal bool NeedsUpdate()
        {
            // Dirty, TargetsDirty and UpdatePower are not here: a tool that cannot act on them yet (not functional,
            // unpowered, disabled) would otherwise run every tick. Dirty and UpdatePower come with Wake; a TargetsDirty
            // set by a filter change is seen within a second (the once-a-second update below), or at once if the tool is on.
            if (!IsBlock || Wake || GunBase.WantsToShoot || GunBase.Shooting)
                return true;

            // On or tracking matters only while the tool can work: power, enabled and function changes set Wake
            if (!(Functional && Enabled && Powered))
                return CompTick60 == Session.TickMod60;
            if (_activated)
                return true;

            // Track targets matters only in a mode with a working turret
            ModeSpecificData modeData;
            if (_trackTargets && ModeMap.TryGetValue(Mode, out modeData) && modeData.Turret != null && modeData.Turret.IsValid)
                return true;

            return CompTick60 == Session.TickMod60;
        }

        /// <summary>
        /// Particles, beams and hit rays for effects are only needed when the camera is near the tool.
        /// </summary>
        internal bool IsEffectRangeVisible(Vector3D camera)
        {
            var limit = IsBlock ? ToolSession.BlockEffectDistanceSqr : ToolSession.HandEffectDistanceSqr;
            return Vector3D.DistanceSquared(camera, ToolEntity.PositionComp.WorldAABB.Center) < limit;
        }

        public override void OnAddedToContainer()
        {
            base.OnAddedToContainer();
        }

        public override void OnAddedToScene()
        {
            base.OnAddedToScene();

            if (!MyAPIGateway.Session.IsServer)
            {
                LastReplicateAsk = Session.Tick;
                Session.Networking.SendPacketToServer(new ReplicationPacket { EntityId = ToolEntity.EntityId, Add = true, PacketType = (byte)PacketType.Replicate });
            }
        }

        public override void OnBeforeRemovedFromContainer()
        {
            base.OnBeforeRemovedFromContainer();

            Close();
        }

        public override bool IsSerialized()
        {
            if (ToolEntity.Storage == null || Repo == null) return false;

            WriteStorage();
            return false;
        }

        private void SinkInit()
        {
            var sinkInfo = new MyResourceSinkInfo()
            {
                MaxRequiredInput = ModeMap[Mode].Definition.ActivePower,
                RequiredInputFunc = RequiredInput,
                ResourceTypeId = MyResourceDistributorComponent.ElectricityId
            };

            Sink = ToolEntity.Components?.Get<MyResourceSinkComponent>();
            if (Sink != null)
            {
                Sink.SetRequiredInputFuncByType(MyResourceDistributorComponent.ElectricityId, RequiredInput);
            }
            else
            {
                Session.Logs.WriteLine("No sink found on init, creating!");
                Sink = new MyResourceSinkComponent();
                Sink.Init(MyStringHash.GetOrCompute("Defense"), sinkInfo);
                ToolEntity.Components.Add(Sink);
            }

            var distributor = (MyResourceDistributorComponent)BlockTool.CubeGrid.ResourceDistributor;
            if (distributor == null)
            {
                Session.Logs.WriteLine("Grid distributor null on sink init!");
                return;
            }

            distributor.AddSink(Sink);
            Sink.Update();
        }

        private void SubscribeSink()
        {
            if (Sink == null)
                return;

            Sink.IsPoweredChanged += OnSinkPoweredChanged;
            Sink.CurrentInputChanged += OnSinkInputChanged;
        }

        internal float RequiredInput()
        {
            if (!Functional || !Enabled)
                return 0f;

            if (_activated || Working || GunBase.WantsToShoot)
                return ModeMap[Mode].Definition.ActivePower;

            return ModeMap[Mode].Definition.IdlePower;
        }

        internal void OnDrillComplete(WorkData data)
        {
            var session = Session;
            var drillData = data as DrillData;
            try
            {
                if (drillData?.Voxel?.Storage == null)
                {
                    Session.Logs.WriteLine($"Null reference in OnDrillComplete - DrillData null: {drillData == null} - Voxel null: {drillData?.Voxel == null}");
                }
                else
                {
                    var storageDatas = drillData.StorageDatas;
                    for (int i = storageDatas.Count - 1; i >= 0; i--)
                    {
                        var info = storageDatas[i];
                        if (!info.Dirty)
                            continue;

                        drillData.Voxel.Storage.NotifyRangeChanged(ref info.Min, ref info.Max, MyStorageDataTypeFlags.ContentAndMaterial);
                    }
                }
            }
            catch (Exception ex)
            {
                Session.Logs.LogException(ex);
            }
            finally
            {
                try
                {
                    if (drillData != null)
                    {
                        session.OnDrillFinished(drillData);

                        if (!Closed)
                        {
                            foreach (var pair in drillData.Yields)
                                AddYield(pair.Key, pair.Value);
                        }
                        drillData.Clean();
                        session.DrillDataPool.Push(drillData);
                    }
                }
                catch (Exception ex)
                {
                    Session.Logs.LogException(ex);
                }

                ActiveThreads--;
                if (ActiveThreads <= 0)
                {
                    try
                    {
                        // As UpdateHitState: a tracking turret works while aimed at its target, without being On
                        var isHitting = Functional && Powered && Enabled && Working
                            && (_activated || GunBase.Shooting || !IsBlock && HandTool.IsShooting || TrackingActive && TurretAimed);
                        if (!Closed && isHitting != WasHitting) // a closed tool tells its listeners nothing more
                        {
                            UpdateAvState(Trigger.Hit, isHitting);
                            WasHitting = isHitting;
                        }
                    }
                    catch (Exception ex)
                    {
                        Session.Logs.LogException(ex);
                    }
                    finally
                    {
                        if (Working)
                            LastWorkTick = Session.Tick;
                        Working = false;
                    }
                }
            }
        }

        internal const int PushRetryTicks = 300;
        internal const int PullRetryTicks = 60;

        /// <summary>
        /// Conveyor pulls that found nothing are remembered per tool for a while (tools on one grid can sit on different
        /// conveyor networks, and the game's first pull on a new route returns nothing while it works the route out).
        /// </summary>
        private readonly Dictionary<string, int> _failedPulls = new Dictionary<string, int>();

        internal bool IsPullFailed(string subtype)
        {
            int retryTick;
            return _failedPulls.TryGetValue(subtype, out retryTick) && retryTick > Session.Tick;
        }

        internal void MarkPullFailed(string subtype)
        {
            _failedPulls[subtype] = Session.Tick + PullRetryTicks;
        }

        /// <summary>
        /// Empties the scan layers but keeps the lists for the next scan.
        /// </summary>
        internal void ClearHitBlockLayers()
        {
            foreach (var layer in HitBlockLayers.Values)
                layer.Clear();

            MaxLayer = 0;
        }

        internal void AddYield(string ore, float amount)
        {
            // A block tool whose output is blocked holds at most one inventory's worth of ore. Drilling goes on, so every
            // machine still cuts the same voxels; ore beyond that is lost, as vanilla drills lose ore when full.
            if (IsBlock && Inventory != null)
            {
                var held = 0f;
                foreach (var value in Yields.Values)
                    held += value;

                var room = (float)Inventory.MaxVolume - held;
                if (room <= 0f)
                    return;

                if (amount > room)
                    amount = room;
            }

            float current;
            Yields.TryGetValue(ore, out current);
            Yields[ore] = current + amount;
        }

        internal const int PartsPushTicks = 60;

        /// <summary>
        /// Server, a block welder, at the end of a weld pass while the scan's blocks are still held: pushes out the parts that no
        /// block in range needs, once a second and as soon as the welder is full. A tool's inventory only sends (conveyor sorter),
        /// so pushed parts never land in another tool. When no scan ran (the remembered blocks were enough), the blocks held are
        /// only some of those in range: it pushes only when the welder is full.
        /// </summary>
        internal void PushUnneededParts(bool scanned)
        {
            if (Inventory == null || Grid == null)
                return;

            var full = PartsFull || Inventory.CargoPercentage >= 0.999f;
            PartsFull = false;
            if (!full)
                PushedWhileFull = false;
            if (!scanned && !full)
                return;

            var tick = Session.Tick;
            if (tick - LastPartsPushTick < PartsPushTicks && !(full && !PushedWhileFull))
                return;

            LastPartsPushTick = tick;
            if (full)
                PushedWhileFull = true;
            if (Inventory.Empty())
                return;

            _neededParts.Clear();
            _neededSeen.Clear();
            CountNeededParts(CacheLayer);
            foreach (var layer in HitBlockLayers.Values)
                CountNeededParts(layer);
            _neededSeen.Clear();

            _tmpItems.Clear();
            _tmpItems.AddRange(Inventory.GetItems());
            for (int i = 0; i < _tmpItems.Count; i++)
            {
                var item = _tmpItems[i];
                var id = item.Content.GetId();
                var excess = item.Amount;
                int need;
                if (id.TypeId == typeof(MyObjectBuilder_Component) && _neededParts.TryGetValue(id.SubtypeName, out need) && need > 0)
                {
                    var keep = MyFixedPoint.Min(excess, need);
                    excess -= keep;
                    _neededParts[id.SubtypeName] = need - (int)keep;
                }

                if (excess <= 0)
                    continue;

                MyFixedPoint transferred;
                Grid.ConveyorSystem.PushGenerateItem(id, excess, out transferred, BlockTool, true);
                if (transferred > 0)
                    Inventory.RemoveItems(item.ItemId, transferred);
            }
            _tmpItems.Clear();
            _neededParts.Clear();
        }

        /// <summary>
        /// What the blocks of one scan layer still lack: a projected block its first component, a built block what its own stock lacks
        /// </summary>
        private void CountNeededParts(List<IMySlimBlock> layer)
        {
            for (int i = 0; i < layer.Count; i++)
            {
                var slim = layer[i];
                if (slim == null || !_neededSeen.Add(slim))
                    continue;

                var grid = slim.CubeGrid as MyCubeGrid;
                if (grid == null || grid.MarkedForClose)
                    continue;

                if (grid.Projector != null)
                {
                    var components = ((MyCubeBlockDefinition)slim.BlockDefinition).Components;
                    if (components != null && components.Length != 0)
                    {
                        var first = components[0].Definition.Id.SubtypeName;
                        int count;
                        _neededParts.TryGetValue(first, out count);
                        _neededParts[first] = count + 1;
                    }
                    continue;
                }

                if (slim.IsFullIntegrity)
                    continue;
                // One block at a time: the game takes a block's stock off every key of the dictionary it is given
                _blockParts.Clear();
                slim.GetMissingComponents(_blockParts);
                foreach (var part in _blockParts)
                {
                    int count;
                    _neededParts.TryGetValue(part.Key, out count);
                    _neededParts[part.Key] = count + part.Value;
                }
            }
        }

        internal void ManageBlockInventory()
        {
            var tick = Session.Tick;
            var retryDue = tick - LastPushTick >= PushRetryTicks;
            var anyFailed = false;

            if (Yields.Count > 0)
            {
                _yieldKeys.Clear();
                foreach (var key in Yields.Keys)
                    _yieldKeys.Add(key);

                for (int i = 0; i < _yieldKeys.Count; i++)
                {
                    var ore = _yieldKeys[i];
                    var itemDef = Session.GetOreItemDefinition(ore);
                    if (itemDef == null)
                    {
                        Yields.Remove(ore);
                        continue;
                    }

                    var amount = (MyFixedPoint)(Yields[ore] / itemDef.Volume);
                    if (amount <= 0)
                        continue;

                    if (retryDue || !FailedPushes.Contains(ore))
                    {
                        MyFixedPoint transferred;
                        Grid.ConveyorSystem.PushGenerateItem(itemDef.Id, amount, out transferred, BlockTool, false);
                        amount -= transferred;
                        if (amount <= 0)
                        {
                            FailedPushes.Remove(ore);
                            Yields.Remove(ore);
                            continue;
                        }
                        FailedPushes.Add(ore);
                        anyFailed = true;
                    }

                    // Conveyors could not take it: keep what fits in the tool's own inventory, hold the rest for later.
                    var fits = Inventory.ComputeAmountThatFits(itemDef.Id);
                    var toAdd = MyFixedPoint.Min(amount, fits);
                    if (toAdd > 0)
                    {
                        Inventory.AddItems(toAdd, MyObjectBuilderSerializer.CreateNewObject<MyObjectBuilder_Ore>(ore));
                        amount -= toAdd;
                    }

                    if (amount <= 0)
                        Yields.Remove(ore);
                    else
                        Yields[ore] = (float)amount * itemDef.Volume;
                }
                _yieldKeys.Clear();
            }

            if (!Inventory.Empty() && (LastPushSucceeded || retryDue))
            {
                _tmpItems.Clear();
                _tmpItems.AddRange(Inventory.GetItems());
                LastPushSucceeded = true;
                for (int i = 0; i < _tmpItems.Count; i++)
                {
                    var item = _tmpItems[i];
                    MyFixedPoint transferred;
                    if (!Grid.ConveyorSystem.PushGenerateItem(item.Content.GetId(), item.Amount, out transferred, BlockTool, false))
                    {
                        LastPushSucceeded = false;
                        break;
                    }

                    if (transferred > 0)
                        Inventory.RemoveItems(item.ItemId, transferred);
                }
                _tmpItems.Clear();
                anyFailed |= !LastPushSucceeded;
            }

            if (anyFailed && retryDue)
                LastPushTick = tick;
        }

        internal void ManageHandInventory(Vector3D worldPos, Vector3D worldForward, Vector3D worldUp)
        {
            if (Yields.Count == 0)
                return;

            foreach (var pair in Yields)
            {
                var ore = pair.Key;
                var itemDef = Session.GetOreItemDefinition(ore);
                if (itemDef == null)
                    continue;

                var amount = (MyFixedPoint)(pair.Value / itemDef.Volume);
                if (amount <= 0)
                    continue;

                if (Inventory != null)
                {
                    var fits = Inventory.ComputeAmountThatFits(itemDef.Id);
                    var toAdd = MyFixedPoint.Min(amount, fits);
                    if (toAdd > 0)
                    {
                        Inventory.AddItems(toAdd, MyObjectBuilderSerializer.CreateNewObject<MyObjectBuilder_Ore>(ore));
                        amount -= toAdd;
                    }
                }

                if (amount <= 0)
                    continue;

                // Only what did not fit in the inventory is dropped as a floating object
                var oreItem = new MyPhysicalInventoryItem(amount, MyObjectBuilderSerializer.CreateNewObject<MyObjectBuilder_Ore>(ore), 1f);
                var sphere = new BoundingSphereD(worldPos - worldForward * 0.35, 0.35); //Vanilla offset -0.25, radius 0.35, offset does not appear to be used though
                var material = MyDefinitionManager.Static.GetVoxelMaterialDefinition(ore);
                var forward = worldForward;
                MyFloatingObjects.Spawn(oreItem, sphere, null, material, entity =>
                {
                    if (entity?.Physics == null)
                        return;
                    entity.Physics.LinearVelocity = MyUtils.GetRandomVector3HemisphereNormalized(forward) * MyUtils.GetRandomFloat(1.5f, 4f);
                    entity.Physics.AngularVelocity = MyUtils.GetRandomVector3Normalized() * MyUtils.GetRandomFloat(4f, 8f);
                });
                //TODO see if it's possible to invoke the vanilla "inventory full"
            }
            Yields.Clear();
        }

        private void GetShowInToolbarSwitch()
        {
            List<IMyTerminalControl> items;
            MyAPIGateway.TerminalControls.GetControls<IMyUpgradeModule>(out items);

            foreach (var item in items)
            {

                if (item.Id == "ShowInToolbarConfig")
                {
                    ShowInToolbarSwitch = (IMyTerminalControlOnOffSwitch)item;
                    break;
                }
            }
        }

        internal void RefreshTerminal()
        {
            if (BlockTool == null || Session.IsDedicated)
                return;

            BlockTool.RefreshCustomInfo();

            // Toggling ShowInToolbar forces the open terminal to redraw, but it is a synced property: every toggle
            // goes through the server, which records a change to a block the player has no access to as a validation
            // failure. Only do it while this player has a terminal open on this tool's grid, for a block they may change.
            if (ShowInToolbarSwitch == null || MyAPIGateway.Gui.GetCurrentScreen != MyTerminalPageEnum.ControlPanel)
                return;

            var player = MyAPIGateway.Session.Player;
            if (player == null || !BlockTool.HasPlayerAccess(player.IdentityId))
                return;

            var interacted = MyAPIGateway.Gui.InteractedEntity as IMyTerminalBlock;
            if (interacted?.CubeGrid == null || !interacted.CubeGrid.IsInSameLogicalGroupAs(BlockTool.CubeGrid))
                return;

            {
                var originalSetting = ShowInToolbarSwitch.Getter(BlockTool);
                ShowInToolbarSwitch.Setter(BlockTool, !originalSetting);
                ShowInToolbarSwitch.Setter(BlockTool, originalSetting);
            }
        }

        /// <summary>
        /// Constructor: the saved settings that need nothing loaded. On and Track targets wait for ApplySavedSwitches,
        /// as they start effects, which exist once the tool is functional.
        /// </summary>
        private void ReadSavedSettings()
        {
            string rawData;
            ToolRepo loadRepo = null;
            // The storage component is not made here: see EnsureStorage
            if (ToolEntity.Storage != null && ToolEntity.Storage.TryGetValue(Session.CompDataGuid, out rawData))
            {
                try
                {
                    var base64 = Convert.FromBase64String(rawData);
                    loadRepo = MyAPIGateway.Utilities.SerializeFromBinary<ToolRepo>(base64);
                }
                catch (Exception ex)
                {
                    Session.Logs.LogException(ex);
                }
            }

            if (loadRepo == null)
            {
                Repo = new ToolRepo();
                return;
            }

            Repo = loadRepo;
            // Saved data can come from an older version of the tool definition: only accept values this tool has.
            var mode = (ToolMode)loadRepo.Mode;
            if (IsValidMode(mode))
                Mode = mode;
            var action = (ToolAction)loadRepo.Action;
            if (IsValidAction(Mode, action))
                Action = action;
            Draw = loadRepo.Draw;
            Targets = (TargetTypes)(loadRepo.Targets & (int)TargetTypes.All);
            UseWorkColour = loadRepo.UseWorkColour;
            WorkColour = loadRepo.WorkColour;
            WorkColourPacked = WorkColour.PackHSVToUint();
            _savedSwitches = true;
            _savedActivated = loadRepo.Activated;
            _savedTrackTargets = loadRepo.TrackTargets;
        }

        /// <summary>
        /// Called once this component is on the entity. When saving, the game asks each component in the order it was added
        /// whether it has anything to save, and only then saves them: a storage added before this component (here, or by
        /// another mod) is still empty when asked (IsSerialized fills it), so a new tool's settings would not be saved.
        /// Writing this tool's entry now means the storage is never empty when asked.
        /// </summary>
        internal void EnsureStorage()
        {
            if (ToolEntity.Storage == null)
                ToolEntity.Storage = new MyModStorageComponent();
            if (Repo != null && !ToolEntity.Storage.ContainsKey(Session.CompDataGuid))
                WriteStorage();
        }

        private void WriteStorage()
        {
            Repo.Sync(this);
            // Not functional since it was loaded: keep the saved On and Track targets that nobody changed
            Repo.Activated = SyncActivated;
            Repo.TrackTargets = SyncTrackTargets;
            ToolEntity.Storage[Session.CompDataGuid] = Convert.ToBase64String(MyAPIGateway.Utilities.SerializeToBinary(Repo));
        }

        /// <summary>
        /// First time the tool is functional: the saved On and Track targets, unless they were changed since the tool was added.
        /// </summary>
        private void ApplySavedSwitches()
        {
            EnsureStorage();
            if (!_savedSwitches)
                return;
            _savedSwitches = false;
            var wasActivated = _activated;
            var wasTracking = _trackTargets;
            if (!_activatedChanged)
            {
                if (_savedActivated && !(Functional && Powered && Enabled))
                {
                    // Saved On while the block is switched off or unpowered: it stays On, as the game's own tool toggles do.
                    // Its On effects come back with power and Enabled (UpdateAvState).
                    _activated = true;
                    Wake = true;
                }
                else
                    Activated = _savedActivated;
            }
            if (!_trackTargetsChanged)
                TrackTargets = _savedTrackTargets;

            // Clients that got this tool's state before now were sent the saved values: send what applied
            if (Session.IsServer && Session.IsMultiPlayer)
            {
                if (_activated != wasActivated)
                    Session.Networking.SendUpdate(this, new BoolUpdatePacket(ToolEntity.EntityId, FieldType.Activated, _activated));
                if (_trackTargets != wasTracking)
                    Session.Networking.SendUpdate(this, new BoolUpdatePacket(ToolEntity.EntityId, FieldType.TrackTargets, _trackTargets));
            }
        }

        /// <summary>
        /// Values for the action in use. Falls back to the definition's first action when the current one is not defined.
        /// </summary>
        internal ActionDefinition GetToolValues(ToolDefinition def)
        {
            var action = GunBase.Shooting ? GunBase.GunAction : Action;
            ActionDefinition values;
            if (def.ActionMap.TryGetValue(action, out values))
                return values;

            return def.ActionMap[def.ToolActions[0]];
        }

        /// <summary>
        /// Forget remembered blocks; they belong to the old mode or a stopped tool.
        /// </summary>
        internal void ClearWorkCache()
        {
            WorkSet.Clear();
            ClientWorkSet.Clear();
        }

        /// <summary>
        /// Client side: turn the grid positions remembered by the last work tick into blocks.
        /// Positions are used because a projected block is replaced by a new block once it is built.
        /// </summary>
        internal void LoadClientWorkSet()
        {
            for (int i = 0; i < ClientWorkSet.Count; i++)
            {
                var item = ClientWorkSet[i];
                var grid = item.Item2;
                if (grid == null || grid.MarkedForClose)
                    continue;

                MyCube cube;
                if (grid.TryGetCube(item.Item1, out cube))
                    WorkSet.Add(cube.CubeBlock);
            }
            ClientWorkSet.Clear();
        }

        /// <summary>
        /// Drop remembered blocks that are gone, finished or no longer in reach of the tool.
        /// </summary>
        private readonly Dictionary<IMyCubeGrid, bool> _gridEligible = new Dictionary<IMyCubeGrid, bool>();

        internal void PruneWorkSet(Vector3D worldPos, ActionDefinition toolValues)
        {
            var def = ModeMap[Mode].Definition;
            var shape = def.EffectShape;
            var reach = shape == EffectShape.Sphere || shape == EffectShape.Cuboid
                ? toolValues.BoundingRadius
                : toolValues.Length + toolValues.Radius;

            _gridEligible.Clear();
            IMyFaction toolFaction = null;
            var factionRead = false;
            for (int s = WorkSet.Count - 1; s >= 0; s--)
            {
                var slim = WorkSet[s];
                var grid = slim?.CubeGrid;
                var remove = grid == null || grid.MarkedForClose || slim.FatBlock != null && slim.FatBlock.MarkedForClose || slim.IsFullyDismounted
                    || Mode == ToolMode.Weld && ((MyCubeGrid)grid).Projector == null && slim.IsFullIntegrity && !slim.HasDeformation;

                if (!remove)
                {
                    // The scan's grid checks, once per grid: owner, connections and shields can change while a block is remembered
                    bool eligible;
                    if (!_gridEligible.TryGetValue(grid, out eligible))
                    {
                        if (!factionRead)
                        {
                            var ownerId = IsBlock ? BlockTool.OwnerId : HandTool.OwnerIdentityId;
                            toolFaction = MyAPIGateway.Session.Factions.TryGetPlayerFaction(ownerId);
                            factionRead = true;
                        }
                        // A welder's remembered blocks include those it placed from a projection, which land on the projector's grid:
                        // its own or a connected one. Welding them on is its job (and a remembered block on a grid that docked since
                        // does no harm); a grinder's are dropped when their grid joins its own.
                        eligible = Session.GridEligible(this, def, (MyCubeGrid)grid, toolFaction, true, Mode != ToolMode.Weld);
                        _gridEligible[grid] = eligible;
                    }
                    remove = !eligible;
                }

                if (!remove)
                {
                    var maxDist = reach + grid.GridSize;
                    remove = Vector3D.DistanceSquared(grid.GridIntegerToWorld(slim.Position), worldPos) > maxDist * maxDist;
                }

                if (remove)
                    WorkSet.RemoveAt(s);
            }
            _gridEligible.Clear(); // no grid kept after the prune
        }

        internal bool IsValidMode(ToolMode mode)
        {
            return ModeMap.ContainsKey(mode);
        }

        internal bool IsValidAction(ToolMode mode, ToolAction action)
        {
            ModeSpecificData data;
            return ModeMap.TryGetValue(mode, out data) && data.Definition.ActionMap.ContainsKey(action);
        }

        internal void Close()
        {
            if (Closed)
                return;
            Closed = true;

            if (!Session.IsServer)
                Session.Networking.SendPacketToServer(new ReplicationPacket { EntityId = ToolEntity.EntityId, Add = false, PacketType = (byte)PacketType.Replicate });

            if (IsBlock)
            {
                BlockTool.EnabledChanged -= EnabledChanged;
                BlockTool.IsWorkingChanged -= IsWorkingChanged;

                if (Sink != null)
                {
                    Sink.IsPoweredChanged -= OnSinkPoweredChanged;
                    Sink.CurrentInputChanged -= OnSinkInputChanged;
                }

                if (!Session.IsDedicated)
                    BlockTool.AppendingCustomInfo -= AppendingCustomData;
            }

            GridComp?.RemoveComp(this);
            Session.RemoveTool(this);
            Session.API.ToolClosed(this);

            foreach (var slot in _tickSlots)
                Session.Scheduler.Release(slot.Key, slot.Value);
            _tickSlots.Clear();
            _rateVersion = -1;
            Session.Scheduler.Release(60, CompTick60);

            // A job still running lets go of its block index holds in its callback
            if (GridsTask.IsComplete && CallbackComplete)
                GridData.Clean();

            Clean();
        }

        internal void Clean()
        {
            Grid = null;
            GridComp = null;

            WorkSet.Clear();
            ClientWorkSet.Clear();
            ReplicatedClients.Clear();
            Yields.Clear();
            Ray.Clear();

            ShowInToolbarSwitch = null;
        }

        public override string ComponentTypeDebugString => "ToolCore";
    }
}
