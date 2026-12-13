using System;
using System.Collections.Generic;
using System.Linq;
using System.Globalization;
using System.Text;
using TaleWorlds.Core;
using TaleWorlds.Engine;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;
using TaleWorlds.MountAndBlade.View;

namespace BannerlordVR.VR
{
    /// <summary>
    /// Weapons hanging on the body (Phase 2 of the B&amp;S plan).
    ///
    /// TEST 328b: the player's own sheathed weapons, VISIBLE, hanging from the
    /// body we draw. TEST 328 measured the engine's own placement: a sheathed
    /// weapon is its slot entity at bone x MBItem.GetHolsterFrameByIndex(h),
    /// exactly (0.000 m, 0 deg) - 'pelvis' for the hips, 'spine2' for the back -
    /// and in first person the engine masks it out (0, or 32 = shadow only), so
    /// the player never sees their own holsters.
    ///
    /// So each weapon slot gets an entity of our own carrying copies of the
    /// slot's meshes (mask 33). While the engine has the item sheathed, Learn
    /// finds which bone and holster it hangs from (the TEST 328 fit, kept only
    /// under 2 cm). Tick then hangs the copies from OUR posed bone after the
    /// last rebuild - holster frame times the item's HolsterPositionShift - so
    /// they ride the drawn body, not the animation's. Until a slot is learned
    /// its copies sit on the engine's entity frame.
    ///
    /// TEST 328c: never the engine's METAMESH frames. A weapon that has been in
    /// a hand keeps its hand-regime mesh offset after the engine sheathes it
    /// (TEST 328 at 03:11:09: a sheathed sword's mesh at (0.125, -0.55, 0.12) -
    /// harmless to the engine, which masks it out anyway). 328b learned that
    /// offset, and every weapon that had been drawn once hung in mid-air or at
    /// a wrong place on the body. Only the ENTITY frame is placed at the
    /// holster (the fit's 0.000 m), so only it is trusted.
    ///
    /// Both hips (the user's choice): a one-hander whose vanilla hip is already
    /// taken by an earlier one-hander goes to the other hip, its vanilla frame
    /// mirrored across the bone's lateral axis (holster_mirror_axis).
    ///
    /// TEST 329: the grab zones are the copies (Near), and a draw glides the
    /// weapon from where it hangs into the hand; a sheathe glides it back.
    ///
    /// TEST 328 (holster_view_probe): the dump that measured all of the above.
    /// </summary>
    internal static partial class VrHolsterView
    {
        internal static readonly bool Enabled = VrConfig.Bool("holster_view", true);

        /// <summary>TEST 1070: the v0.2.7 holsters - every weapon where the engine
        /// hangs it (one-handers on both hips), grabbed within holster_grab_m of
        /// its origin, every draw gliding out. No TEST 1020 shoulders, no shield
        /// moved out, and the Holsters tab's spots and poses are not applied.</summary>
        internal static bool Classic => Mode == ModeClassic;

        /// <summary>TEST 1108 ("a mode exactly like the game's own placement"): every
        /// weapon on the holster the engine hangs it on - no shoulder ranking, nothing
        /// moved or mirrored - with the tab, the throwing stacks and the shoulder's
        /// second weapon kept (AssignGame).</summary>
        internal static bool GameSpots => Mode == ModeGame;

        internal const int ModeOurs = 0, ModeClassic = 1, ModeGame = 2;

        /// <summary>TEST 1135 ("a toggle to put every two-handed sword on a shoulder, like the
        /// other two-handed weapons"): a TwoHandedSword one hand can also hold is a long item
        /// too - ours and the game's spots modes hang it on a shoulder. Carried to the panel in
        /// HolsterClassic's bit TwoSwordBit (the struct stays 1144 B).</summary>
        internal static bool TwoSwordShoulder { get; private set; } = VrConfig.Bool("holster_twohanded_sword_shoulder", true);
        internal const int TwoSwordBit = 0x100;

        /// <summary>TEST 1137 ("toggle off: two-handed swords take the one-handed swords'
        /// hip logic"): every two-handed sword on a hip - one the game hangs on the back
        /// goes on holster_overflow_hip - in TEST 1134's hip order.</summary>
        private static bool HipSword(Hung h) => h.TwoSword && !TwoSwordShoulder;

        /// <summary>TEST 1137: a hip sword the game hangs elsewhere, onto the left overflow hip.</summary>
        private static void ToHip(Hung h)
        {
            if (!HipSword(h) || h.FitHips || _pelvis < 0 || MBItem.GetItemHolsterIndex(OverflowHip) < 0)
                return;
            Hang(h, OverflowHip, _pelvis, true);
            h.Side = "L";
        }

        internal static void SetTwoSwordShoulder(bool on)
        {
            if (on == TwoSwordShoulder)
                return;
            TwoSwordShoulder = on;
            for (int k = 0; k < Slots; k++)
            {
                Hung h = _hung[k];
                if (h != null && h.TwoSword)
                {
                    h.Long = on;
                    h.Rank = h.Long ? 1 : 2;
                }
            }
            _spots.Clear();
        }

        /// <summary>holster_mode: 1 classic, 2 the game's spots ("Original"). Without it,
        /// holster_classic as before. 2026-11-09: the old 0 (ours, TEST 1020) is hidden - a
        /// saved 0 runs as Original.</summary>
        internal static int Mode { get; private set; } =
            Known(VrConfig.Int("holster_mode", VrConfig.Bool("holster_classic", false) ? ModeClassic : ModeGame));

        private static int Known(int mode) => mode == ModeClassic ? ModeClassic : ModeGame;

        /// <summary>2026-11-09 "hips take only one weapon each": on, a hip weapon past the
        /// first two goes to a free shoulder (as the 1.2.12 build); off, a hip further out.
        /// HolsterClassic's bit HipOneBit.</summary>
        internal static bool HipOneEach { get; private set; } = VrConfig.Bool("holster_hip_one_each", false);
        internal const int HipOneBit = 0x200;
        internal static void SetHipOneEach(bool on)
        {
            if (on == HipOneEach)
                return;
            HipOneEach = on;
            _spots.Clear();
        }

        internal static void SetMode(int mode)
        {
            mode = Known(mode);
            if (mode == Mode)
                return;
            Mode = mode;
            _spots.Clear();
        }
        internal static readonly float GrabM = VrConfig.Float("holster_grab_m", 0.15f);
        /// <summary>TEST 1101 ("some weapons need me to reach further back"): 0.30, was 0.20.</summary>
        private static readonly float ShoulderGrabM = VrConfig.Float("holster_shoulder_grab_m", 0.30f);

        /// <summary>TEST 1130 ("my hand inside my left chest grabs the shield"): a shoulder
        /// weapon is taken only by a hand no more than this in front of the neck bone (the
        /// base of the neck, along the chest's facing) and no more than
        /// holster_shoulder_floor_m below it.
        /// The shield's 0.5 x 1 m box behind the back, plus 0.30 m of reach, came round
        /// to the chest.</summary>
        private static readonly float ShoulderFrontM = VrConfig.Float("holster_shoulder_front_m", 0.08f);
        private static readonly float ShoulderFloorM = VrConfig.Float("holster_shoulder_floor_m", 0.20f);

        /// <summary>TEST 1104: a throwing weapon on a hip - holster_grab_m is 0.05 there.</summary>
        private static readonly float ThrownGrabM = VrConfig.Float("holster_thrown_grab_m", 0.15f);

        /// <summary>TEST 917 ("the weapon grabbable is still very long, specially my
        /// one-handed sword"): a long item on the hips is taken only along this share
        /// of its length from the end hanging higher - the hilt and the sheath's
        /// mouth, not down by the knee. 1 = the whole item again. TEST 1101: only
        /// for hip items holster_hip_share_min_m or longer (a sword's sheath) -
        /// an axe on the hip was taken by its head alone.</summary>
        private static readonly float HipGrabShare = Math.Max(0.1f, Math.Min(1f, VrConfig.Float("holster_hip_grab_share", 0.45f)));
        private static readonly float HipShareMinM = VrConfig.Float("holster_hip_share_min_m", 0.9f);

        /// <summary>TEST 1020: the same for the shoulders - a back weapon hangs across
        /// the spine, and its whole length reached over BOTH shoulders. TEST 1101: 1,
        /// the whole body ("the long bow and some axes only by the head").</summary>
        private static readonly float BackGrabShare = Math.Max(0.1f, Math.Min(1f, VrConfig.Float("holster_back_grab_share", 1f)));

        /// <summary>TEST 1020: where a back weapon goes when both shoulders are taken -
        /// this left-hip holster, mirrored for the right hip. TEST 1100: never a long
        /// one (LongItem) - it goes second on a shoulder.</summary>
        private static readonly string OverflowHip = VrConfig.String("holster_overflow_hip", "sword_left_hip_3");

        /// <summary>TEST 1138 (owner): the swords - one-handed swords, and two-handed swords
        /// with holster_twohanded_sword_shoulder off - in slot order: the first on the left
        /// hip, the second on the right hip, the third and fourth on the free shoulders (after
        /// the shield and the long weapons). A hip sword hangs as its own holster (mirrored on
        /// the right, blade down) at this LEFT-hip holster's origin (mirrored for the right).
        /// Overrides a Holsters-tab hip pick (a shoulder pick stays). Both shoulders full: the
        /// hips again, holster_hip_gap_m further out. Empty = off. (Was TEST 1134's
        /// 1-2 left, 3-4 right.)</summary>
        private static readonly string HipSpot = VrConfig.String("holster_hip_spot", "sword_left_hip");
        private static readonly float HipGapM = VrConfig.Float("holster_hip_gap_m", 0.07f);

        /// <summary>TEST 1100: an item this long or longer is a "long stick" that hangs
        /// on a shoulder only - a longbow; polearms and two-handers no hand holds
        /// alone always are.</summary>
        private static readonly float LongM = VrConfig.Float("holster_long_m", 1.3f);

        /// <summary>TEST 1100: the second weapon on a shoulder, moved off the first in
        /// the body's axes (right, forward, up), metres.</summary>
        private static readonly Vec3 StackOffset =
            VrBow.ParseZone(VrConfig.String("holster_stack_offset", "0,-0.07,0")) ?? new Vec3(0f, -0.07f, 0f);
        private static readonly int[] _shoulders = new int[2];

        /// <summary>TEST 1021 ("the middle is not easy to equip"): how far a shield is
        /// moved out from the spine onto its shoulder.</summary>
        private static readonly float ShieldSideM = VrConfig.Float("holster_shield_side_m", 0.15f);
        private static readonly int[] _hipCount = new int[2];

        /// <summary>TEST 335: a hanging copy this close to the eyes is hidden (the
        /// engine hides all of them in first person for the same reason). Shown
        /// again 5 cm further out, so it does not flicker on the edge.</summary>
        private static readonly float ClearM = VrConfig.Float("holster_clear_m", 0.25f);

        /// <summary>TEST 504: the wearer's body, where a back weapon is hidden (shown
        /// again 2 cm out): from the neck (TEST 506; 504: half way up) down to the knees
        /// (holster_leg_m below the pelvis), holster_body_half_m either side,
        /// everything in front of the back's surface - holster_back_m behind the
        /// body's centre line, in the hips' facing. 0 turns it off.</summary>
        private static readonly float BackM = VrConfig.Float("holster_back_m", 0.10f);
        private static readonly float BodyHalfM = VrConfig.Float("holster_body_half_m", 0.20f);
        private static readonly float LegM = VrConfig.Float("holster_leg_m", 0.85f);

        private static UIntPtr _torsoSkeleton;
        private static sbyte _pelvis = -1, _neck = -1, _lShoulder = -1, _rShoulder = -1, _lThigh = -1, _rThigh = -1, _spine = -1;

        /// <summary>TEST 1070: the back holster a hip weapon takes when the Holsters
        /// tab puts it on a shoulder (on spine2, where the engine hangs back items).</summary>
        private static readonly string BackHolster = VrConfig.String("holster_zone_back", "sword_back");

        /// <summary>TEST 1013: how deep in front of the back's surface a back weapon may
        /// reach before it is hidden - a blade or a javelin brushing the back stays.</summary>
        private static readonly float HideDepthM = VrConfig.Float("holster_hide_depth_m", 0.15f);
        private static Vec3 _torsoA, _torsoB, _bodyFwd, _bodySide, _bodyUp, _chestFwd, _chestSide, _chestUp;
        private static bool _haveTorso;
        private static long _torsoLogAt;

        /// <summary>TEST 336: the engine's own meshes come off a holstered slot
        /// while our copy hangs (the TEST 229 rule: remove, never mask).</summary>
        private static readonly bool TakeOffOriginals = VrConfig.Bool("holster_take_off", true);

        /// <summary>TEST 337: hip weapons moved from the vanilla spot, in the
        /// body's axes - inward (toward the centre), forward, up, metres.
        /// sword_left_hip_3 sits 0.22 m out and 0.07 m BEHIND the pelvis.</summary>
        private static readonly Vec3 HipOffset =
            VrBow.ParseZone(VrConfig.String("holster_hip_offset", "0.04,0.12,0.00")) ?? new Vec3(0.04f, 0.12f, 0f);
        private static readonly int MirrorAxis = Math.Max(0,
            "xyz".IndexOf((VrConfig.String("holster_mirror_axis", "z").Trim().ToLowerInvariant() + "z")[0]));
        /// <summary>TEST 350: the sheath look hangs at the holster frame itself
        /// (TEST 335: HolsterPositionShift places the weapon INSIDE a holster
        /// look). 1 also shifts the look, if the blade sits off its sheath.</summary>
        private static readonly bool LookShift = VrConfig.Bool("holster_look_shift", false);

        private const float FitM = 0.02f;
        private const int Slots = 4;
        private const int MaxFitTries = 120;

        private sealed class Hung
        {
            public string ItemId;
            public string Key;                  // TEST 1106: the spot's and the tab's key - ItemId, or ItemId_2 for a second copy
            public string Name, Class;          // TEST 1070: for the Holsters tab and its class saves
            public int Amount;
            public bool OneHanded;
            public bool Thrown;                 // TEST 1014: shares one holster with its own kind
            public string Side;                 // "L", "R" or null: the hip it hangs on now (Assign)
            public bool SingleLook;             // the weapon itself hangs (no holster look)
            // TEST 1020: where the engine hung it (Fit), and what Assign moves it from.
            public sbyte FitBone = -1;
            public string FitHolster;
            public bool FitHips;
            public string FitSide;              // from the item's hip holster name
            public MatrixFrame FitLocal;
            public Vec3 Shift;                  // the item's HolsterPositionShift
            public int Rank;                    // shoulder priority: 0 (the shield) first
            public bool Long;                   // TEST 1100: shoulders only
            public bool LongBase, TwoSword;     // TEST 1135: Long without the toggle; a TwoHandedSword
            public bool Stack;                  // TEST 1100: second on its shoulder (drawn with the other button held)
            public bool Overflow;
            public bool Placed;                 // TEST 1022: has its spot this tick
            public float Lateral;               // TEST 1021: metres along the body's right (a shield's shoulder)
            public Vec3 Move;                   // TEST 1134: bone-local shift of a one-handed hip weapon onto holster_hip_spot
            public string Where, LoggedWhere;
            public int Place = -1;              // TEST 1070: 0 left / 1 right shoulder, 2 left / 3 right hip
            public UIntPtr Source;              // the engine's slot entity the originals belong to
            public readonly List<MetaMesh> Originals = new List<MetaMesh>();
            // TEST 970: a sheathed bow's / crossbow's loaded missile - the engine's
            // child entity (pointer) and the mesh taken off it.
            public readonly List<KeyValuePair<UIntPtr, MetaMesh>> Loaded = new List<KeyValuePair<UIntPtr, MetaMesh>>();
            public int ReAdds;
            public bool RenderLogged;           // TEST 1176
            public bool LodsOff;                // TEST 1176: the slot entity's LODs are ours to give back
            public bool Hips;                   // TEST 467: hung from the pelvis, never hidden
            public Vec3 BoxMin, BoxMax;         // the hung look's box, in its own space
            public Vec3 GrabMin, GrabMax;
            public MatrixFrame GrabHome;        // the full sheath's frame, or the bare weapon's
            public bool NearEye;
            public bool InBody;                 // TEST 503: its length runs through the wearer's torso
            public readonly List<MetaMesh> Copies = new List<MetaMesh>();
            public readonly List<MatrixFrame> Local = new List<MatrixFrame>();
            public sbyte Bone = -1;
            public string Holster;
            public int FitTries;
            public bool Mirror;
            public bool Wielded;
            public bool HaveHome;
            public MatrixFrame Home;            // the first copy's visual frame, world
            public MatrixFrame LastHand;        // the weapon's visual in the hand, last wielded tick
            public bool HaveLastHand;
            public long GlideStart;
            public float GlideDur;
            public MatrixFrame GlideFrom;       // the weapon's VISUAL frame, world, at the start

