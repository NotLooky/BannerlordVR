using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using BannerlordVR.Interop;
using BannerlordVR.Patches;
using TaleWorlds.Engine;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;

namespace BannerlordVR.VR
{
    /// <summary>
    /// TEST 473: the War Sails tiller by hand. At the helm (vanilla Use), a grip
    /// within helm_reach_m of the tiller's hand point (the engine's own
    /// "hand_position", where the pilot's hand IK goes) takes it.
    ///
    /// TEST 473b, the user: "moving the hand forward steers right, pulling steers
    /// left", and "the hand gets stuck on the tiller when gripped". The hand's
    /// travel along the SHIP's forward axis from the grab sets the rudder over
    /// +/- helm_full_m, and while held the drawn hand is put on the tiller's
    /// handle (AdjustHand, from VrWeaponHands) - it rides the tiller as the rudder
    /// swings, wherever the controller goes. HelmPatch writes the rudder into the
    /// ship's input; the rowers and the sail stay the stick's. helm_sign flips it.
    ///
    /// Not inside VrGrab: that stands down while a machine is used (TEST 341),
    /// and the helm exists only then.
    ///
    /// TEST 1581, the owner (11-24): "pulling the stick pushes it, pushing pulls
    /// it", "on waves my hand gets stretched", "make it easier to push and pull".
    /// The 21:45 log: hand at full (-1.00, 0.30 m) while the tiller had swung
    /// 0.079 rad, the other way. The game turns the tiller entity about its up
    /// axis by VisualRudderRotation = the input's angle (rate-limited) PLUS a
    /// water-flow term that rocks with the waves - and the drawn hand was glued
    /// to that handle. Now the tiller IS the hand: its angle is the hand's angle
    /// about the tiller's pivot (times helm_gain) from where it was gripped, drawn
    /// there by HelmPatch, and the rudder input is that angle over the ship's
    /// largest rudder. The direction follows from the geometry - no sign to
    /// guess. The drawn hand stays on the handle unless that is more than
    /// helm_slack_m from the real hand (the deck rolling under an upright body).
    ///
    /// TEST 1585, the 22:30 run: the handle drifted 0.3-0.5 m from the hand while
    /// the hand "turned" a few degrees - the view kept its WORLD heading while the
    /// ship turned under it, so the tiller swung away and the ship's own turn fed
    /// the hand's angle (hard to steer). At the helm the view now turns with the
    /// ship's yaw (helm_turn_with_ship). Both hands may hold the tiller: each
    /// holds the point of the bar it closed on (pivot to handle), the tiller
    /// follows their mean turn, and they are fists (VrFingers).
    ///
    /// TEST 1589, the 22:43 run + photos: the body never slid on the deck (0.01 m)
    /// but the drawn hand sat 0.2-0.37 m off the real one - a big wave rolls the
    /// ship on its side and the tiller swings round an upright view ("I can't
    /// grip it"). At the helm the view now ROLLS AND PITCHES with the ship too
    /// (Tilt, folded into VrCameraDriver's anchor about your feet; blended in and
    /// out over 0.5 s; helm_tilt_with_ship 0..1), so the hands ride the deck with
    /// it. A held hand is now fixed on the bar like a weapon in the hand: its
    /// place AND its turn are kept in the tiller's frame from the grab
    /// (helm_slack_m 0.40 caps only a far reach).
    ///
    /// TEST 1590, the owner: the full tilt (up to 14 deg in the 22:56 run) is not
    /// motion-sickness friendly - "move the body slightly". helm_tilt_with_ship
    /// 1 -> 0.35, and the deck's up is smoothed over helm_tilt_smooth_s 0.4 so the
    /// view follows the swell, not each wave's jolt.
    /// </summary>
    internal static class VrHelm
    {
        private static readonly bool On = VrConfig.Bool("helm_hand", true);
        private static readonly bool Probe = VrConfig.Bool("helm_probe", true);
        private static readonly float Reach = VrConfig.Float("helm_reach_m", 0.35f);
        private static readonly float Gain = Math.Max(0.5f, VrConfig.Float("helm_gain", 1.5f));
        private static readonly float Slack = Math.Max(0f, VrConfig.Float("helm_slack_m", 0.40f));
        private static readonly bool TurnWithShip = VrConfig.Bool("helm_turn_with_ship", true);
        private static readonly float TiltK = Math.Max(0f, Math.Min(1f, VrConfig.Float("helm_tilt_with_ship", 1f)));   // 2026-11-26 owner: 1:1 with the ship
        private const float TiltBlendS = 0.5f;
        private static readonly float TiltSmoothS = Math.Max(0f, VrConfig.Float("helm_tilt_smooth_s", 0.15f));   // owner: slight, under the old 0.4
        private static float _tiltDt;
        private static Vec3 _shipUp = Vec3.Up;
        private static float _tiltBlend;
        private static long _tiltAt;
        private static float _tiltWorst;
        private const float DefaultRudderMax = 0.35f;    // ~20 deg; War Sails ships are 17-60 deg

        /// <summary>TEST 1580: 0 = the player starts away from the helm, hands empty.</summary>
        private static readonly bool SpawnAtHelm = VrConfig.Bool("ship_spawn_at_helm", false);
        private static Agent _spawnPilot;
        private static UsableMachine _spawnHelm;
        private static long _spawnLeaveAt;

