using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using BannerlordVR.Interop;
using TaleWorlds.Core;
using TaleWorlds.Engine;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;
using TaleWorlds.MountAndBlade.View;

namespace BannerlordVR.VR
{
    /// <summary>
    /// TEST 371/372. What happens when the hand lets go of what it holds
    /// (VrGrab, grip_hold = 1).
    ///
    /// TEST 371: THE THROW. The runtime's own fused hand velocity, taken into
    /// the world with the body's or the horse's motion, is kept for the last
    /// few hundred ms. The release reads the PEAK of the last throw_window_ms - people
    /// slow down before they open the hand, so the release frame itself
    /// undershoots - and its direction from the samples near that peak. A
    /// throwing weapon (a usage that is ranged AND consumable: javelins,
    /// throwing axes and knives, stones) released faster than throw_min_mps
    /// becomes the engine's own missile, through the same entry point manual
    /// archery shoots with: engine flight, damage, shields, sticking, pickup.
    /// Its speed is the weapon's vanilla speed times how hard the hand threw,
    /// so a full throw is a vanilla throw and the engine scales a soft one's
    /// damage itself. The direction is bent at most throw_assist_deg toward the
    /// enemy whose ballistic line is nearest the hand's - tracking noise is a
    /// degree or two, so a throw at someone lands on them, and a throw that was
    /// not at anyone is left alone.
    ///
    /// TEST 372: EVERYTHING ELSE FLIES AND COMES HOME. A sword, a shield, a
    /// bow, a crossbow - or a throwing weapon let go too slowly to be a throw -
    /// goes to its holster on the engine side at once (VrGrab sheathes it). Only
    /// a copy of what the hand showed flies: thrown with the hand's velocity,
    /// it falls, lands on whatever the ray finds (terrain, a wall, a deck),
    /// lies there drop_rest_s, and glides home. It is ours, so it can never be
    /// lost, picked up by anyone, or despawned; and it does no damage (the
    /// user's choice). Grabbing it on the way catches it back into the hand.
    /// </summary>
    internal static class VrThrow
    {
        private static readonly bool Probe = VrConfig.Bool("throw_probe", true);
        private static readonly float MinMps = VrConfig.Float("throw_min_mps", 2.5f);
        private static readonly float FullMps = Math.Max(0.5f, VrConfig.Float("throw_full_mps", 6.0f));
        private static readonly float MinPower = VrConfig.Float("throw_min_power", 0.35f);
        private static readonly float WindowS = VrConfig.Float("throw_window_ms", 100f) / 1000f;
        private static readonly float SpawnForward = VrConfig.Float("throw_spawn_forward_m", 0.10f);
        private static readonly float AssistDeg = VrConfig.Float("throw_assist_deg", 5f);
        private static readonly float ConeDeg = VrConfig.Float("throw_assist_cone_deg", 15f);
        private static readonly float RangeM = VrConfig.Float("throw_assist_range_m", 60f);
        private static readonly float Gravity = VrConfig.Float("throw_gravity", 9.81f);

        /// <summary>TEST 1052: a weapon caught in the air is held where the hand took it
        /// (TEST 1042) - off: at its own grip. VR panel; saved as catch_keep_spot.</summary>
        internal static bool CatchKeepsSpot = VrConfig.Bool("catch_keep_spot", true);
        private static readonly float RestS = VrConfig.Float("drop_rest_s", 1.0f);
        private static readonly float ReturnMps = Math.Max(0.5f, VrConfig.Float("drop_return_mps", 4f));
        /// <summary>Reach to a weapon in the air (flying or going home); one lying or
        /// planted is a ground pickup and takes grab_reach_m.</summary>
        private static readonly float CatchM = VrConfig.Float("catch_reach_m", 0.30f);
        private static readonly float GroundM = VrConfig.Float("grab_reach_m", 0.65f);
        /// <summary>A caught weapon's glide into the hand, this many times as fast.</summary>
        private static readonly float CatchGlideSpeed = VrConfig.Float("catch_glide_speed", 1.3f);

        private const int History = 32;     // ~0.3 s at 90 Hz; Solve reads only the window
        private const float NearPeak = 0.7f;
        private const float MaxOmega = 15f;
        // TEST 513: the longest a let-go copy falls before it flies home, even in
        // mid-air (6 s was only for "nothing below it"; 0.2 s is a short fall).
        private static readonly float FallS = VrConfig.Float("drop_fall_s", 6f);
        private const float DegToRad = (float)(Math.PI / 180.0);

        private const string ThrowSound = "event:/mission/combat/missile/foley/javelinrelease";

        // Per controller (VrHand), a ring of world velocities and their times.
        private static readonly Vec3[,] _vel = new Vec3[2, History];
        private static readonly Vec3[,] _own = new Vec3[2, History];   // TEST 1015: against the body
        private static readonly float[,] _time = new float[2, History];
        private static readonly int[] _head = new int[2];
        private static readonly int[] _count = new int[2];

