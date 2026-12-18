using System;
using System.Collections.Generic;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Definitions;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.ModAPI;
using ToolCore.Comp;
using ToolCore.Session;
using VRage.Game;
using VRage.Game.ModAPI;
using VRage.Utils;
using VRageMath;

namespace ToolCore.Utils
{
    /// <summary>
    /// Builds the first stage of a projected block for a tool, on the server.
    ///
    /// In survival, IMyProjector.Build only builds when the builder entity is a character or a vanilla ship welder with the first
    /// component in its inventory (MyProjectorBase.BuildInternal). A ToolCore block tool is a conveyor sorter, so the game ignored
    /// every request and the tool still used up a component. Block tools in survival now place the block the way the projector
    /// does it, through MyCubeGrid.BuildBlockRequestInternal, which runs the game's safe zone, DLC, research, placement and
    /// connectivity checks and sends the new block to every client. Hand tools pass their character, which the game accepts, and
    /// the game takes the component from it. Creative worlds keep IMyProjector.Build.
    ///
    /// Mods cannot read a player's PCU or per-type block limits (MySession and MyBlockLimits are not on the mod whitelist), and
    /// BuildBlockRequestInternal does not check them. So while the world has block limits and ToolCore's RespectPlayerMaxPCU
    /// setting is on (the default), block tools do not build from projections in survival; hand tools do, and the game checks
    /// their limits. Stateless: every value comes from the arguments.
    /// </summary>
    internal static class ProjectionBuild
    {
        /// <summary>
        /// False while the world has block limits and RespectPlayerMaxPCU is on: block tools then leave projections alone in survival.
        /// </summary>
        internal static bool BlockToolsMayBuild(ToolSession session)
        {
            // Clients have no CoreSettings: they use the value the server sent (true until it arrives)
            var respect = session.Settings.CoreSettings?.RespectPlayerMaxPCU ?? session.Settings.RespectPlayerMaxPCU;
            return !respect || MyAPIGateway.Session.SessionSettings.BlockLimitsEnabled == MyBlockLimitsEnabledEnum.NONE;
        }

        /// <summary>
        /// The quick checks a block tool's build from this projector fails on, whatever the block: run before anything is pulled.
        /// </summary>
        internal static bool BlockToolMayBuildFrom(ToolComp comp, IMyProjector projector)
        {
            var owner = comp.Session.IsMultiPlayer ? comp.BlockTool?.OwnerId ?? 0 : MyAPIGateway.Session.Player?.IdentityId ?? 0;
            return BlockToolMayBuildFrom(comp, projector, owner);
        }

        internal static bool BlockToolMayBuildFrom(ToolComp comp, IMyProjector projector, long owner)
        {
            if (!BlockToolsMayBuild(comp.Session))
                return false;
            // As a vanilla ship welder: no building from a projector whose builder is an enemy of the tool's owner
            var tool = comp.BlockTool;
            var projectorBuiltBy = projector.SlimBlock.BuiltBy;
            if (tool == null || projectorBuiltBy != 0 && tool.GetUserRelationToOwner(projectorBuiltBy) == MyRelationsBetweenPlayerAndBlock.Enemies)
                return false;
            // A tool with no player owner (nobody, an NPC) builds nothing (PlaceFirstStage). Known on the server only.
            return !comp.Session.IsServer || MyAPIGateway.Players.TryGetSteamId(owner) != 0;
        }