        private const float Down = 0.7f;
        private const float Up = 0.4f;

        private static readonly bool[] _down = new bool[2];
        private static readonly bool[] _holds = new bool[2];
        private static readonly float[] _grabAngle = new float[2];   // each hand's angle about the pivot at the (re)base
        private static readonly Vec3[] _barLocal = new Vec3[2];      // the bar point each hand holds (tiller space)
        private static readonly MatrixFrame[] _gripLocal = new MatrixFrame[2];   // TEST 1589: the hand's whole frame, tiller space
        private static Vec3 _barA, _barB;                                     // TEST 1640: the bar's centre line (tiller space)
        private static readonly float BarFitM = VrConfig.Float("helm_bar_fit_m", 0.15f);
        // TEST 1641: the animated hands at the helm (the game's own grip), read before any write.
        private static readonly MatrixFrame[] _anim = new MatrixFrame[2];
        private static readonly bool[] _haveAnim = new bool[2];
        private static readonly float AnimReachM = VrConfig.Float("helm_anim_grip_m", 0.6f);

        /// <summary>TEST 1641: from VrWeaponHands before anything is written - at the
        /// helm, each hand bone where the pilot animation put it.</summary>
        internal static void Learn(GameEntity entity, Skeleton skeleton, VrHandSlot main, VrHandSlot off)
        {
            _haveAnim[0] = _haveAnim[1] = false;
            if (_broken || !Piloting || entity == null || skeleton == null)
                return;
            MatrixFrame agentGlobal = entity.GetGlobalFrame();
            foreach (VrHandSlot slot in new[] { main, off })
            {
                if (!slot.Valid)
                    continue;
                int i = (int)slot.Controller;
                _anim[i] = agentGlobal.TransformToParent(skeleton.SafeGetBoneEntitialFrameWithIndex(slot.Bone));
                _haveAnim[i] = true;
            }
        }
        private static readonly bool[] _haveGrip = new bool[2];
        private static GameEntity _handle;
        private static GameEntity _tiller;
        private static MatrixFrame _tillerRest;
        private static float _grabTiller;    // the tiller's angle at the (re)base
        private static float _shipYaw;
        private static bool _haveShipYaw;
        private static float _turned;
        private static Vec3 _agentLocal;
        private static float _agentDrift;
        private static float _angle;         // the tiller's angle now (rad, + = s toward f)
        private static float _rudderMax = DefaultRudderMax;
        private static float _f;
        private static float _worstStretch;
        private static long _logAt;
        private static bool _broken;

        internal static bool Held => _holds[0] || _holds[1];

        /// <summary>The tutorial's glow: the tiller of the helm you are at, or of the
        /// nearest helm (within 8 m) while you are not; none while held.</summary>
        internal static GameEntity Tiller => Held ? null : _glowTiller;
        private static GameEntity _glowTiller;

        /// <summary>TEST 1600: a grip on a tiller away from the helm asked to use it;
        /// until then (or 1 s) the presses stay fresh, so the first tick at the helm
        /// takes the tiller with that hand.</summary>
        private static long _takeUntil;
        private static readonly List<UsableMachine> _helms = new List<UsableMachine>();
        private static Mission _helmsMission;
        private static long _helmsAt;

        /// <summary>TEST 1008: the player is at a ship's helm (vanilla Use).</summary>
        internal static bool Piloting
        {
            get
            {
                Agent agent = Mission.Current?.MainAgent;
                return agent != null && HelmPatch.Machine is UsableMachine um && um.PilotAgent == agent;
            }
        }

        /// <summary>The hand's rudder, -1..1, linear in the tiller's angle.</summary>
        internal static float Fraction => _f;

        /// <summary>TEST 1581: the angle HelmPatch draws the held tiller at.</summary>
        internal static float TillerAngle => _angle;

        /// <summary>TEST 1580: from HelmPatch, when a ship's spawn put the player at
        /// its helm. They step off it a moment later (the spawn finishes first).</summary>
        internal static void LeaveAfterSpawn(Agent pilot, UsableMachine helm)
        {
            if (SpawnAtHelm)
                return;
            _spawnPilot = pilot;
            _spawnHelm = helm;
            _spawnLeaveAt = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 3;
        }

        private static void SpawnLeave()
        {
            if (_spawnHelm == null || Stopwatch.GetTimestamp() < _spawnLeaveAt)
                return;

            Agent agent = _spawnPilot;
            UsableMachine helm = _spawnHelm;
            _spawnPilot = null;
            _spawnHelm = null;
            if (agent == null || !agent.IsActive() || helm.PilotStandingPoint == null
                || !ReferenceEquals(agent.CurrentlyUsedGameObject, helm.PilotStandingPoint))
                return;

            agent.StopUsingGameObject(true, Agent.StopUsingGameObjectFlags.AutoAttachAfterStoppingUsingGameObject
                                            | Agent.StopUsingGameObjectFlags.DoNotWieldWeaponAfterStoppingUsingGameObject);
            VrHolster.BareAgain();
            VrLog.Info("TEST 1580 helm: the ship's spawn put you at the helm - stepped off it, hands empty "
                       + "(ship_spawn_at_helm 0; Use or grip the tiller to steer).");
        }

