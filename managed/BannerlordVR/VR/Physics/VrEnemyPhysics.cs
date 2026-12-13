using System;
using HarmonyLib;
using TaleWorlds.MountAndBlade;
using TaleWorlds.MountAndBlade.View.Screens;

namespace BannerlordVR.VR.Physics
{
    // Blade & Sorcery / Tales of Glory style enemy physics (docs/enemy-physics.md).
    // On by default; enemy_physics = 0 leaves it out entirely. The VR panel's
    // Enemy physics box switches it in game: ticked, the patch classes in this
    // folder are applied (their own Harmony id, never the mod's) and the mission
    // logics added; unticked, everything held is let go, the logics are taken
    // out and every patch is removed, so nothing of the physics runs.
    public static class VrEnemyPhysics
    {
        private const string HarmonyId = "bannerlordvr.enemyphysics";
        private static Harmony _harmony;
        private static bool _nativeTried;
        private static bool Applied => _harmony != null;

        public static void Load()
        {
            if (!EnemyPhysicsSettings.Configured) return;
            PhysicsLog.Initialize();
            PhysicsLog.Info("Enemy physics built in (enemy_physics = 1); BannerlordVR " + typeof(VrSystem).Assembly.GetName().Version);
            Apply(EnemyPhysicsSettings.Active);
            SyncBlock(Applied);
        }

        // With the physics box off, under their own Harmony id: the VR Settings
        // box "Solid enemy weapons" (BladeClash: the pose patch, the blade
        // learner and the parry bounce) and the player's stuck arrows (where
        // they stick). With the physics on, its own set has them all; never
        // patched twice.
        private const string BlockId = "bannerlordvr.enemyblock";
        private static Harmony _block;
        private static int _blockSet;
        private static bool _blockDirty;
        public static int BlockPanelState => !EnemyPhysicsSettings.Configured ? -1 : EnemyPhysicsSettings.WeaponBlocking ? 1 : 0;
        public static void BlockFromPanel(bool on)
        {
            if (!EnemyPhysicsSettings.Configured || on == EnemyPhysicsSettings.WeaponBlocking) return;
            EnemyPhysicsSettings.WeaponBlocking = on;
            VrConfig.Save("enemy_weapon_blocking", on ? "1" : "0");
            _blockDirty = true; // patched at the next application tick, outside the UI's call
            VrLog.Info("VR settings: solid enemy weapons " + (on ? "ON" : "off") + ", saved.");
        }
        private static void SyncBlock(bool physicsOn)
        {
            int want = physicsOn ? 0 : (EnemyPhysicsSettings.WeaponBlocking ? 1 : 0) | (EnemyPhysicsSettings.PlayerArrows ? 2 : 0);
            if (want == _blockSet) return;
            if (_block != null)
            {
                try { _block.UnpatchAll(BlockId); } catch (Exception ex) { PhysicsLog.Error("Removing the physics-off patches failed.", ex); }
                _block = null;
            }
            _blockSet = want;
            if (want == 0) { PhysicsLog.Info("Physics-off patches removed."); return; }
            _block = new Harmony(BlockId);
            var types = new System.Collections.Generic.List<Type>();
            if ((want & 1) != 0) types.AddRange(new[] { typeof(PhysicalBlade.ResolvePatch), typeof(BlockTickPatch), typeof(BladeClash.BouncePatch) });
            if ((want & 2) != 0) types.AddRange(new[] { typeof(StuckMissiles.PlayerStickPatch), typeof(StuckMissiles.ShieldHitPatch) });
            foreach (Type type in types)
            {
                try { _block.CreateClassProcessor(type).Patch(); }
                catch (Exception ex) { PhysicsLog.Error("Physics-off patch " + type.Name + " failed.", ex); }
            }
            PhysicsLog.Info("Physics off: " + ((want & 1) != 0 ? "solid enemy weapons" : "") + ((want & 3) == 3 ? " + " : "")
                + ((want & 2) != 0 ? "the player's stuck arrows" : "") + " patched on their own.");
        }

