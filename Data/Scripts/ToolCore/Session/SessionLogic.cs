using Sandbox.Definitions;
using Sandbox.Game.Entities;
using Sandbox.Game.Weapons;
using Sandbox.Game.WorldEnvironment;
using Sandbox.ModAPI;
using System;
using System.Collections.Generic;
using ToolCore.Comp;
using ToolCore.Definitions;
using ToolCore.Definitions.Serialised;
using ToolCore.Utils;
using VRage.Game;
using VRage.Game.Entity;
using VRage.Game.ModAPI;
using VRage.Game.ModAPI.Interfaces;
using VRage.ModAPI;
using VRage.Utils;
using VRageMath;
using static ToolCore.Comp.ToolComp;
using static ToolCore.Utils.Draw;
using static ToolCore.Utils.Utils;
using static VRage.Game.ObjectBuilders.Definitions.MyObjectBuilder_GameDefinition;

namespace ToolCore.Session
{
    internal partial class ToolSession
    {
        private const int SafeZoneCheckInterval = 10;
        private const int BrokenRecoveryTicks = 600;
        private const int RayMaxAgeTicks = 3;

        private readonly MyStringHash _materialRock = MyStringHash.GetOrCompute("Rock");
        private readonly MyStringHash _materialCharacter = MyStringHash.GetOrCompute("Character");
        private readonly MyStringHash _materialTree = MyStringHash.GetOrCompute("Tree");
        private readonly MyStringHash _materialMetal = MyStringHash.GetOrCompute("Metal");
        private readonly Dictionary<string, MyPhysicalItemDefinition> _oreItemDefs = new Dictionary<string, MyPhysicalItemDefinition>();

        private bool _toolListDirty;
        internal Vector3D CameraPosition;

        internal void CompLoop()
        {
            try
            {
                if (Tick60)
                {
                    foreach (var gridComp in GridList)
                    {
                        if (gridComp.GroupMap == null)
                            EnsureGroupMap(gridComp);

                        gridComp.CheckWeaponSys(); // the group events and the game's own group move are not ordered
                        gridComp.DropIdleIndex(Tick);
                    }
                }

                if (!IsDedicated)
                    CameraPosition = MyAPIGateway.Session.Camera?.Position ?? Vector3D.Zero;

                if (!IsServer && Tick >= Networking.NextRetryTick)
                    Networking.RetryReplication();

                for (int i = 0; i < ToolList.Count; i++)
                {
                    var comp = ToolList[i];
                    if (comp.Closed || !comp.NeedsUpdate())
                        continue;

                    var step = "UpdateTool";
                    try
                    {
                        UpdateTool(comp, ref step);

                        if (comp.Broken && Tick - comp.BrokenTick > BrokenRecoveryTicks)
                            UnregisterBrokenComp(comp);
                    }
                    catch (Exception ex)
                    {
                        RegisterBrokenComp(comp, ex, step);

                        // Grids added before the error hold their block index: no job started, so let go here
                        if (comp.GridsTask.IsComplete && comp.CallbackComplete)
                            comp.GridData.Clean();
                    }
                    finally
                    {
                        Entities.Clear();
                        _lineOverlaps.Clear();
                    }
                }

                CompactToolList();
                if (Tick % 60 == 0)
                    PruneBlueprintCells(false);
            }
            catch (Exception ex)
            {
                Logs.LogException(ex);
            }
        }

