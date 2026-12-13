using System;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using BannerlordVR.Interop;
using HarmonyLib;
using TaleWorlds.Core;
using TaleWorlds.Engine;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;
using TaleWorlds.ObjectSystem;

namespace BannerlordVR.VR
{
    /// <summary>
    /// Taking things with the hand (B&amp;S plan, Phases 3-4).
    ///
    /// TEST 332: the grip, pressed with the hand within grab_reach_m of a weapon
    /// lying in the world, picks it up. Vanilla's own Agent.OnItemPickup does
    /// the rest - it drops whatever the chosen slot held, equips the ground
    /// entity itself as the slot entity and wields it - and VrSkinnedWeapon
    /// glides the weapon from where it lay into the fist (TEST 331b).
    ///
    /// Which slot: the one the grabbing hand already holds, so that weapon drops
    /// (the user's "weapon drops when I take another"); with the hand empty, a
    /// free slot; with all four full, the slot this hand held last. Ammo tops up
    /// the vanilla way.
    ///
    /// Which hand: the one Bannerlord holds the item in. The off controller
    /// takes shields (and bows, which are carried on the off wrist); the main
    /// controller takes everything else. With both hands empty, the hand that
    /// reaches is right and the two trade sides (VrHandSlots.Take); otherwise
    /// the wrong hand gets a short buzz.
    ///
    /// Ticks BEFORE VrWeaponHands, so the same frame's Drive copies the new slot
    /// entity and takes the engine's meshes off before it is ever drawn in the
    /// animation's hand.
    ///
    /// TEST 370 (grip_hold = 1): the grip HOLDS. A hand holds whatever it
    /// carries - drawn from a holster, picked up, caught, or wielded by a key -
    /// and the grip's release lets it go: back into its holster when let go at
    /// it, otherwise thrown or tossed (VrThrow), and on the engine side
    /// sheathed at once. No hold state of its own: what the hand carries IS the
    /// hold, so nothing can disagree with the engine. A release the hand did
    /// not make is never one - paused, a menu, a conversation, or the
    /// controller untracked: the grip is followed silently and the weapon stays.
    /// The bow's string hand and the crossbow (VrCrossbow, which holds with both
    /// hands) are their own.
    /// </summary>
    internal static class VrGrab
    {
        private static readonly bool HoldConfig = VrConfig.Bool("grip_hold", true);
        internal static bool HoldOn => VrGrip.Toggle || HoldConfig;
        private static readonly bool PickupOn = VrConfig.Bool("grab_pickup", true);
        private static readonly float ReachM = VrConfig.Float("grab_reach_m", 0.65f);
        private static readonly bool Probe = VrConfig.Bool("grab_probe", true);

        private const float Down = 0.7f;
        private const float Up = 0.4f;
        private const int Max = 128;

        // The engine's own retire flags on a picked-up ground item (private).
        internal static readonly FieldInfo ReadyToDelete = AccessTools.Field(typeof(SpawnedItemEntity), "_readyToBeDeleted");
        internal static readonly PropertyInfo PhysicsStopped = AccessTools.Property(typeof(SpawnedItemEntity), "PhysicsStopped");

        private static readonly bool[] _down = new bool[2];
        private static readonly bool[] _latched = new bool[2];
        private static readonly EquipmentIndex[] _lastHeld = { EquipmentIndex.None, EquipmentIndex.None };
        private static readonly WeakGameEntity[] _hits = new WeakGameEntity[Max];
        private static readonly UIntPtr[] _ids = new UIntPtr[Max];
        private static Mission _mission;
        private static long _logAt;

        private static bool _broken;
        private static bool _loggedOn;

        /// <summary>Whether this controller's grip belongs to a grab this press,
        /// so the game must not also see it (VrHolster.TriggerKeyAllowed).</summary>
        internal static bool Latched(bool left) => _latched[left ? 0 : 1];

        /// <summary>TEST 897: this controller's grip is down (as last read).</summary>
        internal static bool GripDown(VrHand hand) => _down[(int)hand];

        internal static void Tick()
        {
            if ((!PickupOn && !HoldOn) || _broken)
                return;

            try
            {
                if (NativeMethods.bvr_get_input_state(out BvrInputState input, battleGrip: true) != (int)BvrStatus.Ok)
                {
                    Clear();
                    return;
                }

                // TEST 370: never a release the hand did not make - the grip is
                // followed, so letting go during a pause or a menu changes nothing.
                Agent agent = Mission.Current?.MainAgent;
                if (!VrHolster.Ready(agent) || VrWeaponHands.Paused())
                {
                    Follow(VrHand.Left, input.Left);
                    Follow(VrHand.Right, input.Right);
                    return;
                }

                if (!ReferenceEquals(_mission, Mission.Current))
                {
                    _mission = Mission.Current;
                    _lastHeld[0] = _lastHeld[1] = EquipmentIndex.None;
                }

                if (!_loggedOn)
                {
                    _loggedOn = true;
                    VrLog.Info("TEST 332: grip within " + F(ReachM) + " m of a weapon on the ground picks it up; "
                               + "the hand's own weapon drops, else a free slot, else the slot this hand held last. "
                               + "TEST 370: grip_hold = " + (HoldOn ? 1 : 0) + (HoldOn
                                   ? " - the grip holds; let go at a holster puts it back, elsewhere it is thrown or tossed."
                                   : " - the grip toggles (TEST 271)."));
                }

                Remember(agent);
                VrThrow.Feed(agent, VrHand.Left, input.Left);
                VrThrow.Feed(agent, VrHand.Right, input.Right);
                Hand(agent, VrHand.Left, input.Left);
                Hand(agent, VrHand.Right, input.Right);
                Style(agent);
            }
            catch (Exception ex)
            {
                _broken = true;
                Clear();
                VrLog.Error("TEST 332/370: picking up and holding failed; they are off for this session.", ex);
            }
        }

