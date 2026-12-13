using System;
using BannerlordVR.Interop;
using TaleWorlds.InputSystem;
using TaleWorlds.MountAndBlade;
using TaleWorlds.Library;

namespace BannerlordVR.VR
{
    /// <summary>
    /// The Touch controllers, as an Xbox pad.
    ///
    /// WHY A PAD AND NOT A SET OF BESPOKE VR CONTROLS
    ///
    /// Because the game already has a complete, tested, remappable control scheme
    /// for a pad, and building a second one would mean re-answering every question
    /// it has already answered - what closes a menu, what accepts a dialogue line,
    /// what scrolls an inventory. Bannerlord registers its movement as
    ///
    ///     new GameAxisKey("MovementAxisX", InputKey.ControllerLStick, ...)
    ///     new GameKey(0, "Up", "Generic", InputKey.W, InputKey.ControllerLStickUp, ...)
    ///
    /// so a left stick that reports itself as ControllerLStick moves the player,
    /// and one that also reports ControllerLStickUp works the menus, with no
    /// knowledge of either on our side. Pretending to be the pad the game already
    /// supports is a much smaller claim than inventing a control scheme.
    ///
    /// WHERE THIS GETS PLUGGED IN
    ///
    /// Not here. This class only decides what the pad WOULD say; VrInputManager
    /// is what makes the game ask. See that file for why the seam is where it is.
    ///
    /// EDGES ARE OURS TO KEEP
    ///
    /// IsKeyPressed and IsKeyReleased are edge queries, and the real input manager
    /// cannot answer them for buttons it has never seen. So this holds two frames
    /// of state and computes its own edges, sampled exactly once per frame from
    /// UpdateKeyData - which the engine calls once per frame, at the top, before
    /// anything reads a key. Sampling anywhere else risks a button that is pressed
    /// twice or not at all depending on which system asked first.
    /// </summary>
    public static class VrGamepad
    {
        public static bool Enabled { get; } = VrConfig.Bool("gamepad", true);

        /// <summary>
        /// Below this a stick is at rest. Touch sticks do not return exactly zero
        /// and a character that drifts north while you are reading a menu is worse
        /// than one that needs a firm push.
        /// </summary>
        private static readonly float Deadzone = VrConfig.Float("gamepad_deadzone", 0.18f);

        /// <summary>How far a stick must go before it also counts as a DIGITAL
        /// direction. Menu navigation reads the digital keys, so this is "how far
        /// is a flick", and it wants to be well clear of the deadzone.</summary>
        private static readonly float DigitalThreshold =
            VrConfig.Float("gamepad_digital", 0.6f);

        /// <summary>Trigger travel that counts as a press for the digital
        /// ControllerLTrigger / ControllerRTrigger keys.</summary>
        private static readonly float TriggerThreshold =
            VrConfig.Float("gamepad_trigger", 0.5f);

        /// <summary>Grip travel that counts as a bumper press.</summary>
        private static readonly float GripThreshold = VrConfig.Float("gamepad_grip", 0.5f);

        // 256 because InputKey is a byte-ranged enum and the controller keys live
        // at 222..255. A flat array indexed by the key is the whole lookup.
        private const int KeyCount = 256;

        private static readonly bool[] Down = new bool[KeyCount];
        private static readonly bool[] Was = new bool[KeyCount];
        private static readonly Vec2[] Analog = new Vec2[KeyCount];

        private static bool _tracked;
        private static bool _loggedFirst;
        private static bool _broken;
        private static bool _groundGripWasDown;
        private static int _flyHoldFrames;

        /// <summary>The left stick flies the deployment camera (or just let go).
        /// The held LTrigger hides the mouse, and with it hidden the camera turns
        /// by mouse motion, so nothing may move the cursor meanwhile.</summary>
        internal static bool DeploymentFlying => _flyHoldFrames > 0;

        /// <summary>Pre-battle a physical trigger is held: the camera rises (right)
        /// or sinks (left). MissionScreen reads the bumpers for that only while the
        /// cursor is off every widget, so VrLaser parks it meanwhile.</summary>
        internal static bool DeploymentLift => _liftFrames > 0;
        private static int _liftFrames;
        private static bool _groundGripSelectedTroop;

        /// <summary>The right grip's press began on a widget (a left click) or on
        /// the ground (RT), held for the whole squeeze. OrderTroopPlacer resets a
        /// line the first frame RT is up, and a swipe toward the screen edge
        /// crosses where the palette's widgets sit on the head panel.</summary>
        private static bool _gripOnUi;
        private static bool _gripFacing;

        /// <summary>A right-grip line is being drawn on the ground; VrLaser keeps
        /// the cursor on the ground until it is let go.</summary>
        internal static bool GroundDragging { get; private set; }

        /// <summary>True when the controllers are tracking and the pad is on, so
        /// the game should be told a controller is connected.</summary>
        public static bool Active => Enabled && !_broken && _tracked;

        /// <summary>
        /// The controllers drive the game: the game sees a connected pad with the
        /// mouse inactive (VrInputManager.IsMouseActive), and the icons are ours.
        /// Drives the mouse hand-off.
        /// </summary>
        public static bool HasPriority => Active && _padLast;

        /// <summary>
        /// The layout follows the device used last, as with a real pad: a key or a
        /// mouse click (VR off: also a mouse move) gives the keyboard layout, any
        /// controller button gives ours back. Set by a controller key going down,
        /// cleared by <see cref="NoteKeyboardMouse"/>. It used to lapse after 3 s
        /// of resting hands (gamepad_priority_seconds) - every icon turned into a
        /// keyboard key while the player stood still reading.
        /// </summary>
        private static bool _padLast = true;

        internal static void NoteKeyboardMouse() => _padLast = false;

