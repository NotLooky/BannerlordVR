using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using TaleWorlds.Core;
using TaleWorlds.Engine;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;

namespace BannerlordVR.VR
{
    /// <summary>
    /// TEST 1120-1124: the parts of a held item that VrSkinnedWeapon's copy never
    /// carried - anything that is not a metamesh or cloth on the slot entity itself.
    ///
    /// 1120 TORCH (2026-11-05 photo: stick and flame apart, neither in the hand).
    /// Its slot entity had 0 metameshes, 0 cloth, 0 children at attach (log
    /// 01:41:54), so nothing was copied and it fell to the entity drive, which the
    /// engine overwrites (0.92 m from the controller). The flame is the item's
    /// prefab (torch_a_wm_only_flame: a particle system 0.36 m up the stick and a
    /// 6 m point light). Now: composite components are taken off like metameshes
    /// and their meshes copied; an item with no mesh anywhere is drawn from its own
    /// MultiMeshName; VrSkinnedWeapon re-attaches when an empty slot entity gets
    /// built; the item's prefab is OUR instance beside the copy; and every particle
    /// system and light left in the engine's slot entity is switched off.
    ///
    /// 1121 SLING: 0 metameshes and 2 child entities (log 01:46:51), nothing
    /// copied. An item drawn only through children has them copied whole
    /// (GameEntity.CopyFrom) beside the copy, and the engine's children stripped
    /// of their meshes. Shields (stuck missiles, TEST 305) and bows / crossbows
    /// (loaded ammo, TEST 269g) keep their own handling.
    ///
    /// 1122 STRING PHYSICS: a copied child with a skeleton (sling_skeleton) is
    /// posed by a Verlet bone tree - the root and bones near it ride the hand, the
    /// rest hang under gravity and swing with it. sling_rope_ends = both holds the
    /// far end at the hand too, so the pouch hangs in a U.
    ///
    /// 1123 LIVE CLOTH: the engine's cloth simulator (a lance's pennon) was parked
    /// off its entity and a rigid copy drawn (TEST 233). It now rides an entity of
    /// ours moved WITHOUT the teleport flag, so the engine's own cloth solver sees
    /// the hand move. The rigid copy stays in Copies for VrBlade, masked off.
    /// weapon_cloth_live = 0 is the old rigid copy.
    ///
    /// 1124 logs, once per item, everything the slot entity carries.
    ///
    /// Pieces are top-level entities placed every tick like the copy (nothing here
    /// re-parents an entity). Engine pieces are restored by walking the live slot
    /// entity again and matching pointers, never through a stale wrapper.
    /// </summary>
    internal static class VrHeldExtras
    {
        private static readonly bool On = VrConfig.Bool("weapon_extras", true);
        internal static readonly bool LiveCloth = VrConfig.Bool("weapon_cloth_live", true);
        private static readonly bool RopeOn = VrConfig.Bool("sling_rope", true);
        private static readonly bool BothEnds = !string.Equals(VrConfig.String("sling_rope_ends", "both"), "one",
                                                               StringComparison.OrdinalIgnoreCase);
        private static readonly float PinM = VrConfig.Float("sling_rope_pin_m", 0.03f);
        private static readonly float Damping = Math.Max(0.5f, Math.Min(1f, VrConfig.Float("sling_rope_damping", 0.985f)));
        private static readonly int Iterations = Math.Max(1, VrConfig.Int("sling_rope_iterations", 8));
        private static readonly float Gravity = VrConfig.Float("sling_rope_gravity", 9.81f);
        // TEST 1612: a flail (flail_skeleton: bn_root -> bn_01 0.728 m -> 8 links of ~6 cm). A bone
        // this far from a held parent is the handle, held rigid; only the links swing, the ball free.
        private static readonly float RigidM = Math.Max(0.05f, VrConfig.Float("flail_rigid_bone_m", 0.15f));
        internal static readonly float BallR = Math.Max(0.01f, VrConfig.Float("flail_ball_r_m", 0.05f));
        // TEST 1618 ("light, moves fast and easy"): 2.6 g swung the ball 1.6x faster than a real one -
        // a quick pendulum reads as a light toy. Weight now comes from the ball alone (one pendulum).
        private static readonly float FlailGravity = Math.Max(0.5f, VrConfig.Float("flail_gravity_scale", 1.3f));
        // TEST 1617: the share of its swing (relative to the hand) the ball keeps after a second.
        private static readonly float FlailKeepPerS = Math.Max(0.01f, Math.Min(1f, VrConfig.Float("flail_keep_per_s", 0.25f)));
        // TEST 1618 ("wiggles while I hold still"): below `flail_still_mps` the swing fades towards
        // `flail_keep_still_per_s` - hand tremor never rings the ball.
        private static readonly float FlailKeepStill = Math.Max(1e-4f, Math.Min(1f, VrConfig.Float("flail_keep_still_per_s", 0.002f)));
        private static readonly float FlailStillMps = Math.Max(0.01f, VrConfig.Float("flail_still_mps", 0.5f));

        private const int Roles = 2;
        private const int MaxChildren = 8;
        private const int MaxDepth = 3;
        private const int MaxTaken = 64;
        private static readonly long Freq = Stopwatch.Frequency;

        /// <summary>One entity of ours drawn beside the copy, at Local in the copy's
        /// mesh frame.</summary>
        private sealed class Piece
        {
            public GameEntity Entity;
            public MatrixFrame Local;
            public Rope Rope;
            public string Label;
            public bool Child;
        }

        private sealed class Set
        {
            public UIntPtr Source;
            public string Item = string.Empty;
            public bool OwnsChildren;
            public readonly HashSet<UIntPtr> OurSkeletons = new HashSet<UIntPtr>();
            public readonly List<Piece> Pieces = new List<Piece>();

            // Taken off the engine's slot entity tree: (owner entity, component).
            public readonly List<KeyValuePair<UIntPtr, GameEntityComponent>> Taken =
                new List<KeyValuePair<UIntPtr, GameEntityComponent>>();
            public readonly List<KeyValuePair<UIntPtr, GameEntityComponent>> SkelTaken =
                new List<KeyValuePair<UIntPtr, GameEntityComponent>>();
            public readonly Dictionary<UIntPtr, VisibilityMaskFlags> Masked = new Dictionary<UIntPtr, VisibilityMaskFlags>();
            public readonly HashSet<UIntPtr> Fx = new HashSet<UIntPtr>();
            public readonly HashSet<UIntPtr> Lights = new HashSet<UIntPtr>();
            public readonly List<GameEntityComponent> Held = new List<GameEntityComponent>();   // wrappers kept alive

            public GameEntity Cloth;
            public readonly List<ClothSimulatorComponent> Live = new List<ClothSimulatorComponent>();
            public readonly List<MetaMesh> Rigid = new List<MetaMesh>();
            public MatrixFrame ClothInv = MatrixFrame.Identity;

            public bool Placed;
            public long ClothBoxAt;
            public Vec3 Last;
            public long LastTick, NextStrip;
            public bool Full;

            // TEST 1612: a flail's handle (in the copy entity's space) and ball (world).
            public bool HaveFlail;
            public Vec3 FlailGrip, FlailTop, FlailBall;
            // TEST 1622: the handle as its mesh draws it (copy mesh frame), fitted once.
            public bool HandleTried;
            public Vec3 HandleA, HandleB;
            public float HandleR;
        }

