using ParallelTasks;
using Sandbox.Definitions;
using Sandbox.Game.Entities;
using System;
using System.Collections.Generic;
using ToolCore.Comp;
using ToolCore.Definitions.Serialised;
using ToolCore.Session;
using ToolCore.Utils;
using VRage;
using VRage.ModAPI;
using VRage.Voxels;
using VRageMath;
using PositionData = ToolCore.Comp.ToolComp.PositionData;
using StorageInfo = ToolCore.Comp.ToolComp.StorageInfo;

namespace ToolCore
{
    internal class DrillData : WorkData
    {
        internal IMyVoxelBase Voxel;

        /// <summary>
        /// The job, its tool, and the voxel cells it may read and write (storage coordinates, padded by one cell).
        /// </summary>
        internal ToolComp Comp;
        internal Action<WorkData> Work;
        /// <summary>The running job, so unloading can wait for it.</summary>
        internal ParallelTasks.Task Job;
        /// <summary>The tool's definition and values when the job started; its region was worked out from them.</summary>
        internal Definitions.ToolDefinition Def;
        internal Definitions.ToolDefinition.ActionDefinition Values;

        /// <summary>The admin rates when the job started: voxel cut and ore yield multipliers.</summary>
        internal float Amount = 1f;
        internal float Yield = 1f;
        internal IMyStorage RegionStorage;
        internal BoundingBoxI Region;
        internal Vector3I Min;
        internal Vector3I Max;
        internal Vector3D Origin;
        internal Vector3D Direction;

        /// <summary>
        /// Box of a cuboid drill in voxel storage space. Each job has its own, so jobs started together do not share it.
        /// </summary>
        internal MyOrientedBoundingBoxD Obb;

        /// <summary>
        /// Work layers by distance. The lists are kept between jobs and only emptied.
        /// </summary>
        internal readonly Dictionary<int, List<PositionData>> WorkLayers = new Dictionary<int, List<PositionData>>();
        internal readonly List<StorageInfo> StorageDatas = new List<StorageInfo>();
        private readonly List<StorageInfo> _storageInfoPool = new List<StorageInfo>();
        private int _storageInfosUsed;

        internal void AddToLayer(int index, PositionData data)
        {
            List<PositionData> layer;
            if (!WorkLayers.TryGetValue(index, out layer))
            {
                layer = new List<PositionData>();
                WorkLayers[index] = layer;
            }
            layer.Add(data);
        }

        internal void ClearLayers()
        {
            foreach (var layer in WorkLayers.Values)
                layer.Clear();
        }

        internal StorageInfo AddStorageInfo(Vector3I min, Vector3I max, bool dirty)
        {
            StorageInfo info;
            if (_storageInfosUsed < _storageInfoPool.Count)
            {
                info = _storageInfoPool[_storageInfosUsed];
                info.Min = min;
                info.Max = max;
                info.Dirty = dirty;
            }
            else
            {
                info = new StorageInfo(min, max, dirty);
                _storageInfoPool.Add(info);
            }
            _storageInfosUsed++;
            StorageDatas.Add(info);
            return info;
        }

        /// <summary>
        /// Ore mined by this job. Written only by the worker running the job and merged into the tool on the main thread.
        /// </summary>
        internal readonly Dictionary<string, float> Yields = new Dictionary<string, float>();

        /// <summary>
        /// Voxel read buffer, reused between jobs (Resize keeps the arrays when they are big enough).
        /// </summary>
        internal readonly MyStorageData Storage = new MyStorageData();

        internal void AddYield(string ore, float amount)
        {
            float current;
            Yields.TryGetValue(ore, out current);
            Yields[ore] = current + amount;
        }

        internal void Clean()
        {
            Voxel = null;
            Comp = null;
            Work = null;
            RegionStorage = null;
            Job = default(ParallelTasks.Task);
            Def = null;
            Values = null;
            Amount = 1f;
            Yield = 1f;
            ClearLayers();
            StorageDatas.Clear();
            _storageInfosUsed = 0;
            Yields.Clear();
        }
    }

    internal static class VoxelUtils
    {