        private sealed class Flight
        {
            public EquipmentIndex Slot;
            public string ItemId;
            public GameEntity Entity;
            public readonly List<MetaMesh> Copies = new List<MetaMesh>();
            public MatrixFrame Frame;           // the weapon as seen: its mesh frame, world
            public bool Reversed;               // TEST 1546: planted in the reversed grip
            public Vec3 BladeA, BladeB;         // TEST 1630: the blade line in the hand at the plant
            public Vec3 AxisA, AxisB;           // TEST 1041: its long axis through the mesh origin, mesh space
            public MatrixFrame MeshLocal;       // TEST 1045: the copy's pose frame (entity -> mesh)
            public Vec3? Pull;                  // TEST 1045: a crossbow's cocked string, entity space
            public bool Drawn;                  // TEST 1045: VrDrawnBow draws it (its own copies hidden)
            public Vec3 Velocity;
            public Vec3 Omega;
            public int Phase;                   // 0 flying, 1 resting, 2 going home, 3 planted (TEST 856)
            public float PhaseAt;
            public float StartedAt;
            public MatrixFrame From;
            public float Dur;

            // TEST 856: let go while stuck in the ground - where, along what line, how deep.
            public Vec3 Entry, Axis;
            public float Depth;
            public Mat3 Rotation;               // TEST 862: the hand target's turn as it was left
            public GameEntity Cloth;            // TEST 1123e: the hold's live cloth, flying with it
        }

        /// <summary>TEST 856: a planted weapon stays in the ground until you are
        /// this far from it (m), then flies home.</summary>
        private static readonly float PlantLeaveM = Math.Max(1f, VrConfig.Float("stab_plant_leave_m", 4f));

        private static readonly List<Flight> _flights = new List<Flight>();
        private static readonly GameEntity[] _entity = new GameEntity[4];
        private static Mission _mission;
        private static float _last;
        private static bool _dumpedFirst;
        private static bool _broken;

        /// <summary>One controller's velocity this tick, from VrGrab.</summary>
        internal static void Feed(Agent agent, VrHand hand, BvrHandState state)
        {
            if (state.IsActive == 0)
                return;

            int i = (int)hand;
            Vec3 own = VrCameraDriver.Anchor.rotation.TransformToParent(VrMath.ToBannerlord(state.LinearVelocity))
                       * VrCameraDriver.HandScale;
            Vec3 v = own + Carried(agent, VrWeaponHands.HandPoint(hand, state));

            _head[i] = (_head[i] + 1) % History;
            _vel[i, _head[i]] = v;
            _own[i, _head[i]] = own;
            _time[i, _head[i]] = Now();
            _count[i] = Math.Min(History, _count[i] + 1);
        }

        /// <summary>
        /// The hand let go of <paramref name="slot"/>. A throwing weapon thrown
        /// hard enough becomes a missile; anything else flies as a copy and comes
        /// home. The caller sheathes the slot either way, after this.
        /// <paramref name="seen"/> is the entity frame the weapon is shown at,
        /// when that is not VrSkinnedWeapon's (the crossbow's own placement).
        /// Returns whether it was thrown (TEST 474: a rock that was not is dropped).
        /// </summary>
        internal static bool Release(Agent agent, VrHand hand, EquipmentIndex slot, HandRole role, MatrixFrame? seen)
        {
            if (_broken)
                return false;

            try
            {
                Samples(hand, out float[] times, out Vec3[] vels, out Vec3[] owns);
                int n = times.Length;

                // TEST 856: stuck in the ground, it stays there - planted.
                if (VrWorldCollide.TakePlant(role, out Vec3 entry, out Vec3 axis, out float depth, out Mat3 turn,
                                             out Vec3 bladeA, out Vec3 bladeB))
                {
                    bool reversed = VrSkinnedWeapon.Reversed(role);
                    Flight planted = Toss(agent, slot, role, Vec3.Zero, seen, 0f, false);
                    if (planted != null)
                    {
                        planted.Phase = 3;
                        planted.Entry = entry;
                        planted.Axis = axis;
                        planted.Depth = depth;
                        planted.Rotation = turn;
                        planted.Reversed = reversed;
                        planted.BladeA = bladeA;
                        planted.BladeB = bladeB;
                        VrLog.Info(string.Format(CultureInfo.InvariantCulture,
                            "TEST 856 plant: '{0}' left standing {1:F2} m deep in the ground - grab it to pull it out; "
                            + "walk {2:F0} m away and it flies home.", planted.ItemId, depth, PlantLeaveM));
                    }

                    return false;
                }

                bool solved = Solve(times, vels, n, Now(), WindowS, out float peak, out Vec3 dir);

                // TEST 1015: a throw is the hand's speed against the BODY - at a gallop
                // every let-go is fast in the world, and a dropped javelin was thrown.
                Solve(times, owns, n, Now(), WindowS, out float ownPeak, out _);

                MissionWeapon weapon = agent.Equipment[slot];
                int usage = ThrownUsage(weapon);
                if (solved && ownPeak >= MinMps && usage >= 0 && weapon.Amount > 0
                    && Throw(agent, hand, slot, role, usage, peak, dir, seen))
                    return true;

                Toss(agent, slot, role, solved ? dir * peak : Vec3.Zero, seen, ownPeak, usage >= 0);
            }
            catch (Exception ex)
            {
                _broken = true;
                VrLog.Error("TEST 371: throwing failed; a release now only puts the weapon away.", ex);
            }

            return false;
        }

