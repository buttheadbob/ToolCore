using Sandbox.Game.Entities;
using System;
using System.Collections.Generic;
using ToolCore.Definitions.Serialised;
using ToolCore.Session;
using ToolCore.Utils;
using VRage;
using VRage.Game;
using VRage.Utils;
using VRageMath;
using static ToolCore.Comp.ToolComp;

namespace ToolCore.Definitions
{
    /// <summary>
    /// Stored values from cubeblock definitions plus precalculated constants
    /// </summary>
    internal class ToolDefinition
    {
        internal readonly ToolType ToolType;
        internal readonly EffectShape EffectShape;
        internal readonly Trigger EventFlags;
        internal readonly WorkOrder Pattern;
        internal Location Location;
        internal readonly string EmitterName;
        internal readonly int Rate;
        internal readonly int UpdateInterval;
        /// <summary>20 minutes: the tick scheduler keeps one slot per tick of an interval.</summary>
        internal const int MaxUpdateInterval = 72000;
        internal readonly float ActivePower;
        internal readonly float IdlePower;
        internal readonly float NonFriendlyMult;
        internal readonly float NPCMult;
        internal readonly bool DamageCharacters;
        internal readonly bool PickUpFloatings;
        internal readonly bool AffectOwnGrid;
        internal readonly bool CacheBlocks;
        internal readonly bool Debug;
        internal readonly bool IsTurret;
        internal readonly bool GrindToWaste;
        internal readonly bool? ShowTargetControls;

        /// <summary>
        /// True when an effect uses the hit point or hit material (RayHit events, Hit locations, material lookups).
        /// </summary>
        internal readonly bool EffectsNeedHit;

        internal readonly TurretDefinition Turret;

        internal Vector3D Offset = Vector3D.Zero;
        internal BoundingSphereD EffectSphere;
        internal BoundingBox EffectBox;

        internal bool HasMaterialModifiers;

        /// <summary>
        /// Material modifiers indexed by voxel material index, so drill jobs need no dictionary lookups.
        /// </summary>
        // Replaced whole (never changed in place) when the settings are loaded again, as drill jobs may be reading them
        internal float[] MaterialSpeed = MakeTable(1f);
        internal float[] MaterialHarvest = MakeTable(1f);

        internal readonly List<ToolMode> ToolModes = new List<ToolMode>();
        internal readonly List<ToolAction> ToolActions = new List<ToolAction>();
        internal readonly Dictionary<ToolAction, ActionDefinition> ActionMap = new Dictionary<ToolAction, ActionDefinition>();

        internal readonly List<Trigger> Triggers = new List<Trigger>();
        internal readonly Dictionary<Trigger, MyTuple<List<AnimationDef>, List<ParticleEffectDef>, List<BeamDef>, SoundDef>> EventEffectDefs = new Dictionary<Trigger, MyTuple<List<AnimationDef>, List<ParticleEffectDef>, List<BeamDef>, SoundDef>>();
        internal readonly Dictionary<MyVoxelMaterialDefinition, MaterialModifierDefinition> MaterialModifiers = new Dictionary<MyVoxelMaterialDefinition, MaterialModifierDefinition>();

        private MaterialModifiers[] _tempModifiers;

        internal class TurretDefinition
        {
            internal readonly double TargetRadiusSqr;
            internal readonly float AimingToleranceSqr;

            internal BoundingSphereD TargetSphere;
            internal readonly List<TurretPartDef> Subparts = new List<TurretPartDef>();

            internal TurretDefinition(TurretValues values)
            {
                TargetRadiusSqr = (double)values.TargetRadius * values.TargetRadius; // as an int it overflows from 46341 m
                TargetSphere = new BoundingSphereD(Vector3D.Zero, values.TargetRadius);

                var aimingTolerance = MathHelper.ToRadians(values.AimingTolerance);
                AimingToleranceSqr = aimingTolerance * aimingTolerance;

                for (int i = 0; i < values.Subparts.Length; i++)
                {
                    var partValues = values.Subparts[i];
                    if (string.IsNullOrEmpty(partValues?.Name))
                        continue;

                    var part = new TurretPartDef(partValues);
                    Subparts.Add(part);
                }
            }

            internal class TurretPartDef
            {
                internal readonly string Name;
                internal readonly Direction RotationAxis;
                internal readonly float RotationSpeed;
                internal readonly float MinRotation;
                internal readonly float MaxRotation;
                internal readonly bool RotationCapped;
                internal readonly float Home;