            // TEST 350: a crafted weapon's sheath, ours alone (SheathPatch keeps
            // the engine's off): with the blade in it while sheathed, empty on the
            // hip while drawn. Null for an item without one.
            public MetaMesh LookFull;
            public MetaMesh LookEmpty;
            public bool LookChecked;
            public bool WeaponShown = true;
            public bool FullShown = true;
            public bool EmptyShown = true;
        }

        private static readonly Hung[] _hung = new Hung[Slots];
        private static readonly GameEntity[] _entity = new GameEntity[Slots];

        /// <summary>TEST 372: slots whose weapon is flying home (VrThrow) - the
        /// holster shows empty, as if it were still in the hand.</summary>
        private static readonly bool[] _away = new bool[Slots];
        private static readonly Dictionary<string, MatrixFrame> _holsters = new Dictionary<string, MatrixFrame>();
        private static Mission _viewMission;
        private static bool _broken;

        /// <summary>From the start of VrWeaponHands' pass, before any bone is
        /// written: the probe, then learning where the engine hung each item.</summary>
        internal static void Learn(Agent agent, MBAgentVisuals visuals, Skeleton skeleton)
        {
            ProbeTick(agent, visuals, skeleton);

            if (!Enabled || _broken || agent == null || visuals == null || skeleton == null)
                return;

            try
            {
                NewMission();

                EquipmentIndex main = agent.GetPrimaryWieldedItemIndex();
                EquipmentIndex off = agent.GetOffhandWieldedItemIndex();
                MatrixFrame agentFrame = visuals.GetFrame();
                Scene scene = visuals.GetEntity()?.Scene;

                // Only slots 0-3 that hold an item: the accessor is an unchecked
                // native passthrough (bl2vr-native-accessors-unbounded).
                for (int k = 0; k < Slots; k++)
                {
                    EquipmentIndex idx = (EquipmentIndex)k;
                    MissionWeapon weapon = agent.Equipment[idx];
                    ItemObject item = weapon.Item;
                    // TEST 1023: a throwing slot thrown empty keeps its item at amount
                    // 0 - hung, it fronted the shared holster and hid the next slot's
                    // full stack (4 -> 0 from Weapon2, Weapon3's 4 never reachable).
                    if (item == null || (weapon.IsAnyConsumable() && weapon.Amount == 0))
                    {
                        Forget(k, item != null ? agent : null);
                        continue;
                    }

                    Hung h = _hung[k];
                    if (h != null && (h.ItemId != item.StringId || h.Amount != weapon.Amount))
                    {
                        Forget(k, agent);
                        h = null;
                    }

                    bool wielded = idx == main || idx == off;
                    if (h != null)
                        h.Wielded = wielded;

                    // TEST 336: drawn - the engine's meshes go back first, so this
                    // tick's VrSkinnedWeapon.Attach has them to copy (it runs after
                    // this, and takes them off again for the hand).
                    if (wielded)
                    {
                        if (h != null)
                            PutBack(h, agent, idx);
                        continue;
                    }

                    // Sheathed: the engine's slot entity hangs at the holster now.
                    WeakGameEntity e = agent.SafeGetWeaponEntityFromEquipmentSlot(idx);
                    if (!e.IsValid)
                        continue;

                    List<MetaMesh> metas = Metas(e);
                    if (h == null)
                    {
                        // TEST 1614: a flail's slot carries no metamesh - its look is a
                        // skinned child (flail_skeleton). Its own sheath look (flail_b_holster_2,
                        // the flail hanging from the belt) hangs as the copy instead.
                        List<MetaMesh> hang = metas;
                        bool sheathOnly = false;
                        if (metas.Count == 0 && e.ChildCount > 0 && OwnsSheath(item)
                            && !string.IsNullOrEmpty(item.HolsterWithWeaponMeshName)
                            && item.GetHolsterWithWeaponMeshCopy(false) is MetaMesh sheath)
                        {
                            hang = new List<MetaMesh> { sheath };
                            sheathOnly = true;
                        }
                        if (hang.Count == 0 || scene == null || EngineHangsLook(item, hang))
                            continue;
                        h = Build(k, item, weapon.Amount, hang, scene, sheathOnly);
                        if (h == null)
                            continue;
                        h.Source = e.Pointer;
                        h.Key = KeyOf(agent, k, item);
                    }

                    // 334 left one copy of a multi-look slot, so a count match
                    // with the engine's meshes kept those from ever being fitted.
                    if (h.Copies.Count == 0)
                        continue;

                    if (h.FitBone < 0 && h.FitTries < MaxFitTries)
                        Fit(h, item, skeleton, agentFrame, e.GetGlobalFrame(), k);
                    ShareHolster(k);

                    if (TakeOffOriginals && e.Pointer == h.Source && metas.Count > 0)
                        TakeOff(h, e, metas, k);
                    // TEST 1176 (from the 1.2.12 build): a weapon picked up off the ground
                    // brings its dropped-with-holster entity, whose look the visibility mask
                    // does not hide (TEST 336 'masks 0' and still drawn). Zero render LODs on
                    // everything the slot entity draws - its metas, its holster skeleton and
                    // that skeleton's bone attachments - every tick; PutBack gives them back.
                    if (TakeOffOriginals && e.Pointer == h.Source)
                    {
                        int suppressed = SetWeaponRenderLods(e, false);
                        h.LodsOff = true;
                        if (!h.RenderLogged)
                        {
                            h.RenderLogged = true;
                            VrLog.Info("TEST 1176 [" + idx + "] '" + h.ItemId + "': zero render LODs on "
                                       + (suppressed + h.Originals.Count) + " original weapon/holster meshes, including skeleton bone attachments.");
                        }
                    }
                    if (TakeOffOriginals && e.Pointer == h.Source
                        && (item.Type == ItemObject.ItemTypeEnum.Crossbow || item.Type == ItemObject.ItemTypeEnum.Bow))
                        TakeOffLoaded(h, e, k);
                }
                ProbeAgentTree(visuals.GetEntity()?.WeakEntity ?? WeakGameEntity.Invalid);
            }
            catch (Exception ex)
            {
                Break("learning where the weapons hang", ex);
            }
        }

        /// <summary>After VrWeaponHands, so the bones are the ones we drew: hangs
        /// every sheathed copy from them, and glides a fresh sheathe home.</summary>
        internal static void Tick()
        {
            if (!Enabled || _broken)
                return;

            try
            {
                Agent agent = Mission.Current?.MainAgent;
                MBAgentVisuals visuals = agent?.AgentVisuals;
                Skeleton skeleton = visuals?.GetSkeleton();
                if (agent == null || !agent.IsActive() || skeleton == null || VrBodyHide.Hiding
                    || !ReferenceEquals(_viewMission, Mission.Current))
                {
                    HideAll();
                    return;
                }

                MatrixFrame agentFrame = visuals.GetFrame();
                long now = System.Diagnostics.Stopwatch.GetTimestamp();
                Torso(skeleton, agentFrame);
                Assign(skeleton, agentFrame);

                for (int k = 0; k < Slots; k++)
                {
                    Hung h = _hung[k];
                    GameEntity entity = _entity[k];
                    if (h == null || entity == null)
                        continue;

                    if (h.Bone < 0)
                    {
                        // Not learned yet: where the engine put it, unmasked.
                        h.HaveHome = false;
                        Show(k, !h.Wielded && Place(h, entity, agent, k));
                        continue;
                    }

                    MatrixFrame at = agentFrame.TransformToParent(skeleton.SafeGetBoneEntitialFrameWithIndex(h.Bone));

                    // TEST 337: a hip weapon moved inward/forward/up in the body's
                    // axes, mirrored with it (inward is +right on the left hip).
                    if (h.Side != null)
                    {
                        bool left = (h.Side == "L") != h.Mirror;
                        Vec3 shift = new Vec3(left ? HipOffset.x : -HipOffset.x, HipOffset.y, HipOffset.z);
                        at.origin += agentFrame.rotation.TransformToParent(shift);
                    }

                    // TEST 1134: a one-handed hip weapon moved onto holster_hip_spot (its side by slot order).
                    if (h.Move != Vec3.Zero)
                        at.origin += at.rotation.TransformToParent(h.Move);

                    // TEST 1021: a shield moved out from the spine onto its shoulder.
                    if (h.Lateral != 0f)
                        at.origin += agentFrame.rotation.TransformToParent(new Vec3(h.Lateral, 0f, 0f));

                    // TEST 1100: the second weapon on a shoulder hangs off the first.
                    if (h.Stack)
                        at.origin += agentFrame.rotation.TransformToParent(StackOffset);

                    // TEST 1070: the Holsters tab's pose for this weapon at this spot
                    // (TEST 1080: a place-by-hand solves it here first).
                    if (!Classic)
                    {
                        PlaceTick(h, k, agent, at, agentFrame);
                        Adjust(h, ref at, agentFrame);
                    }

                    MatrixFrame first = h.Mirror ? Mirror(h.Local[0], MirrorAxis) : h.Local[0];
                    h.Home = at.TransformToParent(first);
                    h.HaveHome = true;

                    // TEST 350: the sheath hangs at the holster frame, moved and
                    // mirrored with the weapon.
                    MatrixFrame lookLocal = LookShift ? h.Local[0] : Holster(h.Holster);
                    if (h.Mirror)
                        lookLocal = Mirror(lookLocal, MirrorAxis);
                    h.GrabHome = at.TransformToParent(h.LookFull != null ? lookLocal : first);
                    SetFrame(h.LookFull, lookLocal);
                    SetFrame(h.LookEmpty, lookLocal);
                    CheckLook(h, k);

                    // TEST 1014: one holster for a throwing weapon's slots - only the
                    // first not in hand or in flight is drawn there.
                    bool covered = Covered(k);
                    if (h.Wielded || _away[k])
                    {
                        // Where the hand has it, for the glide home. The empty
                        // sheath stays on the hip. Away, the flight is the glide.
                        h.HaveLastHand = h.Wielded && HandVisual(agent, (EquipmentIndex)k, out h.LastHand);
                        h.GlideStart = 0;
                        if (h.LookEmpty == null || covered)
                        {
                            Show(k, false);
                            continue;
                        }

                        Looks(h, full: false, empty: true, bare: false);
                        entity.SetGlobalFrame(in at, isTeleportation: true);
                        Show(k, !InFace(h, at));
                        continue;
                    }

                    if (covered)
                    {
                        h.HaveLastHand = false;
                        h.GlideStart = 0;
                        Show(k, false);
                        continue;
                    }

                    for (int m = 0; m < h.Copies.Count; m++)
                    {
                        MatrixFrame local = h.Mirror ? Mirror(h.Local[m], MirrorAxis) : h.Local[m];
                        if (!Same(h.Copies[m].Frame, local))
                            h.Copies[m].Frame = local;
                    }

                    // TEST 329: just sheathed - the WEAPON glides from the hand into
                    // its holster (the sheath stays where it hangs).
                    // TEST 1020: in the body's frame, so a sheathe on the run does not
                    // trail behind from where the hand was.
                    if (h.HaveLastHand)
                    {
                        h.HaveLastHand = false;
                        h.GlideFrom = agentFrame.TransformToLocalNonOrthogonal(h.LastHand);
                        h.GlideStart = now;
                        float d = (h.LastHand.origin - h.Home.origin).Length;
                        h.GlideDur = Math.Max(0.12f, Math.Min(0.30f, d / 2.5f));
                    }

                    bool gliding = false;
                    if (h.GlideStart != 0 && h.Copies.Count > 0)
                    {
                        float t = (float)((now - h.GlideStart) / (double)System.Diagnostics.Stopwatch.Frequency) / h.GlideDur;
                        if (t >= 1f)
                        {
                            h.GlideStart = 0;
                        }
                        else
                        {
                            gliding = true;
                            h.Copies[0].Frame = at.TransformToLocal(
                                VrSkinnedWeapon.GlideAt(agentFrame.TransformToParent(h.GlideFrom), h.Home, t));
                        }
                    }

                    // The full sheath IS the sheathed weapon; the bare weapon shows
                    // only while it glides home into the empty sheath.
                    bool full = h.LookFull != null && !gliding;
                    Looks(h, full, empty: !full, bare: !full);

                    entity.SetGlobalFrame(in at, isTeleportation: true);
                    Show(k, !InFace(h, at));
                }
            }
            catch (Exception ex)
            {
                Break("hanging the weapons", ex);
            }
        }

        /// <summary>TEST 329: the nearest holster (a hanging copy, or a held
        /// weapon's empty holster) to a hand point, among the slots `allowed`
        /// lets this hand take or put back. TEST 1100: <paramref name="second"/>, for a
        /// draw, is the other button held - the second weapon on a shoulder (Stack) is
        /// taken only with it, and then before the first. Null (putting back) ignores it.</summary>
        internal static bool Near(Vec3 world, Func<EquipmentIndex, bool> allowed, out EquipmentIndex slot,
                                  bool? second = null)
        {
            slot = EquipmentIndex.None;
            if (!Enabled || _broken)
                return false;

            // Each holster's distance from the hand and its reach (MaxValue = none).
            for (int k = 0; k < Slots; k++)
            {
                Hung h = _hung[k];
                _dist[k] = _reach[k] = float.MaxValue;
                if (h == null || !h.HaveHome || (!h.Wielded && Covered(k)))
                    continue;

                // TEST 1070: classic is v0.2.7's sphere around the weapon's origin.
                if (Classic)
                {
                    _dist[k] = (h.Home.origin - world).Length;
                    _reach[k] = GrabM;
                    continue;
                }

                Vec3 local = h.GrabHome.TransformToLocalNonOrthogonal(world);
                Vec3 surface = GrabSurface(h, local);
                Vec3 size = h.GrabMax - h.GrabMin;
                bool longHip = h.Hips && Math.Max(size.x, Math.Max(size.y, size.z)) >= HipShareMinM;
                surface = TopPart(h.GrabHome, h.GrabMin, h.GrabMax, surface, longHip ? HipGrabShare : BackGrabShare);
                _dist[k] = (h.GrabHome.TransformToParent(surface) - world).Length;
                _reach[k] = h.Hips ? (h.Thrown ? ThrownGrabM : GrabM) : ShoulderGrabM;
            }

            // TEST 1107 ("I can take it only with my hand very far back"): a shoulder's
            // second weapon is in reach wherever its first is - drawn with the modifier
            // and put back without it. A crossbow moved off its hip onto sword_back, 7 cm
            // further back, was out of reach at the shoulder, and let go there it flew.
            for (int k = 0; k < Slots; k++)
            {
                Hung h = _hung[k];
                if (h == null || !h.Stack || (h.Place != 0 && h.Place != 1))
                    continue;
                for (int j = 0; j < Slots; j++)
                {
                    Hung o = _hung[j];
                    if (o != null && !o.Stack && !o.Hips && o.Place == h.Place && _dist[j] < _reach[j]
                        && _dist[j] < _dist[k])
                    {
                        _dist[k] = _dist[j];
                        _reach[k] = _reach[j];
                    }
                }
            }

            float best = float.MaxValue, bestStack = float.MaxValue;
            EquipmentIndex stacked = EquipmentIndex.None;
            for (int k = 0; k < Slots; k++)
            {
                Hung h = _hung[k];
                float d = _dist[k];
                if (h == null || d >= _reach[k] || !allowed((EquipmentIndex)k))
                    continue;

                // TEST 1105: a hand over a shoulder takes that shoulder's weapon first. The
                // shield's box (0.5 x 1 m) on the left shoulder, plus TEST 1101's 0.30 m,
                // reached over the right shoulder, and its face was nearer than the javelin's
                // shaft - "I get my shield". TEST 1109: skipped, not ranked after - "both
                // shoulders act as one" (the shield, and the second weapon, from either side).
                if (OtherShoulder(h, world))
                    continue;

                if (second.HasValue && h.Stack)
                {
                    if (d < bestStack)
                    {
                        bestStack = d;
                        stacked = (EquipmentIndex)k;
                    }
                }
                else if (d < best)
                {
                    best = d;
                    slot = (EquipmentIndex)k;
                }
            }

            // With the modifier the second weapon wins (the other shoulder's is skipped above).
            if (second == true && stacked != EquipmentIndex.None)
                slot = stacked;
            return slot != EquipmentIndex.None;
        }

