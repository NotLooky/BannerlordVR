using System;
using System.Collections.Generic;
using System.Globalization;
using TaleWorlds.Core;
using TaleWorlds.Engine;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;
using TaleWorlds.MountAndBlade.View;

namespace BannerlordVR.VR
{
    /// <summary>
    /// The blade as geometry: measured once per weapon, read every frame as a
    /// world-space segment from grip to tip.
    ///
    /// WHY GEOMETRY AND NOT A CONFIG NUMBER
    ///
    /// Reach lives in the mesh, not in the item data. WeaponLength is what the
    /// game uses for reach on ITS animation, and the number the item XML carries
    /// is not the same thing as where the tip is once the weapon is aligned in
    /// the hand (TEST 231's poses rotate and offset every weapon by hand). The
    /// honest answer is measured from the thing being drawn: the metameshes
    /// copied onto our own weapon entity, each mesh's bounding box through its
    /// metamesh's frame, unioned into one AABB in the entity's space.
    ///
    ///     longest axis  = the blade, grip end to tip
    ///     next axis     = how wide the blade is, for the ray thickness
    ///     grip end      = whichever end sits nearer the entity origin, which is
    ///                     the item bone - the palm - by construction
    ///
    /// Measured ONCE per weapon and cached; its frame is composed per tick. The
    /// cache is keyed by the item and by a stamp VrSkinnedWeapon bumps when it
    /// attaches or a pose is edited, so the live tuner cannot leave a stale
    /// segment behind. A model that measures oddly is what the blade_class_*
    /// overrides are for.
    ///
    /// THE FALLBACK IS THE ENGINE'S OWN ENTITY - see VrSkinnedWeapon for why the
    /// two paths exist. With weapon_skinned on (the tested configuration) the
    /// measured meshes are ours; with it off the same measurement runs against
    /// the engine's slot entity, whose frame the engine re-derives from the bone
    /// every tick.
    /// </summary>
    public static class VrBlade
    {
        /// <summary>A blade in world space. Grip and Tip are in the weapon
        /// entity's frame; the world points are the composition with World.</summary>
        public struct Segment
        {
            public bool Valid;
            public MatrixFrame World;
            public Vec3 Grip;
            public Vec3 Tip;
            public float Radius;

            /// <summary>TEST 311: an enemy blade from the item's attach frame,
            /// because its class has no fit yet.</summary>
            public bool FromFrame;

            public Vec3 GripWorld => World.TransformToParent(Grip);
            public Vec3 TipWorld => World.TransformToParent(Tip);

            public Vec3 AxisWorld
            {
                get
                {
                    Vec3 axis = TipWorld - GripWorld;
                    return axis.NormalizedCopy();
                }
            }

            public float Length => (Tip - Grip).Length;

            /// <summary>TEST 853: the guard, pommel and other pieces (entity space).</summary>
            public Piece[] Pieces;

            /// <summary>TEST 912: the whole weapon fitted to its own vertices - rows
            /// across the blade's real width, ending at its real tip (entity space).
            /// Empty when it could not be measured.</summary>
            public Piece[] Body;
        }

        /// <summary>A shield as one sphere: the centre of its plate and the
        /// radius that stands for the face (TEST 241). Measured from the same
        /// AABB the blade is; the shape is cached by item id because it cannot
        /// change, and only the frame is re-read per tick.</summary>
        public struct Shield
        {
            public bool Valid;
            public MatrixFrame World;
            public Vec3 Centre;
            public float Radius;

            public Vec3 CentreWorld => World.TransformToParent(Centre);
        }

        /// <summary>
        /// TEST 315: an enemy shield as the plate it is - an oriented box, for the
        /// blade to stop on (VrCollide) and to strike (VrPhysicalCombat). N is the
        /// face's normal, A and B the face's own axes, all unit; the halves are
        /// world metres. Bone is the bone the shield hangs from, for the blow.
        /// </summary>
        public struct Plate
        {
            public bool Valid;
            public Vec3 Centre;
            public Vec3 A;
            public Vec3 B;
            public Vec3 N;
            public float HalfA;
            public float HalfB;
            public float HalfN;
            public sbyte Bone;
            public EquipmentIndex Slot;

            /// <summary>TEST 861: what stands out of the face - the boss - in world space (own shield only).</summary>
            public Piece[] Bumps;

            /// <summary>TEST 1616: the shield as it is drawn - small boxes over its face, each
            /// as deep as the shield's own surface in that spot (curve, boss, grip), in world
            /// space. VrCollide stops the blade on these instead of the flat plate.</summary>
            public Plate[] Tiles;
        }

        /// <summary>An item's plate in its own space: an oriented box, N the face's
        /// normal. TEST 315b: fitted to the engine's own shield collision body (the
        /// item's shield_body_name) - the mesh's AABB is no plate when the face is
        /// tilted in it (reinforced_kite_shield: 0.547 x 1.437 x 0.290 m).</summary>
        internal sealed class PlateShape
        {
            public bool Valid;
            public Vec3 Centre;
            public Vec3 A;
            public Vec3 B;
            public Vec3 N;
            public float HalfA;
            public float HalfB;
            public float HalfN;
            public Piece[] Bumps;   // TEST 861: in the mesh's space; null until measured
            public PlateShape[] Tiles;   // TEST 1616: in the mesh's space; null until measured
        }

        private static readonly Dictionary<string, PlateShape> _plates =
            new Dictionary<string, PlateShape>(StringComparer.Ordinal);

        /// <summary>auto, frame or bone: whether an enemy shield is placed by its
        /// attach bone times the item's own usage Frame (the item XML's position and
        /// rotation) or by the bone alone, as TEST 241-311 did. auto measures both
        /// against the engine's own shield-block contacts (ProbePlate).</summary>
        private static readonly string PlateFrameMode =
            VrConfig.String("combat_enemy_shield_frame", "auto").Trim().ToLowerInvariant();

        private const int PlateDecideAfter = 10;
        private static readonly double[] _plateSq = new double[2];   // [0] bone, [1] bone x Frame
        private static int _plateSamples;

        /// <summary>TEST 320: where the engine's contacts sit in each candidate
        /// plate's own frame - along A, along B, and off the face toward the
        /// attacker - summed, and summed squared. A steady mean is an offset to
        /// correct; a spread is the contacts landing all over the face.</summary>
        private static readonly Vec3[] _plateSum = new Vec3[2];
        private static readonly Vec3[] _plateSumSq = new Vec3[2];
        private static bool _plateUseFrame = true;

        /// <summary>What one shield item measures, in the item entity's space.
        /// Item-static, hence the cache.</summary>
        private sealed class ShieldShape
        {
            public bool Valid;
            public Vec3 Centre;
            public float Radius;
        }

        private static readonly Dictionary<string, ShieldShape> _shields =
            new Dictionary<string, ShieldShape>(StringComparer.Ordinal);

        /// <summary>What one weapon item measures, in its entity's space:
        /// grip, tip and radius - the enemy's version of the player's per-hand
        /// blade (TEST 239c). Item-static, so it is cached by item id; the
        /// frame it is placed with is the caller's (the attach bone).</summary>
        private sealed class WeaponShape
        {
            public bool Valid;
            public Vec3 Grip;
            public Vec3 Tip;
            public float Radius;
        }

        private static readonly Dictionary<string, WeaponShape> _shapes =
            new Dictionary<string, WeaponShape>(StringComparer.Ordinal);

        /// <summary>Used when a shield's model does not measure as a plate
        /// (TEST 241/242). The caller adds it to the item bone instead of a
        /// centre that would put the plate somewhere it is not.</summary>
        private static readonly float ShieldFallbackRadius =
            VrConfig.Float("combat_shield_fallback_radius", 0.30f);

        private const int Roles = 2;
        private const int MaxMeshes = 8;
        private const int MaxMeshParts = 8;
        private const float MinRadius = 0.010f;

        /// <summary>What was measured for one hand's weapon, cached until the
        /// item or the pose changes.</summary>
        private sealed class Cache
        {
            public string ItemId = string.Empty;
            public UIntPtr Source;
            public int Stamp;
            public bool Valid;

            public Vec3 Grip;
            public Vec3 Tip;
            public float Radius;
            public Piece[] Pieces = NoPieces;
            public Piece[] Body = NoPieces;
        }

        /// <summary>TEST 853: one of the weapon's own mesh pieces other than the
        /// blade - a crossguard, a pommel, an axe head's beard - as a capsule
        /// along its longest side, in the weapon entity's space.</summary>
        public struct Piece
        {
            public Vec3 A;
            public Vec3 B;
            public float R;
            public bool Handle;   // TEST 1038: part of the handle (the panel's shaft toggle)
        }

        private static readonly Piece[] NoPieces = new Piece[0];
        private const int MaxPieces = 4;

        private static readonly Cache[] _cache = { new Cache(), new Cache() };
        private static bool _broken;

        /// <summary>
        /// The blade for one hand, or false when there is nothing to measure or
        /// nothing the tick can trust the frame of. Never throws: a weapon whose
        /// meshes cannot be measured simply does not hit, and the log says why.
        /// </summary>
        public static bool TryGet(Agent agent, VrHandSlot slot, out Segment segment)
        {
            segment = default(Segment);

            if (_broken || agent == null || !slot.Valid || slot.Equipment == EquipmentIndex.None)
                return false;

            try
            {
                MissionWeapon weapon = agent.Equipment[slot.Equipment];
                if (weapon.IsEmpty)
                    return false;

                WeaponComponentData usage = weapon.CurrentUsageItem;
                if (usage == null)
                    return false;

                string itemId = weapon.Item?.StringId ?? string.Empty;
                string weaponClass = usage.WeaponClass.ToString();

                MatrixFrame world;
                List<MetaMesh> meshes;
                int stamp;
                UIntPtr source = UIntPtr.Zero;

                // TEST 1612: a flail is drawn by its chain child alone - nothing to box.
                // Its handle is the blade (the collider, the two-hand shaft, the weight);
                // VrPhysicalCombat strikes with the ball (VrHeldExtras.Flail).
                if (VrHeldExtras.Flail((int)slot.Role, out Vec3 flailGrip, out Vec3 flailTop, out _)
                    && VrSkinnedWeapon.TryPlaced(slot.Role, out world))
                {
                    segment.Valid = true;
                    segment.World = world;
                    segment.Grip = flailGrip;
                    segment.Tip = flailTop;
                    // TEST 1622: the stick's own radius, measured from its vertices.
                    segment.Radius = VrHeldExtras.FlailHandleMesh((int)slot.Role, out _, out _, out float stick) && stick > 0.005f
                        ? stick : 0.02f;
                    segment.Pieces = NoPieces;
                    // TEST 1650: the stick is solid end to end at its own radius, as a crafted
                    // haft is (TEST 1037) - it was the 8 mm blade line (world_blade_edge).
                    int r = (int)slot.Role;
                    if ((_stickA[r] - flailGrip).LengthSquared > 1e-8f || (_stickB[r] - flailTop).LengthSquared > 1e-8f
                        || Math.Abs(_stickR[r] - segment.Radius) > 1e-5f || _stick[r].Length == 0)
                    {
                        _stick[r] = StickBody(flailGrip, flailTop, segment.Radius);
                        _stickA[r] = flailGrip;
                        _stickB[r] = flailTop;
                        _stickR[r] = segment.Radius;
                    }
                    segment.Body = _stick[r];
                    return true;
                }

                if (VrSkinnedWeapon.TryGetVisual(slot.Role, out world, out meshes, out stamp,
                                                 out string visualItem))
                {
                    itemId = visualItem ?? itemId;
                }
                else
                {
                    WeakGameEntity engine = agent.SafeGetWeaponEntityFromEquipmentSlot(slot.Equipment);
                    if (!engine.IsValid)
                        return false;

                    world = engine.GetGlobalFrame();
                    meshes = null;
                    stamp = 0;
                    source = engine.Pointer;
                }

                Cache cache = _cache[(int)slot.Role];
                if (!cache.Valid || cache.Stamp != stamp || cache.Source != source
                    || !string.Equals(cache.ItemId, itemId, StringComparison.Ordinal))
                {
                    if (meshes == null)
                    {
                        meshes = EngineMeshes(agent.SafeGetWeaponEntityFromEquipmentSlot(slot.Equipment));
                        if (meshes.Count == 0)
                            return false;
                    }

                    Measure(cache, meshes, itemId, weaponClass, usage, weapon.Item);
                    cache.Source = source;
                    cache.Stamp = stamp;
                }

                if (!cache.Valid)
                    return false;

                segment.Valid = true;
                segment.World = world;
                segment.Grip = cache.Grip;
                segment.Tip = cache.Tip;
                segment.Radius = cache.Radius;
                segment.Pieces = cache.Pieces;
                segment.Body = cache.Body;
                return true;
            }
            catch (Exception ex)
            {
                _broken = true;
                VrLog.Error("TEST 237: measuring a blade failed; physical hits are off for "
                            + "this session. Melee goes back to the engine's own path.", ex);
                return false;
            }
        }

