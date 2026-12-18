using Sandbox.Game.Entities;
using Sandbox.ModAPI;
using System.Collections.Generic;
using ToolCore.Session;
using VRage;
using VRage.Game;
using VRage.Game.ModAPI;
using VRageMath;

namespace ToolCore.Comp
{
    /// <summary>
    /// Holds all grid specific data
    /// </summary>
    internal class GridComp
    {
        internal readonly ToolSession Session;
        internal readonly HashSet<ToolComp> ToolComps = new HashSet<ToolComp>();
        private readonly List<ToolComp> _tmpComps = new List<ToolComp>();

        /// <summary>
        /// An index that no tool used for this long is dropped.
        /// </summary>
        private const int IndexIdleTicks = 3600;

        internal MyCubeGrid Grid;
        internal GroupMap GroupMap;

        /// <summary>
        /// Block index for tools working on this grid. Null until a tool works on it.
        /// </summary>
        internal BlockIndex Index;

        private readonly List<MySafeZone> _safeZones = new List<MySafeZone>();

        internal int LastSafezoneTick = -1;

        internal bool NearSafezone;
        internal bool UnderControl;

        internal GridComp(ToolSession session)
        {
            Session = session;
        }

        internal void Init(MyCubeGrid grid)
        {
            Grid = grid;
            LastSafezoneTick = -1;
            NearSafezone = false;
            UnderControl = false;

            Grid.OnFatBlockAdded += FatBlockAdded;
            Grid.OnFatBlockRemoved += FatBlockRemoved;

            UpdateGroupMap();

            foreach (var block in Grid.GetFatBlocks())
            {
                if (block is IMyConveyorSorter)
                    FatBlockAdded(block);
            }
        }

        internal void UpdateGroupMap()
        {
            var group = MyAPIGateway.GridGroups.GetGridGroup(GridLinkTypeEnum.Logical, Grid);
            if (group == null)
                return;

            GroupMap map;
            if (Session.GridGroupMap.TryGetValue(group, out map))
                GroupMap = map;
        }

        /// <summary>
        /// True when the grid is this tool's own grid or logically connected to it.
        /// </summary>
        internal bool IsOwnOrConnected(MyCubeGrid grid)
        {
            if (grid == Grid)
                return true;

            var map = GroupMap;
            if (map != null)
                return map.ConnectedGrids.Contains(grid);
            // The group map is filled once a second: until then, ask the game (main thread only, as every caller is)
            return grid != null && ((IMyCubeGrid)Grid).IsInSameLogicalGroupAs(grid);
        }

        internal void Clean()
        {
            if (Grid != null)
            {
                Grid.OnFatBlockAdded -= FatBlockAdded;
                Grid.OnFatBlockRemoved -= FatBlockRemoved;
            }

            Index?.Close();
            Index = null;

            // Grids that are deleted do not raise a block-removed event for each block.
            // Make sure no tool still points at this grid component.
            _tmpComps.AddRange(ToolComps);
            for (int i = 0; i < _tmpComps.Count; i++)
            {
                var comp = _tmpComps[i];
                if (comp.GridComp == this)
                    comp.GridComp = null;
            }
            _tmpComps.Clear();

            // A closed grid's tools leave the list they were registered in (its group can live on). The list holds their
            // definition id since they were added to it, so the game's check in Unregister passes.
            if (_weaponSystem != null)
            {
                foreach (var comp in ToolComps)
                    if (comp.GunBase != null)
                        _weaponSystem.Unregister(comp.GunBase);
                _weaponSystem = null;
            }

            Grid = null;
            GroupMap = null;
            ToolComps.Clear();
        }

        /// <summary>
        /// The weapon list this grid's tools are registered in. The game keeps one per logical group and moves only its own
        /// guns when a grid joins or leaves a group, so the tools are moved here.
        /// </summary>
        private IMyGridWeaponSystem _weaponSystem;