        /// <summary>TEST 1105: a shoulder weapon on the other side of the spine from the
        /// hand (TEST 1109: no dead band - each shoulder is its own).</summary>
        private static bool OtherShoulder(Hung h, Vec3 hand)
        {
            if (Classic || h.Hips || (h.Place != 0 && h.Place != 1) || !_haveTorso)
                return false;
            if ((Vec3.DotProduct(hand - _torsoA, _chestSide) < 0f) != (h.Place == 0))
                return true;

            // TEST 1130: in front of the shoulders, or down at the chest, is not the shoulder.
            Vec3 d = hand - _torsoB;
            float front = Vec3.DotProduct(d, _chestFwd), below = -Vec3.DotProduct(d, _chestUp);
            if (front <= ShoulderFrontM && below <= ShoulderFloorM)
                return false;
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (now >= _shoulderLogAt)
            {
                _shoulderLogAt = now + System.Diagnostics.Stopwatch.Frequency;
                VrLog.Info("TEST 1130: hand " + Cm(front) + " cm in front of / " + Cm(below)
                           + " cm below the neck - not the " + (h.Place == 0 ? "left" : "right")
                           + " shoulder's '" + h.ItemId + "' (holster_shoulder_front_m / holster_shoulder_floor_m)");
            }
            return true;
        }
        private static long _shoulderLogAt;
        private static readonly float[] _dist = new float[Slots], _reach = new float[Slots];

        /// <summary>TEST 821: the nearest point of the item's own body, in GrabHome
        /// space. A long item (sword, sheath, haft, bow) is a tube along its long
        /// axis, as thick as its thin side (VrBlade's rule): its box carried the
        /// crossguard's 19 cm (a sabre's curve too) the whole length - a slab over
        /// the thigh, "a very huge grabbable zone". Anything squat keeps the box.</summary>
        internal static Vec3 GrabSurface(Vec3 min, Vec3 max, Vec3 local) => GrabSurface(min, max, local, (min + max) * 0.5f);

        /// <summary>TEST 1104: the tube's axis through <paramref name="through"/> (held in
        /// the box) - a bare weapon's own origin, on its haft. Through the box's middle,
        /// an axe's head pulled the axis 7 cm off the haft (battania_axe_1_t2: 0.26 m
        /// wide), and only the head was in reach - "I can only grab it by its head".</summary>
        internal static Vec3 GrabSurface(Vec3 min, Vec3 max, Vec3 local, Vec3 through)
        {
            Vec3 box = Vec3.Vec3Min(max, Vec3.Vec3Max(min, local));
            Vec3 size = max - min;
            int axis = size.x >= size.y && size.x >= size.z ? 0 : size.y >= size.z ? 1 : 2;
            float along = axis == 0 ? size.x : axis == 1 ? size.y : size.z;
            float a = axis == 0 ? size.y : size.x, b = axis == 2 ? size.y : size.z;
            if (along < 3f * Math.Max(a, b))
                return box;

            // The axis through the box's middle, clamped to its ends; only the part
            // across the axis is held to the radius.
            Vec3 centre = Vec3.Vec3Min(max, Vec3.Vec3Max(min, through));
            Vec3 radial = local - centre;
            Vec3 onAxis = centre;
            if (axis == 0) { onAxis.x = box.x; radial.x = 0f; }
            else if (axis == 1) { onAxis.y = box.y; radial.y = 0f; }
            else { onAxis.z = box.z; radial.z = 0f; }
            float r = Math.Min(a, b) * 0.5f, len = radial.Length;
            return onAxis + (len <= r ? radial : radial * (r / len));
        }

        /// <summary>TEST 1111: a bow is its whole box - limbs, string and the space
        /// between (the D). Its tube ran through the box's middle, 18 cm off the grip and
        /// limbs of the ranger bow (0.39 wide, string side) - "hard to grab".</summary>
        private static Vec3 GrabSurface(Hung h, Vec3 local) =>
            h.Class == "Bow" ? Vec3.Vec3Min(h.GrabMax, Vec3.Vec3Max(h.GrabMin, local))
            : GrabSurface(h.GrabMin, h.GrabMax, local, h.LookFull is null ? Vec3.Zero : (h.GrabMin + h.GrabMax) * 0.5f);

        /// <summary>TEST 1111: whether the item goes on holster_zone_back - a hip item
        /// (TEST 1100), or one whose engine holster hangs it through the body:
        /// bow_back_longbow ran the ranger bow's 1.76 m straight forward through the chest
        /// (TEST 504 "89 cm in front of your back" - hidden, and no grab at the shoulder;
        /// TEST 503 "long bow is still holstered through me").</summary>
        private static bool ToBack(Hung h) => h.FitHips || Array.IndexOf(BackRedirect, h.FitHolster) >= 0;

        private static readonly string[] BackRedirect = Array.ConvertAll(
            VrConfig.String("holster_back_redirect", "bow_back_longbow,bow_back_longbow_2")
                .Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries), x => x.Trim());

        /// <summary>TEST 917: a point of a long item's tube held to the upper `share`
        /// of its length - the end that hangs higher in the world. Squat items, and
        /// share 1, are left whole. Pure, for the tests.</summary>
        internal static Vec3 TopPart(MatrixFrame home, Vec3 min, Vec3 max, Vec3 point, float share)
        {
            Vec3 size = max - min;
            int axis = size.x >= size.y && size.x >= size.z ? 0 : size.y >= size.z ? 1 : 2;
            float along = VrBlade.Comp(size, axis);
            float a = axis == 0 ? size.y : size.x, b = axis == 2 ? size.y : size.z;
            if (share >= 1f || along < 3f * Math.Max(a, b))
                return point;

            Vec3 centre = (min + max) * 0.5f;
            float lo = VrBlade.Comp(min, axis), hi = VrBlade.Comp(max, axis);
            bool hiUp = home.TransformToParent(VrBlade.SetComp(centre, axis, hi)).z
                        >= home.TransformToParent(VrBlade.SetComp(centre, axis, lo)).z;
            float from = hiUp ? hi - along * share : lo, to = hiUp ? hi : lo + along * share;
            return VrBlade.SetComp(point, axis, Math.Max(from, Math.Min(to, VrBlade.Comp(point, axis))));
        }

        /// <summary>TEST 825: the grab body is the item AS DRAWN - the engine's own
        /// box of the whole metamesh (what MissionOrderVisual measures with), not
        /// the union of each part's raw box: a crafted weapon's blade, guard, grip
        /// and pommel are placed along it by their frames (CraftedDataView), and
        /// the raw union stacked them at the origin - a zone that ran past the
        /// pommel and stopped short of the tip. False when the engine has none.</summary>
        private static bool GrabBox(MetaMesh meta, out Vec3 lo, out Vec3 hi)
        {
            lo = hi = Vec3.Zero;
            if (meta == null || !meta.IsValid)
                return false;
            BoundingBox box = meta.GetBoundingBox();
            Vec3 size = box.max - box.min;
            if (!(size.x >= 0f && size.y >= 0f && size.z >= 0f) || size.Length < 0.01f || size.Length > 10f)
                return false;
            lo = box.min;
            hi = box.max;
            return true;
        }

        /// <summary>TEST 1106 ("two heavy crossbows hang inside each other, and moving one
        /// moves the other"): spots were by item id, so every copy of a weapon shared one
        /// spot, zone and pose. A second copy is &lt;id&gt;_2 (by slot order) - its own spot, and
        /// its own Holsters-tab saves. Throwing weapons and quivers of one kind stay one
        /// holster on purpose (TEST 1014/1025).</summary>
        private static string KeyOf(Agent agent, int k, ItemObject item) =>
            KeyFor(j => agent.Equipment[(EquipmentIndex)j].Item?.StringId, k, item);

        /// <summary>KeyOf for any equipment: idAt(j) is slot j's item id.</summary>
        internal static string KeyFor(Func<int, string> idAt, int k, ItemObject item)
        {
            if (OwnsBundle(item) || item.ItemType == ItemObject.ItemTypeEnum.Arrows
                || item.ItemType == ItemObject.ItemTypeEnum.Bolts)
                return item.StringId;

            int copy = 1;
            for (int j = 0; j < k; j++)
            {
                if (idAt(j) == item.StringId)
                    copy++;
            }
            return copy == 1 ? item.StringId : item.StringId + "_" + copy;
        }

        /// <summary>TEST 1014: the first slot holding the same throwing weapon - the
        /// holster this one shares; itself otherwise. Two different throwing weapons
        /// (knives and javelins) keep their own.</summary>
        private static int Lead(int k)
        {
            Hung h = _hung[k];
            if (h == null || !h.Thrown)
                return k;

            for (int j = 0; j < k; j++)
            {
                if (_hung[j] != null && _hung[j].Thrown && _hung[j].ItemId == h.ItemId)
                    return j;
            }

            return k;
        }

        /// <summary>TEST 1014: a later slot of the same throwing weapon hangs where the
        /// first one does - same bone, same fitted frames (same item, same meshes).</summary>
        private static void ShareHolster(int k)
        {
            int lead = Lead(k);
            Hung h = _hung[k], first = _hung[lead];
            if (lead == k || first.Bone < 0 || first.Local.Count != h.Local.Count
                || (h.Bone == first.Bone && h.Holster == first.Holster))
                return;

            h.Bone = first.Bone;
            h.Holster = first.Holster;
            h.Hips = first.Hips;
            h.Side = first.Side;
            h.Local.Clear();
            h.Local.AddRange(first.Local);
            VrLog.Info("TEST 1014 [" + (EquipmentIndex)k + "] '" + h.ItemId + "' shares the holster of slot "
                       + (EquipmentIndex)lead + " ('" + first.Holster + "') - one holster for the same throwing weapon.");
        }

        /// <summary>TEST 1014: another slot of this throwing weapon is the one shown in
        /// the shared holster - the first that is neither in hand nor flying.</summary>
        private static bool Covered(int k)
        {
            Hung h = _hung[k];
            if (h == null || !h.Thrown)
                return false;

            bool group = false;
            int front = -1;
            for (int j = 0; j < Slots; j++)
            {
                Hung o = _hung[j];
                if (o == null || !o.Thrown || o.ItemId != h.ItemId)
                    continue;
                group |= j != k;
                if (front < 0 && !o.Wielded && !_away[j])
                    front = j;
            }

            return group && front >= 0 && front != k;
        }

        /// <summary>The tutorial's glow: slot k's copies while they hang on the body.</summary>
        internal static GameEntity Hanging(int k) =>
            k >= 0 && k < Slots && _hung[k] != null && !_hung[k].Wielded && !_away[k] ? _entity[k] : null;

        internal static bool HasHome(EquipmentIndex slot)
        {
            int k = (int)slot;
            return Enabled && !_broken && k >= 0 && k < Slots && _hung[k] != null && _hung[k].HaveHome;
        }

        /// <summary>TEST 372: this slot's weapon is flying home (or has arrived).</summary>
        internal static void Away(EquipmentIndex slot, bool away)
        {
            int k = (int)slot;
            if (k >= 0 && k < Slots)
                _away[k] = away;
        }

        /// <summary>Where this slot's weapon is seen hanging now (the first
        /// copy), for a draw's glide.</summary>
        internal static bool TryVisual(EquipmentIndex slot, out MatrixFrame visual)
        {
            visual = MatrixFrame.Identity;
            int k = (int)slot;
            if (k < 0 || k >= Slots || _hung[k] == null || _entity[k] == null || _hung[k].Copies.Count == 0)
                return false;

            // TEST 372: Home is placed every tick, even while the slot's entity
            // is hidden (drawn, or flying home), so a homing weapon follows the body.
            visual = _hung[k].HaveHome
                ? _hung[k].Home
                : _entity[k].GetGlobalFrame().TransformToParent(_hung[k].Copies[0].Frame);
            return true;
        }

        /// <summary>A frame mirrored across one axis of its parent (0 = x, 1 = y,
        /// 2 = z). Reflect the mesh's side axis to keep a proper rotation without
        /// reversing its length: the pelvis's lateral z is not the weapon's z.</summary>
        internal static MatrixFrame Mirror(MatrixFrame f, int axis)
        {
            MatrixFrame m = f;
            m.origin = Flip(f.origin, axis);
            m.rotation.s = -Flip(f.rotation.s, axis);
            m.rotation.f = Flip(f.rotation.f, axis);
            m.rotation.u = Flip(f.rotation.u, axis);
            return m;
        }

        private static Vec3 Flip(Vec3 v, int axis)
        {
            if (axis == 0)
                v.x = -v.x;
            else if (axis == 1)
                v.y = -v.y;
            else
                v.z = -v.z;
            return v;
        }

        /// <summary>Every tick, from where the engine hung each item (Fit).
        ///
        /// TEST 1020 ("every holster a unique weapon"): ONE weapon per shoulder. The
        /// engine's back holsters all sit within 12 cm of the spine - a two-hander and
        /// a polearm landed on top of each other. By Rank (two-handers and polearms,
        /// then bows and crossbows, then throwing weapons): the first keeps the
        /// shoulder its top end hangs over, the second is mirrored onto the other,
        /// and any more go to the hips (holster_overflow_hip), the emptier hip first.
        /// TEST 1021: the shield takes a shoulder first - the off hand's side, moved
        /// holster_shield_side_m out from the spine, never mirrored (its face would
        /// turn in). The middle of the back was "not easy to equip".
        ///
        /// Both hips: a one-hander whose vanilla hip is taken by an earlier item goes
        /// to the other hip if that one is free; else two share a hip. Sides come from
        /// the holster NAMES (left_hip/right_hip).</summary>
        private static void Assign(Skeleton skeleton, MatrixFrame agentFrame)
        {
            if (Classic)
            {
                AssignClassic();
                return;
            }

            // TEST 1100: weapons per shoulder (0 left, 1 right) - a long one may go
            // second on a shoulder; and which shoulder the shield is on.
            _shoulders[0] = _shoulders[1] = 0;
            _hipCount[0] = _hipCount[1] = 0;

            // TEST 1070: a spot picked in the Holsters tab first - it owns its
            // shoulder, so an automatic one remembered there is decided again.
            for (int k = 0; k < Slots; k++)
            {
                Hung h = _hung[k];
                if (h == null || Lead(k) != k)
                    continue;

                h.Placed = false;
                h.Move = Vec3.Zero;
                // 2026-11-09 owner: daggers follow DaggersToHips, not a picked zone.
                int zone = h.FitBone >= 0 && !Dagger(h) ? ZoneOf(h) : 0;
                if (zone == 0)
                {
                    if (_spots.TryGetValue(h.Key, out Spot was) && was.Forced)
                        _spots.Remove(h.Key);
                    continue;
                }

                Force(h, zone, skeleton, agentFrame);
                if (zone <= 2 && (h.Place == 0 || h.Place == 1))
                    TakeShoulder(h, h.Place);
                if (h.Hips)
                    _hipCount[h.Place == 3 ? 1 : 0]++;
            }

            int swords = SwordsToHips();
            int daggers = DaggersToHips();
            if (GameSpots)
            {
                AssignGame(skeleton, agentFrame);
                SwordsToShoulders(_swordSlots, swords, "sword", skeleton);
                SwordsToShoulders(_daggerSlots, daggers, "dagger", skeleton);
                HangSpots(skeleton, agentFrame);
                return;
            }

            // TEST 1022 ("the shoulders are getting swapped"): a weapon keeps the spot
            // it was first given - re-deciding every tick moved the shield when the
            // hands traded sides and flipped the spear with the pose. A remembered
            // spot that clashes with an earlier one is decided again. TEST 1109: shoulders
            // are decided every tick by NextShoulder's count rule (rank, then slot - it
            // does not turn with the pose), so only hip spots are remembered.
            for (int k = 0; k < Slots; k++)
            {
                Hung h = _hung[k];
                if (h == null || h.Placed || Lead(k) != k || !_spots.TryGetValue(h.Key, out Spot s))
                    continue;
                if (s.Shoulder > 0)
                {
                    _spots.Remove(h.Key);
                    continue;
                }
                if (s.Hip >= 0)
                    _hipCount[s.Hip]++;
                h.Placed = true;
            }

            for (int k = 0; k < Slots; k++)
            {
                Hung h = _hung[k];
                if (h == null || h.Placed || h.FitBone < 0 || Lead(k) != k)
                    continue;
                Hang(h, h.FitHolster, h.FitBone, h.FitHips);
                h.Side = h.FitHips ? h.FitSide : null;      // the crossbow lists a right-hip holster too
                h.Mirror = h.Overflow = h.Stack = false;
                h.Lateral = 0f;
                h.Where = h.FitHolster;
                ToHip(h);
            }

            for (int rank = 0; rank < 5; rank++)
            {
                for (int k = 0; k < Slots; k++)
                {
                    Hung h = _hung[k];
                    // TEST 1100: a long item the engine hangs on a hip goes on the back.
                    if (h == null || h.Placed || h.FitBone < 0 || (h.FitHips && !h.Long) || HipSword(h) || h.Rank != rank || Lead(k) != k)
                        continue;

                    bool toBack = ToBack(h);
                    if (toBack && (_spine < 0 || MBItem.GetItemHolsterIndex(BackHolster) < 0))
                        continue;

                    float topRight = TopRight(h, skeleton, h.FitBone, h.FitLocal);
                    int side = NextShoulder();
                    if (side < 0)
                    {
                        h.Overflow = !h.FitHips;
                        continue;
                    }
                    bool left = side == 0, stack = _shoulders[side] > 0;

                    if (toBack)
                    {
                        Hang(h, BackHolster, _spine, false);
                        h.Side = null;
                        topRight = TopRight(h, skeleton, h.Bone, h.Local[0]);
                    }
                    TakeShoulder(h, left ? 0 : 1);
                    ToShoulder(h, left, topRight);
                    h.Stack = stack;
                    h.Where = (left ? "left" : "right") + " shoulder" + (stack ? ", second - drawn with a stick or a thumbrest held" : "")
                              + " (" + h.Holster + (h.Mirror ? ", mirrored" : "") + (h.Lateral != 0f && h.Rank != 0 ? ", moved out from the spine" : "") + ")";
                    Remember(h, left ? 1 : 2, -1);
                }
            }

            for (int k = 0; k < Slots; k++)
            {
                Hung h = _hung[k];
                if (h == null || h.Placed || h.FitBone < 0 || h.Side == null || Lead(k) != k)
                    continue;

                int own = h.Side == "L" ? 0 : 1;
                // TEST 1106: a second copy of anything takes the free hip too.
                if ((h.OneHanded || h.Key != h.ItemId) && _hipCount[own] > 0 && _hipCount[1 - own] == 0)
                {
                    h.Mirror = true;
                    own = 1 - own;
                }
                _hipCount[own]++;
                h.Where = (own == 0 ? "left" : "right") + " hip (" + h.FitHolster + (h.Mirror ? ", mirrored" : "") + ")";
                Remember(h, 0, own);
            }

            for (int k = 0; k < Slots; k++)
            {
                Hung h = _hung[k];
                if (h == null || h.Placed || !h.Overflow || _pelvis < 0 || MBItem.GetItemHolsterIndex(OverflowHip) < 0)
                    continue;

                int hip = _hipCount[0] <= _hipCount[1] ? 0 : 1;
                _hipCount[hip]++;
                Hang(h, OverflowHip, _pelvis, true);
                h.Side = "L";
                h.Mirror = hip == 1;
                h.Where = (hip == 0 ? "left" : "right") + " hip - both shoulders taken (" + OverflowHip + ")";
                Remember(h, 0, hip);
            }

            // Anything else (a bow on its hip holster) stays where the engine hung it.
            for (int k = 0; k < Slots; k++)
            {
                Hung h = _hung[k];
                if (h != null && !h.Placed && !h.Overflow && h.FitBone >= 0 && Lead(k) == k)
                    Remember(h, 0, -1);
            }

            SwordsToShoulders(_swordSlots, swords, "sword", skeleton);
            SwordsToShoulders(_daggerSlots, daggers, "dagger", skeleton);
            HangSpots(skeleton, agentFrame);
        }

