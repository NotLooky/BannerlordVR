using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using BannerlordVR.Interop;
using TaleWorlds.Core;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;

namespace BannerlordVR.VR
{
    /// <summary>
    /// TEST 1240: a HELD arrow (bow) or bolt (crossbow) sits on the DRAWN hand
    /// like a weapon - placed from the hand bone in the weapon pass
    /// (VrWeaponHands.PlaceHeldAmmo), so it no longer slides against the hand
    /// that was posed from a different input sample, calibration and weight.
    /// The Calibration tool edits it in "Weapon in hand" and its hand in "Hand
    /// holding a weapon", whenever the picked hand holds one.
    ///
    /// Arrow pose: x y z metres in the hand bone's axes (as a weapon's), then yaw
    /// pitch roll degrees about the nock in the arrow's own axes; zero = the old
    /// spot (bow_nock_grip, along the controller's aim). Keys ammo_item_[id]_x ..
    /// or ammo_class_Arrows_ / ammo_class_Bolts_. The hand pose is TEST 960's
    /// (ammo_hand_item_ / ammo_hand_class_). The item beats the class.
    /// ponytail: no pose profiles and no left-handed mirror - add if wanted.
    /// </summary>
    internal static class VrAmmoPose
    {
        private static readonly string[] DofName = { "x", "y", "z", "yaw", "pitch", "roll" };
        private const int Dof = 6;
        private const float ToRad = (float)(Math.PI / 180.0);

        private static readonly Dictionary<string, float[]> _poses = new Dictionary<string, float[]>(StringComparer.Ordinal);
        private static readonly HashSet<string> _dirty = new HashSet<string>(StringComparer.Ordinal);
        private static long _placedAt;

        /// <summary>The controller holding an arrow or bolt now (not nocked or seated).</summary>
        internal static VrHand? HeldBy => VrBow.HeldArrowBy ?? VrCrossbow.HeldBoltBy;

        /// <summary>The hand pass placed it within the last 0.1 s - VrBow and
        /// VrCrossbow fall back to the controller only when it did not.</summary>
        internal static bool PlacedRecently => Stopwatch.GetTimestamp() - _placedAt < Stopwatch.Frequency / 10;

        // TEST 1270: the hand poses (holding, drawing) go by the BOW or crossbow in
        // hand - one bow's pose no longer moves another's; where the arrow sits
        // in the fingers goes by the ammo. Item = this weapon / ammo, class = every
        // Bow, Crossbow or Arrows with no pose of its own.
        private static ItemObject Source(string kind)
            => kind == Arrow ? VrBow.AmmoItem : Mission.Current?.MainAgent?.WieldedWeapon.Item;

        private static string Id(string kind) => Source(kind)?.StringId ?? string.Empty;
        private static string Cls(string kind) => Source(kind)?.Type.ToString() ?? string.Empty;

        // TEST 1250b: what a pose is of - the arrow, the hand holding it, or the
        // hand drawing the string with it nocked.
        internal const string Arrow = "ammo_", Hand = "ammo_hand_", Draw = "ammo_draw_";

        /// <summary>The controller drawing the string with a nocked arrow.</summary>
        internal static VrHand? DrawingBy => VrBow.DrawingBy;

        private static string Key(string kind, string scope, string name)
        {
            if (name.Length == 0)
                return null;
            var sb = new StringBuilder(kind).Append(scope).Append('_');
            foreach (char c in name)
                sb.Append(char.IsLetterOrDigit(c) || c == '_' || c == '-' || c == '.' ? c : '_');
            return sb.Append('_').ToString();
        }

        private static float[] Of(string key)
        {
            if (key == null)
                return null;
            if (_poses.TryGetValue(key, out float[] pose))
                return pose;

            pose = new float[Dof];
            bool any = false;
            for (int i = 0; i < Dof; i++)
            {
                float v = VrConfig.Float(key + DofName[i], float.NaN);
                if (!float.IsNaN(v))
                {
                    pose[i] = v;
                    any = true;
                }
            }
            if (!any)
                return null;
            _poses[key] = pose;
            return pose;
        }

        /// <summary>Item, then class; a hand pose then falls back to the one saved by
        /// the ARROW class before TEST 1270, so an older save starts every bow.</summary>
        private static float[] Resolve(string kind)
            => Of(Key(kind, "item", Id(kind))) ?? Of(Key(kind, "class", Cls(kind)))
               ?? (kind == Arrow ? null : Of(Key(kind, "class", Cls(Arrow))));

        /// <summary>The old spot in the controller's grip frame: the nock at
        /// bow_nock_grip, the shaft along the aim ray, rolled by the grip's u.</summary>
        internal static MatrixFrame DefaultInGrip(MatrixFrame grip, MatrixFrame aim)
        {
            MatrixFrame local = MatrixFrame.Identity;
            local.origin = VrBow.NockGrip;
            local.rotation.f = grip.rotation.TransformToLocal(aim.rotation.f);
            local.rotation.u = new Vec3(0f, 0f, 1f);
            local.rotation.Orthonormalize();
            return local;
        }

