using System;
using BannerlordVR.VR;
using HarmonyLib;
using TaleWorlds.Core;
using TaleWorlds.Engine.GauntletUI;
using TaleWorlds.MountAndBlade;
using TaleWorlds.MountAndBlade.GauntletUI;
using TaleWorlds.MountAndBlade.ViewModelCollection.Multiplayer;

namespace BannerlordVR.Patches
{
    [HarmonyPatch(typeof(MPChatVM), nameof(MPChatVM.IsChatAllowedByOptions))]
    internal static class BattleChatPatch
    {
        internal static bool Show = VrConfig.Bool("battle_chat", false);
        private static GauntletLayer _hiddenLayer;
        private static float _alpha;

        internal static bool Hide(bool active, bool multiplayer, MissionMode? mode, Mission.MissionCombatType combat) =>
            active && !multiplayer && !Show && (mode == MissionMode.Deployment || combat != Mission.MissionCombatType.NoCombat
                && (mode == MissionMode.Battle || mode == MissionMode.Duel || mode == MissionMode.Tournament || mode == MissionMode.Stealth));

        private static bool Hidden => Mission.Current is Mission mission && !mission.MissionEnded
            && Hide(VrSystem.IsActive, GameNetwork.IsMultiplayer, mission.Mode, mission.CombatType);

        private static void Postfix(ref bool __result)
        {
            if (Hidden) __result = false;
        }

        internal static void Restore()
        {
            if (_hiddenLayer?.UIContext != null)
                _hiddenLayer.UIContext.ContextAlpha = _alpha;
            _hiddenLayer = null;
        }

        [HarmonyPatch(typeof(GauntletChatLogView), "OnTick")]
        private static class ViewPatch
        {
            private static readonly Action<GauntletChatLogView> CloseChat =
                AccessTools.MethodDelegate<Action<GauntletChatLogView>>(AccessTools.Method(typeof(GauntletChatLogView), "CloseChat"));

            private static void Postfix(GauntletChatLogView __instance)
            {
                var layer = __instance.Layer as GauntletLayer;
                bool hidden = Hidden;
                if (!hidden || !ReferenceEquals(layer, _hiddenLayer))
                    Restore();
                if (!hidden || layer?.UIContext == null)
                    return;

                CloseChat(__instance);
                if (_hiddenLayer == null)
                {
                    _hiddenLayer = layer;
                    _alpha = layer.UIContext.ContextAlpha;
                }
                layer.UIContext.ContextAlpha = 0f;
            }
        }
    }
}
