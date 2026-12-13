using System;
using System.Collections.Generic;
using HarmonyLib;
using SandBox.View.Map;
using TaleWorlds.Core;
using TaleWorlds.Engine;
using TaleWorlds.Engine.GauntletUI;
using TaleWorlds.GauntletUI;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;
using TaleWorlds.ScreenSystem;

namespace BannerlordVR.VR
{
    /// <summary>
    /// First-run VR tutorials. On the first main menu a welcome page asks whether to
    /// show them (cfg "tutorials"): A yes, B no. Then, once each: a land battle, a
    /// naval battle, the 3D campaign map, and the first mount, bow, crossbow and
    /// ladder. Pages are drawn on a display-only layer (BvrTutorial.xml) that takes no
    /// focus, so the game keeps running, low in the view so the middle stays clear.
    /// A shows the next page and closes the last; a page also moves on after
    /// tutorial_page_seconds, or as soon as the player does what it describes.
    /// Seen-flags are tut_* keys in the player's cfg, kept out of the shipped cfg so
    /// Reset to Defaults leaves them alone.
    ///
    /// Stays out of the vanilla tutorials' way: it waits (hidden, timer stopped)
    /// while a vanilla tutorial box, inquiry or other global popup is on screen, a menu
    /// or focus layer is open, during deployment, while the VR panel or VR Settings is
    /// open, and with VR off - and appears only after the way has been clear for
    /// tutorial_show_delay (1 s). The StoryMode training camp counts as a land battle.
    /// </summary>
    internal static class VrTutorial
    {
        /// <summary>What the player can do to finish a page early.</summary>
        internal enum Step { None, Holster, Shot, Helm, Bumpers, Loaded, Rope, Ladder }

        private enum Where { None, Menu, Mission, Map }

        private sealed class Page
        {
            internal readonly string Header, Body;
            internal readonly Step Until;
            internal readonly bool Holsters;

            internal Page(string header, string body, Step until = Step.None, bool holsters = false)
            {
                Header = header;
                Body = body;
                Until = until;
                Holsters = holsters;
            }
        }

        private const string LayerName = "BannerlordVRTutorial";
        private const string Welcome = "welcome";
        private const string IssuesUrl = "github.com/NotLooky/BannerlordVR/issues";

        /// <summary>The widest laid-out panel (BvrTutorial.xml) plus a margin: on the
        /// split HUD page the layer is scaled so this fits.</summary>
        private const float FitW = 1360f, FitH = 760f;

        /// <summary>The welcome, on the main menu's full window, drawn this much bigger.</summary>
        private const float WelcomeScale = 1f;

        private static readonly float PageSeconds = Math.Max(5f, VrConfig.Float("tutorial_page_seconds", 40f));

        /// <summary>A mission page is up: the HUD holds still in the room (VrUiSplit
        /// Publish, native split hold) until the head turns past ui_recenter_angle, as
        /// the pinned menus do, instead of tagging along at ui_hud_follow_deg.</summary>
        internal static bool HoldHud => Showing && _where == Where.Mission;

        /// <summary>While HoldHud: the HUD this fraction of its distance away (and of its
        /// width, so it looks the same size), and the head turn it follows past.</summary>
        internal static readonly float HudNear = Math.Max(0.3f, Math.Min(1f, VrConfig.Float("tutorial_hud_near", 0.7f)));
        internal static readonly float FollowDeg = Math.Max(5f, VrConfig.Float("tutorial_follow_deg", 45f));

        private static readonly string[] Keys = { "battle", "naval", "map", "mount", "bow", "crossbow", "ladder" };

        internal static bool Enabled => VrConfig.Bool("tutorials", true);

        private static readonly List<string> Queue = new List<string>();
        private static string _key;
        private static Page[] _pages;
        private static int _page;
        private static Where _where;
        private static Mission _mission;
        private static float _shown;
        private static bool _hit;

        /// <summary>Seconds on screen before doing the thing can end a page.</summary>
        private const float MinShown = 2f;

        /// <summary>Seconds the way must be clear (nothing blocking) before a page appears.</summary>
        private static readonly float ShowDelay = Math.Max(0f, VrConfig.Float("tutorial_show_delay", 1f));
        private static float _clearFor;