        /// <summary>This hand's recent velocity samples, oldest first: in the world
        /// (the carried motion included) and against the body.</summary>
        private static void Samples(VrHand hand, out float[] times, out Vec3[] vels, out Vec3[] owns)
        {
            int i = (int)hand;
            int n = _count[i];
            times = new float[n];
            vels = new Vec3[n];
            owns = new Vec3[n];
            for (int k = 0; k < n; k++)
            {
                int at = (_head[i] - n + 1 + k + History) % History;
                times[k] = _time[i, at];
                vels[k] = _vel[i, at];
                owns[k] = _own[i, at];
            }
        }

        /// <summary>TEST 1125: the hand's velocity as it let go, in the world - the
        /// same solve a throw uses; zero when there is too little to solve.</summary>
        internal static Vec3 LetGoVelocity(VrHand hand)
        {
            Samples(hand, out float[] times, out Vec3[] vels, out _);
            return Solve(times, vels, times.Length, Now(), WindowS, out float peak, out Vec3 dir) ? dir * peak : Vec3.Zero;
        }

        /// <summary>
        /// The release solve: the peak speed among the samples no older than
        /// <paramref name="window"/>, and the direction of the samples at or
        /// above NearPeak of it, weighted by their speed (their vector sum).
        /// Pure; the math tests call it.
        /// </summary>
        internal static bool Solve(float[] times, Vec3[] vels, int count, float now, float window,
                                   out float peak, out Vec3 dir)
        {
            peak = 0f;
            dir = Vec3.Zero;
            int best = -1;
            for (int k = 0; k < count; k++)
            {
                if (now - times[k] > window)
                    continue;

                float s = vels[k].Length;
                if (s > peak)
                {
                    peak = s;
                    best = k;
                }
            }

            if (best < 0 || peak < 1e-4f)
                return false;

            Vec3 sum = Vec3.Zero;
            for (int k = 0; k < count; k++)
            {
                if (now - times[k] <= window && vels[k].Length >= NearPeak * peak)
                    sum += vels[k];
            }

            dir = sum.Length > 1e-4f ? sum.NormalizedCopy() : vels[best] * (1f / peak);
            return true;
        }

        /// <summary>
        /// The low-arc launch direction that carries a missile at
        /// <paramref name="speed"/> over <paramref name="delta"/> (z up) under
        /// gravity <paramref name="g"/>. False when it cannot reach, or the target
        /// is straight above or below. Pure; the math tests call it.
        /// </summary>
        internal static bool Ballistic(Vec3 delta, float speed, float g, out Vec3 dir)
        {
            dir = Vec3.Zero;
            float x = (float)Math.Sqrt(delta.x * delta.x + delta.y * delta.y);
            float y = delta.z;
            if (x < 1e-3f || speed <= 0f)
                return false;

            float v2 = speed * speed;
            float disc = v2 * v2 - g * (g * x * x + 2f * y * v2);
            if (disc < 0f)
                return false;

            float tan = (v2 - (float)Math.Sqrt(disc)) / (g * x);
            float cos = 1f / (float)Math.Sqrt(1f + tan * tan);
            dir = new Vec3(delta.x / x * cos, delta.y / x * cos, tan * cos);
            return true;
        }

        /// <summary><paramref name="from"/> turned toward <paramref name="to"/> by
        /// at most <paramref name="maxRad"/> (both unit). Pure; the math tests
        /// call it.</summary>
        internal static Vec3 Bend(Vec3 from, Vec3 to, float maxRad)
        {
            float angle = Angle(from, to);
            if (angle <= maxRad || angle < 1e-5f)
                return to;

            float t = maxRad / angle;
            float sin = (float)Math.Sin(angle);
            return (from * ((float)Math.Sin((1f - t) * angle) / sin) + to * ((float)Math.Sin(t * angle) / sin))
                .NormalizedCopy();
        }

        private static float Angle(Vec3 a, Vec3 b)
        {
            float d = Vec3.DotProduct(a.NormalizedCopy(), b.NormalizedCopy());
            return (float)Math.Acos(Math.Max(-1f, Math.Min(1f, d)));
        }

        private static float Power(float peak) => Math.Max(MinPower, Math.Min(1f, peak / FullMps));

        /// <summary>The usage that flies as a consumable missile, or -1.</summary>
        internal static int ThrownUsage(MissionWeapon weapon)
        {
            if (weapon.IsEmpty)
                return -1;

            for (int k = 0; k < weapon.WeaponsCount; k++)
            {
                WeaponComponentData usage = weapon.GetWeaponComponentDataForUsage(k);
                if (usage != null && usage.IsRangedWeapon && usage.IsConsumable)
                    return k;
            }

            return -1;
        }

