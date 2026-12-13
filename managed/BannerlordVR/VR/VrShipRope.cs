using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using BannerlordVR.Interop;
using HarmonyLib;
using TaleWorlds.Core;
using TaleWorlds.Engine;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;

namespace BannerlordVR.VR
{
    /// <summary>
    /// War Sails' boarding hooks (ShipAttachmentMachine) by hand. The owner (11-24):
    /// "grip the hook with its rope, then throw it at the other ship, and work
    /// normally" and "cut the ropes with the weapons, not only by hitting - a
    /// cutting like a knife in real life".
    ///
    /// TEST 1582, the hook. Vanilla: Use at the hook point wields the hook (an
    /// extra-slot item), Attack released plays act_usage_hook_release, and at its
    /// release frame ConnectWithAttachmentPointMachine(null, ..) throws it along
    /// the pilot's LookDirection at 25 m/s; the flight then snaps to an enemy
    /// attachment point or falls. By hand: the MAIN controller's grip within
    /// hook_reach_m of an idle hook takes it (vanilla's Use and checks, no key);
    /// at the hook already, a grip holds it. Letting go faster than
    /// hook_throw_mps (the hand against the body, so the ship's own speed is not a
    /// throw) plays vanilla's release, and the flight goes along the HAND's
    /// throw instead of the head (postfix on ConnectWithAttachmentPointMachine).
    /// A slow let-go puts the hook back. The trigger (vanilla Attack) still works.
    ///
    /// TEST 1583, cutting. Vanilla cuts a rope only through the hook point's Use
    /// (act_ship_connection_break, then DisconnectAttachment). Here a held
    /// cutting weapon (swing damage Cut) whose blade lies within rope_cut_reach_m
    /// of a rope (the machine's connection point to its hook) and is drawn ACROSS
    /// it - sawing along the edge or slicing through, but not sliding along the
    /// rope - piles up that travel; rope_cut_m of it cuts the rope with vanilla's
    /// own DisconnectAttachment (plus vanilla's cut-loose order on the player's
    /// side). A pause of rope_cut_forget_s starts the cut over. Buzzes while it saws.
    ///
    /// TEST 1588, the 22:43 run ("throwing has a delay", "the rope is inside me, not
    /// on the hook", "equip it from above"): the flight left 0.73 s after the
    /// let-go - vanilla's release animation waits for its release frame - and from
    /// the ANIMATED hand bone. The let-go now connects at once (vanilla's own
    /// release steps: connect, drop the extra-slot hook, show the hook) from the
    /// VR hand, and steps off the point. Vanilla ties the rope's end to the
    /// animated item bone every tick (SetAttachedPositionForMeshAfterAnimation-
    /// PostIntegrate); for the player's hook that is skipped and the end rides the
    /// drawn hook instead. The grab measures to a line rising 0.8 m over the hook.
    ///
    /// TEST 1590, the 22:57 run: vanilla's "rope" is the whole COIL (RopeVisual) -
    /// on the hook it was a coil in the hand, and after the throw it hung where
    /// the hand let go (a loop in the air). The tie is still skipped, but the coil
    /// is no longer moved: it stays where it lies on the ship.
    ///
    /// TEST 1591, the owner: "the enemy ropes get cut with one swing". Each frame of
    /// contact counted all the edge's travel, so a fast swing filled rope_cut_m in
    /// a frame or two. A frame now counts at most rope_saw_mps (0.8 m/s) of it - a
    /// rope takes ~0.4 s of real sawing; a swing through it barely scratches it.
    /// </summary>
    internal static class VrShipRope
    {
        private static readonly bool HookOn = VrConfig.Bool("hook_hand", true);
        private static readonly bool CutOn = VrConfig.Bool("rope_cut", true);
        private static readonly bool Probe = VrConfig.Bool("rope_probe", true);
        private static readonly float HookReach = VrConfig.Float("hook_reach_m", 0.55f);
        private static readonly float ThrowMps = VrConfig.Float("hook_throw_mps", 2.0f);
        private static readonly float CutReach = VrConfig.Float("rope_cut_reach_m", 0.12f);
        private static readonly float CutM = Math.Max(0.02f, VrConfig.Float("rope_cut_m", 0.30f));
        private static readonly float CutForgetS = VrConfig.Float("rope_cut_forget_s", 1.0f);
        private static readonly float SawMps = Math.Max(0.05f, VrConfig.Float("rope_saw_mps", 0.8f));
        private static long _cutTickAt;
        private static float _cutDt;