        /// <summary>1 (default) makes the stick fly the deployment camera without
        /// holding the left trigger. 0 restores the vanilla modifier.</summary>
        private static readonly bool FlyDeployment =
            VrConfig.Bool("deployment_stick_fly", true);

        /// <summary>Deployment, and the free camera after death, which flies the
        /// deployment way and so reads the stick only under the trigger too
        /// (TEST 397, FreeCameraFlightPatch).</summary>
        private static bool InDeployment() => VrMissionPhase.FlyLikeDeployment;

        /// <summary>TEST 826: a mission the player is fighting in, no menu up.</summary>
        private static bool InBattle() => Mission.Current != null
            && (VrMissionPhase.VrDrivesLook || VrFlatMode.On) && !InMenu();

        private static float _lThumbHeld, _tickDt;
        private static bool _lThumbChord;
        private static InputKey _menuKey = InputKey.Invalid;
        private const float TapSeconds = 0.35f;

        private static bool InMenu()
        {
            try
            {
                // UiMenuOpen rather than UiWantsScreen: inside a mission the flat
                // panel stays off even with the escape menu up, so asking about
                // the panel answered "no menu" for every menu opened in a battle
                // - which cost held directions their repeat exactly where a long
                // list is hardest to walk. See VrMissionPhase.UiMenuOpen.
                return Mission.Current == null || VrMissionPhase.UiMenuOpen;
            }
            catch
            {
                return false;
            }
        }

        // The raw sticks, kept as they were read so the stick mouse can steer a
        // pointer with them without going back to the native input state and
        // getting a different frame's answer than the pad did.
        private static float _lStickX, _lStickY, _rStickX, _rStickY;
        private static bool _lStickHave, _rStickHave;

        /// <summary>
        /// This frame's deflection for one stick, deadzoned exactly as the pad
        /// deadzoned it. False when that controller was not tracking.
        /// </summary>
        public static bool TryGetStick(bool right, out float x, out float y)
        {
            x = right ? _rStickX : _lStickX;
            y = right ? _rStickY : _lStickY;
            return Active && (right ? _rStickHave : _lStickHave);
        }

        /// <summary>
        /// Reads the controllers and rebuilds the key table. Called once per frame
        /// from VrInputManager.UpdateKeyData.
        /// </summary>
        public static void Sample(float dt)
        {
            if (!Enabled || _broken)
                return;
            _tickDt = Math.Max(dt, 0f);     // TEST 826: the L3 tap's clock

            try
            {
                Array.Copy(Down, Was, KeyCount);
                Array.Clear(Down, 0, KeyCount);
                Array.Clear(Analog, 0, KeyCount);

                // Cleared before the hands are read. A left controller that stopped
                // reporting would otherwise leave the modifier stuck down, and
                // the right stick would stay a D-pad with no way to release it.
                _lThumbDown = false;
                _lRestDown = false;

                _tracked = false;

                if (NativeMethods.bvr_get_input_state(out BvrInputState input) != (int)BvrStatus.Ok)
                {
                    EncyclopediaHold(false, 0f);
                    return;
                }

                // The thumbrest chord's modifier, read before either hand like L3 is.
                _lRestDown = DpadThumbrest && input.Left.IsActive != 0
                             && (NativeMethods.bvr_get_finger_touch() & VrFingerRig.TouchThumbrest) != 0;

                bool anyInput = false;

                // The calibration mode borrows the sticks and buttons to move the
                // weapon around, and a stick cannot both aim a menu cursor and
                // nudge a sword. While it is up the pad reports nothing at all -
                // which is also what stops the player walking off a cliff while
                // lining up a hilt.
                bool suppressed = VrHandCalibration.Capturing;

                if (input.Left.IsActive != 0)
                {
                    _tracked = true;
                    if (!suppressed)
                        anyInput |= Hand(input.Left, left: true);
                }

                if (input.Right.IsActive != 0)
                {
                    _tracked = true;
                    if (!suppressed)
                        anyInput |= Hand(input.Right, left: false);

                    // TEST 1005: right hand's touch set is bits 8-15.
                    if (!suppressed && MiddleThumbrest
                        && ((NativeMethods.bvr_get_finger_touch() >> 8) & VrFingerRig.TouchThumbrest) != 0)
                        Set(InputKey.MiddleMouseButton, true);
                }
                else
                {
                    _groundGripWasDown = false;
                    _groundGripSelectedTroop = false;
                    GroundDragging = false;
                }

                // TEST 443: the left stick held in recentres.
                RecentreHold(Math.Max(dt, 0f));
                HoldOrderProbe(Math.Max(dt, 0f));

                EncyclopediaHold(Down[(int)InputKey.ControllerRUp] && !VrInputManager.PanelOpen, dt);

                // THE DEPLOYMENT CAMERA FLIES WITHOUT HOLDING ANYTHING.
                //
                // Not a workaround - a deliberate change to a vanilla rule that
                // does not survive contact with a headset. MissionScreen's own
                // free-camera branch reads:
                //
                //     bool num6 = !_isGamepadActive
                //              || Mission.Mode != MissionMode.Deployment
                //              || Input.IsKeyDown(InputKey.ControllerLTrigger);
                //     if (num6) { zero.x = GetGameKeyAxis("MovementAxisX"); ... }
                //
                // So on a pad, during deployment, the movement axis is only read
                // while the left trigger is HELD - the stick otherwise belongs to
                // troop selection. On a couch that is a sensible modifier. Here
                // it means the one phase where the player is flying a camera
                // around a battlefield is the one phase the stick appears dead.
                //
                // The formation screen hides its mouse whenever this trigger is
                // held, so claim it only while the left stick is actually flying.
                if (FlyDeployment && InDeployment() && input.Left.IsActive != 0 &&
                    (Math.Abs(input.Left.ThumbstickX) >= Deadzone ||
                     Math.Abs(input.Left.ThumbstickY) >= Deadzone))
                {
                    Set(InputKey.ControllerLTrigger, true);
                    // ponytail: frame count, not seconds; ~0.15 s at 60 fps.
                    _flyHoldFrames = 10;
                }
                else if (_flyHoldFrames > 0)
                    _flyHoldFrames--;

                // Held directions step a menu more than once. See ApplyRepeat.
                ApplyRepeat(Math.Max(dt, 0f));

                // A press, not a resting finger: a key that went down this frame.
                for (int i = 0; i < KeyCount && !_padLast; i++)
                    if (Down[i] && !Was[i])
                        _padLast = true;

                if (_tracked && !_loggedFirst)
                {
                    _loggedFirst = true;
                    VrLog.Info("Gamepad: the controllers are reporting as an Xbox pad. Left "
                               + "stick moves, right stick is the right stick, triggers are "
                               + "the triggers, grips are the bumpers; A/B on the right hand "
                               + "and X/Y on the left are the four face buttons, and the left "
                               + "menu button is Start.");
                }
            }
            catch (Exception ex)
            {
                _broken = true;
                VrLog.Error("Gamepad: reading the controllers failed; the pad is off for the "
                            + "rest of the session and the keyboard is unaffected.", ex);
            }
        }