        internal void UpdateWeaponSys()
        {
            if (Grid == null || Grid.MarkedForClose)
                return;

            // Null while the grid is between groups: the tools wait in no list until it has one again
            var weaponSystem = ((IMyCubeGrid)Grid).WeaponSystem;
            // Left the old group: another grid's cockpit must not keep using these tools
            if (_weaponSystem != null && _weaponSystem != weaponSystem)
            {
                foreach (var comp in ToolComps)
                    if (comp.GunBase != null)
                        _weaponSystem.Unregister(comp.GunBase);
            }
            _weaponSystem = weaponSystem;
            if (weaponSystem == null)
                return;
            foreach (var comp in ToolComps)
                if (comp.GunBase != null)
                    weaponSystem.Register(comp.GunBase);
        }

        /// <summary>Main thread, once a second: moves the tools when the grid's weapon list changed without a group event.</summary>
        internal void CheckWeaponSys()
        {
            if (Grid == null || Grid.MarkedForClose || ToolComps.Count == 0)
                return;
            if (((IMyCubeGrid)Grid).WeaponSystem != _weaponSystem)
                UpdateWeaponSys();
        }

        internal void FatBlockAdded(MyCubeBlock block)
        {
            if (!(block is IMyConveyorSorter))
                return;

            ToolComp comp;
            if (!Session.ToolMap.TryGetValue(block.EntityId, out comp) || comp.Closed)
                return;

            AddComp(comp);
        }

        internal void AddComp(ToolComp comp)
        {
            if (ToolComps.Contains(comp))
                return;
            // Blocks moved by a merge are added here without a removal from the grid they came from: leave that one first,
            // so its later clean-up does not take the tool out of a list it now shares with this grid
            var previous = comp.GridComp;
            if (previous != null && previous != this)
                previous.RemoveComp(comp);
            ToolComps.Add(comp);

            comp.GridComp = this;
            comp.Wake = true;
            var weaponSystem = ((IMyCubeGrid)Grid).WeaponSystem;
            if (_weaponSystem != weaponSystem)
            {
                // The group changed and no event said so yet: the others move first (this one was never in the old list)
                ToolComps.Remove(comp);
                UpdateWeaponSys();
                ToolComps.Add(comp);
            }
            // Only into the list this grid's tools are kept in, so Clean and RemoveComp find it there
            if (weaponSystem != null && weaponSystem == _weaponSystem && comp.GunBase != null)
                weaponSystem.Register(comp.GunBase);
        }

        internal void RemoveComp(ToolComp comp)
        {
            if (!ToolComps.Remove(comp))
                return;

            if (comp.GridComp == this)
                comp.GridComp = null;
            comp.Wake = true;

            // From the list it was registered in (it holds the tool's definition id, so the game's check passes),
            // also while the grid closes: a closed tool must not stay in a group's list
            if (_weaponSystem != null && comp.GunBase != null)
                _weaponSystem.Unregister(comp.GunBase);
        }

        /// <summary>
        /// Main thread. Returns the grid's block index for a worker job, creating it on first use.
        /// </summary>
        internal BlockIndex AcquireIndex(int tick, bool allowRescan, out bool rescan)
        {
            if (Index == null)
                Index = new BlockIndex(Grid);

            return Index.Acquire(tick, allowRescan, out rescan) ? Index : null;
        }

        /// <summary>
        /// Main thread. Drops an index no tool has used for a while, so idle grids keep no copy of their blocks.
        /// </summary>
        internal void DropIdleIndex(int tick)
        {
            if (Index == null || Index.Readers > 0 || tick - Index.LastUsedTick < IndexIdleTicks)
                return;

            Index.Close();
            Index = null;
        }

        internal void UpdateGridSafezone()
        {
            // Every tool on the grid asks: once a tick is enough
            if (LastSafezoneTick == Session.Tick)
                return;
            LastSafezoneTick = Session.Tick;
            _safeZones.Clear();
            MySessionComponentSafeZones.GetSafeZonesInAABB(Grid.PositionComp.WorldAABB, _safeZones);
            NearSafezone = _safeZones.Count > 0;
            _safeZones.Clear();
        }

        private void FatBlockRemoved(MyCubeBlock block)
        {
            if (!(block is IMyConveyorSorter))
                return;

            // The block may only be moving to another grid (split or merge), so the tool itself stays alive.
            // It is fully removed when its component is removed (ToolComp.Close).
            ToolComp comp;
            if (Session.ToolMap.TryGetValue(block.EntityId, out comp))
                RemoveComp(comp);
        }
    }