        private const float Down = 0.7f;
        private const float Up = 0.4f;
        private const float PeakWindowS = 0.15f;

        // --- NavalDLC, by reflection (optional, not referenced at build time) ---
        private static Type _machineType;
        private static PropertyInfo _hook, _current, _clip, _owner, _state, _hookFrame, _ropeVisual;
        private static MethodInfo _connect;
        private static Vec3 _throwFrom;
        private static PropertyInfo _shipTeam, _shipOrder;
        private static MethodInfo _disconnect, _initDir, _blocked, _cutLoose;
        private static FieldInfo _launch, _launchSource;
        private static bool _ready;
        private static bool _broken;
        private static bool _installed;

        private static readonly List<UsableMachine> _machines = new List<UsableMachine>();
        private static Mission _machinesMission;
        private static long _machinesAt;

        // --- the hook ---
        private static readonly bool[] _down = new bool[2];
        private static VrHand? _hold;
        private static long _holdUntil;          // a grab's Use is pending until then
        private static Vec3 _throwDir;
        private static long _throwAt;
        private static readonly Vec3[] _vel = new Vec3[16];
        private static readonly long[] _velAt = new long[16];
        private static int _velHead;

        // --- the cut ---
        private static readonly Vec3[] _prevGrip = new Vec3[2];
        private static readonly Vec3[] _prevTip = new Vec3[2];
        private static readonly bool[] _prevValid = new bool[2];
        private static Vec3 _prevAnchor;
        private static object _cutRope;
        private static float _cutWork;
        private static long _cutLastAt;
        private static long _buzzAt;
        private static long _logAt;

        internal static void Install(Harmony harmony)
        {
            if (_installed || harmony == null)
                return;
            _installed = true;

            try
            {
                _machineType = AccessTools.TypeByName("NavalDLC.Missions.Objects.UsableMachines.ShipAttachmentMachine");
                if (_machineType == null)
                    return;

                Type attachment = AccessTools.Inner(_machineType, "ShipAttachment");
                Type ship = AccessTools.TypeByName("NavalDLC.Missions.Objects.MissionShip");
                _hook = AccessTools.Property(_machineType, "Hook");
                _current = AccessTools.Property(_machineType, "CurrentAttachment");
                _clip = AccessTools.Property(_machineType, "ConnectionClipPlaneEntity");
                _owner = AccessTools.Property(_machineType, "OwnerShip");
                _disconnect = AccessTools.Method(_machineType, "DisconnectAttachment");
                _state = attachment == null ? null : AccessTools.Property(attachment, "State");
                _hookFrame = attachment == null ? null : AccessTools.Property(attachment, "HookGlobalFrame");
                _initDir = attachment == null ? null : AccessTools.Method(attachment, "InitializeRopeFlightDataAccordingToTargetDirection");
                _launch = attachment == null ? null : AccessTools.Field(attachment, "_launchFlightData");
                _launchSource = _launch == null ? null : AccessTools.Field(_launch.FieldType, "SourceGlobalPosition");
                _blocked = ship == null ? null : AccessTools.Method(ship, "IsDisconnectionBlocked");
                _shipTeam = ship == null ? null : AccessTools.Property(ship, "Team");
                _shipOrder = ship == null ? null : AccessTools.Property(ship, "ShipOrder");
                _cutLoose = _shipOrder == null ? null : AccessTools.Method(_shipOrder.PropertyType, "SetCutLoose");
                MethodInfo connect = AccessTools.Method(_machineType, "ConnectWithAttachmentPointMachine");
                _connect = connect;
                _ropeVisual = AccessTools.Property(_machineType, "RopeVisual");

                if (_hook == null || _current == null || _disconnect == null || _state == null || _hookFrame == null
                    || _initDir == null || _launchSource == null || connect == null)
                {
                    VrLog.Warn("TEST 1582/1583: War Sails' boarding hook is not where it was - hooks and ropes stay vanilla.");
                    return;
                }

                harmony.Patch(connect, postfix: new HarmonyMethod(typeof(VrShipRope), nameof(ConnectPostfix)));
                if (_ropeVisual != null)
                    harmony.Patch(AccessTools.Method(typeof(MBAgentVisuals), "SetAttachedPositionForMeshAfterAnimationPostIntegrate"),
                                  prefix: new HarmonyMethod(typeof(VrShipRope), nameof(RopeAttachPrefix)));
                _ready = true;
                VrLog.Info("TEST 1582/1583: boarding hooks are thrown by hand (hook_hand " + (HookOn ? 1 : 0)
                           + ", hook_throw_mps " + F(ThrowMps) + ") and ropes cut by sawing a blade across them (rope_cut "
                           + (CutOn ? 1 : 0) + ", rope_cut_m " + F(CutM) + ").");
            }
            catch (Exception ex)
            {
                _broken = true;
                VrLog.Error("TEST 1582/1583: the boarding hook patch failed; hooks and ropes stay vanilla.", ex);
            }
        }