        private static GauntletLayer _layer;
        private static VrTutorialVM _vm;
        private static ScreenBase _host;
        private static int _holsterRefreshAt;

        private static bool _broken;

        // A (0) and B (1), read in VrGamepad.Hand: their own edges, so a held jump
        // never turns a page.
        private static readonly bool[] Was = new bool[2], Eaten = new bool[2], Pressed = new bool[2];

        /// <summary>True while a page is on screen.</summary>
        internal static bool Showing => _layer != null;

        /// <summary>
        /// The right controller's A (0) or B (1), before it becomes a game key. A fresh
        /// press of A while a page shows turns the page and is eaten (vanilla A is jump),
        /// and so is the rest of that press, so the game never sees it start once the
        /// page is gone. B is only taken by the welcome (its "No thanks").
        /// </summary>
        internal static bool Eat(int button, bool down)
        {
            bool edge = down && !Was[button];
            Was[button] = down;
            if (!down)
            {
                Eaten[button] = false;
                return false;
            }
            if (edge && Showing && (button == 0 || _key == Welcome || _page > 0))
            {
                Eaten[button] = true;
                Pressed[button] = true;
            }
            return Eaten[button];
        }

        /// <summary>The player did something a page asks for.</summary>
        internal static void Note(Step step)
        {
            if (_pages != null && _pages[_page].Until == step)
                _hit = true;
        }

        /// <summary>VR Settings' "Replay tutorials": every tutorial shows again.</summary>
        internal static void Replay()
        {
            VrConfig.Save("tutorials", "1");
            foreach (string k in Keys)
                VrConfig.Save("tut_" + k, "0");
            Queue.Clear();
            VrLog.Info("Tutorials: all re-armed (VR Settings).");
        }

        internal static void Tick(float dt)
        {
            if (_broken)
                return;
            try
            {
                Run(dt);
                Glow(Mission.Current);
            }
            catch (Exception ex)
            {
                _broken = true;
                Detach();
                try { Glow(Mission.Current); } catch (Exception) { }   // _pages-independent: Showing is false now
                VrLog.Error("Tutorials: failed and are off for this session.", ex);
            }
        }

        private static void Run(float dt)
        {
            Mission m = Mission.Current;
            Where here = Context(m);

            if (!Enabled && _key != Welcome)
            {
                if (_pages != null)
                    Close();
                Queue.Clear();
                return;
            }

            if (_pages != null && Left(m, here))
            {
                VrLog.Info("Tutorials: \"" + _key + "\" left (its battle, map or menu is gone).");
                Close();
            }

            // Done counts even while hidden, but only once the page has been seen for a
            // moment: a crossbow can come out already loaded.
            if (_pages != null && Did(_pages[_page].Until))
                _hit = true;
            if (_pages != null && _hit && _shown >= MinShown)
                Next("done");

            bool ready = here != Where.None && !Blocked(m);

            if (_pages == null && ready)
            {
                string key = Queue.Find(k => WhereOf(k) == here);
                if (key != null)
                    Start(key, here, m);
            }

            if (_pages == null || !ready || here != _where)
            {
                Detach();   // waits, timer stopped
                Pressed[0] = Pressed[1] = false;
                _clearFor = 0f;
                return;
            }

            // A new page, or one coming back after a vanilla popup, waits until the
            // way has been clear for a moment - the press that closed theirs is over.
            if (_layer == null && (_clearFor += dt) < ShowDelay)
            {
                Pressed[0] = Pressed[1] = false;
                return;
            }

            Show(dt);
            bool a = Pressed[0], b = Pressed[1];
            Pressed[0] = Pressed[1] = false;

            if (_key == Welcome)
            {
                if (a || b)
                {
                    VrConfig.Save("tutorials", a ? "1" : "0");
                    VrLog.Info("Tutorials: " + (a ? "on" : "off") + " (welcome).");
                    Close();
                }
                return;
            }

            _shown += dt;
            if (a)
                Next("A");
            else if (b)
                Back();
            else if (_shown >= PageSeconds)
                Next("timeout");
        }