                internal TurretPartDef(SubpartValues values)
                {
                    Name = values.Name;
                    RotationAxis = values.RotationAxis;
                    // Limits given the wrong way round (Min above Max) are taken as the range between them
                    var min = Math.Min(values.MinRotation, values.MaxRotation);
                    var max = Math.Max(values.MinRotation, values.MaxRotation);
                    var range = max - min;
                    // A range of 360 or more turns freely (aims come in +/-180); none at all is no limit either
                    RotationCapped = range > 0 && range < 360;
                    MinRotation = MathHelper.ToRadians(min);
                    MaxRotation = MathHelper.ToRadians(max);
                    RotationSpeed = MathHelper.ToRadians(Math.Abs(values.RotationSpeed) / 60); // a speed, whatever its sign
                    // Where the part rests without a target: straight ahead, or the nearest limit when straight ahead is outside them
                    Home = RotationCapped ? MathHelper.Clamp(0f, MinRotation, MaxRotation) : 0f;
                }
            }
        }

        internal class MaterialModifierDefinition
        {
            internal float Speed = 1f;
            internal float HarvestRatio = 1f;

            public MaterialModifierDefinition()
            {
                    
            }

            public MaterialModifierDefinition(MaterialModifiers modifiers)
            {
                Speed = modifiers.SpeedRatio;
                HarvestRatio = modifiers.HarvestRatio;
            }
        }

        internal class ActionDefinition
        {
            internal float Speed;
            internal float HarvestRatio;
            internal bool DestroyVoxels;

            internal Vector3 HalfExtent;
            internal float Radius;
            internal float Length;
            internal float BoundingRadius;

            public ActionDefinition(ActionValues values, float speed, float harvestRatio, bool destroyVoxels, Vector3 half, float radius, float length, float bRadius, EffectShape shape)
            {
                Speed = speed * values.SpeedRatio;
                HarvestRatio = harvestRatio * values.HarvestRatio;
                DestroyVoxels = destroyVoxels;
                HalfExtent = half * values.SizeRatio;
                Radius = radius * values.SizeRatio;
                Length = length;
                BoundingRadius = bRadius;

                if (shape != EffectShape.Line && shape != EffectShape.Ray)
                {
                    Length *= values.SizeRatio;
                    BoundingRadius *= values.SizeRatio;
                }
            }

            public ActionDefinition(float speed, float harvestRatio, bool destroyVoxels, Vector3 half, float radius, float length, float bRadius)
            {
                Speed = speed;
                HarvestRatio = harvestRatio;
                DestroyVoxels = destroyVoxels;
                HalfExtent = half;
                Radius = radius;
                Length = length;
                BoundingRadius = bRadius;
            }
        }

        internal class AnimationDef
        {
            internal readonly string Subpart;
            internal readonly AnimationType Type;
            internal readonly Vector3 Direction;
            internal readonly float Speed;
            internal readonly int Duration;
            internal readonly int WindupTime;
            internal readonly Matrix Transform;
            internal readonly bool IsContinuous;
            internal readonly bool HasWindup;
            internal readonly float WindupFraction;

            internal AnimationDef(Animation animation)
            {
                Subpart = animation.Subpart;
                Type = animation.Type;
                // A zero direction would normalise to NaN: such an animation does not move
                Direction = ((Vector3)animation.Direction).LengthSquared() > 1e-8f ? Vector3.Normalize(animation.Direction) : Vector3.Zero;
                Speed = animation.Speed;
                Duration = animation.Duration;
                WindupTime = animation.WindupTime;
                IsContinuous = Duration <= 0;
                HasWindup = WindupTime > 0;

                var speedTicks = Speed / 60f;
                switch (Type)
                {
                    case AnimationType.Rotate:
                        var radsPerTick = MathHelper.ToRadians(speedTicks);
                        Transform = Direction == Vector3.Zero ? Matrix.Identity : Matrix.CreateFromAxisAngle(Direction, radsPerTick);
                        if (HasWindup) WindupFraction = radsPerTick / WindupTime;
                        break;
                    case AnimationType.Linear:
                        Transform = Matrix.CreateTranslation(Direction * speedTicks);
                        if (HasWindup) WindupFraction = speedTicks / WindupTime;
                        break;
                    default:
                        Transform = Matrix.Zero;
                        if (HasWindup) WindupFraction = 1f / WindupTime;
                        break;

                }
            }
        }

        internal class ParticleEffectDef
        {
            internal readonly string Name;
            internal readonly Location Location;
            internal readonly string Dummy;
            internal readonly Vector3 Offset;
            internal readonly bool Lookup;