        /// <summary>Whether this controller holds the hook.</summary>
        internal static bool Holds(VrHand hand) => _hold == hand;

        // ------------------------------------------------------------------ the hook

        /// <summary>From VrGrab's chain, for an empty hand: a grip on an idle hook
        /// takes its point (vanilla's Use) and holds the hook.</summary>
        internal static bool TryHook(Agent agent, VrHand hand, Vec3 at)
        {
            Mission mission = Mission.Current;
            if (!_ready || _broken || !HookOn || hand != VrHandSlots.MainController || agent == null
                || agent.IsUsingGameObject || mission == null || !mission.IsMainAgentObjectInteractionEnabled)
                return false;

            try
            {
                foreach (UsableMachine m in Machines(mission))
                {
                    StandingPoint sp = m.PilotStandingPoint;
                    if (sp == null || sp.HasUser || sp.IsDeactivated || sp.IsDisabledForAgent(agent)
                        || !agent.CanUseObject(sp) || !agent.ObjectHasVacantPosition(sp) || _current.GetValue(m) != null)
                        continue;

                    Vec3 hook = _hook.GetValue(m) is GameEntity h ? h.GetGlobalFrame().origin : m.GameEntity.GlobalPosition;
                    float d = Math.Min(VrLadder.SegmentDistance(at, hook, hook + Vec3.Up * 0.8f),
                                       m.GameEntity.GlobalPosition.Distance(at));
                    if (d > HookReach)
                        continue;

                    agent.HandleStartUsingAction(sp, -1);
                    _hold = hand;
                    _holdUntil = Stopwatch.GetTimestamp() + 2 * Stopwatch.Frequency;
                    _down[(int)hand] = true;
                    Pulse(hand, 0.5f, 0.05f);
                    VrLog.Info("TEST 1582 hook: " + hand + " took the boarding hook " + F(d) + " m away - no Use key; "
                               + "throw it and let go.");
                    return true;
                }
            }
            catch (Exception ex)
            {
                Fail(ex);
            }
            return false;
        }

        /// <summary>From MissionTickPatch, beside VrHelm.</summary>
        internal static void Tick()
        {
            if (!_ready || _broken)
                return;

            try
            {
                Agent agent = Mission.Current?.MainAgent;
                if (agent == null || !agent.IsActive() || VrWeaponHands.Paused()
                    || NativeMethods.bvr_get_input_state(out BvrInputState input, battleGrip: true) != (int)BvrStatus.Ok)
                {
                    _hold = null;
                    return;
                }

                if (HookOn)
                    Hook(agent, input);
                if (CutOn)
                    Cut(agent);
            }
            catch (Exception ex)
            {
                Fail(ex);
            }
        }

