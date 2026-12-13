using System;
using System.Collections.Generic;
using System.Globalization;
using BannerlordVR.Interop;
using SandBox.View.Map;
using TaleWorlds.Engine.GauntletUI;
using TaleWorlds.InputSystem;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade.View.Screens;
using TaleWorlds.ScreenSystem;
using TaleWorlds.TwoDimension;

namespace BannerlordVR.VR
{
    /// <summary>
    /// "VR Settings": every setting of the in-headset panel in a window built from
    /// the game's own Options screen (see VrOptionsVM). Opened from the main menu
    /// and from every pause menu (Patches/VrOptionsMenuPatch).
    ///
    /// Hosted the way the game hosts its Options: a screen of its own over the main
    /// menu and the campaign map, a layer on the mission screen in a battle (the
    /// pause menu stays under it, so the game stays paused).
    ///
    /// Changes apply and save the moment they are made, through VrMenu - the same
    /// path as the in-headset panel. Done keeps them; Cancel puts back what was
    /// there when the window opened.
    /// </summary>
    internal static class VrOptionsScreen
    {
        private static VrOptionsVM _vm;
        private static GauntletLayer _layer;
        private static SpriteCategory _sprites;
        private static ScreenBase _host;
        private static bool _ownScreen;
        private static BvrOverlayState _atOpen;
        private static float _refreshIn;
        private static VrOptionVM _edited;
        private static long _editedAt;

        public static bool IsOpen => _vm != null;

        public static void Open()
        {
            if (IsOpen)
                return;
            try
            {
                ScreenBase top = ScreenManager.TopScreen;
                if (top is MissionScreen)
                {
                    Attach(top, ownScreen: false);
                    return;
                }
                // Over the campaign map as the game's own Options does it: the pause
                // menu closes, a screen goes on top.
                _backToMapMenu = top is MapScreen map && map.IsEscapeMenuOpened;
                if (top is MapScreen m)
                    m.CloseEscapeMenu();
                ScreenManager.PushScreen(new VrOptionsHostScreen());
            }
            catch (Exception ex)
            {
                VrLog.Error("VR settings: could not open the window.", ex);
                Detach();
            }
        }

        /// <summary>Done (keep) or Cancel (put back what was there at open).</summary>
        public static void Close(bool keep)
        {
            if (!IsOpen)
                return;
            try
            {
                if (!keep)
                {
                    VrMenu.Edit(_atOpen);
                    VrLog.Info("VR settings: cancelled - settings put back as they were.");
                }
            }
            catch (Exception ex)
            {
                VrLog.Error("VR settings: putting the settings back failed.", ex);
            }

            if (_ownScreen && ScreenManager.TopScreen is VrOptionsHostScreen)
            {
                ScreenManager.PopScreen();      // its OnFinalize detaches

                // TEST 1402: back to the map's pause menu, as in a battle (where the
                // menu stays under the window). Returning to the bare map lost the
                // nameplates until the pause menu was opened and closed (TEST 1401;
                // the probes saw the layer active, on the world page, labels placed).
                // Root cause (TEST 1670): VrLaser showed the faded nameplate layer
                // only on a pin change, while this window hid it from SortedLayers.
                if (_backToMapMenu && ScreenManager.TopScreen is MapScreen map && !map.IsEscapeMenuOpened)
                    map.OpenEscapeMenu();
            }
            else
                Detach();
            _backToMapMenu = false;
        }

        private static bool _backToMapMenu;

        internal static void Attach(ScreenBase host, bool ownScreen)
        {
            _atOpen = VrMenu.Snapshot();
            var tabs = Catalogue();
            _vm = new VrOptionsVM(tabs, () => Close(keep: true), () => Close(keep: false));
            foreach (VrOptionCategoryVM tab in tabs)
                foreach (VrOptionVM o in tab.All())
                    o.Changed = OnChanged;

            _sprites = UIResourceManager.LoadSpriteCategory("ui_options");
            _layer = new GauntletLayer("BannerlordVRSettings", ownScreen ? 4000 : 15000, false);
            _layer.InputRestrictions.SetInputRestrictions(true, InputUsageMask.All);
            _layer.Input.RegisterHotKeyCategory(HotKeyManager.GetCategory("GenericPanelGameKeyCategory"));
            _layer.LoadMovie("BvrOptions", _vm);
            host.AddLayer(_layer);
            _layer.IsFocusLayer = true;
            ScreenManager.TrySetFocus(_layer);
            _host = host;
            _ownScreen = ownScreen;
            RefreshAll(null);
            VrLog.Info("VR settings: opened " + (ownScreen ? "as a screen" : "over the mission") + ".");
        }

        internal static void Detach()
        {
            try
            {
                if (_layer != null)
                {
                    _layer.InputRestrictions.ResetInputRestrictions();
                    _layer.IsFocusLayer = false;
                    ScreenManager.TryLoseFocus(_layer);
                    if (_host != null && _host.HasLayer(_layer))
                        _host.RemoveLayer(_layer);
                }
                _sprites?.Unload();
                _vm?.OnFinalize();
            }
            catch (Exception ex)
            {
                VrLog.Error("VR settings: closing the window failed.", ex);
            }
            _layer = null;
            _sprites = null;
            _vm = null;
            _host = null;
        }

        /// <summary>From the module tick: keys, and the live values (a held weapon,
        /// a rebuild finishing, the character's size) shown as they change.</summary>
        public static void Tick(float dt)
        {
            if (!IsOpen)
                return;
            try
            {
                if (!_ownScreen && TaleWorlds.MountAndBlade.Mission.Current == null)
                {
                    Detach();
                    return;
                }

                // Esc (or the pad's back) is Done. Keys go only to the focused layer -
                // ours - so the pause menu under it never sees this press.
                if (_layer.Input.IsHotKeyReleased("Exit"))
                {
                    if (_vm.ShowQuadWarning)
                    {
                        _vm.ShowQuadWarning = false;   // Esc closes the warning first
                        return;
                    }
                    Close(keep: true);
                    return;
                }
                if (_layer.Input.IsHotKeyPressed("SwitchToPreviousTab"))
                    _vm.StepCategory(-1);
                else if (_layer.Input.IsHotKeyPressed("SwitchToNextTab"))
                    _vm.StepCategory(1);

                _refreshIn -= dt;
                if (_refreshIn <= 0f)
                {
                    _refreshIn = 0.2f;
                    RefreshAll(RecentlyEdited());
                    if (_vm.ShowHolsterMap)
                        _vm.HolsterMap.Refresh();   // picks and saves show live
                }
            }
            catch (Exception ex)
            {
                VrLog.Error("VR settings: the window failed and was closed.", ex);
                Detach();
            }
        }

        private static VrOptionVM RecentlyEdited() =>
            _edited != null && System.Diagnostics.Stopwatch.GetTimestamp() - _editedAt
                < System.Diagnostics.Stopwatch.Frequency / 2 ? _edited : null;

        private static void RefreshAll(VrOptionVM skip)
        {
            if (_vm == null)
                return;
            BvrOverlayState s = VrMenu.Snapshot();
            foreach (VrOptionCategoryVM tab in _vm.Categories)
                foreach (VrOptionVM o in tab.All())
                    if (o != skip)
                        o.Refresh(s);
        }

        /// <summary>A row was changed: into a fresh copy of the game's state, then
        /// through the in-headset panel's apply-and-save. The edited row is left
        /// alone for half a second so a refresh never fights a slider being dragged.</summary>
        private static void OnChanged(VrOptionVM o, float v)
        {
            try
            {
                BvrOverlayState s = VrMenu.Snapshot();
                o.Set?.Invoke(ref s, v);
                VrMenu.Edit(s);
                o.After?.Invoke();
                _edited = o;
                _editedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                RefreshAll(o);
            }
            catch (Exception ex)
            {
                VrLog.Error("VR settings: applying '" + o.Name + "' failed.", ex);
            }
        }

        /// <summary>Each tab's Reset to Defaults: its rows' values from the mod's
        /// default cfg (the release's tested settings). Personal rows - your height,
        /// your controller, the tools - have no key and are left alone.</summary>
        private static void Reset(VrOptionCategoryVM tab)
        {
            try
            {
                BvrOverlayState s = VrMenu.Snapshot();
                var after = new List<Action>();
                foreach (VrOptionVM o in tab.All())
                {
                    string text = o.Key == null || o.Set == null ? null : VrConfig.Shipped(o.Key) ?? o.Fallback;
                    if (text == null || !Parse(o, text, out float v))
                        continue;
                    o.Set(ref s, v);
                    if (o.After != null)
                        after.Add(o.After);
                }
                VrMenu.Edit(s);
                after.ForEach(a => a());
                RefreshAll(null);
                VrLog.Info("VR settings: " + tab.Name + " reset to the default cfg.");
            }
            catch (Exception ex)
            {
                VrLog.Error("VR settings: reset failed.", ex);
            }
        }