    /// <summary>
    /// Index of a target grid's blocks for the worker-thread scans (plan items P1 and P2).
    /// Built on the main thread the first time a tool works on the grid and kept up to date from the grid's block events.
    /// Worker jobs only read it while they hold it (Readers above zero); changes that arrive meanwhile are queued
    /// and applied when the last reader lets go, so a job never reads a collection the game is changing.
    /// </summary>
    internal class BlockIndex
    {
        private const int OpAdd = 0;
        private const int OpRemove = 1;
        private const int OpIntegrity = 2;

        /// <summary>
        /// Deformation can change without a block event, so the damaged list is re-checked this often by a worker job.
        /// </summary>
        private const int DamageRescanTicks = 600;

        /// <summary>
        /// While this many changes wait for readers to finish, no new reader is let in, so the queue drains.
        /// </summary>
        private const int MaxPending = 1024;

        internal readonly MyCubeGrid Grid;
        internal readonly Dictionary<Vector3I, IMySlimBlock> Cells = new Dictionary<Vector3I, IMySlimBlock>(Vector3I.Comparer);
        internal readonly List<IMySlimBlock> Blocks = new List<IMySlimBlock>();

        /// <summary>
        /// Blocks a welder can work on: not at full integrity, or deformed.
        /// </summary>
        internal readonly List<IMySlimBlock> Damaged = new List<IMySlimBlock>();

        private readonly Dictionary<IMySlimBlock, int> _blockSlots = new Dictionary<IMySlimBlock, int>();
        private readonly Dictionary<IMySlimBlock, int> _damagedSlots = new Dictionary<IMySlimBlock, int>();
        private readonly List<MyTuple<IMySlimBlock, int>> _pending = new List<MyTuple<IMySlimBlock, int>>();
        private readonly List<IMySlimBlock> _tmpBlocks = new List<IMySlimBlock>();

        internal int Readers;
        internal int LastUsedTick;
        private int _nextRescanTick;
        private bool _rescanAssigned;
        private bool _closed;

        internal BlockIndex(MyCubeGrid grid)
        {
            Grid = grid;
            var iGrid = (IMyCubeGrid)grid;
            iGrid.OnBlockAdded += OnBlockAdded;
            iGrid.OnBlockRemoved += OnBlockRemoved;
            iGrid.OnBlockIntegrityChanged += OnBlockIntegrityChanged;
            iGrid.OnGridBlockDamaged += OnGridBlockDamaged;
            Rebuild();
        }

        /// <summary>
        /// Main thread. Call before starting a worker job that reads this index; Release when its callback runs.
        /// One reader at a time is also given the damage re-check.
        /// Returns false, and takes no hold, while too many changes are waiting for the current readers.
        /// </summary>
        internal bool Acquire(int tick, bool allowRescan, out bool rescan)
        {
            rescan = false;
            if (Readers > 0 && _pending.Count >= MaxPending)
                return false;

            if (Readers == 0 && Grid.BlocksCount != Blocks.Count)
                Rebuild(); // An event was missed (for example blocks moved by a split or merge)

            Readers++;
            LastUsedTick = tick;

            rescan = allowRescan && !_rescanAssigned && tick >= _nextRescanTick;
            if (rescan)
            {
                _rescanAssigned = true;
                _nextRescanTick = tick + DamageRescanTicks;
            }
            return true;
        }

        /// <summary>
        /// Main thread. Applies the damage re-check results from the reader that had it, then lets go.
        /// </summary>
        internal void Release(bool hadRescan, List<IMySlimBlock> damageFixes)
        {
            if (hadRescan)
            {
                _rescanAssigned = false;
                for (int i = 0; i < damageFixes.Count; i++)
                    Queue(damageFixes[i], OpIntegrity);
            }

            if (Readers > 0)
                Readers--;

            if (Readers > 0)
                return;

            if (_closed)
            {
                ClearAll();
                return;
            }

            for (int i = 0; i < _pending.Count; i++)
            {
                var item = _pending[i];
                Apply(item.Item1, item.Item2);
            }
            _pending.Clear();
        }

