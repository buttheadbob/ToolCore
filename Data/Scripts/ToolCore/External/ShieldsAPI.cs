using Sandbox.ModAPI;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using ToolCore.Session;
using VRage;
using VRage.Game.Entity;
using VRage.Game.ModAPI;
using VRage.ModAPI;
using VRageMath;

namespace DefenseShields
{
    internal class ShieldApi
    {
        private bool _apiInit;
        private Func<IMyTerminalBlock, RayD, long, float, bool, bool, Vector3D?> _rayAttackShield; // negative damage values heal
        private Func<IMyTerminalBlock, LineD, long, float, bool, bool, Vector3D?> _lineAttackShield; // negative damage values heal
        private Func<List<MyEntity>, RayD, bool, bool, long, float, MyTuple<bool, float>> _intersectEntToShieldFast; // fast check of entities for shield
        private Func<IMyTerminalBlock, Vector3D, long, float, bool, bool, bool, bool> _pointAttackShield; // negative damage values heal
        private Func<IMyTerminalBlock, Vector3D, long, float, bool, bool, bool, float?> _pointAttackShieldExt; // negative damage values heal
        private Func<IMyTerminalBlock, Vector3D, long, float, float, bool, bool, bool, float?> _pointAttackShieldCon; // negative damage values heal, conditional secondary damage
        private Func<IMyTerminalBlock, Vector3D, long, float, float, bool, bool, bool, float, float?> _pointAttackShieldHeat; // negative damage values heal, conditional secondary damage
        private Action<IMyTerminalBlock, int> _setShieldHeat;
        private Action<IMyTerminalBlock> _overLoad;
        private Action<IMyTerminalBlock, float> _setCharge;
        private Func<IMyTerminalBlock, RayD, Vector3D?> _rayIntersectShield;
        private Func<IMyTerminalBlock, LineD, Vector3D?> _lineIntersectShield;
        private Func<IMyTerminalBlock, Vector3D, bool> _pointInShield;
        private Func<IMyTerminalBlock, float> _getShieldPercent;
        private Func<IMyTerminalBlock, int> _getShieldHeat;
        private Func<IMyTerminalBlock, float> _getChargeRate;
        private Func<IMyTerminalBlock, int> _hpToChargeRatio;
        private Func<IMyTerminalBlock, float> _getMaxCharge;
        private Func<IMyTerminalBlock, float> _getCharge;
        private Func<IMyTerminalBlock, float> _getPowerUsed;
        private Func<IMyTerminalBlock, float> _getPowerCap;
        private Func<IMyTerminalBlock, float> _getMaxHpCap;
        private Func<IMyTerminalBlock, bool> _isShieldUp;
        private Func<IMyTerminalBlock, string> _shieldStatus;
        private Func<IMyTerminalBlock, IMyEntity, bool, bool> _entityBypass;
        private Func<IMyCubeGrid, bool> _gridHasShield;
        private Func<IMyCubeGrid, bool> _gridShieldOnline;
        private Func<IMyEntity, bool> _protectedByShield;
        private Func<IMyEntity, IMyTerminalBlock> _getShieldBlock;
        private Func<IMyEntity, bool, IMyTerminalBlock> _matchEntToShieldFast;
        private Func<MyEntity, bool, MyTuple<IMyTerminalBlock, MyTuple<bool, bool, float, float, float, int>, MyTuple<MatrixD, MatrixD>>?> _matchEntToShieldFastExt;
        private Func<MyEntity, bool, MyTuple<IMyTerminalBlock, MyTuple<bool, bool, float, float, float, int>, MyTuple<MatrixD, MatrixD>, MyTuple<bool, bool, float, float>>?> _matchEntToShieldFastDetails;
        private Func<IMyTerminalBlock, bool> _isShieldBlock;
        private Func<Vector3D, IMyTerminalBlock> _getClosestShield;
        private Func<IMyTerminalBlock, Vector3D, double> _getDistanceToShield;
        private Func<IMyTerminalBlock, Vector3D, Vector3D?> _getClosestShieldPoint;
        private Func<MyEntity, MyTuple<bool, bool, float, float, float, int>> _getShieldInfo;
        private Func<MyEntity, MyTuple<bool, bool, float, float>> _getModulationInfo;
        private Func<IMyTerminalBlock, Vector3D, bool, MyTuple<bool, int, int, float, float>> _getFaceInfo;
        private Func<IMyTerminalBlock, Vector3D, bool, MyTuple<bool, int, int, float, float, float>> _getFaceInfoAndPenChance;
        private Func<IMySlimBlock, bool> _isBlockProtected;
        private Func<MyEntity, MyTuple<bool, Vector3I>> _getFacesFast;
        private Action<MyEntity, ICollection<MyTuple<long, float, uint>>> _getLastAttackers;
        private Func<IMyTerminalBlock, bool> _isFortified;