        /// <summary>The nock frame in world, from the drawn hand bone and the
        /// default spot in that bone's frame, moved by this ammo's pose.</summary>
        internal static MatrixFrame Place(MatrixFrame hand, MatrixFrame defaultInHand)
        {
            _placedAt = Stopwatch.GetTimestamp();
            MatrixFrame nock = hand.TransformToParent(defaultInHand);
            nock.rotation.Orthonormalize();

            float[] p = Resolve(Arrow);
            if (p == null)
                return nock;

            nock.origin += hand.rotation.TransformToParent(new Vec3(p[0], p[1], p[2]));
            nock.rotation.RotateAboutUp(p[3] * ToRad);
            nock.rotation.RotateAboutSide(p[4] * ToRad);
            nock.rotation.RotateAboutForward(p[5] * ToRad);
            return nock;
        }

        /// <summary>TEST 960's held-hand pose for the hand holding the ammo, or
        /// (TEST 1250b) drawing the string with it.</summary>
        internal static bool TryHandPose(VrHand controller, out MatrixFrame pose)
        {
            pose = MatrixFrame.Identity;
            string kind = HeldBy == controller ? Hand : DrawingBy == controller ? Draw : null;
            if (kind == null)
                return false;
            float[] p = Resolve(kind);
            if (p == null || Array.TrueForAll(p, v => v == 0f))
                return false;

            pose.rotation.RotateAboutUp(p[3] * ToRad);
            pose.rotation.RotateAboutSide(p[4] * ToRad);
            pose.rotation.RotateAboutForward(p[5] * ToRad);
            pose.origin = new Vec3(p[0], p[1], p[2], -1f);
            return true;
        }

        /// <summary>What the tool edits for this mode (0 weapon, 2 held hand) and
        /// hand (0 main, 1 off): an arrow or bolt in it, the hand holding it, the
        /// hand drawing the string - or null, the weapon tool's as before.</summary>
        internal static string ToolKind(int mode, int hand)
        {
            VrHand side = hand == 0 ? VrHandSlots.MainController : VrHandSlots.OffController;
            if (HeldBy == side)
                return mode == 0 ? Arrow : mode == 2 ? Hand : null;
            return mode == 2 && DrawingBy == side ? Draw : null;
        }

        internal static int ToolSnapshot(string kind, float[] values, out string label)
        {
            Array.Clear(values, 0, Dof);
            string itemKey = Key(kind, "item", Id(kind));
            float[] pose = Resolve(kind);
            if (pose != null)
                Array.Copy(pose, values, Dof);

            string from = pose == null ? "no pose yet" : Of(itemKey) != null ? "its own ITEM pose" : "its CLASS pose";
            label = (kind == Draw ? "Hand drawing the string of " : kind == Hand ? "Hand holding the ammo for " : "Holding ")
                    + Id(kind) + " (" + Cls(kind) + ") - " + from
                    + (itemKey != null && _dirty.Contains(itemKey) ? ", NOT SAVED" : string.Empty);
            return 1;
        }

        /// <summary>The weapon tool's rules: edits go to the item as a working
        /// copy; the saves pick the item or its class.</summary>
        internal static string ToolCommand(string kind, BvrToolCommand command, float[] values)
        {
            string itemKey = Key(kind, "item", Id(kind));
            if (itemKey == null)
                return "Nothing held to align.";

            switch (command)
            {
                case BvrToolCommand.Adjust:
                case BvrToolCommand.Zero:
                {
                    float[] pose = Of(itemKey);
                    if (pose == null)
                        _poses[itemKey] = pose = new float[Dof];
                    if (command == BvrToolCommand.Zero)
                        Array.Clear(pose, 0, Dof);
                    else
                        Array.Copy(values, pose, Dof);
                    _dirty.Add(itemKey);
                    return command == BvrToolCommand.Zero ? "Zeroed - not saved yet." : null;
                }

                case BvrToolCommand.Revert:
                    _poses.Remove(itemKey);     // the next read comes from the config
                    _dirty.Remove(itemKey);
                    return "Back to the saved pose.";

                case BvrToolCommand.SaveItem:
                    Save(itemKey, values);
                    return "Saved to this " + (kind == Arrow ? "ammo" : "weapon") + " only: " + Id(kind) + ".";

                case BvrToolCommand.SaveClass:
                {
                    string classKey = Key(kind, "class", Cls(kind));
                    if (classKey == null)
                        return "This ammo has no class to save under.";
                    // An unsaved item working copy drops so the class takes over; a
                    // saved item pose outranks the class, so it is written too (271b).
                    if (!float.IsNaN(VrConfig.Float(itemKey + "x", float.NaN)))
                        Save(itemKey, values);
                    else
                        _poses.Remove(itemKey);
                    _dirty.Remove(itemKey);
                    Save(classKey, values);
                    return "Saved to every " + Cls(kind) + " with no pose of its own.";
                }
            }

            return null;
        }

        private static void Save(string key, float[] values)
        {
            float[] pose = new float[Dof];
            Array.Copy(values, pose, Dof);
            _poses[key] = pose;
            _dirty.Remove(key);

            var line = new StringBuilder();
            for (int i = 0; i < Dof; i++)
            {
                string value = pose[i].ToString(i < 3 ? "0.000" : "0.0", CultureInfo.InvariantCulture);
                VrConfig.SaveToMod(key + DofName[i], value);
                line.Append(key).Append(DofName[i]).Append(" = ").Append(value).Append("; ");
            }
            VrLog.Info("TEST 1240 ammo pose: written to the config - " + line);
        }
    }
}