            internal readonly Dictionary<MyStringHash, string> ParticleMap;

            public ParticleEffectDef(ParticleEffect particleEffect, ToolSession session)
            {
                Name = particleEffect.Name;
                Location = particleEffect.Location;
                Dummy = particleEffect.Dummy;
                Offset = particleEffect.Offset;

                if (Name == null || !Name.StartsWith("MaterialProperties/"))
                    return;

                Name = Name.Substring(19);

                Lookup = session.ParticleMap.TryGetValue(Name, out ParticleMap);
                if (!Lookup) session.Logs.WriteLine("No particle effect map found for material " + Name);
            }
        }

        internal class BeamDef
        {
            internal readonly string Start;
            internal readonly string End;
            internal readonly Location EndLocation;
            internal readonly MyStringId Material;
            internal readonly float Width;
            internal readonly Vector4 Color;
            internal readonly float Length;

            internal BeamDef(Beam beam, float maxLength)
            {
                Start = beam.Start;
                End = beam.End;
                EndLocation = beam.EndLocation;
                Material = MyStringId.GetOrCompute(beam.Material);
                Width = beam.Width;
                Color = beam.Color;
                Length = beam.Length > 0f ? beam.Length : maxLength;
            }
        }

        internal class SoundDef
        {
            internal readonly MySoundPair SoundPair;
            internal readonly string Name;
            internal readonly bool Lookup;

            internal readonly Dictionary<MyStringHash, MySoundPair> SoundMap;

            public SoundDef(Sound sound, ToolSession session)
            {
                Name = sound.Name;

                if (!Name.StartsWith("MaterialProperties/"))
                {
                    SoundPair = new MySoundPair(Name, false);
                    return;
                }

                Name = Name.Substring(19);

                Lookup = session.SoundMap.TryGetValue(Name, out SoundMap);
                if (!Lookup) session.Logs.WriteLine("No sound map found for material " + Name);
            }
        }

        /// <summary>The block or item the definition is for, for log lines</summary>
        private readonly string _name;

        public ToolDefinition(ToolValues values, ToolSession session, string name = null)
        {
            _name = name;
            ToolType = values.Type > 0 ? values.Type : values.ToolType;

            // Set before any early return: tools divide by it
            UpdateInterval = Math.Max(1, Math.Min(MaxUpdateInterval, values.UpdateInterval));

            ToolType.GetModes(ToolModes);
            if (ToolModes.Count == 0)
            {
                session.Logs.WriteLine($"Tool definition has no valid tool modes!");
                return;
            }

            EffectShape = values.EffectShape;
            Pattern = values.WorkOrder;
            Location = values.WorkOrigin;
            Offset = (Vector3)values.Offset;
            EmitterName = values.Emitter;
            Rate = values.WorkRate > 0 ? values.WorkRate : int.MaxValue;
            ActivePower = values.ActivePower;
            IdlePower = values.IdlePower;
            DamageCharacters = values.DamageCharacters;
            PickUpFloatings = values.PickUpFloatings;
            CacheBlocks = values.CacheBlocks;
            AffectOwnGrid = values.AffectOwnGrid;
            Debug = !session.IsDedicated && values.Debug;
            ShowTargetControls = values.ShowTargetControls;
            NonFriendlyMult = values.NonFriendlyMult;
            GrindToWaste = values.GrindToWaste;
            NPCMult = values.NPCMult;

            DefineParameters(values, session);
            IsTurret = DefineTurret(values.Turret, session, out Turret);
            _tempModifiers = values.MaterialSpecificModifiers;

            EventFlags = DefineEvents(values.Events, session, values.Length, out EffectsNeedHit);

        }

        private bool DefineTurret(TurretValues values, ToolSession session, out TurretDefinition def)
        {
            def = null;
            if (values?.Subparts == null || values.Subparts.Length == 0)
                return false;

            for (int i = 0; i < values.Subparts.Length; i++)
            {
                var part = values.Subparts[i];
                if (part != null && part.MinRotation > part.MaxRotation)
                    session.Logs.WriteLine($"{_name ?? "Tool"}: turret subpart {part.Name}: MinRotation {part.MinRotation} is above MaxRotation {part.MaxRotation}; the range between them ({part.MaxRotation} to {part.MinRotation}) is used");
            }
            def = new TurretDefinition(values);
            if (def.Subparts.Count == 0)
            {
                def = null; // no named subparts: the turret could not move
                session.Logs.WriteLine($"{_name ?? "Tool"}: turret definition has no named subparts: the tool is not a turret");
                return false;
            }
            return true;
        }