        private void UpdateTool(ToolComp comp, ref string step)
        {
            comp.Wake = false;

            var modeData = comp.ModeMap[comp.Mode];
            var def = modeData.Definition;
            var interval = comp.SyncWorkInterval(modeData);
            var tickModUpdate = Tick % interval;
            var workTick = comp.WorkSlot == tickModUpdate;

            var block = comp.BlockTool;
            var handTool = comp.HandTool;
            var turret = modeData.Turret;
            var isBlock = comp.IsBlock;
            var isTurret = def.IsTurret && turret != null && turret.IsValid;

            var tTickDiff = Tick - comp.LastGridsTaskTick;
            if (!comp.GridsTask.IsComplete && tTickDiff > 0 && (tTickDiff % 100) == 0)
            {
                Logs.WriteLine($"{Logs.Clean(comp.BlockTool?.DisplayNameText ?? "handtool")} has frozen grid work task!");
            }

            if (isBlock)
            {
                if (comp.Functional != block.IsFunctional)
                {
                    comp.Functional = block.IsFunctional;
                    comp.UpdateAvState(Trigger.Functional, block.IsFunctional);
                    comp.Dirty = true;
                }

                if (comp.Grid != block.CubeGrid || comp.GridComp == null)
                    comp.ChangeGrid();

                // The grid is not registered yet (or is closing): nothing can be done this tick
                if (comp.GridComp == null)
                    return;
            }
            else if ((comp.Parent == null || comp.Inventory == null) && !comp.ResolveHandToolOwner())
            {
                return;
            }

            if (!comp.Functional)
                return;

            if (!comp.FullInit)
                comp.FunctionalInit();

            // Power is re-checked when the sink reports a change, when the required input changes,
            // and once a second as a fallback (the grid's available power can change without a sink event)
            if (isBlock)
                UpdateSinkInput(comp);

            if (isBlock && (comp.UpdatePower || comp.CompTick60 == TickMod60))
            {
                var wasPowered = comp.Powered;
                var isPowered = comp.IsPowered();
                if (wasPowered != isPowered)
                {
                    comp.UpdateAvState(Trigger.Powered, comp.Powered);

                    if (!isPowered)
                    {
                        comp.WasHitting = false;
                        comp.UpdateHitInfo(false);
                    }
                }
                comp.UpdatePower = false;
            }
            if (!comp.Powered || !isBlock && ((IMyCharacter)comp.Parent).SuitEnergyLevel <= 0)
            {
                // A hand tool whose suit ran out of energy stops hitting (the game also ends its shot)
                if (!isBlock)
                    EndHandToolHit(comp);
                return;
            }

            if (comp.Dirty)
            {
                comp.LoadModels();
            }

            if (!IsDedicated && !comp.AvActive && (comp.AvState & def.EventFlags) > 0)
            {
                AvComps.Add(comp);
                comp.AvActive = true;
            }

            if (isBlock && !block.Enabled)
                return;

            var worldPos = Vector3D.Zero;
            var worldForward = Vector3D.Zero;
            var worldUp = Vector3D.Zero;

            if (IsServer && comp.Mode != ToolMode.Weld && comp.CompTick60 == TickMod60)
            {
                if (isBlock)
                {
                    if (comp.Grid != null && (comp.Yields.Count > 0 || comp.Inventory.VolumeFillFactor > 0f))
                        comp.ManageBlockInventory();
                }
                else if (comp.Yields.Count > 0)
                {
                    CalculateWorldVectors(comp, out worldPos, out worldForward, out worldUp);
                    comp.ManageHandInventory(OriginPoint(comp, def, worldPos, worldForward), worldForward, worldUp);
                }
            }

            // A mod's event callback (told after the Functional or Powered change above) may have changed the mode
            if (comp.ModeMap[comp.Mode] != modeData)
                return;

            var activated = comp._activated;
            var handToolShooting = !isBlock && comp.HandTool.IsShooting;
            var shooting = activated || handToolShooting || comp.GunBase.Shooting;

            var turretAligned = false;
            if (isTurret && comp._trackTargets)
            {
                step = "Turret";
                CalculateWorldVectors(comp, out worldPos, out worldForward, out worldUp);
                UpdateTurret(comp, modeData, turret, OriginPoint(comp, def, worldPos, worldForward), workTick, tickModUpdate, shooting);
                turretAligned = turret.HasTarget && turret.Aligned;
            }

            // Target filters changed: remembered blocks and turret targets may no longer match them.
            // A tracking turret handles this in UpdateTurret. Not while a scan runs: its result would refill the work set
            // under the old filters, so the flag stays set until the scan is done.
            if ((!isTurret || !comp._trackTargets) && comp.TargetsDirty && comp.GridsTask.IsComplete && comp.CallbackComplete)
            {
                comp.ClearWorkCache();
                turret?.ClearTargets(); // also lets go of the active target
                comp.TargetsDirty = false;
            }

            if (!shooting && !turretAligned)
            {
                // A hand tool's Hit and ray states end when its player lets go (it has no click or On state whose end would do it)
                if (!isBlock)
                    EndHandToolHit(comp);
                return;
            }

            step = "SafeZone";
            if (!IsToolActionAllowed(comp))
                return;

            var ownerId = isBlock ? block.OwnerId : handTool.OwnerIdentityId;

            if (!isBlock && !IsDedicated && ownerId == MyAPIGateway.Session.LocalHumanPlayer?.IdentityId)
            {
                var leftMousePressed = MyAPIGateway.Input.IsLeftMousePressed();
                if (leftMousePressed || MyAPIGateway.Input.IsRightMousePressed())
                {
                    var action = leftMousePressed ? ToolAction.Primary : ToolAction.Secondary;
                    if (action != comp.Action && comp.IsValidAction(comp.Mode, action))
                    {
                        comp.Action = action;
                        Networking.SendUpdate(comp, new SbyteUpdatePacket(comp.ToolEntity.EntityId, FieldType.Action, (int)comp.Action));
                        return;
                    }
                }
            }

            var toolValues = comp.GetToolValues(def);
            if (comp.LastWorldVectorCalcTick != Tick)
                CalculateWorldVectors(comp, out worldPos, out worldForward, out worldUp);

            // The ray is needed for work on Ray/Hit tools, and on clients for hit effects of tools near the camera.
            // Rays run on the physics worker threads; a result is ready a tick or two after its request,
            // so rays for work are requested on the two ticks before the work tick.
            step = "Raycast";
            IHitInfo hitInfo = null;
            var rayIsWork = def.EffectShape == EffectShape.Ray || def.Location == Location.Hit;
            var effectsNeedRay = !IsDedicated && def.EffectsNeedHit && comp.IsEffectRangeVisible(CameraPosition);
            if (rayIsWork || effectsNeedRay)
            {
                var ray = comp.Ray;
                Vector3D rayFrom, rayTo;
                if (def.EffectShape == EffectShape.Cuboid && def.Location != Location.Hit)
                {
                    rayFrom = worldPos - worldForward * toolValues.Length * 0.707f;
                    rayTo = worldPos + worldForward * toolValues.Length * 0.707f;
                }
                else
                {
                    // A Hit tool's ray (any shape) runs from its origin point for its length. A cylinder's ray (for hit effects) runs over the
                    // cylinder's front half, from the origin point: its back half reaches into the tool's own grid
                    var hitTool = def.Location == Location.Hit;
                    rayFrom = hitTool || def.EffectShape == EffectShape.Cylinder ? OriginPoint(comp, def, worldPos, worldForward) : worldPos;
                    rayTo = hitTool ? rayFrom + worldForward * toolValues.Length : worldPos + worldForward * toolValues.Length;
                }

                IHitInfo taken;
                if (ray.TryTake(out taken))
                {
                    ray.Last = taken;
                    ray.LastEntity = taken?.HitEntity;
                    ray.LastTick = Tick;
                    if (ray.LastEntity != null)
                        ray.LastMaterial = GetHitMaterial(taken);
                }

                // An old result is let go before a new request: Clear drops the result of a request still on its way
                var rayStale = Tick - ray.LastTick > RayMaxAgeTicks;
                if (rayStale && ray.Last != null)
                    ray.Clear();

                var ticksToWork = (comp.WorkSlot - tickModUpdate + interval) % interval;
                var requestForWork = rayIsWork && (interval <= 3 || ticksToWork == 1 || ticksToWork == 2);
                if (requestForWork || effectsNeedRay)
                    ray.Request(ref rayFrom, ref rayTo, Tick);

                if (!rayStale)
                {
                    if (ray.LastEntity != null)
                    {
                        hitInfo = ray.Last;

                        // Place the hit on the current ray, so a moving tool does not lag behind its hit point
                        var hitPos = rayFrom + (rayTo - rayFrom) * hitInfo.Fraction;
                        // (a Ray tool works along its ray from the origin: its block lookup adds the hit distance itself)
                        if (def.Location == Location.Hit && def.EffectShape != EffectShape.Ray)
                            worldPos = hitPos;

                        comp.UpdateHitInfo(true, hitPos, ray.LastMaterial);
                    }
                    else comp.UpdateHitInfo(false);
                }
            }
            else if (comp.HitInfo.IsValid)
            {
                // No ray any more (the camera moved away): do not keep the last hit state
                comp.UpdateHitInfo(false);
                comp.Ray.Clear();
            }

            if (!workTick)
                return;

            // A mod's event callback may have changed the mode during this update: this tick's settings belong to the old mode
            if (comp.ModeMap[comp.Mode] != modeData)
                return;

            if (comp.ActiveThreads > 0 || !comp.GridsTask.IsComplete || !comp.CallbackComplete)
                return;

            //TODO: fix hanging debug draws when block is done/turret is done working
            comp.DrawBoxes.ClearList();

            // A tracking Hit turret whose beam does not reach its target (too far for the beam, or something in the way) lets it
            // go after a few work ticks: it would aim at it for good
            if (def.Location == Location.Hit && turretAligned && turret.ActiveTarget != null)
            {
                // The hit entity can be a subpart (a door's panel has a body of its own): its grid counts. A projected grid has
                // no physics for the beam to hit: a hit close enough to the projected block counts
                var target = turret.ActiveTarget;
                var targetGrid = (MyCubeGrid)target.CubeGrid;
                bool reached;
                if (hitInfo == null)
                    reached = false;
                else if (targetGrid.Projector != null)
                {
                    var reach = toolValues.BoundingRadius + targetGrid.GridSize;
                    reached = Vector3D.DistanceSquared(hitInfo.Position, targetGrid.GridIntegerToWorld(target.Position)) <= reach * reach;
                }
                else
                    reached = (hitInfo.HitEntity as MyEntity)?.GetTopMostParent() == targetGrid;
                if (reached)
                    turret.MissedWorkTicks = 0;
                else if (++turret.MissedWorkTicks >= 3)
                {
                    turret.MarkFailed(turret.ActiveTarget);
                    turret.DeselectTarget();
                }
            }

            // A Hit tool works only where its beam hits: when the beam hits nothing within its length, it does no work
            if (def.Location == Location.Hit && hitInfo == null)
            {
                FinishWorkTick(comp, def);
                return;
            }

            step = "WorkSet";
            if (def.CacheBlocks && comp.Mode != ToolMode.Drill)
            {
                if (!IsServer)
                    comp.LoadClientWorkSet();

                comp.PruneWorkSet(worldPos, toolValues);

                if (comp.WorkSet.Count >= def.Rate)
                {
                    // Enough known blocks to fill this work tick: skip the area scan
                    comp.GridData.Position = worldPos;
                    comp.GridsTaskMode = comp.Mode; // the work set was cleared on the last mode change
                    comp.OnGetBlocksComplete(false);
                    FinishWorkTick(comp, def);
                    return;
                }
            }

            step = "Query";
            var line = false;
            var rayLength = toolValues.Length;
            var effectSphere = new BoundingSphereD(worldPos, toolValues.BoundingRadius);
            switch (def.EffectShape)
            {
                case EffectShape.Sphere:
                case EffectShape.Cylinder:
                case EffectShape.Cuboid:
                    MyGamePruningStructure.GetAllTopMostEntitiesInSphere(ref effectSphere, Entities);
                    break;
                case EffectShape.Line:
                    var effectLine = new LineD(worldPos, worldPos + worldForward * toolValues.Length);
                    line = true;
                    MyGamePruningStructure.GetTopmostEntitiesOverlappingRay(ref effectLine, _lineOverlaps);
                    break;
                case EffectShape.Ray:
                    if (hitInfo?.HitEntity != null)
                    {
                        Entities.Add((MyEntity)hitInfo.HitEntity);
                        rayLength *= hitInfo.Fraction;
                    }
                    break;
                default:
                    return;
            }

            var damageType = (int)def.ToolType < 2 ? MyDamageType.Drill : (int)def.ToolType < 4 ? MyDamageType.Grind : MyDamageType.Weld;
            var toolFaction = MyAPIGateway.Session.Factions.TryGetPlayerFaction(ownerId);

            step = "Entities";
            var count = line ? _lineOverlaps.Count : Entities.Count;
            for (int k = 0; k < count; k++)
            {
                var entity = line ? _lineOverlaps[k].Element : Entities[k];

                if (entity == null || entity.MarkedForClose)
                    continue;

                if (DSAPIReady)
                {
                    var shieldBlock = DSAPI.MatchEntToShieldFast(entity, true);
                    if (shieldBlock != null)
                    {
                        var relation = comp.GetRelationToPlayer(shieldBlock.OwnerId, toolFaction);
                        if (relation > TargetTypes.Friendly)
                            continue;
                    }
                }

                if (entity is IMyDestroyableObject)
                {
                    if (!IsServer)
                        continue;

                    if (entity is IMyCharacter && !def.DamageCharacters)
                        continue;

                    if (!isBlock && !def.AffectOwnGrid && entity == comp.Parent)
                        continue;

                    // As the game's tools: welders and grinders harm only characters, drills also take in floating ore and damage
                    // other floating items (MyDrillBase.DrillFloatingObject). Bags and meteors are left alone, unless a block tool's
                    // definition picks up floating items (PickUpFloatings)
                    var floating = entity as MyFloatingObject;
                    var pickUp = isBlock && def.PickUpFloatings && (floating != null || entity is MyCargoContainerInventoryBagEntity);
                    var drillFloating = comp.Mode == ToolMode.Drill && floating != null;
                    if (!(entity is IMyCharacter) && !pickUp && !drillFloating)
                        continue;

                    var obb = new MyOrientedBoundingBoxD(entity.PositionComp.LocalAABB, entity.PositionComp.WorldMatrixRef);
                    if (def.Debug) DrawBox(obb, Color.Red, false, 8);
                    switch (def.EffectShape)
                    {
                        case EffectShape.Sphere:
                            if (obb.Contains(ref effectSphere) == ContainmentType.Disjoint)
                                continue;
                            break;
                        case EffectShape.Cylinder:
                            var cylCtr = worldPos + worldForward * toolValues.Length * 0.5;
                            var offset = obb.Center - cylCtr;
                            var halfEdge = entity.PositionComp.LocalAABB.HalfExtents.AbsMax();

                            var radial = Vector3D.ProjectOnPlane(ref offset, ref worldForward);
                            var radialDistSqr = (float)radial.LengthSquared();
                            var radiusPlus = toolValues.Radius + halfEdge;
                            if (radialDistSqr > (radiusPlus * radiusPlus))
                                continue;
                            var axial = Vector3D.ProjectOnVector(ref offset, ref worldForward);
                            var axialDistSqr = (float)axial.LengthSquared();
                            var halfLen = (toolValues.Length / 2) + halfEdge;
                            if (axialDistSqr > (halfLen * halfLen))
                                continue;
                            break;
                        case EffectShape.Cuboid:
                            var orientation = Quaternion.CreateFromForwardUp(worldForward, worldUp);
                            var toolObb = new MyOrientedBoundingBoxD(worldPos, toolValues.HalfExtent, orientation);
                            if (obb.Contains(ref toolObb) == ContainmentType.Disjoint)
                                continue;
                            break;
                        case EffectShape.Line:
                            var effectLine = new LineD(worldPos, worldPos + worldForward * toolValues.Length);
                            if (obb.Intersects(ref effectLine) == null)
                                continue;
                            break;
                        default:
                            break;

                    }
                    // The target's own safe zone counts, not only the tool's: a tool outside a zone can reach into it
                    var targetEntity = entity as MyEntity;
                    var drillOre = drillFloating && !pickUp && floating.Item.Content is MyObjectBuilder_Ore;
                    if ((pickUp || drillOre)
                        && !MySessionComponentSafeZones.IsActionAllowed(targetEntity, CastHax(MySessionComponentSafeZones.AllowedActions, (int)comp.Mode)))
                        continue;

                    if (drillOre)
                    {
                        // Floating ore goes into the drill, or into the player's inventory for a hand drill
                        if (comp.Inventory != null)
                        {
                            var volume = comp.Inventory.CurrentVolume;
                            var mass = comp.Inventory.CurrentMass;
                            comp.Inventory.TakeFloatingObject(floating);
                            if (comp.Inventory.CurrentVolume > volume || comp.Inventory.CurrentMass > mass)
                                MarkEntityWork(comp);
                        }
                        continue;
                    }

                    if (pickUp)
                    {
                        // Work only when something was taken: a full tool takes nothing, without an error
                        var volume = comp.Inventory.CurrentVolume;
                        var mass = comp.Inventory.CurrentMass;
                        if (entity is MyFloatingObject)
                        {
                            comp.Inventory.TakeFloatingObject(entity as MyFloatingObject);
                            if (comp.Inventory.CurrentVolume > volume || comp.Inventory.CurrentMass > mass)
                                MarkEntityWork(comp);
                            continue;
                        }
                        if (entity is MyCargoContainerInventoryBagEntity)
                        {
                            comp.Inventory.TakeFloatingBag(entity as MyCargoContainerInventoryBagEntity);
                            if (comp.Inventory.CurrentVolume > volume || comp.Inventory.CurrentMass > mass)
                                MarkEntityWork(comp);
                            continue;
                        }
                    }

                    if (!MySessionComponentSafeZones.IsActionAllowed(targetEntity, CastHax(MySessionComponentSafeZones.AllowedActions, 1))) // Damage
                        continue;

                    var damage = entity is IMyCharacter ? 1f : 70f; // a drill's damage to a floating item (MyDrillBase.DrillFloatingObject)
                    var destroyableObject = (IMyDestroyableObject)entity;
                    // Work only when it took the damage (an invulnerable character does not)
                    // A hand grinder leaves the player's own faction and its friends alone when friendly fire is off, as the game's does
                    if (entity is IMyCharacter && FriendlyFireBlocked(comp, (IMyCharacter)entity, ownerId))
                        continue;
                    // The attacker as the game's tools give it (damage handlers look it up as an entity): the hand grinder names the
                    // player holding it, other tools the tool
                    var attacker = !isBlock && comp.Mode == ToolMode.Grind && comp.Parent != null ? comp.Parent.EntityId : comp.ToolEntity.EntityId;
                    if (destroyableObject.DoDamage(damage, damageType, true, null, attacker))
                        MarkEntityWork(comp);
                    continue;
                }

                if (entity is IMyVoxelBase)
                {
                    if (comp.Mode != ToolMode.Drill)
                        continue;

                    StartDrillTask(comp, def, toolValues, (IMyVoxelBase)entity, worldPos, worldForward, worldUp);
                    continue;
                }

                var grid = entity as MyCubeGrid;
                if (grid != null)
                {
                    // (the shield check above covers this entity)
                    if (!GridEligible(comp, def, grid, toolFaction, false))
                        continue;

                    comp.GridData.AddGrid(this, grid);
                }

            } //Hits loop

            step = "StartWork";
            var gridData = comp.GridData;
            if (gridData.Grids.Count > 0)
            {
                gridData.Position = worldPos;
                gridData.Forward = worldForward;
                gridData.Up = worldUp;
                gridData.RayLength = rayLength;
                gridData.Values = toolValues; // the worker uses the values the query was made with
                comp.GridsTaskMode = comp.Mode;
                comp.GridsTask = MyAPIGateway.Parallel.Start(comp.GetBlocksInVolume, comp.OnGetBlocksComplete);
                comp.LastGridsTaskTick = Tick;
            }

            FinishWorkTick(comp, def);
        }

