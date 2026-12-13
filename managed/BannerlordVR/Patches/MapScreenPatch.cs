using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using BannerlordVR.VR;
using HarmonyLib;
using SandBox.View.Map;
using TaleWorlds.CampaignSystem.GameState;
using TaleWorlds.Engine;
using TaleWorlds.Library;

namespace BannerlordVR.Patches
{
    /// <summary>
    /// MapScreen's IMapStateHandler.BeforeTick: the map camera is rebuilt inside
    /// it (MapCameraView.OnBeforeTick, then SetCameraOfSceneLayer, which is too
    /// small to patch safely - it may be inlined). The postfix is the last word on
    /// the camera before the map renders. See VrMapStereo.
    /// </summary>
    [HarmonyPatch]
    public static class MapScreenBeforeTickPatch
    {
        private static MethodBase TargetMethod()
        {
            InterfaceMapping map = typeof(MapScreen).GetInterfaceMap(typeof(IMapStateHandler));
            for (int i = 0; i < map.InterfaceMethods.Length; i++)
            {
                if (map.InterfaceMethods[i].Name == nameof(IMapStateHandler.BeforeTick))
                    return map.TargetMethods[i];
            }

            throw new MissingMethodException("MapScreen", "IMapStateHandler.BeforeTick");
        }

        private static void Postfix(MapScreen __instance)
        {
            VrMapStereo.AfterCameraUpdate(__instance);
        }
    }

    /// <summary>
    /// 2026-11-25: crash with VR Settings open on the (naval) campaign map - an access
    /// violation in GameEntity.SetLocalFrame walking an entity's children, called from
    /// a TWParallel worker: the party/settlement visual tick. The map is hidden and time
    /// is stopped while the window is open, so those ticks are skipped then; the first
    /// tick after it closes catches up.
    /// ponytail: avoids the path, not its cause (a vanilla/DLC race we cannot see);
    /// if it also crashes with the window closed, this guard is not enough.
    /// </summary>
    [HarmonyPatch]
    public static class MapVisualsPausedForSettingsPatch
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(SandBox.View.Map.Managers.MobilePartyVisualManager), "OnTick");
            yield return AccessTools.Method(typeof(SandBox.View.Map.Managers.SettlementVisualManager), "OnTick");
            // War Sails replaces the party one with its own (the crash's caller on the naval map).
            Type naval = AccessTools.TypeByName("NavalDLC.View.Map.Managers.NavalMobilePartyVisualManager");
            if (naval != null)
                yield return AccessTools.Method(naval, "OnTick");
        }

        private static bool _logged;

        private static bool Prefix(object __instance)
        {
            if (!VrOptionsScreen.IsOpen)
                return true;
            if (!_logged)
            {
                _logged = true;
                VrLog.Info("Map visuals paused while VR Settings is open (" + __instance.GetType().Name + " and the others).");
            }
            return false;
        }
    }

    /// <summary>The left stick pans the map table the way the player faces (see
    /// VrMapStereo.SteerPan), and the table no longer glides to a settlement on
    /// entering it (TEST 526, VrMapStereo.HoldAtSettlement).</summary>
    [HarmonyPatch(typeof(MapCameraView), nameof(MapCameraView.OnBeforeTick))]
    public static class MapStickPanPatch
    {
        private static void Prefix(MapCameraView __instance, ref MapCameraView.InputInformation inputInformation)
        {
            VrMapStereo.LaserOwnsCursor();
            VrMapStereo.HoldAtSettlement(__instance, ref inputInformation);
            VrMapStereo.SteerPan(ref inputInformation);
        }
    }

    /// <summary>TEST 526: a nameplate click no longer flies and zooms the table.
    /// See VrMapStereo.AllowFastMove.</summary>
    [HarmonyPatch(typeof(MapCameraView), nameof(MapCameraView.FastMoveCameraToPosition))]
    public static class MapFastMovePatch
    {
        private static bool Prefix() => VrMapStereo.AllowFastMove();
    }

    /// <summary>
    /// The ray behind every map click, hover and ground cursor, including the
    /// gamepad cursor's, which casts from the screen centre through the camera
    /// we are swinging between the eyes. Replaced with the laser.
    /// </summary>
    [HarmonyPatch(typeof(MapScreen), nameof(MapScreen.GetCursorIntersectionPoint))]
    public static class MapCursorRayPatch
    {
        private static void Prefix(ref Vec3 clippedMouseNear, ref Vec3 clippedMouseFar)
        {
            float length = (clippedMouseFar - clippedMouseNear).Length;
            if (VrMapStereo.TryLaser(null, length > 1f ? length : 4000f, out Vec3 near, out Vec3 far))
            {
                clippedMouseNear = near;
                clippedMouseFar = far;
            }
        }
    }

    /// <summary>
    /// The raw mouse ray HandleMouse also hands to the party and settlement
    /// visuals for hover and selection, so they agree with the ground hit above.
    /// </summary>
    [HarmonyPatch(typeof(SceneView), nameof(SceneView.TranslateMouse))]
    public static class MapTranslateMousePatch
    {
        private static void Postfix(SceneView __instance, ref Vec3 worldMouseNear,
                                    ref Vec3 worldMouseFar)
        {
            float length = (worldMouseFar - worldMouseNear).Length;
            if (VrMapStereo.TryLaser(__instance, length > 1f ? length : 4000f,
                                     out Vec3 near, out Vec3 far))
            {
                worldMouseNear = near;
                worldMouseFar = far;
            }
        }
    }
}

