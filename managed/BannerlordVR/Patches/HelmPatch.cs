using System;
using System.Reflection;
using BannerlordVR.VR;
using HarmonyLib;
using TaleWorlds.Engine;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;

namespace BannerlordVR.Patches
{
    /// <summary>
    /// TEST 473: the War Sails helm seam. MissionShipControlView.HandleShipControls
    /// builds the player's ShipInputRecord from the raw movement axes and hands it
    /// to PlayerShipController.SetInput; this postfix replaces only its rudder
    /// while VrHelm's hand holds the tiller. Rowers and sail stay the stick's.
    ///
    /// NavalDLC is optional and is not referenced at build time, so everything
    /// goes through reflection, and the patch is laid down at the main menu
    /// (SubModule) - by then every module's assemblies are loaded, which is not
    /// promised at OnSubModuleLoad for a module this one does not depend on.
    /// </summary>
    internal static class HelmPatch
    {
        private static bool _installed;
        private static PropertyInfo _viewMachine;
        private static PropertyInfo _machineShip;
        private static PropertyInfo _machineHandle;
        private static PropertyInfo _shipControlled;
        private static PropertyInfo _shipPlayer;
        private static PropertyInfo _shipVisualRudder;
        private static PropertyInfo _shipVisualRudderPct;
        private static FieldInfo _tiller;
        private static FieldInfo _tillerRest;
        private static MethodInfo _update;
        private static MethodInfo _setInput;
        private static MethodInfo _setRudder;

        private static object _view;
        private static Mission _viewMission;
        private static Type _machineType;

        /// <summary>TEST 1600: a War Sails ship controller (helm) machine.</summary>
        internal static bool IsHelm(object o) => _machineType != null && _machineType.IsInstanceOfType(o);

        internal static void Install(Harmony harmony)
        {
            if (_installed || harmony == null)
                return;

            _installed = true;
            try
            {
                Type view = AccessTools.TypeByName("NavalDLC.View.MissionViews.MissionShipControlView");
                if (view == null)
                {
                    VrLog.Info("TEST 473: no War Sails (NavalDLC.View) loaded - the helm stays vanilla.");
                    return;
                }

                Type machine = AccessTools.TypeByName("NavalDLC.Missions.Objects.UsableMachines.ShipControllerMachine");
                Type ship = AccessTools.TypeByName("NavalDLC.Missions.Objects.MissionShip");
                Type controller = AccessTools.TypeByName("NavalDLC.Missions.ShipControl.PlayerShipController");
                Type record = AccessTools.TypeByName("NavalDLC.Missions.ShipInput.ShipInputRecord");
                MethodInfo target = AccessTools.Method(view, "HandleShipControls", new[] { typeof(float) });

                _machineType = machine;
                _viewMachine = AccessTools.Property(view, "ControllerMachine");
                _machineShip = machine == null ? null : AccessTools.Property(machine, "AttachedShip");
                _machineHandle = machine == null ? null : AccessTools.Property(machine, "HandTargetEntity");
                _shipControlled = ship == null ? null : AccessTools.Property(ship, "IsPlayerControlled");
                _shipPlayer = ship == null ? null : AccessTools.Property(ship, "PlayerController");
                _shipVisualRudder = ship == null ? null : AccessTools.Property(ship, "VisualRudderRotation");
                _shipVisualRudderPct = ship == null ? null : AccessTools.Property(ship, "VisualRudderRotationPercentage");
                _tiller = machine == null ? null : AccessTools.Field(machine, "_rudderRotationEntity");
                _tillerRest = machine == null ? null : AccessTools.Field(machine, "_rudderRotationEntityInitialLocalFrame");
                _update = controller == null ? null : AccessTools.Method(controller, "Update", new[] { typeof(float) });
                _setInput = controller == null || record == null ? null
                    : AccessTools.Method(controller, "SetInput", new[] { record.MakeByRefType() });
                _setRudder = record == null ? null : AccessTools.Method(record, "SetRudderLateral", new[] { typeof(float) });

                if (target == null || _viewMachine == null || _machineShip == null || _machineHandle == null
                    || _shipControlled == null || _shipPlayer == null || _update == null || _setInput == null
                    || _setRudder == null)
                {
                    VrLog.Warn("TEST 473: War Sails' helm is not where it was (a member is missing) - the helm "
                               + "stays vanilla.");
                    return;
                }

                harmony.Patch(target, postfix: new HarmonyMethod(typeof(HelmPatch), nameof(Postfix)));
                VrLog.Info("TEST 473: the helm can be steered by hand (grip the tiller while at it).");

                // TEST 1580: the player is not put at the helm when the ship spawns.
                MethodInfo spawn = AccessTools.Method(machine, "OnPilotAssignedDuringSpawn");
                if (spawn != null)
                    harmony.Patch(spawn, postfix: new HarmonyMethod(typeof(HelmPatch), nameof(SpawnPostfix)));

                // TEST 1581: the held tiller is drawn where the hand put it.
                MethodInfo tick = AccessTools.Method(machine, "OnTick", new[] { typeof(float) });
                if (tick != null && _tiller != null && _tillerRest != null && _shipVisualRudderPct != null)
                    harmony.Patch(tick, postfix: new HarmonyMethod(typeof(HelmPatch), nameof(TickPostfix)));
                else
                    VrLog.Warn("TEST 1581: the tiller's rudder entity was not found - the held tiller stays the game's.");
            }
            catch (Exception ex)
            {
                VrLog.Error("TEST 473: the helm patch failed; the helm stays vanilla.", ex);
            }
        }