        private Action<long> _addAtacker;

        private const long Channel = 1365616918;

        public bool IsReady { get; private set; }
        public bool Compromised { get; private set; }
        private void HandleMessage(object o)
        {
            if (_apiInit) return;
            var dict = o as IReadOnlyDictionary<string, Delegate>;
            var message = o as string;

            if (message != null && message == "Compromised")
                Compromised = true;

            if (dict == null || dict is ImmutableDictionary<string, Delegate>)
                return;

            var builder = ImmutableDictionary.CreateBuilder<string, Delegate>();
            foreach (var pair in dict)
                builder.Add(pair.Key, pair.Value);

            try
            {
                ApiLoad(dict);
                IsReady = true;
            }
            catch (Exception ex)
            {
                // A Defense Shields version without one of these methods: not ready (callers check IsReady), and a later
                // answer may load it
                _apiInit = false;
                IsReady = false;
                VRage.Utils.MyLog.Default.WriteLineAndConsole("[ToolCore] Defense Shields API not loaded: " + ex.Message);
                return;
            }

            // Passed on for the other mods that use the API. The game runs their handlers inside this call, without a
            // catch: an error in one must not undo this mod's load
            try
            {
                MyAPIGateway.Utilities.SendModMessage(Channel, builder.ToImmutable());
            }
            catch (Exception ex)
            {
                VRage.Utils.MyLog.Default.WriteLineAndConsole("[ToolCore] another mod's Defense Shields API handler failed: " + ex.Message);
            }
        }

        private bool _isRegistered;

        public bool Load()
        {
            if (!_isRegistered)
            {
                _isRegistered = true;
                MyAPIGateway.Utilities.RegisterMessageHandler(Channel, HandleMessage);
            }
            if (!IsReady)
            {
                // Every mod's handler on the channel runs inside this call: one that throws must not stop the world's start
                try
                {
                    MyAPIGateway.Utilities.SendModMessage(Channel, "ApiEndpointRequest");
                }
                catch (Exception ex)
                {
                    VRage.Utils.MyLog.Default.WriteLineAndConsole("[ToolCore] Defense Shields API request failed: " + ex.Message);
                }
            }
            return IsReady;
        }

        public void Unload()
        {
            if (_isRegistered)
            {
                _isRegistered = false;
                MyAPIGateway.Utilities.UnregisterMessageHandler(Channel, HandleMessage);
            }
            IsReady = false;
        }

        /// <summary>
        /// One of the API's methods, or null when this Defense Shields has none by that name. Only the method ToolCore calls
        /// (MatchEntToShieldFast) is required, by name and type (a missing one is named in the error); the others are read with
        /// "as", so one it never calls, missing or of another type, does not switch the shield checks off.
        /// </summary>
        private static Delegate Get(IReadOnlyDictionary<string, Delegate> delegates, string name)
        {
            Delegate method;
            if (!delegates.TryGetValue(name, out method) && name == "MatchEntToShieldFast")
                throw new Exception("the API has no " + name);
            return method;
        }

