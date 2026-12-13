using System;
using BannerlordVR.Interop;
using TaleWorlds.MountAndBlade;

namespace BannerlordVR.VR
{
    /// <summary>
    /// VR off without leaving the game - the "VR mode" row in VR Settings, usable
    /// in the main menu, on the campaign map and mid-battle.
    ///
    /// The game plays on the monitor with its own camera, keyboard and mouse (the
    /// controllers still work as our pad); the headset keeps its session and shows
    /// the same picture on a flat screen.
    ///
    /// WHY NOT VANILLA RENDERING. A battle (and a stereo map) has its scene view
    /// bound to eye texture 0, and the engine offers no way to hand it back to the
    /// window - SetRenderTarget(null) throws, see VrMissionPhase. So the world keeps
    /// rendering there, from the GAME's camera at the window's aspect, and native
    /// (bvr_set_flat_game) stretches that texture onto the window and onto the
    /// headset screen with the interface flat on top. Everything else treats the
    /// mission as "VR owns nothing": VrMissionPhase reports no VR camera, and the
    /// body, hands, weapons and VR combat stand down.
    ///
    /// Not saved: the next launch starts in VR.
    /// </summary>
    public static class VrFlatMode
    {
        public static bool On { get; private set; }

        private static int _published = -1;
        private static bool _nativeMissing;

        public static void Set(bool on)
        {
            if (On == on)
                return;
            On = on;
            VrLog.Info(on
                ? "VR off (VR Settings): the game's own camera and controls, on the monitor "
                  + "and on a screen in the headset."
                : "VR on again (VR Settings).");

            try
            {
                if (on)
                {
                    VrHeadAim.Reset();          // CustomLookDir back to the camera
                    VrCameraDriver.ForgetLookControl();
                    VrMotionHands.Release();
                    VrHolsterView.Release();
                    VrRope.Release();
                    VrBodyHide.ShowAll(Mission.Current?.MainAgent);
                    VrHandMesh.ClearGpuRig();
                    VrAfrRenderer.StandDownForFlat();
                }
                else
                {
                    VrBodyHide.Reset();
                    // The GPU finger rig is cleared every flat tick (VrMissionPhase),
                    // but the copies stay built in the same mission, so nothing sends
                    // it again: open, stiff hands until the next scene. Rebuild them.
                    VrHandMesh.Reset();
                }
            }
            catch (Exception ex)
            {
                VrLog.Error("VR mode switch: handing the body back failed.", ex);
            }

            Publish();
        }

        /// <summary>Whether the world on screen right now is in the eye texture
        /// (a bound battle or stereo map) rather than in the game window.</summary>
        internal static bool WorldInEye =>
            Mission.Current != null ? VrAfrRenderer.Bound : VrMapStereo.WorldInEye;

        private static void Publish()
        {
            int want = On ? 1 : 0;
            if (want == _published || _nativeMissing)
                return;
            try
            {
                NativeMethods.bvr_set_flat_game(want);
                _published = want;
            }
            catch (EntryPointNotFoundException)
            {
                // An older native DLL: the window keeps the last eye picture.
                _nativeMissing = true;
                VrLog.Warn("VR off needs the matching BannerlordVR.Native.dll (bvr_set_flat_game); "
                           + "the monitor will not show the world in a battle until it is updated.");
            }
        }
    }
}
