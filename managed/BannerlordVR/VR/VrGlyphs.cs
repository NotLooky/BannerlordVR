using System;
using System.Collections.Generic;
using System.IO;
using TaleWorlds.Engine.GauntletUI;
using TaleWorlds.Library;
using TaleWorlds.TwoDimension;

namespace BannerlordVR.VR
{
    /// <summary>Which of our glyphs (module/GUI/VrGlyphs, tools/make_vr_glyphs.py) stands
    /// for each game pad key the game draws - the physical control VrGamepad turns into
    /// that key, on the controller in use. No game types here, so MathTests can call it.</summary>
    internal static class VrGlyphMap
    {
        /// <summary>The controller kinds whose buttons are labelled differently. Anything
        /// else (Vive, WMR, simple) keeps the Touch set.</summary>
        internal const int Touch = 0, Frame = 1, Index = 2;

        /// <summary>The kind from an OpenXR interaction profile path (bvr_input_profile).</summary>
        internal static int KindOf(string profile) =>
            profile == null ? Touch
            : profile.IndexOf("frame_controller", StringComparison.Ordinal) >= 0 ? Frame
            : profile.IndexOf("index_controller", StringComparison.Ordinal) >= 0 ? Index
            : Touch;

        /// <summary>The vanilla sprite names under General\InputKeys that VrGamepad can produce.</summary>
        internal static readonly string[] Keys =
        {
            "controllerltrigger", "controllerrtrigger", "controllerlbumper", "controllerrbumper",
            "controllerrdown", "controllerrright", "controllerrleft", "controllerrup", "controllerroption",
            "controllerlstick", "controllerrstick", "controllerlthumb", "controllerrthumb",
            "controllerlup", "controllerldown", "controllerlleft", "controllerlright",
        };

        /// <summary>swap = controls_swap_trigger_grip: the grips are the game's triggers
        /// and the index triggers its bumpers. The D-pad is the left stick held in + the
        /// right stick pushed (VrGamepad) - except on a Steam Frame, whose real D-pad is the
        /// game's (null: the game's own D-pad icon). Index has A / B on BOTH controllers:
        /// the game's X / Y are the left ones. LOption and Share are never sent: null.</summary>
        internal static string GlyphFor(string key, bool swap, int kind)
        {
            if (kind == Frame && (key == "controllerlup" || key == "controllerldown"
                                  || key == "controllerlleft" || key == "controllerlright"))
                return null;
            if (kind == Index)
            {
                switch (key)
                {
                    case "controllerrdown": return "a_r";
                    case "controllerrright": return "b_r";
                    case "controllerrleft": return "a_l";
                    case "controllerrup": return "b_l";
                }
            }
            switch (key)
            {
                case "controllerltrigger": return swap ? "grip_l" : "trigger_l";
                case "controllerrtrigger": return swap ? "grip_r" : "trigger_r";
                case "controllerlbumper": return swap ? "trigger_l" : "grip_l";
                case "controllerrbumper": return swap ? "trigger_r" : "grip_r";
                case "controllerrdown": return "a";
                case "controllerrright": return "b";
                case "controllerrleft": return "x";
                case "controllerrup": return "y";
                case "controllerroption": return "menu";
                case "controllerlstick": return "stick_l";
                case "controllerrstick": return "stick_r";
                case "controllerlthumb": return "stick_l_click";
                case "controllerrthumb": return "stick_r_click";
                case "controllerlup": return "dpad_up";
                case "controllerldown": return "dpad_down";
                case "controllerlleft": return "dpad_left";
                case "controllerlright": return "dpad_right";
                default: return null;
            }
        }
    }

    /// <summary>
    /// Quest 3 button icons in place of the game's Xbox ones. Each PNG becomes a sprite
    /// named BannerlordVR\Glyphs\&lt;file&gt; (for our own &lt;img src=...&gt; hints), and the
    /// vanilla General\InputKeys\controller* names are pointed at them - so every
    /// InputKeyVisualWidget and every key hyperlink in a tip or prompt draws ours with
    /// no prefab change. Loaded the way TAOM loads its map art: an engine texture from
    /// the file, wrapped in a plain Sprite with full UVs.
    ///
    /// Installed before the main menu exists: a widget looks its sprite up only when
    /// its key changes, so each vanilla name holds a KeyGlyph that picks per draw:
    /// the game's own icon with a real game pad or the keyboard layout, otherwise ours
    /// for the controller the runtime bound (Tick reads bvr_input_profile) - a Steam
    /// Frame keeps the game's D-pad icon, Index gets left/right A and B.
    /// controls_swap_trigger_grip is read once per run, as NativeBridge does.
    /// </summary>
    internal static class VrGlyphs
    {
        internal const string Prefix = "BannerlordVR\\Glyphs\\";
        private const int Size = 120;   // the vanilla InputKeys cell
        private static bool _installed;