        private static void HangSpots(Skeleton skeleton, MatrixFrame agentFrame)
        {
            // Every slot of an item hangs on its spot - TEST 1014's throwing weapon
            // stack too, whichever of its slots is in the holster now.
            for (int k = 0; k < Slots; k++)
            {
                Hung h = _hung[k];
                if (h == null || !_spots.TryGetValue(h.Key, out Spot s))
                    continue;

                Hang(h, s.Holster, s.Bone, s.Hips);
                h.Side = s.Side;
                h.Mirror = s.Mirror;
                h.Lateral = s.Lateral;
                h.Stack = s.Stack;
                h.Where = s.Where;
                h.Move = s.Move;
                // 2026-11-09: every tick - a hip pick (Force sets Place 2 each tick) that
                // SwordsToHips moved to the right hip kept Place 2, so the tab edited and
                // saved the right sword's pose under the LEFT hip's keys.
                if (s.Place >= 0)
                    h.Place = s.Place;

                if (h.Where != h.LoggedWhere)
                {
                    h.LoggedWhere = h.Where;
                    if (s.Place < 0)
                        s.Seen = h.Place = PlaceOf(h, skeleton, agentFrame);
                    VrLog.Info("TEST 1020 [" + (EquipmentIndex)k + "] '" + h.ItemId + "' hangs on the " + h.Where + ".");
                }
            }
        }

        /// <summary>TEST 1138: a sword in the owner's order - a one-handed sword, or a
        /// two-handed one with the toggle off. TEST 1179 + 1182: any one-handed weapon the
        /// game hangs on a hip (modded katanas, axes, maces) takes the sword's hip spot and
        /// alignment, unless the player saved a spot for it (item or class) - only a save
        /// made on a recorded hip holster comes along.</summary>
        private static bool Sword(Hung h) => h.Class == "OneHandedSword" || HipSword(h) || HipOnly(h);

        /// <summary>TEST 1179: a one-handed weapon the game hangs on a hip, brought in with the
        /// swords. Hips ONLY - it never overflows to a shoulder (SwordsToHips).</summary>
        private static bool HipOnly(Hung h) => h.Class != "OneHandedSword" && !HipSword(h) && !Dagger(h)
            && h.OneHanded && h.FitHips && (SavedHipBase(h) != null || !HasHolsterSave(h));

        /// <summary>TEST 1138: the swords in slot order (not one picked for a shoulder in the
        /// tab): the first two onto the left and right hips, now; the rest held back for
        /// SwordsToShoulders (Placed, so the shoulder rule passes them by). Returns how many
        /// are held back, in _swordSlots.</summary>
        private static int SwordsToHips()
        {
            if (string.IsNullOrEmpty(HipSpot) || MBItem.GetItemHolsterIndex(HipSpot) < 0)
                return 0;
            int n = 0, held = 0, hipOnlyOut = 0;
            for (int k = 0; k < Slots; k++)
            {
                Hung h = _hung[k];
                if (h == null || h.FitBone < 0 || Lead(k) != k || !Sword(h)
                    || (h.Placed && _spots.TryGetValue(h.Key, out Spot was) && was.Forced && was.Shoulder > 0))
                    continue;

                if (n >= 2 && HipOnly(h) && !HipOneEach)
                {
                    // TEST 1179: hips only - a third hip weapon goes holster_hip_gap_m further
                    // out on a hip, never to a shoulder (unless hips take one weapon each).
                    bool right = (hipOnlyOut++ & 1) == 1;
                    if (!ToHipSpot(h, right, right ? HipGapM : -HipGapM))
                        continue;
                    h.Placed = true;
                    h.Where = (right ? "right" : "left") + " hip, hip weapon past the first two, " + Cm(HipGapM)
                              + " cm out (" + h.Holster + (h.Mirror ? ", mirrored" : "") + ")";
                    Remember(h, 0, right ? 1 : 0);
                    continue;
                }
                if (n++ >= 2)
                {
                    h.Placed = true;
                    if (held < _swordSlots.Length)
                        _swordSlots[held++] = k;
                    continue;
                }
                if (!ToHipSpot(h, n == 2, 0f))
                    continue;
                h.Where = (n == 2 ? "right" : "left") + " hip, sword #" + n + " (" + h.Holster + (h.Mirror ? ", mirrored" : "") + ")";
                Remember(h, 0, n == 2 ? 1 : 0);
            }
            return held;
        }

        /// <summary>2026-11-09 owner: daggers on their own, never counted with the swords - the
        /// first on the right hip, the second on the left, each at the Dagger class's saved pose
        /// (made on its holster_hip_base, by ToHipSpot as here); the third and fourth held back
        /// for the shoulders (SwordsToShoulders, after the swords). Returns how many are held.</summary>
        private static int DaggersToHips()
        {
            int n = 0, held = 0;
            for (int k = 0; k < Slots; k++)
            {
                Hung h = _hung[k];
                if (h == null || h.FitBone < 0 || Lead(k) != k || !Dagger(h))
                    continue;
                if (n++ >= 2)
                {
                    h.Placed = true;
                    if (held < _daggerSlots.Length)
                        _daggerSlots[held++] = k;
                    continue;
                }
                bool right = n == 1;
                if (!ToHipSpot(h, right, 0f))
                    continue;
                h.Where = (right ? "right" : "left") + " hip, dagger #" + n + " (" + h.Holster + (h.Mirror ? ", mirrored" : "") + ")";
                Remember(h, 0, right ? 1 : 0);
            }
            return held;
        }

        private static bool Dagger(Hung h) => h.Class == "Dagger";
        private static readonly int[] _daggerSlots = new int[4];

        /// <summary>TEST 1138: the third and fourth swords (or daggers) onto the shoulders left
        /// free (the owner's fill rule, NextShoulder), second on a shoulder when it holds one
        /// already; both full - a hip, holster_hip_gap_m further out.</summary>
        private static void SwordsToShoulders(int[] slots, int held, string what, Skeleton skeleton)
        {
            for (int i = 0; i < held; i++)
            {
                int k = slots[i];
                Hung h = _hung[k];
                if (h == null)
                    continue;
                int side = NextShoulder();
                if (side < 0 || _spine < 0 || MBItem.GetItemHolsterIndex(BackHolster) < 0)
                {
                    bool right = (i & 1) == 1;
                    if (!ToHipSpot(h, right, right ? HipGapM : -HipGapM))
                        continue;
                    h.Where = (right ? "right" : "left") + " hip, " + what + " #" + (i + 3) + " - both shoulders full, "
                              + Cm(HipGapM) + " cm out (" + h.Holster + (h.Mirror ? ", mirrored" : "") + ")";
                    Remember(h, 0, right ? 1 : 0);
                    continue;
                }

                Hang(h, BackHolster, _spine, false);
                h.Side = null;
                h.Move = Vec3.Zero;
                h.Overflow = false;
                ToShoulder(h, side == 0, TopRight(h, skeleton, h.Bone, h.Local[0]));
                h.Stack = _shoulders[side] > 0;
                TakeShoulder(h, side);
                h.Where = (side == 0 ? "left" : "right") + " shoulder, " + what + " #" + (i + 3)
                          + (h.Stack ? ", second - drawn with a stick or a thumbrest held" : "")
                          + " (" + h.Holster + (h.Mirror ? ", mirrored" : "") + ")";
                Remember(h, side + 1, -1);
            }
        }
        private static readonly int[] _swordSlots = new int[4];

        /// <summary>TEST 1138: hangs a sword on the left or right hip at HipSpot's origin, its own
        /// hip holster (holster_overflow_hip if the game hangs it elsewhere) mirrored as the side
        /// needs - blade down on either; lateral metres along the body's right.</summary>
        private static bool ToHipSpot(Hung h, bool right, float lateral)
        {
            // TEST 1179: the one-handed sword's own holster for every hip weapon - a mod's
            // holster (Shokuho's sword_left_hip_katana_1: yaw -67, through the belt) hung
            // its weapons at their own angle. The weapon's own holster only without it.
            // TEST 1182: a save keeps the holster it was made on (holster_hip_base_*); a save
            // from before the base was recorded was made on the weapon's own holster.
            string saved = SavedHipBase(h);
            bool ownBase = saved == null && HasHolsterSave(h) && h.FitHips;
            if (saved != null && h.FitHips && saved == h.FitHolster)
            {
                Hang(h, h.FitHolster, h.FitBone, true);
                h.Side = h.FitSide ?? "L";
            }
            else if (!ownBase && _pelvis >= 0 && MBItem.GetItemHolsterIndex(saved ?? OverflowHip) >= 0)
            {
                Hang(h, saved ?? OverflowHip, _pelvis, true);
                h.Side = (saved ?? OverflowHip).Contains("right_hip") ? "R" : "L";
            }
            else if (h.FitHips)
            {
                Hang(h, h.FitHolster, h.FitBone, true);
                h.Side = h.FitSide ?? "L";
            }
            else
            {
                return false;
            }
            h.Mirror = (h.Side == "L") == right;
            h.Stack = h.Overflow = false;
            h.Lateral = lateral;
            Vec3 spot = Holster(HipSpot).origin, own = Holster(h.Holster).origin;
            h.Move = (right ? Flip(spot, MirrorAxis) : spot) - (h.Mirror ? Flip(own, MirrorAxis) : own);
            return true;
        }


        /// <summary>TEST 1108: the game's own spots. Every weapon not picked in the
        /// Holsters tab hangs on the holster the engine hangs it on - not ranked, moved
        /// or mirrored (a throwing stack on its first holster, TEST 1102; a quiver as the
        /// engine hangs it). Two on one shoulder: the later by rank (the shield, long
        /// weapons, the rest) then slot is that shoulder's second, taken with a stick or
        /// a thumbrest held (TEST 1106/1107). TEST 1109: the sides follow NextShoulder's
        /// rule; a weapon sent to the other shoulder is mirrored there, a second gets the
        /// stack offset.
        /// Decided afresh every tick: the engine's spots and TopRight do not move.</summary>
        private static void AssignGame(Skeleton skeleton, MatrixFrame agentFrame)
        {
            for (int rank = -1; rank < 5; rank++)
            {
                for (int k = 0; k < Slots; k++)
                {
                    Hung h = _hung[k];
                    if (h == null || h.Placed || h.FitBone < 0 || h.Rank != rank || Lead(k) != k)
                        continue;

                    Hang(h, h.FitHolster, h.FitBone, h.FitHips);
                    h.Side = h.FitHips ? h.FitSide : null;
                    h.Mirror = h.Overflow = h.Stack = false;
                    h.Lateral = 0f;
                    // TEST 1135: a hip-hung two-handed sword goes on a shoulder with the toggle on.
                    bool lift = h.FitHips && h.TwoSword && h.Long;
                    ToHip(h);
                    if ((lift || (!h.Hips && !h.FitHips && ToBack(h))) && _spine >= 0 && MBItem.GetItemHolsterIndex(BackHolster) >= 0)
                    {
                        Hang(h, BackHolster, _spine, false);
                        h.Side = null;
                    }
                    int place = PlaceOf(h, skeleton, agentFrame);
                    if (h.Hips || place < 0 || rank < 0)
                    {
                        h.Where = "game's spot (" + h.FitHolster + ")";
                        Remember(h, 0, place >= 2 && rank >= 0 ? place - 2 : -1);
                        continue;
                    }

                    // TEST 1109: the owner's shoulder rule here too - only a weapon the
                    // rule sends to the other shoulder leaves the game's spot.
                    int side = NextShoulder();
                    if (side < 0)
                    {
                        h.Where = "game's spot (" + h.FitHolster + "), both shoulders full";
                        Remember(h, 0, -1);
                        continue;
                    }
                    if (side != place)
                        ToShoulder(h, side == 0, TopRight(h, skeleton, h.Bone, h.Local[0]));
                    h.Stack = _shoulders[side] > 0;
                    TakeShoulder(h, side);
                    h.Where = "game's spot (" + h.Holster + (side != place ? ", moved over" : "") + "), "
                              + (side == 0 ? "left" : "right") + " shoulder"
                              + (h.Stack ? ", second - drawn with a stick or a thumbrest held" : "");
                    Remember(h, side + 1, -1);
                }
            }
        }

        private static void TakeShoulder(Hung h, int side) => _shoulders[side]++;

        /// <summary>TEST 1109, the owner's rule: one shoulder weapon goes left, two one on
        /// each, three two left and one right, four two on each; -1 when both hold two.
        /// Always from the left: OffController swaps with every grab (TEST 1011), and the
        /// whole layout flipped sides each second - "both shoulders give the crossbow".</summary>
        private static int NextShoulder()
        {
            if (_shoulders[0] <= _shoulders[1] && _shoulders[0] < 2)
                return 0;
            return _shoulders[1] < 2 ? 1 : -1;
        }