        internal static bool Parse(VrOptionVM o, string text, out float v)
        {
            v = 0f;
            if (o.ParseShipped != null)
            {
                v = o.ParseShipped(text);
                return v >= 0f;
            }
            if (o.Kind == VrOptionVM.Bool)
            {
                v = ParseBool(text);
                return true;
            }
            return float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out v);
        }

        /// <summary>The cfg's own reading of a switch (VrConfig.Bool).</summary>
        private static float ParseBool(string text)
        {
            string t = text.Trim().ToLowerInvariant();
            return t == "0" || t == "false" || t == "off" || t == "no" ? 0f : 1f;
        }

        // ===== the settings ====================================================

        private static VrOptionVM Toggle(string name, string desc, string key, Func<BvrOverlayState, int> get, VrOptionSetter set) =>
            new VrOptionVM(VrOptionVM.Bool, name, desc) { Key = key, Get = s => get(s), Set = set };

        private static VrOptionVM Slider(string name, string desc, string key, float min, float max, string format,
                                         Func<BvrOverlayState, float> get, VrOptionSetter set, float step = 0f) =>
            new VrOptionVM(VrOptionVM.Number, name, desc)
            {
                Key = key, Min = min, Max = max, Get = get, Set = set, Step = step,
                Format = v => string.Format(CultureInfo.InvariantCulture, format, v),
            };

        private static VrOptionVM Pick(string name, string desc, string key, string[] labels,
                                       Func<BvrOverlayState, float> get, VrOptionSetter set) =>
            new VrOptionVM(VrOptionVM.Choice, name, desc) { Key = key, Get = get, Set = set }.Choices(labels);

        private static VrOptionVM Act(string name, string desc, string button, VrOptionSetter set) =>
            new VrOptionVM(VrOptionVM.Button, name, desc) { ActionName = button, Set = set };

        private static VrOptionVM Text(Func<BvrOverlayState, string> text, Func<BvrOverlayState, bool> visible = null) =>
            new VrOptionVM(VrOptionVM.Info, string.Empty, null) { TextOf = text, VisibleWhen = visible };

        private static int B(bool v) => v ? 1 : 0;

        /// <summary>TEST 1265/1266: quad views presets - the size of the sharp box as a fraction
        /// of each eye axis (native quad_box), and since TEST 1332 the outer resolution (quad_scale)
        /// set to the same value, so the box stays at full detail.
        /// Read by the native side at launch.</summary>
        private static readonly string[] QuadPresets = { "Off", "Wide", "Balanced", "Narrow" };
        private static readonly float[] QuadBoxes = { 0f, 0.6f, 0.5f, 0.4f };

        private static float QuadPreset()
        {
            if (VrConfig.Float("quad_views", 0f) < 2f)
                return 0f;
            float box = QuadBox();
            return box >= 0.55f ? 1f : box >= 0.45f ? 2f : 3f;
        }

        private static void SetQuadPreset(ref BvrOverlayState s, int preset)
        {
            preset = Math.Max(0, Math.Min(3, preset));
            bool running = QuadLive(0f, 0f);   // native's own state: 0 0 changes nothing
            if (preset != 0 && !QuadOn() && _vm != null && !VrConfig.Bool("quad_warning_seen", false))
                _vm.ShowQuadWarning = true;    // turned on from Off: the crash warning
            VrConfig.Save("quad_views", preset == 0 ? "0" : "2");
            if (preset != 0)
            {
                VrConfig.Save("quad_outline", "0");
                SetQuadBox(QuadBoxes[preset]);
                // TEST 1332: the outer resolution goes with the box (= box: the box at full detail)
                if (Math.Abs(QuadScale() - QuadBoxes[preset]) > 0.001f)
                    SetQuadScale(ref s, QuadBoxes[preset]);
            }

            // TEST 1284: on/off without a restart - the same eye rebuild as the
            // outer resolution (a short black flash); with no session, applied at once.
            bool on = preset != 0;
            if (on == running)
                return;
            bool rebuild = false;
            try
            {
                rebuild = NativeMethods.bvr_set_quad_on(on ? 1 : 0) == (int)BvrStatus.Ok;
            }
            catch (EntryPointNotFoundException)
            {
                VrLog.Info("VR settings: quad views " + (on ? "on" : "off") + " - restart the game to apply.");
                return;
            }
            if (rebuild)
                ApplyCrop(ref s);
            VrLog.Info("VR settings: quad views " + (on ? "on" : "off")
                       + (rebuild ? " (rebuilding the eye images)." : " (applied before the headset session)."));
        }

        private static VrOptionVM QuadSlider(VrOptionVM o)
        {
            o.Live = false;   // applied on let-go: one cfg write, one rebuild
            o.VisibleWhen = s => QuadOn() && VrConfig.Bool("quad_advanced", false);
            return o;
        }

        private static float QuadBox() => VrConfig.Float("quad_box", VrConfig.Float("quad_scale", 0.5f));
        private static float QuadScale() => VrConfig.Float("quad_scale", 0.5f);
        private static bool QuadOn() => VrConfig.Float("quad_views", 0f) >= 2f;

        /// <summary>TEST 1266: true when this launch runs quad views, so sizes apply live.</summary>
        private static bool QuadLive(float box, float scale)
        {
            try
            {
                return NativeMethods.bvr_set_quad(box, scale) == (int)BvrStatus.Ok;
            }
            catch (EntryPointNotFoundException)
            {
                return false;   // a native DLL without quad views
            }
        }

        private static void SetQuadBox(float box)
        {
            string text = box.ToString("0.00", CultureInfo.InvariantCulture);
            VrConfig.Save("quad_box", text);
            bool live = QuadLive(box, 0f);
            VrLog.Info("VR settings: quad views sharp box " + text + " of the eye"
                       + (live ? " (live)." : " - restart the game to apply."));
        }

        /// <summary>TEST 1280: where the sharp box sits - follows the eye gaze (any OpenXR eye
        /// tracker; PSVR2 through PSVR2Toolkit), moved toward the nose in both eyes and down.
        /// Native quad_eye / quad_box_inward / quad_box_down, applied next frame.</summary>
        private static void SetQuadPlace(string key, float value)
        {
            // quad_eye is a bool: VrConfig.Bool reads "0.00" as ON
            string text = key == "quad_eye" ? (value > 0.5f ? "1" : "0")
                                            : value.ToString("0.00", CultureInfo.InvariantCulture);
            VrConfig.Save(key, text);
            try
            {
                NativeMethods.bvr_set_quad_place(VrConfig.Bool("quad_eye", true) ? 1 : 0,
                    VrConfig.Float("quad_box_inward", 0f), VrConfig.Float("quad_box_down", 0f));
            }
            catch (EntryPointNotFoundException)
            {
                // a native DLL without TEST 1280: the cfg applies at the next launch
            }
            VrLog.Info("VR settings: quad views " + key + " = " + text + ".");
        }

        private static void SetQuadScale(ref BvrOverlayState s, float scale)
        {
            string text = scale.ToString("0.00", CultureInfo.InvariantCulture);
            VrConfig.Save("quad_scale", text);
            bool live = QuadLive(0f, scale);
            if (live)
                ApplyCrop(ref s);   // same rebuild as the crop sliders: a short black flash
            VrLog.Info("VR settings: quad views outer resolution " + text + " of the eye"
                       + (live ? " (rebuilding the eye images)." : " - restart the game to apply."));
        }
        private static bool On(float v) => v > 0.5f;

        private static readonly int[] StereoModes = { (int)VrRenderMode.Mode.Afr, (int)VrRenderMode.Mode.DepthReproject, (int)VrRenderMode.Mode.NativeStereo };
        private static readonly int[] DlssPresets = { 0, 10, 11, 12, 13, -1 };

        private static bool Motion(BvrOverlayState s) =>
            s.MotionHands != 0 && s.MotionMelee != 0 && s.PhysicalCombat != 0 && s.BodyIk != 0;

