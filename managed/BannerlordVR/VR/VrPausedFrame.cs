using System;
using TaleWorlds.Core;
using TaleWorlds.MountAndBlade;
using TaleWorlds.MountAndBlade.View.Screens;

namespace BannerlordVR.VR
{
    /// <summary>
    /// The pause menu (and VR Settings over it) stops the mission tick outright:
    /// the escape menu registers an active-state disable request, so
    /// GameStateManager runs MissionState.OnIdleTick instead of OnTick. UpdateCamera
    /// and AfterMissionTick never run - which is where the head reaches the engine
    /// camera and the arms are posed - so the view froze while the world was still
    /// being drawn. OnFrameTick still runs; this does their VR half from there:
    /// the head looks around, the arms, hands and weapons follow the controllers
    /// (holster place-by-hand and weapon alignment work), and the body and the
    /// rest of the battle stay paused.
    /// </summary>
    internal static class VrPausedFrame
    {
        private static bool _logged;
        private static bool _broken;

        /// <summary>The mission is up but not ticking: a pause menu is open.</summary>
        internal static bool Idle
        {
            get
            {
                GameStateManager states = Game.Current?.GameStateManager;
                return states != null && states.ActiveStateDisabledByUser && states.ActiveState is MissionState;
            }
        }

        /// <summary>From CameraPatch, after VrCameraDriver.Update built this frame's
        /// anchor and eyes.</summary>
        internal static void Run(MissionScreen screen)
        {
            if (_broken || !VrMissionPhase.VrOwnsCamera || !Idle)
                return;

            Mission mission = Mission.Current;
            if (mission == null || mission.IsFinalized || mission.CurrentState != Mission.State.Continuing)
                return;

            try
            {
                if (!_logged)
                {
                    _logged = true;
                    VrLog.Info("Paused: the mission is not ticking, so the head view and the hands are "
                               + "driven from the frame tick - look around, move the arms, place holsters "
                               + "and align weapons; the body and the battle stay paused.");
                }

                // CameraAimPatch's postfix, minus the capture: the engine built no
                // camera this frame, so there is nothing of its own to read.
                VrCameraDriver.FinishView();
                VrAfrRenderer.AimEngineCamera(screen);
                VrStereoRenderer.AimEngineCullingCamera(screen);

                if (!VrMotionHands.ShouldPose)
                    return;

                // MissionTickPatch's posing half, then the pre-display weapon pass.
                VrWeaponHands.LatchInput();
                VrGrab.Tick();
                VrWeaponHands.Tick();
                VrHolsterView.Tick();
                VrWristHud.AfterArms();
                VrWeaponHands.LateWeaponPass();
            }
            catch (Exception ex)
            {
                _broken = true;
                VrLog.Error("Paused frame failed; while paused the view and the hands hold still again.", ex);
            }
        }
    }
}