        internal static void DrillSphere(this ToolComp comp, WorkData workData)
        {
            try
            {
                var session = comp.Session;
                var def = ((DrillData)workData).Def; // as when the job started: the mode or action can change while it runs
                var drillData = (DrillData)workData;
                var toolValues = ((DrillData)workData).Values;
                var forward = drillData.Direction;
                var radius = toolValues.Radius;
                var extendedRadius = radius + 0.5f;
                var extRadiusSqr = extendedRadius * extendedRadius;

                var voxel = drillData.Voxel;
                var min = drillData.Min;
                var max = drillData.Max;
                var centre = drillData.Origin - (Vector3D)min;

                //if (def.Debug) session.DrawBoxes.ClearImmediate();

                var reduction = (int)(toolValues.Speed * drillData.Amount * 255);
                using ((voxel as MyVoxelBase).Pin())
                {
                    StorageInfo info = null;
                    var data = drillData.Storage;
                    data.Resize(min, max);
                    voxel.Storage.ReadRange(data, MyStorageDataTypeFlags.ContentAndMaterial, 0, min, max);

                    Vector3I pos;
                    MyFixedPoint amount = 0;

                    int content;
                    byte material;

                    var maxLayer = 0;
                    var foundContent = false;
                    for (int i = 0; i < data.SizeLinear; i++)
                    {
                        data.ComputePosition(i, out pos);

                        content = data.Content(i);
                        if (content == 0)
                            continue;

                        var offset = (Vector3D)pos - centre;
                        var distSqr = offset.LengthSquared();
                        if (distSqr > extRadiusSqr)
                            continue;

                        if (!foundContent)
                        {
                            info = drillData.AddStorageInfo(min, max, false);
                            foundContent = true;
                        }

                        var dist = 0f;
                        var radialDist = 0f;
                        switch (def.Pattern)
                        {
                            case WorkOrder.InsideOut:
                                dist = (float)offset.Length();
                                radialDist = dist;
                                break;
                            case WorkOrder.OutsideIn:
                                radialDist = (float)offset.Length();
                                dist = radius - radialDist;
                                break;
                            case WorkOrder.Forward:
                                var displacement = Vector3D.ProjectOnVector(ref offset, ref forward);
                                dist = radius + ((float)displacement.Length() * Math.Sign(Vector3D.Dot(offset, forward)));
                                radialDist = (float)offset.Length();
                                break;
                            case WorkOrder.Backward:
                                displacement = Vector3D.ProjectOnVector(ref offset, ref forward);
                                dist = radius - ((float)displacement.Length() * Math.Sign(Vector3D.Dot(offset, forward)));
                                radialDist = (float)offset.Length();
                                break;
                            default:
                                radialDist = (float)offset.Length(); // the sphere's edge is softened as in the other orders
                                break;
                        }

                        var posData = new PositionData(i, radialDist, info);

                        // Layers start at 0 (OutsideIn on a rotated box measures along the voxel axes and can come out below 0)
                        var roundDist = Math.Max(0, MathHelper.RoundToInt(dist));
                        if (roundDist > maxLayer) maxLayer = roundDist;

                        drillData.AddToLayer(roundDist, posData);
                    }

                    var removedContent = false;
                    for (int i = 0; i <= maxLayer; i++)
                    {
                        List<PositionData> layer;
                        if (!drillData.WorkLayers.TryGetValue(i, out layer))
                            continue;

                        var maxContent = 0;
                        for (int j = 0; j < layer.Count; j++)
                        {
                            var positionData = layer[j];
                            var index = positionData.Index;
                            var distance = positionData.Distance;

                            var overlap = radius + 0.5f - distance;
                            if (overlap <= 0f)
                                continue;

                            content = data.Content(index);
                            material = data.Material(index);

                            var validVoxel = session.MaterialValid[material];

                            var harvestRatio = 1f;
                            var hardness = 1f;
                            var removal = reduction;
                            if (validVoxel)
                            {
                                hardness = session.MaterialHardness[material];
                                if (def.HasMaterialModifiers)
                                {
                                    hardness /= def.MaterialSpeed[material];
                                    harvestRatio = def.MaterialHarvest[material];
                                }
                                removal = (int)(removal / hardness);
                            }
                            removal = Math.Min(removal, content);

                            if (overlap < 1f)
                            {
                                overlap *= 255;
                                var excluded = 255 - MathHelper.FloorToInt(overlap);
                                var excess = content - excluded;
                                if (excess <= 0f)
                                    continue;

                                removal = Math.Min(removal, excess);
                            }

                            if (removal <= 0)
                                continue;

                            if (toolValues.DestroyVoxels)
                                positionData.StorageInfo.Dirty = true; // only a drill that removes voxels changes the storage

                            var effectiveContent = MathHelper.FloorToInt(removal * hardness);
                            maxContent = Math.Max(maxContent, effectiveContent);

                            //if (def.Debug)
                            //{
                            //    var matrix = voxel.PositionComp.WorldMatrixRef;
                            //    matrix.Translation = voxel.PositionLeftBottomCorner;
                            //    data.ComputePosition(index, out pos);
                            //    pos += min;
                            //    var lowerHalf = (Vector3D)pos - 0.475;
                            //    var upperHalf = (Vector3D)pos + 0.475;
                            //    var bbb = new BoundingBoxD(lowerHalf, upperHalf);
                            //    var obb = new MyOrientedBoundingBoxD(bbb, matrix);
                            //    var color = (Color)Vector4.Lerp(Color.Red, Color.Green, overlap);
                            //    session.DrawBoxes.Add(new MyTuple<MyOrientedBoundingBoxD, Color>(obb, color));
                            //}

                            if (!removedContent)
                            {
                                //data.ComputePosition(index, out testPos);
                                //var localPos = (Vector3D)testPos + min;
                                //var voxelMatrix = voxel.PositionComp.WorldMatrixRef;
                                //voxelMatrix.Translation = voxel.PositionLeftBottomCorner;
                                //Vector3D worldPos;
                                //Vector3D.Transform(ref localPos, ref voxelMatrix, out worldPos);
                                //comp.HitInfo.Update(worldPos, voxelDef.MaterialTypeNameHash);

                                removedContent = true;
                                comp.Working = true;
                            }

                            harvestRatio *= toolValues.HarvestRatio * drillData.Yield;
                            var ore = session.MaterialOre[material];
                            if (harvestRatio > 0 && session.IsServer && ore != null)
                            {
                                var yield = harvestRatio * session.MaterialOreRatio[material] * session.VoxelHarvestRatio * removal / 255f;

                                drillData.AddYield(ore, yield);
                            }

							if (toolValues.DestroyVoxels)
							{
								var newContent = content - removal;
								data.Content(index, (byte)newContent);
								if (newContent == 0)
									data.Material(index, byte.MaxValue);
							}
                        }

                        reduction -= maxContent;
                        if (reduction <= 0)
                            break;
                    }

					if (removedContent && toolValues.DestroyVoxels)
					{
						voxel.Storage.WriteRange(data, MyStorageDataTypeFlags.Content, min, max, false);
					}
                }
                drillData.ClearLayers();

            }
            catch(Exception ex)
            {
                comp.Session.Logs.LogException(ex);
            }
        }