        private static void Hook(Agent agent, BvrInputState input)
        {
            VrHand main = VrHandSlots.MainController;
            BvrHandState state = main == VrHand.Left ? input.Left : input.Right;
            int i = (int)main;
            bool pressed = state.IsActive != 0 && state.Trigger >= (_down[i] ? Up : Down);
            bool edge = pressed && !_down[i];
            bool released = !pressed && _down[i];
            _down[i] = pressed;

            UsableMachine m = Using(agent);
            if (m == null)
            {
                if (_hold != null && Stopwatch.GetTimestamp() > _holdUntil)
                    _hold = null;
                return;
            }

            if (state.IsActive != 0)
                Sample(state);

            bool ready = _current.GetValue(m) == null && agent.GetCurrentAction(1) == ActionIndexCache.act_usage_hook_ready;
            if (edge && _hold == null)
                _hold = main;
            if (!released || _hold != main)
                return;

            _hold = null;
            if (!ready)
                return;

            Vec3 v = Peak();
            float speed = v.Length;
            if (speed >= ThrowMps)
            {
                // Vanilla's own release (ShipAttachmentMachine.OnTick), now, from the hand.
                _throwDir = v * (1f / speed);
                _throwFrom = state.IsActive != 0 ? VrWeaponHands.HandPoint(main, state) : agent.Position;
                _throwAt = Stopwatch.GetTimestamp();
                _connect.Invoke(m, new object[] { null, false, false, true });
                agent.RemoveEquippedWeapon(EquipmentIndex.ExtraWeaponSlot);
                (_hook.GetValue(m) as GameEntity)?.SetVisibilityExcludeParents(true);
                agent.StopUsingGameObject(true, Agent.StopUsingGameObjectFlags.AutoAttachAfterStoppingUsingGameObject
                                                | Agent.StopUsingGameObjectFlags.DoNotWieldWeaponAfterStoppingUsingGameObject);
                VrHolster.BareAgain();
                Pulse(main, 0.7f, 0.06f);
                VrLog.Info("TEST 1588 hook: thrown at " + F(speed) + " m/s, " + F((float)Math.Asin(Math.Max(-1f, Math.Min(1f, _throwDir.z))) * 57.2958f)
                           + " deg up, at the let-go (no release animation), from the hand.");
                return;
            }

            agent.StopUsingGameObject(true, Agent.StopUsingGameObjectFlags.AutoAttachAfterStoppingUsingGameObject
                                            | Agent.StopUsingGameObjectFlags.DoNotWieldWeaponAfterStoppingUsingGameObject);
            VrHolster.BareAgain();
            VrLog.Info("TEST 1582 hook: let go at " + F(speed) + " m/s (under hook_throw_mps " + F(ThrowMps)
                       + ") - the hook is put back.");
        }

        /// <summary>The hand against the body (the ship's carry left out), for
        /// the throw: the fastest sample of the last PeakWindowS.</summary>
        private static void Sample(BvrHandState state)
        {
            _velHead = (_velHead + 1) % _vel.Length;
            _vel[_velHead] = VrCameraDriver.Anchor.rotation.TransformToParent(VrMath.ToBannerlord(state.LinearVelocity))
                             * VrCameraDriver.HandScale;
            _velAt[_velHead] = Stopwatch.GetTimestamp();
        }

        private static Vec3 Peak()
        {
            long since = Stopwatch.GetTimestamp() - (long)(PeakWindowS * Stopwatch.Frequency);
            Vec3 best = Vec3.Zero;
            for (int k = 0; k < _vel.Length; k++)
                if (_velAt[k] >= since && _vel[k].LengthSquared > best.LengthSquared)
                    best = _vel[k];
            return best;
        }

        /// <summary>The flight vanilla just set up from the head, re-aimed along
        /// the hand's throw (same source point, vanilla's speed).</summary>
        private static void ConnectPostfix(object __instance)
        {
            if (_throwDir.LengthSquared < 0.5f || Stopwatch.GetTimestamp() - _throwAt > 3 * Stopwatch.Frequency)
                return;

            try
            {
                Agent pilot = (__instance as UsableMachine)?.PilotAgent;
                object attachment = _current.GetValue(__instance);
                if (pilot == null || !pilot.IsMainAgent || attachment == null)
                    return;

                Vec3 source = _throwFrom.LengthSquared > 0f ? _throwFrom
                    : (Vec3)_launchSource.GetValue(_launch.GetValue(attachment));
                _initDir.Invoke(attachment, new object[] { source, _throwDir });
                VrLog.Info("TEST 1588 hook: flight starts at the hand, along the throw.");
            }
            catch (Exception ex)
            {
                Fail(ex);
            }
            finally
            {
                _throwDir = Vec3.Zero;
                _throwFrom = Vec3.Zero;
            }
        }

        /// <summary>The coil vanilla ties to the animated hand bone of the player's
        /// hook (inside the body in VR) - skipped; it stays where it lies.</summary>
        private static bool RopeAttachPrefix(MBAgentVisuals __instance, WeakGameEntity ropeEntity)
        {
            if (!_ready || _broken || !HookOn || VrFlatMode.On)
                return true;
            try
            {
                Agent main = Mission.Current?.MainAgent;
                if (main?.AgentVisuals == null || __instance.Pointer != main.AgentVisuals.Pointer)
                    return true;
                UsableMachine m = Using(main);
                return m == null || !(_ropeVisual.GetValue(m) is ScriptComponentBehavior rope)
                       || rope.GameEntity.Pointer != ropeEntity.Pointer;
            }
            catch (Exception)
            {
                return true;
            }
        }

