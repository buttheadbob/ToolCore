using Sandbox.Game.Entities;
using Sandbox.ModAPI;
using System;
using System.Collections.Generic;
using System.Linq;
using ToolCore.Definitions;
using ToolCore.Definitions.Serialised;
using ToolCore.Session;
using ToolCore.Utils;
using VRage.Game.Entity;
using VRage.Game.ModAPI;
using VRageMath;
using static ToolCore.Comp.ToolComp;
using static ToolCore.Definitions.ToolDefinition;

namespace ToolCore.Comp
{
    internal class TurretComp
    {
        private const int FailedTargetCooldownTicks = 600;
        private const int MaxRefreshBackoffTicks = 600;

        internal readonly List<IMySlimBlock> Targets = new List<IMySlimBlock>();
        private readonly Dictionary<IMySlimBlock, int> _failedTargets = new Dictionary<IMySlimBlock, int>();
        private readonly List<IMySlimBlock> _tmpBlocks = new List<IMySlimBlock>();
        private int _emptyRefreshes;
        private BoundingSphereD _targetSphere;
        internal int NextRefreshTick;

        internal readonly ToolComp Comp;
        internal readonly TurretDefinition Definition;
        /// <summary>The mode definition whose part limits the parts use now (UseMode)</summary>
        internal TurretDefinition ModeDefinition;
        internal readonly TurretPart Part1;
        internal readonly TurretPart Part2;

        internal readonly bool HasTwoParts = true;

        internal IMySlimBlock ActiveTarget;
        /// <summary>Work ticks in a row a Hit turret's beam did not reach its target (SessionLogic)</summary>
        internal int MissedWorkTicks;
        internal bool HasTarget;
        internal bool HadTarget;
        internal bool Aligned;
        internal bool IsValid;
        internal int LastRefreshTick;
        internal int LastTargetTick = int.MaxValue;

        internal void UpdateModelData(ToolComp comp)
        {
            // A turret whose model lacks a part or its dummy stays invalid and does not turn
            IsValid = Part1 != null && Part1.UpdateModelData(comp) && (!HasTwoParts || Part2 != null && Part2.UpdateModelData(comp));
        }

        internal TurretComp(ToolDefinition def, ToolComp comp)
        {
            Comp = comp;
            Definition = def.Turret;

            var subparts = def.Turret.Subparts;
            var partDefA = subparts[0];
            TurretPart partA;
            var partAValid = SetupPart(partDefA, out partA);
            if (subparts.Count == 1)
            {
                Part1 = partA;
                IsValid = partAValid;
                HasTwoParts = false;
                return;
            }

            var partDefB = subparts[1];
            TurretPart partB;
            var partBValid = SetupPart(partDefB, out partB);
            if (!partAValid || !partBValid)
            {
                IsValid = false;
                return;
            }

            MyEntitySubpart _;

            if (partA.Subpart.TryGetSubpartRecursive(partB.Definition.Name, out _))
            {
                Part1 = partA;
                Part2 = partB;
                IsValid = true;
                return;
            }

            if (partB.Subpart.TryGetSubpartRecursive(partA.Definition.Name, out _))
            {
                subparts.Move(1, 0);

                Part1 = partB;
                Part2 = partA;
                IsValid = true;
                return;
            }

            Comp.Session.Logs.WriteLine("Neither specified turret subpart is a child of the other!");
            IsValid = false;

        }

        private bool SetupPart(TurretDefinition.TurretPartDef partDef, out TurretPart part)
        {
            part = null;
            MyEntitySubpart subpart;
            if (!Comp.ToolEntity.TryGetSubpartRecursive(partDef.Name, out subpart))
            {
                Comp.Session.Logs.WriteLine($"Failed to find turret subpart {partDef.Name}");
                return false;
            }

            part = new TurretPart(partDef);
            part.Subpart = subpart;
            part.Parent = subpart.Parent;
            MyEntity _;
            part.Parent.TryGetDummy("subpart_" + partDef.Name, out part.Empty, out _);
            if (part.Empty == null)
            {
                Comp.Session.Logs.WriteLine($"Failed to find turret dummy subpart_{partDef.Name}");
                part = null;
                return false;
            }
            part.Axis = part.Empty.Matrix.Forward;

            return true;
        }