        internal static void DrillCylinder(this ToolComp comp, WorkData workData)
        {
            try
            {
                var session = comp.Session;
                var def = ((DrillData)workData).Def; // as when the job started: the mode or action can change while it runs
                var toolValues = ((DrillData)workData).Values;
                var drillData = (DrillData)workData;

                var voxel = drillData.Voxel;
                var min = drillData.Min;
                var max = drillData.Max;

                var forward = drillData.Direction;
                var radius = toolValues.Radius;
                var length = toolValues.Length;
                // The cylinder spans its origin point +- length/2, as the debug drawing and the grid shape show it. The origin
                // was moved back by length/2 (CalculateWorldVectors): its centre is length/2 forward again.
                var centre = drillData.Origin - (Vector3D)min + forward * (length / 2);
                var halfLength = length / 2;

                var lenPlusSqr = Math.Pow(halfLength + 0.5f, 2);
                var lenMinusSqr = Math.Pow(Math.Max(0f, halfLength - 0.5f), 2);
                var radiusPlusSqr = (float)Math.Pow(radius + 0.5f, 2);
                var radiusMinusSqr = (float)Math.Pow(radius - 0.5f, 2);

                var reduction = (int)(toolValues.Speed * drillData.Amount * 255);
                using ((voxel as MyVoxelBase).Pin())
                {
                    var data = drillData.Storage;
                    data.Resize(min, max);
                    voxel.Storage.ReadRange(data, MyStorageDataTypeFlags.ContentAndMaterial, 0, min, max);

                    MyFixedPoint amount = 0;
                    Vector3I pos;

                    byte content;
                    byte material;

                    var maxLayer = 0;
                    for (int i = 0; i < data.SizeLinear; i++)
                    {
                        content = data.Content(i);
                        if (content == 0)
                            continue;

                        data.ComputePosition(i, out pos);

                        var posD = (Vector3D)pos;

                        var offset = (Vector3D)pos - centre;
                        var radial = Vector3D.ProjectOnPlane(ref offset, ref forward);
                        var radialDistSqr = (float)radial.LengthSquared();
                        if (radialDistSqr > radiusPlusSqr)
                            continue;
                        var axial = Vector3D.ProjectOnVector(ref offset, ref forward);
                        var axialDistSqr = (float)axial.LengthSquared();
                        if (axialDistSqr > lenPlusSqr)
                            continue;

                        var axialDist = axialDistSqr > lenMinusSqr ? halfLength + 0.5f - (float)Math.Sqrt(axialDistSqr) : 1f;
                        var radialDist = radialDistSqr > radiusMinusSqr ? radius + 0.5f - (float)Math.Sqrt(radialDistSqr) : 1f;

                        var dist = 0f;
                        switch (def.Pattern)
                        {
                            case WorkOrder.InsideOut:
                                dist = (float)radial.Length();
                                break;
                            case WorkOrder.OutsideIn:
                                dist = radius - (float)radial.Length();
                                break;
                            case WorkOrder.Forward:
                                dist = length + (float)axial.Length() * Math.Sign(Vector3D.Dot(axial, forward));
                                break;
                            case WorkOrder.Backward:
                                dist = length - (float)axial.Length() * Math.Sign(Vector3D.Dot(axial, forward));
                                break;
                            default:
                                break;
                        }

                        var posData = new PositionData(i, axialDist, radialDist);

                        // Layers start at 0 (OutsideIn on a rotated box measures along the voxel axes and can come out below 0)
                        var roundDist = Math.Max(0, MathHelper.RoundToInt(dist));
                        if (roundDist > maxLayer) maxLayer = roundDist;

                        drillData.AddToLayer(roundDist, posData);
                    }

                    var removedContent = false;
                    //MyAPIGateway.Utilities.ShowNotification($"{WorkLayers.Count} layers", 160);
                    for (int i = 0; i <= maxLayer; i++)
                    {
                        List<PositionData> layer;
                        if (!drillData.WorkLayers.TryGetValue(i, out layer))
                            continue;

                        var maxContent = 0;
                        //MyAPIGateway.Utilities.ShowNotification($"{layer.Count} items", 160);
                        for (int j = 0; j < layer.Count; j++)
                        {
                            var positionData = layer[j];
                            var index = positionData.Index;
                            var dist1 = positionData.Distance;
                            var dist2 = positionData.Distance2;

                            content = data.Content(index);
                            material = data.Material(index);

                            var validVoxel = session.MaterialValid[material];

                            var harvestRatio = 1f;
                            var hardness = 1f;
                            var removal = reduction;
                            if (validVoxel)
                            {
                                hardness = session.MaterialHardness[material];
                                if (def.HasMaterialModifiers)
                                {
                                    hardness /= def.MaterialSpeed[material];
                                    harvestRatio = def.MaterialHarvest[material];
                                }
                                removal = (int)(removal / hardness);
                            }
                            removal = Math.Min(removal, content);

                            var overlap = dist1 * dist2;
                            if (overlap < 1f)
                            {
                                overlap *= 255;
                                var excluded = 255 - MathHelper.FloorToInt(overlap);
                                var excess = content - excluded;
                                if (excess <= 0f)
                                    continue;

                                removal = Math.Min(removal, excess);
                            }

                            if (removal <= 0)
                                continue;

                            var effectiveContent = MathHelper.FloorToInt(removal * hardness);
                            maxContent = Math.Max(maxContent, effectiveContent);

                            //if (overlap < 0.5f)
                            //{
                            //    var density = MathHelper.Clamp(overlap, -1, 1) * 0.5 + 0.5;
                            //    removal = (int)(removal * density);
                            //}
                            //else if (distance > i + 0.5f)
                            //{
                            //    var edgeDist = i - distance;
                            //    var density = MathHelper.Clamp(edgeDist, -1, 1) * 0.5 + 0.5;
                            //    var leftover = reduction - removal;
                            //    removal = (int)(removal * density) + leftover;
                            //}

                            if (!removedContent)
                            {
                                removedContent = true;
                                comp.Working = true;
                            }

                            harvestRatio *= toolValues.HarvestRatio * drillData.Yield;
                            var ore = session.MaterialOre[material];
                            if (harvestRatio > 0 && session.IsServer && ore != null)
                            {
                                var yield = removal * harvestRatio * session.MaterialOreRatio[material] * session.VoxelHarvestRatio / 255f;

                                drillData.AddYield(ore, yield);
                            }

							if (toolValues.DestroyVoxels)
							{
								var newContent = content - removal;
								data.Content(index, (byte)newContent);
								if (newContent == 0)
									data.Material(index, byte.MaxValue);
							}
                        }

                        reduction -= maxContent;
                        if (reduction <= 0)
                            break;
                    }

                    if (removedContent && toolValues.DestroyVoxels)
                    {
                        drillData.AddStorageInfo(min, max, true);
						voxel.Storage.WriteRange(data, MyStorageDataTypeFlags.Content, min, max, false);
                    }

                }
                drillData.ClearLayers();
            }
            catch (Exception ex)
            {
                comp.Session.Logs.LogException(ex);
            }
        }