        internal static bool BuildProjected(this ToolComp comp, IMyProjector projector, IMySlimBlock slim, MyInventory inventory, long owner, long builtBy, bool creative)
        {
            var cubeDef = slim.BlockDefinition as MyCubeBlockDefinition;
            if (cubeDef?.Components == null || cubeDef.Components.Length == 0)
                return false;
            var firstComponent = cubeDef.Components[0].Definition.Id;

            if (creative)
            {
                projector.Build(slim, owner, comp.ToolEntity.EntityId, true, builtBy);
                return IsBuilt(projector, slim, cubeDef);
            }

            if (inventory == null || inventory.GetItemAmount(firstComponent) < 1)
                return false;

            if (!comp.IsBlock)
            {
                // The game checks and takes the component from the character itself.
                // Not instant: the request comes from the server itself, and on a hosted game the host's creative tools would count
                if (comp.Parent == null)
                    return false;
                projector.Build(slim, owner, comp.Parent.EntityId, false, builtBy);
                // On the server the projector's event runs at once; the game says nothing when it refuses (limits, DLC, component)
                return IsBuilt(projector, slim, cubeDef);
            }

            if (!BlockToolMayBuildFrom(comp, projector, owner))
                return false;

            if (!PlaceFirstStage(comp, projector, slim, cubeDef, owner, builtBy))
                return false;

            inventory.RemoveItemsOfType(1, firstComponent);
            return true;
        }

        private const int BlueprintCheckTicks = 60;

        /// <summary>The projector's blueprint grid the game builds from (its first), or null</summary>
        private static MyObjectBuilder_CubeGrid FirstBlueprintGrid(IMyProjector projector)
        {
            var grids = (projector.GetObjectBuilderCubeBlock(false) as MyObjectBuilder_ProjectorBase)?.ProjectedGrids;
            return grids != null && grids.Count != 0 ? grids[0] : null;
        }

        /// <summary>
        /// The skin the projected block is built with. A DLC skin: when the DLC is the tool owner's. A Steam item skin (no DLC):
        /// when the owner's game was seen keeping it a short while ago; otherwise none, and askOwner is set, so the owner's game
        /// asks for it once the block is built (Utils.SkinCheck), checked by the game as a player's paint request is.
        /// </summary>
        private static MyStringHash KeptSkin(ToolComp comp, MyStringHash skin, ulong steamId, out bool askOwner)
        {
            askOwner = false;
            if (skin == MyStringHash.NullOrEmpty)
                return skin;
            // Skins are kept apart from other definitions (MyDefinitionManager.m_assetModifiers)
            var skinDef = MyDefinitionManager.Static.GetAssetModifierDefinition(new MyDefinitionId(typeof(MyObjectBuilder_AssetModifierDefinition), skin));
            if (skinDef == null)
                return MyStringHash.NullOrEmpty;
            if (skinDef.DLCs != null && skinDef.DLCs.Length != 0)
                return MyAPIGateway.DLC.HasDefinitionDLC(skinDef, steamId) ? skin : MyStringHash.NullOrEmpty;
            if (comp.Session.Skins.Owned(steamId, skin))
                return skin;
            askOwner = true;
            return MyStringHash.NullOrEmpty;
        }