        /// <summary>TEST 1622: the flail's handle line in the copy's MESH frame (the frame the
        /// per-weapon pose is), from its own vertices when they could be fitted, else the bones.</summary>
        internal static bool FlailHandleMesh(int role, out Vec3 a, out Vec3 b, out float radius)
        {
            Set s = role >= 0 && role < Roles ? _set[role] : null;
            a = b = Vec3.Zero;
            radius = 0f;
            if (s == null || !s.HaveFlail || !s.HandleTried)
                return false;
            a = s.HandleA;
            b = s.HandleB;
            radius = s.HandleR;   // 0 = not measured
            return true;
        }

        /// <summary>TEST 1612: the held flail in this hand - its handle from the grip
        /// to where the chain starts (in the copy entity's space, the frame
        /// VrSkinnedWeapon places at `world`) and its ball where the chain swung it.</summary>
        internal static bool Flail(int role, out Vec3 grip, out Vec3 top, out Vec3 ball)
        {
            Set s = _set[role];
            grip = top = ball = Vec3.Zero;
            if (s == null || !s.HaveFlail)
                return false;
            grip = s.FlailGrip;
            top = s.FlailTop;
            ball = s.FlailBall;
            return true;
        }

        private static readonly Set[] _set = new Set[Roles];
        private static readonly HashSet<string> _dumped = new HashSet<string>(StringComparer.Ordinal);

        internal static bool Has(int role) => _set[role] != null && (_set[role].Pieces.Count > 0 || _set[role].Cloth != null);

        internal static bool OwnsChildren(int role) => _set[role] != null && _set[role].OwnsChildren;

        /// <summary>Copied children draw the item itself (the sling); a prefab alone
        /// is only its effects, so the item's own mesh is still needed.</summary>
        internal static bool DrawsItem(int role) => _set[role] != null && _set[role].Pieces.Exists(p => p.Child);

        /// <summary>Signature of what the engine's slot entity carries - a change
        /// on an empty one means the engine finished building it.</summary>
        internal static int Signature(WeakGameEntity e) =>
            e.MultiMeshComponentCount + 8 * e.GetComponentCount(GameEntity.ComponentType.CompositeComponent)
            + 64 * e.ClothSimulatorComponentCount + 512 * e.ChildCount;

        /// <summary>
        /// Called from VrSkinnedWeapon.Attach once its metamesh and cloth copies are
        /// made. Copies the composites' meshes through addCopy and takes the
        /// composites off; copies children for a children-only item; makes the
        /// item's prefab; switches the engine's effects off. Returns pieces added.
        /// </summary>
        internal static int Attach(int role, WeakGameEntity source, Scene scene, ItemObject item,
                                   bool ownEntityMeshes, bool shieldOrRanged, Func<MetaMesh, bool> addCopy,
                                   string label)
        {
            _set[role] = null;
            if (!On || scene == null)
                return 0;

            var s = new Set { Source = source.Pointer, Item = item?.StringId ?? string.Empty };
            _set[role] = s;

            Dump(source, item, label);

            // Composites: their meshes become ordinary copies; the composite itself
            // (with any prefab it carries) comes off the engine's entity.
            int composites = source.GetComponentCount(GameEntity.ComponentType.CompositeComponent);
            var comps = new List<GameEntityComponent>();
            for (int i = 0; i < composites && i < MaxChildren; i++)
            {
                GameEntityComponent c = source.GetComponentAtIndex(i, GameEntity.ComponentType.CompositeComponent);
                if (c != null)
                    comps.Add(c);
            }

            int copied = 0;
            foreach (GameEntityComponent c in comps)
            {
                MetaMesh meta = c.GetFirstMetaMesh();
                if (meta != null && addCopy(meta))
                    copied++;
                source.RemoveComponent(c);
                s.Taken.Add(new KeyValuePair<UIntPtr, GameEntityComponent>(source.Pointer, c));
                s.Held.Add(c);
            }

            string prefab = item?.PrefabName;
            bool hasPrefab = !string.IsNullOrEmpty(prefab) && GameEntity.PrefabExists(prefab);

            // A children-only item (the sling): its children ARE the item. Ones
            // with a prefab are replaced by our instance instead.
            s.OwnsChildren = !ownEntityMeshes && comps.Count == 0 && !shieldOrRanged && source.ChildCount > 0;
            // TEST 1126: a sling is drawn by VrSling - the engine's children (the sling
            // and its loaded stone) are only hidden; an empty entity keeps the hold.
            if (s.OwnsChildren && VrSling.Draws(item))
            {
                s.Pieces.Add(new Piece
                {
                    Entity = GameEntity.CreateEmptyDynamic(scene, false), Local = MatrixFrame.Identity,
                    Label = "sling (VrSling draws it)", Child = true,
                });
            }
            else if (s.OwnsChildren && !hasPrefab)
            {
                int kids = source.ChildCount;
                for (int k = 0; k < kids && k < MaxChildren; k++)
                {
                    WeakGameEntity child = source.SafeGetChild(k);
                    if (!child.IsValid || !Visual(child, 1))
                        continue;

                    GameEntity copy = Rebuild(scene, child, out bool skinned);
                    if (copy == null)
                        continue;

                    // A skinned child (the sling) is placed by the engine in the agent's
                    // space (local (0.05, 0.43, 1.79) on the slot entity, TEST 1124):
                    // ours hangs from the grip itself.
                    var piece = new Piece
                    {
                        Entity = copy, Local = skinned ? MatrixFrame.Identity : child.GetLocalFrame(),
                        Label = "child '" + child.Name + "'", Child = true,
                    };
                    Skeleton sk = copy.Skeleton;
                    if (sk != null)
                        s.OurSkeletons.Add(sk.Pointer);
                    if (RopeOn && sk != null)
                    {
                        piece.Rope = Rope.Build(sk, label + " " + piece.Label);
                        if (piece.Rope != null)
                            VrLog.Info("TEST 1122 " + label + ": " + piece.Rope.Describe);
                        // TEST 1612: held like a mace - the handle's grip end in the fist,
                        // the handle up the weapon's z (the haft axis, TEST 460). The engine
                        // left the child 0.59 m off the slot entity (its hip-holster place).
                        if (skinned && piece.Rope != null && piece.Rope.Handle(out Vec3 grip, out Vec3 top))
                        {
                            piece.Local = AlignHandle(grip, top);
                            VrLog.Info("TEST 1612 " + label + ": flail handle " + F((top - grip).Length) + " m, grip end at ("
                                       + F(grip.x) + ", " + F(grip.y) + ", " + F(grip.z) + ") in its skeleton - placed in the fist "
                                       + "like a mace, the handle up the haft; the chain swings, the ball hits.");
                        }
                    }
                    s.Pieces.Add(piece);
                    VrLog.Info("TEST 1121 " + label + ": copied " + piece.Label + " (" + copy.MultiMeshComponentCount
                               + " metamesh, skeleton " + (sk != null ? "'" + sk.GetName() + "' " + sk.GetBoneCount() + " bones" : "none")
                               + ") beside the copy.");
                }
            }

            if (hasPrefab)
            {
                GameEntity fx = GameEntity.Instantiate(scene, prefab, false, false);
                if (fx != null)
                {
                    s.Pieces.Add(new Piece { Entity = fx, Local = MatrixFrame.Identity, Label = "prefab '" + prefab + "'" });
                    VrLog.Info("TEST 1120 " + label + ": '" + s.Item + "' carries prefab '" + prefab
                               + "'; ours is drawn with the copy, the engine's effects are switched off.");
                }
            }

            Strip(s, source, 0);

            if (comps.Count > 0 || s.Pieces.Count > 0)
                VrLog.Info("TEST 1120 " + label + ": " + comps.Count + " composite(s) taken off (" + copied
                           + " mesh(es) copied), " + s.Pieces.Count + " piece(s) of ours, "
                           + s.Fx.Count + " engine particle system(s) and " + s.Lights.Count + " light(s) off, "
                           + (s.Taken.Count - comps.Count + s.SkelTaken.Count) + " child mesh(es) taken off.");
            return s.Pieces.Count;
        }

