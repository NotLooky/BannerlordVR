using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using BannerlordVR.Interop;
using HarmonyLib;
using TaleWorlds.Engine;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;
using TaleWorlds.MountAndBlade.Objects.Usables;

namespace BannerlordVR.VR
{
    /// <summary>
    /// TEST 1584, the owner (11-24): "climb the ladder ropes, with a proper
    /// geometry for the ladder, and the character not very close to the ladder".
    ///
    /// War Sails' rope ladders are the base game's ClimbingMachine ("Climbing
    /// Net"): used from the water, it raises the user up the standing point's u
    /// axis at 1.4 m/s of USE TIME (usage seconds x 1.4), and plays its own
    /// ending once the climb is within 1.8 m of the "climb_end" child.
    ///
    /// By hand: from the water, a grip within net_reach_m of a free net's climb
    /// line takes it (vanilla's Use, vanilla's checks). On the net each grip
    /// holds the spot it closed on (drawn there, never more than net_slack_m
    /// from the real hand) and the body rises by how far the gripping hands pull
    /// DOWN in the room (x net_gain): the prefix writes the usage time that gives
    /// that height. No grip, no climb - you hang. Near the top vanilla's ending
    /// takes over. The postfix stands the climber net_back_m back from the net
    /// (vanilla puts the body on the standing point's line).
    ///
    /// TEST 1586, the 22:31 run ("grip button climbs auto"): that net was 1.63 m
    /// from the standing point to climb_end, and vanilla starts its climb-over
    /// ending once the climb is within 1.8 m of it - at the first tick. Now vanilla
    /// is told a height that keeps it 1.85 m short of the end (below the water if
    /// need be) and the postfix sets the agent's real target from the hands; the
    /// ending is let through only once the hands have pulled within net_top_m.
    ///
    /// TEST 1590, the 22:58 run: "it starts from the middle of the ladder and I can
    /// climb the air". The climb began at the standing point (above where you
    /// float), and on the net ANY grip held. Now the climb starts at your height
    /// in the water (down to 2.5 m under the point), and a grip holds only on the
    /// net: within net_grab_m of its face (net_face_m in front of the climb line,
    /// toward the ship) and no higher than the top's net_top_over_m.
    ///
    /// TEST 1591, the 23:24 run: at 0.64-0.78 m the hands reached over the edge and
    /// were refused ("0.26-1.13 m over the top") - stuck, no step left to hold.
    /// As in VR ladders: a grip ON THE EDGE (from net_ledge_below_m under the top
    /// to net_ledge_m over it, at the net's face or past it toward the ship) pulls
    /// you over - vanilla's climb-over is let through at once. The face is wider
    /// too (net_face_m 0.25 +/- 0.35): grips at the climb line itself were refused.
    /// </summary>
    internal static class VrNet
    {
        private static readonly bool On = VrConfig.Bool("net_climb_hand", true);
        private static readonly bool Probe = VrConfig.Bool("net_probe", true);
        private static readonly float Reach = VrConfig.Float("net_reach_m", 0.6f);
        private static readonly float Gain = Math.Max(0.2f, VrConfig.Float("net_gain", 1.0f));
        private static readonly float Back = VrConfig.Float("net_back_m", 0.25f);
        private static readonly float Slack = Math.Max(0f, VrConfig.Float("net_slack_m", 0.15f));
        private static readonly float Top = Math.Max(0.05f, VrConfig.Float("net_top_m", 0.35f));
        private static readonly float Face = VrConfig.Float("net_face_m", 0.25f);
        private static readonly float FaceGrab = VrConfig.Float("net_grab_m", 0.35f);
        private static readonly float TopOver = VrConfig.Float("net_top_over_m", 0.25f);
        private static readonly float LedgeOver = VrConfig.Float("net_ledge_m", 0.8f);
        private static readonly float LedgeBelow = VrConfig.Float("net_ledge_below_m", 0.15f);
        private static bool _over;               // a hand took the edge: vanilla climbs you over
        private static float _hMin;              // where the climb started (m on the line; <= 0)
        private static long _missLogAt;
        private const float EndTrigger = 1.85f;     // just past ClimbingMachine.EndingAnimationTriggerDifference 1.8