        private static void Postfix(object __instance)
        {
            _view = __instance;
            _viewMission = Mission.Current;
            if (!VrHelm.Held)
                return;

            try
            {
                object ship = Ship(Machine);
                if (ship == null || !(bool)_shipControlled.GetValue(ship))
                    return;

                object controller = _shipPlayer.GetValue(ship);
                if (controller == null)
                    return;

                // The record is a struct: the boxed copy is changed in place and
                // the same box goes back in.
                object record = _update.Invoke(controller, new object[] { 0f });
                _setRudder.Invoke(record, new object[] { VrHelm.RudderFor(VrHelm.Fraction) });
                _setInput.Invoke(controller, new[] { record });
            }
            catch (Exception ex)
            {
                VrHelm.Fail(ex);
            }
        }

        private static void SpawnPostfix(object __instance)
        {
            try
            {
                Agent pilot = (__instance as UsableMachine)?.PilotAgent;
                if (pilot != null && pilot.IsPlayerControlled)
                    VrHelm.LeaveAfterSpawn(pilot, (UsableMachine)__instance);
            }
            catch (Exception ex)
            {
                VrLog.Error("TEST 1580: reading the helm's spawn pilot failed.", ex);
            }
        }

        private static void TickPostfix(object __instance)
        {
            bool held = VrHelm.Held && ReferenceEquals(__instance, Machine);
            if (!held && !VrHelm.Easing(__instance))
                return;

            try
            {
                if (!(_tiller.GetValue(__instance) is GameEntity tiller))
                    return;

                // Held: where the hands put it. Just let go: from there onto the game's
                // own rudder angle, eased (VrHelm.ReleaseEase) - it used to snap.
                float angle = held ? VrHelm.TillerAngle : VrHelm.ReleaseEase(__instance, VisualRudder(Ship(__instance)));
                MatrixFrame frame = (MatrixFrame)_tillerRest.GetValue(__instance);
                frame.rotation.RotateAboutUp(angle);
                tiller.SetLocalFrame(ref frame, false);
            }
            catch (Exception ex)
            {
                VrHelm.Fail(ex);
            }
        }

        /// <summary>TEST 1581: the entity the game turns about its up axis by the
        /// visual rudder (the tiller), and its frame at rudder 0 (parent space).</summary>
        internal static bool Tiller(object machine, out GameEntity tiller, out MatrixFrame rest)
        {
            tiller = machine == null || _tiller == null ? null : _tiller.GetValue(machine) as GameEntity;
            rest = tiller == null ? MatrixFrame.Identity : (MatrixFrame)_tillerRest.GetValue(machine);
            return tiller != null;
        }

        /// <summary>The ship's largest rudder angle (rad), from the game's own
        /// visual rudder over its percentage; 0 while the rudder is centred.</summary>
        internal static float RudderMax(object ship)
        {
            if (ship == null || _shipVisualRudderPct == null)
                return 0f;
            float pct = (float)_shipVisualRudderPct.GetValue(ship);
            return Math.Abs(pct) < 0.02f ? 0f : Math.Abs(VisualRudder(ship) / pct);
        }

        /// <summary>The ship controller machine the player uses, or null.</summary>
        internal static object Machine =>
            _view != null && ReferenceEquals(_viewMission, Mission.Current) ? _viewMachine.GetValue(_view) : null;

        internal static GameEntity Handle(object machine) =>
            machine == null ? null : _machineHandle.GetValue(machine) as GameEntity;

        internal static object Ship(object machine) => machine == null ? null : _machineShip.GetValue(machine);

        internal static float VisualRudder(object ship) =>
            ship != null && _shipVisualRudder != null ? (float)_shipVisualRudder.GetValue(ship) : 0f;
    }
}