        /// <summary>B: the page before (B is eaten only when there is one).</summary>
        private static void Back()
        {
            if (_page <= 0)
                return;
            _page--;
            _shown = 0f;
            _hit = false;
            _refill = _layer != null;
        }

        /// <summary>The polled "did what the page asks": the tiller in hand, the D-pad
        /// chord used, a bumper (wheel / orders) held, the crossbow loaded and spanned,
        /// the lead rope or the ladder taken.</summary>
        private static bool Did(Step step)
        {
            switch (step)
            {
                case Step.Shot:
                    return VrBow.Drawn;    // pulling the string is enough
                case Step.Loaded:
                    return VrCrossbow.Seated && VrCrossbow.Cocked;
                case Step.Rope:
                    return VrRein.HeldBy != null;
                case Step.Ladder:
                    return VrLadder.Holds(VrHand.Left) || VrLadder.Holds(VrHand.Right);
                case Step.Helm:
                    return VrHelm.Held
                           || (VrGamepad.DpadActive
                               && (VrGamepad.IsDown(TaleWorlds.InputSystem.InputKey.ControllerLUp)
                                   || VrGamepad.IsDown(TaleWorlds.InputSystem.InputKey.ControllerLDown)
                                   || VrGamepad.IsDown(TaleWorlds.InputSystem.InputKey.ControllerLLeft)
                                   || VrGamepad.IsDown(TaleWorlds.InputSystem.InputKey.ControllerLRight)));
                case Step.Bumpers:
                    return VrMissionPhase.OrderMenuOpen
                           || VrGamepad.IsDown(TaleWorlds.InputSystem.InputKey.ControllerRBumper)
                           || VrGamepad.IsDown(TaleWorlds.InputSystem.InputKey.ControllerLBumper);
                default:
                    return false;
            }
        }

        private static Where WhereOf(string key) =>
            key == Welcome ? Where.Menu : key == "map" ? Where.Map : Where.Mission;

        /// <summary>The place this tour was for is gone: the battle ended, the map gave
        /// way to one, or the main menu was left.</summary>
        private static bool Left(Mission m, Where here) =>
            _where == Where.Mission ? !ReferenceEquals(m, _mission)
            : _where == Where.Map ? m != null
            : here != Where.Menu;

        /// <summary>Where the player is, and what that asks to be shown.</summary>
        private static Where Context(Mission m)
        {
            if (m == null)
            {
                if (GameStateManager.Current?.ActiveState is InitialState)
                {
                    if (!VrConfig.Bool("tut_" + Welcome, false) && _key != Welcome && !Queue.Contains(Welcome))
                        Queue.Insert(0, Welcome);
                    return Where.Menu;
                }
                if (!VrMapStereo.Live || !(ScreenManager.TopScreen is MapScreen))
                    return Where.None;
                Want("map");
                return Where.Map;
            }

            Agent main = m.MainAgent;
            if (main == null || !main.IsActive() || !VrMissionPhase.VrDrivesLook)
                return Where.None;

            // The training camp counts as a land battle: it is where a new player
            // first holds a weapon. Its vanilla boxes are waited for (VanillaPopup).
            if (m.IsNavalBattle)
                Want("naval");
            else if (m.Mode == MissionMode.Battle || Training(m))
                Want("battle");

            if (main.HasMount)
                Want("mount");
            EquipmentIndex slot = main.GetPrimaryWieldedItemIndex();
            ItemObject item = slot == EquipmentIndex.None ? null : main.Equipment[slot].Item;
            if (item?.ItemType == ItemObject.ItemTypeEnum.Bow)
                Want("bow");
            else if (item?.ItemType == ItemObject.ItemTypeEnum.Crossbow)
                Want("crossbow");
            if (VrLadder.Climbing(main))
                Want("ladder");
            return Where.Mission;
        }

        private static void Want(string key)
        {
            if (key != _key && !Queue.Contains(key) && !VrConfig.Bool("tut_" + key, false))
                Queue.Add(key);
        }

        private static bool Blocked(Mission m) =>
            VrFlatMode.On || VrMenu.Open || VrOptionsScreen.IsOpen || VanillaPopup()
            || (m != null && (VrMissionPhase.UiMenuOpen || VrMissionPhase.Deploying));