        /// <summary>
        /// TEST 1123d: live cloth on an entity of ours. Hand-built cloth entities
        /// never drew (1123: the engine's simulator moved over; 1123b/c: a cloth mesh
        /// on a simple skeleton - box 0 m, invisible). This one is built by the
        /// engine itself from the held weapon (GameEntityExtensions.Instantiate, the
        /// path a dropped weapon takes), so its cloth is the vanilla one. Its rigid
        /// metameshes come off - our copy already draws those. The rigid cloth copy
        /// stays visible until the live entity really has a box (Tick), so the
        /// weapon is never invisible while it starts.
        /// </summary>
        internal static void AdoptCloth(int role, List<ClothSimulatorComponent> cloths, Scene scene,
                                        List<MetaMesh> rigidCopies, MissionWeapon weapon, string label)
        {
            Set s = _set[role];
            if (!On || !LiveCloth || s == null || scene == null || cloths.Count == 0 || weapon.IsEmpty)
            {
                DropPending();
                return;
            }

            // TEST 1123f: a caught flight's cloth comes back as it is - no reset to rest.
            if (_pending != null && ReferenceEquals(_pendingMission, Mission.Current) && _pendingItem == s.Item)
            {
                GameEntity back = _pending;
                _pending = null;
                for (int i = 0; i < back.ClothSimulatorComponentCount && i < MaxChildren; i++)
                    if (back.GetClothSimulator(i) is ClothSimulatorComponent c)
                        s.Live.Add(c);
                s.Cloth = back;
                s.Rigid.AddRange(rigidCopies);
                s.ClothBoxAt = -1;
                s.Placed = true;                       // not a teleport: Tick moves it on from here
                s.Last = back.GlobalPosition;
                foreach (MetaMesh copy in rigidCopies)
                    copy.SetVisibilityMask(0);
                VrLog.Info("TEST 1123f " + label + ": the caught '" + s.Item + "' keeps its moving cloth.");
                return;
            }
            DropPending();

            GameEntity entity = GameEntityExtensions.Instantiate(scene, weapon, false, false);
            if (entity == null)
            {
                VrLog.Info("TEST 1123d " + label + ": the engine built no entity for '" + s.Item + "'; the rigid copy stays.");
                return;
            }

            int metas = entity.MultiMeshComponentCount;
            for (int m = metas - 1; m >= 0; m--)
                if (entity.GetMetaMesh(m) is MetaMesh meta)
                    entity.RemoveMultiMesh(meta);

            for (int i = 0; i < entity.ClothSimulatorComponentCount && i < MaxChildren; i++)
                if (entity.GetClothSimulator(i) is ClothSimulatorComponent c)
                    s.Live.Add(c);

            if (s.Live.Count == 0)
            {
                entity.Remove(79);
                VrLog.Info("TEST 1123d " + label + ": the engine's entity for '" + s.Item + "' has no cloth simulator ("
                           + metas + " metamesh(es), " + entity.ChildCount + " child); the rigid copy stays.");
                return;
            }

            entity.SetVisibilityExcludeParents(true);
            s.Cloth = entity;
            s.Rigid.AddRange(rigidCopies);
            s.ClothBoxAt = Stopwatch.GetTimestamp() + Freq;

            VrLog.Info("TEST 1123d " + label + ": the engine built '" + s.Item + "' with " + s.Live.Count
                       + " cloth simulator(s) (" + metas + " rigid metamesh(es) taken off it), following the hand "
                       + "without the teleport flag. weapon_cloth_live = 0 keeps the rigid copy.");
        }

        /// <summary>Every tick a hold is driven, after the copy's entity is placed at
        /// `world`; `meshFrame` is the per-weapon pose its meshes sit at.</summary>
        internal static void Tick(int role, MatrixFrame world, MatrixFrame meshFrame, WeakGameEntity source)
        {
            Set s = _set[role];
            if (s == null)
                return;

            long now = Stopwatch.GetTimestamp();
            // ponytail: an unclaimed caught cloth goes after 2 s, checked only while something is held.
            if (_pending != null && now - _pendingAt > 2 * Freq)
                DropPending();
            float dt = s.LastTick == 0 ? 1f / 90f : (now - s.LastTick) / (float)Freq;
            s.LastTick = now;

            MatrixFrame mesh = world.TransformToParent(meshFrame);
            // A respawn or a long hitch is a teleport: cloth and particles would
            // otherwise streak from the old spot.
            bool jump = !s.Placed || dt > 0.25f || (mesh.origin - s.Last).Length > 2f;
            s.Last = mesh.origin;

            foreach (Piece piece in s.Pieces)
            {
                MatrixFrame at = mesh.TransformToParent(piece.Local);
                piece.Entity.SetGlobalFrame(in at, jump);
                piece.Rope?.Tick(at, dt, jump);
                if (piece.Rope != null && piece.Rope.HasBall && piece.Rope.Handle(out Vec3 grip, out Vec3 top))
                {
                    if (!s.HandleTried)
                    {
                        s.HandleTried = true;
                        FitHandle(s, piece, grip, top);
                    }
                    s.FlailGrip = meshFrame.TransformToParent(s.HandleA);
                    s.FlailTop = meshFrame.TransformToParent(s.HandleB);
                    s.FlailBall = piece.Rope.BallWorld;
                    s.HaveFlail = true;
                }
            }

            if (s.Cloth != null)
            {
                MatrixFrame at = mesh.TransformToParent(s.ClothInv);
                s.Cloth.SetGlobalFrame(in at, jump);
                if (jump)
                    foreach (ClothSimulatorComponent cloth in s.Live)
                        cloth.SetResetRequired();

                // TEST 1123d: the rigid copy hides only once the live cloth has a
                // box at the hand; a second without one and the live entity goes.
                if (s.ClothBoxAt > 0)
                {
                    s.Cloth.RecomputeBoundingBox();
                    Vec3 lo = s.Cloth.GlobalBoxMin, hi = s.Cloth.GlobalBoxMax;
                    float across = (hi - lo).Length;
                    float off = ((lo + hi) * 0.5f - at.origin).Length;
                    bool drawn = across > 0.05f && off < 3f;
                    if (drawn || now >= s.ClothBoxAt)
                    {
                        s.ClothBoxAt = -1;
                        VrLog.Info("TEST 1123d '" + s.Item + "': live cloth box " + F(across) + " m across, centre "
                                   + F(off) + " m from the grip"
                                   + (drawn ? " - live cloth drawn, rigid copy hidden." : " after 1 s - the rigid copy stays."));
                        if (drawn)
                        {
                            foreach (MetaMesh copy in s.Rigid)
                                copy.SetVisibilityMask(0);
                        }
                        else
                        {
                            s.Cloth.Remove(79);
                            s.Cloth = null;
                            s.Live.Clear();
                        }
                    }
                }
            }

            s.Placed = true;

            // The engine may build or re-add pieces after attach (a reload, a late
            // prefab) - stripped again twice a second.
            if (now >= s.NextStrip && source.IsValid && source.Pointer == s.Source)
            {
                s.NextStrip = now + Freq / 2;
                Strip(s, source, 0);
            }
        }

        /// <summary>TEST 1123e: a let-go weapon's live cloth leaves with its flight
        /// (VrThrow) instead of going with the hold, so it keeps moving until the
        /// weapon is home. Null while the rigid copy is still the one drawn;
        /// `rigid` is the rigid cloth copies the flight must keep hidden.</summary>
        internal static GameEntity TakeCloth(int role, out List<MetaMesh> rigid)
        {
            rigid = null;
            Set s = _set[role];
            if (s?.Cloth == null || s.ClothBoxAt > 0)
                return null;

            GameEntity cloth = s.Cloth;
            rigid = new List<MetaMesh>(s.Rigid);
            s.Cloth = null;
            s.Live.Clear();
            return cloth;
        }