        /// <summary>Whether this controller holds the tiller - its grip is then
        /// never the game's Attack (VrHolster.TriggerKeyAllowed).</summary>
        internal static bool Holds(bool left) => _holds[left ? (int)VrHand.Left : (int)VrHand.Right];

        /// <summary>The rudder input for a hand fraction: the engine squares it
        /// (Sign(r) * r^2), so the root keeps the hand linear. Pure.</summary>
        internal static float RudderFor(float f) => Math.Sign(f) * (float)Math.Sqrt(Math.Min(1f, Math.Abs(f)));

        /// <summary>
        /// TEST 1009: the ship's ballista, aimed from the helm. With the helm's
        /// ballista mode on (left trigger, vanilla ToggleRangedWeaponOrderMode ->
        /// SetPlayerForceUse), a ray is cast into the world (stopped at the sea, as
        /// the pre-battle laser is) and its end goes to RangedSiegeWeapon.AimAtTarget,
        /// the AI's own ballistic aim. The stick aim (HandleUserAiming) stands down
        /// meanwhile (SiegeAimPatch).
        ///
        /// TEST 1010: "make it a red laser from the hand" - the ray is the RIGHT
        /// hand's (the one that fires), smoothed, and drawn as a red beam in the
        /// scene (VrMapStereo's beam) only while the ballista mode is on.
        /// </summary>
        private static readonly bool HeadAimOn = VrConfig.Bool("helm_ballista_head_aim", true);
        private static readonly float HeadAimRangeM = VrConfig.Float("helm_ballista_range_m", 400f);
        private static readonly float LaserSmoothS = Math.Max(0f, VrConfig.Float("helm_ballista_laser_smooth_s", 0.06f));
        private static object _aimMachine;
        private static RangedSiegeWeapon _shipWeapon;
        private static long _aimLogAt;
        private static long _aimStamp;
        private static Vec3 _aimDir;
        private static GameEntity _beam;
        private static UIntPtr _beamScene;

        /// <summary>The helm's ship ballista while the laser aims it this frame.</summary>
        internal static RangedSiegeWeapon HeadAimed { get; private set; }

        private static void HeadAim()
        {
            HeadAimed = null;
            if (!LaserAim())
            {
                _aimDir = Vec3.Zero;
                try { _beam?.SetVisibilityExcludeParents(false); }
                catch { _beam = null; }   // the scene went with its mission
            }
        }

        private static bool LaserAim()
        {
            object machine = HelmPatch.Machine;
            if (!HeadAimOn || !Piloting || !VrCameraDriver.HasPose || !(machine is UsableMachine um))
                return false;

            // The ship's ballista, found the way MissionShipControlView finds it.
            if (!ReferenceEquals(machine, _aimMachine))
            {
                _aimMachine = machine;
                _shipWeapon = um.GameEntity.Root.GetFirstScriptInFamilyDescending<RangedSiegeWeapon>();
            }
            RangedSiegeWeapon weapon = _shipWeapon;
            Mission mission = Mission.Current;
            if (weapon == null || !weapon.PlayerForceUse || weapon.IsDestroyed || mission?.Scene == null
                || NativeMethods.bvr_get_input_state(out BvrInputState input) != (int)BvrStatus.Ok
                || input.Right.IsActive == 0)
                return false;

            MatrixFrame hand = VrCameraDriver.StageToWorld(input.Right.AimOrientation, input.Right.AimPosition);
            long now = Stopwatch.GetTimestamp();
            float dt = _aimStamp == 0L ? 0f : Math.Min(0.1f, (float)((now - _aimStamp) / (double)Stopwatch.Frequency));
            _aimStamp = now;
            Vec3 raw = hand.rotation.f.NormalizedCopy();
            _aimDir = _aimDir.LengthSquared < 0.5f || LaserSmoothS <= 0f
                ? raw
                : (_aimDir + (raw - _aimDir) * (1f - (float)Math.Exp(-dt / LaserSmoothS))).NormalizedCopy();
            Vec3 dir = _aimDir;
            Vec3 from = hand.origin;

            float range = Math.Max(20f, HeadAimRangeM);
            float dist = range;
            // Our own ship's mast, sail and rails are pointed through: a hit on them
            // casts on from just past it.
            UIntPtr own = um.GameEntity.Root.Pointer;
            float start = 0f;
            for (int i = 0; i < 4; i++)
            {
                Vec3 a = from + dir * start;
                if (!mission.Scene.RayCastForClosestEntityOrTerrain(a, from + dir * range, out float hit,
                                                                    out WeakGameEntity e, 0.05f))
                    break;
                if (!e.IsValid || e.Root.Pointer != own)
                {
                    dist = start + hit;
                    break;
                }
                start += hit + 0.1f;
            }
            if (VrLaser.WaterDistance(mission, from, dir, out float sea) && sea < dist)
                dist = sea;

            HeadAimed = weapon;
            bool reached = weapon.AimAtTarget(from + dir * dist);
            DrawBeam(mission.Scene, from, dir, dist);

            if (Probe && now >= _aimLogAt)
            {
                _aimLogAt = now + 2 * Stopwatch.Frequency;
                VrLog.Info(string.Format(CultureInfo.InvariantCulture,
                    "TEST 1010 helm ballista: hand laser at {0:F0} m{1} -> '{2}' {3}.", dist,
                    dist < range ? "" : " (nothing hit, the far end)", weapon.GameEntity.Name,
                    reached ? "on target" : "turning"));
            }
            return true;
        }