        /// <summary>TEST 370: the grip's state, with nothing done about it.</summary>
        private static void Follow(VrHand hand, BvrHandState state)
        {
            int i = (int)hand;
            _down[i] = state.Trigger >= (_down[i] ? Up : Down);
            if (!_down[i])
                _latched[i] = false;
        }

        /// <summary>TEST 370: what this controller holds - the slot its wrist
        /// carries (a bow rides the off wrist), or None.</summary>
        internal static EquipmentIndex Carried(Agent agent, VrHand hand)
        {
            EquipmentIndex main = agent.GetPrimaryWieldedItemIndex();
            EquipmentIndex off = agent.GetOffhandWieldedItemIndex();
            WeaponComponentData usage = main == EquipmentIndex.None ? null : agent.Equipment[main].CurrentUsageItem;
            bool mainOnOffWrist = VrHandSlots.RidesOffWrist(usage);

            if (hand == VrHandSlots.MainController)
                return mainOnOffWrist ? EquipmentIndex.None : main;

            return off != EquipmentIndex.None ? off : mainOnOffWrist ? main : EquipmentIndex.None;
        }

        /// <summary>TEST 370: whether this controller holds something under
        /// grip_hold - its grip is then never a game key (VrHolster) and the panel
        /// chord does not count (VrMenu).</summary>
        internal static bool Holding(VrHand hand)
        {
            // TEST 512d: a hand on a siege machine, the ladder, the tiller or the
            // rope holds too - both grips there opened the VR panel.
            bool left = hand == VrHand.Left;
            if (VrSiege.Holds(left) || VrLadder.Holds(hand) || VrHelm.Holds(left) || VrRein.HeldBy == hand
                || VrNet.Holds(hand) || VrShipRope.Holds(hand))
                return true;

            if (!HoldOn || _broken)
                return false;

            try
            {
                Agent agent = Mission.Current?.MainAgent;
                if (!VrHolster.Ready(agent))
                    return false;

                if (VrCrossbow.Owns(agent))
                    return VrCrossbow.Holds(hand);

                return Carried(agent, hand) != EquipmentIndex.None;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// TEST 370: the hand let go of <paramref name="slot"/> at
        /// <paramref name="at"/>. At its own holster it goes straight in (the
        /// holster view glides it home); anywhere else VrThrow throws it or tosses
        /// a copy. Either way the engine sheathes it now. <paramref name="seen"/>
        /// is where it is shown, when that is not VrSkinnedWeapon's frame.
        /// </summary>
        internal static void Let(Agent agent, VrHand hand, Vec3 at, EquipmentIndex slot, MatrixFrame? seen)
        {
            HandRole role = slot == agent.GetPrimaryWieldedItemIndex() ? HandRole.Main : HandRole.Off;
            string id = agent.Equipment[slot].Item?.StringId;

            bool home = VrHolsterView.Near(at, s => s == slot, out _);

            // TEST 1125: an item the engine drops instead of sheathing (a torch:
            // DropOnWeaponChange) is the real thing thrown - from where the hand
            // showed it, at the hand's speed - not a copy flying home while the
            // engine drops the real one at the animation's hand.
            MissionWeapon letGo = agent.Equipment[slot];
            bool engineDrops = !Heavy(letGo) && letGo.Item != null
                               && letGo.Item.ItemFlags.HasAnyFlag(ItemFlags.DropOnWeaponChange | ItemFlags.DropOnAnyAction);
            if (engineDrops)
            {
                MatrixFrame? from = null;
                if (VrSkinnedWeapon.TryMeshWorld(role, out MatrixFrame mesh, out _))
                {
                    mesh.rotation.Orthonormalize();
                    from = mesh;
                }
                VrPhysicalCombat.TryMotion((int)role, out _, out _, out _, out Vec3 spin, out _);
                Patches.DropPatch.PendThrow(from, home ? Vec3.Zero : VrThrow.LetGoVelocity(hand), spin);
            }

            bool threw = !home && !engineDrops && VrThrow.Release(agent, hand, slot, role, seen);

            // TEST 474: a rock or pot let go without a throw falls where it is -
            // and can be taken off the ground again (Usable).
            if (!threw && slot == EquipmentIndex.ExtraWeaponSlot && Heavy(agent.Equipment[slot]))
            {
                agent.DropItem(slot);
                NativeMethods.bvr_trigger_haptic((int)hand, 0.25f, 0.03f);
                VrLog.Info("TEST 474 drop: " + hand + " let go of '" + id + "' without a throw - dropped.");
                return;
            }

            agent.TryToSheathWeaponInHand(role == HandRole.Main ? Agent.HandIndex.MainHand : Agent.HandIndex.OffHand,
                                          Agent.WeaponWieldActionType.Instant);
            NativeMethods.bvr_trigger_haptic((int)hand, 0.25f, 0.03f);

            if (Probe)
                VrLog.Info("TEST 370 release: " + hand + " let go of '" + id + "' (slot " + slot + ") "
                           + (home ? "at its holster - straight in." : "away from its holster."));
        }

        private static void Remember(Agent agent)
        {
            EquipmentIndex main = agent.GetPrimaryWieldedItemIndex();
            EquipmentIndex off = agent.GetOffhandWieldedItemIndex();
            if (main != EquipmentIndex.None)
                _lastHeld[(int)HandRole.Main] = main;
            if (off != EquipmentIndex.None)
                _lastHeld[(int)HandRole.Off] = off;
        }

        private static void Hand(Agent agent, VrHand hand, BvrHandState state)
        {
            int i = (int)hand;

            // TEST 370: untracked, the hand has no place to act at - and a
            // release seen now would throw with a velocity it does not have.
            if (state.IsActive == 0)
            {
                Follow(hand, state);
                return;
            }

            bool pressed = state.Trigger >= (_down[i] ? Up : Down);
            bool edge = pressed && !_down[i];
            bool released = !pressed && _down[i];
            _down[i] = pressed;
            if (!pressed)
                _latched[i] = false;

            // TEST 1543: a hand holding an arrow pulled out of the body holds only it.
            if (Physics.StuckMissiles.OwnFollow(agent, hand, state, pressed, Carried(agent, hand) == EquipmentIndex.None))
                return;

            // TEST 475: the off hand under the rock lets go of nothing but it.
            if (released && VrWeight.SupportHand == hand)
            {
                VrWeight.SupportHand = null;
                return;
            }

            // TEST 511: a hand on the ladder lets go of nothing but it.
            if (released && VrLadder.Holds(hand))
            {
                VrLadder.Let(hand);
                return;
            }

            if (released && HoldOn && VrBow.StringController != hand && !VrCrossbow.Owns(agent))
            {
                EquipmentIndex held = Carried(agent, hand);

                // A weapon held in both hands is let go only when BOTH are off it:
                // the main hand letting go hands it to the off hand, which holds on
                // as the main hand (370c kept it in the main hand instead).
                if (held != EquipmentIndex.None && hand == VrHandSlots.MainController
                    && VrTwoHand.Gripping == VrHandSlots.OffController && held == agent.GetPrimaryWieldedItemIndex())
                {
                    VrHandSlots.HandOff();
                }
                else if (held != EquipmentIndex.None)
                {
                    Let(agent, hand, VrWeaponHands.HandPoint(hand, state), held, null);
                }

                return;
            }

            if (!edge)
                return;

            // Every other owner of this press goes first: a holster in reach (its
            // zone is last tick's), the two-hand grip, the bow's string, the
            // crossbow's loading hand.
            if (VrHolster.InZone(hand) || VrBow.StringController == hand || VrCrossbow.Claims(hand))
                return;
            Mission mission = Mission.Current;
            Vec3 at = VrWeaponHands.HandPoint(hand, state);

            // TEST 1543: an empty hand on an arrow stuck in you (or your shield) pulls it out.
            if (Carried(agent, hand) == EquipmentIndex.None && Physics.StuckMissiles.OwnPull(agent, hand, state))
            {
                _latched[i] = true;
                return;
            }

            // TEST 1035: the reins in reach beat the weapon's shaft - with any melee
            // weapon two-handable (TEST 874), the off hand never got to take them.
            if (hand == VrHandSlots.OffController && VrTwoHand.TwoHandable(agent, agent.GetPrimaryWieldedItemIndex()))
            {
                if (Carried(agent, hand) == EquipmentIndex.None && VrTwoHand.Gripping == null
                    && VrRein.TryGrab(agent, hand, state, at))
                    _latched[i] = true;
                return;
            }

            // TEST 475: the off hand under the carried rock steadies it.
            if (hand == VrHandSlots.OffController && VrWeight.Carrying
                && VrSkinnedWeapon.TryGetVisual(HandRole.Main, out MatrixFrame rock, out _, out _, out _)
                && at.Distance(rock.origin) <= VrWeight.SupportM)
            {
                VrWeight.SupportHand = hand;
                _latched[i] = true;
                NativeMethods.bvr_trigger_haptic(i, 0.4f, 0.04f);
                VrLog.Info("TEST 475: the " + hand + " hand is under the rock - steadier.");
                return;
            }

            // TEST 372: a weapon in flight, or lying where it landed, first.
            if (HoldOn && VrThrow.TryCatch(agent, hand, at))
            {
                _latched[i] = true;
                return;
            }

            // TEST 472 / 470: a free hand on a saddle mounts it; mounted, on the
            // lead rope it takes the rope. TEST 511: on a ladder, the ladder.
            // TEST 515: on a ballista or mangonel, the machine - no Use key.
            if (Carried(agent, hand) == EquipmentIndex.None
                && (VrRein.TryMount(agent, hand, at) || VrRein.TryGrab(agent, hand, state, at)
                    || VrLadder.TryGrab(agent, hand, at) || VrSiege.TryUse(agent, hand, at)
                    || VrShipRope.TryHook(agent, hand, at)))
            {
                _latched[i] = true;
                return;
            }

            if (!PickupOn || !mission.IsMainAgentItemInteractionEnabled || agent.IsInWater() || agent.IsUsingGameObject)
            {
                // TEST 897: nothing to take - the grip holds the hand on what it presses.
                if (Carried(agent, hand) == EquipmentIndex.None && VrWorldCollide.TryStick(hand))
                    _latched[i] = true;
                return;
            }

            SpawnedItemEntity item = Nearest(agent, mission.Scene, at, 1f, out float distance);

            if (item == null || distance > ReachM)
            {
                // TEST 474: a siege stone or fire-pot pile is not a ground item.
                if (TryPile(agent, hand, at, out bool taken))
                {
                    _latched[i] = taken;
                    return;
                }

                // TEST 897: nothing to take - the grip holds the hand on what it presses.
                if (Carried(agent, hand) == EquipmentIndex.None && VrWorldCollide.TryStick(hand))
                {
                    _latched[i] = true;
                    return;
                }

                Miss(hand, at, item, distance);
                return;
            }

            HandRole role = RoleFor(item.WeaponCopy.Item);
            VrHand wanted = VrHandSlots.Take(agent, role, hand);
            if (wanted != hand)
            {
                VrLog.Info("TEST 332: '" + item.WeaponCopy.Item?.StringId + "' is held in the " + role
                           + " hand (the " + wanted + " controller), not the " + hand + ".");
                NativeMethods.bvr_trigger_haptic(i, 0.3f, 0.03f);
                return;
            }

            _latched[i] = true;

            // TEST 474: a dropped rock or pot comes back the way a pile gives it.
            if (Heavy(item.WeaponCopy))
            {
                Regrab(agent, item, hand, distance);
                return;
            }

            PickUp(agent, item, role, hand, distance);
        }

        private static readonly bool StyleOn = VrConfig.Bool("grip_style_usage", true);
        private static string _styleWas;

        // TEST 1502: a quick click of the physical index trigger flips the weapon that
        // hand holds; held past grip_flip_tap_ms it is the trigger's normal key, late.
        private static readonly bool FlipTapOn = VrConfig.Bool("grip_flip_tap", true);
        private static readonly float FlipAfterStuckS = VrConfig.Float("grip_flip_after_stuck_s", 1.5f);
        private static readonly long TapTicks = (long)(Stopwatch.Frequency * VrConfig.Float("grip_flip_tap_ms", 250f) / 1000f);
        private static readonly long[] _tapAt = new long[2];   // 0: no click pending
        private static readonly bool[] _tapDown = new bool[2], _tapFull = new bool[2];
        private const float TapDown = 0.08f, TapUp = 0.03f;   // TEST 1505: any travel the game could see

        /// <summary>TEST 1502: the throwing weapon (slot + item) held in its melee
        /// usage - a throwing item's flip, which never turns it in the hand.</summary>
        private static string _meleeKey;

        /// <summary>
        /// TEST 1502, from VrGamepad per hand per frame: true while this trigger press
        /// may still be a click on a held weapon, so the game must not see it yet. A
        /// release inside the window flips; a press past it goes to the game.
        /// </summary>
        internal static bool FlipTap(bool left, BvrHandState h)
        {
            // TEST 1505: the window opens on the first travel - the game takes a half
            // press (gamepad_grip/gamepad_trigger 0.5, the analog trigger from 0.01), and
            // a fast half press opened the order menu. Only a press that reached Down
            // (a full click) flips.
            int i = left ? 0 : 1;
            float v = NativeMethods.PhysicalTrigger(h);
            bool down = v >= (_tapDown[i] ? TapUp : TapDown);
            bool edge = down && !_tapDown[i];
            _tapDown[i] = down;
            long now = Stopwatch.GetTimestamp();
            if (edge)
                _tapFull[i] = false;
            _tapFull[i] |= v >= Down;

            try
            {
                // TEST 1503: every quick click in a fight is held back, with or without a
                // weapon - an empty left hand's fast click opened the order menu.
                if (edge)
                    _tapAt[i] = FlipTapOn && !_broken && h.IsActive != 0 && TapGate(left ? VrHand.Left : VrHand.Right) ? now : 0;
                if (_tapAt[i] == 0)
                    return false;

                if (down)
                {
                    if (now - _tapAt[i] < TapTicks)
                        return true;
                    _tapAt[i] = 0;   // a hold: the game has it from now on
                    return false;
                }

                _tapAt[i] = 0;
                if (_tapFull[i] && Flippable(left ? VrHand.Left : VrHand.Right))
                    Flip(Mission.Current.MainAgent, left ? VrHand.Left : VrHand.Right, h);
                return true;
            }
            catch (Exception ex)
            {
                _tapAt[i] = 0;
                VrLog.Error("TEST 1502: the trigger flip failed.", ex);
                return false;
            }
        }

        /// <summary>TEST 1502: what this controller's flip would turn - the slot and the
        /// role holding it (the off hand on a two-hand grip flips the main weapon).</summary>
        private static EquipmentIndex FlipSlot(Agent agent, VrHand hand, out HandRole role)
        {
            role = HandRole.Main;
            if (VrTwoHand.Gripping == hand)
                return agent.GetPrimaryWieldedItemIndex();
            EquipmentIndex slot = Carried(agent, hand);
            if (slot != EquipmentIndex.None && slot != agent.GetPrimaryWieldedItemIndex())
                role = HandRole.Off;
            return slot;
        }

        /// <summary>TEST 1503: in a fight, on foot or mounted, with the trigger nobody
        /// else's (no menu, order menu, laser, helm, crossbow, siege machine, bowstring).</summary>
        private static bool TapGate(VrHand hand)
        {
            Agent agent = Mission.Current?.MainAgent;
            return VrHolster.Ready(agent) && !VrWeaponHands.Paused() && !VrMissionPhase.Deploying
                   && !VrMissionPhase.OrderMenuOpen && !VrMissionPhase.UiMenuOpen && !VrMenu.Open && !VrLaser.Active
                   && !VrHelm.Piloting && !VrCrossbow.Active && !VrSiege.TriggerOwned(hand == VrHand.Left)
                   && VrBow.StringController != hand;
        }

        private static bool Flippable(VrHand hand)
        {
            Agent agent = Mission.Current?.MainAgent;
            if (!TapGate(hand))
                return false;
            EquipmentIndex slot = FlipSlot(agent, hand, out HandRole role);
            // TEST 1550: a weapon stuck in the ground (or just pulled out) is not
            // flipped - the hand turned to pull a reversed plant out brushed the
            // index trigger, and the click flipped it to the plain grip.
            if (VrWorldCollide.StuckWithin(role, FlipAfterStuckS))
                return false;
            return slot != EquipmentIndex.None && FlipKind(agent.Equipment[slot]) != 0;
        }

        /// <summary>TEST 1502: 0 not flipped (shields, bows, crossbows, rocks); 1 turned
        /// in the hand (a reversed grip, TEST 1500); 2 a throwing weapon with no
        /// backwards usage - only its usage changes, thrown to melee, since its
        /// melee hold already looks right (an axe).</summary>
        internal static int FlipKind(MissionWeapon w)
        {
            if (w.IsEmpty || w.Item?.Weapons == null || Heavy(w))
                return 0;
            ItemObject.ItemTypeEnum t = w.Item.ItemType;
            if (t == ItemObject.ItemTypeEnum.Shield || t == ItemObject.ItemTypeEnum.Bow || t == ItemObject.ItemTypeEnum.Crossbow)
                return 0;
            bool melee = false, back = false;
            foreach (WeaponComponentData u in w.Item.Weapons)
            {
                melee |= u != null && u.IsMeleeWeapon;
                back |= u != null && u.WeaponFlags.HasAnyFlag(WeaponFlags.HeldBackwards);
            }
            if (!melee)
                return 0;
            return VrThrow.ThrownUsage(w) >= 0 && !back ? 2 : 1;
        }

        /// <summary>TEST 1502: a throwing weapon taken reversed (TEST 1500) goes melee instead.</summary>
        internal static void SetMelee(Agent agent, EquipmentIndex slot)
        {
            _meleeKey = slot + agent.Equipment[slot].Item?.StringId;
        }

        private static void Flip(Agent agent, VrHand hand, BvrHandState h)
        {
            EquipmentIndex slot = FlipSlot(agent, hand, out HandRole role);
            if (slot == EquipmentIndex.None)
                return;
            MissionWeapon w = agent.Equipment[slot];
            int kind = FlipKind(w);
            string key = slot + w.Item?.StringId;
            bool now;
            if (kind == 2 && role == HandRole.Main)
            {
                now = _meleeKey != key;
                _meleeKey = now ? key : null;
            }
            else if (kind != 1 || !VrSkinnedWeapon.ToggleReversed(role, out now))
                return;

            bool thrown = VrThrow.ThrownUsage(w) >= 0;
            VrCombatSound.Play(Mission.Current, "event:/mission/combat/equip/"
                               + (thrown ? "throwing_switch_usage" : "spear_switch_usage"),
                               VrWeaponHands.HandPoint(hand, h), agent.Index, -1);
            NativeMethods.bvr_trigger_haptic((int)hand, 0.35f, 0.04f);
            VrLog.Info("TEST 1502: " + hand + " trigger click - '" + w.Item?.StringId + "' "
                       + (kind == 2 ? (now ? "to its melee usage (not turned)" : "back to its thrown usage")
                                    : (now ? "flipped to a reversed grip" : "flipped back to the plain grip")) + ".");
        }

        /// <summary>
        /// TEST 1501: how the hands hold the main weapon picks its vanilla usage, as
        /// if the alternative-usage key were pressed - reversed (TEST 1500) takes a
        /// HeldBackwards usage (the dagger's stab grip), both hands on it a
        /// NotUsableWithOneHand one, one hand the one-handed one. Only weapons that
        /// have such a usage change; the VR body is not touched (no switch action is
        /// played - the usage is set directly, as VrThrow does). Acts only when the
        /// hold changes, so the vanilla key still works in between.
        /// </summary>
        private static void Style(Agent agent)
        {
            EquipmentIndex slot = agent.GetPrimaryWieldedItemIndex();
            MissionWeapon w = slot == EquipmentIndex.None ? MissionWeapon.Invalid : agent.Equipment[slot];
            string key = w.IsEmpty ? null : slot + w.Item?.StringId;
            if (key != _meleeKey)
                _meleeKey = null;   // TEST 1502: let go, thrown or put away - the next one starts thrown
            if (!StyleOn || w.IsEmpty || w.Item?.Weapons == null || w.Item.Weapons.Count < 2
                || w.CurrentUsageItem == null || FlipKind(w) == 0)
            {
                _styleWas = null;
                return;
            }

            bool back = VrSkinnedWeapon.Reversed(HandRole.Main);
            bool two = VrTwoHand.Gripping != null;
            // TEST 1502: a throwing weapon is thrown-usage unless flipped to melee.
            int thrownUsage = VrThrow.ThrownUsage(w);
            bool melee = thrownUsage < 0 || back || _meleeKey == key;
            string now = key + back + two + melee;
            if (now == _styleWas)
                return;

            int want = melee ? StyleUsage(w, back, two) : thrownUsage;
            if (want != w.CurrentUsageIndex)
            {
                agent.SetUsageIndexOfWeaponInSlotAsClient(slot, want);
                if (agent.Equipment[slot].CurrentUsageIndex != want)
                    return;   // refused now (mid-action): tried again next tick
                VrLog.Info("TEST 1501: '" + w.Item.StringId + "' held " + (back ? "reversed" : melee ? "plain" : "to throw") + " in "
                           + (two ? "both hands" : "one hand") + " - usage " + w.CurrentUsageIndex + " -> " + want
                           + " (" + agent.Equipment[slot].CurrentUsageItem?.WeaponDescriptionId + ").");
            }
            _styleWas = now;
        }

        /// <summary>TEST 1501, pure: the melee usage that best matches the hold -
        /// backwards first, then one/two hands; a tie keeps the current usage.</summary>
        internal static int StyleUsage(MissionWeapon w, bool back, bool two)
        {
            int best = w.CurrentUsageIndex;
            int bestScore = -1;
            for (int k = 0; k < w.Item.Weapons.Count; k++)
            {
                WeaponComponentData u = w.Item.Weapons[k];
                if (u == null || !u.IsMeleeWeapon)
                    continue;
                int score = (u.WeaponFlags.HasAnyFlag(WeaponFlags.HeldBackwards) == back ? 4 : 0)
                            + (u.WeaponFlags.HasAnyFlag(WeaponFlags.NotUsableWithOneHand) == two ? 2 : 0)
                            + (k == w.CurrentUsageIndex ? 1 : 0);
                if (score > bestScore)
                {
                    bestScore = score;
                    best = k;
                }
            }
            return best;
        }

        /// <summary>TEST 474: a siege rock or fire pot - WeaponClass.Boulder, the
        /// 15 kg items stone and pot piles give.</summary>
        internal static bool Heavy(MissionWeapon weapon)
        {
            return !weapon.IsEmpty && weapon.CurrentUsageItem != null
                   && weapon.CurrentUsageItem.WeaponClass == WeaponClass.Boulder;
        }

        /// <summary>
        /// TEST 474: the grip on a stone or fire-pot pile within reach takes one
        /// straight into the main hand - vanilla's own equip (StonePile.OnTick's
        /// EquipWeaponToExtraSlotAndWield), without its walk to the standing point
        /// or its bend-down animation. Returns whether a pile was in reach.
        /// </summary>
        private static bool TryPile(Agent agent, VrHand hand, Vec3 at, out bool taken)
        {
            taken = false;
            StonePile best = null;
            float bestD = float.MaxValue;

            foreach (MissionObject o in Mission.Current.ActiveMissionObjects)
            {
                if (!(o is StonePile pile) || pile.AmmoCount <= 0
                    || (agent.Team != null && pile.IsDisabledForBattleSide(agent.Team.Side)) || !FreePoint(agent, pile))
                    continue;

                WeakGameEntity e = pile.GameEntity;
                float d = BoxDistance(at, e.GlobalBoxMin, e.GlobalBoxMax);
                if (d < bestD)
                {
                    bestD = d;
                    best = pile;
                }
            }

            if (best == null || bestD > ReachM)
            {
                if (best != null && bestD < 2f && Probe && Stopwatch.GetTimestamp() >= _logAt)
                {
                    _logAt = Stopwatch.GetTimestamp() + Stopwatch.Frequency;
                    VrLog.Info("TEST 474 pile: " + hand + " grip " + F(bestD) + " m from a '" + best.GivenItemID
                               + "' pile (reach " + F(ReachM) + ").");
                }
                return false;
            }

            ItemObject given = MBObjectManager.Instance.GetObject<ItemObject>(best.GivenItemID);
            if (given == null)
            {
                VrLog.Info("TEST 474 pile: '" + best.GivenItemID + "' is not an item - the vanilla pile gives nothing either.");
                return true;
            }

            VrHand wanted = VrHandSlots.Take(agent, RoleFor(given), hand);
            if (wanted != hand)
            {
                VrLog.Info("TEST 474 pile: '" + given.StringId + "' is taken with the " + wanted + " hand.");
                NativeMethods.bvr_trigger_haptic((int)hand, 0.3f, 0.03f);
                return true;
            }

            WeakGameEntity pileEntity = best.GameEntity;
            Vec3 min = pileEntity.GlobalBoxMin, max = pileEntity.GlobalBoxMax;
            MatrixFrame top = pileEntity.GetGlobalFrame();
            top.origin = new Vec3((min.x + max.x) * 0.5f, (min.y + max.y) * 0.5f, max.z);

            taken = Take(agent, given, hand, top);
            if (taken)
                best.SetAmmo(best.AmmoCount - 1);

            VrLog.Info("TEST 474 pile: " + hand + " took '" + given.StringId + "' from a pile at " + F(bestD) + " m ("
                       + best.AmmoCount + " left)" + (taken ? "." : " - the engine did not wield it."));
            return true;
        }

        /// <summary>The pile has a pickup point this agent may use (the engine's
        /// own check: not deactivated, not the AI's throwing point, and the hand
        /// not already holding what it gives).</summary>
        private static bool FreePoint(Agent agent, StonePile pile)
        {
            foreach (StandingPoint point in pile.StandingPoints)
            {
                if (point.GameEntity.HasTag(pile.AmmoPickUpTag) && !point.IsDeactivated && !point.IsDisabledForAgent(agent))
                    return true;
            }
            return false;
        }

        /// <summary>A fresh rock or pot into the extra slot, wielded, gliding in
        /// from <paramref name="from"/>.</summary>
        private static bool Take(Agent agent, ItemObject item, VrHand hand, MatrixFrame from)
        {
            var weapon = new MissionWeapon(item, null, null, 1);
            agent.EquipWeaponToExtraSlotAndWield(ref weapon);

            bool inHand = agent.GetPrimaryWieldedItemIndex() == EquipmentIndex.ExtraWeaponSlot;
            if (inHand)
                VrSkinnedWeapon.Glide(HandRole.Main, from);

            NativeMethods.bvr_trigger_haptic((int)hand, 0.8f, 0.1f);
            return inHand;
        }

        /// <summary>TEST 474: a rock or pot on the ground - flagged CannotBePickedUp
        /// by vanilla - taken again: the ground item is retired (the engine removes
        /// it once _readyToBeDeleted) and a fresh one goes into the hand.</summary>
        private static void Regrab(Agent agent, SpawnedItemEntity item, VrHand hand, float distance)
        {
            ItemObject taken = item.WeaponCopy.Item;
            MatrixFrame visual = Visual(item.GameEntity);

            item.GameEntity.SetVisibilityExcludeParents(false);
            ReadyToDelete?.SetValue(item, true);
            PhysicsStopped?.SetValue(item, true);
            item.IsDeactivated = true;

            bool inHand = Take(agent, taken, hand, visual);
            VrLog.Info("TEST 474 regrab: " + hand + " took '" + taken?.StringId + "' off the ground at " + F(distance)
                       + " m" + (inHand ? "." : " - the engine did not wield it."));
        }

        private static void PickUp(Agent agent, SpawnedItemEntity item, HandRole role, VrHand hand, float distance)
        {
            ItemObject taken = item.WeaponCopy.Item;
            MatrixFrame visual = Visual(item.GameEntity);

            EquipmentIndex holding = role == HandRole.Main
                ? agent.GetPrimaryWieldedItemIndex()
                : agent.GetOffhandWieldedItemIndex();

            EquipmentIndex slot = EquipmentIndex.None;
            string why = "vanilla's choice";
            bool vanilla = item.IsStuckMissile() || item.WeaponCopy.IsAnyConsumable()
                           || taken.ItemFlags.HasAnyFlag(ItemFlags.DropOnWeaponChange | ItemFlags.DropOnAnyAction);

            if (!vanilla && holding >= EquipmentIndex.WeaponItemBeginSlot && holding < EquipmentIndex.ExtraWeaponSlot)
            {
                slot = holding;
                why = "replacing the " + role + " hand's '" + agent.Equipment[holding].Item?.StringId + "'";
            }
            else if (!vanilla && AllFull(agent))
            {
                EquipmentIndex last = _lastHeld[(int)role];
                if (last >= EquipmentIndex.WeaponItemBeginSlot && last < EquipmentIndex.ExtraWeaponSlot)
                {
                    slot = last;
                    why = "all slots full; replacing the last held '" + agent.Equipment[last].Item?.StringId + "'";
                }
            }

            // TEST 332c: exactly what SpawnedItemEntity.OnUseStopped does around
            // this call. A ground item that came to rest was moved to batched
            // physics; left batched, the next drop's body simulated while the
            // entity stayed put - "stuck in the air on the second drop" (324d:
            // a constant height at 1-2 m/s for 3 s). And the old ground-item
            // object is retired, or its 180 s lifetime would later Remove() the
            // entity - by then the weapon in the hand.
            item.GameEntity.SetPhysicsMoveToBatched(false);
            agent.OnItemPickup(item, slot, out bool removeWeapon);
            if (removeWeapon)
            {
                ReadyToDelete?.SetValue(item, true);
                PhysicsStopped?.SetValue(item, true);
                item.IsDeactivated = true;
            }

            EquipmentIndex now = role == HandRole.Main
                ? agent.GetPrimaryWieldedItemIndex()
                : agent.GetOffhandWieldedItemIndex();
            bool inHand = now != EquipmentIndex.None && agent.Equipment[now].Item == taken;
            if (inHand)
            {
                VrSkinnedWeapon.Glide(role, visual);
                VrSkinnedWeapon.GrabbedAt(role, visual);   // TEST 1500: reversed if the hand took it so
            }

            NativeMethods.bvr_trigger_haptic((int)hand, 0.6f, 0.06f);
            VrLog.Info("TEST 332 pickup: " + hand + " took '" + taken?.StringId + "' from " + F(distance)
                       + " m, slot " + (slot == EquipmentIndex.None ? "auto" : slot.ToString()) + " (" + why + "); "
                       + (inHand ? "in the " + role + " hand, gliding in." : "not wielded (ammo or a slot change)."));
        }

        /// <summary>TEST 1611: the bow's string hand on an arrow lying on the ground or
        /// stuck in an object (a ground item to the engine): vanilla's pickup puts it
        /// in the quiver. One box query on the press - nothing per frame.</summary>
        internal static bool PickArrow(Agent agent, VrHand hand, Vec3 at, float reach, out string note)
        {
            note = "";
            Mission mission = Mission.Current;
            if (_broken || mission?.Scene == null || !mission.IsMainAgentItemInteractionEnabled)
                return false;
            SpawnedItemEntity item = Nearest(agent, mission.Scene, at, reach, out float distance);
            if (item == null || distance > reach)
                return false;
            if (item.WeaponCopy.Item?.Type != ItemObject.ItemTypeEnum.Arrows)
            {
                note = "the nearest ground item is '" + item.WeaponCopy.Item?.StringId + "', not an arrow";
                return false;
            }
            note = "took '" + item.WeaponCopy.Item.StringId + "' " + (item.IsStuckMissile() ? "stuck in the world" : "off the ground")
                   + " at " + F(distance) + " m";
            PickUp(agent, item, HandRole.Main, hand, distance);
            return true;
        }

        /// <summary>The nearest pickable weapon to `at` within `radius`, by the
        /// distance from the point to the item's world box (0 inside it), so a
        /// polearm is taken by any part of its length.</summary>
        private static SpawnedItemEntity Nearest(Agent agent, Scene scene, Vec3 at, float radius, out float best)
        {
            best = float.MaxValue;
            SpawnedItemEntity found = null;

            Vec3 min = at - new Vec3(radius, radius, radius);
            Vec3 max = at + new Vec3(radius, radius, radius);

            // Both lists, as MissionItemContourControllerView asks: items still
            // in the physics step and items that have come to rest.
            for (int pass = 0; pass < 2; pass++)
            {
                int n = scene.SelectEntitiesInBoxWithScriptComponent<SpawnedItemEntity>(
                    ref min, ref max, _hits, _ids, pass == 1);

                for (int k = 0; k < n && k < Max; k++)
                {
                    WeakGameEntity e = _hits[k];
                    if (!e.IsValid)
                        continue;

                    SpawnedItemEntity item = e.GetFirstScriptOfType<SpawnedItemEntity>();
                    if (!Usable(agent, item))
                        continue;

                    float d = BoxDistance(at, e.GlobalBoxMin, e.GlobalBoxMax);
                    if (d < best)
                    {
                        best = d;
                        found = item;
                    }
                }
            }

            return found;
        }

        private static bool Usable(Agent agent, SpawnedItemEntity item)
        {
            if (item == null || item.IsRemoved || item.HasUser || item.WeaponCopy.IsEmpty || item.WeaponCopy.Item == null)
                return false;

            // TEST 474: vanilla deactivates a dropped rock or pot (CannotBePickedUp);
            // only a retired one is out of reach.
            if (Heavy(item.WeaponCopy))
                return !(ReadyToDelete?.GetValue(item) is bool retired && retired);

            return !item.IsDeactivated && agent.CanUseObject(item) && agent.CanQuickPickUp(item);
        }

        /// <summary>Distance from a point to an axis-aligned box; 0 inside.</summary>
        internal static float BoxDistance(Vec3 p, Vec3 min, Vec3 max)
        {
            float dx = Math.Max(0f, Math.Max(min.x - p.x, p.x - max.x));
            float dy = Math.Max(0f, Math.Max(min.y - p.y, p.y - max.y));
            float dz = Math.Max(0f, Math.Max(min.z - p.z, p.z - max.z));
            return (float)Math.Sqrt(dx * dx + dy * dy + dz * dz);
        }

        /// <summary>Where the weapon is SEEN: its entity frame times its first
        /// metamesh's frame (a cloth-only lance has none, so the entity alone).</summary>
        private static MatrixFrame Visual(WeakGameEntity e)
        {
            MatrixFrame world = e.GetGlobalFrame();
            if (e.MultiMeshComponentCount > 0)
            {
                MetaMesh meta = e.GetMetaMesh(0);
                if (meta != null)
                    world = world.TransformToParent(meta.Frame);
            }
            return world;
        }

        /// <summary>The hand Bannerlord holds this item in, as VrHandSlots places it.</summary>
        /// <summary>TEST 373c: the VrSkinnedWeapon entity an item is drawn on -
        /// the off one only for a shield; a bow or a crossbow is a main-hand item
        /// whichever wrist carries it, so its glide goes to the main entity.</summary>
        internal static HandRole EntityRole(ItemObject item)
        {
            return item != null && item.ItemType == ItemObject.ItemTypeEnum.Shield ? HandRole.Off : HandRole.Main;
        }

        internal static HandRole RoleFor(ItemObject item)
        {
            if (item == null)
                return HandRole.Main;
            if (item.ItemType == ItemObject.ItemTypeEnum.Shield)
                return HandRole.Off;
            // TEST 1125: the engine wields these in the off hand (a torch) - taken as
            // main, the controller that gripped it lost it to the other at once.
            if (item.ItemFlags.HasAnyFlag(ItemFlags.ForceAttachOffHandPrimaryItemBone))
                return HandRole.Off;
            if (VrHandSlots.BowInOffHand
                && (item.ItemType == ItemObject.ItemTypeEnum.Bow || item.ItemType == ItemObject.ItemTypeEnum.Crossbow))
                return HandRole.Off;
            return HandRole.Main;
        }

        private static bool AllFull(Agent agent)
        {
            for (EquipmentIndex s = EquipmentIndex.WeaponItemBeginSlot; s < EquipmentIndex.ExtraWeaponSlot; s++)
            {
                if (agent.Equipment[s].IsEmpty)
                    return false;
            }
            return true;
        }

        private static void Miss(VrHand hand, Vec3 at, SpawnedItemEntity nearest, float distance)
        {
            if (!Probe || Stopwatch.GetTimestamp() < _logAt)
                return;

            _logAt = Stopwatch.GetTimestamp() + Stopwatch.Frequency;
            VrLog.Info("TEST 332 no pickup: " + hand + " grip at (" + F(at.x) + ", " + F(at.y) + ", " + F(at.z) + "); "
                       + (nearest == null
                           ? "no pickable weapon within 1 m."
                           : "nearest '" + nearest.WeaponCopy.Item?.StringId + "' " + F(distance) + " m (reach " + F(ReachM) + ")."));
        }

        private static void Clear()
        {
            for (int i = 0; i < 2; i++)
                _down[i] = _latched[i] = false;
        }

        private static string F(float v) => v.ToString("F2", CultureInfo.InvariantCulture);
    }
}