        private static GameEntity _pending;
        private static string _pendingItem;
        private static Mission _pendingMission;
        private static long _pendingAt;

        /// <summary>TEST 1123f: a caught flight's live cloth, waiting for the hold
        /// AdoptCloth makes for it on the wield.</summary>
        internal static void ReturnCloth(GameEntity cloth, string itemId)
        {
            DropPending();
            _pending = cloth;
            _pendingItem = itemId;
            _pendingMission = Mission.Current;
            _pendingAt = Stopwatch.GetTimestamp();
        }

        private static void DropPending()
        {
            if (_pending != null && ReferenceEquals(_pendingMission, Mission.Current))
                _pending.Remove(79);
            _pending = null;
        }

        internal static void SetShown(int role, bool shown)
        {
            Set s = _set[role];
            if (s == null)
                return;

            foreach (Piece piece in s.Pieces)
                piece.Entity.SetVisibilityExcludeParents(shown);
            s.Cloth?.SetVisibilityExcludeParents(shown);
        }

        /// <summary>
        /// Drops our pieces and takes the live cloth back off our entity (before
        /// VrSkinnedWeapon re-adds it to the engine's). `source` is the slot's entity
        /// now, or invalid; the engine's pieces go back only when it is still the
        /// entity they were taken from.
        /// </summary>
        internal static void Detach(int role, bool live, WeakGameEntity source)
        {
            Set s = _set[role];
            _set[role] = null;
            if (s == null || !live)
                return;

            try
            {
                s.Cloth?.Remove(79);

                foreach (Piece piece in s.Pieces)
                    piece.Entity.Remove(79);

                if (source.IsValid && source.Pointer == s.Source)
                    Restore(s, source, 0);
            }
            catch (Exception ex)
            {
                VrLog.Error("TEST 1120: putting the held item's extra pieces back failed.", ex);
            }
        }

        /// <summary>The scene is gone: everything of ours went with it.</summary>
        internal static void Reset()
        {
            _set[0] = _set[1] = null;
            _pending = null;
        }

        /// <summary>
        /// TEST 1121b: an entity of ours built from a child's parts. GameEntity.CopyFrom
        /// of the sling's skeleton child CRASHED the game (2026-11-05: access violation
        /// in TaleWorlds.Native+0x35BA45, a null write, on equipping the sling) - it is
        /// a skeleton the engine animates. Instead: an empty entity, a simple skeleton
        /// of the same model (GameEntityExtensions.CreateSimpleSkeleton - no animation,
        /// ours to pose), and copies of the child's meshes. Null when nothing to draw.
        /// </summary>
        private static GameEntity Rebuild(Scene scene, WeakGameEntity child, out bool skinned)
        {
            skinned = false;
            var copies = new List<MetaMesh>();
            Skeleton theirs = child.Skeleton;
            if (theirs != null)
                for (int i = 0; i < theirs.GetComponentCount(GameEntity.ComponentType.MetaMesh) && i < MaxChildren; i++)
                    if (theirs.GetComponentAtIndex(GameEntity.ComponentType.MetaMesh, i) is MetaMesh m)
                        copies.Add(m.CreateCopy());
            int onSkeleton = copies.Count;
            for (int i = 0; i < child.MultiMeshComponentCount && i < MaxChildren; i++)
                copies.Add(child.GetMetaMesh(i)?.CreateCopy());
            copies.RemoveAll(c => c == null);
            if (copies.Count == 0)
                return null;

            var e = GameEntity.CreateEmptyDynamic(scene, false);
            string model = theirs?.GetName();
            if (onSkeleton > 0 && !string.IsNullOrEmpty(model) && Skeleton.SkeletonModelExist(model))
            {
                e.CreateSimpleSkeleton(model);
                skinned = e.Skeleton != null;
            }

            for (int i = 0; i < copies.Count; i++)
            {
                MetaMesh c = copies[i];
                for (int m = 0; m < c.MeshCount && m < MaxChildren; m++)
                {
                    Mesh mesh = c.SafeGetMeshAtIndex(m);
                    if (mesh != null && mesh.VisibilityMask == 0)
                        mesh.SetVisibilityMask((VisibilityMaskFlags)33);
                }
                VrSkinnedWeapon.Opaque(c);
                if (skinned && i < onSkeleton)
                    e.AddMultiMeshToSkeleton(c);
                else
                    e.AddMultiMesh(c, true);
            }

            e.SetVisibilityExcludeParents(true);
            return e;
        }

        private static bool Visual(WeakGameEntity e, int depth)
        {
            if (e.MultiMeshComponentCount > 0 || e.ClothSimulatorComponentCount > 0 || e.Skeleton != null
                || e.GetComponentCount(GameEntity.ComponentType.CompositeComponent) > 0)
                return true;

            if (depth >= MaxDepth)
                return false;

            int kids = e.ChildCount;
            for (int k = 0; k < kids && k < MaxChildren; k++)
                if (Visual(e.SafeGetChild(k), depth + 1))
                    return true;
            return false;
        }

        /// <summary>Particles and lights off anywhere in the slot entity's tree;
        /// meshes, composites and cloth off its children when the children are ours.</summary>
        private static void Strip(Set s, WeakGameEntity e, int depth)
        {
            int ps = e.GetComponentCount(GameEntity.ComponentType.ParticleSystemInstanced);
            for (int i = 0; i < ps && i < MaxTaken; i++)
            {
                if (e.GetComponentAtIndex(i, GameEntity.ComponentType.ParticleSystemInstanced) is ParticleSystem p
                    && s.Fx.Add(p.Pointer))
                {
                    p.SetEnable(false);
                    s.Held.Add(p);
                }
            }

            Light light = e.GetLight();
            if (light != null && light.IsValid && s.Lights.Add(light.Pointer))
            {
                light.SetVisibility(false);
                s.Held.Add(light);
            }

            if (depth > 0 && s.OwnsChildren && !s.Full)
            {
                for (int m = e.MultiMeshComponentCount - 1; m >= 0; m--)
                {
                    MetaMesh meta = e.GetMetaMesh(m);
                    if (meta == null)
                        continue;
                    e.RemoveMultiMesh(meta);
                    Take(s, s.Taken, e.Pointer, meta);
                }

                foreach (GameEntity.ComponentType type in new[]
                         { GameEntity.ComponentType.CompositeComponent, GameEntity.ComponentType.ClothSimulator })
                {
                    for (int c = e.GetComponentCount(type) - 1; c >= 0; c--)
                    {
                        GameEntityComponent comp = e.GetComponentAtIndex(c, type);
                        if (comp == null)
                            continue;
                        e.RemoveComponent(comp);
                        Take(s, s.Taken, e.Pointer, comp);
                    }
                }

                Skeleton sk = e.Skeleton;
                if (sk != null && !s.OurSkeletons.Contains(sk.Pointer))
                {
                    // The engine's own call for it (an unequip), not Skeleton.RemoveComponent.
                    for (int c = sk.GetComponentCount(GameEntity.ComponentType.MetaMesh) - 1; c >= 0; c--)
                    {
                        if (!(sk.GetComponentAtIndex(GameEntity.ComponentType.MetaMesh, c) is MetaMesh meta))
                            continue;
                        e.RemoveMultiMeshFromSkeleton(meta);
                        Take(s, s.SkelTaken, e.Pointer, meta);
                    }

                    // Skinned meshes added straight to the skeleton are not
                    // components; masked (rewritten masks are re-masked here).
                    foreach (Mesh mesh in sk.GetAllMeshes())
                    {
                        if (mesh == null || mesh.VisibilityMask == 0)
                            continue;
                        if (!s.Masked.ContainsKey(mesh.Pointer))
                            s.Masked[mesh.Pointer] = mesh.VisibilityMask;
                        mesh.SetVisibilityMask(0);
                    }
                }
            }

            if (depth >= MaxDepth)
                return;

            int kids = e.ChildCount;
            for (int k = 0; k < kids && k < MaxChildren; k++)
            {
                WeakGameEntity child = e.SafeGetChild(k);
                if (child.IsValid)
                    Strip(s, child, depth + 1);
            }
        }