        /// <summary>TEST 371b: the throwing weapon becomes the engine's missile.</summary>
        private static bool Throw(Agent agent, VrHand hand, EquipmentIndex slot, HandRole role, int usage,
                                  float peak, Vec3 dir, MatrixFrame? seen)
        {
            Mission mission = Mission.Current;
            if (!HandAt(role, seen, out Vec3 hand3))
                return false;

            // A throwing axe held in its melee usage: the shot reads the agent's
            // own current usage, so it is switched first; the managed copy says
            // whether the engine took it.
            MissionWeapon weapon = agent.Equipment[slot];
            string how = "its thrown usage";
            if (weapon.CurrentUsageIndex != usage)
            {
                agent.SetUsageIndexOfWeaponInSlotAsClient(slot, usage);
                weapon = agent.Equipment[slot];
                how = weapon.CurrentUsageIndex == usage
                    ? "switched to usage " + usage
                    : "usage switch refused - a custom missile of usage " + usage;
            }

            MissionWeapon thrown = weapon;
            thrown.CurrentUsageIndex = usage;
            float baseSpeed = thrown.GetModifiedMissileSpeedForCurrentUsage();
            float power = Power(peak);
            float speed = baseSpeed * power;

            Vec3 at = hand3 + dir * SpawnForward;
            Vec3 aim = Assist(agent, at, dir, speed, out string assist);
            Mat3 rot = Mat3.Identity;
            rot.f = aim;
            rot.Orthonormalize();

            short before = weapon.Amount;
            bool first = Probe && !_dumpedFirst;
            if (first)
                VrLog.Info("TEST 371b first throw, before: slot " + slot + " '" + weapon.Item?.StringId + "' amount "
                           + before + "/" + weapon.MaxAmmo + ", usage " + weapon.CurrentUsageIndex + ".");

            if (weapon.CurrentUsageIndex == usage)
            {
                if (!VrBow.Shoot(mission, agent, slot, at, aim * speed, rot))
                    return false;
            }
            else
            {
                thrown.Amount = 1;
                mission.AddCustomMissile(agent, thrown, at, aim, rot, baseSpeed, speed, false, null);
            }

            agent.SetWeaponAmountInSlot(slot, (short)Math.Max(0, before - 1), false);

            VrCombatSound.Play(mission, ThrowSound, at, agent.Index, -1);
            NativeMethods.bvr_trigger_haptic((int)hand, 0.4f + 0.4f * power, 0.04f);

            if (first)
            {
                _dumpedFirst = true;
                VrLog.Info("TEST 371b first throw, after: amount " + agent.Equipment[slot].Amount
                           + " (must be exactly one less).");
            }

            VrLog.Info(string.Format(CultureInfo.InvariantCulture,
                "TEST 371 throw: '{0}' ({1}) peak {2:F1} m/s, power {3:F2}, speed {4:F1} of {5:F1}, dir ({6:F2}, {7:F2}, "
                + "{8:F2}), assist {9}, amount {10} -> {11}.",
                weapon.Item?.StringId, how, peak, power, speed, baseSpeed, aim.x, aim.y, aim.z, assist, before,
                agent.Equipment[slot].Amount));
            return true;
        }

        /// <summary>The hand's direction, bent toward the enemy whose ballistic
        /// line is nearest it - inside the cone, within range, and by at most
        /// throw_assist_deg.</summary>
        private static Vec3 Assist(Agent agent, Vec3 from, Vec3 dir, float speed, out string text)
        {
            text = "none";
            if (AssistDeg <= 0f)
                return dir;

            float best = ConeDeg * DegToRad;
            Agent target = null;
            Vec3 line = dir;
            foreach (Agent other in Mission.Current.Agents)
            {
                if (other == agent || !other.IsActive() || !other.IsHuman || !other.IsEnemyOf(agent))
                    continue;

                Vec3 delta = other.GetChestGlobalPosition() - from;
                if (delta.Length > RangeM || !Ballistic(delta, speed, Gravity, out Vec3 solved))
                    continue;

                float angle = Angle(dir, solved);
                if (angle < best)
                {
                    best = angle;
                    target = other;
                    line = solved;
                }
            }

            if (target == null)
                return dir;

            Vec3 bent = Bend(dir, line, AssistDeg * DegToRad);
            text = string.Format(CultureInfo.InvariantCulture, "'{0}' {1:F1} deg off, bent {2:F1}",
                                 target.Name, best / DegToRad, Angle(dir, bent) / DegToRad);
            return bent;
        }

        private static bool HandAt(HandRole role, MatrixFrame? seen, out Vec3 at)
        {
            if (seen.HasValue)
            {
                at = seen.Value.origin;
                return true;
            }

            bool ok = VrSkinnedWeapon.TryGetVisual(role, out MatrixFrame world, out _, out _, out _);
            at = world.origin;
            return ok;
        }

