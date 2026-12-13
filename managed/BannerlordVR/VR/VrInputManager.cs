using System;
using System.Reflection;
using HarmonyLib;
using TaleWorlds.InputSystem;
using TaleWorlds.Library;

namespace BannerlordVR.VR
{
    /// <summary>
    /// Puts the VR pad in front of the game's real input manager.
    ///
    /// WHY THIS SEAM AND NOT A HANDFUL OF PATCHES
    ///
    /// Everything the game asks about a key ends up at one object:
    ///
    ///     Input.IsKeyDown(k)        -> Input.InputManager.IsKeyDown(k)
    ///     Key.GetKeyState()         -> Input.GetKeyState(k) -> InputManager...
    ///     GameKey.GetKeyState(...)  -> ControllerKey.GetKeyState()
    ///     GameAxisKey               -> AxisKey.GetKeyState()
    ///     HotKeyManager, Gauntlet, the mission controller, the map screen
    ///
    /// Input.InputManager is a single static field holding an IInputManager. Six
    /// Harmony patches on Input's static methods would cover most of that and
    /// silently miss every caller that holds Input.InputManager and asks it
    /// directly - and there are such callers. Replacing the object covers both
    /// shapes at once, and it covers code written after this was, which patches
    /// on a fixed list of methods do not.
    ///
    /// It is also reversible in one assignment, which matters for something
    /// sitting in front of all keyboard and mouse input in a game people are
    /// playing. If anything here throws, Restore() puts the original back and the
    /// keyboard is exactly as it was.
    ///
    /// EVERY MEMBER FORWARDS
    ///
    /// This implements the whole interface and forwards all of it. Only the key
    /// queries do anything, and even those OR the pad in rather than replacing the
    /// answer - the keyboard has to keep working, both because the player may want
    /// it and because losing it inside a headset is not a recoverable situation.
    ///
    /// THE MOUSE HAND-OFF
    ///
    /// GameKey.GetKeyState only honours the controller binding while
    /// Input.IsGamepadActive, and Input computes that as
    ///
    ///     IsGamepadActive = IsControllerConnected AND NOT IsMouseActive
    ///
    /// so claiming a controller is connected is not enough on its own - an active
    /// mouse cancels it. That is the whole reason IsMouseActive is overridden
    /// here, and why it is done on a timer rather than outright: a player who puts
    /// the controllers down and picks up a mouse gets it back after a few seconds,
    /// and one who never does never notices.
    /// </summary>
    public sealed class VrInputManager : IInputManager
    {
        private readonly IInputManager _inner;

        private static VrInputManager _installed;
        private static IInputManager _original;
        private static FieldInfo _field;

        private static float _lastTicks;

        /// <summary>Last frame's real keyboard/mouse keys, for VR off's layout switch.</summary>
        private static readonly bool[] KbmWas = new bool[256];
        private static bool _brokenLogged;

        private VrInputManager(IInputManager inner)
        {
            _inner = inner;
        }

        /// <summary>
        /// Wraps whatever is currently installed. Safe to call every frame - it
        /// returns immediately once it has taken, and it will not wrap itself.
        /// </summary>
        public static bool Install()
        {
            if (_installed != null)
                return true;

            if (!VrGamepad.Enabled)
                return false;

            try
            {
                // Plain reflection rather than one of Harmony's field-ref helpers.
                // Those hand back a `ref` and want a ref local to hold it, and a
                // one-shot assignment into a static field is not worth a language
                // version argument. This runs once.
                FieldInfo field = AccessTools.Field(typeof(Input), "_inputManager");
                if (field == null)
                {
                    if (!_brokenLogged)
                    {
                        _brokenLogged = true;
                        VrLog.Warn("Gamepad: Input._inputManager is not where it was, so the "
                                   + "controllers cannot drive the game. Keyboard and mouse "
                                   + "are untouched.");
                    }
                    return false;
                }

                var current = field.GetValue(null) as IInputManager;
                if (current == null)
                    return false;                 // Input.Initialize has not run yet.

                if (current is VrInputManager)
                {
                    _installed = (VrInputManager)current;
                    return true;
                }

                _original = current;
                _installed = new VrInputManager(current);
                field.SetValue(null, _installed);
                _field = field;

                VrLog.Info("Gamepad: installed in front of " + current.GetType().Name
                           + ". The Touch controllers now answer as an Xbox pad everywhere "
                           + "the game asks about one - movement, menus and dialogue alike.");
                return true;
            }
            catch (Exception ex)
            {
                if (!_brokenLogged)
                {
                    _brokenLogged = true;
                    VrLog.Error("Gamepad: could not take Input._inputManager, so the "
                                + "controllers will not drive the game. Keyboard and mouse "
                                + "are untouched.", ex);
                }
                return false;
            }
        }