        private static void DrawBeam(Scene scene, Vec3 from, Vec3 dir, float length)
        {
            if (_beam == null || _beamScene != scene.Pointer)
            {
                _beam = VrMapStereo.CreateBeam(scene);
                _beamScene = scene.Pointer;
            }

            const float Width = 0.006f;
            Vec3 side = Vec3.CrossProduct(dir, Vec3.Up);
            side = side.LengthSquared < 1e-6f ? Vec3.Side : side.NormalizedCopy();
            Vec3 up = Vec3.CrossProduct(side, dir).NormalizedCopy();

            MatrixFrame frame = MatrixFrame.Identity;
            frame.origin = from;
            frame.rotation.s = side * Width;
            frame.rotation.f = dir * Math.Max(length, 1e-3f);
            frame.rotation.u = up * Width;
            _beam.SetGlobalFrame(in frame, true);
            _beam.SetVisibilityExcludeParents(true);
        }

        internal static void Tick()
        {
            try
            {
                HeadAim();
            }
            catch (Exception ex)
            {
                HeadAimed = null;
                VrLog.Error("TEST 1010: laser-aiming the ship's ballista failed this tick.", ex);
            }

            try
            {
                SpawnLeave();
            }
            catch (Exception ex)
            {
                _spawnHelm = null;
                VrLog.Error("TEST 1580: stepping off the helm after the spawn failed.", ex);
            }

            if (!On || _broken)
                return;

            try
            {
                if (NativeMethods.bvr_get_input_state(out BvrInputState input, battleGrip: true) != (int)BvrStatus.Ok)
                    return;

                Agent agent = Mission.Current?.MainAgent;
                object machine = HelmPatch.Machine;
                bool piloting = agent != null && machine is UsableMachine um && um.PilotAgent == agent;
                Blend(piloting);
                if (!piloting || VrWeaponHands.Paused())
                {
                    if (!piloting)
                    {
                        Let(null);
                        _haveShipYaw = false;
                        _glowTiller = agent == null ? null : Bar(Nearest(agent.Position, 8f, out _));
                        if (Stopwatch.GetTimestamp() < _takeUntil)
                            return;    // the take is on its way: the press stays an edge
                        if (agent != null && agent.IsActive() && !VrWeaponHands.Paused())
                        {
                            Take(agent, VrHand.Left, input.Left);
                            Take(agent, VrHand.Right, input.Right);
                            return;
                        }
                    }
                    Follow(VrHand.Left, input.Left);
                    Follow(VrHand.Right, input.Right);
                    return;
                }
                _takeUntil = 0L;

                object ship = HelmPatch.Ship(machine);
                if (!(ship is ScriptComponentBehavior shipScript))
                    return;

                // TEST 1585: the view turns with the ship, so the deck - and the tiller -
                // stay where they are around you while the ship turns.
                MatrixFrame shipFrame = shipScript.GameEntity.GetGlobalFrame();
                float yaw = (float)Math.Atan2(shipFrame.rotation.f.y, shipFrame.rotation.f.x);
                if (_haveShipYaw && TurnWithShip && VrEngineAim.AnchorMustIgnoreLook)
                {
                    float d = Wrap(yaw - _shipYaw);
                    if (Math.Abs(d) < 0.5f)
                    {
                        VrEngineAim.TurnBody(d);
                        _turned += d;
                    }
                }
                _shipYaw = yaw;
                _haveShipYaw = true;
                // TEST 1590: the swell, not each wave's jolt.
                Vec3 up = shipFrame.rotation.u.NormalizedCopy();
                float k = TiltSmoothS <= 0f ? 1f : 1f - (float)Math.Exp(-_tiltDt / TiltSmoothS);
                _shipUp = (_shipUp + (up - _shipUp) * k).NormalizedCopy();

                float max = HelmPatch.RudderMax(ship);
                if (max > 0.05f && max < 1.6f)
                    _rudderMax = max;

                GameEntity handle = HelmPatch.Handle(machine);
                HelmPatch.Tiller(machine, out GameEntity tiller, out MatrixFrame rest);
                _glowTiller = tiller ?? handle;

                bool changed = Hand(VrHand.Left, input.Left, handle, tiller, rest, ship);
                changed |= Hand(VrHand.Right, input.Right, handle, tiller, rest, ship);
                if (changed)
                    Rebase(input, agent, shipFrame);

                if (!Held)
                    return;

                // The tiller follows the holding hands' mean turn about its pivot.
                float turn = 0f;
                int n = 0;
                for (int i = 0; i < 2; i++)
                {
                    BvrHandState st = i == (int)VrHand.Left ? input.Left : input.Right;
                    if (!_holds[i] || st.IsActive == 0)
                        continue;
                    turn += Wrap(HandAngle(VrWeaponHands.HandPoint((VrHand)i, st)) - _grabAngle[i]);
                    n++;
                }
                if (n > 0)
                    turn /= n;
                _angle = Math.Max(-_rudderMax, Math.Min(_rudderMax, _grabTiller + Gain * turn));
                _f = _angle / _rudderMax;

                _agentDrift = Math.Max(_agentDrift, shipFrame.TransformToLocal(agent.Position).Distance(_agentLocal));
                if (Probe && Stopwatch.GetTimestamp() >= _logAt)
                {
                    _logAt = Stopwatch.GetTimestamp() + Stopwatch.Frequency;
                    VrLog.Info(string.Format(CultureInfo.InvariantCulture,
                        "TEST 1585 helm: {0} hand(s), turned {1:F1} deg about the pivot -> tiller {2:F1} deg of {3:F1} "
                        + "(rudder in {4:F2}), the game's own rudder {5:F1} deg; worst drawn-hand pull {6:F2} m "
                        + "(helm_slack_m {7:F2}); the view turned {8:F1} deg with the ship; the body moved {9:F2} m "
                        + "on the deck since the grab. TEST 1589: the view tilted with the deck up to {10:F1} deg "
                        + "(x{11:F2}).", n, turn * 57.2958f, _angle * 57.2958f, _rudderMax * 57.2958f,
                        RudderFor(_f), HelmPatch.VisualRudder(ship) * 57.2958f, _worstStretch, Slack,
                        _turned * 57.2958f, _agentDrift, _tiltWorst * 57.2958f, TiltK * _tiltBlend));
                    _worstStretch = 0f;
                    _tiltWorst = 0f;
                    _turned = 0f;
                }
            }
            catch (Exception ex)
            {
                Fail(ex);
            }
        }