        private static bool PlaceFirstStage(ToolComp comp, IMyProjector projector, IMySlimBlock slim, MyCubeBlockDefinition cubeDef, long owner, long builtBy)
        {
            var grid = projector.CubeGrid as MyCubeGrid;
            var projected = slim.CubeGrid as MyCubeGrid;
            if (grid == null || projected == null || grid.MarkedForClose || projected.MarkedForClose)
                return false;

            string failedType;
            if (!Utils.IsWithinWorldLimits(out failedType, owner, cubeDef.BlockPairName, 1, 1, grid.BlocksCount))
                return false;

            // Orientation and cells: from the projection's frame to the real grid's, through world space.
            var toGrid = MatrixD.Transpose(grid.WorldMatrix);
            var projectedMatrix = projected.WorldMatrix;
            var forward = Vector3D.TransformNormal(Vector3D.TransformNormal(Base6Directions.GetVector(slim.Orientation.Forward), projectedMatrix), toGrid);
            var up = Vector3D.TransformNormal(Vector3D.TransformNormal(Base6Directions.GetVector(slim.Orientation.Up), projectedMatrix), toGrid);
            var forwardDir = Base6Directions.GetClosestDirection((Vector3)forward);
            var upDir = Base6Directions.GetClosestDirection((Vector3)up);
            if (Base6Directions.GetAxis(forwardDir) == Base6Directions.GetAxis(upDir))
                return false;
            var orientation = new MyBlockOrientation(forwardDir, upDir);
            Quaternion rotation;
            orientation.GetQuaternion(out rotation);

            var a = grid.WorldToGridInteger(projected.GridIntegerToWorld(slim.Min));
            var b = grid.WorldToGridInteger(projected.GridIntegerToWorld(slim.Max));
            var center = grid.WorldToGridInteger(projected.GridIntegerToWorld(slim.Position));

            // As the projector does (MyProjectorBase.BuildInternal): the blueprint's own block, with the entity id the projector
            // keeps for it, so links between the blueprint's blocks (toolbar slots, groups, event controllers) stay. Only when the
            // blueprint has no such block, the preview's block with a new id.
            var builder = OriginalBuilder(comp, projector, slim);
            var fromBlueprint = builder != null;
            if (!fromBlueprint)
            {
                builder = slim.GetObjectBuilder(true);
                if (builder == null)
                    return false;
                // The projection's state (inventories, ammo, charge) is not built
                builder.SetupForProjector();
            }
            // Batteries start at the definition's initial charge
            var battery = builder as MyObjectBuilder_BatteryBlock;
            var batteryDef = cubeDef as MyBatteryBlockDefinition;
            if (battery != null && batteryDef != null)
                battery.CurrentStoredPower = batteryDef.InitialStoredPowerRatio * batteryDef.MaxStoredPower;
            if (!fromBlueprint || builder.EntityId == 0 || MyAPIGateway.Entities.EntityExists(builder.EntityId))
            {
                builder.EntityId = NewEntityId(comp.Session.IdRandom);
                if (builder.EntityId == 0)
                    return false;
            }
            builder.ConstructionInventory = null;
            builder.BuiltBy = builtBy;

            var location = new MyCubeGrid.MyBlockLocation(cubeDef.Id, Vector3I.Min(a, b), Vector3I.Max(a, b), center, rotation, 0, owner);
            // The owner's own Steam id: the game checks research and DLC against it. A tool with no player owner (nobody, an NPC)
            // builds nothing, as the server's id would pass both checks.
            var steamId = MyAPIGateway.Players.TryGetSteamId(owner);
            if (steamId == 0)
                return false;
            // The game builds from the builder's own skin when a builder is passed (MyCubeGrid.BuildBlock), so the skin goes into it.
            // A mod cannot call the game's own check (MySessionComponentGameInventory.ValidateItem): see KeptSkin
            bool askOwner;
            var skin = KeptSkin(comp, slim.SkinSubtypeId, steamId, out askOwner);
            builder.SkinSubtypeId = skin.String;
            var visuals = new MyCubeGrid.MyBlockVisuals(slim.ColorMaskHSV.PackHSVToUint(), skin);
            grid.BuildBlockRequestInternal(visuals, location, builder, comp.ToolEntity.EntityId, false, owner, steamId, true);

            IMySlimBlock placed = ((IMyCubeGrid)grid).GetCubeBlock(center);
            if (placed == null || placed.BlockDefinition.Id != cubeDef.Id)
                return false;
            if (askOwner)
                comp.Session.Skins.AskOwner(steamId, placed, slim.SkinSubtypeId);
            return true;
        }

