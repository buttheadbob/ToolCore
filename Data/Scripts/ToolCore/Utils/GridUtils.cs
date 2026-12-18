using Sandbox.Definitions;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.ModAPI;
using System;
using System.Collections.Generic;
using System.Linq;
using ToolCore.Comp;
using ToolCore.Definitions.Serialised;
using ToolCore.Session;
using ToolCore.Utils;
using VRage;
using VRage.Game;
using VRage.Game.ModAPI;
using VRageMath;
using static ToolCore.Comp.ToolComp;

namespace ToolCore
{
    internal class GridData
    {
        internal Vector3D Position;
        internal Vector3D Forward;
        internal Vector3D Up;
        internal float RayLength;
        /// <summary>The action's values when the scan started (main thread).</summary>
        internal Definitions.ToolDefinition.ActionDefinition Values;

        internal readonly List<MyCubeGrid> Grids = new List<MyCubeGrid>();

        /// <summary>
        /// Block index of each grid in Grids, or null where the grid has none (projections).
        /// </summary>
        internal readonly List<BlockIndex> Indexes = new List<BlockIndex>();
        internal readonly HashSet<IMySlimBlock> HitBlocksHash = new HashSet<IMySlimBlock>();
        internal readonly List<Vector3I> LinePositions = new List<Vector3I>();

        /// <summary>
        /// The index this job re-checks for damage, if any, and what the re-check found (applied on the main thread).
        /// </summary>
        internal BlockIndex RescanIndex;
        internal readonly List<IMySlimBlock> DamageFixes = new List<IMySlimBlock>();

        /// <summary>
        /// Main thread. Adds a target grid and takes a read hold on its block index.
        /// </summary>
        internal void AddGrid(ToolSession session, MyCubeGrid grid)
        {
            BlockIndex index = null;
            GridComp gridComp;
            if (session.GridMap.TryGetValue(grid, out gridComp) && gridComp.Grid == grid)
            {
                bool rescan;
                index = gridComp.AcquireIndex(session.Tick, RescanIndex == null, out rescan);
                if (index == null)
                    return; // Too many changes are waiting for other jobs to finish: this grid is skipped this time

                if (rescan)
                    RescanIndex = index;
            }

            Grids.Add(grid);
            Indexes.Add(index);
        }

        /// <summary>
        /// Main thread, after the worker job is done: lets go of the block indexes.
        /// </summary>
        internal void Clean()
        {
            for (int i = 0; i < Indexes.Count; i++)
            {
                var index = Indexes[i];
                if (index != null)
                    index.Release(index == RescanIndex, DamageFixes);
            }

            Grids.Clear();
            Indexes.Clear();
            HitBlocksHash.Clear();
            LinePositions.Clear();
            Values = null;
            DamageFixes.Clear();
            RescanIndex = null;
        }
    }

    /// <summary>
    /// The tool's work volume in grid cell space. A struct, so the worker jobs need no allocations.
    /// </summary>
    internal struct ShapeTest
    {
        internal EffectShape Shape;
        internal Vector3D Centre;
        internal Vector3D Forward;
        internal Vector3D EndOffsetAbs;
        internal double RadiusSqr;
        internal double HalfLengthSqr;
        internal MyOrientedBoundingBoxD Obb;

        internal static ShapeTest Sphere(Vector3D centre, double radius)
        {
            return new ShapeTest { Shape = EffectShape.Sphere, Centre = centre, RadiusSqr = radius * radius };
        }

        internal static ShapeTest Cylinder(Vector3D centre, Vector3D forward, double radius, double length)
        {
            var endOffset = forward * (length / 2);
            return new ShapeTest
            {
                Shape = EffectShape.Cylinder,
                Centre = centre + endOffset,
                Forward = forward,
                EndOffsetAbs = Vector3D.Abs(endOffset),
                RadiusSqr = radius * radius,
                HalfLengthSqr = length * length / 4,
            };
        }

        internal static ShapeTest Cuboid(MyOrientedBoundingBoxD obb)
        {
            return new ShapeTest { Shape = EffectShape.Cuboid, Obb = obb };
        }

        /// <summary>
        /// True when the cell is in the volume. The layer orders the work from the nearest cells out.
        /// </summary>
        internal bool Test(ref Vector3I pos, out int layer)
        {
            layer = 0;
            var posD = (Vector3D)pos;
            double distSqr;
            switch (Shape)
            {
                case EffectShape.Sphere:
                {
                    var corner = Vector3D.Clamp(Centre, posD - 0.5, posD + 0.5);
                    distSqr = Vector3D.DistanceSquared(corner, Centre);
                    if (distSqr > RadiusSqr)
                        return false;
                    break;
                }
                case EffectShape.Cylinder:
                {
                    var blockOffset = posD - Centre;
                    var blockDir = Vector3D.ProjectOnPlane(ref blockOffset, ref Forward);
                    var clampedIntersect = Vector3D.Clamp(posD - blockDir, Centre - EndOffsetAbs, Centre + EndOffsetAbs);
                    var corner = Vector3D.Clamp(clampedIntersect, posD - 0.5, posD + 0.5);

                    distSqr = Vector3D.DistanceSquared(corner, clampedIntersect);
                    if (distSqr > RadiusSqr)
                        return false;

                    var cornerOffset = corner - Centre;
                    var lengthVector = Vector3D.ProjectOnVector(ref cornerOffset, ref Forward);
                    // Measured from the middle of the cylinder
                    if (lengthVector.LengthSquared() > HalfLengthSqr)
                        return false;
                    break;
                }
                case EffectShape.Cuboid:
                {
                    var box = new BoundingBoxD(posD - 0.5, posD + 0.5);
                    if (Obb.Contains(ref box) == ContainmentType.Disjoint)
                        return false;

                    distSqr = Vector3D.DistanceSquared(posD, Obb.Center);
                    break;
                }
                default:
                    return false;
            }

            layer = (int)Math.Ceiling(distSqr);
            return true;
        }
    }