        private static void Take(Set s, List<KeyValuePair<UIntPtr, GameEntityComponent>> list, UIntPtr owner,
                                 GameEntityComponent comp)
        {
            list.Add(new KeyValuePair<UIntPtr, GameEntityComponent>(owner, comp));
            s.Held.Add(comp);
            // ponytail: an engine that re-adds new pieces forever would grow this
            // list; past MaxTaken we stop taking and say so.
            if (s.Taken.Count + s.SkelTaken.Count >= MaxTaken && !s.Full)
            {
                s.Full = true;
                VrLog.Warn("TEST 1121: the engine keeps re-adding pieces to '" + s.Item + "''s children ("
                           + MaxTaken + " taken); no more are taken off this hold.");
            }
        }

        private static void Restore(Set s, WeakGameEntity e, int depth)
        {
            int ps = e.GetComponentCount(GameEntity.ComponentType.ParticleSystemInstanced);
            for (int i = 0; i < ps && i < MaxTaken; i++)
                if (e.GetComponentAtIndex(i, GameEntity.ComponentType.ParticleSystemInstanced) is ParticleSystem p
                    && s.Fx.Contains(p.Pointer))
                    p.SetEnable(true);

            Light light = e.GetLight();
            if (light != null && light.IsValid && s.Lights.Contains(light.Pointer))
                light.SetVisibility(true);

            foreach (KeyValuePair<UIntPtr, GameEntityComponent> taken in s.Taken)
            {
                if (taken.Key != e.Pointer)
                    continue;
                if (taken.Value is MetaMesh meta)
                    e.AddMultiMesh(meta, true);
                else
                    e.AddComponent(taken.Value);
            }

            Skeleton sk = e.Skeleton;
            if (sk != null)
            {
                foreach (KeyValuePair<UIntPtr, GameEntityComponent> taken in s.SkelTaken)
                    if (taken.Key == e.Pointer && taken.Value is MetaMesh meta)
                        e.AddMultiMeshToSkeleton(meta);

                foreach (Mesh mesh in sk.GetAllMeshes())
                    if (mesh != null && s.Masked.TryGetValue(mesh.Pointer, out VisibilityMaskFlags mask))
                        mesh.SetVisibilityMask(mask);
            }

            if (depth >= MaxDepth)
                return;

            int kids = e.ChildCount;
            for (int k = 0; k < kids && k < MaxChildren; k++)
            {
                WeakGameEntity child = e.SafeGetChild(k);
                if (child.IsValid)
                    Restore(s, child, depth + 1);
            }
        }

        /// <summary>TEST 1124: once per item, what its slot entity carries.</summary>
        private static void Dump(WeakGameEntity source, ItemObject item, string label)
        {
            string id = item?.StringId ?? "?";
            if (!_dumped.Add(id))
                return;

            var sb = new StringBuilder();
            Describe(sb, source, 0);
            VrLog.Info("TEST 1124 " + label + " '" + id + "' (mesh '" + item?.MultiMeshName + "', prefab '"
                       + item?.PrefabName + "'): " + sb);
        }

        private static void Describe(StringBuilder sb, WeakGameEntity e, int depth)
        {
            Skeleton sk = e.Skeleton;
            sb.Append('[').Append(depth).Append("] '").Append(e.Name).Append("' metas ").Append(e.MultiMeshComponentCount)
              .Append(", composite ").Append(e.GetComponentCount(GameEntity.ComponentType.CompositeComponent))
              .Append(", cloth ").Append(e.ClothSimulatorComponentCount)
              .Append(", particles ").Append(e.GetComponentCount(GameEntity.ComponentType.ParticleSystemInstanced))
              .Append(", light ").Append(e.GetLight() != null ? "yes" : "no");
            if (sk != null)
                sb.Append(", skeleton '").Append(sk.GetName()).Append("' ").Append(sk.GetBoneCount()).Append(" bones ")
                  .Append(sk.GetComponentCount(GameEntity.ComponentType.MetaMesh)).Append(" metas");
            for (int m = 0; m < e.MultiMeshComponentCount && m < 4; m++)
                sb.Append(" '").Append(e.GetMetaMesh(m)?.GetName()).Append('\'');
            MatrixFrame local = e.GetLocalFrame();
            sb.Append(" at (").Append(F(local.origin.x)).Append(", ").Append(F(local.origin.y)).Append(", ")
              .Append(F(local.origin.z)).Append(')');

            int kids = e.ChildCount;
            sb.Append(", ").Append(kids).Append(" child; ");
            if (depth >= MaxDepth)
                return;
            for (int k = 0; k < kids && k < MaxChildren; k++)
                Describe(sb, e.SafeGetChild(k), depth + 1);
        }

        private static string F(float v) => v.ToString("0.000", CultureInfo.InvariantCulture);

        /// <summary>
        /// TEST 1122: a skeleton's bones as a Verlet tree. Pinned bones ride the
        /// entity at their rest pose; free ones hang at their rest distance from
        /// their parent; each bone turns from its rest pose by the shortest arc that
        /// points it at its first child (a leaf takes its parent's turn).
        /// </summary>
        private sealed class Rope
        {
            private readonly Skeleton _sk;
            private readonly int _n, _root, _far, _ball;
            private readonly sbyte[] _parent;
            private readonly int[] _child, _order;
            private readonly MatrixFrame[] _rest;
            private readonly float[] _len;
            private int _anchor = -1;               // TEST 1618: the held bone the ball's rope hangs from
            private int[] _links;                   // free bones anchor -> ball, ball last
            private float[] _at;                    // each one's share of the rope length
            private float _ropeLen;
            private float _gravity = Gravity;
            private readonly bool[] _pinned;
            private readonly Vec3[] _p, _prev, _axis;
            private readonly Vec3[] _pinPrev;       // TEST 1615: held bones last tick, for the substeps
            private int _pivot = -1;                // TEST 1615: the held bone the chain hangs from (the ring)
            private bool _pinsKnown;
            private readonly float[] _cos, _sin;
            private readonly string _label;
            private MatrixFrame _wrote;
            private bool _haveWrote;
            private int _held, _checked;
            private float _offSum;
            private long _logAt;
            internal string Describe;