        /// <summary>TEST 1070: the v0.2.7 assignment - where the engine hangs each
        /// item; a one-hander whose hip is taken goes to the other one if that is
        /// free. The stack of a throwing weapon hangs with its first slot.</summary>
        private static void AssignClassic()
        {
            bool left = false, right = false;
            for (int k = 0; k < Slots; k++)
            {
                Hung h = _hung[k];
                if (h == null || h.FitBone < 0)
                    continue;

                int lead = Lead(k);
                Hung from = _hung[lead];
                if (lead != k)
                {
                    if (from.Bone >= 0)
                    {
                        Hang(h, from.Holster, from.Bone, from.Hips);
                        h.Side = from.Side;
                        h.Mirror = from.Mirror;
                        h.Stack = false;
                        h.Lateral = 0f;
                    }
                    continue;
                }

                Hang(h, h.FitHolster, h.FitBone, h.FitHips);
                h.Side = h.FitHips ? h.FitSide : null;
                h.Mirror = h.Stack = false;
                h.Lateral = 0f;
                h.Where = h.FitHolster;
                if (h.Side == null)
                    continue;

                bool isLeft = h.Side == "L";
                if (h.OneHanded && (isLeft ? left : right) && !(isLeft ? right : left))
                    h.Mirror = true;
                if (isLeft != h.Mirror)
                    left = true;
                else
                    right = true;
            }
        }

        /// <summary>TEST 1070: the Holsters tab's spot - 1/2 the left/right shoulder,
        /// 3/4 the left/right hip, 5 where the engine hangs it. A hip weapon goes
        /// on the back on holster_zone_back (spine2), a back weapon on the hip on
        /// holster_overflow_hip; either is mirrored to the side asked for.</summary>
        private static void Force(Hung h, int zone, Skeleton skeleton, MatrixFrame agentFrame)
        {
            h.Side = null;
            h.Mirror = h.Stack = false;
            h.Lateral = 0f;
            h.Overflow = false;

            if (zone == 1 || zone == 2)
            {
                bool left = zone == 1;
                if (ToBack(h))
                {
                    if (_spine < 0 || MBItem.GetItemHolsterIndex(BackHolster) < 0)
                        zone = 5;
                    else
                    {
                        Hang(h, BackHolster, _spine, false);
                        ToShoulder(h, left, TopRight(h, skeleton, h.Bone, h.Local[0]));
                    }
                }
                else
                {
                    Hang(h, h.FitHolster, h.FitBone, false);
                    ToShoulder(h, left, TopRight(h, skeleton, h.FitBone, h.FitLocal));     // a shield's face never turns in
                }

                if (zone != 5)
                {
                    h.Place = left ? 0 : 1;
                    h.Where = (left ? "left" : "right") + " shoulder - your pick (" + h.Holster + (h.Mirror ? ", mirrored" : "")
                              + (h.Lateral != 0f && h.Rank != 0 ? ", moved out from the spine" : "") + ")";
                    Remember(h, left ? 1 : 2, -1, true);
                    return;
                }
            }
            else if (zone == 3 || zone == 4)
            {
                bool left = zone == 3;
                if (h.FitHips)
                {
                    Hang(h, h.FitHolster, h.FitBone, true);
                    h.Side = h.FitSide ?? "L";
                }
                else if (_pelvis >= 0 && MBItem.GetItemHolsterIndex(OverflowHip) >= 0)
                {
                    Hang(h, OverflowHip, _pelvis, true);
                    h.Side = "L";
                }
                else
                {
                    zone = 5;
                }

                if (zone != 5)
                {
                    h.Mirror = (h.Side == "L") != left;
                    h.Place = left ? 2 : 3;
                    h.Where = (left ? "left" : "right") + " hip - your pick (" + h.Holster + (h.Mirror ? ", mirrored" : "") + ")";
                    Remember(h, 0, left ? 0 : 1, true);
                    return;
                }
            }

            Hang(h, h.FitHolster, h.FitBone, h.FitHips);
            h.Side = h.FitHips ? h.FitSide : null;
            h.Place = PlaceOf(h, skeleton, agentFrame);
            h.Where = "game's own spot - your pick (" + h.FitHolster + ")";
            Remember(h, 0, -1, true);
        }

        /// <summary>TEST 1070: which side the item hangs on - for a hip, where its
        /// holster sits; for the back, where its upper end is.</summary>
        private static int PlaceOf(Hung h, Skeleton skeleton, MatrixFrame agentFrame)
        {
            if (h.Bone < 0 || h.Local.Count == 0)
                return -1;
            MatrixFrame local = h.Mirror ? Mirror(h.Local[0], MirrorAxis) : h.Local[0];
            if (!h.Hips)
                return h.Lateral != 0f ? (h.Lateral < 0f ? 0 : 1) : TopLeft(h, skeleton, agentFrame, h.Bone, local) ? 0 : 1;

            MatrixFrame bone = agentFrame.TransformToParent(skeleton.SafeGetBoneEntitialFrameWithIndex(h.Bone));
            return Vec3.DotProduct(bone.TransformToParent(local.origin) - bone.origin, agentFrame.rotation.s) < 0f ? 2 : 3;
        }

        /// <summary>TEST 1022: where an item hangs, by item id, for the session.</summary>
        private sealed class Spot
        {
            public string Holster, Side, Where;
            public sbyte Bone;
            public bool Hips, Mirror;
            public bool Forced;                 // TEST 1070: picked in the Holsters tab
            public bool Stack;                  // TEST 1100: second on its shoulder
            public float Lateral;
            public Vec3 Move;                   // TEST 1138: Hung.Move
            public int Shoulder;                // 0 none, 1 left, 2 right
            public int Hip;                     // -1 none, 0 left, 1 right
            public int Place;                   // Hung.Place, -1 = measure it
            public int Seen = -1;               // the measured Place, for the holster map out of a mission
        }

        private static readonly Dictionary<string, Spot> _spots = new Dictionary<string, Spot>();

        private static void Remember(Hung h, int shoulder, int hip, bool forced = false)
        {
            h.Placed = true;
            _spots[h.Key] = new Spot
            {
                Holster = h.Holster, Side = h.Side, Where = h.Where, Bone = h.Bone, Hips = h.Hips,
                Mirror = h.Mirror, Lateral = h.Lateral, Move = h.Move, Shoulder = shoulder, Hip = hip, Forced = forced, Stack = h.Stack,
                Place = forced ? h.Place : shoulder == 1 ? 0 : shoulder == 2 ? 1 : hip == 0 ? 2 : hip == 1 ? 3 : -1,
            };
        }

        /// <summary>TEST 1020: whether the item's upper end, hung where the engine put
        /// it, is over the left shoulder - the end a hand reaches for.</summary>
        private static bool TopLeft(Hung h, Skeleton skeleton, MatrixFrame agentFrame) =>
            TopLeft(h, skeleton, agentFrame, h.FitBone, h.FitLocal);

        private static bool TopLeft(Hung h, Skeleton skeleton, MatrixFrame agentFrame, sbyte boneIndex, MatrixFrame local) =>
            TopRight(h, skeleton, boneIndex, local) < 0f;

        /// <summary>TEST 1104: how far right of its bone the item's upper end hangs,
        /// metres, measured in the bone's own axes nearest the body's right and up -
        /// so the chest turning and bending under the head drops out. 1020 measured it
        /// against the agent's frame: a longbow on bow_back_longbow has its top on the
        /// spine, and its side ('mirrored' or not) flipped every 0.3 s.</summary>
        private static float TopRight(Hung h, Skeleton skeleton, sbyte boneIndex, MatrixFrame local)
        {
            Mat3 bone = skeleton.SafeGetBoneEntitialFrameWithIndex(boneIndex).rotation;
            int right = BoneAxis(bone, 0, out float rightSign), up = BoneAxis(bone, 2, out float upSign);
            Vec3 size = h.BoxMax - h.BoxMin, centre = (h.BoxMin + h.BoxMax) * 0.5f;
            int axis = size.x >= size.y && size.x >= size.z ? 0 : size.y >= size.z ? 1 : 2;
            Vec3 a = local.TransformToParent(VrBlade.SetComp(centre, axis, VrBlade.Comp(h.BoxMin, axis)));
            Vec3 b = local.TransformToParent(VrBlade.SetComp(centre, axis, VrBlade.Comp(h.BoxMax, axis)));
            Vec3 top = VrBlade.Comp(a, up) * upSign >= VrBlade.Comp(b, up) * upSign ? a : b;
            return VrBlade.Comp(top, right) * rightSign;
        }

        /// <summary>Which of the bone's axes (0 s, 1 f, 2 u) lies nearest the entity's
        /// x (0, right) or z (2, up), and which way.</summary>
        private static int BoneAxis(Mat3 bone, int entityAxis, out float sign)
        {
            int best = 0;
            float most = -1f;
            sign = 1f;
            for (int i = 0; i < 3; i++)
            {
                float c = VrBlade.Comp(i == 0 ? bone.s : i == 1 ? bone.f : bone.u, entityAxis);
                if (Math.Abs(c) > most)
                {
                    most = Math.Abs(c);
                    best = i;
                    sign = c < 0f ? -1f : 1f;
                }
            }
            return best;
        }

        /// <summary>TEST 1104: the item onto this shoulder. Over a shoulder already, it is
        /// mirrored to the other if need be; hanging down the spine's middle (within
        /// holster_centre_m - a longbow), it is moved out like the shield (TEST 1021),
        /// which no mirror could do.</summary>
        private static void ToShoulder(Hung h, bool left, float topRight)
        {
            if (h.Rank == 0 || Math.Abs(topRight) < CentreM)
            {
                h.Mirror = false;
                h.Lateral = left ? -ShieldSideM : ShieldSideM;
            }
            else
            {
                h.Mirror = left != topRight < 0f;
                h.Lateral = 0f;
            }
        }

        private static readonly float CentreM = VrConfig.Float("holster_centre_m", 0.06f);

        /// <summary>The upper end of the item's long axis, world, for the item at this frame.</summary>
        private static Vec3 Top(Hung h, MatrixFrame item)
        {
            Vec3 size = h.BoxMax - h.BoxMin, centre = (h.BoxMin + h.BoxMax) * 0.5f;
            int axis = size.x >= size.y && size.x >= size.z ? 0 : size.y >= size.z ? 1 : 2;
            Vec3 a = item.TransformToParent(VrBlade.SetComp(centre, axis, VrBlade.Comp(h.BoxMin, axis)));
            Vec3 b = item.TransformToParent(VrBlade.SetComp(centre, axis, VrBlade.Comp(h.BoxMax, axis)));
            return a.z >= b.z ? a : b;
        }

        /// <summary>The copies' frames for hanging on this holster of this bone (a
        /// single look takes the item's HolsterPositionShift - see Fit).</summary>
        private static void Hang(Hung h, string holster, sbyte bone, bool hips)
        {
            if (h.Bone == bone && h.Holster == holster)
                return;

            h.Bone = bone;
            h.Holster = holster;
            h.Hips = hips;
            MatrixFrame local = Holster(holster);
            if (h.SingleLook)
                local.origin = local.TransformToParent(SwordHolster(holster) && hips && !SwordHolster(h.FitHolster) ? HipWeaponShift : h.Shift);
            for (int m = 0; m < h.Local.Count; m++)
                h.Local[m] = local;
        }

        /// <summary>2026-11-09 owner ("the axe sits high on the left hip, not like the swords"):
        /// a weapon the game does not hang on a sword holster takes the sword's shift on the sword
        /// hip spots - its own is for its own holster (OneHandedAxe 0,0,-0.45 hangs it by the head
        /// through a ring, Mace -0.40), sword and dagger templates 0,0,-0.1.</summary>
        private static bool SwordHolster(string holster) => holster != null && holster.StartsWith("sword_", StringComparison.Ordinal);
        private static readonly Vec3 HipWeaponShift =
            VrBow.ParseZone(VrConfig.String("holster_hip_weapon_shift", "0,0,-0.1")) ?? new Vec3(0f, 0f, -0.1f);

        /// <summary>TEST 1020: this slot's weapon hangs on a hip (a shoulder draw is
        /// instant, without a glide). TEST 1070: classic glides every draw.</summary>
        internal static bool OnHips(EquipmentIndex slot)
        {
            int k = (int)slot;
            return k >= 0 && k < Slots && _hung[k] != null && (_hung[k].Hips || Classic);
        }

        private static Hung Build(int k, ItemObject item, int amount, List<MetaMesh> metas, Scene scene, bool sheathOnly = false)
        {
            GameEntity entity = _entity[k];
            if (entity == null)
            {
                entity = GameEntity.CreateEmptyDynamic(scene, false);
                _entity[k] = entity;
            }

            var h = new Hung
            {
                ItemId = item.StringId,
                Name = item.Name?.ToString() ?? item.StringId,
                Class = item.PrimaryWeapon != null ? item.PrimaryWeapon.WeaponClass.ToString() : item.ItemType.ToString(),
                Amount = amount,
                OneHanded = item.ItemType == ItemObject.ItemTypeEnum.OneHandedWeapon,
                Thrown = item.ItemType == ItemObject.ItemTypeEnum.Thrown,
                FitSide = SideOf(item),
                SingleLook = metas.Count == 1,
                Shift = item.HolsterPositionShift,
            };

            // TEST 334: a slot can carry several LOOKS of one item - the single
            // weapon (item 'mesh') and its holster with the weapon in it (a
            // quiver of arrows: mesh="arrow_bl_b", holster_mesh=
            // "arrow_bl_b_quiver"; a bundle of javelins) - and the engine shows
            // one per state by mask. Hung up, that is the holster look, which
            // contains the weapon, so the LARGEST. Copying them all drew a lone
            // arrow sticking out of the quiver and a second javelin.
            // TEST 412: by NAME where the item names its holster look (HolsterLook).
            string why = null;
            MetaMesh keep = metas.Count > 1 ? HolsterLook(item, metas, out why) : null;
            if (keep != null)
                VrLog.Info("TEST 334 [" + (EquipmentIndex)k + "] '" + item.StringId + "': " + metas.Count
                           + " looks (" + Sizes(metas) + "); hanging '" + keep.GetName() + "' (TEST 412: " + why + ").");

            foreach (MetaMesh meta in metas)
            {
                if (keep != null && meta != keep)
                    continue;

                MetaMesh copy = meta.CreateCopy();
                if (copy == null)
                    continue;

                int n = copy.MeshCount;
                for (int i = 0; i < n && i < 32; i++)
                    copy.SafeGetMeshAtIndex(i)?.SetVisibilityMask((VisibilityMaskFlags)33);

                copy.Frame = MatrixFrame.Identity;
                VrSkinnedWeapon.Opaque(copy);
                if (h.Copies.Count == 0)
                    Box(copy, out h.BoxMin, out h.BoxMax);
                entity.AddMultiMesh(copy, true);
                h.Copies.Add(copy);
                h.Local.Add(MatrixFrame.Identity);
            }

            // TEST 350: the sheath, from the same View helpers OnGetWeaponData
            // uses - non-batched, for a dynamic entity.
            if (OwnsSheath(item) && !sheathOnly)   // TEST 1614: a sheath-only hang IS the sheath
            {
                h.LookFull = AddLook(entity, item.GetHolsterWithWeaponMeshCopy(false));
                h.LookEmpty = AddLook(entity, item.GetHolsterMeshCopy());

                // TEST 1025: what is seen is the quiver - the face and body hides
                // measure it, not the bare arrow kept as the copy.
                if (Quiver(item) && h.LookFull != null)
                    Box(h.LookFull, out h.BoxMin, out h.BoxMax);
            }

            // TEST 825: the whole visible item - the full sheath, or every bare copy.
            h.GrabMin = h.BoxMin;
            h.GrabMax = h.BoxMax;
            if (h.LookFull != null)
                Box(h.LookFull, out h.GrabMin, out h.GrabMax);
            Vec3 raw = h.GrabMax - h.GrabMin, rawMin = h.GrabMin;
            bool engine = false;
            if (h.LookFull != null)
                engine = GrabBox(h.LookFull, out h.GrabMin, out h.GrabMax);
            else
            {
                foreach (MetaMesh copy in h.Copies)
                {
                    if (!GrabBox(copy, out Vec3 lo, out Vec3 hi))
                        continue;
                    h.GrabMin = engine ? Vec3.Vec3Min(h.GrabMin, lo) : lo;
                    h.GrabMax = engine ? Vec3.Vec3Max(h.GrabMax, hi) : hi;
                    engine = true;
                }
            }
            Vec3 grab = h.GrabMax - h.GrabMin;
            h.LongBase = LongItem(item, Math.Max(grab.x, Math.Max(grab.y, grab.z)));
            // TEST 1136: any usage - a bastard sword's PRIMARY usage is the one-handed one
            // (northern_2hsword_t4), so it was missed and took the OneHandedSword class's
            // hip pick. Its class for the tab's picks is TwoHandedSword too.
            h.TwoSword = item.ItemType == ItemObject.ItemTypeEnum.TwoHandedWeapon && item.Weapons != null
                         && item.Weapons.Any(w => w.WeaponClass == WeaponClass.TwoHandedSword);
            if (h.TwoSword)
                h.Class = WeaponClass.TwoHandedSword.ToString();
            h.Long = h.TwoSword ? TwoSwordShoulder : h.LongBase;
            h.Rank = Rank(item.ItemType, h.Long);
            VrLog.Info(string.Format(CultureInfo.InvariantCulture,
                "TEST 825 [{0}] '{1}': grab body = the {2}'s {3} box {4:F2} x {5:F2} x {6:F2} m from ({7:F2},{8:F2},{9:F2}) "
                + "(raw part union {10:F2} x {11:F2} x {12:F2} from ({13:F2},{14:F2},{15:F2})), plus holster_grab_m {16:F2} on the hips / "
                + "holster_shoulder_grab_m {17:F2} elsewhere; long items as a tube along their length.",
                (EquipmentIndex)k, h.ItemId, h.LookFull != null ? "sheath" : "item", engine ? "engine" : "raw",
                grab.x, grab.y, grab.z, h.GrabMin.x, h.GrabMin.y, h.GrabMin.z,
                raw.x, raw.y, raw.z, rawMin.x, rawMin.y, rawMin.z, GrabM, ShoulderGrabM));

            entity.SetVisibilityExcludeParents(false);
            _hung[k] = h;
            VrLog.Info("TEST 328b [" + (EquipmentIndex)k + "] '" + h.ItemId + "': " + h.Copies.Count
                       + " mesh(es) copied to hang visibly (the slot carries " + Sizes(metas) + ")"
                       + (h.FitSide != null ? ", " + h.FitSide + " hip" : "")
                       + (h.LookFull != null || h.LookEmpty != null
                           ? "; TEST 350 sheath '" + Name(h.LookFull) + "', empty '" + Name(h.LookEmpty) + "'"
                           : "") + ".");
            return h;
        }