    internal static class GridUtils
    {
        /// <summary>
        /// Worker thread. Reads blocks only through each grid's block index, never the grid itself (except projections).
        /// </summary>
        internal static void GetBlocksInVolume(this ToolComp comp)
        {
            comp.CallbackComplete = false;
            try
            {
                // The mode the scan was started in: the main thread can change comp.Mode while it runs
                var modeData = comp.ModeMap[comp.GridsTaskMode];
                var def = modeData.Definition;
                var data = comp.GridData;
                var toolValues = data.Values ?? comp.GetToolValues(modeData.Definition);

                for (int i = 0; i < data.Grids.Count; i++)
                {
                    var grid = data.Grids[i];
                    var index = data.Indexes[i];
                    var gridMatrixNI = grid.PositionComp.WorldMatrixNormalizedInv;
                    var localCentre = grid.WorldToGridScaledLocal(data.Position);
                    Vector3D localForward;
                    Vector3D.TransformNormal(ref data.Forward, ref gridMatrixNI, out localForward);

                    var gridSizeR = grid.GridSizeR;
                    var radius = toolValues.BoundingRadius * gridSizeR;

                    Vector3D minExtent;
                    Vector3D maxExtent;
                    var obb = default(MyOrientedBoundingBoxD);

                    if (def.EffectShape == EffectShape.Cuboid)
                    {
                        Vector3D localUp;
                        Vector3D.TransformNormal(ref data.Up, ref gridMatrixNI, out localUp);
                        var orientation = Quaternion.CreateFromForwardUp(localForward, localUp);

                        // Local to this job: the main thread uses its own boxes for the same tool
                        obb = new MyOrientedBoundingBoxD(localCentre, toolValues.HalfExtent * gridSizeR, orientation);
                        var box = obb.GetAABB();

                        minExtent = localCentre - box.HalfExtents;
                        maxExtent = localCentre + box.HalfExtents;

                        if (def.Debug)
                        {
                            var gridSize = grid.GridSize;
                            var drawBox = new BoundingBoxD(minExtent * gridSize, maxExtent * gridSize);
                            var drawObb = new MyOrientedBoundingBoxD(drawBox, grid.PositionComp.LocalMatrixRef);
                            comp.DrawBoxes.Add(new MyTuple<MyOrientedBoundingBoxD, Color>(drawObb, Color.LightBlue));
                        }
                    }
                    else
                    {
                        minExtent = localCentre - radius;
                        maxExtent = localCentre + radius;
                    }

                    var min = Vector3I.Max(Vector3I.Round(minExtent), grid.Min);
                    var max = Vector3I.Min(Vector3I.Round(maxExtent), grid.Max);

                    // Welders only need damaged blocks, except on projections (which have no index)
                    var damagedOnly = comp.GridsTaskMode == ToolMode.Weld;

                    ShapeTest test;
                    switch (def.EffectShape)
                    {
                        case EffectShape.Sphere:
                            test = ShapeTest.Sphere(localCentre, radius);
                            comp.ScanVolume(data, grid, index, min, max, ref test, damagedOnly);
                            break;
                        case EffectShape.Cylinder:
                            test = ShapeTest.Cylinder(localCentre, localForward, toolValues.Radius * gridSizeR, toolValues.Length * gridSizeR);
                            comp.ScanVolume(data, grid, index, min, max, ref test, damagedOnly);
                            break;
                        case EffectShape.Cuboid:
                            test = ShapeTest.Cuboid(obb);
                            comp.ScanVolume(data, grid, index, min, max, ref test, damagedOnly);
                            break;
                        case EffectShape.Line:
                            comp.GetBlocksOverlappingLine(data, grid, index, data.Position, data.Position + data.Forward * toolValues.Length);
                            break;
                        case EffectShape.Ray:
                            comp.GetBlockInRayPath(data, grid, index, data.Position + data.Forward * (data.RayLength + 0.01));
                            break;
                        default:
                            break;
                    }

                    if (index != null && index == data.RescanIndex)
                        index.FindDamageMismatches(data.DamageFixes);

                    data.HitBlocksHash.Clear();
                }
            }
            catch (Exception ex)
            {
                comp.Session.Logs.LogException(ex);
            }
        }

        /// <summary>
        /// Worker thread. Walks whichever is smaller: the cells of the volume, or the grid's (damaged) blocks.
        /// </summary>
        private static void ScanVolume(this ToolComp comp, GridData data, MyCubeGrid grid, BlockIndex index,
            Vector3I min, Vector3I max, ref ShapeTest test, bool damagedOnly)
        {
            if (min.X > max.X || min.Y > max.Y || min.Z > max.Z)
                return;

            var cellCount = (long)(max.X - min.X + 1) * (max.Y - min.Y + 1) * (max.Z - min.Z + 1);
            if (index != null)
            {
                var blocks = damagedOnly ? index.Damaged : index.Blocks;
                if (blocks.Count < cellCount)
                {
                    for (int b = 0; b < blocks.Count; b++)
                        comp.TestBlock(data, grid, blocks[b], min, max, ref test);
                    return;
                }
            }

            Vector3I pos;
            for (pos.X = min.X; pos.X <= max.X; pos.X++)
            {
                for (pos.Y = min.Y; pos.Y <= max.Y; pos.Y++)
                {
                    for (pos.Z = min.Z; pos.Z <= max.Z; pos.Z++)
                    {
                        int layer;
                        if (!test.Test(ref pos, out layer))
                            continue;

                        var slim = GetBlockAt(grid, index, ref pos);
                        if (slim != null)
                            comp.AddCandidate(data, grid, slim, layer);
                    }
                }
            }
        }

        /// <summary>
        /// Worker thread. Tests a block's own cells in the same order as the cell walk, so the layer is the same.
        /// </summary>
        private static void TestBlock(this ToolComp comp, GridData data, MyCubeGrid grid, IMySlimBlock slim,
            Vector3I min, Vector3I max, ref ShapeTest test)
        {
            if (slim.CubeGrid != grid)
                return;

            var bMin = Vector3I.Max(slim.Min, min);
            var bMax = Vector3I.Min(slim.Max, max);

            Vector3I pos;
            for (pos.X = bMin.X; pos.X <= bMax.X; pos.X++)
            {
                for (pos.Y = bMin.Y; pos.Y <= bMax.Y; pos.Y++)
                {
                    for (pos.Z = bMin.Z; pos.Z <= bMax.Z; pos.Z++)
                    {
                        int layer;
                        if (!test.Test(ref pos, out layer))
                            continue;

                        comp.AddCandidate(data, grid, slim, layer);
                        return;
                    }
                }
            }
        }