        private static void Blend(bool piloting)
        {
            long now = Stopwatch.GetTimestamp();
            float dt = _tiltAt == 0L ? 0f : Math.Min(0.1f, (float)((now - _tiltAt) / (double)Stopwatch.Frequency));
            _tiltAt = now;
            _tiltDt = dt;
            _tiltBlend = Math.Max(0f, Math.Min(1f, _tiltBlend + (piloting ? dt : -dt) / TiltBlendS));
        }

        /// <summary>
        /// TEST 1589: from VrCameraDriver, on the view's anchor before the eyes and
        /// hands are built from it - at the helm, the deck's roll and pitch, about
        /// the player's feet. Yaw is TurnBody's (TEST 1585).
        /// </summary>
        internal static MatrixFrame Tilt(MatrixFrame anchor)
        {
            if (TiltK <= 0f || _tiltBlend <= 0f || _broken)
                return anchor;

            Vec3 axis = Vec3.CrossProduct(Vec3.Up, _shipUp);
            float sin = axis.Length;
            if (sin < 1e-5f)
                return anchor;
            float full = (float)Math.Atan2(sin, Vec3.DotProduct(Vec3.Up, _shipUp));
            _tiltWorst = Math.Max(_tiltWorst, full);
            float angle = full * TiltK * _tiltBlend;
            axis *= 1f / sin;

            Agent agent = Mission.Current?.MainAgent;
            Vec3 pivot = agent != null && agent.IsActive() ? agent.Position : anchor.origin;
            anchor.origin = pivot + Rotate(anchor.origin - pivot, axis, angle);
            anchor.rotation.s = Rotate(anchor.rotation.s, axis, angle);
            anchor.rotation.f = Rotate(anchor.rotation.f, axis, angle);
            anchor.rotation.u = Rotate(anchor.rotation.u, axis, angle);
            return anchor;
        }

        /// <summary>v turned by angle about a unit axis (Rodrigues). Pure.</summary>
        internal static Vec3 Rotate(Vec3 v, Vec3 axis, float angle)
        {
            float c = (float)Math.Cos(angle), sn = (float)Math.Sin(angle);
            return v * c + Vec3.CrossProduct(axis, v) * sn + axis * (Vec3.DotProduct(axis, v) * (1f - c));
        }

        /// <summary>The holding hands changed: the tiller carries on from where it
        /// is, each holding hand measured from where it is now.</summary>
        private static void Rebase(BvrInputState input, Agent agent, MatrixFrame shipFrame)
        {
            _grabTiller = _angle;
            for (int i = 0; i < 2; i++)
            {
                BvrHandState st = i == (int)VrHand.Left ? input.Left : input.Right;
                if (_holds[i] && st.IsActive != 0)
                    _grabAngle[i] = HandAngle(VrWeaponHands.HandPoint((VrHand)i, st));
            }
            _agentLocal = shipFrame.TransformToLocal(agent.Position);
            _agentDrift = 0f;
        }

        /// <summary>TEST 1581: the hand's angle about the tiller's pivot, in the
        /// tiller's rest axes (atan2 of f over s - RotateAboutUp's sense).</summary>
        private static float HandAngle(Vec3 world)
        {
            GameEntity parent = _tiller?.Parent;
            Vec3 local = parent == null ? world : parent.GetGlobalFrame().TransformToLocalNonOrthogonal(world);
            return PivotAngle(local, _tillerRest);
        }