        private void DefineParameters(ToolValues values, ToolSession session)
        {
            var speed = values.Speed;
            var hRatio = values.HarvestRatio;
            var destroyVoxels = values.DestroyVoxels;

            var halfExtent = (Vector3)values.HalfExtent;
            var radius = values.Radius;
            var length = values.Length;
            var boundingRadius = 0f;

            switch (EffectShape)
            {
                case EffectShape.Sphere:
                    // (A table of cells by distance was built here for every sphere tool and never read: removed.)
                    EffectSphere = new BoundingSphereD(Vector3D.Zero, radius);
                    boundingRadius = radius;
                    length = Location == Location.Hit ? length : radius;
                    break;
                case EffectShape.Cylinder:
                    halfExtent = new Vector3(radius, radius, length * 0.5f);
                    EffectBox = new BoundingBox(-halfExtent, halfExtent);
                    EffectSphere = new BoundingSphereD(Vector3D.Zero, halfExtent.Length());
                    // The cylinder runs from the work origin forwards: its far rim is this far from the origin
                    boundingRadius = (float)Math.Sqrt(length * length + radius * radius);
                    break;
                case EffectShape.Cuboid:
                    EffectBox = new BoundingBox(-halfExtent, halfExtent);
                    var halfExtentLength = (float)halfExtent.Length();
                    EffectSphere = new BoundingSphereD(Vector3D.Zero, halfExtentLength);
                    boundingRadius = halfExtentLength;
                    // (Length defaults to 1 when a definition leaves it out, so a cuboid cannot tell it was set: the half-diagonal.
                    // A Hit cuboid's ray runs its Length when that is longer: it works only where the ray hits)
                    // (at least the half-diagonal, so a Hit cuboid with no Length set reaches as far as before)
                    length = Location == Location.Hit ? Math.Max(length, halfExtentLength) : halfExtentLength;
                    break;
                case EffectShape.Line:
                    boundingRadius = length * 0.5f; //mm
                    //SegmentLength = radius > 0 ? length * 0.5f / radius : length;
                    halfExtent = new Vector3(radius, radius, radius);
                    break;
                case EffectShape.Ray:
                    break;
            }

            if (values.Actions == null || values.Actions.Length == 0)
            {
                ActionMap.Add(ToolAction.Primary, new ActionDefinition(speed, hRatio, destroyVoxels, halfExtent, radius, length, boundingRadius));
                ToolActions.Add(ToolAction.Primary);
                return;
            }

            foreach (var action in values.Actions)
            {
                if (action == null)
                    continue;

                if (ActionMap.ContainsKey((ToolAction)action.Type))
                {
                    session.Logs.WriteLine($"{_name ?? "Tool"}: the definition has two actions of type {action.Type}: the second is ignored");
                    continue;
                }

                var actionValues = new ActionDefinition(action, speed, hRatio, destroyVoxels, halfExtent, radius, length, boundingRadius, EffectShape);
                ActionMap.Add((ToolAction)action.Type, actionValues);
                ToolActions.Add((ToolAction)action.Type);
            }

            if (ActionMap.Count == 0)
            {
                ActionMap.Add(ToolAction.Primary, new ActionDefinition(speed, hRatio, destroyVoxels, halfExtent, radius, length, boundingRadius));
                ToolActions.Add(ToolAction.Primary);
            }
        }

        private static float[] MakeTable(float value)
        {
            var table = new float[256];
            for (int i = 0; i < table.Length; i++)
                table[i] = value;
            return table;
        }