        /// <summary>Owners of characters nobody controls, by entity id, with the tick they were read (the object builder is costly)</summary>
        private readonly Dictionary<long, VRage.MyTuple<long, int>> _characterOwners = new Dictionary<long, VRage.MyTuple<long, int>>();

        private long CharacterOwner(IMyCharacter character)
        {
            VRage.MyTuple<long, int> known;
            if (_characterOwners.TryGetValue(character.EntityId, out known) && Tick - known.Item2 < 600)
                return known.Item1;
            if (_characterOwners.Count >= 512)
                _characterOwners.Clear();
            var owner = (character.GetObjectBuilder() as MyObjectBuilder_Character)?.OwningPlayerIdentityId ?? 0;
            _characterOwners[character.EntityId] = new VRage.MyTuple<long, int>(owner, Tick);
            return owner;
        }

        /// <summary>
        /// As MyAngleGrinder: with friendly fire off, a hand grinder does not harm its holder's own character or a player who is in
        /// their faction or a friendly one (or friendly by reputation where one side has none). The game's hand welder and hand
        /// drill make no such check (MyWelder; MyDrillBase looks up a player controlling the hand drill, and there is none).
        /// </summary>
        private bool FriendlyFireBlocked(ToolComp comp, IMyCharacter character, long ownerId)
        {
            if (comp.IsBlock || comp.Mode != ToolMode.Grind || MyAPIGateway.Session.SessionSettings.EnableFriendlyFire || ownerId == 0)
                return false;
            // The character's player, as the game takes it (MyCharacter.GetPlayerIdentityId, the character's owner): the one
            // controlling it, else the owner saved with it (a body whose player is offline or controls something else)
            var targetId = MyAPIGateway.Players.GetPlayerControllingEntity(character)?.IdentityId ?? CharacterOwner(character);
            if (targetId == 0)
                return false;
            if (targetId == ownerId)
                return true;
            var factions = MyAPIGateway.Session.Factions;
            var ownerFaction = factions.TryGetPlayerFaction(ownerId);
            var targetFaction = factions.TryGetPlayerFaction(targetId);
            if (ownerFaction == null && targetFaction == null)
                return false;
            if (ownerFaction == targetFaction)
                return true;
            if (ownerFaction == null)
                return factions.GetReputationBetweenPlayerAndFaction(ownerId, targetFaction.FactionId) >= 500;
            if (targetFaction == null)
                return factions.GetReputationBetweenPlayerAndFaction(targetId, ownerFaction.FactionId) >= 500;
            return factions.GetRelationBetweenFactions(ownerFaction.FactionId, targetFaction.FactionId) == MyRelationsBetweenFactions.Friends;
        }