        /// <summary>Puts the game's own input manager back. Shutdown, and the
        /// panic button if anything about this turns out to be a bad idea.</summary>
        public static void Restore()
        {
            if (_installed == null || _original == null || _field == null)
                return;

            try
            {
                _field.SetValue(null, _original);
                VrLog.Info("Gamepad: original input manager restored.");
            }
            catch (Exception ex)
            {
                VrLog.Error("Gamepad: could not restore the original input manager.", ex);
            }
            finally
            {
                _installed = null;
                _original = null;
            }
        }

        // --- the four that do something --------------------------------------

        /// <summary>
        /// Called by Input.Update once a frame, at the top, before anything reads
        /// a key. That makes it the right and only place to sample the
        /// controllers: every query for the rest of the frame then sees one
        /// coherent snapshot, and the edges computed from it cannot land twice.
        /// </summary>
        public void UpdateKeyData(byte[] keyData)
        {
            try
            {
                VrGamepad.Sample(Elapsed());
            }
            catch (Exception ex)
            {
                if (!_brokenLogged)
                {
                    _brokenLogged = true;
                    VrLog.Error("Gamepad: sampling failed; the pad will be quiet.", ex);
                }
            }

            _inner.UpdateKeyData(keyData);

            // A key or mouse button going down hands the layout to the keyboard
            // (VrGamepad.HasPriority); with VR off the mouse moving does too. Read
            // before the pad's keys are stamped in. In VR the laser and the stick
            // pointer move the cursor, so movement never counts there; with VR off
            // the stick pointer still does, so only while it is idle.
            if (keyData != null)
            {
                bool kbm = VrFlatMode.On && !VrStickMouse.Active
                           && Math.Abs(_inner.GetMouseMoveX()) + Math.Abs(_inner.GetMouseMoveY()) > 2f;
                int n = Math.Min(keyData.Length, KbmWas.Length);
                for (int i = 1; i < n; i++)
                {
                    // Keyboard 1..221, mouse buttons 224..228; 222/223 and 229+ are the pad's.
                    bool real = i <= 221 || (i >= 224 && i <= 228);
                    bool down = real && keyData[i] != 0;
                    kbm |= down && !KbmWas[i];
                    KbmWas[i] = down;
                }
                if (kbm)
                    VrGamepad.NoteKeyboardMouse();
            }

            // AFTER the inner call, which overwrites the array wholesale.
            if (!PanelOpen)
                VrGamepad.StampKeyData(keyData);
        }

        /// <summary>
        /// The VR panel owns the controls while it is open: the game sees no
        /// key, no stick, no mouse movement and no wheel, so a click on the panel
        /// is not also a swing and a stick push is not also a step. End (the
        /// panel's own key) and F10 (recentre) still get through.
        /// </summary>
        private static bool Blocked(InputKey key) =>
            PanelOpen && key != InputKey.End && key != InputKey.F10;

        /// <summary>This frame's wheel, for the panel - read past the block.</summary>
        /// <summary>VrMenu.Open's storage. Kept here so the first input frame of
        /// the game does not run VrMenu's static initialisers early.</summary>
        internal static bool PanelOpen;

        internal static float PanelScroll() => _installed?._inner.GetMouseDeltaZ() ?? 0f;

