using System;
using System.Globalization;
using BannerlordVR.Interop;
using TaleWorlds.Core;
using TaleWorlds.Engine;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;

using MovementControlFlag = TaleWorlds.MountAndBlade.Agent.MovementControlFlag;

namespace BannerlordVR.VR
{
    /// <summary>
    /// TEST 1126-1129: the manual sling.
    ///
    /// 2026-11-05, the user: "sling has no real body, i hear it move and it shot when
    /// i do throw gesture. make sling manual: put the rock [in] the pouch, then swing
    /// or charge the attack by doing circles, and throw." TEST 1122's bone rope never
    /// moved the skinned sling (its 9 bones bn_root..bn_08 read back all at one point,
    /// rest length 0, and our writes "held on 0 of 720 ticks"), and the brown wedge in
    /// the hand was the stone's FLYING look (sling_ammo_flying, 0.62 m) copied off the
    /// engine's loaded-stone child.
    ///
    /// SO THE SLING IS OURS, LIKE THE BOW (TEST 269)
    ///   - Drawn: two cords from the fist and a pouch between them, leather straps
    ///     (VrRope.CreateStrap, the reins' own), on a Verlet chain (VrHeldExtras.StepTree) with
    ///     both ends held in the sling hand - the pouch hangs in a U and swings.
    ///   - Load: the OTHER hand's trigger behind the shoulder (the quiver's zone,
    ///     VrHolster.BackZone) takes a stone from the sling ammo; brought to the
    ///     pouch it drops in.
    ///   - Charge: hold the sling hand's trigger - the release cord - and swing or
    ///     whirl. The pouch is real physics, so circles wind it up.
    ///   - Throw: let go of the trigger. The far cord flies loose and the stone
    ///     leaves along the pouch's own velocity; power is its speed over
    ///     sling_full_mps, the engine's shot (Mission.OnAgentShootMissile, VrBow.Shoot)
    ///     at the sling's missile speed times that power. Too slow to fly
    ///     (sling_min_mps), the stone stays in the pouch.
    ///   - The vanilla attack is masked while a sling is out (Apply), so no gesture
    ///     fires it any more. VrHeldExtras hides the engine's own sling.
    ///
    /// TEST 1129 (2026-11-05, the user: "just hide the sling and say not supported
    /// yet"): sling_manual defaults to 0 - the sling is hidden, its attack masked,
    /// and the chat says so once per wield. sling_manual = 1 is the manual sling.
    /// </summary>
    internal static class VrSling
    {
        internal static readonly bool Enabled = VrConfig.Bool("sling_manual", false);
        private static readonly float CordM = Math.Max(0.15f, VrConfig.Float("sling_cord_m", 0.55f));
        private static readonly float LoadM = VrConfig.Float("sling_load_m", 0.15f);
        /// <summary>Pouch speed for a full-power throw. Tuned in the math tests: a fist
        /// whirled round a 15 cm circle at 2-2.5 turns a second winds the pouch to
        /// 8-10 m/s; a sway stays under sling_min_mps.</summary>
        private static readonly float FullMps = Math.Max(1f, VrConfig.Float("sling_full_mps", 10f));

        /// <summary>The share of the cords' velocity kept per second. VrRope's reins
        /// damping (0.98 a substep, ~3% kept a second) never let a whirl past 2 m/s.</summary>
        private static readonly float KeepPerS = Math.Max(0.01f, Math.Min(1f, VrConfig.Float("sling_damping_keep_per_s", 0.5f)));
        private static readonly float MinMps = VrConfig.Float("sling_min_mps", 3f);
        private static readonly float MinPower = VrConfig.Float("sling_min_power", 0.25f);
        private static readonly float LooseS = VrConfig.Float("sling_loose_s", 0.5f);
        private static readonly float CordW = VrConfig.Float("sling_cord_width_m", 0.010f);
        private static readonly float CordT = VrConfig.Float("sling_cord_thick_m", 0.006f);
        private static readonly float PouchW = VrConfig.Float("sling_pouch_width_m", 0.06f);
        private static readonly bool Probe = VrConfig.Bool("sling_probe", true);

        private const int N = 11;                 // points; the pouch is the middle link
        private const int Mid = N / 2;            // 5: the pouch runs Mid-1 .. Mid
        private const int Substeps = 2;
        private const int Iterations = 12;
        private const float TriggerDown = 0.7f, TriggerUp = 0.4f;
        private const string ReleaseSound = "event:/mission/combat/missile/foley/javelinrelease";

