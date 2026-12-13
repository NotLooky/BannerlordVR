using System;
using System.Collections.Generic;
using BannerlordVR.Interop;
using HarmonyLib;
using TaleWorlds.Core;
using TaleWorlds.Engine;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;

namespace BannerlordVR.VR.Physics
{
    // Blade & Sorcery: an arrow stuck in you, or in a shield, is an item like
    // any other: it can be grabbed, pulled out, held and thrown. Bannerlord
    // keeps a missile that struck an agent as one of its attached weapons, on
    // a bone (Agent.GetAttachedWeapon and its frame, local to the bone), and
    // one that struck a shield as one of the shield's own (MissionWeapon
    // GetAttachedWeapon, local to the shield's entity; Mission sticks it with
    // Agent.AttachWeaponToWeapon). An empty hand closing on one takes it out
    // and holds it where it was; opening the hand throws it with the hand's
    // speed (a missile of the player's, as VrThrow throws), or drops it.
    internal static class StuckMissiles
    {
        public const float Reach = .16f, ShieldSearch = 2.5f, ThrowSpeed = 3, ThrowGain = 1.5f;
        private static bool _broken;

        private sealed class Held
        {
            public bool Active;
            public MissionWeapon Weapon;
            public GameEntity Entity;
            public MatrixFrame Local, LastWorld, HandFrame;
            // The shaft's two ends in the arrow's own frame (its mesh's long side).
            public Vec3 ShaftA, ShaftB;
            // The other hand holding it too (-1 none) and where that hand is.
            public int Second = -1;
            public Vec3 SecondAt;
            public readonly Vec3[] Positions = new Vec3[6];
            public readonly float[] Times = new float[6];
            public int Count;
        }
        private static readonly Held[] Hands = { new Held(), new Held() };

        // TEST 1549: a hand closed on a stuck arrow is held on it (the drawn
        // hand pinned to that spot of the shaft, VrWorldCollide.Pin) and the
        // arrow stays in; pulled PullOut away from it, it comes out.
        public const float PullOut = .08f;
        private sealed class Grip
        {
            public bool Active;
            public Agent Owner;
            public EquipmentIndex Shield;
            public int Index, Count;
            public Vec3 Local;      // the spot taken, in the arrow's frame as drawn
            public Vec3 Offset;     // the controller's hand from that spot, at the press
        }
        private static readonly Grip[] Grips = { new Grip(), new Grip() };

        public static bool Holding(int hand) => hand >= 0 && hand < Hands.Length && (Hands[hand].Active || Grips[hand].Active || PrimaryOf(hand) >= 0);
        // The hand whose arrow this hand holds as its second hand, or -1.
        private static int PrimaryOf(int hand)
        {
            for (int i = 0; i < Hands.Length; i++) if (i != hand && Hands[i].Active && Hands[i].Second == hand) return i;
            return -1;
        }

        // The shield BannerlordVR draws in the hand (VrSkinnedWeapon's copy)
        // is not where the game's own shield entity sits.
        private delegate bool MeshWorldFn(HandRole role, out MatrixFrame meshWorld, out EquipmentIndex slot);
        private static readonly MeshWorldFn MeshWorld = Bind();
        private static MeshWorldFn Bind()
        {
            var method = AccessTools.Method(typeof(VrSkinnedWeapon), "TryMeshWorld");
            if (method == null) return null;
            try { return Delegate.CreateDelegate(typeof(MeshWorldFn), method, false) as MeshWorldFn; } catch (Exception) { return null; }
        }
        internal static bool DrawnShield(Agent player, out MatrixFrame meshWorld)
        {
            meshWorld = MatrixFrame.Identity;
            EquipmentIndex off = player?.GetOffhandWieldedItemIndex() ?? EquipmentIndex.None;
            if (MeshWorld == null || off == EquipmentIndex.None) return false;
            foreach (HandRole role in new[] { HandRole.Off, HandRole.Main })
                if (MeshWorld(role, out meshWorld, out EquipmentIndex slot) && slot == off) return true;
            return false;
        }

        private struct Found { public int Index; public float Gap; public MatrixFrame World; public Agent Owner; public EquipmentIndex Shield; public Vec3 Point; }