        /// <summary>
        /// The AABB of every mesh on one entity, in that entity's space, then the
        /// blade read out of it, cached and logged once per weapon. The meshes'
        /// own boxes are in mesh space, so each corner goes through its
        /// metamesh's frame first.
        /// </summary>
        private static void Measure(Cache cache, List<MetaMesh> meshes, string itemId,
                                    string weaponClass, WeaponComponentData usage, ItemObject item)
        {
            cache.Valid = false;
            cache.ItemId = itemId;

            // (TEST 1551 boxed these in mesh space; reversed stabs slipped more - reverted in 1552.)
            if (!Bounds(meshes, out Vec3 min, out Vec3 max))
                return;

            BladeFromBounds(min, max, weaponClass,
                            out Vec3 grip, out Vec3 tip, out float radius,
                            out Vec3 size, out string overrideNote);

            cache.Grip = grip;
            cache.Tip = tip;
            cache.Radius = radius;
            cache.Pieces = Pieces(meshes, (tip - grip).Length);
            if (cache.Pieces.Length == 0)
                cache.Pieces = DesignPieces(item, meshes, (tip - grip).Length);
            Vec3 realTip = default(Vec3);
            cache.Body = overrideNote.Length == 0 ? DesignBody(itemId, item, meshes, (tip - grip).Length, out realTip)
                                                  : NoPieces;

            // TEST 915: the blade ends where the design's blade piece does - the
            // mesh boxes run past it. Only ever shorter, never off the grip line's side.
            if (cache.Body.Length > 0)
            {
                Vec3 axis = (tip - grip).NormalizedCopy();
                float along = Vec3.DotProduct(realTip - grip, axis);
                if (along > 0.3f * (tip - grip).Length && along < (tip - grip).Length)
                {
                    tip = grip + axis * along;
                    cache.Tip = tip;
                    overrideNote = " TEST 915: tip from the design's blade piece.";
                }
            }
            cache.Valid = true;
            cache.ItemId = itemId;

            VrLog.Info(string.Format(CultureInfo.InvariantCulture,
                "TEST 237 blade: '{0}' ({1}) measures {2:F3} m from grip to tip and {3:F3} m "
                + "radius, in the weapon entity's space. The item's own length field is {4} "
                + "and its mesh AABB is ({5:F3},{6:F3},{7:F3}) m.{8}",
                itemId, weaponClass, (tip - grip).Length, radius,
                usage != null ? usage.WeaponLength : 0,
                size.x, size.y, size.z, overrideNote));
        }

        /// <summary>One entity's meshes as an AABB in that entity's space. The
        /// meshes' own boxes are in mesh space, so each corner goes through its
        /// metamesh's frame first.</summary>
        internal static bool Bounds(List<MetaMesh> meshes, out Vec3 min, out Vec3 max)
        {
            bool any = false;
            min = default(Vec3);
            max = default(Vec3);

            for (int m = 0; m < meshes.Count && m < MaxMeshes; m++)
            {
                MetaMesh meta = meshes[m];
                if (meta == null || !meta.IsValid)
                    continue;

                MatrixFrame frame = meta.Frame;
                int parts = meta.MeshCount;

                for (int p = 0; p < parts && p < MaxMeshParts; p++)
                {
                    Mesh mesh = meta.SafeGetMeshAtIndex(p);
                    if (mesh == null)
                        continue;

                    Vec3 lo = mesh.GetBoundingBoxMin();
                    Vec3 hi = mesh.GetBoundingBoxMax();

                    for (int corner = 0; corner < 8; corner++)
                    {
                        Vec3 point = new Vec3(
                            (corner & 1) == 0 ? lo.x : hi.x,
                            (corner & 2) == 0 ? lo.y : hi.y,
                            (corner & 4) == 0 ? lo.z : hi.z);

                        Vec3 world = frame.TransformToParent(point);

                        if (!any)
                        {
                            min = world;
                            max = world;
                            any = true;
                        }
                        else
                        {
                            min = Vec3.Vec3Min(min, world);
                            max = Vec3.Vec3Max(max, world);
                        }
                    }
                }
            }

            return any;
        }

        /// <summary>The blade read out of an AABB: longest axis, grip nearest the
        /// entity origin, thin dimension for the radius.</summary>
        private static void BladeFromBounds(Vec3 min, Vec3 max, string weaponClass,
                                            out Vec3 grip, out Vec3 tip, out float radius,
                                            out Vec3 size, out string overrideNote)
        {
            size = max - min;

            int axis = 0;
            if (Comp(size, 1) > Comp(size, axis)) axis = 1;
            if (Comp(size, 2) > Comp(size, axis)) axis = 2;

            // The blade proper is the THIN dimension - the next axis out is the
            // crossguard on a sword, and using that made the ray 10 cm fat
            // (TEST 237: 0.097 m measured against a 0.195 m guard).
            float thin = Math.Min(Comp(size, (axis + 1) % 3), Comp(size, (axis + 2) % 3));
            radius = Math.Max(MinRadius, thin * 0.5f);

            // The grip is the end of the long axis nearer the entity origin -
            // the item bone, which is the palm. A pommel behind the hand reads
            // correctly because "nearer" is signed.
            float minC = Comp(min, axis);
            float maxC = Comp(max, axis);
            float gripCoord = Math.Abs(minC) <= Math.Abs(maxC) ? minC : maxC;
            float tipCoord = gripCoord == minC ? maxC : minC;

            Vec3 centre = (min + max) * 0.5f;
            grip = SetComp(centre, axis, gripCoord);
            tip = SetComp(centre, axis, tipCoord);

            // blade_class_<WeaponClass>_length|radius|grip: the escape hatch for a
            // model whose AABB does not match the blade - a pennon, a banner, a
            // mesh with the shield boss in it. In metres, along the long axis.
            float overrideLength = VrConfig.Float("blade_class_" + weaponClass + "_length", 0f);
            float overrideRadius = VrConfig.Float("blade_class_" + weaponClass + "_radius", 0f);
            float overrideGrip = VrConfig.Float("blade_class_" + weaponClass + "_grip", 0f);

            Vec3 unit = Unit(axis);

            if (overrideLength > 0f)
                tip = grip + unit * overrideLength;

            if (overrideRadius > 0f)
                radius = overrideRadius;

            if (overrideGrip != 0f)
            {
                grip += unit * overrideGrip;
                tip += unit * overrideGrip;
            }

            overrideNote = overrideLength > 0f || overrideRadius > 0f || overrideGrip != 0f
                ? " Overrides applied: length=" + overrideLength.ToString("0.000", CultureInfo.InvariantCulture)
                  + ", radius=" + overrideRadius.ToString("0.000", CultureInfo.InvariantCulture)
                  + ", grip=" + overrideGrip.ToString("0.000", CultureInfo.InvariantCulture) + "."
                : string.Empty;
        }

        /// <summary>The engine's own entity's meshes (and cloth meshes, TEST 232),
        /// for when the skinned path is off. Built on demand, not per tick.</summary>
        private static List<MetaMesh> EngineMeshes(WeakGameEntity source)
        {
            var list = new List<MetaMesh>(MaxMeshes);

            int count = source.MultiMeshComponentCount;
            for (int i = 0; i < count && i < MaxMeshes; i++)
            {
                MetaMesh meta = source.GetMetaMesh(i);
                if (meta != null)
                    list.Add(meta);
            }

            int cloths = source.ClothSimulatorComponentCount;
            for (int i = 0; i < cloths && i < MaxMeshes; i++)
            {
                ClothSimulatorComponent cloth = source.GetClothSimulator(i);
                MetaMesh meta = cloth != null ? cloth.GetFirstMetaMesh() : null;
                if (meta != null)
                    list.Add(meta);
            }

            return list;
        }

        /// <summary>TEST 853: every mesh piece that is not the blade itself (a
        /// piece as long as half the weapon is the blade or a shaft), as a
        /// capsule. A crafted sword is blade, guard, handle and pommel meshes;
        /// a one-mesh weapon has none.</summary>
        private static Piece[] Pieces(List<MetaMesh> meshes, float length)
        {
            var list = new List<Piece>();
            for (int m = 0; m < meshes.Count && m < MaxMeshes; m++)
            {
                MetaMesh meta = meshes[m];
                if (meta == null || !meta.IsValid)
                    continue;

                MatrixFrame frame = meta.Frame;
                for (int p = 0; p < meta.MeshCount && p < MaxMeshParts && list.Count < MaxPieces; p++)
                {
                    Mesh mesh = meta.SafeGetMeshAtIndex(p);
                    if (mesh == null)
                        continue;

                    Vec3 lo = mesh.GetBoundingBoxMin(), hi = mesh.GetBoundingBoxMax();
                    Vec3 min = frame.TransformToParent(lo), max = min;
                    for (int corner = 1; corner < 8; corner++)
                    {
                        Vec3 world = frame.TransformToParent(new Vec3((corner & 1) == 0 ? lo.x : hi.x,
                            (corner & 2) == 0 ? lo.y : hi.y, (corner & 4) == 0 ? lo.z : hi.z));
                        min = Vec3.Vec3Min(min, world);
                        max = Vec3.Vec3Max(max, world);
                    }

                    if (PieceCapsule(min, max, length, out Piece piece))
                        list.Add(piece);
                }
            }

            return list.Count == 0 ? NoPieces : list.ToArray();
        }

        /// <summary>
        /// TEST 855: a crafted weapon's guard and pommel, rebuilt the way
        /// CraftedDataView.BuildWeaponMesh places them - each piece's own mesh
        /// moved PiecePivotDistances along the weapon's up axis, scaled as the
        /// design scales it - because the built mesh is batched into ONE mesh
        /// (TEST 853 found no pieces on empire_sword_4_t4). The handle is left
        /// out: it is inside the fist.
        /// </summary>
        private static Piece[] DesignPieces(ItemObject item, List<MetaMesh> meshes, float length)
        {
            WeaponDesign design = item?.WeaponDesign;
            if (design == null || meshes.Count == 0 || meshes[0] == null || !meshes[0].IsValid)
                return NoPieces;

            MatrixFrame built = meshes[0].Frame;
            var list = new List<Piece>();
            foreach (CraftingPiece.PieceTypes type in new[] { CraftingPiece.PieceTypes.Guard, CraftingPiece.PieceTypes.Pommel })
            {
                int t = (int)type;
                if (design.UsedPieces == null || t >= design.UsedPieces.Length || design.PiecePivotDistances == null
                    || t >= design.PiecePivotDistances.Length)
                    continue;

                WeaponDesignElement element = design.UsedPieces[t];
                float pivot = design.PiecePivotDistances[t];
                if (element == null || !element.IsValid || float.IsNaN(pivot))
                    continue;

                MetaMesh mesh = MetaMesh.GetCopy(element.CraftingPiece.MeshName, false, true);
                if (mesh == null || !mesh.IsValid || !Bounds(new List<MetaMesh> { mesh }, out Vec3 lo, out Vec3 hi))
                    continue;

                Vec3 scale = !element.IsPieceScaled ? new Vec3(1f, 1f, 1f)
                    : element.CraftingPiece.FullScale ? new Vec3(element.ScaleFactor, element.ScaleFactor, element.ScaleFactor)
                    : new Vec3(1f, 1f, element.ScaleFactor);

                Vec3 min = default(Vec3), max = default(Vec3);
                for (int corner = 0; corner < 8; corner++)
                {
                    Vec3 local = new Vec3(((corner & 1) == 0 ? lo.x : hi.x) * scale.x,
                                          ((corner & 2) == 0 ? lo.y : hi.y) * scale.y,
                                          ((corner & 4) == 0 ? lo.z : hi.z) * scale.z + pivot);
                    Vec3 world = built.TransformToParent(local);
                    min = corner == 0 ? world : Vec3.Vec3Min(min, world);
                    max = corner == 0 ? world : Vec3.Vec3Max(max, world);
                }

                if (PieceCapsule(min, max, length, out Piece piece))
                    list.Add(piece);
            }

            return list.Count == 0 ? NoPieces : list.ToArray();
        }