        private enum State { Empty, Held, Loaded }

        private static State _state = State.Empty;
        private static bool _armed;               // the release cord is pinched (trigger held since loading)
        private static bool _slingDown, _loadDown;
        private static float _looseUntil;
        private static float _powerTicked;

        private static readonly Vec3[] _p = new Vec3[N], _prev = new Vec3[N];
        private static readonly bool[] _pin = new bool[N];
        private static bool _started;
        private static Vec3 _pouch, _pouchVel;

        private static Mission _mission;
        private static readonly GameEntity[] _seg = new GameEntity[N - 1];
        private static GameEntity _stone;
        private static string _stoneMesh;
        private static bool _broken, _loggedOn;
        private static readonly float[] _len = new float[N];
        private static readonly sbyte[] Chain = MakeChain();

        private static sbyte[] MakeChain()
        {
            var parent = new sbyte[N];
            for (int i = 0; i < N; i++)
                parent[i] = (sbyte)(i - 1);
            return parent;
        }

        /// <summary>The hand that loads stones while a sling is out; its trigger
        /// behind the shoulder is not a holster (VrHolster, VrGrab).</summary>
        internal static VrHand? LoadController { get; private set; }

        /// <summary>The sling hand: its trigger is the release cord, never a holster.</summary>
        internal static VrHand? SlingController { get; private set; }

        internal static bool Claims(VrHand hand) => LoadController == hand || SlingController == hand;

        private static bool _told;

        public static void Tick()
        {
            if (!Enabled || _broken)
            {
                bool owns = Owns(Mission.Current?.MainAgent);
                if (owns && !_told)
                    InformationManager.DisplayMessage(new InformationMessage("The sling is not supported in VR yet."));
                _told = owns;
                return;
            }

            try
            {
                Mission mission = Mission.Current;
                Agent agent = mission?.MainAgent;
                if (!Owns(agent))
                {
                    Stand("no sling in hand");
                    return;
                }

                if (!VrCameraDriver.HasPose
                    || NativeMethods.bvr_get_input_state(out BvrInputState input) != (int)BvrStatus.Ok)
                {
                    Stand("no pose or input");
                    return;
                }

                Skeleton skeleton = agent.AgentVisuals?.GetSkeleton();
                if (skeleton == null || !VrHandSlots.Resolve(agent, skeleton, out VrHandSlot main, out _))
                {
                    Stand("no hands");
                    return;
                }

                VrHand slingCtl = main.Controller;
                VrHand loadCtl = slingCtl == VrHand.Left ? VrHand.Right : VrHand.Left;
                SlingController = slingCtl;
                LoadController = loadCtl;
                BvrHandState sling = slingCtl == VrHand.Left ? input.Left : input.Right;
                BvrHandState load = loadCtl == VrHand.Left ? input.Left : input.Right;
                if (sling.IsActive == 0)
                {
                    Stand("the sling controller lost tracking");
                    return;
                }

                if (!_loggedOn)
                {
                    _loggedOn = true;
                    VrLog.Info("TEST 1126: manual sling - the " + loadCtl + " trigger behind the shoulder takes a stone, "
                               + "the pouch takes it, the " + slingCtl + " trigger held is the release cord: swing or "
                               + "whirl, let go to throw. sling_manual = 0 gives the sling back to the engine.");
                }

                Build(mission);

                float dt = Math.Max(1f / 240f, Math.Min(1f / 30f, mission.CurrentTime - _lastTime));
                _lastTime = mission.CurrentTime;

                Vec3 hand = VrWeaponHands.HandPoint(slingCtl, sling);
                MatrixFrame grip = VrCameraDriver.StageToHand(sling.GripOrientation, sling.GripPosition);
                Simulate(hand, grip, dt, mission.CurrentTime);

                EquipmentIndex slingSlot = agent.GetPrimaryWieldedItemIndex();
                MissionWeapon weapon = agent.Equipment[slingSlot];
                EquipmentIndex ammoSlot = Ammo(agent, weapon, out int ammo, out ItemObject stoneItem);
                Stone(stoneItem, mission.Scene);

                bool slingPressed = sling.Trigger >= (_slingDown ? TriggerUp : TriggerDown);
                bool slingReleased = _slingDown && !slingPressed;
                _slingDown = slingPressed;

                bool loadPressed = load.IsActive != 0 && load.Trigger >= (_loadDown ? TriggerUp : TriggerDown);
                bool loadEdge = loadPressed && !_loadDown;
                _loadDown = loadPressed;
                Vec3 loadHand = load.IsActive != 0 ? VrWeaponHands.HandPoint(loadCtl, load) : _pouch;

                switch (_state)
                {
                    case State.Empty:
                        if (loadEdge)
                            TryTake(loadHand, ammo, ammoSlot, loadCtl);
                        break;

                    case State.Held:
                        if (!loadPressed)
                        {
                            _state = State.Empty;
                            Log("TEST 1127 put back: the stone was let go before it reached the pouch.");
                        }
                        else if ((loadHand - _pouch).Length <= LoadM)
                        {
                            _state = State.Loaded;
                            _armed = false;
                            _powerTicked = 0f;
                            Pulse(loadCtl, 0.4f, 0.02f);
                            Pulse(slingCtl, 0.3f, 0.02f);
                            Log("TEST 1127 loaded: the stone is in the pouch.");
                        }
                        break;

                    case State.Loaded:
                        // Against the body (TEST 1015's rule): a gallop is not a swing.
                        Vec3 carried = agent.MountAgent != null ? agent.MountAgent.Velocity : agent.Velocity;
                        float speed = (_pouchVel - carried).Length;
                        float power = Math.Min(1f, speed / FullMps);
                        if (slingPressed)
                        {
                            _armed = true;
                            if (power >= _powerTicked + 0.2f)
                            {
                                _powerTicked = power - power % 0.2f;
                                Pulse(slingCtl, 0.1f + 0.4f * power, 0.01f);
                            }
                            else if (power < _powerTicked - 0.2f)
                                _powerTicked = power - power % 0.2f;
                        }
                        else if (slingReleased && _armed)
                        {
                            _looseUntil = mission.CurrentTime + LooseS;
                            if (speed >= MinMps)
                                Fire(mission, agent, slingSlot, ammoSlot, ammo, speed, slingCtl);
                            else
                                Log("TEST 1128 no throw: the pouch moved " + F(speed) + " m/s at the release, under "
                                    + "sling_min_mps " + F(MinMps) + " - the stone stays in.");
                            _armed = false;
                        }
                        break;
                }

                Draw(loadHand);
            }
            catch (Exception ex)
            {
                _broken = true;
                VrLog.Error("TEST 1126: the manual sling failed; the sling goes back to the engine.", ex);
                Hide();
            }
        }

