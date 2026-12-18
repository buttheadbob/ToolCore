using DefenseShields;
using Sandbox.Game.Entities;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using ToolCore.API;
using ToolCore.Comp;
using ToolCore.Definitions;
using ToolCore.Definitions.Serialised;
using ToolCore.Utils;
using VRage.Collections;
using VRage.Game;
using VRage.Game.Entity;
using VRage.Game.ModAPI;
using VRage.ObjectBuilders;
using VRage.Utils;
using VRageMath;

namespace ToolCore.Session
{
    internal partial class ToolSession
    {
        private const string PATH = "Data\\ToolCoreFiles.txt";
        internal readonly Guid CompDataGuid = new Guid("75BBB4F5-4FB9-4230-AAAA-BB79C9811618");
        internal readonly float VoxelHarvestRatio = 0.009f;
        
        internal readonly MyDefinitionId SteelPlate = new MyDefinitionId(typeof(MyObjectBuilder_Component), "SteelPlate");

        internal readonly Stack<GridComp> GridCompPool = new Stack<GridComp>(64);
        internal readonly Stack<GroupMap> GroupMapPool = new Stack<GroupMap>(64);
        internal readonly Stack<DrillData> DrillDataPool = new Stack<DrillData>(64);
        internal readonly List<DrillData> RunningDrills = new List<DrillData>();
        /// <summary>Scans of tools removed while the scan ran: unloading waits for them too.</summary>
        internal readonly List<ParallelTasks.Task> ClosingTasks = new List<ParallelTasks.Task>();
        internal readonly List<DrillData> WaitingDrills = new List<DrillData>();
        internal readonly TickScheduler Scheduler = new TickScheduler();
        internal readonly RateState Rates = new RateState();
        internal readonly Random IdRandom = new Random();
        /// <summary>Server: goes up with every admin save, so a save made from an older copy of the settings is refused.</summary>
        internal int AdminRevision;
        /// <summary>The admin whose save made the current revision</summary>
        internal ulong AdminLastSaver;
        private bool _projectionGateLogged;
        private readonly List<RateEvent> _activeEvents = new List<RateEvent>();

        internal readonly Dictionary<SerializableDefinitionId, List<ToolDefinition>> DefinitionMap = new Dictionary<SerializableDefinitionId, List<ToolDefinition>>();
        internal readonly Dictionary<string, Dictionary<MyStringHash, string>> ParticleMap = new Dictionary<string, Dictionary<MyStringHash, string>>();
        internal readonly Dictionary<string, Dictionary<MyStringHash, MySoundPair>> SoundMap = new Dictionary<string, Dictionary<MyStringHash, MySoundPair>>();
        internal readonly Dictionary<MyVoxelMaterialDefinition, float> MaterialModifiers = new Dictionary<MyVoxelMaterialDefinition, float>();
        internal readonly Dictionary<string, List<MyVoxelMaterialDefinition>> MaterialCategoryMap = new Dictionary<string, List<MyVoxelMaterialDefinition>>();

        // Voxel material data indexed by the material byte, read by drill jobs on worker threads.
        // Built on the main thread when settings load. Clients load the settings again while drill jobs may run,
        // so each table is built new and then swapped in whole, never changed in place.
        internal bool[] MaterialValid = new bool[256];
        internal float[] MaterialHardness = new float[256];
        internal string[] MaterialOre = new string[256];
        internal float[] MaterialOreRatio = new float[256];
        internal readonly Dictionary<IMyGridGroupData, GroupMap> GridGroupMap = new Dictionary<IMyGridGroupData, GroupMap>();
        internal readonly Dictionary<long, ToolComp> ToolMap = new Dictionary<long, ToolComp>();
        internal readonly List<ToolComp> ToolList = new List<ToolComp>();
        internal readonly Dictionary<IMySlimBlock, float> WorkMap = new Dictionary<IMySlimBlock, float>();
        internal readonly Dictionary<string, int> MissingComponents = new Dictionary<string, int>();
        internal readonly Dictionary<string, int> TempMissing = new Dictionary<string, int>();
        internal readonly Dictionary<string, float> TempItems = new Dictionary<string, float>();
        internal readonly ConcurrentDictionary<IMyCubeGrid, GridComp> GridMap = new ConcurrentDictionary<IMyCubeGrid, GridComp>();
        internal readonly ConcurrentDictionary<long, IMyPlayer> PlayerMap = new ConcurrentDictionary<long, IMyPlayer>();