        /// <summary>A mesh piece's box as a capsule along its longest side, as
        /// thick as its middle side; false for the blade (half the weapon long or
        /// more) or a speck. Pure, for the tests.</summary>
        internal static bool PieceCapsule(Vec3 min, Vec3 max, float weaponLength, out Piece piece)
        {
            piece = default(Piece);
            Vec3 size = max - min;
            int axis = 0;
            if (Comp(size, 1) > Comp(size, axis)) axis = 1;
            if (Comp(size, 2) > Comp(size, axis)) axis = 2;

            float longest = Comp(size, axis);
            if (longest < 0.02f || longest >= 0.5f * weaponLength)
                return false;

            float middle = Math.Max(Comp(size, (axis + 1) % 3), Comp(size, (axis + 2) % 3));
            float r = Math.Max(0.006f, Math.Min(0.03f, 0.5f * middle));
            float half = Math.Max(0f, 0.5f * longest - r);
            Vec3 centre = (min + max) * 0.5f;
            piece.A = SetComp(centre, axis, Comp(centre, axis) - half);
            piece.B = SetComp(centre, axis, Comp(centre, axis) + half);
            piece.R = r;
            return true;
        }

        private static readonly float BodyMinR = Math.Max(0.001f, VrConfig.Float("world_blade_min_r_m", 0.003f));
        private static readonly float BodyMaxR = Math.Max(0.005f, VrConfig.Float("world_blade_max_r_m", 0.03f));
        private static readonly float BodyTaper = Math.Max(0f, Math.Min(1f, VrConfig.Float("world_blade_taper", 0.15f)));

        /// <summary>
        /// TEST 915 ("weapons are longer than their body"): a crafted weapon's
        /// blade from the design itself - the blade piece's own mesh placed the way
        /// CraftedDataView builds it (as DesignPieces does the guard and pommel),
        /// read from a fresh copy that is never drawn. The built weapon's mesh
        /// boxes run 10-50 cm past it (TEST 237: 1.23-1.58 m against 1.08 m), and
        /// TEST 912's vertex read of the DRAWN meshes made weapons invisible.
        /// Returns the blade rows plus the guard and pommel; `tip` is the blade's
        /// real tip (entity space). Empty for a weapon with no design.
        /// </summary>
        private static Piece[] DesignBody(string itemId, ItemObject item, List<MetaMesh> meshes, float length, out Vec3 tip)
        {
            tip = default(Vec3);
            WeaponDesign design = item?.WeaponDesign;
            int t = (int)CraftingPiece.PieceTypes.Blade;
            if (design == null || meshes.Count == 0 || meshes[0] == null || !meshes[0].IsValid || design.UsedPieces == null
                || t >= design.UsedPieces.Length || design.PiecePivotDistances == null || t >= design.PiecePivotDistances.Length)
                return NoPieces;

            WeaponDesignElement element = design.UsedPieces[t];
            float pivot = design.PiecePivotDistances[t];
            if (element == null || !element.IsValid || float.IsNaN(pivot))
                return NoPieces;

            MetaMesh mesh = MetaMesh.GetCopy(element.CraftingPiece.MeshName, false, true);
            if (mesh == null || !mesh.IsValid || !Bounds(new List<MetaMesh> { mesh }, out Vec3 lo, out Vec3 hi))
                return NoPieces;

            Vec3 scale = !element.IsPieceScaled ? new Vec3(1f, 1f, 1f)
                : element.CraftingPiece.FullScale ? new Vec3(element.ScaleFactor, element.ScaleFactor, element.ScaleFactor)
                : new Vec3(1f, 1f, element.ScaleFactor);
            float zLo = lo.z * scale.z + pivot, zHi = hi.z * scale.z + pivot;
            Piece[] rows = BladeRows(zLo, zHi, lo.x * scale.x, hi.x * scale.x, lo.y * scale.y, hi.y * scale.y,
                                     BodyMinR, BodyMaxR, 0.35f, BodyTaper);
            if (rows.Length == 0)
                return NoPieces;

            MatrixFrame built = meshes[0].Frame;
            var list = new List<Piece>();
            foreach (Piece p in rows)
                list.Add(new Piece { A = built.TransformToParent(p.A), B = built.TransformToParent(p.B), R = p.R });
            list.AddRange(DesignPieces(item, meshes, length));
            list.AddRange(HandleBody(itemId, design, built));

            tip = built.TransformToParent(new Vec3(0.5f * (lo.x + hi.x) * scale.x, 0.5f * (lo.y + hi.y) * scale.y, zHi));
            VrLog.Info(string.Format(CultureInfo.InvariantCulture,
                "TEST 915 body: '{0}' blade piece '{1}' from {2:F3} to {3:F3} m up the weapon, {4:F3} x {5:F3} m; "
                + "{6} capsule(s) with the guard and pommel; the mesh boxes said {7:F3} m grip end to tip.",
                itemId, element.CraftingPiece.MeshName, zLo, zHi, (hi.x - lo.x) * scale.x, (hi.y - lo.y) * scale.y,
                list.Count, length));
            return list.ToArray();
        }

        /// <summary>TEST 1037 ("most two-handed sticks I can't touch, only grip"): the
        /// handle placed like the other pieces, as a line of capsules along the haft -
        /// on an axe, a mace or a polearm it IS the stick (the body was only the
        /// head). A sword's grip (under handle_body_min_m) stays inside the fist.</summary>
        private static List<Piece> HandleBody(string itemId, WeaponDesign design, MatrixFrame built)
        {
            var list = new List<Piece>();
            int t = (int)CraftingPiece.PieceTypes.Handle;
            if (t >= design.UsedPieces.Length || t >= design.PiecePivotDistances.Length)
                return list;

            WeaponDesignElement element = design.UsedPieces[t];
            float pivot = design.PiecePivotDistances[t];
            if (element == null || !element.IsValid || float.IsNaN(pivot))
                return list;

            MetaMesh mesh = MetaMesh.GetCopy(element.CraftingPiece.MeshName, false, true);
            if (mesh == null || !mesh.IsValid || !Bounds(new List<MetaMesh> { mesh }, out Vec3 lo, out Vec3 hi))
                return list;

            Vec3 scale = !element.IsPieceScaled ? new Vec3(1f, 1f, 1f)
                : element.CraftingPiece.FullScale ? new Vec3(element.ScaleFactor, element.ScaleFactor, element.ScaleFactor)
                : new Vec3(1f, 1f, element.ScaleFactor);
            float zLo = lo.z * scale.z + pivot, zHi = hi.z * scale.z + pivot;
            if (zHi - zLo < HandleMinM)
                return list;

            float r = Clamp(0.25f * ((hi.x - lo.x) * scale.x + (hi.y - lo.y) * scale.y), 0.008f, BodyMaxR);
            float x = 0.5f * (lo.x + hi.x) * scale.x, y = 0.5f * (lo.y + hi.y) * scale.y;
            var line = new List<Piece>();
            Split(line, new Vec3(x, y, zLo + r), new Vec3(x, y, zHi - r), r, HandleSplitM);
            foreach (Piece p in line)
                list.Add(new Piece { A = built.TransformToParent(p.A), B = built.TransformToParent(p.B), R = p.R, Handle = true });

            VrLog.Info(string.Format(CultureInfo.InvariantCulture,
                "TEST 1037 handle: '{0}' handle '{1}' from {2:F3} to {3:F3} m up the weapon, radius {4:F3} m, {5} capsule(s).",
                itemId, element.CraftingPiece.MeshName, zLo, zHi, r, list.Count));
            return list;
        }

        // TEST 1650: the held flail's stick body per hand, rebuilt when its line moves (a pose edit).
        private static readonly Piece[][] _stick = { NoPieces, NoPieces };
        private static readonly Vec3[] _stickA = new Vec3[Roles], _stickB = new Vec3[Roles];
        private static readonly float[] _stickR = new float[Roles];

        /// <summary>TEST 1650: a stick from a to b (its real ends) as handle capsules of
        /// radius r whose round ends stop at a and b. Pure, for the tests.</summary>
        internal static Piece[] StickBody(Vec3 a, Vec3 b, float r)
        {
            r = Clamp(r, 0.008f, BodyMaxR);
            Vec3 u = b - a;
            float len = u.Normalize();
            if (len < 2f * r + 0.01f)
                return NoPieces;
            var line = new List<Piece>();
            Split(line, a + u * r, b - u * r, r, HandleSplitM);
            for (int i = 0; i < line.Count; i++)
                line[i] = new Piece { A = line[i].A, B = line[i].B, R = r, Handle = true };
            return line.ToArray();
        }

        /// <summary>TEST 1038 ("make all weapons touchable"): 0.10 m - sword grips too.</summary>
        private static readonly float HandleMinM = Math.Max(0f, VrConfig.Float("handle_body_min_m", 0.10f));

        /// <summary>TEST 1038: the VR panel's toggle - whether two-handed weapons' and
        /// polearms' shafts are solid (their heads always are). Saved as handle_body_two_handed.</summary>
        internal static bool SolidLongShafts = VrConfig.Bool("handle_body_two_handed", true);
        private static readonly float HandleSplitM = Math.Max(0.1f, VrConfig.Float("handle_body_split_m", 0.5f));

        /// <summary>
        /// TEST 915, pure: a blade box (its up axis z, from zBase to zTip) as 1-3
        /// rows along it at the edges, radius half its thickness: full width up to
        /// `taper` of the length from the tip, then in to the point; the round ends
        /// stop at the real tip and edges, not a radius past them.
        /// </summary>
        internal static Piece[] BladeRows(float zBase, float zTip, float xLo, float xHi, float yLo, float yHi,
                                          float minR, float maxR, float splitM, float taper)
        {
            if (zTip - zBase < 0.02f)
                return NoPieces;

            bool xWide = xHi - xLo >= yHi - yLo;
            float wLo = xWide ? xLo : yLo, wHi = xWide ? xHi : yHi;
            float tMid = xWide ? 0.5f * (yLo + yHi) : 0.5f * (xLo + xHi);
            float r = Clamp(0.5f * (xWide ? yHi - yLo : xHi - xLo), minR, maxR);
            float width = wHi - wLo;
            float zEnd = zTip - Math.Min(r, 0.5f * (zTip - zBase));
            float zBend = Math.Max(zBase, zTip - taper * (zTip - zBase));

            Vec3 At(float z, float w) => xWide ? new Vec3(w, tMid, z) : new Vec3(tMid, w, z);

            var list = new List<Piece>();
            int rows = width - 2f * r <= 0.004f ? 1 : width <= 0.04f ? 2 : 3;
            for (int row = 0; row < rows; row++)
            {
                float f = rows == 1 ? 0.5f : row / (float)(rows - 1);
                float w = Across(wLo, wHi, r, f);
                if (zBend > zBase)
                    Split(list, At(zBase, w), At(zBend, w), r, splitM);
                Split(list, At(zBend, w), At(zEnd, 0.5f * (wLo + wHi)), r, splitM);
            }

            return list.ToArray();
        }

        /// <summary>A row's place across a section: its edge rows touch the real edges.</summary>
        private static float Across(float lo, float hi, float r, float f) =>
            hi - lo <= 2f * r ? 0.5f * (lo + hi) : lo + r + (hi - lo - 2f * r) * f;

        private static void Split(List<Piece> list, Vec3 a, Vec3 b, float r, float splitM)
        {
            int n = Math.Max(1, (int)Math.Ceiling((b - a).Length / splitM));
            for (int i = 0; i < n; i++)
                list.Add(new Piece { A = a + (b - a) * (i / (float)n), B = a + (b - a) * ((i + 1) / (float)n), R = r });
        }

        private static float Clamp(float v, float lo, float hi) => Math.Max(lo, Math.Min(hi, v));

        internal static float Comp(Vec3 v, int axis)
        {
            return axis == 0 ? v.x : (axis == 1 ? v.y : v.z);
        }

        internal static Vec3 SetComp(Vec3 v, int axis, float value)
        {
            return axis == 0 ? new Vec3(value, v.y, v.z)
                 : axis == 1 ? new Vec3(v.x, value, v.z)
                             : new Vec3(v.x, v.y, value);
        }