        /// <summary>
        /// A copy of the blueprint's block that this projected block shows, as MyProjectorBase.BuildInternal finds it: the first
        /// projected grid's last block at the same cell with the same definition. Null for subgrids and blocks the blueprint lacks.
        /// The projector's object builder holds its blueprint list itself (not a copy) when asked without copy: only read here.
        /// Read once per projection (ToolSession.BlueprintCells), and again when the projector projects another grid or its blueprint
        /// list was swapped (checked once a second, and when a block is not found).
        /// </summary>
        private static MyObjectBuilder_CubeBlock OriginalBuilder(ToolComp comp, IMyProjector projector, IMySlimBlock slim, bool recheck = false)
        {
            if (slim.CubeGrid != projector.ProjectedGrid)
                return null;
            var session = comp.Session;
            var cells = session.BlueprintCells;
            Dictionary<Vector3I, MyObjectBuilder_CubeBlock> map;
            VRage.Game.ModAPI.IMyCubeGrid readFor;
            MyObjectBuilder_CubeGrid source = null;
            var stale = !cells.TryGetValue(projector, out map) || !session.BlueprintGrids.TryGetValue(projector, out readFor) || readFor != projector.ProjectedGrid;
            int checkedAt;
            if (!stale && (recheck || !session.BlueprintChecked.TryGetValue(projector, out checkedAt) || session.Tick - checkedAt >= BlueprintCheckTicks))
            {
                // Another mod can swap the blueprint while the same grid is projected (IMyProjector.SetProjectedGrid). Reading the
                // projector's object builder serialises the whole block: once a second, or when a block is not found
                session.BlueprintChecked[projector] = session.Tick;
                source = FirstBlueprintGrid(projector);
                MyObjectBuilder_CubeGrid readFrom;
                stale = !session.BlueprintSource.TryGetValue(projector, out readFrom) || readFrom != source;
            }
            if (stale)
            {
                if (map == null)
                {
                    map = session.TakeCellMap();
                    cells[projector] = map;
                }
                map.Clear();
                if (source == null)
                    source = FirstBlueprintGrid(projector);
                session.BlueprintGrids[projector] = projector.ProjectedGrid;
                session.BlueprintSource[projector] = source;
                session.BlueprintChecked[projector] = session.Tick;
                if (source?.CubeBlocks != null)
                {
                    // The last block at a cell, as the game's search keeps the last match
                    foreach (var block in source.CubeBlocks)
                    {
                        if (block != null)
                            map[block.Min] = block;
                    }
                }
            }
            session.BlueprintUsed[projector] = session.Tick;
            var min = slim.FatBlock != null ? slim.FatBlock.Min : slim.Position;
            var id = slim.BlockDefinition.Id;
            MyObjectBuilder_CubeBlock found;
            if (!map.TryGetValue(min, out found))
            {
                // Not in the blueprint read: it may have been swapped since the last check
                int lastCheck;
                if (!recheck && session.BlueprintChecked.TryGetValue(projector, out lastCheck) && lastCheck != session.Tick)
                    return OriginalBuilder(comp, projector, slim, true);
                return null;
            }
            if (found.GetId() != id)
            {
                // Blocks overlap at this cell (a broken blueprint): the game's search, cell and definition together, last match
                // The blueprint already read, not the projector again (that serialises the whole block)
                found = null;
                MyObjectBuilder_CubeGrid blueprint;
                session.BlueprintSource.TryGetValue(projector, out blueprint);
                if (blueprint?.CubeBlocks != null)
                {
                    foreach (var block in blueprint.CubeBlocks)
                    {
                        if (block != null && (Vector3I)block.Min == min && block.GetId() == id)
                            found = block;
                    }
                }
                if (found == null)
                    return null;
            }
            return (MyObjectBuilder_CubeBlock)found.Clone();
        }

        /// <summary>True when the real grid now holds this projected block, at the cell the projector builds it in.</summary>
        private static bool IsBuilt(IMyProjector projector, IMySlimBlock slim, MyCubeBlockDefinition cubeDef)
        {
            var grid = projector.CubeGrid;
            var projected = slim.CubeGrid;
            if (grid == null || projected == null || grid.MarkedForClose || projected.MarkedForClose)
                return false;
            var center = grid.WorldToGridInteger(projected.GridIntegerToWorld(slim.Position));
            var placed = grid.GetCubeBlock(center);
            return placed != null && placed.BlockDefinition.Id == cubeDef.Id;
        }

        /// <summary>An entity id in the game's format (type ENTITY in the top byte, random below), not used by any entity.</summary>
        private static long NewEntityId(Random random)
        {
            var bytes = new byte[8];
            for (int i = 0; i < 16; i++)
            {
                random.NextBytes(bytes);
                var id = (1L << 56) | (BitConverter.ToInt64(bytes, 0) & 0xFFFFFFFFFFFFFFL);
                if (!MyAPIGateway.Entities.EntityExists(id))
                    return id;
            }
            return 0;
        }
    }
}