        /// <summary>TEST 350: an item whose sheath is ours - not thrown, and crafted
        /// or (TEST 461) naming a holster look in its XML (SheathPatch strips the
        /// engine's for exactly these). A bow's is the bow in its holder
        /// (composite_steppe_bow: 'shortbow_d_holster_weapon'): left to the engine,
        /// it hung beside our copy of the bare bow - two bows on the hip.</summary>
        internal static bool OwnsSheath(ItemObject item)
        {
            return item != null && item.PrimaryWeapon != null
                   && (Quiver(item) || (!item.PrimaryWeapon.IsConsumable
                       && (item.WeaponDesign != null || !string.IsNullOrEmpty(item.HolsterMeshName)
                           || !string.IsNullOrEmpty(item.HolsterWithWeaponMeshName))));
        }

        /// <summary>TEST 1025: arrows and bolts - their quiver is ours too. The engine
        /// placed it from the ANIMATION's bones, and diving pitched those head-down:
        /// "only the quiver" floated over the player.</summary>
        private static bool Quiver(ItemObject item) =>
            (item.ItemType == ItemObject.ItemTypeEnum.Arrows || item.ItemType == ItemObject.ItemTypeEnum.Bolts)
            && (!string.IsNullOrEmpty(item.HolsterWithWeaponMeshName) || !string.IsNullOrEmpty(item.HolsterMeshName));

        /// <summary>TEST 1102: a throwing weapon - the engine's bundle (SheathPatch strips
        /// it) gives way to one bare weapon of ours, so the stack has one pose.</summary>
        internal static bool OwnsBundle(ItemObject item) =>
            item != null && item.ItemType == ItemObject.ItemTypeEnum.Thrown;

        /// <summary>TEST 466: a quiver's look is not on its slot entity - only the
        /// bare arrow and the FLYING one are (bodkin_arrows_a: 'arrow_bl_b',
        /// 'arrow_bl_flying' 3.14 m - TEST 412's "largest" fallback hung that,
        /// the long stick out of the quiver). The engine draws the quiver itself
        /// (WeaponData.HolsterMeshWithWeapon, left on for anything thrown or
        /// shot), so nothing of ours hangs for it.</summary>
        private static bool EngineHangsLook(ItemObject item, List<MetaMesh> metas)
        {
            if (item.PrimaryWeapon == null || !item.PrimaryWeapon.IsConsumable || Quiver(item) || OwnsBundle(item)
                || (string.IsNullOrEmpty(item.HolsterWithWeaponMeshName) && string.IsNullOrEmpty(item.HolsterMeshName)))
                return false;

            foreach (MetaMesh meta in metas)
            {
                string name = meta.GetName();
                if (name != item.MultiMeshName && name != item.FlyingMeshName)
                    return false;
            }

            if (_engineLooks.Add(item.StringId))
                VrLog.Info("TEST 466: '" + item.StringId + "' has only its bare and flying looks on the slot ("
                           + Sizes(metas) + "); the engine hangs its holster look '"
                           + item.HolsterWithWeaponMeshName + "', so nothing of ours does.");
            return true;
        }

        private static readonly HashSet<string> _engineLooks = new HashSet<string>();

        private static MetaMesh AddLook(GameEntity entity, MetaMesh look)
        {
            if (look == null)
                return null;

            int n = look.MeshCount;
            for (int i = 0; i < n && i < 32; i++)
                look.SafeGetMeshAtIndex(i)?.SetVisibilityMask((VisibilityMaskFlags)33);
            look.Frame = MatrixFrame.Identity;
            entity.AddMultiMesh(look, true);
            return look;
        }

        private static string Name(MetaMesh meta) => meta == null ? "-" : meta.GetName();

        private static void SetFrame(MetaMesh meta, MatrixFrame frame)
        {
            if (meta != null && !Same(meta.Frame, frame))
                meta.Frame = frame;
        }

        /// <summary>Which of the slot's looks are drawn: the sheath with the
        /// blade in it, the empty sheath, the bare weapon.</summary>
        private static void Looks(Hung h, bool full, bool empty, bool bare)
        {
            if (h.LookFull != null)
                SetShown(h.LookFull, full, ref h.FullShown);
            if (h.LookEmpty != null)
                SetShown(h.LookEmpty, empty, ref h.EmptyShown);
            foreach (MetaMesh copy in h.Copies)
                SetShown(copy, bare, ref h.WeaponShown);
        }

        /// <summary>TEST 350, once per item: how far the bare blade's centre at
        /// home sits from the full sheath's. A few cm = the blade glides into the
        /// sheath; much more = holster_look_shift is the other way.</summary>
        private static void CheckLook(Hung h, int k)
        {
            if (h.LookChecked || h.LookFull == null || h.Copies.Count == 0)
                return;
            h.LookChecked = true;

            Box(h.LookFull, out Vec3 lo, out Vec3 hi);
            MatrixFrame sheathAt = LookShift ? h.Local[0] : Holster(h.Holster);
            Vec3 sheath = sheathAt.TransformToParent((lo + hi) * 0.5f);
            Vec3 blade = h.Local[0].TransformToParent((h.BoxMin + h.BoxMax) * 0.5f);
            VrLog.Info("TEST 350 [" + (EquipmentIndex)k + "] '" + h.ItemId + "': our sheath '" + Name(h.LookFull)
                       + "' (" + Size(h.LookFull).ToString("F2", CultureInfo.InvariantCulture) + " m) hangs at '"
                       + h.Holster + "'; the bare blade's centre sits "
                       + (sheath - blade).Length.ToString("F3", CultureInfo.InvariantCulture)
                       + " m from the sheath's (a few cm = it slides in; holster_look_shift "
                       + (LookShift ? "1" : "0") + ").");
        }

        /// <summary>Which of the item's holsters, on which bone, puts it where
        /// the engine has it (TEST 328: 0.000 m when right).</summary>
        private static void Fit(Hung h, ItemObject item, Skeleton skeleton, MatrixFrame agentFrame,
                                MatrixFrame entityGlobal, int k)
        {
            h.FitTries++;
            string[] holsters = item.ItemHolsters;
            if (holsters == null)
                return;

            float best = float.MaxValue;
            sbyte bestBone = -1;
            string bestName = null;
            int bones = skeleton.GetBoneCount();

            foreach (string name in holsters)
            {
                if (string.IsNullOrEmpty(name))
                    continue;

                MatrixFrame holster = Holster(name);
                for (sbyte b = 0; b < bones; b++)
                {
                    Vec3 at = agentFrame.TransformToParent(
                        skeleton.SafeGetBoneEntitialFrameWithIndex(b).TransformToParent(holster)).origin;
                    float d = (at - entityGlobal.origin).Length;
                    if (d < best)
                    {
                        best = d;
                        bestBone = b;
                        bestName = name;
                    }
                }
            }

            if (best <= FitM)
            {
                // TEST 1102: every slot of a throwing weapon on the item's FIRST holster.
                // The engine gives each slot its own (throwing_axe, throwing_axe_2); when
                // slot 2 was thrown and rebuilt, slot 3 led on its own, and a pose placed
                // by hand on throwing_axe landed on throwing_axe_2 - "each axe has its own
                // holster". Same bone: the item's holsters are one family.
                string firstListed = Array.Find(holsters, n => !string.IsNullOrEmpty(n));
                if (h.Thrown && firstListed != null && firstListed != bestName
                    && MBItem.GetItemHolsterIndex(firstListed) >= 0)
                {
                    VrLog.Info("TEST 1102 [" + (EquipmentIndex)k + "] '" + h.ItemId + "': the engine hangs this slot on '"
                               + bestName + "'; it hangs on '" + firstListed + "' like the rest of its stack.");
                    bestName = firstListed;
                }

                h.FitBone = bestBone;
                h.FitHolster = bestName;
                h.FitHips = skeleton.SafeGetBoneName(bestBone) == "pelvis";

                // The item hangs at the holster. A weapon that IS its own look
                // (a shield, a sword) is shifted by its HolsterPositionShift in
                // the holster's space (the shield's fresh metamesh had it,
                // TEST 328). A holster look (quiver, javelin bundle) is not: the
                // shift places the WEAPON inside it (bodkin arrows: 0.15 m), and
                // applied to the quiver it rode 15 cm up the back (TEST 335).
                Hang(h, bestName, bestBone, h.FitHips);
                h.FitLocal = h.Local[0];

                VrLog.Info("TEST 328b [" + (EquipmentIndex)k + "] '" + h.ItemId + "' hangs on '" + bestName
                           + "' from bone '" + skeleton.SafeGetBoneName(bestBone) + "' ("
                           + best.ToString("F3", CultureInfo.InvariantCulture) + " m).");
            }
            else if (h.FitTries == MaxFitTries)
            {
                VrLog.Info("TEST 328b [" + (EquipmentIndex)k + "] '" + h.ItemId + "': no holster x bone came within "
                           + FitM.ToString("F2", CultureInfo.InvariantCulture) + " m (best "
                           + best.ToString("F3", CultureInfo.InvariantCulture) + "); it stays where the engine puts it.");
            }
        }

        private static MatrixFrame Holster(string name)
        {
            if (!_holsters.TryGetValue(name, out MatrixFrame frame))
            {
                int index = MBItem.GetItemHolsterIndex(name);
                frame = index >= 0 ? MBItem.GetHolsterFrameByIndex(index) : MatrixFrame.Identity;
                _holsters[name] = frame;
            }
            return frame;
        }

        /// <summary>TEST 1020: who gets a shoulder first - TEST 1021: the shield,
        /// then TEST 1100: the long sticks, then the rest of the heavy weapons.</summary>
        private static int Rank(ItemObject.ItemTypeEnum type, bool longItem)
        {
            switch (type)
            {
                case ItemObject.ItemTypeEnum.Shield:
                    return 0;
                case ItemObject.ItemTypeEnum.Arrows:
                case ItemObject.ItemTypeEnum.Bolts:
                    return -1;          // TEST 1025: a quiver stays where the engine hangs it
            }

            if (longItem)
                return 1;
            switch (type)
            {
                case ItemObject.ItemTypeEnum.TwoHandedWeapon:
                case ItemObject.ItemTypeEnum.Polearm:
                case ItemObject.ItemTypeEnum.Bow:
                case ItemObject.ItemTypeEnum.Crossbow:
                    return 2;
                case ItemObject.ItemTypeEnum.Thrown:
                    return 3;
                default:
                    return 4;
            }
        }

        /// <summary>TEST 1100 ("anything with a long stick that will not go well on a
        /// hip"): shoulders only - polearms (spears too), two-handers no hand can hold
        /// alone, javelins, and anything holster_long_m or longer (a longbow). A
        /// two-hander one hand can hold is fine on a hip, and so are one-handers.</summary>
        private static bool LongItem(ItemObject item, float length)
        {
            switch (item.ItemType)
            {
                case ItemObject.ItemTypeEnum.Shield:
                case ItemObject.ItemTypeEnum.OneHandedWeapon:
                case ItemObject.ItemTypeEnum.Arrows:
                case ItemObject.ItemTypeEnum.Bolts:
                    return false;
                case ItemObject.ItemTypeEnum.Polearm:
                    return true;
                case ItemObject.ItemTypeEnum.TwoHandedWeapon:
                    return !OneHandable(item);
                case ItemObject.ItemTypeEnum.Crossbow:
                    // TEST 1106: heavy crossbows (the game's usage "crossbow" - Heavy Crossbow,
                    // Arbalest, Heavy Peasant) on the shoulders only; "crossbow_light" and
                    // "crossbow_fast" are fine on a hip.
                    if (item.PrimaryWeapon?.ItemUsage == "crossbow")
                        return true;
                    break;
            }

            return length >= LongM || item.PrimaryWeapon?.WeaponClass == WeaponClass.Javelin;
        }

        private static bool OneHandable(ItemObject item)
        {
            if (item.Weapons == null)
                return false;
            foreach (WeaponComponentData usage in item.Weapons)
            {
                if (!usage.WeaponFlags.HasAnyFlag(WeaponFlags.NotUsableWithOneHand))
                    return true;
            }
            return false;
        }

        private static string SideOf(ItemObject item)
        {
            if (item.ItemHolsters == null)
                return null;

            foreach (string name in item.ItemHolsters)
            {
                if (name == null)
                    continue;
                if (name.Contains("left_hip"))
                    return "L";
                if (name.Contains("right_hip"))
                    return "R";
            }
            return null;
        }

        /// <summary>Not learned yet: the copies on the engine's own entity frame
        /// (never its mesh frames - TEST 328c), shifted like a learned one.</summary>
        private static bool Place(Hung h, GameEntity entity, Agent agent, int k)
        {
            WeakGameEntity e = agent.SafeGetWeaponEntityFromEquipmentSlot((EquipmentIndex)k);
            ItemObject item = agent.Equipment[(EquipmentIndex)k].Item;
            if (!e.IsValid || item == null)
                return false;

            MatrixFrame shift = MatrixFrame.Identity;
            if (h.SingleLook)
                shift.origin = item.HolsterPositionShift;
            foreach (MetaMesh copy in h.Copies)
                SetFrame(copy, shift);
            SetFrame(h.LookFull, MatrixFrame.Identity);
            SetFrame(h.LookEmpty, MatrixFrame.Identity);
            Looks(h, full: h.LookFull != null, empty: false, bare: h.LookFull == null);

            MatrixFrame at = e.GetGlobalFrame();
            h.Home = at.TransformToParent(shift);
            h.GrabHome = h.LookFull != null ? at : h.Home;
            h.HaveHome = true;
            entity.SetGlobalFrame(in at, isTeleportation: true);
            return true;
        }

        /// <summary>The held weapon's visual (VrSkinnedWeapon's entity times its
        /// mesh frame), for whichever hand holds this slot.</summary>
        private static bool HandVisual(Agent agent, EquipmentIndex slot, out MatrixFrame visual) =>
            HandVisual(agent, slot, out visual, out _);

        /// <summary>TEST 1083: with the hand's grip point too - the entity's origin,
        /// which Drive puts in the palm.</summary>
        private static bool HandVisual(Agent agent, EquipmentIndex slot, out MatrixFrame visual, out Vec3 grip)
        {
            visual = MatrixFrame.Identity;
            grip = Vec3.Zero;
            HandRole role = slot == agent.GetOffhandWieldedItemIndex() ? HandRole.Off : HandRole.Main;
            if (!VrSkinnedWeapon.TryGetVisual(role, out MatrixFrame world, out List<MetaMesh> meshes, out int _, out string _)
                || meshes == null || meshes.Count == 0)
                return false;

            visual = world.TransformToParent(meshes[0].Frame);
            grip = world.origin;
            return true;
        }