        /// <summary>A parent-space point's angle about a frame's up axis, from its
        /// s toward its f. Pure.</summary>
        internal static float PivotAngle(Vec3 local, MatrixFrame rest)
        {
            Vec3 d = local - rest.origin;
            Vec3 s = rest.rotation.s.NormalizedCopy();
            Vec3 f = rest.rotation.f.NormalizedCopy();
            return (float)Math.Atan2(Vec3.DotProduct(d, f), Vec3.DotProduct(d, s));
        }

        /// <summary>An angle into -pi..pi. Pure.</summary>
        internal static float Wrap(float a)
        {
            while (a > Math.PI) a -= 2f * (float)Math.PI;
            while (a < -Math.PI) a += 2f * (float)Math.PI;
            return a;
        }

        /// <summary>One controller on the tiller; true when it took or let go.</summary>
        private static bool Hand(VrHand hand, BvrHandState state, GameEntity handle, GameEntity tiller,
                                 MatrixFrame rest, object ship)
        {
            int i = (int)hand;
            if (state.IsActive == 0)
            {
                Follow(hand, state);
                return false;
            }

            bool pressed = state.Trigger >= (_down[i] ? Up : Down);
            bool edge = pressed && !_down[i];
            bool released = !pressed && _down[i];
            _down[i] = pressed;

            if (released && _holds[i])
            {
                _holds[i] = false;
                Pulse(hand, 0.25f, 0.03f);
                if (!Held)
                    Let(hand);
                else if (Probe)
                    VrLog.Info("TEST 1585 helm: " + hand + " let go - the other hand steers on.");
                return true;
            }

            if (!edge || _holds[i] || handle == null)
                return false;

            Vec3 at = VrWeaponHands.HandPoint(hand, state);
            Vec3 h = handle.GetGlobalFrame().origin;
            float d = BarDistance(at, handle, tiller);
            if (d > Reach)
            {
                if (Probe)
                    VrLog.Info("TEST 473 helm: " + hand + " grip " + d.ToString("F2", CultureInfo.InvariantCulture)
                               + " m from the tiller bar (reach " + Reach.ToString("F2", CultureInfo.InvariantCulture) + ").");
                return false;
            }

            if (!Held)
            {
                _handle = handle;
                _tiller = tiller;
                _tillerRest = rest;
                // Taken again mid-ease: from where it is drawn, not where the game has it.
                float game = HelmPatch.VisualRudder(ship);
                float drawn = Easing(HelmPatch.Machine) ? ReleaseEase(HelmPatch.Machine, game) : game;
                _letMachine = null;
                _angle = tiller == null ? 0f : Math.Max(-_rudderMax, Math.Min(_rudderMax, drawn));
                _f = _angle / _rudderMax;
                FitBar(tiller, h);
            }
            _holds[i] = true;
            _haveGrip[i] = false;     // AdjustHand keeps the hand's frame on the bar from its next draw
            _barLocal[i] = BarPoint(at, tiller);
            Pulse(hand, 0.5f, 0.05f);
            VrLog.Info("TEST 473 helm: " + hand + " took the tiller" + (_holds[1 - i] ? " - both hands on it." : "."));
            return true;
        }

        /// <summary>The bar: from the pivot (the tiller's origin) out past the handle.</summary>
        private static float BarDistance(Vec3 at, GameEntity handle, GameEntity tiller)
        {
            Vec3 h = handle.GetGlobalFrame().origin;
            if (tiller == null)
                return (at - h).Length;
            MatrixFrame t = tiller.GetGlobalFrame();
            Vec3 pivot = t.origin;
            // TEST 1641: the bar is level at the handle's height; the pivot is far under it.
            Vec3 hl = t.TransformToLocalNonOrthogonal(h);
            Vec3 post = t.TransformToParent(new Vec3(0f, 0f, hl.z));
            return Math.Min(VrLadder.SegmentDistance(at, post + (h - post) * 0.2f, post + (h - post) * 1.1f),
                            VrLadder.SegmentDistance(at, pivot + (h - pivot) * 0.3f, pivot + (h - pivot) * 1.15f));
        }

        /// <summary>A helm's tiller (or its handle), or null.</summary>
        private static GameEntity Bar(UsableMachine helm)
        {
            if (helm == null)
                return null;
            HelmPatch.Tiller(helm, out GameEntity tiller, out _);
            return tiller ?? HelmPatch.Handle(helm);
        }

        /// <summary>The helm whose tiller bar is nearest <paramref name="at"/>, within
        /// <paramref name="within"/> m.</summary>
        private static UsableMachine Nearest(Vec3 at, float within, out float distance)
        {
            distance = within;
            UsableMachine best = null;
            Mission mission = Mission.Current;
            if (mission == null)
                return null;

            long now = Stopwatch.GetTimestamp();
            if (!ReferenceEquals(mission, _helmsMission) || now >= _helmsAt)
            {
                _helmsMission = mission;
                _helmsAt = now + 3 * Stopwatch.Frequency;
                _helms.Clear();
                foreach (MissionObject o in mission.ActiveMissionObjects)
                    if (o is UsableMachine um && HelmPatch.IsHelm(um))
                        _helms.Add(um);
            }

            foreach (UsableMachine helm in _helms)
            {
                GameEntity handle = HelmPatch.Handle(helm);
                if (handle == null)
                    continue;
                HelmPatch.Tiller(helm, out GameEntity tiller, out _);
                float d = BarDistance(at, handle, tiller);
                if (d < distance)
                {
                    distance = d;
                    best = helm;
                }
            }
            return best;
        }