        private static IMySlimBlock GetBlockAt(MyCubeGrid grid, BlockIndex index, ref Vector3I pos)
        {
            if (index != null)
            {
                IMySlimBlock indexed;
                return index.Cells.TryGetValue(pos, out indexed) && indexed.CubeGrid == grid ? indexed : null;
            }

            MyCube cube;
            return grid.TryGetCube(pos, out cube) ? cube.CubeBlock : null;
        }

        /// <summary>
        /// Worker thread. The filters every candidate block goes through, then adds it to its work layer.
        /// </summary>
        private static void AddCandidate(this ToolComp comp, GridData data, MyCubeGrid grid, IMySlimBlock slim, int layer)
        {
            if (!data.HitBlocksHash.Add(slim))
                return;

            if (slim.FatBlock != null && slim.FatBlock.MarkedForClose)
                return;

            var projector = grid.Projector as IMyProjector;
            if (projector != null)
            {
                var diff = Math.Abs(slim.Dithering + 0.25f);
                if (diff > 0.24f)
                    return;
            }
            else if (comp.GridsTaskMode == ToolMode.Weld && slim.IsFullIntegrity && !slim.HasDeformation)
                return;

            var colour = projector?.SlimBlock.ColorMaskHSV ?? slim.ColorMaskHSV;
            if (comp.UseWorkColour && colour.PackHSVToUint() != comp.WorkColourPacked)
                return;

            comp.AddToLayer(slim, layer);
        }

        private static void AddToLayer(this ToolComp comp, IMySlimBlock slim, int layer)
        {
            comp.MaxLayer = Math.Max(layer, comp.MaxLayer);

            List<IMySlimBlock> list;
            if (!comp.HitBlockLayers.TryGetValue(layer, out list))
            {
                list = new List<IMySlimBlock>();
                comp.HitBlockLayers[layer] = list;
            }
            list.Add(slim);
        }

        private static void GetBlocksOverlappingLine(this ToolComp comp, GridData data, MyCubeGrid grid, BlockIndex index,
            Vector3D start, Vector3D end)
        {
            var hitPositions = data.LinePositions;
            hitPositions.Clear();
            grid.RayCastCells(start, end, hitPositions);

            for (int i = 0; i < hitPositions.Count; i++)
            {
                var pos = hitPositions[i];
                var slim = GetBlockAt(grid, index, ref pos);
                if (slim == null)
                    continue;

                var layer = (int)Math.Ceiling(Vector3D.DistanceSquared(start, grid.GridIntegerToWorld(pos)));
                comp.AddCandidate(data, grid, slim, layer);
            }
            hitPositions.Clear();
        }

        private static void GetBlockInRayPath(this ToolComp comp, GridData data, MyCubeGrid grid, BlockIndex index,
            Vector3D pos)
        {
            var localPos = Vector3D.Transform(pos, grid.PositionComp.WorldMatrixNormalizedInv);
            var cellPos = Vector3I.Round(localPos * grid.GridSizeR);

            var slim = GetBlockAt(grid, index, ref cellPos);
            if (slim == null)
                return;

            comp.AddCandidate(data, grid, slim, (int)Math.Ceiling(data.RayLength));
        }

        /// <summary>The scan's callback (main thread)</summary>
        internal static void OnGetBlocksComplete(this ToolComp comp) => OnGetBlocksComplete(comp, true);

        internal static void OnGetBlocksComplete(this ToolComp comp, bool scanned)
        {
            var session = comp.Session;

            try
            {
                var modeData = comp.ModeMap[comp.Mode];
                var def = modeData.Definition;
                var workSet = comp.WorkSet;
                var cacheLayer = comp.CacheLayer;

                comp.GridData.Clean();

                // The tool was removed while its job ran: do no work for it
                if (comp.Closed)
                    return;

                // Turned off while its job ran: no more work, and nothing is remembered for later
                // As UpdateTool decides: a block must be functional, powered and enabled; a tracking turret works while aligned on a target
                var turret = modeData.Turret;
                var aligned = comp._trackTargets && modeData.Definition.IsTurret && turret != null && turret.IsValid && turret.HasTarget && turret.Aligned;
                var operational = !comp.IsBlock || comp.Functional && comp.Powered && comp.Enabled;
                var stillShooting = operational && (comp._activated || aligned || comp.GunBase.Shooting || !comp.IsBlock && comp.HandTool.IsShooting);
                if (!stillShooting)
                {
                    workSet.Clear();
                    return;
                }

                // The mode changed while the scan ran: its grids were picked for the old mode (a weld scan keeps
                // projections and protected grids), so nothing is worked this pass
                if (comp.Mode != comp.GridsTaskMode)
                {
                    workSet.Clear();
                    return;
                }

                // Remembered blocks are worked first. The set is rebuilt from the blocks worked in this pass,
                // so it never holds more than one pass worth of blocks and never holds blocks that stopped progressing.
                cacheLayer.Clear();
                if (def.CacheBlocks && comp.Mode != ToolMode.Drill)
                {
                    for (int s = 0; s < workSet.Count; s++)
                    {
                        var slim = workSet[s];
                        var grid = slim?.CubeGrid;
                        if (grid == null || grid.MarkedForClose || slim.FatBlock != null && slim.FatBlock.MarkedForClose || slim.IsFullyDismounted)
                            continue;

                        if (comp.Mode == ToolMode.Weld && ((MyCubeGrid)grid).Projector == null && slim.IsFullIntegrity && !slim.HasDeformation)
                            continue;

                        cacheLayer.Add(slim);
                    }
                }
                workSet.Clear();

                if (cacheLayer.Count > 0 || comp.HitBlockLayers.Count > 0)
                {
                    switch (comp.Mode)
                    {
                        case ToolMode.Drill:
                            break;
                        case ToolMode.Grind:
                            comp.GrindBlocks();
                            break;
                        case ToolMode.Weld:
                            if (def.Rate > 4)
                            {
                                comp.WeldBlocksBulk();
                                break;
                            }
                            comp.WeldBlocks();
                            break;
                        default:
                            break;
                    }
                }

                // While the scan's blocks are held: what none of them needs leaves the welder
                if (comp.Mode == ToolMode.Weld && session.IsServer && comp.IsBlock && !MyAPIGateway.Session.CreativeMode)
                    comp.PushUnneededParts(scanned);
            }
            catch (Exception ex)
            {
                session.Logs.LogException(ex);
            }
            finally
            {
                try
                {
                    comp.GridData.Clean(); // Also when the work above threw: the index holds must always go
                    session.TempBlocks.Clear();
                    session.MissingComponents.Clear(); // shared by every tool: nothing carries over to the next one
                    comp.ClearHitBlockLayers();
                    comp.CacheLayer.Clear();
                    comp.Processed.Clear();
                    comp.GridActionAllowed.Clear();
                }
                catch (Exception ex)
                {
                    session.Logs.LogException(ex);
                }
                comp.CallbackComplete = true;
            }
        }