        internal bool TrackTarget()
        {
            var target = ActiveTarget;
            var targetWorld = target.CubeGrid.GridIntegerToWorld(target.Position);

            Vector3D targetLocal1;
            var parentMatrixNI1 = Part1.Parent.PositionComp.WorldMatrixNormalizedInv;
            Vector3D.Transform(ref targetWorld, ref parentMatrixNI1, out targetLocal1);
            var targetVector1 = targetLocal1 - Part1.Subpart.PositionComp.LocalMatrixRef.Translation;

            var desiredFacing1 = (Vector3)Vector3D.ProjectOnPlane(ref targetVector1, ref Part1.Axis);
            Part1.DesiredFacing = desiredFacing1;
            var desiredAngle1 = (float)Vector3.Angle(desiredFacing1, Part1.Facing) * Math.Sign(Vector3.Dot(desiredFacing1, Part1.Normal));
            // A target on the rotation axis has no direction in the plane: hold the current angle
            if (float.IsNaN(desiredAngle1) || desiredFacing1.LengthSquared() < 1e-8f)
                desiredAngle1 = Part1.CurrentRotation;
            if (Part1.Definition.RotationCapped && (desiredAngle1 > Part1.Definition.MaxRotation || desiredAngle1 < Part1.Definition.MinRotation))
            {
                Part1.OutOfBounds = true;
                return false;
            }

            if (HasTwoParts)
            {
                Vector3D targetLocal2;
                var parentMatrixNI2 = Part2.Parent.PositionComp.WorldMatrixNormalizedInv;
                Vector3D.Transform(ref targetWorld, ref parentMatrixNI2, out targetLocal2);
                var targetVector2 = targetLocal2 - Part2.Subpart.PositionComp.LocalMatrixRef.Translation;

                var part1AngleDiff = desiredAngle1 - Part1.CurrentRotation;
                var finalFacing = ((Vector3D)Part2.Facing).Rotate(Part2.Normal, part1AngleDiff);
                var finalAxis = ((Vector3D)Part2.Axis).Rotate(Part2.Normal, part1AngleDiff);

                var desiredFacing2 = (Vector3)Vector3D.ProjectOnPlane(ref targetVector2, ref finalAxis);
                Part2.DesiredFacing = desiredFacing2;
                var desiredAngle2 = (float)Vector3.Angle(desiredFacing2, finalFacing) * Math.Sign(Vector3.Dot(desiredFacing2, Part2.Normal));
                if (float.IsNaN(desiredAngle2) || desiredFacing2.LengthSquared() < 1e-8f)
                    desiredAngle2 = Part2.CurrentRotation;
                if (Part2.Definition.RotationCapped && (desiredAngle2 > Part2.Definition.MaxRotation || desiredAngle2 < Part2.Definition.MinRotation))
                {
                    Part2.OutOfBounds = true;
                    return false;
                }
                Part2.OutOfBounds = false;
                Part2.DesiredRotation = desiredAngle2;
            }
            Part1.OutOfBounds = false;
            Part1.DesiredRotation = desiredAngle1;

            return true;
        }

        /// <summary>
        /// Keeps a block that could not be worked (no components, safe zone, out of reach) from being picked again straight away.
        /// </summary>
        internal void MarkFailed(IMySlimBlock slim)
        {
            if (slim == null)
                return;

            _failedTargets[slim] = Comp.Session.Tick + FailedTargetCooldownTicks;
        }

        internal bool IsOnCooldown(IMySlimBlock slim)
        {
            int until;
            return _failedTargets.TryGetValue(slim, out until) && until > Comp.Session.Tick;
        }

        private void PruneFailedTargets()
        {
            if (_failedTargets.Count == 0)
                return;

            var tick = Comp.Session.Tick;
            foreach (var pair in _failedTargets)
            {
                if (pair.Value <= tick || pair.Key.CubeGrid == null || pair.Key.CubeGrid.MarkedForClose)
                    _tmpBlocks.Add(pair.Key);
            }

            for (int i = 0; i < _tmpBlocks.Count; i++)
                _failedTargets.Remove(_tmpBlocks[i]);
            _tmpBlocks.Clear();
        }

        /// <summary>
        /// Called when a target scan finishes. Scans that find nothing back off, up to MaxRefreshBackoffTicks.
        /// </summary>
        internal void OnRefreshComplete()
        {
            if (Targets.Count > 0)
            {
                _emptyRefreshes = 0;
                NextRefreshTick = 0;
                return;
            }

            if (_emptyRefreshes < 6)
                _emptyRefreshes++;

            var interval = Comp.WorkInterval;
            NextRefreshTick = Comp.Session.Tick + Math.Min(interval << _emptyRefreshes, MaxRefreshBackoffTicks);
        }

