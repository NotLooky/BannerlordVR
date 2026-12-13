using System;
using System.Collections.Generic;
using System.Globalization;
using BannerlordVR.Interop;
using BannerlordVR.VR.Physics;
using TaleWorlds.Core;
using TaleWorlds.Engine;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;

namespace BannerlordVR.VR
{
    /// <summary>
    /// TEST 1070: the VR panel's Holsters tab. Each weapon on the body can be given
    /// a spot of its own (a shoulder, a hip, or where the game hangs it) and a pose
    /// at that spot - metres along the body's right / forward / up, and degrees of
    /// yaw / pitch / roll in the body's axes, turned about the holster point.
    ///
    /// A pose belongs to the spot it was made at (holster_pose_ls|rs|lh|rh_*): a
    /// sword tuned on the left hip keeps that pose when it is moved to the right.
    /// Saved to the item (holster_*_item_&lt;id&gt;) or its weapon class
    /// (holster_*_class_&lt;WeaponClass&gt;); an item's own save wins. Edits are a working
    /// copy until a Save, like the Calibration tool.
    ///
    /// TEST 1080: Mirror copies the pose onto the other side's spot (x, yaw and
    /// roll flip); Place by hand takes the weapon held in the hand when a
    /// countdown ends - the spot nearest its upper end, and the pose that hangs
    /// it exactly where it was held. A Save keeps every spot edited.
    /// </summary>
    internal static partial class VrHolsterView
    {
        private static readonly string[] PlaceKeys = { "ls", "rs", "lh", "rh" };

        internal static readonly string[] ZoneLabels =
            { "Automatic", "Left shoulder", "Right shoulder", "Left hip", "Right hip", "Where the game hangs it" };

        private static readonly Dictionary<string, int> _workZone = new Dictionary<string, int>(StringComparer.Ordinal);
        private static readonly Dictionary<string, float[]> _workPose = new Dictionary<string, float[]>(StringComparer.Ordinal);
        private static readonly Dictionary<string, float[]> _savedPose = new Dictionary<string, float[]>(StringComparer.OrdinalIgnoreCase);

        // TEST 1080: Place by hand - armed for a slot; TEST 1081/1082: a grip held
        // holster_place_hold_s takes it, then the held weapon waits in the agent's
        // frame until the next tick has hung it on its new spot. TEST 1083: armed by
        // picking the weapon in the tab, which puts it in the hand; the panel stays
        // open (the grip still reads), and closing it disarms.
        private static readonly float PlaceHoldS = VrConfig.Float("holster_place_hold_s", 0.5f);
        // How far the seen weapon may move from its spot. TEST 1106: 0.8, was 0.5 - a
        // crossbow (0.74 x 0.88 m) held at the left hip was refused at 0.52 m and went back.
        private static readonly float PlaceMaxM = VrConfig.Float("holster_place_max_m", 0.8f);
        private static int _placeSlot = -1;
        private static string _placeItem, _placeNote;
        private static readonly long[] _placeDownAt = new long[2];
        private static readonly bool[] _placeUp = new bool[2];
        private static bool _placeHeld, _placeWielded;
        private static MatrixFrame _placeTarget;
        private static Vec3 _placeAxis;                     // TEST 1132: the held mesh's long axis, body-local
        private static float _placeLen;
        private static bool _placeHadZone;                  // the spot's working copy before the place
        private static int _placeZoneWas;

        /// <summary>The spot asked for: the working copy, the item's save, its
        /// class's, else 0 (automatic).</summary>
        private static int ZoneOf(Hung h)
        {
            if (!_workZone.TryGetValue(h.Key, out int zone))
            {
                zone = VrConfig.Int("holster_zone_item_" + h.Key, -1);
                if (zone < 0)
                    zone = VrConfig.Int("holster_zone_class_" + h.Class, 0);
            }
            return zone >= 0 && zone < ZoneLabels.Length ? zone : 0;
        }

        private static string PoseKey(int place, string scope) => "holster_pose_" + PlaceKeys[place] + "_" + scope;