        /// <summary>
        /// Layer -1 is the remembered blocks, then the scanned layers from nearest to furthest.
        /// </summary>
        private static List<IMySlimBlock> GetWorkLayer(this ToolComp comp, int index)
        {
            if (index < 0)
                return comp.CacheLayer;

            List<IMySlimBlock> layer;
            return comp.HitBlockLayers.TryGetValue(index, out layer) ? layer : null;
        }

        /// <summary>
        /// Safe zone check for the target grid, once per grid per work pass.
        /// The ModAPI IncreaseMountLevel does not report a safe zone refusal, so it is checked here first.
        /// </summary>
        private static bool IsGridActionAllowed(this ToolComp comp, MyCubeGrid grid, ulong steamId)
        {
            bool allowed;
            if (comp.GridActionAllowed.TryGetValue(grid, out allowed))
                return allowed;

            // Grinding never touches projections or grids the server protects, whatever put the block in the work set
            if (comp.Mode == ToolMode.Grind && (grid.Projector != null || grid.Immune || !grid.DestructibleBlocks))
                allowed = false;
            else
                allowed = MySessionComponentSafeZones.IsActionAllowed(grid, Utils.Utils.CastHax(MySessionComponentSafeZones.AllowedActions, (int)comp.Mode), 0L, steamId);
            comp.GridActionAllowed[grid] = allowed;
            return allowed;
        }

        private static void MarkTargetFailed(this ToolComp comp, ModeSpecificData modeData, IMySlimBlock slim)
        {
            if (!modeData.Definition.IsTurret || modeData.Turret == null)
                return;

            modeData.Turret.MarkFailed(slim);
            if (modeData.Turret.ActiveTarget == slim)
                modeData.Turret.DeselectTarget();
        }

        internal static void GrindBlocks(this ToolComp comp)
        {
            var modeData = comp.ModeMap[comp.Mode];
            var def = modeData.Definition;
            var inventory = comp.Inventory;
            var toolValues = comp.GetToolValues(modeData.Definition);
            var maxBlocks = def.Rate;
            var grindRate = MyAPIGateway.Session.GrinderSpeedMultiplier * comp.Session.Rates.Amount(ToolMode.Grind);
            var rawGrindAmount = toolValues.Speed * grindRate;
            // A multiplier above 1 in a definition must not make the amount negative
            var nonFriendlyGrindAmount = Math.Max(0f, (toolValues.Speed - toolValues.Speed * modeData.Definition.NonFriendlyMult) * grindRate);
            var NPCGrindAmount = Math.Max(0f, (toolValues.Speed - toolValues.Speed * modeData.Definition.NPCMult) * grindRate);
            var grindAmount = 0f;
            var ownerId = comp.IsBlock ? comp.BlockTool.OwnerId : comp.HandTool.OwnerIdentityId;
            var steamId = MyAPIGateway.Players.TryGetSteamId(ownerId);
            var toolFaction = MyAPIGateway.Session.Factions.TryGetPlayerFaction(ownerId);

            var count = 0;
            for (int i = -1; i <= comp.MaxLayer; i++)
            {
                var layer = comp.GetWorkLayer(i);
                if (layer == null)
                    continue;

                for (int j = 0; j < layer.Count; j++)
                {
                    if (count >= maxBlocks)
                        return;

                    var slim = layer[j];
                    if (!comp.Processed.Add(slim))
                        continue;
                    var fat = slim.FatBlock;
                    var grid = slim.CubeGrid as MyCubeGrid;
                    if (slim.IsFullyDismounted || grid.MarkedForClose || fat != null && fat.MarkedForClose)
                    {
                        if (def.Debug) comp.DebugDrawBlock(slim, Color.Red);
                        continue;
                    }
                    if (comp.Session.IsServer && !comp.IsGridActionAllowed(grid, steamId))
                    {
                        if (def.Debug) comp.DebugDrawBlock(slim, Color.Orange);
                        continue;
                    }

                    grindAmount = rawGrindAmount;

                    var blockOwner = grid.BigOwners != null && grid.BigOwners != null && grid.BigOwners.Count > 0 ? grid.BigOwners[0] : 0;
                    if (modeData.Definition.NPCMult != 0 && comp.Session.NpcIds.Contains(blockOwner))
                    {
                        grindAmount = NPCGrindAmount;
                    }
                    else if (modeData.Definition.NonFriendlyMult != 0)
                    {
                        var rel = comp.GetRelationToPlayer(blockOwner, toolFaction);
                        if (rel == TargetTypes.Hostile || rel == TargetTypes.Neutral)
                            grindAmount = nonFriendlyGrindAmount;
                    }

                    // A definition multiplier of 1 or more leaves nothing to grind: not work, and the block's parts stay
                    if (grindAmount <= 0f)
                        continue;

                    comp.Working = true;
                    count++;

                    var cubeDef = (MyCubeBlockDefinition)slim.BlockDefinition;
                    MyCubeBlockDefinition.PreloadConstructionModels(cubeDef);


                    if (!comp.Session.IsServer)
                    {
                        if (def.CacheBlocks)
                        {
                            var integrityChange = grindAmount * cubeDef.IntegrityPointsPerSec / cubeDef.DisassembleRatio;
                            if (slim.Integrity > integrityChange)
                            {
                                comp.ClientWorkSet.Add(new MyTuple<Vector3I, MyCubeGrid>(slim.Position, grid));
                            }
                        }

                        continue;
                    }

                    MyDamageInformation damageInfo = new MyDamageInformation(false, grindAmount, MyDamageType.Grind, comp.ToolEntity.EntityId);
                    if (slim.UseDamageSystem) comp.Session.Session.DamageSystem.RaiseBeforeDamageApplied(slim, ref damageInfo);


                    if (modeData.Definition.GrindToWaste)
                    {
                        slim.DecreaseMountLevel(damageInfo.Amount, null, false);
                        slim.MoveItemsFromConstructionStockpile(null, MyItemFlags.None);
                    }
                    else
                    {
                        slim.DecreaseMountLevel(damageInfo.Amount, inventory, false);
                        slim.MoveItemsFromConstructionStockpile(inventory, MyItemFlags.None);
                    }

                    if (slim.UseDamageSystem) comp.Session.Session.DamageSystem.RaiseAfterDamageApplied(slim, damageInfo);

                    if (slim.IsFullyDismounted)
                    {
                        if (!modeData.Definition.GrindToWaste)
                        {
                            if (fat != null && fat.HasInventory)
                            {
                                Utils.Utils.EmptyBlockInventories((MyCubeBlock)fat, comp.Inventory, comp.Session.TempInventoryItems);
                            }

                            slim.SpawnConstructionStockpile();
                        }
                        grid.RazeBlock(slim.Min);

                        if (def.Debug) comp.DebugDrawBlock(slim, Color.GreenYellow);
                        continue;
                    }

                    if (def.Debug) comp.DebugDrawBlock(slim, Color.Green);

                    if (def.CacheBlocks)
                    {
                        comp.WorkSet.Add(slim);
                    }

                }

                if (count >= maxBlocks)
                    return;
            }
        }