        internal void ClearTargets()
        {
            Targets.Clear();
            _failedTargets.Clear();
            _emptyRefreshes = 0;
            NextRefreshTick = 0;
            if (HasTarget)
                DeselectTarget();
        }

        internal void DeselectTarget(bool refresh = true)
        {
            HadTarget = HasTarget;
            HasTarget = false;
            ActiveTarget = null;

            if (refresh && Comp.IsBlock) Comp.RefreshTerminal();
            //Logs.WriteLine("Deselecting target");
        }

        /// <summary>The parts take their limits, speed and rest position from this mode's turret definition, matched by name</summary>
        internal void UseMode(TurretDefinition modeTurret)
        {
            ModeDefinition = modeTurret;
            var subparts = modeTurret.Subparts;
            for (int i = 0; i < subparts.Count; i++)
            {
                var part = subparts[i];
                if (Part1 != null && part.Name == Part1.Definition.Name)
                    Part1.Definition = part;
                else if (HasTwoParts && Part2 != null && part.Name == Part2.Definition.Name)
                    Part2.Definition = part;
            }
        }

        /// <summary>
        /// The parts back to their model pose (rotation 0): modes whose turrets turn the same subparts take turns, and each
        /// turret's angles count from the pose it last left
        /// </summary>
        internal void ResetParts()
        {
            ResetPart(Part1);
            if (HasTwoParts)
                ResetPart(Part2);
            Aligned = false;
        }

        private static void ResetPart(TurretPart part)
        {
            if (part?.Subpart == null || part.Empty == null)
                return;
            var initial = Matrix.Normalize(part.Empty.Matrix);
            part.Subpart.PositionComp.SetLocalMatrix(ref initial);
            part.DesiredRotation = 0f;
            part.CurrentRotation = 0f;
            part.VisualRotation = 0f;
        }

        internal void GoHome()
        {
            Part1.DesiredRotation = Part1.Definition.Home;
            if (HasTwoParts) Part2.DesiredRotation = Part2.Definition.Home;
        }

        /// <summary>Both parts rest where they go without a target</summary>
        internal bool AtHome => Part1.DesiredRotation == Part1.Definition.Home && (!HasTwoParts || Part2.DesiredRotation == Part2.Definition.Home);

        internal void SelectNewTarget(Vector3D worldPos, bool refresh = true)
        {
            //Logs.WriteLine($"Selecting from {Targets.Count} targets");
            for (int i = Targets.Count - 1; i >= 0; i--)
            {
                var next = Targets[i];
                Targets.RemoveAt(i);

                var projector = ((MyCubeGrid)next.CubeGrid).Projector as IMyProjector;

                var closing = next.CubeGrid.MarkedForClose || next.FatBlock != null && next.FatBlock.MarkedForClose;
                var finished = next.IsFullyDismounted || Comp.Mode == ToolMode.Weld && projector == null && next.IsFullIntegrity && !next.HasDeformation;
                // The current mode's range: modes that turn the same subparts share one turret, each with its own range
                var modeDef = Comp.ModeMap[Comp.Mode].Definition.Turret ?? Definition;
                var outOfRange = Vector3D.DistanceSquared(next.CubeGrid.GridIntegerToWorld(next.Position), worldPos) > modeDef.TargetRadiusSqr;
                if (closing || finished || outOfRange || IsOnCooldown(next) || (projector != null && projector.CanBuild(next, true) != BuildCheckResult.OK))
                {
                    continue;
                }

                ActiveTarget = next;
                MissedWorkTicks = 0;
                HadTarget = HasTarget;
                HasTarget = true;
                if (refresh && Comp.IsBlock) Comp.RefreshTerminal();

                return;
            }

            // Nothing left to pick
            HadTarget = HasTarget;
            HasTarget = false;
            ActiveTarget = null;
            if (refresh && HadTarget && Comp.IsBlock)
                Comp.RefreshTerminal(); // the info panel no longer shows the old target
        }