        /// <summary>
        /// One controller's contribution. Returns true if the player is touching
        /// anything on it, which is what the mouse hand-off measures.
        /// </summary>
        private static bool Hand(BvrHandState h, bool left)
        {
            bool used = false;

            // TEST 1502: a quick click of the index trigger on a held weapon flips it;
            // the press is held back from the game until it is known to be a hold.
            if (VrGrab.FlipTap(left, h))
                NativeMethods.ClearPhysicalTrigger(ref h);

            // On the map table the INDEX triggers are the game's triggers (MapZoomIn
            // RT / MapZoomOut LT) and the grips its bumpers (RB fast-forward), whatever
            // controls_swap_trigger_grip says - or, with map_zoom_grips (the default), the
            // other way round (VR Settings > Interface). The laser points with the right
            // hand there and clicks with A, so neither press is needed for it.
            if (Mission.Current == null && VrMapStereo.Live)
                NativeMethods.MapTriggerLayout(ref h, VrConfig.Bool("map_zoom_grips", true));

            Vec2 stick = ApplyDeadzone(h.ThumbstickX, h.ThumbstickY);

            // Kept for the stick mouse. The deadzoned value, not the raw one, so
            // the pointer and the pad agree about when a stick is at rest.
            if (left) { _lStickX = stick.x; _lStickY = stick.y; _lStickHave = true; }
            else      { _rStickX = stick.x; _rStickY = stick.y; _rStickHave = true; }

            // The stick pressed in. Captured before anything reads it, because
            // the LEFT one is the D-pad modifier and the left hand is sampled
            // first - so by the time the right hand runs, this is already known.
            bool thumbDown = (h.Buttons & (int)BvrButton.ThumbClick) != 0;

            // TEST 964: both sticks in is the VR panel's chord (VrMenu) - neither
            // click reaches the game. The right one is last tick's for the left.
            bool panelChord = thumbDown && (left ? _rThumbDown : _lThumbDown);
            if (left)
                _lThumbDown = thumbDown;
            else
                _rThumbDown = thumbDown;

            // TEST 826: in battle L3 is the game's CameraToggle, and the same press
            // is our recentre hold and D-pad chord - every recentre toggled the
            // camera, and the engine's camera mode took the shoulder armour out of
            // the view (mask 33 -> 32, the TEST 825 probe). There a quick tap
            // reaches the game on release; a hold or a chord never does.
            if (left && InBattle())
            {
                if (thumbDown)
                {
                    _lThumbHeld += _tickDt;
                    // TEST 1106: held with a hand at a holster, it picks the shoulder's
                    // second weapon - not the camera toggle.
                    if (_recentreDone || panelChord || Math.Abs(_rStickX) >= DigitalThreshold
                        || Math.Abs(_rStickY) >= DigitalThreshold
                        || VrHolster.AtHolster(true) || VrHolster.AtHolster(false))
                        _lThumbChord = true;
                    used = true;
                }
                else if (_lThumbHeld > 0f)
                {
                    if (!_lThumbChord && _lThumbHeld <= TapSeconds && !VrTwoHand.ThumbOwned(true))
                        Set(InputKey.ControllerLThumb, true);
                    _lThumbHeld = 0f;
                    _lThumbChord = false;
                }
            }
            // TEST 374: the main stick held in slides a two-handed grip - not R3.
            // TEST 1106: nor while a hand is at a holster (the second weapon's modifier).
            else if (thumbDown && !panelChord && !VrTwoHand.ThumbOwned(left)
                     && !VrHolster.AtHolster(true) && !VrHolster.AtHolster(false))
            {
                Set(left ? InputKey.ControllerLThumb : InputKey.ControllerRThumb, true);
                used = true;
            }

            // THE D-PAD CHORD: hold the left stick in, push the right stick.
            //
            // A Touch or Sense controller has no D-pad, and the game wants one -
            // several screens bind ControllerLUp/Down/Left/Right and nothing
            // else. Everything else on the controller is already spoken for, so
            // the only way to reach four more directions is a chord, and the
            // stick click is the last spare modifier there is.
            //
            // The right stick was chosen over the left deliberately: the left one
            // is movement, and a chord that also walked you somewhere while you
            // pressed it would be its own problem.
            //
            // dpad_thumbrest (VR panel): the left thumb RESTING on the Quest
            // thumbrest is the modifier too - no click to hold.
            bool dpad = !left && DpadModifier;

            // THE POINTER BORROWS A STICK TOO.
            //
            // Same rule as the chord, different borrower: while the stick mouse
            // is driving the cursor, this stick belongs to the cursor and to
            // nothing else. Reporting it as well meant a single push moved the
            // pointer, panned the campaign map behind the menu, AND scrolled the
            // list being pointed at - so the entry being aimed at slid out from
            // under the cursor as it arrived.
            //
            // Suppressed one frame later than the chord is, because the pointer
            // latches in the application tick while this runs from Input.Update.
            // That is one frame of stick at the moment the pointer takes hold and
            // none after it, which is the difference between a twitch and a mode.
            bool pointer = VrStickMouse.OwnsStick(left);

            // TEST 277: on the stereo map table the left stick pans the map in the
            // direction you face (VrMapStereo.SteerPan), and nothing else hears it.
            if (left && VrMapStereo.StickPans)
            {
                pointer = true;
                used |= stick.x != 0f || stick.y != 0f;
            }

            InputKey stickKey = left ? InputKey.ControllerLStick : InputKey.ControllerRStick;

            // The pad's analog answer for this stick. The physical stick is what
            // the digital directions, the D-pad chord and the stick mouse all read
            // (above and below); the ROOM-SCALE contribution is added to the
            // ANALOG ONLY. That matters: physically walking must move the
            // character without also pressing ControllerLStickUp in a menu, or
            // joining the D-pad chord as a fifth direction.
            Vec2 analog = stick;

            // TEST 653: "the pre-battle (siege) camera snaps". MissionScreen turns the
            // deployment camera at dt/0.0009 per unit of CameraAxisX while the mouse
            // shows, but with the mouse HIDDEN - which the left-stick fly does - an
            // axis past 0.9 switches it to dt/0.00045: twice as fast, ~9 deg a frame
            // (log: 7-9 deg/frame, all while flying). The right stick stays under that
            // threshold pre-battle, so a turn keeps one speed whether you fly or not.
            if (!left && VrMissionPhase.Deploying)
            {
                const float NoBoost = 0.89f;
                analog = new Vec2(Math.Max(-NoBoost, Math.Min(NoBoost, analog.x)),
                                  Math.Max(-NoBoost, Math.Min(NoBoost, analog.y)));
            }

            // TEST 296b: room scale no longer rides the left stick. ControlTick
            // zeroes any axis under 0.2 and the input path had a second deadzone
            // above that, so a slow real step came out as stop-go pulses. It is
            // added to MovementInputVector after ControlTick instead
            // (MovementInputPatch), with no deadzone in the way.

            // The analog axis is suppressed for the duration. It is the camera on
            // the right stick, and swinging the view while picking a direction
            // out of a menu is exactly what the chord exists to avoid.
            if (!dpad && !pointer && (analog.x != 0f || analog.y != 0f))
            {
                Analog[(int)stickKey] = analog;
                used = true;
            }

            if (dpad)
            {
                Set(InputKey.ControllerLLeft,  stick.x <= -DigitalThreshold);
                Set(InputKey.ControllerLRight, stick.x >= DigitalThreshold);
                Set(InputKey.ControllerLDown,  stick.y <= -DigitalThreshold);
                Set(InputKey.ControllerLUp,    stick.y >= DigitalThreshold);

                if (Math.Abs(stick.x) >= DigitalThreshold || Math.Abs(stick.y) >= DigitalThreshold)
                    used = true;

                LogDpadOnce();

                // The rest of this hand still runs - the triggers, the grip and
                // the face buttons keep working while the chord is held. Only the
                // stick itself is borrowed.
            }

            // A real D-pad (Steam Frame, left controller) is the game's D-pad as is;
            // the chord above still works too.
            if (left && (h.Buttons & (int)(BvrButton.DpadUp | BvrButton.DpadDown | BvrButton.DpadLeft | BvrButton.DpadRight)) != 0)
            {
                Set(InputKey.ControllerLUp,    (h.Buttons & (int)BvrButton.DpadUp) != 0);
                Set(InputKey.ControllerLDown,  (h.Buttons & (int)BvrButton.DpadDown) != 0);
                Set(InputKey.ControllerLLeft,  (h.Buttons & (int)BvrButton.DpadLeft) != 0);
                Set(InputKey.ControllerLRight, (h.Buttons & (int)BvrButton.DpadRight) != 0);
                used = true;
            }

            // The digital directions as well as the axis. Bannerlord binds BOTH -
            // "Up" is W or ControllerLStickUp, while "MovementAxisY" is the stick -
            // and which one a given screen reads is its business, not ours.
            //
            // These are the half that scrolled the page: a list reads
            // ControllerRStickDown as "next", not the analog axis, so suppressing
            // only the axis would have left the symptom exactly as reported.
            if (!dpad && !pointer)
            {
                Set(left ? InputKey.ControllerLStickLeft : InputKey.ControllerRStickLeft,
                    stick.x <= -DigitalThreshold);
                Set(left ? InputKey.ControllerLStickRight : InputKey.ControllerRStickRight,
                    stick.x >= DigitalThreshold);
                Set(left ? InputKey.ControllerLStickDown : InputKey.ControllerRStickDown,
                    stick.y <= -DigitalThreshold);
                Set(left ? InputKey.ControllerLStickUp : InputKey.ControllerRStickUp,
                    stick.y >= DigitalThreshold);
            }

            // Triggers keep their analog value: Bannerlord reads a trigger through
            // the same GetKeyState as a stick, so throwing the travel away here
            // would turn a squeeze into an on-off switch further down.
            // TEST 271: in a fight the trigger is a holster or nothing - the
            // vanilla Attack / Defend keys stay off unless VrHolster allows them.
            InputKey triggerKey = left ? InputKey.ControllerLTrigger : InputKey.ControllerRTrigger;
            // Pre-battle no trigger reaches the game: LTrigger hides the formation
            // screen's mouse (the left stick's fly claims it below), and RTrigger
            // is the right grip's ground click.
            // TEST 1140: the order menu's pass-through (TEST 571) is for a press made
            // IN the menu. A trigger already held when it opens - the grip on a sword,
            // under controls_swap_trigger_grip - reached the game as a vanilla Attack
            // each time a tapped HoldOrder opened the menu.
            int oi = left ? 0 : 1;
            bool tDown = h.Trigger >= TriggerThreshold;
            if (!tDown)
                _orderPress[oi] = false;
            else if (!_orderPressWas[oi])
                _orderPress[oi] = VrMissionPhase.OrderMenuOpen;
            _orderPressWas[oi] = tDown;
            bool triggerToGame = !VrMissionPhase.Deploying && VrHolster.TriggerKeyAllowed(left)
                                 && (!VrMissionPhase.OrderMenuOpen || _orderPress[oi]);
            if (h.Trigger > 0.01f)
            {
                if (triggerToGame)
                    Analog[(int)triggerKey] = new Vec2(h.Trigger, 0f);
                used = true;
            }
            Set(triggerKey, triggerToGame && h.Trigger >= TriggerThreshold);

            // Outside deployment the trigger clicks the stick pointer. During
            // deployment it only aims the laser; the right grip clicks.
            // TEST 525: while the laser is on the interface the trigger only picks
            // the pointing hand (VrLaser); A is the click, below.
            if (VrLaser.Active)
            {
                if (h.Trigger >= TriggerThreshold)
                    used = true;
            }
            else if (!VrMissionPhase.Deploying && VrStickMouse.Active && h.Trigger >= TriggerThreshold)
            {
                Set(left ? InputKey.RightMouseButton : InputKey.LeftMouseButton, true);
                used = true;
            }

            // Grip -> bumper outside deployment. During deployment the right
            // grip clicks hand UI or selects a troop under the world ray.
            // TEST 373: the hand on a crossbow's stock - its trigger (this "grip",
            // under controls_swap_trigger_grip) shoots it, and never switches weapons.
            // TEST 512: likewise the main trigger piloting a ballista or mangonel.
            bool grip = h.Grip >= GripThreshold;

            // Pre-battle the PHYSICAL triggers raise and lower the camera, on land
            // and at sea: vanilla's gamepad deployment reads RB up and LB down.
            // Not while a line is drawn: a hard squeeze of the grip half-pulls the
            // trigger on the same hand.
            bool lift = VrMissionPhase.Deploying && !GroundDragging
                        && NativeMethods.PhysicalTrigger(h) >= TriggerThreshold;
            if (VrMissionPhase.Deploying)
            {
                Set(left ? InputKey.ControllerLBumper : InputKey.ControllerRBumper, lift);
                if (lift)
                    _liftFrames = 3;
                else if (!left && _liftFrames > 0)
                    _liftFrames--;
            }

            if (!left && VrMissionPhase.Deploying)
            {
                // The PHYSICAL grip, under controls_swap_trigger_grip too.
                grip = NativeMethods.PhysicalGrip(h) >= GripThreshold;
                if (grip && !_groundGripWasDown)
                {
                    _groundGripSelectedTroop = false;
                    _gripOnUi = VrLaser.Active;
                    _gripFacing = !_gripOnUi && VrLaser.GroundActive && VrLaser.FacingArmed();
                    if (VrLaser.GroundActive && !VrLaser.Active && !_gripFacing)
                    {
                        try { _groundGripSelectedTroop = VrLaser.TrySelectGroundFormation(); }
                        catch (Exception ex) { VrLog.Error("Ground formation selection failed.", ex); }
                    }
                }
                // Facing set open: the release faces the selection where the laser
                // points, as a mouse click on the ground does.
                if (!grip && _groundGripWasDown && _gripFacing)
                {
                    try { VrLaser.FaceAtLaser(); }
                    catch (Exception ex) { VrLog.Error("Facing order by the laser failed.", ex); }
                }
                if (!grip)
                {
                    _groundGripSelectedTroop = false;
                    _gripFacing = false;
                }
                _groundGripWasDown = grip;
                // On a widget the grip is the left click. On the ground it is
                // the right trigger: OrderTroopPlacer takes either, but a left
                // click is captured by whatever widget sits under the cursor and
                // the trigger is not, so dragging a line never stalls at a panel.
                bool click = grip && !_groundGripSelectedTroop;
                Set(InputKey.LeftMouseButton, click && _gripOnUi);
                GroundDragging = click && !_gripOnUi && !_gripFacing;
                Set(InputKey.ControllerRTrigger, GroundDragging);
            }
            else
            {
                if (!left)
                {
                    _groundGripWasDown = false;
                    _groundGripSelectedTroop = false;
                    GroundDragging = false;
                }
                // TEST 1008: at a ship's helm the INDEX triggers are the ship's ballista,
                // vanilla's own pad keys - left = ToggleRangedWeaponOrderMode (LTrigger),
                // right = Attack (RTrigger), which fires it while aiming. The grips stay
                // on the tiller and the sticks steer and aim, so a ship sails and shoots
                // at once.
                bool physTrigger = NativeMethods.PhysicalTrigger(h) >= TriggerThreshold;
                bool helmTrigger = VrHelm.Piloting && physTrigger;
                // TEST 1008b probe: "at the helm the triggers only open orders".
                int ti = left ? 0 : 1;
                if (physTrigger && !_helmProbeDown[ti] && _helmProbes < 20
                    && Mission.Current?.MainAgent?.IsUsingGameObject == true)
                {
                    _helmProbes++;
                    VrLog.Info("TEST 1008 helm: " + (left ? "left" : "right") + " index trigger while using "
                               + (Mission.Current.MainAgent.CurrentlyUsedGameObject?.GetType().Name ?? "?")
                               + " - at the helm " + VrHelm.Piloting + ", sent "
                               + (helmTrigger ? (left ? "LTrigger (toggle ballista aim)" : "RTrigger (fire)")
                                              : (left ? "LBumper" : "RBumper")) + ".");
                }
                _helmProbeDown[ti] = physTrigger;
                if (helmTrigger)
                    Set(left ? InputKey.ControllerLTrigger : InputKey.ControllerRTrigger, true);
                else if (!VrMissionPhase.Deploying)
                    Set(left ? InputKey.ControllerLBumper : InputKey.ControllerRBumper,
                        grip && !VrCrossbow.TriggerOwned(left) && !VrSiege.TriggerOwned(left));
            }
            if (h.Grip >= GripThreshold)
                used = true;

            // The face buttons. Touch splits them across two controllers - X and Y
            // on the left, A and B on the right - and an Xbox pad has all four in
            // one cluster, which is the ControllerR* group. So both hands feed the
            // same four keys and nothing is lost.
            bool primary = (h.Buttons & (int)BvrButton.Primary) != 0;
            bool secondary = (h.Buttons & (int)BvrButton.Secondary) != 0;

            if (left)
            {
                Set(InputKey.ControllerRLeft, primary);    // X
                Set(InputKey.ControllerRUp, secondary);    // Y
            }
            else
            {
                // Pre-battle A is the vanilla pad's A; the right grip is the laser's click.
                // A turning a tutorial page is not also a jump, nor B answering the
                // welcome a game key (VrTutorial).
                bool tutorialA = VrTutorial.Eat(0, primary);
                bool tutorialB = VrTutorial.Eat(1, secondary);
                Set(!VrMissionPhase.Deploying && VrLaser.Active
                    ? InputKey.LeftMouseButton : InputKey.ControllerRDown, primary && !tutorialA);
                Set(InputKey.ControllerRRight, secondary && !tutorialB); // B
            }

            used |= primary || secondary;

            // Touch has one menu button, on the left hand. Start rather than Back,
            // because Start is what opens things and Back is what closes them -
            // and closing already has a face button.
            // TEST 826: in battle ControllerROption is also SelectOrderReturn (the F9
            // order) - "the pause button does a command". Escape is the pause menu
            // and nothing else there.
            // Chosen on the press and held to the release: the menu it opens ends
            // InBattle, and switching keys mid-press would read as a second press.
            if ((h.Buttons & (int)BvrButton.Menu) != 0)
            {
                if (_menuKey == InputKey.Invalid)
                    _menuKey = InBattle() ? InputKey.Escape : InputKey.ControllerROption;
                Set(_menuKey, true);
                used = true;
            }
            else if (left)
                _menuKey = InputKey.Invalid;

            return used;
        }