        internal static void WeldBlocks(this ToolComp comp)
        {
            var modeData = comp.ModeMap[comp.Mode];
            var def = modeData.Definition;
            var inventory = comp.Inventory;
            var toolValues = comp.GetToolValues(modeData.Definition);
            var maxBlocks = def.Rate;
            var ownerId = comp.IsBlock ? comp.BlockTool.OwnerId : comp.HandTool.OwnerIdentityId;
            var steamId = MyAPIGateway.Players.TryGetSteamId(ownerId);

            var missing = comp.Session.MissingComponents;
            var creative = MyAPIGateway.Session.CreativeMode;
            var weldAmount = toolValues.Speed * MyAPIGateway.Session.WelderSpeedMultiplier * comp.Session.Rates.Amount(ToolMode.Weld);

            var count = 0;
            for (int i = -1; i <= comp.MaxLayer; i++)
            {
                var layer = comp.GetWorkLayer(i);
                if (layer == null)
                    continue;

                for (int j = 0; j < layer.Count; j++)
                {
                    if (count >= maxBlocks)
                        return;

                    var slim = layer[j];
                    if (!comp.Processed.Add(slim))
                        continue;
                    var fat = slim.FatBlock;
                    var grid = slim.CubeGrid as MyCubeGrid;
                    if (slim.IsFullyDismounted || grid.MarkedForClose || fat != null && fat.MarkedForClose)
                    {
                        if (def.Debug) comp.DebugDrawBlock(slim, Color.Red);
                        continue;
                    }

                    var projector = grid.Projector as IMyProjector;
                    if (projector == null && slim.IsFullIntegrity && !slim.HasDeformation)
                    {
                        if (def.Debug) comp.DebugDrawBlock(slim, Color.White);
                        continue;
                    }

                    var cubeDef = slim.BlockDefinition as MyCubeBlockDefinition;

                    // The checks that can skip a block come before the pull, so nothing is pulled for a block that is not worked
                    if (projector != null)
                    {
                        // The quick check first (clients check what they can: the effects follow)
                        if (comp.IsBlock && !creative && !ProjectionBuild.BlockToolMayBuildFrom(comp, projector))
                        {
                            comp.MarkTargetFailed(modeData, slim);
                            if (def.Debug) comp.DebugDrawBlock(slim, Color.Yellow);
                            continue;
                        }

                        if (projector.CanBuild(slim, true) != BuildCheckResult.OK)
                        {
                            if (def.Debug) comp.DebugDrawBlock(slim, Color.Yellow);
                            continue;
                        }

                        if (comp.Session.IsServer && steamId > 1 && cubeDef.DLCs != null && cubeDef.DLCs.Length > 0 && !OwnsDLC(cubeDef, steamId))
                        {
                            comp.MarkTargetFailed(modeData, slim);
                            if (def.Debug) comp.DebugDrawBlock(slim, Color.Gold);
                            continue;
                        }
                    }
                    else if (comp.Session.IsServer && !comp.IsGridActionAllowed(grid, steamId))
                    {
                        comp.MarkTargetFailed(modeData, slim);
                        if (def.Debug) comp.DebugDrawBlock(slim, Color.Orange);
                        continue;
                    }

                    missing.Clear();

                    if (projector == null)
                    {
                        slim.GetMissingComponents(missing);
                    }
                    else
                    {
                        var components = cubeDef.Components;
                        if (components != null && components.Length != 0)
                        {
                            var firstComp = components[0].Definition.Id.SubtypeName;
                            if (missing.ContainsKey(firstComp))
                                missing[firstComp] += 1;
                            else missing[firstComp] = 1;
                        }
                    }

                    // (the server pulls: a client's pull is not kept and would mark the conveyor failed)
                    // A built block whose own stock (or the tool) holds its next part is welded anyway, as the game's welders do
                    if (!creative && comp.Session.IsServer && comp.Session.MissingComponents.Count > 0 && !comp.TryPullComponents()
                        && (projector != null || !slim.CanContinueBuild(inventory)))
                    {
                        // A block tool's parts for it go into the block's own stock (as the game's ship welder does), so a full tool
                        // does not keep parts it cannot use. A hand tool's are the player's: the game fills only the block worked.
                        if (projector == null && comp.IsBlock)
                            slim.MoveItemsToConstructionStockpile(inventory);
                        comp.MarkTargetFailed(modeData, slim);
                        if (def.Debug) comp.DebugDrawBlock(slim, Color.Pink);
                        continue;
                    }

                    if (projector != null)
                    {
                        if (!comp.Session.IsServer)
                        {
                            var needed = cubeDef.Components;
                            if (!creative && needed != null && needed.Length != 0 && inventory.GetItemAmount(needed[0].Definition.Id) < 1)
                            {
                                comp.MarkTargetFailed(modeData, slim);
                                continue;
                            }

                            comp.Working = true;
                            count++;

                            if (def.CacheBlocks && !creative)
                            {
                                var newPos = projector.CubeGrid.WorldToGridInteger(grid.GridIntegerToWorld(slim.Position));
                                comp.ClientWorkSet.Add(new MyTuple<Vector3I, MyCubeGrid>(newPos, (MyCubeGrid)projector.CubeGrid));
                            }
                            continue;
                        }

                        var builtBy = comp.IsBlock ? comp.BlockTool.SlimBlock.BuiltBy : ownerId;
                        //Temp check for MP active to avoid NRE in HasClientArmor
                        var buildOwner = comp.Session.IsMultiPlayer ? ownerId : MyAPIGateway.Session.Player.IdentityId;
                        if (!comp.BuildProjected(projector, slim, inventory, buildOwner, builtBy, creative))
                        {
                            comp.MarkTargetFailed(modeData, slim);
                            if (def.Debug) comp.DebugDrawBlock(slim, Color.Pink);
                            continue;
                        }

                        if (def.CacheBlocks)
                        {
                            var pos = projector.CubeGrid.WorldToGridInteger(grid.GridIntegerToWorld(slim.Position));
                            var newSlim = projector.CubeGrid.GetCubeBlock(pos);

                            if (newSlim != null && !newSlim.IsFullIntegrity)
                            {
                                comp.WorkSet.Add(newSlim);
                            }
                        }

                        comp.Working = true;
                        count++;

                        if (def.Debug) comp.DebugDrawBlock(slim, Color.Green);
                        continue;
                    }

                    if (!slim.IsFullIntegrity && !creative && !slim.CanContinueBuild(inventory))
                    {
                        // What a block tool pulled for it goes into the block's own stock, as the game's ship welder does, not left in
                        // the tool. A hand tool's parts are the player's: the game fills only the block worked.
                        if (comp.Session.IsServer && comp.IsBlock)
                            slim.MoveItemsToConstructionStockpile(inventory);
                        comp.MarkTargetFailed(modeData, slim);
                        if (def.Debug) comp.DebugDrawBlock(slim, Color.Blue);
                        continue;
                    }

                    if (!comp.Session.IsServer)
                    {
                        comp.Working = true;
                        count++;

                        if (def.CacheBlocks)
                        {
                            var integrityChange = weldAmount * cubeDef.IntegrityPointsPerSec;
                            if (integrityChange < slim.MaxIntegrity - slim.Integrity)
                            {
                                comp.ClientWorkSet.Add(new MyTuple<Vector3I, MyCubeGrid>(slim.Position, grid));
                            }
                        }

                        continue;
                    }

                    //if (welder != null)
                    //{
                    //    if (slim.WillBecomeFunctional(weldAmount) && !welder.IsWithinWorldLimits(gridComp.Projector, "", cubeDef.PCU - 1))
                    //        continue;
                    //}

                    comp.Working = true;
                    count++;
                    if (def.Debug) comp.DebugDrawBlock(slim, Color.Green);

                    slim.MoveItemsToConstructionStockpile(inventory);

                    slim.IncreaseMountLevel(weldAmount, ownerId, inventory, 0.15f, false);

                    //slim.MoveItemsFromConstructionStockpile(inventory);

                    if (def.CacheBlocks && (!slim.IsFullIntegrity || slim.HasDeformation))
                    {
                        comp.WorkSet.Add(slim);
                    }

                }

                if (count >= maxBlocks)
                    return;
            }
        }