        internal void RefreshTargetList(ToolDefinition def, Vector3D worldPos)
        {
            Targets.Clear();
            PruneFailedTargets();

            var ownerId = Comp.IsBlock ? Comp.BlockTool.OwnerId : Comp.HandTool.OwnerIdentityId;
            var toolFaction = MyAPIGateway.Session.Factions.TryGetPlayerFaction(ownerId);

            var gridData = Comp.GridData;
            // The definition is shared by every turret of this type: use this turret's own sphere
            _targetSphere.Center = worldPos;
            _targetSphere.Radius = def.Turret.TargetSphere.Radius;

            var session = Comp.Session;
            var entities = session.Entities;
            entities.Clear();
            MyGamePruningStructure.GetAllTopMostEntitiesInSphere(ref _targetSphere, entities);
            foreach (var entity in entities)
            {
                if (!(entity is MyCubeGrid))
                    continue;

                var grid = entity as MyCubeGrid;

                // The weld and grind scan's own grid checks (SessionLogic.GridEligible): never a target the tool would not work
                if (!session.GridEligible(Comp, def, grid, toolFaction, true, true, true))
                    continue;

                gridData.AddGrid(session, grid);
            }
            entities.Clear();

            if (gridData.Grids.Count == 0)
            {
                OnRefreshComplete();
                return;
            }

            gridData.Position = worldPos;
            Comp.GridsTaskMode = Comp.Mode;
            Comp.GridsTask = MyAPIGateway.Parallel.Start(Comp.GetBlockTargets, Comp.OnGetBlockTargetsComplete);
            Comp.LastGridsTaskTick = Comp.Session.Tick;
        }

        internal class TurretPart
        {
            internal TurretDefinition.TurretPartDef Definition;

            internal Func<float, Matrix> RotationFactory;

            internal MyEntitySubpart Subpart;
            internal MyEntity Parent;
            internal IMyModelDummy Empty;
            internal Vector3 Position;
            internal Vector3D Axis;
            internal Vector3 Facing;
            internal Vector3 Normal;

            internal Vector3 DesiredFacing;

            internal float CurrentRotation;
            internal float DesiredRotation;
            internal float VisualRotation;
            internal bool OutOfBounds;

            internal TurretPart(TurretDefinition.TurretPartDef def)
            {
                Definition = def;
            }

            internal bool UpdateModelData(ToolComp comp)
            {
                if (!comp.Subparts.TryGetValue(Definition.Name, out Subpart))
                    return false;

                if (!comp.Dummies.TryGetValue("subpart_" + Definition.Name, out Empty))
                    return false;

                Parent = comp.DummyMap[Empty];

                Position = Empty.Matrix.Translation;

                // Back to the pose the game gives a new subpart (its dummy's matrix): a subpart that was kept through damage or
                // repair is still turned, and the axes read below would move the turret's zero
                var initial = Matrix.Normalize(Empty.Matrix);
                Subpart.PositionComp.SetLocalMatrix(ref initial);

                switch (Definition.RotationAxis)
                {
                    case Direction.Up:
                        RotationFactory = Matrix.CreateRotationY;
                        Axis = Subpart.PositionComp.LocalMatrixRef.Up;
                        Facing = Subpart.PositionComp.LocalMatrixRef.Forward;
                        Normal = Subpart.PositionComp.LocalMatrixRef.Left;
                        break;
                    case Direction.Down:
                        RotationFactory = Matrix.CreateRotationY;
                        Axis = Subpart.PositionComp.LocalMatrixRef.Down;
                        Facing = Subpart.PositionComp.LocalMatrixRef.Backward;
                        Normal = Subpart.PositionComp.LocalMatrixRef.Left;
                        break;
                    case Direction.Forward:
                        RotationFactory = Matrix.CreateRotationZ;
                        Axis = Subpart.PositionComp.LocalMatrixRef.Forward;
                        Facing = Subpart.PositionComp.LocalMatrixRef.Up;
                        Normal = Subpart.PositionComp.LocalMatrixRef.Right;
                        break;
                    case Direction.Back:
                        RotationFactory = Matrix.CreateRotationZ;
                        Axis = Subpart.PositionComp.LocalMatrixRef.Backward;
                        Facing = Subpart.PositionComp.LocalMatrixRef.Down;
                        Normal = Subpart.PositionComp.LocalMatrixRef.Right;
                        break;
                    case Direction.Left:
                        RotationFactory = Matrix.CreateRotationX;
                        Axis = Subpart.PositionComp.LocalMatrixRef.Left;
                        Facing = Subpart.PositionComp.LocalMatrixRef.Backward;
                        Normal = Subpart.PositionComp.LocalMatrixRef.Up;
                        break;
                    case Direction.Right:
                        RotationFactory = Matrix.CreateRotationX;
                        Axis = Subpart.PositionComp.LocalMatrixRef.Right;
                        Facing = Subpart.PositionComp.LocalMatrixRef.Forward;
                        Normal = Subpart.PositionComp.LocalMatrixRef.Up;
                        break;
                }

                DesiredRotation = 0f;
                CurrentRotation = 0f;
                VisualRotation = 0f;

                return true;
            }
        }
    }

}