        private static void Start(string key, Where where, Mission m)
        {
            Queue.Remove(key);
            _key = key;
            _pages = Pages(key);
            // Nothing hanging on the holsters: no holster page to point at.
            if (!AnyHanging())
                _pages = Array.FindAll(_pages, p => p.Until != Step.Holster);
            _page = 0;
            _where = where;
            _mission = m;
            _shown = 0f;
            _hit = false;
            VrConfig.Save("tut_" + key, "1");   // seen once it shows, however it ends
            VrLog.Info("Tutorials: \"" + key + "\" (" + _pages.Length + " pages).");
        }

        private static bool AnyHanging()
        {
            for (int k = 0; k < (int)EquipmentIndex.NumAllWeaponSlots; k++)
                if (VrHolsterView.Hanging(k) != null)
                    return true;
            return false;
        }

        private static void Next(string why)
        {
            _page++;
            _shown = 0f;
            _hit = false;
            if (_page >= _pages.Length)
            {
                VrLog.Info("Tutorials: \"" + _key + "\" finished (" + why + ").");
                Close();
            }
            else
                _refill = _layer != null;   // fades out, then Fill, then back in
        }

        private static void Close()
        {
            Detach();
            _pages = null;
            _key = null;
            _mission = null;
        }

        // ===== the layer =======================================================

        /// <summary>Seconds a page takes to fade in (when it appears) or out and in
        /// again (turning to another page).</summary>
        private static readonly float FadeS = Math.Max(0.01f, VrConfig.Float("tutorial_fade_s", 0.25f));
        private static float _fade;
        private static bool _refill;

        private static void Show(float dt)
        {
            ScreenBase top = ScreenManager.TopScreen;
            if (top == null)
                return;
            if (_layer == null || !ReferenceEquals(_host, top) || !top.HasLayer(_layer))
            {
                Detach();
                _vm = new VrTutorialVM();
                _layer = new GauntletLayer(LayerName, Mission.Current != null ? 49 : 1001, false);
                _layer.LoadMovie("BvrTutorial", _vm);
                top.AddLayer(_layer);
                _host = top;
                Fill();
                _fade = 0f;
                _refill = false;
            }

            // On the split HUD page the window's UI scale would overflow it (TEST 590);
            // the panel is shrunk to fit, the way VrUiSplit sizes the world page.
            UIContext c = _layer.UIContext;
            if (c != null)
            {
                float want = ScreenManager.Scale * (_key == Welcome ? WelcomeScale : 1f);
                if (VrUiSplit.Active && VrUiSplit.HudW > 0f && VrUiSplit.HudH > 0f)
                    want = Math.Min(want, Math.Min(VrUiSplit.HudW / FitW, VrUiSplit.HudH / FitH));
                if (Math.Abs(c.ScaleModifier - want) > 1e-4f)
                    c.ScaleModifier = want;
            }

            // The whole layer fades (UIContext.ContextAlpha reaches every brush and text).
            if (_refill)
            {
                _fade -= dt / FadeS;
                if (_fade <= 0f)
                {
                    _fade = 0f;
                    _refill = false;
                    Fill();
                }
            }
            else
                _fade = Math.Min(1f, _fade + dt / FadeS);
            if (c != null)
                c.ContextAlpha = _fade * _fade * (3f - 2f * _fade);

            if (_vm.HolsterMap != null && Environment.TickCount - _holsterRefreshAt >= 0)
            {
                _holsterRefreshAt = Environment.TickCount + 250;
                _vm.HolsterMap.Refresh();
            }
        }