        private void FinishWorkTick(ToolComp comp, ToolDefinition def)
        {
            // A drill's Hit state is set when its job ends; with no job started (nothing in reach, no beam hit) it is set here
            if (comp.Mode != ToolMode.Drill || comp.ActiveThreads == 0)
                UpdateHitState(comp);

            if (!IsDedicated && comp.Draw && comp.Functional)
                DrawComp(comp);

            if (!IsDedicated && def.Debug)
                DrawDebug(comp);
        }

        private void UpdateTurret(ToolComp comp, ModeSpecificData modeData, TurretComp turret, Vector3D worldPos, bool workTick, int tickModUpdate, bool shooting)
        {
            var def = modeData.Definition;
            // Modes can share a turret: its parts turn with this mode's limits, speed and rest position
            if (def.Turret != null && turret.ModeDefinition != def.Turret)
                turret.UseMode(def.Turret);
            var dirty = comp.TargetsDirty || turret.Targets.Count < 1;
            if (dirty && comp.GridsTask.IsComplete && comp.CallbackComplete)
            {
                // Remembered blocks may no longer match the filters: not worked again while the new target list waits for its slot
                if (comp.TargetsDirty)
                    comp.ClearWorkCache();

                var refreshDue = comp.TargetsDirty || Tick >= turret.NextRefreshTick;
                if (refreshDue && (Tick - turret.LastRefreshTick) > comp.WorkInterval && tickModUpdate < Math.Max(1, comp.WorkInterval / 2))
                {
                    turret.RefreshTargetList(def, worldPos);
                    turret.LastRefreshTick = Tick;

                    if (comp.TargetsDirty)
                    {
                        turret.DeselectTarget();
                        comp.ClearWorkCache(); // remembered blocks may no longer match the filters
                        comp.TargetsDirty = false;
                    }
                }
            }

            if (workTick)
            {
                // The terminal is refreshed once at the end if the target changed (not once per candidate tried)
                var startTarget = turret.ActiveTarget;
                if (turret.HasTarget)
                {
                    var target = turret.ActiveTarget;
                    var projector = ((MyCubeGrid)target.CubeGrid).Projector as IMyProjector;

                    var closing = target.CubeGrid.MarkedForClose || target.FatBlock != null && target.FatBlock.MarkedForClose;
                    var finished = target.IsFullyDismounted || comp.Mode == ToolMode.Weld && projector == null && target.IsFullIntegrity && !target.HasDeformation;
                    var outOfRange = Vector3D.DistanceSquared(target.CubeGrid.GridIntegerToWorld(target.Position), worldPos) > (def.Turret ?? turret.Definition).TargetRadiusSqr; // this mode's range (a turret can be shared)
                    if (closing || finished || outOfRange || (projector != null && projector.CanBuild(target, true) != BuildCheckResult.OK))
                    {
                        turret.DeselectTarget(false);
                    }
                    else if (!turret.TrackTarget())
                    {
                        // Outside the rotation limits now: do not pick it again straight away
                        turret.MarkFailed(target);
                        turret.DeselectTarget(false);
                    }
                }

                if (!turret.HasTarget && turret.Targets.Count > 0)
                    turret.SelectNewTarget(worldPos, false);

                while (turret.HasTarget && !turret.TrackTarget())
                {
                    // Outside the turret's rotation limits: do not pick it again straight away
                    turret.MarkFailed(turret.ActiveTarget);
                    if (turret.Targets.Count == 0)
                    {
                        turret.DeselectTarget(false);
                        break;
                    }
                    turret.SelectNewTarget(worldPos, false);
                }

                if (turret.ActiveTarget != startTarget && comp.IsBlock)
                    comp.RefreshTerminal();

                if (turret.HasTarget)
                    turret.LastTargetTick = Tick;

                //Delay at least a couple projector updates to ensure no targets before returning home
                if (!turret.HasTarget && !turret.AtHome && turret.LastTargetTick + 200 <= Tick)
                {
                    turret.GoHome();
                }
            }

            var part1 = turret.Part1;
            var diff1 = part1.DesiredRotation - part1.CurrentRotation;

            // The closest way across +/-Pi, for a part that turns all the way round (its angle kept within +/-Pi): a capped part
            // turns the direct way, inside its limits
            var free1 = !part1.Definition.RotationCapped;
            if (free1)
                diff1 = MathHelper.WrapAngle(diff1);

            if (!MyUtils.IsZero(diff1, 0.001f))
            {
                var amount = MathHelper.Clamp(diff1, -part1.Definition.RotationSpeed, part1.Definition.RotationSpeed);
                part1.CurrentRotation += amount;
                if (free1)
                    part1.CurrentRotation = MathHelper.WrapAngle(part1.CurrentRotation);
                diff1 -= amount;
            }

            var visDiff1 = MathHelper.WrapAngle(part1.CurrentRotation - part1.VisualRotation);
            if (!MyUtils.IsZero(visDiff1, 0.001f))
            {
                var rotation = part1.RotationFactory.Invoke(visDiff1);
                var lm = part1.Subpart.PositionComp.LocalMatrixRef;
                var translation = lm.Translation;
                lm *= rotation;
                lm.Translation = translation;
                part1.Subpart.PositionComp.SetLocalMatrix(ref lm);
                part1.VisualRotation = part1.CurrentRotation;
            }

            if (def.Debug && !IsDedicated)
            {
                DrawLocalVector(part1.DesiredFacing, part1.Subpart, part1.Parent, Color.Green);
                DrawLocalVector(part1.Facing, part1.Subpart, part1.Parent, Color.Blue);
            }

            var diff2 = 0f;
            if (turret.HasTwoParts)
            {
                var part2 = turret.Part2;
                diff2 = part2.DesiredRotation - part2.CurrentRotation;
                var free2 = !part2.Definition.RotationCapped;
                if (free2)
                    diff2 = MathHelper.WrapAngle(diff2);
                if (!MyUtils.IsZero(diff2, 0.001f))
                {
                    var amount = MathHelper.Clamp(diff2, -part2.Definition.RotationSpeed, part2.Definition.RotationSpeed);
                    part2.CurrentRotation += amount;
                    if (free2)
                        part2.CurrentRotation = MathHelper.WrapAngle(part2.CurrentRotation);
                    diff2 -= amount;
                }

                var visDiff2 = MathHelper.WrapAngle(part2.CurrentRotation - part2.VisualRotation);
                if (!MyUtils.IsZero(visDiff2, 0.001f))
                {
                    var rotation = part2.RotationFactory.Invoke(visDiff2);
                    var lm = part2.Subpart.PositionComp.LocalMatrixRef;
                    var translation = lm.Translation;
                    lm *= rotation;
                    lm.Translation = translation;
                    part2.Subpart.PositionComp.SetLocalMatrix(ref lm);
                    part2.VisualRotation = part2.CurrentRotation;
                }

                if (def.Debug && !IsDedicated)
                {
                    DrawLocalVector(part2.DesiredFacing, part2.Subpart, part2.Parent, Color.Red);
                    DrawLocalVector(part2.Facing, part2.Subpart, part2.Parent, Color.Blue);
                }
            }

            var angleSqr = diff1 * diff1 + diff2 * diff2;
            var partsInBounds = !part1.OutOfBounds && (!turret.HasTwoParts || !turret.Part2.OutOfBounds);
            var aligned = turret.HasTarget && partsInBounds && angleSqr < (modeData.Definition.Turret ?? turret.Definition).AimingToleranceSqr;
            if (aligned != turret.Aligned)
            {
                turret.Aligned = aligned;

                if (!shooting)
                {
                    // Losing the aim removes from the lowest click state up: adding Firing also set the click states
                    // (LeftClick, RightClick, Click), and they share its effects' lifetime. The On state stays (UpdateAvState)
                    comp.UpdateAvState(turret.Aligned ? Trigger.Firing : Trigger.LeftClick, turret.Aligned);
                }
            }

            if (turret.HasTarget && turret.ActiveTarget != null && comp.Draw && !IsDedicated)
            {
                var slim = turret.ActiveTarget;
                DrawLine(worldPos, slim.CubeGrid.GridIntegerToWorld(slim.Position), Color.BlueViolet, 0.01f);
            }
        }