        /// <summary>
        /// The eight stick directions, which are the keys a menu navigates with.
        ///
        /// Only these repeat. A held trigger or a held A button means something
        /// quite different from a held direction, and re-firing their edges would
        /// turn one swing into several.
        /// </summary>
        private static readonly InputKey[] RepeatKeys =
        {
            InputKey.ControllerLStickUp,   InputKey.ControllerLStickDown,
            InputKey.ControllerLStickLeft, InputKey.ControllerLStickRight,
            InputKey.ControllerRStickUp,   InputKey.ControllerRStickDown,
            InputKey.ControllerRStickLeft, InputKey.ControllerRStickRight,

            // The D-pad too. It is held and pushed exactly as a stick direction
            // is, and a menu it steps through one item per flick would be worse
            // for being a chord rather than better.
            InputKey.ControllerLUp,        InputKey.ControllerLDown,
            InputKey.ControllerLLeft,      InputKey.ControllerLRight,
        };

        /// <summary>True while the chord is borrowing the right stick. The stick
        /// mouse asks, because a pointer that slid across the screen while the
        /// player was picking a direction would fight the thing it is for.</summary>
        public static bool DpadActive => DpadModifier && Active;

        private static bool DpadModifier => (DpadChord && _lThumbDown) || _lRestDown;