        internal static void Install()
        {
            if (_installed)
                return;
            _installed = true;
            try
            {
                string dir = Path.GetFullPath(Path.Combine(
                    Path.GetDirectoryName(typeof(VrGlyphs).Assembly.Location), "..", "..", "GUI", "VrGlyphs"));
                if (!Directory.Exists(dir))
                {
                    VrLog.Warn("VR glyphs: " + dir + " is missing - the game's own button icons stay.");
                    return;
                }

                Dictionary<string, Sprite> sprites = UIResourceManager.SpriteData.Sprites;
                var mine = new Dictionary<string, Sprite>();
                foreach (string file in Directory.GetFiles(dir, "*.png"))
                {
                    TaleWorlds.Engine.Texture tex = TaleWorlds.Engine.Texture.LoadTextureFromPath(Path.GetFileName(file), dir);
                    if (tex == null)
                    {
                        VrLog.Warn("VR glyphs: could not load " + file + ".");
                        continue;
                    }
                    tex.SetTextureAsAlwaysValid();
                    tex.PreloadTexture(true);
                    string name = Path.GetFileNameWithoutExtension(file);
                    var glyph = new Glyph(Prefix + name, new TaleWorlds.TwoDimension.Texture(new EngineTexture(tex)));
                    sprites[glyph.Name] = glyph;
                    mine[name] = glyph;
                }

                bool swap = _swap = VrConfig.Bool("controls_swap_trigger_grip", false);
                _mine = mine;
                int replaced = 0;
                foreach (string key in VrGlyphMap.Keys)
                {
                    string name = "General\\InputKeys\\" + key;
                    if (sprites.TryGetValue(name, out Sprite game) && game != null)
                    {
                        sprites[name] = new KeyGlyph(name, key, game);
                        replaced++;
                    }
                }
                VrLog.Info("VR glyphs: loaded " + mine.Count + " Quest icons, replaced " + replaced
                           + " game pad icons (trigger/grip swap " + (swap ? "on" : "off") + ").");
            }
            catch (Exception ex)
            {
                VrLog.Error("VR glyphs: install failed - the game's own button icons stay.", ex);
            }
        }

        /// <summary>The VR controllers are driving the game (VrGamepad.HasPriority): our
        /// icons. A real game pad, or the keyboard layout, gets the game's own. Per tick.</summary>
        internal static bool VrPad = true;

        private static bool _swap;
        private static Dictionary<string, Sprite> _mine;
        private static int _kind = VrGlyphMap.Touch, _kindVersion;
        private static int _profileAt;
        private static bool _noProfileExport;
        private static readonly System.Text.StringBuilder _profile = new System.Text.StringBuilder(128);

        internal static void Tick()
        {
            VrPad = VrGamepad.HasPriority;
            if (_noProfileExport || Environment.TickCount - _profileAt < 0)
                return;
            _profileAt = Environment.TickCount + 1000;   // once a second: a controller can wake late or change
            try
            {
                int kind = VrGlyphMap.Touch;
                string seen = null;
                for (int hand = 0; hand < 2 && kind == VrGlyphMap.Touch; hand++)
                {
                    _profile.Clear();
                    if (Interop.NativeMethods.bvr_input_profile(hand, _profile, _profile.Capacity) > 0)
                    {
                        seen = _profile.ToString();
                        kind = VrGlyphMap.KindOf(seen);
                    }
                }
                if (kind != _kind)
                {
                    _kind = kind;
                    _kindVersion++;
                    VrLog.Info("VR glyphs: " + seen + " - " + (kind == VrGlyphMap.Frame ? "Steam Frame icons (real D-pad)"
                        : kind == VrGlyphMap.Index ? "Index icons (A / B on each hand)" : "Quest icons") + ".");
                }
            }
            catch (EntryPointNotFoundException)
            {
                _noProfileExport = true;   // an older native DLL: Quest icons
            }
            catch (DllNotFoundException)
            {
                _noProfileExport = true;
            }
        }

        /// <summary>&lt;img&gt; markup for our own hints in rich text, e.g. Img("grip_l").</summary>
        internal static string Img(string glyph, int extend = 14) =>
            "<img src=\"" + Prefix + glyph + "\" extend=\"" + extend + "\">";

        private sealed class Glyph : Sprite
        {
            private readonly TaleWorlds.TwoDimension.Texture _texture;

            public Glyph(string name, TaleWorlds.TwoDimension.Texture texture)
                : base(name, Size, Size, SpriteNinePatchParameters.Empty)
            {
                _texture = texture;
            }

            public override TaleWorlds.TwoDimension.Texture Texture => _texture;
            public override Vec2 GetMinUvs() => Vec2.Zero;
            public override Vec2 GetMaxUvs() => Vec2.One;
        }

        /// <summary>A game pad key's sprite: ours or the game's, chosen at draw time, so
        /// a switch shows at once without rebuilding any widget (a widget keeps the
        /// sprite object it looked up). Both are 120x120.</summary>
        private sealed class KeyGlyph : Sprite
        {
            private readonly string _key;
            private readonly Sprite _game;
            private Sprite _ours;
            private int _version = -1;

            public KeyGlyph(string name, string key, Sprite game)
                : base(name, game.Width, game.Height, game.NinePatchParameters)
            {
                _key = key;
                _game = game;
            }

            /// <summary>Re-picked when the controller kind changes; the game's own when the
            /// VR controllers are not driving, or when we have no glyph (Frame D-pad).</summary>
            private Sprite Now
            {
                get
                {
                    if (_version != _kindVersion)
                    {
                        _version = _kindVersion;
                        string g = VrGlyphMap.GlyphFor(_key, _swap, _kind);
                        _ours = g != null && _mine != null && _mine.TryGetValue(g, out Sprite s) ? s : null;
                    }
                    return VrPad && _ours != null ? _ours : _game;
                }
            }
            public override TaleWorlds.TwoDimension.Texture Texture => Now.Texture;
            public override Vec2 GetMinUvs() => Now.GetMinUvs();
            public override Vec2 GetMaxUvs() => Now.GetMaxUvs();
        }
    }
}