        public void ApiLoad(IReadOnlyDictionary<string, Delegate> delegates)
        {
            _apiInit = true;
            _rayAttackShield = Get(delegates, "RayAttackShield") as Func<IMyTerminalBlock, RayD, long, float, bool, bool, Vector3D?>;
            _lineAttackShield = Get(delegates, "LineAttackShield") as Func<IMyTerminalBlock, LineD, long, float, bool, bool, Vector3D?>;
            _intersectEntToShieldFast = Get(delegates, "IntersectEntToShieldFast") as Func<List<MyEntity>, RayD, bool, bool, long, float, MyTuple<bool, float>>;
            _pointAttackShield = Get(delegates, "PointAttackShield") as Func<IMyTerminalBlock, Vector3D, long, float, bool, bool, bool, bool>;
            _pointAttackShieldExt = Get(delegates, "PointAttackShieldExt") as Func<IMyTerminalBlock, Vector3D, long, float, bool, bool, bool, float?>;
            _pointAttackShieldCon = Get(delegates, "PointAttackShieldCon") as Func<IMyTerminalBlock, Vector3D, long, float, float, bool, bool, bool, float?>;
            _pointAttackShieldHeat = Get(delegates, "PointAttackShieldHeat") as Func<IMyTerminalBlock, Vector3D, long, float, float, bool, bool, bool, float, float?>;
            _setShieldHeat = Get(delegates, "SetShieldHeat") as Action<IMyTerminalBlock, int>;
            _overLoad = Get(delegates, "OverLoadShield") as Action<IMyTerminalBlock>;
            _setCharge = Get(delegates, "SetCharge") as Action<IMyTerminalBlock, float>;
            _rayIntersectShield = Get(delegates, "RayIntersectShield") as Func<IMyTerminalBlock, RayD, Vector3D?>;
            _lineIntersectShield = Get(delegates, "LineIntersectShield") as Func<IMyTerminalBlock, LineD, Vector3D?>;
            _pointInShield = Get(delegates, "PointInShield") as Func<IMyTerminalBlock, Vector3D, bool>;
            _getShieldPercent = Get(delegates, "GetShieldPercent") as Func<IMyTerminalBlock, float>;
            _getShieldHeat = Get(delegates, "GetShieldHeat") as Func<IMyTerminalBlock, int>;
            _getChargeRate = Get(delegates, "GetChargeRate") as Func<IMyTerminalBlock, float>;
            _hpToChargeRatio = Get(delegates, "HpToChargeRatio") as Func<IMyTerminalBlock, int>;
            _getMaxCharge = Get(delegates, "GetMaxCharge") as Func<IMyTerminalBlock, float>;
            _getCharge = Get(delegates, "GetCharge") as Func<IMyTerminalBlock, float>;
            _getPowerUsed = Get(delegates, "GetPowerUsed") as Func<IMyTerminalBlock, float>;
            _getPowerCap = Get(delegates, "GetPowerCap") as Func<IMyTerminalBlock, float>;
            _getMaxHpCap = Get(delegates, "GetMaxHpCap") as Func<IMyTerminalBlock, float>;
            _isShieldUp = Get(delegates, "IsShieldUp") as Func<IMyTerminalBlock, bool>;
            _shieldStatus = Get(delegates, "ShieldStatus") as Func<IMyTerminalBlock, string>;
            _entityBypass = Get(delegates, "EntityBypass") as Func<IMyTerminalBlock, IMyEntity, bool, bool>;
            _gridHasShield = Get(delegates, "GridHasShield") as Func<IMyCubeGrid, bool>;
            _gridShieldOnline = Get(delegates, "GridShieldOnline") as Func<IMyCubeGrid, bool>;
            _protectedByShield = Get(delegates, "ProtectedByShield") as Func<IMyEntity, bool>;
            _getShieldBlock = Get(delegates, "GetShieldBlock") as Func<IMyEntity, IMyTerminalBlock>;
            _matchEntToShieldFast = (Func<IMyEntity, bool, IMyTerminalBlock>)Get(delegates, "MatchEntToShieldFast");
            _matchEntToShieldFastExt = Get(delegates, "MatchEntToShieldFastExt") as Func<MyEntity, bool, MyTuple<IMyTerminalBlock, MyTuple<bool, bool, float, float, float, int>, MyTuple<MatrixD, MatrixD>>?>;
            _matchEntToShieldFastDetails = Get(delegates, "MatchEntToShieldFastDetails") as Func<MyEntity, bool, MyTuple<IMyTerminalBlock, MyTuple<bool, bool, float, float, float, int>, MyTuple<MatrixD, MatrixD>, MyTuple<bool, bool, float, float>>?>;
            _isShieldBlock = Get(delegates, "IsShieldBlock") as Func<IMyTerminalBlock, bool>;
            _getClosestShield = Get(delegates, "GetClosestShield") as Func<Vector3D, IMyTerminalBlock>;
            _getDistanceToShield = Get(delegates, "GetDistanceToShield") as Func<IMyTerminalBlock, Vector3D, double>;
            _getClosestShieldPoint = Get(delegates, "GetClosestShieldPoint") as Func<IMyTerminalBlock, Vector3D, Vector3D?>;
            _getShieldInfo = Get(delegates, "GetShieldInfo") as Func<MyEntity, MyTuple<bool, bool, float, float, float, int>>;
            _getModulationInfo = Get(delegates, "GetModulationInfo") as Func<MyEntity, MyTuple<bool, bool, float, float>>;
            _getFaceInfo = Get(delegates, "GetFaceInfo") as Func<IMyTerminalBlock, Vector3D, bool, MyTuple<bool, int, int, float, float>>;
            _getFaceInfoAndPenChance = Get(delegates, "GetFaceInfoAndPenChance") as Func<IMyTerminalBlock, Vector3D, bool, MyTuple<bool, int, int, float, float,float>>;
            _addAtacker = Get(delegates, "AddAttacker") as Action<long>;
            _isBlockProtected = Get(delegates, "IsBlockProtected") as Func<IMySlimBlock, bool>;
            _getFacesFast = Get(delegates, "GetFacesFast") as Func<MyEntity, MyTuple<bool, Vector3I>>;
            _getLastAttackers = Get(delegates, "GetLastAttackers") as Action<MyEntity, ICollection<MyTuple<long, float, uint>>>;
            _isFortified = Get(delegates, "IsFortified") as Func<IMyTerminalBlock, bool>;

        }