        internal static Vec3 Unit(int axis)
        {
            return axis == 0 ? new Vec3(1f, 0f, 0f)
                 : axis == 1 ? new Vec3(0f, 1f, 0f)
                             : new Vec3(0f, 0f, 1f);
        }

        /// <summary>
        /// The player's shield, measured from the same entity frame the blade
        /// uses (TEST 241). False when the slot holds no shield or when the
        /// model does not measure like a plate; the caller then has no shield
        /// to guard with, which is better than a guard made of an odd AABB.
        /// </summary>
        public static bool TryGetShield(Agent agent, VrHandSlot slot, out Shield shield)
        {
            shield = default(Shield);

            if (_broken || agent == null || !slot.Valid || slot.Equipment == EquipmentIndex.None)
                return false;

            try
            {
                MissionWeapon weapon = agent.Equipment[slot.Equipment];
                if (weapon.IsEmpty || !IsShield(weapon.CurrentUsageItem))
                    return false;

                MatrixFrame world;
                List<MetaMesh> meshes;

                if (VrSkinnedWeapon.TryGetVisual(slot.Role, out world, out meshes, out int _,
                                                 out string _))
                {
                    // The frame and meshes the player actually sees.
                }
                else
                {
                    WeakGameEntity engine = agent.SafeGetWeaponEntityFromEquipmentSlot(slot.Equipment);
                    if (!engine.IsValid)
                        return false;

                    world = engine.GetGlobalFrame();
                    meshes = EngineMeshes(engine);
                }

                ShieldShape shape = ShapeFor("entity:" + (weapon.Item?.StringId ?? string.Empty),
                                             weapon.Item?.StringId ?? string.Empty, meshes);
                if (shape == null || !shape.Valid)
                    return false;

                shield.Valid = true;
                shield.World = world;
                shield.Centre = shape.Centre;
                shield.Radius = shape.Radius;
                return true;
            }
            catch (Exception ex)
            {
                if (!_shieldWarned)
                {
                    _shieldWarned = true;
                    VrLog.Warn("TEST 241: measuring a shield failed once; that shield will "
                               + "not guard until it measures. " + ex.Message);
                }

                return false;
            }
        }

        /// <summary>
        /// Another agent's shield (TEST 241). The frame is the bone the engine
        /// attaches the item to - the same answer Mission.CreateMeleeBlow
        /// uses - because an NPC's slot entity is parked at the agent's feet
        /// (TEST 208) and its frame is not where the shield is drawn.
        ///
        /// A shape that does not measure like a plate falls back to the item
        /// bone itself: a raised shield's hand is at chest level and the
        /// caller adds a fallback radius. That is honest about what is known
        /// and never refuses a guard because a model measured oddly.
        /// </summary>
        public static bool TryGetShieldForAgent(Agent agent, EquipmentIndex slot, out Shield shield)
        {
            shield = default(Shield);

            if (_broken || agent == null || slot == EquipmentIndex.None)
                return false;

            try
            {
                MissionWeapon weapon = agent.Equipment[slot];
                if (weapon.IsEmpty || !IsShield(weapon.CurrentUsageItem))
                    return false;

                sbyte bone = -1;
                if (agent.Monster != null)
                {
                    bone = agent.Monster.GetBoneToAttachForItemFlags(weapon.Item.ItemFlags);

                    if (bone < 0)
                        bone = agent.Monster.OffHandItemBoneIndex;
                }

                if (bone < 0)
                    return false;

                // WORLD, not entitial: VrArmBones states entitial space is the
                // agent entity's own frame, so the entity's global frame must
                // be composed on - the same way VrWeaponHands places the
                // player's weapon. The TEST 239 probe caught this as an attach
                // bone 832 m from the impact (TEST 239b).
                // TryBoneWorld bounds the bone against the skeleton's own count: this
                // was the one unbounded GetBoneEntitialFrameWithIndex left on the
                // enemy path (2026-10-01 crash, rcx 27, VrPhysicalCombat.Tick).
                if (!TryBoneWorld(agent, bone, out MatrixFrame world))
                    return false;

                // The plate, from the ITEM's own mesh (TEST 242): the agent's
                // slot entity is the batched gear and measures the wrong box.
                string itemId = weapon.Item?.StringId ?? string.Empty;
                ShieldShape shape = ItemShapeFor("item:" + itemId, itemId, weapon.Item);

                // A measurement that is not plate-shaped (a batched box slipped
                // through, or a model with a banner) falls back to the item bone
                // with the fallback radius - which is what the chest band and
                // the guard action need anyway.
                bool usable = shape != null && shape.Valid
                              && shape.Radius > 0.05f && shape.Radius <= 0.5f
                              && shape.Centre.Length <= 0.8f;

                shield.Valid = true;
                shield.World = world;
                shield.Centre = usable ? shape.Centre : Vec3.Zero;
                shield.Radius = usable ? shape.Radius : ShieldFallbackRadius;
                return true;
            }
            catch (Exception ex)
            {
                if (!_enemyShieldWarned)
                {
                    _enemyShieldWarned = true;
                    VrLog.Warn("TEST 241: measuring an enemy shield failed once; that shield "
                               + "will not block. " + ex.Message);
                }

                return false;
            }
        }

        /// <summary>TEST 315: the shield an agent holds in a hand, as a plate. False
        /// for no wielded shield, or a model that does not measure like a plate.</summary>
        public static bool TryGetEnemyPlate(Agent agent, out Plate plate)
        {
            bool frame = PlateFrameMode == "frame" || (PlateFrameMode != "bone" && _plateUseFrame);

            // TEST 421: one read per agent per tick. VrCollide (the hand drive) and
            // the hit test (after it) each asked once per hand - same pattern as
            // VrPhysicalCombat.BodyOf, keyed on the mission clock.
            if (agent == null)
                return TryPlate(agent, frame, out plate);

            float stamp = Mission.Current != null ? Mission.Current.CurrentTime : 0f;
            for (int i = 0; i < _plateTick.Length; i++)
            {
                PlateTick hit = _plateTick[i];
                if (hit.Agent == agent.Index && hit.Stamp == stamp && hit.Frame == frame)
                {
                    plate = hit.Plate;
                    return hit.Ok;
                }
            }

            bool ok = TryPlate(agent, frame, out plate);
            _plateTick[_nextPlateTick] = new PlateTick
            {
                Agent = agent.Index, Stamp = stamp, Frame = frame, Ok = ok, Plate = plate,
            };
            _nextPlateTick = (_nextPlateTick + 1) % _plateTick.Length;
            return ok;
        }