namespace BannerlordVR.Patches
{
    /// <summary>TEST 1061: the zoom cap while besieging (30) is the table's fly
    /// height - transpiled to VrMapStereo.SiegeZoomMax, lifted on the table.</summary>
    [HarmonyPatch(typeof(MapCameraView), "GetMapCameraInput")]
    public static class MapSiegeZoomCapPatch
    {
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var codes = new List<CodeInstruction>(instructions);
            var sites = new List<int>();
            for (int i = 0; i < codes.Count; i++)
                if (codes[i].opcode == OpCodes.Ldc_R4 && codes[i].operand is float f && f == 30f)
                    sites.Add(i);

            // One 30 in the method, as of the build this was written against.
            if (sites.Count != 1)
            {
                VrLog.Warn($"Map siege zoom (TEST 1061): GetMapCameraInput has {sites.Count} 30.0 constant(s), "
                           + "expected 1. Left untouched; the siege zoom cap stays 30.");
                return codes;
            }

            codes[sites[0]].opcode = OpCodes.Call;
            codes[sites[0]].operand = AccessTools.Method(typeof(VrMapStereo), nameof(VrMapStereo.SiegeZoomMax));
            return codes;
        }
    }

    /// <summary>TEST 1061: see VrMapStereo.AllowSiegeZoomSnap.</summary>
    [HarmonyPatch]
    public static class MapSiegeZoomSnapPatch
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(MapCameraView), nameof(MapCameraView.OnSetMapSiegeOverlayState));
            yield return AccessTools.Method(typeof(MapCameraView), nameof(MapCameraView.OnRefreshMapSiegeOverlayRequired));
            yield return AccessTools.Method(typeof(MapCameraView), nameof(MapCameraView.SiegeEngineClick));
        }

        private static bool Prefix() => VrMapStereo.AllowSiegeZoomSnap();
    }

    /// <summary>TEST 1062: see VrMapStereo.SiegeMarkerDistance. By name - the mod
    /// does not reference SandBox.ViewModelCollection.</summary>
    [HarmonyPatch]
    public static class MapSiegeMarkerRangePatch
    {
        private static MethodBase Target() =>
            AccessTools.Method("SandBox.ViewModelCollection.MapSiege.MapSiegeVM:Update", new[] { typeof(float) });

        private static bool Prepare()
        {
            if (Target() != null)
                return true;
            VrLog.Warn("Map siege markers (TEST 1062): MapSiegeVM.Update(float) not found; they hide past camera distance 20.");
            return false;
        }

        private static MethodBase TargetMethod() => Target();

        private static void Prefix(ref float mapCameraDistanceValue) =>
            VrMapStereo.SiegeMarkerDistance(ref mapCameraDistanceValue);
    }
}