        internal void DefineMaterialModifiers(ToolSession session)
        {
            MaterialModifiers.Clear();

            var modifiers = _tempModifiers;
            if (modifiers == null || modifiers.Length == 0)
            {
                HasMaterialModifiers = false;
                MaterialSpeed = MakeTable(1f);
                MaterialHarvest = MakeTable(1f);
                return;
            }

            var categories = new Dictionary<string, MaterialModifierDefinition>();
            var subtypes = new Dictionary<string, MaterialModifierDefinition>();
            foreach (var modifier in modifiers)
            {
                if (modifier == null)
                    continue; // an empty <Material> entry
                if (!string.IsNullOrEmpty(modifier.Subtype))
                {
                    subtypes[modifier.Subtype] = new MaterialModifierDefinition(modifier);
                }

                if (!string.IsNullOrEmpty(modifier.Category))
                {
                    categories[modifier.Category] = new MaterialModifierDefinition(modifier);
                }
            }

            foreach (var matList in session.MaterialCategoryMap)
            {
                MaterialModifierDefinition mods;
                if (!categories.TryGetValue(matList.Key, out mods))
                    mods = new MaterialModifierDefinition();

                foreach (var mat in matList.Value)
                {
                    MaterialModifierDefinition subtypeMods;
                    // A modifier for the exact subtype wins over its category
                    if (subtypes.TryGetValue(mat.Id.SubtypeName, out subtypeMods))
                    {
                        MaterialModifiers[mat] = subtypeMods;
                        continue;
                    }

                    if (!MaterialModifiers.ContainsKey(mat))
                        MaterialModifiers[mat] = mods;
                }
            }

            // A modifier for an exact subtype also applies to a material that is in no category
            if (subtypes.Count > 0)
            {
                foreach (var mat in Sandbox.Definitions.MyDefinitionManager.Static.GetVoxelMaterialDefinitions())
                {
                    MaterialModifierDefinition subtypeMods;
                    if (mat != null && !MaterialModifiers.ContainsKey(mat) && subtypes.TryGetValue(mat.Id.SubtypeName, out subtypeMods))
                        MaterialModifiers[mat] = subtypeMods;
                }
            }

            var speed = MakeTable(1f);
            var harvest = MakeTable(1f);
            foreach (var pair in MaterialModifiers)
            {
                var index = pair.Key.Index;
                speed[index] = pair.Value.Speed > 0 ? pair.Value.Speed : 1f;
                harvest[index] = pair.Value.HarvestRatio;
            }

            MaterialSpeed = speed;
            MaterialHarvest = harvest;
            HasMaterialModifiers = true;
        }

        private Trigger DefineEvents(Event[] events, ToolSession session, float maxLength, out bool needsHit)
        {
            needsHit = false;
            if (events == null || events.Length == 0)
                return Trigger.None;

            Trigger flags = 0;
            foreach (var eventDef in events)
            {
                var hasAnimations = eventDef.Animations != null && eventDef.Animations.Length > 0;
                var hasParticleEffects = eventDef.ParticleEffects != null && eventDef.ParticleEffects.Length > 0;
                var hasBeams = eventDef.Beams != null && eventDef.Beams.Length > 0;
                var hasSound = !string.IsNullOrEmpty(eventDef.Sound?.Name);
                if (!hasAnimations && !hasParticleEffects && !hasBeams && !hasSound)
                    continue;

                var animationDefs = new List<AnimationDef>();
                if (hasAnimations)
                {
                    foreach (var animation in eventDef.Animations)
                    {
                        animationDefs.Add(new AnimationDef(animation));
                    }
                }

                var particleEffectDefs = new List<ParticleEffectDef>();
                if (hasParticleEffects)
                {
                    foreach (var particleEffect in eventDef.ParticleEffects)
                    {
                        particleEffectDefs.Add(new ParticleEffectDef(particleEffect, session));
                    }
                }

                var beamDefs = new List<BeamDef>();
                if (hasBeams)
                {
                    foreach (var beam in eventDef.Beams)
                    {
                        beamDefs.Add(new BeamDef(beam, maxLength));
                    }
                }

                SoundDef soundDef = null;
                if (hasSound)
                    soundDef = new SoundDef(eventDef.Sound, session);

                var value = new MyTuple<List<AnimationDef>, List<ParticleEffectDef>, List<BeamDef>, SoundDef>(animationDefs, particleEffectDefs, beamDefs, soundDef);
                if (EventEffectDefs.ContainsKey(eventDef.Trigger))
                    session.Logs.WriteLine($"Two events for {eventDef.Trigger} in the tool definition of {_name ?? "a block or item"}: the later one is used");
                EventEffectDefs[eventDef.Trigger] = value;

                if (!Triggers.Contains(eventDef.Trigger))
                    Triggers.Add(eventDef.Trigger);

                flags |= eventDef.Trigger;
            }

            // Hit information is needed for the events that stay (a later event for the same trigger replaced an earlier one)
            foreach (var pair in EventEffectDefs)
            {
                var value = pair.Value;
                needsHit |= (pair.Key & Trigger.RayHit) > 0 || value.Item4 != null && value.Item4.Lookup;
                foreach (var particleDef in value.Item2)
                    needsHit |= particleDef.Location == Location.Hit || particleDef.Lookup;
                foreach (var beamDef in value.Item3)
                    needsHit |= beamDef.EndLocation == Location.Hit;
            }

            return flags;
        }

    }
}