        private const float ClimbSpeed = 1.4f;      // ClimbingMachine.ClimbingSpeed
        private const float EndShift = 0.3f;        // ClimbingMachine.ClimbingEndDisplacement
        private const float Down = 0.7f;
        private const float Up = 0.4f;

        private static readonly AccessTools.FieldRef<ClimbingMachine, List<float>> Durations =
            AccessTools.FieldRefAccess<ClimbingMachine, List<float>>("_standingPointUsageDurations");
        private static readonly AccessTools.FieldRef<ClimbingMachine, GameEntity> EndPoint =
            AccessTools.FieldRefAccess<ClimbingMachine, GameEntity>("_climbEndingPoint");
        private static readonly AccessTools.FieldRef<ClimbingMachine, ActionIndexCache> LoopAction =
            AccessTools.FieldRefAccess<ClimbingMachine, ActionIndexCache>("_climbingLoop");
        private static readonly AccessTools.FieldRef<ClimbingMachine, ActionIndexCache> EndAction =
            AccessTools.FieldRefAccess<ClimbingMachine, ActionIndexCache>("_climbingEnd");

        private static readonly List<ClimbingMachine> _nets = new List<ClimbingMachine>();
        private static Mission _netsMission;
        private static long _netsAt;

        private static readonly bool[] _down = new bool[2];
        private static readonly bool[] _grip = new bool[2];
        private static readonly Vec3[] _latch = new Vec3[2];      // machine-local
        private static readonly float[] _lastZ = new float[2];    // room height of the hand

        private static ClimbingMachine _machine;
        private static int _point = -1;
        private static float _h;                 // metres climbed
        private static bool _manual;             // this tick vanilla was held short of its ending
        private static float _pulled;            // metres pulled since the last log
        private static bool _wasClimbing;
        private static long _logAt;
        private static bool _broken;
        private static bool _installed;

        internal static void Install(Harmony harmony)
        {
            if (_installed || harmony == null)
                return;
            _installed = true;

            try
            {
                var tick = AccessTools.Method(typeof(ClimbingMachine), "OnTick", new[] { typeof(float) });
                harmony.Patch(tick, prefix: new HarmonyMethod(typeof(VrNet), nameof(Prefix)),
                              postfix: new HarmonyMethod(typeof(VrNet), nameof(Postfix)));
                VrLog.Info("TEST 1584: rope ladders (climbing nets) climb by hand - grip the net from the water, "
                           + "pull down to rise (net_climb_hand " + (On ? 1 : 0) + ", net_back_m " + F(Back) + ").");
            }
            catch (Exception ex)
            {
                _broken = true;
                VrLog.Error("TEST 1584: the climbing net patch failed; nets stay vanilla.", ex);
            }
        }

        /// <summary>Whether this controller holds the net.</summary>
        internal static bool Holds(VrHand hand) => _machine != null && _grip[(int)hand];