            private Rope(Skeleton sk, int n, string label)
            {
                _sk = sk;
                _n = n;
                _label = label;
                _parent = new sbyte[n];
                _child = new int[n];
                _order = new int[n];
                _rest = new MatrixFrame[n];
                _len = new float[n];
                _pinned = new bool[n];
                _p = new Vec3[n];
                _prev = new Vec3[n];
                _pinPrev = new Vec3[n];
                _axis = new Vec3[n];
                _cos = new float[n];
                _sin = new float[n];
                _root = -1;
                _far = -1;
                _ball = -1;
                // TEST 1612: only a sling holds its far end too (the U of its cords).
                bool sling = (sk.GetName() ?? "").IndexOf("sling", StringComparison.OrdinalIgnoreCase) >= 0;

                // TEST 1126: GetBoneEntitialRestFrame(b) read every sling bone at one
                // point (rest lengths 0.000). Without the bone mapping first, then the
                // skeleton's current pose; Spread says which had any length.
                for (sbyte b = 0; b < n; b++)
                {
                    _parent[b] = sk.GetParentBoneIndex(b);
                    _rest[b] = sk.SafeGetBoneEntitialRestFrame(b, false);
                    _child[b] = -1;
                }
                if (Spread(_rest) < 0.01f)
                    for (sbyte b = 0; b < n; b++)
                        _rest[b] = sk.SafeGetBoneEntitialFrameWithIndex(b);

                for (int b = n - 1; b >= 0; b--)
                    if (_parent[b] >= 0 && _parent[b] < n)
                        _child[_parent[b]] = b;      // the lowest-index child wins
                    else if (_root < 0 || b < _root)
                        _root = b;
                if (_root < 0)
                    _root = 0;

                int at = 0;
                var queue = new Queue<int>();
                for (int b = 0; b < n; b++)
                    if (_parent[b] < 0 || _parent[b] >= n)
                        queue.Enqueue(b);
                while (queue.Count > 0 && at < n)
                {
                    int b = queue.Dequeue();
                    _order[at++] = b;
                    for (int c = 0; c < n; c++)
                        if (_parent[c] == b)
                            queue.Enqueue(c);
                }

                Vec3 root = _rest[_root].origin;
                float[] chain = new float[n];
                for (int i = 0; i < at; i++)
                {
                    int b = _order[i];
                    int pa = _parent[b];
                    bool top = pa < 0 || pa >= n;
                    _len[b] = top ? 0f : (_rest[b].origin - _rest[pa].origin).Length;
                    chain[b] = top ? 0f : chain[pa] + _len[b];
                    _pinned[b] = top || (_rest[b].origin - root).Length < PinM
                                 || (!sling && _pinned[pa] && _len[b] > RigidM);
                }

                int far = -1;
                for (int b = 0; b < n; b++)
                    if (_child[b] < 0 && !_pinned[b] && (far < 0 || chain[b] > chain[far]))
                        far = b;
                if (sling && BothEnds && far >= 0 && chain[far] > 4f * PinM)
                {
                    _far = far;
                    _pinned[far] = true;
                }
                else if (!sling && far >= 0)
                {
                    _ball = far;
                    _gravity = Gravity * FlailGravity;
                }
                if (_ball >= 0)
                {
                    var links = new List<int>();
                    int up = _ball;
                    while (up >= 0 && up < n && !_pinned[up])
                    {
                        links.Insert(0, up);
                        up = _parent[up];
                    }
                    _anchor = up >= 0 && up < n ? up : _root;
                    if (_anchor != _root)
                        _pivot = _anchor;
                    _links = links.ToArray();
                    _at = new float[_links.Length];
                    foreach (int b in _links)
                        _ropeLen += _len[b];
                    float run = 0f;
                    for (int i = 0; i < _links.Length; i++)
                    {
                        run += _len[_links[i]];
                        _at[i] = _ropeLen > 1e-5f ? run / _ropeLen : 1f;
                    }
                }

                int pinned = 0;
                var names = new StringBuilder();
                for (sbyte b = 0; b < n; b++)
                {
                    if (_pinned[b])
                        pinned++;
                    names.Append(b == 0 ? "" : ", ").Append(b).Append(':').Append(sk.SafeGetBoneName(b))
                         .Append('<').Append(_parent[b]).Append(_pinned[b] ? (b == _far ? " far" : " pin") : "")
                         .Append(' ').Append(F(_len[b]));
                }

                Describe = "string physics on " + n + " bones (" + pinned + " held at the hand"
                           + (_far >= 0 ? ", far end " + _far + " held too" : "")
                           + (_ball >= 0 ? ", end " + _ball + " swings free" : "") + "): " + names;
            }

            internal bool HasBall => _ball >= 0;
            internal Vec3 BallWorld => _p[_ball];

            /// <summary>TEST 1612: the held part from the root to the last held bone on the
            /// way to the free end (skeleton space); false when only the root is held.</summary>
            internal bool Handle(out Vec3 grip, out Vec3 top)
            {
                grip = top = Vec3.Zero;
                if (_ball < 0)
                    return false;
                int b = _ball;
                while (b >= 0 && b < _n && !_pinned[b])
                    b = _parent[b];
                if (b < 0 || b >= _n || b == _root)
                    return false;
                grip = _rest[_root].origin;
                top = _rest[b].origin;
                return (top - grip).Length > 0.05f;
            }

            internal static Rope Build(Skeleton sk, string label)
            {
                int n = sk.GetBoneCount();
                if (n < 2)
                    return null;
                var rope = new Rope(sk, n, label);
                if (Spread(rope._rest) >= 0.01f)
                    return rope;
                VrLog.Info("TEST 1122 " + label + ": every bone reads at one point in both the rest and the "
                           + "current pose - no string physics.");
                return null;
            }

            private static float Spread(MatrixFrame[] frames)
            {
                float most = 0f;
                for (int i = 1; i < frames.Length; i++)
                    most = Math.Max(most, (frames[i].origin - frames[0].origin).Length);
                return most;
            }

            internal void Tick(MatrixFrame world, float dt, bool jump)
            {
                if (_haveWrote)
                {
                    // Does the pose we wrote last tick survive, or does an animation
                    // on the copy's skeleton overwrite it?
                    int probe = _far >= 0 ? _far : _n - 1;
                    MatrixFrame now = _sk.SafeGetBoneEntitialFrameWithIndex((sbyte)probe);
                    _checked++;
                    float off = (now.origin - _wrote.origin).Length;
                    _offSum += off;
                    if (off < 0.005f)
                        _held++;
                }

                long ts = Stopwatch.GetTimestamp();
                if (ts >= _logAt)
                {
                    // TEST 1652: 11-26 read 0 of 675 with the chain seen swinging - how far off says
                    // which (millimetres = a frame's motion or rounding; the rope length = the rest pose).
                    if (_logAt != 0)
                        VrLog.Info("TEST 1122 " + _label + ": the pose we write held on " + _held + " of " + _checked
                                   + " tick(s) in ~10 s (all = ours draws; few = an animation overwrites it); the "
                                   + (_far >= 0 ? "far end" : "last bone") + " read back "
                                   + F(_checked > 0 ? _offSum / _checked : 0f) + " m off it on average (TEST 1652).");
                    _logAt = ts + 10 * Freq;
                    _held = _checked = 0;
                    _offSum = 0f;
                }

                // TEST 1615 ("the chain stretches when I swing it fast"): one step a
                // frame let the held end jump 5-15 cm ahead of the links, more than the
                // fixes could take back. A flail steps at 240 Hz with the held bones
                // moved along the way (TEST 1618: its rope never stretches).
                int steps = _ball >= 0 && !jump && _pinsKnown
                    ? Math.Max(1, Math.Min(MaxSubsteps, (int)Math.Ceiling(dt * 240f))) : 1;
                float step = Math.Max(1f / 480f, Math.Min(1f / 30f, dt / steps));
                Vec3 pivotWas = _anchor >= 0 ? _p[_anchor] : Vec3.Zero;
                for (int k = 1; k <= steps; k++)
                {
                    float f = k / (float)steps;
                    for (int b = 0; b < _n; b++)
                    {
                        if (jump || (_pinned[b] && b != _far))
                        {
                            Vec3 to = world.TransformToParent(_rest[b].origin);
                            _p[b] = steps > 1 && _pinned[b] ? _pinPrev[b] + (to - _pinPrev[b]) * f : to;
                            if (jump)
                                _prev[b] = _p[b];
                        }
                    }

                    if (_far >= 0)
                        _p[_far] = world.TransformToParent(_rest[_root].origin)
                                   + world.rotation.s.NormalizedCopy() * 0.015f;

                    if (_ball < 0)
                    {
                        StepTree(_p, _prev, _pinned, _parent, _len, new Vec3(0f, 0f, -_gravity), step, Damping, Iterations);
                        continue;
                    }

                    // TEST 1618: the ball is one heavy pendulum on a rope that never
                    // stretches. Eight free links each swung on their own - they kept
                    // wiggling with the ball still, and no link mass made it feel heavy.
                    Vec3 pivot = _p[_anchor];
                    if (jump || !_pinsKnown)
                        pivotWas = pivot;
                    _p[_ball] = SwingBall(_p[_ball], ref _prev[_ball], pivot, (pivot - pivotWas) * (1f / step),
                                          _ropeLen, new Vec3(0f, 0f, -_gravity), step,
                                          FlailKeepStill, FlailKeepPerS, FlailStillMps);
                    pivotWas = pivot;
                }
                if (_ball >= 0)
                    for (int i = 0; i < _links.Length - 1; i++)
                        _p[_links[i]] = ChainPoint(_p[_anchor], _p[_ball], _ropeLen, _at[i]);
                for (int b = 0; b < _n; b++)
                    if (_pinned[b])
                        _pinPrev[b] = _p[b];
                _pinsKnown = true;
                Pose(world);
            }