        private static bool HolsterTabOn(BvrOverlayState s) => (s.HolsterClassic & 0xFF) != VrHolsterView.ModeClassic;

        private static void ApplyCrop(ref BvrOverlayState s)
        {
            if (s.ResolutionState != 1)
                s.ResolutionApply = 1;     // letting go of a crop slider rebuilds the eye images (TEST 770)
        }

        private static string[] Slots(BvrOverlayState s, string last)
        {
            string[] names = { s.ToolSlot0, s.ToolSlot1, s.ToolSlot2, s.ToolSlot3 };
            var labels = new List<string>();
            for (int i = 0; i < 4; i++)
                labels.Add((i + 1) + ": " + (string.IsNullOrEmpty(names[i]) ? "(empty)" : names[i]));
            if (last != null)
                labels.Add(last);
            return labels.ToArray();
        }

        /// <summary>Reset's value for keys the default cfg does not carry: the code's
        /// own default (VrHandSlots, VrGamepad, VrUiSplit).</summary>
        private static readonly Dictionary<string, string> CodeDefaults = new Dictionary<string, string>
        {
            { "left_handed", "0" }, { "middle_thumbrest", "0" }, { "ui_world_scale_deploy_markers", "0.30" },
            { "holster_hip_one_each", "0" },
        };

        private static List<VrOptionCategoryVM> Catalogue()
        {
            var tabs = new List<VrOptionCategoryVM>
            {
                Graphics(), Player(), Combat(), Controls(), Interface(), Holsters(), Alignment(),
            };
            foreach (VrOptionCategoryVM tab in tabs)
                foreach (VrOptionVM o in tab.All())
                    if (o.Key != null && CodeDefaults.TryGetValue(o.Key, out string value))
                        o.Fallback = value;
            return tabs;
        }

        private static VrOptionCategoryVM Graphics()
        {
            var tab = new VrOptionCategoryVM("Graphics", Reset);

            // VrFlatMode. No Key: not saved and not reset - the game always starts in VR.
            tab.Group("VR")
                .Add(new VrOptionVM(VrOptionVM.Bool, "VR mode",
                        "Off: play on the monitor with keyboard and mouse, the game's own camera and controls. The "
                        + "headset shows the game on a screen. The controllers still work with the VR layout: press "
                        + "any controller button for it, touch the keyboard or mouse for the keyboard layout.\n\n"
                        + "Works in menus, on the campaign map and in the middle of a battle. Not saved - the game "
                        + "always starts in VR.")
                    {
                        Get = s => VrFlatMode.On ? 0f : 1f,
                        Set = (ref BvrOverlayState s, float v) => VrFlatMode.Set(!On(v)),
                    });

            tab.Group("Stereo Rendering")
                .Add(Pick("Stereo mode",
                        "How the two eyes are drawn.\n\nAFR: the eyes take turns each frame. Most stable, lightest on the GPU.\n\n"
                        + "Depth reprojection: the other eye is rebuilt from depth. Smoother motion, soft edges around near objects.\n\n"
                        + "Native stereo: both eyes fully rendered every frame. Best image, heaviest on the GPU.\n\n"
                        + "A change takes effect at the next mission.",
                        "stereo_mode", new[] { "AFR - alternate eyes", "Depth reprojection", "Native stereo - both eyes" },
                        s => Math.Max(0, Array.IndexOf(StereoModes, s.StereoMode)),
                        (ref BvrOverlayState s, float v) => s.StereoMode = StereoModes[(int)v]))
                .Add(Text(s => "Takes effect at the next mission.", s => s.StereoPending != 0));
            tab.Groups[1].Options[0].ParseShipped = t => Array.IndexOf(StereoModes, (int)VrRenderMode.Parse(t));

            var scale = Slider("Resolution scale",
                "Lower is faster, and applies at once. Raising it above the size the eye images were made at rebuilds them "
                + "when you let go - the view blacks out for a moment.",
                "render_scale", 0.40f, 2.00f, "{0:0.00}", s => s.RenderScale, (ref BvrOverlayState s, float v) => s.RenderScale = v);
            scale.Live = false;
            scale.After = () =>
            {
                if (VrResolution.CappedByLaunchSize && VrResolution.PanelState != 1)
                    VrResolution.RequestApply();
            };
            tab.Group("Resolution")
                .Add(scale)
                .Add(Text(s =>
                {
                    string state = s.ResolutionState == 1 ? "Rebuilding the eye images..."
                                 : s.ResolutionState == 3 ? "The rebuild failed - see the log. Restart to be sure of the size."
                                 : null;
                    if (state != null)
                        return state;
                    return NativeMethods.bvr_get_recommended_size(out uint w, out uint h) == (int)BvrStatus.Ok && w > 0
                        ? "Eye images now " + w + " x " + h + " per eye."
                        : "Eye image size shows once the headset is running.";
                }))
                .Add(Act("Rebuild eye images",
                        "Rebuilds the eye images at the current resolution and field of view. Dragging the resolution down is "
                        + "live already; this also gives the memory back.",
                        "Apply Now", (ref BvrOverlayState s, float v) => s.ResolutionApply = 1));
            tab.Groups[2].Options[2].EnabledWhen = s => s.ResolutionState != 1;

            tab.Group("Image Quality")
                .Add(Slider("Sharpening", "0 is off. Works with or without DLSS. CAS stops at 1.00; RCAS goes to 1.50.",
                        "sharpen", 0f, 1.5f, "{0:0.00}", s => s.Sharpen,
                        (ref BvrOverlayState s, float v) => s.Sharpen = s.SharpenMode == 1 ? v : Math.Min(1f, v)))
                .Add(Pick("Sharpener", "CAS, or RCAS (FSR): cleaner edges, spares noise.", "sharpen_mode",
                        new[] { "CAS", "RCAS (FSR)" }, s => s.SharpenMode == 1 ? 1 : 0,
                        (ref BvrOverlayState s, float v) =>
                        {
                            s.SharpenMode = (int)v;
                            if (s.SharpenMode == 0 && s.Sharpen > 1f)
                                s.Sharpen = 1f;      // TEST 791: CAS stops at 1
                        }))
                .Add(Pick("DLSS preset",
                        "Applies at once (both eyes rebuild their DLSS - one soft frame). Auto = the preset DLSS Swapper or the "
                        + "NVIDIA App set, else K.",
                        "dlss_preset", new[] { "Auto", "J", "K", "L", "M", "DLSS's own choice" },
                        s => Math.Max(0, Array.IndexOf(DlssPresets, s.DlssPreset)),
                        (ref BvrOverlayState s, float v) => s.DlssPreset = DlssPresets[(int)v]));
            tab.Groups[3].Options[2].ParseShipped = t =>
                int.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out int p) ? Array.IndexOf(DlssPresets, p) : -1;

            const string crop = "Draw less of the edge of the lens, like Virtual Desktop's FOV tangent multiplier. 1.00 is the full "
                              + "view. The edges go black and the eye images shrink with them - faster, same sharpness. Letting go "
                              + "of the slider rebuilds the eye images (a short black flash).";
            VrOptionVM Crop(string name, string key, Func<BvrOverlayState, float> get, VrOptionSetter set, bool detailed)
            {
                var o = Slider(name, crop, key, 0.5f, 1f, "{0:0.00}", get,
                    (ref BvrOverlayState s, float v) => { set(ref s, v); ApplyCrop(ref s); });
                o.Live = false;
                o.VisibleWhen = s => (s.FovCropDetailed != 0) == detailed;
                return o;
            }
            tab.Group("Field of View")
                .Add(Toggle("Detailed crop (each edge on its own)", crop, "fov_crop_detailed", s => s.FovCropDetailed,
                        (ref BvrOverlayState s, float v) =>
                        {
                            if (On(v) && s.FovCropDetailed == 0)
                            {
                                s.FovCropLeft = s.FovCropRight = s.FovCropH;     // TEST 785: nothing moves until a slider does
                                s.FovCropUp = s.FovCropDown = s.FovCropV;
                            }
                            s.FovCropDetailed = B(On(v));
                            ApplyCrop(ref s);
                        }))
                .Add(Crop("Horizontal crop", "fov_crop_h", s => s.FovCropH, (ref BvrOverlayState s, float v) => s.FovCropH = v, false))
                .Add(Crop("Vertical crop", "fov_crop_v", s => s.FovCropV, (ref BvrOverlayState s, float v) => s.FovCropV = v, false))
                .Add(Crop("Left crop (left eye, outer edge)", "fov_crop_left", s => s.FovCropLeft, (ref BvrOverlayState s, float v) => s.FovCropLeft = v, true))
                .Add(Crop("Right crop (right eye, outer edge)", "fov_crop_right", s => s.FovCropRight, (ref BvrOverlayState s, float v) => s.FovCropRight = v, true))
                .Add(Crop("Top crop", "fov_crop_up", s => s.FovCropUp, (ref BvrOverlayState s, float v) => s.FovCropUp = v, true))
                .Add(Crop("Bottom crop", "fov_crop_down", s => s.FovCropDown, (ref BvrOverlayState s, float v) => s.FovCropDown = v, true));