        /// <summary>TEST 1182: the hip holster an item's (else its class's) save was made
        /// on - a pose is an offset from it, so the weapon hangs there again. Null for none.</summary>
        private static string SavedHipBase(Hung h)
        {
            string b = VrConfig.String("holster_hip_base_item_" + h.Key, "");
            if (b.Length == 0)
                b = VrConfig.String("holster_hip_base_class_" + h.Class, "");
            return b.Length > 0 && MBItem.GetItemHolsterIndex(b) >= 0 ? b : null;
        }

        /// <summary>TEST 1182: the player made this item's (or its class's) holster spot in
        /// the Holsters tab - a saved spot or a pose at any place.</summary>
        private static bool HasHolsterSave(Hung h)
        {
            if (VrConfig.Int("holster_zone_item_" + h.Key, -1) >= 0 || VrConfig.Int("holster_zone_class_" + h.Class, -1) >= 0)
                return true;
            for (int place = 0; place < PlaceKeys.Length; place++)
                if (SavedPose(PoseKey(place, "item_" + h.Key)) != null || SavedPose(PoseKey(place, "class_" + h.Class)) != null)
                    return true;
            return false;
        }

        private static float[] SavedPose(string key)
        {
            if (!_savedPose.TryGetValue(key, out float[] pose))
            {
                float[] none = new float[6];
                pose = VrConfig.Floats(key, none);
                if (ReferenceEquals(pose, none))
                    pose = null;
                _savedPose[key] = pose;
            }
            return pose;
        }

        /// <summary>The pose at the spot it hangs on now, or null for none.</summary>
        private static float[] PoseOf(Hung h) => PoseAt(h, h.Place);

        private static float[] PoseAt(Hung h, int place)
        {
            if (place < 0)
                return null;
            return _workPose.TryGetValue(h.Key + "|" + place, out float[] work) ? work
                   : SavedPose(PoseKey(place, "item_" + h.Key)) ?? SavedPose(PoseKey(place, "class_" + h.Class))
                   ?? DefaultHipPose(h, place);
        }

        /// <summary>2026-11-09: the owner's tuned poses for the sword's hip spot - the left
        /// sword (empire_sword_4_t4) and the right one (empire_sword_5_t4, mirrored) - for
        /// any weapon hung there without an item or class pose of its own. Only on that
        /// spot (holster_overflow_hip): the poses are offsets from it.</summary>
        private static float[] DefaultHipPose(Hung h, int place) =>
            (place != 2 && place != 3) || !h.Hips || h.Holster != OverflowHip ? null
            : place == 2 ? DefaultPoseLeftHip : DefaultPoseRightHip;

        private static readonly float[] DefaultPoseLeftHip =
            VrConfig.Floats("holster_pose_lh_default", new[] { -0.0498f, -0.0671f, 0.0403f, -30.9046f, -8.6598f, -32.757f });
        private static readonly float[] DefaultPoseRightHip =
            VrConfig.Floats("holster_pose_rh_default", new[] { 0.0072f, -0.05f, 0.0214f, 28.4536f, -16.7011f, 13.0162f });

        /// <summary>The bone frame the copies hang from, moved and turned by the
        /// pose. Turned about the holster point, so a sheath and its blade stay
        /// together and the weapon does not swing about the bone.</summary>
        private static void Adjust(Hung h, ref MatrixFrame at, MatrixFrame agentFrame)
        {
            float[] p = PoseOf(h);
            if (p == null || Array.TrueForAll(p, v => v == 0f))
                return;

            at = Posed(at, Pivot(h, at), agentFrame.rotation, p);
        }

        /// <summary>The holster point, world, on the frame the copies hang from.</summary>
        private static Vec3 Pivot(Hung h, MatrixFrame at) =>
            at.TransformToParent((h.Mirror ? Mirror(Holster(h.Holster), MirrorAxis) : Holster(h.Holster)).origin);

        private const float ToRad = (float)(Math.PI / 180.0);