        public static bool TryPull(Agent player, MatrixFrame hand, int handIndex)
        {
            if (_broken || player == null || Holding(handIndex)) return false;
            try
            {
                if (TakeSecond(hand, handIndex)) return true;
                var best = new Found { Index = -1, Gap = float.MaxValue };
                FromBones(player, hand.origin, ref best);
                FromShield(player, hand.origin, ref best);
                Mission mission = Mission.Current;
                if (mission != null)
                    foreach (Agent agent in mission.GetNearbyAgents(hand.origin.AsVec2, ShieldSearch, new MBList<Agent>()))
                        if (agent != player && agent.IsHuman) FromShield(agent, hand.origin, ref best);
                if (best.Index < 0) return false;
                // A grip that missed: how far the nearest arrow was, and on
                // what (an arrow that could not be taken left no trace).
                if (best.Gap > Reach)
                {
                    PhysicsLog.Info(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                        "STUCK_MISSILE none in reach ({0:F2} m): nearest {1} on {2} at {3:F2} m from the hand",
                        Reach, (best.Shield == EquipmentIndex.None ? best.Owner.GetAttachedWeapon(best.Index) :
                            best.Owner.Equipment[best.Shield].GetAttachedWeapon(best.Index)).Item?.StringId ?? "?",
                        best.Shield == EquipmentIndex.None ? (best.Owner == player ? "the player's body" : "agent " + best.Owner.Index) :
                            (best.Owner == player ? "the player's shield" : "agent " + best.Owner.Index + "'s shield"), best.Gap));
                    return false;
                }

                Grip g = Grips[handIndex];
                g.Owner = best.Owner; g.Shield = best.Shield; g.Index = best.Index;
                g.Count = best.Shield == EquipmentIndex.None ? best.Owner.GetAttachedWeaponsCount() : best.Owner.Equipment[best.Shield].GetAttachedWeaponsCount();
                if (!ArrowWorld(g, out MatrixFrame drawn)) return false;
                g.Local = drawn.TransformToLocalNonOrthogonal(new MatrixFrame(Mat3.Identity, best.Point)).origin;
                g.Offset = hand.origin - best.Point;
                g.Active = true;
                VrWorldCollide.Pin(handIndex, best.Point);
                PhysicsInterop.Haptic(handIndex, .3f, .03f);
                PhysicsLog.Info(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "STUCK_MISSILE hand closed on an arrow in {0} ({1:F2} m from the hand); pull {2:F2} m to take it out",
                    best.Shield == EquipmentIndex.None ? "the body" : "a shield", best.Gap, PullOut));
                return true;
            }
            catch (Exception ex)
            {
                _broken = true;
                PhysicsLog.Error("Pulling a stuck missile failed; arrows stay in for this session.", ex);
                return false;
            }
        }

        // Where the gripped arrow is drawn now (the copy on the body, the
        // shield as drawn); false when it is gone (taken, the shield away).
        private static bool ArrowWorld(Grip g, out MatrixFrame world)
        {
            world = MatrixFrame.Identity;
            Agent a = g.Owner;
            if (a == null || !a.IsActive()) return false;
            if (g.Shield == EquipmentIndex.None)
            {
                int count = a.GetAttachedWeaponsCount();
                if (count < g.Count || g.Index >= count) return false;
                g.Count = count;
                if (a == Mission.Current?.MainAgent && !_copyBroken && g.Index < BodyCopies.Count && BodyCopies[g.Index] != null)
                {
                    world = BodyCopies[g.Index].GetGlobalFrame();
                    return true;
                }
                Skeleton skeleton = a.AgentVisuals?.GetSkeleton();
                sbyte bone = a.GetAttachedWeaponBoneIndex(g.Index);
                if (skeleton == null || bone < 0 || bone >= skeleton.GetBoneCount()) return false;
                world = AttachedWorld(a, skeleton, a.AgentVisuals.GetFrame(), g.Index, bone);
                return true;
            }
            if (a.GetOffhandWieldedItemIndex() != g.Shield) return false;
            MissionWeapon shield = a.Equipment[g.Shield];
            int stuck = shield.IsEmpty ? 0 : shield.GetAttachedWeaponsCount();
            if (stuck < g.Count || g.Index >= stuck) return false;
            g.Count = stuck;
            MatrixFrame frame;
            if (a == Mission.Current?.MainAgent && DrawnShield(a, out MatrixFrame mesh)) frame = mesh;
            else
            {
                WeakGameEntity entity = a.SafeGetWeaponEntityFromEquipmentSlot(g.Shield);
                if (!entity.IsValid) return false;
                frame = entity.GetGlobalFrame();
            }
            world = frame.TransformToParent(shield.GetAttachedWeaponFrame(g.Index));
            return true;
        }

        private static void EndGrip(int handIndex, bool snap)
        {
            Grips[handIndex].Active = false;
            Grips[handIndex].Owner = null;
            VrWorldCollide.Unpin(handIndex, snap);
        }

        // The gripped arrow: the hand stays on it while the grip holds; pulled
        // far enough off it, it comes out and is held as drawn, its spot in the fist.
        private static void TickGrip(Agent player, int handIndex, MatrixFrame hand, bool grip)
        {
            Grip g = Grips[handIndex];
            if (!grip || !ArrowWorld(g, out MatrixFrame drawn)) { EndGrip(handIndex, false); return; }
            Vec3 spot = drawn.TransformToParent(g.Local);
            VrWorldCollide.Pin(handIndex, spot);
            if ((hand.origin - g.Offset - spot).Length < PullOut) return;
            // TEST 1550: taken out BEFORE the grip ends - EndGrip forgets the
            // owner, and TakeOut read it (null: every arrow stuck for the session).
            try { TakeOut(player, g, hand, handIndex, drawn, spot); }
            catch (Exception ex) { PhysicsLog.Error("Pulling a stuck missile failed; it stays in.", ex); }
            EndGrip(handIndex, true);
        }

        // The missile taken off its owner's body or shield; `from` says whose.
        private static MissionWeapon Detach(Agent player, Agent owner, EquipmentIndex shieldSlot, int index, Vec3 spot, out string from)
        {
            MissionWeapon pulled;
            if (shieldSlot == EquipmentIndex.None)
            {
                pulled = owner.GetAttachedWeapon(index);
                owner.DeleteAttachedWeapon(index);
                BloodFx.Burst(BloodFx.Kind.Exit, spot, Vec3.Up);
                from = owner == player ? "the player" : "agent " + owner.Index;
                return pulled;
            }
            // No native call takes one missile off a shield: it is
            // taken from the shield's list and the shield re-equipped,
            // which draws the arrows left (EquipWeaponWithNewEntity
            // re-attaches them) and keeps it wielded.
            MissionWeapon shield = owner.Equipment[shieldSlot];
            pulled = shield.GetAttachedWeapon(index);
            shield.RemoveAttachedWeapon(index);
            // TEST 1548: the player's shield is only taken off its list
            // (shared with the slot's copy): VrSkinnedWeapon redraws the
            // arrows on the VR copy from it, the engine's own are already
            // meshless. Re-equipped (isWieldedOnSpawn), it unwielded the
            // shield and the other hand's weapon.
            if (owner != player)
                owner.EquipWeaponWithNewEntity(shieldSlot, ref shield);
            from = (owner == player ? "the player's" : "agent " + owner.Index + "'s") + " shield";
            return pulled;
        }

        /// <summary>
        /// TEST 1611: the bow's string hand closing on an arrow stuck in you, your
        /// shield or a shield in reach: it comes out at once and goes into the quiver
        /// (VrBow then holds it to nock). False when none is in reach, it is not an
        /// arrow, or there is no quiver to put it in; `note` says what happened.
        /// </summary>
        internal static bool TakeForBow(Agent player, Vec3 hand, int handIndex, out string note)
        {
            note = "";
            if (_broken || player == null || Holding(handIndex)) return false;
            try
            {
                var best = new Found { Index = -1, Gap = float.MaxValue };
                FromBones(player, hand, ref best);
                FromShield(player, hand, ref best);
                Mission mission = Mission.Current;
                if (mission != null)
                    foreach (Agent agent in mission.GetNearbyAgents(hand.AsVec2, ShieldSearch, new MBList<Agent>()))
                        if (agent != player && agent.IsHuman) FromShield(agent, hand, ref best);
                if (best.Index < 0 || best.Gap > Reach) return false;
                MissionWeapon stuck = best.Shield == EquipmentIndex.None ? best.Owner.GetAttachedWeapon(best.Index)
                    : best.Owner.Equipment[best.Shield].GetAttachedWeapon(best.Index);
                if (stuck.Item?.Type != ItemObject.ItemTypeEnum.Arrows)
                {
                    note = "the nearest stuck missile is '" + (stuck.Item?.StringId ?? "?") + "', not an arrow";
                    return false;
                }
                EquipmentIndex slot = QuiverFor(player, stuck);
                if (slot == EquipmentIndex.None)
                {
                    note = "no quiver with room for '" + stuck.Item.StringId + "' and no free slot";
                    return false;
                }
                MissionWeapon pulled = Detach(player, best.Owner, best.Shield, best.Index, best.Point, out string from);
                var one = new MissionWeapon(pulled.Item, pulled.ItemModifier, null, 1);
                if (player.Equipment[slot].IsEmpty) player.EquipWeaponWithNewEntity(slot, ref one);
                else player.SetWeaponAmountInSlot(slot, (short)(player.Equipment[slot].Amount + 1), true);
                PhysicsInterop.Haptic(handIndex, .6f, .05f);
                note = "pulled '" + pulled.Item.StringId + "' out of " + from + " (" +
                       best.Gap.ToString("F2", System.Globalization.CultureInfo.InvariantCulture) + " m from the hand) into slot " + slot;
                PhysicsLog.Info("STUCK_MISSILE " + note);
                return true;
            }
            catch (Exception ex)
            {
                _broken = true;
                PhysicsLog.Error("Pulling a stuck arrow for the bow failed; arrows stay in for this session.", ex);
                return false;
            }
        }

        // A quiver of the same arrow (or the same type) with room, else an empty
        // weapon slot - what vanilla's pickup of a stuck missile would choose.
        private static EquipmentIndex QuiverFor(Agent player, MissionWeapon arrow)
        {
            var one = new MissionWeapon(arrow.Item, arrow.ItemModifier, null, 1);
            EquipmentIndex empty = EquipmentIndex.None, same = EquipmentIndex.None;
            for (EquipmentIndex s = EquipmentIndex.WeaponItemBeginSlot; s < EquipmentIndex.ExtraWeaponSlot; s++)
            {
                MissionWeapon w = player.Equipment[s];
                if (w.IsEmpty) { if (empty == EquipmentIndex.None) empty = s; continue; }
                if (!w.IsAnyConsumable() || !w.IsSameType(one) || !w.HasEnoughSpaceForAmount(1)) continue;
                if (w.IsEqualTo(one)) return s;
                if (same == EquipmentIndex.None) same = s;
            }
            return same != EquipmentIndex.None ? same : empty;
        }

        private static void TakeOut(Agent player, Grip best, MatrixFrame hand, int handIndex, MatrixFrame drawn, Vec3 spot)
        {
            {
                MissionWeapon pulled = Detach(player, best.Owner, best.Shield, best.Index, spot, out string from);
                PhysicsInterop.Haptic(handIndex, .6f, .05f);
                // Out with the hand: the spot taken goes to the fist, the arrow
                // pointing as it was drawn.
                drawn.origin += hand.origin - spot;
                Hold(handIndex, pulled, hand, drawn);
                PhysicsLog.Info("STUCK_MISSILE pulled " + (pulled.Item?.StringId ?? "?") + " out of " + from + "; held");
            }
        }

        private static void FromBones(Agent agent, Vec3 hand, ref Found best)
        {
            int count = agent.GetAttachedWeaponsCount();
            if (count == 0 || agent.AgentVisuals == null) return;
            Skeleton skeleton = agent.AgentVisuals.GetSkeleton();
            if (skeleton == null) return;
            MatrixFrame visuals = agent.AgentVisuals.GetFrame();
            for (int i = 0; i < count; i++)
            {
                sbyte bone = agent.GetAttachedWeaponBoneIndex(i);
                if (bone < 0 || bone >= skeleton.GetBoneCount()) continue;
                MatrixFrame world = AttachedWorld(agent, skeleton, visuals, i, bone);
                if (agent == Mission.Current?.MainAgent && DrawnShaft(i, out Vec3 a, out Vec3 b))
                {
                    Vec3 point = Nearest(hand, a, b);
                    float gap = (hand - point).Length;
                    if (gap < best.Gap) best = new Found { Index = i, Gap = gap, World = world, Owner = agent, Shield = EquipmentIndex.None, Point = point };
                }
                else Consider(agent.GetAttachedWeapon(i), world, hand, i, agent, EquipmentIndex.None, ref best);
            }
        }

        // The shaft of the arrow drawn here, from its mesh's box: the long
        // side, end to end. Measured from the attach frame's origin along its
        // axes, the hand closed on the drawn arrow 0.2 to 0.35 m off it.
        private static bool DrawnShaft(int index, out Vec3 a, out Vec3 b)
        {
            a = b = Vec3.Zero;
            if (_copyBroken || index >= BodyCopies.Count || BodyCopies[index] == null) return false;
            GameEntity copy = BodyCopies[index];
            BoundingBox box = copy.GetLocalBoundingBox();
            Vec3 size = box.max - box.min;
            if (!InteractionMath.IsFinite(size) || size.Length < .05f) return false;
            Vec3 centre = (box.min + box.max) * .5f, half;
            if (size.x >= size.y && size.x >= size.z) half = new Vec3(size.x * .5f, 0, 0);
            else if (size.y >= size.z) half = new Vec3(0, size.y * .5f, 0);
            else half = new Vec3(0, 0, size.z * .5f);
            MatrixFrame frame = copy.GetGlobalFrame();
            a = frame.TransformToParent(centre - half); b = frame.TransformToParent(centre + half);
            return InteractionMath.IsFinite(a) && InteractionMath.IsFinite(b);
        }

        // BannerlordVR turns the player's chest toward the head in the saddle
        // (VrUpperBody.TorsoTwist, up to mounted_torso_twist_deg, the hips
        // with the horse, the spine a third more per bone) in the pose it
        // draws, after the frames read here: an arrow in the chest stayed
        // facing the horse's way. The same turn is given to it.
        private static readonly float MountedTwist = Math.Max(0, Math.Min(150, VrConfig.Float("mounted_torso_twist_deg", 90))) * (float)Math.PI / 180;
        private static readonly bool TwistOnFoot = VrConfig.Bool("torso_twist_on_foot", false);
        private static float TwistWeight(string bone)
        {
            bone = (bone ?? "").ToLowerInvariant();
            if (bone.Contains("clavicle") || bone.Contains("neck") || bone.Contains("head") || bone.Contains("chest") ||
                bone.Contains("spine2") || bone.Contains("spine3")) return 1;
            if (bone.Contains("spine1")) return 2f / 3;
            if (bone.Contains("spine")) return 1f / 3;
            return 0;
        }
        internal static MatrixFrame AttachedWorld(Agent agent, Skeleton skeleton, MatrixFrame visuals, int index, sbyte bone)
        {
            // Mission.CalculateAttachedLocalFrame: the frame is local to the
            // bone with the agent's scale taken out (GetUnitRotFrame). Composed
            // with it left in, every arrow sat AgentScale times farther out
            // from its bone (the player is scaled to their height), in the air.
            MatrixFrame world = visuals.TransformToParent(skeleton.SafeGetBoneEntitialFrameWithIndex(bone)).GetUnitRotFrame(agent.AgentScale)
                .TransformToParent(agent.GetAttachedWeaponFrame(index));
            if (agent != Mission.Current?.MainAgent || MountedTwist <= 0 || !VrCameraDriver.HasPose || (!agent.HasMount && !TwistOnFoot)) return world;
            float weight = TwistWeight(skeleton.SafeGetBoneName(bone));
            if (weight <= 0) return world;
            Vec3 f = visuals.rotation.f, h = VrCameraDriver.HeadFrame.rotation.f;
            float twist = (float)Math.Atan2(f.x * h.y - f.y * h.x, f.x * h.x + f.y * h.y);
            twist = Math.Max(-MountedTwist, Math.Min(MountedTwist, twist)) * weight;
            if (Math.Abs(twist) < 1e-3f) return world;
            float c = (float)Math.Cos(twist), sn = (float)Math.Sin(twist);
            Vec3 Turn(Vec3 v) => new Vec3(v.x * c - v.y * sn, v.x * sn + v.y * c, v.z);
            Vec3 pivot = visuals.origin;
            Vec3 rel = world.origin - pivot;
            world.origin = pivot + Turn(new Vec3(rel.x, rel.y, rel.z));
            world.rotation.s = Turn(world.rotation.s); world.rotation.f = Turn(world.rotation.f); world.rotation.u = Turn(world.rotation.u);
            return world;
        }

        private static void FromShield(Agent agent, Vec3 hand, ref Found best)
        {
            EquipmentIndex off = agent.GetOffhandWieldedItemIndex();
            if (off == EquipmentIndex.None) return;
            MissionWeapon shield = agent.Equipment[off];
            if (shield.IsEmpty || shield.CurrentUsageItem?.IsShield != true) return;
            int count = shield.GetAttachedWeaponsCount();
            if (count == 0) return;
            WeakGameEntity entity = agent.SafeGetWeaponEntityFromEquipmentSlot(off);
            if (!entity.IsValid) return;
            MatrixFrame frame = entity.GetGlobalFrame();
            // BannerlordVR takes the player's stuck arrows off the game's
            // shield entity (2 m from the hand in a test) and draws them on
            // its own copy, with the same local frames.
            if (agent == Mission.Current?.MainAgent && DrawnShield(agent, out MatrixFrame mesh)) frame = mesh;
            for (int i = 0; i < count; i++)
                Consider(shield.GetAttachedWeapon(i), frame.TransformToParent(shield.GetAttachedWeaponFrame(i)), hand, i, agent, off, ref best);
        }

        private static void Consider(MissionWeapon weapon, MatrixFrame world, Vec3 hand, int index, Agent owner, EquipmentIndex shield, ref Found best)
        {
            float length = Math.Max(.3f, (weapon.CurrentUsageItem?.WeaponLength ?? 80) * .01f);
            // The shaft's direction in the attach frame is not known here:
            // the nearest of its three axes both ways (with only two, an
            // arrow could only be taken by its point).
            float gap = float.MaxValue;
            Vec3 point = world.origin;
            foreach (Vec3 axis in new[] { world.rotation.u, -world.rotation.u, world.rotation.f, -world.rotation.f, world.rotation.s, -world.rotation.s })
            {
                if (axis.Length < 1e-4f) continue;
                Vec3 dir = axis.NormalizedCopy();
                float t = Math.Max(0, Math.Min(length, InteractionMath.Dot(hand - world.origin, dir)));
                Vec3 p = world.origin + dir * t;
                if ((hand - p).Length < gap) { gap = (hand - p).Length; point = p; }
            }
            if (gap < best.Gap) best = new Found { Index = index, Gap = gap, World = world, Owner = owner, Shield = shield, Point = point };
        }

        // The pulled missile in the hand: its own mesh where it was, moved
        // with the hand.
        private static void Hold(int handIndex, MissionWeapon weapon, MatrixFrame hand, MatrixFrame world)
        {
            Held held = Hands[handIndex];
            Clear(held);
            // The drawn shield's frame carries its scale: the arrow in the
            // hand was drawn as a huge bar. Made rigid below, from the shaft.
            MatrixFrame drawn = world;
            world.rotation.Orthonormalize();
            held.Active = true; held.Weapon = weapon; held.Count = 0;
            held.Local = hand.TransformToLocal(world);
            held.LastWorld = world;
            try
            {
                // The item's own mesh (arrow_bl_i): its flying mesh is a
                // plain brown stick drawn only in flight.
                string mesh = !string.IsNullOrEmpty(weapon.Item?.MultiMeshName) ? weapon.Item.MultiMeshName : weapon.Item?.FlyingMeshName;
                Scene scene = Mission.Current?.Scene;
                MetaMesh copy = string.IsNullOrEmpty(mesh) || scene == null ? null : MetaMesh.GetCopy(mesh, false, true);
                if (copy != null)
                {
                    held.Entity = GameEntity.CreateEmptyDynamic(scene, false);
                    held.Entity.AddMultiMesh(copy);
                    held.Entity.RecomputeBoundingBox();
                    // Held as an object is: the shaft through the closed hand,
                    // where the hand closed on it. Kept where it was, it hung
                    // up to Reach off the fist.
                    if (Shaft(held.Entity.GetLocalBoundingBox(), out held.ShaftA, out held.ShaftB))
                    {
                        // TEST 1549: Orthonormalize keeps f; an arrow whose shaft
                        // is another axis of a skewed frame turned in the hand.
                        world = Rigid(drawn, world, held.ShaftA, held.ShaftB);
                        Vec3 a = world.TransformToParent(held.ShaftA), b = world.TransformToParent(held.ShaftB);
                        world.origin += hand.origin - Nearest(hand.origin, a, b);
                        held.Local = hand.TransformToLocal(world);
                        held.LastWorld = world;
                    }
                    held.Entity.SetGlobalFrame(in world);
                }
            }
            catch (Exception) { held.Entity = null; }
            held.HandFrame = hand;
        }

        // `rigid` (orthonormal) turned so the shaft points exactly as in `drawn`,
        // its middle where it was drawn.
        private static MatrixFrame Rigid(MatrixFrame drawn, MatrixFrame rigid, Vec3 la, Vec3 lb)
        {
            Vec3 a = drawn.TransformToParent(la), b = drawn.TransformToParent(lb);
            Vec3 want = b - a, have = rigid.TransformToParent(lb) - rigid.TransformToParent(la);
            if (want.Length < 1e-3f || have.Length < 1e-3f) return rigid;
            want.Normalize(); have.Normalize();
            Vec3 axis = Vec3.CrossProduct(have, want);
            float sin = axis.Normalize(), angle = (float)Math.Atan2(sin, InteractionMath.Dot(have, want));
            if (sin > 1e-5f)
            {
                rigid.rotation.s = Turn(rigid.rotation.s, axis, angle);
                rigid.rotation.f = Turn(rigid.rotation.f, axis, angle);
                rigid.rotation.u = Turn(rigid.rotation.u, axis, angle);
            }
            Vec3 mid = (la + lb) * .5f;
            rigid.origin = Vec3.Zero;
            rigid.origin = (a + b) * .5f - rigid.TransformToParent(mid);
            return rigid;
        }

        // The long side of a mesh's box, end to end (DrawnShaft's measure).
        private static bool Shaft(BoundingBox box, out Vec3 a, out Vec3 b)
        {
            a = b = Vec3.Zero;
            Vec3 size = box.max - box.min;
            if (!InteractionMath.IsFinite(size) || size.Length < .05f) return false;
            Vec3 centre = (box.min + box.max) * .5f, half;
            if (size.x >= size.y && size.x >= size.z) half = new Vec3(size.x * .5f, 0, 0);
            else if (size.y >= size.z) half = new Vec3(0, size.y * .5f, 0);
            else half = new Vec3(0, 0, size.z * .5f);
            a = centre - half; b = centre + half;
            return true;
        }
        private static Vec3 Nearest(Vec3 p, Vec3 a, Vec3 b)
        {
            Vec3 ab = b - a;
            float len2 = ab.LengthSquared;
            float t = len2 < 1e-8f ? 0 : Math.Max(0, Math.Min(1, InteractionMath.Dot(p - a, ab) / len2));
            return a + ab * t;
        }

        // The other hand closing on an arrow already held: both hands hold it,
        // as a two-handed weapon, the shaft running from one hand to the other.
        private static bool TakeSecond(MatrixFrame hand, int handIndex)
        {
            int other = 1 - handIndex;
            if (other < 0 || other >= Hands.Length) return false;
            Held held = Hands[other];
            if (!held.Active || held.Second >= 0 || held.Entity == null || (held.ShaftA - held.ShaftB).Length < .05f) return false;
            Vec3 a = held.LastWorld.TransformToParent(held.ShaftA), b = held.LastWorld.TransformToParent(held.ShaftB);
            if ((hand.origin - Nearest(hand.origin, a, b)).Length > Reach) return false;
            held.Second = handIndex; held.SecondAt = hand.origin;
            PhysicsInterop.Haptic(handIndex, .4f, .04f);
            PhysicsLog.Info("STUCK_MISSILE second hand on the held " + (held.Weapon.Item?.StringId ?? "?"));
            return true;
        }

        // Two hands: the shaft turned about the first hand to point at the second.
        private static MatrixFrame TwoHanded(Held held, MatrixFrame world)
        {
            Vec3 a = world.TransformToParent(held.ShaftA), b = world.TransformToParent(held.ShaftB);
            Vec3 p = held.HandFrame.origin, d0 = b - a, d1 = held.SecondAt - p;
            if (d0.Length < 1e-3f || d1.Length < .05f) return world;
            d0.Normalize(); d1.Normalize();
            if (InteractionMath.Dot(d0, d1) < 0) d1 = -d1;
            Vec3 axis = Vec3.CrossProduct(d0, d1);
            float sin = axis.Normalize(), angle = (float)Math.Atan2(sin, InteractionMath.Dot(d0, d1));
            if (sin < 1e-5f) return world;
            world.rotation.s = Turn(world.rotation.s, axis, angle);
            world.rotation.f = Turn(world.rotation.f, axis, angle);
            world.rotation.u = Turn(world.rotation.u, axis, angle);
            world.origin = p + Turn(world.origin - p, axis, angle);
            return world;
        }
        private static Vec3 Turn(Vec3 v, Vec3 k, float angle)
        {
            float c = (float)Math.Cos(angle), sn = (float)Math.Sin(angle);
            return v * c + Vec3.CrossProduct(k, v) * sn + k * (InteractionMath.Dot(k, v) * (1 - c));
        }

        // Each frame with the hand's pose: the held missile follows, and is
        // let go as the grip opens.
        public static void Tick(Agent player, int handIndex, MatrixFrame hand, bool grip, float now)
        {
            if (!Holding(handIndex)) return;
            if (Grips[handIndex].Active) { TickGrip(player, handIndex, hand, grip); return; }
            int primary = PrimaryOf(handIndex);
            if (primary >= 0)
            {
                // The second hand: where it holds the shaft, until it opens.
                Held first = Hands[primary];
                first.SecondAt = hand.origin;
                if (!grip) { first.Second = -1; first.Local = first.HandFrame.TransformToLocal(first.LastWorld); }
                return;
            }
            Held held = Hands[handIndex];
            int slot = held.Count % held.Positions.Length;
            held.Positions[slot] = hand.origin; held.Times[slot] = now; held.Count++;
            held.HandFrame = hand;
            MatrixFrame world = hand.TransformToParent(held.Local);
            if (held.Second >= 0) world = TwoHanded(held, world);
            held.LastWorld = world;
            if (grip)
            {
                try { held.Entity?.SetGlobalFrame(in world); } catch (Exception) { }
                return;
            }
            if (held.Second >= 0)
            {
                // The first hand opens, the second keeps it (its own frame
                // arrives on its next tick; until then the first hand's turn).
                int second = held.Second;
                held.Second = -1; held.Count = 0;
                held.HandFrame = new MatrixFrame(hand.rotation, held.SecondAt);
                held.Local = held.HandFrame.TransformToLocal(world);
                Hands[handIndex] = Hands[second];
                Hands[second] = held;
                return;
            }
            Let(player, held, world, handIndex);
        }

        // The hand's speed over its last frames (about 0.06 s).
        private static Vec3 Velocity(Held held)
        {
            int n = Math.Min(held.Count, held.Positions.Length);
            if (n < 2) return Vec3.Zero;
            int last = (held.Count - 1) % held.Positions.Length, first = (held.Count - n) % held.Positions.Length;
            float dt = held.Times[last] - held.Times[first];
            return dt > 1e-3f ? (held.Positions[last] - held.Positions[first]) * (1 / dt) : Vec3.Zero;
        }

        private static void Let(Agent player, Held held, MatrixFrame world, int handIndex)
        {
            MissionWeapon weapon = held.Weapon;
            Vec3 velocity = Velocity(held);
            Clear(held);
            Mission mission = Mission.Current;
            if (mission == null || weapon.IsEmpty || player == null) return;
            try
            {
                weapon.Amount = 1;
                float speed = velocity.Length;
                if (speed >= ThrowSpeed && weapon.CurrentUsageItem != null && weapon.CurrentUsageItem.IsConsumable)
                {
                    Vec3 dir = velocity * (1 / speed);
                    float baseSpeed = Math.Max(1, weapon.GetModifiedMissileSpeedForCurrentUsage());
                    float thrown = Math.Min(baseSpeed, speed * ThrowGain);
                    Mat3 orientation = Mat3.Identity;
                    orientation.f = dir;
                    orientation.Orthonormalize();
                    mission.AddCustomMissile(player, weapon, world.origin, dir, orientation, baseSpeed, thrown, false, null);
                    PhysicsInterop.Haptic(handIndex, .4f, .04f);
                    PhysicsLog.Info(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                        "STUCK_MISSILE threw {0} at {1:F1} m/s (hand {2:F1} m/s)", weapon.Item?.StringId ?? "?", thrown, speed));
                }
                else
                {
                    var drop = new MatrixFrame(world.rotation, world.origin);
                    mission.SpawnWeaponWithNewEntity(ref weapon, Mission.WeaponSpawnFlags.WithPhysics, drop);
                    PhysicsLog.Info("STUCK_MISSILE dropped " + (weapon.Item?.StringId ?? "?"));
                }
            }
            catch (Exception ex) { PhysicsLog.Error("Letting go of a pulled missile failed.", ex); }
        }

        private static void Clear(Held held)
        {
            held.Active = false; held.Count = 0; held.Second = -1;
            try { held.Entity?.Remove(79); } catch (Exception) { }
            held.Entity = null;
        }

        // Where an arrow sticks in the player. Stuck in the head or neck it
        // sits in front of the eyes (the camera is in the head): it is not
        // kept. Stuck in the shield, BannerlordVR puts it on the flight path
        // nearest the shield's centre, often off its face, in the air: it is
        // set on the face, or not kept past its edge.
        public const float PlateMargin = .04f;
        [HarmonyPatch(typeof(Mission), "HandleMissileCollisionReaction")]
        internal static class PlayerStickPatch
        {
            // Off unless enemy_physics: without it the game plays as without this patch.
            public static bool Prepare() => EnemyPhysicsSettings.Configured;
            [HarmonyPrefix]
            [HarmonyPriority(Priority.Low)]
            public static void Prefix(int missileIndex, ref Mission.MissileCollisionReaction collisionReaction, ref MatrixFrame attachLocalFrame, bool isAttachedFrameLocal,
                Agent attackerAgent, Agent attachedAgent, bool attachedToShield, sbyte attachedBoneIndex)
            {
                try
                {
                    Agent player = Mission.Current?.MainAgent;
                    if (!EnemyPhysicsSettings.Enabled && !EnemyPhysicsSettings.OwnArrows) return;
                    if (collisionReaction != Mission.MissileCollisionReaction.Stick || player == null || attachedAgent != player || !isAttachedFrameLocal) return;
                    if (!attachedToShield)
                    {
                        Skeleton skeleton = player.AgentVisuals?.GetSkeleton();
                        string bone = skeleton != null && attachedBoneIndex >= 0 && attachedBoneIndex < skeleton.GetBoneCount()
                            ? (skeleton.SafeGetBoneName(attachedBoneIndex) ?? "").ToLowerInvariant() : "";
                        if (bone.Contains("head") || bone.Contains("neck"))
                        {
                            collisionReaction = Mission.MissileCollisionReaction.BecomeInvisible;
                            PhysicsLog.Info("STUCK_MISSILE arrow in the player's " + bone + " not kept: it would sit in front of the eyes");
                        }
                        return;
                    }
                    if (!DrawnShield(player, out MatrixFrame mesh) || FastAccess.OwnPlate == null || !FastAccess.OwnPlate(player, out VrBlade.Plate plate) || !plate.Valid) return;
                    Vec3 a = plate.A.NormalizedCopy(), b = plate.B.NormalizedCopy(), n = plate.N.NormalizedCopy();
                    float half = Math.Max(plate.HalfN, ShieldPlate.MinHalfThickness);
                    MatrixFrame world;
                    // TEST 1547: the game's own shield (the one it collides) hangs on
                    // the animated hand, 0.45 m off the one drawn, so its frame read
                    // against the drawn shield sat in the air. The arrow goes where
                    // its flight line crosses the drawn shield's front face, turned
                    // as it flew; a line that misses the drawn shield is not kept.
                    HitRecord hit = _hit;
                    _hit.Missile = -1;
                    if (hit.Missile == missileIndex)
                    {
                        if (!OnFlightLine(hit, attachLocalFrame, plate, a, b, n, half, out world))
                        {
                            collisionReaction = Mission.MissileCollisionReaction.BecomeInvisible;
                            return;
                        }
                    }
                    else
                    {
                        // The mod's own block (TEST 305 already put it where the flight
                        // crossed the plate): kept on the face, or not past its edge.
                        world = mesh.TransformToParent(attachLocalFrame);
                        Vec3 rel = world.origin - plate.Centre;
                        float u = InteractionMath.Dot(rel, a), v = InteractionMath.Dot(rel, b), off = InteractionMath.Dot(rel, n);
                        if (Math.Abs(u) > plate.HalfA + PlateMargin || Math.Abs(v) > plate.HalfB + PlateMargin)
                        {
                            collisionReaction = Mission.MissileCollisionReaction.BecomeInvisible;
                            PhysicsLog.Info(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                                "STUCK_MISSILE arrow off the shield's face ({0:F2}, {1:F2} m from its centre, half {2:F2} x {3:F2}) not kept", u, v, plate.HalfA, plate.HalfB));
                            return;
                        }
                        world.origin -= n * (off - Math.Sign(off) * Math.Min(Math.Abs(off), half));
                    }
                    attachLocalFrame = mesh.TransformToLocalNonOrthogonal(world);
                }
                catch (Exception ex) { PhysicsLog.Error("Checking where an arrow sticks in the player failed.", ex); }
            }
        }

        // TEST 1547: the hit the engine is about to stick (same synchronous
        // MissileHitCallback): where it met the game's shield, how it flew, and
        // the shield frame its attach frame is local to.
        private struct HitRecord { public int Missile; public Vec3 At, Flight; public MatrixFrame Shield; }
        private static HitRecord _hit = new HitRecord { Missile = -1 };
        [HarmonyPatch(typeof(Mission), "MissileHitCallback")]
        internal static class ShieldHitPatch
        {
            public static bool Prepare() => EnemyPhysicsSettings.Configured;
            [HarmonyPrefix]
            public static void Prefix(ref AttackCollisionData collisionData, Vec3 movementVelocity, MatrixFrame affectedShieldGlobalFrame, Agent victim)
            {
                _hit.Missile = -1;
                if (!collisionData.AttackBlockedWithShield || victim == null || victim != Mission.Current?.MainAgent) return;
                _hit = new HitRecord
                {
                    Missile = collisionData.AffectorWeaponSlotOrMissileIndex,
                    At = collisionData.CollisionGlobalPosition,
                    Flight = movementVelocity.Length > 1e-3f ? movementVelocity : collisionData.MissileVelocity,
                    Shield = affectedShieldGlobalFrame,
                };
            }
        }

        // The arrow as the engine stuck it in its own shield (world: that
        // shield's frame times the local one), moved so the point it met that
        // shield at lies where its flight line crosses the drawn front face.
        private static bool OnFlightLine(HitRecord hit, MatrixFrame attachLocal, VrBlade.Plate plate, Vec3 a, Vec3 b, Vec3 n, float half, out MatrixFrame world)
        {
            world = hit.Shield.TransformToParent(attachLocal);
            Vec3 v = hit.Flight;
            if (v.Length < 1e-3f) return false;
            v.Normalize();
            Vec3 front = InteractionMath.Dot(v, n) > 0 ? -n : n;
            float vf = InteractionMath.Dot(v, front);   // < 0: flying into the face
            Vec3 face = plate.Centre + front * half;
            // Grazing: the point dropped straight onto the face.
            Vec3 cross = vf < -.1f
                ? hit.At + v * (InteractionMath.Dot(face - hit.At, front) / vf)
                : hit.At - front * InteractionMath.Dot(hit.At - face, front);
            Vec3 rel = cross - plate.Centre;
            float u = InteractionMath.Dot(rel, a), w = InteractionMath.Dot(rel, b);
            bool on = Math.Abs(u) <= plate.HalfA + PlateMargin && Math.Abs(w) <= plate.HalfB + PlateMargin;
            if (EnemyPhysicsSettings.Trace || _seatLogs++ < 6)
                PhysicsLog.Info(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "STUCK_MISSILE shield hit {0:F2} m from the drawn shield's face; flight line crosses it at ({1:F2}, {2:F2}) of half {3:F2} x {4:F2}, moved {5:F2} m{6}",
                    InteractionMath.Dot(hit.At - face, front), u, w, plate.HalfA, plate.HalfB, (cross - hit.At).Length,
                    on ? "" : " - misses the shield drawn, not kept"));
            if (!on) return false;
            world.origin += cross - hit.At;
            return true;
        }
        private static int _seatLogs;

        // Arrows stuck in the player's body: the game draws them on its own
        // entities with the body BannerlordVR hides, and none was seen in a
        // battle where three were pulled. Each is drawn here, with the item's
        // mesh, where the hand finds it (the engine's bone and attach frame),
        // and the game's own copy is hidden so it is never drawn twice.
        private static readonly List<GameEntity> BodyCopies = new List<GameEntity>();
        private static int _copiedCount = -1, _gapLogged;
        private static bool _copyBroken;
        private static Mission _drawMission;
        public static void DrawOnPlayer(Agent player)
        {
            // A new mission: the last one's entities went with its scene (a
            // Remove on them would touch freed memory).
            if (!ReferenceEquals(Mission.Current, _drawMission)) { ForgetMission(); _drawMission = Mission.Current; }
            if (_copyBroken || player?.AgentVisuals == null) return;
            try
            {
                int count = player.GetAttachedWeaponsCount();
                Skeleton skeleton = player.AgentVisuals.GetSkeleton();
                Scene scene = Mission.Current?.Scene;
                if (skeleton == null || scene == null) return;
                if (count != _copiedCount)
                {
                    ClearCopies();
                    _copiedCount = count;
                    for (int i = 0; i < count; i++)
                    {
                        MissionWeapon weapon = player.GetAttachedWeapon(i);
                        string name = !string.IsNullOrEmpty(weapon.Item?.MultiMeshName) ? weapon.Item.MultiMeshName : weapon.Item?.FlyingMeshName;
                        MetaMesh mesh = string.IsNullOrEmpty(name) ? null : MetaMesh.GetCopy(name, false, true);
                        GameEntity copy = null;
                        if (mesh != null) { copy = GameEntity.CreateEmptyDynamic(scene, false); copy.AddMultiMesh(mesh); copy.RecomputeBoundingBox(); }
                        BodyCopies.Add(copy);
                        try
                        {
                            GameEntity own = player.SafeGetAttachedWeaponEntity(i);
                            if (own != null && own.Pointer != UIntPtr.Zero) own.SetVisibilityExcludeParents(false);
                        }
                        catch (Exception) { }
                    }
                    if (count > 0)
                        PhysicsLog.Info("STUCK_MISSILE " + count + " arrow(s) in the player's body drawn where the hand finds them");
                }
                // TEST 1548: the frame the skeleton is DRAWN under (GetFrame, as
                // VrHolsterView hangs the holsters). GetGlobalFrame sat 2.0-3.0 m
                // from it on the player: every arrow hung that far off the body.
                MatrixFrame visuals = player.AgentVisuals.GetFrame();
                for (int i = 0; i < count && i < BodyCopies.Count; i++)
                {
                    GameEntity copy = BodyCopies[i];
                    sbyte bone = player.GetAttachedWeaponBoneIndex(i);
                    if (copy == null || bone < 0 || bone >= skeleton.GetBoneCount()) continue;
                    MatrixFrame world = AttachedWorld(player, skeleton, visuals, i, bone);
                    world.rotation.Orthonormalize();
                    copy.SetGlobalFrame(in world);
                    // The game shows its own again (an equipment or visuals
                    // refresh): two arrows, one inside the other.
                    try
                    {
                        GameEntity own = player.SafeGetAttachedWeaponEntity(i);
                        if (own != null && own.Pointer != UIntPtr.Zero)
                        {
                            if (i >= _gapLogged)
                            {
                                _gapLogged = i + 1;
                                PhysicsLog.Info(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                                    "STUCK_MISSILE arrow {0} on bone {1}: drawn {2:F3} m from the game's own (agent scale {3:F3}; visuals frame {4:F3} m from its global frame)",
                                    i, skeleton.SafeGetBoneName(bone), (own.GetGlobalFrame().origin - world.origin).Length, player.AgentScale,
                                    (player.AgentVisuals.GetGlobalFrame().origin - visuals.origin).Length));
                            }
                            // TEST 1660: no IsVisibleIncludeParents guard - the
                            // body it hangs under reads hidden while still drawn.
                            own.SetVisibilityExcludeParents(false);
                        }
                    }
                    catch (Exception) { }
                }
                if (count > 0) HideDrawnOwn(player, false);
            }
            catch (Exception ex)
            {
                _copyBroken = true;
                ClearCopies();
                PhysicsLog.Error("Drawing the arrows stuck in the player failed; the game's own are left.", ex);
            }
        }
        // TEST 1660: owner saw two arrows per hit - ours (pullable) and a
        // visual-only one that went with it on the pull. The entity the engine
        // reports (GetAttachedWeaponEntity) sat 1.7 m off and hiding it did
        // nothing, so the drawn one is another. Every child of the player's
        // body entity carrying a stuck arrow's mesh is hidden too.
        private static readonly HashSet<string> StuckMeshNames = new HashSet<string>();
        private static bool _childLogged;
        private static void HideDrawnOwn(Agent player, bool visible)
        {
            try
            {
                GameEntity body = player.AgentVisuals.GetEntity();
                if (body == null || body.Pointer == UIntPtr.Zero) return;
                StuckMeshNames.Clear();
                for (int i = 0; i < player.GetAttachedWeaponsCount(); i++)
                {
                    ItemObject item = player.GetAttachedWeapon(i).Item;
                    if (!string.IsNullOrEmpty(item?.MultiMeshName)) StuckMeshNames.Add(item.MultiMeshName);
                    if (!string.IsNullOrEmpty(item?.FlyingMeshName)) StuckMeshNames.Add(item.FlyingMeshName);
                }
                int hidden = 0, children = 0;
                foreach (GameEntity child in body.GetChildren())
                {
                    if (child == null || child.Pointer == UIntPtr.Zero) continue;
                    children++;
                    int meshes = child.MultiMeshComponentCount;
                    for (int m = 0; m < meshes; m++)
                    {
                        string name = child.GetMetaMesh(m)?.GetName();
                        if (name == null || !StuckMeshNames.Contains(name)) continue;
                        child.SetVisibilityExcludeParents(visible);
                        hidden++;
                        break;
                    }
                }
                if (!_childLogged)
                {
                    _childLogged = true;
                    GameEntity own = player.SafeGetAttachedWeaponEntity(0);
                    PhysicsLog.Info(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                        "STUCK_MISSILE TEST 1660: body has {0} child(ren), {1} carry a stuck arrow's mesh ({2}) and are hidden; the game's own entity {3} under {4} (body {5:X})",
                        children, hidden, string.Join(", ", StuckMeshNames),
                        own == null ? "none" : own.Pointer.ToUInt64().ToString("X"),
                        own?.Parent == null ? "no parent" : own.Parent.Pointer.ToUInt64().ToString("X"),
                        body.Pointer.ToUInt64()));
                }
            }
            catch (Exception ex) { _copyBroken = true; ClearCopies(); PhysicsLog.Error("Hiding the game's own stuck arrows failed.", ex); }
        }

        // The physics paused (a menu, a wheel, the overlay) or the player
        // gone: a held arrow is dropped where it was, not left in the air;
        // the arrows on the body follow it, or go with it.
        public static void Paused(Agent player)
        {
            for (int i = 0; i < Grips.Length; i++) if (Grips[i].Active) EndGrip(i, false);
            for (int i = 0; i < Hands.Length; i++)
                if (Hands[i].Active)
                {
                    Held held = Hands[i];
                    Hands[i].Count = 0;
                    Let(player, held, held.LastWorld, i);
                }
            if (player == null || !player.IsActive()) { if (BodyCopies.Count > 0) ClearCopies(); }
            else DrawOnPlayer(player);
        }
        // The panel's box off: as a pause, and the copies drawn on the player
        // go with the player's own arrows shown again.
        public static void Release(Agent player)
        {
            Paused(player);
            if (BodyCopies.Count == 0) return;
            ClearCopies();
            try
            {
                for (int i = 0; i < player.GetAttachedWeaponsCount(); i++)
                    player.SafeGetAttachedWeaponEntity(i)?.SetVisibilityExcludeParents(true);
                if (player.GetAttachedWeaponsCount() > 0) HideDrawnOwn(player, true);
            }
            catch (Exception) { }
        }
        private static void ClearCopies()
        {
            foreach (GameEntity copy in BodyCopies) try { copy?.Remove(79); } catch (Exception) { }
            BodyCopies.Clear();
            _copiedCount = -1; _gapLogged = 0;
        }

        // The physics box off (EnemyPhysicsSettings.OwnArrows): VrGrab's grip
        // pulls and holds the arrows instead of the physics tick. Each frame for
        // each tracked hand: a held arrow follows it and goes as the grip opens
        // (or the hand takes a weapon). True while this hand holds one.
        internal static bool OwnFollow(Agent player, VrHand hand, BvrHandState state, bool grip, bool empty)
        {
            int i = (int)hand;
            if (!EnemyPhysicsSettings.OwnArrows || !Holding(i)) return false;
            Tick(player, i, VrCameraDriver.StageToHand(state.GripOrientation, state.GripPosition), grip && empty, Mission.Current?.CurrentTime ?? 0);
            return true;
        }
        // An empty hand's grip press: an arrow in the player's body or a shield in reach comes out.
        internal static bool OwnPull(Agent player, VrHand hand, BvrHandState state)
        {
            if (!EnemyPhysicsSettings.OwnArrows || !player.IsActive()) return false;
            return TryPull(player, VrCameraDriver.StageToHand(state.GripOrientation, state.GripPosition), (int)hand);
        }

        // A new mission: the last one's entities are gone with its scene.
        public static void ForgetMission()
        {
            BodyCopies.Clear(); _copiedCount = -1; _gapLogged = 0; _childLogged = false;
            foreach (Held held in Hands) { held.Entity = null; held.Active = false; held.Count = 0; held.Second = -1; }
            for (int i = 0; i < Grips.Length; i++) EndGrip(i, true);
        }
    }
}