        /// <summary>
        /// Worker thread, run by the reader that holds the re-check: lists the blocks whose damaged state
        /// no longer matches the damaged list. The main thread applies them in Release.
        /// </summary>
        internal void FindDamageMismatches(List<IMySlimBlock> results)
        {
            for (int i = 0; i < Blocks.Count; i++)
            {
                var slim = Blocks[i];
                if (slim.CubeGrid != Grid)
                    continue;

                var damaged = !slim.IsFullIntegrity || slim.HasDeformation;
                if (damaged != _damagedSlots.ContainsKey(slim))
                    results.Add(slim);
            }
        }

        /// <summary>
        /// Main thread. Stops listening to the grid. The collections are emptied once no job reads them.
        /// </summary>
        internal void Close()
        {
            if (_closed)
                return;

            _closed = true;
            var iGrid = (IMyCubeGrid)Grid;
            iGrid.OnBlockAdded -= OnBlockAdded;
            iGrid.OnBlockRemoved -= OnBlockRemoved;
            iGrid.OnBlockIntegrityChanged -= OnBlockIntegrityChanged;
            iGrid.OnGridBlockDamaged -= OnGridBlockDamaged;

            if (Readers == 0)
                ClearAll();
        }

        private void OnBlockAdded(IMySlimBlock slim)
        {
            Queue(slim, OpAdd);
        }

        private void OnBlockRemoved(IMySlimBlock slim)
        {
            Queue(slim, OpRemove);
        }

        private void OnBlockIntegrityChanged(IMySlimBlock slim)
        {
            Queue(slim, OpIntegrity);
        }

        /// <summary>
        /// Damage (weapons, collisions, explosions, and on clients every integrity loss the server sends)
        /// does not raise OnBlockIntegrityChanged: MySlimBlock.DoDamage and the component stack raise this instead.
        /// </summary>
        private void OnGridBlockDamaged(IMySlimBlock slim, float damage, MyHitInfo? hitInfo, long attackerId)
        {
            Queue(slim, OpIntegrity);
        }

        private void Queue(IMySlimBlock slim, int op)
        {
            if (_closed || slim == null)
                return;

            if (Readers > 0)
            {
                _pending.Add(new MyTuple<IMySlimBlock, int>(slim, op));
                return;
            }

            Apply(slim, op);
        }

        private void Apply(IMySlimBlock slim, int op)
        {
            switch (op)
            {
                case OpAdd:
                    AddBlock(slim);
                    break;
                case OpRemove:
                    RemoveBlock(slim);
                    break;
                default:
                    UpdateDamaged(slim);
                    break;
            }
        }

        private void Rebuild()
        {
            Cells.Clear();
            Blocks.Clear();
            Damaged.Clear();
            _blockSlots.Clear();
            _damagedSlots.Clear();
            _pending.Clear();

            _tmpBlocks.Clear();
            ((IMyCubeGrid)Grid).GetBlocks(_tmpBlocks);
            for (int i = 0; i < _tmpBlocks.Count; i++)
            {
                var slim = _tmpBlocks[i];
                AddCells(slim);
                _blockSlots[slim] = Blocks.Count;
                Blocks.Add(slim);

                // Deformation is costly to read for every block here: the first worker re-check finds deformed blocks
                if (!slim.IsFullIntegrity)
                    AddDamaged(slim);
            }
            _tmpBlocks.Clear();

            _nextRescanTick = 0;
        }

        private void AddBlock(IMySlimBlock slim)
        {
            if (slim.CubeGrid != Grid || _blockSlots.ContainsKey(slim))
                return;

            AddCells(slim);
            _blockSlots[slim] = Blocks.Count;
            Blocks.Add(slim);
            UpdateDamaged(slim);
        }

        private void RemoveBlock(IMySlimBlock slim)
        {
            int slot;
            if (!_blockSlots.TryGetValue(slim, out slot))
                return;

            RemoveAt(Blocks, _blockSlots, slim, slot);
            RemoveDamaged(slim);

            var min = slim.Min;
            var max = slim.Max;
            Vector3I pos;
            for (pos.X = min.X; pos.X <= max.X; pos.X++)
            for (pos.Y = min.Y; pos.Y <= max.Y; pos.Y++)
            for (pos.Z = min.Z; pos.Z <= max.Z; pos.Z++)
            {
                IMySlimBlock current;
                if (Cells.TryGetValue(pos, out current) && current == slim)
                    Cells.Remove(pos);
            }
        }

