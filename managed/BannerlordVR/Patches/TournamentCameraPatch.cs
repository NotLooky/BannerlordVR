using System.Reflection;
using BannerlordVR.VR;
using HarmonyLib;
using TaleWorlds.Engine;
using TaleWorlds.MountAndBlade.View.MissionViews;

namespace BannerlordVR.Patches
{
    /// <summary>
    /// TEST 1151: the tournament bracket ("Join / Watch Round / Skip Round") showed
    /// the arena zoomed in on the ground, then a small 60x60 deg square. ShowUi sets
    /// MissionScreen.CustomCamera to the scene's "camera_instance" (fixed spot, 60 deg,
    /// aspect 1), so the engine rendered from that camera instead of the head-driven
    /// one and native submitted the 60 deg frustum it measured. In VR do what the
    /// game's own DisableUi (Watch Round) does: park the free camera at that spot and
    /// drop the custom camera, so the head drives the view from the stands.
    /// By name - the mod does not reference SandBox.GauntletUI. On OnMissionTick (the
    /// virtual override that calls ShowUi): ShowUi itself is small, private and was
    /// JIT-inlined, so a patch on it never ran (TEST 1151 run, 2026-11-06). The same
    /// tick that sets the camera drops it, so the engine never renders from it.
    /// </summary>
    [HarmonyPatch]
    public static class TournamentCameraPatch
    {
        private const string View = "SandBox.GauntletUI.Missions.MissionGauntletTournamentView";

        private static MethodBase Target() => AccessTools.Method(View + ":OnMissionTick");

        private static bool Prepare()
        {
            if (Target() != null && AccessTools.Field(AccessTools.TypeByName(View), "_customCamera") != null)
                return true;
            VrLog.Warn("Tournament camera (TEST 1151): MissionGauntletTournamentView.OnMissionTick/_customCamera not found; "
                       + "the bracket screen keeps the game's fixed 60 deg camera.");
            return false;
        }

        private static MethodBase TargetMethod() => Target();

        private static void Postfix(MissionView __instance, Camera ____customCamera)
        {
            if (!ReferenceEquals(__instance.Mission, _leftMission))
                _leftMission = null;   // a new tournament: Leave from the last one is over
            if (!Enabled || _leftMission != null || !VrMissionPhase.VrOwnsCamera || ____customCamera == null
                || __instance.MissionScreen == null
                || !ReferenceEquals(__instance.MissionScreen.CustomCamera, ____customCamera))
                return;
            _view = __instance;
            _camera = ____customCamera;
            __instance.MissionScreen.UpdateFreeCamera(____customCamera.Frame);
            __instance.MissionScreen.CustomCamera = null;
            VrLog.Info("Tournament camera (TEST 1151): bracket's fixed camera dropped; the head drives the view from its spot.");
        }

        /// <summary>tournament_vr_camera = 0: the game's own fixed 60 deg bracket camera.</summary>
        private static readonly bool Enabled = VrConfig.Bool("tournament_vr_camera", true);

        private static MissionView _view;
        private static Camera _camera;
        private static object _leftMission;

        /// <summary>
        /// TEST 1155: Leave after a fought round hung the GPU twice (LiveKernelEvent 141,
        /// ~2 s before the reset = the arena teardown); the clean exits that day had the
        /// game's own camera up. Leave (TournamentVM.ExecuteLeave -> Mission.EndMission)
        /// now puts that camera back first, so the mission ends in vanilla's state, and
        /// it is not dropped again in this mission (a "No" on the forfeit query keeps the
        /// game's view until the next tournament).
        /// </summary>
        internal static void Restore()
        {
            MissionView view = _view;
            _view = null;
            if (view?.Mission == null || _camera == null || view.MissionScreen == null)
                return;
            _leftMission = view.Mission;
            view.MissionScreen.CustomCamera = _camera;
            VrLog.Info("Tournament camera (TEST 1155): Leave - the game's own bracket camera is back for the exit.");
        }
    }

    [HarmonyPatch]
    public static class TournamentLeavePatch
    {
        private static MethodBase Target() =>
            AccessTools.Method("SandBox.ViewModelCollection.Tournament.TournamentVM:ExecuteLeave");

        private static bool Prepare()
        {
            if (Target() != null)
                return true;
            VrLog.Warn("Tournament camera (TEST 1155): TournamentVM.ExecuteLeave not found; Leave keeps the VR camera.");
            return false;
        }

        private static MethodBase TargetMethod() => Target();

        private static void Prefix() => TournamentCameraPatch.Restore();
    }
}