        /// <summary>A pose applied to a frame: turned about the pivot in the body's
        /// axes, then moved along them. Pure, for the tests.</summary>
        internal static MatrixFrame Posed(MatrixFrame at, Vec3 pivot, Mat3 axes, float[] p)
        {
            axes.Orthonormalize();
            Mat3 turn = Mat3.Identity;
            turn.RotateAboutUp(p[3] * ToRad);
            turn.RotateAboutSide(p[4] * ToRad);
            turn.RotateAboutForward(p[5] * ToRad);

            at.rotation.s = Turn(axes, turn, at.rotation.s);
            at.rotation.f = Turn(axes, turn, at.rotation.f);
            at.rotation.u = Turn(axes, turn, at.rotation.u);
            at.origin = pivot + Turn(axes, turn, at.origin - pivot) + axes.TransformToParent(new Vec3(p[0], p[1], p[2], -1f));
            return at;
        }

        /// <summary>TEST 1080: Posed backwards - the pose that takes `at` to `want`.
        /// The turn is up, then side, then forward about the turned axes, so
        /// f.z = sin pitch, f.x / f.y give the yaw, s.z / u.z the roll. Pure, for the tests.</summary>
        internal static float[] Solve(MatrixFrame at, MatrixFrame want, Vec3 pivot, Mat3 axes)
        {
            axes.Orthonormalize();
            Mat3 from = at.rotation, to = want.rotation;
            from.Orthonormalize();
            to.Orthonormalize();
            Func<Vec3, Vec3> world = v => to.TransformToParent(from.TransformToLocal(v));
            Vec3 s = axes.TransformToLocal(world(axes.s));
            Vec3 f = axes.TransformToLocal(world(axes.f));
            Vec3 u = axes.TransformToLocal(world(axes.u));
            Vec3 move = axes.TransformToLocal(want.origin - pivot - world(at.origin - pivot));

            const float ToDeg = (float)(180.0 / Math.PI);
            return new[]
            {
                move.x, move.y, move.z,
                (float)Math.Atan2(-f.x, f.y) * ToDeg,
                (float)Math.Asin(Math.Max(-1f, Math.Min(1f, f.z))) * ToDeg,
                (float)Math.Atan2(-s.z, u.z) * ToDeg,
            };
        }

        /// <summary>TEST 1080: a pose seen in a mirror across the body's middle -
        /// left/right, yaw and roll change sign. Pure, for the tests.</summary>
        internal static float[] MirrorPose(float[] p) => new[] { -p[0], p[1], p[2], -p[3], p[4], -p[5] };

        /// <summary>TEST 1083: the panel closed - a place not taken yet is dropped,
        /// so the grips are the game's again.</summary>
        internal static void CancelPlace()
        {
            if (!_placeHeld)
                _placeSlot = -1;
        }