        private void StartDrillTask(ToolComp comp, ToolDefinition def, ToolDefinition.ActionDefinition toolValues, IMyVoxelBase voxel, Vector3D worldPos, Vector3D worldForward, Vector3D worldUp)
        {
            var voxelBase = (MyVoxelBase)voxel;
            if (voxelBase.GetOrePriority() == 0)
                return;

            var localCentre = Vector3D.Transform(worldPos + Vector3D.TransformNormal(voxelBase.SizeInMetresHalf, voxel.WorldMatrix), voxel.WorldMatrixNormalizedInv);
            var matrixNI = voxel.PositionComp.WorldMatrixNormalizedInv;
            Vector3D localForward;
            Vector3D.TransformNormal(ref worldForward, ref matrixNI, out localForward);

            Vector3I minExtent;
            Vector3I maxExtent;
            var drillObb = default(MyOrientedBoundingBoxD);
            if (def.EffectShape == EffectShape.Cuboid)
            {
                Vector3D localUp;
                Vector3D.TransformNormal(ref worldUp, ref matrixNI, out localUp);
                var orientation = Quaternion.CreateFromForwardUp(localForward, localUp);

                drillObb = new MyOrientedBoundingBoxD(localCentre, toolValues.HalfExtent, orientation);
                var box = drillObb.GetAABB();
                minExtent = Vector3I.Round(localCentre - box.HalfExtents);
                maxExtent = Vector3I.Round(localCentre + box.HalfExtents);
            }
            else if (def.EffectShape == EffectShape.Cylinder)
            {
                // Around the cylinder's centre (as DrillCylinder places it): half its length plus its radius bounds it on every axis
                var cylCentre = localCentre + localForward * (toolValues.Length / 2); // worldPos was moved back by length/2
                var offset = toolValues.Length / 2 + toolValues.Radius + 1;
                minExtent = Vector3I.Round(cylCentre - offset);
                maxExtent = Vector3I.Round(cylCentre + offset);
            }
            else
            {
                var drillRadius = toolValues.BoundingRadius;
                minExtent = Vector3I.Round(localCentre - drillRadius);
                maxExtent = Vector3I.Round(localCentre + drillRadius);
            }

            var size = voxel.Storage.Size - Vector3I.One; // the last cell in the storage
            var min = Vector3I.Max(minExtent, Vector3I.Zero);
            var max = Vector3I.Min(maxExtent, size);
            // Wholly outside the storage. A line's region is worked out below from its whole length
            if (def.EffectShape != EffectShape.Line && (min.X > max.X || min.Y > max.Y || min.Z > max.Z))
                return;

            if (def.Debug)
            {
                var offset = voxelBase.SizeInMetresHalf;
                var drawBox = new BoundingBoxD((Vector3D)min - offset, (Vector3D)max - offset);
                var drawObb = new MyOrientedBoundingBoxD(drawBox, voxel.PositionComp.LocalMatrixRef);
                DrawBox(drawObb, Color.IndianRed, false, 4, 0.005f);
            }

            var data = DrillDataPool.Count > 0 ? DrillDataPool.Pop() : new DrillData();
            data.Voxel = voxel;
            data.Obb = drillObb;
            data.Comp = comp;
            data.Def = def;
            data.Values = toolValues;
            data.Amount = Rates.Amount(ToolMode.Drill);
            data.Yield = Rates.Effective.DrillYield;
            data.RegionStorage = voxel.Storage;
            data.Region = new BoundingBoxI(min - 1, max + 1);
            switch (def.EffectShape)
            {
                case EffectShape.Sphere:
                    data.Min = min;
                    data.Max = max;
                    data.Origin = localCentre;
                    data.Direction = localForward;
                    data.Work = comp.DrillSphere;
                    break;
                case EffectShape.Cylinder:
                    data.Min = min;
                    data.Max = max;
                    data.Origin = localCentre;
                    data.Direction = localForward;
                    data.Work = comp.DrillCylinder;
                    break;
                case EffectShape.Cuboid:
                    data.Min = min;
                    data.Max = max;
                    data.Origin = localCentre;
                    data.Direction = localForward;
                    data.Work = comp.DrillCuboid;
                    break;
                case EffectShape.Line:
                    data.Origin = worldPos;
                    data.Direction = worldForward;
                    data.Work = comp.DrillLine;

                    // The line runs from the tool forward; DrillLine reads up to radius + 1 around it. It works in whole segments of
                    // 2 x radius, so the last segment can end past the tool's length: the region goes to the end of that segment.
                    var voxelWorldExtent = Vector3D.TransformNormal(voxelBase.SizeInMetresHalf, voxel.WorldMatrix);
                    var segment = 2f * toolValues.Radius;
                    var reach = segment > 0f ? (float)Math.Ceiling(toolValues.Length / segment) * segment : toolValues.Length;
                    var lineStart = Vector3D.Transform(worldPos + voxelWorldExtent, voxel.WorldMatrixNormalizedInv);
                    var lineEnd = Vector3D.Transform(worldPos + worldForward * reach + voxelWorldExtent, voxel.WorldMatrixNormalizedInv);
                    var pad = toolValues.Radius + 2;
                    var lineMin = Vector3I.Max(Vector3I.Round(Vector3D.Min(lineStart, lineEnd) - pad), Vector3I.Zero);
                    var lineMax = Vector3I.Min(Vector3I.Round(Vector3D.Max(lineStart, lineEnd) + pad), size);
                    if (lineMin.X > lineMax.X || lineMin.Y > lineMax.Y || lineMin.Z > lineMax.Z)
                    {
                        data.Clean();
                        DrillDataPool.Push(data);
                        return;
                    }
                    data.Region = new BoundingBoxI(lineMin, lineMax);
                    break;
                default:
                    data.Clean();
                    DrillDataPool.Push(data);
                    return;
            }
            // The voxels cut must be outside any zone that forbids drilling, wherever the tool itself is
            var cutLocal = new BoundingBoxD((Vector3D)data.Region.Min - voxelBase.SizeInMetresHalf, (Vector3D)data.Region.Max - voxelBase.SizeInMetresHalf);
            var cutWorld = cutLocal.TransformFast(voxel.WorldMatrix);
            if (!MySessionComponentSafeZones.IsActionAllowed(cutWorld, CastHax(MySessionComponentSafeZones.AllowedActions, (int)ToolMode.Drill), comp.ToolEntity.EntityId))
            {
                data.Clean();
                DrillDataPool.Push(data);
                return;
            }

            comp.ActiveThreads++;
            StartOrQueueDrill(data);
        }