        // The VR panel's Enemy physics box: -1 hides it (enemy_physics = 0).
        public static int PanelState => !EnemyPhysicsSettings.Configured ? -1 : EnemyPhysicsSettings.Active ? 1 : 0;
        public static void FromPanel(int state)
        {
            if (!EnemyPhysicsSettings.Configured || state < 0 || (state != 0) == EnemyPhysicsSettings.Active) return;
            EnemyPhysicsSettings.Active = state != 0;
            VrConfig.Save("enemy_physics_active", EnemyPhysicsSettings.Active ? "1" : "0");
            Apply(EnemyPhysicsSettings.Active);
            PhysicsLog.Info("VR panel: enemy physics " + (EnemyPhysicsSettings.Active ? "ON" : "off (BannerlordVR's own physical combat)") + ", saved.");
            VrLog.Info("VR panel: enemy physics " + (EnemyPhysicsSettings.Active ? "ON" : "off") + ", saved.");
        }

        // The panel's Vanilla death on swing kills box (greyed while the physics is off).
        public static int SwingPanelState => !EnemyPhysicsSettings.Configured ? -1 : EnemyPhysicsSettings.SwingVanillaDeath ? 1 : 0;
        public static void SwingFromPanel(int state)
        {
            if (!EnemyPhysicsSettings.Configured || state < 0 || (state != 0) == EnemyPhysicsSettings.SwingVanillaDeath) return;
            EnemyPhysicsSettings.SwingVanillaDeath = state != 0;
            VrConfig.Save("enemy_physics_swing_vanilla_death", state != 0 ? "1" : "0");
            VrLog.Info("VR panel: vanilla death on swing kills " + (state != 0 ? "on" : "off") + ", saved.");
        }

        // From OnSubModuleLoad and the panel (OnApplicationTick): never inside
        // a mission's behaviour loop or a patched method.
        private static void Apply(bool on)
        {
            if (on == Applied) return;
            Mission mission = Mission.Current;
            if (on)
            {
                SyncBlock(true);
                // The native bridge (and its engine SHA-256 check) only once
                // the box is first ticked.
                if (!_nativeTried && (EnemyPhysicsSettings.LivingRagdolls || EnemyPhysicsSettings.RuntimeProbe))
                {
                    _nativeTried = true;
                    if (PhysicsInterop.LoadPhysicsNative()) NativeRagdollBridge.Initialize();
                }
                _harmony = new Harmony(HarmonyId);
                int patched = 0;
                foreach (Type type in typeof(VrEnemyPhysics).Assembly.GetTypes())
                {
                    if (type.Namespace != typeof(VrEnemyPhysics).Namespace || type.GetCustomAttributes(typeof(HarmonyPatch), true).Length == 0)
                        continue;
                    try { _harmony.CreateClassProcessor(type).Patch(); patched++; }
                    catch (Exception ex) { PhysicsLog.Error("Enemy physics patch class " + type.Name + " failed; the others still apply.", ex); }
                }
                PhysicsLog.Info("Enemy physics patches applied: " + patched + " class(es), " + PatchedMethods() + " method(s).");
                if (mission != null && !mission.MissionEnded) AddBehaviours(mission);
            }
            else
            {
                if (mission != null)
                {
                    try { EnemyPhysicsRuntime.LetGo(mission); } catch (Exception ex) { PhysicsLog.Error("Letting go of the held bodies failed.", ex); }
                    RemoveBehaviours(mission);
                }
                Forget();
                try { _harmony.UnpatchAll(HarmonyId); } catch (Exception ex) { PhysicsLog.Error("Removing the enemy physics patches failed.", ex); }
                _harmony = null;
                int left = PatchedMethods();
                PhysicsLog.Info("Enemy physics patches removed: " + left + " method(s) still patched (want 0); BannerlordVR's own physical combat.");
                VrLog.Info("Enemy physics off: " + left + " physics-patched method(s) left (want 0).");
                SyncBlock(false);
            }
        }