        /// <summary>TEST 335: whether the hung look comes within holster_clear_m
        /// of the eyes - a javelin bundle on the back reached into the view on
        /// a horse, where the camera sits 0.10 m back (TEST 307).</summary>
        private static bool InFace(Hung h, MatrixFrame entityWorld)
        {
            // TEST 467: only the back's weapons reach the eyes on their own (TEST
            // 335's javelins). A hip bow's upper limb came within holster_clear_m
            // of a head bent down to look at it, and the bow vanished.
            // 2026-11-09 owner: a dagger on a shoulder is never drawn - it floated in the air
            // by the shoulder as the head turned. Still grabbed there (grab is by frame).
            if (!h.Hips && Dagger(h))
                return true;
            if (h.Hips || !VrCameraDriver.HasPose || h.Copies.Count == 0 || h.BoxMax.x < h.BoxMin.x)
                return false;

            MatrixFrame look = entityWorld.TransformToParent(h.Copies[0].Frame);
            Vec3 eye = look.TransformToLocal(VrCameraDriver.HeadFrame.origin);
            float d = VrGrab.BoxDistance(eye, h.BoxMin, h.BoxMax);
            h.NearEye = d < (h.NearEye ? ClearM + 0.05f : ClearM);
            return h.NearEye | InTorso(h, look);
        }

        /// <summary>
        /// TEST 503: whether a back weapon's length runs through the wearer's body.
        /// The holster hangs from a chest bone (spine2) that the head-driven body
        /// turns and bends under the head - War Sails had the chest at -45 deg yaw
        /// and 40 deg of hip hinge - and a 1.78 m longbow hung from it swung through
        /// the hips and out in front of the player ("holstered inside me").
        /// TEST 504: 503 hid it only within 8 cm of the pelvis-to-neck LINE - far
        /// inside a body 25 cm deep, and blind to the legs: the bow was still seen
        /// through the player. Now the look's long axis (its box's longest side,
        /// through the box's centre), sampled, against the body as a volume (BackM,
        /// BodyHalfM, LegM) - the hips and legs, where the lower limb swings; the
        /// chest's back, turned with the head, is never in view.
        /// </summary>
        private static bool InTorso(Hung h, MatrixFrame look)
        {
            if (!_haveTorso || BackM <= 0f)
                return false;

            Vec3 size = h.BoxMax - h.BoxMin;
            Vec3 c = (h.BoxMin + h.BoxMax) * 0.5f;
            Vec3 half = size.x >= size.y && size.x >= size.z ? new Vec3(size.x * 0.5f, 0f, 0f)
                        : size.y >= size.z ? new Vec3(0f, size.y * 0.5f, 0f) : new Vec3(0f, 0f, size.z * 0.5f);
            Vec3 a = look.TransformToParent(c - half), b = look.TransformToParent(c + half);

            // How far in front of the back's surface its deepest point is, and where.
            Vec3 spine = _torsoB - _torsoA;
            float rise = Vec3.DotProduct(spine, _bodyUp);
            float worst = float.MinValue, worstUp = 0f, worstSide = 0f;
            for (int i = 0; i <= 16; i++)
            {
                Vec3 p = a + (b - a) * (i / 16f);
                Vec3 d = p - _torsoA;
                float up = Vec3.DotProduct(d, _bodyUp);
                if (up > rise || up < -LegM)
                    continue;

                // The centre line: up the spine above the pelvis, straight down below it.
                // TEST 506: up to the neck, facing the hips' way at the pelvis and the
                // chest's at the neck - 504 stopped half way up (the chest turns with
                // the head), and the bow through the shoulders stayed in view.
                Vec3 line = up >= 0f && rise > 1e-3f ? _torsoA + spine * (up / rise) : _torsoA + _bodyUp * up;
                float t = up > 0f && rise > 1e-3f ? up / rise : 0f;
                Vec3 fwd = (_bodyFwd + (_chestFwd - _bodyFwd) * t).NormalizedCopy();
                Vec3 across = (_bodySide + (_chestSide - _bodySide) * t).NormalizedCopy();
                Vec3 off = p - line;
                float side = Vec3.DotProduct(off, across);
                if (Math.Abs(side) > BodyHalfM)
                    continue;

                float front = Vec3.DotProduct(off, fwd) + BackM;
                if (front > worst)
                {
                    worst = front;
                    worstUp = up;
                    worstSide = side;
                }
            }

            bool was = h.InBody;
            h.InBody = worst > (was ? HideDepthM - 0.02f : HideDepthM);

            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (h.InBody != was || (worst > -0.1f && now >= _torsoLogAt))
            {
                _torsoLogAt = now + 2 * System.Diagnostics.Stopwatch.Frequency;
                VrLog.Info("TEST 504: '" + h.ItemId + "' on '" + h.Holster + "': its deepest point is "
                           + Cm(worst) + " cm in front of your back, " + Cm(worstUp) + " cm above the pelvis, "
                           + Cm(worstSide) + " cm to the side - " + (h.InBody ? "hidden (inside you)." : "shown.")
                           + " (holster_back_m / holster_body_half_m / holster_leg_m / holster_hide_depth_m)");
            }

            return h.InBody;
        }

        private static string Cm(float m) => (m * 100f).ToString("F0", CultureInfo.InvariantCulture);

        /// <summary>TEST 503: this tick's pelvis-to-neck line, in world; TEST 504: the
        /// body's facing, side and up (the agent's frame - the hips').</summary>
        private static void Torso(Skeleton skeleton, MatrixFrame agentFrame)
        {
            if (skeleton.Pointer != _torsoSkeleton)
            {
                _torsoSkeleton = skeleton.Pointer;
                _pelvis = _neck = _lShoulder = _rShoulder = _lThigh = _rThigh = _spine = -1;
                int count = skeleton.GetBoneCount();
                for (sbyte b = 0; b < count; b++)
                {
                    string name = skeleton.SafeGetBoneName(b);
                    if (name == "pelvis")
                        _pelvis = b;
                    else if (name == "neck")
                        _neck = b;
                    else if (name == "l_upperarm_twist")
                        _lShoulder = b;
                    else if (name == "r_upperarm_twist")
                        _rShoulder = b;
                    else if (name == "l_thigh")
                        _lThigh = b;
                    else if (name == "r_thigh")
                        _rThigh = b;
                    else if (name == "spine2")
                        _spine = b;
                }
            }

            _haveTorso = _pelvis >= 0 && _neck >= 0;
            if (!_haveTorso)
                return;

            _torsoA = agentFrame.TransformToParent(skeleton.SafeGetBoneEntitialFrameWithIndex(_pelvis).origin);
            _torsoB = agentFrame.TransformToParent(skeleton.SafeGetBoneEntitialFrameWithIndex(_neck).origin);
            _bodyUp = agentFrame.rotation.u.NormalizedCopy();

            // TEST 1013: the hips' facing from their own bones - right is r_thigh minus
            // l_thigh, forward is up x right (s x f = u). Not the agent's frame: a rider's
            // entity reads ~170 deg off the body (TEST 290), and every longbow on the back
            // measured 85-93 cm IN FRONT of it - hidden.
            _bodySide = Across(skeleton, agentFrame, _lThigh, _rThigh, _bodyUp, agentFrame.rotation.s);
            _bodyFwd = Vec3.CrossProduct(_bodyUp, _bodySide).NormalizedCopy();

            // TEST 506: the chest's own facing, from the shoulders - the head-driven
            // body turns and bends it away from the hips'.
            _chestFwd = _bodyFwd;
            _chestSide = _bodySide;
            Vec3 up = (_torsoB - _torsoA).NormalizedCopy();
            _chestUp = up;
            if (_lShoulder < 0 || _rShoulder < 0)
                return;

            Vec3 across = agentFrame.TransformToParent(skeleton.SafeGetBoneEntitialFrameWithIndex(_rShoulder).origin)
                          - agentFrame.TransformToParent(skeleton.SafeGetBoneEntitialFrameWithIndex(_lShoulder).origin);
            across -= up * Vec3.DotProduct(across, up);
            if (across.Length < 0.05f)
                return;

            _chestSide = across.NormalizedCopy();
            _chestFwd = Vec3.CrossProduct(up, _chestSide).NormalizedCopy();
        }

        /// <summary>From the left bone to the right one, level (no <paramref name="up"/>
        /// in it), unit; <paramref name="fallback"/> without both bones.</summary>
        private static Vec3 Across(Skeleton skeleton, MatrixFrame agentFrame, sbyte left, sbyte right, Vec3 up,
                                   Vec3 fallback)
        {
            if (left < 0 || right < 0)
                return fallback.NormalizedCopy();

            Vec3 r = agentFrame.TransformToParent(skeleton.SafeGetBoneEntitialFrameWithIndex(right).origin)
                     - agentFrame.TransformToParent(skeleton.SafeGetBoneEntitialFrameWithIndex(left).origin);
            r -= up * Vec3.DotProduct(r, up);
            return r.Length < 0.05f ? fallback.NormalizedCopy() : r.NormalizedCopy();
        }

        /// <summary>The box around all of a metamesh's meshes, in its own space
        /// (VrBlade measures meshes the same way).</summary>
        private static void Box(MetaMesh meta, out Vec3 lo, out Vec3 hi)
        {
            lo = new Vec3(float.MaxValue, float.MaxValue, float.MaxValue);
            hi = new Vec3(float.MinValue, float.MinValue, float.MinValue);
            int n = meta.MeshCount;
            for (int i = 0; i < n && i < 32; i++)
            {
                Mesh mesh = meta.SafeGetMeshAtIndex(i);
                if (mesh == null)
                    continue;
                lo = Vec3.Vec3Min(lo, mesh.GetBoundingBoxMin());
                hi = Vec3.Vec3Max(hi, mesh.GetBoundingBoxMax());
            }
        }

        /// <summary>A metamesh's size: its box's diagonal.</summary>
        internal static float Size(MetaMesh meta)
        {
            Box(meta, out Vec3 lo, out Vec3 hi);
            return hi.x >= lo.x ? (hi - lo).Length : 0f;
        }

        internal static MetaMesh Largest(List<MetaMesh> metas)
        {
            MetaMesh best = null;
            float size = -1f;
            foreach (MetaMesh meta in metas)
            {
                float s = Size(meta);
                if (s > size)
                {
                    size = s;
                    best = meta;
                }
            }
            return best;
        }

        /// <summary>TEST 412: the look a slot hangs by. By size alone, a quiver's
        /// bare arrow (arrow_bl_b, 0.97 m) or flying arrow can out-measure the squat
        /// quiver it sits in - "the quiver sometimes spawns a long brown stick". So
        /// the item's own holster look by name first, then the largest that is not
        /// the bare or flying weapon, then the largest. Crafted items name no holster
        /// look (CraftedDataView), so swords and javelins keep the size rule.</summary>
        private static MetaMesh HolsterLook(ItemObject item, List<MetaMesh> metas, out string why)
        {
            // TEST 1025: a quiver's slot has only the bare and flying arrows; the
            // quiver look is added apart (LookFull), so the copy is the bare arrow.
            if (Quiver(item) || OwnsBundle(item))
            {
                why = Quiver(item) ? "a quiver's bare arrow (TEST 1025: the quiver is ours)"
                                   : "one throwing weapon, not its bundle (TEST 1102)";
                return metas.Find(m => m.GetName() == item.MultiMeshName) ?? Smallest(metas);
            }

            foreach (string name in new[] { item.HolsterWithWeaponMeshName, item.HolsterMeshName })
            {
                MetaMesh named = string.IsNullOrEmpty(name) ? null : metas.Find(m => m.GetName() == name);
                if (named != null)
                {
                    why = "the holster look by name";
                    return named;
                }
            }

            List<MetaMesh> holsters = metas.FindAll(m =>
                m.GetName() != item.MultiMeshName && m.GetName() != item.FlyingMeshName);
            if (holsters.Count > 0 && holsters.Count < metas.Count)
            {
                why = "the largest that is not the bare or flying weapon";
                return Largest(holsters);
            }

            why = "the largest";
            return Largest(metas);
        }

        internal static MetaMesh Smallest(List<MetaMesh> metas)
        {
            MetaMesh best = null;
            float size = float.MaxValue;
            foreach (MetaMesh meta in metas)
            {
                float s = Size(meta);
                if (s < size)
                {
                    size = s;
                    best = meta;
                }
            }
            return best;
        }

        internal static string Sizes(List<MetaMesh> metas)
        {
            var text = new StringBuilder();
            foreach (MetaMesh meta in metas)
                text.Append(text.Length > 0 ? ", " : "").Append("'").Append(meta.GetName()).Append("' ")
                    .Append(Size(meta).ToString("F2", CultureInfo.InvariantCulture)).Append(" m");
            return text.ToString();
        }

        private static List<MetaMesh> Metas(WeakGameEntity e)
        {
            var list = new List<MetaMesh>();
            int metas = e.MultiMeshComponentCount;
            for (int m = 0; m < metas && m < 8; m++)
            {
                MetaMesh meta = e.GetMetaMesh(m);
                if (meta != null)
                    list.Add(meta);
            }
            return list;
        }

        private static bool Same(MatrixFrame a, MatrixFrame b)
        {
            return (a.origin - b.origin).LengthSquared < 1e-10f
                   && (a.rotation.f - b.rotation.f).LengthSquared < 1e-10f
                   && (a.rotation.u - b.rotation.u).LengthSquared < 1e-10f;
        }

        private static void Show(int k, bool shown)
        {
            GameEntity entity = _entity[k];
            if (entity != null && entity.GetVisibilityExcludeParents() != shown)
                entity.SetVisibilityExcludeParents(shown);
        }

        private static void HideAll()
        {
            if (!ReferenceEquals(_viewMission, Mission.Current))
                return;
            for (int k = 0; k < Slots; k++)
                Show(k, false);
        }

        /// <summary>TEST 336: the engine's slot keeps the item's own meshes off
        /// only while our copy hangs. Each original is the same native MetaMesh,
        /// held alive by its wrapper.</summary>
        private static void TakeOff(Hung h, WeakGameEntity e, List<MetaMesh> metas, int k)
        {
            bool first = h.Originals.Count == 0;
            string masks = first ? Masks(metas) : null;

            foreach (MetaMesh meta in metas)
            {
                SetRenderLods(meta, false);
                e.RemoveMultiMesh(meta);
                if (!h.Originals.Exists(o => o.Pointer == meta.Pointer))
                    h.Originals.Add(meta);
            }

            if (first)
            {
                VrLog.Info("TEST 336 [" + (EquipmentIndex)k + "] '" + h.ItemId + "': took the engine's own "
                           + metas.Count + " mesh(es) off its holstered entity (masks " + masks
                           + "; bit 1 = it was being drawn).");
            }
            else if (++h.ReAdds % 60 == 1)
            {
                VrLog.Info("TEST 336 [" + (EquipmentIndex)k + "] '" + h.ItemId + "': the engine put its meshes back "
                           + h.ReAdds + " time(s); taken off again.");
            }
        }

        private static void SetShown(MetaMesh copy, bool shown, ref bool state)
        {
            if (state == shown)
                return;
            state = shown;
            // From the 1.2.12 build: a weapon picked up off the ground copies a batched
            // metamesh whose meshes carry their own masks - hiding the container alone left
            // that bare copy drawn beside our sheath (the "vanilla double" that went away
            // on a draw). Render LODs and every mesh's mask too.
            SetRenderLods(copy, shown);
            var mask = (VisibilityMaskFlags)(shown ? 33 : 0);
            copy.SetVisibilityMask(mask);
            for (int i = 0; i < copy.MeshCount && i < 64; i++)
                copy.SafeGetMeshAtIndex(i)?.SetVisibilityMask(mask);
        }

        /// <summary>Every original back on the engine's slot entity: a draw has
        /// them to copy, a drop lies visible.</summary>
        private static void PutBack(Hung h, Agent agent, EquipmentIndex idx)
        {
            WeakGameEntity e = agent.SafeGetWeaponEntityFromEquipmentSlot(idx);
            if (h.LodsOff && e.IsValid && e.Pointer == h.Source)
                SetWeaponRenderLods(e, true);
            h.LodsOff = false;
            if (h.Originals.Count == 0 && h.Loaded.Count == 0)
                return;

            if (e.IsValid && e.Pointer == h.Source)
            {
                // TEST 970: the loaded missile back on whichever child still exists.
                int children = e.ChildCount;
                for (int c = 0; c < children && c < 8; c++)
                {
                    WeakGameEntity child = e.SafeGetChild(c);
                    foreach (KeyValuePair<UIntPtr, MetaMesh> taken in h.Loaded)
                        if (taken.Key == child.Pointer)
                            child.AddMultiMesh(taken.Value, true);
                }

                foreach (MetaMesh original in h.Originals)
                {
                    SetRenderLods(original, true);
                    original.SetVisibilityMask((VisibilityMaskFlags)33);
                    VrSkinnedWeapon.Opaque(original);
                    e.AddMultiMesh(original, true);
                    original.SetVisibilityMask((VisibilityMaskFlags)33);
                }
            }

            h.Originals.Clear();
            h.Loaded.Clear();
        }