        /// <summary>TEST 1600, the owner: "use the tiller by just gripping it, no Y".
        /// Away from the helm, a grip on a tiller's bar takes the helm (vanilla's Use,
        /// vanilla's checks); its press stays fresh, so it holds the tiller as soon
        /// as you are at the helm.</summary>
        private static void Take(Agent agent, VrHand hand, BvrHandState state)
        {
            int i = (int)hand;
            if (state.IsActive == 0)
                return;
            bool pressed = state.Trigger >= (_down[i] ? Up : Down);
            bool edge = pressed && !_down[i];
            _down[i] = pressed;
            Mission mission = Mission.Current;
            if (!edge || agent.IsUsingGameObject || mission == null || !mission.IsMainAgentObjectInteractionEnabled)
                return;

            UsableMachine helm = Nearest(VrWeaponHands.HandPoint(hand, state), Reach, out float d);
            StandingPoint sp = helm?.PilotStandingPoint;
            if (sp == null)
                return;
            if (sp.HasUser || sp.IsDeactivated || sp.IsDisabledForAgent(agent) || !agent.CanUseObject(sp))
            {
                if (Probe)
                    VrLog.Info("TEST 1600 helm: " + hand + " gripped a tiller, but its helm cannot be used now.");
                return;
            }

            agent.HandleStartUsingAction(sp, -1);
            _down[i] = false;
            _takeUntil = Stopwatch.GetTimestamp() + Stopwatch.Frequency;
            Pulse(hand, 0.5f, 0.05f);
            VrLog.Info("TEST 1600 helm: " + hand + " gripped the tiller " + d.ToString("F2", CultureInfo.InvariantCulture)
                       + " m from its bar - at the helm, no Use key.");
        }

        /// <summary>The tiller bar's centre line in the tiller's own (scaled) space: its
        /// mesh box's long axis when the handle lies on it, else pivot to handle as before
        /// (that line can run through air when the pivot sits off the bar's height).</summary>
        private static void FitBar(GameEntity tiller, Vec3 handle)
        {
            if (tiller == null)
                return;
            MatrixFrame t = tiller.GetGlobalFrame();
            Vec3 hl = t.TransformToLocalNonOrthogonal(handle);
            // TEST 1641: the pivot sits ~1.3 m under the handle (log), so pivot-to-handle
            // ran through the air; the bar is level from the post out to the handle.
            Vec3 post = new Vec3(0f, 0f, hl.z);
            _barA = post + (hl - post) * 0.2f;
            _barB = post + (hl - post) * 1.05f;
            string how = "level from the post to the handle";

            BoundingBox box = tiller.GetLocalBoundingBox();
            Vec3 size = box.max - box.min, c = (box.min + box.max) * 0.5f, half;
            if (size.x >= size.y && size.x >= size.z) half = new Vec3(size.x * 0.5f, 0f, 0f);
            else if (size.y >= size.z) half = new Vec3(0f, size.y * 0.5f, 0f);
            else half = new Vec3(0f, 0f, size.z * 0.5f);
            float off = VrLadder.SegmentDistance(hl, c - half, c + half);
            if (half.Length > 0.2f && off < BarFitM)
            {
                _barA = c - half;
                _barB = c + half;
                how = "mesh box long axis";
            }
            VrLog.Info(string.Format(CultureInfo.InvariantCulture,
                "TEST 1640 helm: tiller bar = {0} - box ({1:F2}, {2:F2}, {3:F2}) m, handle {4:F2} m off its axis "
                + "(fits under {5:F2}), handle ({6:F2}, {7:F2}, {8:F2}) from the pivot.",
                how, size.x, size.y, size.z, off, BarFitM, hl.x, hl.y, hl.z));
        }

        /// <summary>The point of the bar nearest the hand, in the tiller's own (scaled)
        /// space, a fist's half-width in from its ends - where that hand is drawn.</summary>
        private static Vec3 BarPoint(Vec3 at, GameEntity tiller)
        {
            if (tiller == null)
                return at;
            Vec3 al = tiller.GetGlobalFrame().TransformToLocalNonOrthogonal(at);
            Vec3 ab = _barB - _barA;
            float len = ab.Length;
            if (len < 1e-4f)
                return _barA;
            float inset = Math.Min(0.05f, len * 0.5f);
            float k = Math.Max(inset, Math.Min(len - inset, Vec3.DotProduct(al - _barA, ab) / len));
            return _barA + ab * (k / len);
        }

        private static void Follow(VrHand hand, BvrHandState state)
        {
            int i = (int)hand;
            _down[i] = state.Trigger >= (_down[i] ? Up : Down);
        }

        // Let go: the tiller eases from the hands' angle onto the game's (HelmPatch).
        private static object _letMachine;
        private static float _letAngle;
        private static long _letAt;
        private static readonly float LetEaseS = Math.Max(0f, VrConfig.Float("helm_release_ease_s", 0.5f));