            private void Pose(MatrixFrame world)
            {
                var ent = new MatrixFrame[_n];
                Mat3 wr = world.rotation;
                for (int i = 0; i < _n; i++)
                {
                    int b = _order[i];
                    Mat3 restW = wr.TransformToParent(_rest[b].rotation);
                    Mat3 turned = restW;
                    _axis[b] = Vec3.Zero;
                    _cos[b] = 1f;
                    _sin[b] = 0f;

                    // TEST 1615: the ring the chain hangs from turns to its first link -
                    // held at its rest turn, that link pointed off and left a gap.
                    if (!_pinned[b] || b == _far || b == _pivot)
                    {
                        int c = _child[b];
                        int pa = _parent[b];
                        if (c >= 0)
                        {
                            Vec3 from = wr.TransformToParent(_rest[c].origin - _rest[b].origin);
                            FromTo(from, _p[c] - _p[b], out _axis[b], out _cos[b], out _sin[b]);
                        }
                        else if (pa >= 0 && pa < _n)
                        {
                            _axis[b] = _axis[pa];
                            _cos[b] = _cos[pa];
                            _sin[b] = _sin[pa];
                        }

                        if (_axis[b].LengthSquared > 0.5f)
                            turned = VrArmIk.Rotate(restW, _axis[b], _cos[b], _sin[b]);
                    }

                    ent[b] = world.TransformToLocalNonOrthogonal(new MatrixFrame(in turned, in _p[b]));
                    int parent = _parent[b];
                    MatrixFrame local = parent >= 0 && parent < _n
                        ? ent[parent].TransformToLocalNonOrthogonal(ent[b])
                        : ent[b];
                    _sk.SetBoneLocalFrame((sbyte)b, local);
                }

                _sk.UpdateEntitialFramesFromLocalFrames();
                int probe = _far >= 0 ? _far : _n - 1;
                _wrote = ent[probe];
                _haveWrote = true;
            }
        }

        private static readonly int MaxSubsteps = Math.Max(1, VrConfig.Int("flail_substeps_max", 8));

        /// <summary>TEST 1618: one Verlet step of the flail ball on a rope of `len` from
        /// `pivot`. Its swing relative to the hand keeps `keepMoving` a second, fading to
        /// `keepStill` below `stillMps`; the rope only pulls (slack lets it fly). Pure.</summary>
        internal static Vec3 SwingBall(Vec3 ball, ref Vec3 prev, Vec3 pivot, Vec3 pivotV, float len, Vec3 gravity,
                                       float dt, float keepStill, float keepMoving, float stillMps)
        {
            Vec3 rel = (ball - prev) * (1f / dt) - pivotV;
            float t = Math.Min(1f, rel.Length / stillMps);
            Vec3 v = pivotV + rel * (float)Math.Pow(keepStill + (keepMoving - keepStill) * t, dt);
            prev = ball;
            ball = ball + (v + gravity * dt) * dt;
            Vec3 d = ball - pivot;
            float l = d.Length;
            return l > len ? pivot + d * (len / l) : ball;
        }

        /// <summary>TEST 1618: the point `f` of the way along a chain of `len` hung from a
        /// to b - straight when taut, sagging down (a parabola of about that length) when
        /// slack. Pure.</summary>
        internal static Vec3 ChainPoint(Vec3 a, Vec3 b, float len, float f)
        {
            Vec3 chord = b - a;
            float d = chord.Length;
            Vec3 line = a + chord * f;
            float slack = len - d;
            if (slack < 1e-4f)
                return line;
            var down = new Vec3(0f, 0f, -1f);
            Vec3 u = d > 1e-5f ? chord * (1f / d) : down;
            Vec3 side = down - u * Vec3.DotProduct(down, u);
            if (side.Length < 0.2f)
                side = Vec3.CrossProduct(u, new Vec3(1f, 0f, 0f));
            float h = Math.Max((float)Math.Sqrt(3f * d * slack / 8f), slack * 0.5f);
            return line + side.NormalizedCopy() * (4f * h * f * (1f - f));
        }

        /// <summary>TEST 1622: the handle line from the flail's own vertices (its bones
        /// bn_root -> bn_01 are not where the stick is drawn: the fingers aimed 12.7 cm off).
        /// Vertices along the bone handle (0..95% of its length, within flail_handle_fit_m
        /// of it) are fitted as a line; that, not the bones, is the handle.</summary>
        private static void FitHandle(Set s, Piece piece, Vec3 grip, Vec3 top)
        {
            s.HandleA = piece.Local.TransformToParent(grip);
            s.HandleB = piece.Local.TransformToParent(top);
            string why;
            try
            {
                var metas = new List<MetaMesh>();
                Skeleton sk = piece.Entity?.Skeleton;
                for (int c = 0; sk != null && c < sk.GetComponentCount(GameEntity.ComponentType.MetaMesh); c++)
                    if (sk.GetComponentAtIndex(GameEntity.ComponentType.MetaMesh, c) is MetaMesh m)
                        metas.Add(m);
                List<Vec3> pts = VrHandMesh.HeldPoints(metas, MatrixFrame.Identity);
                Vec3 lo = default(Vec3), hi = default(Vec3);
                for (int i = 0; i < pts.Count; i++)
                {
                    lo = i == 0 ? pts[i] : new Vec3(Math.Min(lo.x, pts[i].x), Math.Min(lo.y, pts[i].y), Math.Min(lo.z, pts[i].z));
                    hi = i == 0 ? pts[i] : new Vec3(Math.Max(hi.x, pts[i].x), Math.Max(hi.y, pts[i].y), Math.Max(hi.z, pts[i].z));
                }
                why = metas.Count + " mesh(es), " + pts.Count + " vertices, box (" + F(lo.x) + ", " + F(lo.y) + ", " + F(lo.z)
                      + ")..(" + F(hi.x) + ", " + F(hi.y) + ", " + F(hi.z) + ") in its skeleton, bones " + F(grip.x) + ","
                      + F(grip.y) + "," + F(grip.z) + " -> " + F(top.x) + "," + F(top.y) + "," + F(top.z);
                if (HandleLine(pts, grip, top, HandleFitM, out Vec3 a, out Vec3 b, out int used, out float r))
                {
                    s.HandleA = piece.Local.TransformToParent(a);
                    s.HandleB = piece.Local.TransformToParent(b);
                    s.HandleR = r;
                    why += "; " + used + " handle vertices fit " + F(a.x) + "," + F(a.y) + "," + F(a.z) + " -> " + F(b.x) + ","
                           + F(b.y) + "," + F(b.z) + " (TEST 1650: the whole stick, butt to ring, " + F((b - a).Length)
                           + " m), radius " + F(r) + " m";
                }
                else
                    why += "; " + used + " handle vertices - too few to fit, the bones stay the handle";
            }
            catch (Exception ex)
            {
                why = "reading its vertices failed (" + ex.GetType().Name + "), the bones stay the handle";
            }
            VrLog.Info("TEST 1622 '" + s.Item + "' handle: " + why + ".");
        }