        /// <summary>
        /// TEST 642: the player's own shield as a plate, where it is DRAWN - the
        /// skinned copy's frame times the copy's tuned pose, which is the item's
        /// own space, the one MeasurePlate fits the collision body in. It is last
        /// tick's drawing: the main hand resolves before the off hand is placed.
        /// </summary>
        internal static bool TryGetOwnPlate(Agent player, out Plate plate)
        {
            plate = default(Plate);
            if (_broken || player == null)
                return false;

            try
            {
                EquipmentIndex slot = player.GetOffhandWieldedItemIndex();
                if (slot == EquipmentIndex.None)
                    return false;

                MissionWeapon weapon = player.Equipment[slot];
                string itemId = weapon.Item?.StringId ?? string.Empty;
                if (weapon.IsEmpty || !IsShield(weapon.CurrentUsageItem) || itemId.Length == 0)
                    return false;

                if (!VrSkinnedWeapon.TryGetVisual(HandRole.Off, out MatrixFrame world, out List<MetaMesh> meshes,
                                                  out int _, out string _)
                    || meshes == null || meshes.Count == 0)
                    return false;

                if (!_plates.TryGetValue(itemId, out PlateShape shape))
                {
                    shape = MeasurePlate(itemId, weapon.Item);
                    _plates[itemId] = shape;
                }

                if (!shape.Valid)
                    return false;

                if (shape.Bumps == null)
                    shape.Bumps = MeasureBumps(itemId, meshes[0], shape);

                MatrixFrame frame = world.TransformToParent(meshes[0].Frame);
                plate = PlateIn(frame, shape);
                plate.Bone = -1;
                plate.Slot = slot;
                plate.Tiles = TilesIn(frame, itemId, weapon.Item, shape);
                if (shape.Bumps.Length > 0)
                {
                    plate.Bumps = new Piece[shape.Bumps.Length];
                    for (int i = 0; i < shape.Bumps.Length; i++)
                        plate.Bumps[i] = new Piece
                        {
                            A = frame.TransformToParent(shape.Bumps[i].A),
                            B = frame.TransformToParent(shape.Bumps[i].B),
                            R = shape.Bumps[i].R,
                        };
                }

                return plate.Valid;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private struct PlateTick
        {
            public int Agent;
            public float Stamp;
            public bool Frame;
            public bool Ok;
            public Plate Plate;
        }

        private static readonly PlateTick[] _plateTick = InitPlateTick();
        private static int _nextPlateTick;

        private static PlateTick[] InitPlateTick()
        {
            var ring = new PlateTick[16];
            for (int i = 0; i < ring.Length; i++)
                ring[i].Agent = -1;
            return ring;
        }

        private static bool TryPlate(Agent agent, bool withFrame, out Plate plate)
        {
            plate = default(Plate);

            if (_broken || agent == null || !agent.IsHuman)
                return false;

            try
            {
                EquipmentIndex slot = agent.GetOffhandWieldedItemIndex();
                if (slot == EquipmentIndex.None || !IsShield(agent.Equipment[slot].CurrentUsageItem))
                    slot = agent.GetPrimaryWieldedItemIndex();

                if (slot == EquipmentIndex.None)
                    return false;

                MissionWeapon weapon = agent.Equipment[slot];
                WeaponComponentData usage = weapon.IsEmpty ? null : weapon.CurrentUsageItem;
                if (!IsShield(usage) || agent.Monster == null)
                    return false;

                sbyte bone = agent.Monster.GetBoneToAttachForItemFlags(weapon.Item.ItemFlags);
                if (bone < 0)
                    bone = agent.Monster.OffHandItemBoneIndex;

                if (bone < 0 || !TryBoneWorld(agent, bone, out MatrixFrame world))
                    return false;

                string itemId = weapon.Item?.StringId ?? string.Empty;
                if (itemId.Length == 0)
                    return false;

                if (!_plates.TryGetValue(itemId, out PlateShape shape))
                {
                    shape = MeasurePlate(itemId, weapon.Item);
                    _plates[itemId] = shape;
                }

                if (!shape.Valid)
                    return false;

                if (withFrame)
                    world = world.TransformToParent(usage.Frame);

                plate = PlateIn(world, shape);
                plate.Bone = bone;
                plate.Slot = slot;
                plate.Tiles = TilesIn(world, itemId, weapon.Item, shape);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>The item-space box through a world frame. A bone frame carries
        /// the agent's scale, so the axes are measured, then made unit.</summary>
        /// <summary>
        /// TEST 861: what stands out of a shield's FRONT - its boss - from the
        /// shown mesh, because the engine's collision body is a flat sheet
        /// (heavy_horsemans_kite_shield: 16 triangles, 0.000 m deep) and a hilt
        /// sank into the boss. Each mesh part small against the face that rises
        /// past it is a bump; a one-part mesh whose face lies along a mesh axis
        /// gives its front-most extent as one bump at the face's middle. Front is
        /// the side away from the hand (the mesh's origin).
        /// </summary>
        private static Piece[] MeasureBumps(string itemId, MetaMesh meta, PlateShape shape)
        {
            var bumps = new List<Piece>();
            string how = "none";
            try
            {
                Vec3 hand = meta.Frame.TransformToLocal(Vec3.Zero);
                Vec3 front = Vec3.DotProduct(hand - shape.Centre, shape.N) > 0f ? -shape.N : shape.N;
                Vec3 allLo = default(Vec3), allHi = default(Vec3);
                int parts = 0;
                for (int p = 0; p < meta.MeshCount && p < MaxMeshParts; p++)
                {
                    Mesh mesh = meta.SafeGetMeshAtIndex(p);
                    if (mesh == null)
                        continue;

                    Vec3 lo = mesh.GetBoundingBoxMin(), hi = mesh.GetBoundingBoxMax();
                    allLo = parts == 0 ? lo : Vec3.Vec3Min(allLo, lo);
                    allHi = parts == 0 ? hi : Vec3.Vec3Max(allHi, hi);
                    parts++;
                    if (Bump(lo, hi, shape.Centre, shape.A, shape.B, front, shape.HalfA, shape.HalfB, shape.HalfN, 0.45f,
                             out Piece bump))
                    {
                        bumps.Add(bump);
                        how = "mesh part(s)";
                    }
                }

                // One part: its box is the whole shield, usable only when the face
                // lies along a box axis.
                if (bumps.Count == 0 && parts > 0 && Aligned(front)
                    && Bump(allLo, allHi, shape.Centre, shape.A, shape.B, front, shape.HalfA, shape.HalfB, shape.HalfN, 2f,
                            out Piece whole))
                {
                    float r = Math.Min(0.06f, Math.Min(shape.HalfA, shape.HalfB) * 0.3f);
                    Vec3 top = (whole.A + whole.B) * 0.5f + front * whole.R;
                    Vec3 centre = shape.Centre + front * (Vec3.DotProduct(top - shape.Centre, front) - r);
                    bumps.Add(new Piece { A = centre, B = centre, R = r });
                    how = "the whole mesh's front";
                }
            }
            catch (Exception)
            {
                // Without them the flat plate stands.
            }

            VrLog.Info(string.Format(CultureInfo.InvariantCulture,
                "TEST 861 shield: '{0}' front bump(s) from {1}: {2}.", itemId, how,
                bumps.Count == 0 ? "none - the flat plate"
                    : string.Join(", ", bumps.ConvertAll(b => string.Format(CultureInfo.InvariantCulture,
                        "{0:F3} m radius, {1:F2} m long", b.R, (b.B - b.A).Length)))));
            return bumps.ToArray();
        }

        private static bool Aligned(Vec3 n)
        {
            return Math.Max(Math.Abs(n.x), Math.Max(Math.Abs(n.y), Math.Abs(n.z))) > 0.97f;
        }

        /// <summary>A mesh part's box (lo, hi) as a bump on a plate's front: no
        /// bigger than `small` of the face either way, within the face, and
        /// rising at least 1.5 cm past the plate. A capsule along its longer side
        /// across the face, its front at the box's front. Pure, for the tests.</summary>
        internal static bool Bump(Vec3 lo, Vec3 hi, Vec3 centre, Vec3 a, Vec3 b, Vec3 front, float halfA, float halfB,
                                  float halfN, float small, out Piece bump)
        {
            bump = default(Piece);
            Vec3 mid = (lo + hi) * 0.5f, half = (hi - lo) * 0.5f;
            float extA = Extent(half, a), extB = Extent(half, b), extN = Extent(half, front);
            float u = Vec3.DotProduct(mid - centre, a), v = Vec3.DotProduct(mid - centre, b);
            float top = Vec3.DotProduct(mid - centre, front) + extN;
            if (extA > small * halfA || extB > small * halfB || Math.Abs(u) > halfA || Math.Abs(v) > halfB
                || top < halfN + 0.015f)
                return false;

            float r = Math.Max(0.01f, Math.Min(0.06f, Math.Min(Math.Min(extA, extB), top)));
            Vec3 along = extA >= extB ? a : b;
            float length = Math.Max(0f, Math.Max(extA, extB) - r);
            Vec3 at = centre + a * u + b * v + front * (top - r);
            bump.A = at - along * length;
            bump.B = at + along * length;
            bump.R = r;
            return true;
        }

        private static float Extent(Vec3 half, Vec3 axis)
        {
            return Math.Abs(half.x * axis.x) + Math.Abs(half.y * axis.y) + Math.Abs(half.z * axis.z);
        }

        private static Plate PlateIn(MatrixFrame world, PlateShape shape)
        {
            Vec3 a = world.rotation.TransformToParent(shape.A);
            Vec3 b = world.rotation.TransformToParent(shape.B);
            Vec3 n = world.rotation.TransformToParent(shape.N);

            float la = a.Length;
            float lb = b.Length;
            float ln = n.Length;

            return new Plate
            {
                Valid = la > 1e-4f && lb > 1e-4f && ln > 1e-4f,
                Centre = world.TransformToParent(shape.Centre),
                A = a * (1f / Math.Max(la, 1e-4f)),
                B = b * (1f / Math.Max(lb, 1e-4f)),
                N = n * (1f / Math.Max(ln, 1e-4f)),
                HalfA = shape.HalfA * la,
                HalfB = shape.HalfB * lb,
                HalfN = shape.HalfN * ln,
            };
        }

        /// <summary>
        /// TEST 315b: a shield's plate from the engine's own shield collision body
        /// (ItemObject.CollisionBodyName, the XML's shield_body_name - what
        /// MissionWeapon hands the native side as the weapon's CollisionShape):
        /// its triangles, capsules and spheres, fitted with an oriented box
        /// (FitPlate). The mesh AABB is only the fallback, and a thick one is
        /// capped to a thin face.
        /// </summary>
        private static PlateShape MeasurePlate(string itemId, ItemObject item)
        {
            var points = new List<Vec3>(64);
            float round = 0f;
            int triangles = 0;
            int capsules = 0;
            string body = item?.CollisionBodyName;

            try
            {
                PhysicsShape physics = string.IsNullOrEmpty(body) ? null : PhysicsShape.GetFromResource(body, true);
                if (physics != null)
                {
                    var tri = new Vec3[3];
                    for (int m = 0; m < physics.TriangleMeshCount(); m++)
                    {
                        int count = physics.TriangleCountInTriangleMesh(m);
                        for (int t = 0; t < count && points.Count < 3000; t++)
                        {
                            physics.GetTriangle(tri, m, t);
                            points.Add(tri[0]);
                            points.Add(tri[1]);
                            points.Add(tri[2]);
                            triangles++;
                        }
                    }

                    var capsule = new CapsuleData();
                    for (int c = 0; c < physics.CapsuleCount(); c++)
                    {
                        physics.GetCapsule(ref capsule, c);
                        points.Add(capsule.P1);
                        points.Add(capsule.P2);
                        round = Math.Max(round, capsule.Radius);
                        capsules++;
                    }

                    var sphere = new SphereData();
                    for (int c = 0; c < physics.SphereCount(); c++)
                    {
                        physics.GetSphere(ref sphere, c);
                        points.Add(sphere.Origin);
                        round = Math.Max(round, sphere.Radius);
                        capsules++;
                    }
                }
            }
            catch (Exception)
            {
                points.Clear();
            }

            // TEST 1610: mods give many shields another shield's body (Realm of Thrones:
            // lannister_shield on bo_sturgia_shield_a, greyjoy_shield on
            // bo_battania_large_shield_b) - the plate sat where that other shield
            // would be and the drawn one let blades in. A body that does not cover the
            // item's own mesh is stretched onto the mesh's box, keeping its shape and tilt.
            string fitted = "";
            if (points.Count >= 3 && Bounds(ItemMeshes(item), out Vec3 meshLo, out Vec3 meshHi)
                && FitBodyToMesh(points, meshLo, meshHi, round, out string why))
            {
                round = 0f;
                fitted = " stretched onto its own mesh (" + why + ")";
            }

            var shape = new PlateShape();
            string from;

            if (points.Count >= 3 && FitPlate(points, out shape.Centre, out shape.A, out shape.B, out shape.N,
                                              out shape.HalfA, out shape.HalfB, out shape.HalfN))
            {
                shape.HalfA += round;
                shape.HalfB += round;
                shape.HalfN += round;
                from = string.Format(CultureInfo.InvariantCulture, "its collision body '{0}' ({1} triangles, {2} "
                                     + "capsules/spheres){3}", body, triangles, capsules, fitted);
            }
            else if (Bounds(ItemMeshes(item), out Vec3 min, out Vec3 max))
            {
                Vec3 size = max - min;
                int thin = 0;
                for (int k = 1; k < 3; k++)
                {
                    if (size[k] < size[thin])
                        thin = k;
                }

                int a = (thin + 1) % 3;
                int b = (thin + 2) % 3;
                shape.Centre = (min + max) * 0.5f;
                shape.A = Unit(a);
                shape.B = Unit(b);
                shape.N = Unit(thin);
                shape.HalfA = size[a] * 0.5f;
                shape.HalfB = size[b] * 0.5f;
                shape.HalfN = Math.Min(size[thin] * 0.5f, 0.03f);
                from = string.Format(CultureInfo.InvariantCulture, "its mesh box ({0:F3},{1:F3},{2:F3}) - no collision "
                                     + "body '{3}' to read", size.x, size.y, size.z, body ?? "");
            }
            else
            {
                VrLog.Info("TEST 315 plate: '" + itemId + "' has neither a collision body nor a mesh to measure; "
                           + "the blade passes it, ShieldStops still blocks.");
                return shape;
            }

            // TEST 1610: a flat sheet (0.000 m deep) is a shield's thickness at least,
            // or a blade sank to its middle plane before it was stopped.
            shape.HalfN = Math.Max(shape.HalfN, PlateMinHalfN);

            float face = Math.Min(shape.HalfA, shape.HalfB) * 2f;
            float length = Math.Max(shape.HalfA, shape.HalfB) * 2f;
            shape.Valid = face >= 0.15f && length <= 2f && shape.HalfN < Math.Min(shape.HalfA, shape.HalfB);

            VrLog.Info(string.Format(CultureInfo.InvariantCulture,
                "TEST 315 plate: '{0}' from {1}: face {2:F2} x {3:F2} m, {4:F3} m deep (thickness and curve); {5}.",
                itemId, from, length, face, shape.HalfN * 2f,
                shape.Valid ? "solid to the blade" : "not plate-like - the blade passes it, ShieldStops still blocks"));

            return shape;
        }

        private static readonly float PlateMinHalfN = Math.Max(0f, VrConfig.Float("shield_plate_min_half_m", 0.03f));
        private static readonly bool TilesOn = VrConfig.Bool("shield_tiles", false);
        private static readonly float TileM = Math.Max(0.04f, VrConfig.Float("shield_tile_m", 0.10f));

        /// <summary>TEST 1616: the shape's tiles through a world frame, measured once per item.</summary>
        private static Plate[] TilesIn(MatrixFrame world, string itemId, ItemObject item, PlateShape shape)
        {
            if (!TilesOn)
                return null;
            if (shape.Tiles == null)
                shape.Tiles = MeasureTiles(itemId, item, shape);
            if (shape.Tiles.Length == 0)
                return null;
            var tiles = new Plate[shape.Tiles.Length];
            for (int i = 0; i < tiles.Length; i++)
                tiles[i] = PlateIn(world, shape.Tiles[i]);
            return tiles;
        }

        /// <summary>
        /// TEST 1616 ("the sword goes into the shield"): vanilla shields are curved - an
        /// oval's planks bow 10-20 cm, the edges toward the bearer - and their collision
        /// bodies are flat sheets: the flat plate stopped a blade at its middle plane while
        /// the drawn edges came up to meet it. The item's own triangles (a fresh copy,
        /// never drawn - TEST 912's read of drawn meshes hid them) are sampled every
        /// shield_tile_m * 0.4 and binned over the face, shield_tile_m a cell: each cell
        /// with any surface is a box from its back-most to its front-most point. Empty
        /// cells (a kite's narrow foot) stay open. Once per item.
        /// </summary>
        private static PlateShape[] MeasureTiles(string itemId, ItemObject item, PlateShape shape)
        {
            var pts = new List<Vec3>(4096);
            int triangles = 0;
            try
            {
                foreach (MetaMesh meta in ItemMeshes(item))
                {
                    for (int i = 0; i < meta.MeshCount && i < MaxMeshParts; i++)
                    {
                        Mesh m = meta.SafeGetMeshAtIndex(i);
                        Material material = m?.GetMaterial();
                        if (m == null || material == null || (m.Name ?? string.Empty).Contains(".lod"))
                        {
                            VrHandMesh.Release(material);
                            VrHandMesh.Release(m);
                            continue;
                        }

                        Mesh tmp = Mesh.CreateMeshWithMaterial(material);
                        VrHandMesh.Release(material);
                        ManagedMeshEditOperations ops = ManagedMeshEditOperations.Create(tmp);
                        try
                        {
                            ops.AddMesh(m, MatrixFrame.Identity);
                            int count = VrDrawnBow.VertexCount(ops);
                            int[] face = count > 0 ? VrDrawnBow.FaceVertices(ops, count) : null;
                            if (face != null)
                            {
                                MatrixFrame local = meta.Frame.TransformToParent(m.GetLocalFrame());
                                var v = new Vec3[count];
                                for (int k = 0; k < count; k++)
                                    v[k] = local.TransformToParent(ops.GetPositionOfVertex(k));
                                for (int f = 0; f + 2 < face.Length && pts.Count < 200000; f += 3, triangles++)
                                    Sample(pts, v[face[f]], v[face[f + 1]], v[face[f + 2]], TileM * 0.4f, 0);
                            }
                            ops.FinalizeEditing();
                        }
                        finally
                        {
                            VrHandMesh.Release(ops);
                            VrHandMesh.Release(tmp);
                            VrHandMesh.Release(m);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                VrLog.Warn("TEST 1616 shield '" + itemId + "': reading its triangles failed - the flat plate stands. " + ex.Message);
                pts.Clear();
            }

            PlateShape[] tiles = pts.Count < 3 ? new PlateShape[0]
                : Tiles(pts, shape.Centre, shape.A, shape.B, shape.N, TileM, PlateMinHalfN);
            float deepest = 0f;
            foreach (PlateShape t in tiles)
                deepest = Math.Max(deepest, t.HalfN * 2f);
            VrLog.Info(string.Format(CultureInfo.InvariantCulture,
                "TEST 1616 shield '{0}': {1} triangles, {2} sample points -> {3} tile(s) of {4:F2} m, the deepest {5:F3} m "
                + "(the flat plate was {6:F3} m){7}.", itemId, triangles, pts.Count, tiles.Length, TileM, deepest,
                shape.HalfN * 2f, tiles.Length == 0 ? " - none, the flat plate stands" : ""));
            return tiles;
        }

        /// <summary>A triangle's corners and middle, split in four until no edge is longer than `edge`.</summary>
        private static void Sample(List<Vec3> pts, Vec3 a, Vec3 b, Vec3 c, float edge, int depth)
        {
            float longest = Math.Max((b - a).Length, Math.Max((c - b).Length, (a - c).Length));
            if (longest > edge && depth < 6)
            {
                Vec3 ab = (a + b) * 0.5f, bc = (b + c) * 0.5f, ca = (c + a) * 0.5f;
                Sample(pts, a, ab, ca, edge, depth + 1);
                Sample(pts, ab, b, bc, edge, depth + 1);
                Sample(pts, ca, bc, c, edge, depth + 1);
                Sample(pts, ab, bc, ca, edge, depth + 1);
                return;
            }
            pts.Add(a);
            pts.Add(b);
            pts.Add(c);
            pts.Add((a + b + c) * (1f / 3f));
        }

        /// <summary>TEST 1616: surface points binned over the face (axes a, b; normal n
        /// through `centre`), `cell` metres a side: one box per cell that has any, from
        /// its back-most to its front-most point (at least `minHalfN` either side). Pure,
        /// for the tests.</summary>
        internal static PlateShape[] Tiles(List<Vec3> pts, Vec3 centre, Vec3 a, Vec3 b, Vec3 n, float cell, float minHalfN)
        {
            float uLo = float.MaxValue, uHi = float.MinValue, vLo = float.MaxValue, vHi = float.MinValue;
            foreach (Vec3 p in pts)
            {
                Vec3 d = p - centre;
                float u = Vec3.DotProduct(d, a), v = Vec3.DotProduct(d, b);
                uLo = Math.Min(uLo, u); uHi = Math.Max(uHi, u);
                vLo = Math.Min(vLo, v); vHi = Math.Max(vHi, v);
            }

            int ga = Math.Max(1, Math.Min(12, (int)Math.Ceiling((uHi - uLo) / cell)));
            int gb = Math.Max(1, Math.Min(12, (int)Math.Ceiling((vHi - vLo) / cell)));
            float sa = Math.Max(1e-3f, (uHi - uLo) / ga), sb = Math.Max(1e-3f, (vHi - vLo) / gb);
            var lo = new float[ga * gb];
            var hi = new float[ga * gb];
            var any = new bool[ga * gb];
            foreach (Vec3 p in pts)
            {
                Vec3 d = p - centre;
                int ia = Math.Max(0, Math.Min(ga - 1, (int)((Vec3.DotProduct(d, a) - uLo) / sa)));
                int ib = Math.Max(0, Math.Min(gb - 1, (int)((Vec3.DotProduct(d, b) - vLo) / sb)));
                int k = ia * gb + ib;
                float h = Vec3.DotProduct(d, n);
                lo[k] = any[k] ? Math.Min(lo[k], h) : h;
                hi[k] = any[k] ? Math.Max(hi[k], h) : h;
                any[k] = true;
            }

            var tiles = new List<PlateShape>();
            for (int ia = 0; ia < ga; ia++)
                for (int ib = 0; ib < gb; ib++)
                {
                    int k = ia * gb + ib;
                    if (!any[k])
                        continue;
                    float u = uLo + (ia + 0.5f) * sa, v = vLo + (ib + 0.5f) * sb;
                    tiles.Add(new PlateShape
                    {
                        Valid = true, A = a, B = b, N = n,
                        Centre = centre + a * u + b * v + n * (0.5f * (lo[k] + hi[k])),
                        HalfA = 0.5f * sa, HalfB = 0.5f * sb,
                        HalfN = Math.Max(minHalfN, 0.5f * (hi[k] - lo[k])),
                    });
                }
            return tiles.ToArray();
        }

        /// <summary>
        /// TEST 1610: a collision body that misses its item's mesh box (an edge more
        /// than 5 cm or 10% off along a face axis - one over 15 cm) is stretched axis by
        /// axis onto the mesh box. A flat axis of the body (under 2 cm) keeps its depth,
        /// moved to the mesh's middle only when it lies outside the mesh. `round` (the
        /// capsules' radius) counts in the body's box. False when it already fits.
        /// Pure, for the tests.
        /// </summary>
        internal static bool FitBodyToMesh(List<Vec3> points, Vec3 meshLo, Vec3 meshHi, float round, out string why)
        {
            why = "";
            if (points == null || points.Count < 3)
                return false;

            var lo = new float[3];
            var hi = new float[3];
            for (int k = 0; k < 3; k++)
            {
                lo[k] = float.MaxValue;
                hi[k] = float.MinValue;
            }
            foreach (Vec3 p in points)
                for (int k = 0; k < 3; k++)
                {
                    lo[k] = Math.Min(lo[k], p[k]);
                    hi[k] = Math.Max(hi[k], p[k]);
                }

            float worst = 0f;
            for (int k = 0; k < 3; k++)
            {
                float size = meshHi[k] - meshLo[k];
                if (size < 0.15f)
                    continue;
                float off = Math.Max(Math.Abs(lo[k] - round - meshLo[k]), Math.Abs(hi[k] + round - meshHi[k]));
                if (off > Math.Max(0.05f, 0.1f * size))
                    worst = Math.Max(worst, off);
            }
            if (worst <= 0f)
                return false;

            var c = new float[3];
            for (int i = 0; i < points.Count; i++)
            {
                Vec3 p = points[i];
                for (int k = 0; k < 3; k++)
                {
                    float body = hi[k] - lo[k], mid = 0.5f * (lo[k] + hi[k]);
                    if (body < 0.02f)
                        c[k] = mid >= meshLo[k] && mid <= meshHi[k] ? p[k] : p[k] - mid + 0.5f * (meshLo[k] + meshHi[k]);
                    else
                        c[k] = meshLo[k] + (p[k] - lo[k]) * ((meshHi[k] - meshLo[k]) / body);
                }
                points[i] = new Vec3(c[0], c[1], c[2]);
            }

            why = string.Format(CultureInfo.InvariantCulture, "an edge was {0:F2} m off the mesh", worst);
            return true;
        }

        /// <summary>
        /// An oriented box round a point cloud: the axes of its spread (power
        /// iteration on the covariance - the longest first, then the next, the
        /// normal across both), the centre and halves from the extents along them.
        /// Pure, for the tests.
        /// </summary>
        internal static bool FitPlate(List<Vec3> points, out Vec3 centre, out Vec3 a, out Vec3 b, out Vec3 n,
                                      out float halfA, out float halfB, out float halfN)
        {
            centre = a = b = n = Vec3.Zero;
            halfA = halfB = halfN = 0f;

            if (points == null || points.Count < 3)
                return false;

            Vec3 mean = Vec3.Zero;
            foreach (Vec3 p in points)
                mean += p;
            mean *= 1f / points.Count;

            var c = new double[3, 3];
            foreach (Vec3 p in points)
            {
                Vec3 d = p - mean;
                for (int i = 0; i < 3; i++)
                    for (int j = 0; j < 3; j++)
                        c[i, j] += d[i] * d[j];
            }

            if (!Principal(c, out Vec3 first))
                return false;

            // The next axis: the spread with the first taken out.
            double l1 = Rayleigh(c, first);
            for (int i = 0; i < 3; i++)
                for (int j = 0; j < 3; j++)
                    c[i, j] -= l1 * first[i] * first[j];

            if (!Principal(c, out Vec3 second))
                return false;

            n = Vec3.CrossProduct(first, second);
            if (n.LengthSquared < 1e-8f)
                return false;

            n = n.NormalizedCopy();
            a = first;
            b = Vec3.CrossProduct(n, a).NormalizedCopy();

            float minA = float.MaxValue, maxA = float.MinValue;
            float minB = float.MaxValue, maxB = float.MinValue;
            float minN = float.MaxValue, maxN = float.MinValue;
            foreach (Vec3 p in points)
            {
                Vec3 d = p - mean;
                float pa = Vec3.DotProduct(d, a);
                float pb = Vec3.DotProduct(d, b);
                float pn = Vec3.DotProduct(d, n);
                minA = Math.Min(minA, pa); maxA = Math.Max(maxA, pa);
                minB = Math.Min(minB, pb); maxB = Math.Max(maxB, pb);
                minN = Math.Min(minN, pn); maxN = Math.Max(maxN, pn);
            }

            centre = mean + a * ((minA + maxA) * 0.5f) + b * ((minB + maxB) * 0.5f) + n * ((minN + maxN) * 0.5f);
            halfA = (maxA - minA) * 0.5f;
            halfB = (maxB - minB) * 0.5f;
            halfN = (maxN - minN) * 0.5f;
            return true;
        }

        /// <summary>The covariance's largest axis, by power iteration from its
        /// longest column.</summary>
        private static bool Principal(double[,] c, out Vec3 axis)
        {
            int best = 0;
            double bestLength = -1.0;
            for (int j = 0; j < 3; j++)
            {
                double length = c[0, j] * c[0, j] + c[1, j] * c[1, j] + c[2, j] * c[2, j];
                if (length > bestLength)
                {
                    bestLength = length;
                    best = j;
                }
            }

            double x = c[0, best], y = c[1, best], z = c[2, best];
            for (int k = 0; k < 64; k++)
            {
                double nx = c[0, 0] * x + c[0, 1] * y + c[0, 2] * z;
                double ny = c[1, 0] * x + c[1, 1] * y + c[1, 2] * z;
                double nz = c[2, 0] * x + c[2, 1] * y + c[2, 2] * z;
                double length = Math.Sqrt(nx * nx + ny * ny + nz * nz);
                if (length < 1e-12)
                    break;

                x = nx / length;
                y = ny / length;
                z = nz / length;
            }

            double size = Math.Sqrt(x * x + y * y + z * z);
            axis = size > 1e-9 ? new Vec3((float)(x / size), (float)(y / size), (float)(z / size), -1f) : Vec3.Zero;
            return size > 1e-9;
        }

        private static double Rayleigh(double[,] c, Vec3 v)
        {
            double sum = 0.0;
            for (int i = 0; i < 3; i++)
                for (int j = 0; j < 3; j++)
                    sum += v[i] * c[i, j] * v[j];
            return sum;
        }

        /// <summary>
        /// TEST 315: an engine shield block between two NPCs is the engine's own
        /// answer for where that shield is - the contact sits on its face. Both
        /// placements are scored by how far the contact misses the box; after
        /// PlateDecideAfter contacts, auto keeps the closer one.
        /// </summary>
        internal static void ProbePlate(Agent attacker, Agent victim, in AttackCollisionData data)
        {
            if (!data.AttackBlockedWithShield || data.CollidedWithShieldOnBack || data.IsMissile
                || victim == null || attacker == null || victim == Mission.Current?.MainAgent)
                return;

            if (!TryPlate(victim, false, out Plate bone) || !TryPlate(victim, true, out Plate frame))
                return;

            Vec3 contact = data.CollisionGlobalPosition;
            Vec3 eye = attacker.GetEyeGlobalPosition();
            float boneMiss = PlateMiss(contact, bone);
            float frameMiss = PlateMiss(contact, frame);

            _plateSq[0] += boneMiss * boneMiss;
            _plateSq[1] += frameMiss * frameMiss;
            Accumulate(0, contact, eye, bone);
            Accumulate(1, contact, eye, frame);
            _plateSamples++;

            bool decide = _plateSamples == PlateDecideAfter;
            if (decide && PlateFrameMode == "auto")
                _plateUseFrame = _plateSq[1] <= _plateSq[0];

            if (decide || (_plateSamples > PlateDecideAfter && _plateSamples % 50 == 0))
            {
                VrLog.Info(string.Format(CultureInfo.InvariantCulture,
                    "TEST 315 plate: {0} engine shield blocks - the contact misses the plate by rms {1:F3} m "
                    + "placed bone x Frame, {2:F3} m on the bone alone -> using {3} (combat_enemy_shield_frame "
                    + "= {4}).",
                    _plateSamples, Math.Sqrt(_plateSq[1] / _plateSamples), Math.Sqrt(_plateSq[0] / _plateSamples),
                    (PlateFrameMode == "frame" || (PlateFrameMode != "bone" && _plateUseFrame)) ? "bone x Frame" : "the bone",
                    PlateFrameMode));

                int k = (PlateFrameMode == "frame" || (PlateFrameMode != "bone" && _plateUseFrame)) ? 1 : 0;
                Vec3 mean = _plateSum[k] * (1f / _plateSamples);
                Vec3 meanSq = _plateSumSq[k] * (1f / _plateSamples);
                VrLog.Info(string.Format(CultureInfo.InvariantCulture,
                    "TEST 320 plate: in the plate's own frame the engine's contacts sit at mean ({0:F3}, {1:F3}) "
                    + "along the face (spread {2:F3}, {3:F3}) and {4:F3} m off it toward the attacker (spread "
                    + "{5:F3}). A steady off-face mean is an offset; a spread the size of the face is contacts "
                    + "landing all over it.",
                    mean.x, mean.y, Spread(mean.x, meanSq.x), Spread(mean.y, meanSq.y),
                    mean.z, Spread(mean.z, meanSq.z)));
            }
        }

        private static void Accumulate(int k, Vec3 contact, Vec3 eye, Plate plate)
        {
            Vec3 d = contact - plate.Centre;
            float side = Vec3.DotProduct(eye - plate.Centre, plate.N) >= 0f ? 1f : -1f;
            var local = new Vec3(Vec3.DotProduct(d, plate.A), Vec3.DotProduct(d, plate.B),
                                 side * Vec3.DotProduct(d, plate.N), -1f);

            _plateSum[k] += local;
            _plateSumSq[k] += new Vec3(local.x * local.x, local.y * local.y, local.z * local.z, -1f);
        }

        private static double Spread(float mean, float meanSq)
        {
            return Math.Sqrt(Math.Max(0f, meanSq - mean * mean));
        }

        /// <summary>How far a point lies outside a plate's box, in metres; 0 inside.
        /// Pure, for the tests.</summary>
        internal static float PlateMiss(Vec3 point, Plate plate)
        {
            Vec3 d = point - plate.Centre;
            float n = Math.Max(0f, Math.Abs(Vec3.DotProduct(d, plate.N)) - plate.HalfN);
            float a = Math.Max(0f, Math.Abs(Vec3.DotProduct(d, plate.A)) - plate.HalfA);
            float b = Math.Max(0f, Math.Abs(Vec3.DotProduct(d, plate.B)) - plate.HalfB);
            return (float)Math.Sqrt(n * n + a * a + b * b);
        }

        private static bool _enemyShieldWarned;
        private static bool _shieldWarned;
        private static bool _enemyShapeWarned;

        /// <summary>
        /// An enemy's weapon as a WHOLE blade in its own entity's space
        /// (TEST 239c): the same AABB read the player's per-hand blade gets -
        /// longest axis, grip end nearer the origin, thin dimension for the
        /// radius - measured on the engine's slot entity and cached by item id.
        /// The caller composes the world frame (the attach bone) and decides
        /// whether the result is trustworthy by putting the engine's own
        /// contact point through it.
        ///
        /// TEST 238e measured this same AABB and got fat radii and nonsense
        /// distances, because the entity frame it used was parked at the
        /// agent's feet; the shape itself was never the fault. It is only ever
        /// used when the contact validates it, so a batched-mesh oddity falls
        /// back to the hand-to-impact line instead of blocking wrongly.
        /// </summary>
        public static bool TryGetWeaponShape(Agent agent, EquipmentIndex slot,
                                             out Vec3 grip, out Vec3 tip, out float radius)
        {
            grip = Vec3.Zero;
            tip = Vec3.Zero;
            radius = 0f;

            if (_broken || agent == null || slot == EquipmentIndex.None)
                return false;

            try
            {
                MissionWeapon weapon = agent.Equipment[slot];
                if (weapon.IsEmpty)
                    return false;

                WeaponComponentData usage = weapon.CurrentUsageItem;
                if (usage == null || !usage.IsMeleeWeapon)
                    return false;

                string itemId = weapon.Item?.StringId ?? string.Empty;

                string key = "item:" + itemId;
                if (itemId.Length != 0 && _shapes.TryGetValue(key, out WeaponShape cached))
                {
                    if (!cached.Valid)
                        return false;

                    grip = cached.Grip;
                    tip = cached.Tip;
                    radius = cached.Radius;
                    return true;
                }

                var shape = new WeaponShape();
                List<MetaMesh> meshes = ItemMeshes(weapon.Item);

                if (Bounds(meshes, out Vec3 min, out Vec3 max))
                {
                    BladeFromBounds(min, max, usage.WeaponClass.ToString(),
                                    out shape.Grip, out shape.Tip, out shape.Radius,
                                    out Vec3 _, out string _);
                    shape.Valid = true;
                }

                if (itemId.Length != 0)
                    _shapes[key] = shape;

                VrLog.Info(string.Format(CultureInfo.InvariantCulture,
                    "TEST 242 weapon: '{0}' ({1}) measures {2:F3} m from grip to tip and "
                    + "{3:F3} m radius in its item mesh's space; {4}.",
                    itemId.Length == 0 ? "?" : itemId, usage.WeaponClass,
                    (shape.Tip - shape.Grip).Length, shape.Radius,
                    shape.Valid ? "used when the blow's contact validates it" : "unusable"));

                if (!shape.Valid)
                    return false;

                grip = shape.Grip;
                tip = shape.Tip;
                radius = shape.Radius;
                return true;
            }
            catch (Exception ex)
            {
                if (!_enemyShapeWarned)
                {
                    _enemyShapeWarned = true;
                    VrLog.Warn("TEST 239c: measuring an enemy weapon failed once; that blow "
                               + "falls back to the hand-to-impact line. " + ex.Message);
                }

                return false;
            }
        }

        /// <summary>
        /// A bone's frame in WORLD space (moved here from VrPhysicalCombat, TEST
        /// 262, so the enemy-blade fit and its probe can share it without a
        /// second copy). Agent.GetBoneEntitialFrame / Skeleton.GetBoneEntitial-
        /// FrameWithIndex return the bone in the agent ENTITY's own frame -
        /// world = the entity's global frame times the entitial frame, the same
        /// composition VrWeaponHands places the weapon with.
        /// </summary>
        /// <summary>Logged once: a refused bone index is a fixed property of a rig,
        /// so it would otherwise repeat every frame of every mounted fight.</summary>
        private static bool _boneRangeLogged;

        internal static bool TryBoneWorld(Agent agent, sbyte bone, out MatrixFrame world)
        {
            world = MatrixFrame.Identity;

            if (agent == null || bone < 0)
                return false;

            try
            {
                MBAgentVisuals visuals = agent.AgentVisuals;
                Skeleton skeleton = visuals != null ? visuals.GetSkeleton() : null;
                GameEntity entity = visuals != null ? visuals.GetEntity() : null;

                if (skeleton == null || entity == null)
                    return false;

                // THE BOUND, AND IT IS WHAT CRASHED THE GAME TWICE ON 2026-09-29.
                //
                // GetBoneEntitialFrameWithIndex is an unbounded native accessor: it
                // indexes the skeleton's bone array with whatever it is given and
                // dereferences the result. An index past the end reads a pointer out
                // of neighbouring heap and follows it, which lands as
                //
                //   ACCESS VIOLATION at TaleWorlds.Native.dll+0x6FCC23 ... read 0x0
                //
                // with rcx holding the index. The catch below CANNOT save it - the
                // fault is a hardware access violation inside the engine, not a
                // managed exception, so it takes the process down with our handler
                // as the only trace. Both crashes read rcx 1B: bone 27.
                //
                // Why 27 exists at all: the index comes from a BLOW, which names a
                // bone on the rig the blow was authored against. Both crashes were
                // mounted melee, where the agent whose skeleton this asks is not
                // always the rig that numbered the bone - a horse has its own, much
                // shorter one - and an agent dying mid-frame swaps the skeleton under
                // an index that was valid when it was read.
                //
                // So: ask the skeleton how many bones it HAS. sbyte, and MaxBoneCount
                // is 64, so no cast games.
                sbyte bones = skeleton.GetBoneCount();
                if (bones <= 0 || bone >= bones)
                {
                    if (!_boneRangeLogged)
                    {
                        _boneRangeLogged = true;
                        VrLog.Warn($"Bone {bone} was asked of a skeleton that has {bones}; "
                                   + "refused. Unbounded is what this accessor is - it would "
                                   + "have read past the bone array and null-dereferenced "
                                   + "inside the engine, which no try/catch can hold. A blow "
                                   + "names a bone on the rig it was authored against, and "
                                   + "mounted combat asks it of a different one.");
                    }

                    return false;
                }

                world = entity.GetGlobalFrame().TransformToParent(
                    skeleton.SafeGetBoneEntitialFrameWithIndex(bone));
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        // --- TEST 262: the enemy's blade, fitted from the engine's own contacts ---

        /// <summary>
        /// A running per-weapon-class fit of "where a contact lands in the
        /// attach bone's own local space, as a function of how far along the
        /// weapon the engine says it hit" (v ~= o + u*d, d = the engine's own
        /// CollisionDistanceOnWeapon). Built because the mesh-AABB
        /// reconstruction (TryGetWeaponShape) "usually does not validate" for an
        /// enemy: the item's authored mesh space is not necessarily the pose the
        /// engine attaches it to a bone in, and nothing manages that transform
        /// for anyone but the player's own hand (VrSkinnedWeapon). Rather than
        /// guess the transform, it is measured from real engine collisions - the
        /// same discipline as [[bl2vr-decompile-engine-api]]: read or measure,
        /// never assume.
        /// </summary>
        private sealed class EnemyBladeFit
        {
            public int Count;
            public double SumD, SumDD, SumVV;
            public Vec3 SumV;
            public Vec3 SumDV;

            public bool Ready;
            public Vec3 O, U;
            public float Rms;
            public int LastLoggedCount;
        }

        private static readonly Dictionary<WeaponClass, EnemyBladeFit> _enemyFits =
            new Dictionary<WeaponClass, EnemyBladeFit>();

        /// <summary>Samples a weapon class needs before TryGetEnemyBlade trusts
        /// the fit: below this, a hit near the grip and one near the tip are not
        /// yet separated from tracking noise.</summary>
        private const int EnemyFitMinSamples = 20;

        /// <summary>How many new samples between "TEST 262 fit" log lines.</summary>
        private const int EnemyFitLogEvery = 20;

        /// <summary>One real engine melee contact (MeleeHitPatch's probe). Pure
        /// accumulation: the fit itself is only solved on demand, so a battle's
        /// worth of NPC-vs-NPC blows costs a handful of additions each, not a
        /// matrix solve per hit.</summary>
        internal static void AccumulateEnemyBladeSample(WeaponClass weaponClass, Vec3 boneLocalContact,
                                                         float d)
        {
            if (!_enemyFits.TryGetValue(weaponClass, out EnemyBladeFit fit))
            {
                fit = new EnemyBladeFit();
                _enemyFits[weaponClass] = fit;
            }

            fit.Count++;
            fit.SumD += d;
            fit.SumDD += (double)d * d;
            fit.SumVV += boneLocalContact.LengthSquared;
            fit.SumV += boneLocalContact;
            fit.SumDV += boneLocalContact * d;
            fit.Ready = false;
        }

        /// <summary>Ordinary least squares, one axis at a time, from the sums
        /// alone. False when there are not yet enough samples, or the samples do
        /// not vary enough in d to fit a line (near-zero denominator - every hit
        /// landed at the same distance along the weapon, which a real fight does
        /// not do for long).</summary>
        private static bool SolveEnemyBladeFit(EnemyBladeFit fit)
        {
            if (fit.Count < EnemyFitMinSamples)
                return false;

            if (!SolveLine(fit.Count, fit.SumD, fit.SumDD, fit.SumVV, fit.SumV, fit.SumDV,
                           out Vec3 o, out Vec3 u, out float rms))
                return false;

            fit.O = o;
            fit.U = u;
            fit.Rms = rms;
            fit.Ready = true;
            return true;
        }

        /// <summary>
        /// Ordinary least squares, one axis at a time, from the running sums
        /// alone: v ~= o + u*d over n samples. Pure and Agent-free (tested
        /// directly by BannerlordVR.MathTests, unlike the fit it backs, which
        /// needs a live weapon and bone). False on a near-zero denominator -
        /// every sample at the same d, which cannot be separated into a line.
        /// </summary>
        private static bool SolveLine(int count, double sumD, double sumDD, double sumVV,
                                      Vec3 sumV, Vec3 sumDV, out Vec3 o, out Vec3 u, out float rms)
        {
            o = Vec3.Zero;
            u = Vec3.Zero;
            rms = 0f;

            double n = count;
            double denom = n * sumDD - sumD * sumD;
            if (Math.Abs(denom) < 1e-6)
                return false;

            float ux = (float)((n * sumDV.x - sumD * sumV.x) / denom);
            float uy = (float)((n * sumDV.y - sumD * sumV.y) / denom);
            float uz = (float)((n * sumDV.z - sumD * sumV.z) / denom);
            u = new Vec3(ux, uy, uz);

            o = new Vec3(
                (float)((sumV.x - ux * sumD) / n),
                (float)((sumV.y - uy * sumD) / n),
                (float)((sumV.z - uz * sumD) / n));

            double residualSq = sumVV
                - 2.0 * Vec3.DotProduct(o, sumV)
                - 2.0 * Vec3.DotProduct(u, sumDV)
                + n * o.LengthSquared
                + 2.0 * Vec3.DotProduct(o, u) * sumD
                + u.LengthSquared * sumDD;

            rms = (float)Math.Sqrt(Math.Max(0.0, residualSq) / n);
            return true;
        }

        /// <summary>
        /// The enemy's blade for one weapon slot (TEST 262), or false when the
        /// attach bone cannot be read. Segment.Grip/Tip are the fit's o and
        /// o + u*length in the attach bone's OWN local space; World is that
        /// bone's world frame this frame, composed exactly as TryGetShieldForAgent
        /// composes an enemy shield's. A class with no fit yet (see
        /// EnemyFitMinSamples) takes the item's attach frame (TEST 311, FromFrame).
        /// </summary>
        public static bool TryGetEnemyBlade(Agent agent, EquipmentIndex slot, out Segment segment)
        {
            segment = default(Segment);

            if (agent == null || slot == EquipmentIndex.None)
                return false;

            try
            {
                MissionWeapon weapon = agent.Equipment[slot];
                if (weapon.IsEmpty)
                    return false;

                WeaponComponentData usage = weapon.CurrentUsageItem;
                if (usage == null || !usage.IsMeleeWeapon)
                    return false;

                sbyte bone = agent.Monster != null
                    ? agent.Monster.GetBoneToAttachForItemFlags(weapon.Item.ItemFlags)
                    : (sbyte)(-1);

                if (bone < 0 || !TryBoneWorld(agent, bone, out MatrixFrame world))
                    return false;

                segment.Valid = true;
                segment.World = world;
                segment.Radius = EnemyBladeRadius;

                _enemyFits.TryGetValue(usage.WeaponClass, out EnemyBladeFit fit);
                if (fit != null && (fit.Ready || SolveEnemyBladeFit(fit)))
                {
                    segment.Grip = fit.O;
                    segment.Tip = fit.O + fit.U * usage.GetRealWeaponLength();
                    CompareFitToFrame(usage, fit);
                    return true;
                }

                // TEST 311: no fit yet for this class (20 engine contacts) - the
                // item's own attach frame instead, so the first exchanges of a
                // duel are tested blade to blade too.
                FrameBlade(usage.Frame, usage.WeaponLength * 0.01f,
                           out segment.Grip, out segment.Tip);
                segment.FromFrame = true;
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>TEST 311: the blade the engine attaches - the item mesh runs
        /// from its origin along its own up axis, and the item's Frame
        /// (`&lt;Weapon position rotation&gt;`) puts that in the attach bone's space.
        /// The engine's GetRealWeaponLength reads the same axis (Frame.u). Pure,
        /// for the tests.</summary>
        internal static void FrameBlade(MatrixFrame frame, float length, out Vec3 grip, out Vec3 tip)
        {
            grip = frame.origin;
            tip = frame.origin + frame.rotation.u.NormalizedCopy() * length;
        }

        private static readonly HashSet<WeaponClass> _frameCompared = new HashSet<WeaponClass>();

        /// <summary>TEST 311: once per class, how far the fitted blade's axis is
        /// from the item frame's - near 0 says the frame fallback is the same
        /// blade the fit measured.</summary>
        private static void CompareFitToFrame(WeaponComponentData usage, EnemyBladeFit fit)
        {
            if (!_frameCompared.Add(usage.WeaponClass))
                return;

            FrameBlade(usage.Frame, usage.WeaponLength * 0.01f, out Vec3 grip, out Vec3 tip);
            Vec3 frameAxis = (tip - grip).NormalizedCopy();
            float cos = Vec3.DotProduct(fit.U.NormalizedCopy(), frameAxis);
            float deg = (float)(Math.Acos(Math.Max(-1f, Math.Min(1f, cos))) * 180.0 / Math.PI);

            VrLog.Info(string.Format(CultureInfo.InvariantCulture,
                "TEST 311 frame check {0}: the fitted blade is {1:0} deg from the item frame's "
                + "axis, its origin {2:F2} m from the frame's. Near 0 = the frame fallback "
                + "(used before a class has a fit) is the right blade.",
                usage.WeaponClass, deg, (fit.O - grip).Length));
        }

        /// <summary>Logs "TEST 262 fit" every EnemyFitLogEvery new samples, once
        /// the class has enough to fit at all. Called from MeleeHitPatch's probe,
        /// which already gates on combat_probe_enemy_blade.</summary>
        internal static void LogEnemyBladeFitIfDue(WeaponClass weaponClass)
        {
            if (!_enemyFits.TryGetValue(weaponClass, out EnemyBladeFit fit))
                return;

            if (fit.Count - fit.LastLoggedCount < EnemyFitLogEvery)
                return;

            if (!SolveEnemyBladeFit(fit))
                return;

            fit.LastLoggedCount = fit.Count;

            VrLog.Info(string.Format(CultureInfo.InvariantCulture,
                "TEST 262 fit: {0} n={1} o=({2:F3},{3:F3},{4:F3}) u=({5:F3},{6:F3},{7:F3}) "
                + "rms {8:F3} m.", weaponClass, fit.Count, fit.O.x, fit.O.y, fit.O.z,
                fit.U.x, fit.U.y, fit.U.z, fit.Rms));
        }

        /// <summary>The enemy blade radius the fit cannot supply on its own -
        /// the same fallback the classic chord test already used.</summary>
        private static readonly float EnemyBladeRadius =
            VrConfig.Float("combat_block_their_radius", 0.05f);

        private static bool IsShield(WeaponComponentData usage)
        {
            return usage != null && usage.IsShield;
        }

        private static ShieldShape ShapeFor(string key, string label, List<MetaMesh> meshes)
        {
            if (key.Length != 0 && _shields.TryGetValue(key, out ShieldShape cached))
                return cached;

            ShieldShape shape = MeasureShield(label, meshes);

            if (key.Length != 0)
                _shields[key] = shape;

            return shape;
        }

        /// <summary>The item-mesh variant of ShapeFor. The cache is checked
        /// BEFORE the mesh is built: MetaMesh.GetCopy is a native copy, and
        /// building one per block test per frame would leak a mesh a frame.</summary>
        private static ShieldShape ItemShapeFor(string key, string label, ItemObject item)
        {
            if (key.Length != 0 && _shields.TryGetValue(key, out ShieldShape cached))
                return cached;

            ShieldShape shape = MeasureShield(label, ItemMeshes(item));

            if (key.Length != 0)
                _shields[key] = shape;

            return shape;
        }

        /// <summary>
        /// The item's OWN meshes (TEST 242). This is the fix for the NPC item
        /// measurements: the engine's equipment-slot entity on an NPC carries
        /// the batched gear, and the SAME shield measured (1.210,1.282,0.840) m
        /// on one spawn, (1.077,1.419,0.643) on the next and (0.346,1.446,1.181)
        /// on the third. A shield is about half a metre. The item's mesh name is
        /// the mesh the item is authored with, so it measures the item and not
        /// whatever else that agent is wearing.
        /// </summary>
        private static List<MetaMesh> ItemMeshes(ItemObject item)
        {
            var list = new List<MetaMesh>(1);

            if (item == null)
                return list;

            try
            {
                MetaMesh meta = item.WeaponDesign != null
                    ? item.GetCraftedMultiMesh(true)
                    : (!string.IsNullOrEmpty(item.MultiMeshName)
                        ? MetaMesh.GetCopy(item.MultiMeshName, true, true)
                        : null);

                if (meta != null && meta.IsValid)
                    list.Add(meta);
            }
            catch (Exception)
            {
                // A mesh we cannot build is a shape we do not have; the caller
                // falls back to the guard radius or the impact point.
            }

            return list;
        }

        /// <summary>
        /// The guard sphere read out of a shield's AABB: the centre of the box
        /// and half the SMALLER OF ITS TWO LARGEST dimensions.
        ///
        /// It does not try to decide whether the model is a shield - the caller
        /// only ever asks about items whose IsShield is true. That matters,
        /// because the first session measured the player's kite shield as
        /// (0.393, 0.509, 1.012) m: a grip pose can rotate the plate inside its
        /// own entity frame, so no axis is the thickness and a plate test just
        /// refuses a shield that is plainly a shield. Half the middle dimension
        /// stays on the face for any rotation; combat_shield_radius overrides
        /// it when a model disagrees.
        /// </summary>
        private static ShieldShape MeasureShield(string itemId, List<MetaMesh> meshes)
        {
            var shape = new ShieldShape();

            if (meshes == null || !Bounds(meshes, out Vec3 min, out Vec3 max))
                return shape;

            Vec3 size = max - min;
            float big = Math.Max(size.x, Math.Max(size.y, size.z));
            float small = Math.Min(size.x, Math.Min(size.y, size.z));
            float mid = size.x + size.y + size.z - big - small;

            float overridden = VrConfig.Float("combat_shield_radius", 0f);
            shape.Valid = true;
            shape.Centre = (min + max) * 0.5f;
            shape.Radius = overridden > 0f ? overridden : Math.Max(0.05f, mid * 0.5f);

            VrLog.Info(string.Format(CultureInfo.InvariantCulture,
                "TEST 241 shield: '{0}' measures ({1:F3},{2:F3},{3:F3}) m; the guard sphere "
                + "is {4:F3} m at its centre, in the item's own space.",
                itemId.Length == 0 ? "?" : itemId, size.x, size.y, size.z, shape.Radius));

            return shape;
        }

        public static void Reset()
        {
            for (int i = 0; i < Roles; i++)
            {
                _cache[i].Valid = false;
                _cache[i].ItemId = string.Empty;
                _cache[i].Source = UIntPtr.Zero;
                _cache[i].Stamp = 0;
            }

            _shields.Clear();
            _shapes.Clear();
            _plates.Clear();

            // _enemyFits is deliberately NOT cleared here (TEST 262): it is a
            // fit of a WEAPON CLASS's fixed geometry, not per-mission state, and
            // it takes real NPC-vs-NPC blows to accumulate - clearing it on
            // every mission load would mean refitting from zero every battle for
            // no reason the geometry ever changes.
        }
    }
}