        private static bool TryPullComponents(this ToolComp comp)
        {
            var session = comp.Session;
            var inventory = comp.Inventory;
            var tool = comp.ToolEntity;

            var first = true;
            foreach (var component in session.MissingComponents)
            {
                var required = component.Value;
                var subtype = component.Key;
                var defId = new MyDefinitionId(typeof(MyObjectBuilder_Component), subtype);

                var current = inventory.GetItemAmount(defId);
                var difference = required - current;
                MyFixedPoint pulled;
                if (comp.IsBlock && difference > 0 && !comp.IsPullFailed(subtype) && comp.Fits(defId))
                {
                    pulled = ((MyCubeGrid)comp.BlockTool.CubeGrid).ConveyorSystem.PullItem(defId, difference, tool, inventory, false);
                    current += pulled;
                    if (pulled < 1)
                    {
                        comp.MarkPullFailed(subtype);
                    }
                }

                if (current < 1)
                {
                    if (first)
                        return false;

                    return true;
                }
                first = false;
            }
            return true;
        }

        private static bool OwnsDLC(MyCubeBlockDefinition def, ulong steamId)
        {
            foreach (var dlc in def.DLCs)
            {
                if (!MyAPIGateway.DLC.HasDLC(dlc, steamId))
                    return false;
            }

            return true;
        }

        private static void DebugDrawBlock(this ToolComp comp, IMySlimBlock slim, Color color)
        {
            var grid = (MyCubeGrid)slim.CubeGrid;
            var worldPos = grid.GridIntegerToWorld(slim.Position);
            var matrix = grid.PositionComp.WorldMatrixRef;
            matrix.Translation = worldPos;

            var sizeHalf = grid.GridSizeHalf - 0.05;
            var halfExtent = new Vector3D(sizeHalf, sizeHalf, sizeHalf);
            var bb = new BoundingBoxD(-halfExtent, halfExtent);
            var obb = new MyOrientedBoundingBoxD(bb, matrix);
            comp.DrawBoxes.Add(new MyTuple<MyOrientedBoundingBoxD, Color>(obb, color));
        }