        /// <summary>0 gives the right stick back and drops the D-pad chord.</summary>
        private static readonly bool DpadChord = VrConfig.Bool("dpad_chord", true);

        /// <summary>1: the left thumbrest touched is the D-pad modifier too (Quest
        /// Touch). Off by default - a resting thumb would take the camera stick.
        /// The VR panel sets it.</summary>
        internal static bool DpadThumbrest = VrConfig.Bool("dpad_thumbrest", false);
        private static bool _lRestDown;

        /// <summary>TEST 1005: 1: the right thumbrest touched holds the middle
        /// mouse button. Off by default; the VR panel sets it.</summary>
        internal static bool MiddleThumbrest = VrConfig.Bool("middle_thumbrest", false);

        private static readonly bool[] _helmProbeDown = new bool[2];
        private static int _helmProbes;
        private static readonly bool[] _orderPress = new bool[2], _orderPressWas = new bool[2];

        // TEST 1140 probe: "HoldOrder only shows the indicators, the order menu never
        // opens". Logs what the game's order handler gates its tick on, once a press.
        private static float _holdOrderHeld;
        private static bool _holdOrderLogged;
        private static int _holdOrderProbes;

        private static void HoldOrderProbe(float dt)
        {
            Mission mission = Mission.Current;
            if (mission == null || VrMissionPhase.Deploying || !Down[(int)InputKey.ControllerLBumper])
            {
                _holdOrderHeld = 0f;
                _holdOrderLogged = false;
                return;
            }
            _holdOrderHeld += dt;
            if (_holdOrderLogged || _holdOrderHeld < 0.4f || VrMissionPhase.OrderMenuOpen || _holdOrderProbes >= 20)
                return;
            _holdOrderLogged = true;
            _holdOrderProbes++;
            try
            {
                var screen = TaleWorlds.ScreenSystem.ScreenManager.TopScreen as TaleWorlds.MountAndBlade.View.Screens.MissionScreen;
                string radial = "?";
                if (screen != null
                    && HarmonyLib.AccessTools.Field(screen.GetType(), "_objectsWithActiveRadialMenu")?.GetValue(screen)
                        is System.Collections.IEnumerable owners)
                {
                    radial = "";
                    foreach (object o in owners)
                        radial += (radial.Length > 0 ? ", " : "") + (o?.GetType().Name ?? "null");
                }
                string handler = "no order handler";
                foreach (MissionBehavior b in mission.MissionBehaviors)
                {
                    if (b.GetType().Name != "MissionGauntletSingleplayerOrderUIHandler")
                        continue;
                    object vm = HarmonyLib.AccessTools.Field(b.GetType(), "_dataSource")?.GetValue(b);
                    object layer = HarmonyLib.AccessTools.Field(b.GetType(), "_gauntletLayer")?.GetValue(b);
                    handler = "toggle shown " + (vm?.GetType().GetProperty("IsToggleOrderShown")?.GetValue(vm) ?? "?")
                              + ", holding " + (vm?.GetType().GetProperty("IsHolding")?.GetValue(vm) ?? "?")
                              + ", layer active " + ((layer as TaleWorlds.ScreenSystem.ScreenLayer)?.IsActive.ToString() ?? "?")
                              + ", hold handled " + (HarmonyLib.AccessTools.Field(b.GetType(), "_holdHandled")?.GetValue(b) ?? "?")
                              + ", scene hit " + (screen?.SceneLayer?.IsHitThisFrame.ToString() ?? "?")
                              + ", layer hit " + ((layer as TaleWorlds.ScreenSystem.ScreenLayer)?.IsHitThisFrame.ToString() ?? "?");
                    break;
                }
                VrLog.Info("TEST 1140 probe: HoldOrder (LBumper) held 0.4 s and no order menu - radial owners ["
                           + radial + "], photo mode " + (screen?.IsPhotoModeEnabled.ToString() ?? "?")
                           + ", dialog " + (screen?.GetType().GetInterface("IMissionScreen")?.GetMethod("GetDisplayDialog")?.Invoke(screen, null) ?? "?")
                           + ", state disabled " + TaleWorlds.Core.GameStateManager.Current?.ActiveStateDisabledByUser
                           + ", gamepad " + TaleWorlds.InputSystem.Input.IsGamepadActive
                           + ", mission " + mission.CurrentState + "/" + mission.Mode + "; " + handler + ".");
            }
            catch (Exception ex)
            {
                VrLog.Warn("TEST 1140 probe failed: " + ex.Message);
            }
        }