        // The game reads the wheel as a running TOTAL and acts on its change, so
        // zeroing it while the panel is open would land as one big scroll (a
        // weapon switch) the moment it closed. The total is held still instead,
        // and whatever turned meanwhile is subtracted from then on.
        private static float _scrollOffset;
        private static float _scrollAtOpen;
        private static bool _scrollHeld;

        public Vec2 GetKeyState(InputKey key)
        {
            if (Blocked(key))
                return Vec2.Zero;

            Vec2 real = _inner.GetKeyState(key);

            if (!VrGamepad.TryKeyState(key, out Vec2 vr))
                return real;

            // Whichever is pushed further. A physical pad and the VR one can both
            // be live, and picking the larger deflection means neither cancels the
            // other by reporting a resting zero.
            return (vr.x * vr.x + vr.y * vr.y) > (real.x * real.x + real.y * real.y) ? vr : real;
        }

        public bool IsKeyDown(InputKey key) =>
            !Blocked(key) && (_inner.IsKeyDown(key) || VrGamepad.IsDown(key));

        public bool IsKeyDownImmediate(InputKey key) =>
            !Blocked(key) && (_inner.IsKeyDownImmediate(key) || VrGamepad.IsDown(key));

        public bool IsKeyPressed(InputKey key) =>
            !Blocked(key) && (_inner.IsKeyPressed(key) || VrGamepad.IsPressed(key));

        public bool IsKeyReleased(InputKey key) =>
            !Blocked(key) && (_inner.IsKeyReleased(key) || VrGamepad.IsReleased(key));

        public bool IsControllerConnected() =>
            _inner.IsControllerConnected() || VrGamepad.Active;

        /// <summary>
        /// Reports the mouse idle while the VR pad is in use, because
        /// Input.IsGamepadActive is IsControllerConnected AND NOT IsMouseActive
        /// and the controller bindings are dead without it. See the class note.
        /// </summary>
        /// <summary>
        /// Reports the mouse idle while the VR pad is in use, because
        /// Input.IsGamepadActive is IsControllerConnected AND NOT IsMouseActive
        /// and the controller bindings are dead without it.
        ///
        /// THE STICK MOUSE NO LONGER OVERRIDES THIS.
        ///
        /// It used to claim the mouse whenever the pointer was live, which did
        /// put the interface into pointer mode - and took it out of gamepad mode
        /// at the same time, because the two are exclusive by construction. The
        /// controller stopped being a controller: the face buttons went dead in
        /// menus and the on-screen prompts turned back into keyboard glyphs.
        /// A stick that moves a cursor is still a stick, and it should not cost
        /// the pad its identity.
        ///
        /// So the pointer now moves the engine's cursor and says nothing about
        /// the mouse. Whether Gauntlet hit-tests that cursor while in gamepad
        /// mode is the open question, and it is the one thing about this that
        /// cannot be answered from outside the engine.
        /// </summary>
        public bool IsMouseActive() =>
            _inner.IsMouseActive() && !VrGamepad.HasPriority;

        public Input.ControllerTypes GetControllerType() =>
            VrGamepad.HasPriority ? Input.ControllerTypes.Xbox : _inner.GetControllerType();

        /// <summary>
        /// Seconds since the previous sample, for the idle timer.
        ///
        /// Read off the wall clock rather than taken as a parameter, because the
        /// interface method this hangs off does not carry a delta and inventing a
        /// fixed one would drift with the frame rate.
        /// </summary>
        private static float Elapsed()
        {
            float now = Environment.TickCount * 0.001f;
            float dt = _lastTicks == 0f ? 0f : now - _lastTicks;
            _lastTicks = now;

            // TickCount wraps every 49.7 days and a huge or negative delta would
            // strand the pad on the wrong side of the priority timer.
            return dt < 0f || dt > 1f ? 0f : dt;
        }

        // --- pure forwarding --------------------------------------------------