        /// <summary>TEST 1080: from Tick, before the pose. TEST 1081/1082: armed, with
        /// the weapon in hand, a grip of either hand pressed and held
        /// holster_place_hold_s (the holding hand's is let up and squeezed again - with
        /// the panel open VrGrab only follows it, so nothing is let go) takes the held
        /// weapon and its spot and sheathes it; the next tick, hung there, solves the
        /// pose that puts it where it was held. TEST 1083: the spot is the one nearest
        /// the HAND - a shoulder above the torso's middle, else a hip, on that side.
        /// 1080 went by the item's upper end, the blade's tip in a hand: a sword held
        /// at the left hip went to the left shoulder and pushed the shield off it.</summary>
        private static void PlaceTick(Hung h, int k, Agent agent, MatrixFrame at, MatrixFrame agentFrame)
        {
            if (k != _placeSlot || h.Key != _placeItem)
                return;

            if (!_placeHeld)
            {
                // A press counts from its start, made while the weapon was already in
                // hand: not a grip down when armed, not the draw's own press.
                long now = System.Diagnostics.Stopwatch.GetTimestamp();
                int by = -1;
                for (int x = 0; x < 2; x++)
                {
                    VrHand hand = (VrHand)x;
                    if (!VrGrab.GripDown(hand))
                    {
                        _placeDownAt[x] = 0;
                        _placeUp[x] = true;
                        continue;
                    }

                    if (_placeDownAt[x] == 0)
                    {
                        if (_placeUp[x] && h.Wielded && _placeWielded)
                            _placeDownAt[x] = now;
                        _placeUp[x] = false;
                    }
                    else if (!h.Wielded)
                        _placeDownAt[x] = 0;
                    else if (now - _placeDownAt[x] >= (long)(PlaceHoldS * System.Diagnostics.Stopwatch.Frequency))
                        by = x;
                }
                _placeWielded = h.Wielded;     // last tick's: the draw's own press never counts

                if (by < 0)
                    return;
                if (!_haveTorso || !HandVisual(agent, (EquipmentIndex)k, out MatrixFrame held, out Vec3 grip))
                {
                    _placeSlot = -1;
                    _placeNote = "Could not see the weapon in your hand - try again.";
                    return;
                }

                float side = Vec3.DotProduct(grip - _torsoA, _bodySide);
                float up = Vec3.DotProduct(grip - (_torsoA + _torsoB) * 0.5f, _bodyUp);
                int zone = (up > 0f ? 1 : 3) + (side < 0f ? 0 : 1);
                _placeHadZone = _workZone.TryGetValue(h.Key, out _placeZoneWas);
                _workZone[h.Key] = zone;
                VrLog.Info(string.Format(CultureInfo.InvariantCulture,
                    "TEST 1083 holsters tab: '{0}' taken by the {1} grip, hand {2:F2} m to the {3} and {4:F2} m {5} the torso's middle -> {6}.",
                    h.Key, (VrHand)by, Math.Abs(side), side < 0f ? "left" : "right", Math.Abs(up), up > 0f ? "above" : "below",
                    ZoneLabels[zone]));
                _placeTarget = agentFrame.TransformToLocalNonOrthogonal(held);
                _placeLen = 0f;
                if (VrSkinnedWeapon.TryGetVisual(k == (int)agent.GetOffhandWieldedItemIndex() ? HandRole.Off : HandRole.Main,
                                                 out _, out List<MetaMesh> heldMeshes, out _, out _)
                    && heldMeshes != null && heldMeshes.Count > 0)
                    _placeAxis = agentFrame.rotation.TransformToLocal(LongAxis(heldMeshes[0], held, out _placeLen));
                _placeHeld = true;
                agent.TryToSheathWeaponInHand(k == (int)agent.GetPrimaryWieldedItemIndex()
                                                  ? Agent.HandIndex.MainHand : Agent.HandIndex.OffHand,
                                              Agent.WeaponWieldActionType.Instant);
                PhysicsInterop.Haptic(0, 0.5f, 0.08f);
                PhysicsInterop.Haptic(1, 0.5f, 0.08f);
                return;
            }

            // Hung on the new spot by this tick's Assign: the pose that puts it back
            // where it was held.
            _placeSlot = -1;
            _placeHeld = false;
            // TEST 1084: the frame SEEN hanging - the full sheath at the holster frame
            // (its sword sits at the look's own origin, CraftedDataView), else the bare
            // copy. 1083 matched the bare copy, which a sheathed sword hides and
            // HolsterPositionShift puts ~0.4 m down the blade: every place came out
            // 0.56-0.59 m off and was refused.
            MatrixFrame seen = h.LookFull != null && !LookShift ? Holster(h.Holster) : h.Local[0];
            if (h.Mirror)
                seen = Mirror(seen, MirrorAxis);
            MatrixFrame target = agentFrame.TransformToParent(_placeTarget);
            MatrixFrame want = target.TransformToParent(seen.Inverse());
            float[] pose = Solve(at, want, Pivot(h, at), agentFrame.rotation);
            // How far the weapon you see moves from where it hangs now.
            float moved = (at.TransformToParent(seen).origin - target.origin).Length;
            if (h.Place < 0 || moved > PlaceMaxM || Array.Exists(pose, float.IsNaN))
            {
                string spot = h.Place >= 0 ? PlaceName(h.Place) : "spot";
                _placeNote = "Too far from the " + spot + " (over " + PlaceMaxM.ToString("0.0", CultureInfo.InvariantCulture)
                             + " m) - hold it against your body and try again.";
                VrLog.Info("TEST 1083 holsters tab: '" + h.Key + "' too far from the " + spot + " ("
                           + moved.ToString("0.00", CultureInfo.InvariantCulture) + " m) - its spot goes back.");
                if (_placeHadZone)
                    _workZone[h.Key] = _placeZoneWas;
                else
                    _workZone.Remove(h.Key);
                return;
            }

            // TEST 1132 ("it snapped to the left hip instead of the right"): does the
            // hanging copy's long axis, posed, lie along the held mesh's? A copy whose
            // mesh is in another space (the engine's holster batch) swings round the hip.
            if (h.Copies.Count > 0 && _placeLen > 0f)
            {
                MatrixFrame posed = Posed(at, Pivot(h, at), agentFrame.rotation, pose).TransformToParent(h.Mirror ? Mirror(h.Local[0], MirrorAxis) : h.Local[0]);
                Vec3 hungAxis = LongAxis(h.Copies[0], posed, out float hungLen);
                Vec3 heldAxis = agentFrame.rotation.TransformToParent(_placeAxis);
                float cos = Math.Abs(Vec3.DotProduct(hungAxis.NormalizedCopy(), heldAxis.NormalizedCopy()));
                VrLog.Info(string.Format(CultureInfo.InvariantCulture,
                    "TEST 1132 holsters tab: '{0}' held mesh {1:F2} m long, hung copy {2:F2} m; their long axes {3:F0} deg apart once placed "
                    + "(near 0 = the copy lies where it was held); copy {4:F2} m {5} of the torso, held {6:F2} m {7}; look {8}.",
                    h.Key, _placeLen, hungLen, Math.Acos(Math.Min(1f, cos)) * 57.29578f,
                    Math.Abs(Vec3.DotProduct(posed.origin - _torsoA, _bodySide)), Vec3.DotProduct(posed.origin - _torsoA, _bodySide) < 0f ? "left" : "right",
                    Math.Abs(Vec3.DotProduct(target.origin - _torsoA, _bodySide)), Vec3.DotProduct(target.origin - _torsoA, _bodySide) < 0f ? "left" : "right",
                    h.LookFull != null ? "sheath" : "bare"));
            }

            _workPose[h.Key + "|" + h.Place] = pose;
            _placeNote = "Placed on the " + PlaceName(h.Place) + " - not saved yet: Save to this item or to its class.";
            VrLog.Info("TEST 1080 holsters tab: '" + h.Key + "' placed by hand on the " + PlaceName(h.Place) + ", "
                       + moved.ToString("0.00", CultureInfo.InvariantCulture) + " m from where it hung (pose "
                       + string.Join(", ", Array.ConvertAll(pose, x => x.ToString("0.###", CultureInfo.InvariantCulture))) + ").");
        }