        // ------------------------------------------------------------------- the cut

        private static void Cut(Agent agent)
        {
            Mission mission = Mission.Current;
            Skeleton skeleton = agent.AgentVisuals?.GetSkeleton();
            long tickAt = Stopwatch.GetTimestamp();
            _cutDt = _cutTickAt == 0L ? 0f : Math.Min(0.1f, (float)((tickAt - _cutTickAt) / (double)Stopwatch.Frequency));
            _cutTickAt = tickAt;
            Vec3 anchor = VrCameraDriver.Anchor.origin;
            Vec3 carry = anchor - _prevAnchor;
            _prevAnchor = anchor;
            if (skeleton == null || agent.IsUsingGameObject
                || !VrHandSlots.Resolve(agent, skeleton, out VrHandSlot main, out VrHandSlot off))
            {
                _prevValid[0] = _prevValid[1] = false;
                return;
            }

            Blade(agent, main, 0, carry, mission);
            Blade(agent, off, 1, carry, mission);

            if (_cutRope != null && Stopwatch.GetTimestamp() - _cutLastAt > (long)(CutForgetS * Stopwatch.Frequency))
            {
                if (Probe)
                    VrLog.Info("TEST 1583 rope: left at " + F(_cutWork) + " of " + F(CutM) + " m cut - it starts over.");
                _cutRope = null;
                _cutWork = 0f;
            }
        }

        private static void Blade(Agent agent, VrHandSlot slot, int k, Vec3 carry, Mission mission)
        {
            WeaponComponentData usage = slot.Valid && slot.Equipment != EquipmentIndex.None
                ? agent.Equipment[slot.Equipment].CurrentUsageItem : null;
            if (usage == null || !usage.IsMeleeWeapon || usage.SwingDamageType != DamageTypes.Cut
                || !VrBlade.TryGet(agent, slot, out VrBlade.Segment blade) || !blade.Valid)
            {
                _prevValid[k] = false;
                return;
            }

            Vec3 g = blade.GripWorld, t = blade.TipWorld;
            bool had = _prevValid[k];
            Vec3 pg = _prevGrip[k], pt = _prevTip[k];
            _prevGrip[k] = g;
            _prevTip[k] = t;
            _prevValid[k] = true;
            if (!had)
                return;

            foreach (UsableMachine m in Machines(mission))
            {
                object att = _current.GetValue(m);
                if (att == null || !Rope(m, att, out Vec3 a, out Vec3 b))
                    continue;

                Closest(g, t, a, b, out float s, out _, out float dist);
                if (dist > CutReach + blade.Radius)
                    continue;

                // The edge's travel at the contact, against the body, across the rope.
                Vec3 now = g + (t - g) * s;
                Vec3 was = pg + (pt - pg) * s;
                Vec3 move = now - was - carry;
                Vec3 rope = (b - a).NormalizedCopy();
                float across = (move - rope * Vec3.DotProduct(move, rope)).Length;
                if (across < 0.002f || across > 0.5f)       // still, or a teleport
                    continue;

                if (!ReferenceEquals(att, _cutRope))
                {
                    _cutRope = att;
                    _cutWork = 0f;
                }
                _cutWork += SawWork(across, _cutDt, SawMps);
                _cutLastAt = Stopwatch.GetTimestamp();
                if (Stopwatch.GetTimestamp() >= _buzzAt)
                {
                    _buzzAt = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 20;
                    Pulse(slot.Controller, Math.Min(0.6f, 0.15f + across * 10f), 0.04f);
                }
                if (Probe && Stopwatch.GetTimestamp() >= _logAt)
                {
                    _logAt = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 2;
                    VrLog.Info("TEST 1583 rope: " + slot.Role + " blade on a rope (" + F(dist) + " m off its line), "
                               + F(_cutWork) + " of " + F(CutM) + " m cut.");
                }

                if (_cutWork >= CutM)
                    Sever(m, att);
                return;
            }
        }

        private static void Sever(UsableMachine m, object att)
        {
            _cutRope = null;
            _cutWork = 0f;
            object ship = _owner?.GetValue(m);
            if (ship != null && _blocked != null && (bool)_blocked.Invoke(ship, null))
            {
                VrLog.Info("TEST 1583 rope: cut through, but this ship's ropes are held by the story (IsDisconnectionBlocked).");
                return;
            }

            _disconnect.Invoke(m, null);
            if (ship != null && _shipTeam?.GetValue(ship) is Team team && team.IsPlayerTeam)
            {
                object order = _shipOrder?.GetValue(ship);
                if (order != null)
                    _cutLoose?.Invoke(order, new object[] { true });
            }
            Pulse(VrHandSlots.MainController, 0.9f, 0.1f);
            VrLog.Info("TEST 1583 rope: CUT ('" + _state.GetValue(att) + "') - vanilla's DisconnectAttachment.");
        }