        private static float _lastTime;

        /// <summary>The vanilla attack bits, cleared while the sling is ours (from
        /// CombatControlPatch), so no gesture or trigger starts the engine's throw.</summary>
        public static void Apply(Agent agent)
        {
            if (Owns(agent))
                agent.MovementFlags &= ~MovementControlFlag.AttackMask;
        }

        private static bool Owns(Agent agent)
        {
            if (agent == null || !agent.IsActive() || !agent.CombatActionsEnabled || agent.IsUsingGameObject)
                return false;
            if (!VrSystem.IsActive || !VrMissionPhase.VrDrivesLook || VrMissionPhase.UiMenuOpen || VrMenu.Open)
                return false;
            Mission mission = Mission.Current;
            if (mission == null || mission.Mode == MissionMode.Conversation || mission.Mode == MissionMode.Barter)
                return false;
            WeaponComponentData usage = agent.WieldedWeapon.CurrentUsageItem;
            return usage != null && usage.WeaponClass == WeaponClass.Sling;
        }

        /// <summary>Whether the item is a sling: VrHeldExtras only hides the engine's
        /// (VrSling draws its own, or nothing while unsupported).</summary>
        internal static bool Draws(ItemObject item) =>
            item?.PrimaryWeapon != null && item.PrimaryWeapon.WeaponClass == WeaponClass.Sling;

        /// <summary>The first weapon slot holding the sling's ammo (its AmmoClass),
        /// with the count.</summary>
        private static EquipmentIndex Ammo(Agent agent, MissionWeapon sling, out int count, out ItemObject item)
        {
            count = 0;
            item = null;
            WeaponClass want = sling.CurrentUsageItem?.AmmoClass ?? WeaponClass.SlingStone;
            for (EquipmentIndex s = EquipmentIndex.WeaponItemBeginSlot; s < EquipmentIndex.NumAllWeaponSlots; s++)
            {
                MissionWeapon w = agent.Equipment[s];
                if (!w.IsEmpty && w.CurrentUsageItem != null && w.CurrentUsageItem.WeaponClass == want && w.Amount > 0)
                {
                    count = w.Amount;
                    item = w.Item;
                    return s;
                }
            }
            return EquipmentIndex.None;
        }