        internal static void DrillLine(this ToolComp comp, WorkData workData)
        {
            try
            {
                var session = comp.Session;
                var def = ((DrillData)workData).Def; // as when the job started: the mode or action can change while it runs

                var drillData = (DrillData)workData;
                var toolValues = ((DrillData)workData).Values;
                var origin = drillData.Origin;
                var worldForward = drillData.Direction;
                var length = toolValues.Length;
                var radius = toolValues.Radius;
                if (radius <= 0f)
                    return; // a definition with no radius: the segment loop below would never end
                var radiusMinusSqr = (float)Math.Pow(radius - 0.5f, 2);
                var radiusSqr = radius * radius;
                var halfLenSqr = radiusSqr;
                var reduction = (int)(toolValues.Speed * drillData.Amount * 255);

                var voxel = drillData.Voxel;
                var size = voxel.Storage.Size - Vector3I.One; // the last cell in the storage


                var totalLen = 0f;
                var segmentLen = 2f * radius;

                //comp.Session.DrawBoxes.ClearImmediate();

                Vector3I pos = new Vector3I();

                byte content;
                byte material;

                Vector3D localForward;
                var matrixNI = voxel.PositionComp.WorldMatrixNormalizedInv;
                Vector3D.TransformNormal(ref worldForward, ref matrixNI, out localForward);
                var voxelWorldExtent = Vector3D.TransformNormal((voxel as MyVoxelBase).SizeInMetresHalf, voxel.WorldMatrix);

                var maxLayer = 0;
                using ((voxel as MyVoxelBase).Pin())
                {
                    while (totalLen < toolValues.Length)
                    {
                        totalLen += segmentLen;
                        var centreLen = totalLen - radius;

                        var worldCentre = origin + worldForward * centreLen;
                        var localCentre = Vector3D.Transform(worldCentre + voxelWorldExtent, voxel.WorldMatrixNormalizedInv);

                        var minExtent = Vector3I.Round(localCentre - radius - 1);
                        var maxExtent = Vector3I.Round(localCentre + radius + 1);

                        var min = Vector3I.Max(minExtent, Vector3I.Zero);
                        var max = Vector3I.Min(maxExtent, size);
                        // This segment lies outside the storage on some axis: nothing to cut here, the next one may be inside
                        if (min.X > max.X || min.Y > max.Y || min.Z > max.Z)
                            continue;

                        StorageInfo info = null;
                        var data = drillData.Storage;
                        data.Resize(min, max);
                        voxel.Storage.ReadRange(data, MyStorageDataTypeFlags.ContentAndMaterial, 0, min, max);

                        var foundContent = false;
                        for (int i = min.X; i <= max.X; i++)
                        {
                            pos.X = i;
                            for (int j = min.Y; j <= max.Y; j++)
                            {
                                pos.Y = j;
                                for (int k = min.Z; k <= max.Z; k++)
                                {
                                    pos.Z = k;

                                    var relativePos = pos - min;
                                    var index = data.ComputeLinear(ref relativePos);
                                    if (index < 0 || index >= data.SizeLinear)
                                        continue;

                                    content = data.Content(index);
                                    if (content == 0)
                                        continue;

                                    var offset = (Vector3D)pos - localCentre;
                                    var radial = Vector3D.ProjectOnPlane(ref offset, ref localForward);
                                    var radialDistSqr = (float)radial.LengthSquared();
                                    if (radialDistSqr > radiusSqr)
                                        continue;
                                    var axial = Vector3D.ProjectOnVector(ref offset, ref localForward);
                                    var axialDistSqr = (float)axial.LengthSquared();
                                    if (axialDistSqr > halfLenSqr)
                                        continue;

                                    var centreLenMinus = centreLen - 0.5f;
                                    var axialDist = axialDistSqr > (centreLenMinus * centreLenMinus) ? centreLen + 0.5f - (float)Math.Sqrt(axialDistSqr) : 1f;
                                    var radialDist = radialDistSqr > radiusMinusSqr ? radius + 0.5f - (float)Math.Sqrt(radialDistSqr) : 1f;

                                    if (!foundContent)
                                    {
                                        info = drillData.AddStorageInfo(min, max, false);
                                        foundContent = true;
                                    }

                                    var dist = 0f;
                                    switch (def.Pattern)
                                    {
                                        case WorkOrder.InsideOut:
                                            dist = (float)radial.Length();
                                            break;
                                        case WorkOrder.OutsideIn:
                                            dist = radius - (float)radial.Length();
                                            break;
                                        case WorkOrder.Forward:
                                            dist = centreLen + (float)axial.Length() * Math.Sign(Vector3D.Dot(axial, localForward));
                                            break;
                                        case WorkOrder.Backward:
                                            dist = centreLen - (float)axial.Length() * Math.Sign(Vector3D.Dot(axial, localForward));
                                            break;
                                        default:
                                            break;
                                    }

                                    var posData = new PositionData(index, axialDist, radialDist, info);

                                    var roundDist = MathHelper.RoundToInt(dist);
                                    if (roundDist > maxLayer) maxLayer = roundDist;

                                    drillData.AddToLayer(roundDist, posData);

                                    //if (Debug)
                                    //{
                                    //    var matrix = voxel.PositionComp.WorldMatrixRef;
                                    //    matrix.Translation = voxel.PositionLeftBottomCorner;
                                    //    var lowerHalf = (Vector3D)testPos - 0.5;
                                    //    var upperHalf = (Vector3D)testPos + 0.5;
                                    //    var bbb = new BoundingBoxD(lowerHalf, upperHalf);
                                    //    var obb = new MyOrientedBoundingBoxD(bbb, matrix);
                                    //    DrawBoxes.Add(new MyTuple<MyOrientedBoundingBoxD, int>(obb, StorageDatas.Count % 4));
                                    //}

                                }
                            }
                        }

                        if ((int)def.Pattern <= 2)
                            reduction = (int)(toolValues.Speed * drillData.Amount * 255);

                        var hit = false;
                        for (int i = 0; i <= maxLayer; i++)
                        {
                            List<PositionData> layer;
                            if (!drillData.WorkLayers.TryGetValue(i, out layer))
                                continue;

                            var maxContent = 0;
                            for (int j = 0; j < layer.Count; j++)
                            {
                                var posData = layer[j];
                                var index = posData.Index;
                                var dist1 = posData.Distance;
                                var dist2 = posData.Distance2;

                                content = data.Content(index);
                                material = data.Material(index);

                                var validVoxel = session.MaterialValid[material];

                                var harvestRatio = 1f;
                                var hardness = 1f;
                                var removal = reduction;
                                if (validVoxel)
                                {
                                    hardness = session.MaterialHardness[material];
                                    if (def.HasMaterialModifiers)
                                    {
                                        hardness /= def.MaterialSpeed[material];
                                        harvestRatio = def.MaterialHarvest[material];
                                    }
                                    removal = (int)(removal / hardness);
                                }
                                removal = Math.Min(removal, content);

                                var overlap = dist1 * dist2;
                                if (overlap < 1f)
                                {
                                    overlap *= 255;
                                    var excluded = 255 - MathHelper.FloorToInt(overlap);
                                    var excess = content - excluded;
                                    if (excess <= 0f)
                                        continue;

                                    removal = Math.Min(removal, excess);
                                }

                                if (removal <= 0)
                                    continue;

                                if (toolValues.DestroyVoxels)
                                    posData.StorageInfo.Dirty = true; // only a drill that removes voxels changes the storage

                                var effectiveContent = MathHelper.FloorToInt(removal * hardness);
                                maxContent = Math.Max(maxContent, effectiveContent);

                                if (!hit)
                                {
                                    hit = true;
                                    comp.Working = true;
                                }

                                harvestRatio *= toolValues.HarvestRatio * drillData.Yield;
                                var ore = session.MaterialOre[material];
                                if (harvestRatio > 0 && session.IsServer && ore != null)
                                {
                                    var yield = removal * harvestRatio * session.MaterialOreRatio[material] * session.VoxelHarvestRatio / 255f;
                                    drillData.AddYield(ore, yield);
                                }

    							if (toolValues.DestroyVoxels)
    							{
    								var newContent = content - removal;
    								data.Content(index, (byte)newContent);
    								if (newContent == 0)
    									data.Material(index, byte.MaxValue);
    							}
                            }

                            reduction -= maxContent;
                            if (reduction <= 0)
                                break;
                        }
                        drillData.ClearLayers();

                        if (hit && toolValues.DestroyVoxels)
                        {
                            voxel.Storage.WriteRange(data, MyStorageDataTypeFlags.Content, min, max, false);
                        }

                        if (reduction <= 0 && (int)def.Pattern > 2)
                            break;
                    }
                }
            }
            catch (Exception ex)
            {
                comp.Session.Logs.LogException(ex);
            }
        }