        /// <summary>A rope's line: the machine's connection point to the hook, while
        /// it is pulled or holds a bridge.</summary>
        private static bool Rope(UsableMachine m, object att, out Vec3 a, out Vec3 b)
        {
            a = b = Vec3.Zero;
            string state = _state.GetValue(att).ToString();
            if (state != "RopesPulling" && state != "BridgeConnected")
                return false;

            a = _clip?.GetValue(m) is GameEntity clip ? clip.GetGlobalFrame().origin : m.GameEntity.GlobalPosition;
            b = ((MatrixFrame)_hookFrame.GetValue(att)).origin;
            return a.DistanceSquared(b) > 0.25f;
        }

        /// <summary>The closest points of segments p0-p1 and q0-q1: s and u along
        /// each (0..1) and the distance between them. Pure.</summary>
        internal static void Closest(Vec3 p0, Vec3 p1, Vec3 q0, Vec3 q1, out float s, out float u, out float dist)
        {
            Vec3 d1 = p1 - p0, d2 = q1 - q0, r = p0 - q0;
            float a = Vec3.DotProduct(d1, d1), e = Vec3.DotProduct(d2, d2), f = Vec3.DotProduct(d2, r);
            if (a < 1e-8f && e < 1e-8f)
            {
                s = u = 0f;
            }
            else if (a < 1e-8f)
            {
                s = 0f;
                u = Clamp01(f / e);
            }
            else
            {
                float c = Vec3.DotProduct(d1, r);
                if (e < 1e-8f)
                {
                    u = 0f;
                    s = Clamp01(-c / a);
                }
                else
                {
                    float bb = Vec3.DotProduct(d1, d2), den = a * e - bb * bb;
                    s = den > 1e-8f ? Clamp01((bb * f - c * e) / den) : 0f;
                    u = (bb * s + f) / e;
                    if (u < 0f) { u = 0f; s = Clamp01(-c / a); }
                    else if (u > 1f) { u = 1f; s = Clamp01((bb - c) / a); }
                }
            }
            dist = (p0 + d1 * s).Distance(q0 + d2 * u);
        }

        /// <summary>TEST 1591: one frame's cut - the edge's travel across the rope,
        /// at most a saw's speed for the frame. Pure.</summary>
        internal static float SawWork(float across, float dt, float sawMps) => Math.Min(across, sawMps * dt);

        private static float Clamp01(float v) => v < 0f ? 0f : v > 1f ? 1f : v;

        // ------------------------------------------------------------------- shared

        /// <summary>The hook machine the agent stands at, or null.</summary>
        private static UsableMachine Using(Agent agent)
        {
            if (!(agent.CurrentlyUsedGameObject is StandingPoint sp))
                return null;
            foreach (UsableMachine m in Machines(Mission.Current))
                if (ReferenceEquals(m.PilotStandingPoint, sp))
                    return m;
            return null;
        }

        private static List<UsableMachine> Machines(Mission mission)
        {
            long now = Stopwatch.GetTimestamp();
            if (!ReferenceEquals(mission, _machinesMission) || now >= _machinesAt)
            {
                _machinesMission = mission;
                _machinesAt = now + 2 * Stopwatch.Frequency;
                _machines.Clear();
                if (mission != null)
                    foreach (MissionObject o in mission.ActiveMissionObjects)
                        if (_machineType.IsInstanceOfType(o))
                            _machines.Add((UsableMachine)o);
            }
            return _machines;
        }

        private static void Fail(Exception ex)
        {
            _broken = true;
            _hold = null;
            VrLog.Error("TEST 1582/1583: the hook or rope cut failed; hooks and ropes are vanilla for this session.", ex);
        }

        private static void Pulse(VrHand hand, float amplitude, float seconds)
        {
            try
            {
                NativeMethods.bvr_trigger_haptic((int)hand, amplitude, seconds);
            }
            catch (Exception)
            {
                // A pulse is never worth a throw.
            }
        }

        private static string F(float v) => v.ToString("F2", CultureInfo.InvariantCulture);
    }
}