        /// <summary>From MissionTickPatch, beside VrHelm.</summary>
        internal static void Tick()
        {
            if (!On || _broken)
                return;

            try
            {
                Agent agent = Mission.Current?.MainAgent;
                if (agent == null || !agent.IsActive() || VrWeaponHands.Paused()
                    || NativeMethods.bvr_get_input_state(out BvrInputState input, battleGrip: true) != (int)BvrStatus.Ok)
                {
                    Let();
                    return;
                }

                bool climbing = Climbing(agent, out ClimbingMachine net, out int point);
                if (!climbing)
                {
                    if (_wasClimbing)
                    {
                        // The net re-equips the weapons when it lets go (AutoEquipWeaponsOnUseStopped).
                        _wasClimbing = false;
                        VrHolster.BareAgain();
                        VrLog.Info("TEST 1584 net: off the net at " + F(_h) + " m climbed; hands emptied again.");
                    }
                    Let();
                    Hand(agent, VrHand.Left, input.Left, null);
                    Hand(agent, VrHand.Right, input.Right, null);
                    return;
                }

                if (!ReferenceEquals(net, _machine) || point != _point)
                {
                    _machine = net;
                    _point = point;
                    _over = false;
                    // From where you are on the line - in the water, under the point.
                    MatrixFrame g = net.StandingPoints[point].GameEntity.GetGlobalFrame();
                    _h = _hMin = Math.Max(-2.5f, Math.Min(0f,
                        Vec3.DotProduct(g.rotation.u.NormalizedCopy(), agent.Position - g.origin)));
                    _grip[0] = _grip[1] = false;
                }
                _wasClimbing = true;

                Hand(agent, VrHand.Left, input.Left, net);
                Hand(agent, VrHand.Right, input.Right, net);

                // The body rises by the mean pull of the gripping hands.
                float pull = 0f;
                int n = 0;
                for (int i = 0; i < 2; i++)
                {
                    if (!_grip[i])
                        continue;
                    BvrHandState s = i == (int)VrHand.Left ? input.Left : input.Right;
                    if (s.IsActive == 0)
                        continue;
                    float z = RoomZ(s);
                    pull += _lastZ[i] - z;
                    _lastZ[i] = z;
                    n++;
                }
                if (n > 0)
                {
                    float dh = pull / n * Gain;
                    _h = Math.Max(_hMin, Math.Min(Height(net, point), _h + dh));
                    _pulled += Math.Abs(dh);
                }

                if (Probe && Stopwatch.GetTimestamp() >= _logAt)
                {
                    _logAt = Stopwatch.GetTimestamp() + Stopwatch.Frequency;
                    VrLog.Info("TEST 1586 net: " + F(_h) + " of " + F(Height(net, point)) + " m climbed, "
                               + n + " hand(s) on it, " + F(_pulled) + " m pulled in the last second; body "
                               + F(Back) + " m off the net; " + (_manual ? "by hand" : "vanilla's climb-over (within net_top_m "
                               + F(Top) + ")") + ".");
                    _pulled = 0f;
                }
            }
            catch (Exception ex)
            {
                _broken = true;
                Let();
                VrLog.Error("TEST 1584: climbing by hand failed; nets are vanilla for this session.", ex);
            }
        }

        private static void Hand(Agent agent, VrHand hand, BvrHandState state, ClimbingMachine net)
        {
            int i = (int)hand;
            if (state.IsActive == 0)
                return;

            bool pressed = state.Trigger >= (_down[i] ? Up : Down);
            bool edge = pressed && !_down[i];
            _down[i] = pressed;

            if (!pressed)
            {
                _grip[i] = false;
                return;
            }

            Vec3 at = VrWeaponHands.HandPoint(hand, state);
            if (net == null)
            {
                if (edge && agent.IsInWater())
                    TryStart(agent, hand, at);
                return;
            }

            if (!edge && _grip[i])
                return;

            // TEST 1591: a grip on the edge pulls you over.
            if (edge && Ledge(net, at))
            {
                _over = true;
                Pulse(hand, 0.6f, 0.08f);
                VrLog.Info("TEST 1591 net: " + hand + " took the edge at " + F(_h) + " m climbed - climbing over.");
                return;
            }

            // TEST 1590: only on the net - near its face, not over its top.
            if (!OnNet(net, at, out string why))
            {
                if (Probe && edge && Stopwatch.GetTimestamp() >= _missLogAt)
                {
                    _missLogAt = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 2;
                    VrLog.Info("TEST 1590 net: " + hand + " grip not on the net (" + why + ").");
                }
                return;
            }

            // A grip on the net holds where it closed.
            _grip[i] = true;
            _latch[i] = net.GameEntity.GetGlobalFrame().TransformToLocal(at);
            _lastZ[i] = RoomZ(state);
            Pulse(hand, 0.35f, 0.03f);
        }