        private static void Fill()
        {
            if (_vm == null || _pages == null)
                return;
            Page p = _pages[_page];
            bool welcome = _key == Welcome;
            bool last = _page == _pages.Length - 1;
            _vm.Header = p.Header;
            _vm.Body = p.Body;
            _vm.PageText = _pages.Length > 1 ? (_page + 1) + " / " + _pages.Length : string.Empty;
            _vm.Footer = welcome
                ? Key("controllerrdown", FooterExtend) + " " + B("Show tutorials") + "      "
                  + Key("controllerrright", FooterExtend) + " No thanks"
                : (_page > 0 ? Key("controllerrright", FooterExtend) + " Back      " : string.Empty)
                  + Key("controllerrdown", FooterExtend) + (last ? " Close" : " Next");
            _vm.OptOutText = welcome
                ? "You can change this any time in VR Settings > Interface."
                : "Tutorials can be turned off in VR Settings > Interface.";
            // The welcome: the same size on screen as at x1.3 (900 wide), its text at x1.
            _vm.PanelWidth = welcome ? 1170f : 760f;
            _vm.Lift = welcome ? 180f : 20f;
            if (p.Holsters && _vm.HolsterMap == null)
                _vm.HolsterMap = new VrHolsterMapVM();
            _vm.ShowHolsterMap = p.Holsters;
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
                VrLog.Error("Tutorials: removing the panel failed.", ex);
            }
            _layer = null;
            _vm = null;
            _host = null;
        }

        // ===== the glow ========================================================

        /// <summary>The tutorial glow (ARGB): the engine's own contour, the outline
        /// vanilla draws round a usable thing, in warning orange. It pulses: Pulse
        /// runs smoothly from tutorial_glow_low (of full) up to full and back, once per
        /// tutorial_glow_pulse_s, on the real clock (pauses do not freeze it).</summary>
        internal const uint GlowColor = 0xFFFF7A00;
        private static readonly float PulseS = Math.Max(0.2f, VrConfig.Float("tutorial_glow_pulse_s", 1.2f));
        private static readonly float PulseLow = MathF.Clamp(VrConfig.Float("tutorial_glow_low", 0.25f), 0f, 1f);

        /// <summary>The glow colour at this moment, scaled by the pulse.</summary>
        internal static uint GlowNow
        {
            get
            {
                double t = System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;
                float k = PulseLow + (1f - PulseLow) * (0.5f - 0.5f * (float)Math.Cos(2.0 * Math.PI * t / PulseS));
                uint r = (uint)(((GlowColor >> 16) & 0xFF) * k), g = (uint)(((GlowColor >> 8) & 0xFF) * k), b = (uint)((GlowColor & 0xFF) * k);
                return 0xFF000000u | (r << 16) | (g << 8) | b;
            }
        }

        private static Dictionary<UIntPtr, GameEntity> _glowing = new Dictionary<UIntPtr, GameEntity>(),
                                                        _wanted = new Dictionary<UIntPtr, GameEntity>();
        private static Mission _glowMission;

        /// <summary>A page asking for this step is on screen.</summary>
        internal static bool Guiding(Step step) => Showing && _pages != null && _pages[_page].Until == step;

        /// <summary>Outlines what the page on screen asks the player to take, one thing
        /// at a time: the weapons on the body; the bow's string; the crossbow's seat
        /// (VrCrossbow places a glowing bolt there), then its string; the lead rope; the
        /// tiller; the ladder. Not the quiver: arrows come from behind the shoulder
        /// wherever it hangs. Each goes out with its page.</summary>
        private static void Glow(Mission m)
        {
            if (!ReferenceEquals(m, _glowMission))
            {
                _glowing.Clear();   // died with their scene: never touched again
                _glowMission = m;
            }

            _wanted.Clear();
            Agent main = m?.MainAgent;
            if (main != null && main.IsActive() && Showing && _pages != null)
            {
                switch (_pages[_page].Until)
                {
                    case Step.Holster:
                        for (int k = 0; k < (int)EquipmentIndex.NumAllWeaponSlots; k++)
                            Want(VrHolsterView.Hanging(k));
                        break;
                    case Step.Shot:
                        if (VrBow.DrawingBy == null)   // until the arrow is on it
                            Want(VrDrawnBow.Cords);
                        break;
                    case Step.Loaded:
                        if (VrCrossbow.Seated && !VrCrossbow.Cocked)
                            Want(VrDrawnBow.Cords);
                        break;
                    case Step.Rope:
                        Want(VrRope.Segments);
                        break;
                    case Step.Helm:
                        Want(VrHelm.Tiller);
                        break;
                    case Step.Ladder:
                        WeakGameEntity ladder = VrLadder.NearestLadder(main.Position);
                        if (ladder.IsValid)
                            _wanted[ladder.Pointer] = _glowing.TryGetValue(ladder.Pointer, out GameEntity known)
                                ? known : GameEntity.CreateFromWeakEntity(ladder);
                        break;
                }
            }

            foreach (KeyValuePair<UIntPtr, GameEntity> e in _glowing)
                if (!_wanted.ContainsKey(e.Key))
                    e.Value.SetContourColor(null);
            uint now = GlowNow;
            foreach (KeyValuePair<UIntPtr, GameEntity> e in _wanted)
                e.Value.SetContourColor(now, true);   // every frame: the pulse

            Dictionary<UIntPtr, GameEntity> swap = _glowing;
            _glowing = _wanted;
            _wanted = swap;
        }