        private static void TryTake(Vec3 hand, int ammo, EquipmentIndex ammoSlot, VrHand loadCtl)
        {
            Vec3 local = VrBow.BodyLocal(hand);
            if (!VrHolster.BackZone(local))
            {
                Log("TEST 1127 no stone: the " + loadCtl + " hand at (" + F(local.x) + ", " + F(local.y) + ", "
                    + F(local.z) + ") body-local is not behind the shoulder; " + VrHolster.BackZoneText + ".");
                return;
            }
            if (ammo <= 0 || ammoSlot == EquipmentIndex.None)
            {
                Log("TEST 1127 no stone: no sling ammo left.");
                return;
            }

            _state = State.Held;
            Pulse(loadCtl, 0.3f, 0.012f);
            Log("TEST 1127 stone taken, " + ammo + " left.");
        }

        /// <summary>The engine's own shot from the pouch, along its velocity. The
        /// sling is loaded from the ammo first if it has to be (OnAgentShootMissile
        /// shoots the loaded ammo), and the ammo pays one after - VrBow's rule.</summary>
        private static void Fire(Mission mission, Agent agent, EquipmentIndex slingSlot, EquipmentIndex ammoSlot,
                                 int ammo, float pouchSpeed, VrHand slingCtl)
        {
            if (ammo <= 0 || ammoSlot == EquipmentIndex.None)
            {
                _state = State.Empty;
                Log("TEST 1128 no throw: the ammo ran out.");
                return;
            }

            MissionWeapon sling = agent.Equipment[slingSlot];
            float power = Math.Max(MinPower, Math.Min(1f, pouchSpeed / FullMps));
            float speed = sling.GetModifiedMissileSpeedForCurrentUsage() * power;
            Vec3 dir = _pouchVel.NormalizedCopy();

            if (agent.Equipment[slingSlot].AmmoWeapon.IsEmpty)
                agent.SetReloadAmmoInSlot(slingSlot, ammoSlot, (short)ammo);

            Mat3 rot = Mat3.Identity;
            rot.f = dir;
            rot.Orthonormalize();
            short before = agent.Equipment[ammoSlot].Amount;
            if (!VrBow.Shoot(mission, agent, slingSlot, _pouch, dir * speed, rot))
            {
                Log("TEST 1128 no throw: the engine's shot is not bound.");
                return;
            }
            agent.SetWeaponAmountInSlot(ammoSlot, (short)Math.Max(0, before - 1), false);
            _state = State.Empty;

            VrCombatSound.Play(mission, ReleaseSound, _pouch, agent.Index, -1);
            Pulse(slingCtl, 0.6f + 0.4f * power, 0.03f);
            Log("TEST 1128 throw: the pouch at " + F(pouchSpeed) + " m/s -> power " + F(power) + ", stone at "
                + F(speed) + " m/s, dir (" + F(dir.x) + ", " + F(dir.y) + ", " + F(dir.z) + "), ammo "
                + before + " -> " + agent.Equipment[ammoSlot].Amount + ".");
        }

        /// <summary>
        /// The cords: both ends in the fist (the far end loose for sling_loose_s
        /// after a release), each link CordM*2/(N-1) long, the pouch's velocity
        /// measured at the middle link.
        /// </summary>
        private static void Simulate(Vec3 hand, MatrixFrame grip, float dt, float now)
        {
            float seg = 2f * CordM / (N - 1);
            Vec3 side = grip.rotation.s.NormalizedCopy() * 0.015f;
            bool loose = now < _looseUntil;

            if (!_started || (_p[0] - hand).Length > 2f)
            {
                for (int i = 0; i < N; i++)
                {
                    // Laid out hanging, so the first frames do not whip.
                    float t = i <= Mid ? i : N - 1 - i;
                    _p[i] = _prev[i] = hand + new Vec3(0f, 0f, -seg * t) + (i > Mid ? side : Vec3.Zero);
                }
                _started = true;
                _pouch = (_p[Mid - 1] + _p[Mid]) * 0.5f;
                _pouchVel = Vec3.Zero;
            }

            Vec3 from0 = _p[0], fromN = _p[N - 1];
            Vec3 lastPouch = _pouch;
            float h = dt / Substeps;
            for (int k = 1; k <= Substeps; k++)
            {
                float t = k / (float)Substeps;
                _p[0] = Vec3.Lerp(from0, hand, t);
                _pin[0] = true;
                _pin[N - 1] = !loose;
                if (!loose)
                    _p[N - 1] = Vec3.Lerp(fromN, hand + side, t);
                for (int i = 1; i < N; i++)
                    _len[i] = seg;
                VrHeldExtras.StepTree(_p, _prev, _pin, Chain, _len, new Vec3(0f, 0f, -9.81f), h,
                                      (float)Math.Pow(KeepPerS, h), Iterations);
            }

            _pouch = (_p[Mid - 1] + _p[Mid]) * 0.5f;
            Vec3 v = (_pouch - lastPouch) * (1f / dt);
            _pouchVel = _pouchVel * 0.3f + v * 0.7f;    // a little smoothing against tracking noise
        }