        /// <summary>TEST 372: a copy of what the hand showed flies, lands and
        /// comes home; the engine has it in its holster already.</summary>
        private static Flight Toss(Agent agent, EquipmentIndex slot, HandRole role, Vec3 velocity,
                                   MatrixFrame? seen, float peak, bool throwable)
        {
            // Nothing hangs to come home to without the holster view: the
            // engine's own sheathe is the whole release then.
            if (!VrHolsterView.Enabled || (int)slot < 0 || (int)slot >= _entity.Length)
                return null;

            if (!VrSkinnedWeapon.TryGetVisual(role, out MatrixFrame world, out List<MetaMesh> meshes, out _,
                                              out string itemId)
                || meshes == null || meshes.Count == 0)
            {
                // TEST 1617 ("dropping the flail makes it disappear"): a flail is drawn by
                // its chain child alone - no copy to fly, so nothing was seen until it hung
                // at the hip. Its own sheath look (what the holster hangs) flies instead.
                ItemObject item = agent.Equipment[slot].Item;
                if (!VrHeldExtras.DrawsItem((int)role) || !VrSkinnedWeapon.TryPlaced(role, out world)
                    || string.IsNullOrEmpty(item?.HolsterWithWeaponMeshName)
                    || !(item.GetHolsterWithWeaponMeshCopy(false) is MetaMesh look))
                    return null;
                meshes = new List<MetaMesh> { look };
                itemId = item.StringId;
            }

            Mission mission = Mission.Current;
            Scene scene = mission?.Scene;
            if (scene == null)
                return null;

            Live(mission);
            FinishHandoff("tossed again");   // TEST 1635: it shares the slot's entity
            End(slot, "tossed again");
            if (_flights.Count == 0)
                _last = mission.CurrentTime;

            if (_entity[(int)slot] == null)
            {
                _entity[(int)slot] = GameEntity.CreateEmptyDynamic(scene, false);
                _entity[(int)slot].SetVisibilityExcludeParents(false);
            }

            var f = new Flight
            {
                Slot = slot,
                ItemId = agent.Equipment[slot].Item?.StringId,
                Entity = _entity[(int)slot],
                Frame = (seen ?? world).TransformToParent(meshes[0].Frame),
                MeshLocal = meshes[0].Frame,
                Velocity = velocity,
                StartedAt = mission.CurrentTime,
                PhaseAt = mission.CurrentTime,
            };

            // TEST 1123e: the live cloth flies too; its rigid copy stays hidden
            // (kept only for the catch axis below).
            f.Cloth = VrHeldExtras.TakeCloth((int)role, out List<MetaMesh> rigid);

            // Every copy shares the hand's pose frame (VrSkinnedWeapon.AddCopy),
            // so the entity carries the mesh frame and the copies sit at its origin.
            foreach (MetaMesh meta in meshes)
            {
                MetaMesh copy = meta?.CreateCopy();
                if (copy == null)
                    continue;

                copy.Frame = MatrixFrame.Identity;
                bool hidden = f.Cloth != null && rigid.Exists(r => r.Pointer == meta.Pointer);
                for (int m = 0; m < copy.MeshCount && m < 16; m++)
                {
                    Mesh mesh = copy.SafeGetMeshAtIndex(m);
                    if (mesh != null && (hidden || mesh.VisibilityMask == 0))
                        mesh.SetVisibilityMask(hidden ? 0 : (VisibilityMaskFlags)33);
                }

                VrSkinnedWeapon.Opaque(copy);
                f.Entity.AddMultiMesh(copy, true);
                // The add puts the masks back (the restore in VrSkinnedWeapon.Detach sets them twice too).
                if (hidden)
                    copy.SetVisibilityMask(0);
                f.Copies.Add(copy);
            }

            if (VrPhysicalCombat.TryMotion((int)role, out _, out _, out _, out Vec3 omega, out _))
            {
                float w = omega.Length;
                f.Omega = w > MaxOmega ? omega * (MaxOmega / w) : omega;
            }

            // TEST 1041: the long axis of its box, through the mesh origin (the haft).
            if (VrBlade.Bounds(f.Copies, out Vec3 lo, out Vec3 hi))
            {
                Vec3 e = hi - lo;
                int k = e.x >= e.y && e.x >= e.z ? 0 : e.y >= e.z ? 1 : 2;
                f.AxisA = VrBlade.Unit(k) * VrBlade.Comp(lo, k);
                f.AxisB = VrBlade.Unit(k) * VrBlade.Comp(hi, k);
            }

            // TEST 1045: a crossbow keeps its cocked string in flight.
            if (agent.Equipment[slot].CurrentUsageItem?.IsCrossBow == true)
                f.Pull = VrCrossbow.PullInEntity(f.ItemId);

            f.Entity.SetGlobalFrame(in f.Frame, true);
            f.Entity.SetVisibilityExcludeParents(true);
            _flights.Add(f);
            Draw(f);
            VrHolsterView.Away(slot, true);

            VrLog.Info(string.Format(CultureInfo.InvariantCulture,
                "TEST 372 flight: '{0}' let go at {1:F1} m/s{2} - it flies, lands, and glides home to its holster.",
                itemId, peak, throwable && peak < MinMps ? " (a throwing weapon, under throw_min_mps " + MinMps.ToString("F1", CultureInfo.InvariantCulture) + ": dropped, not thrown)" : ""));
            return f;
        }