        internal static void WeldBlocksBulk(this ToolComp comp)
        {
            var session = comp.Session;
            var modeData = comp.ModeMap[comp.Mode];
            var def = modeData.Definition;
            var inventory = comp.Inventory;
            var toolValues = comp.GetToolValues(modeData.Definition);
            var tool = comp.ToolEntity;
            var tempBlocks = session.TempBlocks;
            var maxBlocks = def.Rate;
            var ownerId = comp.IsBlock ? comp.BlockTool.OwnerId : comp.HandTool.OwnerIdentityId;
            var steamId = MyAPIGateway.Players.TryGetSteamId(ownerId);

            var missing = session.MissingComponents;
            missing.Clear(); // shared by every tool: only this pass's blocks
            var tempMissing = session.TempMissing;
            var creative = MyAPIGateway.Session.CreativeMode;
            var weldAmount = toolValues.Speed * MyAPIGateway.Session.WelderSpeedMultiplier * session.Rates.Amount(ToolMode.Weld);

            var remaining = maxBlocks;
            int i = -1, j = 0;
            while (remaining > 0 && i <= comp.MaxLayer)
            {
                tempBlocks.Clear();

                var tryCount = 0;
                while (i <= comp.MaxLayer)
                {
                    var layer = comp.GetWorkLayer(i);
                    if (layer == null)
                    {
                        i++;
                        continue;
                    }

                    while (j < layer.Count)
                    {
                        if (tryCount >= remaining)
                            break;

                        var slim = layer[j];
                        j++;

                        if (!comp.Processed.Add(slim))
                            continue;

                        var fat = slim.FatBlock;
                        var grid = slim.CubeGrid as MyCubeGrid;
                        if (slim.IsFullyDismounted || grid.MarkedForClose || fat != null && fat.MarkedForClose)
                        {
                            if (def.Debug) comp.DebugDrawBlock(slim, Color.Red);
                            continue;
                        }

                        var projector = grid.Projector as IMyProjector;
                        if (projector == null && slim.IsFullIntegrity && !slim.HasDeformation)
                        {
                            if (def.Debug) comp.DebugDrawBlock(slim, Color.White);
                            continue;
                        }

                        // The checks that can skip a block come before the pull, so nothing is pulled for a block that is not worked
                        if (projector == null)
                        {
                            if (session.IsServer && !comp.IsGridActionAllowed(grid, steamId))
                            {
                                comp.MarkTargetFailed(modeData, slim);
                                if (def.Debug) comp.DebugDrawBlock(slim, Color.Orange);
                                continue;
                            }

                            tempMissing.Clear();
                            slim.GetMissingComponents(tempMissing);
                            string firstMissing = null;
                            foreach (var key in tempMissing.Keys)
                            {
                                firstMissing = key;
                                break;
                            }

                            // Skipped only while this tool's pull failed and it has none of it itself
                            if (!creative && firstMissing != null && comp.IsPullFailed(firstMissing)
                                && inventory.GetItemAmount(new MyDefinitionId(typeof(MyObjectBuilder_Component), firstMissing)) < 1
                                && !slim.CanContinueBuild(inventory))
                            {
                                comp.MarkTargetFailed(modeData, slim);
                                if (def.Debug) comp.DebugDrawBlock(slim, Color.Pink);
                                continue;
                            }

                            foreach (var item in tempMissing)
                            {
                                var key = item.Key;
                                var value = item.Value;
                                if (missing.ContainsKey(key))
                                {
                                    missing[key] += value;
                                    continue;
                                }
                                missing[key] = value;
                            }

                            tempBlocks.Add(slim);
                            tryCount++;

                            continue;
                        }

                        var cubeDef = slim.BlockDefinition as MyCubeBlockDefinition;
                        // The quick check first (clients check what they can: the effects follow)
                        if (comp.IsBlock && !creative && !ProjectionBuild.BlockToolMayBuildFrom(comp, projector))
                        {
                            comp.MarkTargetFailed(modeData, slim);
                            if (def.Debug) comp.DebugDrawBlock(slim, Color.Yellow);
                            continue;
                        }

                        if (projector.CanBuild(slim, true) != BuildCheckResult.OK)
                        {
                            if (def.Debug) comp.DebugDrawBlock(slim, Color.Yellow);
                            continue;
                        }

                        if (session.IsServer && steamId > 1 && cubeDef.DLCs != null && cubeDef.DLCs.Length > 0 && !OwnsDLC(cubeDef, steamId))
                        {
                            comp.MarkTargetFailed(modeData, slim);
                            if (def.Debug) comp.DebugDrawBlock(slim, Color.Gold);
                            continue;
                        }

                        var components = cubeDef.Components;
                        if (components != null && components.Length != 0)
                        {
                            var firstComp = components[0].Definition.Id.SubtypeName;
                            if (!creative && comp.IsPullFailed(firstComp) && inventory.GetItemAmount(components[0].Definition.Id) < 1)
                            {
                                comp.MarkTargetFailed(modeData, slim);
                                if (def.Debug) comp.DebugDrawBlock(slim, Color.Pink);
                                continue;
                            }

                            if (missing.ContainsKey(firstComp))
                                missing[firstComp] += 1;
                            else missing[firstComp] = 1;

                            tempBlocks.Add(slim);
                            tryCount++;
                        }
                    }

                    if (tryCount >= remaining)
                        break;

                    i++;
                    j = 0;
                }

                foreach (var component in missing)
                {
                    var required = component.Value;
                    if (required == 0)
                    {
                        comp.Session.Logs.WriteLine("Required component is zero");
                        continue;
                    }

                    var subtype = component.Key;
                    MyDefinitionId defId = new MyDefinitionId(typeof(MyObjectBuilder_Component), subtype);

                    var current = inventory.GetItemAmount(defId);
                    var difference = required - current;
                    if (!creative && comp.Session.IsServer && comp.IsBlock && difference > 0 && !comp.IsPullFailed(subtype) && comp.Fits(defId))
                    {
                        var pulled = ((MyCubeGrid)comp.BlockTool.CubeGrid).ConveyorSystem.PullItem(defId, difference, tool, inventory, false);
                        current += pulled;
                        if (pulled < 1)
                        {
                            comp.MarkPullFailed(subtype);
                        }
                    }

                }
                missing.Clear();

                var successCount = 0;
                for (int k = 0; k < tempBlocks.Count; k++)
                {
                    var slim = tempBlocks[k];
                    var grid = (MyCubeGrid)slim.CubeGrid;

                    var cubeDef = slim.BlockDefinition as MyCubeBlockDefinition;
                    if (grid.Projector != null)
                    {
                        var projector = (IMyProjector)grid.Projector;

                        if (!comp.Session.IsServer)
                        {
                            var needed = cubeDef.Components;
                            if (!creative && needed != null && needed.Length != 0 && inventory.GetItemAmount(needed[0].Definition.Id) < 1)
                            {
                                comp.MarkTargetFailed(modeData, slim);
                                continue;
                            }

                            comp.Working = true;
                            successCount++;

                            if (def.CacheBlocks && !creative)
                            {
                                var slimPos = projector.CubeGrid.WorldToGridInteger(slim.CubeGrid.GridIntegerToWorld(slim.Position));
                                comp.ClientWorkSet.Add(new MyTuple<Vector3I, MyCubeGrid>(slimPos, (MyCubeGrid)projector.CubeGrid));
                            }
                            continue;
                        }

                        var builtBy = comp.IsBlock ? comp.BlockTool.SlimBlock.BuiltBy : ownerId;
                        //Temp check for MP active to avoid NRE in HasClientArmor
                        var buildOwner = session.IsMultiPlayer ? ownerId : MyAPIGateway.Session.Player.IdentityId;
                        if (!comp.BuildProjected(projector, slim, inventory, buildOwner, builtBy, creative))
                        {
                            comp.MarkTargetFailed(modeData, slim);
                            if (def.Debug) comp.DebugDrawBlock(slim, Color.Pink);
                            continue;
                        }

                        if (def.CacheBlocks)
                        {
                            var pos = projector.CubeGrid.WorldToGridInteger(slim.CubeGrid.GridIntegerToWorld(slim.Position));
                            var newSlim = projector.CubeGrid.GetCubeBlock(pos);

                            if (newSlim != null && !newSlim.IsFullIntegrity)
                            {
                                comp.WorkSet.Add(newSlim);
                            }
                        }
                        comp.Working = true;
                        successCount++;

                        if (def.Debug) comp.DebugDrawBlock(slim, Color.Green);
                        continue;
                    }

                    if (!slim.IsFullIntegrity && !creative && !slim.CanContinueBuild(inventory))
                    {
                        // What a block tool pulled for it goes into the block's own stock, as the game's ship welder does, not left in
                        // the tool. A hand tool's parts are the player's: the game fills only the block worked.
                        if (session.IsServer && comp.IsBlock)
                            slim.MoveItemsToConstructionStockpile(inventory);
                        comp.MarkTargetFailed(modeData, slim);
                        if (def.Debug) comp.DebugDrawBlock(slim, Color.Blue);
                        continue;
                    }

                    if (!session.IsServer)
                    {
                        comp.Working = true;
                        successCount++;

                        var integrityChange = weldAmount * cubeDef.IntegrityPointsPerSec;
                        if (def.CacheBlocks && integrityChange < slim.MaxIntegrity - slim.Integrity)
                            comp.ClientWorkSet.Add(new MyTuple<Vector3I, MyCubeGrid>(slim.Position, grid));

                        continue;
                    }

                    //if (welder != null)
                    //{
                    //    if (slim.WillBecomeFunctional(weldAmount) && !welder.IsWithinWorldLimits(gridComp.Projector, "", cubeDef.PCU - 1))
                    //        continue;
                    //}

                    comp.Working = true;
                    successCount++;
                    if (def.Debug) comp.DebugDrawBlock(slim, Color.Green);

                    slim.MoveItemsToConstructionStockpile(inventory);

                    slim.IncreaseMountLevel(weldAmount, ownerId, inventory, 0.15f, false);
                    //slim.MoveItemsFromConstructionStockpile(inventory);

                    if (def.CacheBlocks && (!slim.IsFullIntegrity || slim.HasDeformation))
                    {
                        comp.WorkSet.Add(slim);
                    }
                }

                remaining -= successCount;
            }

        }