            tab.Group("Performance")
                .Add(Pick("Foveated rendering (NVIDIA VRS)",
                        "Shades the edges of the view at lower detail, where the lens blurs them anyway. Wide keeps the most at "
                        + "full detail; Narrow is the fastest. Native stereo only; needs an NVIDIA RTX 20 / GTX 16 or newer.",
                        "vrs", new[] { "Off", "Wide", "Balanced", "Narrow" }, s => Math.Max(0, Math.Min(3, s.Vrs)),
                        (ref BvrOverlayState s, float v) => s.Vrs = (int)v))
                .Add(Toggle("Follow my eyes (eye tracking)",
                        "The sharp area follows your gaze. Without an eye tracker it stays in the middle of the view. PSVR2 "
                        + "needs PSVR2Toolkit.",
                        "vrs_eye", s => s.VrsEye, (ref BvrOverlayState s, float v) => s.VrsEye = B(On(v))))
                .Add(Toggle("Far weapons full detail",
                        "Crafted swords and spears keep their full-detail mesh at any distance (their low-detail versions turn "
                        + "bright green in VR). Off = the game's own detail levels, from the next battle.",
                        "far_weapon_lod0", s => s.FarWeaponLod0, (ref BvrOverlayState s, float v) => s.FarWeaponLod0 = B(On(v))))
                .Add(new VrOptionVM(VrOptionVM.Choice, "Foveated rendering (quad views)",
                        "Renders the whole view at lower resolution and adds a box in the middle at full detail - a much "
                        + "higher frame rate. The preset sets the box size and the outer resolution together: Wide 60% "
                        + "of the view at 60% resolution outside, Balanced 50%, Narrow 40% (narrower = faster, a "
                        + "blurrier outside). Native stereo only. Turning it on or off rebuilds the eye images (a short "
                        + "black flash) - no restart; the box size changes at once.")
                    {
                        Key = "quad_preset", Fallback = "0",
                        ExtraInformation = "Can crash the game on some hardware. If it crashes, turn this off, or delete "
                                           + "Documents\\Mount and Blade II Bannerlord\\Configs\\BannerlordVR.cfg.",
                        Get = s => QuadPreset(), Set = (ref BvrOverlayState s, float v) => SetQuadPreset(ref s, (int)v),
                    }.Choices(QuadPresets))
                .Add(new VrOptionVM(VrOptionVM.Bool, "Eye tracked foveation",
                        "With an eye-tracked headset the sharp box moves to where you look. PSVR2 needs PSVR2Toolkit; any "
                        + "other headset whose runtime offers eye gaze works too. Without one the box stays in the middle.")
                    {
                        Key = "quad_eye", Fallback = "1", VisibleWhen = s => QuadOn(),
                        Get = s => VrConfig.Bool("quad_eye", true) ? 1f : 0f,
                        Set = (ref BvrOverlayState s, float v) => SetQuadPlace("quad_eye", On(v) ? 1f : 0f),
                    })
                .Add(new VrOptionVM(VrOptionVM.Bool, "Advanced quad views",
                        "Shows the sharp box's size, the resolution outside it, and where the box sits (toward the nose, "
                        + "lower), instead of the preset alone.")
                    {
                        Key = "quad_advanced", Fallback = "0", VisibleWhen = s => QuadOn(),
                        Get = s => VrConfig.Bool("quad_advanced", false) ? 1f : 0f,
                        Set = (ref BvrOverlayState s, float v) => VrConfig.Save("quad_advanced", On(v) ? "1" : "0"),
                    })
                .Add(new VrOptionVM(VrOptionVM.Number, "Sharp box toward the nose",
                        "Moves the box in both eyes toward the nose (+) or toward the ears (-), so the two boxes land on the "
                        + "same spot. Raise it if you see the box edge near the inner side of the lens (PSVR2).")
                    {
                        Key = "quad_box_inward", Min = -0.30f, Max = 0.30f, Step = 0.01f, Live = false,
                        VisibleWhen = s => QuadOn() && VrConfig.Bool("quad_advanced", false),
                        Get = s => VrConfig.Float("quad_box_inward", 0f),
                        Set = (ref BvrOverlayState s, float v) => SetQuadPlace("quad_box_inward", v),
                        Format = v => string.Format(CultureInfo.InvariantCulture, "{0:+0.00;-0.00;0.00}", v),
                    })
                .Add(new VrOptionVM(VrOptionVM.Number, "Sharp box lower",
                        "Moves the box down (+) or up (-) in both eyes.")
                    {
                        Key = "quad_box_down", Min = -0.30f, Max = 0.30f, Step = 0.01f, Live = false,
                        VisibleWhen = s => QuadOn() && VrConfig.Bool("quad_advanced", false),
                        Get = s => VrConfig.Float("quad_box_down", 0f),
                        Set = (ref BvrOverlayState s, float v) => SetQuadPlace("quad_box_down", v),
                        Format = v => string.Format(CultureInfo.InvariantCulture, "{0:+0.00;-0.00;0.00}", v),
                    })
                .Add(QuadSlider(Slider("Sharp box size",
                        "How much of the view the sharp box covers, per axis. Bigger = less low-resolution edge. Changes at once.",
                        "quad_box", 0.30f, 0.80f, "{0:0.00}", s => QuadBox(),
                        (ref BvrOverlayState s, float v) => SetQuadBox(v), 0.05f)))
                .Add(QuadSlider(Slider("Outer resolution",
                        "Resolution of everything outside the box, as a fraction of the eye. Lower is faster. Letting go of the "
                        + "slider rebuilds the eye images (a short black flash).",
                        "quad_scale", 0.40f, 0.90f, "{0:0.00}", s => QuadScale(), SetQuadScale, 0.05f)))
                .Add(Text(s => "Sharp box detail: " + Math.Round(100f * QuadScale() / QuadBox()) + "% of full "
                               + "(outer resolution / box size; 100% = as sharp as without quad views).",
                          s => QuadOn() && VrConfig.Bool("quad_advanced", false)));
            tab.Groups[5].Options[1].EnabledWhen = s => s.Vrs > 0;
            return tab;
        }

        private static VrOptionCategoryVM Player()
        {
            var tab = new VrOptionCategoryVM("Player", Reset);

            tab.Group("Recenter and Height")
                .Add(Act("Recenter view",
                        "Puts the view back on the body, facing where you look. Same as F10 or holding "
                        + VrGlyphs.Img("stick_l_click") + " in for 3 s. Stand up straight: it also measures your height.",
                        "Recenter", (ref BvrOverlayState s, float v) => s.Recenter = 1))
                .Add(Text(s => s.PlayerHeight > 0f
                    ? "Character size x" + s.BodyScale.ToString("0.00", CultureInfo.InvariantCulture)
                    : "Character size: the game's own (not measured yet)"))
                .Add(Act("Measure my height", "Stand up straight and press Measure. The character is scaled so its eyes are at yours.",
                        "Measure", (ref BvrOverlayState s, float v) => s.HeightMeasure = 1))
                .Add(Slider("My height", "Or set your height by hand. The character is scaled to match.", null, 1.40f, 2.20f,
                        "{0:0.00} m", s => s.PlayerHeight > 0f ? s.PlayerHeight : 1.75f,
                        (ref BvrOverlayState s, float v) => s.PlayerHeight = v))
                .Add(Act("Use the game's height", "Forget the measured height: the character keeps the game's own size.",
                        "Use Game Height", (ref BvrOverlayState s, float v) => s.PlayerHeight = 0f));

            tab.Group("World")
                .Add(Slider("World scale", "Higher makes the world look smaller.", "world_scale", 0.30f, 3.00f, "{0:0.00}",
                        s => s.WorldScale, (ref BvrOverlayState s, float v) => s.WorldScale = v))
                .Add(Slider("Body turns after",
                        "How far you can turn your head before the body turns with it. 0 turns the body with every glance.",
                        "body_turn_deadzone_deg", 0f, 180f, "{0:0} deg", s => s.BodyTurnDeg,
                        (ref BvrOverlayState s, float v) => s.BodyTurnDeg = v));

            const string head = "Adjusts the camera without moving the torso. Your hands move with the view, so they stay where you feel them.";
            tab.Group("Head Camera")
                .Add(Slider("Height on foot", head, "head_offset_up_m", -0.30f, 0.30f, "{0:0.00} m", s => s.HeadUp,
                        (ref BvrOverlayState s, float v) => s.HeadUp = v))
                .Add(Slider("Forward / back on foot", head, "head_offset_forward_m", -0.30f, 0.30f, "{0:0.00} m", s => s.HeadForward,
                        (ref BvrOverlayState s, float v) => s.HeadForward = v))
                .Add(Slider("Height on a mount", head, "head_offset_mounted_up_m", -0.30f, 0.30f, "{0:0.00} m", s => s.HeadUpMounted,
                        (ref BvrOverlayState s, float v) => s.HeadUpMounted = v))
                .Add(Slider("Forward / back on a mount", head, "head_offset_mounted_forward_m", -0.30f, 0.30f, "{0:0.00} m",
                        s => s.HeadForwardMounted, (ref BvrOverlayState s, float v) => s.HeadForwardMounted = v))
                .Add(Toggle("Limit mounted camera movement",
                        "Limits leaning while riding, including bending down toward the horse. Turn off for full, unrestricted "
                        + "head movement as in the public release.",
                        "mounted_camera_limit_enabled", s => s.MountedCameraLimited,
                        (ref BvrOverlayState s, float v) => s.MountedCameraLimited = B(On(v))));

            tab.Group("Body")
                .Add(Toggle("Improved arm IK", "Off: use the original arm posing. Arm length and dynamic length still work in both modes.",
                        "arm_ik_improved", s => s.ImprovedArmIk, (ref BvrOverlayState s, float v) => s.ImprovedArmIk = B(On(v))))
                .Add(Slider("Base arm length",
                        "The fixed arm length, or the base length when dynamic arm length is on. Joint limits still apply.",
                        "arm_length_scale", 0.80f, 1.30f, "{0:0.00}x", s => s.ArmScale,
                        (ref BvrOverlayState s, float v) => s.ArmScale = v))
                .Add(Toggle("Dynamic arm length",
                        "On: 14 even levels from 90% to 103%, waist to raised hands, with smooth transitions. Off: the base length "
                        + "at every height.",
                        "arm_length_dynamic", s => s.DynamicArmLength, (ref BvrOverlayState s, float v) => s.DynamicArmLength = B(On(v))))
                .Add(Toggle("Hand-guided upper chest rotation",
                        "Hands down: the chest follows the head up to 15 degrees. Hands forward: one-fifth response. Wider "
                        + "reaches: it turns halfway toward the hands. Off: the chest faces with the body.",
                        "chest_follow_head", s => s.ChestFollowsHead, (ref BvrOverlayState s, float v) => s.ChestFollowsHead = B(On(v))))
                .Add(Slider("Upper body weight",
                        "How slowly the chest follows its turning target. Leaning follows immediately. 0 is instant.",
                        "body_weight_s", 0f, 0.60f, "{0:0.00} s", s => s.BodyWeight,
                        (ref BvrOverlayState s, float v) => s.BodyWeight = v))
                .Add(Toggle("Hide shoulder pads, capes and scarves",
                        "Whatever you wear in the shoulders slot is not drawn for you (its shadow stays), so it cannot get in "
                        + "your face. Others still see it.",
                        "hide_shoulders", s => s.HideShoulders, (ref BvrOverlayState s, float v) => s.HideShoulders = B(On(v))));

            var hand = Pick("Main hand",
                "Where your weapon goes when no hand chose (spawning, keys, the wheel). Whichever hand takes a weapon - holster, "
                + "ground, a catch - holds it; the other gets the shield, and a bow or crossbow goes to the hand that took it.",
                "left_handed", new[] { "Right", "Left" }, s => s.LeftHanded, (ref BvrOverlayState s, float v) => s.LeftHanded = (int)v);
            hand.ParseShipped = ParseBool;
            tab.Group("Hands")
                .Add(Toggle("Five-finger hands",
                        "Your gloves bend finger by finger and close on what you hold. Off: the game's own hands.",
                        "finger_mesh", s => s.HandFingers, (ref BvrOverlayState s, float v) => s.HandFingers = B(On(v))))
                .Add(hand);
            return tab;
        }

        private static VrOptionCategoryVM Combat()
        {
            var tab = new VrOptionCategoryVM("Combat", Reset);

            tab.Group("Motion Controls")
                .Add(Toggle("Motion controls (full physical combat)",
                        "On: your hands hold the weapons, swings and shield blocks land for real, and your body and room-scale "
                        + "steps follow you. Off: the game's own combat on the trigger and sticks.",
                        "motion_hands", s => B(Motion(s)),
                        (ref BvrOverlayState s, float v) => s.MotionHands = s.MotionMelee = s.PhysicalCombat = s.BodyIk = B(On(v))));

            var physics = Toggle("Enemy physics",
                "On: blades meet the bodies they touch - stabs stay in, blades stop and recoil, ragdolls and dismemberment. "
                + "Off: the mod's own physical combat.",
                null, s => s.EnemyPhysics == 1 ? 1 : 0, (ref BvrOverlayState s, float v) => s.EnemyPhysics = B(On(v)));
            physics.VisibleWhen = s => s.EnemyPhysics >= 0;
            physics.EnabledWhen = Motion;
            var vanilla = Toggle("Vanilla death on swing kills",
                "On: an enemy killed by a swing plays the game's own death animation, no ragdoll. A rider always does. Off: a "
                + "swing's kill falls as a ragdoll.",
                null, s => s.EnemySwingVanillaDeath == 1 ? 1 : 0,
                (ref BvrOverlayState s, float v) => s.EnemySwingVanillaDeath = B(On(v)));
            vanilla.VisibleWhen = s => s.EnemyPhysics >= 0 && s.EnemySwingVanillaDeath >= 0;
            vanilla.EnabledWhen = s => Motion(s) && s.EnemyPhysics == 1;
            // Managed only (no panel struct field): VrEnemyPhysics keeps and saves it.
            var blocking = new VrOptionVM(VrOptionVM.Bool, "Solid enemy weapons",
                "On: enemy blades are solid - your weapon stops on theirs with a clash, as with enemy physics, but without "
                + "ragdolls or physics damage. Enemy physics on uses its own.")
            {
                Key = "enemy_weapon_blocking", Fallback = "0",
                Get = s => Physics.VrEnemyPhysics.BlockPanelState == 1 ? 1f : 0f,
                Set = (ref BvrOverlayState s, float v) => Physics.VrEnemyPhysics.BlockFromPanel(On(v)),
                VisibleWhen = s => Physics.VrEnemyPhysics.BlockPanelState >= 0,
                EnabledWhen = s => Motion(s) && s.EnemyPhysics != 1,
            };

            var group = tab.Group("Physical Combat")
                .Add(physics)
                .Add(vanilla)
                .Add(blocking)
                .Add(Toggle("Toggle battle grips",
                        "Press " + VrGlyphs.Img("grip_l") + " / " + VrGlyphs.Img("grip_r")
                        + " to hold, press again to release: weapons, two-handed grips, reins and other battle holds. "
                        + "Bowstrings stay hold-to-draw, release-to-fire.",
                        "grip_toggle", s => s.GripToggle, (ref BvrOverlayState s, float v) => s.GripToggle = B(On(v))))
                .Add(Toggle("Weapon hits my own shield",
                        "On: your weapon stops on your own shield and clangs - bash it. Off: it passes through your shield.",
                        "collide_own_shield", s => s.OwnShieldBash, (ref BvrOverlayState s, float v) => s.OwnShieldBash = B(On(v))))
                .Add(Toggle("Solid world (hands, weapons, shields)",
                        "On: walls, the ground and props stop your hands, weapons and shield, and a thrust sinks into soft "
                        + "ground. Off: they pass through everything.",
                        "world", s => s.WorldCollision, (ref BvrOverlayState s, float v) => s.WorldCollision = B(On(v))))
                .Add(Toggle("Solid shafts on two-handed weapons",
                        "On: your hand touches and pushes the whole stick of a two-handed weapon or polearm, and the shaft stops "
                        + "on walls and the ground. Off: only its head is solid.",
                        "handle_body_two_handed", s => s.SolidLongShafts, (ref BvrOverlayState s, float v) => s.SolidLongShafts = B(On(v))))
                .Add(Toggle("Catch keeps the hand's spot",
                        "On: a weapon caught in the air is held where your hand closed on it. Off: it goes to its usual grip "
                        + "and alignment.",
                        "catch_keep_spot", s => s.CatchKeepsSpot, (ref BvrOverlayState s, float v) => s.CatchKeepsSpot = B(On(v))));
            foreach (VrOptionVM o in group.Options)
                if (o.EnabledWhen == null)
                    o.EnabledWhen = Motion;
            return tab;
        }

        private static VrOptionCategoryVM Controls()
        {
            var tab = new VrOptionCategoryVM("Controls", Reset);

            tab.Group("Controller")
                .Add(Pick("Controller type",
                        "Each controller keeps its own grip alignment. PSVR2 and Quest both report as Touch through SteamVR, so "
                        + "pick yours here. A new one starts from Generic.",
                        null, new[] { "Generic", "PSVR2", "Quest", "Pimax" }, s => s.GripController,
                        (ref BvrOverlayState s, float v) => s.GripController = (int)v))
                .Add(Toggle("D-pad: left thumbrest + right stick",
                        "Quest Touch: rest your left thumb on the thumbrest and push the right stick for the D-pad. The right "
                        + "stick does not turn the camera while the thumb rests there. Holding the left stick in works either way:\n"
                        + VrGlyphs.Img("dpad_up", 30) + " " + VrGlyphs.Img("dpad_down", 30) + " "
                        + VrGlyphs.Img("dpad_left", 30) + " " + VrGlyphs.Img("dpad_right", 30),
                        "dpad_thumbrest", s => s.DpadThumbrest, (ref BvrOverlayState s, float v) => s.DpadThumbrest = B(On(v))))
                .Add(Toggle("Middle mouse: right thumbrest",
                        "Quest Touch: resting your right thumb on the thumbrest holds the middle mouse button down (mouse 3).",
                        "middle_thumbrest", s => s.MiddleThumbrest, (ref BvrOverlayState s, float v) => s.MiddleThumbrest = B(On(v))));

            tab.Group("Menu Pointer")
                .Add(Slider("Pointer speed",
                        "How fast the thumbstick drags the cursor in menus, in screen widths per second. Lower is easier to "
                        + "land on a button.",
                        "stick_mouse_speed", VrStickMouse.MinSpeed, VrStickMouse.MaxSpeed, "{0:0.00}", s => s.StickMouseSpeed,
                        (ref BvrOverlayState s, float v) => s.StickMouseSpeed = v));

            tab.Group("Quick VR Panel")
                .Add(Text(s => "During play, hold " + VrGlyphs.Img("stick_l_click") + " + " + VrGlyphs.Img("stick_r_click")
                               + " (or press End) to open the quick VR panel in the headset."));
            return tab;
        }

        private static VrOptionCategoryVM Interface()
        {
            var tab = new VrOptionCategoryVM("Interface", Reset);

            var angle = Slider("Re-centre only if turned away by",
                "A new menu, popup or results screen comes in front of you only when your head is turned further than this "
                + "from the screen. 0 always re-centres.",
                "ui_recenter_angle", 0f, 180f, "{0:0} deg", s => s.UiRecenterAngle,
                (ref BvrOverlayState s, float v) => s.UiRecenterAngle = v);
            angle.EnabledWhen = s => s.UiRecenterNewScreen != 0;
            tab.Group("Menu Screen")
                .Add(Slider("Screen size", "The screen for the main menu, campaign map and pause menus.", "flat_screen_width",
                        0.60f, 8.00f, "{0:0.00} m", s => s.ScreenWidth, (ref BvrOverlayState s, float v) => s.ScreenWidth = v))
                .Add(Slider("Screen distance", "Changing distance re-centres the screen in front of you.", "flat_screen_distance",
                        0.50f, 8.00f, "{0:0.00} m", s => s.ScreenDistance, (ref BvrOverlayState s, float v) => s.ScreenDistance = v))
                .Add(Toggle("Re-centre when a new screen opens",
                        "A new menu, popup or results screen comes in front of you.", "ui_recenter_new_screen",
                        s => s.UiRecenterNewScreen, (ref BvrOverlayState s, float v) => s.UiRecenterNewScreen = B(On(v))))
                .Add(angle);

            tab.Group("Campaign Map")
                .Add(Toggle("Campaign map in VR",
                        "On: the map is a 3D table in the room. Off: the map is on the menu screen. A map already in the headset "
                        + "changes at the next campaign load.",
                        "map_stereo", s => s.MapVr, (ref BvrOverlayState s, float v) => s.MapVr = B(On(v))))
                .Add(new VrOptionVM(VrOptionVM.Bool, "Zoom with the grips",
                        "On: the grips zoom the 3D map (left out, right in) and the index triggers are the bumpers "
                        + "(right: fast-forward). Off: the index triggers zoom and the grips are the bumpers.")
                    {
                        Key = "map_zoom_grips", Fallback = "1",
                        Get = s => VrConfig.Bool("map_zoom_grips", true) ? 1f : 0f,
                        Set = (ref BvrOverlayState s, float v) => VrConfig.Save("map_zoom_grips", On(v) ? "1" : "0"),
                    })
                .Add(Slider("Map labels size", "Town, village and party labels on the 3D campaign map.", "ui_world_scale_map",
                        0.50f, 2.00f, "x{0:0.00}", s => s.UiWorldScaleMap, (ref BvrOverlayState s, float v) => s.UiWorldScaleMap = v))
                .Add(Slider("Hand UI size", "The campaign map bar on your left hand.", "hand_ui_width_m", 0.05f, 0.40f,
                        "{0:0.00} m", s => s.MapHandUiWidth, (ref BvrOverlayState s, float v) => s.MapHandUiWidth = v))
                .Add(Slider("Hand UI background", "How solid the stone panel behind the map bar and chat is. 0 is see-through; "
                        + "the bars and chat stay solid.", "hand_ui_backdrop_alpha", 0f, 1f, "{0:0.00}",
                        s => VrWristHud.BackdropAlpha,
                        (ref BvrOverlayState s, float v) =>
                        {
                            VrWristHud.BackdropAlpha = v;
                            VrConfig.Save("hand_ui_backdrop_alpha", v.ToString("0.00", CultureInfo.InvariantCulture));
                        }, 0.05f));

            var hud = tab.Group("Battle HUD")
                .Add(Toggle("Show HUD", "Health, wheels, scoreboard. The pause menu always shows.", "ui_show", s => s.UiShow,
                        (ref BvrOverlayState s, float v) => s.UiShow = B(On(v))))
                .Add(Toggle("Chat in battles",
                        "Show the chat log during combat and deployment. Campaign and town chat use the game's setting.",
                        "battle_chat", s => s.BattleChat, (ref BvrOverlayState s, float v) => s.BattleChat = B(On(v))))
                .Add(Slider("HUD size", "The HUD that stays in front of you: order bar, notifications.", "ui_overlay_width",
                        0.60f, 6.00f, "{0:0.00} m", s => s.UiWidth, (ref BvrOverlayState s, float v) => s.UiWidth = v))
                .Add(Slider("HUD distance", "How far in front of you that HUD sits.", "ui_overlay_distance", 0.50f, 6.00f,
                        "{0:0.00} m", s => s.UiDistance, (ref BvrOverlayState s, float v) => s.UiDistance = v))
                .Add(Slider("Battle markers size", "Formation and objective markers over the battlefield, on foot and at sea.",
                        "ui_world_scale_battle", 0.50f, 2.00f, "x{0:0.00}", s => s.UiWorldScaleBattle,
                        (ref BvrOverlayState s, float v) => s.UiWorldScaleBattle = v))
                .Add(Slider("Pre-battle markers size",
                        "The formation markers while you deploy. They share a layer with the palette's cards, so past the size "
                        + "the cards fit they stop growing.",
                        "ui_world_scale_deploy_markers", 0.15f, 0.60f, "x{0:0.00}", s => s.UiWorldScaleDeploy,
                        (ref BvrOverlayState s, float v) => s.UiWorldScaleDeploy = v))
                .Add(Slider("Wrist HUD size", "Health on the left wrist, kills and army strength on the right.",
                        "wrist_hud_width_m", 0.05f, 0.30f, "{0:0.00} m", s => s.WristHudWidth,
                        (ref BvrOverlayState s, float v) => s.WristHudWidth = v))
                .Add(Toggle("Hit marker", "Flashes in front of you when your hit lands. The crosshair itself stays hidden.",
                        "hud_hit_marker", s => s.HudHitMarker, (ref BvrOverlayState s, float v) => s.HudHitMarker = B(On(v))))
                .Add(Toggle("Pickup prompt",
                        "Looking at a weapon on the ground shows its name and the button that picks it up.",
                        "hud_prompts", s => s.HudPrompts, (ref BvrOverlayState s, float v) => s.HudPrompts = B(On(v))));
            for (int i = 2; i < hud.Options.Count; i++)
                hud.Options[i].EnabledWhen = s => s.UiShow != 0;      // greyed, not hidden, while the HUD is off
            tab.Groups[1].Options[1].EnabledWhen = s => s.UiShow != 0;
            tab.Groups[1].Options[2].EnabledWhen = s => s.UiShow != 0;

            // TEST 1300: the game window, for recording (OBS Game Capture). Native, live.
            tab.Group("Monitor View")
                .Add(Monitor(new VrOptionVM(VrOptionVM.Choice, "Eye",
                        "Which eye the game window shows.") { Key = "monitor_view_eye", Fallback = "0" }
                    .Choices("Left", "Right"), 0f))
                .Add(Monitor(new VrOptionVM(VrOptionVM.Choice, "Shape",
                        "16:9 fills a widescreen window or recording. Square shows more above and below, with bars at the "
                        + "sides.") { Key = "monitor_view_aspect", Fallback = "0" }
                    .Choices("16:9", "Square"), 0f))
                .Add(Monitor(new VrOptionVM(VrOptionVM.Number, "Zoom",
                        "1 shows the eye's full width. Higher crops in toward the middle, for a calmer, less wide-angle "
                        + "picture.") { Key = "monitor_view_zoom", Fallback = "1.00", Min = 1f, Max = 2.5f, Step = 0.05f,
                        Format = v => string.Format(CultureInfo.InvariantCulture, "x{0:0.00}", v) }, 1f))
                .Add(Monitor(new VrOptionVM(VrOptionVM.Bool, "Menus as in VR",
                        "On: town menus, the pause menu and the inventory float on black in the window, as in the headset. "
                        + "Off: they fill the window, flat.") { Key = "monitor_view_screens", Fallback = "1" }, 1f));
            // TEST 1301: Smoothing hidden (and forced off in native) - its lagging edges smeared.

            tab.Group("Tutorials")
                .Add(new VrOptionVM(VrOptionVM.Bool, "VR tutorials",
                        "Short pages the first time you play a battle, a naval battle, the campaign map, ride, shoot a bow "
                        + "or crossbow, or climb a ladder. A turns the page.")
                    {
                        Key = "tutorials", Fallback = "1",
                        Get = s => VrTutorial.Enabled ? 1f : 0f,
                        Set = (ref BvrOverlayState s, float v) => VrConfig.Save("tutorials", On(v) ? "1" : "0"),
                    })
                .Add(Act("Replay tutorials", "Every VR tutorial shows again, the next time its moment comes.",
                        "Replay", (ref BvrOverlayState s, float v) => VrTutorial.Replay()));
            return tab;
        }

        /// <summary>TEST 1300: a Monitor View option - read from and saved to the cfg, and
        /// handed to native at once.</summary>
        private static VrOptionVM Monitor(VrOptionVM o, float fallback)
        {
            string key = o.Key;
            bool number = o.Kind == VrOptionVM.Number;
            o.Get = s => VrConfig.Float(key, fallback);
            o.Set = (ref BvrOverlayState s, float v) =>
            {
                VrConfig.Save(key, number ? v.ToString("0.00", CultureInfo.InvariantCulture)
                                          : ((int)Math.Round(v)).ToString(CultureInfo.InvariantCulture));
                PushMonitorView();
            };
            return o;
        }

        internal static void PushMonitorView()
        {
            try
            {
                NativeMethods.bvr_set_monitor_view((int)VrConfig.Float("monitor_view_eye", 0f),
                    (int)VrConfig.Float("monitor_view_aspect", 0f), VrConfig.Float("monitor_view_zoom", 1f),
                    VrConfig.Float("monitor_view_smooth", 0.15f), VrConfig.Bool("monitor_view_screens", true) ? 1 : 0);
            }
            catch (EntryPointNotFoundException)
            {
                // a native DLL without TEST 1300: the cfg applies at the next launch
            }
        }

        private static VrOptionCategoryVM Holsters()
        {
            var tab = new VrOptionCategoryVM("Holsters", Reset);

            // 2026-11-09: "Our holsters" hidden; Original = the game's own spots (mode 2).
            var mode = Pick("Holster mode",
                "Original: every weapon where the game hangs it, with your spots and poses from below, and a stick or "
                + "thumbrest held for a shoulder's second weapon. Classic: as in v0.2.7, the tools below are off.",
                "holster_mode", new[] { "Original", "Classic holsters (v0.2.7)" },
                s => (s.HolsterClassic & 0xFF) == VrHolsterView.ModeClassic ? 1 : 0,
                (ref BvrOverlayState s, float v) =>
                    s.HolsterClassic = ((int)v == 1 ? VrHolsterView.ModeClassic : VrHolsterView.ModeGame) | (s.HolsterClassic & ~0xFF));
            mode.ParseShipped = t => int.TryParse(t, out int m) && m == VrHolsterView.ModeClassic ? 1 : 0;
            var twoSword = Toggle("Two-handed swords on the shoulders",
                "On: every two-handed sword hangs on a shoulder like the other two-handed weapons, even one the game hangs on a "
                + "hip. Off: a two-handed sword one hand can hold stays where the game hangs it. Not in classic mode.",
                "holster_twohanded_sword_shoulder", s => B((s.HolsterClassic & VrHolsterView.TwoSwordBit) != 0),
                (ref BvrOverlayState s, float v) =>
                    s.HolsterClassic = (s.HolsterClassic & ~VrHolsterView.TwoSwordBit) | (On(v) ? VrHolsterView.TwoSwordBit : 0));
            twoSword.EnabledWhen = HolsterTabOn;
            var hipOne = Toggle("Hips take one weapon each",
                "On: one weapon on each hip; a third one-handed weapon goes to a free shoulder. Off: more weapons share the "
                + "hips, each further out. Not in classic mode.",
                "holster_hip_one_each", s => B((s.HolsterClassic & VrHolsterView.HipOneBit) != 0),
                (ref BvrOverlayState s, float v) =>
                    s.HolsterClassic = (s.HolsterClassic & ~VrHolsterView.HipOneBit) | (On(v) ? VrHolsterView.HipOneBit : 0));
            hipOne.EnabledWhen = HolsterTabOn;
            tab.Group("Holster Style").Add(mode).Add(twoSword).Add(hipOne);

            Func<BvrOverlayState, bool> known = s => HolsterTabOn(s) && s.HolsterLive >= 0;
            Func<BvrOverlayState, bool> live = s => HolsterTabOn(s) && s.HolsterLive == 1;
            VrOptionVM Cmd(string name, string desc, string button, BvrHolsterCommand c, Func<BvrOverlayState, bool> when)
            {
                var o = Act(name, desc, button, (ref BvrOverlayState s, float v) => s.HolsterCommand = (int)c);
                o.EnabledWhen = when;
                return o;
            }

            var slot = Pick("1. Pick the weapon",
                "Only picks it - nothing is equipped until you press Place in My Hand. Fine Tune, Save and Revert below "
                + "work on the picked weapon.",
                null, Slots(default, null), s => Math.Max(0, Math.Min(3, s.HolsterSlot)),
                (ref BvrOverlayState s, float v) => s.HolsterSlot = (int)v);
            slot.LabelsOf = s => Slots(s, null);
            slot.EnabledWhen = HolsterTabOn;
            const string save = "Item: only this weapon. Class: every weapon of its type with no save of its own. Nothing is "
                              + "kept until you press one.";
            tab.Group("Place a Weapon")
                .Add(slot)
                .Add(Cmd("2. Put it in my hand", "The picked weapon goes in your hand. Hold it on your body where it should "
                        + "hang and hold " + VrGlyphs.Img("grip_l") + " or " + VrGlyphs.Img("grip_r")
                        + " for half a second. It goes on the shoulder or hip nearest your "
                        + "hand, in that exact pose.", "Place in My Hand", BvrHolsterCommand.Place, known))
                .Add(Text(s => s.HolsterLabel))
                .Add(Text(s => s.HolsterStatus, s => !string.IsNullOrEmpty(s.HolsterStatus)))
                .Add(Cmd("3. Save to this item", save, "Save Item", BvrHolsterCommand.SaveItem, live))
                .Add(Cmd("Save to its class", save, "Save Class", BvrHolsterCommand.SaveClass, live))
                .Add(Cmd("Revert to saved", "Back to the last saved spot and pose.", "Revert", BvrHolsterCommand.Revert, known));

            var zone = Pick("Where it hangs",
                "Automatic: the shield and heavy weapons on the shoulders, one each, the rest on the hips. A pose belongs to the "
                + "spot it was made at.",
                null, new[] { "Automatic", "Left shoulder", "Right shoulder", "Left hip", "Right hip", "Where the game hangs it" },
                s => Math.Max(0, Math.Min(5, s.HolsterZone)),
                (ref BvrOverlayState s, float v) =>
                {
                    s.HolsterZone = (int)v;
                    s.HolsterCommand = (int)BvrHolsterCommand.Zone0 + (int)v;
                });
            zone.EnabledWhen = known;
            var position = tab.Group("Fine Tune: Position").Add(zone);
            var rotation = tab.Group("Fine Tune: Rotation");
            string[] holsterNames = { "Left / right", "Back / forward", "Down / up", "Yaw", "Pitch", "Roll" };
            HolsterPose(position, rotation, holsterNames, live);
            rotation
                .Add(Cmd("Zero", "This pose back to zero - not saved yet.", "Zero", BvrHolsterCommand.Zero, live))
                .Add(Cmd("Mirror to the other side", "This pose onto the other shoulder or hip (Save keeps both).", "Mirror",
                        BvrHolsterCommand.Mirror, live));
            return tab;
        }

        private static void HolsterPose(VrOptionGroupVM position, VrOptionGroupVM rotation, string[] names,
                                        Func<BvrOverlayState, bool> live)
        {
            const string desc = "Changes show live and are not saved until you press a Save button. The arrows step finely.";
            for (int i = 0; i < 6; i++)
            {
                int k = i;
                bool turn = k >= 3;
                var row = Slider(names[k], desc, null, turn ? -180f : -0.5f, turn ? 180f : 0.5f, turn ? "{0:0.0} deg" : "{0:0.000} m",
                    s => s.HolsterValue != null ? s.HolsterValue[k] : 0f,
                    (ref BvrOverlayState s, float v) =>
                    {
                        s.HolsterValue = s.HolsterValue != null ? (float[])s.HolsterValue.Clone() : new float[6];
                        s.HolsterValue[k] = v;
                        s.HolsterCommand = (int)BvrHolsterCommand.Adjust;
                    }, turn ? 0.5f : 0.001f);
                row.EnabledWhen = live;
                (turn ? rotation : position).Add(row);
            }
        }

        private static VrOptionCategoryVM Alignment()
        {
            var tab = new VrOptionCategoryVM("Weapon Alignment", null);

            tab.Group("Pose Profile")
                .Add(Pick("Pose profile",
                        "Original: the mod's own poses. Profile 1 or 2: experiment without touching them - they start as "
                        + "Original and only differ where you saved. Old original: the poses Original had before your Profile 1 "
                        + "alignment replaced them.",
                        null, new[] { "Original", "Profile 1", "Profile 2", "Old original" }, s => s.ToolProfile,
                        (ref BvrOverlayState s, float v) => s.ToolProfile = (int)v));

            var equip = Pick("Equip",
                "Wield one of your own weapons without leaving this window - a hand pose needs the weapon in hand too.",
                null, Slots(default, "Nothing (weapons put away)"), s => s.ToolWielded >= 0 && s.ToolWielded < 4 ? s.ToolWielded : 4,
                (ref BvrOverlayState s, float v) =>
                    s.ToolCommand = v >= 4f ? (int)BvrToolCommand.Sheathe : (int)BvrToolCommand.Equip0 + (int)v);
            equip.LabelsOf = s => Slots(s, "Nothing (weapons put away)");
            tab.Group("What to Align")
                .Add(Pick("Align",
                        "Weapon in hand: where the weapon sits in your hand. Hand on the controller: where your hand sits on the "
                        + "controller. Hand holding a weapon: the drawn hand's own pose while it holds this weapon (the look only). "
                        + "Holding an arrow or a bolt, both modes align that instead; drawing the bow, Hand holding a weapon "
                        + "aligns the hand on the string.",
                        null, new[] { "Weapon in hand", "Hand on the controller", "Hand holding a weapon" }, s => s.ToolMode,
                        (ref BvrOverlayState s, float v) => s.ToolMode = (int)v))
                .Add(Pick("Hand", "Which hand to align.", null, new[] { "Main hand", "Off hand" }, s => s.ToolHand,
                        (ref BvrOverlayState s, float v) => s.ToolHand = (int)v))
                .Add(equip)
                .Add(Text(s => s.ToolLabel))
                .Add(Text(s => s.ToolStatus, s => !string.IsNullOrEmpty(s.ToolStatus)));

            Func<BvrOverlayState, bool> live = s => s.ToolLive == 1;
            var position = tab.Group("Position");
            var rotation = tab.Group("Rotation");
            const string desc = "Changes show live and are not saved until you press a Save button. The arrows step finely.";
            for (int i = 0; i < 6; i++)
            {
                int k = i;
                bool turn = k >= 3;
                var row = Slider(string.Empty, desc, null, turn ? -360f : -1.5f, turn ? 360f : 1.5f, turn ? "{0:0.0} deg" : "{0:0.000} m",
                    s => s.ToolValue != null ? s.ToolValue[k] : 0f,
                    (ref BvrOverlayState s, float v) =>
                    {
                        s.ToolValue = s.ToolValue != null ? (float[])s.ToolValue.Clone() : new float[6];
                        s.ToolValue[k] = v;
                        s.ToolCommand = (int)BvrToolCommand.Adjust;
                    }, turn ? 0.5f : 0.001f);
                string[] body = { "Left / right", "Back / forward", "Down / up" };
                row.TextOf = s => turn ? new[] { "Yaw", "Pitch", "Roll" }[k - 3]
                                       : s.ToolMode == 1 ? body[k] : new[] { "X", "Y", "Z" }[k];
                row.EnabledWhen = live;
                (turn ? rotation : position).Add(row);
            }

            VrOptionVM Cmd(string name, string desc2, string button, BvrToolCommand c, Func<BvrOverlayState, bool> when,
                           Func<BvrOverlayState, bool> visible = null)
            {
                var o = Act(name, desc2, button, (ref BvrOverlayState s, float v) => s.ToolCommand = (int)c);
                o.EnabledWhen = when;
                o.VisibleWhen = visible;
                return o;
            }
            Func<BvrOverlayState, bool> weapon = s => s.ToolMode != 1;
            const string save = "Item: only this weapon. Class: every weapon of its type that has no pose of its own. "
                              + "Saves stay usable after you drop the weapon.";
            tab.Group("Save")
                .Add(Cmd("Save to this item", save, "Save Item", BvrToolCommand.SaveItem, s => s.ToolLive >= 0, weapon))
                .Add(Cmd("Save to its class", save, "Save Class", BvrToolCommand.SaveClass, s => s.ToolLive >= 0, weapon))
                .Add(Cmd("Save hand", "Saves this hand's grip for your controller type.", "Save Hand", BvrToolCommand.SaveHand,
                        live, s => s.ToolMode == 1))
                .Add(Cmd("Zero", "This pose back to zero - not saved yet.", "Zero", BvrToolCommand.Zero, live))
                .Add(Cmd("Revert to saved", "Back to the last saved pose.", "Revert", BvrToolCommand.Revert, live));
            return tab;
        }
    }

    /// <summary>The settings window's own screen, over the main menu and the
    /// campaign map, the way the game pushes its Options screen.</summary>
    internal sealed class VrOptionsHostScreen : ScreenBase
    {
        protected override void OnInitialize()
        {
            base.OnInitialize();
            VrOptionsScreen.Attach(this, ownScreen: true);
        }

        protected override void OnFinalize()
        {
            VrOptionsScreen.Detach();
            base.OnFinalize();
        }
    }
}