        internal readonly List<Trigger> Triggers = new List<Trigger>((Trigger[])Enum.GetValues(typeof(Trigger)));
        internal readonly HashSet<GridComp> GridList = new HashSet<GridComp>();
        internal readonly List<IMySlimBlock> TempBlocks = new List<IMySlimBlock>();

        /// <summary>
        /// Each projector's blueprint blocks by cell, read once per projection (ProjectionBuild); let go a while after its last use
        /// </summary>
        internal readonly Dictionary<Sandbox.ModAPI.IMyProjector, Dictionary<VRageMath.Vector3I, VRage.Game.MyObjectBuilder_CubeBlock>> BlueprintCells = new Dictionary<Sandbox.ModAPI.IMyProjector, Dictionary<VRageMath.Vector3I, VRage.Game.MyObjectBuilder_CubeBlock>>();
        /// <summary>The projected grid each projector's map was read for: a new projection is read again</summary>
        internal readonly Dictionary<Sandbox.ModAPI.IMyProjector, VRage.Game.ModAPI.IMyCubeGrid> BlueprintGrids = new Dictionary<Sandbox.ModAPI.IMyProjector, VRage.Game.ModAPI.IMyCubeGrid>();
        internal readonly Dictionary<Sandbox.ModAPI.IMyProjector, int> BlueprintUsed = new Dictionary<Sandbox.ModAPI.IMyProjector, int>();
        /// <summary>The blueprint grid each map was read from, checked once a second and when a block is not found: another mod can
        /// swap the blueprint in place</summary>
        internal readonly Dictionary<Sandbox.ModAPI.IMyProjector, VRage.Game.MyObjectBuilder_CubeGrid> BlueprintSource = new Dictionary<Sandbox.ModAPI.IMyProjector, VRage.Game.MyObjectBuilder_CubeGrid>();
        internal readonly Dictionary<Sandbox.ModAPI.IMyProjector, int> BlueprintChecked = new Dictionary<Sandbox.ModAPI.IMyProjector, int>();
        private readonly List<Sandbox.ModAPI.IMyProjector> _staleProjectors = new List<Sandbox.ModAPI.IMyProjector>();
        private const int MaxPooledCells = 4096;
        private const int BlueprintKeepTicks = 600;
        private readonly Stack<Dictionary<VRageMath.Vector3I, VRage.Game.MyObjectBuilder_CubeBlock>> _cellPool = new Stack<Dictionary<VRageMath.Vector3I, VRage.Game.MyObjectBuilder_CubeBlock>>();

        internal Dictionary<VRageMath.Vector3I, VRage.Game.MyObjectBuilder_CubeBlock> TakeCellMap()
        {
            return _cellPool.Count > 0 ? _cellPool.Pop() : new Dictionary<VRageMath.Vector3I, VRage.Game.MyObjectBuilder_CubeBlock>();
        }