        /// <summary>TEST 970: a sheathed bow or crossbow stays loaded under manual
        /// shooting, and the engine draws that missile on a child of its slot
        /// entity - at the engine's holster, not on our hung copy: a bolt floating
        /// by the hip. Taken off while it hangs; PutBack returns it.</summary>
        private static void TakeOffLoaded(Hung h, WeakGameEntity e, int k)
        {
            int children = e.ChildCount;
            for (int c = 0; c < children && c < 8; c++)
            {
                WeakGameEntity child = e.SafeGetChild(c);
                for (int m = child.MultiMeshComponentCount - 1; m >= 0; m--)
                {
                    MetaMesh meta = child.GetMetaMesh(m);
                    if (meta == null)
                        continue;
                    child.RemoveMultiMesh(meta);
                    if (h.Loaded.Exists(t => t.Value.Pointer == meta.Pointer))
                        continue;
                    h.Loaded.Add(new KeyValuePair<UIntPtr, MetaMesh>(child.Pointer, meta));
                    VrLog.Info("TEST 970 [" + (EquipmentIndex)k + "] '" + h.ItemId + "': took its loaded missile '"
                               + meta.GetName() + "' off the holstered entity.");
                }
            }
        }

        /// <summary>TEST 336: the engine is about to drop this slot - its own
        /// meshes go back first, or the ground item has none (DropPatch).</summary>
        internal static void RestoreSlot(Agent agent, EquipmentIndex slot)
        {
            int k = (int)slot;
            if (k >= 0 && k < Slots && _hung[k] != null && ReferenceEquals(_viewMission, Mission.Current))
                PutBack(_hung[k], agent, slot);
        }

        private static string Masks(List<MetaMesh> metas)
        {
            var text = new StringBuilder();
            foreach (MetaMesh meta in metas)
            {
                Mesh mesh = meta.MeshCount > 0 ? meta.SafeGetMeshAtIndex(0) : null;
                text.Append(text.Length > 0 ? "," : "").Append(mesh != null ? ((int)mesh.VisibilityMask).ToString() : "-");
            }
            return text.ToString();
        }

        /// <summary>VR off (VrFlatMode): every hung copy hidden and the engine's own
        /// meshes back on the body - frozen copies were left hanging in the air.
        /// Tick hangs them again when VR is back.</summary>
        internal static void Release()
        {
            if (!ReferenceEquals(_viewMission, Mission.Current))
                return;
            Agent agent = Mission.Current?.MainAgent;
            if (agent != null && !agent.IsActive())
                agent = null;
            for (int k = 0; k < Slots; k++)
                Forget(k, agent);
        }

        private static void Forget(int k, Agent agent = null)
        {
            Hung h = _hung[k];
            if (h != null && agent != null)
                PutBack(h, agent, (EquipmentIndex)k);

            _hung[k] = null;
            GameEntity entity = _entity[k];
            if (h == null || entity == null)
                return;

            foreach (MetaMesh copy in h.Copies)
                entity.RemoveMultiMesh(copy);
            if (h.LookFull != null)
                entity.RemoveMultiMesh(h.LookFull);
            if (h.LookEmpty != null)
                entity.RemoveMultiMesh(h.LookEmpty);
            entity.SetVisibilityExcludeParents(false);
        }

        /// <summary>Entities die with their scene (TEST 308: key on the Mission,
        /// never on the scene pointer, which arena reloads reuse).</summary>
        private static void NewMission()
        {
            if (ReferenceEquals(_viewMission, Mission.Current))
                return;

            _viewMission = Mission.Current;
            for (int k = 0; k < Slots; k++)
            {
                _hung[k] = null;
                _entity[k] = null;
            }
            _tree = null;
            _treeLogs = 0;
        }

        /// <summary>TEST 1176: SetNumLods(0) draws nothing and keeps the mesh; the
        /// count comes back from the meshes' own LOD masks.</summary>
        private static void SetRenderLods(MetaMesh meta, bool visible)
        {
            if (meta == null)
                return;
            if (!visible)
            {
                meta.SetNumLods(0);
                return;
            }
            uint mask = 0;
            for (int i = 0; i < meta.MeshCount && i < 64; i++)
                mask |= (uint)meta.SafeGetLodMaskForMeshAtIndex(i);
            int count = 0;
            for (; mask != 0; mask >>= 1)
                count++;
            meta.SetNumLods(count);
        }

        /// <summary>TEST 1176: holster skeletons carry bone components the entity's
        /// mesh list never shows.</summary>
        private static int SetWeaponRenderLods(WeakGameEntity entity, bool visible)
        {
            int changed = 0;
            void Set(GameEntityComponent component)
            {
                if (component is MetaMesh meta)
                {
                    SetRenderLods(meta, visible);
                    changed++;
                }
            }
            for (int i = 0; i < entity.MultiMeshComponentCount && i < 32; i++)
                Set(entity.GetMetaMesh(i));
            Skeleton skeleton = entity.Skeleton;
            if (skeleton == null)
                return changed;
            for (int i = 0; i < skeleton.GetComponentCount(GameEntity.ComponentType.MetaMesh) && i < 32; i++)
                Set(skeleton.GetComponentAtIndex(GameEntity.ComponentType.MetaMesh, i));
            int bones = Math.Min(64, (int)skeleton.GetBoneCount());
            for (sbyte bone = 0; bone < bones; bone++)
                for (int i = 0; i < skeleton.SafeGetBoneComponentCount(bone) && i < 32; i++)
                    Set(skeleton.SafeGetBoneComponentAtIndex(bone, i));
            // TEST 1614: a skinned child (a flail's chain and ball) hangs at the engine's
            // holster too - beside ours, a second flail on the hip.
            for (int c = 0; c < entity.ChildCount && c < 8; c++)
            {
                WeakGameEntity child = entity.SafeGetChild(c);
                if (child.IsValid && child.Skeleton != null)
                    changed += SetWeaponRenderLods(child, visible);
            }
            return changed;
        }

        /// <summary>TEST 1180: what still draws on the player besides our copies - every
        /// child entity of the agent and its meshes, logged when the tree changes, up to
        /// 12 times a mission. A vanilla double that survives names itself here.</summary>
        private static void ProbeAgentTree(WeakGameEntity root)
        {
            if (!root.IsValid || _treeLogs >= 12)
                return;
            var text = new StringBuilder();
            int children = Math.Min(root.ChildCount, 24);
            for (int c = 0; c < children; c++)
            {
                WeakGameEntity child = root.SafeGetChild(c);
                if (!child.IsValid)
                    continue;
                text.Append(" [").Append(c).Append("] '").Append(child.Name).Append("'");
                for (int m = 0; m < child.MultiMeshComponentCount && m < 6; m++)
                {
                    MetaMesh meta = child.GetMetaMesh(m);
                    if (meta != null)
                        text.Append(" '").Append(meta.GetName()).Append("' x").Append(meta.MeshCount)
                            .Append(" mask ").Append(meta.MeshCount > 0 ? ((int)meta.SafeGetMeshAtIndex(0).VisibilityMask).ToString() : "-");
                }
                for (int g = 0; g < child.ChildCount && g < 6; g++)
                {
                    WeakGameEntity grand = child.SafeGetChild(g);
                    if (grand.IsValid)
                        text.Append(" {'").Append(grand.Name).Append("' metas ").Append(grand.MultiMeshComponentCount).Append("}");
                }
                text.Append(';');
            }
            string tree = text.ToString();
            if (tree == _tree)
                return;
            _tree = tree;
            _treeLogs++;
            VrLog.Info("TEST 1180 player entity tree (" + root.ChildCount + " children):" + tree);
        }
        private static string _tree;
        private static int _treeLogs;

        private static void Break(string what, Exception ex)
        {
            _broken = true;
            try
            {
                Agent agent = Mission.Current?.MainAgent;
                for (int k = 0; k < Slots; k++)
                {
                    Show(k, false);
                    if (_hung[k] != null && agent != null && ReferenceEquals(_viewMission, Mission.Current))
                        PutBack(_hung[k], agent, (EquipmentIndex)k);
                }
            }
            catch (Exception)
            {
            }
            VrLog.Error("TEST 328b: " + what + " failed; the holsters go back to the engine's own "
                        + "(invisible in first person). Nothing else is affected.", ex);
        }

        private static readonly bool Probe = VrConfig.Bool("holster_view_probe", false);
        private const int MaxLines = 40;

        private static readonly Dictionary<int, string> _seen = new Dictionary<int, string>();
        private static Mission _probeMission;
        private static int _lines;
        private static bool _agentDumped;

        private static void ProbeTick(Agent agent, MBAgentVisuals visuals, Skeleton skeleton)
        {
            if (!Probe || agent == null || visuals == null || skeleton == null)
                return;

            try
            {
                if (!ReferenceEquals(_probeMission, Mission.Current))
                {
                    _probeMission = Mission.Current;
                    _seen.Clear();
                    _lines = 0;
                    _agentDumped = false;
                }

                if (_lines >= MaxLines)
                    return;

                EquipmentIndex main = agent.GetPrimaryWieldedItemIndex();
                EquipmentIndex off = agent.GetOffhandWieldedItemIndex();

                // Only slots that hold an item, only 0-3: the accessor is an
                // unchecked native passthrough (bl2vr-native-accessors-unbounded).
                for (int k = 0; k < 4; k++)
                {
                    EquipmentIndex idx = (EquipmentIndex)k;
                    ItemObject item = agent.Equipment[idx].Item;
                    if (item == null)
                        continue;

                    WeakGameEntity e = agent.SafeGetWeaponEntityFromEquipmentSlot(idx);
                    if (!e.IsValid)
                        continue;

                    bool wielded = idx == main || idx == off;
                    string sig = item.StringId + "|" + wielded + "|" + e.MultiMeshComponentCount + "|" + e.ChildCount;
                    if (_seen.TryGetValue(k, out string had) && had == sig)
                        continue;
                    _seen[k] = sig;

                    Dump(agent, visuals, skeleton, idx, item, e, wielded);
                }

                if (!_agentDumped)
                {
                    _agentDumped = true;
                    DumpAgentMeshes(visuals);
                }
            }
            catch (Exception ex)
            {
                _lines = MaxLines;
                VrLog.Error("TEST 328: the holster probe failed; it is off for this mission.", ex);
            }
        }

        private static void Dump(Agent agent, MBAgentVisuals visuals, Skeleton skeleton,
                                 EquipmentIndex idx, ItemObject item, WeakGameEntity e, bool wielded)
        {
            MatrixFrame entityGlobal = e.GetGlobalFrame();
            MatrixFrame agentGlobal = visuals.GetFrame();
            Vec3 rel = agentGlobal.TransformToLocal(entityGlobal.origin);

            Line("TEST 328 [" + idx + "] '" + item.StringId + "' " + item.ItemType
                 + (wielded ? " WIELDED" : " sheathed")
                 + "; holsters [" + string.Join(", ", item.ItemHolsters ?? new string[0]) + "]"
                 + ", holster mesh '" + item.HolsterMeshName + "', with weapon '" + item.HolsterWithWeaponMeshName
                 + "', shift (" + V(item.HolsterPositionShift) + "), item mesh '" + item.MultiMeshName + "'"
                 + "; entity '" + e.Name + "' at (" + V(rel) + ") in the agent's frame, visible "
                 + e.GetVisibilityExcludeParents() + ", " + e.MultiMeshComponentCount + " metamesh, "
                 + e.ChildCount + " child, " + e.ClothSimulatorComponentCount + " cloth.");

            int metas = e.MultiMeshComponentCount;
            for (int m = 0; m < metas && m < 6; m++)
            {
                MetaMesh meta = e.GetMetaMesh(m);
                if (meta == null)
                    continue;

                MatrixFrame metaWorld = entityGlobal.TransformToParent(meta.Frame);
                Line("TEST 328 [" + idx + "] meta " + m + " '" + meta.GetName() + "' frame ("
                     + V(meta.Frame.origin) + ") meshes: " + Meshes(meta) + "; " + Fit(agent, item, skeleton, agentGlobal, metaWorld));
            }

            int children = e.ChildCount;
            for (int c = 0; c < children && c < 6; c++)
            {
                WeakGameEntity child = e.SafeGetChild(c);
                if (!child.IsValid)
                    continue;

                MatrixFrame childWorld = child.GetGlobalFrame();
                var text = new StringBuilder();
                int cm = child.MultiMeshComponentCount;
                for (int m = 0; m < cm && m < 4; m++)
                {
                    MetaMesh meta = child.GetMetaMesh(m);
                    if (meta != null)
                        text.Append('\'').Append(meta.GetName()).Append("' ").Append(Meshes(meta)).Append("; ");
                }

                Line("TEST 328 [" + idx + "] child " + c + " '" + child.Name + "' at ("
                     + V(agentGlobal.TransformToLocal(childWorld.origin)) + "), " + text + Fit(agent, item, skeleton, agentGlobal, childWorld));
            }
        }

        /// <summary>The best bone x holster frame for a world frame, searched over
        /// every bone and every holster the item lists.</summary>
        private static string Fit(Agent agent, ItemObject item, Skeleton skeleton,
                                  MatrixFrame agentGlobal, MatrixFrame world)
        {
            string[] holsters = item.ItemHolsters;
            if (holsters == null || holsters.Length == 0)
                return "no holsters to fit";

            int bones = skeleton.GetBoneCount();
            float best = float.MaxValue;
            string bestBone = null, bestHolster = null;
            float bestAngle = 0f;

            foreach (string name in holsters)
            {
                if (string.IsNullOrEmpty(name))
                    continue;

                int h = MBItem.GetItemHolsterIndex(name);
                if (h < 0)
                    continue;

                MatrixFrame holster = MBItem.GetHolsterFrameByIndex(h);
                for (sbyte b = 0; b < bones; b++)
                {
                    MatrixFrame at = agentGlobal.TransformToParent(
                        skeleton.SafeGetBoneEntitialFrameWithIndex(b).TransformToParent(holster));
                    float d = (at.origin - world.origin).Length;
                    if (d < best)
                    {
                        best = d;
                        bestBone = skeleton.SafeGetBoneName(b);
                        bestHolster = name;
                        bestAngle = Angle(at.rotation, world.rotation);
                    }
                }
            }

            return bestBone == null
                ? "no holster index resolved"
                : "best fit '" + bestHolster + "' on bone '" + bestBone + "': " + best.ToString("F3", CultureInfo.InvariantCulture)
                  + " m, " + bestAngle.ToString("F0", CultureInfo.InvariantCulture) + " deg";
        }

        /// <summary>The agent entity's own metameshes, once per mission: a
        /// scabbard drawn on the body rather than in the slot would show here.</summary>
        private static void DumpAgentMeshes(MBAgentVisuals visuals)
        {
            GameEntity entity = visuals.GetEntity();
            if (entity == null)
                return;

            var text = new StringBuilder();
            int metas = entity.MultiMeshComponentCount;
            for (int m = 0; m < metas && m < 24; m++)
            {
                MetaMesh meta = entity.GetMetaMesh(m);
                if (meta != null)
                    text.Append('\'').Append(meta.GetName()).Append("' ");
            }

            Line("TEST 328 agent entity: " + metas + " metamesh(es): " + text + "; " + entity.ChildCount + " child entit(ies).");
        }

        private static string Meshes(MetaMesh meta)
        {
            var text = new StringBuilder();
            int n = meta.MeshCount;
            for (int i = 0; i < n && i < 6; i++)
            {
                Mesh mesh = meta.SafeGetMeshAtIndex(i);
                if (mesh != null)
                    text.Append(mesh.Name).Append("(mask ").Append((int)mesh.VisibilityMask).Append(") ");
            }
            return text.ToString();
        }

        private static float Angle(Mat3 a, Mat3 b)
        {
            // Rotation between the two, from the trace of a^T b. Both are taken
            // as orthonormal after normalising, which holster frames should be.
            a.Orthonormalize();
            b.Orthonormalize();
            float trace = Vec3.DotProduct(a.s, b.s) + Vec3.DotProduct(a.f, b.f) + Vec3.DotProduct(a.u, b.u);
            float c = Math.Max(-1f, Math.Min(1f, (trace - 1f) * 0.5f));
            return (float)(Math.Acos(c) * 180.0 / Math.PI);
        }

        private static void Line(string text)
        {
            _lines++;
            VrLog.Info(text);
        }

        private static string V(Vec3 v)
        {
            return v.x.ToString("F3", CultureInfo.InvariantCulture) + ", " + v.y.ToString("F3", CultureInfo.InvariantCulture)
                   + ", " + v.z.ToString("F3", CultureInfo.InvariantCulture);
        }
    }
}