        internal static void DrillCuboid(this ToolComp comp, WorkData workData)
        {
            try
            {
                var session = comp.Session;
                var def = ((DrillData)workData).Def; // as when the job started: the mode or action can change while it runs
                var drillData = (DrillData)workData;
                var toolValues = ((DrillData)workData).Values;
                var forward = drillData.Direction;
                var radius = toolValues.BoundingRadius;
                var hE = toolValues.HalfExtent;

                var voxel = drillData.Voxel;
                var min = drillData.Min;
                var max = drillData.Max;
                var centre = drillData.Origin;

                //if (def.Debug) session.DrawBoxes.ClearImmediate();

                var reduction = (int)(toolValues.Speed * drillData.Amount * 255);
                using ((voxel as MyVoxelBase).Pin())
                {
                    var data = drillData.Storage;
                    data.Resize(min, max);
                    voxel.Storage.ReadRange(data, MyStorageDataTypeFlags.ContentAndMaterial, 0, min, max);

                    Vector3I pos;
                    MyFixedPoint amount = 0;

                    int content;
                    byte material;

                    var maxLayer = 0;
                    var obb = drillData.Obb;
                    for (int i = 0; i < data.SizeLinear; i++)
                    {
                        content = data.Content(i);
                        if (content == 0)
                            continue;

                        data.ComputePosition(i, out pos);

                        var posD = (Vector3D)pos + min;
                        var minPos = posD - 0.5;
                        var box = new BoundingBoxD(minPos, minPos + 1);

                        var containment = obb.Contains(ref box);

                        if (containment == ContainmentType.Disjoint)
                            continue;

                        var offset = posD - centre;

                        var dist = 0f;
                        switch (def.Pattern)
                        {
                            case WorkOrder.InsideOut:
                                dist = (float)Vector3D.Abs(posD - centre).Sum;
                                break;
                            case WorkOrder.OutsideIn:
                                dist = hE.Sum - (float)Vector3D.Abs(posD - centre).Sum;
                                break;
                            case WorkOrder.Forward:
                                var displacement = Vector3D.ProjectOnVector(ref offset, ref forward);
                                dist = radius + (float)displacement.Length() * Math.Sign(Vector3D.Dot(offset, forward));
                                break;
                            case WorkOrder.Backward:
                                displacement = Vector3D.ProjectOnVector(ref offset, ref forward);
                                dist = radius - (float)displacement.Length() * Math.Sign(Vector3D.Dot(offset, forward));
                                break;
                            default:
                                break;
                        }

                        var posData = new PositionData(i, dist, minPos, containment == ContainmentType.Contains);

                        // Layers start at 0 (OutsideIn on a rotated box measures along the voxel axes and can come out below 0)
                        var roundDist = Math.Max(0, MathHelper.RoundToInt(dist));
                        if (roundDist > maxLayer) maxLayer = roundDist;

                        drillData.AddToLayer(roundDist, posData);
                    }

                    var removedContent = false;
                    for (int i = 0; i <= maxLayer; i++)
                    {
                        List<PositionData> layer;
                        if (!drillData.WorkLayers.TryGetValue(i, out layer))
                            continue;

                        var maxContent = 0;
                        for (int j = 0; j < layer.Count; j++)
                        {
                            var posData = layer[j];
                            var index = posData.Index;
                            var distance = posData.Distance;

                            content = data.Content(index);
                            material = data.Material(index);

                            var validVoxel = session.MaterialValid[material];

                            var harvestRatio = 1f;
                            var hardness = 1f;
                            var removal = reduction;
                            if (validVoxel)
                            {
                                hardness = session.MaterialHardness[material];
                                if (def.HasMaterialModifiers)
                                {
                                    hardness /= def.MaterialSpeed[material];
                                    harvestRatio = def.MaterialHarvest[material];
                                }
                                removal = (int)(removal / hardness);
                            }
                            removal = Math.Min(removal, content);

                            var overlap = posData.Contained ? 1f : Overlap(posData.Position, 3, obb);

                            if (overlap < 1f)
                            {
                                overlap *= 255;
                                var excluded = 255 - MathHelper.FloorToInt(overlap);
                                var excess = content - excluded;
                                if (excess <= 0f)
                                    continue;

                                removal = Math.Min(removal, excess);
                            }

                            if (removal <= 0)
                                continue;

                            var effectiveContent = MathHelper.FloorToInt(removal * hardness);
                            maxContent = Math.Max(maxContent, effectiveContent);

                            //if (overlap < 1 && def.Debug)
                            //{
                            //    var matrix = voxel.PositionComp.WorldMatrixRef;
                            //    matrix.Translation = voxel.PositionLeftBottomCorner;
                            //    data.ComputePosition(index, out pos);
                            //    pos += min;
                            //    var lowerHalf = (Vector3D)pos - 0.475;
                            //    var upperHalf = (Vector3D)pos + 0.475;
                            //    var bbb = new BoundingBoxD(lowerHalf, upperHalf);
                            //    var boxObb = new MyOrientedBoundingBoxD(bbb, matrix);
                            //    var color = (Color)Vector4.Lerp(Color.Red, Color.Green, overlap);
                            //    session.DrawBoxes.Add(new MyTuple<MyOrientedBoundingBoxD, Color>(boxObb, color));
                            //}

                            if (!removedContent)
                            {
                                //data.ComputePosition(index, out testPos);
                                //var localPos = (Vector3D)testPos + min;
                                //var voxelMatrix = voxel.PositionComp.WorldMatrixRef;
                                //voxelMatrix.Translation = voxel.PositionLeftBottomCorner;
                                //Vector3D worldPos;
                                //Vector3D.Transform(ref localPos, ref voxelMatrix, out worldPos);
                                //comp.HitInfo.Update(worldPos, voxelDef.MaterialTypeNameHash);

                                removedContent = true;
                                comp.Working = true;
                            }

                            harvestRatio *= toolValues.HarvestRatio * drillData.Yield;
                            var ore = session.MaterialOre[material];
                            if (harvestRatio > 0 && session.IsServer && ore != null)
                            {
                                var yield = removal * harvestRatio * session.MaterialOreRatio[material] * session.VoxelHarvestRatio / 255f;

                                drillData.AddYield(ore, yield);
                            }

							if (toolValues.DestroyVoxels)
							{
								var newContent = content - removal;
								data.Content(index, (byte)newContent);
								if (newContent == 0)
									data.Material(index, byte.MaxValue);
							}
                        }

                        reduction -= maxContent;
                        if (reduction <= 0)
                            break;
                    }

                    if (removedContent && toolValues.DestroyVoxels)
                    {
                        drillData.AddStorageInfo(min, max, true);
						voxel.Storage.WriteRange(data, MyStorageDataTypeFlags.Content, min, max, false);
                    }

                }
                drillData.ClearLayers();

            }
            catch (Exception ex)
            {
                comp.Session.Logs.LogException(ex);
            }
        }

        private static float Overlap(Vector3D min, int slices, MyOrientedBoundingBoxD obb)
        {
            var increment = 1.0 / slices;
            var edge = increment / 2.0;

            min += edge;

            Vector3D pos;
            var contained = 0;
            for (int i = 0; i < slices; i++)
            {
                pos.X = min.X + (i * increment);
                for (int j = 0; j < slices; j++)
                {
                    pos.Y = min.Y + (j * increment);
                    for (int k = 0; k < slices; k++)
                    {
                        pos.Z = min.Z + (k * increment);

                        if (obb.Contains(ref pos))
                            contained++;
                    }
                }
            }

            var total = Math.Pow(slices, 3);
            var halfUnit = (1 / total) / 2;
            var fraction = contained / total;

            return (float)MathHelper.Clamp(fraction, halfUnit, 1 - halfUnit);
        }
    }
}