        /// <summary>Lets go of the maps of projectors closed, no longer projecting that grid, or unused for a while (all: every map)</summary>
        internal void PruneBlueprintCells(bool all)
        {
            _staleProjectors.Clear();
            foreach (var entry in BlueprintCells)
            {
                var projector = entry.Key;
                IMyCubeGrid readFor;
                int used;
                if (all || projector.Closed || projector.ProjectedGrid == null || !BlueprintGrids.TryGetValue(projector, out readFor)
                    || readFor != projector.ProjectedGrid || !BlueprintUsed.TryGetValue(projector, out used) || Tick - used > BlueprintKeepTicks)
                    _staleProjectors.Add(projector);
            }
            foreach (var projector in _staleProjectors)
            {
                var map = BlueprintCells[projector];
                BlueprintCells.Remove(projector);
                BlueprintGrids.Remove(projector);
                BlueprintUsed.Remove(projector);
                BlueprintSource.Remove(projector);
                BlueprintChecked.Remove(projector);
                // A map grown for a very large blueprint is let go rather than kept at that size
                if (map.Count > MaxPooledCells)
                    continue;
                map.Clear();
                _cellPool.Push(map);
            }
            _staleProjectors.Clear();
        }
        internal readonly List<MyEntity> Entities = new List<MyEntity>();
        internal readonly List<IMyCubeGrid> TempGrids = new List<IMyCubeGrid>();
        internal readonly List<MyPhysicalInventoryItem> TempInventoryItems = new List<MyPhysicalInventoryItem>();
        /// <summary>Members of NPC factions. Built again every 10 s on the main thread and swapped whole, so worker passes
        /// read a set nobody changes; factions made after load are included.</summary>
        internal HashSet<long> NpcIds = new HashSet<long>();
        internal readonly ConcurrentCachingList<ToolComp> AvComps = new ConcurrentCachingList<ToolComp>();

        private readonly HashSet<MyCubeGrid> _controlledGrids = new HashSet<MyCubeGrid>();
        private readonly List<MyLineSegmentOverlapResult<MyEntity>> _lineOverlaps = new List<MyLineSegmentOverlapResult<MyEntity>>();

        private readonly ConcurrentCachingList<MyEntity> _startComps = new ConcurrentCachingList<MyEntity>();
        private readonly ConcurrentCachingList<MyCubeGrid> _startGrids = new ConcurrentCachingList<MyCubeGrid>();


        internal readonly Logs Logs = new Logs();
        internal readonly Settings Settings;
        internal readonly ShieldApi DSAPI = new ShieldApi();
        internal readonly Controls Controls;
        internal readonly Networking Networking;
        internal readonly APIBackend API;
        internal readonly SkinCheck Skins;
        internal readonly APIServer APIServer;
        /// <summary>The admin panel; null on a dedicated server.</summary>
        internal Admin.AdminPanel Admin;

        internal object InitObj = new object();

        internal bool DSAPIReady => DSAPI.IsReady;

        internal volatile bool Inited;
        internal volatile bool ControlsInited;
        internal volatile bool PbApiInited;
        private volatile bool _pbApiQueued;

        internal const float Pi = (float)Math.PI;
        internal const float Pi2 = (float)(Math.PI * 2);


        public ToolSession()
        {
            Settings = new Settings(this);
            Controls = new Controls(this);
            Networking = new Networking(this);
            API = new APIBackend(this);
            Skins = new SkinCheck(this);
            APIServer = new APIServer(this);
        }

        private void Clean()
        {
            NpcIds.Clear();
            GridCompPool.Clear();
            GroupMapPool.Clear();
            DrillDataPool.Clear();
            RunningDrills.Clear();
            ClosingTasks.Clear();
            WaitingDrills.Clear();
            Scheduler.Clear();
            Rates.Clean();
            Skins.Clean();
            _activeEvents.Clear();
            _characterOwners.Clear();

            DefinitionMap.Clear();
            ParticleMap.Clear();
            SoundMap.Clear();
            MaterialModifiers.Clear();
            MaterialCategoryMap.Clear();
            ToolMap.Clear();
            ToolList.Clear();
            TempGrids.Clear();
            TempInventoryItems.Clear();
            WorkMap.Clear();
            MissingComponents.Clear();
            GridMap.Clear();
            PlayerMap.Clear();

            GridList.Clear();
            AvComps.ClearImmediate();

            _controlledGrids.Clear();
            Entities.Clear();
            _lineOverlaps.Clear();

            _startComps.ClearImmediate();
            _startGrids.ClearImmediate();

            PruneBlueprintCells(true);
            _cellPool.Clear();

        }

    }
}