        /// <summary>From AfterMissionTick, after the holster view: moves every
        /// flight on the mission clock (a pause freezes them).</summary>
        internal static void Tick()
        {
            if (_handoff != null && Stopwatch.GetTimestamp() > _handoffUntil)
                FinishHandoff("not fitted in 0.5 s");
            if (_broken || _flights.Count == 0)
                return;

            try
            {
                Mission mission = Mission.Current;
                if (mission == null || !ReferenceEquals(mission, _mission))
                {
                    Forget();
                    return;
                }

                Agent agent = mission.MainAgent;
                float now = mission.CurrentTime;
                float dt = Math.Max(0f, Math.Min(0.1f, now - _last));
                _last = now;

                for (int k = _flights.Count - 1; k >= 0; k--)
                {
                    Flight f = _flights[k];
                    if (agent == null || !agent.IsActive() || agent.Equipment[f.Slot].Item?.StringId != f.ItemId)
                    {
                        End(f.Slot, "the weapon is no longer carried");
                        continue;
                    }

                    if (agent.GetPrimaryWieldedItemIndex() == f.Slot || agent.GetOffhandWieldedItemIndex() == f.Slot)
                    {
                        End(f.Slot, "drawn again");
                        continue;
                    }

                    if (f.Phase == 0)
                        Fly(mission.Scene, f, now, dt);
                    else if (f.Phase == 1 && now - f.PhaseAt >= RestS)
                        GoHome(f, now);
                    else if (f.Phase == 3 && (agent.Position - f.Frame.origin).Length > PlantLeaveM)
                        GoHome(f, now);   // TEST 856: walked away from it

                    if (f.Phase == 2)
                    {
                        if (!VrHolsterView.TryVisual(f.Slot, out MatrixFrame home))
                        {
                            End(f.Slot, "no holster to go to");
                            continue;
                        }

                        float t = (now - f.PhaseAt) / f.Dur;
                        if (t >= 1f)
                        {
                            End(f.Slot, null);
                            continue;
                        }

                        f.Frame = VrSkinnedWeapon.GlideAt(f.From, home, t);
                    }

                    f.Entity.SetGlobalFrame(in f.Frame, true);
                    f.Cloth?.SetGlobalFrame(in f.Frame, false);
                    Draw(f);
                }
            }
            catch (Exception ex)
            {
                _broken = true;
                VrLog.Error("TEST 372: the weapon flights failed; a release now only puts the weapon away.", ex);
                Forget();
            }
        }

        private static void Fly(Scene scene, Flight f, float now, float dt)
        {
            Vec3 prev = f.Frame.origin;
            f.Velocity.z -= Gravity * dt;
            Vec3 next = prev + f.Velocity * dt;

            // ponytail: ballistic, no bounce or roll - give the entity engine
            // physics (AddPhysics, as Mission.SpawnWeaponAux does) if it should tumble.
            if (scene.RayCastForClosestEntityOrTerrain(prev, next, out float distance, out Vec3 hit, 0.01f,
                                                       BodyFlags.CommonFocusRayCastExcludeFlags))
            {
                f.Frame.origin = hit + new Vec3(0f, 0f, 0.02f);
                f.Phase = 1;
                f.PhaseAt = now;
                if (Probe)
                    VrLog.Info(string.Format(CultureInfo.InvariantCulture,
                        "TEST 372 flight: '{0}' landed after {1:F2} s at ({2:F1}, {3:F1}, {4:F1}).",
                        f.ItemId, now - f.StartedAt, hit.x, hit.y, hit.z));
                return;
            }

            f.Frame.origin = next;
            float w = f.Omega.Length;
            if (w > 1e-3f)
            {
                Vec3 axis = f.Omega * (1f / w);
                f.Frame.rotation.s = Turn(f.Frame.rotation.s, axis, w * dt);
                f.Frame.rotation.f = Turn(f.Frame.rotation.f, axis, w * dt);
                f.Frame.rotation.u = Turn(f.Frame.rotation.u, axis, w * dt);
            }

            // Nothing below it (off a wall, into the sea), or drop_fall_s up: home.
            if (now - f.StartedAt > FallS)
                GoHome(f, now);
        }

        private static void GoHome(Flight f, float now)
        {
            f.Phase = 2;
            f.PhaseAt = now;
            f.From = f.Frame;
            float d = VrHolsterView.TryVisual(f.Slot, out MatrixFrame home) ? (home.origin - f.Frame.origin).Length : 1f;
            f.Dur = Math.Max(0.25f, d / ReturnMps);
        }

        /// <summary>Rodrigues: <paramref name="v"/> turned about the unit
        /// <paramref name="axis"/> by <paramref name="angle"/>.</summary>
        private static Vec3 Turn(Vec3 v, Vec3 axis, float angle)
        {
            float c = (float)Math.Cos(angle), s = (float)Math.Sin(angle);
            return v * c + Vec3.CrossProduct(axis, v) * s + axis * (Vec3.DotProduct(axis, v) * (1f - c));
        }