        private static readonly float HandleFitM = Math.Max(0.02f, VrConfig.Float("flail_handle_fit_m", 0.12f));

        /// <summary>TEST 1622, pure: points along the bone handle grip..top (0..95% of it,
        /// within `radius` of the line) fitted as a line by their principal axis; a..b are its
        /// ends, a nearest the grip. False below 12 points.
        /// TEST 1650 ("the full wooden stick"): the ends are the WHOLE stick - every point near
        /// the line from a quarter of its length below the root (the butt, 7.5 cm under bn_root
        /// on flail_b) up to the top bone (the ring; past it is the chain). The 1622 ends stopped
        /// at 1..67 cm of a stick drawn from -7.5 to 72.8 cm.</summary>
        internal static bool HandleLine(IList<Vec3> pts, Vec3 grip, Vec3 top, float radius, out Vec3 a, out Vec3 b, out int used,
                                        out float r)
        {
            a = grip;
            b = top;
            used = 0;
            r = 0f;
            Vec3 u = top - grip;
            float len = u.Normalize();
            if (len < 0.05f)
                return false;
            var sel = new List<Vec3>();
            var whole = new List<Vec3>();
            Vec3 c = Vec3.Zero;
            foreach (Vec3 p in pts)
            {
                float t = Vec3.DotProduct(p - grip, u);
                if (t < -0.25f * len || t > len || (p - grip - u * t).Length > radius)
                    continue;
                whole.Add(p);
                if (t < 0f || t > 0.95f * len)
                    continue;
                sel.Add(p);
                c += p;
            }
            used = sel.Count;
            if (used < 12)
                return false;
            c = c * (1f / used);

            // Principal axis: power iteration on the covariance, from the bone direction.
            float xx = 0f, xy = 0f, xz = 0f, yy = 0f, yz = 0f, zz = 0f;
            foreach (Vec3 p in sel)
            {
                Vec3 d = p - c;
                xx += d.x * d.x; xy += d.x * d.y; xz += d.x * d.z;
                yy += d.y * d.y; yz += d.y * d.z; zz += d.z * d.z;
            }
            Vec3 axis = u;
            for (int i = 0; i < 32; i++)
            {
                axis = new Vec3(xx * axis.x + xy * axis.y + xz * axis.z,
                                xy * axis.x + yy * axis.y + yz * axis.z,
                                xz * axis.x + yz * axis.y + zz * axis.z);
                if (axis.Normalize() < 1e-9f)
                    return false;
            }
            if (Vec3.DotProduct(axis, u) < 0f)
                axis = -axis;

            float min = float.MaxValue, max = float.MinValue;
            foreach (Vec3 p in whole)
            {
                float t = Vec3.DotProduct(p - c, axis);
                min = Math.Min(min, t);
                max = Math.Max(max, t);
            }
            a = c + axis * min;
            b = c + axis * max;
            var dist = new List<float>();
            foreach (Vec3 p in sel)
                dist.Add((p - c - axis * Vec3.DotProduct(p - c, axis)).Length);
            dist.Sort();
            r = dist[dist.Count / 2];   // median: the stick, not a ring or pommel
            return max - min > 0.1f;
        }

        /// <summary>TEST 1612: the frame that puts `grip` at the origin and turns the
        /// handle (grip to top) onto +z by the shortest arc. Pure, for the tests.</summary>
        internal static MatrixFrame AlignHandle(Vec3 grip, Vec3 top)
        {
            FromTo(top - grip, new Vec3(0f, 0f, 1f), out Vec3 axis, out float cos, out float sin);
            Mat3 turn = axis.LengthSquared > 0.5f ? VrArmIk.Rotate(Mat3.Identity, axis, cos, sin) : Mat3.Identity;
            var frame = new MatrixFrame(turn, Vec3.Zero);
            frame.origin = -frame.TransformToParent(grip);
            return frame;
        }

        /// <summary>The shortest-arc turn from a to b as a unit axis and its cos/sin;
        /// a zero axis when either is degenerate or they already agree.</summary>
        internal static void FromTo(Vec3 a, Vec3 b, out Vec3 axis, out float cos, out float sin)
        {
            axis = Vec3.Zero;
            cos = 1f;
            sin = 0f;
            float la = a.Length, lb = b.Length;
            if (la < 1e-6f || lb < 1e-6f)
                return;

            Vec3 cross = Vec3.CrossProduct(a, b);
            float c = Vec3.DotProduct(a, b) / (la * lb);
            float s = cross.Length / (la * lb);
            if (s < 1e-6f)
            {
                if (c > 0f)
                    return;
                // Opposite: any axis perpendicular to a.
                Vec3 any = Math.Abs(a.x) < 0.9f * la ? new Vec3(1f, 0f, 0f) : new Vec3(0f, 1f, 0f);
                axis = Vec3.CrossProduct(a, any).NormalizedCopy();
                cos = -1f;
                return;
            }

            axis = cross * (1f / cross.Length);
            cos = c;
            sin = s;
        }

        /// <summary>
        /// One Verlet step of a bone tree: free points carry their velocity (times
        /// damping) and gravity; then each bone is held at len[b] from its parent,
        /// `iterations` times. Pinned points never move. Pure; the math tests call it.
        /// </summary>
        internal static void StepTree(Vec3[] p, Vec3[] prev, bool[] pinned, sbyte[] parent, float[] len,
                                      Vec3 gravity, float dt, float damping, int iterations)
            => StepTreeWeighted(p, prev, pinned, parent, len, null, gravity, dt, damping, iterations);

        /// <summary>TEST 1613: StepTree with each free point's 1/mass (`inv`, null = all 1) -
        /// a fix moves the lighter end more. Pure; the math tests call it.</summary>
        internal static void StepTreeWeighted(Vec3[] p, Vec3[] prev, bool[] pinned, sbyte[] parent, float[] len,
                                              float[] inv, Vec3 gravity, float dt, float damping, int iterations)
        {
            int n = p.Length;
            Vec3 g = gravity * (dt * dt);
            for (int i = 0; i < n; i++)
            {
                if (pinned[i])
                    continue;
                Vec3 v = (p[i] - prev[i]) * damping;
                prev[i] = p[i];
                p[i] = p[i] + v + g;
            }

            for (int it = 0; it < iterations; it++)
            {
                for (int b = 0; b < n; b++)
                {
                    int a = parent[b];
                    if (a < 0 || a >= n)
                        continue;

                    float wa = pinned[a] ? 0f : inv != null ? inv[a] : 1f;
                    float wb = pinned[b] ? 0f : inv != null ? inv[b] : 1f;
                    if (wa + wb == 0f)
                        continue;

                    Vec3 delta = p[b] - p[a];
                    float d = delta.Length;
                    if (d < 1e-6f)
                        continue;

                    Vec3 fix = delta * ((d - len[b]) / (d * (wa + wb)));
                    p[a] = p[a] + fix * wa;
                    p[b] = p[b] - fix * wb;
                }
            }
        }
    }
}