        // Methods that still carry a patch of the physics' Harmony id.
        private static int PatchedMethods()
        {
            int n = 0;
            try
            {
                foreach (System.Reflection.MethodBase method in Harmony.GetAllPatchedMethods())
                {
                    HarmonyLib.Patches info = Harmony.GetPatchInfo(method);
                    if (info != null && info.Owners.Contains(HarmonyId)) n++;
                }
            }
            catch (Exception) { return -1; }
            return n;
        }

        public static void ApplicationTick()
        {
            if (_blockDirty) { _blockDirty = false; SyncBlock(Applied); }
            if (!Applied) return;
            try { LimbHide.FrameStart(); } catch (Exception) { }
        }

        // A severed limb is folded again after the agents' tick, and checked at
        // the next frame's start (LimbHide).
        public static void AfterAsyncTick()
        {
            if (!Applied) return;
            try { LimbHide.LateTick(); } catch (Exception) { }
            try { WoundDecal.Tick(); } catch (Exception) { }
        }

        public static void MissionBehaviorInitialize(Mission mission)
        {
            if (!Applied) return;
            Forget();
            AddBehaviours(mission);
        }

        // The last mission's bodies, cuts and entities: at a new mission, and when
        // unticked, so a later tick starts clean.
        private static void Forget()
        {
            try { LimbHide.ForgetAll(); } catch (Exception) { }
            try { EnemyPhysicsRuntime.ForgetMission(); } catch (Exception ex) { PhysicsLog.Error("Forgetting the last mission failed.", ex); }
        }

        // Mid-mission too: none of them needs OnBehaviorInitialize or AfterStart.
        private static void AddBehaviours(Mission mission)
        {
            try
            {
                if (EnemyPhysicsSettings.LivingRagdolls || EnemyPhysicsSettings.RuntimeProbe)
                    mission.AddMissionBehavior(new LivingRagdollMissionLogic());
                if (EnemyPhysicsSettings.Bleeding)
                    mission.AddMissionBehavior(new BleedingMissionLogic());
                if (EnemyPhysicsSettings.Sandbox)
                    mission.AddMissionBehavior(new PhysicsSandbox());
                if (EnemyPhysicsSettings.RuntimeProbe && EnemyPhysicsSettings.CadenceProbe)
                    mission.AddMissionBehavior(new PhysicsCadenceProbe());
            }
            catch (Exception ex) { PhysicsLog.Error("Enemy physics behaviours could not be added to this mission.", ex); }
        }

        private static void RemoveBehaviours(Mission mission)
        {
            foreach (MissionBehavior behaviour in mission.MissionBehaviors.ToArray())
            {
                if (!(behaviour is LivingRagdollMissionLogic || behaviour is BleedingMissionLogic ||
                      behaviour is PhysicsSandbox || behaviour is PhysicsCadenceProbe)) continue;
                try { mission.RemoveMissionBehavior(behaviour); }
                catch (Exception ex) { PhysicsLog.Error("Removing " + behaviour.GetType().Name + " failed.", ex); }
            }
        }
    }

    // After MissionTickPatch (same seam, lower priority): this frame's hand
    // poses are already in place.
    [HarmonyPatch(typeof(MissionScreen), "AfterMissionTick", new[] { typeof(Mission), typeof(float) })]
    internal static class PhysicsTickPatch
    {
        public static bool Prepare() => EnemyPhysicsSettings.Configured;
        [HarmonyPostfix]
        [HarmonyPriority(Priority.Low)]
        public static void Postfix(Mission __0, float __1)
        {
            try
            {
                EnemyPhysicsRuntime.Tick(__0, __1);
            }
            catch (Exception ex)
            {
                PhysicsLog.Error("Enemy physics tick failed; resetting.", ex);
                try { EnemyPhysicsRuntime.Reset(); } catch { }
            }
        }
    }