        #region Turret targeting

        /// <summary>
        /// Worker thread. Same scan as the tool's work, in the turret's target sphere.
        /// </summary>
        internal static void GetBlockTargets(this ToolComp comp)
        {
            comp.CallbackComplete = false;
            try
            {
                var modeData = comp.ModeMap[comp.GridsTaskMode];
                var def = modeData.Definition;
                var data = comp.GridData;

                for (int i = 0; i < data.Grids.Count; i++)
                {
                    var grid = data.Grids[i];
                    var index = data.Indexes[i];
                    var localCentre = grid.WorldToGridScaledLocal(data.Position);
                    var radius = def.Turret.TargetSphere.Radius * grid.GridSizeR;

                    var min = Vector3I.Max(Vector3I.Round(localCentre - radius), grid.Min);
                    var max = Vector3I.Min(Vector3I.Round(localCentre + radius), grid.Max);

                    var test = ShapeTest.Sphere(localCentre, radius);
                    comp.ScanVolume(data, grid, index, min, max, ref test, comp.GridsTaskMode == ToolMode.Weld);

                    if (index != null && index == data.RescanIndex)
                        index.FindDamageMismatches(data.DamageFixes);

                    data.HitBlocksHash.Clear();
                }
            }
            catch (Exception ex)
            {
                comp.Session.Logs.LogException(ex);
            }
        }

        internal static void OnGetBlockTargetsComplete(this ToolComp comp)
        {
            var session = comp.Session;
            TurretComp turret = null;
            try
            {
                // The turret that started the scan; its targets were picked for that mode only
                ModeSpecificData started;
                turret = comp.ModeMap.TryGetValue(comp.GridsTaskMode, out started) ? started.Turret : null;
                if (turret == null || comp.Closed || comp.Mode != comp.GridsTaskMode)
                    return;

                // Furthest first: SelectNewTarget takes targets from the end of the list
                for (int i = comp.MaxLayer; i >= 0; i--)
                {
                    List<IMySlimBlock> layer;
                    if (!comp.HitBlockLayers.TryGetValue(i, out layer))
                        continue;

                    for (int j = 0; j < layer.Count; j++)
                    {
                        var slim = layer[j];
                        var fat = slim.FatBlock;
                        var grid = slim.CubeGrid as MyCubeGrid;
                        if (slim.IsFullyDismounted || grid.MarkedForClose || fat != null && fat.MarkedForClose)
                            continue;

                        if (turret.IsOnCooldown(slim))
                            continue;

                        turret.Targets.Add(slim);
                    }
                }
            }
            catch (Exception ex)
            {
                session.Logs.LogException(ex);
            }
            finally
            {
                try
                {
                    // After a mode change the turret's targets were cleared for a new scan at once; no back-off
                    if (comp.Mode == comp.GridsTaskMode)
                        turret?.OnRefreshComplete();
                    comp.GridData.Clean();
                    comp.ClearHitBlockLayers();
                }
                catch (Exception ex)
                {
                    session.Logs.LogException(ex);
                }
                comp.CallbackComplete = true;
            }
        }

        #endregion
    }
}