        /// <summary>The left stick pressed in, from the frame's own sample. The
        /// left hand is read first, so the right hand can rely on it.</summary>
        private static bool _lThumbDown;
        private static bool _rThumbDown;

        /// <summary>
        /// TEST 443: holding the left stick in for recenter_hold_seconds (3) is the
        /// F10 key - "add shortcut to recenter using controllers, maybe pressing and
        /// holding left stick for 3 sec". Once per hold, with a buzz on the left
        /// controller. The stick click still reaches the game as L3, so a short
        /// press is unchanged. A hold that pushes the right stick is the D-pad chord,
        /// not a recentre, and is void until the stick is let go; so is a left stick
        /// a two-handed grip is using (TEST 374). 0 turns it off.
        /// </summary>
        private static void RecentreHold(float dt)
        {
            if (RecentreHoldSeconds <= 0f || !_lThumbDown || VrTwoHand.ThumbOwned(true))
            {
                _recentreHeld = 0f;
                _recentreDone = false;
                return;
            }

            if (Math.Abs(_rStickX) >= DigitalThreshold || Math.Abs(_rStickY) >= DigitalThreshold || _rThumbDown)
                _recentreDone = true;   // the D-pad chord or the panel's (TEST 964): void until released
            if (_recentreDone)
                return;

            _recentreHeld += dt;
            if (_recentreHeld < RecentreHoldSeconds)
                return;

            _recentreDone = true;
            VrCameraDriver.RequestRecentre(measureHeight: true);
            NativeMethods.bvr_trigger_haptic((int)VrHand.Left, 0.6f, 0.08f);
            VrLog.Info("TEST 443: left stick held " + RecentreHoldSeconds.ToString("F1")
                       + " s - recentred, as F10.");
        }