        public Vector3D? RayAttackShield(IMyTerminalBlock block, RayD ray, long attackerId, float damage, bool energy, bool drawParticle) =>
            _rayAttackShield?.Invoke(block, ray, attackerId, damage, energy, drawParticle) ?? null;
        public Vector3D? LineAttackShield(IMyTerminalBlock block, LineD line, long attackerId, float damage, bool energy, bool drawParticle) =>
            _lineAttackShield?.Invoke(block, line, attackerId, damage, energy, drawParticle) ?? null;
        public MyTuple<bool, float> IntersectEntToShieldFast(List<MyEntity> entities, RayD ray, bool onlyIfOnline, bool enemyOnly, long requesterId, float maxRange) =>
            _intersectEntToShieldFast?.Invoke(entities, ray, onlyIfOnline, enemyOnly, requesterId, maxRange) ?? new MyTuple<bool, float>(false, float.MaxValue);
        public bool PointAttackShield(IMyTerminalBlock block, Vector3D pos, long attackerId, float damage, bool energy, bool drawParticle, bool posMustBeInside = false) =>
            _pointAttackShield?.Invoke(block, pos, attackerId, damage, energy, drawParticle, posMustBeInside) ?? false;
        public float? PointAttackShieldExt(IMyTerminalBlock block, Vector3D pos, long attackerId, float damage, bool energy, bool drawParticle, bool posMustBeInside = false) =>
            _pointAttackShieldExt?.Invoke(block, pos, attackerId, damage, energy, drawParticle, posMustBeInside) ?? null;
        public float? PointAttackShieldCon(IMyTerminalBlock block, Vector3D pos, long attackerId, float damage, float optionalDamage, bool energy, bool drawParticle, bool posMustBeInside = false) =>
            _pointAttackShieldCon?.Invoke(block, pos, attackerId, damage, optionalDamage, energy, drawParticle, posMustBeInside) ?? null;
        public float? PointAttackShieldHeat(IMyTerminalBlock block, Vector3D pos, long attackerId, float damage, float optionalDamage, bool energy, bool drawParticle, bool posMustBeInside = false, float heatScaler = 1) =>
            _pointAttackShieldHeat?.Invoke(block, pos, attackerId, damage, optionalDamage, energy, drawParticle, posMustBeInside, heatScaler) ?? null;
        public void SetShieldHeat(IMyTerminalBlock block, int value) => _setShieldHeat?.Invoke(block, value);
        public void OverLoadShield(IMyTerminalBlock block) => _overLoad?.Invoke(block);
        public void SetCharge(IMyTerminalBlock block, float value) => _setCharge.Invoke(block, value);
        public Vector3D? RayIntersectShield(IMyTerminalBlock block, RayD ray) => _rayIntersectShield?.Invoke(block, ray) ?? null;
        public Vector3D? LineIntersectShield(IMyTerminalBlock block, LineD line) => _lineIntersectShield?.Invoke(block, line) ?? null;
        public bool PointInShield(IMyTerminalBlock block, Vector3D pos) => _pointInShield?.Invoke(block, pos) ?? false;
        public float GetShieldPercent(IMyTerminalBlock block) => _getShieldPercent?.Invoke(block) ?? -1;
        public int GetShieldHeat(IMyTerminalBlock block) => _getShieldHeat?.Invoke(block) ?? -1;
        public float GetChargeRate(IMyTerminalBlock block) => _getChargeRate?.Invoke(block) ?? -1;
        public float HpToChargeRatio(IMyTerminalBlock block) => _hpToChargeRatio?.Invoke(block) ?? -1;
        public float GetMaxCharge(IMyTerminalBlock block) => _getMaxCharge?.Invoke(block) ?? -1;
        public float GetCharge(IMyTerminalBlock block) => _getCharge?.Invoke(block) ?? -1;
        public float GetPowerUsed(IMyTerminalBlock block) => _getPowerUsed?.Invoke(block) ?? -1;
        public float GetPowerCap(IMyTerminalBlock block) => _getPowerCap?.Invoke(block) ?? -1;
        public float GetMaxHpCap(IMyTerminalBlock block) => _getMaxHpCap?.Invoke(block) ?? -1;
        public bool IsShieldUp(IMyTerminalBlock block) => _isShieldUp?.Invoke(block) ?? false;
        public string ShieldStatus(IMyTerminalBlock block) => _shieldStatus?.Invoke(block) ?? string.Empty;
        public bool EntityBypass(IMyTerminalBlock block, IMyEntity entity, bool remove = false) => _entityBypass?.Invoke(block, entity, remove) ?? false;
        public bool GridHasShield(IMyCubeGrid grid) => _gridHasShield?.Invoke(grid) ?? false;
        public bool GridShieldOnline(IMyCubeGrid grid) => _gridShieldOnline?.Invoke(grid) ?? false;
        public bool ProtectedByShield(IMyEntity entity) => _protectedByShield?.Invoke(entity) ?? false;
        public IMyTerminalBlock GetShieldBlock(IMyEntity entity) => _getShieldBlock?.Invoke(entity) ?? null;
        public IMyTerminalBlock MatchEntToShieldFast(IMyEntity entity, bool onlyIfOnline) => _matchEntToShieldFast?.Invoke(entity, onlyIfOnline) ?? null;
        public MyTuple<IMyTerminalBlock, MyTuple<bool, bool, float, float, float, int>, MyTuple<MatrixD, MatrixD>>? MatchEntToShieldFastExt(MyEntity entity, bool onlyIfOnline) => _matchEntToShieldFastExt?.Invoke(entity, onlyIfOnline) ?? null;
        public MyTuple<IMyTerminalBlock, MyTuple<bool, bool, float, float, float, int>, MyTuple<MatrixD, MatrixD>, MyTuple<bool, bool, float, float>>? MatchEntToShieldFastDetails(MyEntity entity, bool onlyIfOnline) => _matchEntToShieldFastDetails?.Invoke(entity, onlyIfOnline) ?? null;
        public bool IsShieldBlock(IMyTerminalBlock block) => _isShieldBlock?.Invoke(block) ?? false;
        public IMyTerminalBlock GetClosestShield(Vector3D pos) => _getClosestShield?.Invoke(pos) ?? null;
        public double GetDistanceToShield(IMyTerminalBlock block, Vector3D pos) => _getDistanceToShield?.Invoke(block, pos) ?? -1;
        public Vector3D? GetClosestShieldPoint(IMyTerminalBlock block, Vector3D pos) => _getClosestShieldPoint?.Invoke(block, pos) ?? null;
        public MyTuple<bool, bool, float, float, float, int> GetShieldInfo(MyEntity entity) => _getShieldInfo?.Invoke(entity) ?? new MyTuple<bool, bool, float, float, float, int>();
        public MyTuple<bool, bool, float, float> GetModulationInfo(MyEntity entity) => _getModulationInfo?.Invoke(entity) ?? new MyTuple<bool, bool, float, float>();
        public MyTuple<bool, int, int, float, float> GetFaceInfo(IMyTerminalBlock block, Vector3D pos, bool posMustBeInside = false) => _getFaceInfo?.Invoke(block, pos, posMustBeInside) ?? new MyTuple<bool, int, int, float, float>();
        public MyTuple<bool, int, int, float, float, float> TAPI_GetFaceInfoAndPenChance(IMyTerminalBlock block, Vector3D pos, bool posMustBeInside = false) => _getFaceInfoAndPenChance?.Invoke(block, pos, posMustBeInside) ?? new MyTuple<bool, int, int, float, float, float>();
        public void AddAttacker(long attacker) => _addAtacker?.Invoke(attacker);
        public bool IsBlockProtected(IMySlimBlock block) => _isBlockProtected?.Invoke(block) ?? false;
        public MyTuple<bool, Vector3I> GetFacesFast(MyEntity entity) => _getFacesFast?.Invoke(entity) ?? new MyTuple<bool, Vector3I>();
        public void GetLastAttackers(MyEntity entity, ICollection<MyTuple<long, float, uint>> collection) => _getLastAttackers?.Invoke(entity, collection);
        public bool IsFortified(IMyTerminalBlock block) => _isFortified?.Invoke(block) ?? false;
    }
}
