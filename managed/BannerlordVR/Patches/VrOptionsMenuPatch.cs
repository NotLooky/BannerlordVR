using System;
using System.Collections.Generic;
using BannerlordVR.VR;
using HarmonyLib;
using TaleWorlds.Engine.GauntletUI;
using TaleWorlds.GauntletUI.BaseTypes;
using TaleWorlds.Localization;
using TaleWorlds.ScreenSystem;
using TaleWorlds.MountAndBlade.View.Screens;
using TaleWorlds.MountAndBlade.ViewModelCollection.EscapeMenu;

namespace BannerlordVR.Patches
{
    /// <summary>
    /// "VR Settings" right under "Options" in every pause menu - the battle's, the
    /// campaign map's, any mod's - since they all fill an EscapeMenuVM. Found by the
    /// Options item's string id, so it follows the game's language; a menu without
    /// one (multiplayer) gets nothing.
    /// </summary>
    [HarmonyPatch(typeof(EscapeMenuVM))]
    internal static class VrOptionsMenuPatch
    {
        private static readonly object Marker = new object();

        private static readonly AccessTools.FieldRef<EscapeMenuItemVM, TextObject> ItemText =
            AccessTools.FieldRefAccess<EscapeMenuItemVM, TextObject>("_itemObj");

        private static readonly AccessTools.FieldRef<EscapeMenuItemVM, object> ItemId =
            AccessTools.FieldRefAccess<EscapeMenuItemVM, object>("_identifier");

        [HarmonyPostfix]
        [HarmonyPatch(MethodType.Constructor, typeof(IEnumerable<EscapeMenuItemVM>), typeof(TextObject))]
        private static void Created(EscapeMenuVM __instance) => Insert(__instance);

        [HarmonyPostfix]
        [HarmonyPatch(nameof(EscapeMenuVM.RefreshItems))]
        private static void Refreshed(EscapeMenuVM __instance) => Insert(__instance);

        private static void Insert(EscapeMenuVM menu)
        {
            try
            {
                var items = menu.MenuItems;
                int options = -1;
                for (int i = 0; i < items.Count; i++)
                {
                    if (ReferenceEquals(ItemId(items[i]), Marker))
                        return;
                    string text = ItemText(items[i])?.Value;
                    if (text != null && text.StartsWith("{=NqarFr4P}", StringComparison.Ordinal))
                        options = i;
                }
                if (options < 0)
                    return;

                items.Insert(options + 1, new EscapeMenuItemVM(new TextObject("{=bvr_vr_settings}VR Settings"),
                    _ => VrOptionsScreen.Open(), Marker, () => new Tuple<bool, TextObject>(false, null)));
            }
            catch (Exception ex)
            {
                VrLog.Error("VR settings: could not add the pause menu entry.", ex);
            }
        }
    }

    /// <summary>TEST 1562: the VR Settings entry makes the campaign pause menu one
    /// button longer than its fixed stone panel (escape_panel), and the last button
    /// sat on the bottom ornament. While the list is taller than the panel's room
    /// the space between the buttons shrinks so they fit; a list that fits is left
    /// as the prefab made it. Any mod's copy with the same ids is handled too.</summary>
    internal static class VrEscapeMenuFit
    {
        private static Widget _root, _list;

        internal static void Tick()
        {
            GauntletLayer open = null;
            List<ScreenLayer> layers = ScreenManager.SortedLayers;
            for (int i = 0; i < layers.Count; i++)
            {
                if (layers[i] is GauntletLayer g && !g.IsFinalized && g.Name != null &&
                    g.Name.IndexOf("EscapeMenu", StringComparison.Ordinal) >= 0 && g.UIContext?.Root != null)
                {
                    Fit(g.UIContext.Root);
                    open = g;
                }
            }
            VrHolsterMapLayer.Tick(open);
        }