    // Solid enemy weapons without the physics: the shown blade learnt each
    // frame, as the physics tick does (patched by VrEnemyPhysics.SyncBlock,
    // or with the physics' set, where it does nothing).
    [HarmonyPatch(typeof(MissionScreen), "AfterMissionTick", new[] { typeof(Mission), typeof(float) })]
    internal static class BlockTickPatch
    {
        public static bool Prepare() => EnemyPhysicsSettings.Configured;
        [HarmonyPostfix]
        [HarmonyPriority(Priority.Low)]
        public static void Postfix(Mission __0)
        {
            if (EnemyPhysicsSettings.Enabled || !EnemyPhysicsSettings.Clash) return;
            try { BladeClash.LearnHands(__0); }
            catch (Exception ex) { PhysicsLog.Error("Learning the blade for solid enemy weapons failed.", ex); }
            try { ParryRecoil.Tick(); }
            catch (Exception ex) { ParryRecoil.Clear(); PhysicsLog.Error("A parried swing could not recoil.", ex); }
        }
    }

    // One damage system per blade: with the physics owning weapon damage,
    // BannerlordVR's physical strikes are skipped on the bodies it tracks.
    // Switching VrPhysicalCombat off is not enough (VrMelee's instant hits
    // still strike).
    [HarmonyPatch(typeof(VrPhysicalCombat), "Strike")]
    internal static class ReleaseStrikePatch
    {
        public static bool Prepare() => EnemyPhysicsSettings.Configured;
        private static bool _logged;
        [HarmonyPrefix]
        public static bool Prefix(Agent victim)
        {
            if (!EnemyPhysicsSettings.Enabled || !EnemyPhysicsSettings.WeaponDamage) return true;
            // Only the bodies the physics tracks are its own to damage: a
            // horse or camel, or a soldier past the six bodies simulated,
            // took no blow at all from the blade.
            if (victim != null && !EnemyPhysicsRuntime.Tracks(victim)) return true;
            if (!_logged) { _logged = true; PhysicsLog.Info("BannerlordVR physical strikes skipped: the enemy physics owns blade damage."); }
            return false;
        }
    }

    // Blows the physics did not deal never reach an enemy it is holding: a
    // blade inside the body, a grip, or a body in physics mode. Covers the
    // engine attacks VrMelee starts from swing gestures.
    [HarmonyPatch(typeof(Agent), nameof(Agent.RegisterBlow))]
    internal static class ProtectHeldVictimPatch
    {
        public static bool Prepare() => EnemyPhysicsSettings.Configured;
        [HarmonyPrefix]
        public static bool Prefix(Agent __instance, Blow blow)
        {
            if (PhysicalHit.DeliveringOwnBlow || !EnemyPhysicsSettings.Enabled) return true;
            Agent player = Mission.Current?.MainAgent;
            if (player == null || blow.OwnerId != player.Index || !EnemyPhysicsRuntime.Protects(__instance)) return true;
            if (EnemyPhysicsSettings.Trace)
                PhysicsLog.Info("Foreign blow refused on held enemy " + __instance.Index + " (" + blow.InflictedDamage + " damage).");
            return false;
        }
    }

    // While a VR hand closes a fist or draws a blade, its trigger belongs to
    // the physics, not to the game's attack key.
    [HarmonyPatch(typeof(VrHolster), "TriggerKeyAllowed")]
    internal static class TriggerOwnershipPatch
    {
        public static bool Prepare() => EnemyPhysicsSettings.Configured;
        [HarmonyPostfix]
        public static void Postfix(bool left, ref bool __result)
        {
            if (__result && EnemyPhysicsSettings.Enabled && EnemyPhysicsRuntime.OwnsTrigger(left)) __result = false;
        }
    }
}