        private static void TryStart(Agent agent, VrHand hand, Vec3 at)
        {
            Mission mission = Mission.Current;
            if (agent.IsUsingGameObject || mission == null || !mission.IsMainAgentObjectInteractionEnabled)
                return;

            float best = Reach;
            StandingPoint take = null;
            foreach (ClimbingMachine net in Nets(mission))
            {
                for (int k = 0; k < net.StandingPoints.Count; k++)
                {
                    StandingPoint sp = net.StandingPoints[k];
                    if (sp == null || sp.HasUser || sp.IsDeactivated || sp.IsDisabledForAgent(agent)
                        || !agent.CanUseObject(sp))
                        continue;

                    MatrixFrame f = sp.GameEntity.GetGlobalFrame();
                    Vec3 u = f.rotation.u.NormalizedCopy();
                    float d = VrLadder.SegmentDistance(at, f.origin, f.origin + u * Height(net, k));
                    if (d < best)
                    {
                        best = d;
                        take = sp;
                    }
                }
            }

            if (take == null)
            {
                if (Probe)
                    VrLog.Info("TEST 1584 net: " + hand + " grip in the water, no free net within net_reach_m "
                               + F(Reach) + ".");
                return;
            }

            agent.HandleStartUsingAction(take, -1);
            _down[(int)hand] = false;        // the next tick's press latches it on the net
            Pulse(hand, 0.5f, 0.05f);
            VrLog.Info("TEST 1584 net: " + hand + " took a rope ladder " + F(best) + " m from its line - no Use key.");
        }

        /// <summary>TEST 1591: a hand on the edge - around the top's height (from
        /// net_ledge_below_m under it to net_ledge_m over it), at the net's face
        /// or past it toward the ship.</summary>
        private static bool Ledge(ClimbingMachine net, Vec3 at)
        {
            GameEntity end = EndPoint(net);
            if (end == null || _point < 0 || _point >= net.StandingPoints.Count)
                return false;
            float over = at.z - end.GlobalPosition.z;
            if (over < -LedgeBelow || over > LedgeOver)
                return false;
            MatrixFrame g = net.StandingPoints[_point].GameEntity.GetGlobalFrame();
            float fwd = Vec2.DotProduct((at - g.origin).AsVec2, g.rotation.f.AsVec2.Normalized());
            return fwd >= Face - FaceGrab;
        }

        /// <summary>Whether a hand is on the net's face: net_face_m in front of the
        /// climb line (toward the ship) within net_grab_m, and under the top.</summary>
        private static bool OnNet(ClimbingMachine net, Vec3 at, out string why)
        {
            why = null;
            if (_point < 0 || _point >= net.StandingPoints.Count)
                return true;
            MatrixFrame g = net.StandingPoints[_point].GameEntity.GetGlobalFrame();
            Vec2 flat = g.rotation.f.AsVec2.Normalized();
            float fwd = Vec2.DotProduct((at - g.origin).AsVec2, flat);
            float off = fwd - Face;
            if (Math.Abs(off) > FaceGrab)
            {
                why = F(fwd) + " m in front of the climb line, the net's face at " + F(Face) + " +/- " + F(FaceGrab);
                return false;
            }
            GameEntity end = EndPoint(net);
            if (end != null && at.z > end.GlobalPosition.z + TopOver)
            {
                why = F(at.z - end.GlobalPosition.z) + " m over the top";
                return false;
            }
            return true;
        }

        /// <summary>The climb's length on standing point k: up its u axis to the
        /// "climb_end" child.</summary>
        private static float Height(ClimbingMachine net, int k)
        {
            GameEntity end = EndPoint(net);
            if (end == null || k < 0 || k >= net.StandingPoints.Count)
                return 6f;
            MatrixFrame f = net.StandingPoints[k].GameEntity.GetGlobalFrame();
            return Math.Max(0.5f, Vec3.DotProduct(f.rotation.u.NormalizedCopy(), end.GlobalPosition - f.origin));
        }

        private static bool Climbing(Agent agent, out ClimbingMachine net, out int point)
        {
            net = null;
            point = -1;
            if (!(agent.CurrentlyUsedGameObject is StandingPoint sp))
                return false;

            foreach (ClimbingMachine m in Nets(Mission.Current))
            {
                int k = m.StandingPoints.IndexOf(sp);
                if (k >= 0)
                {
                    net = m;
                    point = k;
                    return true;
                }
            }
            return false;
        }