        private static readonly float RecentreHoldSeconds = VrConfig.Float("recenter_hold_seconds", 3f);
        private static float _recentreHeld;
        private static bool _recentreDone;

        private static float _encyclopediaHeld;

        private static void EncyclopediaHold(bool held, float dt)
        {
            if (!held)
            {
                _encyclopediaHeld = 0f;
                return;
            }

            if (_encyclopediaHeld >= 0.6f)
                return;

            _encyclopediaHeld += Math.Max(dt, 0f);
            if (_encyclopediaHeld >= 0.6f)
                Set(InputKey.N, true); // Send the keyboard encyclopedia shortcut once per hold.
        }

        private static bool _loggedDpad;

        private static void LogDpadOnce()
        {
            if (_loggedDpad)
                return;

            _loggedDpad = true;
            VrLog.Info("D-pad: holding the LEFT stick in and pushing the RIGHT stick now "
                       + "sends the pad's D-pad, which several screens bind and nothing "
                       + "else on a VR controller can reach. The right stick's own axis "
                       + "and directions are suppressed while it is held, so the camera "
                       + "does not swing at the same time. Set dpad_chord = 0 to turn it "
                       + "off.");
        }

        /// <summary>Seconds a direction must be held before it starts repeating,
        /// and the interval between repeats after that. The usual keyboard feel:
        /// long enough that one step is one step, short enough that a long list
        /// is not a chore.</summary>
        private static readonly float RepeatDelay = VrConfig.Float("gamepad_repeat_delay", 0.40f);
        private static readonly float RepeatRate = VrConfig.Float("gamepad_repeat_rate", 0.12f);