        private static void Want(GameEntity e)
        {
            if (e != null)
                _wanted[e.Pointer] = e;
        }

        private static void Want(GameEntity[] list)
        {
            foreach (GameEntity e in list)
                Want(e);
        }

        // ===== vanilla =========================================================

        private static bool _vanillaLooked;
        private static System.Reflection.FieldInfo _vanillaSystem, _vanillaData;
        private static System.Reflection.PropertyInfo _vanillaVisible;
        private static string _vanillaWhy;

        /// <summary>A vanilla popup is up: its tutorial box on screen (SandBox.GauntletUI's
        /// GauntletTutorialSystem: TutorialVM.IsVisible - not merely a tutorial being
        /// current, which in the training camp it is the whole time), an inquiry, or any
        /// other global layer (scene notifications and the like) holding the focus.
        /// Reflection for the tutorial: we do not reference SandBox.GauntletUI.</summary>
        private static bool VanillaPopup()
        {
            if (!_vanillaLooked)
            {
                _vanillaLooked = true;
                Type t = AccessTools.TypeByName("SandBox.GauntletUI.Tutorial.GauntletTutorialSystem");
                _vanillaSystem = t == null ? null : AccessTools.Field(t, "Current");
                _vanillaData = t == null ? null : AccessTools.Field(t, "_dataSource");
                _vanillaVisible = _vanillaData == null ? null : AccessTools.Property(_vanillaData.FieldType, "IsVisible");
                VrLog.Info("Tutorials: vanilla tutorial box " + (_vanillaVisible != null ? "found." : "NOT found - not waited for."));
            }

            string why = null;
            object system = _vanillaSystem?.GetValue(null);
            object data = system == null ? null : _vanillaData.GetValue(system);
            if (data != null && _vanillaVisible?.GetValue(data) is bool visible && visible)
                why = "vanilla tutorial box";
            else if (InformationManager.IsAnyInquiryActive())
                why = "inquiry";
            else
            {
                ScreenLayer focus = ScreenManager.FocusedLayer;
                ScreenBase top = ScreenManager.TopScreen;
                if (focus != null && !ReferenceEquals(focus, _layer) && top != null && !top.HasLayer(focus))
                    why = "global layer " + (focus as GauntletLayer)?.Name;
            }
            if (why != _vanillaWhy)
            {
                _vanillaWhy = why;
                if (why != null && (_pages != null || Queue.Count > 0))
                    VrLog.Info("Tutorials: waiting for a vanilla popup (" + why + ").");
            }
            return why != null;
        }

        private static Mission _trainingFor;
        private static bool _training;

        /// <summary>The StoryMode training camp (its mission mode is not Battle).</summary>
        internal static bool Training(Mission m)
        {
            if (m == null)
                return false;
            if (!ReferenceEquals(m, _trainingFor))
            {
                _trainingFor = m;
                _training = false;
                foreach (MissionBehavior b in m.MissionBehaviors)
                    if (b.GetType().Name.IndexOf("TrainingField", StringComparison.Ordinal) >= 0)
                    {
                        _training = true;
                        break;
                    }
            }
            return _training;
        }

        // ===== the pages =======================================================

        /// <summary>A game pad key's icon: VrGlyphs draws the physical control the
        /// player presses for it, on their controller, with the trigger/grip swap.</summary>
        private static string Key(string key, int extend = IconExtend) =>
            "<img src=\"General\\InputKeys\\" + key + "\" extend=\"" + extend + "\">";