        /// <summary>TEST 1080: the end of a place-by-hand, for the panel's status line.</summary>
        internal static string TakePlaceNote()
        {
            string note = _placeNote;
            _placeNote = null;
            return note;
        }

        /// <summary>A world vector turned by a rotation given in the body's axes.</summary>
        private static Vec3 Turn(Mat3 axes, Mat3 turn, Vec3 v) =>
            axes.TransformToParent(turn.TransformToParent(axes.TransformToLocal(v)));

        private static Hung ToolHung(int slot) =>
            slot >= 0 && slot < Slots && ReferenceEquals(_viewMission, Mission.Current) ? _hung[slot] : null;

        /// <summary>The holster map (VrHolsterMapVM): where a slot hangs in this mission -
        /// 0 / 1 left / right shoulder, 2 / 3 left / right hip, -1 not holstered yet (or
        /// a classic back weapon). stack: second on its shoulder.</summary>
        internal static int SpotOf(int slot, out bool stack)
        {
            stack = false;
            Hung h = ToolHung(slot);
            if (h == null)
                return -1;
            stack = h.Stack;
            if (h.Place >= 0)
                return h.Place;
            return h.Side != null ? ((h.Side == "L") != h.Mirror ? 2 : 3) : -1;   // classic: hips only
        }