        private static void Fit(Widget root)
        {
            if (root != _root || _list?.ParentWidget == null)
            {
                _root = root;
                _list = Find(root);
            }
            Widget panel = _list?.ParentWidget;
            if (panel == null || panel.Id != "EscapeMenu")
                return;

            int n = 0;
            float buttons = 0f, need = 0f;
            for (int i = 0; i < _list.ChildCount; i++)
            {
                Widget c = _list.GetChild(i);
                if (!c.IsVisible)
                    continue;
                n++;
                buttons += c.SuggestedHeight;
                need += c.SuggestedHeight + c.MarginTop + c.MarginBottom;
            }
            float room = panel.SuggestedHeight - _list.MarginTop - _list.MarginBottom;
            if (n == 0 || need <= room + 0.5f)
                return;

            float margin = Math.Max(4f, (room - buttons) / n);
            for (int i = 0; i < _list.ChildCount; i++)
            {
                Widget c = _list.GetChild(i);
                c.MarginTop = 0f;
                c.MarginBottom = margin;
            }
        }

        private static Widget Find(Widget w)
        {
            if (w.Id == "ButtonsContainer")
                return w;
            for (int i = 0; i < w.ChildCount; i++)
            {
                Widget hit = Find(w.GetChild(i));
                if (hit != null)
                    return hit;
            }
            return null;
        }
    }

    /// <summary>The holster map (VrHolsterMapVM) right of every pause menu - battles,
    /// towns, arenas, the campaign map - where the vanilla tips sit on the left. A
    /// display-only layer one above the pause menu's own (MissionEscapeMenu 50,
    /// MapEscapeMenu 4400) on the same screen; no input, no focus. Gone with the pause
    /// menu, and while the VR Settings window is open (its own Holsters tab has one).</summary>
    internal static class VrHolsterMapLayer
    {
        private const string Name = "BannerlordVRHolsterMap";
        private static GauntletLayer _layer;
        private static VrHolsterMapVM _vm;
        private static ScreenBase _host;
        private static int _refreshAt;
        private static bool _failed;

        internal static void Tick(GauntletLayer escape)
        {
            try
            {
                ScreenBase top = ScreenManager.TopScreen;
                if (escape == null || top == null || !top.HasLayer(escape) || VrOptionsScreen.IsOpen)
                {
                    _failed = false;
                    Detach();
                    return;
                }
                if (_failed)
                    return;   // once per pause menu, not every tick
                if (_layer == null || _host != top)
                {
                    Detach();
                    _vm = new VrHolsterMapVM();
                    _layer = new GauntletLayer(Name, top is MissionScreen ? 51 : 4401, false);
                    _layer.LoadMovie("BvrHolsterMap", _vm);
                    top.AddLayer(_layer);
                    _host = top;
                    _refreshAt = Environment.TickCount + 250;
                }
                else if (Environment.TickCount - _refreshAt >= 0)
                {
                    _refreshAt = Environment.TickCount + 250;
                    _vm.Refresh();   // a sheathe while paused shows (VrPausedFrame keeps the holsters live)
                }
            }
            catch (Exception ex)
            {
                VrLog.Error("Holster map: the pause menu panel failed and was removed.", ex);
                _failed = true;
                Detach();
            }
        }

        private static void Detach()
        {
            if (_layer == null)
                return;
            try
            {
                if (_host != null && _host.HasLayer(_layer))
                    _host.RemoveLayer(_layer);
                _vm?.OnFinalize();
            }
            catch (Exception ex)
            {
                VrLog.Error("Holster map: removing the pause menu panel failed.", ex);
            }
            _layer = null;
            _vm = null;
            _host = null;
        }
    }

    /// <summary>In a battle the window is a layer on the mission screen. Keyboard
    /// Esc goes to the focused layer (ours, VrOptionsScreen.Tick), but anything that
    /// calls MissionScreen.OnEscape directly would close the pause menu under the
    /// window; while it is open that means Done instead.</summary>
    [HarmonyPatch(typeof(MissionScreen), nameof(MissionScreen.OnEscape))]
    internal static class VrOptionsEscapePatch
    {
        private static bool Prefix()
        {
            if (!VrOptionsScreen.IsOpen)
                return true;
            VrOptionsScreen.Close(keep: true);
            return false;
        }
    }
}