        /// <summary>
        /// Two drill jobs that read the same voxels before either writes would both pay out the ore for them.
        /// A job whose region overlaps a running job's waits until that job is done. Every job still runs, so
        /// every machine cuts the same voxels, and no worker thread is blocked.
        /// </summary>
        private void StartOrQueueDrill(DrillData data)
        {
            if (IsDrillRegionBusy(data))
            {
                WaitingDrills.Add(data);
                return;
            }

            RunningDrills.Add(data);
            data.Job = MyAPIGateway.Parallel.Start(data.Work, data.Comp.OnDrillComplete, data);
        }

        private bool IsDrillRegionBusy(DrillData data)
        {
            for (int i = 0; i < RunningDrills.Count; i++)
            {
                var running = RunningDrills[i];
                if (running.RegionStorage == data.RegionStorage && running.Region.Intersects(data.Region))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Main thread, from a drill job's callback: frees its region and starts the waiting jobs that can run now.
        /// </summary>
        internal void OnDrillFinished(DrillData data)
        {
            RunningDrills.Remove(data);

            for (int i = 0; i < WaitingDrills.Count; i++)
            {
                var waiting = WaitingDrills[i];
                if (IsDrillRegionBusy(waiting))
                    continue;

                WaitingDrills.RemoveAt(i--);

                var comp = waiting.Comp;
                if (comp == null || comp.Closed)
                {
                    // The tool was removed while its job waited: drop the job
                    if (comp != null)
                        comp.ActiveThreads--;
                    waiting.Clean();
                    DrillDataPool.Push(waiting);
                    continue;
                }

                RunningDrills.Add(waiting);
                waiting.Job = MyAPIGateway.Parallel.Start(waiting.Work, comp.OnDrillComplete, waiting);
            }
        }

        /// <summary>
        /// Safe zone check for the tool's own position, refreshed every few ticks.
        /// </summary>
        private bool IsToolActionAllowed(ToolComp comp)
        {
            if (Tick - comp.SafeZoneCheckTick < SafeZoneCheckInterval)
                return comp.SafeZoneAllowed;

            comp.SafeZoneCheckTick = Tick;
            if (comp.IsBlock)
            {
                var gridComp = comp.GridComp;
                gridComp.UpdateGridSafezone();
                if (!gridComp.NearSafezone)
                    return comp.SafeZoneAllowed = true;
            }

            comp.SafeZoneAllowed = MySessionComponentSafeZones.IsActionAllowed(comp.Parent, CastHax(MySessionComponentSafeZones.AllowedActions, (int)comp.Mode));
            return comp.SafeZoneAllowed;
        }

        /// <summary>
        /// Pushes a changed power requirement to the grid. The game only reads the requirement on Sink.Update().
        /// </summary>
        private void UpdateSinkInput(ToolComp comp)
        {
            var required = comp.RequiredInput();
            if (required == comp.LastRequiredInput || comp.Sink == null)
                return;

            comp.LastRequiredInput = required;
            comp.Sink.Update();
            comp.UpdatePower = true;
        }

        private MyStringHash GetHitMaterial(IHitInfo hit)
        {
            var entity = hit.HitEntity;
            if (entity is MyVoxelBase)
            {
                var hitPos = hit.Position;
                var voxelMatDef = ((MyVoxelBase)entity).GetMaterialAt(ref hitPos);
                return voxelMatDef?.MaterialTypeNameHash ?? _materialRock;
            }

            if (entity is IMyCharacter)
                return _materialCharacter;

            if (entity is MyEnvironmentSector)
                return _materialTree;

            return _materialMetal;
        }

        private void EnsureGroupMap(GridComp gridComp)
        {
            var grid = gridComp.Grid;
            if (grid == null)
                return;

            var group = MyAPIGateway.GridGroups.GetGridGroup(GridLinkTypeEnum.Logical, grid);
            if (group == null)
                return;

            // Groups that existed before this session component subscribed never raised OnGridGroupCreated
            if (!GridGroupMap.ContainsKey(group))
                GridGroupsOnOnGridGroupCreated(group);

            gridComp.UpdateGroupMap();
        }

        internal void AddTool(ToolComp comp)
        {
            ToolMap[comp.ToolEntity.EntityId] = comp;
            ToolList.Add(comp);
        }

        internal void RemoveTool(ToolComp comp)
        {
            ToolComp current;
            var id = comp.ToolEntity.EntityId;
            if (ToolMap.TryGetValue(id, out current) && current == comp)
                ToolMap.Remove(id);

            if (!comp.GridsTask.IsComplete)
                ClosingTasks.Add(comp.GridsTask);

            // Let the AV loop stop and clean up any effects still running for this tool
            for (int i = 0; i < comp.ActiveEffects.Count; i++)
                comp.ActiveEffects[i].Expired = true;

            _toolListDirty = true;
        }

        private void CompactToolList()
        {
            for (int i = ClosingTasks.Count - 1; i >= 0; i--)
            {
                if (ClosingTasks[i].IsComplete)
                    ClosingTasks.RemoveAtFast(i);
            }

            if (!_toolListDirty)
                return;

            _toolListDirty = false;
            var write = 0;
            for (int read = 0; read < ToolList.Count; read++)
            {
                var comp = ToolList[read];
                if (comp.Closed)
                    continue;

                ToolList[write++] = comp;
            }
            ToolList.RemoveRange(write, ToolList.Count - write);
        }

        internal MyPhysicalItemDefinition GetOreItemDefinition(string ore)
        {
            MyPhysicalItemDefinition itemDef;
            if (_oreItemDefs.TryGetValue(ore, out itemDef))
                return itemDef;

            var id = new MyDefinitionId(typeof(MyObjectBuilder_Ore), ore);
            if (!MyDefinitionManager.Static.TryGetPhysicalItemDefinition(id, out itemDef))
                Logs.WriteLine($"No physical item definition for ore {ore}");

            _oreItemDefs[ore] = itemDef;
            return itemDef;
        }

        private void RegisterBrokenComp(ToolComp comp, Exception ex, string msg = "")
        {
            var firstTime = !comp.Broken;
            comp.Broken = true;
            comp.BrokenTick = Tick;

            if (!firstTime)
                return;

            Logs.WriteLine($"Exception in step {msg}");
            Logs.LogException(ex);

            if (comp.IsBlock)
                Logs.WriteLine($"{Logs.Clean(comp.BlockTool.CustomName)} on grid {Logs.Clean(comp.Grid?.DisplayName)} is broken!");
            else
                Logs.WriteLine($"{comp.HandTool.DefinitionId.SubtypeName} on player {Logs.Clean((comp.Parent as IMyCharacter)?.DisplayName)} is broken!");
        }

        private void UnregisterBrokenComp(ToolComp comp)
        {
            comp.Broken = false;
            comp.BrokenTick = 0;

            if (comp.IsBlock)
            {
                Logs.WriteLine($"{Logs.Clean(comp.BlockTool.CustomName)} on grid {Logs.Clean(comp.Grid?.DisplayName)} is no longer broken.");
                return;
            }

            Logs.WriteLine($"{comp.HandTool.DefinitionId.SubtypeName} on player {Logs.Clean((comp.Parent as IMyCharacter)?.DisplayName)} is no longer broken.");
        }

        private void DrawComp(ToolComp comp)
        {
            Vector3D worldPos, worldForward, worldUp;
            CalculateWorldVectors(comp, out worldPos, out worldForward, out worldUp, true);

            var modeData = comp.ModeMap[comp.Mode];
            // A Hit tool whose beam hits nothing works nowhere: no outline
            if (modeData.Definition.Location == Location.Hit && modeData.Definition.EffectShape != EffectShape.Ray && !comp.HitInfo.IsValid)
                return;
            // A Hit tool works where its ray hit: the outline is drawn there (a Hit cylinder runs forward from the hit)
            if (modeData.Definition.Location == Location.Hit && modeData.Definition.EffectShape != EffectShape.Ray && comp.HitInfo.IsValid)
            {
                worldPos = comp.HitInfo.Position;
                if (modeData.Definition.EffectShape == EffectShape.Cylinder)
                    worldPos += worldForward * comp.GetToolValues(modeData.Definition).Length * 0.5;
            }
            var toolValues = comp.GetToolValues(modeData.Definition);

            MatrixD drawMatrix;
            switch (modeData.Definition.EffectShape)
            {
                case EffectShape.Sphere:
                    drawMatrix = MatrixD.CreateWorld(worldPos, worldForward, worldUp);
                    DrawSphere(drawMatrix, toolValues.Radius, Color.LawnGreen, false, 20, 0.01f);
                    break;
                case EffectShape.Cylinder:
                    drawMatrix = MatrixD.CreateWorld(worldPos, worldUp, worldForward);
                    DrawCylinder(drawMatrix, toolValues.Radius, toolValues.Length, Color.LawnGreen);
                    break;
                case EffectShape.Cuboid:
                    var quat = Quaternion.CreateFromForwardUp(worldForward, worldUp);
                    var obb = new MyOrientedBoundingBoxD(worldPos, toolValues.HalfExtent, quat);
                    DrawBox(obb, Color.LawnGreen, false, 5, 0.005f);
                    break;
                case EffectShape.Line:
                    DrawLine(worldPos, worldForward, Color.LawnGreen, 0.025f, toolValues.Length);
                    break;
                case EffectShape.Ray:
                    DrawLine(worldPos, worldForward, Color.LawnGreen, 0.025f, toolValues.Length);
                    break;
                default:
                    return;
            }
        }

        private void DrawDebug(ToolComp comp)
        {
            comp.DrawBoxes.ApplyAdditions();
            foreach (var tuple in comp.DrawBoxes)
            {
                DrawBox(tuple.Item1, tuple.Item2, false, 2, 0.01f);
            }
        }

        /// <summary>
        /// The scan's checks of a grid, also run on remembered blocks' grids (ToolComp.PruneWorkSet): the grid's owner, connections
        /// and shields can change while blocks are remembered.
        /// </summary>
        internal bool GridEligible(ToolComp comp, ToolDefinition def, MyCubeGrid grid, IMyFaction toolFaction, bool checkShield, bool checkOwnGrid = true, bool turretAim = false)
        {
            // Drills do no grid work: no block scan or block index for them. A drill turret still aims at blocks, as before
            // (what it drills is where it points)
            if (comp.Mode == ToolMode.Drill && !turretAim || !grid.Editable)
                return false;

            var isBlock = comp.IsBlock;
            if (checkOwnGrid && isBlock && !def.AffectOwnGrid && (grid == comp.Grid || comp.GridComp != null && comp.GridComp.IsOwnOrConnected(grid)))
                return false;

            var weldMode = comp.Mode == ToolMode.Weld;
            var projector = grid.Projector as IMyProjector;
            if (projector == null)
            {
                if (grid.IsPreview)
                    return false;
            }
            else if (!weldMode || projector.BuildableBlocksCount == 0)
            {
                return false;
            }
            else if (isBlock && !MyAPIGateway.Session.CreativeMode && !ProjectionBuild.BlockToolMayBuildFrom(comp, projector))
            {
                return false; // See ProjectionBuild: limits a mod cannot check, an enemy's projector, a tool with no player owner
            }

            if (!weldMode && (grid.Immune || !grid.DestructibleBlocks || grid.Physics == null || !grid.Physics.Enabled))
                return false;

            if (comp.HasTargetControls)
            {
                var bigOwners = grid.BigOwners;
                var gridOwner = grid.Projector?.OwnerId ?? (bigOwners.Count > 0 ? bigOwners[0] : 0);
                var relation = comp.GetRelationToPlayer(gridOwner, toolFaction);
                if ((relation & comp.Targets) == TargetTypes.None)
                    return false;
            }

            if (checkShield && DSAPIReady)
            {
                var shieldBlock = DSAPI.MatchEntToShieldFast(grid, true);
                if (shieldBlock != null && comp.GetRelationToPlayer(shieldBlock.OwnerId, toolFaction) > TargetTypes.Friendly)
                    return false;
            }
            return true;
        }

        /// <summary>
        /// The tool worked on an entity. A drill's flag is cleared only when its voxel job ends: its entity work is remembered by tick.
        /// </summary>
        private void MarkEntityWork(ToolComp comp)
        {
            if (comp.Mode == ToolMode.Drill)
                comp.LastWorkTick = Tick;
            else
                comp.Working = true;
        }

        /// <summary>
        /// A hand tool that stopped (its player let go, or its suit ran out of energy) ends its Hit and ray states: it has no click
        /// or On state whose end would do it. Not while a drill job runs: OnDrillComplete ends Hit when the job is done.
        /// </summary>
        private void EndHandToolHit(ToolComp comp)
        {
            if (comp.ActiveThreads > 0)
                return;
            // As UpdateHitState: work done counts for the status page, and does not start Hit on the next shot
            if (comp.Working)
                comp.LastWorkTick = Tick;
            comp.Working = false;
            if (comp.WasHitting)
            {
                comp.WasHitting = false; // (UpdateAvState clears it only for a definition with a Hit event)
                comp.UpdateAvState(Trigger.Hit, false); // also ends RayHit
            }
            if (comp.HitInfo.IsValid)
                comp.UpdateHitInfo(false);
        }

        private void UpdateHitState(ToolComp comp)
        {
            var operational = comp.Functional && comp.Powered && comp.Enabled;
            // A tracking turret works while aligned on a target, without being On
            var turret = comp.ModeMap[comp.Mode].Turret;
            // (a hand tool fires while its player holds it firing)
            var firing = comp._activated || comp.GunBase.Shooting || !comp.IsBlock && comp.HandTool.IsShooting
                || comp.TrackingActive && turret.HasTarget && turret.Aligned;

            var hitting = comp.Working && operational && firing;
            if (hitting != comp.WasHitting)
            {
                comp.WasHitting = hitting;
                comp.UpdateAvState(Trigger.Hit, hitting);
            }

            if (comp.Working)
                comp.LastWorkTick = Tick;
            comp.Working = false;
        }

        /// <summary>
        /// The tool's origin point. CalculateWorldVectors puts a cylinder's work position half its length behind it, where the work
        /// shapes start; the turret's target sphere and the ore drop point use the origin point itself.
        /// </summary>
        private static Vector3D OriginPoint(ToolComp comp, ToolDefinition def, Vector3D worldPos, Vector3D worldForward)
        {
            if (def.EffectShape != EffectShape.Cylinder)
                return worldPos;
            return worldPos + worldForward * comp.GetToolValues(def).Length * 0.5f;
        }

        private void CalculateWorldVectors(ToolComp comp, out Vector3D worldPos, out Vector3D worldForward, out Vector3D worldUp, bool draw = false)
        {
            var modeData = comp.ModeMap[comp.Mode];
            var def = modeData.Definition;
            var pos = comp.ToolEntity.PositionComp;
            try
            {
                var location = def.Location;
                // Emitter based origins fall back to the tool centre when the model has no emitter dummy
                if (!modeData.HasEmitter && (location == Location.Emitter || location == Location.Hit || location == Location.Forward))
                    location = Location.Centre;

                switch (location)
                {
                    case Location.Emitter:
                    case Location.Hit:
                    case Location.Forward:
                        var matrix = modeData.cachedDummyMatrix;
                        var partMatrix = modeData.MuzzlePart.PositionComp.WorldMatrixRef;
                        var localPos = matrix.Translation + def.Offset;
                        var muzzleForward = matrix.Forward;
                        var muzzleUp = matrix.Up;
                        Vector3D.Transform(ref localPos, ref partMatrix, out worldPos);
                        Vector3D.TransformNormal(ref muzzleForward, ref partMatrix, out worldForward);
                        Vector3D.TransformNormal(ref muzzleUp, ref partMatrix, out worldUp);
                        break;
                    case Location.Parent:
                        var parent = comp.Parent;
                        var parentMatrix = comp.IsBlock ? parent.PositionComp.WorldMatrixRef : ((IMyCharacter)parent).GetHeadMatrix(true);
                        worldPos = comp.IsBlock ? parent.PositionComp.WorldAABB.Center : parentMatrix.Translation;

                        Vector3D offset;
                        Vector3D.Rotate(ref def.Offset, ref parentMatrix, out offset);
                        worldPos += offset;

                        worldForward = parentMatrix.Forward;
                        worldUp = parentMatrix.Up;
                        break;
                    default:
                        var toolMatrix = pos.WorldMatrixRef;
                        worldPos = pos.WorldAABB.Center;
                        Vector3D.Rotate(ref def.Offset, ref toolMatrix, out offset);
                        worldPos += offset;

                        worldForward = toolMatrix.Forward;
                        worldUp = toolMatrix.Up;
                        break;
                }
                comp.LastWorldVectorCalcTick = Tick;

                // Every cylinder is centred on its origin point (as the debug drawing shows it): the work shapes start at worldPos
                if (!draw && def.EffectShape == EffectShape.Cylinder)
                {
                    var len = comp.GetToolValues(def).Length;
                    worldPos = worldPos - worldForward * len * 0.5f;
                }
            }
            catch (Exception ex)
            {
                // The tool's own centre and axes, not the world origin
                worldPos = pos.WorldAABB.Center;
                worldForward = pos.WorldMatrixRef.Forward;
                worldUp = pos.WorldMatrixRef.Up;

                if (!comp.Broken)
                {
                    Logs.WriteLine($"Location: {def.Location} - Emitter Part Null: {modeData.MuzzlePart == null} - Parent Null: {comp.Parent == null} - Muzzle Null: {modeData.Muzzle == null}");
                    RegisterBrokenComp(comp, ex);
                }
                else
                    comp.BrokenTick = Tick; // still failing: it stays broken, without a new log each time it is retried
            }
        }

        internal void StartComps()
        {
            try
            {
                _startGrids.ApplyAdditions();
                for (int i = 0; i < _startGrids.Count; i++)
                {
                    var grid = _startGrids[i];

                    if (grid?.Physics == null || grid.IsPreview || grid.MarkedForClose)
                        continue;

                    // AddedToScene can fire more than once for the same grid
                    if (GridMap.ContainsKey(grid))
                        continue;

                    var gridComp = GridCompPool.Count > 0 ? GridCompPool.Pop() : new GridComp(this);
                    GridMap[grid] = gridComp;
                    GridList.Add(gridComp);
                    gridComp.Init(grid);
                    grid.OnClose += OnGridClose;
                }
                _startGrids.ClearImmediate();

                _startComps.ApplyAdditions();
                for (int i = 0; i < _startComps.Count; i++)
                {
                    var entity = _startComps[i];
                    try
                    {
                        StartComp(entity);
                    }
                    catch (Exception ex)
                    {
                        // One bad entity must not keep every later tool from starting
                        Logs.LogException(ex);
                    }
                }
                _startComps.ClearImmediate();
            }
            catch (Exception ex)
            {
                Logs.LogException(ex);
            }

        }

        private void StartComp(MyEntity entity)
        {
            if (entity == null || entity.MarkedForClose)
                return;

            if (entity is MyCubeBlock)
            {
                var block = (MyCubeBlock)entity;

                if (block.CubeGrid?.Physics == null || block.CubeGrid.IsPreview)
                    return;

                GridComp gridComp;
                if (!GridMap.TryGetValue(block.CubeGrid, out gridComp))
                    return;

                var tool = block as IMyConveyorSorter;
                if (tool == null)
                    return;

                List<ToolDefinition> defs;
                if (!DefinitionMap.TryGetValue(tool.BlockDefinition, out defs))
                    return;

                // Re-added to the scene: keep the existing component and its state
                ToolComp existing;
                if (ToolMap.TryGetValue(block.EntityId, out existing) && !existing.Closed && existing.ToolEntity == entity)
                {
                    gridComp.AddComp(existing);
                    return;
                }

                var comp = new ToolComp(this, entity, defs);
                AddTool(comp);
                entity.Components.Add(comp);
                comp.EnsureStorage(); // after the component: see EnsureStorage
                gridComp.AddComp(comp);
                API.AttachPending(comp); // scripts and mods that registered before the tool started
                return;
            }

            if (entity is IMyHandheldGunObject<MyDeviceBase>)
            {
                if (!entity.DefinitionId.HasValue)
                    return;

                List<ToolDefinition> defs;
                if (!DefinitionMap.TryGetValue(entity.DefinitionId.Value, out defs))
                    return;

                ToolComp existing;
                if (ToolMap.TryGetValue(entity.EntityId, out existing) && !existing.Closed && existing.ToolEntity == entity)
                    return;

                var comp = new ToolComp(this, entity, defs);
                AddTool(comp);
                entity.Components.Add(comp);
                comp.EnsureStorage(); // after the component: see EnsureStorage
                API.AttachPending(comp); // mods that registered before the tool started (before FunctionalInit: they hear its states)
                comp.FunctionalInit();
            }
        }
    }
}