        /// <summary>Out of a mission: the spot the item had in the last one this session
        /// (key from KeyOf), -1 if it never hung.</summary>
        internal static int LastSpot(string key, out bool stack)
        {
            stack = false;
            if (key == null || !_spots.TryGetValue(key, out Spot s))
                return -1;
            stack = s.Stack;
            return s.Place >= 0 ? s.Place : s.Seen;
        }

        /// <summary>The tab's view of a slot: 1 adjustable, 0 not placed yet, -1
        /// nothing (or classic on). values gets the pose, zone the spot asked for.</summary>
        internal static int ToolSnapshot(int slot, float[] values, out string label, out int zone)
        {
            zone = 0;
            Array.Clear(values, 0, values.Length);
            if (Classic)
            {
                label = "Classic holsters are on - turn them off above to move weapons.";
                return -1;
            }

            Hung h = ToolHung(slot);
            if (h == null)
            {
                label = "Slot " + (slot + 1) + ": nothing hangs there.";
                return -1;
            }

            zone = ZoneOf(h);
            if (h.Bone < 0 || h.Place < 0)
            {
                label = h.Name + ": not on its holster yet - put it away once.";
                return 0;
            }

            float[] p = PoseOf(h);
            if (p != null)
                Array.Copy(p, values, Math.Min(6, values.Length));

            if (slot == _placeSlot && !_placeHeld)
            {
                label = h.Name + (h.Wielded
                    ? " - hold it where it should hang, then a grip for half a second (its own: let up, squeeze again)"
                    : " - draw it, hold it where it should hang, then a grip for half a second");
                return 1;
            }

            bool unsaved = _workZone.ContainsKey(h.Key) || _workPose.ContainsKey(h.Key + "|" + h.Place);
            label = h.Name + " - on the " + h.Where + (h.Wielded ? " (in your hand: its holster shows)" : "")
                    + (unsaved ? " - NOT SAVED" : "");
            return 1;
        }

        internal static string ToolCommand(int slot, BvrHolsterCommand command, float[] v)
        {
            if (command == BvrHolsterCommand.None || Classic)
                return null;

            Hung h = ToolHung(slot);
            if (h == null)
                return "Nothing hangs in that slot.";

            string work = h.Key + "|" + h.Place;
            if (command >= BvrHolsterCommand.Zone0 && command < BvrHolsterCommand.Zone0 + ZoneLabels.Length)
            {
                int zone = command - BvrHolsterCommand.Zone0;
                _workZone[h.Key] = zone;
                VrLog.Info("TEST 1070 holsters tab: '" + h.Key + "' -> " + ZoneLabels[zone] + " (not saved yet).");
                return ZoneLabels[zone] + " - not saved yet.";
            }

            switch (command)
            {
                case BvrHolsterCommand.Adjust:
                case BvrHolsterCommand.Zero:
                    if (h.Place < 0)
                        return "Put it away once, so it has a spot to move from.";
                    _workPose[work] = command == BvrHolsterCommand.Zero ? new float[6] : (float[])v.Clone();
                    return command == BvrHolsterCommand.Zero ? "Zeroed - not saved yet." : null;

                case BvrHolsterCommand.Revert:
                    Drop(h.Key);
                    return "Back to the saved spot and pose.";

                case BvrHolsterCommand.Mirror:
                    if (h.Place < 0)
                        return "Put it away once, so it has a spot to mirror.";
                    _workPose[h.Key + "|" + (h.Place ^ 1)] = MirrorPose(PoseOf(h) ?? new float[6]);
                    return "Mirrored onto the " + PlaceName(h.Place ^ 1) + " - Save keeps both sides.";

                case BvrHolsterCommand.Place:
                    if (h.Bone < 0)
                        return "Put it away once, so it has a spot to move from.";
                    // TEST 1083: picked in the tab - into the hand.
                    Agent agent = Mission.Current?.MainAgent;
                    if (!h.Wielded && agent != null && agent.IsActive())
                        agent.TryToWieldWeaponInSlot((EquipmentIndex)slot, Agent.WeaponWieldActionType.Instant, false);
                    _placeSlot = slot;
                    _placeItem = h.Key;
                    _placeHeld = false;
                    _placeDownAt[0] = _placeDownAt[1] = 0;
                    _placeUp[0] = _placeUp[1] = false;
                    _placeWielded = false;
                    return "In your hand: hold it where it should hang, then a grip for "
                           + PlaceHoldS.ToString("0.0", CultureInfo.InvariantCulture) + " s.";

                case BvrHolsterCommand.SaveItem:
                case BvrHolsterCommand.SaveClass:
                    return Save(h, command == BvrHolsterCommand.SaveClass);
            }

            return null;
        }