        private static void Build(Mission mission)
        {
            if (ReferenceEquals(_mission, mission) && _seg[0] != null)
                return;

            _mission = mission;
            for (int i = 0; i < _seg.Length; i++)
                _seg[i] = VrRope.CreateStrap(mission.Scene);
            _stone = null;
            _stoneMesh = null;
            _started = false;
        }

        private static void Stone(ItemObject item, Scene scene)
        {
            string mesh = item?.MultiMeshName;
            if (string.IsNullOrEmpty(mesh) || mesh == _stoneMesh)
                return;

            _stone?.Remove(79);
            _stoneMesh = mesh;
            _stone = GameEntity.CreateEmptyDynamic(scene, false);
            MetaMesh meta = MetaMesh.GetCopy(mesh, false, true);
            if (meta != null)
            {
                VrSkinnedWeapon.Opaque(meta);
                _stone.AddMultiMesh(meta, true);
            }
            _stone.SetVisibilityExcludeParents(false);
        }

        private static bool _visible;

        private static void Draw(Vec3 loadHand)
        {
            _visible = true;
            for (int i = 0; i < _seg.Length; i++)
            {
                GameEntity e = _seg[i];
                Vec3 a = _p[i];
                Vec3 dir = _p[i + 1] - a;
                float length = dir.Normalize();
                if (e == null || length < 1e-4f)
                    continue;

                bool pouch = i == Mid - 1;
                VrRope.Axes(dir, out Vec3 across, out Vec3 through);
                float w = pouch ? PouchW : CordW;
                MatrixFrame f = MatrixFrame.Identity;
                f.rotation.s = across * w;
                f.rotation.f = dir * (length + 0.5f * CordW);
                f.rotation.u = through * (pouch ? CordT * 2f : CordT);
                f.origin = a - dir * (0.25f * CordW) - across * (0.5f * w);
                e.SetGlobalFrame(in f, true);
                e.SetVisibilityExcludeParents(true);
            }

            if (_stone == null)
                return;
            bool shown = _state != State.Empty;
            if (shown)
            {
                MatrixFrame f = MatrixFrame.Identity;
                f.origin = _state == State.Held ? loadHand : _pouch;
                _stone.SetGlobalFrame(in f, true);
            }
            _stone.SetVisibilityExcludeParents(shown);
        }

        private static void Hide()
        {
            if (!_visible || !ReferenceEquals(_mission, Mission.Current))
                return;
            _visible = false;
            try
            {
                foreach (GameEntity e in _seg)
                    e?.SetVisibilityExcludeParents(false);
                _stone?.SetVisibilityExcludeParents(false);
            }
            catch (Exception)
            {
            }
        }

        /// <summary>No sling out: nothing drawn, a stone in hand goes back.</summary>
        private static void Stand(string why)
        {
            if (_state != State.Empty && Probe)
                Log("TEST 1127 the stone goes back: " + why + ".");
            _state = State.Empty;
            _armed = false;
            _started = false;
            LoadController = SlingController = null;
            Hide();
        }

        /// <summary>A new mission: the old scene took our entities with it.</summary>
        public static void Forget()
        {
            _mission = null;
            for (int i = 0; i < _seg.Length; i++)
                _seg[i] = null;
            _stone = null;
            _stoneMesh = null;
            _state = State.Empty;
            _started = false;
            _visible = false;
            LoadController = SlingController = null;
        }

        private static void Pulse(VrHand hand, float amplitude, float seconds) =>
            NativeMethods.bvr_trigger_haptic((int)hand, amplitude, seconds);

        private static void Log(string message)
        {
            if (Probe)
                VrLog.Info(message);
        }

        private static string F(float v) => v.ToString("0.00", CultureInfo.InvariantCulture);
    }
}
