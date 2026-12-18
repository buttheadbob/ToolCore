using Sandbox.Definitions;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.World;
using Sandbox.ModAPI;
using System.Collections;
using System.Collections.Generic;
using ToolCore.Definitions.Serialised;
using VRage;
using VRage.Game;
using VRage.Game.Entity;
using VRage.Game.ModAPI;
using VRage.ModAPI;
using VRageMath;
using static ToolCore.Comp.ToolComp;

namespace ToolCore.Utils
{
    internal static class Utils
    {
        internal static T CastHax<T>(T typeRef, object castObj) => (T)castObj;

        internal static void EmptyBlockInventories(MyCubeBlock block, MyInventory toolInventory, List<MyPhysicalInventoryItem> tmpItems)
        {
            for (int i = 0; i < block.InventoryCount; i++)
            {
                MyInventory inventory = block.GetInventory(i);
                if (!inventory.Empty())
                {
                    tmpItems.AddRange(inventory.GetItems());
                    for (int j = 0; j < tmpItems.Count; j++)
                    {
                        MyInventory.Transfer(inventory, toolInventory, tmpItems[j].ItemId, -1, null, false);
                    }
                    tmpItems.Clear();
                }
            }
        }

        internal static bool IsWithinWorldLimits(out string failedBlockType, long ownerID, string blockName, int pcuToBuild, int blocksToBuild = 0, int blocksCount = 0, Dictionary<string, int> blocksPerType = null)
        {
            var sessionSettings = MyAPIGateway.Session.SessionSettings;
            var blockLimitsEnabled = sessionSettings.BlockLimitsEnabled;
            failedBlockType = null;
            if (blockLimitsEnabled == MyBlockLimitsEnabledEnum.NONE)
            {
                return true;
            }

            ulong steamId = MyAPIGateway.Players.TryGetSteamId(ownerID);
            // Admins with "ignore PCU limit" skip the checks (as MySession.IsWithinWorldLimits does); other admins are checked
            if (steamId != 0UL && MyAPIGateway.Session.IsUserAdmin(steamId) && MyAPIGateway.Session.IsUserIgnorePCULimit(steamId))
            {
                return true;
            }

            if (sessionSettings.MaxGridSize != 0 && blocksCount + blocksToBuild > sessionSettings.MaxGridSize)
            {
                return false;
            }

            return true;
        }

        internal static void GetModes(this ToolType toolType, List<ToolMode> modes)
        {
            if ((toolType & ToolType.Drill) > 0)
                modes.Add(ToolMode.Drill);
            if ((toolType & ToolType.Grind) > 0)
                modes.Add(ToolMode.Grind);
            if ((toolType & ToolType.Weld) > 0)
                modes.Add(ToolMode.Weld);
        }
    }

    internal static class Extensions
    {
        internal static bool WillBecomeFunctional(this IMySlimBlock slim, float increase)
        {
            var def = slim.BlockDefinition as MyCubeBlockDefinition;

            var current = slim.Integrity > slim.MaxIntegrity * def.CriticalIntegrityRatio;
            if (current) return false;

            var proposed = slim.Integrity + increase * def.IntegrityPointsPerSec > slim.MaxIntegrity * def.CriticalIntegrityRatio;
            return proposed;
        }

        internal static bool TryGetSubpartRecursive(this MyEntity entity, string name, out MyEntitySubpart subpart)
        {
            if (string.IsNullOrEmpty(name))
            {
                subpart = null;
                return false;
            }

            // The game's TryGetSubpart does not check for a missing subpart list
            if (entity.Subparts == null)
            {
                subpart = null;
                return false;
            }

            if (entity.TryGetSubpart(name, out subpart))
                return true;

            foreach (var part in entity.Subparts.Values)
            {
                if (TryGetSubpartRecursive(part, name, out subpart))
                    return true;
            }

            return false;
        }

        internal static bool TryGetDummy(this MyEntity entity, string name, out IMyModelDummy dummy, out MyEntity parent)
        {
            parent = entity;

            if (string.IsNullOrEmpty(name))
            {
                dummy = null;
                return false;
            }

            var dummies = new Dictionary<string, IMyModelDummy>();
            (entity as IMyEntity).Model.GetDummies(dummies);
            if (dummies.TryGetValue(name, out dummy))
                return true;

            var parts = entity.Subparts;
            if (parts == null || parts.Count == 0)
                return false;

            foreach (var part in parts.Values)
            {
                if (TryGetDummy(part, name, out dummy, out parent))
                    return true;
            }
            
            return false;
        }

    }

    /// <summary>
    /// Ordered set of blocks: list order for iteration, hash set for duplicate checks.
    /// </summary>
    internal class BlockCache
    {
        private readonly List<IMySlimBlock> _list = new List<IMySlimBlock>();
        private readonly HashSet<IMySlimBlock> _set = new HashSet<IMySlimBlock>();

        internal int Count => _list.Count;

        internal IMySlimBlock this[int index] => _list[index];

        internal bool Add(IMySlimBlock block)
        {
            if (block == null || !_set.Add(block))
                return false;

            _list.Add(block);
            return true;
        }

        internal bool Contains(IMySlimBlock block)
        {
            return _set.Contains(block);
        }

        internal void RemoveAt(int index)
        {
            _set.Remove(_list[index]);
            _list.RemoveAt(index);
        }

        internal void CopyTo(List<IMySlimBlock> target)
        {
            target.AddRange(_list);
        }

        internal void Clear()
        {
            _list.Clear();
            _set.Clear();
        }
    }
}