        private void AddCells(IMySlimBlock slim)
        {
            var min = slim.Min;
            var max = slim.Max;
            Vector3I pos;
            for (pos.X = min.X; pos.X <= max.X; pos.X++)
            for (pos.Y = min.Y; pos.Y <= max.Y; pos.Y++)
            for (pos.Z = min.Z; pos.Z <= max.Z; pos.Z++)
                Cells[pos] = slim;
        }

        private void UpdateDamaged(IMySlimBlock slim)
        {
            if (!_blockSlots.ContainsKey(slim))
                return;

            if (!slim.IsFullIntegrity || slim.HasDeformation)
                AddDamaged(slim);
            else
                RemoveDamaged(slim);
        }

        private void AddDamaged(IMySlimBlock slim)
        {
            if (_damagedSlots.ContainsKey(slim))
                return;

            _damagedSlots[slim] = Damaged.Count;
            Damaged.Add(slim);
        }

        private void RemoveDamaged(IMySlimBlock slim)
        {
            int slot;
            if (_damagedSlots.TryGetValue(slim, out slot))
                RemoveAt(Damaged, _damagedSlots, slim, slot);
        }

        /// <summary>
        /// Swap-remove that keeps the slot map right.
        /// </summary>
        private static void RemoveAt(List<IMySlimBlock> list, Dictionary<IMySlimBlock, int> slots, IMySlimBlock slim, int slot)
        {
            var last = list.Count - 1;
            if (slot != last)
            {
                var moved = list[last];
                list[slot] = moved;
                slots[moved] = slot;
            }
            list.RemoveAt(last);
            slots.Remove(slim);
        }

        private void ClearAll()
        {
            Cells.Clear();
            Blocks.Clear();
            Damaged.Clear();
            _blockSlots.Clear();
            _damagedSlots.Clear();
            _pending.Clear();
        }
    }

    internal class GroupMap
    {
        internal readonly ToolSession Session;
        internal IMyGridGroupData GroupData;

        internal readonly HashSet<IMyCubeGrid> ConnectedGrids = new HashSet<IMyCubeGrid>();

        internal GroupMap(ToolSession session)
        {
            Session = session;
        }

        internal void Init(IMyGridGroupData data)
        {
            GroupData = data;

            ConnectedGrids.Clear();
            var grids = Session.TempGrids;
            grids.Clear();
            data.GetGrids(grids);
            for (int i = 0; i < grids.Count; i++)
            {
                var grid = grids[i];
                ConnectedGrids.Add(grid);

                GridComp gridComp;
                if (Session.GridMap.TryGetValue(grid, out gridComp))
                    gridComp.GroupMap = this;
            }
            grids.Clear();
        }

        public void OnGridAdded(IMyGridGroupData newGroup, IMyCubeGrid grid, IMyGridGroupData oldGroup)
        {
            ConnectedGrids.Add(grid);

            GridComp gridComp;
            if (!Session.GridMap.TryGetValue(grid, out gridComp))
                return;

            gridComp.GroupMap = this;
            gridComp.UpdateWeaponSys();
        }

        public void OnGridRemoved(IMyGridGroupData oldGroup, IMyCubeGrid grid, IMyGridGroupData newGroup)
        {
            ConnectedGrids.Remove(grid);

            GridComp gridComp;
            // The grid's weapon list changes after this event (the game clears it once the grid has left): the tools move in
            // OnGridAdded of the next group, or in GridComp.CheckWeaponSys
            if (Session.GridMap.TryGetValue(grid, out gridComp) && gridComp.GroupMap == this)
                gridComp.GroupMap = null;
        }

        internal void Clean()
        {
            foreach (var grid in ConnectedGrids)
            {
                GridComp gridComp;
                if (Session.GridMap.TryGetValue(grid, out gridComp) && gridComp.GroupMap == this)
                    gridComp.GroupMap = null;
            }

            GroupData = null;
            ConnectedGrids.Clear();
        }
    }

}