        /// <summary>The spot and this spot's pose into the item's or the class's
        /// keys (and the mod's default cfg, like the weapon poses). A class save
        /// also rewrites the item's own saves, which would shadow it.</summary>
        private static string Save(Hung h, bool toClass)
        {
            int zone = ZoneOf(h);
            float[] pose = PoseOf(h);
            string item = "item_" + h.Key;
            var scopes = new List<string> { toClass ? "class_" + h.Class : item };
            if (toClass)
                scopes.Add(item);

            foreach (string scope in scopes)
            {
                // On a class save the item's own keys are rewritten only where they exist.
                bool shadow = toClass && scope == item;
                string zoneKey = "holster_zone_" + scope;
                if (!shadow || VrConfig.Int(zoneKey, -1) >= 0)
                    VrConfig.SaveToMod(zoneKey, zone.ToString(CultureInfo.InvariantCulture));
                // TEST 1182: the hip holster this pose is an offset from.
                if (h.Hips && !string.IsNullOrEmpty(h.Holster) && (!shadow || VrConfig.String("holster_hip_base_" + scope, "").Length > 0))
                    VrConfig.SaveToMod("holster_hip_base_" + scope, h.Holster);

                // TEST 1080: the spot it hangs on, and any other spot edited (a mirror).
                for (int place = 0; place < PlaceKeys.Length; place++)
                {
                    float[] at = place == h.Place ? pose
                                 : _workPose.TryGetValue(h.Key + "|" + place, out float[] work) ? work : null;
                    if (at == null)
                        continue;
                    string poseKey = PoseKey(place, scope);
                    if (shadow && SavedPose(poseKey) == null)
                        continue;
                    VrConfig.SaveToMod(poseKey, string.Join(",", Array.ConvertAll(at,
                        x => x.ToString("0.####", CultureInfo.InvariantCulture))));
                    _savedPose.Remove(poseKey);
                }
            }

            Drop(h.Key);
            string what = (toClass ? "every " + h.Class : "this " + h.Name) + ": " + ZoneLabels[zone]
                          + (pose != null && h.Place >= 0 ? ", pose on the " + PlaceName(h.Place) : "");
            VrLog.Info("TEST 1070 holsters tab: saved for " + what + ".");
            return "Saved for " + what + ".";
        }

        /// <summary>TEST 1132: a metamesh's longest box side as a world direction (and its
        /// length), drawn at <paramref name="at"/>.</summary>
        private static Vec3 LongAxis(MetaMesh meta, MatrixFrame at, out float len)
        {
            Box(meta, out Vec3 lo, out Vec3 hi);
            Vec3 size = hi - lo;
            if (!(size.x >= 0f))
            {
                len = 0f;
                return Vec3.Zero;
            }
            len = Math.Max(size.x, Math.Max(size.y, size.z));
            return size.x == len ? at.rotation.s : size.y == len ? at.rotation.f : at.rotation.u;
        }

        private static string PlaceName(int place) =>
            place == 0 ? "left shoulder" : place == 1 ? "right shoulder" : place == 2 ? "left hip" : "right hip";

        private static void Drop(string itemId)
        {
            _workZone.Remove(itemId);
            for (int place = 0; place < PlaceKeys.Length; place++)
                _workPose.Remove(itemId + "|" + place);
        }
    }
}