        /// <summary>A physical control's icon, whatever the game makes of it.</summary>
        private static string Glyph(string glyph) => VrGlyphs.Img(glyph, IconExtend);

        /// <summary>Pixels the rich text grows an icon by on each side. VrGlyphs' 14
        /// drew the buttons about twice the text's height; 3 was too small.</summary>
        private const int IconExtend = 8;

        /// <summary>The footer's A / B, beside its own smaller text (Bvr.Tutorial.Footer):
        /// at the body's size "A Next" read twice as big as everything else.</summary>
        private const int FooterExtend = 4;

        /// <summary>Bold: the "Bold" style of the Bvr.Tutorial.Text brush.</summary>
        private static string B(string text) => "<span style=\"Bold\">" + text + "</span>";

        private static Page[] Pages(string key)
        {
            string grab = Key("controllerrtrigger");   // holsters, grabs: the grip with the swap on
            switch (key)
            {
                case Welcome:
                    return new[]
                    {
                        new Page("Welcome to BannerlordVR",
                            "Thank you for playing the " + B("BannerlordVR") + " mod!\n\n"
                            + "The mod is in " + B("alpha") + ": expect bugs and rough edges. Please report any you find "
                            + "on GitHub: " + B(IssuesUrl) + "\n\n"
                            + B("VR Settings") + " is on this main menu and in every pause menu (" + Glyph("menu") + "). "
                            + "Hold " + B("both sticks in") + " for the quick VR panel.\n\n"
                            + "Would you like short " + B("VR tutorials") + " the first time you play each mode?"),
                    };

                case "battle":
                    return new[]
                    {
                        new Page("Your Weapons",
                            "Your weapons hang on your " + B("shoulders and hips") + ", " + B("glowing") + ". Reach a hand to one and press "
                            + grab + " to " + B("draw") + " it; "
                            + (VrConfig.Bool("grip_hold", true) ? "let go to " : "press again there to ") + B("put it back")
                            + ".\n\n"
                            + B("Quick-click") + " " + Glyph("trigger_r") + " on a held weapon to " + B("flip") + " it in your "
                            + "hand.", Step.Holster, holsters: true),
                        new Page("Controls",
                            "Hold " + Key("controllerrbumper") + " for the " + B("weapon wheel") + ", as in the game.\n"
                            + "Hold " + Key("controllerlbumper") + " to " + B("command your army") + ".\n\n"
                            + "View off, or the wrong height? Stand up straight and hold " + Glyph("stick_l_click") + " "
                            + VrConfig.Float("recenter_hold_seconds", 3f).ToString("0") + " s to " + B("recenter") + ".",
                            Step.Bumpers),
                    };

                case "naval":
                    return new[]
                    {
                        new Page("Sailing",
                            "Grab the glowing " + B("tiller") + " with " + grab + " to take the helm: push forward to "
                            + "steer right, pull back to steer left. The sticks still row and work the sail.\n\n"
                            + "At the helm " + Glyph("trigger_l") + " readies the " + B("ballista") + " (a red laser from "
                            + "your hand); " + Glyph("trigger_r") + " " + B("fires") + ".\n\n"
                            + B("D-pad") + " for ship orders: hold " + Glyph("stick_l_click") + " and push " + Glyph("stick_r")
                            + ".", Step.Helm),
                    };

                case "map":
                    return new[]
                    {
                        new Page("The Map Table",
                            "The campaign map is a " + B("table in your room") + ": walk around it and lean in. "
                            + Glyph("stick_l") + " " + B("slides") + " it, "
                            + Glyph(VrConfig.Bool("map_zoom_grips", true) ? "grip_l" : "trigger_l") + " "
                            + Glyph(VrConfig.Bool("map_zoom_grips", true) ? "grip_r" : "trigger_r") + " "
                            + B("zoom") + " out and in. Point and press " + Key("controllerrdown")
                            + " to " + B("travel") + " or enter a town.\n\n"
                            + "The map's bar floats above your " + B("left hand") + ": point at it and press "
                            + Key("controllerrdown") + ".\n\n"
                            + "Prefer a flat map? Turn off " + B("Campaign map in VR") + " in VR Settings > Interface."),
                    };

                case "mount":
                    return new[]
                    {
                        new Page("Riding",
                            "Grab the glowing " + B("lead rope") + " with " + grab + " in either hand: " + B("flick") + " it to speed up, "
                            + B("pull back") + " to slow down. Your other hand stays free to fight.\n\n"
                            + "Let go and the left stick rides as in the game.", Step.Rope),
                    };

                case "bow":
                    return new[]
                    {
                        new Page("Archery",
                            "Reach " + B("over your shoulder") + " and press " + grab + " to take an " + B("arrow") + ". "
                            + "Bring it to the glowing " + B("string") + ", " + B("pull back") + " and " + B("let go") + " to shoot.",
                            Step.Shot),
                    };

                case "crossbow":
                    return new[]
                    {
                        new Page("Crossbow",
                            "Reach " + B("over your shoulder") + " and press " + grab + " for a " + B("bolt") + ". Put it "
                            + "where the " + B("glowing bolt") + " sits, then grab the glowing " + B("string") + " and "
                            + B("pull it back") + ".\n\n"
                            + "Hold the crossbow by its " + B("stock") + " and aim down it. " + Glyph("trigger_r") + " "
                            + B("shoots") + ".", Step.Loaded),
                    };

                case "ladder":
                    return new[]
                    {
                        new Page("Ladders",
                            "Grab the glowing ladder with " + grab + " and " + B("pull yourself up") + " hand over hand, or keep "
                            + "using the left stick.", Step.Ladder),
                    };
            }
            return new Page[0];
        }
    }

    /// <summary>One tutorial page (module/GUI/Prefabs/BvrTutorial.xml).</summary>
    internal sealed class VrTutorialVM : ViewModel
    {
        private string _header = string.Empty, _body = string.Empty, _pageText = string.Empty,
                       _footer = string.Empty, _optOut = string.Empty;
        private float _panelWidth = 760f, _lift = 20f;
        private bool _showHolsterMap;
        private VrHolsterMapVM _holsterMap;

        [DataSourceProperty] public string Header { get => _header; set => Set(ref _header, value, nameof(Header)); }
        [DataSourceProperty] public string Body { get => _body; set => Set(ref _body, value, nameof(Body)); }
        [DataSourceProperty] public string PageText { get => _pageText; set => Set(ref _pageText, value, nameof(PageText)); }
        [DataSourceProperty] public string Footer { get => _footer; set => Set(ref _footer, value, nameof(Footer)); }
        [DataSourceProperty] public string OptOutText { get => _optOut; set => Set(ref _optOut, value, nameof(OptOutText)); }

        [DataSourceProperty] public float PanelWidth { get => _panelWidth; set => Set(ref _panelWidth, value, nameof(PanelWidth)); }
        /// <summary>From the bottom of the page: low, so the middle of the view stays clear.</summary>
        [DataSourceProperty] public float Lift { get => _lift; set => Set(ref _lift, value, nameof(Lift)); }

        [DataSourceProperty]
        public bool ShowHolsterMap
        {
            get => _showHolsterMap;
            set
            {
                if (value == _showHolsterMap)
                    return;
                _showHolsterMap = value;
                OnPropertyChangedWithValue(value, nameof(ShowHolsterMap));
            }
        }

        [DataSourceProperty]
        public VrHolsterMapVM HolsterMap
        {
            get => _holsterMap;
            set
            {
                if (value == _holsterMap)
                    return;
                _holsterMap = value;
                OnPropertyChangedWithValue(value, nameof(HolsterMap));
            }
        }

        private void Set(ref string field, string value, string name)
        {
            if (field == value)
                return;
            field = value;
            OnPropertyChangedWithValue(value, name);
        }

        private void Set(ref float field, float value, string name)
        {
            if (field == value)
                return;
            field = value;
            OnPropertyChangedWithValue(value, name);
        }

        public override void OnFinalize()
        {
            base.OnFinalize();
            _holsterMap?.OnFinalize();
        }
    }
}