        /// <summary>The tiller of <paramref name="machine"/> is still easing after a let-go.</summary>
        internal static bool Easing(object machine) =>
            _letMachine != null && ReferenceEquals(machine, _letMachine)
            && Stopwatch.GetTimestamp() - _letAt < (long)(LetEaseS * Stopwatch.Frequency);

        /// <summary>The let-go tiller's angle now: from where the hands left it onto
        /// <paramref name="game"/> (the game's own visual rudder), smoothstep over
        /// helm_release_ease_s. Pure but for the clock.</summary>
        internal static float ReleaseEase(object machine, float game)
        {
            if (!Easing(machine))
            {
                if (ReferenceEquals(machine, _letMachine))
                    _letMachine = null;
                return game;
            }
            float t = (float)((Stopwatch.GetTimestamp() - _letAt) / (double)Stopwatch.Frequency) / LetEaseS;
            float k = t * t * (3f - 2f * t);
            return _letAngle + Wrap(game - _letAngle) * k;
        }

        private static void Let(VrHand? hand)
        {
            if (_handle == null && !Held)
                return;

            if (_tiller != null && LetEaseS > 0f)
            {
                _letMachine = HelmPatch.Machine;
                _letAngle = _angle;
                _letAt = Stopwatch.GetTimestamp();
            }
            _holds[0] = _holds[1] = false;
            _handle = null;
            _tiller = null;
            _f = 0f;
            if (hand != null)
                Pulse(hand.Value, 0.25f, 0.03f);
            if (Probe)
                VrLog.Info("TEST 473 helm: let go" + (hand == null ? " (left the helm)" : "") + ".");
        }

        /// <summary>TEST 473b/1585: from VrWeaponHands, on each hand's target before
        /// the arm solve - a hand on the tiller is drawn on its point of the bar,
        /// never more than helm_slack_m from the real hand.</summary>
        internal static void AdjustHand(VrHand controller, ref MatrixFrame world, MatrixFrame pad)
        {
            int i = (int)controller;
            if (!_holds[i] || _handle == null)
                return;

            try
            {
                Vec3 real = world.origin;
                if (_tiller != null)
                {
                    // TEST 1589: fixed on the bar like a weapon in the hand, kept in the
                    // tiller's frame. TEST 1640: the fist closed AROUND the bar - its
                    // centre on the bar's centre line (read back through the same scaled
                    // frame it was taken in) and the controller's fist axis (forward,
                    // pinky to thumb, as VrTwoHand) turned onto the bar, nearer way along.
                    MatrixFrame raw = _tiller.GetGlobalFrame();
                    MatrixFrame t = raw;
                    t.rotation.Orthonormalize();
                    if (!_haveGrip[i])
                    {
                        // TEST 1641, the owner: "every time I put my hands it gives another
                        // pose and place". The game's own pilot animation holds this tiller
                        // with fists made for it - that pose, every time, if it is on the bar.
                        Vec3 h = _handle.GetGlobalFrame().origin;
                        float animOff = _haveAnim[i] ? (_anim[i].origin - h).Length : -1f;
                        if (_haveAnim[i] && animOff <= AnimReachM)
                        {
                            _gripLocal[i] = t.TransformToLocal(_anim[i]);
                            VrLog.Info(string.Format(CultureInfo.InvariantCulture,
                                "TEST 1641 helm: {0} hand takes the game's own tiller grip, {1:F2} m from the handle.",
                                controller, animOff));
                        }
                        else
                        {
                            Vec3 along = (raw.TransformToParent(_barB) - raw.TransformToParent(_barA)).NormalizedCopy();
                            Vec3 fist = pad.rotation.f.NormalizedCopy();
                            Vec3 dir = Vec3.DotProduct(fist, along) >= 0f ? along : along * -1f;
                            Mat3 rot = VrArmIk.Aim(world.rotation, world.rotation.TransformToLocal(fist), dir);
                            _gripLocal[i] = t.TransformToLocal(new MatrixFrame(rot, raw.TransformToParent(_barLocal[i])));
                            VrLog.Info(string.Format(CultureInfo.InvariantCulture,
                                "TEST 1641 helm: {0} hand on the fitted bar - the game's hand {1} (needs {2:F2} m of the handle).",
                                controller, animOff < 0f ? "was not read" : animOff.ToString("F2", CultureInfo.InvariantCulture) + " m off",
                                AnimReachM));
                        }
                        _haveGrip[i] = true;
                    }
                    world = t.TransformToParent(_gripLocal[i]);
                }
                else
                {
                    world.origin = _handle.GetGlobalFrame().origin;
                }

                // TEST 1641: held, the hand stays ON the bar however far the real one is
                // (the arm reaches as far as it can); the pull is only measured.
                _worstStretch = Math.Max(_worstStretch, (world.origin - real).Length);
            }
            catch (Exception)
            {
                _handle = null;
            }
        }

        internal static void Fail(Exception ex)
        {
            _broken = true;
            _holds[0] = _holds[1] = false;
            _handle = null;
            VrLog.Error("TEST 473: the hand on the helm failed; the helm is vanilla for this session.", ex);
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
    }
}