        public float GetMousePositionX() => _inner.GetMousePositionX();
        public float GetMousePositionY() => _inner.GetMousePositionY();
        public float GetMouseScrollValue()
        {
            float total = _inner.GetMouseScrollValue();
            if (PanelOpen)
            {
                if (!_scrollHeld)
                {
                    _scrollHeld = true;
                    _scrollAtOpen = total;
                }
                return _scrollAtOpen - _scrollOffset;
            }

            if (_scrollHeld)
            {
                _scrollHeld = false;
                _scrollOffset += total - _scrollAtOpen;
            }
            return total - _scrollOffset;
        }
        public bool IsAnyTouchActive() => _inner.IsAnyTouchActive();
        public void PressKey(InputKey key) => _inner.PressKey(key);
        public void ClearKeys() => _inner.ClearKeys();
        public int GetVirtualKeyCode(InputKey key) => _inner.GetVirtualKeyCode(key);
        public void SetClipboardText(string text) => _inner.SetClipboardText(text);
        public string GetClipboardText() => _inner.GetClipboardText();
        public float GetMouseMoveX() => PanelOpen ? 0f : _inner.GetMouseMoveX();
        public float GetMouseMoveY() => PanelOpen ? 0f : _inner.GetMouseMoveY();
        public float GetNormalizedMouseMoveX() => PanelOpen ? 0f : _inner.GetNormalizedMouseMoveX();
        public float GetNormalizedMouseMoveY() => PanelOpen ? 0f : _inner.GetNormalizedMouseMoveY();
        public float GetGyroX() => _inner.GetGyroX();
        public float GetGyroY() => _inner.GetGyroY();
        public float GetGyroZ() => _inner.GetGyroZ();
        public float GetMouseSensitivity() => _inner.GetMouseSensitivity();
        public float GetMouseDeltaZ() => PanelOpen ? 0f : _inner.GetMouseDeltaZ();
        public Vec2 GetResolution() => _inner.GetResolution();
        public Vec2 GetDesktopResolution() => _inner.GetDesktopResolution();
        public void SetCursorPosition(int x, int y) => _inner.SetCursorPosition(x, y);
        public void SetCursorFriction(float frictionValue) => _inner.SetCursorFriction(frictionValue);
        public InputKey[] GetClickKeys() => _inner.GetClickKeys();

        public void SetRumbleEffect(float[] lowFrequencyLevels, float[] lowFrequencyDurations,
                                    int numLowFrequencyElements, float[] highFrequencyLevels,
                                    float[] highFrequencyDurations, int numHighFrequencyElements) =>
            _inner.SetRumbleEffect(lowFrequencyLevels, lowFrequencyDurations, numLowFrequencyElements,
                                   highFrequencyLevels, highFrequencyDurations, numHighFrequencyElements);

        public void SetTriggerFeedback(byte leftTriggerPosition, byte leftTriggerStrength,
                                       byte rightTriggerPosition, byte rightTriggerStrength) =>
            _inner.SetTriggerFeedback(leftTriggerPosition, leftTriggerStrength,
                                      rightTriggerPosition, rightTriggerStrength);

        public void SetTriggerWeaponEffect(byte leftStartPosition, byte leftEnd_position,
                                           byte leftStrength, byte rightStartPosition,
                                           byte rightEndPosition, byte rightStrength) =>
            _inner.SetTriggerWeaponEffect(leftStartPosition, leftEnd_position, leftStrength,
                                          rightStartPosition, rightEndPosition, rightStrength);

        public void SetTriggerVibration(float[] leftTriggerAmplitudes, float[] leftTriggerFrequencies,
                                        float[] leftTriggerDurations, int numLeftTriggerElements,
                                        float[] rightTriggerAmplitudes, float[] rightTriggerFrequencies,
                                        float[] rightTriggerDurations, int numRightTriggerElements) =>
            _inner.SetTriggerVibration(leftTriggerAmplitudes, leftTriggerFrequencies,
                                       leftTriggerDurations, numLeftTriggerElements,
                                       rightTriggerAmplitudes, rightTriggerFrequencies,
                                       rightTriggerDurations, numRightTriggerElements);

        public void SetLightbarColor(float red, float green, float blue) =>
            _inner.SetLightbarColor(red, green, blue);
    }
}