        private static List<ClimbingMachine> Nets(Mission mission)
        {
            long now = Stopwatch.GetTimestamp();
            if (!ReferenceEquals(mission, _netsMission) || now >= _netsAt)
            {
                _netsMission = mission;
                _netsAt = now + 3 * Stopwatch.Frequency;
                _nets.Clear();
                if (mission != null)
                    foreach (MissionObject o in mission.ActiveMissionObjects)
                        if (o is ClimbingMachine c)
                            _nets.Add(c);
            }
            return _nets;
        }

        private static void Prefix(ClimbingMachine __instance, float dt)
        {
            if (!ReferenceEquals(__instance, _machine) || _point < 0)
                return;

            try
            {
                Agent agent = Mission.Current?.MainAgent;
                List<float> d = Durations(__instance);
                if (agent == null || _point >= d.Count || __instance.StandingPoints[_point].UserAgent != agent
                    || agent.GetCurrentAction(0) != LoopAction(__instance))
                    return;

                // Vanilla adds dt, then climbs to usage x 1.4. Short of the top it is
                // told a height 1.85 m below the end (so its ending waits) and the
                // postfix puts the body at the hands' height; near the top, the real one.
                float height = Height(__instance, _point);
                _manual = !_over && _h < height - Top;
                // Over the edge: at least high enough for vanilla's ending to start now.
                d[_point] = (_manual ? height - EndTrigger : Math.Max(_h, height - 1.75f)) / ClimbSpeed - dt;
            }
            catch (Exception ex)
            {
                _broken = true;
                _machine = null;
                VrLog.Error("TEST 1584: driving the net's climb failed; nets are vanilla for this session.", ex);
            }
        }

        private static void Postfix(ClimbingMachine __instance)
        {
            if (!On || _broken)
                return;

            try
            {
                Agent agent = Mission.Current?.MainAgent;
                if (agent == null)
                    return;

                List<float> d = Durations(__instance);
                for (int k = 0; k < __instance.StandingPoints.Count && k < d.Count; k++)
                {
                    StandingPoint sp = __instance.StandingPoints[k];
                    if (sp.UserAgent != agent)
                        continue;

                    ActionIndexCache action = agent.GetCurrentAction(0);
                    bool end = action == EndAction(__instance);
                    if (!end && action != LoopAction(__instance))
                        return;

                    // Vanilla's own target (OnTick) - at the hands' height while climbing
                    // by hand - stood back from the net.
                    MatrixFrame g = sp.GameEntity.GetGlobalFrame();
                    Vec3 f = g.rotation.f.NormalizedCopy();
                    Vec2 flat = f.AsVec2.Normalized();
                    bool hands = !end && _manual && ReferenceEquals(__instance, _machine) && k == _point;
                    Vec3 at = g.origin + g.rotation.u.NormalizedCopy() * (hands ? _h : d[k] * ClimbSpeed);
                    if (end)
                        at += new Vec3(flat * (Math.Min(agent.GetCurrentActionProgress(0), 1f) * EndShift));
                    Vec2 back = at.AsVec2 - flat * Math.Max(0f, Back);
                    agent.SetTargetZ(at.z);
                    agent.SetTargetPositionAndDirection(in back, in f);
                    return;
                }
            }
            catch (Exception ex)
            {
                _broken = true;
                VrLog.Error("TEST 1584: standing back from the net failed; nets are vanilla for this session.", ex);
            }
        }

        /// <summary>From VrWeaponHands, before the arm solve: a hand on the net is
        /// drawn where it closed, within net_slack_m of the real hand.</summary>
        internal static void AdjustHand(VrHand controller, ref MatrixFrame world)
        {
            int i = (int)controller;
            if (_machine == null || !_grip[i])
                return;

            try
            {
                Vec3 d = _machine.GameEntity.GetGlobalFrame().TransformToParent(_latch[i]) - world.origin;
                float len = d.Length;
                world.origin += len > Slack && len > 1e-4f ? d * (Slack / len) : d;
            }
            catch (Exception)
            {
                _grip[i] = false;
            }
        }

        private static void Let()
        {
            _manual = false;
            _over = false;
            _machine = null;
            _point = -1;
            _grip[0] = _grip[1] = false;
        }

        /// <summary>The hand's height in the room (stage metres, up).</summary>
        private static float RoomZ(BvrHandState s) => VrMath.ToBannerlord(s.GripPosition).z;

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