        /// <summary>A grip press within reach of a flying, resting or homing
        /// weapon catches it back into the hand that holds it.</summary>
        internal static bool TryCatch(Agent agent, VrHand hand, Vec3 at)
        {
            if (_broken || _flights.Count == 0 || !ReferenceEquals(Mission.Current, _mission))
                return false;

            Flight best = null;
            float bestD = float.MaxValue;
            foreach (Flight f in _flights)
            {
                // TEST 1041: anywhere along it, not only near its grip.
                float d = ToSegment(at, f.Frame.TransformToParent(f.AxisA), f.Frame.TransformToParent(f.AxisB));
                bool inAir = f.Phase == 0 || f.Phase == 2;
                if (d < (inAir ? CatchM : GroundM) && d < bestD)
                {
                    bestD = d;
                    best = f;
                }
            }

            if (best == null)
                return false;

            HandRole role = VrGrab.RoleFor(agent.Equipment[best.Slot].Item);
            VrHand wanted = VrHandSlots.Take(agent, role, hand);
            if (wanted != hand)
            {
                NativeMethods.bvr_trigger_haptic((int)hand, 0.3f, 0.03f);
                return true;    // the press was at it; not a ground pickup either
            }

            MatrixFrame seen = best.Frame;
            EquipmentIndex slot = best.Slot;
            bool planted = best.Phase == 3;
            // TEST 1123f: the moving cloth goes back to the hand, not away.
            if (best.Cloth != null)
            {
                VrHeldExtras.ReturnCloth(best.Cloth, best.ItemId);
                best.Cloth = null;
            }
            if (planted)
            {
                _flights.Remove(best);
                StartHandoff(best, role, VrGrab.EntityRole(agent.Equipment[slot].Item));   // TEST 1635
            }
            else
            {
                End(slot, null);
            }

            // TEST 856: a planted one is taken where it stands - still in the
            // ground, to be pulled out - not glided up into the hand.
            if (planted)
            {
                // TEST 1546: the plant's side and stuck pose when the hand closes the
                // way it planted. TEST 1630: a hand turned over takes the other grip
                // (judged from the plant's hand-local blade, not the drawn frames -
                // those misjudged in 1542/1552), the stuck turn rebuilt from that grip.
                float cos = VrWorldCollide.PlantGripCos(role, best.Rotation, best.BladeA, best.BladeB);
                bool same = cos >= 0f;
                bool reversed = same ? best.Reversed : !best.Reversed;
                VrWorldCollide.Restick(role, best.Entry, best.Axis, best.Depth, best.Rotation, same, best.Frame);
                VrSkinnedWeapon.HoldSide(VrGrab.EntityRole(agent.Equipment[slot].Item), reversed);
                VrLog.Info(string.Format(CultureInfo.InvariantCulture,
                    "TEST 1630: planted '{0}' (planted {1}) taken back {2} - {3} (cos {4:F2}).", best.ItemId,
                    best.Reversed ? "reversed" : "plain", reversed ? "reversed" : "plain",
                    same ? "the plant's grip" : "hand turned over, the other grip", cos));
            }
            else
            {
                VrSkinnedWeapon.Glide(VrGrab.EntityRole(agent.Equipment[slot].Item), seen, CatchGlideSpeed);
                VrSkinnedWeapon.GrabbedAt(VrGrab.EntityRole(agent.Equipment[slot].Item), seen);   // TEST 1500
                if (CatchKeepsSpot)
                    VrSkinnedWeapon.CatchAt(VrGrab.EntityRole(agent.Equipment[slot].Item), seen, best.AxisA, best.AxisB);
            }
            agent.TryToWieldWeaponInSlot(slot, Agent.WeaponWieldActionType.Instant, false);
            NativeMethods.bvr_trigger_haptic((int)hand, 0.6f, 0.06f);
            VrLog.Info("TEST 372 catch: " + hand + " caught '" + agent.Equipment[slot].Item?.StringId + "' "
                       + bestD.ToString("F2", CultureInfo.InvariantCulture) + " m from the hand.");
            return true;
        }

        /// <summary>TEST 1045: a crossbow flight drawn by VrDrawnBow - its prod and its
        /// string as cocked - with the flight's own copy (the model's straight baked
        /// string) hidden; any other flight shows its copy.</summary>
        private static void Draw(Flight f)
        {
            if (f.Pull == null && !f.Drawn)
                return;

            MatrixFrame entity = f.Frame.TransformToParent(f.MeshLocal.TransformToLocalNonOrthogonal(MatrixFrame.Identity));
            bool drawn = f.Pull != null && VrDrawnBow.Fly(entity, f.ItemId, entity.TransformToParent(f.Pull.Value));
            if (drawn != f.Drawn)
            {
                f.Drawn = drawn;
                f.Entity.SetVisibilityExcludeParents(!drawn);
            }
        }

        private static float ToSegment(Vec3 p, Vec3 a, Vec3 b)
        {
            Vec3 ab = b - a;
            float ll = ab.LengthSquared;
            float t = ll < 1e-8f ? 0f : Math.Max(0f, Math.Min(1f, Vec3.DotProduct(p - a, ab) / ll));
            return (a + ab * t - p).Length;
        }

        private static void End(EquipmentIndex slot, string why)
        {
            for (int k = _flights.Count - 1; k >= 0; k--)
            {
                Flight f = _flights[k];
                if (f.Slot != slot)
                    continue;

                _flights.RemoveAt(k);
                Drop(f, why);
            }
        }