        private static readonly float[] HeldFor = new float[KeyCount];
        private static readonly float[] NextRepeat = new float[KeyCount];

        /// <summary>
        /// True where a held direction means "next item" rather than "keep
        /// walking": outside a mission at all, or with a menu open inside one.
        /// </summary>
        /// <summary>
        /// Repeat belongs where menus are, and InMenu already answers that. The
        /// safe answer on failure is false: no repeat cannot make a horse bolt,
        /// and a spurious one can.
        /// </summary>
        private static bool RepeatWanted()
        {
            return InMenu();
        }

        /// <summary>
        /// Makes a held stick direction fire more than once.
        ///
        /// IsPressed is a true edge - Down AND NOT Was - which is right for a
        /// button and wrong for menu navigation: holding the stick up moved the
        /// selection exactly one row and then stopped, so a long list had to be
        /// flicked through one item at a time.
        ///
        /// Re-arming Was while the direction is still held presents the engine
        /// with a fresh edge, which is the same trick a keyboard's auto-repeat
        /// plays and reaches every consumer of IsKeyPressed without any of them
        /// needing to know.
        /// </summary>
        private static void ApplyRepeat(float dt)
        {
            // ONLY WHERE THERE IS A MENU, AND THE HORSE IS WHY.
            //
            // ControllerLStickUp is not just a menu key. It is bound as the
            // movement key too:
            //
            //     new GameKey(0, "Up", "Generic", InputKey.W, InputKey.ControllerLStickUp, ...)
            //
            // so re-arming its edge during play presents the engine with a fresh
            // PRESS of forward several times a second instead of one held key.
            // On foot that is survivable; mounted it is not, because a horse
            // reads a press of forward as "start running" - which is exactly the
            // reported spam, the animal trying to break into a run over and over
            // while the stick is simply held.
            //
            // Repeat is a menu-navigation convenience, so it applies where menus
            // are and nowhere else.
            if (!RepeatWanted())
            {
                Array.Clear(HeldFor, 0, KeyCount);
                return;
            }

            foreach (InputKey key in RepeatKeys)
            {
                int i = (int)key;
                if (i < 0 || i >= KeyCount)
                    continue;

                if (!Down[i])
                {
                    HeldFor[i] = 0f;
                    NextRepeat[i] = RepeatDelay;
                    continue;
                }

                HeldFor[i] += dt;

                if (HeldFor[i] < NextRepeat[i])
                    continue;

                // Was is what IsPressed compares against, so clearing it is
                // exactly "pretend this key was up last frame".
                Was[i] = false;
                NextRepeat[i] = HeldFor[i] + RepeatRate;
            }
        }

        private static void Set(InputKey key, bool down)
        {
            int i = (int)key;
            if (i < 0 || i >= KeyCount)
                return;

            if (down)
            {
                Down[i] = true;

                // A digital key with no analog value of its own still has to answer
                // GetKeyState, because that is how GameKey reads it.
                if (Analog[i].x == 0f && Analog[i].y == 0f)
                    Analog[i] = new Vec2(1f, 0f);
            }
        }

        /// <summary>
        /// A radial deadzone, rescaled so the usable range still reaches 1.
        ///
        /// Per-axis deadzones are the common shortcut and they make diagonals
        /// wrong: push exactly north-east at 0.2 on each axis and both are cut,
        /// so the stick reads dead in a direction it is plainly being held. The
        /// magnitude is the thing that is noisy, so the magnitude is what gets
        /// the treatment.
        /// </summary>
        private static Vec2 ApplyDeadzone(float x, float y)
        {
            float mag = (float)Math.Sqrt(x * x + y * y);
            if (mag <= Deadzone || mag <= 1e-5f)
                return Vec2.Zero;

            float scaled = Math.Min((mag - Deadzone) / (1f - Deadzone), 1f);
            return new Vec2(x / mag * scaled, y / mag * scaled);
        }

        // --- what the input manager asks -------------------------------------

        public static bool TryKeyState(InputKey key, out Vec2 value)
        {
            int i = (int)key;
            if (!Active || i < 0 || i >= KeyCount)
            {
                value = Vec2.Zero;
                return false;
            }

            value = Analog[i];
            return value.x != 0f || value.y != 0f;
        }

        public static bool IsDown(InputKey key)
        {
            int i = (int)key;
            return Active && i >= 0 && i < KeyCount && Down[i];
        }

        public static bool IsPressed(InputKey key)
        {
            int i = (int)key;
            return Active && i >= 0 && i < KeyCount && Down[i] && !Was[i];
        }

        public static bool IsReleased(InputKey key)
        {
            int i = (int)key;
            return Active && i >= 0 && i < KeyCount && !Down[i] && Was[i];
        }

        /// <summary>
        /// Stamps our keys into the engine's own 256-byte key table.
        ///
        /// Input.Update keeps that array and hands it to UpdateKeyData every frame;
        /// GetFirstKeyPressedInRange and the key-rebinding screens read it directly
        /// rather than going back through IsKeyDown. Writing into it is what makes
        /// a VR button bindable in the game's own controls menu instead of merely
        /// working in the places we thought of.
        /// </summary>
        public static void StampKeyData(byte[] keyData)
        {
            if (!Active || keyData == null)
                return;

            int n = Math.Min(keyData.Length, KeyCount);
            for (int i = 0; i < n; i++)
            {
                if (Down[i])
                    keyData[i] = 1;
            }
        }
    }
}