        private static void Drop(Flight f, string why)
        {
            if (f.Drawn)
                VrDrawnBow.Land(f.ItemId);
            if (ReferenceEquals(Mission.Current, _mission))
            {
                foreach (MetaMesh copy in f.Copies)
                    f.Entity.RemoveMultiMesh(copy);
                f.Entity.SetVisibilityExcludeParents(false);
                f.Cloth?.Remove(79);
            }

            VrHolsterView.Away(f.Slot, false);
            if (why != null && Probe)
                VrLog.Info("TEST 372 flight: '" + f.ItemId + "' ended - " + why + ".");
        }

        // TEST 1635: a planted weapon taken back stays drawn as it stands, and the hand's
        // copy stays hidden, until VrWorldCollide has fitted the hand to it (Fitted) - then
        // the two swap in one frame, at the same pose. Before, the planted one went at the
        // grab and the hand's copy showed a tick or two in the free grip ("changes copies").
        private static Flight _handoff;
        private static HandRole _handoffRole, _handoffShown;
        private static long _handoffUntil;

        private static void StartHandoff(Flight f, HandRole collideRole, HandRole shownRole)
        {
            FinishHandoff("another taken");
            _handoff = f;
            _handoffRole = collideRole;
            _handoffShown = shownRole;
            _handoffUntil = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 2;
            VrSkinnedWeapon.HideHeld(shownRole, true);
        }

        private static void FinishHandoff(string why)
        {
            Flight f = _handoff;
            if (f == null)
                return;
            _handoff = null;
            Drop(f, null);
            VrSkinnedWeapon.HideHeld(_handoffShown, false);
            if (Probe)
                VrLog.Info("TEST 1635: planted '" + f.ItemId + "' handed to the hand - " + why + ".");
        }

        /// <summary>TEST 1635: this role's hand is fitted to the planted weapon it took - its
        /// copy is drawn there from this frame on, so the planted one goes.</summary>
        internal static void Fitted(HandRole role)
        {
            if (_handoff != null && _handoffRole == role)
                FinishHandoff("fitted");
        }

        /// <summary>The flights belong to this mission; a new one starts clean.</summary>
        private static void Live(Mission mission)
        {
            if (ReferenceEquals(mission, _mission))
                return;

            Forget();
            _mission = mission;
            _last = mission.CurrentTime;
        }

        /// <summary>The mission changed: the entities died with its scene, so
        /// they are dropped untouched (TEST 308).</summary>
        internal static void Forget()
        {
            if (_handoff != null)
            {
                VrSkinnedWeapon.HideHeld(_handoffShown, false);
                _handoff = null;
            }
            foreach (Flight f in _flights)
                VrHolsterView.Away(f.Slot, false);

            _flights.Clear();
            for (int k = 0; k < _entity.Length; k++)
                _entity[k] = null;

            _mission = null;
            _count[0] = _count[1] = 0;
        }

        // Seconds since the class loaded: a float of seconds since boot is too
        // coarse (8 ms after a day) for a 100 ms window.
        private static readonly long _t0 = Stopwatch.GetTimestamp();

        // TEST 1015: the world speed the VR stage gives a point - what actually carries
        // the hands: walking, the horse's gallop and its turns. The agent's Velocity is
        // the locomotion's INTENDED speed: a weapon let go while moving got almost none
        // of it and fell behind ("it flies backward"). Over ~50 ms of anchor samples, so
        // one frame's step does not jitter it; a recentre or a teleport (past 30 m/s)
        // falls back to the agent's (or horse's) own velocity.
        private const int AnchorSamples = 16;
        private const float CarryBaselineS = 0.05f;
        private static readonly MatrixFrame[] _anchors = new MatrixFrame[AnchorSamples];
        private static readonly float[] _anchorAt = new float[AnchorSamples];
        private static int _anchorHead = -1, _anchorCount;

        private static Vec3 Carried(Agent agent, Vec3 at)
        {
            float now = Now();
            if (_anchorHead < 0 || now - _anchorAt[_anchorHead] > 0.002f)   // once a tick, both hands
            {
                if (_anchorHead >= 0 && now - _anchorAt[_anchorHead] > 0.25f)
                    _anchorCount = 0;   // a gap (paused, a menu): not a motion
                _anchorHead = (_anchorHead + 1) % AnchorSamples;
                _anchors[_anchorHead] = VrCameraDriver.Anchor;
                _anchorAt[_anchorHead] = now;
                _anchorCount = Math.Min(AnchorSamples, _anchorCount + 1);
            }

            // The newest sample at least the baseline old, or the oldest kept.
            int from = -1;
            for (int k = 1; k < _anchorCount; k++)
            {
                from = (_anchorHead - k + AnchorSamples) % AnchorSamples;
                if (now - _anchorAt[from] >= CarryBaselineS)
                    break;
            }

            Vec3 fallback = VrPhysicalCombat.Carried(agent);
            float dt = from < 0 ? 0f : now - _anchorAt[from];
            if (dt < 1e-3f)
                return fallback;

            Vec3 v = (_anchors[_anchorHead].TransformToParent(_anchors[from].TransformToLocalNonOrthogonal(at)) - at)
                     * (1f / dt);
            return v.Length > 30f || float.IsNaN(v.x) ? fallback : v;
        }

        private static float Now() => (float)((Stopwatch.GetTimestamp() - _t0) / (double)Stopwatch.Frequency);
    }
}
