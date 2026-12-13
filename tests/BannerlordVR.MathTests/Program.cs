using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.IO;
using Path = System.IO.Path;
using System.Runtime.InteropServices;
using BannerlordVR.Interop;
using BannerlordVR.VR;
using TaleWorlds.Core;
using TaleWorlds.Engine;
using TaleWorlds.InputSystem;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;

namespace BannerlordVR.MathTests
{
    /// <summary>
    /// Guards the coordinate maths. Two distinct things are being checked:
    ///
    ///   1. What the SHIPPED TaleWorlds assemblies actually compute. The whole
    ///      camera chain rests on MatrixFrame.TransformToParent composing the way
    ///      the name suggests and Mat3.TransformToLocal being a true inverse.
    ///      Neither is documented; both are asserted here against the real DLLs.
    ///   2. That our own conversions are self-consistent - basis swap, YawOnly,
    ///      and the recentre round trip.
    ///
    /// A wrong answer in any of these does not throw. It renders a world that is
    /// tilted, mirrored, or subtly the wrong scale, which is a miserable thing to
    /// track down from inside a headset.
    /// </summary>
    internal static class Program
    {
        private static int _fail;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr LoadLibrary(string path);

        [DllImport("kernel32.dll")]
        private static extern bool FreeLibrary(IntPtr module);

        private static void Main()
        {
            // Match the game's module defaults before the personal overrides load.
            string defaults = Path.Combine(Path.GetDirectoryName(typeof(Program).Assembly.Location), "..", "..", "module", "BannerlordVR.default.cfg");
            typeof(VrConfig).GetMethod("ReadInto", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, new object[] { defaults });
            EngineSemantics();
            CameraConvention();
            BasisSwap();
            YawOnlyBehaviour();
            RecentreRoundTrip();
            DeploymentPlayerHandoff();
            TransitionHoldSeam();
            Frustum();
            BoneSideMatching();
            OverlayAbi();
            VrSettingsWindow();
            BattleChat();
            DlssRuntimeUpgrade();
            VoiceCacheRecovery();
            PulledArrowTwoHands();
            BattleGripAndVisuals();
            BowStringSelection();
            GripCalibration();
            GamepadDeadzone();
            QuestGlyphs();
            GamepadEncyclopediaHold();
            ArmIkGeometry();
            ArmBendConstraints();
            ArmBendSmoothing();
            ArmTwist();
            ArcheryArmsAndBodyTurn();
            LegIkGeometry();
            RoomscaleControl();
            ScaledFrameRoundTrip();
            MeleeBlockGeometry();
            MotionMeleeGestures();
            MeleeSweepAndHaptics();
            PhysicalMeleeRework();
            EnemyBladeFit();
            PatchParameterNames();
            ManualArchery();
            Holstering();
            GlideAndPickup();
            HolsterBounds();
            HolsterPlaceByHand();
            WeaponWeight();
            WeaponWeightStops();
            OriginalWeaponWeight();
            ControllerHandTracking();
            GameplayPoseIntegration();
            EquippedWeaponWeight();
            CrossbowWeightTransfer();
            BareHandWeight();
            SolidWeapon();
            SolidWorld();
            SolidWorldContacts();
            BladeBodyBendSlide();
            HeadDrivenBody();
            HeadCameraAdjustment();
            ChestFollowControl();
            MountedChestStickTurn();
            MountedRoomMovement();
            MountedUpperBodyStability();
            AdaptiveArmLength();
            SmoothBody();
            BodyWeightArmLength();
            ArmLengthNativeFrames();
            ThrowAndCrossbow();
            CrossbowCalibration();
            RidingAndHelm();
            ReinAppearance();
            HorseTouchGeometry();
            HorseSkinShape();
            FingerRig();
            FingerContactSmoothing();
            SiegeAndLadder();
            UiSplit();
            DeploymentCommanderHit();
            HeldHandPose();
            CrossbowStockGrip();
            LeftHandedMirror();
            LeftHandedPoses();
            SlingRopeTree();
            FlailAndShieldFit();
            CoopPoseWire();
            NavalByHand();

            Console.WriteLine();
            Console.WriteLine(_fail == 0 ? "ALL CHECKS PASSED" : _fail + " CHECK(S) FAILED");
            Environment.Exit(_fail == 0 ? 0 : 1);
        }

        private sealed class VoiceLookup : System.Runtime.Remoting.Proxies.RealProxy
        {
            internal bool Ready;
            internal int Calls;
            internal readonly Dictionary<string, int> Codes = new Dictionary<string, int>();

            internal VoiceLookup(Type contract) : base(contract) { }

            public override System.Runtime.Remoting.Messaging.IMessage Invoke(System.Runtime.Remoting.Messaging.IMessage message)
            {
                var call = (System.Runtime.Remoting.Messaging.IMethodCallMessage)message;
                if (call.MethodName != "GetVoiceTypeIndex")
                    throw new NotSupportedException(call.MethodName);
                Calls++;
                string name = (string)call.Args[0];
                if (Ready && !Codes.ContainsKey(name))
                    Codes.Add(name, Codes.Count);
                return new System.Runtime.Remoting.Messaging.ReturnMessage(
                    Ready ? Codes[name] : -1, null, 0, call.LogicalCallContext, call);
            }
        }

        private static void VoiceCacheRecovery()
        {
            Section("voice IDs cached before native voice definitions load");
            var flags = BindingFlags.Static | BindingFlags.NonPublic;
            var native = typeof(MBAPI).GetField("IMBVoiceManager", flags);
            object original = native.GetValue(null);
            var lookup = new VoiceLookup(native.FieldType);
            native.SetValue(null, lookup.GetTransparentProxy());
            try
            {
                Type voices = typeof(SkinVoiceManager).GetNestedType("VoiceType");
                FieldInfo charge = voices.GetField("Charge");
                Func<int> index = () => ((SkinVoiceManager.SkinVoiceType)charge.GetValue(null)).Index;
                Check("early initialization reproduces the silent commander", index() == -1);
                var repair = typeof(SubModule).GetMethod("RepairStaleVoiceCodes", flags);
                repair.Invoke(null, null);
                Check("unloaded voice definitions are left alone", index() == -1);
                lookup.Ready = true;
                repair.Invoke(null, null);
                Check("Charge resolves after voice definitions load", index() == lookup.Codes["Charge"]);
                foreach (FieldInfo field in voices.GetFields(BindingFlags.Static | BindingFlags.Public))
                {
                    if (field.FieldType != typeof(SkinVoiceManager.SkinVoiceType))
                        continue;
                    var voice = (SkinVoiceManager.SkinVoiceType)field.GetValue(null);
                    Check(field.Name + " also resolves", voice.Index == lookup.Codes[voice.TypeID]);
                }
                foreach (var voice in (SkinVoiceManager.SkinVoiceType[])voices.GetField("MpBarks").GetValue(null))
                    Check(voice.TypeID + " bark also resolves", voice.Index == lookup.Codes[voice.TypeID]);
                int calls = lookup.Calls;
                repair.Invoke(null, null);
                Check("a healthy cache is not rebuilt", lookup.Calls == calls + 1);
            }
            finally { native.SetValue(null, original); }
        }

        private static void DlssRuntimeUpgrade()
        {
            Section("bundled DLSS upgrade and original backup");
            var upgrade = typeof(VrCameraDriver).Assembly.GetType("BannerlordVR.VR.VrDlssRuntime", true)
                .GetMethod("Upgrade", BindingFlags.Static | BindingFlags.NonPublic);
            string bundled = Path.Combine(Path.GetDirectoryName(typeof(VrCameraDriver).Assembly.Location), "nvngx_dlss.dll");
            string root = Path.Combine(Path.GetTempPath(), "bvr-dlss-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            string installed = Path.Combine(root, "nvngx_dlss.dll");
            string backup = installed + ".bannerlordvr-original.bak";
            Func<string, bool> run = source => (bool)upgrade.Invoke(null, new object[] { source, installed });
            try
            {
                File.Copy(typeof(VrCameraDriver).Assembly.Location, installed);
                byte[] original = File.ReadAllBytes(installed);
                Check("an older runtime is upgraded", run(bundled));
                Check("the original is backed up byte for byte", Convert.ToBase64String(File.ReadAllBytes(backup)) == Convert.ToBase64String(original));
                Check("installed runtime matches the bundle", new FileInfo(installed).Length == new FileInfo(bundled).Length
                    && FileVersionInfo.GetVersionInfo(installed).FileVersion == FileVersionInfo.GetVersionInfo(bundled).FileVersion);
                Check("an equal runtime is left alone", !run(bundled));
                var name = new AssemblyName("FutureDlss") { Version = new Version(999, 0, 0, 0) };
                var future = AppDomain.CurrentDomain.DefineDynamicAssembly(name, System.Reflection.Emit.AssemblyBuilderAccess.Save, root);
                future.DefineDynamicModule("FutureDlss", "future.dll");
                future.DefineVersionInfoResource();
                future.Save("future.dll");
                File.Copy(Path.Combine(root, "future.dll"), installed, true);
                Check("a newer runtime is never downgraded", !run(bundled));
                File.Copy(typeof(VrCameraDriver).Assembly.Location, installed, true);
                File.WriteAllText(backup, "previous backup");
                Check("a restored old runtime is upgraded again", run(bundled));
                Check("an existing backup is preserved", File.ReadAllText(backup) == "previous backup");
                Check("a missing bundle leaves the runtime alone", !run(Path.Combine(root, "missing.dll")));
                string corrupt = Path.Combine(root, "corrupt.dll");
                File.WriteAllText(corrupt, "not an NVIDIA runtime");
                bool rejected = false;
                try { run(corrupt); } catch (TargetInvocationException ex) { rejected = ex.InnerException is InvalidDataException; }
                Check("a corrupt or substituted bundle is rejected", rejected);
                File.Copy(typeof(VrCameraDriver).Assembly.Location, installed, true);
                using (File.Open(installed, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    rejected = false;
                    try { run(bundled); } catch (TargetInvocationException) { rejected = true; }
                    Check("a locked target fails without overwriting it", rejected);
                }
                Check("a failed upgrade preserves the target", Convert.ToBase64String(File.ReadAllBytes(installed)) == Convert.ToBase64String(original));
                Check("a failed upgrade leaves no temporary files", Directory.GetFiles(root, "*.tmp").Length == 0);
                File.Copy(Path.Combine(Environment.SystemDirectory, "version.dll"), installed, true);
                IntPtr loaded = LoadLibrary(installed);
                Check("the loaded-DLL fixture loads", loaded != IntPtr.Zero);
                try { Check("an already loaded old DLL can be upgraded on disk", run(bundled)); }
                finally { if (loaded != IntPtr.Zero) FreeLibrary(loaded); }
                File.Delete(installed);
                Check("a missing installed runtime is installed", run(bundled));
            }
            finally { Directory.Delete(root, true); }
        }

        private static void BattleGripAndVisuals()
        {
            Section("battle grip toggle, bowstring endpoints and mounted travel");
            Assembly assembly = typeof(VrCameraDriver).Assembly;
            Type latchType = assembly.GetType("BannerlordVR.VR.VrGrip+Latch", true);
            object latch = Activator.CreateInstance(latchType, true);
            MethodInfo sample = latchType.GetMethod("Sample", BindingFlags.Instance | BindingFlags.NonPublic);
            Func<float, bool, bool, bool, bool, float> read = (value, tracked, toggle, ready, owned) =>
                (float)sample.Invoke(latch, new object[] { value, tracked, toggle, ready, owned });
            Check("toggle starts open", read(0, true, true, true, false) == 0);
            Check("first press takes hold", read(1, true, true, true, false) == 1);
            Check("repeated readers do not retoggle", read(1, true, true, true, true) == 1);
            Check("release keeps an acquired hold", read(0, true, true, true, true) == 1);
            Check("second press releases", read(1, true, true, true, true) == 0);
            Check("release press cannot also become a vanilla attack",
                (bool)latchType.GetProperty("ReleasedByPress", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(latch));
            read(0, true, true, true, false);
            read(1, true, true, true, false);
            Check("a missed grab clears on release", read(0, true, true, true, false) == 0);
            read(1, true, true, true, false);
            read(0, true, true, true, true);
            Check("menu release preserves hold", read(0, true, true, false, true) == 1);
            Check("a menu press does not release", read(1, true, true, false, true) == 1);
            Check("returning with grip down creates no edge", read(1, true, true, true, true) == 1);
            read(0, true, true, true, true);
            read(0, false, true, true, true);
            Check("tracking recovery creates no edge", read(1, true, true, true, true) == 1);
            read(0, true, true, true, true);
            Check("switching to hold does not drop immediately", read(0, true, false, true, true) == 1);
            read(1, true, false, true, true);
            Check("hold mode releases after a physical regrip", read(0, true, false, true, true) == 0);
            Check("physical bowstring value passes through", read(0.35f, true, false, true, false) == 0.35f);

            Type bowType = assembly.GetType("BannerlordVR.VR.VrDrawnBow", true);
            MethodInfo cord = bowType.GetMethod("CordFrame", BindingFlags.Static | BindingFlags.NonPublic);
            Vec3 tip = new Vec3(2, 3, 4);
            foreach (Vec3 pull in new[] { new Vec3(2, 3, 5), new Vec3(2.4f, 2.5f, 4.3f), new Vec3(2, 3, 3) })
            {
                MatrixFrame frame = (MatrixFrame)cord.Invoke(null, new object[] { tip, pull, MatrixFrame.Identity, 1f, 1f });
                Check("cord starts at limb and ends at hand, including vertical draws",
                    (frame.TransformToParent(Vec3.Zero) - tip).Length < 1e-5f
                    && (frame.TransformToParent(new Vec3(0, 1, 0)) - pull).Length < 1e-5f);
            }
            Vec3 captured = new Vec3(10, 20, 0), eye = new Vec3(10.2f, 20, 2.5f);

            MethodInfo saddleTravel = typeof(VrCameraDriver).GetMethod("SaddleAnimationTravel",
                BindingFlags.Static | BindingFlags.NonPublic);
            Vec3 roomOffset = new Vec3(0.08f, -0.1f, 0.12f);
            Vec3 previousRoot = captured, previousEye = eye;
            foreach (Vec3 gait in new[] { Vec3.Zero, new Vec3(0, 0.3f, 0.08f), new Vec3(0, -0.12f, -0.04f), Vec3.Zero })
            {
                Vec3 root = previousRoot + new Vec3(0, 0.15f, 0);
                Vec3 currentEye = root + new Vec3(0.2f, 0, 2.5f) + gait;
                Vec3 travel = root - previousRoot, guessedLead = new Vec3(0, 0.18f, 0);
                Vec3 animation = (Vec3)saddleTravel.Invoke(null, new object[] { previousEye, currentEye, travel });
                Vec3 finished = previousEye + roomOffset + guessedLead + (travel - guessedLead) + animation;
                Check("camel gait and root travel finish together without doubling travel or changing room offset",
                    (finished - currentEye - roomOffset).Length < 1e-5f);
                previousRoot = root;
                previousEye = currentEye;
            }
            Check("a stopped camel adds no continuing drift",
                ((Vec3)saddleTravel.Invoke(null, new object[] { previousEye, previousEye, Vec3.Zero })).Length < 1e-5f);

            Type headBody = assembly.GetType("BannerlordVR.VR.VrHeadBody", true);
            MethodInfo eyeTarget = headBody.GetMethod("RenderedEyeTarget", BindingFlags.Static | BindingFlags.NonPublic);
            foreach (float slope in new[] { -0.6f, 0f, 0.6f })
            foreach (float scale in new[] { 1f, 1.15f })
            {
                MatrixFrame body = MatrixFrame.Identity;
                body.origin = new Vec3(664f, 889f, 19f);
                body.rotation.RotateAboutUp(0.7f);
                body.rotation.RotateAboutSide(slope);
                body.rotation.s *= scale;
                body.rotation.f *= scale;
                body.rotation.u *= scale;
                Vec3 saddle = body.TransformToParent(new Vec3(0f, 0.1f, 2.5f));
                Vec3 renderedEye = saddle + roomOffset;
                // The body can advance/pitch again after the camera is prepared.
                body.origin += new Vec3(0.1f, 0.2f, 0.08f);
                body.rotation.RotateAboutSide(0.04f);
                Vec3 target = (Vec3)eyeTarget.Invoke(null, new object[] { body, renderedEye, Vec3.Zero });
                Check("camel body targets the rendered eye uphill/downhill with scale and a later pose",
                    (body.TransformToParent(target) - renderedEye).Length < 0.0002f);
                foreach (float up in new[] { -0.3f, 0f, 0.3f })
                foreach (float forward in new[] { -0.3f, 0f, 0.3f })
                {
                    Mat3 heading = VrMath.YawOnly(body.rotation);
                    Vec3 cameraOffset = heading.TransformToParent(new Vec3(0f, forward, up));
                    Vec3 adjusted = (Vec3)eyeTarget.Invoke(null,
                        new object[] { body, renderedEye + cameraOffset, cameraOffset });
                    Check("head-camera height and forward adjustments leave the body target unchanged",
                        (adjusted - target).Length < 0.0002f);
                    Vec3 physicalMove = new Vec3(0.015f, -0.02f, -0.03f);
                    Vec3 tracked = (Vec3)eyeTarget.Invoke(null,
                        new object[] { body, renderedEye + cameraOffset + physicalMove, cameraOffset });
                    Check("physical leaning and crouching still move the body with camera calibration applied",
                        (body.TransformToParent(tracked) - renderedEye - physicalMove).Length < 0.0002f);
                }
            }
        }

        private static void BowStringSelection()
        {
            Section("sparse bowstring beside dense recurve tips");
            Type bow = typeof(VrCameraDriver).Assembly.GetType("BannerlordVR.VR.VrDrawnBow", true);
            MethodInfo fit = bow.GetMethod("FindStringRings", BindingFlags.Static | BindingFlags.NonPublic);
            foreach (float tilt in new[] { 0f, 0.02f })
            {
                var points = new List<Vec3>();
                // Noble bow's measured string: three four-sided rings, 1.466 m long.
                foreach (float z in new[] { -0.73086f, 0f, 0.73493f })
                    foreach (Vec3 radial in new[] { new Vec3(0.00238f, 0, 0), new Vec3(-0.00238f, 0, 0),
                        new Vec3(0, 0.00238f, 0), new Vec3(0, -0.00238f, 0) })
                        points.Add(new Vec3(0.212945f + tilt * z, 0, z) + radial);
                // More wood vertices than string vertices, on a competing straight line.
                foreach (float z in new[] { -0.54f, -0.52f, -0.5f, 0.5f, 0.52f, 0.54f })
                    for (int i = 0; i < 8; i++)
                    {
                        float angle = i * (float)Math.PI / 4;
                        points.Add(new Vec3(0.176f + 0.003f * (float)Math.Cos(angle),
                            0.003f * (float)Math.Sin(angle), z));
                    }
                var near = new List<int>();
                for (int i = 0; i < points.Count; i++) near.Add(i);
                object[] args = { points.ToArray(), near, 2, -0.75921f, 1.51821f, Vec3.Zero, Vec3.Zero };
                var picked = (List<int>)fit.Invoke(null, args);
                Check("all 12 vanilla string vertices selected; dense tip wood preserved",
                    picked != null && picked.Count == 12 && picked.TrueForAll(i => i < 12));
                Vec3 at = (Vec3)args[5], dir = (Vec3)args[6];
                Vec3 rest = at - dir * (at.z / dir.z);
                Check("bending copy rests on the original string, including a tilted string",
                    (rest - new Vec3(0.212945f, 0, 0)).Length < 1e-5f);
                near.RemoveAll(i => i >= 4 && i < 8);
                Check("tip rings alone cannot be mistaken for a confirmed string", fit.Invoke(null, args) == null);
            }
        }

        // -- 1. What do TransformToParent / TransformToLocal actually mean? ----
        private static void EngineSemantics()
        {
            Section("engine transform semantics");

            // Pure yaw of +90 deg about Bannerlord up (+Z): forward +Y -> +X.
            Mat3 r = default;
            r.s = new Vec3(0f, -1f, 0f, -1f);
            r.f = new Vec3(1f, 0f, 0f, -1f);
            r.u = new Vec3(0f, 0f, 1f, -1f);

            var v = new Vec3(1f, 2f, 3f, -1f);

            // ToParent should be x*s + y*f + z*u.
            Expect("Mat3.TransformToParent", r.TransformToParent(v), new Vec3(2f, -1f, 3f, -1f));
            // ToLocal should be the transpose: (v.s, v.f, v.u) dot products.
            Expect("Mat3.TransformToLocal", r.TransformToLocal(v), new Vec3(-2f, 1f, 3f, -1f));
            Expect("Mat3 round trip", r.TransformToLocal(r.TransformToParent(v)), v);

            // TransformToLocal(Mat3.Identity) must give the transpose, which is
            // what ComputeRecentre relies on to invert a yaw without guessing
            // RotateAboutUp's sign convention.
            Mat3 transposed = r.TransformToLocal(Mat3.Identity);
            Expect("transpose.s", transposed.s, new Vec3(0f, 1f, 0f, -1f));
            Expect("transpose.f", transposed.f, new Vec3(-1f, 0f, 0f, -1f));
            Expect("transpose.u", transposed.u, new Vec3(0f, 0f, 1f, -1f));

            MatrixFrame parent = default;
            parent.rotation = r;
            parent.origin = new Vec3(10f, 20f, 30f, -1f);

            MatrixFrame child = default;
            child.rotation = Mat3.Identity;
            child.origin = new Vec3(1f, 0f, 0f, -1f);

            MatrixFrame outFrame = parent.TransformToParent(child);
            Expect("frame compose origin", outFrame.origin, new Vec3(10f, 19f, 30f, -1f));
            Expect("frame compose forward", outFrame.rotation.f, r.f);

            // The check above uses an identity child, which passes under EITHER
            // multiplication order and so proves nothing about composition. The
            // camera chain is anchor(yaw) x head(pitch), and the two orders differ
            // exactly there: yaw-then-pitch keeps the horizon level, pitch-then-yaw
            // tilts it and points a level head at the ground.
            Mat3 pitchDown = PitchAboutX((float)(-40.0 * Math.PI / 180.0));

            MatrixFrame yawParent = default;
            yawParent.rotation = r;
            yawParent.origin = new Vec3(0f, 0f, 0f, -1f);

            MatrixFrame pitchChild = default;
            pitchChild.rotation = pitchDown;
            pitchChild.origin = new Vec3(0f, 0f, 0f, -1f);

            Mat3 composed = yawParent.TransformToParent(pitchChild).rotation;

            // Correct: parent rotation applied to each of the child's basis vectors.
            Expect("compose order f", composed.f, r.TransformToParent(pitchDown.f));
            Expect("compose order u", composed.u, r.TransformToParent(pitchDown.u));
            Expect("compose order s", composed.s, r.TransformToParent(pitchDown.s));

            // And the property that actually matters in the headset: yawing a
            // pitched view must not roll it. Side vector stays horizontal.
            Approx("no roll introduced by yaw", composed.s.z, 0f);
        }

        // -- 1b. Which way does a CAMERA frame actually look? ------------------
        // VrCameraDriver builds each eye frame with rotation.f = the direction the
        // player is looking. That is only right if the engine treats a camera's +f
        // as its view direction. MatrixFrame.CreateLookAt is the engine's own
        // look-at helper and pure library maths, so it can be asked directly.
        private static void CameraConvention()
        {
            Section("camera frame convention");

            // Non-zero eye position, so a placement frame (origin == eye) can be
            // told apart from a view matrix (origin == -R^T * eye).
            var eye = new Vec3(5f, -3f, 2f, -1f);
            var target = new Vec3(5f, 7f, 2f, -1f);       // due +Y, dead level
            var up = new Vec3(0f, 0f, 1f, -1f);

            MatrixFrame look = MatrixFrame.CreateLookAt(eye, target, up);

            Console.WriteLine(string.Format(
                "    CreateLookAt: origin=({0,6:F3},{1,6:F3},{2,6:F3})  s=({3,6:F3},{4,6:F3},{5,6:F3})  " +
                "f=({6,6:F3},{7,6:F3},{8,6:F3})  u=({9,6:F3},{10,6:F3},{11,6:F3})",
                look.origin.x, look.origin.y, look.origin.z,
                look.rotation.s.x, look.rotation.s.y, look.rotation.s.z,
                look.rotation.f.x, look.rotation.f.y, look.rotation.f.z,
                look.rotation.u.x, look.rotation.u.y, look.rotation.u.z));

            // Informational only, and deliberately not asserted on. CreateLookAt
            // returns an origin of eye + forward + up rather than the eye, so it is
            // not a plain camera placement frame and cannot be trusted to define
            // the camera convention. Camera's own static helpers would settle it,
            // but they need the engine's native layer and hard-crash out of process.
            //
            // So VrCameraDriver does not assume a convention at all: it calls
            // Camera.LookAt(position, target, up) and lets the engine build its own
            // frame. The one-shot "camera convention" line in BannerlordVR.log
            // records the real answer from a live CombatCamera, for Phase 4.
            Console.WriteLine("    (not asserted - see the camera convention line in BannerlordVR.log)");
        }

        // -- 2. OpenXR -> Bannerlord basis swap --------------------------------
        private static void BasisSwap()
        {
            Section("basis swap");

            Expect("xr forward (0,0,-1) -> bl +Y",
                VrMath.ToBannerlord(Xr(0f, 0f, -1f)), new Vec3(0f, 1f, 0f, -1f));
            Expect("xr up (0,1,0) -> bl +Z",
                VrMath.ToBannerlord(Xr(0f, 1f, 0f)), new Vec3(0f, 0f, 1f, -1f));
            Expect("xr right (1,0,0) -> bl +X",
                VrMath.ToBannerlord(Xr(1f, 0f, 0f)), new Vec3(1f, 0f, 0f, -1f));

            // Identity orientation must land on the identity basis.
            Mat3 m = VrMath.ToBannerlord(Quat(0f, 0f, 0f, 1f));
            Expect("identity quat -> f", m.f, new Vec3(0f, 1f, 0f, -1f));
            Expect("identity quat -> u", m.u, new Vec3(0f, 0f, 1f, -1f));
            Expect("identity quat -> s", m.s, new Vec3(1f, 0f, 0f, -1f));

            // Yaw 90 deg about XR up (+Y) = turning left. In Bannerlord that is a
            // rotation about +Z; forward +Y should swing to -X.
            float h = (float)Math.Sin(Math.PI / 4.0);
            float w = (float)Math.Cos(Math.PI / 4.0);
            Mat3 yawed = VrMath.ToBannerlord(Quat(0f, h, 0f, w));
            Expect("xr yaw+90 -> bl forward", yawed.f, new Vec3(-1f, 0f, 0f, -1f));
            Expect("xr yaw+90 keeps up", yawed.u, new Vec3(0f, 0f, 1f, -1f));

            // TEST 596: RollFree keeps where the head looks and drops its roll.
            BvrQuat Half(float deg, float x, float y, float z)
            {
                float r = (float)(deg * Math.PI / 360.0);
                float s = (float)Math.Sin(r);
                return Quat(x * s, y * s, z * s, (float)Math.Cos(r));
            }
            BvrQuat Mul(BvrQuat a, BvrQuat b) => Quat(
                a.W * b.X + a.X * b.W + a.Y * b.Z - a.Z * b.Y,
                a.W * b.Y - a.X * b.Z + a.Y * b.W + a.Z * b.X,
                a.W * b.Z + a.X * b.Y - a.Y * b.X + a.Z * b.W,
                a.W * b.W - a.X * b.X - a.Y * b.Y - a.Z * b.Z);
            Mat3 tilted = VrMath.ToBannerlord(Mul(Mul(Half(30f, 0f, 1f, 0f), Half(-40f, 1f, 0f, 0f)), Half(25f, 0f, 0f, 1f)));
            Mat3 upright = VrMath.ToBannerlord(VrMath.RollFree(Mul(Mul(Half(30f, 0f, 1f, 0f), Half(-40f, 1f, 0f, 0f)), Half(25f, 0f, 0f, 1f))));
            Expect("RollFree keeps forward", upright.f, tilted.f);
            Expect("RollFree side is level", new Vec3(0f, 0f, upright.s.z, -1f), new Vec3(0f, 0f, 0f, -1f));
            Expect("RollFree up points up", new Vec3(0f, 0f, upright.u.z > 0f ? 1f : 0f, -1f), new Vec3(0f, 0f, 1f, -1f));
            Mat3 down = VrMath.ToBannerlord(VrMath.RollFree(Mul(Half(15f, 0f, 1f, 0f), Half(-90f, 1f, 0f, 0f))));
            Expect("RollFree straight down keeps forward", down.f, new Vec3(0f, 0f, -1f, -1f));
        }

        // -- 3. YawOnly strips pitch/roll but keeps heading --------------------
        private static void YawOnlyBehaviour()
        {
            Section("YawOnly");

            // Pitched down 30 deg about XR right (+X), no yaw.
            float a = (float)(-30.0 * Math.PI / 180.0);
            Mat3 pitched = VrMath.ToBannerlord(Quat((float)Math.Sin(a / 2f), 0f, 0f, (float)Math.Cos(a / 2f)));
            Mat3 flat = VrMath.YawOnly(pitched);

            Expect("pitch removed -> up is +Z", flat.u, new Vec3(0f, 0f, 1f, -1f));
            Expect("pitch removed -> forward flat", flat.f, new Vec3(0f, 1f, 0f, -1f));
            Approx("forward is unit length", flat.f.Length, 1f);

            // Looking straight up must not produce a NaN basis.
            Mat3 straightUp = VrMath.ToBannerlord(Quat((float)Math.Sin(-Math.PI / 4.0), 0f, 0f, (float)Math.Cos(-Math.PI / 4.0)));
            Mat3 degenerate = VrMath.YawOnly(straightUp);
            Check("degenerate case is finite",
                !float.IsNaN(degenerate.f.x) && !float.IsNaN(degenerate.f.y) && !float.IsNaN(degenerate.f.z));
            Approx("degenerate forward still unit", degenerate.f.Length, 1f);
        }

        // -- 4. The recentre round trip ---------------------------------------
        private static void RecentreRoundTrip()
        {
            Section("recentre");

            MethodInfo compute = typeof(VrCameraDriver).GetMethod(
                "ComputeRecentre", BindingFlags.NonPublic | BindingFlags.Static);
            if (compute == null)
            {
                Fail("ComputeRecentre not found via reflection");
                return;
            }

            // Head yawed 40 deg left and pitched 15 deg down, standing 1.7 m up
            // and 2 m off the stage origin.
            float yaw = (float)(40.0 * Math.PI / 180.0);
            float pitch = (float)(-15.0 * Math.PI / 180.0);

            Mat3 rot = Compose(yaw, pitch);
            MatrixFrame head = default;
            head.rotation = rot;
            head.origin = new Vec3(2f, -0.5f, 1.7f, -1f);

            var recentre = (MatrixFrame)compute.Invoke(null, new object[] { head, null, null, null });
            MatrixFrame corrected = recentre.TransformToParent(head);

            // TEST 389: the anchor is the LEVEL head's eye on the same neck pivot
            // (VrCameraDriver.LevelEye), so the same pivot looking level collapses
            // to it - a recentre taken looking 15 deg down is the one taken level.
            MethodInfo levelEyeM = typeof(VrCameraDriver).GetMethod("LevelEye", BindingFlags.NonPublic | BindingFlags.Static);
            Func<MatrixFrame, Vec3> levelEye = f => (Vec3)levelEyeM.Invoke(null, new object[] { f });
            MatrixFrame level = head;
            level.rotation = VrMath.YawOnly(rot);
            level.origin = levelEye(head);
            MatrixFrame levelCorrected = recentre.TransformToParent(level);
            Approx("recentred origin x (level head, same pivot)", levelCorrected.origin.x, 0f);
            Approx("recentred origin y (level head, same pivot)", levelCorrected.origin.y, 0f);
            Approx("recentred origin z (level head, same pivot)", levelCorrected.origin.z, 0f);
            Check("looking 15 deg down sits below the level eye, not on it", corrected.origin.z < -0.01f);

            // TEST 389: an automatic recentre keeps the F10 height.
            var kept = (MatrixFrame)compute.Invoke(null, new object[] { head, 1.5f, null, null });
            Approx("a kept height puts the level eye at its old height", kept.TransformToParent(level).origin.z,
                   levelEye(head).z - 1.5f);

            // TEST 661: a recentre that keeps an earlier one's yaw re-zeroes the position only.
            MatrixFrame turned = head;
            turned.rotation = Compose(yaw + 0.6f, pitch);
            var posOnly = (MatrixFrame)compute.Invoke(null, new object[] { turned, null, recentre.rotation, null });
            Approx("a kept yaw keeps the rotation", posOnly.rotation.f.x, recentre.rotation.f.x);
            Approx("a kept yaw keeps the rotation (y)", posOnly.rotation.f.y, recentre.rotation.f.y);
            MatrixFrame turnedLevel = level;
            turnedLevel.origin = levelEye(turned);
            Approx("a kept yaw still zeroes the eye", posOnly.TransformToParent(turnedLevel).origin.Length, 0f);

            // Heading must collapse to straight ahead...
            Mat3 correctedFlat = VrMath.YawOnly(corrected.rotation);
            Approx("recentred heading x", correctedFlat.f.x, 0f);
            Approx("recentred heading y", correctedFlat.f.y, 1f);

            // ...but pitch must survive untouched. A head tilted 15 deg down
            // before recentring is still tilted 15 deg down after.
            float pitchBefore = (float)Math.Asin(rot.f.z);
            float pitchAfter = (float)Math.Asin(corrected.rotation.f.z);
            Approx("pitch preserved through recentre", pitchAfter, pitchBefore);

            // Moving 1 m forward after recentring must move exactly 1 m in the
            // anchor's forward direction - no scale error, no rotation leak.
            MatrixFrame moved = head;
            Vec3 stageForward = VrMath.YawOnly(rot).f;
            moved.origin = new Vec3(
                head.origin.x + stageForward.x,
                head.origin.y + stageForward.y,
                head.origin.z + stageForward.z, -1f);

            MatrixFrame movedCorrected = recentre.TransformToParent(moved);
            Approx("1 m forward -> +1 on Y", movedCorrected.origin.y - corrected.origin.y, 1f);
            Approx("1 m forward -> 0 on X", movedCorrected.origin.x - corrected.origin.x, 0f);
        }

        /// <summary>TEST 1434: through a mount/dismount the view rides the drawn head
        /// (key 4); entering and leaving it never jumps, however the engine places the
        /// agent on those frames, and the view keeps its speed through the hand-over.</summary>
        private static void TransitionHoldSeam()
        {
            Section("mount/dismount: the view rides the drawn head, hand-overs eased (TEST 1434)");
            const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
            Type camera = typeof(VrCameraDriver);
            MethodInfo seamM = camera.GetMethod("AnchorSeam", flags);
            if (seamM == null)
            {
                Fail("VrCameraDriver.AnchorSeam not found via reflection");
                return;
            }
            FieldInfo key = camera.GetField("_anchorKey", flags), stamp = camera.GetField("_seamStamp", flags);
            PropertyInfo valid = camera.GetProperty("AnchorAgentValid", flags), agentAt = camera.GetProperty("AnchorAgentPosition", flags);
            Vec3 agent = new Vec3(10f, 20f, 0f);
            Func<int, Vec3, Vec3> frame = (k, origin) =>
            {
                key.SetValue(null, k);
                valid.SetValue(null, true);
                agentAt.SetValue(null, agent);
                stamp.SetValue(null, Stopwatch.GetTimestamp() - Stopwatch.Frequency / 90);
                return origin + (Vec3)seamM.Invoke(null, new object[] { origin, k != 1 });
            };
            try
            {
                Vec3 saddle = agent + new Vec3(0f, 0f, 2.4f);
                Vec3 view = Vec3.Zero;
                for (int i = 0; i < 5; i++)
                    view = frame(0, saddle);
                // The drawn head starts 0.2 m off the engine's saddle camera and climbs
                // down at 0.9 m/s; the engine moves the rider 0.3 m as the dismount starts.
                Vec3 drawn = saddle + new Vec3(0.2f, 0f, 0f);
                agent += new Vec3(0.3f, 0f, 0f);
                Vec3 entry = frame(4, drawn);
                Approx("entering the dismount does not move the view on its frame", (entry - view).Length, 0f);
                float worst = 0f;
                Vec3 prev = entry;
                for (int i = 0; i < 90; i++)
                {
                    drawn += new Vec3(0f, 0f, -0.01f);
                    view = frame(4, drawn);
                    worst = Math.Max(worst, (view - prev).Length);
                    prev = view;
                }
                Approx("the view rides the drawn head by the end of the animation", (view - drawn).Length, 0f);
                prev = view;
                agent += new Vec3(0.4f, 0f, -0.1f);  // the engine puts the rider down beside the horse at the end
                Vec3 standing = agent + new Vec3(0f, 0.1f, 1.7f);
                Vec3 release = frame(1, standing);
                PropertyInfo settled = camera.GetProperty("SeamSettled", flags);
                Check("TEST 1438: a hand-over glide is not settled while it runs (the saddle's spine reference waits)",
                      settled != null && !(bool)settled.GetValue(null));
                Report((release - prev).Length < 0.02f,
                       "the hand-over to the standing point keeps the view moving, no jump ("
                       + ((release - prev).Length * 1000f).ToString("F1") + " mm on its frame)");
                prev = release;
                for (int i = 0; i < 270; i++)
                {
                    view = frame(1, standing);
                    worst = Math.Max(worst, (view - prev).Length);
                    prev = view;
                }
                Check("TEST 1438: and settled once it has landed",
                      settled != null && (bool)settled.GetValue(null));
                // 2 m/s glide plus the 0.9 m/s descent it carries; a jump would read tens of m/s.
                Report((view - standing).Length < 1e-3f && worst / (1f / 90f) <= 3f,
                       "then it glides onto the standing point (" + ((view - standing).Length * 1000f).ToString("F2")
                       + " mm off at the end, fastest " + (worst * 90f).ToString("F2") + " m/s)");
            }
            finally
            {
                key.SetValue(null, -1);
                camera.GetField("_seamKey", flags).SetValue(null, -1);
                valid.SetValue(null, false);
            }

            // TEST 1439: after a dismount, a 0.4 m step under the view glides - capped at
            // 2.5 m/s, no frame a jump - and is all but done inside the 1 s window.
            MethodInfo landM = typeof(VrRoomscale).GetMethod("LandStep", flags);
            if (landM == null)
            {
                Fail("VrRoomscale.LandStep not found via reflection");
                return;
            }
            float pending = 0.4f, biggest = 0f;
            for (int i = 0; i < 90; i++)
            {
                float stepNow = (float)landM.Invoke(null, new object[] { pending, 1f / 90f });
                biggest = Math.Max(biggest, stepNow);
                pending -= stepNow;
            }
            Report(biggest * 90f <= 2.5f + 1e-3f && pending < 0.002f,
                   "TEST 1439: the landing step glides (fastest " + (biggest * 90f).ToString("F2") + " m/s, "
                   + (pending * 1000f).ToString("F1") + " mm left after 1 s)");

            // TEST 1437: a dismount to the right whose animation leans the head 0.2 m
            // LEFT first: body and view never move left, and end pushed 0.30 m out.
            MethodInfo shiftM = camera.GetMethod("DismountShift", flags);
            if (shiftM == null)
            {
                Fail("VrCameraDriver.DismountShift not found via reflection");
                return;
            }
            foreach (int side in new[] { 1, -1 })
            {
                float latCam = 0f, prevPlace = 0f, wrongWay = 0f, place = 0f;
                for (int i = 0; i <= 100; i++)
                {
                    float t = i / 100f;
                    // left (against the side) to -0.2 by 30%, then out to +0.7 at the end
                    float lat = side * (t < 0.3f ? -0.2f * t / 0.3f : -0.2f + 0.9f * (t - 0.3f) / 0.7f);
                    object[] a = { latCam, lat, side, 0.30f, t };
                    float shift = (float)shiftM.Invoke(null, a);
                    latCam = (float)a[0];
                    place = lat + shift;
                    wrongWay = Math.Max(wrongWay, -side * (place - prevPlace));
                    prevPlace = place;
                }
                Report(wrongWay < 1e-5f && Math.Abs(place - side * 1.0f) < 1e-4f,
                       "dismount to the " + (side > 0 ? "right" : "left") + " (TEST 1437): never moves the other way (worst "
                       + (wrongWay * 1000f).ToString("F2") + " mm), ends " + Math.Abs(place).ToString("F2") + " m out (0.70 + 0.30 push)");
            }
        }

        private static void DeploymentPlayerHandoff()
        {
            Section("deployment Ready centers the player on the spawn");
            const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
            Type camera = typeof(VrCameraDriver), aim = typeof(VrEngineAim);
            Type body = camera.Assembly.GetType("BannerlordVR.VR.VrHeadBody", true);
            var saved = new Dictionary<FieldInfo, object>();
            foreach (string name in new[] { "_wasDrivingLook", "_recentreRequested", "_manualRecentre", "_keepHeight",
                "_keepYaw", "_heightZ", "_haveHeightZ", "_settleAt", "_haveZero", "_keepZero", "_rezeroYaw", "_zeroEye" })
            {
                FieldInfo field = camera.GetField(name, flags);
                saved[field] = field.GetValue(null);
            }
            foreach (FieldInfo field in aim.GetFields(flags))
                if (!field.IsInitOnly && !field.IsLiteral && field.Name != "_bearingDelta" && field.Name != "_elevationDelta"
                    && field.Name != "_bearing" && field.Name != "_elevation") saved[field] = field.GetValue(null);
            foreach (string name in new[] { "_recapture", "_torsoMount", "_haveSaddle", "_saddleCalm" })
            {
                FieldInfo field = body.GetField(name, flags);
                saved[field] = field.GetValue(null);
            }
            try
            {
                MethodInfo begin = camera.GetMethod("BeginPlayerControl", flags);
                MethodInfo compute = camera.GetMethod("ComputeRecentre", flags);
                MethodInfo levelEye = camera.GetMethod("LevelEye", flags);
                foreach (float yaw in new[] { 0.7f, -2.4f })
                {
                    camera.GetField("_haveZero", flags).SetValue(null, false);     // TEST 1430: the session's first Ready
                    camera.GetField("_heightZ", flags).SetValue(null, 2.2f);
                    camera.GetField("_haveHeightZ", flags).SetValue(null, true);
                    camera.GetField("_keepHeight", flags).SetValue(null, true);
                    camera.GetField("_keepYaw", flags).SetValue(null, true);
                    aim.GetField("_haveHeadBase", flags).SetValue(null, true);
                    aim.GetField("_prevMouseYaw", flags).SetValue(null, 0.4f);
                    body.GetField("_haveSaddle", flags).SetValue(null, true);
                    body.GetField("_saddleCalm", flags).SetValue(null, 0.5f);
                    MatrixFrame head = new MatrixFrame(Compose(-1.1f, -0.5f), new Vec3(0.4f, -0.3f, 1.65f));
                    Vec2 facing = new Vec2((float)Math.Sin(yaw), (float)Math.Cos(yaw));
                    begin.Invoke(null, new object[] { head, new Vec3(-facing.x, -facing.y, 0f), facing });
                    Expect("Ready and repeated spawns use the actual facing instead of the opposite deployment look",
                        VrEngineAim.BodyHeading().f, new Vec3(facing.x, facing.y, 0f));
                    Check("Ready requests a full stance reset without keeping the deployment yaw or height",
                        (bool)camera.GetField("_recentreRequested", flags).GetValue(null)
                        && (bool)camera.GetField("_manualRecentre", flags).GetValue(null)
                        && !(bool)camera.GetField("_keepHeight", flags).GetValue(null)
                        && !(bool)camera.GetField("_keepYaw", flags).GetValue(null));
                    Vec3 level = (Vec3)levelEye.Invoke(null, new object[] { head });
                    Approx("the mounted settle uses the new stance height instead of the old menu height",
                        (float)camera.GetField("_heightZ", flags).GetValue(null), level.z);
                    MatrixFrame recentre = (MatrixFrame)compute.Invoke(null, new object[] { head, null, null, null });
                    Approx("Ready centers the level eye at the spawn", recentre.TransformToParent(level).Length, 0f);
                    MatrixFrame spawn = new MatrixFrame(VrEngineAim.BodyHeading(), Vec3.Zero);
                    MatrixFrame view = spawn.TransformToParent(recentre).TransformToParent(head);
                    Expect("the headset faces along the spawn after Ready even if turned during formation setup",
                        VrMath.YawOnly(view.rotation).f, new Vec3(facing.x, facing.y, 0f));
                    Check("Ready clears old head and input history before aiming resumes",
                        !(bool)aim.GetField("_haveHeadBase", flags).GetValue(null)
                        && (float)aim.GetField("_prevMouseYaw", flags).GetValue(null) == 0f);
                    Check("Ready requires a fresh saddle calibration",
                        !(bool)body.GetField("_haveSaddle", flags).GetValue(null)
                        && (float)body.GetField("_saddleCalm", flags).GetValue(null) == 0f);
                }
                // TEST 1430: a later Ready keeps the zero (and its height) - only a manual recentre moves it.
                camera.GetField("_haveZero", flags).SetValue(null, true);
                camera.GetField("_heightZ", flags).SetValue(null, 1.5f);
                MatrixFrame later = new MatrixFrame(Compose(0.3f, 0f), new Vec3(-0.6f, 0.2f, 1.2f));
                begin.Invoke(null, new object[] { later, new Vec3(0f, 1f, 0f), new Vec2(0f, 1f) });
                Check("a later Ready keeps the manual zero", (bool)camera.GetField("_keepZero", flags).GetValue(null));
                Approx("a later Ready keeps the manual height", (float)camera.GetField("_heightZ", flags).GetValue(null), 1.5f);
                Check("a later Ready still faces the look along the spawn (TEST 1431)",
                    (bool)camera.GetField("_rezeroYaw", flags).GetValue(null));
                Vec3 zeroEye = new Vec3(0.2f, -0.1f, 1.6f);
                MatrixFrame rezero = (MatrixFrame)camera.GetMethod("ComputeRecentre", flags)
                    .Invoke(null, new object[] { later, null, null, zeroEye });
                Approx("the kept zero's point is still the seat", rezero.TransformToParent(zeroEye).Length, 0f);
                Expect("and the current look is forward", VrMath.YawOnly(rezero.TransformToParent(later).rotation).f,
                    new Vec3(0f, 1f, 0f));
                camera.GetMethod("RequestRecentre", flags).Invoke(null, new object[] { false, false });
                Check("a manual recentre moves the zero", !(bool)camera.GetField("_keepZero", flags).GetValue(null));

                aim.GetMethod("BeginControl", flags).Invoke(null, new object[] { new Vec3(1f, 0f, 0f), Vec2.Zero });
                Expect("missing spawn facing falls back to the available look", VrEngineAim.BodyHeading().f, new Vec3(1f, 0f, 0f));

                // TEST 1430: the recentre glide starts exactly on the old view and ends on the new one.
                MethodInfo glide = camera.GetMethod("GlideFrame", flags);
                MatrixFrame oldView = new MatrixFrame(VrMath.HeadingFromForward(new Vec3(1f, 0f, 0f)), new Vec3(2f, 1f, 1.6f));
                MatrixFrame newView = new MatrixFrame(VrMath.HeadingFromForward(new Vec3(0f, 1f, 0f)), new Vec3(0.5f, -1f, 1.4f));
                Vec3 headLocal = new Vec3(0.1f, 0.2f, 0.3f);
                Vec3 newHead = newView.TransformToParent(headLocal);
                float glideYaw = (float)(Math.Atan2(oldView.rotation.f.x, oldView.rotation.f.y)
                                         - Math.Atan2(newView.rotation.f.x, newView.rotation.f.y));
                Vec3 glideMove = oldView.TransformToParent(headLocal) - newHead;
                MatrixFrame start = (MatrixFrame)glide.Invoke(null, new object[] { newView, newHead, glideMove, glideYaw, 0f });
                Expect("glide starts on the old head", start.TransformToParent(headLocal), oldView.TransformToParent(headLocal));
                Expect("glide starts facing the old way", start.rotation.f, oldView.rotation.f);
                MatrixFrame end = (MatrixFrame)glide.Invoke(null, new object[] { newView, newHead, glideMove, glideYaw, 1f });
                Expect("glide ends on the new view", end.origin, newView.origin);
            }
            finally
            {
                foreach (var state in saved) state.Key.SetValue(null, state.Value);
            }
        }

        // -- 5. Frustum extents ------------------------------------------------
        private static void Frustum()
        {
            Section("frustum");

            // A typical asymmetric Quest-style FOV, in radians.
            var fov = new BvrFov
            {
                AngleLeft = -0.90f,
                AngleRight = 0.80f,
                AngleUp = 0.85f,
                AngleDown = -0.92f,
            };

            VrMath.FovToFrustum(fov, 0.05f, out float l, out float r, out float b, out float t);

            Check("left is negative", l < 0f);
            Check("right is positive", r > 0f);
            Check("bottom is negative", b < 0f);
            Check("top is positive", t > 0f);
            Check("frustum is asymmetric horizontally", Math.Abs(Math.Abs(l) - Math.Abs(r)) > 1e-4f);
            Approx("left extent", l, (float)Math.Tan(-0.90) * 0.05f);
        }

        // -- helpers -----------------------------------------------------------

        /// <summary>Bannerlord-space rotation for a given yaw (about +Z) and
        /// pitch (about the yawed side axis), built independently of VrMath.</summary>
        private static Mat3 Compose(float yaw, float pitch)
        {
            float cy = (float)Math.Cos(yaw), sy = (float)Math.Sin(yaw);
            float cp = (float)Math.Cos(pitch), sp = (float)Math.Sin(pitch);

            var f = new Vec3(-sy * cp, cy * cp, sp, -1f);
            var s = new Vec3(cy, sy, 0f, -1f);
            Vec3 u = Vec3.CrossProduct(s, f);

            Mat3 m = default;
            m.f = f; m.s = s; m.u = u;
            return m;
        }

        /// <summary>Pitch about the +X (side) axis. Negative pitches the forward
        /// vector downward, toward -Z.</summary>
        private static Mat3 PitchAboutX(float angle)
        {
            float c = (float)Math.Cos(angle), s = (float)Math.Sin(angle);
            Mat3 m = default;
            m.s = new Vec3(1f, 0f, 0f, -1f);
            m.f = new Vec3(0f, c, s, -1f);
            m.u = new Vec3(0f, -s, c, -1f);
            return m;
        }

        private static BvrVec3 Xr(float x, float y, float z) => new BvrVec3 { X = x, Y = y, Z = z };
        private static BvrQuat Quat(float x, float y, float z, float w) => new BvrQuat { X = x, Y = y, Z = z, W = w };

        private static void Dump(string label, MatrixFrame f)
        {
            Console.WriteLine(string.Format(
                "    {0,-20} origin=({1,6:F3},{2,6:F3},{3,6:F3})  s=({4,6:F3},{5,6:F3},{6,6:F3})  " +
                "f=({7,6:F3},{8,6:F3},{9,6:F3})  u=({10,6:F3},{11,6:F3},{12,6:F3})",
                label, f.origin.x, f.origin.y, f.origin.z,
                f.rotation.s.x, f.rotation.s.y, f.rotation.s.z,
                f.rotation.f.x, f.rotation.f.y, f.rotation.f.z,
                f.rotation.u.x, f.rotation.u.y, f.rotation.u.z));
        }


        // -- 7. Which hand does weapon_bone_side actually select? --------------
        //
        // TEST 58 shipped weapon_bone_side = _r against a GUESSED bone table of
        // 'hand_R'. The real skeleton is 'l_hand' and 'r_hand', and "r_hand"
        // does not contain "_r" - so the side never matched, the search fell
        // back to the first bone containing 'hand', and that is the LEFT one.
        // The mod posed the empty hand at 120 fps and the weapon never moved.
        //
        // The failure had no symptom other than absence, which is exactly the
        // kind of thing a table of strings should be catching instead of a
        // headset. Both conventions are asserted here, in both directions, so
        // neither can be traded for the other again.
        private static void BoneSideMatching()
        {
            Section("bone side matching");

            // name, side, expected
            object[][] cases =
            {
                // The real skeleton, and the exact case that was broken.
                new object[] { "r_hand", "_r", true  },
                new object[] { "l_hand", "_r", false },

                // The convention the config was written against still works.
                new object[] { "hand_r", "_r", true  },
                new object[] { "hand_l", "_r", false },

                // Either way of writing the side selects either convention.
                new object[] { "r_hand", "r_", true  },
                new object[] { "hand_r", "r_", true  },
                new object[] { "r_hand", "r",  true  },
                new object[] { "l_hand", "r",  false },

                // Other separators, and a side in the middle of a name.
                new object[] { "hand.r",       "_r", true  },
                new object[] { "bip01_r_hand", "_r", true  },
                new object[] { "bip01_l_hand", "_r", false },

                // The point of matching a TOKEN rather than a letter: 'r'
                // appears inside plenty of left-hand bone names.
                new object[] { "l_forearm_twist", "r", false },
                new object[] { "l_hand_ring0",    "r", false },

                // Left-handed players get the mirror of all of it.
                new object[] { "l_hand", "_l", true  },
                new object[] { "r_hand", "_l", false },

                // No side configured means every candidate qualifies.
                new object[] { "l_hand", "", true },

                // The two names this actually has to separate now. VrHandSlots
                // asks which side the MAIN hand bone is on to turn "the bow goes
                // in my left hand" into a bone index, and it asks with a bare
                // letter, so these two are the load-bearing rows of the table.
                new object[] { "r_hand", "l", false },
                new object[] { "l_hand", "l", true  },
            };

            foreach (object[] c in cases)
            {
                string name = (string)c[0];
                string side = (string)c[1];
                bool want = (bool)c[2];
                bool got = VrBoneNames.MatchesSide(name, side);

                Report(got == want, string.Format(
                    "{0,-18} side {1,-4} -> {2,-5} (want {3})", name, "'" + side + "'", got, want));
            }
        }

        // -- 7b. Does the overlay struct match the one C thinks it is? --------
        //
        // BvrOverlayState crosses a P/Invoke boundary, and a layout mismatch
        // there does not fail to compile. It reads the stack wrong and hands the
        // game a world scale built out of whatever was in the next register -
        // which is exactly the failure mode that made a struct worth having over
        // the eleven-parameter signature it replaced.
        //
        // The native side asserts sizeof == 144 at compile time. This is the other
        // half of that pair: the same number, checked against what the marshaller
        // will actually do, plus the offsets, so a field inserted in the middle of
        // one declaration and not the other is caught by a test run rather than by
        // a world that is suddenly the wrong size.
        private static void BattleChat()
        {
            Section("battle-only chat");
            Type patch = typeof(SubModule).Assembly.GetType("BannerlordVR.Patches.BattleChatPatch", true);
            const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
            FieldInfo show = patch.GetField("Show", flags);
            MethodInfo hide = patch.GetMethod("Hide", flags);
            Type viewPatch = patch.GetNestedType("ViewPatch", BindingFlags.NonPublic);
            Check("the installed game's chat focus-close method binds", viewPatch.GetField("CloseChat", flags).GetValue(null) is Delegate);
            Type chatView = viewPatch.GetMethod("Postfix", flags).GetParameters()[0].ParameterType;
            Check("the installed game's chat tick can be patched", chatView.GetMethod("OnTick", BindingFlags.Instance | BindingFlags.NonPublic) != null);
            bool saved = (bool)show.GetValue(null);
            Func<bool, bool, MissionMode?, bool> hidden = (active, multiplayer, mode) =>
                (bool)hide.Invoke(null, new object[] { active, multiplayer, mode, Mission.MissionCombatType.Combat });
            try
            {
                show.SetValue(null, false);
                foreach (MissionMode mode in new[] { MissionMode.Battle, MissionMode.Deployment, MissionMode.Duel,
                    MissionMode.Tournament, MissionMode.Stealth })
                {
                    Check(mode + " chat is hidden while the VR toggle is off", hidden(true, false, mode));
                    Check(mode + " chat is unchanged outside VR", !hidden(false, false, mode));
                    Check(mode + " multiplayer chat is unchanged", !hidden(true, true, mode));
                }
                Check("campaign and main-menu chat stay visible", !hidden(true, false, null));
                Check("conversation chat stays visible", !hidden(true, false, MissionMode.Conversation));
                Check("barter chat stays visible", !hidden(true, false, MissionMode.Barter));
                Check("peaceful town scenes keep chat even in Battle mode", !(bool)hide.Invoke(null,
                    new object[] { true, false, MissionMode.Battle, Mission.MissionCombatType.NoCombat }));
                Check("arena combat hides battle chat", (bool)hide.Invoke(null,
                    new object[] { true, false, MissionMode.Tournament, Mission.MissionCombatType.ArenaCombat }));
                Check("pre-battle deployment hides chat before combat starts", (bool)hide.Invoke(null,
                    new object[] { true, false, MissionMode.Deployment, Mission.MissionCombatType.NoCombat }));
                Check("peaceful startup scenes keep chat", !hidden(true, false, MissionMode.StartUp));
                show.SetValue(null, true);
                Check("enabling battle chat takes effect live", !hidden(true, false, MissionMode.Battle));
            }
            finally { show.SetValue(null, saved); }
        }

        /// <summary>The VR Settings window (VrOptionsScreen) offers every setting the
        /// in-headset panel saves - a new panel setting without a window row fails here -
        /// and every row Reset to Defaults reads has a value in the module's default cfg.</summary>
        private static void VrSettingsWindow()
        {
            Section("VR Settings window");
            Type screen = typeof(VrMenu).Assembly.GetType("BannerlordVR.VR.VrOptionsScreen");
            var tabs = (System.Collections.IEnumerable)screen.GetMethod("Catalogue", BindingFlags.Static | BindingFlags.NonPublic)
                .Invoke(null, null);
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var fallback = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int rows = 0;
            foreach (object tab in tabs)
                foreach (object row in (System.Collections.IEnumerable)tab.GetType()
                             .GetMethod("All", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(tab, null))
                {
                    rows++;
                    if (row.GetType().GetField("Key", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(row) is string key)
                    {
                        keys.Add(key);
                        if (row.GetType().GetField("Fallback", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(row) != null)
                            fallback.Add(key);
                    }
                }

            string root = Path.Combine(Path.GetDirectoryName(typeof(Program).Assembly.Location), "..", "..");
            string menu = File.ReadAllText(Path.Combine(root, "managed", "BannerlordVR", "VR", "VrMenu.cs"));
            // Owner-hidden from the panel (TEST 551, 2026-11-06) or folded into one window row.
            var notOnWindow = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "hide_body", "hands_only", "combat_friendly_fire", "holster", "weight_original", "fov_true_vertical",
                "combat", "melee", "body_ik", "roomscale", "holster_classic",
            };
            var missing = new List<string>();
            foreach (System.Text.RegularExpressions.Match m in
                     System.Text.RegularExpressions.Regex.Matches(menu, @"VrConfig\.Save\(""([a-z0-9_]+)"""))
                if (!keys.Contains(m.Groups[1].Value) && !notOnWindow.Contains(m.Groups[1].Value) && !missing.Contains(m.Groups[1].Value))
                    missing.Add(m.Groups[1].Value);
            Check(rows + " rows; every panel setting has one" + (missing.Count > 0 ? " - missing: " + string.Join(", ", missing) : ""),
                  missing.Count == 0 && rows > 60);

            var cfg = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string line in File.ReadAllLines(Path.Combine(root, "module", "BannerlordVR.default.cfg")))
                if (line.IndexOf('=') > 0 && !line.TrimStart().StartsWith("#"))
                    cfg.Add(line.Substring(0, line.IndexOf('=')).Trim());
            var noDefault = new List<string>();
            foreach (string k in keys)
                if (!cfg.Contains(k) && !fallback.Contains(k))
                    noDefault.Add(k);
            Check("every Reset key has a default" + (noDefault.Count > 0 ? " - none for: " + string.Join(", ", noDefault) : ""),
                  noDefault.Count == 0);
        }

        private static void OverlayAbi()
        {
            Section("overlay ABI layout");

            Type t = typeof(BvrOverlayState);

            Report(Marshal.SizeOf(t) == 1148 &&Marshal.OffsetOf(t, "WristHudWidth").ToInt32() == 176
                   && Marshal.OffsetOf(t, "Vrs").ToInt32() == 180
                   && Marshal.OffsetOf(t, "VrsEye").ToInt32() == 184
                   && Marshal.OffsetOf(t, "HeadUpMounted").ToInt32() == 188
                   && Marshal.OffsetOf(t, "ArmScale").ToInt32() == 192
                   && Marshal.OffsetOf(t, "BodyWeight").ToInt32() == 196
                   && Marshal.OffsetOf(t, "HudHitMarker").ToInt32() == 200
                   && Marshal.OffsetOf(t, "HudPrompts").ToInt32() == 204
                   && Marshal.OffsetOf(t, "HandFingers").ToInt32() == 208
                   && Marshal.OffsetOf(t, "MapHandUiWidth").ToInt32() == 212
                   && Marshal.OffsetOf(t, "DpadThumbrest").ToInt32() == 216
                   && Marshal.OffsetOf(t, "UiWorldScaleMap").ToInt32() == 224
                   && Marshal.OffsetOf(t, "OwnShieldBash").ToInt32() == 228
                   && Marshal.OffsetOf(t, "UiWorldScaleDeploy").ToInt32() == 232
                   && Marshal.OffsetOf(t, "UiRecenterNewScreen").ToInt32() == 236
                   && Marshal.OffsetOf(t, "UiRecenterAngle").ToInt32() == 240
                   && Marshal.OffsetOf(t, "FovTrueVertical").ToInt32() == 244
                   && Marshal.OffsetOf(t, "ToolMode").ToInt32() == 248
                   && Marshal.OffsetOf(t, "ToolCommand").ToInt32() == 260
                   && Marshal.OffsetOf(t, "ToolValue").ToInt32() == 264
                   && Marshal.OffsetOf(t, "ToolLabel").ToInt32() == 288
                   && Marshal.OffsetOf(t, "ToolStatus").ToInt32() == 416
                   && Marshal.OffsetOf(t, "ToolProfile").ToInt32() == 544
                   && Marshal.OffsetOf(t, "ToolSlot0").ToInt32() == 552
                   && Marshal.OffsetOf(t, "ToolSlot3").ToInt32() == 696
                   && Marshal.OffsetOf(t, "FovCropH").ToInt32() == 744
                   && Marshal.OffsetOf(t, "FovCropV").ToInt32() == 748
                   && Marshal.OffsetOf(t, "FovCropDetailed").ToInt32() == 752
                   && Marshal.OffsetOf(t, "FovCropDown").ToInt32() == 768
                   && Marshal.OffsetOf(t, "SharpenMode").ToInt32() == 772
                   && Marshal.OffsetOf(t, "DlssPreset").ToInt32() == 776
                   && Marshal.OffsetOf(t, "GripToggle").ToInt32() == 780
                   && Marshal.OffsetOf(t, "ChestFollowsHead").ToInt32() == 784
                   && Marshal.OffsetOf(t, "HeadForwardMounted").ToInt32() == 788
                   && Marshal.OffsetOf(t, "DynamicArmLength").ToInt32() == 792
                   && Marshal.OffsetOf(t, "ImprovedArmIk").ToInt32() == 796
                   && Marshal.OffsetOf(t, "OriginalWeight").ToInt32() == 800
                   && Marshal.OffsetOf(t, "MountedCameraLimited").ToInt32() == 804
                   && Marshal.OffsetOf(t, "WorldCollision").ToInt32() == 808
                   && Marshal.OffsetOf(t, "EnemyPhysics").ToInt32() == 812
                   && Marshal.OffsetOf(t, "EnemySwingVanillaDeath").ToInt32() == 816
                   && Marshal.OffsetOf(t, "MiddleThumbrest").ToInt32() == 820
                   && Marshal.OffsetOf(t, "LeftHanded").ToInt32() == 824
                   && Marshal.OffsetOf(t, "BattleChat").ToInt32() == 828
                   && Marshal.OffsetOf(t, "SolidLongShafts").ToInt32() == 832
                   && Marshal.OffsetOf(t, "CatchKeepsSpot").ToInt32() == 836
                   && Marshal.OffsetOf(t, "HolsterClassic").ToInt32() == 840
                   && Marshal.OffsetOf(t, "HolsterCommand").ToInt32() == 856
                   && Marshal.OffsetOf(t, "HolsterValue").ToInt32() == 860
                   && Marshal.OffsetOf(t, "HolsterLabel").ToInt32() == 884
                   && Marshal.OffsetOf(t, "HolsterStatus").ToInt32() == 1012
                   && Marshal.OffsetOf(t, "HideShoulders").ToInt32() == 1140
                   && Marshal.OffsetOf(t, "FarWeaponLod0").ToInt32() == 1144,
                string.Format(
                "BvrOverlayState is {0} bytes (want 1148, FarWeaponLod0 last at 1144; bvr_api.cpp static_asserts it)",
                Marshal.SizeOf(t)));

            // Forty-one four-byte fields in declared order. Named individually
            // rather than looped, because the point is that THESE names sit at
            // THESE offsets - a loop over GetFields would happily agree with a
            // struct whose fields had been reordered.
            string[] names =
            {
                "WorldScale", "RenderScale", "StereoMode", "StereoPending",
                "CalibState", "CalibHand", "CalibProgress", "CalibSpread",
                "CalibHave",
                "CalibX", "CalibY", "CalibZ", "CalibYaw", "CalibPitch", "CalibRoll",
                "CalibCommand", "HideBody", "MotionHands",
                "UiShow", "UiWidth", "UiDistance",
                "ScreenWidth", "ScreenDistance",
                "TableauProbe", "TableauProbeState", "Sharpen", "StickMouseSpeed",
                "ResolutionApply", "ResolutionState", "PhysicalCombat", "BodyIk",
                "MotionMelee", "FriendlyFire", "GripController", "Holster", "MapVr",
                "HeadUp", "HeadForward", "BodyTurnDeg", "Recenter", "HandsOnly",
            };

            for (int i = 0; i < names.Length; i++)
            {
                int want = i * 4;
                int got = Marshal.OffsetOf(t, names[i]).ToInt32();
                Report(got == want, string.Format(
                    "{0,-14} at offset {1,2} (want {2})", names[i], got, want));
            }

            // TEST 377: the wrist regions, passed by reference to native.
            Type w = typeof(BvrWristRegions);
            Report(Marshal.SizeOf(w) == 144, string.Format(
                "BvrWristRegions is {0} bytes (want 144, as in bvr_api.h)", Marshal.SizeOf(w)));
            Report(Marshal.OffsetOf(w, "Rects").ToInt32() == 16, string.Format(
                "BvrWristRegions.Rects at offset {0} (want 16)", Marshal.OffsetOf(w, "Rects").ToInt32()));

            // TEST 378: the laser's hit, read back from native.
            Type l = typeof(BvrLaser);
            Report(Marshal.SizeOf(l) == 24 && Marshal.OffsetOf(l, "U").ToInt32() == 12, string.Format(
                "BvrLaser is {0} bytes with U at {1} (want 24 and 12, as in bvr_api.h)",
                Marshal.SizeOf(l), Marshal.OffsetOf(l, "U").ToInt32()));
        }

        // -- 8. Does the grip put the hand where the CONTROLLER is? -----------
        //
        // This is the regression test for the bug the log caught. The first
        // calibration captured the whole rigid transform between the controller
        // and the hand the animation had drawn:
        //
        //     grip = controller' * animatedHand
        //
        // which is correct arithmetic and a wrong definition, because the
        // translation in it is the gap between the player's arm and the
        // character's - a number with no meaning that was then held forever. The
        // log shows it landing anywhere from 3 cm to 63 cm on successive presses
        // of the same key.
        //
        // The claim now splits in two, and the second half is what these check:
        //
        //     rotation  averaged from the animation  (the mesh binding is real)
        //     position  taken from the controller    (OpenXR grip = palm centroid)
        //
        // So after a capture the posed hand must be AT the controller and turned
        // the way the animation had it - and must be at the controller no matter
        // how far away the animation's arm happened to be. That last property is
        // the one the old code failed, and it is asserted with an animated hand
        // deliberately placed most of a metre away.
        //
        // Asserted against the SHIPPED MatrixFrame, because the underlying claim
        // is about TransformToLocal and TransformToParent being true inverses for
        // frames, not just for vectors.
        private static void GripCalibration()
        {
            Section("grip calibration");

            // A controller somewhere awkward: translated, and yawed 90 degrees so
            // a wrong composition order cannot pass by symmetry.
            Mat3 yaw90 = default;
            yaw90.s = new Vec3(0f, -1f, 0f, -1f);
            yaw90.f = new Vec3(1f, 0f, 0f, -1f);
            yaw90.u = new Vec3(0f, 0f, 1f, -1f);

            MatrixFrame controller = default;
            controller.rotation = yaw90;
            controller.origin = new Vec3(3f, -2f, 1.4f, -1f);

            // The hand as the animation has it: pointing somewhere else entirely,
            // and 0.79 m away - about what the log recorded on its worst press.
            Mat3 pitch = default;
            pitch.s = new Vec3(1f, 0f, 0f, -1f);
            pitch.f = new Vec3(0f, 0f, 1f, -1f);
            pitch.u = new Vec3(0f, -1f, 0f, -1f);

            MatrixFrame hand = default;
            hand.rotation = pitch;
            hand.origin = new Vec3(3.4f, -2.6f, 1.83f, -1f);

            // The other hand, somewhere else again, so the two cannot pass by
            // being accidentally equal.
            MatrixFrame other = default;
            other.rotation = Mat3.Identity;
            other.origin = new Vec3(-1f, 0.5f, 1.2f, -1f);

            // -- the automatic pass -------------------------------------------
            VrHandCalibration.StartAuto(persist: false);

            Check("the automatic pass watches both hands",
                VrHandCalibration.SamplingFor(HandRole.Main)
                && VrHandCalibration.SamplingFor(HandRole.Off));

            Check("and reports itself busy, so the pad goes quiet",
                VrHandCalibration.Capturing);

            for (int i = 0; i < 9; i++)
            {
                VrHandCalibration.Observe(HandRole.Main, controller, hand);
                VrHandCalibration.Observe(HandRole.Off, controller, other);
            }

            VrHandCalibration.Accept();   // "take what you have now"

            Check("the pass finishes", !VrHandCalibration.Capturing
                && !VrHandCalibration.SamplingFor(HandRole.Main)
                && !VrHandCalibration.SamplingFor(HandRole.Off));

            Check("both hands come out calibrated", VrHandCalibration.HaveMask == 3);

            // A character standing perfectly still is the best case, and it must
            // read as such - otherwise the warning that says "you were moving"
            // cries wolf on every good capture.
            Approx("a still capture reports no wobble", VrHandCalibration.SpreadDegrees, 0f);

            Check("capture reports a grip",
                VrHandCalibration.TryGrip(HandRole.Main, out MatrixFrame grip));

            MatrixFrame posed = controller.TransformToParent(grip);

            // 1. THE BUG. The hand goes where the controller is, not where the
            //    animation's arm was. Nothing about the 0.79 m survives.
            Approx("posed hand sits on the controller",
                (posed.origin - controller.origin).Length, 0f);

            // 2. The half that IS captured: the orientation the animation was
            //    holding the weapon at, reproduced exactly.
            Expect("posed hand keeps the animation's forward", posed.rotation.f, hand.rotation.f);
            Expect("posed hand keeps the animation's up", posed.rotation.u, hand.rotation.u);

            // 3. Moved and turned, the hand must follow rigidly: still on the
            //    controller, still the same orientation relative to it. This is
            //    the "and it tracks" claim, and it is the one that fails if the
            //    grip is stored in the wrong space.
            MatrixFrame moved = default;
            moved.rotation = Mat3.Identity;
            moved.origin = new Vec3(-7f, 5f, 0.9f, -1f);

            MatrixFrame movedHand = moved.TransformToParent(grip);

            Approx("hand stays on the controller after it moves",
                (movedHand.origin - moved.origin).Length, 0f);

            Vec3 fBefore = controller.rotation.TransformToLocal(posed.rotation.f);
            Vec3 fAfter = moved.rotation.TransformToLocal(movedHand.rotation.f);
            Expect("hand keeps its orientation", fAfter, fBefore);

            // 4. The two hands are mirror images, not copies - l_hand and r_hand
            //    are mirrored and so are the OpenXR grip poses. One pass fills in
            //    both, and they must not come out as the same answer.
            Check("the off hand has its own grip",
                VrHandCalibration.TryGrip(HandRole.Off, out MatrixFrame offGrip));
            Check("and it is a different one",
                (offGrip.rotation.f - grip.rotation.f).Length > 0.01f);

            AveragingAndWobble(controller, hand, other);
            GripSliders(controller);
            GripPersistence(grip);
        }

        // -- 8b. Is the automatic pass actually better than one frame? ---------
        //
        // Averaging is the whole reason the automatic mode exists rather than a
        // single snapshot. The first version could be run twice in a row and
        // disagree with itself, because one frame taken mid-swing gives a
        // mid-swing grip.
        //
        // Two claims, and both matter:
        //
        //   the mean lands BETWEEN the samples, so a swing either side of a
        //   neutral pose averages back to the neutral pose;
        //
        //   the wobble figure reports how far apart they were, so a capture taken
        //   while walking can say so instead of being quietly presented as an
        //   answer. That number is what the panel colours yellow.
        private static void AveragingAndWobble(MatrixFrame controller, MatrixFrame hand,
                                               MatrixFrame other)
        {
            const float swingDeg = 12f;

            MatrixFrame early = hand;
            early.rotation.RotateAboutUp(swingDeg * (float)(Math.PI / 180.0));

            MatrixFrame late = hand;
            late.rotation.RotateAboutUp(-swingDeg * (float)(Math.PI / 180.0));

            VrHandCalibration.StartAuto(persist: false);
            VrHandCalibration.Observe(HandRole.Main, controller, early);
            VrHandCalibration.Observe(HandRole.Main, controller, late);
            VrHandCalibration.Observe(HandRole.Off, controller, other);
            VrHandCalibration.Accept();

            VrHandCalibration.TryGrip(HandRole.Main, out MatrixFrame avg);
            MatrixFrame posed = controller.TransformToParent(avg);

            // Neither sample was the neutral pose; their average is.
            Expect("two samples average to the pose between them",
                posed.rotation.f, hand.rotation.f);

            // And the spread says how far apart they were, in the units the panel
            // prints. Loose bounds - this is a circular statistic, not the exact
            // half-angle - but it has to land near the truth or the warning
            // threshold means nothing.
            float spread = VrHandCalibration.SpreadDegrees;
            Report(spread > swingDeg - 3f && spread < swingDeg + 3f, string.Format(
                "wobble of two samples {0} deg apart reads {1:0.0} (want near {2})",
                swingDeg * 2f, spread, swingDeg));
        }

        // -- 8c. Do the sliders move the hand the way their labels say? --------
        //
        // The sliders exist because "the hands are not in the same location as my
        // motion controllers" is a complaint about POSITION, and the only honest
        // answer to it is a number the player can move and read back. So the two
        // things that have to be true are that the number arrives where it says
        // it does, and that it does not disturb the orientation the automatic
        // pass measured - the two halves are stored apart precisely so that
        // adjusting one cannot damage the other.
        private static void GripSliders(MatrixFrame controller)
        {
            VrHandCalibration.TryGrip(HandRole.Main, out MatrixFrame before);

            var offset = new Vec3(0.05f, -0.12f, 0.03f, -1f);
            VrHandCalibration.SetAdjustment(HandRole.Main, offset, Vec3.Zero);

            VrHandCalibration.TryGrip(HandRole.Main, out MatrixFrame after);

            // The slider value arrives as a BODY-frame offset, not inside the
            // grip. See VrHandCalibration.BodyOffset: an offset in the
            // controller's frame has no stable directions, so a slider labelled Z
            // stops meaning "up" the moment you turn your hand over.
            Expect("the position sliders land where they say",
                VrHandCalibration.BodyOffset(HandRole.Main), offset);

            // The grip itself is untouched by them - orientation and the small
            // controller-frame wrist offset both.
            Expect("moving the hand does not turn it", after.rotation.f, before.rotation.f);
            Expect("moving the hand does not roll it", after.rotation.u, before.rotation.u);
            Expect("and does not disturb the wrist offset", after.origin, before.origin);

            // THE PROPERTY THE BODY FRAME IS FOR.
            //
            // Roll the controller right over and the offset must still displace
            // the hand the same way in the world. Applied in the controller's
            // frame - which is what this replaced - the same slider would move the
            // hand somewhere else entirely, and a player chasing "my hands are too
            // low" would find the fix stopped working when they turned their wrist.
            Mat3 body = Mat3.Identity;
            Vec3 fromBody = body.TransformToParent(VrHandCalibration.BodyOffset(HandRole.Main));

            Mat3 rolled = controller.rotation;
            rolled.RotateAboutForward((float)Math.PI);
            Vec3 wouldHaveBeen = rolled.TransformToParent(offset);

            Expect("a body-frame offset is the slider value in body axes", fromBody, offset);
            Check("and rolling the controller does not move it",
                (wouldHaveBeen - fromBody).Length > 0.05f);

            // An angle slider turns the hand and leaves its position alone.
            VrHandCalibration.SetAdjustment(HandRole.Main, offset, new Vec3(90f, 0f, 0f, -1f));
            VrHandCalibration.TryGrip(HandRole.Main, out MatrixFrame turned);

            Expect("an angle slider does not move the hand",
                VrHandCalibration.BodyOffset(HandRole.Main), offset);
            Check("an angle slider turns it",
                (turned.rotation.f - before.rotation.f).Length > 0.5f);

            // Back to nought is back to where it started. A slider that cannot be
            // returned to its starting value is a rate with extra steps, which is
            // exactly what these replaced.
            VrHandCalibration.SetAdjustment(HandRole.Main, Vec3.Zero, Vec3.Zero);
            VrHandCalibration.TryGrip(HandRole.Main, out MatrixFrame restored);

            Expect("zeroing the sliders restores the capture", restored.rotation.f,
                before.rotation.f);
            Expect("and its position", restored.origin, before.origin);
        }

        // -- 8d. Does a calibration survive the config file? -------------------
        //
        // Decimal strings and back, with no drift worth seeing - otherwise a
        // calibration quietly degrades every time it is saved and reloaded.
        //
        // Two formats now, written as two lines: nine numbers for the measured
        // rotation, six for the adjustment the sliders show. Splitting them is
        // what keeps the second legible, so both are checked.
        private static void GripPersistence(MatrixFrame grip)
        {
            MethodInfo ser = Method("Serialise");
            MethodInfo par = Method("TryParseRotation");
            MethodInfo serAdj = Method("SerialiseAdjust");
            MethodInfo parAdj = Method("TryParseAdjust");
            MethodInfo parOld = Method("TryParseFrame");

            if (ser == null || par == null || serAdj == null || parAdj == null || parOld == null)
            {
                Fail("VrHandCalibration serialisation helpers not found (renamed?)");
                return;
            }

            // -- the measured rotation, nine numbers --------------------------
            var text = (string)ser.Invoke(null, new object[] { grip.rotation });
            object[] args = { text, null };

            Check("saved rotation parses back", (bool)par.Invoke(null, args));

            var round = (Mat3)args[1];
            Expect("round trip forward", round.f, grip.rotation.f);
            Expect("round trip side", round.s, grip.rotation.s);
            Expect("round trip up", round.u, grip.rotation.u);

            Check("rejects a short rotation line",
                !(bool)par.Invoke(null, new object[] { "1,2,3", null }));
            Check("rejects nonsense",
                !(bool)par.Invoke(null, new object[] { "a,b,c,d,e,f,g,h,i", null }));

            // -- the adjustment, six numbers ----------------------------------
            var offset = new Vec3(0.031f, -0.128f, 0.007f, -1f);
            var euler = new Vec3(12.5f, -90f, 3.25f, -1f);

            var adjText = (string)serAdj.Invoke(null, new object[] { offset, euler });
            object[] adjArgs = { adjText, null, null };

            Check("saved adjustment parses back", (bool)parAdj.Invoke(null, adjArgs));
            Expect("round trip offset", (Vec3)adjArgs[1], offset);
            Expect("round trip angles", (Vec3)adjArgs[2], euler);

            Check("rejects a short adjustment line",
                !(bool)parAdj.Invoke(null, new object[] { "1,2,3", null, null }));

            // -- the older twelve-number format, read only --------------------
            //
            // Someone upgrading has one of these in their config. It has to be
            // readable, because the rotation in it was hard-won; its origin is
            // deliberately not carried, which Migrate handles and this only needs
            // to prove is parseable at all.
            Check("the old twelve-number format still parses",
                (bool)parOld.Invoke(null, new object[]
                    { "1,0,0,0,1,0,0,0,1,0.1,0.2,0.3", null }));
        }

        private static MethodInfo Method(string name)
        {
            return typeof(VrHandCalibration).GetMethod(
                name, BindingFlags.NonPublic | BindingFlags.Static);
        }


        // -- 9. The stick deadzone -------------------------------------------
        //
        // A per-axis deadzone is the common shortcut and it makes diagonals
        // wrong. These check the two properties that matter: dead is dead, and a
        // stick held on the diagonal still points along the diagonal and can
        // still reach full deflection.
        private static void GamepadDeadzone()
        {
            Section("gamepad deadzone");

            MethodInfo m = typeof(VrGamepad).GetMethod(
                "ApplyDeadzone", BindingFlags.NonPublic | BindingFlags.Static);

            if (m == null)
            {
                Fail("VrGamepad.ApplyDeadzone not found (renamed?)");
                return;
            }

            var atRest = (Vec2)m.Invoke(null, new object[] { 0.05f, 0.05f });
            Check("small deflection reads as rest", atRest.x == 0f && atRest.y == 0f);

            var full = (Vec2)m.Invoke(null, new object[] { 0f, 1f });
            Approx("full push reaches 1", full.y, 1f);

            // The diagonal case, which is what a per-axis deadzone gets wrong.
            float d = (float)(1.0 / Math.Sqrt(2.0));
            var diag = (Vec2)m.Invoke(null, new object[] { d, d });
            Approx("diagonal keeps its length", diag.Length, 1f);
            Approx("diagonal keeps its direction", diag.x, diag.y);
        }

        /// <summary>Quest icons (VrGlyphMap): every game pad key the mod sends has a
        /// shipped PNG in both trigger/grip modes, and the swap trades grip and trigger.</summary>
        private static void QuestGlyphs()
        {
            Section("quest glyphs");

            Type map = typeof(VrGamepad).Assembly.GetType("BannerlordVR.VR.VrGlyphMap");
            if (map == null)
            {
                Fail("VrGlyphMap not found (renamed?)");
                return;
            }
            var keys = (string[])map.GetField("Keys", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
            MethodInfo glyphFor = map.GetMethod("GlyphFor", BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo kindOf = map.GetMethod("KindOf", BindingFlags.NonPublic | BindingFlags.Static);
            int Kind(string profile) => (int)kindOf.Invoke(null, new object[] { profile });
            int touch = Kind("/interaction_profiles/oculus/touch_controller");
            int frame = Kind("/interaction_profiles/valve/frame_controller_valve");
            int index = Kind("/interaction_profiles/valve/index_controller");
            string Glyph(string key, bool swap, int kind = 0) => (string)glyphFor.Invoke(null, new object[] { key, swap, kind });

            string dir = Path.Combine(Path.GetDirectoryName(typeof(Program).Assembly.Location), "..", "..", "module", "GUI", "VrGlyphs");
            foreach (int kind in new[] { touch, frame, index })
                foreach (bool swap in new[] { false, true })
                    foreach (string key in keys)
                    {
                        string g = Glyph(key, swap, kind);
                        bool frameDpad = kind == frame && key.StartsWith("controllerl") && !key.Contains("trigger")
                                         && !key.Contains("bumper") && !key.Contains("stick") && !key.Contains("thumb");
                        Check(key + " kind " + kind + (swap ? " (swap)" : "") + (frameDpad ? " keeps the game's D-pad" : " has a shipped icon"),
                            frameDpad ? g == null : g != null && File.Exists(Path.Combine(dir, g + ".png")));
                    }

            Check("profiles: touch / frame / index differ", touch != frame && frame != index && touch != index);
            Check("unknown profile (Vive) = Quest icons", Kind("/interaction_profiles/htc/vive_controller") == touch && Kind("") == touch);
            Check("swap: game trigger = grip", Glyph("controllerltrigger", true) == "grip_l" && Glyph("controllerrtrigger", true) == "grip_r");
            Check("swap: game bumper = index trigger", Glyph("controllerlbumper", true) == "trigger_l");
            Check("no swap: game trigger = index trigger", Glyph("controllerltrigger", false) == "trigger_l");
            Check("Quest D-pad left = stick chord", Glyph("controllerlleft", false) == "dpad_left");
            Check("Frame D-pad left = the game's D-pad", Glyph("controllerlleft", false, frame) == null);
            Check("Frame keeps Quest X / A", Glyph("controllerrleft", false, frame) == "x" && Glyph("controllerrdown", false, frame) == "a");
            Check("Index: the game's X is the left A", Glyph("controllerrleft", false, index) == "a_l" && Glyph("controllerrdown", false, index) == "a_r");
            Check("keys the mod never sends keep vanilla", Glyph("controllerloption", true) == null);
        }
        private static void GamepadEncyclopediaHold()
        {
            Section("gamepad encyclopedia hold");

            MethodInfo hold = typeof(VrGamepad).GetMethod(
                "EncyclopediaHold", BindingFlags.NonPublic | BindingFlags.Static);
            if (hold == null)
            {
                Fail("VrGamepad.EncyclopediaHold not found");
                return;
            }

            var down = (bool[])typeof(VrGamepad).GetField(
                "Down", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
            var analog = (Vec2[])typeof(VrGamepad).GetField(
                "Analog", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
            bool Step(bool held, float dt)
            {
                // Sample clears the key tables before processing each frame.
                Array.Clear(down, 0, down.Length);
                Array.Clear(analog, 0, analog.Length);
                hold.Invoke(null, new object[] { held, dt });
                return down[(int)InputKey.N];
            }

            Step(false, 0f);
            Check("short Y press does not open encyclopedia", !Step(true, 0.5f));
            Check("release cancels a short hold", !Step(false, 0.5f));
            Check("new hold starts from zero", !Step(true, 0.25f));
            Check("half a second is still too short", !Step(true, 0.25f));
            Check("opens at exactly 0.6 seconds", Step(true, 0.1f));
            Check("N also reports a digital key state", analog[(int)InputKey.N].x == 1f);
            Check("does not send gamepad Back", !down[(int)InputKey.ControllerLOption]);
            Check("continued hold does not repeat", !Step(true, 5f));
            Check("release after opening sends no pulse", !Step(false, 0f));
            Check("next hold waits again", !Step(true, 0.5f));
            Check("next hold can open again", Step(true, 0.1f));

            Step(false, 0f);
            Check("partial hold before input loss", !Step(true, 0.5f));
            Step(false, 0f); // Tracking loss, calibration, or the VR panel cancels the hold.
            Check("input resumes with a fresh timer", !Step(true, 0.5f));
            Check("negative delta does not advance the timer", !Step(true, -1f));
            Check("zero delta does not advance the timer", !Step(true, 0f));
            Check("remaining tenth of a second opens", Step(true, 0.1f));
            Step(false, 0f);
        }

        /// <summary>
        /// The weapon-vs-weapon line geometry TEST 242 rests on: the engine's
        /// along-blade distance picks the blade direction, and the grip near the
        /// attach bone scores a chord that passes a hand's width away from it.
        /// A wrong direction must not score like a right one, or blocking would
        /// accept any contact near the body again.
        /// </summary>
        private static void MeleeBlockGeometry()
        {
            Section("weapon-vs-weapon line geometry (TEST 242)");

            MethodInfo score = typeof(VrPhysicalCombat).GetMethod(
                "LineScore", BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo closest = typeof(VrPhysicalCombat).GetMethod(
                "ClosestOnSegment", BindingFlags.NonPublic | BindingFlags.Static);

            if (score == null || closest == null)
            {
                Fail("VrPhysicalCombat block geometry not found via reflection");
                return;
            }

            // A blade along +Y: grip at the origin, tip at 1 m. The engine says
            // the contact sits 0.6 m along it.
            var grip = new Vec3(0f, 0f, 0f, -1f);
            var tip = new Vec3(0f, 1f, 0f, -1f);
            var axis = new Vec3(0f, 1f, 0f, -1f);
            var contact = new Vec3(0f, 0.6f, 0f, -1f);

            float trueScore = (float)score.Invoke(null, new object[] { grip, contact, axis, 0.6f });
            Check("true axis scores ~0", trueScore < 1e-4f);

            var wrong = new Vec3(1f, 0f, 0f, -1f);
            float wrongScore = (float)score.Invoke(null, new object[] { grip, contact, wrong, 0.6f });
            Check("perpendicular axis scores big", wrongScore > 0.5f);

            // The grip sits a hand's width off the attach bone, which is the
            // real case: the chord is still the blade and must land inside the
            // line slack, not be thrown out as a wrong direction.
            var bone = new Vec3(0f, -0.1f, 0f, -1f);
            float offset = (float)score.Invoke(null, new object[] { bone, contact, axis, 0.6f });
            Check("grip offset still validates", offset < 0.25f);
            Approx("grip offset score", offset, 0.05f);

            var anywhere = new Vec3(0.3f, 0.25f, 0.7f, -1f);
            var onSegment = (Vec3)closest.Invoke(null, new object[] { anywhere, grip, tip });
            Expect("closest point on the blade", onSegment, new Vec3(0f, 0.25f, 0f, -1f));

            // TEST 295: a frame's sweep is cut finely enough that a charging
            // body cannot pass between two blade poses.
            MethodInfo cuts = typeof(VrPhysicalCombat).GetMethod(
                "SweepCuts", BindingFlags.NonPublic | BindingFlags.Static);
            if (cuts == null)
            {
                Fail("VrPhysicalCombat.SweepCuts not found via reflection");
                return;
            }

            Func<int, float, float, int> cut = (min, travel, dt) =>
                (int)cuts.Invoke(null, new object[] { min, travel, dt });

            Check("a still blade keeps the configured minimum", cut(1, 0f, 0.011f) == 1);
            // 90 fps, tip 0.17 m + a gallop's 0.13 m = 0.30 m -> poses <= 0.1 m apart.
            int fast = cut(1, 0.17f, 0.011f);
            Check("a fast swing at 90 fps is cut to <= 0.1 m", 0.30f / (fast + 1) <= 0.1001f);
            // 45 fps (reprojection) doubles it.
            int slow = cut(1, 0.34f, 0.022f);
            Check("a reprojected frame is cut to <= 0.1 m", 0.61f / (slow + 1) <= 0.1001f);
            Check("a hitch is capped at 8", cut(1, 5f, 0.1f) == 8);
        }

        // -- 10. Motion melee gestures (TEST 245) ------------------------------
        //
        // The gesture table decides which way the character swings and which
        // attack it raises a guard against, and every part of it is pure
        // arithmetic. A mirrored axis here is a sword that swings the wrong way;
        // a "vertical" read as a "forward" is a stab where an overhead was
        // asked for.
        //
        // The guard thresholds come from the live config, so these assert
        // positions that are unambiguous under any sane value - a hand a metre
        // out to a side, a hand a metre above the head - rather than the exact
        // millimetres the keys are tuned to.
        private static void MotionMeleeGestures()
        {
            Section("motion melee gestures (TEST 245)");

            MethodInfo gesture = typeof(VrMelee).GetMethod(
                "Gesture", BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo guardFor = typeof(VrMelee).GetMethod(
                "GuardFor", BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo parse = typeof(VrMelee).GetMethod(
                "ParseMap", BindingFlags.NonPublic | BindingFlags.Static);

            if (gesture == null || guardFor == null || parse == null)
            {
                Fail("VrMelee gesture helpers not found via reflection");
                return;
            }

            // Body axes: x = right, y = forward, z = up.
            var cases = new[]
            {
                new object[] {  1.0f,  0.0f,  0.0f,  1, "hand right" },
                new object[] { -1.0f,  0.0f,  0.0f,  0, "hand left" },
                new object[] {  0.0f,  0.0f,  1.0f,  2, "hand up" },
                new object[] {  0.0f,  0.0f, -1.0f,  2, "hand down (still the overhead)" },
                new object[] {  0.0f,  1.0f,  0.0f,  3, "hand forward (stab)" },
                new object[] {  0.0f, -1.0f,  0.0f, -1, "hand pulled back is not an attack" },
                new object[] {  0.4f,  1.0f,  0.0f,  3, "forward beats a diagonal side pull" },
                new object[] {  0.4f,  0.0f,  1.0f,  2, "vertical beats a diagonal side pull" },
            };

            foreach (object[] c in cases)
            {
                int got = (int)gesture.Invoke(null, new object[]
                    { new Vec3((float)c[0], (float)c[1], (float)c[2], -1f) });

                Report(got == (int)c[3], string.Format(
                    "{0,-40} -> {1} (want {2})", (string)c[4], got, (int)c[3]));
            }

            // Where the hand is decides the guard: up, a side, or low middle.
            //
            // Compared as NUMBERS, not names, and that is not pedantry:
            // UsageDirection has aliases - AttackEnd is 4 and DefendUp is 4,
            // DefendBegin is 4 as well - and ToString() on this runtime answers
            // "DefendBegin" for the guard the whole feature exists to write.
            // The values are the contract (Usage_direction in the game data:
            // up 4, down 5, left 6, right 7); the names are not.
            var guards = new[]
            {
                new object[] {  0.0f, 0.3f,  1.0f, 4, "hand centred and high -> guard up" },
                new object[] {  1.0f, 0.3f,  0.0f, 7, "hand out to the right -> guard right" },
                new object[] { -1.0f, 0.3f,  0.0f, 6, "hand out to the left -> guard left" },
                new object[] {  0.0f, 0.3f, -1.0f, 5, "hand low and centred -> the stab guard" },
                new object[] {  0.3f, 0.3f,  0.05f, 7, "side beats height: right at head height is still right" },
                new object[] {  0.05f, 0.3f, -0.2f, 5, "centred at the chest is the stab guard" },
            };

            foreach (object[] c in guards)
            {
                object dir = guardFor.Invoke(null, new object[]
                    { new Vec3((float)c[0], (float)c[1], (float)c[2], -1f) });

                int got = Convert.ToInt32(dir);
                Report(got == (int)c[3], string.Format(
                    "{0,-48} -> {1} (want {2})", (string)c[4], got, (int)c[3]));
            }

            // The shipped default: hand left/right/vertical/forward asks for
            // AttackLeft/Right/Up/Down. Up is the engine's overswing (the
            // overhead) and down is its thrust - the pairing that looks wrong
            // written down and is right in item_usage_sets.xml.
            var map = (Array)parse.Invoke(null, new object[] { "left,right,up,down" });
            string[] want = { "AttackLeft", "AttackRight", "AttackUp", "AttackDown" };

            for (int i = 0; i < want.Length && i < map.Length; i++)
            {
                string got = map.GetValue(i).ToString();
                Report(got == want[i], string.Format(
                    "melee_swing_map entry {0} -> {1} (want {2})", i + 1, got, want[i]));
            }

            // TEST 261: the guard DIRECTION the engine's own auto-block model
            // answers in is an ATTACK direction, and the engine's controller
            // crosses left/right when it turns one into defend flags (the
            // decompiled mapping: an attack from your left is guarded with
            // DefendRight). Reading the answer straight was the bug this
            // checks against, and the flag values are the contract.
            MethodInfo guardFlag = typeof(VrMelee).GetMethod(
                "GuardFlag", BindingFlags.NonPublic | BindingFlags.Static);

            if (guardFlag == null)
            {
                Fail("VrMelee.GuardFlag not found via reflection");
                return;
            }

            var flagCases = new[]
            {
                new object[] { "AttackUp", 0x1000, "an overhead guards up" },
                new object[] { "AttackDown", 0x2000, "a thrust guards down" },
                new object[] { "AttackLeft", 0x800, "an attack from the left guards right" },
                new object[] { "AttackRight", 0x400, "an attack from the right guards left" },
                new object[] { "DefendUp", 0x1000, "the hand guard stays as written (up)" },
                new object[] { "DefendLeft", 0x400, "the hand guard stays as written (left)" },
            };

            foreach (object[] c in flagCases)
            {
                object dir = Enum.Parse(typeof(Agent.UsageDirection), (string)c[0]);
                int got = Convert.ToInt32(guardFlag.Invoke(null, new object[] { dir }));
                Report(got == (int)c[1], string.Format(
                    "{0,-44} -> 0x{1:X4} (want 0x{2:X4})", (string)c[2], got, (int)c[1]));
            }
        }

        // -- 12. The swept blade and the hit pulse (TEST 261) ------------------
        //
        // The in-between sweep exists because a rotational swing carries a
        // body through the fan between the blade's two end poses. The case
        // asserted here is exactly that: a 90-degree swing where a body sits
        // at 135 degrees, 0.6 m from the pivot - both end blades miss it by
        // 0.42 m, and only the in-between blade passes through it. The same
        // check catches the naive fix: a plain lerp of the two tips lands at
        // 0.64 of the blade's reach, short of the body, so the interpolation
        // must re-extend the direction to full length.
        //
        // The hit pulse is checked as a mapping, not against the tuned
        // numbers: monotone in the damage, never past full, and always at
        // least a tick - so a config with other keys still passes.
        private static void MeleeSweepAndHaptics()
        {
            Section("swept blade and hit pulse (TEST 261)");

            MethodInfo segment = typeof(VrPhysicalCombat).GetMethod(
                "SegmentDistance", BindingFlags.NonPublic | BindingFlags.Static,
                null, new[] { typeof(Vec3), typeof(Vec3), typeof(Vec3), typeof(Vec3) }, null);
            MethodInfo sweepTip = typeof(VrPhysicalCombat).GetMethod(
                "SweepTip", BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo scale = typeof(VrPhysicalCombat).GetMethod(
                "HitScale", BindingFlags.NonPublic | BindingFlags.Static);

            if (segment == null || sweepTip == null || scale == null)
            {
                Fail("VrPhysicalCombat sweep helpers not found via reflection");
                return;
            }

            // A 90-degree swing about a fixed grip, from -X to +Y.
            var grip = new Vec3(0f, 0f, 0.9f, -1f);
            var prevTip = new Vec3(-0.9f, 0f, 0.9f, -1f);
            var nowTip = new Vec3(0f, 0.9f, 0.9f, -1f);

            // The body stands at 135 degrees, 0.6 m out.
            Vec3 bodyXy = new Vec3(-0.424f, 0.424f, 0f, -1f);
            var feet = new Vec3(bodyXy.x, bodyXy.y, 0f, -1f);
            var head = new Vec3(bodyXy.x, bodyXy.y, 1.7f, -1f);

            var mid = (Vec3)sweepTip.Invoke(null, new object[] { grip, prevTip, grip, nowTip, 0.5f });

            float reach = (mid - grip).Length;
            Approx("the in-between blade keeps full reach", reach, 0.9f);

            float onNow = (float)segment.Invoke(null, new object[] { grip, nowTip, feet, head });
            float onPrev = (float)segment.Invoke(null, new object[] { grip, prevTip, feet, head });
            float onMid = (float)segment.Invoke(null, new object[] { grip, mid, feet, head });

            Approx("the final blade passes 0.42 m away", onNow, 0.424f);
            Approx("the previous blade passes 0.42 m away", onPrev, 0.424f);
            Check("the in-between is the close one", onMid < onNow * 0.1f);

            // The exact midpoint of a 90-degree swing: the bisector at full
            // length. A plain tip lerp would land at (-0.45, 0.45), 0.64 long.
            Approx("the bisector direction", (float)Math.Abs(mid.x), 0.6364f);
            Approx("the bisector direction (y)", mid.y, 0.6364f);

            // Past the tip the distance is to the tip, not to the infinite line.
            var beyond = new Vec3(0f, 2f, 0.9f, -1f);
            float clamped = (float)segment.Invoke(null, new object[] { grip, nowTip, beyond, beyond });
            Approx("beyond the tip measures to the tip", clamped, 1.1f);

            float graze = (float)scale.Invoke(null, new object[] { 0 });
            float half = (float)scale.Invoke(null, new object[] { 20 });
            float full = (float)scale.Invoke(null, new object[] { 40 });
            float huge = (float)scale.Invoke(null, new object[] { 400 });

            Check("the pulse grows with the damage", graze <= half && half <= full);
            Check("a graze still pulses", graze > 0f);
            Check("a graze is lighter than a solid hit", graze < full);
            Approx("40 damage is the full pulse", full, 1f);
            Approx("a huge hit cannot exceed full", huge, 1f);
        }

        // -- TEST 262: the enemy-blade least-squares fit ------------------------
        //
        // v ~= o + u*d, fit from the running sums alone (VrBlade.SolveLine), is
        // the whole of TryGetEnemyBlade's math with the Agent/bone/weapon
        // plumbing stripped away - so it is checked here directly, against an
        // exact synthetic line, rather than through a live mission.
        private static void EnemyBladeFit()
        {
            Section("enemy blade fit (TEST 262)");

            MethodInfo solve = typeof(VrBlade).GetMethod(
                "SolveLine", BindingFlags.NonPublic | BindingFlags.Static);

            if (solve == null)
            {
                Fail("VrBlade.SolveLine not found via reflection");
                return;
            }

            var trueO = new Vec3(0.10f, 0.02f, -0.05f, -1f);
            var trueU = new Vec3(0.90f, 0.10f, 0.05f, -1f);

            int count = 0;
            double sumD = 0.0, sumDD = 0.0, sumVV = 0.0;
            Vec3 sumV = Vec3.Zero;
            Vec3 sumDV = Vec3.Zero;

            // Every real weapon class gets far more than six samples in a real
            // fight; six spread over the weapon's length is enough to prove the
            // math recovers an exact line with ~0 residual.
            float[] ds = { 0.05f, 0.25f, 0.45f, 0.65f, 0.85f, 1.05f };
            foreach (float d in ds)
            {
                Vec3 v = trueO + trueU * d;
                count++;
                sumD += d;
                sumDD += (double)d * d;
                sumVV += v.LengthSquared;
                sumV += v;
                sumDV += v * d;
            }

            object[] args = { count, sumD, sumDD, sumVV, sumV, sumDV, null, null, null };
            bool ok = (bool)solve.Invoke(null, args);
            Check("the fit solves from an exact line", ok);

            if (ok)
            {
                Expect("recovered o", (Vec3)args[6], trueO);
                Expect("recovered u", (Vec3)args[7], trueU);
                Approx("residual is ~0 on an exact line", (float)args[8], 0f);
            }

            // Every sample at the same d cannot be separated into a line - the
            // denominator (n*sumDD - sumD^2) is exactly zero.
            object[] degenerate = { 3, 0.3, 0.03, 0.0, Vec3.Zero, Vec3.Zero, null, null, null };
            bool degenerateOk = (bool)solve.Invoke(null, degenerate);
            Check("every sample at the same d refuses to fit", !degenerateOk);
        }

        // -- 11. Harmony patch parameters bind BY NAME -------------------------        //
        // Every prefix parameter must name a parameter of the target method, or
        // Harmony throws "Parameter X not found" at startup, the SubModule logs
        // it once, and that whole patch class is silently out of the build.
        // MeleeBlowPatch spent TEST 242-246 in exactly that state - the
        // combat-log block fix and TEST 246's blow probe with it - because the
        // shipped method names its Blow parameter `b` and the patch called it
        // `blow`.
        //
        // The names are checked here, against the shipped assemblies, so the
        // next rename is caught by a test run instead of by a session that
        // mysteriously stopped hitting.
        // -- TEST 303-306: the always-live blade, two hands, the shield stick ------
        //
        // The pure halves of the rework: the per-tick sweep against one capsule,
        // the re-hit rule, which blow a weapon can deliver, the two-hand turn, and
        // the frame a stuck missile is stored in. Everything else is engine calls.
        private static void PhysicalMeleeRework()
        {
            Section("always-live blade, re-hit, strike choice, two hands, stick (TEST 303-306)");

            MethodInfo soundPeak = typeof(VrCombatSound).GetMethod("SwingPeak", BindingFlags.NonPublic | BindingFlags.Static);
            if (soundPeak == null)
                Fail("VrCombatSound.SwingPeak not found via reflection");
            else
            {
                float Peak(float previous, bool open, BvrHandState hand) =>
                    (float)soundPeak.Invoke(null, new object[] { previous, open, hand });
                var stillHand = new BvrHandState { IsActive = 1 };
                Check("swing sound: a still controller stays quiet despite a stair position jump",
                      Peak(0f, true, stillHand) < VrCombatSound.SwingGate);
                var swinging = new BvrHandState { IsActive = 1, LinearVelocity = new BvrVec3 { X = 4f } };
                float realPeak = Peak(0f, false, swinging);
                Approx("swing sound: a real controller swing reaches the sound gate", realPeak, 4f);
                Approx("swing sound: its peak survives the next slower frame", Peak(realPeak, true, stillHand), realPeak);
                Approx("swing sound: a new stroke forgets the previous swing", Peak(realPeak, false, stillHand), 0f);
                swinging.IsActive = 0;
                Approx("swing sound: an inactive controller's stale velocity is ignored", Peak(0f, true, swinging), 0f);
                stillHand.LinearVelocity = new BvrVec3 { Y = -4f };
                Approx("swing sound: a deliberate vertical swing still counts", Peak(0f, false, stillHand), 4f);
            }

            MethodInfo sweep = typeof(VrPhysicalCombat).GetMethod(
                "SweepContact", BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo choose = typeof(VrPhysicalCombat).GetMethod(
                "ChooseThrust", BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo aim = typeof(VrArmIk).GetMethod(
                "Aim", BindingFlags.NonPublic | BindingFlags.Static);

            if (sweep == null || choose == null || aim == null)
            {
                Fail("TEST 303-306 helpers not found via reflection");
                return;
            }

            // 1. A 90-degree swing about a fixed grip; a chest capsule (0.17 m
            //    plus 0.07 of blade and pad) standing at 135 degrees, 0.6 m out -
            //    between the two ticks' blades, where neither end pose reaches.
            var grip = new Vec3(0f, 0f, 1.2f, -1f);
            var prevTip = new Vec3(-0.9f, 0f, 1.2f, -1f);
            var nowTip = new Vec3(0f, 0.9f, 1.2f, -1f);
            var hip = new Vec3(-0.42426f, 0.42426f, 0.9f, -1f);
            var neck = new Vec3(-0.42426f, 0.42426f, 1.5f, -1f);

            object[] args = { grip, prevTip, grip, nowTip, 1, Vec3.Zero, hip, neck, 0.24f, 0f, 0f, 0f };
            bool touched = (bool)sweep.Invoke(null, args);
            Check("a body crossed between two ticks is touched", touched);
            Check("... by the in-between pose", touched && (float)args[9] > 0f && (float)args[9] < 1f);
            Approx("... two thirds along the blade", (float)args[10], 0.6667f);

            var farHip = new Vec3(-0.849f, 0.849f, 0.9f, -1f);
            var farNeck = new Vec3(-0.849f, 0.849f, 1.5f, -1f);
            args = new object[] { grip, prevTip, grip, nowTip, 1, Vec3.Zero, farHip, farNeck, 0.24f, 0f, 0f, 0f };
            Check("a body 0.3 m past the tip is not", !(bool)sweep.Invoke(null, args));

            // 2. A blade held still while a body runs through it at 12 m/s in a
            //    30 Hz tick: 0.2 m one side of the blade a tick ago, 0.2 m the
            //    other side now. Only the body-frame shift finds the crossing.
            var still = new Vec3(0.9f, 0f, 1.2f, -1f);
            var runnerLow = new Vec3(0.45f, 0.2f, 0.9f, -1f);
            var runnerHigh = new Vec3(0.45f, 0.2f, 1.5f, -1f);
            var travel = new Vec3(0f, 12f / 30f, 0f, -1f);

            args = new object[] { grip, still, grip, still, 1, travel, runnerLow, runnerHigh, 0.15f, 0f, 0f, 0f };
            Check("a body running through a still blade is touched", (bool)sweep.Invoke(null, args));
            args = new object[] { grip, still, grip, still, 1, Vec3.Zero, runnerLow, runnerHigh, 0.15f, 0f, 0f, 0f };
            Check("... and only because the sweep moves with it", !(bool)sweep.Invoke(null, args));

            // 3. The re-hit rule, in milliseconds.
            var touches = new VrPhysicalCombat.TouchSet();
            const long Rehit = 150L;
            const long Forget = 2000L;

            Check("a slow touch is not a blow", !touches.Touch(9, 1000L, false, Rehit));
            touches.EndTick(1000L, Forget);
            Check("the same body cut fast a tick later is", touches.Touch(9, 1016L, true, Rehit));
            touches.EndTick(1016L, Forget);

            Check("first touch at speed is a blow", touches.Touch(7, 1000L, true, Rehit));
            touches.EndTick(1000L, Forget);
            Check("staying in the body is not another", !touches.Touch(7, 1050L, true, Rehit));
            Check("another body is its own blow", touches.Touch(8, 1050L, true, Rehit));
            touches.EndTick(1050L, Forget);

            touches.EndTick(1200L, Forget);
            Check("back in 30 ms after leaving is the same contact", !touches.Touch(7, 1230L, true, Rehit));
            touches.EndTick(1230L, Forget);
            touches.EndTick(1300L, Forget);
            Check("out 100 ms and struck again: a new blow", touches.Touch(7, 1400L, true, Rehit));
            touches.EndTick(1400L, Forget);

            touches.EndTick(1420L, Forget);
            Check("back 100 ms after its last blow is held off", !touches.Touch(7, 1500L, true, Rehit));
            touches.EndTick(1500L, Forget);
            touches.EndTick(1600L, Forget);
            Check("a flurry: out again and past 150 ms lands", touches.Touch(7, 1700L, true, Rehit));

            // 4. Which blow the weapon can deliver (TEST 306).
            bool Thrusts(float dot, int swing, DamageTypes swingType, int thrust, DamageTypes thrustType)
                => (bool)choose.Invoke(null, new object[] { dot, swing, swingType, thrust, thrustType, 0.7f });

            Check("a thrust-only spear swung sideways thrusts",
                  Thrusts(0.1f, 0, DamageTypes.Invalid, 90, DamageTypes.Pierce));
            Check("a spear with a swing type but no swing damage thrusts",
                  Thrusts(0f, 0, DamageTypes.Cut, 90, DamageTypes.Pierce));
            Check("a swing-only axe pushed point-first swings",
                  !Thrusts(0.95f, 80, DamageTypes.Cut, 0, DamageTypes.Invalid));
            Check("a sword stabbed thrusts", Thrusts(0.9f, 70, DamageTypes.Cut, 30, DamageTypes.Pierce));
            Check("a sword slashed swings", !Thrusts(0.2f, 70, DamageTypes.Cut, 30, DamageTypes.Pierce));

            // 5. The two-hand turn (TEST 304): the latched hand-space blade axis
            //    lands on the off hand's direction, by the shortest arc - no roll.
            Mat3 hand = Mat3.Identity;
            hand.RotateAboutUp(0.7f);
            hand.RotateAboutSide(0.3f);
            hand.RotateAboutForward(0.5f);

            Vec3 axisInHand = new Vec3(0.1f, 0.95f, 0.3f, -1f).NormalizedCopy();
            Vec3 want = new Vec3(0.2f, 0.4f, 0.9f, -1f).NormalizedCopy();
            var turned = (Mat3)aim.Invoke(null, new object[] { hand, axisInHand, want });

            Expect("the blade points through the off hand", turned.TransformToParent(axisInHand), want);

            Vec3 hinge = Vec3.CrossProduct(hand.TransformToParent(axisInHand), want).NormalizedCopy();
            Expect("the hinge is unmoved (no roll)", turned.TransformToParent(hand.TransformToLocal(hinge)), hinge);

            // 5b. TEST 304c: the SHAFT, 5 cm off the fist, ends up through the off
            //     hand - not merely a line from the fist pointing at it.
            MethodInfo steer = typeof(VrMelee).Assembly.GetType("BannerlordVR.VR.VrTwoHand")?.GetMethod("Steer", BindingFlags.NonPublic | BindingFlags.Static);
            if (steer == null)
            {
                Fail("VrTwoHand.Steer not found via reflection");
            }
            else
            {
                var fist = new Vec3(0.3f, 0.2f, 1.1f, -1f);
                var shaftInHand = new Vec3(0.05f, 0f, 0f, -1f);
                var axisLocal = new Vec3(0f, 1f, 0f, -1f);
                var offHand = new Vec3(0.1f, 0.6f, 1.3f, -1f);
                object[] steerArgs = { hand, fist, shaftInHand, axisLocal, offHand, 1f, false };
                var steered = (Mat3)steer.Invoke(null, steerArgs);

                Vec3 shaftAt = fist + steered.TransformToParent(shaftInHand);
                Vec3 shaftDir = steered.TransformToParent(axisLocal).NormalizedCopy();
                Vec3 toOff = offHand - shaftAt;
                float miss = (toOff - shaftDir * Vec3.DotProduct(toOff, shaftDir)).Length;
                Check("the shaft runs through the off palm (< 5 mm)", (bool)steerArgs[6] && miss < 0.005f);
            }

            // 6. The shield stick (TEST 305): a missile put into the copy's mesh
            //    frame and drawn back as entity x (pose x local) lands where it
            //    started - on a scaled agent too.
            Mat3 rot = Mat3.Identity;
            rot.RotateAboutUp(1.1f);
            rot.RotateAboutSide(-0.4f);
            rot.ApplyScaleLocal(1.0615f);
            var entity = new MatrixFrame(rot, new Vec3(12f, -4f, 7f, -1f));

            Mat3 poseRot = Mat3.Identity;
            poseRot.RotateAboutForward(1.5f);
            var pose = new MatrixFrame(poseRot, new Vec3(-0.02f, -0.16f, -0.12f, -1f));

            Mat3 arrowRot = Mat3.Identity;
            arrowRot.RotateAboutSide(0.8f);
            var arrow = new MatrixFrame(arrowRot, new Vec3(12.3f, -3.6f, 7.9f, -1f));

            MatrixFrame local = entity.TransformToParent(pose).TransformToLocalNonOrthogonal(arrow);
            MatrixFrame drawn = entity.TransformToParent(pose.TransformToParent(local));

            Expect("the stuck missile lands where it hit", drawn.origin, arrow.origin);
            Expect("... pointing the way it flew", drawn.rotation.f, arrow.rotation.f);
        }

        private static void PatchParameterNames()
        {
            Section("Harmony patch parameters (by name)");

            CheckPrefix("MeleeBlowPatch", "Prefix",
                typeof(Mission), "RegisterBlow",
                new[]
                {
                    typeof(Agent), typeof(Agent), typeof(WeakGameEntity), typeof(Blow),
                    typeof(AttackCollisionData).MakeByRefType(),
                    typeof(MissionWeapon).MakeByRefType(),
                    typeof(CombatLogData).MakeByRefType(),
                });

            CheckPrefix("CombatHitPatch", "Prefix",
                typeof(Agent), "RegisterBlow",
                new[]
                {
                    typeof(Blow), typeof(AttackCollisionData).MakeByRefType(),
                });

            // TEST 261: the block haptic rides the engine's own blocked-hit
            // callback. Its parameters must name the shipped method's
            // parameters exactly, or the patch leaves the build the same silent
            // way MeleeBlowPatch once did.
            CheckPrefix("PlayerBlockHapticPatch", "Postfix",
                typeof(Mission), "OnAgentHitBlocked",
                new[]
                {
                    typeof(Agent), typeof(Agent),
                    typeof(AttackCollisionData).MakeByRefType(),
                    typeof(Vec3), typeof(Vec3), typeof(bool),
                });

            // TEST 262/263: the probe and the ghost both live on this one
            // prefix. Eleven parameters, four of them byref - the exact case
            // MeleeBlowPatch's own history warns about, doubled.
            CheckPrefix("MeleeHitPatch", "Prefix",
                typeof(Mission), "MeleeHitCallback",
                new[]
                {
                    typeof(AttackCollisionData).MakeByRefType(),
                    typeof(Agent), typeof(Agent), typeof(GameEntity),
                    typeof(float).MakeByRefType(),
                    typeof(MeleeCollisionReaction).MakeByRefType(),
                    typeof(CrushThroughState), typeof(Vec3), typeof(Vec3),
                    typeof(HitParticleResultData).MakeByRefType(),
                    typeof(bool),
                });

            // TEST 305: the shield stick. The prefix takes the frame and the
            // shield flag by ref to change them; the target has them by value.
            CheckPrefix("MissileStickPatch", "Prefix",
                typeof(Mission), "HandleMissileCollisionReaction",
                new[]
                {
                    typeof(int), typeof(Mission.MissileCollisionReaction), typeof(MatrixFrame),
                    typeof(bool), typeof(Agent), typeof(Agent), typeof(bool), typeof(sbyte),
                    typeof(MissionObject), typeof(Vec3), typeof(Vec3), typeof(int),
                });

            // TEST 324: every drop's managed choke point.
            Type[] drop =
            {
                typeof(Agent), typeof(EquipmentIndex), typeof(Vec3).MakeByRefType(),
                typeof(Vec3).MakeByRefType(), typeof(Mission.WeaponSpawnFlags), typeof(int),
            };
            CheckPrefix("DropPatch", "Prefix", typeof(Mission), "SpawnWeaponAsDropFromAgentAux", drop);
            CheckPrefix("DropPatch", "Postfix", typeof(Mission), "SpawnWeaponAsDropFromAgentAux", drop);

            // TEST 350: the sheath is stripped where every equip reaches native.
            Type[] equipped =
            {
                typeof(EquipmentIndex), typeof(WeaponData).MakeByRefType(), typeof(WeaponStatsData[]),
                typeof(WeaponData).MakeByRefType(), typeof(WeaponStatsData[]), typeof(WeakGameEntity),
                typeof(bool), typeof(bool),
            };
            CheckPrefix("SheathPatch", "Prefix", typeof(Agent), "WeaponEquipped", equipped);
        }

        private static void GlideAndPickup()
        {
            Section("glide and pickup (TEST 331b/332)");

            // 495: a five-finger pose starts with the hand's seat folded into its x/y/z -
            // turned by the item's grip and the nudge, it lands back on the seat.
            MethodInfo seatInPose = typeof(VrSkinnedWeapon).GetMethod("SeatInPose", BindingFlags.NonPublic | BindingFlags.Static);
            if (seatInPose == null)
            {
                Fail("SeatInPose not found via reflection");
            }
            else
            {
                Mat3 grip = Mat3.Identity;
                grip.RotateAboutUp(0.7f);
                grip.RotateAboutSide(-0.4f);
                Mat3 nudge = Mat3.Identity;
                nudge.RotateAboutForward(0.3f);
                var seat = new Vec3(-0.009f, 0.0075f, 0.0066f, -1f);
                var d = (Vec3)seatInPose.Invoke(null, new object[] { seat, grip, nudge });
                Expect("the folded seat, turned back by the grip and the nudge, is the seat",
                       grip.TransformToParent(nudge.TransformToParent(d)), seat);
            }

            const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Static;
            MethodInfo glideAt = typeof(VrSkinnedWeapon).GetMethod("GlideAt", Priv);
            MethodInfo boxDistance = typeof(VrSkinnedWeapon).Assembly.GetType("BannerlordVR.VR.VrGrab")?.GetMethod("BoxDistance", Priv);
            if (glideAt == null || boxDistance == null)
            {
                Fail("GlideAt / BoxDistance not found via reflection");
                return;
            }

            // TEST 1042: a catch or hand-over holds the weapon by the spot of its shaft
            // nearest the fist - slid along it from its own grip, never turned.
            MethodInfo slideAlong = typeof(VrSkinnedWeapon).GetMethod("SlideAlong", Priv);
            MatrixFrame ownGrip = MatrixFrame.Identity;
            ownGrip.origin = new Vec3(0f, 0.05f, 0f);
            MatrixFrame flying = MatrixFrame.Identity;
            flying.rotation.RotateAboutSide(0.1f);
            flying.origin = new Vec3(0.02f, 0.05f, -0.3f);
            Vec3 shaftLo = new Vec3(0f, 0f, -0.1f), shaftHi = new Vec3(0f, 0f, 1f);
            float slid = (float)slideAlong.Invoke(null, new object[] { flying, ownGrip, shaftLo, shaftHi });
            Report(slid < -0.25f && slid > -0.35f,
                   "TEST 1042: caught 0.3 m up the shaft, it is held 0.3 m up it (slid " + slid.ToString("F3") + ")");
            flying.origin = new Vec3(0f, 0.05f, -2f);
            slid = (float)slideAlong.Invoke(null, new object[] { flying, ownGrip, shaftLo, shaftHi });
            Report(Math.Abs(slid + 1f) < 1e-3f, "TEST 1042: a catch past its tip holds it by the tip, never off the weapon");
            slid = (float)slideAlong.Invoke(null, new object[] { ownGrip, ownGrip, shaftLo, shaftHi });
            Report(Math.Abs(slid) < 1e-5f, "TEST 1042: taken at its own grip, it is not moved");

            // TEST 1500: a reversed grip turns the weapon 180 degrees in the fist - the
            // shaft points the other way, the spot of it the hand holds stays put, twice is none.
            MethodInfo reverseFlip = typeof(VrSkinnedWeapon).GetMethod("ReverseFlip", Priv);
            MatrixFrame plain = MatrixFrame.Identity;
            plain.rotation.RotateAboutSide(0.3f);
            plain.origin = new Vec3(0.02f, 0.08f, -0.05f);
            MatrixFrame flipR = (MatrixFrame)reverseFlip.Invoke(null, new object[] { plain, 0f, 1f });
            MatrixFrame rev = flipR.TransformToParent(plain);
            Vec3 shaft = plain.rotation.u.NormalizedCopy();
            Vec3 held0 = plain.origin - shaft * Vec3.DotProduct(plain.origin, shaft);
            Vec3 held1 = flipR.TransformToParent(held0);
            MatrixFrame twice = flipR.TransformToParent(rev);
            Report(Vec3.DotProduct(rev.rotation.u.NormalizedCopy(), shaft) < -0.999f
                   && (held1 - held0).Length < 1e-4f
                   && (twice.origin - plain.origin).Length < 1e-4f
                   && Vec3.DotProduct(twice.rotation.u, plain.rotation.u) > 0.999f,
                   "TEST 1500: reversed - shaft turned round, the held spot kept, reversing twice is the plain hold");
            MatrixFrame rolled = ((MatrixFrame)reverseFlip.Invoke(null, new object[] { plain, 180f, 1f })).TransformToParent(plain);
            Report(Vec3.DotProduct(rolled.rotation.u.NormalizedCopy(), shaft) < -0.999f
                   && (((MatrixFrame)reverseFlip.Invoke(null, new object[] { plain, 180f, 1f })).TransformToParent(held0) - held0).Length < 1e-4f,
                   "TEST 1500: grip_reverse_roll_deg turns it about its own shaft only");
            // TEST 1502: the click's turn - half way the shaft is square to where it was,
            // the held spot never moves, and none of it is none.
            MatrixFrame halfR = (MatrixFrame)reverseFlip.Invoke(null, new object[] { plain, 0f, 0.5f });
            MatrixFrame half = halfR.TransformToParent(plain);
            MatrixFrame zero = ((MatrixFrame)reverseFlip.Invoke(null, new object[] { plain, 0f, 0f })).TransformToParent(plain);
            Report(Math.Abs(Vec3.DotProduct(half.rotation.u.NormalizedCopy(), shaft)) < 1e-3f
                   && (halfR.TransformToParent(held0) - held0).Length < 1e-4f
                   && (zero.origin - plain.origin).Length < 1e-5f && Vec3.DotProduct(zero.rotation.u, plain.rotation.u) > 0.9999f,
                   "TEST 1502: the flip turns smoothly about the held spot (square half way, still at 0)");
            // TEST 1506: one turn, no spin - two half turns are the whole turn - and
            // half way the tip points out from the hand bone (over the knuckles).
            Vec3 outward = held0.NormalizedCopy();
            MatrixFrame halves = halfR.TransformToParent(halfR);
            Report(Vec3.DotProduct(half.rotation.u.NormalizedCopy(), outward) > 0.999f
                   && (halves.rotation.s - flipR.rotation.s).Length < 1e-4f && (halves.rotation.f - flipR.rotation.f).Length < 1e-4f
                   && (halves.rotation.u - flipR.rotation.u).Length < 1e-4f && (halves.origin - flipR.origin).Length < 1e-4f,
                   "TEST 1506: the flip is one turn with no spin - the tip goes out over the knuckles and down");

            MatrixFrame from = MatrixFrame.Identity;
            from.origin = new Vec3(1f, 2f, 0.1f);
            MatrixFrame to = MatrixFrame.Identity;
            to.rotation.RotateAboutUp(1.2f);
            to.origin = new Vec3(0.3f, 2.4f, 1.3f);

            Func<float, MatrixFrame> at = t => (MatrixFrame)glideAt.Invoke(null, new object[] { from, to, t });

            MatrixFrame a = at(0f), b = at(1f);
            Report((a.origin - from.origin).Length < 1e-4f && Vec3.DotProduct(a.rotation.f, from.rotation.f) > 0.9999f,
                   "the glide starts exactly where the weapon was seen");
            Report((b.origin - to.origin).Length < 1e-4f && Vec3.DotProduct(b.rotation.f, to.rotation.f) > 0.9999f,
                   "the glide ends exactly in the hand");

            bool monotonic = true;
            float last = -1f;
            for (int k = 0; k <= 20; k++)
            {
                MatrixFrame f = at(k / 20f);
                float along = (f.origin - from.origin).Length;
                monotonic &= along >= last - 1e-5f && Math.Abs(f.rotation.f.Length - 1f) < 1e-3f;
                last = along;
            }
            Report(monotonic, "the glide only ever closes in, and stays a rotation");

            Vec3 min = new Vec3(0f, 0f, 0f), max = new Vec3(2f, 0.1f, 0.1f);
            float inside = (float)boxDistance.Invoke(null, new object[] { new Vec3(1.5f, 0.05f, 0.05f), min, max });
            float above = (float)boxDistance.Invoke(null, new object[] { new Vec3(1.5f, 0.05f, 0.40f), min, max });
            Report(Near(inside, 0f) && Near(above, 0.30f),
                   "a polearm is in reach anywhere along it (inside 0, 0.30 m above reads 0.30)");

            // TEST 821: a sword's box is crossguard-wide along its whole length; it
            // grabs as a tube as thick as its thin side, a shield keeps its box.
            MethodInfo surface = typeof(VrSkinnedWeapon).Assembly.GetType("BannerlordVR.VR.VrHolsterView")
                ?.GetMethod("GrabSurface", Priv | BindingFlags.Public, null, new[] { typeof(Vec3), typeof(Vec3), typeof(Vec3) }, null);
            Func<Vec3, Vec3, Vec3, float> gap = (lo, hi, p) => (p - (Vec3)surface.Invoke(null, new object[] { lo, hi, p })).Length;
            Vec3 swordLo = new Vec3(-0.095f, -0.03f, -0.1f), swordHi = new Vec3(0.095f, 0.03f, 1.13f);
            Vec3 shieldLo = new Vec3(-0.25f, -0.1f, -0.5f), shieldHi = new Vec3(0.25f, 0.1f, 0.5f);
            Report(surface != null
                   && Near(gap(swordLo, swordHi, new Vec3(0f, 0f, 0.6f)), 0f)
                   && Near(gap(swordLo, swordHi, new Vec3(0.09f, 0f, 0.6f)), 0.06f)
                   && Near(gap(swordLo, swordHi, new Vec3(0f, 0f, 1.2f)), 0.07f)
                   && Near(gap(shieldLo, shieldHi, new Vec3(0.2f, 0f, 0f)), 0f)
                   && Near(gap(shieldLo, shieldHi, new Vec3(0.3f, 0f, 0f)), 0.05f),
                   "a sword grabs on its blade line, not across its guard's width; a shield on its box");

            // TEST 328b: the second one-hander's hip is the first's, mirrored.
            MethodInfo mirror = typeof(VrSkinnedWeapon).Assembly.GetType("BannerlordVR.VR.VrHolsterView")
                ?.GetMethod("Mirror", Priv);
            if (mirror == null)
            {
                Fail("VrHolsterView.Mirror not found via reflection");
                return;
            }

            MatrixFrame hip = MatrixFrame.Identity;
            hip.rotation.RotateAboutUp(0.7f);
            hip.rotation.RotateAboutSide(-0.4f);
            hip.origin = new Vec3(0.09f, 0.01f, 0.24f);
            bool allAxes = true;
            for (int axis = 0; axis < 3; axis++)
            {
                MatrixFrame m = (MatrixFrame)mirror.Invoke(null, new object[] { hip, axis });
                MatrixFrame back = (MatrixFrame)mirror.Invoke(null, new object[] { m, axis });
                float det = Vec3.DotProduct(Vec3.CrossProduct(m.rotation.s, m.rotation.f), m.rotation.u);
                allAxes &= Math.Abs(det - 1f) < 1e-3f
                           && (back.origin - hip.origin).Length < 1e-5f
                           && (back.rotation.f - hip.rotation.f).Length < 1e-5f
                           && (back.rotation.u - hip.rotation.u).Length < 1e-5f;
                if (axis == 2)
                    allAxes &= Near(m.origin.z, -0.24f) && Near(m.origin.x, 0.09f)
                               && Near(m.rotation.f.z, -hip.rotation.f.z) && Near(m.rotation.u.z, -hip.rotation.u.z)
                               && Near(m.rotation.u.x, hip.rotation.u.x) && Near(m.rotation.u.y, hip.rotation.u.y);
            }
            Report(allAxes, "the mirrored hip stays a proper rotation, lands on the other side, and mirrors back");
            MatrixFrame rightHip = (MatrixFrame)mirror.Invoke(null, new object[] { hip, 2 });
            Vec3 tip = hip.TransformToParent(new Vec3(0f, 0f, 1f));
            Vec3 mirroredTip = rightHip.TransformToParent(new Vec3(0f, 0f, 1f));
            Expect("the right hip keeps the blade pointing the same way vertically",
                   mirroredTip, new Vec3(tip.x, tip.y, -tip.z));
        }

        /// <summary>TEST 1080: Solve undoes Posed (place by hand finds the pose the
        /// tab's sliders would make), and a mirrored pose is the mirror image.</summary>
        private static void HolsterPlaceByHand()
        {
            Section("holster place by hand and mirror");
            const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Static;
            Type view = typeof(VrHolster).Assembly.GetType("BannerlordVR.VR.VrHolsterView", true);
            MethodInfo posed = view.GetMethod("Posed", Priv), solve = view.GetMethod("Solve", Priv);
            MethodInfo mirrorPose = view.GetMethod("MirrorPose", Priv);

            MatrixFrame body = MatrixFrame.Identity;
            body.rotation.RotateAboutUp(2.1f);
            body.rotation.ApplyScaleLocal(1.1f);       // agents carry their scale
            body.origin = new Vec3(10f, -4f, 3f);
            MatrixFrame at = MatrixFrame.Identity;
            at.rotation.RotateAboutSide(0.5f);
            at.rotation.RotateAboutForward(-1.0f);
            at.origin = new Vec3(10.2f, -4.1f, 3.9f);
            Vec3 pivot = new Vec3(10.25f, -4.0f, 3.7f);

            bool ok = true;
            float[][] poses =
            {
                new[] { 0.1f, -0.05f, 0.2f, 30f, -20f, 45f },
                new[] { -0.3f, 0.2f, -0.1f, -150f, 70f, -100f },
                new[] { 0f, 0f, 0f, 0f, 0f, 0f },
            };
            foreach (float[] p in poses)
            {
                var want = (MatrixFrame)posed.Invoke(null, new object[] { at, pivot, body.rotation, p });
                var got = (float[])solve.Invoke(null, new object[] { at, want, pivot, body.rotation });
                for (int i = 0; i < 6; i++)
                    ok &= Math.Abs(got[i] - p[i]) < (i < 3 ? 1e-4f : 0.01f);
            }
            Report(ok, "the pose solved from a posed frame is the pose that made it");

            // Mirrored across the body's middle plane (its side axis), the posed frame
            // of the mirrored pose is the mirror of the posed frame.
            float[] q = poses[0];
            var m = (float[])mirrorPose.Invoke(null, new object[] { q });
            Mat3 axes = body.rotation;
            axes.Orthonormalize();
            Func<Vec3, Vec3> flip = v =>
            {
                Vec3 l = axes.TransformToLocal(v);
                return axes.TransformToParent(new Vec3(-l.x, l.y, l.z));
            };
            Func<Vec3, Vec3> flipPoint = v => body.origin + flip(v - body.origin);
            MatrixFrame mat = at;      // `at` reflected, re-handed by negating s (Mirror's rule)
            mat.origin = flipPoint(at.origin);
            mat.rotation.s = -flip(at.rotation.s);
            mat.rotation.f = flip(at.rotation.f);
            mat.rotation.u = flip(at.rotation.u);
            var a = (MatrixFrame)posed.Invoke(null, new object[] { at, pivot, body.rotation, q });
            var b = (MatrixFrame)posed.Invoke(null, new object[] { mat, flipPoint(pivot), body.rotation, m });
            Report((flipPoint(a.origin) - b.origin).Length < 1e-4f
                   && (flip(a.rotation.f) - b.rotation.f).Length < 1e-4f
                   && (flip(a.rotation.u) - b.rotation.u).Length < 1e-4f,
                   "a mirrored pose hangs the mirrored holster as the mirror image");
        }

        private static void HolsterBounds()
        {
            Section("whole-weapon holster grabs and one bow location");
            const BindingFlags Flags = BindingFlags.NonPublic | BindingFlags.Static;
            Type view = typeof(VrHolster).Assembly.GetType("BannerlordVR.VR.VrHolsterView", true);
            Type hungType = view.GetNestedType("Hung", BindingFlags.NonPublic);
            Array hung = (Array)view.GetField("_hung", Flags).GetValue(null);
            Array saved = (Array)hung.Clone();
            MethodInfo near = view.GetMethod("Near", Flags);
            float grabM = (float)view.GetField("GrabM", Flags).GetValue(null);
            float shoulderGrabM = (float)view.GetField("ShoulderGrabM", Flags).GetValue(null);
            var agent = (Agent)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(Agent));
            GC.SuppressFinalize(agent);
            var equipment = new MissionEquipment();
            var bow = new ItemObject("holster_check_bow") { Type = ItemObject.ItemTypeEnum.Bow };
            bow.AddWeapon(new WeaponComponentData(bow, WeaponClass.Bow, WeaponFlags.RangedWeapon | WeaponFlags.HasString), null);
            EquipmentIndex slot = EquipmentIndex.WeaponItemBeginSlot;
            equipment[slot] = new MissionWeapon(bow, null, null);
            typeof(Agent).GetProperty("Equipment").SetValue(agent, equipment);
            var items = (List<EquipmentIndex>)typeof(VrHolster).GetField("_items", Flags).GetValue(null);
            EquipmentIndex[] savedItems = items.ToArray();
            try
            {
                Array.Clear(hung, 0, hung.Length);
                object h = Activator.CreateInstance(hungType, true);
                MatrixFrame home = MatrixFrame.Identity;
                home.rotation.RotateAboutSide(0.6f);
                home.rotation.RotateAboutUp(1.2f);
                home.rotation.ApplyScaleLocal(1.3f);
                home.origin = new Vec3(-0.3f, 0.1f, -0.6f);
                hungType.GetField("HaveHome").SetValue(h, true);
                hungType.GetField("Hips").SetValue(h, true);
                hungType.GetField("Home").SetValue(h, home);
                hungType.GetField("GrabHome").SetValue(h, home);
                hungType.GetField("GrabMin").SetValue(h, new Vec3(-0.03f, -0.04f, -0.8f));
                hungType.GetField("GrabMax").SetValue(h, new Vec3(0.03f, 0.04f, 0.8f));
                hung.SetValue(h, (int)slot);
                Func<Vec3, bool, bool?, EquipmentIndex> grabAs = (local, allowed, second) =>
                {
                    object[] args = { home.TransformToParent(local), new Func<EquipmentIndex, bool>(s => allowed && s == slot), null, second };
                    return (bool)near.Invoke(null, args) ? (EquipmentIndex)args[2] : EquipmentIndex.None;
                };
                Func<Vec3, bool, EquipmentIndex> grab = (local, allowed) => grabAs(local, allowed, null);
                // TEST 917: a hip weapon is taken along its upper part only (+z hangs up here).
                foreach (float z in new[] { 0.8f, 0.4f })
                    Check("TEST 917: a rotated, scaled hip weapon grabs along its upper part at " + z,
                          grab(new Vec3(0f, 0f, z), true) == slot);
                foreach (float z in new[] { 0f, -0.8f })
                    Check("TEST 917: ... and not down its lower part at " + z,
                          grab(new Vec3(0f, 0f, z), true) == EquipmentIndex.None);
                foreach (float z in new[] { -0.95f, 0.95f })
                    Check("a holstered weapon does not grab past its ends at " + z + " (TEST 825: no more than its body)",
                          grab(new Vec3(0f, 0f, z), true) == EquipmentIndex.None);
                Check("the grab tolerance extends from the weapon surface",
                      grab(new Vec3(0.03f + grabM * 0.8f / 1.3f, 0f, 0.7f), true) == slot);
                Check("outside the weapon's grab tolerance misses",
                      grab(new Vec3(0.4f, 0f, 0.7f), true) == EquipmentIndex.None);
                Check("the grab tolerance stays in world metres on scaled characters",
                      grab(new Vec3(0.03f + grabM * 0.9f, 0f, 0.7f), true) == EquipmentIndex.None);
                Check("whole-weapon grabs preserve hand restrictions",
                      grab(Vec3.Zero, false) == EquipmentIndex.None);
                hungType.GetField("Hips").SetValue(h, false);
                Check("a back weapon uses the shoulder grab tolerance",
                      grab(new Vec3(0.03f + shoulderGrabM * 0.8f / 1.3f, 0f, 0.7f), true) == slot);
                Check("outside the shoulder grab tolerance still misses",
                      grab(new Vec3(0.03f + shoulderGrabM * 1.2f / 1.3f, 0f, 0.7f), true) == EquipmentIndex.None);
                Check("TEST 1101: a back weapon is taken along its whole body, not just the top",
                      grab(new Vec3(0f, 0f, -0.7f), true) == slot);
                hungType.GetField("Stack").SetValue(h, true);
                Check("TEST 1100: the second weapon on a shoulder is not drawn by a plain grip",
                      grabAs(new Vec3(0f, 0f, 0.5f), true, false) == EquipmentIndex.None);
                Check("TEST 1100: ... it is with the other button held",
                      grabAs(new Vec3(0f, 0f, 0.5f), true, true) == slot);
                Check("TEST 1100: ... and it goes back in without the button",
                      grab(new Vec3(0f, 0f, 0.5f), true) == slot);
                hungType.GetField("Stack").SetValue(h, false);
                Check("TEST 1100: the other button held still draws a shoulder's only weapon",
                      grabAs(new Vec3(0f, 0f, 0.5f), true, true) == slot);

                // TEST 1107: the second weapon on the same shoulder, hung out of the hand's reach.
                object far = Activator.CreateInstance(hungType, true);
                MatrixFrame farHome = home;
                farHome.origin += new Vec3(0f, -2f, 0f);
                foreach (var f in new[] { "HaveHome", "Stack" })
                    hungType.GetField(f).SetValue(far, true);
                hungType.GetField("Home").SetValue(far, farHome);
                hungType.GetField("GrabHome").SetValue(far, farHome);
                hungType.GetField("GrabMin").SetValue(far, new Vec3(-0.03f, -0.04f, -0.8f));
                hungType.GetField("GrabMax").SetValue(far, new Vec3(0.03f, 0.04f, 0.8f));
                hungType.GetField("Place").SetValue(far, 1);
                hungType.GetField("Place").SetValue(h, 1);
                EquipmentIndex farSlot = slot + 1;
                hung.SetValue(far, (int)farSlot);
                Func<bool, EquipmentIndex> reach = withButton =>
                {
                    object[] args = { home.TransformToParent(new Vec3(0f, 0f, 0.5f)), new Func<EquipmentIndex, bool>(s => true), null, withButton };
                    return (bool)near.Invoke(null, args) ? (EquipmentIndex)args[2] : EquipmentIndex.None;
                };
                Check("TEST 1107: at a shoulder, the modifier draws its second weapon wherever it hangs",
                      reach(true) == farSlot);
                Check("TEST 1107: ... a plain grip there still draws the first", reach(false) == slot);
                object[] home2 = { home.TransformToParent(new Vec3(0f, 0f, 0.5f)), new Func<EquipmentIndex, bool>(s => s == farSlot), null, null };
                Check("TEST 1107: ... and let go at the shoulder it goes back in, not thrown",
                      (bool)near.Invoke(null, home2) && (EquipmentIndex)home2[2] == farSlot);
                hungType.GetField("Place").SetValue(far, 0);
                Check("TEST 1107: ... never the other shoulder's second weapon", reach(true) == slot);
                hung.SetValue(null, (int)farSlot);
                hungType.GetField("Place").SetValue(h, -1);

                // TEST 1105: the left shoulder's weapon is the other side for a hand right of the spine.
                MethodInfo other = view.GetMethod("OtherShoulder", Flags);
                FieldInfo haveTorso = view.GetField("_haveTorso", Flags), torsoA = view.GetField("_torsoA", Flags),
                          chestSide = view.GetField("_chestSide", Flags);
                object hadTorso = haveTorso.GetValue(null), hadA = torsoA.GetValue(null), hadSide = chestSide.GetValue(null);
                haveTorso.SetValue(null, true);
                torsoA.SetValue(null, Vec3.Zero);
                chestSide.SetValue(null, new Vec3(1f, 0f, 0f));
                hungType.GetField("Place").SetValue(h, 0);
                Check("TEST 1105: a hand over the right shoulder ranks the left shoulder's weapon after its own",
                      (bool)other.Invoke(null, new object[] { h, new Vec3(0.2f, 0f, 0f) })
                      && !(bool)other.Invoke(null, new object[] { h, new Vec3(-0.2f, 0f, 0f) }));
                Vec3 atShoulder = home.TransformToParent(new Vec3(0f, 0f, 0.5f));
                torsoA.SetValue(null, atShoulder - new Vec3(0.1f, 0f, 0f));
                Check("TEST 1109: a left shoulder's only weapon is never drawn by a hand right of the spine",
                      grabAs(new Vec3(0f, 0f, 0.5f), true, false) == EquipmentIndex.None
                      && grabAs(new Vec3(0f, 0f, 0.5f), true, true) == EquipmentIndex.None);
                torsoA.SetValue(null, atShoulder + new Vec3(0.1f, 0f, 0f));
                Check("TEST 1109: ... it is by a hand left of the spine", grabAs(new Vec3(0f, 0f, 0.5f), true, false) == slot);

                // TEST 1111: a bow (the ranger bow's box, string 0.37 off the grip) grabs on its whole D.
                haveTorso.SetValue(null, false);
                hungType.GetField("GrabMin").SetValue(h, new Vec3(-0.02f, -0.02f, -0.88f));
                hungType.GetField("GrabMax").SetValue(h, new Vec3(0.37f, 0.02f, 0.88f));
                bool tubeMiss = grabAs(new Vec3(0.35f, 0f, 0.5f), true, false) == EquipmentIndex.None;
                hungType.GetField("Class").SetValue(h, "Bow");
                Check("TEST 1111: a bow is grabbed at its string side, which its tube missed",
                      tubeMiss && grabAs(new Vec3(0.35f, 0f, 0.5f), true, false) == slot);
                hungType.GetField("Class").SetValue(h, null);
                haveTorso.SetValue(null, true);
                hungType.GetField("GrabMin").SetValue(h, new Vec3(-0.03f, -0.04f, -0.8f));
                hungType.GetField("GrabMax").SetValue(h, new Vec3(0.03f, 0.04f, 0.8f));

                // TEST 1109: the owner's rule - 1 left; 2 one each; 3 two left, one right; 4 two each.
                int[] shoulders = (int[])view.GetField("_shoulders", Flags).GetValue(null);
                MethodInfo next = view.GetMethod("NextShoulder", Flags);
                var order = new List<int>();
                Array.Clear(shoulders, 0, 2);
                for (int n = 0; n < 5; n++)
                {
                    int side = (int)next.Invoke(null, null);
                    order.Add(side);
                    if (side >= 0)
                        shoulders[side]++;
                }
                Array.Clear(shoulders, 0, 2);
                Check("TEST 1109: shoulders fill left, right, left, right, then none (" + string.Join(",", order) + ")",
                      string.Join(",", order) == "0,1,0,1,-1");
                hungType.GetField("Place").SetValue(h, -1);
                haveTorso.SetValue(null, hadTorso);
                torsoA.SetValue(null, hadA);
                chestSide.SetValue(null, hadSide);
                hungType.GetField("Hips").SetValue(h, true);
                Check("a wider shoulder range does not widen hip holsters",
                      grab(new Vec3(0.03f + Math.Max(grabM * 1.2f, (grabM + shoulderGrabM) * 0.5f) / 1.3f, 0f, 0.7f), true) == EquipmentIndex.None);
                hungType.GetField("GrabMin").SetValue(h, new Vec3(-0.03f, -0.04f, -0.3f));
                hungType.GetField("GrabMax").SetValue(h, new Vec3(0.03f, 0.04f, 0.3f));
                Check("TEST 1101: a short hip weapon (an axe) is taken along its whole body",
                      grab(new Vec3(0f, 0f, -0.25f), true) == slot);
                MethodInfo surface = view.GetMethod("GrabSurface", Flags | BindingFlags.Public, null,
                    new[] { typeof(Vec3), typeof(Vec3), typeof(Vec3), typeof(Vec3) }, null);
                Vec3 axeMin = new Vec3(-0.20f, -0.02f, -0.19f), axeMax = new Vec3(0.06f, 0.02f, 0.65f), haft = new Vec3(0f, 0f, 0.1f);
                var onHaft = (Vec3)surface.Invoke(null, new object[] { axeMin, axeMax, haft, Vec3.Zero });
                var onMiddle = (Vec3)surface.Invoke(null, new object[] { axeMin, axeMax, haft, (axeMin + axeMax) * 0.5f });
                Check("TEST 1104: an axe's grab tube runs along its haft (the item origin), not its box middle",
                      (onHaft - haft).Length < 1e-4f && (onMiddle - haft).Length > 0.04f);

                Type zone = typeof(VrHolster).GetNestedType("Zone", BindingFlags.NonPublic);
                MethodInfo fallback = typeof(VrHolster).GetMethod("Items", Flags);
                foreach (string shoulder in new[] { "LeftShoulder", "RightShoulder" })
                {
                    fallback.Invoke(null, new object[] { agent, Enum.Parse(zone, shoulder), VrHand.Left });
                    Check("a bow at its visible holster cannot also draw from " + shoulder, items.Count == 0);
                }
                hungType.GetField("HaveHome").SetValue(h, false);
                fallback.Invoke(null, new object[] { agent, Enum.Parse(zone, "LeftShoulder"), VrHand.Left });
                Check("an unplaced bow still has its left shoulder fallback", items.Count == 1 && items[0] == slot);

                // TEST 1106: a second copy of a weapon has its own spot key; a throwing stack shares one.
                var twin = (Agent)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(Agent));
                GC.SuppressFinalize(twin);
                var twinGear = new MissionEquipment();
                var xbow = new ItemObject("holster_check_xbow") { Type = ItemObject.ItemTypeEnum.Crossbow };
                xbow.AddWeapon(new WeaponComponentData(xbow, WeaponClass.Crossbow, WeaponFlags.RangedWeapon), null);
                var axe = new ItemObject("holster_check_taxe") { Type = ItemObject.ItemTypeEnum.Thrown };
                axe.AddWeapon(new WeaponComponentData(axe, WeaponClass.ThrowingAxe, WeaponFlags.RangedWeapon), null);
                twinGear[EquipmentIndex.WeaponItemBeginSlot] = new MissionWeapon(xbow, null, null);
                twinGear[EquipmentIndex.Weapon1] = new MissionWeapon(xbow, null, null);
                twinGear[EquipmentIndex.Weapon2] = new MissionWeapon(axe, null, null);
                twinGear[EquipmentIndex.Weapon3] = new MissionWeapon(axe, null, null);
                typeof(Agent).GetProperty("Equipment").SetValue(twin, twinGear);
                MethodInfo keyOf = view.GetMethod("KeyOf", Flags);
                Func<int, ItemObject, string> key = (k, it) => (string)keyOf.Invoke(null, new object[] { twin, k, it });
                Check("TEST 1106: two of the same crossbow get their own spots",
                      key(0, xbow) == "holster_check_xbow" && key(1, xbow) == "holster_check_xbow_2");
                Check("TEST 1106: ... a throwing weapon's slots keep one holster",
                      key(2, axe) == "holster_check_taxe" && key(3, axe) == "holster_check_taxe");
            }
            finally
            {
                Array.Copy(saved, hung, hung.Length);
                items.Clear();
                items.AddRange(savedItems);
            }
        }

        private static void Holstering()
        {
            Section("body holsters (TEST 271)");

            const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Static;
            MethodInfo zoneAt = typeof(VrHolster).GetMethod("ZoneAt", Priv);
            MethodInfo rule = typeof(VrHolster).GetMethod("Rule", Priv);
            if (zoneAt == null || rule == null)
            {
                Fail("VrHolster helpers not found via reflection");
                return;
            }

            // TEST 388: the zones are body-local from the EARS now; the cases below
            // are the same real reaches, logged from the eyes, moved to the ears
            // (the head bone is 0.10 m behind and 0.136 m below the eyes).
            Func<float, float, float, string> at = (x, y, z) =>
                zoneAt.Invoke(null, new object[] { new Vec3(x, y + 0.10f, z + 0.136f) }).ToString();
            Check("over the left shoulder is the bow's", at(-0.18f, -0.18f, -0.12f) == "LeftShoulder");
            Check("over the right shoulder is the right one", at(0.18f, -0.18f, -0.12f) == "RightShoulder");
            Check("the left hip", at(-0.20f, 0.05f, -0.70f) == "LeftHip");
            // TEST 271b: real misses from the 271 log - behind the middle of the head.
            Check("behind the head, just left, is the left shoulder", at(-0.05f, -0.17f, -0.11f) == "LeftShoulder");
            Check("behind the head, just right, is the right shoulder", at(0.02f, -0.18f, -0.12f) == "RightShoulder");
            Check("the front of the shoulder is nothing", at(0.35f, 0.13f, -0.33f) == "None");
            // TEST 271c: a hand beside the head or held out to the side is not the back.
            // TEST 411: the user's rule since 2026-10-06 is "on ear to behind ear" - with the
            // live cfg's front edge ahead of the ears, a hand on the ear is the back.
            Check("beside the ear is the back (TEST 411)", at(0.17f, -0.08f, -0.05f) == "RightShoulder");
            Check("out to the side is nothing", at(-0.45f, -0.15f, -0.10f) == "None");
            // TEST 271d: the shoulder blade (21:28:40) is not the back any more.
            Check("down at the shoulder blade is nothing", at(0.21f, -0.14f, -0.37f) == "None");
            Check("in front of the chest is nothing", at(0f, 0.35f, -0.30f) == "None");
            Check("a guard in front of the face is nothing", at(0.10f, 0.30f, 0f) == "None");
            // TEST 318: the 07:20 misses, 0.12 m behind the eyes, are the shoulder now.
            Check("over the shoulder 0.12 m behind the eyes (TEST 318)", at(-0.17f, -0.12f, 0.00f) == "LeftShoulder");

            // TEST 1011: which hand is VrHandSlots' (Take), not the zone's.
            Func<ItemObject.ItemTypeEnum, string> where = type => rule.Invoke(null, new object[] { type }).ToString();
            Check("shield: right shoulder", where(ItemObject.ItemTypeEnum.Shield) == "RightShoulder");
            Check("two-handed: right shoulder", where(ItemObject.ItemTypeEnum.TwoHandedWeapon) == "RightShoulder");
            Check("crossbow: right shoulder", where(ItemObject.ItemTypeEnum.Crossbow) == "RightShoulder");
            Check("bow: left shoulder", where(ItemObject.ItemTypeEnum.Bow) == "LeftShoulder");
            Check("one-handed: left hip", where(ItemObject.ItemTypeEnum.OneHandedWeapon) == "LeftHip");
            Check("arrows are not holstered", where(ItemObject.ItemTypeEnum.Arrows) == "None");
        }

        private static void ManualArchery()
        {
            Section("manual archery (TEST 269)");

            const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Static;
            MethodInfo bind = typeof(VrBow).GetMethod("Bind", Priv);
            MethodInfo power = typeof(VrBow).GetMethod("Power", Priv);
            MethodInfo parse = typeof(VrBow).GetMethod("ParseZone", Priv);
            MethodInfo inQuiver = typeof(VrHolster).GetMethod("BackZone", Priv);

            if (bind == null || power == null || parse == null || inQuiver == null)
            {
                Fail("VrBow helpers not found via reflection");
                return;
            }

            // The shot is the engine's internal entry point, found by signature.
            // A game update that changes it turns archery off silently - this is
            // where that shows up instead.
            Check("Mission.OnAgentShootMissile binds against the shipped DLL",
                  (bool)bind.Invoke(null, null));

            // Defaults: nock 0.25 (TEST 1260, was 0.20), full draw 0.65, so the pull range is 0.40 m.
            Check("no pull is no power", Math.Abs((float)power.Invoke(null, new object[] { 0f })) < 1e-4f);
            Check("half the range is half power",
                  Math.Abs((float)power.Invoke(null, new object[] { 0.20f }) - 0.5f) < 1e-3f);
            Check("past full draw clamps to 1",
                  Math.Abs((float)power.Invoke(null, new object[] { 2f }) - 1f) < 1e-4f);

            var zone = (Vec3?)parse.Invoke(null, new object[] { "0.15, -0.20,-0.05" });
            Check("a vector parses", zone.HasValue && Math.Abs(zone.Value.y + 0.20f) < 1e-4f);
            Check("an empty vector is off", !((Vec3?)parse.Invoke(null, new object[] { "" })).HasValue);
            Check("two numbers is not a vector", !((Vec3?)parse.Invoke(null, new object[] { "1,2" })).HasValue);

            // TEST 269f: the quiver is behind the head, over either shoulder. The
            // cases are real hand positions from the 269e log (right positive).
            // TEST 388: VrHolster.BackZone, from the ears (the eye-logged cases moved).
            Func<float, float, float, bool> quiver = (x, y, z) =>
                (bool)inQuiver.Invoke(null, new object[] { new Vec3(x, y + 0.10f, z + 0.136f) });
            Check("over the right shoulder grabs", quiver(0.29f, -0.20f, -0.11f));
            Check("over the left shoulder grabs", quiver(-0.09f, -0.16f, -0.09f));
            Check("in front of the face does not", !quiver(0.13f, 0.17f, -0.09f));
            Check("the side of the shoulder does not", !quiver(0.23f, -0.06f, -0.29f));
            Check("behind the hip does not", !quiver(0.20f, -0.20f, -0.60f));

            // TEST 388: the user's rule - never ahead of the ears, either shoulder.
            Func<float, float, float, bool> ears = (x, y, z) =>
                (bool)inQuiver.Invoke(null, new object[] { new Vec3(x, y, z) });
            // TEST 411: the front edge is back_zone_behind_m from the LIVE cfg - "on ear to
            // behind ear" since 2026-10-06, so it may sit ahead of the ear line.
            float front = -(float)typeof(VrHolster).GetField("BackBehindM", Priv).GetValue(null);
            Check("a hand 1 mm ahead of the zone's front edge is never the back", !ears(0.10f, front + 0.001f, -0.05f) && !ears(-0.10f, front + 0.001f, -0.05f));
            Check("just behind the front edge, over either shoulder, is the back", ears(0.15f, front - 0.03f, -0.05f) && ears(-0.15f, front - 0.03f, -0.05f));
            // TEST 411: the PSVR2 log's misses (2026-10-06 14:06): on the ear now grabs,
            // beside the face still does not.
            Check("an on-the-ear reach is the back", ears(-0.18f, 0.00f, -0.02f) && ears(0.18f, 0.00f, 0.05f) && ears(0.19f, 0.07f, 0.00f));
            Check("a hand beside the face is not the back", !ears(-0.16f, 0.14f, -0.01f));

            // TEST 388: the body frame is the entity's axes turned by the chest.
            MethodInfo axes = typeof(VrBodyBones).GetMethod("BodyAxes", Priv);
            if (axes == null)
            {
                Fail("VrBodyBones.BodyAxes not found via reflection");
            }
            else
            {
                Mat3 entity = Mat3.Identity;
                entity.RotateAboutUp(0.7f);
                Mat3 rest = Mat3.Identity;
                rest.RotateAboutSide(1.1f);         // a bone with its own axis convention
                Mat3 chest = rest;
                Mat3 still = (Mat3)axes.Invoke(null, new object[] { entity, chest, rest });
                Check("an unturned chest gives the entity's own axes",
                      (still.f - entity.f).Length < 1e-4f && (still.s - entity.s).Length < 1e-4f);
                Mat3 yaw = Mat3.Identity;
                yaw.RotateAboutUp(0.785f);          // the chest turned 45 deg in the entity's frame
                chest = Mat3.Identity;
                chest.s = yaw.TransformToParent(rest.s);
                chest.f = yaw.TransformToParent(rest.f);
                chest.u = yaw.TransformToParent(rest.u);
                Mat3 turned = (Mat3)axes.Invoke(null, new object[] { entity, chest, rest });
                Vec3 want = entity.TransformToParent(yaw.f);
                Check("a chest turned 45 deg turns the body frame 45 deg, whatever the bone's axes",
                      (turned.f - want).Length < 1e-3f && Math.Abs(turned.u.z - 1f) < 1e-3f);
            }

            // TEST 269b: the arrow mesh placed nock-in-hand, shaft along the draw.
            // A mesh authored along -X, nock at x = +0.4, tip at x = -0.4.
            MethodInfo arrowFrame = typeof(VrBow).GetMethod("ArrowFrame", Priv);
            if (arrowFrame == null)
            {
                Fail("VrBow.ArrowFrame not found via reflection");
                return;
            }

            MatrixFrame local = MatrixFrame.Identity;
            local.origin = new Vec3(0.4f, 0f, 0f);
            local.rotation.f = new Vec3(-1f, 0f, 0f);
            local.rotation.u = new Vec3(0f, 0f, 1f);
            local.rotation.Orthonormalize();

            Vec3 hand = new Vec3(10f, 20f, 1.5f);
            Vec3 draw = new Vec3(0.6f, 0.8f, 0f);
            var placed = (MatrixFrame)arrowFrame.Invoke(null, new object[] { hand, draw, local });

            Expect("the nock sits in the string hand",
                   placed.TransformToParent(new Vec3(0.4f, 0f, 0f)), hand);
            Expect("the tip lies 0.8 m along the draw line",
                   placed.TransformToParent(new Vec3(-0.4f, 0f, 0f)), hand + draw * 0.8f);

            // TEST 1240: a held arrow on the drawn hand. Zero pose on the calibrated
            // bone = the old controller spot; the hand moved = the arrow moved with it.
            {
                Type ammoPose = typeof(VrBow).Assembly.GetType("BannerlordVR.VR.VrAmmoPose");
                MethodInfo defaultInGrip = ammoPose?.GetMethod("DefaultInGrip", Priv);
                MethodInfo placeAmmo = ammoPose?.GetMethod("Place", Priv);
                FieldInfo nockGrip = typeof(VrBow).GetField("NockGrip", Priv);
                if (defaultInGrip == null || placeAmmo == null || nockGrip == null)
                {
                    Fail("VrAmmoPose.DefaultInGrip / Place or VrBow.NockGrip not found via reflection");
                    return;
                }

                MatrixFrame grip = MatrixFrame.Identity;
                grip.rotation.RotateAboutUp(0.7f);
                grip.rotation.RotateAboutSide(-0.4f);
                grip.origin = new Vec3(3f, -2f, 1.2f);
                MatrixFrame aimRay = grip;
                aimRay.rotation.RotateAboutSide(-0.6f);        // aim ray tilted off the grip
                MatrixFrame calib = MatrixFrame.Identity;       // bone in the controller's frame
                calib.rotation.RotateAboutForward(1.1f);
                calib.origin = new Vec3(0.02f, -0.05f, 0.03f);
                MatrixFrame bone = grip.TransformToParent(calib);

                var inGrip = (MatrixFrame)defaultInGrip.Invoke(null, new object[] { grip, aimRay });
                MatrixFrame inHand = calib.TransformToLocalNonOrthogonal(inGrip);   // VrWeaponHands.Drive's formula
                var nock = (MatrixFrame)placeAmmo.Invoke(null, new object[] { bone, inHand });
                var g = (Vec3)nockGrip.GetValue(null);
                Expect("a held arrow's nock sits at bow_nock_grip in the controller",
                       nock.origin, grip.origin + grip.rotation.s * g.x + grip.rotation.f * g.y + grip.rotation.u * g.z);
                Check("a held arrow points along the aim ray", (nock.rotation.f - aimRay.rotation.f.NormalizedCopy()).Length < 1e-3f);

                MatrixFrame move = MatrixFrame.Identity;
                move.rotation.RotateAboutUp(-1.3f);
                move.origin = new Vec3(-4f, 1f, 0.3f);
                var moved = (MatrixFrame)placeAmmo.Invoke(null, new object[] { move.TransformToParent(bone), inHand });
                Expect("a held arrow moves rigidly with the drawn hand",
                       moved.TransformToParent(new Vec3(0f, 0.8f, 0f)), move.TransformToParent(nock.TransformToParent(new Vec3(0f, 0.8f, 0f))));
            }

            // TEST 1250: the drawing hand keeps its turn against the arrow line.
            {
                MethodInfo line = typeof(VrBow).GetMethod("Line", Priv);
                MethodInfo rel = typeof(VrBow).GetMethod("Rel", Priv);
                if (line == null || rel == null)
                {
                    Fail("VrBow.Line / Rel not found via reflection");
                    return;
                }

                Vec3 restAt = new Vec3(1f, 2f, 1.5f), handAt = new Vec3(0.6f, 1.7f, 1.45f);
                var l0 = (Mat3)line.Invoke(null, new object[] { restAt, handAt, new Vec3(0.1f, 0f, 1f) });
                Check("the arrow line's f runs from the string hand to the rest",
                      (l0.f - (restAt - handAt).NormalizedCopy()).Length < 1e-3f);

                Mat3 hand0 = Mat3.Identity;
                hand0.RotateAboutUp(0.9f);
                hand0.RotateAboutForward(-0.5f);
                var inLine = (Mat3)rel.Invoke(null, new object[] { l0, hand0, false });
                Mat3 l1 = l0;
                l1.RotateAboutUp(0.4f);                         // the bow aimed elsewhere
                var hand1 = (Mat3)rel.Invoke(null, new object[] { l1, inLine, true });
                var back = (Mat3)rel.Invoke(null, new object[] { l1, hand1, false });
                // TEST 1250c: one draw pose - the aim ray on the arrow, the same
                // whatever turn the hand nocked with.
                MethodInfo drawGrip = typeof(VrBow).GetMethod("DrawGrip", Priv);
                if (drawGrip == null)
                {
                    Fail("VrBow.DrawGrip not found via reflection");
                    return;
                }
                MatrixFrame g0 = MatrixFrame.Identity, a0 = MatrixFrame.Identity;
                a0.rotation.RotateAboutSide(-0.8f);             // aim ray 46 deg off the handle's normal
                var inLine0 = (Mat3)drawGrip.Invoke(null, new object[] { g0, a0 });
                MatrixFrame g1 = g0, a1 = a0;                   // the same controller, flipped over
                g1.rotation.RotateAboutForward(3.0f);
                a1.rotation = ((Mat3)rel.Invoke(null, new object[] { g1.rotation,
                    ((Mat3)rel.Invoke(null, new object[] { g0.rotation, a0.rotation, false })), true }));
                var inLine1 = (Mat3)drawGrip.Invoke(null, new object[] { g1, a1 });
                Mat3 locked = (Mat3)rel.Invoke(null, new object[] { l0, inLine0, true });
                Vec3 aimLocal = g0.rotation.TransformToLocal(a0.rotation.f);
                Check("the draw pose lays the controller's aim ray along the arrow",
                      (locked.TransformToParent(aimLocal) - l0.f).Length < 1e-3f);
                Check("the draw pose is the same whatever turn the hand nocked with",
                      (inLine0.f - inLine1.f).Length < 1e-3f && (inLine0.u - inLine1.u).Length < 1e-3f);

                Check("a locked drawing hand turns with the arrow line and keeps its turn on it",
                      (back.f - inLine.f).Length < 1e-3f && (back.u - inLine.u).Length < 1e-3f
                      && (((Mat3)rel.Invoke(null, new object[] { l0, inLine, true })).f - hand0.f).Length < 1e-3f);
            }

            // TEST 269d: the bow turned with the arrow. A bow whose forward is
            // local +X and limbs local +Z, held canted and pointing along world
            // +Y, is aimed along a draw that points 45 degrees up to the right.
            MethodInfo turn = typeof(VrBow).Assembly.GetType("BannerlordVR.VR.VrDrawnBow")?.GetMethod("Turn", Priv);
            if (turn == null)
            {
                Fail("VrDrawnBow.Turn not found via reflection");
                return;
            }

            MatrixFrame b0 = MatrixFrame.Identity;
            b0.rotation.s = new Vec3(0f, 1f, 0f);      // local +X (forward) -> world +Y
            b0.rotation.f = new Vec3(-1f, 0f, 0f);
            b0.rotation.u = new Vec3(0f, 0f, 1f);      // local +Z (limbs) -> world up
            b0.origin = new Vec3(5f, 5f, 1.4f);
            Vec3 pivot = new Vec3(5f, 5.05f, 1.4f);
            Vec3 aim = new Vec3(0.7071f, 0f, 0.7071f);
            var args = new object[] { b0, new Vec3(1f, 0f, 0f), new Vec3(0f, 0f, 1f), aim, pivot, null };

            Check("a draw across the limbs turns the bow", (bool)turn.Invoke(null, args));
            var aimed = (MatrixFrame)args[5];
            Expect("the bow's forward lies along the arrow",
                   aimed.rotation.TransformToParent(new Vec3(1f, 0f, 0f)).NormalizedCopy(), aim);
            Expect("the grip stays in the hand",
                   aimed.TransformToParent(b0.TransformToLocal(pivot)), pivot);
            Check("the limbs stay square to the arrow",
                  Math.Abs(Vec3.DotProduct(aimed.rotation.TransformToParent(new Vec3(0f, 0f, 1f)), aim)) < 1e-3f);
        }

        // -- TEST 352/354: the head-driven body's pelvis rule and the feet's step --
        private static void ControllerHandTracking()
        {
            Section("unweighted targets keep direct calibrated controller tracking");
            const BindingFlags Flags = BindingFlags.Static | BindingFlags.NonPublic;
            bool[] have = (bool[])typeof(VrHandCalibration).GetField("_have", Flags).GetValue(null);
            Mat3[] captured = (Mat3[])typeof(VrHandCalibration).GetField("_captured", Flags).GetValue(null);
            bool[] savedHave = (bool[])have.Clone();
            Mat3[] savedCaptured = (Mat3[])captured.Clone();
            MethodInfo target = typeof(VrWeaponHands).GetMethod("TryTarget", Flags);
            MethodInfo wristTarget = typeof(VrArmIk).GetMethod("WristTarget", Flags);
            Type weight = typeof(VrArmIk).Assembly.GetType("BannerlordVR.VR.VrWeight", true);
            Array hands = (Array)weight.GetField("_hands", Flags).GetValue(null);
            Array savedHands = (Array)hands.Clone();
            FieldInfo tick = weight.GetField("_tick", Flags);
            object savedTick = tick.GetValue(null);
            try
            {
                foreach (HandRole role in new[] { HandRole.Main, HandRole.Off })
                foreach (VrHand controller in new[] { VrHand.Left, VrHand.Right })
                {
                    have[(int)role] = true;
                    captured[(int)role] = Mat3.Identity;
                    hands.SetValue(Activator.CreateInstance(savedHands.GetValue((int)role).GetType(), true), (int)role);
                    var slot = new VrHandSlot { Valid = true, Role = role, Controller = controller,
                        Equipment = EquipmentIndex.WeaponItemBeginSlot };
                    foreach (float flick in new[] { 0f, 1f, -1f, 0.5f, 0f })
                    {
                        tick.SetValue(null, (long)tick.GetValue(null) + 1);
                        var hand = new BvrHandState
                        {
                            IsActive = 1,
                            GripOrientation = new BvrQuat { Y = (float)Math.Sin(flick), W = (float)Math.Cos(flick) },
                            GripPosition = new BvrVec3 { X = flick * 0.4f, Y = 1.2f, Z = -0.3f }
                        };
                        var input = new BvrInputState { Left = hand, Right = hand };
                        VrHandCalibration.TryGrip(role, out MatrixFrame grip);
                        MatrixFrame expected = VrCameraDriver.StageToHand(hand.GripOrientation, hand.GripPosition).TransformToParent(grip);
                        expected.origin += VrCameraDriver.Anchor.rotation.TransformToParent(VrHandCalibration.BodyOffset(role));
                        object[] args = { input, slot, MatrixFrame.Identity };
                        bool tracked = (bool)target.Invoke(null, args);
                        MatrixFrame actual = (MatrixFrame)args[2];
                        Check($"{role} follows {controller} controller flick {flick} immediately",
                            tracked && (actual.origin - expected.origin).Length < 1e-5f
                            && (actual.rotation.s - expected.rotation.s).Length < 1e-5f
                            && (actual.rotation.f - expected.rotation.f).Length < 1e-5f);
                        var chain = new VrArmChain { ItemLocal = new Vec3(0.08f, 0.02f, 0f) };
                        MatrixFrame wrist = (MatrixFrame)wristTarget.Invoke(null, new object[] { actual, chain });
                        Check("direct hand placement uses the same palm calibration with IK off",
                            (wrist.TransformToParent(chain.ItemLocal) - expected.origin).Length < 1e-5f
                            && (wrist.rotation.f - expected.rotation.f).Length < 1e-5f);
                    }
                }
            }
            finally
            {
                Array.Copy(savedHave, have, have.Length);
                Array.Copy(savedCaptured, captured, captured.Length);
                for (int i = 0; i < hands.Length; i++) hands.SetValue(savedHands.GetValue(i), i);
                tick.SetValue(null, savedTick);
            }
        }

        private static void GameplayPoseIntegration()
        {
            Section("gameplay interactions through the actual hand posing pass");
            const BindingFlags Flags = BindingFlags.Static | BindingFlags.NonPublic;
            Type twoHand = typeof(VrWeaponHands).Assembly.GetType("BannerlordVR.VR.VrTwoHand", true);
            Type crossbow = typeof(VrWeaponHands).Assembly.GetType("BannerlordVR.VR.VrCrossbow", true);
            Type helm = typeof(VrWeaponHands).Assembly.GetType("BannerlordVR.VR.VrHelm", true);
            Type ladder = typeof(VrWeaponHands).Assembly.GetType("BannerlordVR.VR.VrLadder", true);
            Type siege = typeof(VrWeaponHands).Assembly.GetType("BannerlordVR.VR.VrSiege", true);
            Type collide = typeof(VrWeaponHands).Assembly.GetType("BannerlordVR.VR.VrCollide", true);
            Type weight = typeof(VrWeaponHands).Assembly.GetType("BannerlordVR.VR.VrWeight", true);
            Type engine = typeof(Skeleton).Assembly.GetType("TaleWorlds.Engine.EngineApplicationInterface", true);
            Type library = typeof(TaleWorlds.DotNet.NativeObject).Assembly.GetType("TaleWorlds.DotNet.LibraryApplicationInterface", true);
            FieldInfo native = engine.GetField("ISkeleton", Flags), managed = library.GetField("IManaged", Flags);
            object savedNative = native.GetValue(null), savedManaged = managed.GetValue(null);
            FieldInfo entities = engine.GetField("IGameEntity", Flags);
            object savedEntities = entities.GetValue(null);
            PropertyInfo anchor = typeof(VrCameraDriver).GetProperty("Anchor");
            object savedAnchor = anchor.GetValue(null);
            var saved = new Dictionary<FieldInfo, object>();
            foreach (Type system in new[] { twoHand, typeof(VrBow), crossbow, helm, ladder, siege, collide })
            foreach (FieldInfo field in system.GetFields(Flags))
                if (!field.IsLiteral && (!field.IsInitOnly || field.FieldType.IsArray))
                {
                    object value = field.GetValue(null);
                    saved[field] = value is Array array ? array.Clone() : value;
                }
            foreach (string name in new[] { "_have", "_captured", "_sampling" })
            {
                FieldInfo field = typeof(VrHandCalibration).GetField(name, Flags);
                saved[field] = ((Array)field.GetValue(null)).Clone();
            }
            foreach (string name in new[] { "_posed", "_posedWorld", "_pendingBone", "_pendingWanted", "_pendingWorld", "_pendingGripBone", "_pendingCount" })
            {
                FieldInfo field = typeof(VrWeaponHands).GetField(name, Flags);
                object value = field.GetValue(null);
                saved[field] = value is Array array ? array.Clone() : value;
            }
            Array hands = (Array)weight.GetField("_hands", Flags).GetValue(null);
            Array savedHands = (Array)hands.Clone();
            FieldInfo tick = weight.GetField("_tick", Flags);
            object savedTick = tick.GetValue(null);
            var rig = new ArmSkeleton(native.FieldType);
            var entityRig = new ArmSkeleton(entities.FieldType);
            try
            {
                managed.SetValue(null, new ArmSkeleton(managed.FieldType).GetTransparentProxy());
                native.SetValue(null, rig.GetTransparentProxy());
                entities.SetValue(null, entityRig.GetTransparentProxy());
                Array collisionHands = (Array)collide.GetField("_hands", Flags).GetValue(null);
                for (int i = 0; i < collisionHands.Length; i++)
                    collisionHands.SetValue(Activator.CreateInstance(collisionHands.GetValue(i).GetType(), true), i);
                anchor.SetValue(null, MatrixFrame.Identity);
                for (int i = 0; i < rig.Rest.Length; i++) rig.Rest[i] = MatrixFrame.Identity;
                rig.Animate();
                var skeleton = (Skeleton)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(Skeleton));
                GC.SuppressFinalize(skeleton);
                for (int i = 0; i < 2; i++)
                {
                    ((bool[])typeof(VrHandCalibration).GetField("_have", Flags).GetValue(null))[i] = true;
                    ((bool[])typeof(VrHandCalibration).GetField("_sampling", Flags).GetValue(null))[i] = false;
                    ((Mat3[])typeof(VrHandCalibration).GetField("_captured", Flags).GetValue(null))[i] = Mat3.Identity;
                    hands.SetValue(Activator.CreateInstance(savedHands.GetValue(i).GetType(), true), i);
                }
                var input = new BvrInputState
                {
                    Right = new BvrHandState { IsActive = 1, GripOrientation = new BvrQuat { W = 1f }, GripPosition = new BvrVec3 { Y = 1f } },
                    Left = new BvrHandState { IsActive = 1, GripOrientation = new BvrQuat { W = 1f }, GripPosition = new BvrVec3 { X = -0.4f, Y = 1.2f, Z = -0.3f } }
                };
                var main = new VrHandSlot { Valid = true, Role = HandRole.Main, Controller = VrHand.Right, Bone = 4, Parent = 3, Equipment = EquipmentIndex.None };
                var off = main; off.Role = HandRole.Off; off.Controller = VrHand.Left;
                MatrixFrame Drive(VrHandSlot slot)
                {
                    typeof(VrWeaponHands).GetField("_pendingCount", Flags).SetValue(null, 0);
                    bool posed = (bool)typeof(VrWeaponHands).GetMethod("Drive", Flags).Invoke(null,
                        new object[] { null, null, input, skeleton, MatrixFrame.Identity, slot });
                    Check("the " + slot.Role + " hand is posed", posed);
                    return ((MatrixFrame[])typeof(VrWeaponHands).GetField("_posedWorld", Flags).GetValue(null))[(int)slot.Role];
                }
                var gripping = twoHand.GetProperty("Gripping", Flags);
                gripping.SetValue(null, null);
                twoHand.GetField("_blend", Flags).SetValue(null, 0f);
                twoHand.GetField("_haveLast", Flags).SetValue(null, false);
                MatrixFrame mainTarget = Drive(main), offTarget = Drive(off);
                Check("posing the main hand records the pose needed to attach a second grip",
                    (bool)twoHand.GetField("_haveLast", Flags).GetValue(null)
                    && (((MatrixFrame)twoHand.GetField("_lastMain", Flags).GetValue(null)).origin - mainTarget.origin).Length < 1e-5f);
                twoHand.GetField("_haveOff", Flags).SetValue(null, true);
                twoHand.GetField("_off", Flags).SetValue(null, offTarget.origin);
                twoHand.GetField("_axisInHand", Flags).SetValue(null, new Vec3(0f, 0f, 1f));
                twoHand.GetField("_shaftInHand", Flags).SetValue(null, Vec3.Zero);
                twoHand.GetField("_side", Flags).SetValue(null, 1f);
                twoHand.GetField("_blend", Flags).SetValue(null, 1f);
                twoHand.GetField("_slide", Flags).SetValue(null, 0f);
                twoHand.GetField("_latched", Flags).SetValue(null, false);
                twoHand.GetField("_haveMirror", Flags).SetValue(null, false);
                gripping.SetValue(null, VrHand.Left);
                MatrixFrame aimed = Drive(main);
                Check("a second grip steers the weapon through the off hand",
                    Vec3.DotProduct(aimed.rotation.u, (offTarget.origin - aimed.origin).NormalizedCopy()) > 0.999f);
                MatrixFrame held = Drive(off);
                Check("the off hand latches onto the shaft during the posing pass", (bool)twoHand.GetField("_latched", Flags).GetValue(null));
                input.Left.GripPosition.X -= 0.3f;
                tick.SetValue(null, (long)tick.GetValue(null) + 1);
                MatrixFrame heldAgain = Drive(off);
                Expect("a held second grip stays on the weapon as its controller moves", heldAgain.origin, held.origin);
                twoHand.GetMethod("Let", Flags).Invoke(null, new object[] { "regression check released the grip" });
                twoHand.GetField("_blend", Flags).SetValue(null, 0f);
                twoHand.GetField("_steered", Flags).SetValue(null, false);
                MatrixFrame released = Drive(off);
                Check("releasing the second grip restores independent controller movement", (released.origin - held.origin).Length > 0.2f);

                MatrixFrame collisionPose = Drive(main);
                object collisionHand = collisionHands.GetValue(0);
                var collisionHandType = collisionHand.GetType();
                Check("the hand pass feeds the shield/body collision system", (bool)collisionHandType.GetField("HaveOut").GetValue(collisionHand));
                collide.GetMethod("Learn", Flags).Invoke(null, new object[] { HandRole.Main,
                    new VrBlade.Segment { Valid = true, World = collisionPose, Grip = Vec3.Zero, Tip = new Vec3(0f, 1f, 0f), Radius = 0.01f } });
                Check("the drawn blade can be learned for the next shield collision", (bool)collisionHandType.GetField("HaveBlade").GetValue(collisionHand));
                Type obstacleType = collide.GetNestedType("Obstacle", BindingFlags.NonPublic);
                object shield = Activator.CreateInstance(obstacleType);
                obstacleType.GetField("Key").SetValue(shield, int.MinValue + 1);
                obstacleType.GetField("IsPlate").SetValue(shield, true);
                obstacleType.GetField("Solid").SetValue(shield, true);
                obstacleType.GetField("Side").SetValue(shield, 1f);
                obstacleType.GetField("Plate").SetValue(shield, new VrBlade.Plate { Valid = true,
                    Centre = new Vec3(0f, 0.5f, 0f), A = new Vec3(1f, 0f, 0f), B = new Vec3(0f, 0f, 1f), N = new Vec3(0f, -1f, 0f),
                    HalfA = 0.3f, HalfB = 0.4f, HalfN = 0.01f });
                ((Array)collide.GetField("_obstacles", Flags).GetValue(null)).SetValue(shield, 0);
                collide.GetField("_count", Flags).SetValue(null, 1);
                object contact = collide.GetMethod("Deepest", Flags).Invoke(null, new object[] { collisionHand, MatrixFrame.Identity, MatrixFrame.Identity });
                Check("the learned blade makes contact with the player's own shield", (bool)contact.GetType().GetField("Valid").GetValue(contact));

                crossbow.GetField("_owned", Flags).SetValue(null, true);
                crossbow.GetField("_stringHeld", Flags).SetValue(null, true);
                Vec3 stringAt = new Vec3(0.2f, 0.4f, 1.3f);
                // TEST 966: the string is kept in the crossbow's frame - here the
                // identity, carried by an off hand at the anchor's origin.
                crossbow.GetField("_stringInEntity", Flags).SetValue(null, stringAt);
                crossbow.GetField("_anchored", Flags).SetValue(null, true);
                ((bool[])crossbow.GetField("_hold", Flags).GetValue(null))[(int)VrHandSlots.OffController] = true;
                ((MatrixFrame[])crossbow.GetField("_ctrlLocal", Flags).GetValue(null))[1] = MatrixFrame.Identity;
                ((MatrixFrame[])crossbow.GetField("_inCtrl", Flags).GetValue(null))[1] = MatrixFrame.Identity;
                Expect("a spanning hand stays on the crossbow string", Drive(main).origin, stringAt);
                crossbow.GetField("_stringHeld", Flags).SetValue(null, false);
                // TEST 963: one crossbow, carried by whichever hand holds it; the
                // hand holding the stock is drawn on it, fixed in its frame.
                var holdArr = (bool[])crossbow.GetField("_hold", Flags).GetValue(null);
                var ctrl = (MatrixFrame[])crossbow.GetField("_ctrlLocal", Flags).GetValue(null);   // anchor = identity here
                var inCtrl = (MatrixFrame[])crossbow.GetField("_inCtrl", Flags).GetValue(null);
                var onStock = (MatrixFrame[])crossbow.GetField("_targetInItem", Flags).GetValue(null);
                var haveOn = (bool[])crossbow.GetField("_haveTarget", Flags).GetValue(null);
                var blendArr = (float[])crossbow.GetField("_blend", Flags).GetValue(null);
                int mc = (int)VrHandSlots.MainController, oc = (int)VrHandSlots.OffController;
                crossbow.GetField("_anchored", Flags).SetValue(null, true);
                crossbow.GetField("_meshLocal", Flags).SetValue(null, MatrixFrame.Identity);
                Vec3 shift = new Vec3(0.1f, 0.02f, -0.03f);
                holdArr[mc] = true;
                holdArr[oc] = false;
                inCtrl[0] = MatrixFrame.Identity;
                onStock[0] = new MatrixFrame(Mat3.Identity, shift);
                haveOn[0] = true;
                blendArr[0] = 1f;
                Expect("a second crossbow hand stays at its captured stock grip", Drive(main).origin,
                       mainTarget.TransformToParent(shift));

                MethodInfo carried = crossbow.GetMethod("Carried", Flags);
                MethodInfo takeCarry = crossbow.GetMethod("TakeCarry", Flags);
                MatrixFrame c0 = MatrixFrame.Identity, c1 = MatrixFrame.Identity, xbHeld = MatrixFrame.Identity;
                c0.rotation.RotateAboutUp(0.6f);
                c0.origin = new Vec3(0.3f, 0.5f, 1.2f);
                c1.rotation.RotateAboutSide(-0.4f);
                c1.origin = new Vec3(-0.15f, 0.65f, 1.1f);
                xbHeld.rotation.RotateAboutForward(0.3f);
                xbHeld.origin = new Vec3(0.05f, 0.6f, 1.15f);
                ctrl[0] = c0;
                ctrl[1] = c1;
                takeCarry.Invoke(null, new object[] { HandRole.Main, xbHeld });
                holdArr[oc] = true;
                takeCarry.Invoke(null, new object[] { HandRole.Off, xbHeld });
                crossbow.GetField("_aimLocal", Flags).SetValue(null, xbHeld.TransformToLocal(c0.origin));
                onStock[1] = new MatrixFrame(Mat3.Identity, new Vec3(0f, 0f, 0.3f));
                haveOn[1] = true;
                var both = (MatrixFrame)carried.Invoke(null, null);
                Expect("TEST 963: the off hand takes it from the main hand - the crossbow does not move", both.origin, xbHeld.origin);
                Expect("TEST 963: ... nor turn", both.rotation.u, xbHeld.rotation.u);
                ctrl[0] = new MatrixFrame(c0.rotation, c0.origin + new Vec3(0.05f, 0f, 0.1f));
                var xbAimed = (MatrixFrame)carried.Invoke(null, null);
                // TEST 965: the main hand lets go - no jump, then back to the off
                // hand's own pose, as a two-handed weapon goes back to one hand.
                crossbow.GetField("_offNaturalIn", Flags).SetValue(null, inCtrl[1]);
                crossbow.GetField("_offNaturalTarget", Flags).SetValue(null, onStock[1]);
                crossbow.GetMethod("ReturnToPose", Flags).Invoke(null, new object[] { xbAimed });
                holdArr[mc] = false;
                var letGo = (MatrixFrame)carried.Invoke(null, null);
                Expect("TEST 965: the main hand lets go of an aimed crossbow - no jump", letGo.origin, xbAimed.origin);
                Expect("TEST 965: ... nor turn", letGo.rotation.u, xbAimed.rotation.u);
                crossbow.GetField("_returnT", Flags).SetValue(null, 1f);
                var home = (MatrixFrame)carried.Invoke(null, null);
                Expect("TEST 965: ... then it is back in the off hand's pose", home.origin, xbHeld.origin);
                Expect("TEST 965: ... turned as it was", home.rotation.u, xbHeld.rotation.u);
                holdArr[0] = holdArr[1] = false;
                haveOn[0] = haveOn[1] = false;
                blendArr[0] = blendArr[1] = 0f;
                crossbow.GetField("_anchored", Flags).SetValue(null, false);
                crossbow.GetField("_owned", Flags).SetValue(null, false);
                Expect("releasing the stock restores the main controller target", Drive(main).origin, mainTarget.origin);

                typeof(VrBow).GetProperty("StringController", Flags).SetValue(null, VrHand.Right);
                typeof(VrBow).GetField("_pinned", Flags).SetValue(null, true);
                Vec3 pin = new Vec3(0f, -0.1f, 0f);
                typeof(VrBow).GetField("_pin", Flags).SetValue(null, pin);
                Expect("a bowstring hand respects the full-draw stop", Drive(main).origin, mainTarget.origin + pin);
                Expect("a bowstring stop does not move the bow hand", Drive(off).origin, released.origin);
                typeof(VrBow).GetField("_pinned", Flags).SetValue(null, false);
                typeof(VrBow).GetProperty("StringController", Flags).SetValue(null, null);

                var handle = (GameEntity)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(GameEntity));
                GC.SuppressFinalize(handle);
                typeof(TaleWorlds.DotNet.NativeObject).GetField("<Pointer>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                    .SetValue(handle, new UIntPtr(1));
                // TEST 1581: on the handle within helm_slack_m (0.12) of the real hand, capped beyond it.
                Vec3 offFree = Drive(off).origin;
                entityRig.EntityWorld = new MatrixFrame(Mat3.Identity, offFree + new Vec3(0.05f, 0f, 0.03f));
                ((bool[])helm.GetField("_holds", Flags).GetValue(null))[(int)VrHand.Left] = true;
                helm.GetField("_handle", Flags).SetValue(null, handle);
                Expect("a helm hand stays on its moving handle", Drive(off).origin, entityRig.EntityWorld.origin);
                entityRig.EntityWorld.origin += new Vec3(0f, 0.04f, 0f);
                Expect("the held hand follows the helm's movement next frame", Drive(off).origin, entityRig.EntityWorld.origin);
                entityRig.EntityWorld.origin = offFree + new Vec3(0f, 1f, 0f);
                Expect("TEST 1589: a handle 1 m away pulls the hand only helm_slack_m (0.40)", Drive(off).origin,
                       offFree + new Vec3(0f, 0.40f, 0f));
                ((bool[])helm.GetField("_holds", Flags).GetValue(null))[(int)VrHand.Left] = false;
                ((bool[])ladder.GetField("_latched", Flags).GetValue(null))[0] = true;
                Vec3 rung = new Vec3(0.2f, 0.8f, 1.4f);
                ((Vec3[])ladder.GetField("_latch", Flags).GetValue(null))[0] = rung;
                float stairShift = (float)typeof(VrCameraDriver).GetProperty("StairShift", Flags).GetValue(null);
                Expect("a ladder hand stays on its rung", Drive(off).origin, rung + new Vec3(0f, 0f, stairShift));
                ((bool[])ladder.GetField("_latched", Flags).GetValue(null))[0] = false;
                ((bool[])siege.GetField("_hold", Flags).GetValue(null))[0] = true;
                ((bool[])siege.GetField("_haveHandle", Flags).GetValue(null))[0] = true;
                ((Vec3[])siege.GetField("_handle", Flags).GetValue(null))[0] = rung;
                ((Vec3[])siege.GetField("_grabOffset", Flags).GetValue(null))[0] = shift;
                Expect("a siege hand keeps its grip offset on the machine", Drive(off).origin, rung + shift);
                ((bool[])siege.GetField("_hold", Flags).GetValue(null))[0] = false;
                Expect("releasing an interactable restores independent tracking", Drive(off).origin, released.origin);
            }
            finally
            {
                native.SetValue(null, savedNative);
                managed.SetValue(null, savedManaged);
                entities.SetValue(null, savedEntities);
                anchor.SetValue(null, savedAnchor);
                foreach (var state in saved)
                    if (state.Value is Array array) Array.Copy(array, (Array)state.Key.GetValue(null), array.Length);
                    else state.Key.SetValue(null, state.Value);
                Array.Copy(savedHands, hands, hands.Length);
                tick.SetValue(null, savedTick);
            }
        }

        private static void EquippedWeaponWeight()
        {
            Section("every wielded weapon class and shield reaches the weighted hand target");
            const BindingFlags Flags = BindingFlags.Static | BindingFlags.NonPublic;
            Type weight = typeof(VrArmIk).Assembly.GetType("BannerlordVR.VR.VrWeight", true);
            PropertyInfo original = weight.GetProperty("Original", Flags);
            bool savedOriginal = (bool)original.GetValue(null);
            Array hands = (Array)weight.GetField("_hands", Flags).GetValue(null);
            Array savedHands = (Array)hands.Clone();
            FieldInfo tick = weight.GetField("_tick", Flags), dt = weight.GetField("_dt", Flags);
            object savedTick = tick.GetValue(null), savedDt = dt.GetValue(null);
            PropertyInfo anchor = typeof(VrCameraDriver).GetProperty("Anchor");
            object savedAnchor = anchor.GetValue(null);
            bool[] have = (bool[])typeof(VrHandCalibration).GetField("_have", Flags).GetValue(null);
            Mat3[] captured = (Mat3[])typeof(VrHandCalibration).GetField("_captured", Flags).GetValue(null);
            bool[] savedHave = (bool[])have.Clone();
            Mat3[] savedCaptured = (Mat3[])captured.Clone();
            MethodInfo resolve = weight.GetMethod("Resolve", Flags), follow = weight.GetMethod("Follow", Flags);
            MethodInfo target = typeof(VrWeaponHands).GetMethod("TryTarget", Flags);
            var agent = (Agent)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(Agent));
            GC.SuppressFinalize(agent);
            var equipment = new MissionEquipment();
            typeof(Agent).GetProperty("Equipment").SetValue(agent, equipment);
            Type handType = savedHands.GetValue(0).GetType();
            Func<object, string, object> read = (hand, name) => handType.GetField(name).GetValue(hand);
            Func<WeaponComponentData, string, float> number = (usage, name) => (float)typeof(WeaponComponentData).GetProperty(name).GetValue(usage);
            try
            {
                original.SetValue(null, false);
                anchor.SetValue(null, MatrixFrame.Identity);
                foreach (WeaponClass kind in Enum.GetValues(typeof(WeaponClass)))
                {
                    if (kind == WeaponClass.Undefined || kind == WeaponClass.NumClasses) continue;
                    ItemObject.ItemTypeEnum itemType = WeaponComponentData.GetItemTypeFromWeaponClass(kind);
                    WeaponFlags flags = itemType == ItemObject.ItemTypeEnum.OneHandedWeapon
                        || itemType == ItemObject.ItemTypeEnum.TwoHandedWeapon || itemType == ItemObject.ItemTypeEnum.Polearm
                        ? WeaponFlags.MeleeWeapon : (WeaponFlags)0;
                    if (itemType == ItemObject.ItemTypeEnum.Thrown) flags = WeaponFlags.RangedWeapon | WeaponFlags.Consumable;
                    if (kind == WeaponClass.SmallShield || kind == WeaponClass.LargeShield)
                        flags = WeaponFlags.HasHitPoints | WeaponFlags.CanBlockRanged;
                    if (kind == WeaponClass.Bow) flags = WeaponFlags.RangedWeapon | WeaponFlags.HasString | WeaponFlags.StringHeldByHand | WeaponFlags.AutoReload;
                    if (kind == WeaponClass.Crossbow) flags = WeaponFlags.RangedWeapon | WeaponFlags.HasString;
                    var item = new ItemObject("weight_check_" + kind) { Type = itemType };
                    typeof(ItemObject).GetProperty("Weight").SetValue(item, kind == WeaponClass.Boulder ? 15f : 3f);
                    var usage = new WeaponComponentData(item, kind, flags);
                    typeof(WeaponComponentData).GetProperty("TotalInertia").SetValue(usage, usage.IsConsumable ? 6f : 0.6f);
                    typeof(WeaponComponentData).GetProperty("MaxDataValue").SetValue(usage, (short)10);
                    item.AddWeapon(usage, null);
                    equipment[EquipmentIndex.WeaponItemBeginSlot] = new MissionWeapon(item, null, null);
                    foreach (HandRole role in new[] { HandRole.Main, HandRole.Off })
                    foreach (float frameDt in new[] { 1f / 90f, 1f / 20f, 0.1f })
                    {
                        dt.SetValue(null, frameDt);
                        have[(int)role] = true;
                        captured[(int)role] = Mat3.Identity;
                        object hand = Activator.CreateInstance(handType, true);
                        hands.SetValue(hand, (int)role);
                        var slot = new VrHandSlot { Valid = true, Role = role, Carrier = role,
                            Controller = role == HandRole.Main ? VrHand.Right : VrHand.Left,
                            Equipment = EquipmentIndex.WeaponItemBeginSlot };
                        resolve.Invoke(null, new object[] { agent, slot, hand, true, false, false });
                        bool bounded = true, trails = false;
                        for (int frame = 0; frame < 4; frame++)
                        {
                            tick.SetValue(null, (long)tick.GetValue(null) + 1);
                            float flick = frame == 1 ? 0.2f : frame == 2 ? -0.2f : 0f;
                            var state = new BvrHandState { IsActive = 1,
                                GripOrientation = new BvrQuat { Y = (float)Math.Sin(flick), W = (float)Math.Cos(flick) },
                                GripPosition = new BvrVec3 { X = flick * 0.2f, Y = 1.2f, Z = -0.3f } };
                            var input = new BvrInputState { Left = state, Right = state };
                            VrHandCalibration.TryGrip(role, out MatrixFrame grip);
                            MatrixFrame raw = VrCameraDriver.StageToHand(state.GripOrientation, state.GripPosition).TransformToParent(grip);
                            raw.origin += VrCameraDriver.Anchor.rotation.TransformToParent(VrHandCalibration.BodyOffset(role));
                            Vec3 before = (Vec3)read(hand, "P");
                            Mat3 beforeR = (Mat3)read(hand, "R");
                            object[] args = { input, slot, MatrixFrame.Identity };
                            bool tracked = (bool)target.Invoke(null, args);
                            MatrixFrame actual = (MatrixFrame)args[2];
                            object[] output = { role, MatrixFrame.Identity };
                            bool haveOutput = (bool)weight.GetMethod("TryOut", Flags).Invoke(null, output);
                            object[] cached = { role, raw };
                            follow.Invoke(null, cached);
                            MatrixFrame published = (MatrixFrame)output[1];
                            bounded &= tracked && haveOutput && (actual.origin - ((MatrixFrame)cached[1]).origin).Length < 1e-6f
                                && (published.origin - actual.origin).Length < 1e-6f
                                && (published.rotation.f - actual.rotation.f).Length < 1e-6f;
                            if (frame == 0) continue;
                            Vec3 error = raw.origin - before, step = actual.origin - before;
                            Vec3 turnError = (Vec3)weight.GetMethod("Between", Flags).Invoke(null, new object[] { beforeR, raw.rotation });
                            Vec3 turnStep = (Vec3)weight.GetMethod("Between", Flags).Invoke(null, new object[] { beforeR, actual.rotation });
                            bounded &= step.Length <= error.Length + 1e-5f && Vec3.DotProduct(step, error) >= -1e-6f
                                && turnStep.Length <= turnError.Length + 1e-4f && Vec3.DotProduct(turnStep, turnError) >= -1e-6f;
                            if (frame == 1) trails = (actual.origin - raw.origin).Length > 1e-6f;
                        }
                        Check($"{kind} on {role}, dt {frameDt:F4}: weight reaches pose without flick overshoot",
                            Equals(read(hand, "Item"), item.StringId) && (float)read(hand, "RotOmega") > 0f
                            && (trails || frameDt >= 0.05f) && bounded);
                        if (frameDt != 1f / 90f) continue;
                        if (usage.IsBow || usage.IsCrossBow || usage.IsShield)
                            Check(kind + " uses its own rotational weight in either hand",
                                (float)read(hand, "RotOmega") < 59f);
                        if (usage.IsConsumable && !usage.IsBow && !usage.IsCrossBow && !usage.IsShield)
                            Check(kind + " uses one projectile's inertia rather than the whole stack",
                                Math.Abs((float)read(hand, "RotOmega") - 13.5f / (0.02f + number(usage, "TotalInertia") / 10f)) < 0.001f);
                    }
                    if (usage.IsBow || usage.IsCrossBow)
                    {
                        var carried = new VrHandSlot { Valid = true, Role = HandRole.Main,
                            Carrier = HandRole.Off, Equipment = EquipmentIndex.WeaponItemBeginSlot };
                        resolve.Invoke(null, new object[] { agent, carried, hands.GetValue(0), false, false, false });
                        resolve.Invoke(null, new object[] { agent, carried, hands.GetValue(1), false, false, true });
                        Check(kind + " weights the off-hand carrier while leaving the string hand free",
                            read(hands.GetValue(0), "Item") == null && Equals(read(hands.GetValue(1), "Item"), item.StringId));
                    }
                    if (kind == WeaponClass.Boulder)
                    {
                        weight.GetMethod("Share", Flags).Invoke(null, new[] { hands.GetValue(0), hands.GetValue(1), false });
                        Check("a shared carried weight preserves its carry response",
                            (bool)read(hands.GetValue(1), "Carry") && (float)read(hands.GetValue(1), "PosOmega") < 10f);
                    }
                    // Switching the same item's usage must refresh its inertia, including shared weight.
                    var alternate = new WeaponComponentData(item, WeaponClass.OneHandedSword, WeaponFlags.MeleeWeapon);
                    typeof(WeaponComponentData).GetProperty("TotalInertia").SetValue(alternate, 0.1f);
                    item.AddWeapon(alternate, null);
                    var switched = new MissionWeapon(item, null, null) { CurrentUsageIndex = 1 };
                    equipment[EquipmentIndex.WeaponItemBeginSlot] = switched;
                    var main = new VrHandSlot { Valid = true, Role = HandRole.Main, Carrier = HandRole.Main, Equipment = EquipmentIndex.WeaponItemBeginSlot };
                    resolve.Invoke(null, new object[] { agent, main, hands.GetValue(0), false, false, false });
                    weight.GetMethod("Share", Flags).Invoke(null, new[] { hands.GetValue(0), hands.GetValue(1), false });
                    Check(kind + " usage switch refreshes both hands without changing item ID",
                        (float)read(hands.GetValue(0), "RotOmega") == 60f && (float)read(hands.GetValue(1), "RotOmega") == 60f
                        && !(bool)read(hands.GetValue(1), "Carry"));
                }
            }
            finally
            {
                original.SetValue(null, savedOriginal);
                for (int i = 0; i < hands.Length; i++) hands.SetValue(savedHands.GetValue(i), i);
                tick.SetValue(null, savedTick);
                dt.SetValue(null, savedDt);
                anchor.SetValue(null, savedAnchor);
                Array.Copy(savedHave, have, have.Length);
                Array.Copy(savedCaptured, captured, captured.Length);
            }
        }

        private static void CrossbowWeightTransfer()
        {
            Section("crossbow weight transfers with the hand carrying the stock");
            const BindingFlags Flags = BindingFlags.Static | BindingFlags.NonPublic;
            Type weight = typeof(VrArmIk).Assembly.GetType("BannerlordVR.VR.VrWeight", true);
            Type crossbow = typeof(VrArmIk).Assembly.GetType("BannerlordVR.VR.VrCrossbow", true);
            Array hands = (Array)weight.GetField("_hands", Flags).GetValue(null);
            Array savedHands = (Array)hands.Clone();
            var saved = new Dictionary<FieldInfo, object>();
            foreach (string name in new[] { "_tick", "_stamp", "_dt", "_gripping", "_twoHanded", "_xbowBoth", "_mounted", "_mission", "SupportHand" })
            {
                FieldInfo field = weight.GetField(name, Flags);
                saved[field] = field.GetValue(null);
            }
            FieldInfo owned = crossbow.GetField("_owned", Flags);
            object savedOwned = owned.GetValue(null);
            bool[] hold = (bool[])crossbow.GetField("_hold", Flags).GetValue(null);
            bool[] savedHold = (bool[])hold.Clone();
            var agent = (Agent)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(Agent));
            GC.SuppressFinalize(agent);
            var item = new ItemObject("weight_check_crossbow_transfer");
            typeof(ItemObject).GetProperty("Weight").SetValue(item, 3f);
            item.AddWeapon(new WeaponComponentData(item, WeaponClass.Crossbow, WeaponFlags.HasString | WeaponFlags.RangedWeapon), null);
            var equipment = new MissionEquipment();
            equipment[EquipmentIndex.WeaponItemBeginSlot] = new MissionWeapon(item, null, null);
            typeof(Agent).GetProperty("Equipment").SetValue(agent, equipment);
            var main = new VrHandSlot { Valid = true, Role = HandRole.Main, Controller = VrHand.Right,
                Carrier = HandRole.Off, Equipment = EquipmentIndex.WeaponItemBeginSlot };
            var off = new VrHandSlot { Valid = true, Role = HandRole.Off, Controller = VrHand.Left,
                Carrier = HandRole.Off, Equipment = EquipmentIndex.None };
            try
            {
                owned.SetValue(null, true);
                foreach (int grip in new[] { 1, 3, 2, 1 })
                {
                    hold[(int)VrHand.Left] = (grip & 1) != 0;
                    hold[(int)VrHand.Right] = (grip & 2) != 0;
                    for (int i = 0; i < hands.Length; i++)
                        hands.SetValue(Activator.CreateInstance(savedHands.GetValue(i).GetType(), true), i);
                    weight.GetMethod("BeginTick", Flags).Invoke(null, new object[] { agent, main, off });
                    Type handType = hands.GetValue(0).GetType();
                    Check("crossbow grip " + grip + " applies load only to the holding hands",
                        Equals(handType.GetField("Item").GetValue(hands.GetValue(0)), (grip & 2) != 0 ? item.StringId : null)
                        && Equals(handType.GetField("Item").GetValue(hands.GetValue(1)), (grip & 1) != 0 ? item.StringId : null));
                    Check("crossbow grip " + grip + " gets two-hand stiffness only with both hands",
                        (bool)weight.GetField("_xbowBoth", Flags).GetValue(null) == (grip == 3));
                }
            }
            finally
            {
                for (int i = 0; i < hands.Length; i++) hands.SetValue(savedHands.GetValue(i), i);
                foreach (var state in saved) state.Key.SetValue(null, state.Value);
                owned.SetValue(null, savedOwned);
                Array.Copy(savedHold, hold, hold.Length);
            }
        }

        private static void BareHandWeight()
        {
            Section("original weight springs apply to bare hands only");
            const BindingFlags Flags = BindingFlags.Static | BindingFlags.NonPublic;
            Type weight = typeof(VrArmIk).Assembly.GetType("BannerlordVR.VR.VrWeight", true);
            Array hands = (Array)weight.GetField("_hands", Flags).GetValue(null);
            Array savedHands = (Array)hands.Clone();
            FieldInfo tick = weight.GetField("_tick", Flags), dt = weight.GetField("_dt", Flags);
            long savedTick = (long)tick.GetValue(null);
            object savedDt = dt.GetValue(null);
            PropertyInfo anchor = typeof(VrCameraDriver).GetProperty("Anchor");
            object savedAnchor = anchor.GetValue(null);
            try
            {
                Check("bare-hand weight is enabled", (bool)weight.GetField("Enabled", Flags).GetValue(null));
                anchor.SetValue(null, MatrixFrame.Identity);
                dt.SetValue(null, 1f / 90f);
                foreach (HandRole role in new[] { HandRole.Main, HandRole.Off })
                {
                    object hand = Activator.CreateInstance(savedHands.GetValue((int)role).GetType(), true);
                    hands.SetValue(hand, (int)role);
                    var slot = new VrHandSlot { Valid = true, Role = role, Equipment = EquipmentIndex.None,
                        Controller = role == HandRole.Main ? VrHand.Right : VrHand.Left };
                    weight.GetMethod("Resolve", Flags).Invoke(null, new object[] { null, slot, hand, true, true, false });
                    MatrixFrame requested = new MatrixFrame(RotAbout(Mat3.Identity, new Vec3(1f, 0f, 0f), 1.2f),
                        new Vec3(0.2f, 0.4f, 1.2f));
                    MatrixFrame actual = MatrixFrame.Identity;
                    for (int frame = 0; frame < 180; frame++)
                    {
                        tick.SetValue(null, savedTick + frame + 1);
                        object[] args = { role, frame == 0
                            ? new MatrixFrame(Mat3.Identity, new Vec3(0.2f, 0.3f, 1.2f)) : requested };
                        weight.GetMethod("Follow", Flags).Invoke(null, args);
                        actual = (MatrixFrame)args[1];
                        if (frame == 1)
                            Check(role + " bare hand retains original position and rotation inertia",
                                (actual.origin - requested.origin).Length > 1e-4f
                                && (actual.rotation.u - requested.rotation.u).Length > 0.01f);
                    }
                    Check(role + " bare hand settles onto the controller",
                        (actual.origin - requested.origin).Length < 1e-4f
                        && (actual.rotation.u - requested.rotation.u).Length < 1e-4f);
                }
            }
            finally
            {
                for (int i = 0; i < hands.Length; i++) hands.SetValue(savedHands.GetValue(i), i);
                tick.SetValue(null, savedTick);
                dt.SetValue(null, savedDt);
                anchor.SetValue(null, savedAnchor);
            }
        }

        private static void ChestFollowControl()
        {
            Section("upper chest follows head turns, without a lean dead zone");
            const BindingFlags Flags = BindingFlags.Static | BindingFlags.NonPublic;
            Type body = typeof(VrArmIk).Assembly.GetType("BannerlordVR.VR.VrHeadBody", true);
            PropertyInfo follow = body.GetProperty("ChestFollowsHead", Flags);
            PropertyInfo weight = body.GetProperty("WeightS", Flags);
            MethodInfo yaw = body.GetMethod("ChestYaw", Flags);
            MethodInfo chest = body.GetMethod("FollowChest", Flags);
            MethodInfo sideLean = body.GetMethod("SideLean", Flags);
            bool savedFollow = (bool)follow.GetValue(null);
            float savedWeight = (float)weight.GetValue(null);
            try
            {
                weight.SetValue(null, 0f);
                foreach (bool mounted in new[] { false, true })
                {
                    Vec3 relaxedLeft = new Vec3(-0.25f, 0.05f, 0f);
                    Vec3 relaxedRight = new Vec3(0.25f, 0.05f, 0f);
                    Func<float, Vec3, Vec3, bool, float> turn = (head, left, right, tracked) =>
                        (float)yaw.Invoke(null, new object[] { Mat3.Identity, head, mounted, 1f / 90f, left, right, tracked });
                    follow.SetValue(null, true);
                    Approx("hands down cap the chest head-turn at 15 degrees " + (mounted ? "mounted" : "on foot"),
                        turn(0.4f, relaxedLeft, relaxedRight, true), (float)Math.PI / 12f);
                    Approx("hands down follow small head turns", turn(0.1f, relaxedLeft, relaxedRight, true), 0.1f);
                    Vec3 guardLeft = new Vec3(-0.15f, 0.35f, 0.4f);
                    Vec3 guardRight = new Vec3(0.15f, 0.35f, 0.4f);
                    Approx("forward-center hands cap rotation at 3 degrees",
                        turn(1f, guardLeft, guardRight, true), (float)Math.PI / 60f);
                    Approx("forward-center head-turn speed is one fifth of relaxed speed",
                        turn(0.11f, guardLeft, guardRight, true) - turn(0.1f, guardLeft, guardRight, true), 0.002f);
                    Vec3 wideLeft = new Vec3(-0.65f, 0.45f, 0.4f);
                    Vec3 wideRight = new Vec3(0.65f, 0.45f, 0.4f);
                    foreach (float head in new[] { -1f, 0f, 1f })
                        Approx("wide symmetric hands center the chest independently of the head",
                            turn(head, wideLeft, wideRight, true), 0f);
                    Vec3 leftReach = new Vec3(-0.6f, 0.6f, 0.4f), rightReach = new Vec3(-0.1f, 0.6f, 0.4f);
                    float midpointYaw = 0.5f * (float)Math.Atan2(0.35f, 0.6f);
                    Approx("wide reaches turn halfway toward the midpoint of both hands", turn(-1f, leftReach, rightReach, true), midpointYaw);
                    Approx("swapping hands cannot change chest facing", turn(1f, rightReach, leftReach, true), midpointYaw);
                    leftReach.x *= -1f;
                    rightReach.x *= -1f;
                    Approx("hand-centered facing mirrors left and right", turn(0f, leftReach, rightReach, true), -midpointYaw);
                    Approx("hands behind the waist do not turn the chest backward",
                        turn(1f, new Vec3(-0.3f, -0.45f, 0f), new Vec3(0.3f, -0.45f, 0f), true), 0f);
                    Approx("missing tracking cannot steer the chest", turn(1f, leftReach, rightReach, false), 0f);
                    float previous = 0f, largest = 0f;
                    for (int i = 0; i <= 500; i++)
                    {
                        float x = 0.2f + i * 0.001f;
                        float now = turn(0.2f, new Vec3(-x, 0.35f, 0.2f), new Vec3(x, 0.35f, 0.2f), true);
                        if (i > 0) largest = Math.Max(largest, Math.Abs(now - previous));
                        previous = now;
                    }
                    Check("hand-zone boundaries blend without a chest rotation jump", largest < 0.002f);
                    follow.SetValue(null, false);
                    foreach (float head in new[] { -1f, -0.2f, 0.2f, 1f })
                        Approx("disabled upper chest stays aligned to the body at head yaw " + head,
                            turn(head, relaxedLeft, relaxedRight, true), 0f);
                }
                foreach (float x in new[] { -0.2f, 0.2f })
                {
                    Vec3 reduced = (Vec3)sideLean.Invoke(null, new object[] { new Vec3(x, 0.25f, -0.1f) });
                    Expect("sideways lean is reduced by 70 percent while forward/back and vertical travel stay exact",
                        reduced, new Vec3(x * 0.3f, 0.25f, -0.1f));
                }
                follow.SetValue(null, true);
                weight.SetValue(null, 0.25f);
                Func<float, float> weightedTurn = head => (float)yaw.Invoke(null, new object[] {
                    Mat3.Identity, head, false, 1f / 90f, new Vec3(-0.25f, 0.05f, 0f), new Vec3(0.25f, 0.05f, 0f), true });
                float held = 0f;
                for (int frame = 0; frame < 180; frame++) held = weightedTurn(1f);
                Approx("a smoothed large head turn still stops at 15 degrees", held, (float)Math.PI / 12f);
                Check("returning from the turn limit responds immediately", weightedTurn(0f) < held - 1e-5f);
                for (int frame = 0; frame < 180; frame++) held = weightedTurn(0f);
                Check("the chest settles back to center without a hidden turn beyond its limit", Math.Abs(held) < 1e-4f);
                foreach (float cap in new[] { 0f, 3f * (float)Math.PI / 180f })
                {
                    Vec3 last = Vec3.Zero;
                    bool keepsCap = true, followsEveryMove = true;
                    for (int i = -100; i <= 100; i++)
                    {
                        Vec3 requested = new Vec3(0.01f, -0.03f + i * 0.00005f, 0.4f);
                        object[] args = { Vec3.Zero, requested, cap, Vec3.Zero };
                        Vec3 actual = (Vec3)chest.Invoke(null, args);
                        Vec3 hipShift = (Vec3)args[3];
                        if (Math.Abs(actual.x - requested.x) > 1e-6f || Math.Abs(actual.y - requested.y) > 1e-6f
                            || (i > -100 && Math.Abs((actual.y - last.y) - 0.00005f) > 1e-6f))
                        {
                            followsEveryMove = false;
                            break;
                        }
                        Vec3 chord = actual - hipShift;
                        keepsCap &= Math.Atan2(-chord.y, chord.z) <= cap + 1e-5f && hipShift.z == 0f;
                        last = actual;
                    }
                    Check("sub-millimeter forward/back movement reaches the chest at cap " + cap,
                        followsEveryMove && Math.Abs(last.y - (-0.025f)) < 1e-6f);
                    Check("chest motion preserves the lean cap and a horizontal-only hip shift", keepsCap);
                }
            }
            finally
            {
                follow.SetValue(null, savedFollow);
                weight.SetValue(null, savedWeight);
            }
        }

        private static void MountedChestStickTurn()
        {
            Section("mounted stick turns move the chest within its saddle limit, leaving the camera free");
            const BindingFlags Flags = BindingFlags.Static | BindingFlags.NonPublic;
            Type body = typeof(VrArmIk).Assembly.GetType("BannerlordVR.VR.VrHeadBody", true);
            PropertyInfo follow = body.GetProperty("ChestFollowsHead", Flags), weight = body.GetProperty("WeightS", Flags);
            PropertyInfo room = typeof(VrCameraDriver).GetProperty("RoomRotation");
            PropertyInfo head = typeof(VrCameraDriver).GetProperty("HeadFrame");
            object savedRoom = room.GetValue(null), savedHead = head.GetValue(null);
            object savedFollow = follow.GetValue(null), savedWeight = weight.GetValue(null);
            var saved = new Dictionary<FieldInfo, object>();
            foreach (string name in new[] { "_haveChest", "_chestMounted", "_chestYaw", "_chestYawV", "_chestLagMax" })
            {
                FieldInfo field = body.GetField(name, Flags);
                saved[field] = field.GetValue(null);
            }
            MethodInfo yaw = body.GetMethod("ChestYaw", Flags);
            float limit = (float)body.GetField("ChestYawMounted", Flags).GetValue(null);
            const float Deg = (float)(Math.PI / 180.0);
            Func<float, Mat3> heading = angle => RotAbout(Mat3.Identity, new Vec3(0f, 0f, 1f), angle);
            Func<float, float> wrap = angle => (float)Math.Atan2(Math.Sin(angle), Math.Cos(angle));
            try
            {
                follow.SetValue(null, true);
                weight.SetValue(null, 0f);
                foreach (float horseYaw in new[] { -0.8f, 0f, 0.8f })
                foreach (float stickDeg in new[] { -360f, -181f, -150f, -90f, -30f, 0f, 30f, 90f, 150f, 181f, 360f })
                {
                    float turn = stickDeg * Deg;
                    Mat3 horse = heading(horseYaw), local = heading(turn);
                    Mat3 camera = horse.TransformToParent(local);
                    room.SetValue(null, camera);
                    head.SetValue(null, new MatrixFrame(camera, new Vec3(2f, 3f, 4f)));
                    foreach (bool tracking in new[] { false, true })
                    {
                        float actual = (float)yaw.Invoke(null, new object[] { horse, wrap(turn), true, 1f / 90f,
                            local.TransformToParent(new Vec3(-0.25f, 0.05f, 0f)),
                            local.TransformToParent(new Vec3(0.25f, 0.05f, 0f)), tracking });
                        Check($"mounted stick {stickDeg} degrees follows within the body cap, horse yaw {horseYaw}, tracking {tracking}",
                            Math.Abs(actual - Math.Max(-limit, Math.Min(limit, wrap(turn)))) < 1e-4f);
                    }
                    Check("the body cap leaves camera and room heading untouched beyond the saddle limit",
                        (((Mat3)room.GetValue(null)).f - camera.f).Length < 1e-6f
                        && (((MatrixFrame)head.GetValue(null)).rotation.f - camera.f).Length < 1e-6f);
                }
                room.SetValue(null, heading(30f * Deg));
                Mat3 turn30 = heading(30f * Deg);
                float physicalHead = (float)yaw.Invoke(null, new object[] { Mat3.Identity, 30f * Deg + 0.1f, true, 1f / 90f,
                    turn30.TransformToParent(new Vec3(-0.25f, 0.05f, 0f)),
                    turn30.TransformToParent(new Vec3(0.25f, 0.05f, 0f)), true });
                Approx("physical head posture remains additive to the mounted stick turn", physicalHead, 30f * Deg + 0.1f);
                weight.SetValue(null, 0.3f);
                foreach (float dt in new[] { 1f / 90f, 1f / 20f, 0.1f })
                {
                    body.GetField("_haveChest", Flags).SetValue(null, false);
                    float previous = 0f;
                    bool bounded = true, continuous = true;
                    for (int frame = 0; frame <= 720; frame++)
                    {
                        float turn = frame * 2f * Deg;
                        room.SetValue(null, heading(turn));
                        float actual = (float)yaw.Invoke(null, new object[] {
                            Mat3.Identity, wrap(turn), true, dt, Vec3.Zero, Vec3.Zero, false });
                        bounded &= Math.Abs(actual) <= limit + 1e-5f;
                        continuous &= Math.Abs(actual - previous) < (float)Math.PI / 2f;
                        previous = actual;
                    }
                    Check("repeated full camera turns never wind the mounted chest past its cap at dt " + dt, bounded);
                    Check("crossing behind the horse eases the chest without an instant half turn at dt " + dt, continuous);
                    room.SetValue(null, Mat3.Identity);
                    float centered = 0f;
                    for (int frame = 0; frame < 300; frame++)
                        centered = (float)yaw.Invoke(null, new object[] { Mat3.Identity, 0f, true, dt, Vec3.Zero, Vec3.Zero, false });
                    Check("the mounted chest recenters without accumulated stick turns", Math.Abs(centered) < 1e-4f);
                    float foot = (float)yaw.Invoke(null, new object[] { Mat3.Identity, 0f, false, dt, Vec3.Zero, Vec3.Zero, false });
                    Check("dismounting drops mounted smoothing history", Math.Abs(foot) < 1e-4f);
                }
            }
            finally
            {
                room.SetValue(null, savedRoom);
                head.SetValue(null, savedHead);
                follow.SetValue(null, savedFollow);
                weight.SetValue(null, savedWeight);
                foreach (var state in saved) state.Key.SetValue(null, state.Value);
            }
        }

        private static void MountedUpperBodyStability()
        {
            Section("mounted upper body counters the animated pelvis without filtering tracking");
            const BindingFlags Flags = BindingFlags.Static | BindingFlags.NonPublic;
            Type bodyType = typeof(VrArmIk).Assembly.GetType("BannerlordVR.VR.VrHeadBody", true);
            Type chainType = bodyType.GetNestedType("Chain", BindingFlags.NonPublic);
            MethodInfo stabilize = bodyType.GetMethod("StabilizeMountedTorso", Flags);
            MethodInfo eyeTarget = bodyType.GetMethod("RenderedEyeTarget", Flags);
            var saved = new Dictionary<FieldInfo, object>();
            foreach (string name in new[] { "_torsoMount", "_saddleChain", "_saddleSpineOffset", "_recapture", "_haveSaddle", "_saddleCalm" })
            {
                FieldInfo field = bodyType.GetField(name, Flags);
                saved[field] = field.GetValue(null);
            }
            Func<Agent> mount = () =>
            {
                var agent = (Agent)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(Agent));
                GC.SuppressFinalize(agent);
                return agent;
            };
            try
            {
                foreach (float scale in new[] { 0.85f, 1f, 1.15f })
                foreach (float yaw in new[] { -1.2f, 0f, 1.2f })
                {
                    Agent horse = mount();
                    MatrixFrame entity = MatrixFrame.Identity;
                    entity.origin = new Vec3(60f, 80f, 12f);
                    entity.rotation.RotateAboutUp(yaw);
                    entity.rotation.s *= scale;
                    entity.rotation.f *= scale;
                    entity.rotation.u *= scale;
                    Vec3 neutral = entity.TransformToParent(new Vec3(0f, 0.1f, 2.5f));
                    MatrixFrame pelvis = new MatrixFrame(Mat3.Identity, new Vec3(0f, 0f, 1.6f));
                    Vec3 initialBase = new Vec3(0f, 0.02f, 1.8f);
                    Vec3 offset = initialBase - entity.TransformToLocalNonOrthogonal(neutral);
                    object chain = Activator.CreateInstance(chainType);
                    chainType.GetField("ChordLen").SetValue(chain, 0.4f);
                    object[] capture = { horse, entity, neutral, chain, initialBase };
                    stabilize.Invoke(null, capture);
                    Check("mounted torso captures its current seat without jumping",
                        ((Vec3)capture[4] - initialBase).Length < 1e-4f);
                    bool stable = true, tracked = true;
                    foreach (float dt in new[] { 1f / 90f, 1f / 20f, 0.1f })
                    for (int frame = 0; frame < 24; frame++)
                    {
                        float phase = frame * dt * 13f;
                        MatrixFrame gaitPelvis = pelvis;
                        gaitPelvis.origin += new Vec3(0.04f * (float)Math.Sin(phase), 0.1f * (float)Math.Cos(phase), 0.12f * (float)Math.Sin(phase));
                        gaitPelvis.rotation.RotateAboutSide(0.3f * (float)Math.Sin(phase));
                        gaitPelvis.rotation.RotateAboutForward(0.2f * (float)Math.Cos(phase));
                        Vec3 travel = new Vec3(0f, frame * dt * 8f, 0.03f * frame);
                        MatrixFrame movingEntity = entity;
                        movingEntity.origin += travel;
                        movingEntity.rotation.RotateAboutUp(0.015f * frame);
                        movingEntity.rotation.RotateAboutSide(0.1f * (float)Math.Sin(phase));
                        Vec3 renderedNeutral = neutral + travel;
                        object animatedChain = Activator.CreateInstance(chainType);
                        chainType.GetField("ChordLen").SetValue(animatedChain, 0.4f + 0.03f * (float)Math.Sin(phase));
                        object[] args = { horse, movingEntity, renderedNeutral, animatedChain,
                            gaitPelvis.TransformToParent(new Vec3(0f, 0.02f, 0.2f)) };
                        stabilize.Invoke(null, args);
                        Vec3 spineBase = (Vec3)args[4];
                        // Exercise the real parent conversion used by SetLocal and the rebuild.
                        MatrixFrame desired = new MatrixFrame(Mat3.Identity, spineBase);
                        MatrixFrame local = gaitPelvis.TransformToLocalNonOrthogonal(desired);
                        MatrixFrame rebuilt = gaitPelvis.TransformToParent(local);
                        Vec3 expected = renderedNeutral + VrMath.YawOnly(movingEntity.rotation).TransformToParent(offset * scale);
                        stable &= (movingEntity.TransformToParent(rebuilt.origin) - expected).Length < 1e-4f
                            && (rebuilt.rotation.f - desired.rotation.f).Length < 1e-4f
                            && Math.Abs((float)chainType.GetField("ChordLen").GetValue(args[3]) - 0.4f) < 1e-6f;
                        Vec3 physicalLean = new Vec3(0.05f * (float)Math.Sin(phase), -0.07f, -0.08f);
                        Vec3 cameraOffset = new Vec3(0f, -0.03f, 0.02f);
                        Vec3 head = (Vec3)eyeTarget.Invoke(null, new object[] { movingEntity,
                            renderedNeutral + physicalLean + cameraOffset, cameraOffset });
                        tracked &= (movingEntity.TransformToParent(head) - renderedNeutral - physicalLean).Length < 1e-4f;
                    }
                    Check($"stride shake is canceled at scale {scale}, yaw {yaw}, including low FPS and slopes", stable);
                    Check("physical head movement still reaches the body immediately", tracked);
                    Agent otherHorse = mount();
                    Vec3 newBase = initialBase + new Vec3(0f, 0f, 0.3f);
                    object[] changed = { otherHorse, entity, neutral, chain, newBase };
                    stabilize.Invoke(null, changed);
                    Check("a different mount captures its own saddle height", ((Vec3)changed[4] - newBase).Length < 1e-4f);
                    bodyType.GetMethod("Recapture", Flags).Invoke(null, null);
                    Check("recentering releases the mounted torso reference", bodyType.GetField("_torsoMount", Flags).GetValue(null) == null);
                }
            }
            finally
            {
                foreach (var state in saved) state.Key.SetValue(null, state.Value);
            }
        }

        private static void MountedRoomMovement()
        {
            PropertyInfo limited = typeof(VrCameraDriver).GetProperty("MountedCameraLimited", BindingFlags.NonPublic | BindingFlags.Static);
            FieldInfo neutral = typeof(VrCameraDriver).GetField("_mountedRoomNeutral", BindingFlags.NonPublic | BindingFlags.Static);
            FieldInfo haveNeutral = typeof(VrCameraDriver).GetField("_haveMountedRoomNeutral", BindingFlags.NonPublic | BindingFlags.Static);
            bool saved = (bool)limited.GetValue(null);
            Vec3 savedNeutral = (Vec3)neutral.GetValue(null);
            bool savedHaveNeutral = (bool)haveNeutral.GetValue(null);
            try
            {
                limited.SetValue(null, true);
                neutral.SetValue(null, Vec3.Zero);
                haveNeutral.SetValue(null, true);
                Section("mounted lean and directional camera bounds");
                MethodInfo offset = typeof(VrCameraDriver).GetMethod("MountedRoomOffset", BindingFlags.NonPublic | BindingFlags.Static);
                Func<Vec3, bool, Vec3> mounted = (value, vanilla) => (Vec3)offset.Invoke(null, new object[] { value, Vec3.Zero, vanilla });
                Expect("small mounted movement has half strength in every direction",
                    mounted(new Vec3(0.10f, -0.08f, 0.06f), true), new Vec3(0.05f, -0.04f, 0.03f));
                const float limit = 8f * 0.0254f;
                foreach (float sign in new[] { -1f, 1f })
                    Expect("mounted forward and downward limits gain 25 percent while other directions stay at eight inches",
                        mounted(new Vec3(sign, sign * 2f, sign * 3f), true),
                        new Vec3(sign * limit, sign * limit * (sign > 0f ? 1.25f : 1f), sign * limit * (sign < 0f ? 1.25f : 1f)));
                float diagonal = limit * 1.25f / (float)Math.Sqrt(2f);
                Expect("deep bending toward the horse shares one forward/down limit without changing sideways travel",
                    mounted(new Vec3(1f, 1f, -1f), true), new Vec3(limit, diagonal, -diagonal));
                Expect("small bending toward the horse keeps half-strength movement",
                    mounted(new Vec3(0.1f, 0.2f, -0.2f), true), new Vec3(0.05f, 0.1f, -0.1f));
                Expect("custom mounts retain half-strength leaning without the vanilla limit",
                    mounted(new Vec3(1f, -1f, 1f), false), new Vec3(0.5f, -0.5f, 0.5f));
                Expect("custom mounts retain their existing forward/down travel",
                    mounted(new Vec3(1f, 1f, -1f), false), new Vec3(0.5f, 0.5f, -0.5f));
                Vec3 previous = Vec3.Zero;
                float largest = 0f;
                for (int sample = -600; sample <= 600; sample++)
                {
                    Vec3 current = mounted(new Vec3(sample * 0.001f, sample * 0.001f, sample * 0.001f), true);
                    Vec3 step = current - previous;
                    if (sample > -600) largest = Math.Max(largest, Math.Max(Math.Abs(step.x), Math.Max(Math.Abs(step.y), Math.Abs(step.z))));
                    previous = current;
                }
                Check("hitting and leaving the mounted limit is continuous", largest < 0.000501f);
                previous = Vec3.Zero;
                largest = 0f;
                bool horseBounded = true;
                for (int sample = 0; sample <= 1200; sample++)
                {
                    Vec3 current = mounted(new Vec3(0f, sample * 0.001f, -sample * 0.001f), true);
                    horseBounded &= current.Length <= limit * 1.25f + 1e-6f;
                    if (sample > 0) largest = Math.Max(largest, (current - previous).Length);
                    previous = current;
                }
                Check("bending into the horse limit is continuous and bounded", horseBounded && largest < 0.000708f);
                foreach (bool enabled in new[] { false, true, false })
                {
                    limited.SetValue(null, enabled);
                    foreach (bool vanilla in new[] { false, true })
                    {
                        Vec3 raw = new Vec3(1f, 1f, -1f);
                        Expect("switching mounted camera limits applies immediately on vanilla and custom mounts",
                            mounted(raw, vanilla), !enabled ? raw : vanilla
                                ? new Vec3(limit, diagonal, -diagonal) : raw * 0.5f);
                    }
                }
                limited.SetValue(null, true);
                foreach (float yaw in new[] { 0f, 0.7f, 1.6f })
                {
                    MatrixFrame body = new MatrixFrame(Mat3.Identity, new Vec3(500f, 800f, 3f));
                    body.rotation.RotateAboutUp(yaw);
                    MatrixFrame recentre = new MatrixFrame(Mat3.Identity, new Vec3(0.2f, -0.1f, -1.7f));
                    recentre.rotation.RotateAboutUp(-0.4f);
                    Vec3 head = new Vec3(0.7f, -0.5f, 1.8f);
                    Vec3 raw = recentre.TransformToParent(head);
                    Vec3 bounded = mounted(raw, true);
                    MatrixFrame anchor = body.TransformToParent(recentre);
                    anchor.origin += body.rotation.TransformToParent(bounded - raw);
                    Expect("the common anchor puts the camera on the bounded rider offset after turning",
                        anchor.TransformToParent(head), body.TransformToParent(bounded));
                    Vec3 leftEye = anchor.TransformToParent(head + new Vec3(-0.032f, 0f, 0f));
                    Vec3 rightEye = anchor.TransformToParent(head + new Vec3(0.032f, 0f, 0f));
                    Approx("the mounted limit preserves stereo eye spacing", (rightEye - leftEye).Length, 0.064f);
                    Vec3 handOffset = new Vec3(-0.2f, 0.25f, -0.4f);
                    Expect("hands retain their physical offset from the limited camera",
                        anchor.TransformToParent(head + handOffset) - anchor.TransformToParent(head), anchor.rotation.TransformToParent(handOffset));
                }

                Section("mounted limit preserves the unlimited spawn position and neck pivot");
                MethodInfo compute = typeof(VrCameraDriver).GetMethod("ComputeRecentre", BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo levelEye = typeof(VrCameraDriver).GetMethod("LevelEye", BindingFlags.NonPublic | BindingFlags.Static);
                Func<MatrixFrame, Vec3> level = head => (Vec3)levelEye.Invoke(null, new object[] { head });
                foreach (float yaw in new[] { -0.8f, 0.7f })
                foreach (float pitch in new[] { -1f, 0f, 0.5f })
                {
                    MatrixFrame head = new MatrixFrame(Compose(yaw, pitch), new Vec3(0.4f, -0.3f, 1.65f));
                    MatrixFrame recentre = (MatrixFrame)compute.Invoke(null, new object[] { head, 1.8f, null, null });
                    Func<MatrixFrame, Vec3> swing = pose => recentre.rotation.TransformToParent(pose.origin - level(pose));
                    Vec3 raw = recentre.TransformToParent(head).origin;
                    MatrixFrame turned = head;
                    turned.rotation = Compose(yaw + 0.5f, pitch - 0.2f);
                    turned.origin += level(head) - level(turned);
                    Vec3 turnedRaw = recentre.TransformToParent(turned).origin;
                    foreach (bool enabled in new[] { false, true })
                    {
                        limited.SetValue(null, enabled);
                        haveNeutral.SetValue(null, false);
                        Vec3 centered = (Vec3)offset.Invoke(null, new object[] { raw, swing(head), true });
                        Expect("mounted spawn keeps the same height and position with the limit on or off", centered, raw);
                        Vec3 looking = (Vec3)offset.Invoke(null, new object[] { turnedRaw, swing(turned), true });
                        Expect("looking down or turning about the neck retains the unlimited eye position", looking, turnedRaw);
                        Vec3 lean = new Vec3(1f, 1f, -1f);
                        Vec3 leaned = (Vec3)offset.Invoke(null, new object[] { turnedRaw + lean, swing(turned), true });
                        Expect("physical leaning is bounded relative to the correct mounted stance",
                            leaned, turnedRaw + (enabled ? new Vec3(limit, diagonal, -diagonal) : lean));
                        limited.SetValue(null, !enabled);
                        Vec3 toggled = (Vec3)offset.Invoke(null, new object[] { turnedRaw, swing(turned), true });
                        Expect("switching the limit at the neutral stance cannot shift the camera", toggled, turnedRaw);
                    }
                }
            }
            finally
            {
                limited.SetValue(null, saved);
                neutral.SetValue(null, savedNeutral);
                haveNeutral.SetValue(null, savedHaveNeutral);
            }
        }

        private static void AdaptiveArmLength()
        {
            Section("adaptive arm length by hand height");
            MethodInfo adaptive = typeof(VrArmIk).GetMethod("AdaptiveArmFactor", BindingFlags.NonPublic | BindingFlags.Static);
            foreach (float reach in new[] { 0.45f, 0.557f, 0.7f })
            {
                Vec3 shoulder = new Vec3(0.186f, 0f, 1.414f);
                Func<float, float> factor = height => (float)adaptive.Invoke(null,
                    new object[] { shoulder, shoulder + new Vec3(-0.2f, 0.3f, height * reach), reach });
                Approx("hands near the waist shorten the base arm by 10 percent", factor(-0.8f), 0.9f);
                Approx("hands raised above the shoulders reach 103 percent", factor(0.8f), 1.03f);
                Approx("hands below the lowest level stay at 90 percent", factor(-1.2f), 0.9f);
                Approx("hands above the highest level stay at 103 percent", factor(1.2f), 1.03f);
                for (int level = 0; level <= 13; level++)
                {
                    float height = -0.8f + level * (1.6f / 13f);
                    float expected = 0.9f + level * 0.01f;
                    Approx("equally spaced hand height selects arm level " + (90 + level), factor(height), expected);
                    Approx("each level holds across a short height range", factor(height + 0.02f), expected);
                    if (level < 13)
                        Approx("each transition blends halfway between adjacent 1 percent levels",
                            factor(height + 0.8f / 13f), expected + 0.005f);
                }
                Check("arm length keeps increasing above chest height instead of reaching its maximum early",
                    factor(-0.2f) < factor(0f) && factor(0f) < factor(0.4f) && factor(0.4f) < factor(0.8f));
                try
                {
                    VrArmIk.DynamicLength = false;
                    foreach (float height in new[] { -1.2f, -0.8f, -0.2f, 0f, 0.4f, 0.8f, 1.2f })
                        Approx("disabling dynamic arm length keeps the base length at every height", factor(height), 1f);
                }
                finally { VrArmIk.DynamicLength = true; }
                float last = factor(-1f), largest = 0f;
                bool monotonic = true;
                for (int step = 1; step <= 2000; step++)
                {
                    float now = factor(-1f + step * 0.001f);
                    monotonic &= now >= last - 1e-6f && now >= 0.9f && now <= 1.030001f;
                    largest = Math.Max(largest, Math.Abs(now - last));
                    last = now;
                }
                Check("hand-height transitions are continuous and stay inside the 90-103 percent range",
                    monotonic && largest < 0.00025f);
            }
        }

        private static void HeadCameraAdjustment()
        {
            Section("independent camera placement on foot and mounted");
            MethodInfo offset = typeof(VrCameraDriver).GetMethod("HeadCameraOffset", BindingFlags.NonPublic | BindingFlags.Static);
            float footUp = VrCameraDriver.HeadOffsetUp, footForward = VrCameraDriver.HeadOffsetForward;
            float mountUp = VrCameraDriver.HeadOffsetMountedUp, mountForward = VrCameraDriver.HeadOffsetMountedForward;
            try
            {
                foreach (float yaw in new[] { -1.2f, 0f, 1.2f })
                {
                    Mat3 heading = Mat3.Identity;
                    heading.RotateAboutUp(yaw);
                    Func<bool, Vec3> selected = mounted => (Vec3)offset.Invoke(null, new object[] { heading, mounted });
                    VrCameraDriver.HeadOffsetUp = 0.08f;
                    VrCameraDriver.HeadOffsetForward = 0.12f;
                    VrCameraDriver.HeadOffsetMountedUp = 0.02f;
                    VrCameraDriver.HeadOffsetMountedForward = -0.1f;
                    Vec3 foot = selected(false), mount = selected(true);
                    Check("mounted camera uses its own height and backward adjustment without adding the on-foot offset",
                        (mount - heading.TransformToParent(new Vec3(0f, -0.1f, 0.02f))).Length < 1e-5f);
                    VrCameraDriver.HeadOffsetForward = -0.3f;
                    VrCameraDriver.HeadOffsetUp = -0.3f;
                    Check("changing on-foot camera placement leaves the mounted camera unchanged", (selected(true) - mount).Length < 1e-5f);
                    VrCameraDriver.HeadOffsetForward = 0.12f;
                    VrCameraDriver.HeadOffsetUp = 0.08f;
                    VrCameraDriver.HeadOffsetMountedForward = 0.3f;
                    VrCameraDriver.HeadOffsetMountedUp = 0.3f;
                    Check("changing mounted camera placement leaves the on-foot camera unchanged", (selected(false) - foot).Length < 1e-5f);
                    Check("the mounted slider can move the camera forward along the body heading",
                        (selected(true) - heading.TransformToParent(new Vec3(0f, 0.3f, 0.3f))).Length < 1e-5f);
                }
            }
            finally
            {
                VrCameraDriver.HeadOffsetUp = footUp;
                VrCameraDriver.HeadOffsetForward = footForward;
                VrCameraDriver.HeadOffsetMountedUp = mountUp;
                VrCameraDriver.HeadOffsetMountedForward = mountForward;
            }
        }

        private static void HeadDrivenBody()
        {
            Section("head-driven body and planted feet (TEST 352/354)");

            const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Static;
            Type body = typeof(VrMelee).Assembly.GetType("BannerlordVR.VR.VrHeadBody");
            MethodInfo bendM = body?.GetMethod("Bend", Priv);
            MethodInfo stepPart = body?.GetMethod("StepPart", Priv);
            MethodInfo stepArc = body?.GetMethod("StepArc", Priv);
            MethodInfo stepDue = body?.GetMethod("StepDue", Priv);
            MethodInfo reachable = body?.GetMethod("Reachable", Priv);
            if (bendM == null || stepPart == null || stepArc == null || stepDue == null || reachable == null)
            {
                Fail("VrHeadBody.Bend/StepPart/StepArc/StepDue/Reachable not found via reflection");
                return;
            }

            // TEST 352b: a head above the body's reach lowers the chest; it never
            // tips the trunk back toward the unreachable point.
            Vec3 high = new Vec3(0f, -0.08f, 0.60f);
            Vec3 got = (Vec3)reachable.Invoke(null, new object[] { Vec3.Zero, high, 0.45f });
            Report(Near(got.y, -0.08f) && Near(got.Length, 0.45f) && got.z > 0.43f,
                   "out of reach upward: lowered to the spine's length, the 8 cm back kept (not tipped to 0.60 m away)");
            Vec3 near = new Vec3(0.1f, 0.1f, 0.3f);
            Report(((Vec3)reachable.Invoke(null, new object[] { Vec3.Zero, near, 0.45f }) - near).Length < 1e-6f,
                   "a reachable chest is left exactly where it is");

            // TEST 352c: the eye's move from standing = a bend about the hips plus
            // a crouch. The standing eye is 0.12 m ahead of the hips, 0.75 m up.
            Vec3 eyeFromHips = new Vec3(0f, 0.12f, 0.75f);
            Func<Vec3, float[]> bend = off =>
            {
                object[] args = { eyeFromHips, off, 0.65f, 0f, 0f, 0f, Vec3.Zero, 0f, 0f };
                bendM.Invoke(null, args);
                return new[] { (float)args[5] * 57.29578f, (float)args[7] };
            };
            Func<double, Vec3> hinged = deg =>
            {
                double r = deg * Math.PI / 180.0;
                return new Vec3(0f, (float)(0.12 * Math.Cos(r) + 0.75 * Math.Sin(r)),
                                (float)(-0.12 * Math.Sin(r) + 0.75 * Math.Cos(r))) - eyeFromHips;
            };

            float[] still = bend(Vec3.Zero);
            Report(Near(still[0], 0f) && Near(still[1], 0f), "standing: no bend, no crouch");

            float[] squat = bend(new Vec3(0f, 0f, -0.30f));
            Report(Near(squat[0], 0f) && Near(squat[1], 0.30f), "straight down 0.30 m: the hips drop 0.30 m, the trunk stays upright");

            float[] bow = bend(hinged(40.0));
            Report(Math.Abs(bow[0] - 40f) < 0.05f && bow[1] < 1e-3f, "a 40 deg bow about the hips: 40 deg of bend, no crouch");

            float[] both = bend(hinged(40.0) + new Vec3(0f, 0f, -0.20f));
            Report(Math.Abs(both[0] - 40f) < 0.05f && Math.Abs(both[1] - 0.20f) < 1e-3f,
                   "bow and squat together: the bend and the crouch both come out");

            float[] deep = bend(new Vec3(0f, 0f, -2f));
            Report(Near(deep[1], 0.65f), "the crouch is capped (body_head_pelvis_clamp)");

            Func<Vec3, float> step = off => ((Vec3)stepPart.Invoke(null, new object[] { eyeFromHips, off, 0f })).Length;
            Report(Math.Abs(step(new Vec3(0f, 0.20f, 0f)) - 0.20f) < 1e-3f,
                   "a level head moving 0.20 m forward is a 0.20 m step (no bend moves a head forward without lowering it)");
            Report(step(hinged(40.0)) < 2e-3f && step(hinged(40.0) + new Vec3(0f, 0f, -0.2f)) < 2e-3f,
                   "a bow (with or without a squat) is no step: the feet stay");
            Report(step(Vec3.Zero) < 1e-6f, "standing still is no step");

            // TEST 352f: leaning back stops early (body_back_bend_deg 5), so a real
            // step back moves the body back instead of arching the chest.
            Report(step(new Vec3(0f, -0.20f, 0f)) > 0.10f,
                   "a 0.20 m step back is mostly a step, not a lean back (" + step(new Vec3(0f, -0.20f, 0f)).ToString("F3") + " m)");
            float[] back = bend(new Vec3(0f, -0.20f, 0f));
            Report(back[0] <= 5.01f, "leaning back is capped at body_back_bend_deg, 5 or less (" + back[0].ToString("F1") + " deg)");

            foreach (float move in new[] { -0.003f, -0.001f, -0.0005f, 0.0005f, 0.001f, 0.003f })
            {
                Vec3 offset = new Vec3(0f, move, 0f);
                Check("a " + (move * 1000f).ToString("F1") + " mm head move starts a bend or body shift immediately",
                    step(offset) > 1e-5f || bend(offset)[0] > 1e-4f);
            }

            Vec3 from = new Vec3(0.1f, 0.2f, 0f), to = new Vec3(0.3f, 0.5f, 0.02f);
            Func<float, Vec3> arc = t => (Vec3)stepArc.Invoke(null, new object[] { from, to, t, 0.08f });
            Report((arc(0f) - from).Length < 1e-5f && (arc(1f) - to).Length < 1e-5f,
                   "a step starts on the planted spot and lands exactly on the new one");
            Report(Near(arc(0.5f).z, (from.z + to.z) * 0.5f + 0.08f), "mid-step the foot is lifted by foot_step_lift_m");

            Func<float, float, float, bool> due = (drift, turn, stretch) =>
                (bool)stepDue.Invoke(null, new object[] { drift, turn, stretch, 0.22f, (float)(Math.PI / 4.0) });
            Report(!due(0.10f, 0.2f, 0.9f), "a small drift and turn keep the foot planted");
            Report(due(0.25f, 0f, 0.9f) && due(0f, 0.9f, 0.9f) && due(0f, 0f, 1.05f),
                   "drift past 0.22 m, a turn past 45 deg, or an over-stretched leg each take a step");
        }

        /// <summary>TEST 381-383: soft reach on every two-bone solve, the crouch
        /// dead-band, the hips sitting back, and the lean-back cap where the spine
        /// is aimed. All pure, reached by reflection where private.</summary>
        private static void SmoothBody()
        {
            Section("smooth body: soft reach, crouch dead-band, hips back, lean cap (TEST 381-383)");

            const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Static;
            Type body = typeof(VrMelee).Assembly.GetType("BannerlordVR.VR.VrHeadBody");
            Type arm = typeof(VrArmIk);
            MethodInfo soft = arm.GetMethod("SoftReach", Priv);
            MethodInfo deadM = body?.GetMethod("DeadBand", Priv);
            MethodInfo capM = body?.GetMethod("CapLean", Priv);
            MethodInfo bendM = body?.GetMethod("Bend", Priv);
            MethodInfo stepM = body?.GetMethod("StepPart", Priv);
            if (soft == null || deadM == null || capM == null || bendM == null || stepM == null)
            {
                Fail("SoftReach/DeadBand/CapLean/Bend/StepPart not found via reflection");
                return;
            }

            // 381: soft reach.
            Func<float, float> sr = d => (float)soft.Invoke(null, new object[] { d, 0.9f, 0.05f });
            float start = 0.9f * 0.95f;
            Report(Near(sr(0.5f), 0.5f) && Near(sr(start), start), "soft reach: untouched below reach x (1 - ik_soft)");
            Report(sr(0.9f) < 0.9f && sr(9f) <= 0.9f && sr(9f) > sr(0.9f), "soft reach: short of full stretch at full stretch, never past it, still rising");
            float slope = (sr(start + 1e-3f) - sr(start - 1e-3f)) / 2e-3f;
            Report(Math.Abs(slope - 1f) < 0.02f, "soft reach: no kink at the seam (slope " + slope.ToString("F3") + ")");
            Report(Near((float)soft.Invoke(null, new object[] { 1.2f, 0.9f, 0f }), 1.2f), "ik_soft 0 is the old straight reach");

            // The point of it: a millimetre of target noise at full stretch.
            Vec3 sh = Vec3.Zero, pole = new Vec3(0f, 1f, 0f);
            Func<float, float, Vec3> knee = (d, k) =>
            {
                VrArmIk.SolveElbowWithBend(sh, new Vec3(0f, 0f, -d), pole, 0.45f, 0.45f, out Vec3 e, out _, out _, k);
                return e;
            };
            float hard = (knee(0.899f, 0f) - knee(0.898f, 0f)).Length * 1000f;
            float eased = (knee(0.899f, 0.05f) - knee(0.898f, 0.05f)).Length * 1000f;
            Report(hard > 5f && eased < 2f,
                   "1 mm of noise at full stretch moves the knee " + hard.ToString("F1") + " mm hard, "
                   + eased.ToString("F2") + " mm soft");

            // 382: crouch dead-band.
            Func<float, float> db = x => (float)deadM.Invoke(null, new object[] { x, 0.015f });
            float dbSlope = (db(0.015f + 1e-4f) - db(0.015f - 1e-4f)) / 2e-4f;
            Report(db(-0.1f) == 0f && db(0.002f) < 2e-4f && Near(db(0.015f), 0.0075f) && Near(db(0.3f), 0.2925f),
                   "crouch dead-band: 2 mm of head drop is a 0.13 mm crouch, 0.30 m is 0.2925 m");
            Report(Math.Abs(dbSlope - 1f) < 0.01f, "crouch dead-band: no kink where it ends");

            // 383: the hips sit back, and Bend and StepPart agree on the rest.
            Vec3 v = new Vec3(0f, 0.12f, 0.75f);
            Func<Vec3, float, float[]> bend = (off, cap) =>
            {
                object[] args = { v, off, 0.65f, 0f, cap, 0f, Vec3.Zero, 0f, 0f };
                bendM.Invoke(null, args);
                return new[] { (float)args[5], (float)args[8] };
            };
            Func<Vec3, float, float> step = (off, cap) => ((Vec3)stepM.Invoke(null, new object[] { v, off, cap })).Length;
            bool agree = true;
            string seen = "";
            foreach (float back in new[] { 0.03f, 0.06f, 0.10f, 0.20f, 0.35f })
            {
                Vec3 off = new Vec3(0f, -back, 0f);
                float slide = bend(off, 0.08f)[1];
                float left = step(off, 0f) - slide - step(off, 0.08f);
                agree &= Math.Abs(left) < 1e-3f && slide <= 0.08f + 1e-5f;
                seen += " " + back.ToString("F2") + ":" + slide.ToString("F3") + "/" + step(off, 0.08f).ToString("F3");
            }
            Report(agree, "a move back: the capped bend, then the hips (<= 0.08 m), then a step - Bend and StepPart agree (back:slide/step" + seen + ")");
            Report(step(new Vec3(0f, -0.05f, 0f), 0.08f) < 1e-4f, "a 5 cm lean back is no step at all: the hips take it");
            Report(bend(new Vec3(0f, 0.20f, 0f), 0.08f)[1] == 0f && bend(new Vec3(0.20f, 0f, 0f), 0.08f)[1] == 0f,
                   "forward or sideways moves never slide the hips");

            // 383: the spine is never aimed back past the cap.
            float cap3 = 3f * (float)(Math.PI / 180.0);
            Func<Vec3, Vec3> capped = c => (Vec3)capM.Invoke(null, new object[] { Vec3.Zero, c, cap3 });
            Vec3 lean = new Vec3(0.02f, -0.45f * (float)Math.Sin(0.2), 0.45f * (float)Math.Cos(0.2));
            Vec3 got = capped(lean);
            float tilt = (float)Math.Atan2(-got.y, got.z);
            Report(Math.Abs(tilt - cap3) < 1e-4f && Near(got.Length, lean.Length) && Near(got.x, lean.x),
                   "a chest 11.5 deg behind the hips is aimed 3 deg back, same length, same side");
            Vec3 fwd = new Vec3(0f, 0.2f, 0.4f), up = new Vec3(0f, -0.01f, 0.45f);
            Report((capped(fwd) - fwd).Length < 1e-6f && (capped(up) - up).Length < 1e-6f,
                   "a forward chest, or one within the cap, is left exactly where it is");
        }

        /// <summary>Models the native skeleton's quaternion-only bone writes.</summary>
        private sealed class ArmSkeleton : System.Runtime.Remoting.Proxies.RealProxy
        {
            internal readonly MatrixFrame[] Rest = new MatrixFrame[6];
            internal readonly MatrixFrame[] Live = new MatrixFrame[6];
            internal readonly MatrixFrame[] Local = new MatrixFrame[6];
            internal bool HasClavicle;
            internal MatrixFrame EntityWorld = MatrixFrame.Identity;

            internal ArmSkeleton(Type contract) : base(contract) { }

            internal void Animate()
            {
                Array.Copy(Rest, Live, Rest.Length);
                for (int i = 0; i < Local.Length; i++)
                    Local[i] = i == 5 || (i == 0 && !HasClavicle) ? Rest[i]
                        : Rest[i == 0 ? 5 : i - 1].TransformToLocalNonOrthogonal(Rest[i]);
            }

            public override System.Runtime.Remoting.Messaging.IMessage Invoke(System.Runtime.Remoting.Messaging.IMessage message)
            {
                var call = (System.Runtime.Remoting.Messaging.IMethodCallMessage)message;
                object result = null;
                object[] args = call.Args;
                switch (call.MethodName)
                {
                    case "GetClassTypeDefinitionCount": result = 0; break;
                    case "GetGlobalFrame": args[1] = EntityWorld; break;
                    case "GetParentBoneIndex":
                        int bone = (sbyte)args[1];
                        result = (sbyte)(bone == 5 ? -1 : bone == 0 && HasClavicle ? 5 : bone - 1);
                        break;
                    case "GetBoneCount": result = (sbyte)Rest.Length; break; // NativeGuard bounds every bone read by it
                    case "GetBoneEntitialFrameWithIndex": args[2] = Live[(sbyte)args[1]]; break;
                    case "GetBoneEntitialRestFrame": args[3] = Rest[(sbyte)args[1]]; break;
                    case "SetBoneLocalFrame":
                        MatrixFrame local = (MatrixFrame)args[2];
                        // Installed 1.4.8: native +0x5215E0 stores position and the
                        // quaternion from +0x73A7A0, with no scale removal.
                        local.rotation = local.rotation.ToQuaternion().ToMat3();
                        Local[(sbyte)args[1]] = local;
                        break;
                    case "UpdateEntitialFramesFromLocalFrames":
                        Live[5] = Local[5];
                        for (int i = 0; i < 5; i++)
                            Live[i] = i == 0 && !HasClavicle ? Local[i]
                                : Live[i == 0 ? 5 : i - 1].TransformToParent(Local[i]);
                        break;
                    default: throw new NotSupportedException(call.MethodName);
                }
                return new System.Runtime.Remoting.Messaging.ReturnMessage(result, args, args.Length, call.LogicalCallContext, call);
            }
        }

        private static void ArmLengthNativeFrames()
        {
            Section("arm length through native quaternion storage");
            const BindingFlags Flags = BindingFlags.NonPublic | BindingFlags.Static;
            Type engine = typeof(Skeleton).Assembly.GetType("TaleWorlds.Engine.EngineApplicationInterface", true);
            FieldInfo native = engine.GetField("ISkeleton", Flags);
            object original = native.GetValue(null);
            Type library = typeof(TaleWorlds.DotNet.NativeObject).Assembly.GetType("TaleWorlds.DotNet.LibraryApplicationInterface", true);
            FieldInfo managed = library.GetField("IManaged", Flags);
            object originalManaged = managed.GetValue(null);
            float savedScale = VrArmIk.ArmScale;
            float[] appliedRoll = (float[])typeof(VrArmIk).GetField("_appliedRoll", Flags).GetValue(null);
            Vec3[] upperHinge = (Vec3[])typeof(VrArmIk).GetField("_hingeUpper", Flags).GetValue(null);
            Vec3[] foreHinge = (Vec3[])typeof(VrArmIk).GetField("_hingeFore", Flags).GetValue(null);
            MethodInfo adaptive = typeof(VrArmIk).GetMethod("AdaptiveArmFactor", Flags);
            Func<Vec3, Vec3, float, float> armFactor = (shoulder, grip, reach) =>
                (float)adaptive.Invoke(null, new object[] { shoulder, grip, reach });
            long[] ticks = (long[])typeof(VrArmIk).GetField("_lastTick", Flags).GetValue(null);
            var rig = new ArmSkeleton(native.FieldType);
            managed.SetValue(null, new ArmSkeleton(managed.FieldType).GetTransparentProxy());
            native.SetValue(null, rig.GetTransparentProxy());
            try
            {
                var skeleton = (Skeleton)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(Skeleton));
                GC.SuppressFinalize(skeleton);

                // NativeGuard: an index past the engine's bone count never reaches the
                // engine (the fake would throw IndexOutOfRange; the real one crashes).
                MethodInfo safeFrame = typeof(VrArmIk).Assembly.GetType("BannerlordVR.NativeGuard", true)
                    .GetMethod("SafeGetBoneEntitialFrameWithIndex", Flags, null,
                        new[] { typeof(Skeleton), typeof(sbyte), typeof(string), typeof(int) }, null);
                rig.Live[5] = new MatrixFrame(Mat3.Identity, new Vec3(1f, 2f, 3f));
                Check("native guard refuses a bone past the count",
                    ((MatrixFrame)safeFrame.Invoke(null, new object[] { skeleton, (sbyte)6, "t.cs", 1 })).origin.Length < 1e-6f
                    && ((MatrixFrame)safeFrame.Invoke(null, new object[] { skeleton, (sbyte)-1, "t.cs", 2 })).origin.Length < 1e-6f);
                Check("native guard passes a bone inside the count",
                    ((MatrixFrame)safeFrame.Invoke(null, new object[] { skeleton, (sbyte)5, "t.cs", 3 })).origin.z == 3f);

                foreach (bool left in new[] { false, true })
                {
                    rig.HasClavicle = false;
                    float sign = left ? -1f : 1f;
                    Vec3 shoulder = new Vec3(sign * 0.186f, 0f, 1.414f);
                    Vec3 upperDir = new Vec3(sign * 0.883f, 0f, -0.469f).NormalizedCopy();
                    Vec3 foreDir = new Vec3(sign * 0.836f, 0f, -0.549f).NormalizedCopy();
                    Vec3 elbow = shoulder + upperDir * 0.289f;
                    Vec3 wrist = elbow + foreDir * 0.268f;
                    MethodInfo aim = typeof(VrArmIk).GetMethod("Aim", Flags);
                    Mat3 Upper = (Mat3)aim.Invoke(null, new object[] { Mat3.Identity, new Vec3(1f, 0f, 0f), upperDir });
                    Mat3 Fore = (Mat3)aim.Invoke(null, new object[] { Mat3.Identity, new Vec3(1f, 0f, 0f), foreDir });
                    // Both live arms use local +X along the bones, with different
                    // hand/helper bind rotations. Identity frames hid the skin collapse.
                    Upper = RotAbout(Upper, upperDir, 2.9f);
                    Fore = RotAbout(Fore, foreDir, 3.13f);
                    rig.Rest[0] = new MatrixFrame(Upper, shoulder);
                    rig.Rest[1] = new MatrixFrame(RotAbout(Upper, upperDir, 0.4f), shoulder + upperDir * 0.10f);
                    rig.Rest[2] = new MatrixFrame(Fore, elbow);
                    rig.Rest[3] = new MatrixFrame(RotAbout(Fore, foreDir, 0.15f), elbow + foreDir * 0.131f);
                    Mat3 handBind = Fore.TransformToParent(RotAbout(Mat3.Identity, new Vec3(0f, 0f, 1f), 1.4f));
                    rig.Rest[4] = new MatrixFrame(handBind, wrist);
                    Vec3 foreInHand = handBind.TransformToLocal(foreDir);
                    var chain = new VrArmChain
                    {
                        Valid = true, IsLeft = left, Upper = 0, UpperTwist = 1, Fore = 2, ForeTwist = 3, Hand = 4,
                        UpperLen = 0.289f, ForeLen = 0.268f, UpperAxis = new Vec3(1f, 0f, 0f),
                        ForeAxis = new Vec3(1f, 0f, 0f), ForeTwistFrac = 0.131f / 0.268f,
                        UpperTwistFrac = 0.10f / 0.289f,
                        ItemLocal = new Vec3(0.08f, 0.02f, 0f)
                    };
                    for (int level = 0; level <= 13; level++)
                    {
                        float height = -0.8f + level * (1.6f / 13f);
                        VrArmIk.Reset();
                        VrArmIk.ArmScale = 1f;
                        rig.Animate();
                        MatrixFrame adaptiveTarget = new MatrixFrame(handBind,
                            shoulder + new Vec3(sign * 0.1f, 0.3f, height * chain.Reach));
                        bool adaptiveSolved = VrArmIk.Solve(skeleton, chain, adaptiveTarget);
                        skeleton.UpdateEntitialFramesFromLocalFrames();
                        float expected = 0.9f + level * 0.01f;
                        Check((left ? "left" : "right") + " arm writes the requested " + expected.ToString("P0") + " bone lengths through native storage",
                            adaptiveSolved
                            && Math.Abs((rig.Live[2].origin - rig.Live[0].origin).Length - chain.UpperLen * expected) < 1e-4f
                            && Math.Abs((rig.Live[4].origin - rig.Live[2].origin).Length - chain.ForeLen * expected) < 1e-4f);
                    }
                    try
                    {
                        VrArmIk.DynamicLength = false;
                        foreach (float height in new[] { -0.8f, 0f, 0.8f })
                        {
                            VrArmIk.Reset();
                            rig.Animate();
                            MatrixFrame fixedTarget = new MatrixFrame(handBind,
                                shoulder + new Vec3(sign * 0.1f, 0.3f, height * chain.Reach));
                            bool fixedSolved = VrArmIk.Solve(skeleton, chain, fixedTarget);
                            skeleton.UpdateEntitialFramesFromLocalFrames();
                            Check("dynamic toggle off writes fixed upper-arm and forearm lengths through native storage",
                                fixedSolved && Math.Abs((rig.Live[2].origin - rig.Live[0].origin).Length - chain.UpperLen) < 1e-4f
                                && Math.Abs((rig.Live[4].origin - rig.Live[2].origin).Length - chain.ForeLen) < 1e-4f);
                        }
                    }
                    finally { VrArmIk.DynamicLength = true; }
                    foreach (float scale in new[] { 0.8f, 0.99f, 1f, 1.01f, 1.05f, 1.3f })
                    {
                        VrArmIk.Reset();
                        VrArmIk.ArmScale = scale;
                        float worst = 0f, worstRotation = 0f, requestedRotationError = 0f, worstSpacing = 0f;
                        float skinRadius = 1f;
                        float upperSkinRadius = 1f, bicepsRollError = 0f, forearmRollError = 0f;
                        float lengthError = 0f, elbowBend = 0f, rollStep = 0f;
                        Mat3 previousFore = Mat3.Identity;
                        bool reachableTracks = true;
                        bool solved = true;
                        bool lengthMatches = false;
                        for (int frame = 0; frame < 1080; frame++)
                        {
                            int sample = frame % 360, scenario = frame / 360;
                            if (sample == 0)
                                VrArmIk.Reset();
                            rig.Animate();
                            float angle = sample * (float)Math.PI / 180f;
                            rig.Live[3].rotation = RotAbout(rig.Rest[3].rotation, foreDir, 0.3f * (float)Math.Sin(angle));
                            Mat3 rotation = Mat3.Identity;
                            rotation.RotateAboutAnArbitraryVector(new Vec3(0.3f, 0.5f, 0.8f).NormalizedCopy(), angle);
                            var target = new MatrixFrame(rotation, shoulder + new Vec3(
                                sign * 0.16f * (float)Math.Cos(angle), 0.40f + 0.10f * (float)Math.Sin(angle),
                                0.20f * (float)Math.Cos(angle)));
                            if (scenario > 0)
                            {
                                Vec3 axis = new Vec3(0f, 1f, -0.15f).NormalizedCopy();
                                rotation = (Mat3)aim.Invoke(null, new object[] { handBind, foreInHand, axis });
                                if (scenario == 1)
                                    rotation = RotAbout(rotation, axis, angle * 2f);
                                float reach = (chain.UpperLen + chain.ForeLen) * scale;
                                float distance = scenario == 1 ? reach * 0.9f : reach * 1.25f * (float)Math.Abs(Math.Sin(angle));
                                target = new MatrixFrame(rotation, shoulder + axis * distance + rotation.TransformToParent(chain.ItemLocal));
                            }
                            MatrixFrame requested = target;
                            float effectiveScale = scale * armFactor(shoulder, requested.origin, chain.Reach);
                            ticks[left ? 1 : 0] = Stopwatch.GetTimestamp() - Stopwatch.Frequency / 90;
                            solved &= VrArmIk.Solve(skeleton, chain, target);
                            skeleton.UpdateEntitialFramesFromLocalFrames();
                            Vec3 grip = rig.Live[4].TransformToParent(chain.ItemLocal);
                            worst = Math.Max(worst, (grip - target.origin).Length);
                            worstRotation = Math.Max(worstRotation, Math.Max((rig.Live[4].rotation.s - target.rotation.s).Length,
                                Math.Max((rig.Live[4].rotation.f - target.rotation.f).Length, (rig.Live[4].rotation.u - target.rotation.u).Length)));
                            requestedRotationError = Math.Max(requestedRotationError, Math.Max((rig.Live[4].rotation.s - requested.rotation.s).Length,
                                Math.Max((rig.Live[4].rotation.f - requested.rotation.f).Length, (rig.Live[4].rotation.u - requested.rotation.u).Length)));
                            if (scenario == 1 && sample == 0)
                                reachableTracks = (target.origin - requested.origin).Length < 1e-4f
                                    && (target.rotation.s - requested.rotation.s).Length < 1e-4f
                                    && (target.rotation.f - requested.rotation.f).Length < 1e-4f;
                            Vec3 liveUpper = rig.Live[2].origin - rig.Live[0].origin;
                            Vec3 liveFore = rig.Live[4].origin - rig.Live[2].origin;
                            lengthError = Math.Max(lengthError, Math.Max(Math.Abs(liveUpper.Length - chain.UpperLen * effectiveScale),
                                Math.Abs(liveFore.Length - chain.ForeLen * effectiveScale)));
                            elbowBend = Math.Max(elbowBend, (float)Math.Acos(Math.Max(-1f, Math.Min(1f,
                                Vec3.DotProduct(liveUpper.NormalizedCopy(), liveFore.NormalizedCopy())))));
                            if (scenario == 1 && Math.Abs(appliedRoll[left ? 1 : 0]) <= (float)Math.PI / 2f)
                            {
                                Vec3 hingeNormal = Vec3.CrossProduct(liveUpper, liveFore).NormalizedCopy();
                                Vec3 bicepsHinge = VrArmBend.Perp(rig.Live[0].rotation.TransformToParent(upperHinge[left ? 1 : 0]),
                                    liveUpper.NormalizedCopy());
                                float measuredRoll = (float)Math.Atan2(Vec3.DotProduct(liveUpper.NormalizedCopy(),
                                    Vec3.CrossProduct(hingeNormal, bicepsHinge)), Vec3.DotProduct(hingeNormal, bicepsHinge));
                                float error = measuredRoll - 0.2f * appliedRoll[left ? 1 : 0];
                                bicepsRollError = Math.Max(bicepsRollError, Math.Abs((float)Math.Atan2(Math.Sin(error), Math.Cos(error))));
                                Vec3 forearmHinge = VrArmBend.Perp(rig.Live[2].rotation.TransformToParent(foreHinge[left ? 1 : 0]),
                                    liveFore.NormalizedCopy());
                                float measuredForeRoll = (float)Math.Atan2(Vec3.DotProduct(liveFore.NormalizedCopy(),
                                    Vec3.CrossProduct(hingeNormal, forearmHinge)), Vec3.DotProduct(hingeNormal, forearmHinge));
                                float foreError = measuredForeRoll - 0.75f * appliedRoll[left ? 1 : 0];
                                forearmRollError = Math.Max(forearmRollError, Math.Abs((float)Math.Atan2(Math.Sin(foreError), Math.Cos(foreError))));
                            }
                            if (scenario == 1 && sample > 0)
                            {
                                Mat3 now = rig.Live[2].rotation;
                                float trace = Vec3.DotProduct(now.s, previousFore.s) + Vec3.DotProduct(now.f, previousFore.f)
                                    + Vec3.DotProduct(now.u, previousFore.u);
                                rollStep = Math.Max(rollStep, (float)Math.Acos(Math.Max(-1f, Math.Min(1f, (trace - 1f) * 0.5f))));
                            }
                            previousFore = rig.Live[2].rotation;
                            for (int radial = 0; radial < 16; radial++)
                            {
                                float theta = radial * (float)Math.PI / 8f;
                                Vec3 bindRadius = Fore.f * (float)Math.Cos(theta) + Fore.u * (float)Math.Sin(theta);
                                Vec3 atFore = rig.Live[2].rotation.TransformToParent(Fore.TransformToLocal(bindRadius));
                                Vec3 atHelper = rig.Live[3].rotation.TransformToParent(rig.Rest[3].rotation.TransformToLocal(bindRadius));
                                skinRadius = Math.Min(skinRadius, ((atFore + atHelper) * 0.5f).Length);
                                Vec3 upperRadius = Upper.f * (float)Math.Cos(theta) + Upper.u * (float)Math.Sin(theta);
                                Vec3 atUpper = rig.Live[0].rotation.TransformToParent(Upper.TransformToLocal(upperRadius));
                                Vec3 atUpperHelper = rig.Live[1].rotation.TransformToParent(rig.Rest[1].rotation.TransformToLocal(upperRadius));
                                upperSkinRadius = Math.Min(upperSkinRadius, ((atUpper + atUpperHelper) * 0.5f).Length);
                            }
                            float upperFraction = (rig.Live[1].origin - rig.Live[0].origin).Length / (rig.Live[2].origin - rig.Live[0].origin).Length;
                            float foreFraction = (rig.Live[3].origin - rig.Live[2].origin).Length / (rig.Live[4].origin - rig.Live[2].origin).Length;
                            worstSpacing = Math.Max(worstSpacing, Math.Max(Math.Abs(upperFraction - chain.UpperTwistFrac),
                                Math.Abs(foreFraction - chain.ForeTwistFrac)));
                            if (frame == 270)
                                lengthMatches = Math.Abs((rig.Live[2].origin - rig.Live[0].origin).Length - chain.UpperLen * effectiveScale) < 1e-4f;
                        }
                        Check((left ? "left" : "right") + " x" + scale.ToString("F2")
                            + ": moving grip stays on the controller after native storage (worst " + worst.ToString("F6") + " m)",
                            solved && lengthMatches && worst < 1e-4f && worstRotation < 1e-4f);
                        Check("wrist orientation always follows the requested controller pose", requestedRotationError < 1e-4f);
                        Check("armor helpers keep their spacing along both resized segments", worstSpacing < 1e-4f);
                        Check("blended forearm skin keeps its radius (minimum " + skinRadius.ToString("F3") + ")", skinRadius > 0.98f);
                        Check("upper-arm skin cannot collapse from opposing rolls (minimum " + upperSkinRadius.ToString("F3") + ")", upperSkinRadius > 0.70f);
                        Check("biceps carry the earlier 20 percent of normal wrist roll (error " + bicepsRollError.ToString("F5") + " rad)", bicepsRollError < 1e-3f);
                        Check("forearms carry the earlier 75 percent of normal wrist roll (error " + forearmRollError.ToString("F5") + " rad)", forearmRollError < 1e-3f);
                        Check("a reachable grip keeps the requested controller pose", reachableTracks);
                        Check("both arm segments keep their calibrated lengths", lengthError < 1e-4f);
                        Check("the elbow never folds past 155 degrees", elbowBend < 2.706f);
                        Check("crossing the roll wrap and joint limit stays continuous (max " + (rollStep * 57.29578f).ToString("F2") + " deg)",
                            rollStep < 0.25f);
                    }

                    foreach (float direction in new[] { -1f, 1f })
                    foreach (ArmRole role in new[] { ArmRole.None, ArmRole.Bow, ArmRole.String })
                    {
                        VrArmIk.Reset();
                        VrArmIk.ArmScale = 1.08f;
                        bool recovered = false;
                        bool repeatSolved = true;
                        float repeatRotationError = 0f, repeatGripError = 0f;
                        Vec3 heldAxis = new Vec3(0f, 1f, -0.15f).NormalizedCopy();
                        Mat3 heldRotation = (Mat3)aim.Invoke(null, new object[] { handBind, foreInHand, heldAxis });
                        Vec3 heldWrist = shoulder + heldAxis * ((chain.UpperLen + chain.ForeLen) * 1.08f * 0.9f);
                        for (int frame = 0; frame < 900; frame++)
                        {
                            rig.Animate();
                            Mat3 rotation = RotAbout(heldRotation, heldAxis, direction * Math.Min(frame, 720) * (float)Math.PI / 90f);
                            MatrixFrame requested = new MatrixFrame(rotation, heldWrist + rotation.TransformToParent(chain.ItemLocal));
                            MatrixFrame actual = requested;
                            ticks[left ? 1 : 0] = Stopwatch.GetTimestamp() - Stopwatch.Frequency / 90;
                            repeatSolved &= VrArmIk.Solve(skeleton, chain, actual, role);
                            skeleton.UpdateEntitialFramesFromLocalFrames();
                            repeatRotationError = Math.Max(repeatRotationError, Math.Max((actual.rotation.s - requested.rotation.s).Length,
                                (actual.rotation.f - requested.rotation.f).Length));
                            repeatGripError = Math.Max(repeatGripError, (actual.origin - requested.origin).Length);
                            if (frame == 899)
                                recovered = (actual.origin - requested.origin).Length < 1e-4f
                                    && (actual.rotation.s - requested.rotation.s).Length < 1e-4f
                                    && (actual.rotation.f - requested.rotation.f).Length < 1e-4f;
                        }
                        Check((left ? "left" : "right") + " " + role + " hand recovers after repeated rolls (" + direction + ") without resetting IK",
                            repeatSolved && recovered);
                        Check("four full controller turns track every intermediate rotation without a 300-degree reset (rotation error "
                            + repeatRotationError.ToString("F5") + ", grip error " + repeatGripError.ToString("F5") + ")",
                            repeatSolved && repeatRotationError < 1e-3f && repeatGripError < 1e-4f);
                    }

                    // Hand position and rotation must remain exact even past the arm's old limits.
                    foreach (float distance in new[] { 0f, 0.005f, 0.12f, 0.9f, 2f })
                    foreach (float degrees in new[] { -179f, -150f, 0f, 150f, 179f })
                    {
                        VrArmIk.Reset();
                        rig.Animate();
                        Mat3 rotation = RotAbout(handBind, new Vec3(0f, 0f, 1f), degrees * (float)Math.PI / 180f);
                        MatrixFrame requested = new MatrixFrame(rotation, shoulder + new Vec3(0f, distance, 0f)
                            + rotation.TransformToParent(chain.ItemLocal));
                        bool exact = VrArmIk.Solve(skeleton, chain, requested);
                        skeleton.UpdateEntitialFramesFromLocalFrames();
                        Check($"{(left ? "left" : "right")} controller grip is exact at {distance} m reach, {degrees} deg rotation",
                            exact && (rig.Live[4].TransformToParent(chain.ItemLocal) - requested.origin).Length < 1e-4f
                            && (rig.Live[4].rotation.s - requested.rotation.s).Length < 1e-4f
                            && (rig.Live[4].rotation.f - requested.rotation.f).Length < 1e-4f);
                    }

                    // TEST 823: a target metres away is a broken anchor, not a reach - nothing is written.
                    {
                        VrArmIk.Reset();
                        rig.Animate();
                        MatrixFrame before = rig.Live[4];
                        MatrixFrame wild = new MatrixFrame(handBind, shoulder + new Vec3(0f, 136f, 0f));
                        bool posed = VrArmIk.Solve(skeleton, chain, wild);
                        skeleton.UpdateEntitialFramesFromLocalFrames();
                        Check($"{(left ? "left" : "right")} arm refuses a target 136 m away and leaves the hand where it was",
                            !posed && (rig.Live[4].origin - before.origin).Length < 1e-5f);
                    }

                    foreach (float fps in new[] { 90f, 65f, 45f, 30f, 15f, 10f })
                    {
                        VrArmIk.Reset();
                        VrArmIk.ArmScale = 1.08f;
                        Vec3 heldAxis = new Vec3(0f, 1f, -0.15f).NormalizedCopy();
                        Mat3 heldRotation = (Mat3)aim.Invoke(null, new object[] { handBind, foreInHand, heldAxis });
                        Vec3 heldWrist = shoulder + heldAxis * (chain.Reach * 1.08f * 0.9f);
                        Mat3 startUpper = Mat3.Identity, startFore = Mat3.Identity;
                        bool flickSolved = true;
                        float flickGripError = 0f, flickRotationError = 0f;
                        int lastFrame = (int)(fps * 3f);
                        for (int frame = 0; frame <= lastFrame; frame++)
                        {
                            rig.Animate();
                            // Three turns at 720 deg/s, then hold the original controller pose.
                            float angle = Math.Min(frame / fps, 1.5f) * (float)(Math.PI * 4.0);
                            Mat3 rotation = RotAbout(heldRotation, heldAxis, angle);
                            MatrixFrame requested = new MatrixFrame(rotation,
                                heldWrist + rotation.TransformToParent(chain.ItemLocal));
                            MatrixFrame actual = requested;
                            ticks[left ? 1 : 0] = Stopwatch.GetTimestamp() - (long)(Stopwatch.Frequency / fps);
                            flickSolved &= VrArmIk.Solve(skeleton, chain, actual);
                            skeleton.UpdateEntitialFramesFromLocalFrames();
                            flickGripError = Math.Max(flickGripError, (actual.origin - requested.origin).Length);
                            flickRotationError = Math.Max(flickRotationError,
                                Math.Max((actual.rotation.s - requested.rotation.s).Length,
                                         (actual.rotation.f - requested.rotation.f).Length));
                            if (frame == 0) { startUpper = rig.Live[0].rotation; startFore = rig.Live[2].rotation; }
                        }
                        Check($"{(left ? "left" : "right")} flicks keep the grip tracked at {fps} FPS",
                            flickSolved && flickGripError < 1e-4f && flickRotationError < 1e-3f);
                        Check($"arm skin does not wind up after three full flick turns at {fps} FPS",
                            (rig.Live[0].rotation.s - startUpper.s).Length < 0.01f
                            && (rig.Live[0].rotation.f - startUpper.f).Length < 0.01f
                            && (rig.Live[2].rotation.s - startFore.s).Length < 0.01f
                            && (rig.Live[2].rotation.f - startFore.f).Length < 0.01f);
                    }

                    rig.HasClavicle = true;
                    rig.Rest[5] = new MatrixFrame(Mat3.Identity, shoulder - new Vec3(sign * 0.15f, 0f, 0f));
                    chain.Clavicle = 5;
                    VrArmIk.ArmScale = 1f;
                    foreach (Vec3 offset in new[] {
                        new Vec3(-sign * 0.46f, 0.30f, -0.12f),
                        new Vec3(-sign * 0.52f, 0.30f, -0.12f),
                        new Vec3(0f, 0.10f, 0.63f),
                        new Vec3(-sign * 0.8f, 0.4f, 0.4f),
                        new Vec3(0f, 0f, -chain.Reach * 0.9f) })
                    {
                        VrArmIk.Reset();
                        Mat3 rotation = (Mat3)aim.Invoke(null, new object[] { handBind, foreInHand, offset.NormalizedCopy() });
                        MatrixFrame requested = new MatrixFrame(rotation, shoulder + offset + rotation.TransformToParent(chain.ItemLocal));
                        float poseScale = armFactor(shoulder, requested.origin, chain.Reach);
                        MatrixFrame actual = requested;
                        bool poseSolved = true;
                        for (int frame = 0; frame < 90; frame++)
                        {
                            rig.Animate();
                            actual = requested;
                            ticks[left ? 1 : 0] = Stopwatch.GetTimestamp() - Stopwatch.Frequency / 90;
                            poseSolved &= VrArmIk.Solve(skeleton, chain, actual);
                            skeleton.UpdateEntitialFramesFromLocalFrames();
                        }
                        // Shoulder translation covers any reach still missing after the 35-degree rotation.
                        Vec3 lever = shoulder - rig.Rest[5].origin, fromPivot = shoulder + offset - rig.Rest[5].origin;
                        float pivotAngle = (float)Math.Acos(Math.Max(-1f, Math.Min(1f,
                            Vec3.DotProduct(lever.NormalizedCopy(), fromPivot.NormalizedCopy()))));
                        float remaining = Math.Max(0f, pivotAngle - 35f * (float)Math.PI / 180f);
                        float nearest = (float)Math.Sqrt(lever.LengthSquared + fromPivot.LengthSquared
                            - 2f * lever.Length * fromPivot.Length * Math.Cos(remaining));
                        float missing = nearest - chain.Reach * poseScale;
                        if (missing <= 1e-4f)
                            Check((left ? "left" : "right") + " shoulder assists cross-body/overhead reach and keeps the relaxed hand tracked " + offset,
                                poseSolved && (actual.origin - requested.origin).Length < 1e-4f);
                        else
                            Check("shoulder follow keeps a formerly out-of-reach grip on the controller without lengthening the arm",
                                poseSolved && (actual.origin - requested.origin).Length < 1e-4f
                                && (rig.Live[5].origin - rig.Rest[5].origin).Length >= missing - 1e-4f);
                        Check("shoulder assistance preserves the clavicle and both arm lengths",
                            Math.Abs((rig.Live[0].origin - rig.Live[5].origin).Length - 0.15f) < 1e-4f
                            && Math.Abs((rig.Live[2].origin - rig.Live[0].origin).Length - chain.UpperLen * poseScale) < 1e-4f
                            && Math.Abs((rig.Live[4].origin - rig.Live[2].origin).Length - chain.ForeLen * poseScale) < 1e-4f);
                        Check("the shoulder stays within its 35-degree assistance range",
                            Vec3.DotProduct((rig.Live[0].origin - rig.Live[5].origin).NormalizedCopy(),
                                (shoulder - rig.Rest[5].origin).NormalizedCopy()) > (float)Math.Cos(35.01f * Math.PI / 180.0));
                        if (offset.x == 0f && offset.y == 0f)
                            Check("a relaxed arm is straight with a neutral shoulder",
                                (rig.Live[0].origin - shoulder).Length < 1e-4f
                                && Vec3.DotProduct((rig.Live[2].origin - rig.Live[0].origin).NormalizedCopy(),
                                    (rig.Live[4].origin - rig.Live[2].origin).NormalizedCopy()) > 0.9999f);
                    }

                    VrArmIk.Reset();
                    foreach (Vec3 nearOffset in new[] { new Vec3(sign * 0.03f, 0.03f, -0.02f),
                        new Vec3(-sign * 0.03f, 0.04f, 0.02f), new Vec3(0f, 0.08f, 0.04f),
                        new Vec3(sign * 0.02f, 0.02f, 0.08f) })
                    {
                        VrArmIk.Reset();
                        Vec3 wristFore = new Vec3(-sign * 0.75f, -0.10f, 0.65f).NormalizedCopy();
                        Mat3 rotation = (Mat3)aim.Invoke(null, new object[] { handBind, foreInHand, wristFore });
                        MatrixFrame requested = new MatrixFrame(rotation,
                            shoulder + nearOffset + rotation.TransformToParent(chain.ItemLocal));
                        bool nearSolved = true;
                        for (int frame = 0; frame < 90; frame++)
                        {
                            rig.Animate();
                            ticks[left ? 1 : 0] = Stopwatch.GetTimestamp() - Stopwatch.Frequency / 90;
                            nearSolved &= VrArmIk.Solve(skeleton, chain, requested);
                            skeleton.UpdateEntitialFramesFromLocalFrames();
                        }
                        Vec3 upper = rig.Live[2].origin - rig.Live[0].origin;
                        Vec3 fore = rig.Live[4].origin - rig.Live[2].origin;
                        Vec3 reach = rig.Live[4].origin - rig.Live[0].origin;
                        float wanted = (float)Math.Acos(Math.Max(-1f, Math.Min(1f,
                            Vec3.DotProduct(reach.NormalizedCopy(), wristFore))));
                        float attainable = (float)Math.Acos(Math.Max(-1f, Math.Min(1f,
                            (reach.LengthSquared + fore.LengthSquared - upper.LengthSquared) / (2f * reach.Length * fore.Length))));
                        float actual = (float)Math.Acos(Math.Max(-1f, Math.Min(1f,
                            Vec3.DotProduct(fore.NormalizedCopy(), wristFore))));
                        float excess = (actual - Math.Abs(wanted - attainable)) * 180f / (float)Math.PI;
                        Check($"{(left ? "left" : "right")} near-shoulder wrist follows forearm alignment at {nearOffset} (excess {excess:F1} deg)",
                            nearSolved && excess < 5f);
                        Check("folded arm keeps the hand pose unchanged",
                            nearSolved && (rig.Live[4].TransformToParent(chain.ItemLocal) - requested.origin).Length < 1e-4f
                            && (rig.Live[4].rotation.f - requested.rotation.f).Length < 1e-4f);
                        Check("near-shoulder elbow stays below and outside the shoulder",
                            rig.Live[2].origin.z < shoulder.z
                            && sign * (rig.Live[2].origin.x - shoulder.x) > 0f);
                    }

                    foreach (float wristElevation in new[] { 0.65f, 0.15f })
                    foreach (float fps in new[] { 90f, 30f })
                    {
                        VrArmIk.Reset();
                        Vec3 wristFore = new Vec3(-sign * 0.75f, -0.10f, wristElevation).NormalizedCopy();
                        Mat3 rotation = (Mat3)aim.Invoke(null, new object[] { handBind, foreInHand, wristFore });
                        Vec3 previousElbow = Vec3.Zero;
                        float worstStep = 0f, worstGrip = 0f;
                        bool nearSolved = true;
                        for (int frame = 0; frame < 420; frame++)
                        {
                            rig.Animate();
                            float phase = Math.Max(0, frame - 60) * (float)Math.PI / 180f;
                            Vec3 offset = new Vec3(sign * 0.06f * (float)Math.Sin(phase), 0.05f,
                                0.06f * (float)Math.Cos(phase));
                            MatrixFrame requested = new MatrixFrame(rotation,
                                shoulder + offset + rotation.TransformToParent(chain.ItemLocal));
                            ticks[left ? 1 : 0] = Stopwatch.GetTimestamp() - (long)(Stopwatch.Frequency / fps);
                            nearSolved &= VrArmIk.Solve(skeleton, chain, requested);
                            skeleton.UpdateEntitialFramesFromLocalFrames();
                            worstGrip = Math.Max(worstGrip,
                                (rig.Live[4].TransformToParent(chain.ItemLocal) - requested.origin).Length);
                            if (frame > 60) worstStep = Math.Max(worstStep, (rig.Live[2].origin - previousElbow).Length);
                            previousElbow = rig.Live[2].origin;
                        }
                        Check($"{(left ? "left" : "right")} moving around the shoulder stays smooth at {fps} FPS, wrist elevation {wristElevation} (step {worstStep:F4} m)",
                            nearSolved && worstStep < 0.025f);
                        Check("near-shoulder motion cannot move the grip away from its target", nearSolved && worstGrip < 1e-4f);
                    }

                    foreach (float elevation in new[] { 0f, 0.15f })
                    {
                        VrArmIk.Reset();
                        Vec3 wristFore = new Vec3(-sign * 0.98f, -0.10f, elevation).NormalizedCopy();
                        Mat3 rotation = (Mat3)aim.Invoke(null, new object[] { handBind, foreInHand, wristFore });
                        MatrixFrame requested = new MatrixFrame(rotation,
                            shoulder + new Vec3(sign * 0.02f, 0.10f, -0.02f) + rotation.TransformToParent(chain.ItemLocal));
                        bool raised = true;
                        for (int frame = 0; frame < 90; frame++)
                        {
                            rig.Animate();
                            ticks[left ? 1 : 0] = Stopwatch.GetTimestamp() - Stopwatch.Frequency / 90;
                            raised &= VrArmIk.Solve(skeleton, chain, requested);
                            skeleton.UpdateEntitialFramesFromLocalFrames();
                        }
                        float elbowHeight = rig.Live[2].origin.z - shoulder.z;
                        Check($"{(left ? "left" : "right")} close horizontal wrist lifts the elbow toward shoulder height (height {elbowHeight:F3} m)",
                            raised && elbowHeight > -0.01f && sign * (rig.Live[2].origin.x - shoulder.x) > 0f);
                        Check("lifting the folded arm preserves the controller hand pose",
                            raised && (rig.Live[4].TransformToParent(chain.ItemLocal) - requested.origin).Length < 1e-4f
                            && (rig.Live[4].rotation.f - requested.rotation.f).Length < 1e-4f);
                    }

                    Vec3 backFore = new Vec3(-sign * 0.14f, -0.98f, 0.15f).NormalizedCopy();
                    Vec3 backElbow = shoulder + new Vec3(sign * 0.45f, 0.30f, -0.84f).NormalizedCopy() * chain.UpperLen;
                    Vec3 backWrist = backElbow + backFore * chain.ForeLen;
                    Mat3 backRotation = (Mat3)aim.Invoke(null, new object[] { handBind, foreInHand, backFore });
                    MatrixFrame backRequested = new MatrixFrame(backRotation, backWrist + backRotation.TransformToParent(chain.ItemLocal));
                    MatrixFrame backActual = backRequested;
                    bool backSolved = true;
                    for (int frame = 0; frame < 90; frame++)
                    {
                        rig.Animate();
                        backActual = backRequested;
                        ticks[left ? 1 : 0] = Stopwatch.GetTimestamp() - Stopwatch.Frequency / 90;
                        backSolved &= VrArmIk.Solve(skeleton, chain, backActual);
                        skeleton.UpdateEntitialFramesFromLocalFrames();
                    }
                    Check((left ? "left" : "right") + " behind-waist reach follows a reachable wrist pose",
                        backSolved && (backActual.origin - backRequested.origin).Length < 1e-4f
                        && (backActual.rotation.s - backRequested.rotation.s).Length < 1e-4f
                        && (backActual.rotation.f - backRequested.rotation.f).Length < 1e-4f);
                    Check("behind-waist elbow stays outside the torso",
                        sign * (rig.Live[2].origin.x - rig.Live[0].origin.x) > 0f);
                    Vec3 backAxis = (rig.Live[4].origin - rig.Live[0].origin).NormalizedCopy();
                    float backDistance = (rig.Live[4].origin - rig.Live[0].origin).Length;
                    float backUpperLength = (rig.Live[2].origin - rig.Live[0].origin).Length;
                    float backForeLength = (rig.Live[4].origin - rig.Live[2].origin).Length;
                    float desiredAngle = (float)Math.Acos(Math.Max(-1f, Math.Min(1f, Vec3.DotProduct(backAxis, backFore))));
                    float reachableAngle = (float)Math.Acos(Math.Max(-1f, Math.Min(1f,
                        (backDistance * backDistance + backForeLength * backForeLength - backUpperLength * backUpperLength)
                        / (2f * backDistance * backForeLength))));
                    float actualAngle = (float)Math.Acos(Math.Max(-1f, Math.Min(1f,
                        Vec3.DotProduct((rig.Live[4].origin - rig.Live[2].origin).NormalizedCopy(), backFore))));
                    Check("behind-waist elbow keeps the wrist within five degrees of its best attainable alignment",
                        actualAngle < Math.Abs(desiredAngle - reachableAngle) + 5f * (float)Math.PI / 180f);

                    VrArmIk.Reset();
                    bool behindSolved = true;
                    float worstBehindTurn = 0f;
                    Mat3 previousBehindHand = Mat3.Identity, previousBehindFore = Mat3.Identity;
                    Func<Mat3, Mat3, float> turn = (before, after) => (float)Math.Acos(Math.Max(-1f, Math.Min(1f,
                        (Vec3.DotProduct(before.s, after.s) + Vec3.DotProduct(before.f, after.f)
                         + Vec3.DotProduct(before.u, after.u) - 1f) * 0.5f)));
                    for (int frame = 0; frame < 720; frame++)
                    {
                        rig.Animate();
                        float phase = frame * (float)Math.PI / 360f;
                        Mat3 rotation = RotAbout(backRotation, new Vec3(0f, 0f, 1f), phase);
                        Vec3 at = shoulder + new Vec3(sign * (0.02f + 0.03f * (float)Math.Sin(phase)), -0.12f, -0.30f);
                        MatrixFrame requested = new MatrixFrame(rotation, at + rotation.TransformToParent(chain.ItemLocal));
                        ticks[left ? 1 : 0] = Stopwatch.GetTimestamp() - Stopwatch.Frequency / 90;
                        behindSolved &= VrArmIk.Solve(skeleton, chain, requested);
                        skeleton.UpdateEntitialFramesFromLocalFrames();
                        if (frame > 0)
                            worstBehindTurn = Math.Max(worstBehindTurn, Math.Max(turn(previousBehindHand, rig.Live[4].rotation),
                                turn(previousBehindFore, rig.Live[2].rotation)));
                        previousBehindHand = rig.Live[4].rotation;
                        previousBehindFore = rig.Live[2].rotation;
                    }
                    Check((left ? "left" : "right") + " behind-body wrist sweep cannot flip hand or forearm (max "
                        + (worstBehindTurn * 180f / (float)Math.PI).ToString("F1") + " degrees per frame)",
                        behindSolved && worstBehindTurn < 0.5f);

                    MethodInfo rememberPose = typeof(VrWeaponHands).GetMethod("RememberPose", Flags);
                    MethodInfo holdPose = typeof(VrWeaponHands).GetMethod("HoldPose", Flags);
                    MethodInfo drive = typeof(VrWeaponHands).GetMethod("Drive", Flags);
                    var heldSlot = new VrHandSlot { Valid = true, Role = left ? HandRole.Off : HandRole.Main,
                        Controller = left ? VrHand.Left : VrHand.Right, Bone = 4, Parent = 3 };
                    rememberPose.Invoke(null, new object[] { skeleton, heldSlot, chain });
                    MatrixFrame[] stable = (MatrixFrame[])rig.Live.Clone();
                    var lost = new BvrInputState();
                    lost.Left.GripOrientation.W = lost.Right.GripOrientation.W = float.NaN;
                    lost.Left.GripPosition.X = lost.Right.GripPosition.X = 100f;
                    bool stayedStill = true;
                    for (int frame = 0; frame < 90; frame++)
                    {
                        rig.Animate();
                        stayedStill &= (bool)drive.Invoke(null, new object[] { null, null, lost, skeleton, MatrixFrame.Identity, heldSlot });
                        skeleton.UpdateEntitialFramesFromLocalFrames();
                        for (int bone = 0; bone < 6; bone++)
                            stayedStill &= (rig.Live[bone].origin - stable[bone].origin).Length < 1e-4f
                                && (rig.Live[bone].rotation.s - stable[bone].rotation.s).Length < 1e-4f
                                && (rig.Live[bone].rotation.f - stable[bone].rotation.f).Length < 1e-4f;
                    }
                    Check((left ? "left" : "right") + " tracking loss holds every arm joint and ignores invalid controller poses", stayedStill);
                    VrHandSlot changedController = heldSlot;
                    changedController.Controller = left ? VrHand.Right : VrHand.Left;
                    Check("held poses cannot be reused after changing controllers",
                        !(bool)holdPose.Invoke(null, new object[] { skeleton, changedController }));
                    bool resumed = true;
                    MatrixFrame resumedPose = backRequested;
                    for (int frame = 0; frame < 90; frame++)
                    {
                        rig.Animate();
                        resumedPose = backRequested;
                        ticks[left ? 1 : 0] = Stopwatch.GetTimestamp() - Stopwatch.Frequency / 90;
                        resumed &= VrArmIk.Solve(skeleton, chain, resumedPose);
                        skeleton.UpdateEntitialFramesFromLocalFrames();
                    }
                    Check("tracking can resume from the held arm without resetting IK",
                        resumed && (resumedPose.origin - backRequested.origin).Length < 1e-4f
                        && (rig.Live[4].origin - stable[4].origin).Length > 0.01f);

                    MethodInfo shoulderTarget = typeof(VrArmIk).GetMethod("ShoulderTarget", Flags);
                    Vec3 previousShoulder = shoulder;
                    float largestShift = 0f;
                    for (int i = -100; i <= 100; i++)
                    {
                        Vec3 target = shoulder + new Vec3(-sign * 0.8f, i * 0.0001f, 0f);
                        Vec3 moved = (Vec3)shoulderTarget.Invoke(null,
                            new object[] { rig.Rest[5].origin, shoulder, target, chain.Reach });
                        if (i > -100)
                            largestShift = Math.Max(largestShift, (moved - previousShoulder).Length);
                        previousShoulder = moved;
                    }
                    Check("a reach directly across the chest cannot flip the shoulder's rotation plane", largestShift < 0.001f);

                    foreach (bool dynamicLength in new[] { false, true })
                    {
                        VrArmIk.Reset();
                        VrArmIk.DynamicLength = dynamicLength;
                        VrArmIk.ArmScale = 1.09f;
                        bool followsForward = true;
                        float forwardError = 0f, segmentError = 0f;
                        for (int frame = 0; frame <= 180; frame++)
                        {
                            rig.Animate();
                            Vec3 wristAt = shoulder + new Vec3(sign * 0.05f, 0.3f + frame / 300f, -0.15f);
                            Mat3 rotation = (Mat3)aim.Invoke(null, new object[] { handBind, foreInHand, (wristAt - shoulder).NormalizedCopy() });
                            MatrixFrame requested = new MatrixFrame(rotation, wristAt + rotation.TransformToParent(chain.ItemLocal));
                            MatrixFrame actual = requested;
                            float expectedScale = VrArmIk.ArmScale * armFactor(shoulder, requested.origin, chain.Reach);
                            ticks[left ? 1 : 0] = Stopwatch.GetTimestamp() - Stopwatch.Frequency / 90;
                            followsForward &= VrArmIk.Solve(skeleton, chain, actual);
                            skeleton.UpdateEntitialFramesFromLocalFrames();
                            forwardError = Math.Max(forwardError, (actual.origin - requested.origin).Length);
                            segmentError = Math.Max(segmentError, Math.Max(
                                Math.Abs((rig.Live[2].origin - rig.Live[0].origin).Length - chain.UpperLen * expectedScale),
                                Math.Abs((rig.Live[4].origin - rig.Live[2].origin).Length - chain.ForeLen * expectedScale)));
                        }
                        Check((left ? "left" : "right") + " forward hand keeps following from 30 to 90 cm with dynamic length "
                            + (dynamicLength ? "on" : "off") + " (error " + forwardError.ToString("F6") + " m)",
                            followsForward && forwardError < 1e-4f && segmentError < 1e-4f);
                    }
                    VrArmIk.DynamicLength = true;

                    VrArmIk.Reset();
                    VrArmIk.ArmScale = 1.05f;
                    Vec3 hipWrist = shoulder + new Vec3(-sign * 0.36f, 0.10f, -0.36f);
                    Mat3 hipRotation = (Mat3)aim.Invoke(null, new object[] { handBind, foreInHand,
                        new Vec3(-sign * 0.7f, -0.2f, -0.68f).NormalizedCopy() });
                    MatrixFrame hipRequested = new MatrixFrame(hipRotation, hipWrist + hipRotation.TransformToParent(chain.ItemLocal));
                    MatrixFrame hipActual = hipRequested;
                    bool hipSolved = true;
                    float clearance = float.MaxValue;
                    int clearanceFrame = 0;
                    Vec3 clearanceElbow = Vec3.Zero;
                    for (int frame = 0; frame < 135; frame++)
                    {
                        rig.Animate();
                        hipActual = hipRequested;
                        Vec3 approach = shoulder + new Vec3(-sign * 0.15f, 0.30f, -0.22f);
                        hipActual.origin += (approach - hipWrist) * (1f - Math.Min(1f, frame / 45f));
                        ticks[left ? 1 : 0] = Stopwatch.GetTimestamp() - Stopwatch.Frequency / 90;
                        hipSolved &= VrArmIk.Solve(skeleton, chain, hipActual);
                        skeleton.UpdateEntitialFramesFromLocalFrames();
                        foreach (int segment in new[] { 0, 1 })
                        for (int sample = 0; sample <= 20; sample++)
                        {
                            Vec3 start = segment == 0 ? rig.Live[0].origin : rig.Live[2].origin;
                            Vec3 end = segment == 0 ? rig.Live[2].origin : rig.Live[4].origin;
                            Vec3 at = start + (end - start) * (sample / 20f);
                            if (at.z < shoulder.z - 0.1f && at.z > shoulder.z - 0.55f)
                            {
                                float value = at.x * at.x / (0.17f * 0.17f) + at.y * at.y / (0.12f * 0.12f);
                                if (value < clearance)
                                {
                                    clearance = value;
                                    clearanceFrame = frame;
                                    clearanceElbow = rig.Live[2].origin;
                                }
                            }
                        }
                    }
                    Check((left ? "left" : "right") + " opposite-hip draw routes the arm in front of the abdomen (clearance " + clearance.ToString("F3") + ", frame " + clearanceFrame + ", elbow " + clearanceElbow + ")",
                        hipSolved && clearance >= 1f);
                    Check("hip draw keeps the hand on its requested grip", (hipActual.origin - hipRequested.origin).Length < 1e-4f);

                    foreach (bool dynamicLength in new[] { false, true })
                    {
                        VrArmIk.Reset();
                        VrArmIk.DynamicLength = dynamicLength;
                        bool chestSolved = true;
                        float chestClearance = float.MaxValue, chestGripError = 0f, chestStep = 0f, chestLengthError = 0f;
                        Vec3 previousChestElbow = Vec3.Zero;
                        for (int frame = 0; frame <= 660; frame++)
                        {
                            rig.Animate();
                            float raised = Math.Max(0f, Math.Min(1f, (frame - 60) / 240f));
                            if (frame > 360) raised = Math.Max(0f, 1f - (frame - 360) / 240f);
                            Vec3 chestWrist = shoulder + new Vec3(-sign * 0.36f, 0.10f, -0.36f + raised * 0.40f);
                            MatrixFrame requested = new MatrixFrame(hipRotation,
                                chestWrist + hipRotation.TransformToParent(chain.ItemLocal));
                            MatrixFrame actual = requested;
                            float expectedScale = VrArmIk.ArmScale * armFactor(shoulder, requested.origin, chain.Reach);
                            ticks[left ? 1 : 0] = Stopwatch.GetTimestamp() - Stopwatch.Frequency / 90;
                            chestSolved &= VrArmIk.Solve(skeleton, chain, actual);
                            skeleton.UpdateEntitialFramesFromLocalFrames();
                            chestGripError = Math.Max(chestGripError, (actual.origin - requested.origin).Length);
                            chestLengthError = Math.Max(chestLengthError, Math.Max(
                                Math.Abs((rig.Live[2].origin - rig.Live[0].origin).Length - chain.UpperLen * expectedScale),
                                Math.Abs((rig.Live[4].origin - rig.Live[2].origin).Length - chain.ForeLen * expectedScale)));
                            if (frame > 60) chestStep = Math.Max(chestStep, (rig.Live[2].origin - previousChestElbow).Length);
                            previousChestElbow = rig.Live[2].origin;
                            if (frame < 60) continue;
                            for (int segment = 0; segment < 2; segment++)
                            for (int sample = 0; sample <= 40; sample++)
                            {
                                Vec3 start = rig.Live[segment * 2].origin, end = rig.Live[segment * 2 + 2].origin;
                                Vec3 at = start + (end - start) * (sample / 40f);
                                if (at.z < shoulder.z - 0.04f && at.z > shoulder.z - 0.55f)
                                    chestClearance = Math.Min(chestClearance,
                                        at.x * at.x / (0.17f * 0.17f) + at.y * at.y / (0.12f * 0.12f));
                            }
                        }
                        Check((left ? "left" : "right") + " cross-body draw raised from hip to chest clears the torso with dynamic length "
                            + dynamicLength + " (clearance " + chestClearance.ToString("F3") + ")", chestSolved && chestClearance >= 1f);
                        Check("raising and lowering the draw pose keeps hand tracking and arm lengths", chestGripError < 1e-4f && chestLengthError < 1e-4f);
                        Check("raising and lowering the draw pose cannot flip the elbow (step " + chestStep.ToString("F4") + " m)", chestStep < 0.02f);
                    }
                    VrArmIk.DynamicLength = true;

                    try
                    {
                        VrArmIk.ImprovedIk = false;
                        foreach (bool dynamicLength in new[] { false, true })
                        foreach (float baseLength in new[] { 0.8f, 1f, 1.3f })
                        {
                            VrArmIk.Reset();
                            VrArmIk.DynamicLength = dynamicLength;
                            VrArmIk.ArmScale = baseLength;
                            rig.Animate();
                            Vec3 wristAt = shoulder + new Vec3(sign * 0.08f, 0.25f, -0.16f);
                            Mat3 rotation = RotAbout(handBind, foreDir, 0.7f);
                            MatrixFrame requested = new MatrixFrame(rotation, wristAt + rotation.TransformToParent(chain.ItemLocal));
                            MatrixFrame actual = requested;
                            float expectedScale = baseLength * armFactor(shoulder, requested.origin, chain.Reach);
                            bool legacySolved = VrArmIk.Solve(skeleton, chain, actual);
                            skeleton.UpdateEntitialFramesFromLocalFrames();
                            Check((left ? "left" : "right") + " original IK keeps the controller pose at arm length " + baseLength
                                + " with dynamic length " + dynamicLength,
                                legacySolved && (rig.Live[4].TransformToParent(chain.ItemLocal) - requested.origin).Length < 1e-4f
                                && (rig.Live[4].rotation.s - requested.rotation.s).Length < 1e-4f
                                && (rig.Live[4].rotation.f - requested.rotation.f).Length < 1e-4f);
                            Check("original IK preserves the arm-length slider without moving the shoulder or scaling rotations",
                                (rig.Live[0].origin - shoulder).Length < 1e-4f
                                && Math.Abs((rig.Live[2].origin - rig.Live[0].origin).Length - chain.UpperLen * expectedScale) < 1e-4f
                                && Math.Abs((rig.Live[4].origin - rig.Live[2].origin).Length - chain.ForeLen * expectedScale) < 1e-4f
                                && Math.Abs(rig.Live[0].rotation.s.Length - 1f) < 1e-4f);
                        }
                        VrArmIk.Reset();
                        VrArmIk.DynamicLength = false;
                        VrArmIk.ArmScale = 1.09f;
                        rig.Animate();
                        Vec3 reachAxis = new Vec3(0f, 1f, -0.15f).NormalizedCopy();
                        Mat3 reachRotation = (Mat3)aim.Invoke(null, new object[] { handBind, foreInHand, reachAxis });
                        MatrixFrame oldReach = new MatrixFrame(reachRotation,
                            shoulder + reachAxis * 0.8f + reachRotation.TransformToParent(chain.ItemLocal));
                        MatrixFrame oldRequested = oldReach;
                        bool oldSolved = VrArmIk.Solve(skeleton, chain, oldReach);
                        skeleton.UpdateEntitialFramesFromLocalFrames();
                        Check("original reach uses the original fixed shoulder and stretches to the controller",
                            oldSolved && (rig.Live[0].origin - shoulder).Length < 1e-4f
                            && (rig.Live[4].TransformToParent(chain.ItemLocal) - oldRequested.origin).Length < 1e-4f);
                        VrArmIk.ImprovedIk = true;
                        bool[] armRollHistory = (bool[])typeof(VrArmIk).GetField("_haveArmRoll", Flags).GetValue(null);
                        bool[] bendHistory = (bool[])typeof(VrArmIk).GetField("_hasPrevBend", Flags).GetValue(null);
                        Check("switching IK modes clears both arms' roll and bend history",
                            !armRollHistory[0] && !armRollHistory[1] && !bendHistory[0] && !bendHistory[1]);
                        rig.Animate();
                        MatrixFrame newReach = oldRequested;
                        bool newSolved = VrArmIk.Solve(skeleton, chain, newReach);
                        skeleton.UpdateEntitialFramesFromLocalFrames();
                        Check("switching back restores improved shoulder follow with the same saved arm length",
                            newSolved && VrArmIk.ArmScale == 1.09f && !VrArmIk.DynamicLength
                            && (newReach.origin - oldRequested.origin).Length < 1e-4f
                            && (rig.Live[5].origin - rig.Rest[5].origin).Length > 0.01f);
                    }
                    finally
                    {
                        VrArmIk.ImprovedIk = true;
                        VrArmIk.DynamicLength = true;
                    }
                }
            }
            finally
            {
                native.SetValue(null, original);
                managed.SetValue(null, originalManaged);
                VrArmIk.ArmScale = savedScale;
                VrArmIk.Reset();
            }
        }

        private static void BodyWeightArmLength()
        {
            Section("chest weight, anchor seam, arm length (TEST 447/449/450)");

            const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Static;
            Type body = typeof(VrMelee).Assembly.GetType("BannerlordVR.VR.VrHeadBody");
            MethodInfo springM = body?.GetMethod("Spring", Priv);
            MethodInfo glideM = typeof(VrCameraDriver).GetMethod("Glide", Priv);
            if (springM == null || glideM == null)
            {
                Fail("VrHeadBody.Spring / VrCameraDriver.Glide not found via reflection");
                return;
            }

            // 447: a unit step through the chest's spring at 90 Hz.
            const float T = 0.25f, Dt = 1f / 90f;
            float x = 0f, v = 0f, peak = 0f, at4 = 0f;
            for (int i = 1; i <= 180; i++)
            {
                object[] a = { x, v, 1f, T, Dt };
                x = (float)springM.Invoke(null, a);
                v = (float)a[1];
                peak = Math.Max(peak, x);
                if (i == (int)(4f * T / Dt))
                    at4 = x;
            }
            Report(peak <= 1f + 1e-5f && at4 > 0.98f,
                   "chest spring: a step never overshoots (peak " + peak.ToString("F4") + ") and is within 2% after 4x its time ("
                   + at4.ToString("F3") + ")");
            object[] inst = { 0f, 0.5f, 1f, 0f, Dt };
            Report(Near((float)springM.Invoke(null, inst), 1f) && (float)inst[1] == 0f, "chest spring: weight 0 is instant");

            // 449: the saddle's eye hands over to the standing eye 0.8 m lower.
            Vec3 seam = Vec3.Zero, last = Vec3.Zero;
            float seamT = 0f;
            Func<Vec3, bool, Vec3> glide = (now, changed) =>
            {
                object[] a = { seam, seamT, last, now, changed, Dt, 0.3f };
                Vec3 s = (Vec3)glideM.Invoke(null, a);
                seam = (Vec3)a[0];
                seamT = (float)a[1];
                last = (Vec3)a[2];
                return now + s;
            };
            Vec3 saddle = new Vec3(0f, 0f, 2.5f), standing = new Vec3(0f, 0.1f, 1.7f);
            glide(saddle, false);
            Vec3 first = glide(standing, true);
            Vec3 after = first;
            for (int i = 0; i < 90; i++)
                after = glide(standing, false);
            float left = (after - standing).Length / (saddle - standing).Length;
            Report((first - saddle).Length < 1e-5f && left < 0.05f,
                   "anchor seam: the view does not move on the frame the source changes, and 1 s later is "
                   + left.ToString("F3") + " of the jump from the new source");

            // 822: a Y-mount's 1.5 m hand-over starts and ends at rest, its fastest
            // frame within anchor_seam_speed_mps (2 m/s), and is done inside 1.5 s.
            seam = Vec3.Zero; last = Vec3.Zero; seamT = 0f;
            Vec3 stand = new Vec3(0f, 0f, 1.7f), horse = new Vec3(0.9f, 0.6f, 2.6f);
            glide(stand, false);
            Vec3 prevView = glide(horse, true), view = prevView;
            float firstStep = -1f, fastest = 0f, lastStep = 0f;
            for (int i = 0; i < 140; i++)
            {
                view = glide(horse, false);
                float step = (view - prevView).Length;
                if (firstStep < 0f) firstStep = step;
                fastest = Math.Max(fastest, step);
                lastStep = step;
                prevView = view;
            }
            Report(firstStep < 0.001f && fastest / Dt <= 2.0f * 1.01f && lastStep < 1e-5f && (view - horse).Length < 1e-4f,
                   "anchor seam: a 1.5 m mount eases in (first step " + (firstStep * 1000f).ToString("F2") + " mm), peaks at "
                   + (fastest / Dt).ToString("F2") + " m/s and lands at rest");

            // 1432: a dismount rides the animation down at 1 m/s and hands over to a
            // standing point 0.15 m away - the view keeps its speed through the
            // hand-over (no dead stop), then lands on the standing point at rest.
            MethodInfo carryM = typeof(VrCameraDriver).GetMethod("GlideCarry", Priv);
            if (carryM == null)
            {
                Fail("VrCameraDriver.GlideCarry not found via reflection");
                return;
            }
            Vec3 cFrom = Vec3.Zero, cCarry = Vec3.Zero, cLast = Vec3.Zero;
            float cT = 0f;
            Vec3 down = new Vec3(0f, 0f, -1f);
            Func<Vec3, bool, Vec3> carryGlide = (now, changed) =>
            {
                object[] a = { cFrom, cCarry, cT, cLast, now, changed, Dt, 0.3f, down };
                Vec3 s = (Vec3)carryM.Invoke(null, a);
                cFrom = (Vec3)a[0]; cCarry = (Vec3)a[1]; cT = (float)a[2]; cLast = (Vec3)a[3];
                return now + s;
            };
            Vec3 riding = new Vec3(0f, 0f, 1.9f);
            Vec3 o1 = carryGlide(riding, false);
            Vec3 o2 = carryGlide(riding + down * Dt, false);
            Vec3 standPt = riding + down * Dt + new Vec3(0f, 0.15f, -0.05f);
            Vec3 o3 = carryGlide(standPt, true);
            Vec3 o4 = carryGlide(standPt, false);
            Vec3 cEnd = o4;
            float cWorst = 0f;
            Vec3 cPrev = o4;
            for (int i = 0; i < 90; i++)
            {
                cEnd = carryGlide(standPt, false);
                cWorst = Math.Max(cWorst, (cEnd - cPrev).Length / Dt);
                cPrev = cEnd;
            }
            float stepBefore = (o2 - o1).z, stepAt = (o3 - o2).z, stepAfter = (o4 - o3).z;
            Report(Math.Abs(stepAt - stepBefore) < 0.002f && Math.Abs(stepAfter - stepBefore) < 0.004f
                   && (cEnd - standPt).Length < 1e-4f && cWorst < 2.5f,
                   "anchor seam (TEST 1432): the hand-over keeps the view's 1 m/s (steps " + (stepBefore * 1000f).ToString("F1")
                   + " / " + (stepAt * 1000f).ToString("F1") + " / " + (stepAfter * 1000f).ToString("F1")
                   + " mm), lands on the standing point at rest, peak " + cWorst.ToString("F2") + " m/s");

            // 1432: a second change mid-glide (the seat switching on) does not move the view.
            cFrom = Vec3.Zero; cCarry = Vec3.Zero; cLast = Vec3.Zero; cT = 0f;
            carryGlide(riding, false);
            carryGlide(riding, false);
            carryGlide(standPt, true);
            Vec3 mid = Vec3.Zero;
            for (int i = 0; i < 8; i++) mid = carryGlide(standPt, false);
            Vec3 shifted = standPt + new Vec3(0.08f, 0f, 0f);
            Vec3 midNext = carryGlide(shifted, true);
            Report((midNext - mid).Length < 0.02f,
                   "anchor seam (TEST 1432): a change mid-glide continues from where the view is ("
                   + ((midNext - mid).Length * 1000f).ToString("F1") + " mm in one frame)");

            // 453: the elbow keeps its side on a tie, and walks freely inside one legal arc.
            MethodInfo bestM = typeof(VrArmBend).GetMethod("Best", Priv);
            Type ruleT = typeof(VrArmBend).GetNestedType("Rule", BindingFlags.NonPublic);
            if (bestM == null || ruleT == null)
            {
                Fail("VrArmBend.Best / Rule not found via reflection");
                return;
            }
            Vec3 cu = new Vec3(1f, 0f, 0f), cv = new Vec3(0f, 1f, 0f);
            Func<float, Vec3> at = deg => cu * (float)Math.Cos(deg * Math.PI / 180.0) + cv * (float)Math.Sin(deg * Math.PI / 180.0);
            Array rules = Array.CreateInstance(ruleT, 3);
            object rule = Activator.CreateInstance(ruleT);
            ruleT.GetField("N", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).SetValue(rule, cu);
            ruleT.GetField("Min", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).SetValue(rule, 0.9f);
            ruleT.GetField("Weight", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).SetValue(rule, 1f);
            rules.SetValue(rule, 0);
            Func<Vec3, Vec3, int, Vec3> best = (wanted, prefer, n) =>
                (Vec3)bestM.Invoke(null, new object[] { wanted, cu, cv, rules, n, prefer });
            // The legal arc is within 25.8 deg of u and the wanted elbow is opposite it:
            // two equally good answers, at +25.8 and -25.8 deg.
            bool keepsUp = Vec3.DotProduct(best(-cu, at(20f), 1), cv) > 0f;
            bool keepsDown = Vec3.DotProduct(best(-cu, at(-20f), 1), cv) < 0f;
            // And with them 120 deg apart (legal within 60 deg of u).
            ruleT.GetField("Min", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).SetValue(rule, 0.5f);
            rules.SetValue(rule, 0);
            bool farUp = Vec3.DotProduct(best(-cu, at(55f), 1), cv) > 0f;
            bool farDown = Vec3.DotProduct(best(-cu, at(-55f), 1), cv) < 0f;
            Report(keepsUp && keepsDown && farUp && farDown,
                   "elbow stick: of two equally good elbows (52 or 120 deg apart), the one it already had is kept, either side");
            Vec3 walk = at(90f);
            for (int i = 0; i < 3; i++)
                walk = best(cu, walk, 0);
            Report(Vec3.DotProduct(walk, cu) > 0.9998f, "elbow stick: with nothing in the way it still reaches the wanted elbow (3 frames from 90 deg)");

            // 454: the logged flip spots - the right hand ahead, 0.35-0.6 m out, from
            // the shoulder's line to well across - swept up through shoulder height and
            // back down as the solver runs it (last frame's elbow fed back, TEST 453).
            // The elbow must turn smoothly, at every arm length, and come back down.
            float worst = 0f, worstDown = 1f;
            string worstAt = "";
            foreach (float k in new[] { 1.00f, 1.05f, 1.15f })
            foreach (float ahead in new[] { 0.35f, 0.45f, 0.59f })
            foreach (float side in new[] { -0.25f, -0.20f, -0.08f, 0f })
            {
                float ua = 0.289f * k, fb = 0.268f * k;
                Vec3 prev = Vec3.Zero, startDir = Vec3.Zero, endDir = Vec3.Zero;
                for (int step = 0; step <= 200; step++)
                {
                    float z = step <= 100 ? -0.04f + step * 0.0025f : -0.04f + (200 - step) * 0.0025f;
                    Vec3 tgt = new Vec3(side, ahead, z);
                    float d = tgt.Length;
                    float cosA = Math.Max(-1f, Math.Min(1f, (ua * ua + d * d - fb * fb) / (2f * ua * d)));
                    float sinA = (float)Math.Sqrt(1f - cosA * cosA);
                    Vec3 dir = VrArmBend.Direction(Vec3.Zero, tgt, ua + fb, false, 1f, cosA, sinA, ua,
                                                   0f, default(Vec3), 0f, prev, default(Vec3));
                    // A straight arm (sinA ~0) puts the elbow on the line whichever way it points.
                    if (prev.LengthSquared > 0.5f && dir.LengthSquared > 0.5f && sinA > 0.05f)
                    {
                        float deg = (float)(Math.Acos(Math.Max(-1f, Math.Min(1f, Vec3.DotProduct(prev, dir)))) * 180.0 / Math.PI);
                        if (deg > 8f && Environment.GetEnvironmentVariable("BVR_PROBE") == "1")
                            Console.WriteLine("PROBE k " + k + " side " + side + " ahead " + ahead + " z " + z.ToString("F3")
                                + " prev (" + prev.x.ToString("F2") + "," + prev.y.ToString("F2") + "," + prev.z.ToString("F2")
                                + ") now (" + dir.x.ToString("F2") + "," + dir.y.ToString("F2") + "," + dir.z.ToString("F2") + ")");
                        if (deg > worst)
                        {
                            worst = deg;
                            worstAt = "x" + k.ToString("F2") + " at (" + side.ToString("F2") + ", " + ahead.ToString("F2") + ", " + z.ToString("F3") + ")";
                        }
                    }
                    if (step == 0) startDir = dir;
                    endDir = dir;
                    prev = dir;
                }
                worstDown = Math.Min(worstDown, Vec3.DotProduct(startDir, endDir));
            }
            // ponytail: 8-18 deg steps remain where the forward limit and the fading ribs
            // rule trade a boundary point (raw, before the 80 ms filter and 500 deg/s cap
            // ease them). The flips this guards against were 112-180 deg. A softmin over
            // the circle instead of Best's argmin is the upgrade if those steps show.
            Report(worst < 25f, "elbow height rule: no flip - a hand swept up and down through shoulder height turns the elbow at most "
                               + worst.ToString("F1") + " deg per 2.5 mm (" + worstAt + ")");
            Report(worstDown > 0.98f, "elbow stick: swept back down, the elbow is back where it started (worst cos " + worstDown.ToString("F3") + ")");
        }

        private static void CheckPrefix(string patchClass, string patchMethod,
                                        Type targetType, string targetName, Type[] signature)
        {
            MethodInfo target = targetType.GetMethod(
                targetName,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null, signature, null);

            if (target == null)
            {
                Fail(targetType.Name + "." + targetName + " not found with the expected signature");
                return;
            }

            var names = new System.Collections.Generic.HashSet<string>();
            foreach (ParameterInfo p in target.GetParameters())
                names.Add(p.Name);

            Type patch = typeof(VrMelee).Assembly.GetType(
                "BannerlordVR.Patches." + patchClass);

            MethodInfo prefix = patch?.GetMethod(
                patchMethod, BindingFlags.NonPublic | BindingFlags.Static);

            if (prefix == null)
            {
                Fail(patchClass + "." + patchMethod + " not found");
                return;
            }

            foreach (ParameterInfo p in prefix.GetParameters())
            {
                // __-prefixed names are Harmony's own injection names.
                if (p.Name.StartsWith("__"))
                    continue;

                Report(names.Contains(p.Name), string.Format(
                    "{0}.{1} binds '{2}' on {3}.{4} (target has: {5})",
                    patchClass, patchMethod, p.Name, targetType.Name, targetName,
                    string.Join(", ", names)));
            }
        }

        /// <summary>TEST 309 weight springs and TEST 311's enemy blade from the
        /// item frame. VrWeight's helpers are private and pure, reached by
        /// reflection like VrTwoHand.Steer.</summary>
        // -- TEST 314-317: the solid weapon, and the enemy's look ahead -----------
        //
        // The pure halves: the shield plate's geometry, the push that shares a
        // stop between the hand and the weapon's turn, and the guard an enemy
        // picks for where the blade will land. Everything else is engine calls.
        private static void SolidWeapon()
        {
            Section("solid weapon, enemy look-ahead (TEST 314-317)");

            const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Static;
            Assembly mod = typeof(VrMelee).Assembly;
            Type collide = mod.GetType("BannerlordVR.VR.VrCollide");
            Type guard = mod.GetType("BannerlordVR.VR.VrEnemyGuard");

            MethodInfo span = collide?.GetMethod("PlateSpan", Priv);
            MethodInfo sided = collide?.GetMethod("Sided", Priv);
            MethodInfo touch = collide?.GetMethod("PlateTouch", Priv);
            MethodInfo push = collide?.GetMethod("Push", Priv, null,
                new[] { typeof(MatrixFrame).MakeByRefType(), typeof(Vec3), typeof(Vec3), typeof(float) }, null);
            MethodInfo from = collide?.GetMethod("From", Priv);
            MethodInfo miss = typeof(VrBlade).GetMethod("PlateMiss", Priv);
            MethodInfo fit = typeof(VrBlade).GetMethod("FitPlate", Priv);
            MethodInfo guardFor = guard?.GetMethod("GuardFor", Priv);
            MethodInfo spin = guard?.GetMethod("Spin", Priv);

            if (span == null || sided == null || touch == null || push == null || miss == null
                || fit == null || guardFor == null || spin == null || from == null)
            {
                Fail("TEST 314-317 helpers not found via reflection");
                return;
            }

            // A kite face-on to a player at the origin: 0.5 x 0.7 m, 2 cm thick, its
            // centre 1 m ahead at chest height, its normal toward him.
            var plate = new VrBlade.Plate
            {
                Valid = true,
                Centre = new Vec3(0f, 1f, 1.2f, -1f),
                A = new Vec3(1f, 0f, 0f, -1f),
                B = new Vec3(0f, 0f, 1f, -1f),
                N = new Vec3(0f, -1f, 0f, -1f),
                HalfA = 0.25f,
                HalfB = 0.35f,
                HalfN = 0.01f,
            };

            Approx("a point on the face misses by nothing",
                   (float)miss.Invoke(null, new object[] { new Vec3(0.1f, 0.99f, 1.3f, -1f), plate }), 0f);
            Approx("one 0.1 m in front misses by 0.09",
                   (float)miss.Invoke(null, new object[] { new Vec3(0f, 0.9f, 1.2f, -1f), plate }), 0.09f);

            // A thrust straight through the middle: the blade spans the face, and
            // its tip, 0.5 m past the mid-plane, is the deepest point.
            var grip = new Vec3(0f, 0.5f, 1.2f, -1f);
            var tip = new Vec3(0f, 1.5f, 1.2f, -1f);
            object[] args = { grip, tip, plate, 0.04f, 0f, 0f };
            Check("a thrust through the face spans it", (bool)span.Invoke(null, args));
            object[] deepest = { grip, tip, plate, 1f, args[4], args[5], 0f };
            Approx("... deepest 0.5 m behind the mid-plane", (float)sided.Invoke(null, deepest), -0.5f);
            Approx("... at the tip", (float)deepest[6], 1f);

            object[] beside = { new Vec3(0.4f, 0.5f, 1.2f, -1f), new Vec3(0.4f, 1.5f, 1.2f, -1f), plate, 0.06f, 0f };
            Check("a blade 0.4 m to the side does not touch it", !(bool)touch.Invoke(null, beside));
            object[] through = { grip, tip, plate, 0.06f, 0f };
            Check("the thrust touches it", (bool)touch.Invoke(null, through));
            Approx("... where it crosses, half way", (float)through[4], 0.5f);
            object[] resting = { new Vec3(-0.3f, 0.955f, 1.2f, -1f), new Vec3(0.3f, 0.955f, 1.2f, -1f), plate, 0.06f, 0f };
            Check("a cut resting on the face touches it", (bool)touch.Invoke(null, resting));

            // TEST 335: the push turns the weapon about the hand, exactly, and the
            // hand never moves. A sword caught at the tip, pushed 0.1 m sideways:
            // the tip goes the 0.1 m, keeps its distance, stays in its plane.
            MatrixFrame hand = MatrixFrame.Identity;
            var bladeTip = new Vec3(0f, 0.9f, 0f, -1f);
            object[] cut = { hand, bladeTip, new Vec3(1f, 0f, 0f, -1f), 0.1f };
            push.Invoke(null, cut);
            hand = (MatrixFrame)cut[0];
            Vec3 tipAfter = hand.TransformToParent(bladeTip);
            Check("a tip hit: the hand stays put", hand.origin.Length < 1e-6f);
            Check("... the blade turns the tip the 0.1 m it was pushed", Math.Abs(tipAfter.x - 0.1f) < 1e-4f);
            Check("... at the blade's own length, in its plane",
                  Math.Abs(tipAfter.Length - 0.9f) < 1e-4f && Math.Abs(tipAfter.z) < 1e-4f);

            // A thrust straight into the face has no plane to turn in: it glances
            // off sideways, the tip ending on the face, the hand where it was.
            hand = MatrixFrame.Identity;
            hand.origin = grip;
            object[] stop = { hand, tip, new Vec3(0f, -1f, 0f, -1f), 0.01f + 0.04f + 0.005f + 0.5f };
            push.Invoke(null, stop);
            hand = (MatrixFrame)stop[0];
            Check("a thrust into the shield: the hand stays put", (hand.origin - grip).Length < 1e-6f);
            Check("... and the blade glances off, its tip on the face",
                  Math.Abs(hand.TransformToParent(new Vec3(0f, 1f, 0f, -1f)).y - 0.945f) < 1e-3f);

            // The first 0.12 m out from the hand does not collide: the hand may be
            // in a body, and no turn takes the hilt out of it.
            Vec3 start = (Vec3)from.Invoke(null, new object[] { new Vec3(0f, -0.1f, 0f, -1f), bladeTip, 0.12f });
            Check("the colliding blade starts 0.12 m out from the hand", Math.Abs(start.y - 0.12f) < 1e-5f);

            // TEST 315b: a kite's collision body - 0.55 wide, 1.2 tall, bowed 6 cm,
            // tilted 10 degrees in its own space - fitted back to its face.
            var cloud = new System.Collections.Generic.List<Vec3>();
            float tilt = 10f * (float)Math.PI / 180f;
            for (int i = 0; i <= 10; i++)
            {
                for (int j = 0; j <= 20; j++)
                {
                    float x = -0.275f + 0.055f * i;
                    float z = -0.6f + 0.06f * j;
                    float bow = 0.06f * (1f - (x / 0.275f) * (x / 0.275f));
                    foreach (float y in new[] { bow, bow - 0.02f })
                    {
                        cloud.Add(new Vec3(x, y * (float)Math.Cos(tilt) - z * (float)Math.Sin(tilt),
                                           y * (float)Math.Sin(tilt) + z * (float)Math.Cos(tilt), -1f));
                    }
                }
            }

            object[] fitted = { cloud, Vec3.Zero, Vec3.Zero, Vec3.Zero, Vec3.Zero, 0f, 0f, 0f };
            Check("a tilted, bowed kite fits", (bool)fit.Invoke(null, fitted));
            var face = new Vec3(0f, (float)Math.Cos(tilt), (float)Math.Sin(tilt), -1f);
            Check("... its normal is the face's, within 2 degrees",
                  Math.Abs(Vec3.DotProduct((Vec3)fitted[4], face)) > (float)Math.Cos(2f * Math.PI / 180f));
            Check("... 1.2 m long and 0.55 wide",
                  Math.Abs((float)fitted[5] - 0.6f) < 0.01f && Math.Abs((float)fitted[6] - 0.275f) < 0.01f);
            Check("... and only the bow and the board deep", (float)fitted[7] < 0.05f);

            // TEST 320: the weapon you see keeps up with the controller, never
            // faster than that plus 2 m/s - a stop is not slowed, a release glides.
            MethodInfo catchUp = collide.GetMethod("Catch", Priv, null,
                new[] { typeof(MatrixFrame), typeof(MatrixFrame), typeof(MatrixFrame), typeof(MatrixFrame),
                        typeof(Vec3), typeof(Vec3), typeof(float), typeof(float) }, null);
            if (catchUp == null)
            {
                Fail("VrCollide.Catch not found via reflection");
            }
            else
            {
                const float Tick = 1f / 90f;
                MatrixFrame at = MatrixFrame.Identity;
                MatrixFrame ahead = MatrixFrame.Identity;
                ahead.origin = new Vec3(0.1f, 0f, 0f, -1f);

                var bladeGrip = new Vec3(0f, -0.1f, 0f, -1f);
                var bladeEnd = new Vec3(0f, 0.9f, 0f, -1f);
                Func<MatrixFrame, MatrixFrame, MatrixFrame, MatrixFrame, MatrixFrame> step = (prev, want, prevCtl, ctl) =>
                    (MatrixFrame)catchUp.Invoke(null, new object[] { prev, want, prevCtl, ctl, bladeGrip, bladeEnd, Tick, 2f });

                Check("free air: the weapon is where the controller is",
                      (step(at, ahead, at, ahead).origin - ahead.origin).Length < 1e-5f);

                // TEST 335: a release turns the blade back - 90 degrees off, the
                // controller still: the tip glides 2 m/s, it does not flick.
                MatrixFrame bent = MatrixFrame.Identity;
                bent.rotation = (Mat3)typeof(VrMelee).Assembly.GetType("BannerlordVR.VR.VrWeight")
                    .GetMethod("Turn", Priv).Invoke(null, new object[] { Mat3.Identity, new Vec3(0f, 0f, 1.5708f, -1f) });
                MatrixFrame back = step(bent, at, at, at);
                float tipMoved = (back.TransformToParent(bladeEnd) - bent.TransformToParent(bladeEnd)).Length;
                Check("a release turns back gliding, not flicking", tipMoved < 2f * Tick * 1.15f && tipMoved > 0f);

                // TEST 323: the controller sweeps on 0.1 m while the shield turns
                // the blade back 6 degrees about the hand - the tip moves less than
                // the controller would carry it, so the turn is not slowed.
                MatrixFrame swept = ahead;
                swept.rotation = (Mat3)typeof(VrMelee).Assembly.GetType("BannerlordVR.VR.VrWeight")
                    .GetMethod("Turn", Priv).Invoke(null, new object[] { Mat3.Identity, new Vec3(0f, 0f, 0.1f, -1f) });
                MatrixFrame got = step(at, swept, at, ahead);
                Check("a stop that turns the blade is not slowed",
                      (got.origin - swept.origin).Length < 1e-5f && (got.rotation.f - swept.rotation.f).Length < 1e-4f);

                // TEST 940: a body held the hand 0.2 m back and let go - the hand
                // glides back like the turn does, it does not jump.
                MatrixFrame held = at;
                held.origin = new Vec3(-0.2f, 0f, 0f, -1f);
                float handMoved = (step(held, at, at, at).origin - held.origin).Length;
                Check("TEST 940: a held hand glides back, it does not jump",
                      handMoved > 0f && handMoved < 2f * Tick * 1.15f);
            }

            // TEST 314: the guard for where the blade lands, defender-local
            // (x right, y forward, z up from the chest).
            // By value: DefendUp is 4, which the enum also names AttackEnd.
            Func<Vec3, bool, bool, bool, string> pick = (local, stab, head, flip) =>
                ((Agent.UsageDirection)Convert.ToInt32(guardFor.Invoke(null, new object[] { local, stab, head, flip })))
                == Agent.UsageDirection.DefendUp
                    ? "DefendUp"
                    : guardFor.Invoke(null, new object[] { local, stab, head, flip }).ToString();
            var right = new Vec3(0.2f, 0.3f, 0f, -1f);
            var left = new Vec3(-0.2f, 0.3f, 0f, -1f);
            Check("a stab is met low", pick(right, true, false, false) == "DefendDown");
            Check("the head is guarded high", pick(right, false, true, false) == "DefendUp");
            Check("well above the chest is high", pick(new Vec3(0.2f, 0.3f, 0.4f, -1f), false, false, false) == "DefendUp");
            Check("a cut to the right is guarded right", pick(right, false, false, false) == "DefendRight");
            Check("a cut to the left is guarded left", pick(left, false, false, false) == "DefendLeft");
            Check("melee_ai_side_flip swaps them", pick(right, false, false, true) == "DefendLeft");

            var turned = (Vec3)spin.Invoke(null, new object[] { new Vec3(1f, 0f, 0f, -1f),
                                                                new Vec3(0f, 0f, (float)Math.PI / 2f, -1f) });
            Check("the look ahead turns the blade the way it turns",
                  Math.Abs(turned.x) < 1e-4f && Math.Abs(turned.y - 1f) < 1e-4f);
        }

        private static void WeaponWeightStops()
        {
            Section("weighted hands stop at the controller without overshoot");
            const BindingFlags Flags = BindingFlags.NonPublic | BindingFlags.Static;
            Type weight = typeof(VrMelee).Assembly.GetType("BannerlordVR.VR.VrWeight", true);
            MethodInfo spring = weight.GetMethod("Spring", Flags);
            MethodInfo springTurn = weight.GetMethod("SpringTurn", Flags);
            MethodInfo between = weight.GetMethod("Between", Flags);
            MethodInfo steps = weight.GetMethod("Steps", Flags);
            foreach (float dt in new[] { 1f / 120f, 1f / 90f, 1f / 45f, 1f / 30f, 1f / 20f, 1f / 15f, 0.1f })
            foreach (float omega in new[] { 6f, 30f, 95f, 220f })
            {
                int count = (int)steps.Invoke(null, new object[] { omega, dt });
                Check($"spring substeps stay stable at omega {omega}, dt {dt:F4}",
                    count >= 1 && omega * dt / count <= 0.200001f);
                Vec3 p = Vec3.Zero, v = new Vec3(100f, -30f, 20f);
                Mat3 r = Mat3.Identity;
                Vec3 w = new Vec3(30f, -100f, 20f);
                bool bounded = true;
                for (int frame = 0; frame < 240; frame++)
                {
                    // Flick, stop, reverse, change axis, then hold still to settle.
                    int phase = Math.Min(frame / 20, 3);
                    Vec3 target = phase == 0 ? new Vec3(0.3f, 0f, 0f)
                        : phase == 1 ? new Vec3(-0.1f, 0f, 0f)
                        : phase == 2 ? new Vec3(0.1f, 0.2f, -0.1f) : Vec3.Zero;
                    Mat3 targetR = RotAbout(Mat3.Identity,
                        phase < 2 ? new Vec3(0f, 0f, 1f) : new Vec3(1f, 0f, 0f),
                        phase == 0 ? 2.5f : phase == 1 ? -2.5f : phase == 2 ? 1.2f : 0f);
                    Vec3 error = target - p;
                    Vec3 turnError = (Vec3)between.Invoke(null, new object[] { r, targetR });
                    object[] move = { p, v, target, omega, 0.75f, dt, true };
                    object[] rotate = { r, w, targetR, omega, 0.75f, dt, true };
                    spring.Invoke(null, move);
                    springTurn.Invoke(null, rotate);
                    Vec3 step = (Vec3)move[0] - p;
                    Vec3 turnStep = (Vec3)between.Invoke(null, new object[] { r, (Mat3)rotate[0] });
                    bounded &= step.Length <= error.Length + 1e-5f
                        && turnStep.Length <= turnError.Length + 1e-4f
                        && Vec3.DotProduct(step, error) >= -1e-6f
                        && Vec3.DotProduct(turnStep, turnError) >= -1e-6f
                        && Vec3.CrossProduct(step, error).Length < 1e-5f
                        && Vec3.CrossProduct(turnStep, turnError).Length < 1e-4f;
                    p = (Vec3)move[0];
                    v = (Vec3)move[1];
                    r = (Mat3)rotate[0];
                    w = (Vec3)rotate[1];
                }
                Check($"no position or rotation overshoot at omega {omega}, dt {dt:F4}", bounded);
                Check($"settles at the controller at omega {omega}, dt {dt:F4}",
                    p.Length < 0.001f
                    && ((Vec3)between.Invoke(null, new object[] { r, Mat3.Identity })).Length < 0.001f);
            }

            // The shared finger spring must remain stable without the hand's overshoot clamp.
            var hitchTarget = new Vec3(0.1f, 0f, 0f);
            object[] hitch = { Vec3.Zero, Vec3.Zero, hitchTarget, 220f, 0.75f, 0.1f, false };
            spring.Invoke(null, hitch);
            Check("a stiff spring survives a 100 ms hitch without relying on the overshoot guard",
                (((Vec3)hitch[0]) - hitchTarget).Length < 0.001f && ((Vec3)hitch[1]).Length < 0.001f);
        }

        private static void OriginalWeaponWeight()
        {
            Section("original weapon momentum can be switched live without changing IK or holsters");
            const BindingFlags Flags = BindingFlags.NonPublic | BindingFlags.Static;
            Type weight = typeof(VrWeaponHands).Assembly.GetType("BannerlordVR.VR.VrWeight", true);
            Array hands = (Array)weight.GetField("_hands", Flags).GetValue(null);
            Array savedHands = (Array)hands.Clone();
            PropertyInfo original = weight.GetProperty("Original", Flags);
            bool savedOriginal = (bool)original.GetValue(null);
            PropertyInfo anchor = typeof(VrCameraDriver).GetProperty("Anchor");
            object savedAnchor = anchor.GetValue(null);
            var saved = new Dictionary<FieldInfo, object>();
            foreach (string name in new[] { "_tick", "_dt", "_stamp", "_mission", "_gripping", "_xbowBoth", "_mounted" })
            {
                FieldInfo field = weight.GetField(name, Flags);
                saved[field] = field.GetValue(null);
            }
            bool improvedIk = VrArmIk.ImprovedIk, dynamicLength = VrArmIk.DynamicLength, holsters = VrHolster.Enabled;
            float armScale = VrArmIk.ArmScale;
            try
            {
                anchor.SetValue(null, MatrixFrame.Identity);
                foreach (string name in new[] { "_gripping", "_xbowBoth", "_mounted" }) weight.GetField(name, Flags).SetValue(null, false);
                for (int i = 0; i < hands.Length; i++) hands.SetValue(Activator.CreateInstance(savedHands.GetValue(i).GetType(), true), i);
                foreach (bool legacy in new[] { true, false, true })
                {
                    weight.GetMethod("SetOriginal", Flags).Invoke(null, new object[] { legacy });
                    Check("changing weight mode clears old spring state", hands.GetValue(0).GetType().GetField("Item").GetValue(hands.GetValue(0)) == null);
                    foreach (HandRole role in new[] { HandRole.Main, HandRole.Off })
                    {
                        object hand = Activator.CreateInstance(savedHands.GetValue((int)role).GetType(), true);
                        Type ht = hand.GetType();
                        void Set(string name, object value) => ht.GetField(name).SetValue(hand, value);
                        hands.SetValue(hand, (int)role);
                        Vec3 start = new Vec3(0.001f, 0f, 0f), velocity = new Vec3(-1f, 0f, 0f);
                        Mat3 rotation = RotAbout(Mat3.Identity, new Vec3(0f, 0f, 1f), 0.001f);
                        Vec3 angular = new Vec3(0f, 0f, -1f);
                        const float dt = 1f / 90f, omega = 6f, damp = 0.75f;
                        Set("Item", "original_weight_check"); Set("Snap", false); Set("SteppedTick", 99L);
                        Set("P", start); Set("V", velocity); Set("R", rotation); Set("W", angular);
                        Set("PosOmega", omega); Set("RotOmega", omega); Set("Damp", damp);
                        weight.GetField("_tick", Flags).SetValue(null, 100L);
                        weight.GetField("_dt", Flags).SetValue(null, dt);
                        object[] args = { role, MatrixFrame.Identity };
                        weight.GetMethod("Follow", Flags).Invoke(null, args);
                        MatrixFrame actual = (MatrixFrame)args[1];
                        if (legacy)
                        {
                            // The pre-overshoot-fix spring, one stable substep at this omega/dt.
                            Vec3 expectedV = velocity + (-start * (omega * omega) - velocity * (2f * damp * omega)) * dt;
                            Vec3 error = (Vec3)weight.GetMethod("Between", Flags).Invoke(null, new object[] { rotation, Mat3.Identity });
                            Vec3 expectedW = angular + (error * (omega * omega) - angular * (2f * damp * omega)) * dt;
                            Mat3 expectedR = (Mat3)weight.GetMethod("Turn", Flags).Invoke(null, new object[] { rotation, expectedW * dt });
                            Check(role + " original mode matches the old position and rotation springs",
                                (actual.origin - (start + expectedV * dt)).Length < 1e-5f
                                && (actual.rotation.f - expectedR.f).Length < 1e-5f && actual.origin.x < 0f);
                        }
                        else
                            Check(role + " current mode stops the same momentum at the controller",
                                actual.origin.Length < 1e-6f && (actual.rotation.f - Mat3.Identity.f).Length < 1e-5f);
                    }
                }
                Check("switching weight modes preserves IK and holster fixes", VrArmIk.ImprovedIk == improvedIk
                    && VrArmIk.DynamicLength == dynamicLength && VrArmIk.ArmScale == armScale && VrHolster.Enabled == holsters);
            }
            finally
            {
                original.SetValue(null, savedOriginal);
                Array.Copy(savedHands, hands, hands.Length);
                anchor.SetValue(null, savedAnchor);
                foreach (var state in saved) state.Key.SetValue(null, state.Value);
            }
        }

        private static void WeaponWeight()
        {
            Section("weapon weight (TEST 309) and frame blade (TEST 311)");

            Type weight = typeof(VrMelee).Assembly.GetType("BannerlordVR.VR.VrWeight");
            Func<string, MethodInfo> get = name =>
                weight?.GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static);

            MethodInfo spring = get("Spring"), turnSpring = get("SpringTurn"), between = get("Between"),
                       turn = get("Turn"), sag = get("Sag");
            if (spring == null || turnSpring == null || between == null || turn == null || sag == null)
            {
                Fail("VrWeight helpers not found via reflection");
                return;
            }

            // A step of 0.1 m: settles, overshoots under 10% at zeta 0.75, and is
            // stable with a 0.1 s hitch at omega 90.
            var p = Vec3.Zero;
            var v = Vec3.Zero;
            var target = new Vec3(0.1f, 0f, 0f, -1f);
            float peak = 0f;
            for (int i = 0; i < 90; i++)
            {
                object[] args = { p, v, target, 30f, 0.75f, 1f / 90f, false };
                spring.Invoke(null, args);
                p = (Vec3)args[0];
                v = (Vec3)args[1];
                peak = Math.Max(peak, p.x);
            }

            Check("spring settles on the target", Math.Abs(p.x - 0.1f) < 1e-3f);
            Check("spring overshoot under 10% at zeta 0.75", peak < 0.11f);

            object[] hitch = { Vec3.Zero, Vec3.Zero, target, 90f, 0.75f, 0.1f, false };
            spring.Invoke(null, hitch);
            Check("spring stable through a 0.1 s hitch at omega 90", Math.Abs(((Vec3)hitch[0]).x) < 0.2f);

            // Between / Turn are inverses, at a small angle, a large one and 180.
            Mat3 a = Mat3.Identity;
            a.RotateAboutUp(0.7f);
            a.RotateAboutSide(-0.3f);
            foreach (float angle in new[] { 0.01f, 1.9f, (float)Math.PI })
            {
                Vec3 rv = new Vec3(0.3f, -0.5f, 0.8f, -1f).NormalizedCopy() * angle;
                var b = (Mat3)turn.Invoke(null, new object[] { a, rv });
                var back = (Vec3)between.Invoke(null, new object[] { a, b });
                var again = (Mat3)turn.Invoke(null, new object[] { a, back });
                Check(string.Format("between/turn round trip at {0:F2} rad", angle),
                      (again.f - b.f).Length < 1e-3f && (again.u - b.u).Length < 1e-3f);
            }

            // The rotation spring brings a turned hand back.
            Mat3 r = (Mat3)turn.Invoke(null, new object[] { Mat3.Identity, new Vec3(0f, 0f, 1f, -1f) });
            Vec3 w = Vec3.Zero;
            for (int i = 0; i < 90; i++)
            {
                object[] args = { r, w, Mat3.Identity, 30f, 0.75f, 1f / 90f, true };
                turnSpring.Invoke(null, args);
                r = (Mat3)args[0];
                w = (Vec3)args[1];
            }

            Check("rotation spring settles", ((Vec3)between.Invoke(null, new object[] { r, Mat3.Identity })).Length < 1e-2f);

            // TEST 304e: the two-hand ease - half way is half the angle.
            MethodInfo blend = get("Blend");
            if (blend == null)
            {
                Fail("VrWeight.Blend not found via reflection");
            }
            else
            {
                Mat3 to = (Mat3)turn.Invoke(null, new object[] { a, new Vec3(0f, 0.6f, 0.8f, -1f) });
                var start = (Mat3)blend.Invoke(null, new object[] { a, to, 0f });
                var end = (Mat3)blend.Invoke(null, new object[] { a, to, 1f });
                var half = (Mat3)blend.Invoke(null, new object[] { a, to, 0.5f });
                Check("blend 0 is the start, 1 the end",
                      (start.f - a.f).Length < 1e-4f && (end.f - to.f).Length < 1e-3f && (end.u - to.u).Length < 1e-3f);
                Approx("blend 0.5 is half the angle",
                       ((Vec3)between.Invoke(null, new object[] { a, half })).Length, 0.5f);
            }

            // Sag: a level blade tips DOWN, clamped; a vertical one does not droop.
            var down = new Vec3(0f, 0f, -1f, -1f);
            var level = new Vec3(0f, 1f, 0f, -1f);
            var sagged = (Vec3)sag.Invoke(null, new object[] { level, down, 3f, 0.35f, 36f, 25f * (float)Math.PI / 180f });
            var tip = (Mat3)turn.Invoke(null, new object[] { Mat3.Identity, sagged });
            Check("a level heavy blade tips down", tip.TransformToParent(level).z < -0.1f);
            Approx("greatsword sag one-handed (deg)", sagged.Length * 180f / (float)Math.PI,
                   3f * 9.81f * 0.35f / 36f * 180f / (float)Math.PI);

            var huge = (Vec3)sag.Invoke(null, new object[] { level, down, 30f, 1f, 36f, 25f * (float)Math.PI / 180f });
            Approx("sag is clamped (deg)", huge.Length * 180f / (float)Math.PI, 25f);

            var upright = (Vec3)sag.Invoke(null, new object[] { new Vec3(0f, 0f, 1f, -1f), down, 3f, 0.35f, 36f, 1f });
            Check("a vertical blade does not droop", upright.Length < 1e-4f);

            // TEST 304f: the main fist's line mirrored into the off hand - across the
            // body's side axis, and back again to where it started.
            MethodInfo mirror = typeof(VrMelee).Assembly.GetType("BannerlordVR.VR.VrTwoHand")?
                .GetMethod("Mirror", BindingFlags.NonPublic | BindingFlags.Static);
            if (mirror == null)
            {
                Fail("VrTwoHand.Mirror not found via reflection");
            }
            else
            {
                var line = new Vec3(0.3f, -0.2f, 0.9f, -1f);
                Expect("mirror with identity rests negates side",
                       (Vec3)mirror.Invoke(null, new object[] { Mat3.Identity, Mat3.Identity, line }),
                       new Vec3(-0.3f, -0.2f, 0.9f, -1f));

                Mat3 restR = Mat3.Identity;
                restR.RotateAboutUp(0.8f);
                restR.RotateAboutForward(-0.5f);
                Mat3 restL = Mat3.Identity;
                restL.RotateAboutSide(1.1f);
                var there = (Vec3)mirror.Invoke(null, new object[] { restR, restL, line });
                var back = (Vec3)mirror.Invoke(null, new object[] { restL, restR, there });
                Expect("mirror there and back is the same line", back, line);
            }

            // TEST 304h: the slide stops short of the butt, the head and the off hand.
            MethodInfo bounds = typeof(VrMelee).Assembly.GetType("BannerlordVR.VR.VrTwoHand")?
                .GetMethod("SlideBounds", BindingFlags.NonPublic | BindingFlags.Static);
            if (bounds == null)
            {
                Fail("VrTwoHand.SlideBounds not found via reflection");
            }
            else
            {
                // Hand at 0: butt 0.2 behind, tip 1.4 ahead, off hand 0.4 ahead.
                object[] ahead = { 0f, -0.2f, 1.4f, 0.4f, 1f, 0f, 0f };
                bounds.Invoke(null, ahead);
                Approx("off hand ahead: hand stops 0.12 short of it", -(float)ahead[5], 0.28f);
                Approx("off hand ahead: hand stops 0.05 short of the butt", -(float)ahead[6], -0.15f);

                // Off hand 0.3 behind: the hand may go up to 0.25 short of the tip.
                object[] behind = { 0f, -0.5f, 1.4f, -0.3f, -1f, 0f, 0f };
                bounds.Invoke(null, behind);
                Approx("off hand behind: hand stops short of the head", -(float)behind[5], 1.15f);
                Approx("off hand behind: hand stops 0.12 short of it", -(float)behind[6], -0.18f);
            }

            // TEST 920: the off fist is held on the weapon, never in the air past an end.
            MethodInfo onWeapon = typeof(VrMelee).Assembly.GetType("BannerlordVR.VR.VrTwoHand")?
                .GetMethod("OnWeapon", BindingFlags.NonPublic | BindingFlags.Static);
            if (onWeapon == null)
            {
                Fail("VrTwoHand.OnWeapon not found via reflection");
            }
            else
            {
                // A sword: pommel 0.10 behind the main fist, tip 0.80 ahead.
                Approx("on weapon: a fist 0.25 behind the pommel lands on it",
                       (float)onWeapon.Invoke(null, new object[] { -0.35f, -0.10f, 0.80f }), -0.06f);
                Approx("on weapon: a fist past the tip lands short of it",
                       (float)onWeapon.Invoke(null, new object[] { 1.2f, -0.10f, 0.80f }), 0.76f);
                Approx("on weapon: a fist on the blade stays put",
                       (float)onWeapon.Invoke(null, new object[] { 0.4f, -0.10f, 0.80f }), 0.4f);
                Approx("on weapon: shorter than a fist holds the middle",
                       (float)onWeapon.Invoke(null, new object[] { 0.3f, 0f, 0.05f }), 0.025f);
            }

            // TEST 460: the haft is the mesh's own z, signed like the box's axis,
            // unless the mesh is not along its z at all.
            MethodInfo haft = typeof(VrMelee).Assembly.GetType("BannerlordVR.VR.VrTwoHand")?
                .GetMethod("HaftAxis", BindingFlags.NonPublic | BindingFlags.Static);
            if (haft == null)
            {
                Fail("VrTwoHand.HaftAxis not found via reflection");
            }
            else
            {
                var box = new Vec3(0f, 0f, 1f);
                float tiltRad = 3.1f * (float)(Math.PI / 180.0);
                var tilted = new Vec3(0f, (float)Math.Sin(tiltRad), (float)Math.Cos(tiltRad));

                object[] near = { box, tilted * 2f, 0f };
                Expect("haft: a 3.1 deg tilt is the mesh's z, unit length", (Vec3)haft.Invoke(null, near), tilted);
                Check("haft: the tilt is reported in degrees (" + ((float)near[2]).ToString("F3") + ")",
                      Math.Abs((float)near[2] - 3.1f) < 0.01f);

                object[] flipped = { box, tilted * -1f, 0f };
                Expect("haft: a flipped mesh z is signed like the box", (Vec3)haft.Invoke(null, flipped), tilted);

                object[] across = { box, new Vec3(1f, 0f, 0f), 0f };
                Expect("haft: a mesh z 90 deg off keeps the box's axis", (Vec3)haft.Invoke(null, across), box);
            }

            // TEST 465: the draw is the arrow less the tip past the rest; no limit
            // before the arrow is measured.
            MethodInfo maxDraw = typeof(VrBow).GetMethod("MaxDraw", BindingFlags.NonPublic | BindingFlags.Static);
            if (maxDraw == null)
            {
                Fail("VrBow.MaxDraw not found via reflection");
            }
            else
            {
                Approx("bow: a 0.97 m arrow draws to 0.91 m", (float)maxDraw.Invoke(null, new object[] { 0.97f, 0.06f }), 0.91f);
                Check("bow: no arrow measured, no limit", (float)maxDraw.Invoke(null, new object[] { 0f, 0.06f }) > 100f);
            }

            // controls_swap_trigger_grip: values and button bits trade places, the
            // rest of the bits stay.
            MethodInfo swap = typeof(VrMelee).Assembly.GetType("BannerlordVR.Interop.NativeMethods")?
                .GetMethod("SwapTriggerAndGrip", BindingFlags.NonPublic | BindingFlags.Static);
            if (swap == null)
            {
                Fail("NativeMethods.SwapTriggerAndGrip not found via reflection");
            }
            else
            {
                var hand = new BannerlordVR.Interop.BvrHandState
                {
                    Trigger = 0.9f,
                    Grip = 0.1f,
                    Buttons = (int)BannerlordVR.Interop.BvrButton.Trigger | (int)BannerlordVR.Interop.BvrButton.Menu,
                };
                object[] args = { hand };
                swap.Invoke(null, args);
                var swapped = (BannerlordVR.Interop.BvrHandState)args[0];
                Check("trigger and grip swap values and bits", swapped.Trigger == 0.1f && swapped.Grip == 0.9f
                      && swapped.Buttons == ((int)BannerlordVR.Interop.BvrButton.Grip | (int)BannerlordVR.Interop.BvrButton.Menu));
            }

            // TEST 311: the enemy blade from the item frame runs from its origin
            // along the frame's up axis.
            MethodInfo frameBlade = typeof(VrBlade).GetMethod("FrameBlade", BindingFlags.NonPublic | BindingFlags.Static);
            if (frameBlade == null)
            {
                Fail("VrBlade.FrameBlade not found via reflection");
                return;
            }

            Mat3 frameRot = Mat3.Identity;
            frameRot.RotateAboutSide(0.5f);
            var frame = new MatrixFrame(frameRot, new Vec3(0.02f, -0.01f, 0.03f, -1f));
            object[] blade = { frame, 1.1f, Vec3.Zero, Vec3.Zero };
            frameBlade.Invoke(null, blade);
            Expect("frame blade grip is the frame origin", (Vec3)blade[2], frame.origin);
            Expect("frame blade tip is origin + u x length", (Vec3)blade[3],
                   frame.origin + frameRot.u.NormalizedCopy() * 1.1f);
        }

        /// <summary>TEST 371-373: the release solve, the throw's aim, the
        /// crossbow string's 2 s, and the two-handed hold.</summary>
        private static void ThrowAndCrossbow()
        {
            Section("throwing and the crossbow (TEST 371-373)");

            const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Static;
            Type throwType = typeof(VrSkinnedWeapon).Assembly.GetType("BannerlordVR.VR.VrThrow");
            Type xbowType = typeof(VrSkinnedWeapon).Assembly.GetType("BannerlordVR.VR.VrCrossbow");
            MethodInfo solve = throwType?.GetMethod("Solve", Priv);
            MethodInfo ballistic = throwType?.GetMethod("Ballistic", Priv);
            MethodInfo bend = throwType?.GetMethod("Bend", Priv);
            MethodInfo span = xbowType?.GetMethod("Span", Priv);
            MethodInfo align = xbowType?.GetMethod("Align", Priv);
            if (solve == null || ballistic == null || bend == null || span == null || align == null)
            {
                Fail("VrThrow.Solve/Ballistic/Bend or VrCrossbow.Span/Align not found via reflection");
                return;
            }

            Func<Vec3, Vec3, float> degrees = (a, b) => (float)(Math.Acos(Math.Max(-1f, Math.Min(1f,
                Vec3.DotProduct(a.NormalizedCopy(), b.NormalizedCopy())))) * 180.0 / Math.PI);

            // A throw at 90 Hz: the hand speeds up to 8 m/s along `along`, then
            // slows to 5 m/s over the last 30 ms before the hand opens.
            Vec3 along = new Vec3(0.6f, 0.7f, 0.39f).NormalizedCopy();
            var times = new float[24];
            var vels = new Vec3[24];
            for (int k = 0; k < 24; k++)
            {
                times[k] = k / 90f;
                float s = k < 21 ? 8f * (k + 1) / 21f : 8f - (k - 20) * 1f;
                Vec3 wobble = new Vec3(0.02f * (k % 3 - 1), -0.02f * (k % 2), 0f);
                vels[k] = along * s + wobble;
            }

            object[] args = { times, vels, 24, 23 / 90f, 0.1f, 0f, Vec3.Zero };
            bool solved = (bool)solve.Invoke(null, args);
            float peak = (float)args[5];
            Vec3 dir = (Vec3)args[6];
            Check("the release reads the swing's peak, not the slower release frame (got "
                  + peak.ToString("F2") + " m/s)", solved && Math.Abs(peak - 8f) < 0.1f);
            Check("the release flies along the swing, within 2 deg (got " + degrees(dir, along).ToString("F2") + ")",
                  solved && degrees(dir, along) < 2f);

            // The low arc: a missile launched along the solve lands on the target.
            Vec3 target = new Vec3(20f, 5f, 1.5f);
            object[] bArgs = { target, 25f, 9.81f, Vec3.Zero };
            bool reach = (bool)ballistic.Invoke(null, bArgs);
            Vec3 launch = (Vec3)bArgs[3];
            Vec3 p = Vec3.Zero, v = launch * 25f;
            float flat = (float)Math.Sqrt(target.x * target.x + target.y * target.y);
            for (int k = 0; k < 200000 && (float)Math.Sqrt(p.x * p.x + p.y * p.y) < flat; k++)
            {
                v.z -= 9.81f * 1e-5f;
                p += v * 1e-5f;
            }
            Check("a launch along the ballistic solve lands within 1 cm (missed by "
                  + (p - target).Length.ToString("F3") + " m)", reach && (p - target).Length < 0.01f);
            object[] far = { new Vec3(500f, 0f, 0f), 25f, 9.81f, Vec3.Zero };
            Check("out of reach has no solve", !(bool)ballistic.Invoke(null, far));

            // The assist's bend is capped, and a small miss is corrected fully.
            const float FiveDeg = (float)(5.0 * Math.PI / 180.0);
            Vec3 hand = new Vec3(1f, 0f, 0f);
            Vec3 tenOff = new Vec3((float)Math.Cos(0.1745), (float)Math.Sin(0.1745), 0f);
            Vec3 threeOff = new Vec3((float)Math.Cos(0.0524), 0f, (float)Math.Sin(0.0524));
            Vec3 bent = (Vec3)bend.Invoke(null, new object[] { hand, tenOff, FiveDeg });
            Vec3 full = (Vec3)bend.Invoke(null, new object[] { hand, threeOff, FiveDeg });
            Check("a throw 10 deg off its target is bent only 5 (got " + degrees(hand, bent).ToString("F2") + ")",
                  Math.Abs(degrees(hand, bent) - 5f) < 0.05f && degrees(bent, tenOff) < 5.05f);
            Check("a throw 3 deg off its target goes onto it", degrees(full, threeOff) < 0.01f);

            // The string: never faster than full in 2 s, forward at once.
            float s0 = 0f, maxStep = 0f, atOne = -1f;
            const float Dt = 1f / 90f;
            for (int k = 1; k <= 200; k++)
            {
                float next = (float)span.Invoke(null, new object[] { s0, 1f, Dt, 2f });
                maxStep = Math.Max(maxStep, next - s0);
                s0 = next;
                if (atOne < 0f && s0 >= 1f)
                    atOne = k * Dt;
            }
            Check("the string never rises faster than full-in-2 s", maxStep <= Dt / 2f + 1e-6f);
            Check("a steady full pull latches after 2.0 s (got " + atOne.ToString("F3") + " s)",
                  Math.Abs(atOne - 2f) < 0.02f);
            float half = (float)span.Invoke(null, new object[] { 0.6f, 0.3f, Dt, 2f });
            Check("the string follows the hand forward at once", Near(half, 0.3f));

            // The rifle hold: the right hand stays, the fore-stock aims at the left.
            MatrixFrame frame = MatrixFrame.Identity;
            frame.rotation.RotateAboutUp(0.4f);
            frame.origin = new Vec3(1f, 2f, 1.2f);
            Vec3 foreLocal = new Vec3(0f, 0.02f, 0.5f);
            Vec3 left = new Vec3(1.3f, 2.4f, 1.5f);
            MatrixFrame held = (MatrixFrame)align.Invoke(null,
                new object[] { frame, frame.origin, frame.TransformToParent(foreLocal), left });
            Vec3 fore = held.TransformToParent(foreLocal);
            float off = Vec3.CrossProduct((fore - held.origin).NormalizedCopy(), (left - held.origin).NormalizedCopy()).Length;
            float det = Vec3.DotProduct(Vec3.CrossProduct(held.rotation.s, held.rotation.f), held.rotation.u);
            Check("two hands: the grip stays on the right hand", (held.origin - frame.origin).Length < 1e-4f);
            Check("two hands: the fore-stock lies on the line to the left hand (" + (off * 1000f).ToString("F2")
                  + " mrad)", off < 1e-3f && Vec3.DotProduct(fore - held.origin, left - held.origin) > 0f);
            Check("two hands: still a rotation", Math.Abs(det - 1f) < 1e-3f);

            // A second hand keeps its fitted stock finger hold until grip release.
            MethodInfo stockGrip = xbowType.GetMethod("TryMainGrip", Priv);
            FieldInfo owned = xbowType.GetField("_owned", Priv);
            FieldInfo fitted = xbowType.GetField("_haveMainGrip", Priv);
            FieldInfo holds = xbowType.GetField("_hold", Priv);
            FieldInfo point = xbowType.GetField("_mainGripPoint", Priv);
            bool wasOwned = (bool)owned.GetValue(null), wasFitted = (bool)fitted.GetValue(null);
            bool[] handHolds = (bool[])holds.GetValue(null);
            int mainSide = (int)VrHandSlots.MainController;
            bool wasHolding = handHolds[mainSide];
            Vec3 wasPoint = (Vec3)point.GetValue(null);
            try
            {
                owned.SetValue(null, true);
                fitted.SetValue(null, true);
                handHolds[mainSide] = true;
                point.SetValue(null, new Vec3(0.02f, 0f, 0f));
                object[] gripArgs = { VrHandSlots.MainController, Vec3.Zero, Vec3.Zero, null };
                Check("crossbow second-hand fingers hold the captured stock line",
                    (bool)stockGrip.Invoke(null, gripArgs) && Near(((Vec3)gripArgs[1]).x, 0.02f));
                handHolds[mainSide] = false;
                Check("crossbow second-hand finger hold ends on release",
                    !(bool)stockGrip.Invoke(null, gripArgs));
            }
            finally
            {
                owned.SetValue(null, wasOwned);
                fitted.SetValue(null, wasFitted);
                handHolds[mainSide] = wasHolding;
                point.SetValue(null, wasPoint);
            }

            // TEST 375: the stock's body - beside it is in reach, past its end is not.
            MethodInfo toSegment = xbowType.GetMethod("ToSegment", Priv);
            if (toSegment == null)
            {
                Fail("VrCrossbow.ToSegment not found via reflection");
                return;
            }

            Vec3 butt = new Vec3(0f, 0f, -0.3f), front = new Vec3(0f, 0f, 0.6f);
            object[] beside = { new Vec3(0.05f, 0f, 0.2f), butt, front, 0f };
            object[] past = { new Vec3(0f, 0f, 0.9f), butt, front, 0f };
            float dBeside = (float)toSegment.Invoke(null, beside);
            float dPast = (float)toSegment.Invoke(null, past);
            Check("a hand 5 cm beside the stock is 5 cm off its body, 0.5 m along it",
                  Near(dBeside, 0.05f) && Near((float)beside[3], 0.5f));
            Check("a hand 0.3 m past the stock's front is 0.3 m off it (the end, not the line)",
                  Near(dPast, 0.3f) && Near((float)past[3], 0.9f));

            // TEST 560: the crossbow on a palm. A left hand bone at 1.1x scale,
            // turned: in its own frame the palm faces +y, the fingers run +x, the
            // thumb is on +z. Turned so the palm faces the sky, the crossbow sits
            // upright; its stock runs through the channel toward the thumb.
            MethodInfo palmItem = xbowType.GetMethod("PalmItem", Priv);
            if (palmItem == null)
            {
                Fail("VrCrossbow.PalmItem not found via reflection");
                return;
            }

            // Local +y (the palm) onto world up; s x f = u.
            float c7 = (float)Math.Cos(0.7), s7 = (float)Math.Sin(0.7);
            MatrixFrame bone = new MatrixFrame(
                new Mat3(new Vec3(c7, s7, 0f) * 1.1f, new Vec3(0f, 0f, 1f) * 1.1f, new Vec3(s7, -c7, 0f) * 1.1f),
                new Vec3(3f, -2f, 1.4f));
            Vec3 channel = new Vec3(0.08f, 0.015f, 0f);
            Vec3 palmUp = new Vec3(0f, 1f, 0f), fingersX = new Vec3(1f, 0f, 0f), thumbZ = new Vec3(0f, 0f, 1f);
            MatrixFrame onPalm = (MatrixFrame)palmItem.Invoke(null,
                new object[] { bone, channel, palmUp, fingersX, thumbZ, 0.36f, 0f, 0f });
            Vec3 thumbWorld = bone.rotation.TransformToParent(thumbZ).NormalizedCopy();
            float palmDet = Vec3.DotProduct(Vec3.CrossProduct(onPalm.rotation.s, onPalm.rotation.f), onPalm.rotation.u);
            Check("palm up: the crossbow's top faces the sky (" + degrees(onPalm.rotation.f, Vec3.Up).ToString("F2") + " deg)",
                  degrees(onPalm.rotation.f, Vec3.Up) < 0.5f);
            Check("palm up: a unit right-handed frame through a 1.1x hand (det " + palmDet.ToString("F4") + ")",
                  Math.Abs(palmDet - 1f) < 1e-3f && Math.Abs(onPalm.rotation.u.Length - 1f) < 1e-4f);
            Check("palm up: the muzzle points past the thumb", degrees(onPalm.rotation.u, thumbWorld) < 0.5f);
            Check("palm up: 0.36 m up the stock is the palm channel",
                  (onPalm.TransformToParent(new Vec3(0f, 0f, 0.36f)) - bone.TransformToParent(channel)).Length < 1e-4f);

            MatrixFrame diagonal = (MatrixFrame)palmItem.Invoke(null,
                new object[] { bone, channel, palmUp, fingersX, thumbZ, 0.36f, 0.35f, 0f });
            Check("diagonal: the stock turns 20 deg toward the fingers, the top stays up",
                  Math.Abs(degrees(diagonal.rotation.u, thumbWorld) - 20.05f) < 0.1f
                  && Vec3.DotProduct(diagonal.rotation.u, bone.rotation.TransformToParent(fingersX)) > 0f
                  && degrees(diagonal.rotation.f, Vec3.Up) < 0.5f);
        }

        private static void CrossbowCalibration()
        {
            Section("crossbow calibration survives saving and closing the tool");
            const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
            Type skin = typeof(VrSkinnedWeapon);
            Type heldType = skin.GetNestedType("Held", BindingFlags.NonPublic);
            Type xbow = skin.Assembly.GetType("BannerlordVR.VR.VrCrossbow", true);
            var held = (Array)skin.GetField("_held", flags).GetValue(null);
            var last = (Array)skin.GetField("_toolLast", flags).GetValue(null);
            var poses = (Dictionary<string, float[]>)skin.GetField("_poses", flags).GetValue(null);
            var config = (Dictionary<string, string>)typeof(VrConfig).GetField("Values", flags).GetValue(null);
            var oldConfig = new Dictionary<string, string>(config);
            var oldPoses = new Dictionary<string, float[]>(poses);
            var path = typeof(VrConfig).GetProperty("Path");
            var shipped = typeof(VrConfig).GetField("_shipped", flags);
            string oldPath = VrConfig.Path, oldShipped = (string)shipped.GetValue(null);
            var profile = skin.GetField("_profile", flags);
            object oldProfile = profile.GetValue(null), oldHeld = held.GetValue(0), oldLast = last.GetValue(0);
            var palmEver = xbow.GetField("_palmEver", flags);
            object oldPalmEver = palmEver.GetValue(null);
            string root = Path.Combine(Path.GetTempPath(), "bvr-crossbow-calibration-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                path.SetValue(null, Path.Combine(root, "personal.cfg"));
                shipped.SetValue(null, Path.Combine(root, "defaults.cfg"));
                palmEver.SetValue(null, true); // A previous automatic hold must not override the edit or finger fit.
                object h = Activator.CreateInstance(heldType, true);
                heldType.GetField("Class").SetValue(h, "Crossbow");
                heldType.GetField("Ranged").SetValue(h, true);
                heldType.GetField("Frozen").SetValue(h, true);
                heldType.GetField("ItemLocal").SetValue(h, MatrixFrame.Identity);
                ((List<MetaMesh>)heldType.GetField("Copies").GetValue(h)).Add(null);
                held.SetValue(h, 0);
                last.SetValue(h, 0);
                var command = skin.GetMethod("ToolCommand", flags);
                var snapshot = skin.GetMethod("ToolSnapshot", flags);
                float[] edit = { 0.284f, -0.005f, -0.124f, 124.9f, 128.7f, -214f };
                for (int p = 0; p <= 2; p++)
                {
                    profile.SetValue(null, p);
                    foreach (var save in new[] { BvrToolCommand.SaveItem, BvrToolCommand.SaveClass })
                    {
                        heldType.GetField("ItemId").SetValue(h, "calibration_test_crossbow_" + p + "_" + save);
                        command.Invoke(null, new object[] { 0, BvrToolCommand.Adjust, edit });
                        MatrixFrame preview = (MatrixFrame)heldType.GetField("Frame").GetValue(h);
                        string status = (string)command.Invoke(null, new object[] { 0, save, edit });
                        Check("crossbow " + save + " profile " + p + " reports saved", status.StartsWith("Saved"));
                        poses.Clear();
                        config.Clear();
                        typeof(VrConfig).GetMethod("ReadInto", flags).Invoke(null, new object[] { VrConfig.Path });
                        skin.GetMethod("Refresh", flags).Invoke(null, null);
                        Check("crossbow " + save + " profile " + p + " resolves the saved scope",
                            ((string)heldType.GetField("PoseKey").GetValue(h)).StartsWith(
                                save == BvrToolCommand.SaveItem ? "fitem:" : "fclass:"));
                        float[] loaded = new float[6];
                        snapshot.Invoke(null, new object[] { 0, loaded, null });
                        Check("crossbow " + save + " profile " + p + " reloads all six values", Array.TrueForAll(
                            new[] { 0, 1, 2, 3, 4, 5 }, i => Near(loaded[i], edit[i])));
                        MatrixFrame after = (MatrixFrame)heldType.GetField("Frame").GetValue(h);
                        Check("crossbow " + save + " profile " + p + " keeps the preview frame",
                            (preview.origin - after.origin).Length < 1e-5f
                            && (preview.rotation.f - after.rotation.f).Length < 1e-5f
                            && (preview.rotation.u - after.rotation.u).Length < 1e-5f);
                        object[] palmArgs = { HandRole.Main, "Crossbow", MatrixFrame.Identity };
                        Check("crossbow " + save + " profile " + p + " ignores stale palm finger fit",
                            !(bool)xbow.GetMethod("TryPalmLocal", flags).Invoke(null, palmArgs));
                        Check("crossbow " + save + " profile " + p + " disables automatic palm placement",
                            !(bool)xbow.GetProperty("UsePalmPose", flags).GetValue(null));
                    }
                }
                heldType.GetField("PoseKey").SetValue(h, null);
                Check("an uncalibrated crossbow keeps the automatic palm fallback",
                    (bool)xbow.GetProperty("UsePalmPose", flags).GetValue(null));
            }
            finally
            {
                path.SetValue(null, oldPath);
                shipped.SetValue(null, oldShipped);
                profile.SetValue(null, oldProfile);
                held.SetValue(oldHeld, 0);
                last.SetValue(oldLast, 0);
                palmEver.SetValue(null, oldPalmEver);
                poses.Clear();
                foreach (var pair in oldPoses) poses.Add(pair.Key, pair.Value);
                config.Clear();
                foreach (var pair in oldConfig) config.Add(pair.Key, pair.Value);
                Directory.Delete(root, true);
            }
        }

        private static void ReinAppearance()
        {
            Section("static vanilla rein section and curve math");
            Type rope = typeof(VrSkinnedWeapon).Assembly.GetType("BannerlordVR.VR.VrRope", true);
            const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
            var section = rope.GetMethod("StraightReinSection", flags);
            var vertices = new List<Vec3>();
            foreach (float side in new[] { -1f, 1f })
                for (int i = 0; i <= 50; i++)
                {
                    float y = i / 50f, z = 1.6f - 0.4f * y + 0.2f * y * y;
                    foreach (float x in new[] { -0.014f, 0.014f })
                        foreach (float dz in new[] { -0.003f, 0.003f })
                            vertices.Add(new Vec3(side * 0.22f + x, y, z + dz));
                }
            var piece = (Vec3[])section.Invoke(null, new object[] { vertices.ToArray() });
            Check("the section keeps vertex and UV indices", piece != null && piece.Length == vertices.Count);
            if (piece != null)
            {
                bool uniform = Math.Abs(piece[0].x) >= 0.013f, oppositeCollapsed = true;
                for (int v = 0; v < vertices.Count; v++)
                {
                    if (vertices[v].x < 0f)
                        uniform &= Near(piece[v].x, piece[v % 4].x) && Near(piece[v].z, piece[v % 4].z);
                    else
                        oppositeCollapsed &= piece[v].x == 0f && piece[v].z == 0f;
                }
                Check("the fixture's strip rings have uniform cross-sections", uniform);
                Check("unused geometry collapses to degenerate faces", oppositeCollapsed);
            }
            Check("empty or collapsed geometry uses the fallback",
                section.Invoke(null, new object[] { Array.Empty<Vec3>() }) == null
                && section.Invoke(null, new object[] { new Vec3[12] }) == null);
            var coarse = vertices.FindAll(p => Math.Abs(p.y * 5f - (float)Math.Round(p.y * 5f)) < 1e-4f);
            Check("widely spaced rings can also supply a textured section",
                section.Invoke(null, new object[] { coarse.ToArray() }) != null);
            var curve = rope.GetMethod("CurvePoint", flags);
            Vec3 Sample(Vec3[] points, float at) => (Vec3)curve.Invoke(null, new object[] { points, at });
            Vec3[] line = { Vec3.Zero, new Vec3(0f, 1f, 0f), new Vec3(0f, 2f, 0f) };
            Check("the curve keeps both attachment points and straight spans",
                Sample(line, 0f).Length < 1e-5f && (Sample(line, 2f) - line[2]).Length < 1e-5f
                && (Sample(line, 0.3f) - new Vec3(0f, 0.3f, 0f)).Length < 1e-5f);
            Vec3[] bend = { Vec3.Zero, new Vec3(0f, 0.5f, -0.2f), new Vec3(0f, 1f, 0f), new Vec3(0f, 1.5f, 0.4f) };
            Vec3 left = (Sample(bend, 1f) - Sample(bend, 0.999f)) * 1000f;
            Vec3 right = (Sample(bend, 1.001f) - Sample(bend, 1f)) * 1000f;
            Check("the curve tangent is continuous across physics nodes", (left - right).Length < 0.005f);
            Check("collapsed spans remain finite", Sample(new Vec3[3], 0.5f).Length == 0f);
        }

        // -- TESTs 470-473: the rope's gestures, the rope, the tiller -----------
        private static void RidingAndHelm()
        {
            Section("lead rope, rope physics, tiller (TESTs 470-473)");

            const BindingFlags Any = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static;
            Assembly asm = typeof(VrSkinnedWeapon).Assembly;
            Type rein = asm.GetType("BannerlordVR.VR.VrRein");
            Type rope = asm.GetType("BannerlordVR.VR.VrRope");
            Type helm = asm.GetType("BannerlordVR.VR.VrHelm");
            Type stateType = rein?.GetNestedType("GestureState", BindingFlags.NonPublic);
            MethodInfo classify = rein?.GetMethod("Classify", Any);
            MethodInfo steer = rein?.GetMethod("Steer", Any);
            MethodInfo step = rope?.GetMethod("Step", Any);
            MethodInfo outOf = rope?.GetMethod("OutOfCapsule", Any);
            MethodInfo rudder = helm?.GetMethod("RudderFor", Any);
            if (stateType == null || classify == null || steer == null || step == null || outOf == null || rudder == null)
            {
                Fail("VrRein.Classify/Steer, VrRope.Step/OutOfCapsule or VrHelm.RudderFor not found via reflection");
                return;
            }

            object Fresh()
            {
                object st = Activator.CreateInstance(stateType);
                stateType.GetField("UpAt").SetValue(st, -10f);
                stateType.GetField("StepAt").SetValue(st, -10f);
                return st;
            }

            // Extreme speeds and travels, so any sane cfg override still reads them.
            object s = Fresh();
            string Run(float now, float vUp, float vBack, float back, float lat)
            {
                object[] args = { s, now, vUp, vBack, back, lat };
                string g = classify.Invoke(null, args).ToString();
                s = args[0];
                return g;
            }

            string up = Run(1.00f, 5f, 0f, 0f, 0f);
            string down = Run(1.15f, -5f, 0f, 0f, 0f);
            Check("a flick, up then down, is one gear faster", up == "None" && down == "Faster");
            string again = Run(1.20f, 5f, 0f, 0f, 0f) + Run(1.25f, -5f, 0f, 0f, 0f);
            Check("a second flick inside the cooldown is ignored", again == "NoneNone");
            string later = Run(3.00f, 5f, 0f, 0f, 0f) + Run(3.10f, -5f, 0f, 0f, 0f);
            Check("a second flick after it steps again", later == "NoneFaster");

            s = Fresh();
            Check("a down-stroke alone is not a flick", Run(1f, -5f, 0f, 0f, 0f) == "None");

            s = Fresh();
            string yank = Run(1f, 0f, 8f, 0.3f, 0f);
            string still = Run(1.02f, 0f, 8f, 0.3f, 0f);
            string after = Run(1.05f, 0f, 0f, 0.3f, 0f);
            Check("a yank to the chest is ONE stop, and its own travel is not also a pull",
                  yank == "Stop" && still == "None" && after == "None");

            // TEST 470b: the 09:27 run's misreads.
            s = Fresh();
            string flickUp = Run(1.0f, 5f, 1f, 0f, 0f);
            string flickDown = Run(1.1f, -6f, 3f, 0.15f, 0f);
            Check("a flick whose down-stroke arcs back to the chest is a flick, not a stop",
                  flickUp == "None" && flickDown == "Faster");
            s = Fresh();
            Check("an up-flick with some back speed (gallop, 09:27:34) is not a stop",
                  Run(1f, 4.5f, 2.5f, -0.04f, 0f) == "None");
            s = Fresh();
            Run(1.0f, 5f, 0f, 0f, 0f);
            string flick2 = Run(1.1f, -5f, 0f, 0.2f, 0f);
            string rest1 = Run(1.2f, 0f, 0f, 0.2f, 0f) + Run(1.6f, 0f, 0f, 0.2f, 0f);
            string rest2 = Run(2.0f, 0f, 0f, 0.2f, 0f);
            Check("a flick that ends with the hand back is not undone by a pull at once",
                  flick2 == "Faster" && rest1 == "NoneNone" && rest2 == "Slower");

            s = Fresh();
            string entry = Run(1f, 0f, 0f, 0.3f, 0f);
            string hold = Run(1.5f, 0f, 0f, 0.3f, 0f);
            string held = Run(1.6f, 0f, 0f, 0.3f, 0f);
            string repeat = Run(6f, 0f, 0f, 0.3f, 0f);
            Check("a centred pull steps down once it is held, then again only after the repeat",
                  entry == "None" && hold == "Slower" && held == "None" && repeat == "Slower");
            s = Fresh();
            Check("a hand only passing through the pull zone is not a pull",
                  Run(1f, 0f, 1.5f, 0.3f, 0f) + Run(1.5f, 0f, 1.5f, 0.3f, 0f) == "NoneNone");

            s = Fresh();
            Check("a pull far to the side is a steer, not a brake", Run(1f, 0f, 0f, 0.3f, 0.5f) == "None");

            // Dead 0.04, full 0.20 (a throw of 0.16): knees at 0.4 (0.104) and 0.6 (0.136).
            float St(float lat) => (float)steer.Invoke(null, new object[] { lat, 0.04f, 0.20f, 0.4f, 0.6f,
                                                                            0.12f, 0.12f, 0.25f, 0.25f });
            Check("inside the dead band the rope does not steer", St(0.02f) == 0f && St(-0.03f) == 0f);
            Check("TEST 470j: 0-40% is flat very slow",
                  Math.Abs(St(0.0401f) - 0.12f) < 1e-3f && Math.Abs(St(-0.09f) + 0.12f) < 1e-3f);
            Check("TEST 470j: 40-60% is flat slow", Math.Abs(St(0.11f) - 0.25f) < 1e-3f && Math.Abs(St(0.13f) - 0.25f) < 1e-3f);
            Approx("TEST 470j: past 60% is full", St(0.14f), 1f);
            float ramp = (float)steer.Invoke(null, new object[] { 0.072f, 0.04f, 0.20f, 0.4f, 0.6f, 0.1f, 0.3f, 0.3f, 0.6f });
            Check("TEST 470j: a band with different ends ramps (halfway through band 1)", Math.Abs(ramp - 0.2f) < 0.01f);
            Approx("past full stays full right", St(0.5f), 1f);

            MethodInfo duty = rein.GetMethod("Duty", Any);
            if (duty == null)
                Fail("VrRein.Duty not found via reflection");
            else
            {
                object[] args = { 0f, 0.3f };
                int on = 0;
                for (int k = 0; k < 100; k++)
                {
                    if ((bool)duty.Invoke(null, args))
                        on++;
                }
                Check("TEST 470c: a 0.3 steer turns on 30 of 100 ticks (got " + on + ")", on == 30);
            }

            MethodInfo sane = rope.GetMethod("Sane", Any);
            if (sane == null)
                Fail("VrRope.Sane not found via reflection");
            else
            {
                MatrixFrame good = MatrixFrame.Identity;
                good.origin = new Vec3(0.1f, 1.2f, 1.5f);
                MatrixFrame zero = default;
                MatrixFrame wild = MatrixFrame.Identity;
                wild.origin = new Vec3(6.36e29f, 0f, 0f);
                Check("TEST 471e: a bone frame is sane; an unwritten or 1e29 m one is not",
                      (bool)sane.Invoke(null, new object[] { good }) && !(bool)sane.Invoke(null, new object[] { zero })
                      && !(bool)sane.Invoke(null, new object[] { wild }));
            }

            MethodInfo ends = rope.GetMethod("CapsuleEnds", Any);
            if (ends == null)
                Fail("VrRope.CapsuleEnds not found via reflection");
            else
            {
                // cloth_bodies.xml 'horse_neck_head_rein', "New capsule4".
                float[] frame = { -0.000067f, 0.546616f, 0.837384f, 0f, -0.000017f, 0.837384f, -0.546616f, 0f,
                                  -1f, -0.000051f, -0.000047f, 0f, -0.004315f, 0.831879f, 1.307074f, 1f };
                object[] args = { frame, Vec3.Zero, 0.73f, null, null };
                ends.Invoke(null, args);
                Vec3 e0 = (Vec3)args[3], e1 = (Vec3)args[4];
                Check("TEST 471d: a vanilla capsule is length long along its frame's first axis",
                      Math.Abs((e1 - e0).Length - 0.73f) < 1e-3f && (e1 - e0).z > 0.5f);
                Expect("TEST 471d: centred on its frame's origin", (e0 + e1) * 0.5f, new Vec3(-0.004315f, 0.831879f, 1.307074f));
            }

            // A rope hung between two pins 1 m apart, 1.4 m long, at 90 Hz.
            const int n = 16;
            float seg = 1.4f / (n - 1);
            var p = new Vec3[n];
            var prev = new Vec3[n];
            var pinned = new bool[n];
            for (int i = 0; i < n; i++)
                p[i] = prev[i] = new Vec3(i / (float)(n - 1), 0f, 0f);
            pinned[0] = pinned[n - 1] = true;
            Vec3 far = new Vec3(100f, 100f, 100f);
            for (int k = 0; k < 300; k++)
                step.Invoke(null, new object[] { p, prev, pinned, new Vec3(0f, 0f, -9.81f), 1f / 90f, seg,
                                                 new[] { far }, new[] { far + new Vec3(0f, 0f, 1f) },
                                                 new[] { 0.1f }, new[] { 0.1f }, 1, 12 });

            float worst = 0f;
            for (int i = 0; i + 1 < n; i++)
                worst = Math.Max(worst, Math.Abs((p[i + 1] - p[i]).Length - seg) / seg);
            Check("a hanging rope keeps its length within 2 % (worst " + (worst * 100f).ToString("F2") + " %)",
                  worst < 0.02f);
            Check("it sags below its pins", p[n / 2].z < -0.2f);
            Check("the pins never move", p[0].x == 0f && p[0].z == 0f && Near(p[n - 1].x, 1f) && p[n - 1].z == 0f);

            // TEST 471c: a rein draped over a neck capsule lies on it, not through it.
            for (int i = 0; i < n; i++)
                p[i] = prev[i] = new Vec3(i / (float)(n - 1), 0f, 0.3f);
            Vec3 neckA = new Vec3(0.5f, -1f, 0f), neckB = new Vec3(0.5f, 1f, 0f);
            for (int k = 0; k < 300; k++)
                step.Invoke(null, new object[] { p, prev, pinned, new Vec3(0f, 0f, -9.81f), 1f / 90f, seg,
                                                 new[] { far, neckA }, new[] { far, neckB },
                                                 new[] { 0.1f, 0.25f }, new[] { 0.1f, 0.25f }, 2, 12 });
            float inside = 0f;
            for (int i = 0; i < n; i++)
            {
                float d = (float)Math.Sqrt((p[i].x - 0.5f) * (p[i].x - 0.5f) + p[i].z * p[i].z);
                inside = Math.Max(inside, 0.25f - d);
            }
            Check("a rein draped over the neck never sinks into it (worst " + (inside * 100f).ToString("F1") + " cm)",
                  inside < 0.01f);

            Vec3 a = Vec3.Zero, b = new Vec3(0f, 1f, 0f);
            Vec3 pushed = (Vec3)outOf.Invoke(null, new object[] { new Vec3(0.05f, 0.5f, 0f), a, b, 0.24f, 0.12f });
            Approx("a point inside the tapered neck lands on its surface (0.18 halfway)", pushed.x, 0.18f);
            Vec3 clear = (Vec3)outOf.Invoke(null, new object[] { new Vec3(0.3f, 0.5f, 0f), a, b, 0.24f, 0.12f });
            Check("a point outside the neck is left alone", Near(clear.x, 0.3f));

            bool round = true;
            foreach (float f in new[] { -1f, -0.5f, -0.1f, 0f, 0.3f, 1f })
            {
                float r = (float)rudder.Invoke(null, new object[] { f });
                round &= Math.Abs(Math.Sign(r) * r * r - f) < 1e-4f;
            }
            Check("the tiller's root survives the engine's square: the hand is linear", round);
        }

        private static void HorseTouchGeometry()
        {
            Section("TEST 880 authored horse contact shapes");
            var doc = new System.Xml.XmlDocument();
            doc.Load(Path.Combine(Path.GetDirectoryName(typeof(Program).Assembly.Location), "horse-cloth-bodies.xml"));
            var body = doc.SelectSingleNode("//body[@name='horse_neck_head_rein']");
            Check("TEST 880: the installed game supplies the detailed horse head/neck contact body", body != null);
            if (body == null)
                return;

            Type rope = typeof(VrFingerRig).Assembly.GetType("BannerlordVR.VR.VrRope", true);
            var flags = BindingFlags.Static | BindingFlags.NonPublic;
            MethodInfo ends = rope.GetMethod("CapsuleEnds", flags), skin = rope.GetMethod("Skinned", flags), place = rope.GetMethod("Place", flags);
            var bones = new Dictionary<string, sbyte>(StringComparer.OrdinalIgnoreCase);
            foreach (System.Xml.XmlNode node in body.SelectNodes("capsules/capsule/points/point/bones/bone"))
            {
                string name = node.Attributes["name"].Value;
                if (!bones.ContainsKey(name))
                    bones[name] = (sbyte)bones.Count;
            }
            var rest = new MatrixFrame[bones.Count];
            for (int b = 0; b < rest.Length; b++)
                rest[b] = new MatrixFrame(RotAbout(Mat3.Identity, new Vec3(0f, 0f, 1f), b * 0.15f), new Vec3(0f, b * 0.1f, 0.3f));

            float[] Numbers(string text) => Array.ConvertAll(text.Split(','),
                value => float.Parse(value, System.Globalization.CultureInfo.InvariantCulture));
            bool fits = true, weighted = false, follows = true;
            int count = 0;
            foreach (System.Xml.XmlNode cap in body.SelectNodes("capsules/capsule"))
            {
                float[] origin = Numbers(cap.Attributes["origin"].Value);
                object[] endArgs = { Numbers(cap.Attributes["frame"].Value), new Vec3(origin[0], origin[1], origin[2]),
                    float.Parse(cap.Attributes["length"].Value, System.Globalization.CultureInfo.InvariantCulture), null, null };
                ends.Invoke(null, endArgs);
                var points = cap.SelectNodes("points/point");
                for (int p = 0; p < 2; p++)
                {
                    Vec3 expected = (Vec3)endArgs[3 + p];
                    object[] args = { points[p], expected, bones, rest, null, 0f };
                    bool valid = (bool)skin.Invoke(null, args);
                    fits &= valid && (float)args[5] > 0.01f && (float)args[5] < 0.6f;
                    if (!valid)
                        continue;
                    object s = args[4];
                    Type t = s.GetType();
                    int influences = (int)t.GetField("Count").GetValue(s);
                    weighted |= influences > 1;
                    float weight = 0f;
                    float headWeight = 0f;
                    for (int k = 0; k < influences; k++)
                    {
                        int b = (sbyte)t.GetField("B" + k).GetValue(s);
                        float w = (float)t.GetField("W" + k).GetValue(s);
                        weight += w;
                        if (b == bones["horse_head"])
                            headWeight += w;
                    }
                    var frames = new Dictionary<sbyte, MatrixFrame>();
                    for (sbyte b = 0; b < rest.Length; b++)
                        frames[b] = rest[b];
                    object[] posed = { null, s, frames, null };
                    bool placed = (bool)place.Invoke(null, posed);
                    fits &= placed && ((Vec3)posed[3] - expected).Length < 1e-5f && Math.Abs(weight - 1f) < 1e-5f;

                    foreach (float scale in new[] { 0.8f, 1.2f })
                    {
                        MatrixFrame global = new MatrixFrame(RotAbout(Mat3.Identity, new Vec3(0f, 0f, 1f), 0.7f), new Vec3(3f, -2f, 1f));
                        global.rotation.s *= scale; global.rotation.f *= scale; global.rotation.u *= scale;
                        var headMove = new Vec3(0.1f, -0.05f, 0.08f);
                        for (sbyte b = 0; b < rest.Length; b++)
                        {
                            MatrixFrame animated = rest[b];
                            if (b == bones["horse_head"])
                                animated.origin += headMove;
                            frames[b] = global.TransformToParent(animated);
                        }
                        posed = new object[] { null, s, frames, null };
                        placed = (bool)place.Invoke(null, posed);
                        follows &= placed && ((Vec3)posed[3] - global.TransformToParent(expected + headMove * headWeight)).Length < 1e-5f;
                    }
                }
                count++;
            }
            Check("TEST 880: the authored shapes cover head, neck and shoulders with more detail than three bone bodies",
                count >= 9 && bones.ContainsKey("horse_head") && bones.ContainsKey("horseneck1") && bones.ContainsKey("horsespine3"));
            Check("TEST 880: all authored capsule endpoints bind to the correct bones without moving or losing radius", fits);
            Check("TEST 880: neck/head junctions retain blended bone weights", weighted);
            Check("TEST 880: shapes follow head motion and each horse's world scale and turn", follows);
        }

        private static void HorseSkinShape()
        {
            Section("TEST 890-893 horse skin, magnet, finger give, easier stab");

            // A horse neck and head: root on the ground, neck, head, a leaf at the muzzle.
            var up = new Vec3(0f, 0f, 1f);
            var rest = new[]
            {
                new MatrixFrame(Mat3.Identity, Vec3.Zero),
                new MatrixFrame(RotAbout(Mat3.Identity, up, 0.3f), new Vec3(0f, 0.55f, 1.45f)),
                new MatrixFrame(RotAbout(Mat3.Identity, new Vec3(1f, 0f, 0f), -0.6f), new Vec3(0f, 0.95f, 1.75f)),
                new MatrixFrame(Mat3.Identity, new Vec3(0f, 1.35f, 1.35f)),
            };
            var parent = new sbyte[] { -1, 0, 1, 2 };

            // Ellipsoids: the neck along neck->head, the head along head->muzzle (long,
            // narrow, taller than wide - not a circle in section).
            Vec3 headA = rest[2].origin, headB = rest[3].origin, neckA = rest[1].origin;
            Vec3 Along(Vec3 a, Vec3 b) => (b - a).NormalizedCopy();
            var head = new[] { (headA + headB) * 0.5f, Along(headA, headB), new Vec3(1f, 0f, 0f),
                Vec3.CrossProduct(Along(headA, headB), new Vec3(1f, 0f, 0f)), new Vec3(0.30f, 0.10f, 0.14f) };
            var neck = new[] { (neckA + headA) * 0.5f, Along(neckA, headA), new Vec3(1f, 0f, 0f),
                Vec3.CrossProduct(Along(neckA, headA), new Vec3(1f, 0f, 0f)), new Vec3(0.30f, 0.13f, 0.20f) };
            Vec3 On(Vec3[] e, float th, float ph, out Vec3 n)
            {
                float a = (float)Math.Cos(th), b = (float)(Math.Sin(th) * Math.Cos(ph)), c = (float)(Math.Sin(th) * Math.Sin(ph));
                n = (e[1] * (a / e[4].x) + e[2] * (b / e[4].y) + e[3] * (c / e[4].z)).NormalizedCopy();
                return e[0] + e[1] * (a * e[4].x) + e[2] * (b * e[4].y) + e[3] * (c * e[4].z);
            }

            var verts = new List<Vec3>();
            for (int i = 1; i < 60; i++)
            {
                for (int j = 0; j < 60; j++)
                {
                    verts.Add(On(head, (float)Math.PI * i / 60f, 2f * (float)Math.PI * j / 60f, out _));
                    verts.Add(On(neck, (float)Math.PI * i / 60f, 2f * (float)Math.PI * j / 60f, out _));
                }
            }

            List<VrHorseShape.Map> maps = VrHorseShape.Build(verts, rest, parent);
            Check("TEST 890: the neck and head each get their own skin map (root owns nothing)",
                maps.Exists(m => m.Bone == 1) && maps.Exists(m => m.Bone == 2) && !maps.Exists(m => m.Bone == 0));

            float Union(Vec3 at, MatrixFrame[] frames, out Vec3 n)
            {
                var placed = new List<VrHorseShape.Placement>();
                foreach (VrHorseShape.Map m in maps)
                {
                    MatrixFrame q = frames[m.Bone];
                    float k = q.rotation.s.Length;
                    q.rotation.s *= 1f / k;
                    q.rotation.f *= 1f / k;
                    q.rotation.u *= 1f / k;
                    placed.Add(new VrHorseShape.Placement { Map = m, Q = q, K = k });
                }
                return VrHorseShape.Skin(placed, at, 0.2f, out float d, out n, out _) ? d : float.MaxValue;
            }

            // Off-grid surface points of the head (its front half, clear of the neck).
            float worst = 0f, worstIn = 0f, normals = 0f;
            int samples = 0;
            var rnd = new Random(890);
            for (int i = 0; i < 300; i++)
            {
                float th = (float)(rnd.NextDouble() * 1.3), ph = (float)(rnd.NextDouble() * 2.0 * Math.PI);
                Vec3 p = On(head, th, ph, out Vec3 n);
                worst = Math.Max(worst, Math.Abs(Union(p + n * 0.02f, rest, out Vec3 got) - 0.02f));
                worstIn = Math.Max(worstIn, Math.Abs(Union(p - n * 0.008f, rest, out _) + 0.008f));
                normals += Vec3.DotProduct(got, n);
                samples++;
            }
            Check("TEST 890: 2 cm off the head (taller than wide) reads 2 cm within 6 mm, worst " + worst.ToString("F4"), worst < 0.006f);
            Check("TEST 890: 8 mm inside the head reads -8 mm within 6 mm, worst " + worstIn.ToString("F4"), worstIn < 0.006f);
            Check("TEST 890: the skin normal matches the head's own, mean cos " + (normals / samples).ToString("F3"),
                normals / samples > 0.95f);
            float clear = Union(head[0] + head[2] * 0.6f, rest, out _);
            Check("TEST 890: 0.6 m beside the head there is no skin nearby, " + clear.ToString("F3"), clear > 0.3f);

            // The horse lowers its head 50 degrees about the poll; the world frame is scaled 1.12 and turned.
            var global = new MatrixFrame(RotAbout(Mat3.Identity, up, 0.8f), new Vec3(5f, -3f, 0.2f));
            global.rotation.s *= 1.12f;
            global.rotation.f *= 1.12f;
            global.rotation.u *= 1.12f;
            Mat3 down = RotAbout(Mat3.Identity, new Vec3(1f, 0f, 0f), -0.87f);
            var posed = new MatrixFrame[rest.Length];
            for (int b = 0; b < rest.Length; b++)
            {
                MatrixFrame f = rest[b];
                if (b >= 2)
                {
                    f.origin = headA + down.TransformToParent(f.origin - headA);
                    f.rotation = down.TransformToParent(f.rotation);
                }
                posed[b] = global.TransformToParent(f);
            }
            float follow = 0f, stale = float.MaxValue;
            for (int i = 0; i < 100; i++)
            {
                float th = (float)(rnd.NextDouble() * 1.2), ph = (float)(rnd.NextDouble() * 2.0 * Math.PI);
                Vec3 p = On(head, th, ph, out Vec3 n);
                Vec3 moved = global.TransformToParent(headA + down.TransformToParent(p + n * 0.02f - headA));
                follow = Math.Max(follow, Math.Abs(Union(moved, posed, out _) - 0.02f * 1.12f));
                if (th < 0.5f)
                    stale = Math.Min(stale, Union(global.TransformToParent(p), posed, out _));
            }
            Check("TEST 890: the head's skin goes down with the head (and scales with the horse), worst " + follow.ToString("F4"),
                follow < 0.008f);
            Check("TEST 890: where the muzzle was before the head went down is air now, " + stale.ToString("F3"), stale > 0.05f);

            // TEST 894: a hand sliding over the outer skin sees one smooth surface -
            // along the head's front, and along the neck's outer side into the head
            // (across the bones' vertex boundary), 2.5 cm off in 2 mm steps; and the
            // distance holds at 3 cm, where 890 switched to its coarse bins.
            float stepD = 0f, stepN = 0f;
            int steps = 0;
            float Inside(Vec3[] e, Vec3 q)
            {
                Vec3 r = q - e[0];
                float a = Vec3.DotProduct(r, e[1]) / e[4].x, b = Vec3.DotProduct(r, e[2]) / e[4].y, c = Vec3.DotProduct(r, e[3]) / e[4].z;
                return a * a + b * b + c * c;
            }
            foreach (int path in new[] { 0, 1 })
            {
                Vec3 lastN = Vec3.Zero;
                float lastD = float.NaN;
                for (int i = 0; i <= 600; i++)
                {
                    float f = i / 600f;
                    Vec3 p = path == 0 ? On(head, 0.4f + 1.3f * f, 1.2f, out Vec3 n) : On(neck, 1.6f - 1.5f * f, 1.4f, out n);
                    Vec3 q = p + n * 0.025f;
                    // The path stays in the air: never within ~3 cm of the other ellipsoid.
                    if (Inside(path == 0 ? neck : head, q) < 1.45f)
                    {
                        lastD = float.NaN;
                        continue;
                    }
                    float d = Union(q, rest, out Vec3 got);
                    if (!float.IsNaN(lastD))
                    {
                        stepD = Math.Max(stepD, Math.Abs(d - lastD));
                        stepN = Math.Max(stepN, (float)(Math.Acos(Math.Min(1f, Vec3.DotProduct(got, lastN))) * 180.0 / Math.PI));
                        steps++;
                    }
                    lastD = d;
                    lastN = got;
                }
            }
            Check("TEST 894: sliding 2 mm over the head and along the neck into the head, the skin distance steps under 0.5 mm, worst "
                  + stepD.ToString("F4") + " (" + steps + " steps)", stepD < 0.0005f && steps > 600);
            Check("TEST 894: ... and its normal under 2 degrees a step, worst " + stepN.ToString("F2"), stepN < 2f);
            float far = 0f;
            for (int i = 0; i < 100; i++)
            {
                float th = (float)(rnd.NextDouble() * 1.2), ph = (float)(rnd.NextDouble() * 2.0 * Math.PI);
                Vec3 p = On(head, th, ph, out Vec3 n);
                far = Math.Max(far, Math.Abs(Union(p + n * 0.03f, rest, out _) - 0.03f) / 0.03f);
            }
            Check("TEST 894: 3 cm off the head reads within 12% (no switch to coarse bins), worst " + (far * 100f).ToString("F1") + "%",
                far < 0.12f);

            // TEST 895: the sign is checked per query, not taken from a stored normal.
            // Isolated bad normals (5%) are outvoted exactly; even 40% flipped at random
            // keeps 2 cm right, and no point in the air reads deeper than the outer
            // shapes' 1.5 cm error - nothing that could throw a hand.
            var flip = new Random(895);
            foreach (double share in new[] { 0.05, 0.4 })
            {
                var saved = new List<Vec3[]>();
                foreach (VrHorseShape.Map m in maps)
                {
                    saved.Add((Vec3[])m.N.Clone());
                    for (int j = 0; j < m.N.Length; j++)
                    {
                        if (flip.NextDouble() < share)
                            m.N[j] = -m.N[j];
                    }
                }
                float flipped = 0f, airInside = float.MaxValue;
                for (int i = 0; i < 300; i++)
                {
                    float th = (float)(rnd.NextDouble() * 1.3), ph = (float)(rnd.NextDouble() * 2.0 * Math.PI);
                    Vec3 p = On(head, th, ph, out Vec3 n);
                    flipped = Math.Max(flipped, Math.Abs(Union(p + n * 0.02f, rest, out _) - 0.02f));
                    foreach (float off in new[] { 0.005f, 0.01f, 0.05f })
                        airInside = Math.Min(airInside, Union(p + n * off, rest, out _));
                }
                for (int k = 0; k < maps.Count; k++)
                    maps[k].N = saved[k];
                string tag = (share * 100).ToString("F0") + "%";
                Check("TEST 895: with " + tag + " of the normals flipped, 2 cm off the head still reads 2 cm within 3 mm, worst "
                      + flipped.ToString("F4"), flipped < 0.003f);
                Check("TEST 895: ... " + tag + ": no point in the air (0.5-5 cm off) reads " + (share < 0.1 ? "inside" : "over 1.5 cm inside")
                      + ", least " + airInside.ToString("F4"), share < 0.1 ? airInside > 0f : airInside > -0.015f);
            }

            // A hair card lying 1 cm over the forehead (normals any way) and a tuft
            // standing 4 cm straight off it: the hand meets the hair, never a plane of a
            // card running off through the air.
            Vec3 brow = On(head, 0.9f, 1.57f, out Vec3 browN);
            Vec3 t1 = Vec3.CrossProduct(browN, new Vec3(1f, 0f, 0f)).NormalizedCopy(), t2 = Vec3.CrossProduct(browN, t1);
            var hair = new List<Vec3>(verts);
            for (int i = -6; i <= 6; i++)
            {
                for (int j = -6; j <= 6; j++)
                    hair.Add(brow + browN * 0.01f + t1 * (i * 0.008f) + t2 * (j * 0.008f));
                for (int h = 1; h <= 5; h++)
                    hair.Add(brow + browN * (h * 0.008f) + t1 * (i * 0.008f) + t2 * 0.06f);
            }
            List<VrHorseShape.Map> hairy = VrHorseShape.Build(hair, rest, parent);
            var hp = new List<VrHorseShape.Placement>();
            foreach (VrHorseShape.Map m in hairy)
            {
                for (int j = 0; j < m.N.Length; j++)
                {
                    if (flip.NextDouble() < 0.5)
                        m.N[j] = -m.N[j];
                }
                hp.Add(new VrHorseShape.Placement { Map = m, Q = rest[m.Bone], K = 1f });
            }
            VrHorseShape.Skin(hp, brow + browN * 0.03f, 0.1f, out float overHair, out _, out _);
            VrHorseShape.Skin(hp, brow + browN * 0.025f + t2 * 0.08f, 0.1f, out float besideTuft, out _, out _);
            Check("TEST 895: 3 cm off the brow under a hair card 1 cm up reads ~2 cm, " + overHair.ToString("F4"),
                overHair > 0.014f && overHair < 0.026f);
            Check("TEST 895: 2 cm beside a tuft standing off the brow reads clear of it (over 1 cm), " + besideTuft.ToString("F4"),
                besideTuft > 0.01f);

            // TEST 896 ("the head is much stabler than the rest of the body"): the body
            // carries layers - a two-sided saddle flap or cloth barding 1 cm off the hide.
            // A hand sliding 1.5 cm over the flap sees the flap alone, smoothly.
            Vec3 side = On(neck, 1.4f, 0f, out Vec3 sideN);
            Vec3 s1 = Vec3.CrossProduct(sideN, neck[1]).NormalizedCopy(), s2 = Vec3.CrossProduct(sideN, s1);
            var layered = new List<Vec3>(verts);
            for (int i = -12; i <= 12; i++)
            {
                for (int j = -12; j <= 12; j++)
                {
                    Vec3 at = side + s1 * (i * 0.01f) + s2 * (j * 0.01f);
                    layered.Add(at + sideN * 0.010f);   // flap, inner face
                    layered.Add(at + sideN * 0.016f);   // flap, outer face
                }
            }
            List<VrHorseShape.Map> flapMaps = VrHorseShape.Build(layered, rest, parent);
            var fp = new List<VrHorseShape.Placement>();
            foreach (VrHorseShape.Map m in flapMaps)
                fp.Add(new VrHorseShape.Placement { Map = m, Q = rest[m.Bone], K = 1f });
            float flapStep = 0f, flapTurn = 0f, flapWorst = 0f;
            float lastFd = float.NaN;
            Vec3 lastFn = Vec3.Zero;
            for (int i = 0; i <= 300; i++)
            {
                Vec3 q = side + s1 * (-0.08f + 0.16f * i / 300f) + s2 * 0.013f + sideN * (0.016f + 0.015f);
                VrHorseShape.Skin(fp, q, 0.1f, out float fd, out Vec3 fn, out _);
                flapWorst = Math.Max(flapWorst, Math.Abs(fd - 0.015f));
                if (!float.IsNaN(lastFd))
                {
                    flapStep = Math.Max(flapStep, Math.Abs(fd - lastFd));
                    flapTurn = Math.Max(flapTurn, (float)(Math.Acos(Math.Min(1f, Vec3.DotProduct(fn, lastFn))) * 180.0 / Math.PI));
                }
                lastFd = fd;
                lastFn = fn;
            }
            Check("TEST 896: 1.5 cm over a two-sided flap on the hide reads the flap's outer face within 3 mm, worst " + flapWorst.ToString("F4"),
                flapWorst < 0.003f);
            Check("TEST 896: ... sliding over it the distance steps under 0.5 mm (" + flapStep.ToString("F4") + ") and the normal under 2 degrees ("
                  + flapTurn.ToString("F2") + ")", flapStep < 0.0005f && flapTurn < 2f);

            // TEST 896: the body's mesh is SPARSE (vertices ~4-5 cm apart) and, like
            // every game mesh, repeats vertices along UV seams. A hand sliding 1 cm over
            // it must feel a smooth hide, not a bump at every vertex.
            var sparse = new List<Vec3>();
            for (int i = 1; i < 14; i++)
            {
                for (int j = 0; j < 22; j++)
                {
                    Vec3 v = On(neck, (float)Math.PI * i / 14f, 2f * (float)Math.PI * j / 22f, out _);
                    sparse.Add(v);
                    sparse.Add(v);   // a UV seam's twin
                }
            }
            List<VrHorseShape.Map> sparseMaps = VrHorseShape.Build(sparse, rest, parent);
            var sp = new List<VrHorseShape.Placement>();
            foreach (VrHorseShape.Map m in sparseMaps)
                sp.Add(new VrHorseShape.Placement { Map = m, Q = rest[m.Bone], K = 1f });
            float bump = 0f, bumpStep = 0f, lastSd = float.NaN;
            for (int i = 0; i <= 400; i++)
            {
                Vec3 v = On(neck, 1.2f + 0.6f * i / 400f, 0.9f + 0.4f * i / 400f, out Vec3 vn);
                VrHorseShape.Skin(sp, v + vn * 0.01f, 0.1f, out float sd, out _, out _);
                bump = Math.Max(bump, Math.Abs(sd - 0.01f));
                if (!float.IsNaN(lastSd))
                    bumpStep = Math.Max(bumpStep, Math.Abs(sd - lastSd));
                lastSd = sd;
            }
            Check("TEST 896: 1 cm over a sparse hide with seam twins reads 1 cm within 4 mm (no bump at each vertex), worst "
                  + bump.ToString("F4"), bump < 0.004f);
            Check("TEST 896: ... and sliding 2 mm over it steps under 1.5 mm (895: 28 mm), worst " + bumpStep.ToString("F4"), bumpStep < 0.0015f);

            // It must stay cheap: a hand touching the horse asks ~50 points per collide pass.
            var timed = new List<VrHorseShape.Placement>();
            foreach (VrHorseShape.Map m in maps)
                timed.Add(new VrHorseShape.Placement { Map = m, Q = rest[m.Bone], K = 1f });
            var watch = System.Diagnostics.Stopwatch.StartNew();
            int asked = 0;
            for (int i = 0; i < 4000; i++)
            {
                Vec3 p = On(head, (float)(rnd.NextDouble() * 1.5), (float)(rnd.NextDouble() * 6.28), out Vec3 n);
                VrHorseShape.Skin(timed, p + n * (0.01f + 0.03f * (float)rnd.NextDouble()), 0.04f, out _, out _, out _);
                asked++;
            }
            double us = watch.Elapsed.TotalMilliseconds * 1000.0 / asked;
            Check("TEST 894: one skin point costs under 25 us (" + us.ToString("F1") + " us)", us < 25.0);

            // TEST 898: most points a hand asks are NOT touching (the rest of the palm,
            // samples along it): 5-15 cm off with a 3 cm reach, they must be cheap.
            watch.Restart();
            for (int i = 0; i < 4000; i++)
            {
                Vec3 p = On(head, (float)(rnd.NextDouble() * 1.5), (float)(rnd.NextDouble() * 6.28), out Vec3 n);
                VrHorseShape.Skin(timed, p + n * (0.05f + 0.1f * (float)rnd.NextDouble()), 0.03f, out _, out _, out _);
            }
            double farUs = watch.Elapsed.TotalMilliseconds * 1000.0 / 4000;
            Check("TEST 898: a point out of reach costs under 8 us (" + farUs.ToString("F1") + " us)", farUs < 8.0);

            // TEST 899: a horse look's vertices go to disk and come back exactly; a file
            // written for another look is refused.
            Type touch = typeof(VrFingerRig).Assembly.GetType("BannerlordVR.VR.VrHorseTouch", true);
            MethodInfo save = touch.GetMethod("SaveCache", BindingFlags.Static | BindingFlags.NonPublic);
            MethodInfo load = touch.GetMethod("LoadCache", BindingFlags.Static | BindingFlags.NonPublic);
            string cache = Path.Combine(Path.GetTempPath(), "bvr-test899-horse.bin");
            save.Invoke(null, new object[] { cache, "horse_skeleton|a,b", verts });
            var back = new List<Vec3>();
            bool loaded = (bool)load.Invoke(null, new object[] { cache, "horse_skeleton|a,b", back });
            bool same = loaded && back.Count == verts.Count;
            for (int i = 0; same && i < verts.Count; i++)
                same = back[i].x == verts[i].x && back[i].y == verts[i].y && back[i].z == verts[i].z;
            bool refused = !(bool)load.Invoke(null, new object[] { cache, "horse_skeleton|other", new List<Vec3>() });
            File.Delete(cache);
            Check("TEST 899: the horse skin cache round-trips " + verts.Count + " vertices exactly", same);
            Check("TEST 899: ... and refuses a file written for another horse look", refused);

            // TEST 891: the magnet.
            Type world = typeof(VrFingerRig).Assembly.GetType("BannerlordVR.VR.VrWorldCollide", true);
            MethodInfo magnet = world.GetMethod("Magnet", BindingFlags.Static | BindingFlags.NonPublic);
            float Pull(float gap) => (float)magnet.Invoke(null, new object[] { gap, 0.05f, 0.45f });
            bool shape = Pull(0f) == 0f && Pull(0.05f) == 0f && Pull(0.08f) == 0f && Pull(-0.01f) == 0f;
            float most = 0f;
            for (float g = 0.002f; g < 0.05f; g += 0.002f)
            {
                shape &= Pull(g) > 0f && Pull(g) < g;
                most = Math.Max(most, Pull(g));
            }
            Check("TEST 891: the horse magnet pulls only between touching and 5 cm (2 in), never the whole gap", shape);
            Check("TEST 891: the pull is very slight - at most ~1 cm, " + most.ToString("F4"), most > 0.004f && most < 0.012f);

            // TEST 893: easier stab start.
            MethodInfo starts = world.GetMethod("StabStarts", BindingFlags.Static | BindingFlags.NonPublic);
            bool Stab(float deg, float speed, float press, float side = 0f)
            {
                float r = deg * (float)Math.PI / 180f;
                var axis = new Vec3((float)Math.Sin(r), 0f, -(float)Math.Cos(r));
                return (bool)starts.Invoke(null, new object[] { axis, up, speed, press, side });
            }
            Check("TEST 922: a swing into the ground (3 m/s across, 1 m/s along) does not stick", !Stab(30f, 1f, 0.05f, 3f));
            Check("TEST 922: a thrust with some sideways drift (1.2 along, 0.5 across) goes in", Stab(30f, 1.2f, 0f, 0.5f));
            Check("TEST 922: a slow push that drifts a little (0.3 m/s across) goes in", Stab(10f, 0.1f, 0.04f, 0.3f));
            Check("TEST 929: an angled VR thrust (1.0 along, 0.9 across) goes in", Stab(40f, 1.0f, 0f, 0.9f));
            Check("TEST 929: a fast swing (4 m/s across, 2 along) still does not", !Stab(30f, 2f, 0.05f, 4f));

            // TEST 924: the off palm's push turns the weapon about the main grip.
            MethodInfo yielded = world.GetMethod("Yielded", BindingFlags.Static | BindingFlags.NonPublic);
            var gripFrame = new MatrixFrame(Mat3.Identity, new Vec3(1f, 2f, 1f));
            var bladeAt = new Vec3(1f, 2.8f, 1f);
            var push = new Vec3(0.02f, 0f, 0f);
            var turnedGrip = (MatrixFrame)yielded.Invoke(null, new object[] { gripFrame, bladeAt, push });
            Vec3 pushedTo = turnedGrip.TransformToParent(gripFrame.TransformToLocal(bladeAt));
            Check("TEST 924: pushed 2 cm on the blade, that point moves 2 cm and the grip stays (off by "
                  + ((pushedTo - (bladeAt + push)).Length * 1000f).ToString("F2") + " mm)",
                (pushedTo - (bladeAt + push)).Length < 0.001f && (turnedGrip.origin - gripFrame.origin).Length < 1e-6f);
            var atGrip = (MatrixFrame)yielded.Invoke(null, new object[] { gripFrame, new Vec3(1f, 2.05f, 1f), push });
            Check("TEST 924: pushed at the grip, the weapon moves whole",
                (atGrip.origin - (gripFrame.origin + push)).Length < 1e-6f);
            // TEST 1032: a blade that swept past the hand in one tick carries it along -
            // the side is the one the hand was on, not the far side it ended nearer.
            MethodInfo moving = world.GetMethod("MovingContact", BindingFlags.Static | BindingFlags.NonPublic);
            FieldInfo contactCount = world.GetField("_contactCount", BindingFlags.Static | BindingFlags.NonPublic);
            var contactArray = (Array)world.GetField("_contacts", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
            int savedCount = (int)contactCount.GetValue(null);
            contactCount.SetValue(null, 0);
            var bladeWas = new MatrixFrame(Mat3.Identity, Vec3.Zero);
            var bladeNow = new MatrixFrame(Mat3.Identity, new Vec3(0f, 0.05f, 0f));
            int made = (int)moving.Invoke(null, new object[] { 0, MatrixFrame.Identity, new Vec3(-0.02f, 0.03f, 0f), new Vec3(0.02f, 0.03f, 0f),
                                                               0.02f, 0.017f, bladeWas, bladeNow, new Vec3(-0.5f, 0f, 0f), new Vec3(0.5f, 0f, 0f), 0.006f, -3 });
            object swept = contactArray.GetValue(0);
            var sweptN = (Vec3)swept.GetType().GetField("N").GetValue(swept);
            var sweptO = (float)swept.GetType().GetField("Offset").GetValue(swept);
            contactCount.SetValue(null, savedCount);
            Check("TEST 1032: a blade that crossed the hand in one tick pushes it on its own side (n.y "
                  + sweptN.y.ToString("F3") + ", surface at " + sweptO.ToString("F3") + " m)",
                made == 1 && sweptN.y > 0.999f && Math.Abs(sweptO - 0.056f) < 1e-4f);
            Check("TEST 893: a slow push 4 cm into the soil goes in", Stab(10f, 0.1f, 0.04f));
            Check("TEST 893: a 0.6 m/s thrust 55 degrees off straight goes in", Stab(55f, 0.6f, 0f));
            Check("TEST 893: a blade laid nearly flat (70 degrees) does not", !Stab(70f, 2f, 0.05f));
            Check("TEST 893: resting the tip on the ground (1 cm, still) does not", !Stab(0f, 0f, 0.01f));
            Check("TEST 893: pulling back out does not", !Stab(0f, -0.4f, 0.05f));
        }

        private static void FingerContactSmoothing()
        {
            Section("TEST 877 finger contact smoothing and reset");
            Type mesh = typeof(VrFingerRig).Assembly.GetType("BannerlordVR.VR.VrHandMesh", true);
            var flags = BindingFlags.Static | BindingFlags.NonPublic;
            var curl = (float[,])mesh.GetField("_conform", flags).GetValue(null);
            var aim = (float[,])mesh.GetField("_want", flags).GetValue(null);
            var velocity = (float[,])mesh.GetField("_conformVel", flags).GetValue(null);
            MethodInfo follow = mesh.GetMethod("FollowContact", flags);
            const float band = 0.03f;   // the old finger_contact_band
            void Step(float want, bool touching, float dt) =>
                follow.Invoke(null, new object[] { 0, 2, want, touching, dt });

            // TEST 1030: however far the smoothing lags, a touching finger stays at most
            // `sink` into the surface - more curl is into it pushed back or draped, less pushed curled.
            var unsunk = (Func<float, float, int, float, float, float>)Delegate.CreateDelegate(
                typeof(Func<float, float, int, float, float, float>), mesh.GetMethod("Unsunk", flags));
            Check("TEST 1030: a finger pushed back lagging 0.3 into the edge is held 0.02 in",
                Math.Abs(unsunk(0.5f, 0.2f, -1, 0.02f, 1f) - 0.22f) < 1e-6f);
            Check("TEST 1030: a draped finger lagging into the surface is held the same way",
                Math.Abs(unsunk(0.5f, 0.2f, 0, 0.02f, 1f) - 0.22f) < 1e-6f);
            Check("TEST 1030: a finger pushed curled lagging 0.3 into it is held 0.02 in",
                Math.Abs(unsunk(-0.1f, 0.2f, 1, 0.02f, 1f) - 0.18f) < 1e-6f);
            Check("TEST 1030: a finger on the free side is left alone",
                unsunk(0.1f, 0.2f, -1, 0.02f, 1f) == 0.1f && unsunk(0.3f, 0.2f, 1, 0.02f, 1f) == 0.3f);
            Check("TEST 1031: a jump past the sink is caught up a share a frame, not snapped",
                Math.Abs(unsunk(0.5f, 0.2f, -1, 0.02f, 0.5f) - 0.36f) < 1e-6f);

            Step(0.25f, true, 0f);
            for (int k = 0; k < 90; k++)
                Step(0.25f + (k % 2 == 0 ? -1f : 1f) * band * 0.4f, true, 1f / 90f);
            Check("TEST 914: alternating +-0.012 contact bumps move a resting finger under a quarter of that, off by " + Math.Abs(curl[0, 2] - 0.25f).ToString("F5"),
                Math.Abs(curl[0, 2] - 0.25f) < band * 0.4f * 0.25f);

            // TEST 914: dragged along a rough slope, the curl glides - no band-sized stair steps.
            Step(0.2f, true, 0f);
            float worstStep = 0f;
            for (int k = 0; k < 180; k++)
            {
                float before = curl[0, 2];
                Step(0.2f + 0.003f * k + ((k * 7919) % 5 - 2) * 0.004f, true, 1f / 90f);
                if (k > 10)
                    worstStep = Math.Max(worstStep, Math.Abs(curl[0, 2] - before));
            }
            Check("TEST 914: a rough slope moves the finger at most 0.01 a tick (was band-sized steps), worst "
                  + worstStep.ToString("F4"), worstStep < 0.01f);

            // TEST 923: let go by the surface, the finger eases back - no snap - and
            // still lands exactly on its input (no dead band).
            Step(-0.6f, true, 1f / 90f);
            for (int k = 0; k < 60; k++)
                Step(-0.6f, true, 1f / 90f);
            float pressed = curl[0, 2];
            float tinyInput = 0.25f + band * 0.4f;
            Step(tinyInput, false, 1f / 90f);
            float firstBack = curl[0, 2] - pressed;
            Check("TEST 923: a released finger eases back instead of snapping (first tick "
                  + firstBack.ToString("F3") + " of " + (tinyInput - pressed).ToString("F3") + ")",
                firstBack > 0f && firstBack < (tinyInput - pressed) * 0.2f);
            for (int k = 0; k < 120; k++)
                Step(tinyInput, false, 1f / 90f);
            Check("TEST 877: releasing contact restores small finger input without a dead band",
                curl[0, 2] == tinyInput);

            velocity[0, 2] = -10f;
            Step(1f, false, 1f / 90f);
            Check("TEST 879: free closing uses the already-smoothed input without a second delay",
                curl[0, 2] == 1f && velocity[0, 2] == 0f);
            Step(0f, false, 1f / 90f);
            Check("TEST 879: free opening restores the previous input response immediately", curl[0, 2] == 0f);

            foreach (float dt in new[] { 1f / 120f, 1f / 90f, 1f / 45f, 0.1f })
            {
                Step(1f, false, 0f);
                bool bounded = true;
                for (int k = 0; k < 120; k++)
                {
                    float before = curl[0, 2];
                    Step(-1f, true, dt);
                    bounded &= curl[0, 2] >= -1f && curl[0, 2] <= before;
                }
                Check("TEST 877: opening settles without overshoot at dt " + dt.ToString("F3"),
                    bounded && Math.Abs(curl[0, 2] + 1f) < 0.001f);

                curl[0, 2] = -0.9f;
                velocity[0, 2] = -10f;
                for (int k = 0; k < 120; k++)
                {
                    float before = curl[0, 2];
                    Step(1f, true, dt);
                    bounded &= curl[0, 2] <= 1f && curl[0, 2] >= before;
                }
                Check("TEST 877: reversing to a fist drops old opening momentum at dt " + dt.ToString("F3"),
                    bounded && Math.Abs(curl[0, 2] - 1f) < 0.001f);
            }

            var held = (int[])mesh.GetField("_heldCount", flags).GetValue(null);
            var haveWorld = (bool[])mesh.GetField("_haveHandWorld", flags).GetValue(null);
            held[0] = 1;
            haveWorld[0] = true;
            mesh.GetField("_conformAt", flags).SetValue(null, Stopwatch.GetTimestamp());
            mesh.GetMethod("Forget", flags).Invoke(null, new object[] { null });
            Check("TEST 877: changing mission or equipment clears contact planes, pose, momentum and timing",
                held[0] == 0 && !haveWorld[0] && curl[0, 2] == 0f && aim[0, 2] == 0f
                && velocity[0, 2] == 0f && (long)mesh.GetField("_conformAt", flags).GetValue(null) == 0);
        }

        // -- TEST 481: the five-finger rig on a synthetic hand ------------------
        private static void FingerRig()
        {
            Section("TEST 481 finger rig (hand rest axes: x fingers, y palm, z across)");

            // A palm box, four finger tubes (index at +z), a thumb lump on the
            // palm side - the layout TEST 480 measured on the game's gauntlets.
            var pts = new System.Collections.Generic.List<Vec3>();
            for (float x = 0f; x <= 0.1f; x += 0.005f)
                for (float z = -0.065f; z <= 0.0651f; z += 0.005f)
                {
                    pts.Add(new Vec3(x, -0.04f, z, -1f));
                    pts.Add(new Vec3(x, 0.01f, z, -1f));
                }

            float[] fz = { -0.05f, -0.017f, 0.016f, 0.05f };
            float[] tip = { 0.17f, 0.19f, 0.205f, 0.187f };
            for (int f = 0; f < 4; f++)
                for (float x = 0.1f; x <= tip[f]; x += 0.004f)
                    for (int a = 0; a < 8; a++)
                    {
                        double t = a * Math.PI / 4;
                        pts.Add(new Vec3(x, -0.012f + 0.008f * (float)Math.Cos(t), fz[f] + 0.008f * (float)Math.Sin(t), -1f));
                    }

            Vec3 t0 = new Vec3(0.05f, 0.02f, 0.065f, -1f), t1 = new Vec3(0.11f, 0.035f, 0.075f, -1f);
            for (float u = 0f; u <= 1.0001f; u += 0.0667f)
                for (int a = 0; a < 8; a++)
                {
                    double t = a * Math.PI / 4;
                    Vec3 c = t0 + (t1 - t0) * u;
                    pts.Add(new Vec3(c.x, c.y + 0.009f * (float)Math.Cos(t), c.z + 0.009f * (float)Math.Sin(t), -1f));
                }

            VrFingerRig.Fit fit = VrFingerRig.FitHand(pts, 0.09f, 0.012f);
            Check("the rig fits (" + fit.Why + ")", fit.Valid);
            if (!fit.Valid)
                return;

            Check("the thumb is found, on +z", fit.HasThumb && fit.ThumbSide > 0f);
            Check("the palm side is +y (the thumb lump's side)", fit.PalmSign > 0f);
            Check("index ~8.4 cm from its MCP (got " + fit.Length[1].ToString("F3") + ")", Math.Abs(fit.Length[1] - 0.084f) < 0.01f);
            Check("middle is the longest finger", fit.Length[2] > fit.Length[1] && fit.Length[2] > fit.Length[3] && fit.Length[2] > fit.Length[4]);

            bool bounded = true;
            foreach (Vec3 v in pts)
            {
                VrFingerRig.Weigh(fit, v, out Vec3 w);
                float sum = w.x + w.y + w.z;
                bounded &= w.x >= 0f && w.y >= 0f && w.z >= 0f && sum <= 1.0001f;
            }

            Check("every weight is in [0, 1] and sums to at most 1", bounded);
            Check("a palm point moves with no finger", VrFingerRig.Weigh(fit, new Vec3(0.03f, 0.01f, 0f, -1f), out _) < 0);

            var middleTip = new Vec3(0.2f, -0.004f, 0.016f, -1f);
            int digit = VrFingerRig.Weigh(fit, middleTip, out Vec3 wt);
            Check("the middle fingertip rides the middle finger's distal bone", digit == 2 && wt.z > 0.9f);
            Check("the thumb tip rides the thumb", VrFingerRig.Weigh(fit, t1, out _) == 0);

            Vec3 contactThumbRelax = new Vec3(12f, 12f, 10f), contactThumbFist = new Vec3(35f, 45f, 60f);
            Vec3 thumbTurn = VrFingerRig.ContactTurn(fit, 0, 0f, 0f, -1f);
            Vec3 thumbTip = VrFingerRig.Tip(fit, 0);
            Vec3 thumbLifted = new VrFingerRig.Posed(fit, 0, Vec3.Zero, thumbTurn)
                .Apply(thumbTip, new Vec3(0f, 0f, 1f));
            Check("TEST 880: a contacting thumb lifts away from the palm on its own axis, at most 30 degrees",
                Vec3.DotProduct(thumbLifted - thumbTip, fit.Normal) < -0.01f
                && Math.Abs(thumbTurn.Length - (float)Math.PI / 6f) < 1e-5f);
            bool thumbSafe = true;
            for (int k = 0; k <= 10; k++)
            {
                float c = -k / 10f;
                Vec3 angles = VrFingerRig.CurlAngles(contactThumbRelax, contactThumbFist, Vec3.Zero, c);
                Vec3 turn = VrFingerRig.ContactTurn(fit, 0, 0f, 0f, c);
                thumbSafe &= angles.x >= 0f && angles.y >= 0f && angles.z >= 0f
                    && turn.Length <= (float)Math.PI / 6f + 1e-5f;
            }
            Check("TEST 880: thumb contact straightens the joints without reversing them 60 degrees across the palm", thumbSafe);
            Expect("TEST 880: positive thumb curl keeps the existing grip opposition", VrFingerRig.ContactTurn(fit, 0, 0f, 0f, 0.7f), Vec3.Zero);

            // 492: the thumb's index-facing side, 7.5 mm from the index column near its
            // base - 490's "8 mm past the index" cut left it at bind (the flap at the web).
            Vec3 thumbInner = t0 + (t1 - t0) * 0.15f + new Vec3(0f, 0f, -0.009f, -1f);
            Check("the thumb's index-facing side rides the thumb", VrFingerRig.Weigh(fit, thumbInner, out _) == 0);
            bool indexKept = true;
            for (float x = 0.1f; x <= tip[3]; x += 0.004f)
                for (int a = 0; a < 8; a++)
                {
                    double t = a * Math.PI / 4;
                    var p = new Vec3(x, -0.012f + 0.008f * (float)Math.Cos(t), fz[3] + 0.008f * (float)Math.Sin(t), -1f);
                    indexKept &= VrFingerRig.Weigh(fit, p, out _) != 0;
                }

            Check("the thumb takes no point of the index beside it", indexKept);

            // 497: fingers slid along a handle across them (z) close on the middle
            // finger until they touch - the synthetic tubes (8 mm) stand 33-34 mm apart.
            var zero = new Vec3[VrFingerRig.Digits];
            var radii = new float[VrFingerRig.Digits][];
            for (int f = 0; f < VrFingerRig.Digits; f++)
                radii[f] = new[] { 0.008f, 0.008f, 0.008f, 0.008f };
            Vec3[] slid = VrFingerRig.SideBySide(fit, zero, zero, radii, new Vec3(0f, 0f, 1f, -1f), 0.001f, 0.05f);
            float zi = fz[3] + slid[1].z, zm = fz[2], zr = fz[1] + slid[3].z, zp = fz[0] + slid[4].z;
            Check("side by side: the index and ring close on the middle finger, the pinky on the ring (gaps "
                  + ((zi - zm - 0.016f) * 1000f).ToString("F1") + "/" + ((zm - zr - 0.016f) * 1000f).ToString("F1") + "/"
                  + ((zr - zp - 0.016f) * 1000f).ToString("F1") + " mm)",
                  slid[1].z < 0f && slid[3].z > 0f && slid[4].z > 0f && slid[2].Length == 0f
                  && Math.Abs(zi - zm - 0.017f) < 0.0015f && Math.Abs(zm - zr - 0.017f) < 0.0015f
                  && Math.Abs(zr - zp - 0.017f) < 0.0015f);
            Check("side by side: no finger slides further than allowed",
                  VrFingerRig.SideBySide(fit, zero, zero, radii, new Vec3(0f, 0f, 1f, -1f), 0.001f, 0.01f)[4].Length <= 0.0101f);

            Expect("zero angles leave a point where it is", VrFingerRig.Bend(fit, 2, Vec3.Zero, middleTip, wt), middleTip);

            // 870: the GPU's blend of three bind-space joints is the copy's own bent point.
            {
                var restFrame = new MatrixFrame(Mat3.Identity, new Vec3(0.31f, -0.12f, 1.43f, -1f));
                restFrame.rotation.RotateAboutUp(0.7f);
                restFrame.rotation.RotateAboutSide(-0.4f);
                Vec3 ang = VrFingerRig.Angles(new Vec3(8f, 12f, 8f, -1f), new Vec3(85f, 100f, 70f, -1f), 0.63f);
                Vec3 tw = fit.Normal * 0.2f, sl = new Vec3(0f, 0f, 0.004f, -1f);
                var w3 = new Vec3(0.2f, 0.3f, 0.4f, -1f);
                var mats = new float[36];
                VrFingerRig.BindJoints(fit, 2, ang, tw, sl, restFrame, mats, 0);
                Vec3 bind = restFrame.origin + restFrame.rotation.TransformToParent(middleTip);
                Vec3 copy = restFrame.origin + restFrame.rotation.TransformToParent(
                    VrFingerRig.Bend(fit, 2, ang, tw, middleTip, w3) + sl * (w3.x + w3.y + w3.z));
                Vec3 gpu = bind * (1f - w3.x - w3.y - w3.z) + VrFingerRig.Through(mats, 0, bind) * w3.x
                           + VrFingerRig.Through(mats, 12, bind) * w3.y + VrFingerRig.Through(mats, 24, bind) * w3.z;
                Check("TEST 870: the GPU joints bend a point where its copy put it (off by "
                      + ((gpu - copy).Length * 1000f).ToString("F3") + " mm)", (gpu - copy).Length < 1e-4f);
            }

            // 872: a finger closing onto a surface in front of the palm stops on it; one
            // pressed flat opens past relaxed; with nothing near it keeps its curl.
            {
                Vec3 relaxD = new Vec3(12f, 22f, 10f, -1f), fistD = new Vec3(85f, 100f, 70f, -1f), backD = new Vec3(-15f, -3f, -8f, -1f);
                Vec3 knuckleAt = fit.Joint[2, 0];
                var nrm = new[] { fit.Normal * -1f };
                // How far in front of the palm the relaxed finger and the fist reach.
                float Reach(float c)
                {
                    Vec3 ang2 = VrFingerRig.CurlAngles(relaxD, fistD, backD, c);
                    Vec3 tw2 = fit.Normal * VrFingerRig.Spread(fit, 2, 0.7f, 0.75f, c);
                    var pz = new VrFingerRig.Posed(fit, 2, ang2, tw2);
                    float m = 0f;
                    foreach (Vec3 q in new[] { pz.Apply(fit.Joint[2, 1], new Vec3(1f, 0f, 0f, -1f)), pz.Apply(fit.Joint[2, 2], new Vec3(0f, 1f, 0f, -1f)),
                                               pz.Apply(VrFingerRig.Tip(fit, 2), new Vec3(0f, 0f, 1f, -1f)) })
                        m = Math.Max(m, Vec3.DotProduct(q - knuckleAt, fit.Normal));
                    return m;
                }

                float relaxReach = Reach(0f), fistReach = Reach(1f);
                var off = new[] { Vec3.DotProduct(knuckleAt + fit.Normal * ((relaxReach + fistReach) * 0.5f + 0.007f), nrm[0]) };
                float free = VrFingerRig.Conform(fit, 2, relaxD, fistD, backD, 0.7f, 0.75f, MatrixFrame.Identity, nrm, off, 0, 0.006f, 1f);
                float stop = VrFingerRig.Conform(fit, 2, relaxD, fistD, backD, 0.7f, 0.75f, MatrixFrame.Identity, nrm, off, 1, 0.006f, 1f);
                Check("TEST 872: nothing near, the finger closes all the way", free == 1f);
                Check("TEST 872: a surface between the relaxed finger's reach (" + relaxReach.ToString("F3") + " m) and the fist's ("
                      + fistReach.ToString("F3") + " m) stops the closing finger (curl " + stop.ToString("F2") + ")",
                      stop > 0f && stop < 0.9f);
                off[0] = Vec3.DotProduct(knuckleAt + fit.Normal * 0.002f, nrm[0]);
                float flat = VrFingerRig.Conform(fit, 2, relaxD, fistD, backD, 0.7f, 0.75f, MatrixFrame.Identity, nrm, off, 1, 0.006f, 0f);
                Check("TEST 872: the palm pressed flat bends the relaxed finger back (curl " + flat.ToString("F2") + ")", flat < 0f);

                // 878: relaxed over a surface it does not yet touch, the finger curls on down onto it.
                off[0] = Vec3.DotProduct(knuckleAt + fit.Normal * (relaxReach + 0.012f), nrm[0]);
                float hang = VrFingerRig.Conform(fit, 2, relaxD, fistD, backD, 0.7f, 0.75f, MatrixFrame.Identity, nrm, off, 1, 0.006f, 0f);
                float drape = VrFingerRig.Conform(fit, 2, relaxD, fistD, backD, 0.7f, 0.75f, MatrixFrame.Identity, nrm, off, 1, 0.006f, 0f, 0.5f);
                Check("TEST 878: a relaxed finger above a surface drapes down onto it (curl " + hang.ToString("F2") + " -> "
                      + drape.ToString("F2") + ")", hang == 0f && drape > 0.01f && drape < 0.5f);

                Vec3 strongerBack = new Vec3(-35f, -10f, -15f);
                Vec3 oldTip = new VrFingerRig.Posed(fit, 2, VrFingerRig.CurlAngles(relaxD, fistD, backD, -1f), Vec3.Zero)
                    .Apply(VrFingerRig.Tip(fit, 2), new Vec3(0f, 0f, 1f));
                Vec3 upTip = new VrFingerRig.Posed(fit, 2, VrFingerRig.CurlAngles(relaxD, fistD, strongerBack, -1f), Vec3.Zero)
                    .Apply(VrFingerRig.Tip(fit, 2), new Vec3(0f, 0f, 1f));
                Check("TEST 877: the stronger bend-back lifts the fingertip farther from the palm",
                    Vec3.DotProduct(upTip - oldTip, fit.Normal) < -0.01f);

                var rotation = Mat3.Identity;
                rotation.RotateAboutUp(0.8f);
                rotation.RotateAboutSide(-0.6f);
                var hand = new MatrixFrame(rotation, new Vec3(3f, -2f, 1f));
                var rotatedN = new[] { rotation.TransformToParent(nrm[0]) };
                var rotatedO = new[] { off[0] + Vec3.DotProduct(hand.origin, rotatedN[0]) };
                float turned = VrFingerRig.Conform(fit, 2, relaxD, fistD, backD, 0.7f, 0.75f, hand,
                    rotatedN, rotatedO, 1, 0.006f, 0f, 0.5f);
                Check("TEST 878: rotating and translating the hand and surface preserves the contact curl",
                    Math.Abs(turned - drape) < 0.001f);

                float ends = Math.Max(Reach(0f), Reach(1f)), peak = ends;
                for (int k = 1; k < 8; k++)
                    peak = Math.Max(peak, Reach(k / 8f));
                float ridge = (peak + ends) * 0.5f;
                off[0] = Vec3.DotProduct(knuckleAt + fit.Normal * (ridge + 0.006f), nrm[0]);
                float firstTouch = VrFingerRig.Conform(fit, 2, relaxD, fistD, backD, 0.7f, 0.75f,
                    MatrixFrame.Identity, nrm, off, 1, 0.006f, 0f, 1f);
                Check("TEST 878: a curl whose end clears the surface stops at its first contact",
                    peak > ends + 0.001f && firstTouch > 0f && firstTouch < 1f && Reach(firstTouch) <= ridge + 0.0001f);

                off[0] = Vec3.DotProduct(knuckleAt + fit.Normal * 0.3f, nrm[0]);
                Check("TEST 878: drape leaves a finger alone when the surface is out of reach",
                    VrFingerRig.Conform(fit, 2, relaxD, fistD, backD, 0.7f, 0.75f, MatrixFrame.Identity,
                        nrm, off, 1, 0.006f, 0.2f, 0.5f) == 0.2f);

                var back60 = new Vec3(-60f, 0f, 0f);
                Vec3 up60 = VrFingerRig.CurlAngles(relaxD, fistD, back60, -1f);
                Check("TEST 879: upward bend reaches 60 degrees at the base with the other joints straight",
                    Math.Abs(up60.x + (float)Math.PI / 3f) < 1e-5f && Math.Abs(up60.y) < 1e-5f && Math.Abs(up60.z) < 1e-5f);

                nrm[0] = -fit.Normal;
                off[0] = Vec3.DotProduct(knuckleAt + fit.Normal * 0.002f, nrm[0]);
                float pushUp = VrFingerRig.Conform(fit, 2, relaxD, fistD, back60, 0.7f, 0.75f,
                    MatrixFrame.Identity, nrm, off, 1, 0.006f, 0f);
                Check("TEST 879: a surface on the palm side bends the finger upward", pushUp < 0f);

                nrm[0] = fit.Normal;
                off[0] = Vec3.DotProduct(knuckleAt + fit.Normal * 0.012f, nrm[0]);
                float pushDown = VrFingerRig.Conform(fit, 2, relaxD, fistD, back60, 0.7f, 0.75f,
                    MatrixFrame.Identity, nrm, off, 1, 0.006f, 0f);
                Check("TEST 879: touching from the opposite angle curls the finger downward", pushDown > 0f);

                nrm[0] = -fit.Dir[2];
                off[0] = Vec3.DotProduct(knuckleAt + fit.Dir[2] * 0.065f, nrm[0]);
                float headOn = VrFingerRig.Conform(fit, 2, relaxD, fistD, back60, 0.7f, 0.75f,
                    MatrixFrame.Identity, nrm, off, 1, 0.006f, 0f);
                Check("TEST 879: a fingertip-first push chooses the nearer downward bend instead of always opening upward",
                    headOn > 0f && headOn < 0.6f);

                nrm[0] = fit.Normal;
                off[0] = Vec3.DotProduct(knuckleAt + fit.Normal * 0.1f, nrm[0]);
                float limited = VrFingerRig.Conform(fit, 2, relaxD, fistD, back60, 0.7f, 0.75f,
                    MatrixFrame.Identity, nrm, off, 1, 0.006f, 0f);
                Check("TEST 879: a contact beyond the joint range still bends toward the least penetration",
                    limited > 0f && limited <= 1f);

                // TEST 921: the way the surface pushes is the way it bends, and stays so.
                nrm[0] = -fit.Normal;
                off[0] = Vec3.DotProduct(knuckleAt + fit.Normal * 0.002f, nrm[0]);
                int padWay = 0;
                float pad = VrFingerRig.Conform(fit, 2, relaxD, fistD, back60, 0.7f, 0.75f,
                    MatrixFrame.Identity, nrm, off, 1, 0.006f, 0.3f, 0f, ref padWay);
                Check("TEST 921: pressed on the pad side the finger bends back (curl " + pad.ToString("F2") + ")",
                    padWay == -1 && pad < 0.3f);

                nrm[0] = fit.Normal;
                off[0] = Vec3.DotProduct(knuckleAt + fit.Normal * 0.012f, nrm[0]);
                int backWay = 0;
                float curled = VrFingerRig.Conform(fit, 2, relaxD, fistD, back60, 0.7f, 0.75f,
                    MatrixFrame.Identity, nrm, off, 1, 0.006f, 0f, 0f, ref backWay);
                Check("TEST 921: pressed on the back of the finger it curls (curl " + curled.ToString("F2") + ")",
                    backWay == 1 && curled > 0f);

                // Head-on, curling is the nearer way out - but a finger already bent
                // back by this contact stays back instead of flipping into a fist.
                nrm[0] = -fit.Dir[2];
                off[0] = Vec3.DotProduct(knuckleAt + fit.Dir[2] * 0.065f, nrm[0]);
                int keptWay = -1;
                float kept = VrFingerRig.Conform(fit, 2, relaxD, fistD, back60, 0.7f, 0.75f,
                    MatrixFrame.Identity, nrm, off, 1, 0.006f, 0f, 0f, ref keptWay);
                Check("TEST 921: a finger bent back stays back as the surface comes closer (curl " + kept.ToString("F2") + ")",
                    keptWay == -1 && kept <= 0f);

                off[0] = Vec3.DotProduct(knuckleAt + fit.Normal * 0.3f, nrm[0] = -fit.Normal);
                VrFingerRig.Conform(fit, 2, relaxD, fistD, back60, 0.7f, 0.75f,
                    MatrixFrame.Identity, nrm, off, 1, 0.006f, 0f, 0f, ref keptWay);
                Check("TEST 921: the way is forgotten once the finger is clear", keptWay == 0);
            }

            Vec3 relax = new Vec3(8f, 12f, 8f, -1f), full = new Vec3(85f, 100f, 70f, -1f);
            Vec3 half = VrFingerRig.Bend(fit, 2, VrFingerRig.Angles(relax, full, 0.5f), middleTip, wt);
            Check("half a curl swings the tip toward the palm (y +" + (half.y - middleTip.y).ToString("F3") + ")",
                  half.y > middleTip.y + 0.04f);
            Vec3 fist = VrFingerRig.Angles(relax, full, 1f);
            Vec3 bent = VrFingerRig.Bend(fit, 2, fist, middleTip, wt);
            Check("a fist tucks the tip back under the palm (x " + (bent.x - middleTip.x).ToString("F3") + ")",
                  bent.y > middleTip.y && bent.x < middleTip.x - 0.08f);

            // 489: the weight ramps across the MCP, so the knuckle rounds over.
            Vec3 mcp = fit.Joint[2, 0];
            VrFingerRig.Weigh(fit, new Vec3(mcp.x + 0.006f, -0.004f, 0.016f, -1f), out Vec3 atKnuckle);
            Check("over the knuckle a finger point is partly weighted (" + (atKnuckle.x + atKnuckle.y + atKnuckle.z).ToString("F2") + ")",
                  atKnuckle.x + atKnuckle.y + atKnuckle.z > 0.2f && atKnuckle.x + atKnuckle.y + atKnuckle.z < 0.8f);
            VrFingerRig.Weigh(fit, new Vec3(fit.KnuckleX + 0.03f, -0.004f, 0.016f, -1f), out Vec3 past);
            Check("2-3 cm past the web it rides its finger fully", past.x + past.y + past.z > 0.99f);

            // 489: a real hand's proportions - the pinky's knuckle furthest back,
            // the middle finger's end segment the longest, the pinky's the shortest.
            float End(int f) => fit.Length[f] - Vec3.DotProduct(fit.Joint[f, 2] - fit.Joint[f, 0], fit.Dir[f]);
            Check("the knuckles arc back: the pinky's and ring's behind the middle's (MCP x " + fit.Joint[4, 0].x.ToString("F3") + " / "
                  + fit.Joint[3, 0].x.ToString("F3") + " / " + fit.Joint[2, 0].x.ToString("F3") + ")",
                  fit.Joint[4, 0].x < fit.Joint[2, 0].x - 0.005f && fit.Joint[3, 0].x <= fit.Joint[2, 0].x);
            Check("end segments: middle longest, pinky shortest (" + (End(1) * 1000f).ToString("F0") + "/" + (End(2) * 1000f).ToString("F0")
                  + "/" + (End(3) * 1000f).ToString("F0") + "/" + (End(4) * 1000f).ToString("F0") + " mm)",
                  End(2) >= End(1) && End(2) >= End(3) && End(4) <= End(1) && End(4) <= End(3));
            Check("a finger never shrinks: the index still reaches its tip", fit.Length[1] >= 0.083f);

            // 489: the thumb's weight ramps over its base, so the palm stays joined to it.
            float thumbLeast = 1f;
            foreach (Vec3 v in pts)
            {
                if (VrFingerRig.Weigh(fit, v, out Vec3 w) == 0)
                    thumbLeast = Math.Min(thumbLeast, w.x + w.y + w.z);
            }

            VrFingerRig.Weigh(fit, t1, out Vec3 wtip);
            Check("the thumb's base is partly weighted, its tip fully (least " + thumbLeast.ToString("F2") + ", tip "
                  + (wtip.x + wtip.y + wtip.z).ToString("F2") + ")",
                  thumbLeast < 0.8f && wtip.x + wtip.y + wtip.z > 0.99f);

            var knuckle = new Vec3(fit.KnuckleX - 0.02f, -0.012f, 0.016f, -1f);
            VrFingerRig.Weigh(fit, knuckle, out Vec3 wk);
            Check("behind the knuckle the fist moves nothing", (VrFingerRig.Bend(fit, 2, fist, knuckle, wk) - knuckle).Length < 0.001f);

            // TEST 483: a handle held across the palm (along z, on the palm side
            // just behind the knuckles) - each finger stops where it touches it.
            System.Collections.Generic.List<Vec3> Rod(float radius, float y)
            {
                var rod = new System.Collections.Generic.List<Vec3>();
                for (float z = -0.08f; z <= 0.0801f; z += 0.005f)
                    for (int a = 0; a < 12; a++)
                    {
                        double t = a * Math.PI / 6;
                        rod.Add(new Vec3(0.105f + radius * (float)Math.Cos(t), y + radius * (float)Math.Sin(t), z, -1f));
                    }
                return rod;
            }

            var channel = new Vec3(0.105f, 0.026f, 0f, -1f);
            VrFingerRig.Handle h = VrFingerRig.FitHandle(Rod(0.016f, 0.026f), channel, 0.07f);
            Check("a rod in the palm fits as a handle (" + h.Why + ")", h.Valid);
            if (h.Valid)
            {
                Check("its radius is the rod's, 16 mm (got " + (h.Radius * 1000f).ToString("F1") + ")", Math.Abs(h.Radius - 0.016f) < 0.002f);
                Check("its axis runs across the palm (z)", Math.Abs(h.Axis.z) > 0.99f);

                var fp = new System.Collections.Generic.List<Vec3>();
                var fw = new System.Collections.Generic.List<Vec3>();
                foreach (Vec3 v in pts)
                {
                    if (VrFingerRig.Weigh(fit, v, out Vec3 w) == 2 && w.x + w.y + w.z >= 0.3f)
                    {
                        fp.Add(v);
                        fw.Add(w);
                    }
                }

                const float deg = (float)(180.0 / Math.PI);
                Vec3 a = VrFingerRig.Wrap(fit, 2, relax, full, fp, fw, h, 0.002f);
                Vec3 fistRad = full * (1f / deg);
                Check("the middle finger's base stops on the rod, short of a fist (" + (a.x * deg).ToString("F0") + " deg)",
                      a.x > relax.x / deg && a.x < fistRad.x - 0.05f);

                float c1 = 0f;
                while (c1 < 1f && VrFingerRig.Angles(relax, full, c1 + 0.01f).x <= a.x)
                    c1 += 0.01f;
                Vec3 once = VrFingerRig.Angles(relax, full, c1);
                Check("then the middle and end joints wrap on past the first touch (" + (a.y * deg).ToString("F0") + "/"
                      + (a.z * deg).ToString("F0") + " vs " + (once.y * deg).ToString("F0") + "/" + (once.z * deg).ToString("F0") + " deg)",
                      a.y + a.z > once.y + once.z + 0.05f);

                float inside = float.MaxValue;
                for (int i = 0; i < fp.Count; i++)
                {
                    Vec3 d = VrFingerRig.Bend(fit, 2, a, fp[i], fw[i]) - h.Center;
                    float t = Vec3.DotProduct(d, h.Axis);
                    inside = Math.Min(inside, (d - h.Axis * t).Length);
                }

                Check("wrapped, no finger point sinks more than 3 mm into the rod - flesh pressing (closest "
                      + (inside * 1000f).ToString("F1") + " mm from its axis)", inside >= 0.016f - 0.004f);

                // 504: a fingertip cannot curl past its middle joint (491 took it to the fist: 65/36/70).
                Check("the end joint closes no further than the middle one (" + (a.y * deg).ToString("F0") + "/"
                      + (a.z * deg).ToString("F0") + " deg)", a.z <= a.y + 1e-4f);

                // 505: the arrow rests against the rod on the back of the hand's side
                // (left for a bow in the left hand), up it toward the index.
                Vec3 arrow = VrFingerRig.ArrowRest(fit, h, new Vec3[5], new Vec3[5], new Vec3[5], pts, 0.004f);
                float back = Vec3.DotProduct(arrow - h.Center, new Vec3(0f, -fit.PalmSign, 0f, -1f));
                Check("505: the arrow rests on the back of the hand's side of the stave (" + (back * 1000f).ToString("F0")
                      + " mm out, stave 16), toward the index (z " + arrow.z.ToString("F3") + ")",
                      back >= 0.016f && arrow.z * fit.ThumbSide >= h.Center.z * fit.ThumbSide);

                // 506: vertex spacing - seams (repeated spots) are not neighbours.
                var grid = new System.Collections.Generic.List<Vec3>();
                for (int i = 0; i < 10; i++)
                    for (int j = 0; j < 10; j++)
                    {
                        grid.Add(new Vec3(i * 0.01f, j * 0.01f, 0f, -1f));
                        grid.Add(new Vec3(i * 0.01f, j * 0.01f, 0f, -1f));
                    }
                Check("506: a 1 cm grid with every vertex doubled is 1 cm apart (" + (VrFingerRig.Spacing(grid) * 1000f).ToString("F1") + " mm)",
                      Math.Abs(VrFingerRig.Spacing(grid) - 0.01f) < 1e-4f);

                // 504: the measured widths of the synthetic 8 mm tubes.
                float[] wm = VrFingerRig.Widths(fit, 2, fp, fw);
                Check("a finger's width is measured along it (" + string.Join("/", System.Array.ConvertAll(wm, x => (x * 1000f).ToString("F1")))
                      + " mm, tube 8)", System.Array.TrueForAll(wm, x => Math.Abs(x - 0.008f) < 0.0025f));

                VrFingerRig.Handle thick = VrFingerRig.FitHandle(Rod(0.024f, 0.026f), channel, 0.07f);
                Vec3 at = VrFingerRig.Wrap(fit, 2, relax, full, fp, fw, thick, 0.002f);
                Check("a thicker rod stops the finger's base sooner (" + (at.x * deg).ToString("F0") + " < " + (a.x * deg).ToString("F0") + " deg)",
                      thick.Valid && at.x < a.x);

                // 489: a grip lying across the finger roots (487's sword stopped the
                // index unbent, 8/12/8): the points already inside it do not stop the curl.
                VrFingerRig.Handle roots = VrFingerRig.LineHandle(new Vec3(fit.Joint[2, 0].x + 0.012f, -0.004f, 0f, -1f),
                                                                  new Vec3(0f, 0f, 1f, -1f), channel, 0.016f, 0.07f);
                Vec3 ar = VrFingerRig.Wrap(fit, 2, relax, full, fp, fw, roots, 0.002f);
                Check("a grip across the finger roots still lets the finger wrap (" + (ar.x * deg).ToString("F0") + "/"
                      + (ar.y * deg).ToString("F0") + "/" + (ar.z * deg).ToString("F0") + " deg)",
                      ar.x + ar.y + ar.z > (relax.x + relax.y + relax.z) / deg + 1f);
            }

            var board = new System.Collections.Generic.List<Vec3>();
            for (float x = 0.04f; x <= 0.17f; x += 0.01f)
                for (float z = -0.07f; z <= 0.07f; z += 0.01f)
                    board.Add(new Vec3(x, 0.03f, z, -1f));
            Check("a flat board (a shield) is not taken for a handle", !VrFingerRig.FitHandle(board, channel, 0.07f).Valid);

            // 491: a handle sunk into the palm and in front of the knuckles is seated
            // on the palm, behind them; one already there stays put.
            {
                var palmPts = new System.Collections.Generic.List<Vec3>();
                foreach (Vec3 v in pts)
                {
                    if (VrFingerRig.Weigh(fit, v, out _) < 0)
                        palmPts.Add(v);
                }

                Vec3 normal = new Vec3(0f, fit.PalmSign, 0f, -1f);
                VrFingerRig.Handle sunk = VrFingerRig.LineHandle(new Vec3(fit.Joint[2, 0].x, 0.0f, 0f, -1f), new Vec3(0f, 0f, 1f, -1f),
                                                                 channel, 0.016f, 0.07f);
                Vec3 move = VrFingerRig.Seat(palmPts, sunk, normal, fit.Joint[2, 0], fit.Dir[2], 0.06f);
                Vec3 seated = sunk.Center + move;
                Check("a sunk handle is seated on the palm (bottom " + ((seated.y - 0.016f) * 1000f).ToString("F0")
                      + " mm, palm top 10 mm)", Math.Abs(seated.y - 0.016f - 0.011f) < 0.003f);
                Check("and behind the knuckles (front " + ((seated.x + 0.016f) * 1000f).ToString("F0") + " mm, MCP "
                      + (fit.Joint[2, 0].x * 1000f).ToString("F0") + " mm)", seated.x + 0.016f <= fit.Joint[2, 0].x + 0.0025f);

                VrFingerRig.Handle there = VrFingerRig.LineHandle(new Vec3(fit.Joint[2, 0].x - 0.02f, 0.03f, 0f, -1f),
                                                                  new Vec3(0f, 0f, 1f, -1f), channel, 0.016f, 0.07f);
                Check("a handle already resting on the palm behind the knuckles stays (moved "
                      + (VrFingerRig.Seat(palmPts, there, normal, fit.Joint[2, 0], fit.Dir[2], 0.06f).Length * 1000f).ToString("F1") + " mm)",
                      VrFingerRig.Seat(palmPts, there, normal, fit.Joint[2, 0], fit.Dir[2], 0.06f).Length < 0.002f);

                // 491: a thumb lying where the handle is lifts over it, clear of it.
                var tp = new System.Collections.Generic.List<Vec3>();
                var tw = new System.Collections.Generic.List<Vec3>();
                foreach (Vec3 v in pts)
                {
                    if (VrFingerRig.Weigh(fit, v, out Vec3 w) == 0 && w.x + w.y + w.z >= 0.3f)
                    {
                        tp.Add(v);
                        tw.Add(w);
                    }
                }

                VrFingerRig.Handle underThumb = VrFingerRig.LineHandle(new Vec3(0.085f, 0.015f, 0.07f, -1f), new Vec3(0f, 0f, 1f, -1f),
                                                                       channel, 0.012f, 0.07f);
                Vec3 lift = VrFingerRig.Lift(fit, 0, new Vec3(0f, 5f, 5f, -1f), new Vec3(35f, 45f, 60f, -1f), tp, tw, underThumb, 0f);
                bool clear = true;
                float rise = 0f;
                for (int i = 0; i < tp.Count; i++)
                {
                    Vec3 b = VrFingerRig.Bend(fit, 0, VrFingerRig.Angles(new Vec3(0f, 5f, 5f, -1f), new Vec3(35f, 45f, 60f, -1f), 0f), lift, tp[i], tw[i]);
                    Vec3 d = b - underThumb.Center;
                    float t = Vec3.DotProduct(d, underThumb.Axis);
                    clear &= Math.Abs(t) > underThumb.Half || (d - underThumb.Axis * t).Length >= 0.012f;
                    rise = Math.Max(rise, (b - tp[i]).y * fit.PalmSign);
                }

                Check("a thumb in the handle's way lifts over it (" + (lift.Length * 57.3f).ToString("F0") + " deg, up "
                      + (rise * 1000f).ToString("F0") + " mm), clear of it", lift.Length > 0.01f && clear && rise > 0f);
                Check("504: the lift is at most " + VrFingerRig.LiftMaxDeg + " deg, about an axis square to the palm normal",
                      lift.Length <= VrFingerRig.LiftMaxDeg / 57.29f + 1e-4f
                      && Math.Abs(Vec3.DotProduct(lift.NormalizedCopy(), new Vec3(0f, fit.PalmSign, 0f, -1f))) < 0.05f);

                // 504: a wall of points in the thumb's way (the wrapped fingers) stops it sooner.
                VrFingerRig.Handle away = VrFingerRig.LineHandle(new Vec3(0.3f, 0.3f, 0.3f, -1f), new Vec3(0f, 0f, 1f, -1f), channel, 0.01f, 0.01f);
                Vec3 thumbRelax = new Vec3(0f, 5f, 5f, -1f), thumbFist = new Vec3(35f, 45f, 60f, -1f);
                Vec3 free = VrFingerRig.Wrap(fit, 0, thumbRelax, thumbFist, tp, tw, away, 0f, Vec3.Zero);
                var wall = new System.Collections.Generic.List<Vec3>();
                for (int i = 0; i < tp.Count; i++)
                {
                    Vec3 halfWay = VrFingerRig.Bend(fit, 0, VrFingerRig.Angles(thumbRelax, thumbFist, 0.5f), Vec3.Zero, tp[i], tw[i]);
                    if (tw[i].x + tw[i].y + tw[i].z > 0.9f)
                        wall.Add(halfWay + new Vec3(0f, 0f, -0.004f, -1f));
                }
                var block = new VrFingerRig.Obstacle(wall);
                Vec3 stopped = VrFingerRig.Wrap(fit, 0, thumbRelax, thumbFist, tp, tw, away.With(block), 0f, Vec3.Zero);
                Check("504: alone the thumb closes to its fist; a wall half way stops it (" + (free.x * 57.3f).ToString("F0") + "/"
                      + (free.y * 57.3f).ToString("F0") + " -> " + (stopped.x * 57.3f).ToString("F0") + "/" + (stopped.y * 57.3f).ToString("F0") + " deg)",
                      free.x + free.y > stopped.x + stopped.y + 0.1f && block.Count > 0);
            }

            Mitten();

            Section("TESTs 482/487/488 finger hands: line handles, a real close, keys, touch");

            // 487: a crafted haft is a line. 483b's two-handed off hand had its
            // handle centred 0.381 m up the shaft and closed into a fist in the air.
            VrFingerRig.Handle line = VrFingerRig.LineHandle(new Vec3(0.105f, 0.026f, 0.38f, -1f), new Vec3(0f, 0f, 2f, -1f),
                                                             channel, 0.016f, 0.07f);
            Check("a line handle centres on the palm, not 0.38 m up the shaft (centre z "
                  + line.Center.z.ToString("F3") + ")", line.Valid && Math.Abs(line.Center.z) < 1e-4f
                  && Math.Abs(line.Center.x - 0.105f) < 1e-4f && Math.Abs(line.Axis.z - 1f) < 1e-4f);
            {
                var fp = new System.Collections.Generic.List<Vec3>();
                var fw = new System.Collections.Generic.List<Vec3>();
                foreach (Vec3 v in pts)
                {
                    if (VrFingerRig.Weigh(fit, v, out Vec3 w) == 2 && w.x + w.y + w.z >= 0.3f)
                    {
                        fp.Add(v);
                        fw.Add(w);
                    }
                }

                const float deg = (float)(180.0 / Math.PI);
                Vec3 onLine = VrFingerRig.Wrap(fit, 2, relax, full, fp, fw, line, 0.002f);
                Check("on that line the middle finger stops short of a fist (" + (onLine.x * deg).ToString("F0") + " deg)",
                      onLine.x < full.x / deg - 0.05f);
                Check("a line handle with no axis is no handle",
                      !VrFingerRig.LineHandle(Vec3.Zero, Vec3.Zero, channel, 0.016f, 0.07f).Valid);
            }

            // 488: the synthetic fingers are parallel - no splay to take back.
            Check("parallel fingers measure no splay (index " + (fit.Splay[1] * 57.3f).ToString("F1") + " deg)",
                  Math.Abs(fit.Splay[1]) < 0.035f && Math.Abs(fit.Splay[4]) < 0.035f);
            Expect("zero angles and zero spread leave a point where it is",
                   VrFingerRig.Bend(fit, 2, Vec3.Zero, 0f, middleTip, wt), middleTip);

            // 488: an index fanned 11 deg toward the thumb (+z) comes back toward
            // the middle finger as the hand closes; the palm stays put.
            fit.Splay[1] = -0.2f;
            var indexTip = new Vec3(0.165f, -0.004f, 0.05f, -1f);
            VrFingerRig.Weigh(fit, indexTip, out Vec3 wi);
            float spread = VrFingerRig.Spread(fit, 1, 0.4f, 0.9f, 1f);
            Vec3 together = VrFingerRig.Bend(fit, 1, Vec3.Zero, spread, indexTip, wi);
            Check("adduction turns the index tip toward the middle finger (z " + indexTip.z.ToString("F3") + " -> "
                  + together.z.ToString("F3") + ")", spread > 0f && together.z < indexTip.z - 0.005f);
            var palmPoint = new Vec3(0.03f, 0.01f, 0.03f, -1f);
            VrFingerRig.Weigh(fit, palmPoint, out Vec3 wp);
            Expect("adduction leaves the palm", VrFingerRig.Bend(fit, 1, Vec3.Zero, spread, palmPoint, wp), palmPoint);
            Check("the spread is less when open than in a fist",
                  Math.Abs(VrFingerRig.Spread(fit, 1, 0.4f, 0.9f, 0f)) < Math.Abs(spread));
            fit.Splay[1] = 0f;

            // 488: converging - a curled pinky (at -z, the thumb at +z) leans toward the thumb.
            VrFingerRig.Fit lean = VrFingerRig.FitHand(pts, 0.09f, 0.012f, new[] { 0f, 0f, 0f, 10f });
            var pinkyTip = new Vec3(0.165f, -0.004f, -0.05f, -1f);
            VrFingerRig.Weigh(fit, pinkyTip, out Vec3 wpk);
            VrFingerRig.Weigh(lean, pinkyTip, out Vec3 wpl);
            Vec3 plainFist = VrFingerRig.Bend(fit, 4, fist, pinkyTip, wpk);
            Vec3 leanFist = VrFingerRig.Bend(lean, 4, fist, pinkyTip, wpl);
            Check("a converging pinky's fist leans toward the thumb (z " + plainFist.z.ToString("F3") + " -> "
                  + leanFist.z.ToString("F3") + ")", lean.Valid && leanFist.z > plainFist.z + 0.003f);
            Expect("converging leaves the open pinky where it is", VrFingerRig.Bend(lean, 4, Vec3.Zero, pinkyTip, wpl), pinkyTip);

            // 488: keys with hysteresis - a grip held on a boundary does not flicker.
            int key = VrFingerRig.Key(0.5f, 10, -1);
            bool steady = true;
            for (int i = 0; i < 40; i++)
            {
                int next = VrFingerRig.Key(0.5f + (i % 2 == 0 ? 0.02f : -0.02f), 10, key);
                steady &= next == key;
                key = next;
            }

            Check("a curl jittering +-0.02 on a key boundary keeps its key", steady);
            Check("a full key's move switches the key", VrFingerRig.Key(0.5f + 1f / 9f, 10, key) != key);
            Check("the ends are reached", VrFingerRig.Key(1f, 10, 8) == 9 && VrFingerRig.Key(0f, 10, 1) == 0);

            // 482: the touch rules, on the physical controls.
            const uint bound = VrFingerRig.TouchTriggerBound | VrFingerRig.TouchThumbBound;
            Vec3 Free(float trigger, float squeeze, uint touch) => VrFingerRig.FreeCurls(trigger, squeeze, touch, 0.25f, 0.6f);
            Check("open, nothing touched: all relaxed", Free(0f, 0f, bound).Length < 1e-6f);
            Check("a finger resting on the trigger moves the index a little",
                  Math.Abs(Free(0f, 0f, bound | VrFingerRig.TouchTrigger).y - 0.25f) < 1e-6f);
            Check("trigger touch while gripping closes the index",
                  Math.Abs(Free(0f, 0.8f, bound | VrFingerRig.TouchTrigger).y - 1f) < 1e-6f);
            Check("the grip closes middle, ring and pinky", Math.Abs(Free(0f, 0.7f, bound).z - 0.7f) < 1e-6f);
            Check("the thumb on the stick rests at 0.6", Math.Abs(Free(0f, 0f, bound | VrFingerRig.TouchThumb).x - 0.6f) < 1e-6f);
            Check("a bound thumb sensor not touched keeps the thumb up, even gripping", Free(0f, 1f, bound).x == 0f);
            Check("a pull past the touch closes the index by the pull",
                  Math.Abs(Free(0.6f, 0f, bound | VrFingerRig.TouchTrigger).y - 0.6f) < 1e-6f);
            // 494: the touched index closes with the squeeze - it jumped shut at half.
            float worst = 0f;
            for (float sq = 0f; sq < 0.995f; sq += 0.01f)
                worst = Math.Max(worst, Math.Abs(Free(0f, sq + 0.01f, bound | VrFingerRig.TouchTrigger).y
                                                 - Free(0f, sq, bound | VrFingerRig.TouchTrigger).y));
            Check("the touched index closes with the grip, no jump (largest step " + worst.ToString("F3") + " per 0.01)", worst <= 0.05f);
            Check("unbound sensors: the pull stands in for the trigger touch, the grip for the thumb",
                  Math.Abs(Free(0.1f, 0f, 0u).y - 0.25f) < 1e-6f && Free(0f, 0f, 0u).y == 0f
                  && Math.Abs(Free(0f, 0.6f, 0u).x - 0.6f) < 1e-6f && Free(0f, 0.4f, 0u).x == 0f);

            VrFingerRig.Engaged(0f, 0u, out bool ei, out bool et);
            Check("holding with no sensors: index and thumb stay on the handle", ei && et);
            VrFingerRig.Engaged(0f, bound, out ei, out et);
            Check("holding, nothing touched: index and thumb come off", !ei && !et);
            VrFingerRig.Engaged(0.3f, bound | VrFingerRig.TouchThumb, out ei, out et);
            Check("holding, pulling and thumb touched: both on", ei && et);
        }

        /// <summary>TEST 504: a hand whose four fingers are one block, modelled as a
        /// fist round the grip (battania_warlord_bracers).</summary>
        private static void Mitten()
        {
            Section("TEST 504 mitten hands: four fingers in one curled block");
            const float rad = (float)(Math.PI / 180.0);
            var pts = new System.Collections.Generic.List<Vec3>();
            // The palm and the back of the hand, behind the knuckles.
            for (float x = 0f; x <= 0.12f; x += 0.006f)
                for (float z = -0.04f; z <= 0.0401f; z += 0.008f)
                {
                    pts.Add(new Vec3(x, -0.03f, z, -1f));
                    if (x < 0.07f)
                        pts.Add(new Vec3(x, 0.0f, z, -1f));
                }

            // The block: a middle finger's bones from (0.12, -0.018), modelled 100/80/20 deg,
            // a 1.1 cm tube swept across the knuckles.
            float len = 0.102f;
            float[] bone = { 0.49f * len, 0.30f * len, 0.21f * len };
            float[] turn = { 100f * rad, 180f * rad, 200f * rad };
            float u = 0.12f, w = -0.018f;
            for (int b = 0; b < 3; b++)
            {
                for (float t = 0f; t <= bone[b]; t += 0.004f)
                {
                    float cu = u + t * (float)Math.Cos(turn[b]), cw = w + t * (float)Math.Sin(turn[b]);
                    for (int a = 0; a < 8; a++)
                    {
                        double ang = a * Math.PI / 4;
                        for (float z = -0.04f; z <= 0.0401f; z += 0.01f)
                            pts.Add(new Vec3(cu + 0.011f * (float)Math.Cos(ang), cw + 0.011f * (float)Math.Sin(ang), z, -1f));
                    }
                }

                u += bone[b] * (float)Math.Cos(turn[b]);
                w += bone[b] * (float)Math.Sin(turn[b]);
            }

            var grip = new Vec3(0.09f, 0.008f, 0f, -1f);
            VrFingerRig.Fit fit = VrFingerRig.FitHand(pts, 0.09f, 0.012f, null, grip);
            Check("a curled block with no finger columns fits as a mitten (" + fit.Why + ")", fit.Valid && fit.Mitten);
            if (!fit.Valid || !fit.Mitten)
                return;

            Vec3 rest = fit.Rest[2] * (1f / rad);
            Check("its modelled angles are the block's, 100/80/20 (got " + rest.x.ToString("F0") + "/" + rest.y.ToString("F0") + "/"
                  + rest.z.ToString("F0") + ")", Math.Abs(rest.x - 100f) < 15f && Math.Abs(rest.y - 80f) < 15f && Math.Abs(rest.z - 20f) < 25f);

            int block = 0, palm = 0, stray = 0;
            Vec3 tip = Vec3.Zero, tipW = Vec3.Zero;
            float far = float.MinValue;
            foreach (Vec3 v in pts)
            {
                int d = VrFingerRig.Weigh(fit, v, out Vec3 wv);
                bool isPalm = v.x < 0.095f && v.y < 0.005f;
                if (isPalm)
                {
                    palm += d < 0 ? 1 : 0;
                    stray += d >= 0 && wv.x + wv.y + wv.z > 0.5f ? 1 : 0;
                }
                else if (d == 2)
                {
                    block++;
                }

                // The block's far end (its tip, curled back over the palm).
                if (d == 2 && wv.z > 0.99f && v.y > far)
                {
                    far = v.y;
                    tip = v;
                    tipW = wv;
                }
            }

            Check("the block rides the middle finger, the palm stays (block " + block + ", palm kept " + palm + ", palm moved " + stray + ")",
                  block > 200 && stray == 0);
            Expect("bent to its modelled pose, the block stays where it is", VrFingerRig.Bend(fit, 2, fit.Rest[2], tip, tipW), tip);
            Vec3 open = VrFingerRig.Bend(fit, 2, new Vec3(12f, 22f, 10f, -1f) * rad, tip, tipW);
            Check("relaxed, the block opens - its tip swings out past the knuckles (x " + tip.x.ToString("F3") + " -> "
                  + open.x.ToString("F3") + ")", open.x > 0.17f);
            // 509: the block is glued where it lies on the palm - a block point beside a
            // palm point barely moves, one far from any keeps its weight.
            var gd = new int[pts.Count];
            var gw = new Vec3[pts.Count];
            for (int i = 0; i < pts.Count; i++)
                gd[i] = VrFingerRig.Weigh(fit, pts[i], out gw[i]);
            var before = (Vec3[])gw.Clone();
            VrFingerRig.Glue(fit, pts, gd, gw);
            float nearest = float.MaxValue, nearW = 1f, farFrom = 0f;
            for (int i = 0; i < pts.Count; i++)
            {
                if (gd[i] < 0 || before[i].x + before[i].y + before[i].z < 0.99f)
                    continue;
                float d = float.MaxValue;
                for (int j = 0; j < pts.Count; j++)
                {
                    if (gd[j] < 0)
                        d = Math.Min(d, (pts[j] - pts[i]).Length);
                }
                float wsum = gw[i].x + gw[i].y + gw[i].z;
                if (d < nearest)
                {
                    nearest = d;
                    nearW = wsum;
                }
                if (d > 0.025f)
                    farFrom = Math.Max(farFrom, wsum);
            }
            Check("509: glued - the block point nearest the palm (" + (nearest * 1000f).ToString("F0") + " mm) moves less (weight "
                  + nearW.ToString("F2") + "), one far from it in full (" + farFrom.ToString("F2") + ")",
                  nearest < 0.02f && nearW < 0.95f && farFrom > 0.99f);

            Check("a mitten's fingers do not slide apart", VrFingerRig.SideBySide(fit, new Vec3[5], new Vec3[5], new float[5][], new Vec3(0f, 0f, 1f, -1f), 0f, 0.01f)[1].Length == 0f);
        }

        /// <summary>TEST 590: the split's ABI, its patches' parameter names, and
        /// the hand-bin packer (no overlaps, inside the bins, overflow refused).</summary>
        private static void UiSplit()
        {
            Section("interface image split (TEST 590)");

            Report(Marshal.SizeOf(typeof(BvrUiSplit)) == 40 &&
                   Marshal.OffsetOf(typeof(BvrUiSplit), "HudWidthM").ToInt32() == 32 &&
                   Marshal.OffsetOf(typeof(BvrUiSplit), "HudDistanceM").ToInt32() == 36,
                   "BvrUiSplit is 40 bytes with hudDistanceM last, as bvr_api.h has it");

            const BindingFlags Any = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static;
            Assembly asm = typeof(VrMelee).Assembly;

            // The remap postfixes bind screenX / screenY by name on all three
            // (static) WorldToScreen variants.
            foreach (string[] pair in new[]
                     {
                         new[] { "WorldToScreenPatch", "WorldToScreen" },
                         new[] { "WorldToScreenInsideUsableAreaPatch", "WorldToScreenInsideUsableArea" },
                         new[] { "WorldToScreenWithFixedZPatch", "WorldToScreenWithFixedZ" },
                     })
            {
                MethodInfo target = typeof(MBWindowManager).GetMethod(pair[1], Any);
                MethodInfo post = asm.GetType("BannerlordVR.Patches." + pair[0])?.GetMethod("Postfix", Any);
                var names = new System.Collections.Generic.HashSet<string>();
                if (target != null)
                    foreach (ParameterInfo p in target.GetParameters())
                        names.Add(p.Name);
                bool ok = target != null && post != null;
                if (ok)
                    foreach (ParameterInfo p in post.GetParameters())
                        ok &= names.Contains(p.Name);
                Report(ok, pair[0] + ".Postfix binds screenX/screenY on MBWindowManager." + pair[1]);
            }
            Type page = asm.GetType("BannerlordVR.Patches.UiPageSizePatch");
            var targets = page?.GetMethod("TargetMethods", Any)?.Invoke(null, null)
                as System.Collections.Generic.IEnumerable<MethodBase>;
            int count = 0;
            if (targets != null)
                foreach (MethodBase _ in targets)
                    count++;
            Report(count == 2, "the page-size patch finds the platform's Width and Height getters (" + count + ")");
            int Targets(string patch)
            {
                var found = asm.GetType("BannerlordVR.Patches." + patch)?.GetMethod("TargetMethods", Any)
                    ?.Invoke(null, null) as System.Collections.Generic.IEnumerable<MethodBase>;
                int n = 0;
                if (found != null)
                    foreach (MethodBase _ in found)
                        n++;
                return n;
            }
            int layouts = Targets("UiHandShiftPatch");
            Report(layouts >= 5, "the hand-move hook finds every ILayout.OnLayout (" + layouts + "; TEST 591)");
            int draws = Targets("UiSupersamplePatch");
            Report(draws == 2, "the clip-scale patch finds DrawImage and DrawText (" + draws + "; TEST 591)");
            Report(Type.GetType("TaleWorlds.Engine.GauntletUI.TwoDimensionEnginePlatform, TaleWorlds.Engine.GauntletUI")
                       ?.GetField("_activeScissor", BindingFlags.Instance | BindingFlags.NonPublic) != null,
                   "TwoDimensionEnginePlatform._activeScissor is still there for the clip scale");
            Report(asm.GetType("BannerlordVR.Patches.UiPageOriginPatch") != null &&
                   Type.GetType("TaleWorlds.GauntletUI.EventManager, TaleWorlds.GauntletUI")?.GetMethod("UpdatePositions",
                       BindingFlags.Instance | BindingFlags.NonPublic) != null,
                   "EventManager.UpdatePositions is still there for the page origin");

            Type wrist = asm.GetType("BannerlordVR.VR.VrWristHud");
            MethodInfo begin = wrist?.GetMethod("BeginPlan", Any);
            MethodInfo place = wrist?.GetMethod("Place", Any);
            if (begin == null || place == null)
            {
                Fail("VrWristHud.BeginPlan / Place not found (renamed?)");
                return;
            }

            // A 2560x1440 window: the bin under the HUD, the strip under the world.
            float[] a = { 1472, 676, 1088, 764 }, b = { 0, 1216, 1472, 224 };
            var bins = (float[][])asm.GetType("BannerlordVR.VR.VrUiSplit").GetField("HandBins", Any).GetValue(null);
            Array.Copy(a, bins[0], 4);
            Array.Copy(b, bins[1], 4);
            begin.Invoke(null, null);

            // The campaign palette at 1440p as the 590 run logged it - centre panel,
            // bar's right side, nav bar, chat - packed tallest first (TEST 591; in
            // slot order the chat fit nowhere and was punched into the world panel).
            float[][] items = { new float[] { 573, 95 }, new float[] { 818, 160 },
                                new float[] { 795, 93 }, new float[] { 660, 403 } };
            Array.Sort(items, (p, q) => q[1].CompareTo(p[1]));
            var placed = new System.Collections.Generic.List<float[]>();
            bool allIn = true;
            foreach (float[] it in items)
            {
                object[] args = { it[0], it[1], 0f, 0f };
                if (!(bool)place.Invoke(null, args))
                {
                    allIn = false;
                    continue;
                }
                float x = (float)args[2], y = (float)args[3];
                bool inA = x >= a[0] && y >= a[1] && x + it[0] <= a[0] + a[2] && y + it[1] <= a[1] + a[3];
                bool inB = x >= b[0] && y >= b[1] && x + it[0] <= b[0] + b[2] && y + it[1] <= b[1] + b[3];
                allIn &= inA || inB;
                placed.Add(new[] { x, y, it[0], it[1] });
            }
            Report(allIn && placed.Count == items.Length, "every palette piece lands inside a bin");

            bool overlap = false;
            for (int i = 0; i < placed.Count; i++)
                for (int j = i + 1; j < placed.Count; j++)
                    overlap |= placed[i][0] < placed[j][0] + placed[j][2] && placed[j][0] < placed[i][0] + placed[i][2] &&
                               placed[i][1] < placed[j][1] + placed[j][3] && placed[j][1] < placed[i][1] + placed[i][3];
            Report(!overlap, "no two pieces overlap (each crop holds only its own widget)");

            object[] huge = { 600f, 1400f, 0f, 0f };
            Report(!(bool)place.Invoke(null, huge), "a piece taller than every bin is refused (stays punched in place)");
        }

        private static void DeploymentCommanderHit()
        {
            Section("pre-battle commander hit testing");
            const BindingFlags Fields = BindingFlags.Instance | BindingFlags.NonPublic;
            Type widgetType = typeof(TaleWorlds.GauntletUI.BaseTypes.Widget);
            Type vectorType = typeof(TaleWorlds.TwoDimension.Rectangle2D).GetField("TopLeft").FieldType;
            object Vector(float x, float y) => Activator.CreateInstance(vectorType, x, y);
            void Bounds(TaleWorlds.GauntletUI.BaseTypes.Widget w, float x, float y, float width, float height)
            {
                object rect = TaleWorlds.TwoDimension.Rectangle2D.Create();
                rect.GetType().GetField("LocalPosition").SetValue(rect, Vector(x, y));
                rect.GetType().GetField("LocalScale").SetValue(rect, Vector(width, height));
                var bounds = (TaleWorlds.TwoDimension.Rectangle2D)rect;
                bounds.CalculateMatrixFrame(TaleWorlds.TwoDimension.Rectangle2D.Invalid);
                w.AreaRect = bounds;
            }
            TaleWorlds.GauntletUI.BaseTypes.Widget Make(string id, TaleWorlds.GauntletUI.BaseTypes.Widget parent)
            {
                // Only the hit-test tree is needed; no renderer or native input context.
                var w = (TaleWorlds.GauntletUI.BaseTypes.Widget)System.Runtime.Serialization.FormatterServices
                    .GetUninitializedObject(widgetType);
                widgetType.GetField("_children", Fields).SetValue(w,
                    new System.Collections.Generic.List<TaleWorlds.GauntletUI.BaseTypes.Widget>());
                widgetType.GetField("_parent", Fields).SetValue(w, parent);
                widgetType.GetField("_id", Fields).SetValue(w, id);
                parent?.Children.Add(w);
                return w;
            }
            var root = Make("Root", null);
            var container = Make("", root);
            var pool = Make("CaptainPool", container);
            var portrait = Make("Portrait", pool);
            Bounds(root, 0f, 0f, 2560f, 1440f);
            Bounds(container, 1230f, 12f, 100f, 60f);
            Bounds(pool, 1734f, 676f, 100f, 60f);
            Bounds(portrait, 1760f, 688f, 30f, 30f);
            MethodInfo collect = typeof(TaleWorlds.GauntletUI.EventManager)
                .GetMethod("CollectEnableWidgetsAt", BindingFlags.Static | BindingFlags.NonPublic);
            bool HitsPortrait()
            {
                var hits = new System.Collections.Generic.List<TaleWorlds.GauntletUI.BaseTypes.Widget>();
                collect.Invoke(null, new[] { (object)root, Vector(1775f, 703f), hits });
                return hits.Contains(portrait);
            }
            Report(!HitsPortrait(), "a visible commander outside its parent is skipped by vanilla mouse events");
            Type wrist = typeof(VrMelee).Assembly.GetType("BannerlordVR.VR.VrWristHud");
            var slots = (Array)wrist.GetField("Slots", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
            foreach (object slot in slots)
            {
                Type t = slot.GetType();
                if ((string)t.GetField("Layer").GetValue(slot) != "MissionOrderOfBattle")
                    continue;
                var find = (Func<TaleWorlds.GauntletUI.BaseTypes.Widget, TaleWorlds.GauntletUI.BaseTypes.Widget>)
                    t.GetField("Find").GetValue(slot);
                Bounds(find(root), 1734f, 676f, 100f, 60f);
                break;
            }
            Report(HitsPortrait(), "moving the selected commander container lets vanilla mouse events reach its portraits");
        }

        private static void SiegeAndLadder()
        {
            Section("siege machines and ladders by hand (TESTs 510-512)");

            const BindingFlags Any = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static;
            Assembly asm = typeof(VrSkinnedWeapon).Assembly;
            Type siege = asm.GetType("BannerlordVR.VR.VrSiege");
            Type ladder = asm.GetType("BannerlordVR.VR.VrLadder");
            MethodInfo wrap = siege?.GetMethod("WrapPi", Any);
            MethodInfo target = siege?.GetMethod("Target", Any);
            MethodInfo pressed = siege?.GetMethod("Pressed", Any);
            MethodInfo stick = ladder?.GetMethod("StickFor", Any);
            if (wrap == null || target == null || pressed == null || stick == null)
            {
                Fail("VrSiege.WrapPi/Target/Pressed or VrLadder.StickFor not found via reflection");
                return;
            }

            float W(float a) => (float)wrap.Invoke(null, new object[] { a });
            float Pi = (float)Math.PI;
            Approx("wrap: 350 deg is -10", W(350f * Pi / 180f), -10f * Pi / 180f);
            Approx("wrap: -190 deg is 170", W(-190f * Pi / 180f), 170f * Pi / 180f);
            Approx("wrap: pi stays pi", W(Pi), Pi);
            Approx("wrap: -pi is pi", W(-Pi), Pi);

            Vec2 T(float dir0, float rel0, float dYaw, float dElev, float ys, float ps, float pg) =>
                (Vec2)target.Invoke(null, new object[] { dir0, rel0, dYaw, dElev, ys, ps, pg });

            // The hand swept across the -x axis: atan2 jumps from +179 to -179 deg,
            // the machine must turn 2 deg, not 358.
            float a0 = 179f * Pi / 180f, a1 = -179f * Pi / 180f;
            Vec2 across = T(0.3f, 0.1f, a1 - a0, 0f, 1f, 1f, 1f);
            Approx("aim: a turn across +-pi is the short way (yaw)", across.x, 0.3f + 2f * Pi / 180f);
            Approx("aim: no elevation change keeps the release angle", across.y, 0.1f);
            Vec2 still = T(0.3f, 0.1f, 0f, 0f, 1f, 1f, 1f);
            Check("aim: hands where they took hold is where the machine stood", Near(still.x, 0.3f) && Near(still.y, 0.1f));
            Vec2 flipped = T(0f, 0f, 0.2f, 0.1f, -1f, -1f, 2f);
            Check("aim: the signs flip, the gain scales elevation only",
                  Near(flipped.x, -0.2f) && Near(flipped.y, -0.2f));

            MethodInfo pilotFrame = siege.GetMethod("PilotFrame", Any);
            MethodInfo aimOffset = siege.GetMethod("AimOffset", Any);
            if (pilotFrame == null || aimOffset == null)
                Fail("VrSiege.PilotFrame/AimOffset not found via reflection");
            else
            {
                MatrixFrame pin = MatrixFrame.Identity;
                pin.origin = new Vec3(0f, -1f, 1f);
                MatrixFrame PinPose(MatrixFrame machine, float turn, Vec3 slide) =>
                    (MatrixFrame)pilotFrame.Invoke(null, new object[] { machine, pin, turn, slide });
                Vec3 D(MatrixFrame machine, Vec3 hand, Vec3 pivot) =>
                    (Vec3)aimOffset.Invoke(null, new object[] { machine, hand, pivot });

                MatrixFrame land = PinPose(MatrixFrame.Identity, 0f, Vec3.Zero);
                Expect("pilot: stationary land machine keeps its position", land.origin, pin.origin);
                Expect("pilot: stationary land machine keeps its facing", land.rotation.f, pin.rotation.f);

                MatrixFrame ship = MatrixFrame.Identity;
                ship.origin = new Vec3(30f, 40f, 2f);
                ship.rotation.RotateAboutUp(Pi / 2f);
                MatrixFrame carried = PinPose(ship, 0f, Vec3.Zero);
                Expect("pilot: ship translation and yaw carry the pilot", carried.origin, new Vec3(31f, 40f, 3f));
                Expect("pilot: ship yaw carries the pilot's facing", carried.rotation.f, new Vec3(-1f, 0f, 0f));

                ship.rotation.RotateAboutSide(0.2f);
                ship.rotation.RotateAboutForward(-0.1f);
                carried = PinPose(ship, 0f, Vec3.Zero);
                Expect("pilot: ship pitch and roll keep the pilot on deck",
                       ship.TransformToLocalNonOrthogonal(carried).origin, pin.origin);
                Expect("pilot: ship pitch and roll carry the pilot's up", carried.rotation.u, ship.rotation.u);
                MatrixFrame moved = ship.TransformToLocalNonOrthogonal(PinPose(ship, 0.3f, new Vec3(0.2f, 0f, 0f)));
                Expect("pilot: stick slide stays relative to the moving deck", moved.origin, new Vec3(0.2f, -1f, 1f));
                Expect("pilot: stick turn stays relative to the moving deck", moved.rotation.f,
                       new Vec3(-(float)Math.Sin(0.3f), (float)Math.Cos(0.3f), 0f));

                Vec3 pivot = new Vec3(0f, 0f, 1f), hand = new Vec3(0f, -1f, 1.2f);
                Vec3 before = D(MatrixFrame.Identity, hand, pivot);
                Vec3 after = D(ship, ship.TransformToParent(hand), ship.TransformToParent(pivot));
                Expect("aim: ship movement and rocking do not move the hand target", after, before);
                hand.x += 0.2f;
                Expect("aim: a deliberate hand move still aims on a moving ship",
                       D(ship, ship.TransformToParent(hand), ship.TransformToParent(pivot)), new Vec3(0.2f, -1f, 0.2f));
            }

            float S(float below, float full, float sign) => (float)stick.Invoke(null, new object[] { below, 0f, full, sign });
            Approx("ladder: the hand on its latch is no climb", S(0f, 0.1f, 1f), 0f);
            Approx("ladder: 5 cm below of 10 is half forward", S(0.05f, 0.1f, 1f), 0.5f);
            Approx("ladder: far below is full forward, clamped", S(0.5f, 0.1f, 1f), 1f);
            Approx("ladder: above the latch climbs down, clamped", S(-0.5f, 0.1f, 1f), -1f);
            Approx("ladder: ladder_sign -1 flips it", S(0.05f, 0.1f, -1f), -0.5f);

            // TEST 511b: the deadband the climb settles in.
            float SD(float below) => (float)stick.Invoke(null, new object[] { below, 0.02f, 0.1f, 1f });
            Approx("ladder: inside the 2 cm deadband, no climb", SD(0.015f), 0f);
            Approx("ladder: 7 cm below with a 2 cm deadband is half", SD(0.07f), 0.5f);
            Approx("ladder: the deadband works climbing down too", SD(-0.07f), -0.5f);

            MethodInfo seg = ladder.GetMethod("SegmentDistance", Any);
            if (seg == null)
                Fail("VrLadder.SegmentDistance not found via reflection");
            else
            {
                float D(Vec3 p) => (float)seg.Invoke(null, new object[] { p, new Vec3(0f, 0f, 0f, -1f), new Vec3(0f, 2f, 4f, -1f) });
                Approx("ladder line: a point on it is 0 away", D(new Vec3(0f, 1f, 2f, -1f)), 0f);
                Approx("ladder line: 0.4 m to the side of it", D(new Vec3(0.4f, 1f, 2f, -1f)), 0.4f);
                Approx("ladder line: past the top end, from the end", D(new Vec3(0f, 2f, 5f, -1f)), 1f);
            }

            MethodInfo rotZ = siege.GetMethod("RotateZ", Any);
            if (rotZ == null)
                Fail("VrSiege.RotateZ not found via reflection");
            else
                Expect("grab offset turned 90 deg with the machine",
                       (Vec3)rotZ.Invoke(null, new object[] { new Vec3(0.3f, 0f, 0.1f, -1f), Pi / 2f }),
                       new Vec3(0f, 0.3f, 0.1f, -1f));

            // TEST 512d: a hand 1 m behind the pivot (barrel along +x), lowered 0.2 m,
            // lifts the barrel by atan(0.2) - the lever is geometry, no sign flip.
            MethodInfo liftM = siege.GetMethod("Lift", Any);
            if (liftM == null)
                Fail("VrSiege.Lift not found via reflection");
            else
            {
                Vec3 barrel = new Vec3(1f, 0f, 0f, -1f);
                float L(Vec3 d) => (float)liftM.Invoke(null, new object[] { d, (float)Math.Sqrt(d.x * d.x + d.y * d.y), barrel });
                float lifted = W(L(new Vec3(-1f, 0f, -0.2f, -1f)) - L(new Vec3(-1f, 0f, 0f, -1f)));
                Approx("lever: hands down behind the pivot lift the barrel", lifted, (float)Math.Atan(0.2));
                Vec2 lev = T(0f, 0f, 0f, L(new Vec3(-1f, 0f, -0.2f, -1f)) - L(new Vec3(-1f, 0f, 0f, -1f)), 1f, 1f, 1f);
                Approx("lever: the wrap across pi keeps it small", lev.y, (float)Math.Atan(0.2));
            }

            // TEST 519: the ring's sampled turn, its inverse, and the ratchet.
            Type ballista = asm.GetType("BannerlordVR.VR.VrBallista");
            MethodInfo ringAt = ballista?.GetMethod("RingAt", Any);
            MethodInfo paramFor = ballista?.GetMethod("ParamFor", Any);
            MethodInfo ratchet = ballista?.GetMethod("Ratchet", Any);
            if (ringAt == null || paramFor == null || ratchet == null)
                Fail("VrBallista.RingAt/ParamFor/Ratchet not found via reflection");
            else
            {
                float[] ring = { 0f, 1f, 1.2f, 4f };   // a still stretch in the middle
                float R(float p) => (float)ringAt.Invoke(null, new object[] { ring, p });
                float Pf(float r) => (float)paramFor.Invoke(null, new object[] { ring, r });
                Approx("ring: none at the start", R(0f), 0f);
                Approx("ring: between samples it interpolates", R(0.5f), 1.1f);
                Approx("ring: all of it at the end, clamped past", R(1.5f), 4f);
                Approx("ring: the parameter for a turn inverts it", Pf(R(0.8f)), 0.8f);
                Approx("ring: before the start is 0", Pf(-1f), 0f);
                Approx("ring: past the end is 1", Pf(9f), 1f);

                float Ra(float hand, float r, ref float off)
                {
                    object[] a = { hand, r, off };
                    float got = (float)ratchet.Invoke(null, a);
                    off = (float)a[2];
                    return got;
                }
                float o = 0.5f;
                Approx("ratchet: forward drives the ring", Ra(1.5f, 0.5f, ref o), 1.0f);
                o = 0.5f;
                Approx("ratchet: backward asks no less than the ring", Ra(0.2f, 0.5f, ref o), 0.5f);
                Approx("ratchet: and the hold slips back with the hand", o, -0.3f);
                Approx("ratchet: forward again drives at once from the slip", Ra(0.4f, 0.5f, ref o), 0.7f);
            }

            // TEST 522: a bolt laid along the groove seats; one carried across it does not.
            MethodInfo inGroove = ballista?.GetMethod("InGroove", Any);
            if (inGroove == null)
                Fail("VrBallista.InGroove not found via reflection");
            else
            {
                Vec3 tail = new Vec3(0f, 0f, 1f, -1f), dir = new Vec3(0f, 1f, 0f, -1f);
                float cos35 = (float)Math.Cos(35.0 * Math.PI / 180.0);
                bool G(Vec3 at, Vec3 f) => (bool)inGroove.Invoke(null, new object[] { at, f, tail, dir, 1.5f, 0.2f, cos35, 0f, 0f, 0f });
                Check("groove: along it, over its middle, seats", G(new Vec3(0.05f, 0.7f, 1.1f, -1f), dir));
                Check("groove: along it near the tail seats too", G(new Vec3(0f, 0.1f, 1.05f, -1f), dir));
                Check("groove: pointing back along it seats (either way)", G(new Vec3(0f, 0.7f, 1f, -1f), new Vec3(0f, -1f, 0f, -1f)));
                Check("groove: across it does not", !G(new Vec3(0f, 0.7f, 1f, -1f), new Vec3(1f, 0f, 0f, -1f)));
                Check("groove: 0.3 m above it does not", !G(new Vec3(0f, 0.7f, 1.3f, -1f), dir));
                Check("groove: past its tip does not", !G(new Vec3(0f, 1.9f, 1f, -1f), dir));

                float seatReach = (float)ballista.GetField("SeatM", Any).GetValue(null);
                float seatCos = (float)ballista.GetField("SeatCos", Any).GetValue(null);
                bool EasySeat(Vec3 at, Vec3 f) => (bool)inGroove.Invoke(null,
                    new object[] { at, f, tail, dir, 1.5f, seatReach, seatCos, 0f, 0f, 0f });
                Check("loading: a bolt held sideways over the groove now seats",
                      EasySeat(new Vec3(0f, 0.7f, 1.03f), new Vec3(1f, 0f, 0f)));
                Check("loading: 40 cm above the groove seats without precise alignment",
                      EasySeat(new Vec3(0f, 0.7f, 1.4f), new Vec3(0f, 0f, 1f)));
                Check("loading: a bolt down at the ammo pile does not seat",
                      !EasySeat(new Vec3(0f, 0.7f, 0.2f), dir));
                Check("loading: a bolt far beyond the tip does not seat",
                      !EasySeat(new Vec3(0f, 2.1f, 1f), dir));

                MethodInfo rackDistance = asm.GetType("BannerlordVR.VR.VrGrab").GetMethod("BoxDistance", Any);
                float rackReach = (float)ballista.GetField("RackM", Any).GetValue(null);
                float RackDistance(float z) => (float)rackDistance.Invoke(null, new object[] {
                    new Vec3(0f, 0f, z), new Vec3(-0.3f, -0.3f, 0f), new Vec3(0.3f, 0.3f, 0.1f) });
                Check("ammo pickup: a hand 60 cm above the pile is within reach", RackDistance(0.7f) <= rackReach);
                Check("ammo pickup: a hand 90 cm above the pile stays out of reach", RackDistance(1f) > rackReach);
            }

            // TEST 521: the stair view - a line fitted to height over distance walked.
            MethodInfo fitAt = asm.GetType("BannerlordVR.VR.VrCameraDriver")?.GetMethod("FitAt", Any);
            if (fitAt == null)
                Fail("VrCameraDriver.FitAt not found via reflection");
            else
            {
                const int n = 81;
                float[] path = new float[n], slope = new float[n], stairs = new float[n];
                for (int k = 0; k < n; k++)
                {
                    path[k] = k * 0.01f;
                    slope[k] = 0.5f * path[k];
                    stairs[k] = 0.2f * (float)Math.Floor(path[k] / 0.3f);   // 0.2 m risers, 0.3 m treads
                }
                float Fit(float[] z) => (float)fitAt.Invoke(null, new object[] { path, z, n, 0.8f });
                Approx("stairs view: a slope is exact (no lag)", Fit(slope), 0.4f);
                float off = Fit(stairs) - stairs[n - 1];
                Check("stairs view: a staircase is within half a riser of the step (" + off.ToString("F3") + " m)",
                      Math.Abs(off) <= 0.1f);
            }

            // TEST 520: a rung is a segment; the grip snaps onto it.
            MethodInfo closest = asm.GetType("BannerlordVR.VR.VrLadder")?.GetMethod("Closest", Any);
            if (closest == null)
                Fail("VrLadder.Closest not found via reflection");
            else
            {
                Vec3 C(Vec3 p) => (Vec3)closest.Invoke(null, new object[] { p, new Vec3(-0.3f, 0f, 1f, -1f), new Vec3(0.3f, 0f, 1f, -1f) });
                Expect("rung: a hand above it snaps down onto it", C(new Vec3(0.1f, 0.05f, 1.08f, -1f)), new Vec3(0.1f, 0f, 1f, -1f));
                Expect("rung: past its end, its end", C(new Vec3(0.6f, 0f, 1f, -1f)), new Vec3(0.3f, 0f, 1f, -1f));
            }

            bool P(float v, bool was) => (bool)pressed.Invoke(null, new object[] { v, was });
            Check("press: 0.5 does not press from up", !P(0.5f, false));
            Check("press: 0.5 holds once down (hysteresis)", P(0.5f, true));
            Check("press: 0.7 presses", P(0.7f, false));
            Check("press: 0.39 lets go", !P(0.39f, true));
        }

        // A pulled arrow held in two hands: its shaft turns about the first hand
        // to point at the second (StuckMissiles.TwoHanded).
        private static void PulledArrowTwoHands()
        {
            Section("Pulled arrow, two hands");
            Type stuck = typeof(VrConfig).Assembly.GetType("BannerlordVR.VR.Physics.StuckMissiles");
            Type heldType = stuck.GetNestedType("Held", BindingFlags.NonPublic);
            object held = Activator.CreateInstance(heldType, true);
            heldType.GetField("ShaftA").SetValue(held, new Vec3(-.4f, 0, 0));
            heldType.GetField("ShaftB").SetValue(held, new Vec3(.4f, 0, 0));
            heldType.GetField("HandFrame").SetValue(held, MatrixFrame.Identity);
            heldType.GetField("SecondAt").SetValue(held, new Vec3(0, .3f, 0));
            var world = (MatrixFrame)stuck.GetMethod("TwoHanded", BindingFlags.Static | BindingFlags.NonPublic)
                .Invoke(null, new object[] { held, MatrixFrame.Identity });
            Expect("shaft points at the second hand", world.TransformToParent(new Vec3(.4f, 0, 0)), new Vec3(0, .4f, 0));
            Expect("first hand stays on the shaft", world.origin, Vec3.Zero);
        }

        private static void Section(string name)
        {
            Console.WriteLine();
            Console.WriteLine("--- " + name + " ---");
        }

        private static void Expect(string what, Vec3 got, Vec3 want)
        {
            bool ok = Near(got.x, want.x) && Near(got.y, want.y) && Near(got.z, want.z);
            Report(ok, string.Format("{0,-32} got ({1,6:F3},{2,6:F3},{3,6:F3}) want ({4,6:F3},{5,6:F3},{6,6:F3})",
                what, got.x, got.y, got.z, want.x, want.y, want.z));
        }

        private static void Approx(string what, float got, float want)
        {
            Report(Near(got, want), string.Format("{0,-32} got {1,9:F5} want {2,9:F5}", what, got, want));
        }

        /// <summary>
        /// The arm IK's geometry, which is the half of it that can be checked
        /// without a running mission.
        ///
        /// The properties asserted here are the ones whose failure is invisible
        /// rather than loud: an elbow that is off its circle changes the segment
        /// lengths, which reads as the forearm growing and shrinking, and an arm
        /// that cannot straighten reads as "the IK feels stiff" long before anyone
        /// thinks to measure it.
        /// </summary>
        private static void ArmIkGeometry()
        {
            Console.WriteLine();
            Console.WriteLine("Arm IK geometry");

            const float a = 0.30f;      // upper arm
            const float b = 0.28f;      // forearm
            Vec3 shoulder = new Vec3(0f, 0f, 0f);
            Vec3 pole = new Vec3(0f, -0.3f, -1f);

            Vec3 elbow;
            float ua, ub;

            // 1. A reachable target. The two segments must actually connect the
            //    shoulder to the target - this is the definition of a correct
            //    solve, and it is worth asserting rather than assuming because
            //    every later stage changes the pole and none of them may break it.
            Vec3 mid = new Vec3(0.25f, 0.30f, -0.10f);
            Check("reachable target solves",
                VrArmIk.SolveElbowWithBend(shoulder, mid, pole, a, b, out elbow, out ua, out ub));
            Approx("upper segment length", (elbow - shoulder).Length, ua);
            Approx("fore segment length", (mid - elbow).Length, ub);
            Approx("lengths unchanged when reachable", ua + ub, a + b);

            // 2. Beyond reach: STRETCH, not clamp. The wrist must still land
            //    exactly on the target and the arm must be straight. Clamping
            //    instead is the specific bug that leaves an arm permanently bent,
            //    so this asserts the thing that distinguishes them.
            Vec3 far = new Vec3(0f, 1.2f, 0f);
            Check("out-of-reach target solves",
                VrArmIk.SolveElbowWithBend(shoulder, far, pole, a, b, out elbow, out ua, out ub));
            Approx("stretched upper reaches", (elbow - shoulder).Length, ua);
            Approx("stretched fore reaches", (far - elbow).Length, ub);
            Approx("segments now span the distance", ua + ub, (far - shoulder).Length);

            float straight = Vec3.DotProduct((elbow - shoulder).NormalizedCopy(),
                                             (far - elbow).NormalizedCopy());
            Check("arm is straight past full reach", straight > 0.9999f);

            // 3. Arm hanging straight down, at almost exactly full extension. This
            //    is the pose the whole stretch-not-clamp choice exists for, and the
            //    one where the pole is nearly parallel to the arm axis - so it also
            //    covers the degenerate-pole path.
            Vec3 down = new Vec3(0f, 0f, -(a + b) * 0.999f);
            Check("arm straight down solves",
                VrArmIk.SolveElbowWithBend(shoulder, down, pole, a, b, out elbow, out ua, out ub));
            Approx("upper still attached", (elbow - shoulder).Length, ua);
            Approx("fore still attached", (down - elbow).Length, ub);

            float downStraight = Vec3.DotProduct((elbow - shoulder).NormalizedCopy(),
                                                 (down - elbow).NormalizedCopy());
            Check("hanging arm is nearly straight", downStraight > 0.99f);

            // 4. Target folded closer than the segments can reach. The triangle has
            //    no solution; the solve must stay finite rather than produce NaN,
            //    because a NaN here is written into the skeleton and stays there.
            Vec3 tucked = new Vec3(0.01f, 0.01f, 0f);
            Check("degenerate fold solves",
                VrArmIk.SolveElbowWithBend(shoulder, tucked, pole, a, b, out elbow, out ua, out ub));
            Check("degenerate fold is finite",
                !float.IsNaN(elbow.x) && !float.IsNaN(elbow.y) && !float.IsNaN(elbow.z)
                && !float.IsInfinity(elbow.x) && !float.IsInfinity(elbow.y)
                && !float.IsInfinity(elbow.z));

            // 5. The elbow must lie ON its circle: its displacement from the
            //    shoulder-to-wrist line has to be perpendicular to that line. This
            //    is the invariant every later stage must preserve while it moves
            //    the elbow around the circle, so it is the one to guard now.
            Check("mid-reach target solves again",
                VrArmIk.SolveElbowWithBend(shoulder, mid, pole, a, b, out elbow, out ua, out ub));
            Vec3 axis = (mid - shoulder).NormalizedCopy();
            Vec3 fromLine = elbow - shoulder;
            Vec3 perp = fromLine - axis * Vec3.DotProduct(fromLine, axis);
            Check("elbow displacement is perpendicular to the arm axis",
                Math.Abs(Vec3.DotProduct(perp.NormalizedCopy(), axis)) < 1e-3f);

            // 6. The elbow goes to the side the pole names. With a down-and-back
            //    pole and the hand held out forward, the elbow must end up BELOW
            //    the straight line - if this flips, every anatomical constraint
            //    built on top of it is being applied to a mirrored elbow.
            Vec3 forward = new Vec3(0f, 0.45f, 0f);
            Check("forward reach solves",
                VrArmIk.SolveElbowWithBend(shoulder, forward, pole, a, b, out elbow, out ua, out ub));
            Check("elbow hangs below the shoulder-wrist line", elbow.z < -0.01f);

            // 7. Zero-length segments are refused rather than solved. A monster
            //    with a degenerate rest pose must not produce an arm at all.
            Check("zero-length upper arm is refused",
                !VrArmIk.SolveElbowWithBend(shoulder, mid, pole, 0f, b, out elbow, out ua, out ub));
            Check("target on the shoulder is refused",
                !VrArmIk.SolveElbowWithBend(shoulder, shoulder, pole, a, b, out elbow, out ua, out ub));
        }

        /// <summary>
        /// The anatomical constraints on the elbow direction.
        ///
        /// These are checked as PROPERTIES rather than against recorded numbers.
        /// An expected-value test would pin the tuning and have to be rewritten
        /// every time the feel is adjusted; "the elbow never points forward" is
        /// true of every version of this solver that is worth shipping, and stays
        /// true through stage C.
        /// </summary>
        private static void ArmBendConstraints()
        {
            Console.WriteLine();
            Console.WriteLine("Arm bend constraints");

            const float reach = 0.58f;
            Vec3 shoulderR = new Vec3(0.18f, 0f, 1.40f);
            Vec3 shoulderL = new Vec3(-0.18f, 0f, 1.40f);

            // A spread of hand positions covering the workspace: relaxed, forward
            // at chest, forward at face, out to the side, across the body, low and
            // across, overhead, and behind.
            Vec3[] targets =
            {
                new Vec3(0.20f, 0.02f, 0.95f),     // hanging at the side
                new Vec3(0.20f, 0.40f, 1.30f),     // forward, chest height
                new Vec3(0.15f, 0.35f, 1.60f),     // forward, face height
                new Vec3(0.60f, 0.10f, 1.40f),     // out to the side
                new Vec3(-0.15f, 0.35f, 1.35f),    // across the midline
                new Vec3(-0.10f, 0.20f, 1.05f),    // low and across
                new Vec3(0.20f, 0.10f, 1.85f),     // overhead
                new Vec3(0.25f, -0.25f, 1.20f),    // behind
            };

            // Reaching behind yourself is genuinely over-constrained: never-forward
            // and never-above-the-shoulder describe arcs of the elbow circle that do
            // not overlap there, so SOMETHING has to give and the ribs rule is the
            // one documented to give first. It stays in the sweep for the hard rules
            // and is excluded only from the soft one. Measured, not assumed - the
            // two arcs were worked out by hand for this pose.
            const int Behind = 7;

            int forward = 0, flat = 0, notUnit = 0, notPerp = 0, zero = 0;

            for (int ti = 0; ti < targets.Length; ti++)
            {
                Vec3 t = targets[ti];
                for (int side = 0; side < 2; side++)
                {
                    bool isLeft = side == 1;
                    Vec3 shoulder = isLeft ? shoulderL : shoulderR;
                    Vec3 target = isLeft ? new Vec3(-t.x, t.y, t.z) : t;

                    Vec3 bend = Bend(shoulder, target, reach, isLeft);

                    if (bend.LengthSquared < 1e-8f) { zero++; continue; }
                    if (Math.Abs(bend.Length - 1f) > 1e-3f) notUnit++;

                    Vec3 axis = (target - shoulder).NormalizedCopy();
                    if (Math.Abs(Vec3.DotProduct(bend, axis)) > 1e-3f) notPerp++;

                    // The elbow must never point forward. This is the constraint
                    // most likely to be broken by a later blend, because a blend of
                    // two non-forward directions can still land forward.
                    if (Vec3.DotProduct(bend, VrArmBend.Forward) > VrArmBend.ForwardLimit(axis) + 1e-3f) forward++;

                    // And never flat against the ribs: a real arm keeps a few
                    // degrees of abduction even hanging relaxed.
                    Vec3 outward = isLeft ? new Vec3(-1f, 0f, 0f) : new Vec3(1f, 0f, 0f);
                    Vec3 outPerp = VrArmBend.Perp(outward, axis);
                    // TEST 454: the ribs are beside the elbow only at or below the
                    // shoulder; a hand raised above it lets the elbow hang straight down.
                    if (ti != Behind && target.z <= shoulder.z && outPerp.LengthSquared > 1e-8f
                        && Vec3.DotProduct(bend, outPerp) < 0.11f) flat++;
                }
            }

            Check("a direction is produced for every pose", zero == 0);
            Check("every bend direction is unit length", notUnit == 0);
            Check("every bend direction is perpendicular to the arm", notPerp == 0);
            Check("the elbow never points forward past arm_ik_forward_tol (TEST 454)", forward == 0);
            Check("the elbow does not lie flat on the ribs where it can avoid it", flat == 0);

            // Cross-body swing: reaching across should push the elbow further out
            // than the same reach on its own side. Compared as a relative change,
            // so it survives retuning.
            {
                Vec3 own = new Vec3(0.30f, 0.35f, 1.35f);
                Vec3 across = new Vec3(-0.15f, 0.35f, 1.35f);

                Vec3 bOwn = Bend(shoulderR, own, reach, false);
                Vec3 bAcross = Bend(shoulderR, across, reach, false);

                Vec3 outward = new Vec3(1f, 0f, 0f);
                float oOwn = Vec3.DotProduct(bOwn, VrArmBend.Perp(outward, (own - shoulderR).NormalizedCopy()));
                float oAcross = Vec3.DotProduct(bAcross, VrArmBend.Perp(outward, (across - shoulderR).NormalizedCopy()));

                Check("reaching across swings the elbow further out", oAcross > oOwn);
            }

            // The swing is a chest-level aid. Raised to face height it must fade,
            // or the elbow flares into a pose nobody actually holds.
            {
                Vec3 lowAcross = new Vec3(-0.15f, 0.35f, 1.30f);
                Vec3 highAcross = new Vec3(-0.15f, 0.35f, 1.75f);

                Vec3 bLow = Bend(shoulderR, lowAcross, reach, false);
                Vec3 bHigh = Bend(shoulderR, highAcross, reach, false);

                Vec3 outward = new Vec3(1f, 0f, 0f);
                float oLow = Vec3.DotProduct(bLow, VrArmBend.Perp(outward, (lowAcross - shoulderR).NormalizedCopy()));
                float oHigh = Vec3.DotProduct(bHigh, VrArmBend.Perp(outward, (highAcross - shoulderR).NormalizedCopy()));

                Check("the cross-body swing fades above the shoulder", oHigh < oLow);
            }

            // Mirror symmetry. The two arms captured from a real animation would
            // differ; derived analytically they must not, and asymmetric elbows
            // from symmetric input is a fault that is obvious in a headset and
            // very hard to attribute.
            {
                Vec3 tR = new Vec3(0.10f, 0.35f, 1.30f);
                Vec3 tL = new Vec3(-0.10f, 0.35f, 1.30f);

                Vec3 bR = Bend(shoulderR, tR, reach, false);
                Vec3 bL = Bend(shoulderL, tL, reach, true);

                Check("the two arms are mirror images",
                    Math.Abs(bR.x + bL.x) < 1e-3f
                    && Math.Abs(bR.y - bL.y) < 1e-3f
                    && Math.Abs(bR.z - bL.z) < 1e-3f);
            }

            // The height rule, checked on the solved elbow because that is where it
            // actually has to hold.
            //
            // The assertion is "not above the SHOULDER", not "not above the wrist",
            // and the difference is geometry rather than tuning. With the hand
            // hanging at your side the arm is folded, and every point on the elbow's
            // circle then sits between shoulder and wrist - so "below the wrist" is
            // unreachable there, and correctly so: a bent arm at your side really
            // does have its elbow above its wrist. The solver asks for the lower of
            // the two and takes the lowest the circle allows when it cannot have it.
            // Asserting the unreachable version would be asserting a bug.
            {
                int above = 0;
                Vec3 shoulder = shoulderR;

                Vec3[] low =
                {
                    new Vec3(0.20f, 0.02f, 0.95f),
                    new Vec3(0.20f, 0.40f, 1.30f),
                    new Vec3(0.45f, 0.30f, 1.20f),
                    new Vec3(-0.10f, 0.25f, 1.10f),
                };

                foreach (Vec3 t in low)
                {
                    Vec3 elbow;
                    float ua, ub;
                    if (!VrArmIk.SolveElbow(shoulder, t, 0.30f, 0.28f, false, 1f,
                                            out elbow, out ua, out ub))
                        continue;

                    if (elbow.z > shoulder.z + 1e-3f) above++;
                }

                Check("a low hand never lifts the elbow above the shoulder", above == 0);
            }

            // And where the cap IS reachable, it must be met exactly rather than
            // approached - this is the pose that proves the swivel is being solved
            // and not merely nudged.
            {
                Vec3 shoulder = shoulderR;
                Vec3 t = new Vec3(0.20f, 0.40f, 1.30f);

                Vec3 elbow;
                float ua, ub;
                Check("reachable-cap pose solves",
                    VrArmIk.SolveElbow(shoulder, t, 0.30f, 0.28f, false, 1f,
                                       out elbow, out ua, out ub));
                Check("the elbow is brought to or below the wrist when it can be",
                    elbow.z <= t.z + 2e-3f);
            }

            // The cap must not move the elbow off its circle - the whole reason it
            // swivels the direction instead of displacing the joint. If this fails,
            // the arm is visibly changing length as the hand moves.
            {
                Vec3 shoulder = shoulderR;
                Vec3 t = new Vec3(0.45f, 0.30f, 1.15f);

                Vec3 elbow;
                float ua, ub;
                Check("capped pose solves",
                    VrArmIk.SolveElbow(shoulder, t, 0.30f, 0.28f, false, 1f,
                                       out elbow, out ua, out ub));
                Approx("the cap preserves the upper arm length", (elbow - shoulder).Length, ua);
                Approx("the cap preserves the forearm length", (t - elbow).Length, ub);
            }
        }

        /// <summary>
        /// The leg solve: the same triangle as the arm, its own pole, and the
        /// engine's animated feet as the target.
        ///
        /// Three properties matter and each one is a way the leg can be visibly
        /// wrong rather than subtly wrong: the segments must connect the hip to
        /// the ankle (a length error is a foot through the floor), the knee must
        /// stay on its circle (a displacement changes the leg's apparent length),
        /// and a crouching pelvis must move the knee FORWARD (a hyperextended leg
        /// at the exact moment the player squats).
        /// </summary>
        private static void LegIkGeometry()
        {
            Section("leg IK geometry");

            // A standing leg: hip at 0.9 m, ankle at 0.1 m, a real pair of lengths.
            var hip = new Vec3(0f, 0f, 0.90f, -1f);
            var ankle = new Vec3(0f, 0f, 0.10f, -1f);
            var toeDir = new Vec3(0f, 1f, 0f, -1f);
            const float Thigh = 0.42f;
            const float Calf = 0.40f;

            Vec3 knee, thighDir, calfDir;

            // The animated knee lies on the chord for a straight leg, so this is
            // also the fallback path (the toe names the plane).
            Vec3 onChord = hip + (ankle - hip) * 0.5f;
            Check("a straight leg solves",
                VrLegIk.Solve(hip, ankle, onChord, toeDir, Thigh, Calf,
                              out knee, out thighDir, out calfDir));

            Approx("thigh length is preserved", (knee - hip).Length, Thigh);
            Approx("shin length is preserved", (ankle - knee).Length, Calf);
            Check("the straight-leg knee falls forward", knee.y > ankle.y + 0.01f);

            // A hint that names a knee BEHIND the chord: a real knee does not do
            // that, and the leg must not follow the hint off a cliff.
            Vec3 backwards = hip + (ankle - hip) * 0.5f + new Vec3(0f, -0.30f, 0f, -1f);
            Check("a backwards hint still solves",
                VrLegIk.Solve(hip, ankle, backwards, toeDir, Thigh, Calf,
                              out knee, out thighDir, out calfDir));
            Check("the knee never bends backwards", knee.y > ankle.y - 1e-3f);

            // A crouch: the pelvis drops 0.2 m, the ankle does not move. The knee
            // has to come forward, which is the whole reason the leg is solved at
            // all rather than left to the animation.
            var crouchHip = new Vec3(0f, 0f, 0.70f, -1f);
            Vec3 straightKnee;
            Check("the standing knee is available for comparison",
                VrLegIk.Solve(hip, ankle, onChord, toeDir, Thigh, Calf,
                              out straightKnee, out thighDir, out calfDir));
            Check("a crouch solves",
                VrLegIk.Solve(crouchHip, ankle, onChord, toeDir, Thigh, Calf,
                              out knee, out thighDir, out calfDir));
            Check("a crouch bends the knee forward", knee.y > straightKnee.y + 0.05f);
            Approx("the crouch keeps the ankle put", (ankle - knee).Length, Calf);

            // A hip further from the ankle than the leg is long: the arm's stretch
            // path is reused, so the segments lengthen rather than refusing.
            var reachHip = new Vec3(0f, 0f, 1.10f, -1f);
            Check("an over-reach solves",
                VrLegIk.Solve(reachHip, ankle, onChord, toeDir, Thigh, Calf,
                              out knee, out thighDir, out calfDir));
            Approx("an over-reach reaches the ankle", (ankle - knee).Length + (knee - reachHip).Length,
                   (ankle - reachHip).Length);
        }

        /// <summary>
        /// The room-scale control law, as a pure function: the dead zone, the
        /// position servo, the feed-forward, the cap, and the consumption clamp.
        ///
        /// These are the numbers that decide whether a physical step walks the
        /// character at one step or at two, so they are asserted rather than
        /// tuned by feel in a headset - where a wrong answer is not a wrong
        /// number but a world that slides under your feet.
        /// </summary>
        private static void RoomscaleControl()
        {
            Section("room scale control");

            // Inside the dead zone, standing still: silent.
            Vec2 idle = VrRoomscale.Command(new Vec3(0.02f, 0.01f, 0f, -1f), Vec3.Zero);
            Check("the dead zone is quiet", idle.LengthSquared < 1e-8f);

            // 0.25 m ahead with the head still: kp * (0.25 - 0.05) / speed.
            // The defaults the source ships: kp 3.0, speed 2.0.
            Vec2 servo = VrRoomscale.Command(new Vec3(0f, 0.25f, 0f, -1f), Vec3.Zero);
            Approx("the servo walks forward", servo.y, 3.0f * 0.20f / 2.0f);
            Approx("the servo adds nothing sideways", servo.x, 0f);

            // Walking forward: the feed-forward (kd 1.2) passes the player's own
            // speed through on top of the servo, up to the 0.9 cap.
            Vec2 walking = VrRoomscale.Command(new Vec3(0f, 0.25f, 0f, -1f),
                                               new Vec3(0f, 1.0f, 0f, -1f));
            Approx("the feed-forward adds the player's speed", walking.y,
                   (3.0f * 0.20f + 1.2f * 1.0f) / 2.0f);

            // Walking back toward the body must not read as a command to walk
            // backwards: it closes the offset, and the servo is all that is left.
            Vec2 closing = VrRoomscale.Command(new Vec3(0f, 0.25f, 0f, -1f),
                                               new Vec3(0f, -1.0f, 0f, -1f));
            Approx("closing motion is not commanded", closing.y, 3.0f * 0.20f / 2.0f);

            // The cap, and the sideways direction.
            Vec2 capped = VrRoomscale.Command(new Vec3(0f, 3.0f, 0f, -1f),
                                              new Vec3(0f, 4.0f, 0f, -1f));
            Check("the input is capped", capped.y <= 0.9f + 1e-4f);

            Vec2 sideways = VrRoomscale.Command(new Vec3(0.25f, 0f, 0f, -1f), Vec3.Zero);
            Check("sideways offset commands a sideways step", sideways.x > 0.2f && Math.Abs(sideways.y) < 1e-4f);

            // Consumption: only along the offset, never negative, never more than
            // the offset itself.
            var offset = new Vec3(0f, 0.5f, 0f, -1f);
            Approx("movement along the offset is consumed",
                   VrRoomscale.Consumed(offset, new Vec3(0f, 0.2f, 0f, -1f)), 0.2f);
            Approx("movement across it is not",
                   VrRoomscale.Consumed(offset, new Vec3(0.3f, 0f, 0f, -1f)), 0f);
            Approx("movement against it is not",
                   VrRoomscale.Consumed(offset, new Vec3(0f, -0.3f, 0f, -1f)), 0f);
            Approx("no more than the offset is consumed",
                   VrRoomscale.Consumed(offset, new Vec3(0f, 9f, 0f, -1f)), 0.5f);

            // A diagonal step: the consumed share is the projection of the step
            // onto the offset direction, which for a parallel step is its length.
            var diagonal = new Vec3(0.4f, 0.4f, 0f, -1f);
            float projected = VrRoomscale.Consumed(diagonal, new Vec3(0.1f, 0.1f, 0f, -1f));
            Approx("a diagonal step consumes its projection", projected, 0.141421f);
        }

        /// <summary>
        /// What the engine's frame helpers do when the rotation carries SCALE.
        ///
        /// This is not a hypothetical. The player agent measured in game has an
        /// entity scale of 1.0615, and the whole hand pipeline is conversions in and
        /// out of that frame. A helper that is only correct for an orthonormal
        /// rotation is then wrong by a few centimetres at the hand - which is
        /// exactly the size of error left over after the obvious one was fixed.
        ///
        /// Asserted against the shipped assemblies rather than reasoned about,
        /// because none of it is documented and the names do not settle it.
        /// </summary>
        private static void ScaledFrameRoundTrip()
        {
            Section("scaled frame round trip");

            const float Scale = 1.0615f;

            // A realistic parent: yawed, raised, and uniformly scaled the way an
            // agent entity's global frame is.
            Mat3 rot = default;
            rot.s = new Vec3(0f, -1f, 0f, -1f);
            rot.f = new Vec3(1f, 0f, 0f, -1f);
            rot.u = new Vec3(0f, 0f, 1f, -1f);
            rot.ApplyScaleLocal(Scale);

            MatrixFrame parent = default;
            parent.rotation = rot;
            parent.origin = new Vec3(12f, -4f, 7f, -1f);

            Check("the parent really is scaled", parent.rotation.HasScale());
            Approx("and by the amount intended", parent.rotation.GetScaleVector().x, Scale);

            // A child somewhere plausible for a hand: about a metre up and half a
            // metre out from the parent's origin.
            MatrixFrame child = default;
            child.rotation = Mat3.Identity;
            child.origin = new Vec3(12.5f, -4.3f, 8.4f, -1f);

            // 1. The transpose is NOT the inverse here. This is the bug that put
            //    the hand 28 cm high; it is asserted so it cannot come back.
            {
                MatrixFrame local = parent.TransformToLocal(child);
                MatrixFrame back = parent.TransformToParent(local);
                float err = (back.origin - child.origin).Length;

                Check("TransformToLocal does NOT round trip on a scaled frame",
                    err > 1e-3f);
                Console.WriteLine(string.Format(
                    "    transpose round-trip error {0:F4} m (expected: large)", err));
            }

            // 2. The non-orthogonal form uses a real inverse and must round trip.
            //    If THIS fails, the remaining centimetres are here.
            {
                MatrixFrame local = parent.TransformToLocalNonOrthogonal(child);
                MatrixFrame back = parent.TransformToParent(local);
                float err = (back.origin - child.origin).Length;

                Check("TransformToLocalNonOrthogonal DOES round trip", err < 1e-3f);
                Console.WriteLine(string.Format(
                    "    inverse round-trip error {0:F6} m (expected: ~0)", err));
            }

            // 3. The chain the arm solve actually walks: parent -> helper -> child,
            //    where the helper's local frame is read from the animation and
            //    recomposed onto a moved parent. Every step must survive scale, and
            //    a constant error here is a constant error at the wrist.
            {
                MatrixFrame helper = default;
                helper.rotation = Mat3.Identity;
                helper.origin = new Vec3(12.2f, -4.1f, 7.9f, -1f);

                MatrixFrame helperLocal = parent.TransformToLocalNonOrthogonal(helper);
                MatrixFrame childLocal = helper.TransformToLocalNonOrthogonal(child);

                MatrixFrame helperBack = parent.TransformToParent(helperLocal);
                MatrixFrame childBack = helperBack.TransformToParent(childLocal);

                float err = (childBack.origin - child.origin).Length;
                Check("a two-step recompose survives scale", err < 1e-3f);
                Console.WriteLine(string.Format(
                    "    two-step recompose error {0:F6} m (expected: ~0)", err));
            }

            // 4. Orthonormalising a scaled rotation must recover the rotation
            //    itself, not some other one. The hand's orientation is written
            //    through exactly this path.
            {
                Mat3 m = rot;
                m.Orthonormalize();

                Vec3 v = new Vec3(0.3f, -0.7f, 0.6f, -1f);
                Vec3 byUnit = m.TransformToParent(v);
                Vec3 byScaled = rot.TransformToParent(v);

                Expect("orthonormalize recovers the rotation",
                    byUnit, new Vec3(byScaled.x / Scale, byScaled.y / Scale,
                                     byScaled.z / Scale, -1f));
            }
        }

        /// <summary>
        /// The bend-direction filter. Small, but two of its properties are the kind
        /// that fail silently for weeks.
        /// </summary>
        private static void ArmBendSmoothing()
        {
            Console.WriteLine();
            Console.WriteLine("Arm bend smoothing");

            Vec3 axis = new Vec3(0f, 1f, 0f);            // arm pointing forward
            Vec3 from = new Vec3(0f, 0f, -1f);           // elbow down
            Vec3 to = new Vec3(1f, 0f, 0f);              // elbow out to the side

            // With no previous value the filter must pass the target through
            // untouched, or the first solved frame of every mission eases in from
            // nowhere and the arm visibly swings into place.
            Vec3 first = VrArmBend.Smooth(Vec3.Zero, false, to, axis, 1f / 90f, 0.08f, 500f);
            Check("with no history the target passes straight through",
                (first - to).Length < 1e-4f);

            // The result must stay ON the elbow's circle. Lerping two unit vectors
            // does not, and the cosine-law placement assumes it does - so skipping
            // the re-projection makes the arm change length as the elbow turns,
            // which reads as a rubber forearm rather than as a filter bug.
            Vec3 step = VrArmBend.Smooth(from, true, to, axis, 1f / 90f, 0.08f, 500f);
            Approx("the eased direction stays unit length", step.Length, 1f);
            Check("the eased direction stays perpendicular to the arm",
                Math.Abs(Vec3.DotProduct(step, axis)) < 1e-3f);

            // It has to actually move, and not past the target.
            Check("easing moves toward the target",
                Vec3.DotProduct(step, to) > Vec3.DotProduct(from, to));
            Check("easing does not overshoot", Vec3.DotProduct(step, to) <= 1f + 1e-4f);

            // The rate cap is the thing that stops a large honest swing landing in
            // one frame. At 90 Hz and 500 deg/s a step cannot exceed ~5.6 degrees.
            {
                Vec3 capped = VrArmBend.Smooth(from, true, to, axis, 1f / 90f, 0.001f, 500f);
                float moved = (float)(Math.Acos(Math.Max(-1f, Math.Min(1f,
                    Vec3.DotProduct(from, capped)))) * 180.0 / Math.PI);
                Check("the rate cap bounds a single step", moved <= 500f / 90f + 0.5f);
            }

            // A frame-time spike must not be allowed to teleport the elbow.
            {
                Vec3 hitch = VrArmBend.Smooth(from, true, to, axis, 2.0f, 0.08f, 500f);
                float moved = (float)(Math.Acos(Math.Max(-1f, Math.Min(1f,
                    Vec3.DotProduct(from, hitch)))) * 180.0 / Math.PI);
                Check("a long frame does not teleport the elbow", moved < 90f);
            }

            // An opposite elbow target must turn smoothly, rather than stalling or snapping.
            {
                Vec3 opposite = -from;
                Vec3 flipped = VrArmBend.Smooth(from, true, opposite, axis, 1f / 90f, 0.08f, 500f);
                Approx("an antiparallel target still yields a unit direction",
                    flipped.Length, 1f);
                float moved = (float)Math.Acos(Math.Max(-1f, Math.Min(1f, Vec3.DotProduct(from, flipped))));
                Check("an antiparallel target starts moving and respects the angular rate cap",
                    moved > 0.01f && moved <= 500f / 90f * (float)Math.PI / 180f + 1e-4f);
                for (int frame = 0; frame < 180; frame++)
                    flipped = VrArmBend.Smooth(flipped, true, opposite, axis, 1f / 90f, 0.08f, 500f);
                Check("the elbow reaches the opposite target without getting stuck", Vec3.DotProduct(flipped, opposite) > 0.9999f);
                Vec3 halfStep = VrArmBend.Smooth(from, true, opposite, axis, 0.04f, 0.04f / (float)Math.Log(2), 10000f);
                Check("a half-weight opposite target rotates halfway instead of snapping 180 degrees",
                    Math.Abs(Vec3.DotProduct(from, halfStep)) < 1e-4f);
            }

            // Repeated easing toward a fixed target must converge, not orbit.
            {
                Vec3 cur = from;
                for (int i = 0; i < 400; i++)
                    cur = VrArmBend.Smooth(cur, true, to, axis, 1f / 90f, 0.08f, 500f);

                Check("easing converges on the target", Vec3.DotProduct(cur, to) > 0.999f);
            }
        }

        /// <summary>
        /// The bend direction the shipped solver actually used, recovered from the
        /// elbow it produced. Going through the real solve rather than calling the
        /// direction function with hand-computed angles means these checks cannot
        /// pass while the code path the game runs is broken.
        /// </summary>
        /// <summary>
        /// TEST 270: the wrist's roll, and the elbow following it.
        ///
        /// WristTwist has to read back exactly the roll put into the hand, or the
        /// forearm helper twists the wrong amount; and swinging the elbow by
        /// ElbowRoll has to REDUCE the roll left at the wrist, or the sign is wrong
        /// and the elbow flares the opposite way to a real one.
        /// </summary>
        private static void ArmTwist()
        {
            Section("arm twist (TEST 270)");

            MethodInfo twistShare = typeof(VrArmIk).GetMethod("TwistShare", BindingFlags.Static | BindingFlags.NonPublic);
            float previousUpper = 0f, previousFore = 0f;
            bool periodic = true, coherent = true, smooth = true;
            for (int degrees = -720; degrees <= 720; degrees++)
            {
                float angle = degrees * (float)Math.PI / 180f;
                float upper = (float)twistShare.Invoke(null, new object[] { angle, 0.2f });
                float sharedFore = (float)twistShare.Invoke(null, new object[] { angle, 0.75f });
                float upperAgain = (float)twistShare.Invoke(null, new object[] { angle + 2f * (float)Math.PI, 0.2f });
                float foreAgain = (float)twistShare.Invoke(null, new object[] { angle + 2f * (float)Math.PI, 0.75f });
                periodic &= Math.Abs(upperAgain - upper - 2f * (float)Math.PI) < 1e-4f
                    && Math.Abs(foreAgain - sharedFore - 2f * (float)Math.PI) < 1e-4f;
                coherent &= Math.Abs(upper - sharedFore) < (float)Math.PI / 2f
                    && Math.Abs(sharedFore - angle) < (float)Math.PI / 3f;
                if (degrees > -720)
                    smooth &= Math.Abs(upper - previousUpper) < 0.1f && Math.Abs(sharedFore - previousFore) < 0.1f;
                previousUpper = upper;
                previousFore = sharedFore;
            }
            Check("shared biceps and forearm twist returns to the same orientation after every full turn", periodic);
            Check("twist sharing cannot wind adjacent skin joints into opposing rotations", coherent);
            Check("twist sharing crosses half and full turns smoothly in either direction", smooth);

            MethodInfo wristRoll = typeof(VrArmIk).GetMethod("WristRoll", BindingFlags.Static | BindingFlags.NonPublic);
            float rollError = 0f, residualError = 0f;
            foreach (float side in new[] { -1f, 1f })
            foreach (float bendDeg in new[] { 0f, 60f, 89.9f, 90.1f, 120f })
            foreach (float rollDeg in new[] { -179.9f, -120f, -30f, 0f, 30f, 120f, 179.9f })
            {
                Vec3 axis = new Vec3(side, 0f, 0f);
                float roll = rollDeg * (float)Math.PI / 180f;
                Mat3 twist = RotAbout(Mat3.Identity, axis, roll);
                Mat3 hand = twist.TransformToParent(RotAbout(Mat3.Identity, new Vec3(0f, 1f, 0f), bendDeg * (float)Math.PI / 180f));
                float got = (float)wristRoll.Invoke(null, new object[] { Mat3.Identity, hand, axis });
                rollError = Math.Max(rollError, Math.Abs(got - roll));
                residualError = Math.Max(residualError, Math.Abs((float)wristRoll.Invoke(null,
                    new object[] { RotAbout(Mat3.Identity, axis, got), hand, axis })));
            }
            Check("bending through 90 degrees does not corrupt forearm roll", rollError < 1e-4f);
            Check("carrying the roll on the forearm leaves the wrist with bending only", residualError < 1e-4f);

            MethodInfo unwrap = typeof(VrArmIk).GetMethod("UnwrapRoll", BindingFlags.Static | BindingFlags.NonPublic);
            float radian = (float)Math.PI / 180f;
            Approx("roll crossing +180 continues forward instead of reversing",
                (float)unwrap.Invoke(null, new object[] { 179f * radian, -179f * radian }), 181f * radian);
            Vec3 shoulder = new Vec3(0.18f, 0f, 1.40f);
            Vec3 target = new Vec3(0.25f, 0.35f, 1.15f);
            float limit = 85f * (float)(Math.PI / 180.0);

            Vec3 elbow, bend;
            float ua, ub;
            Check("twist base pose solves",
                VrArmIk.SolveElbow(shoulder, target, 0.30f, 0.28f, false, 1f,
                                   out elbow, out ua, out ub, out bend));

            Vec3 fore = (target - elbow).NormalizedCopy();
            Vec3 normal = Vec3.CrossProduct((elbow - shoulder).NormalizedCopy(), fore).NormalizedCopy();

            // The neutral hand is the identity, so its hinge axis in hand-local is
            // the normal itself.
            Mat3 neutral = Mat3.Identity;
            Approx("neutral hand reads zero roll",
                   VrArmBend.WristTwist(neutral, normal, fore, normal), 0f);

            foreach (float deg in new[] { 30f, 60f, -60f })
            {
                float rad = deg * (float)(Math.PI / 180.0);
                Approx("hand rolled " + deg + " deg reads back",
                       VrArmBend.WristTwist(RotAbout(neutral, fore, rad), normal, fore, normal), rad);
            }

            Approx("roll inside the range: a share", VrArmIk.ElbowRoll(0.5f, limit, 0.3f), 0.15f);
            Approx("roll past the range: all of the excess",
                   VrArmIk.ElbowRoll(limit + 0.4f, limit, 0.3f), 0.3f * limit + 0.4f);

            // The swing takes roll off the wrist, for either direction the elbow is
            // free to go. Rules may pin one side, so one side is required to move.
            int reduced = 0;
            foreach (float deg in new[] { 60f, -60f, 120f, -120f })
            {
                float rad = deg * (float)(Math.PI / 180.0);
                Mat3 hand = RotAbout(neutral, fore, rad);

                float before = VrArmBend.WristTwist(hand, normal, fore, normal);
                float roll = VrArmIk.ElbowRoll(before, limit, 0.3f);

                Vec3 e2, b2;
                if (!VrArmIk.SolveElbow(shoulder, target, 0.30f, 0.28f, false, 1f,
                                        out e2, out ua, out ub, out b2, roll))
                {
                    Fail("rolled pose solves at " + deg);
                    continue;
                }

                Vec3 f2 = (target - e2).NormalizedCopy();
                Vec3 n2 = Vec3.CrossProduct((e2 - shoulder).NormalizedCopy(), f2).NormalizedCopy();
                float after = VrArmBend.WristTwist(hand, normal, f2, n2);

                Check(string.Format("elbow swing never adds wrist roll ({0} deg: {1:F1} -> {2:F1})",
                                    deg, before * 57.3f, after * 57.3f),
                      Math.Abs(after) <= Math.Abs(before) + 1e-3f);
                if (Math.Abs(after) < Math.Abs(before) - 0.05f)
                    reduced++;

                Approx("rolled solve keeps the upper arm at " + deg, (e2 - shoulder).Length, ua);
                Approx("rolled solve keeps the forearm at " + deg, (target - e2).Length, ub);
                Check("rolled solve never bends the elbow forward at " + deg,
                      Vec3.DotProduct(b2, VrArmBend.Forward) <= 1e-3f);
            }

            Check("the elbow swing takes roll off the wrist in at least one direction", reduced > 0);

            // TEST 289: the hinge from the rest pose.
            bool fromBend;
            Vec3 shR = new Vec3(0.18f, 0f, 1.40f), elR = new Vec3(0.48f, 0f, 1.40f), wrR = new Vec3(0.76f, 0f, 1.40f);
            Expect("straight right T-pose flexes forward: +Z",
                   VrArmBend.RestHinge(shR, elR, wrR, VrArmBend.Forward, true, out fromBend), new Vec3(0f, 0f, 1f));
            Check("a straight rest arm does not count as a bend", !fromBend);

            Vec3 shL = new Vec3(-0.18f, 0f, 1.40f), elL = new Vec3(-0.48f, 0f, 1.40f), wrL = new Vec3(-0.76f, 0f, 1.40f);
            Expect("straight left T-pose mirrors: -Z",
                   VrArmBend.RestHinge(shL, elL, wrL, VrArmBend.Forward, true, out fromBend), new Vec3(0f, 0f, -1f));

            Vec3 bentWrist = new Vec3(0.76f, 0.10f, 1.40f);
            VrArmBend.RestHinge(shR, elR, bentWrist, VrArmBend.Up, true, out fromBend);
            Check("auto takes a real rest bend over the flex direction", fromBend);
            Vec3 forced = VrArmBend.RestHinge(shR, elR, bentWrist, VrArmBend.Forward, false, out fromBend);
            Check("a forced flex direction ignores the rest bend", !fromBend && forced.z > 0.99f);

            // Palm-down T-pose, identity bone frames: the hand's hinge axis is +Z.
            // Pointed forward, elbow down, thumb up - the neutral wrist - must read 0.
            Mat3 thumbUp = default(Mat3);
            thumbUp.s = new Vec3(0f, 1f, 0f);   // along the arm: forward
            thumbUp.f = new Vec3(0f, 0f, 1f);   // thumb: up
            thumbUp.u = new Vec3(1f, 0f, 0f);   // back of the hand: out to the right
            Vec3 foreFwd = new Vec3(0f, 1f, 0f);
            Vec3 hingeDown = Vec3.CrossProduct(new Vec3(0f, 0f, -1f), foreFwd);
            Approx("palm-down bind reads a thumb-up wrist as neutral",
                   VrArmBend.WristTwist(thumbUp, new Vec3(0f, 0f, 1f), foreFwd, hingeDown), 0f);
            Approx("and palm-down from there as a quarter turn",
                   Math.Abs(VrArmBend.WristTwist(RotAbout(thumbUp, foreFwd, 1.5708f), new Vec3(0f, 0f, 1f),
                                                 foreFwd, hingeDown)), 1.5708f);
        }

        private static Mat3 RotAbout(Mat3 m, Vec3 axis, float rad)
        {
            float c = (float)Math.Cos(rad), s = (float)Math.Sin(rad);
            Func<Vec3, Vec3> r = v => v * c + Vec3.CrossProduct(axis, v) * s
                                      + axis * (Vec3.DotProduct(axis, v) * (1f - c));
            Mat3 o = m;
            o.s = r(m.s);
            o.f = r(m.f);
            o.u = r(m.u);
            return o;
        }

        private static Vec3 Bend(Vec3 shoulder, Vec3 target, float reach, bool isLeft)
        {
            Vec3 elbow;
            float ua, ub;
            if (!VrArmIk.SolveElbow(shoulder, target, 0.30f, 0.28f, isLeft, 1f,
                                    out elbow, out ua, out ub))
                return Vec3.Zero;

            Vec3 axis = (target - shoulder).NormalizedCopy();
            return VrArmBend.Perp(elbow - shoulder, axis);
        }

        /// <summary>TEST 290 / 291: the twist fade, the archer's elbows, and the
        /// body-turn deadzone.</summary>
        private static void ArcheryArmsAndBodyTurn()
        {
            Section("archery arms and body turn (TEST 290/291)");

            const float Deg = (float)(Math.PI / 180.0);
            float limit = 85f * Deg;

            // The wrap: +179.5 and -179.5 are one hand pose, so the roll acted on
            // must agree - it used to differ by ~240 degrees.
            float rollPlus = VrArmIk.ElbowRoll(179.5f * Deg, limit, 0.3f) * VrArmBend.TwistWeight(179.5f * Deg, 1f);
            float rollMinus = VrArmIk.ElbowRoll(-179.5f * Deg, limit, 0.3f) * VrArmBend.TwistWeight(-179.5f * Deg, 1f);
            Check(string.Format("roll is continuous across the +-180 wrap ({0:F3} vs {1:F3} rad)", rollPlus, rollMinus),
                  Math.Abs(rollPlus - rollMinus) < 0.05f);
            Approx("twist weight at neutral, clear axis", VrArmBend.TwistWeight(0f, 1f), 1f);
            Approx("twist weight with the axis along the forearm", VrArmBend.TwistWeight(0.5f, 0.05f), 0f);
            Approx("twist weight inside the range", VrArmBend.TwistWeight(90f * Deg, 1f), 1f);

            // String arm, right side: the hand at the mouth - in front of and above
            // the shoulder, and inboard of it. TEST 290b: the screenshots showed the
            // upper arm swung up across the face, because "back" projected onto an
            // arm axis that points forward and up is "up". The elbow belongs out to
            // the right.
            Vec3 sR = new Vec3(0.18f, 0f, 1.40f);
            float w;
            Vec3 plain, drawn, bend;
            float ua, ub;
            Vec3[] mouths =
            {
                new Vec3(0.00f, 0.20f, 1.58f),
                new Vec3(0.05f, 0.10f, 1.55f),
                new Vec3(-0.02f, 0.30f, 1.60f),
            };
            foreach (Vec3 jaw in mouths)
            {
                Vec3 pole = VrArmIk.BowPole(ArmRole.String, false, sR, jaw, 0.58f, out w);
                Approx("string pole fully on with the hand above the shoulder", w, 1f);
                Check("mouth pose solves with the archer's pole",
                      VrArmIk.SolveElbow(sR, jaw, 0.30f, 0.28f, false, 1f, out drawn, out ua, out ub, out bend,
                                         0f, pole, w));
                VrArmIk.SolveElbow(sR, jaw, 0.30f, 0.28f, false, 1f, out plain, out ua, out ub);
                string at = string.Format("({0:F2},{1:F2},{2:F2}), plain ({3:F2},{4:F2},{5:F2})",
                                          drawn.x, drawn.y, drawn.z, plain.x, plain.y, plain.z);
                Check("draw elbow out to the right of the shoulder " + at, drawn.x > sR.x + 0.05f);
                Check("draw elbow not in front of the mouth " + at, drawn.y < jaw.y);
                // The eye sits over the midline; the upper arm has to clear it.
                Check("draw elbow at least 25 cm right of the face " + at, drawn.x - jaw.x > 0.25f);
            }

            // Reaching low with a bow out is not a draw: the pole stays off.
            VrArmIk.BowPole(ArmRole.String, false, sR, new Vec3(0.25f, 0.15f, 1.05f), 0.58f, out w);
            Approx("string pole off with the hand at the hip", w, 0f);

            // Bow arm, left side: nearly straight ahead, elbow rotated out.
            Vec3 sL = new Vec3(-0.18f, 0f, 1.40f);
            Vec3 bowHand = new Vec3(-0.08f, 0.52f, 1.50f);
            Vec3 bowPole = VrArmIk.BowPole(ArmRole.Bow, true, sL, bowHand, 0.58f, out w);
            Vec3 bowElbow;
            Check("bow arm solves",
                  VrArmIk.SolveElbow(sL, bowHand, 0.30f, 0.28f, true, 1f, out bowElbow, out ua, out ub, out bend,
                                     0f, bowPole, w));
            float midX = (sL.x + bowHand.x) * 0.5f;
            Check(string.Format("bow elbow is rotated outward (x {0:F3} vs line {1:F3})", bowElbow.x, midX),
                  bowElbow.x < midX);

            // The body-turn deadzone. dir(a) is a heading a radians to the left.
            Func<float, Vec2> dir = a => new Vec2(-(float)Math.Sin(a), (float)Math.Cos(a));
            Func<Vec2, Vec2, float> between = (a, b) =>
                (float)Math.Atan2(a.x * b.y - a.y * b.x, a.x * b.x + a.y * b.y);

            Vec2 body = dir(0f);
            Vec2 held = VrHeadAim.Deadzone(body, dir(60f * Deg), 90f * Deg);
            Approx("head 60 deg left: body stays", between(body, held), 0f);

            held = VrHeadAim.Deadzone(body, dir(120f * Deg), 90f * Deg);
            Approx("head 120 deg left: body turns 30", between(body, held) / Deg, 30f);

            held = VrHeadAim.Deadzone(body, dir(-150f * Deg), 90f * Deg);
            Approx("head 150 deg right: body turns 60 right", between(body, held) / Deg, -60f);

            held = VrHeadAim.Deadzone(body, dir(40f * Deg), 0f);
            Approx("a zero deadzone follows the head", between(body, held) / Deg, 40f);

            // TEST 296: room-scale delivery. A step straight ahead of the body, with
            // the head turned 90 deg left, is the head's RIGHT.
            Vec2 d = VrRoomscale.Deliver(new Vec2(0f, 0.5f), 90f * Deg, false, 0.3f);
            Approx("room step ahead, head 90 left: head's right (x)", d.x, 0.5f);
            Approx("room step ahead, head 90 left: head's right (y)", d.y, 0f);

            d = VrRoomscale.Deliver(new Vec2(0.1f, 0f), 0f, true, 0.3f);
            Approx("a small step is lifted past the engine deadzone", d.x, 0.37f);
            d = VrRoomscale.Deliver(new Vec2(0.05f, 0f), 0f, false, 0.3f);
            Approx("head sway alone is not lifted", d.x, 0.05f);
            d = VrRoomscale.Deliver(Vec2.Zero, 0.3f, true, 0.3f);
            Check("no command stays no command", d.x == 0f && d.y == 0f);
        }

        // -- TESTs 912-914: fitted weapon body, wrist give, eased slides -------
        private static void BladeBodyBendSlide()
        {
            Section("TEST 913-915 design blade body, wrist give, eased slide");

            const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Static;
            Type blade = typeof(VrMelee).Assembly.GetType("BannerlordVR.VR.VrBlade");
            Type world = typeof(VrMelee).Assembly.GetType("BannerlordVR.VR.VrWorldCollide");
            MethodInfo rowsOf = blade?.GetMethod("BladeRows", Priv);
            MethodInfo bend = world?.GetMethod("BendTurn", Priv);
            MethodInfo ease = world?.GetMethod("EaseSoft", Priv);
            Type pieceType = blade?.GetNestedType("Piece");
            if (rowsOf == null || bend == null || ease == null || pieceType == null)
            {
                Fail("TEST 913-915 helpers not found via reflection");
                return;
            }

            Vec3 V(float x, float y, float z) => new Vec3(x, y, z, -1f);

            // A 5 cm x 6 mm blade box from 0.23 to 1.00 m up the weapon, the last 15 % tapering.
            var pieces = (Array)rowsOf.Invoke(null, new object[] { 0.23f, 1.00f, -0.025f, 0.025f, -0.003f, 0.003f,
                                                                   0.003f, 0.03f, 0.35f, 0.15f });
            float zHi = float.MinValue, wAt = 0f, rMax = 0f;
            foreach (object p in pieces)
            {
                Vec3 a = (Vec3)pieceType.GetField("A").GetValue(p), b = (Vec3)pieceType.GetField("B").GetValue(p);
                float r = (float)pieceType.GetField("R").GetValue(p);
                zHi = Math.Max(zHi, Math.Max(a.z, b.z) + r);
                rMax = Math.Max(rMax, r);
                if ((a.z - 0.6f) * (b.z - 0.6f) <= 0f && Math.Abs(b.z - a.z) > 1e-4f)
                    wAt = Math.Max(wAt, Math.Abs(a.x + (b.x - a.x) * (0.6f - a.z) / (b.z - a.z)) + r);
            }
            Check("TEST 915: a 5 cm blade is 3 rows (" + pieces.Length + " capsules)", pieces.Length >= 3 && pieces.Length <= 12);
            Check("TEST 915: it ends at the real tip, no further (" + zHi.ToString("F4") + " m)", Math.Abs(zHi - 1.00f) < 0.001f);
            Check("TEST 915: at 0.6 m it is exactly as wide as the blade (half " + wAt.ToString("F4") + " m)",
                  Math.Abs(wAt - 0.025f) < 0.001f);
            Approx("TEST 915: as thick as the blade", rMax, 0.003f);
            Check("TEST 915: a blade shorter than 2 cm is nothing",
                  ((Array)rowsOf.Invoke(null, new object[] { 0.2f, 0.21f, -0.02f, 0.02f, -0.003f, 0.003f, 0.003f, 0.03f, 0.35f, 0.15f })).Length == 0);

            // TEST 913: the wrist goes `share` of the angle back, capped.
            Vec3 pivot = V(0f, 0f, 0f);
            var v1 = (Vec3)bend.Invoke(null, new object[] { pivot, V(0.1f, 0f, 0f), V(0f, 0.1f, 0f), 0.5f, 1f });
            Approx("TEST 913: half of a 90 deg give is 45 deg", v1.Length, (float)(Math.PI / 4));
            Check("TEST 913: about the axis that carries the wrist toward the controller's", v1.z > 0f);
            var v2 = (Vec3)bend.Invoke(null, new object[] { pivot, V(0.1f, 0f, 0f), V(0f, 0.1f, 0f), 0.5f, 0.2f });
            Approx("TEST 913: capped at the max", v2.Length, 0.2f);
            var v3 = (Vec3)bend.Invoke(null, new object[] { pivot, V(0.01f, 0f, 0f), V(0f, 0.1f, 0f), 0.5f, 1f });
            Check("TEST 913: no give with the wrist on the pivot", v3.LengthSquared == 0f);

            // TEST 914: a small facet's push may lag; a real one never more than the sink.
            var e1 = (Vec3)ease.Invoke(null, new object[] { Vec3.Zero, V(0f, 0f, 0.003f), 0.1f, 0.004f });
            Approx("TEST 914: a 3 mm facet eases in (no forced jump)", e1.z, 0.0003f);
            var e2 = (Vec3)ease.Invoke(null, new object[] { Vec3.Zero, V(0f, 0f, 0.02f), 0.1f, 0.004f });
            Approx("TEST 914: a 2 cm push lags at most the 4 mm sink", e2.z, 0.016f);
            var e3 = (Vec3)ease.Invoke(null, new object[] { Vec3.Zero, V(0f, 0f, 0.02f), 0.1f, 0f });
            Approx("TEST 914: no sink = the push out at once, as before", e3.z, 0.02f);

            // TEST 917: a 1.25 m sheathed sword along local z, hanging hilt-up: only its top 45 % is taken.
            Type view = typeof(VrMelee).Assembly.GetType("BannerlordVR.VR.VrHolsterView");
            MethodInfo top = view?.GetMethod("TopPart", Priv);
            if (top == null)
            {
                Fail("TEST 917 TopPart not found via reflection");
                return;
            }
            MatrixFrame hang = MatrixFrame.Identity;
            Vec3 lo = V(-0.09f, -0.03f, -0.14f), hi = V(0.10f, 0.03f, 1.11f);
            var knee = (Vec3)top.Invoke(null, new object[] { hang, lo, hi, V(0f, 0f, 0.0f), 0.45f });
            Approx("TEST 917: a grip by the sheath's bottom is held to the upper part", knee.z, 1.11f - 1.25f * 0.45f);
            var hilt = (Vec3)top.Invoke(null, new object[] { hang, lo, hi, V(0f, 0f, 1.0f), 0.45f });
            Approx("TEST 917: a grip at the hilt stays where it is", hilt.z, 1.0f);
            MatrixFrame flipped = MatrixFrame.Identity;
            flipped.rotation.u = V(0f, 0f, -1f);
            flipped.rotation.f = V(0f, -1f, 0f);
            var down = (Vec3)top.Invoke(null, new object[] { flipped, lo, hi, V(0f, 0f, 1.0f), 0.45f });
            Approx("TEST 917: hung the other way up, the other end is the hilt", down.z, -0.14f + 1.25f * 0.45f);
            var shield = (Vec3)top.Invoke(null, new object[] { hang, V(-0.25f, -0.5f, 0f), V(0.25f, 0.5f, 0.2f), V(0f, -0.5f, 0f), 0.45f });
            Approx("TEST 917: a squat item (a shield) is left whole", shield.y, -0.5f);
        }

        private static void SolidWorld()
        {
            Section("solid world (TEST 830-839)");

            const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Static;
            Type world = typeof(VrMelee).Assembly.GetType("BannerlordVR.VR.VrWorldCollide");
            MethodInfo plane = world?.GetMethod("Plane", Priv);
            MethodInfo turns = world?.GetMethod("TurnsOut", Priv, null,
                new[] { typeof(MatrixFrame), typeof(Vec3), typeof(Vec3), typeof(Vec3), typeof(Vec3), typeof(float), typeof(float) }, null);
            MethodInfo palm = world?.GetMethod("Palm", Priv);
            MethodInfo share = world?.GetMethod("TurnShare", Priv);
            MethodInfo friction = world?.GetMethod("Grip", Priv);
            MethodInfo slide = world?.GetMethod("Slide", Priv);
            MethodInfo vertex = world?.GetMethod("NodeVertex", Priv);

            if (plane == null || turns == null || palm == null || share == null || friction == null || slide == null || vertex == null)
            {
                Fail("TEST 830-834 helpers not found via reflection");
                return;
            }

            Vec3 V(float x, float y, float z) => new Vec3(x, y, z, -1f);
            Vec3 up = V(0f, 0f, 1f);

            BodyFlags exclude = (BodyFlags)world.GetField("Exclude", Priv).GetValue(null);
            Check("world contact includes physical props and walking bodies", (exclude & (BodyFlags.Dynamic | BodyFlags.AgentOnly)) == 0);
            BodyFlags invisible = BodyFlags.Barrier | BodyFlags.Barrier3D | BodyFlags.AILimiter | BodyFlags.StealthBox | BodyFlags.WaterBody;
            Check("world contact still excludes invisible barriers and water", (exclude & invisible) == invisible);

            // A floor at z = 0. The capsule's axis is 0.05 above it, asked out to
            // 0.06 (0.02 radius + 0.04 of motion): the engine's deepest point is
            // 0.01 under the floor, on the asked capsule's surface, penetration 0.01.
            object[] a = { V(0f, 0f, 0.05f), V(0f, 0f, -0.01f), 0.06f, 0.01f, up, 0f };
            Check("a speculative contact is the floor's plane", (bool)plane.Invoke(null, a) && Near(((Vec3)a[4]).z, 1f));
            Approx("at the floor's height", (float)a[5], 0f);

            a = new object[] { V(0f, 0f, 0.05f), V(0f, 0f, -0.01f), 0.06f, 0.01f, -up, 0f };
            Check("the engine's normal handed in reversed still comes out up",
                  (bool)plane.Invoke(null, a) && Near(((Vec3)a[4]).z, 1f) && Near((float)a[5], 0f));

            // TEST 830's log: a point 6 mm off the axis of an 11 mm capsule, the
            // engine saying 15 mm deep - the plane comes from the engine's depth.
            a = new object[] { V(0f, 0f, 0.0f), V(0f, 0f, -0.006f), 0.011f, 0.0151f, up, 0f };
            Check("the engine's depth stands, wherever its point is", (bool)plane.Invoke(null, a));
            Approx("the surface is that deep past the capsule", (float)a[5], 0.0041f);

            a = new object[] { V(0f, 0f, 0.05f), V(0f, 0f, 0.03f), 0.02f, 0f, up, 0f };
            Check("no penetration is no contact", !(bool)plane.Invoke(null, a));

            // A blade along +y from the hand: what can be turned out of.
            MatrixFrame hand = MatrixFrame.Identity;
            Vec3 grip = V(0f, -0.1f, 0f), tip = V(0f, 1f, 0f);
            float axial = (float)Math.Cos(35.0 * Math.PI / 180.0);
            Check("a wall touching the blade from the side turns it",
                  (bool)turns.Invoke(null, new object[] { hand, grip, tip, V(0f, 0.8f, 0f), up, axial, 0.15f }));
            Check("a wall straight ahead of the point stops the hand",
                  !(bool)turns.Invoke(null, new object[] { hand, grip, tip, V(0f, 1f, 0f), V(0f, -1f, 0f), axial, 0.15f }));
            Check("a touch at the hilt stops the hand",
                  !(bool)turns.Invoke(null, new object[] { hand, grip, tip, V(0f, 0.05f, 0f), up, axial, 0.15f }));

            // TEST 838 hand: wrist 0.02, knuckles 0.10, tips 0.19, palm 3 cm thick
            // centred at y 0.01, finger columns spanning z -0.04..0.05.
            object[] r = { 0.02f, 0.10f, 0.19f, 0.01f, -0.04f, 0.05f, 0.015f, false, 0.025f, 0.022f, null, null, null, null, null };
            palm.Invoke(null, r);
            Approx("an open hand is as thick as its palm", (float)r[14], 0.015f);
            Approx("its rows sit inside the finger span", ((Vec3)r[10]).z, 0.035f);
            Approx("the other row mirrors it about the span's middle", ((Vec3)r[12]).z, -0.025f);
            Approx("they run through the palm's middle", ((Vec3)r[10]).y, 0.01f);
            Approx("and to the fingertips less the cap", ((Vec3)r[11]).x, 0.175f);

            r = new object[] { 0.02f, 0.10f, 0.19f, 0.01f, -0.04f, 0.05f, 0.015f, true, 0.025f, 0.022f, null, null, null, null, null };
            palm.Invoke(null, r);
            Approx("a fist is thicker", (float)r[14], 0.022f);
            Approx("and ends just past the knuckles", ((Vec3)r[11]).x, 0.103f);

            // TEST 838: one continuous response - the turn shrinks as the budget runs out.
            Approx("a turn well inside the budget is taken whole", (float)share.Invoke(null, new object[] { 0.2f, 0.3f, 1.0f }), 1f);
            Approx("one that would pass it is taken in part", (float)share.Invoke(null, new object[] { 0.8f, 0.4f, 1.0f }), 0.5f);
            Approx("past the budget none is taken", (float)share.Invoke(null, new object[] { 1.1f, 0.4f, 1.0f }), 0f);

            // TEST 838 friction: pressed 0.1 m in, mu 0.3 grips a 2 cm slide, drags a 5 cm one by 3 cm.
            Vec3 held = (Vec3)friction.Invoke(null, new object[] { V(0f, 0f, 0f), V(0.02f, 0f, 0.004f), up, 0.1f, 0.3f });
            Check("a slide within mu times the press is taken back whole", Near(held.x, 0.02f) && Near(held.z, 0f));
            held = (Vec3)friction.Invoke(null, new object[] { V(0f, 0f, 0f), V(0.05f, 0f, 0f), up, 0.1f, 0.3f });
            Approx("a longer one drags, held back by mu times the press", held.x, 0.03f);

            Vec3 moved = (Vec3)slide.Invoke(null, new object[] { V(0.12f, 0f, -0.6f), new[] { up }, 1 });
            Check("a deep push keeps its slide along the floor", Near(moved.x, 0.12f) && Near(moved.z, 0f));
            moved = (Vec3)slide.Invoke(null, new object[] { V(0.12f, -0.3f, -0.6f), new[] { up, V(0f, 1f, 0f) }, 2 });
            Check("two surfaces leave only the motion along their corner", Near(moved.x, 0.12f) && Near(moved.y, 0f) && Near(moved.z, 0f));
            moved = (Vec3)slide.Invoke(null, new object[] { V(0.12f, 0f, 0.2f), new[] { up }, 1 });
            Check("pulling away from the floor is unrestricted", Near(moved.x, 0.12f) && Near(moved.z, 0.2f));

            // TEST 859: a sword (grip end 0, tip 1 m along +y) stuck straight down at
            // the origin keeps the pose it went in with, wherever the controller goes.
            MethodInfo frozen = world.GetMethod("Frozen", Priv);
            Vec3 down = V(0f, 0f, -1f);
            Vec3 bladeA = V(0f, 0f, 0f), bladeB = V(0f, 1f, 0f);
            Mat3 entered = RotAbout(Mat3.Identity, new Vec3(1f, 0f, 0f), -(float)Math.PI / 2f);
            MatrixFrame wander = new MatrixFrame(RotAbout(Mat3.Identity, new Vec3(0f, 0f, 1f), 0.8f), V(0.4f, -0.3f, 1.1f));
            MatrixFrame sf = (MatrixFrame)frozen.Invoke(null, new object[] { wander, entered, bladeB, V(0f, 0f, 0f), down, 0.1f });
            Vec3 tipAt = sf.TransformToParent(bladeB), gripAt = sf.TransformToParent(bladeA);
            Check("TEST 859: the stuck tip sits its depth down the entry line", Near(tipAt.z, -0.1f) && Near(tipAt.x, 0f) && Near(tipAt.y, 0f));
            Check("and the weapon keeps its entry turn whatever the controller does",
                  Near(gripAt.x, 0f) && Near(gripAt.y, 0f) && Near(gripAt.z, 0.9f)
                  && Near(sf.rotation.f.x, entered.f.x) && Near(sf.rotation.f.y, entered.f.y) && Near(sf.rotation.s.x, entered.s.x));

            // TEST 861: a 15 cm boss rising 6 cm from a 1.0 x 0.5 m face is a bump;
            // the board itself and a strap behind the face are not.
            MethodInfo bumpOf = typeof(VrMelee).Assembly.GetType("BannerlordVR.VR.VrBlade").GetMethod("Bump", Priv);
            Vec3 faceA = V(0f, 1f, 0f), faceB = V(1f, 0f, 0f), faceN = V(0f, 0f, 1f);
            object[] bp = { V(-0.075f, 0.1f, 0f), V(0.075f, 0.25f, 0.06f), V(0f, 0f, 0f), faceA, faceB, faceN, 0.5f, 0.25f, 0f, 0.45f, null };
            Check("TEST 861: a boss on the face is a bump", (bool)bumpOf.Invoke(null, bp));
            object boss = bp[10];
            Vec3 bossA = (Vec3)boss.GetType().GetField("A").GetValue(boss);
            float bossR = (float)boss.GetType().GetField("R").GetValue(boss);
            Check("its front is the boss's front", Near(bossA.z + bossR, 0.06f));
            Check("the board is not a bump", !(bool)bumpOf.Invoke(null, new object[] { V(-0.25f, -0.5f, -0.01f), V(0.25f, 0.5f, 0.01f), V(0f, 0f, 0f), faceA, faceB, faceN, 0.5f, 0.25f, 0f, 0.45f, null }));
            Check("nor a strap behind it", !(bool)bumpOf.Invoke(null, new object[] { V(-0.05f, -0.05f, -0.06f), V(0.05f, 0.05f, -0.02f), V(0f, 0f, 0f), faceA, faceB, faceN, 0.5f, 0.25f, 0f, 0.45f, null }));

            // TEST 863: vanilla's collision_infos table - a metal weapon's own row,
            // the arrow's row for the rest, "_nonstick" stripped, empty = none.
            MethodInfo dustFor = world.GetMethod("DustFor", Priv);
            var table = new Dictionary<string, Dictionary<string, string>>
            {
                { "metal_weapon", new Dictionary<string, string> { { "stone", "psys_game_metal_stone_coll" }, { "wood", "psys_game_metal_wood_coll" } } },
                { "wood_weapon", new Dictionary<string, string> { { "wood_shield", "psys_game_empty_particle" } } },
                { "missile", new Dictionary<string, string> { { "sand", "psys_game_missile_sand_coll" }, { "default", "psys_game_missile_default_coll" } } },
            };
            string Dust(string striker, string material) => (string)dustFor.Invoke(null, new object[] { table, striker, material });
            Check("TEST 863: a sword on stone sparks as vanilla's does", Dust("metal_weapon", "stone") == "psys_game_metal_stone_coll");
            Check("on wood_nonstick it splinters as on wood", Dust("metal_weapon", "wood_nonstick") == "psys_game_metal_wood_coll");
            Check("a stab into sand kicks up the arrow's sand", Dust("missile", "sand") == "psys_game_missile_sand_coll");
            Check("a hand on an unlisted material gets the default dust", Dust("punch_weapon", "straw") == "psys_game_missile_default_coll");
            Check("vanilla's empty particle stays empty", Dust("wood_weapon", "wood_shield") == null);

            // TEST 864: as big as the hit.
            MethodInfo graded = world.GetMethod("Graded", Priv);
            string Graded(string striker, string material, float speed, out float scale)
            {
                object[] g = { table, striker, material, speed, 0f };
                string particle = (string)graded.Invoke(null, g);
                scale = (float)g[4];
                return particle;
            }
            string light = Graded("missile", "grass", 1.5f, out float lightScale);
            string medium = Graded("missile", "grass", 4f, out float mediumScale);
            string hardGrass = Graded("metal_weapon", "grass", 9f, out float hardScale);
            Check("TEST 865: light and medium hits on grass are vanilla's small hoof puff",
                  light == "psys_game_hoof_grass_col_s" && medium == "psys_game_hoof_grass_col_s");
            Check("a hard one the ordinary puff, never the arrow's burst", hardGrass == "psys_game_hoof_grass_col");
            Check("metal hard on stone keeps vanilla's sparks", Graded("metal_weapon", "stone", 9f, out _) == "psys_game_metal_stone_coll");
            Check("each is shown bigger the harder the hit, at most 0.24 (TEST 867: 40% smaller)",
                  lightScale < mediumScale && mediumScale < hardScale && hardScale <= 0.24f + 1e-4f);
            Check("wood gets wood dust, not grass", Graded("missile", "wood_nonstick", 2f, out _) == "psys_game_wood_dust_a");

            // TEST 866: every vanilla surface material lands on its own family's puff.
            var family = new Dictionary<string, string>
            {
                { "stone", "stone" }, { "boulder_stone", "stone" }, { "throwing_stone", "stone" }, { "adobe", "stone" },
                { "adobe_nonstick", "stone" }, { "metal", "stone" }, { "ice", "stone" }, { "pot_breakable", "stone" },
                { "grass", "grass" }, { "rustle", "grass" }, { "sand", "sand" }, { "path", "sand" },
                { "soil", "soil" }, { "mud", "mud" }, { "snow", "default" }, { "fabric", "default" },
            };
            bool families = true;
            foreach (KeyValuePair<string, string> f in family)
                families &= Graded("missile", f.Key, 2f, out _) == "psys_game_hoof_" + f.Value + "_col_s";
            foreach (string w in new[] { "wood", "wood_nonstick", "siege_engines", "wood_ship", "floatable_wood_debris", "straw" })
                families &= Graded("missile", w, 2f, out _) == "psys_game_wood_dust_a";
            Check("TEST 866: stone, wood, ground and the rest each get their own family's dust", families);

            // TEST 866: the contact's material is read off the engine's material table.
            FieldInfo matCount = world.GetField("_matCount", Priv), matTable = world.GetField("_matTable", Priv);
            FieldInfo matPtr = typeof(Intersection).GetField("doNotUse2", BindingFlags.Instance | BindingFlags.NonPublic);
            MethodInfo hitMat = world.GetMethod("HitMaterial", Priv);
            IntPtr records = System.Runtime.InteropServices.Marshal.AllocHGlobal(0x68 * 4 + 8);
            try
            {
                long matBase = ((long)records + 7) & ~7L;
                for (int rec = 0; rec < 4; rec++)
                    System.Runtime.InteropServices.Marshal.WriteInt32(new IntPtr(matBase + rec * 0x68 + 0x60), rec);
                matCount.SetValue(null, 4);
                matTable.SetValue(null, 0UL);
                int Read(long at)
                {
                    object hit = default(Intersection);
                    matPtr.SetValue(hit, new UIntPtr((ulong)at));
                    return (int)hitMat.Invoke(null, new[] { hit });
                }
                int two = Read(matBase + 2 * 0x68), one = Read(matBase + 0x68), none = Read(0);
                System.Runtime.InteropServices.Marshal.WriteInt32(new IntPtr(matBase + 3 * 0x68 + 0x60), 1);
                int offTable = Read(matBase + 3 * 0x68);
                Check("TEST 866: a contact's material index comes from its record, off one table only",
                      two == 2 && one == 1 && none == -1 && offTable == -1);
            }
            finally
            {
                matCount.SetValue(null, 0);
                matTable.SetValue(null, 0UL);
                world.GetField("_matOff", Priv).SetValue(null, 0);
                System.Runtime.InteropServices.Marshal.FreeHGlobal(records);
            }

            MethodInfo closest = world.GetMethod("Closest", Priv);
            object[] cl = { V(-1f, 0f, 0.1f), V(1f, 0f, 0.1f), V(0.3f, -1f, 0f), V(0.3f, 1f, 0f), null, null };
            closest.Invoke(null, cl);
            Check("TEST 861: crossed capsules meet at their closest points",
                  Near(((Vec3)cl[4]).x, 0.3f) && Near(((Vec3)cl[4]).z, 0.1f) && Near(((Vec3)cl[5]).y, 0f) && Near(((Vec3)cl[5]).z, 0f));

            // TEST 856: the soil holds the blade - small hand movements move nothing.
            MethodInfo soil = world.GetMethod("Held", Priv);
            Approx("TEST 856: a nudge deeper does not move a stuck blade", (float)soil.Invoke(null, new object[] { 0.2f, 0.25f, 0.07f }), 0.2f);
            Approx("nor does a small pull", (float)soil.Invoke(null, new object[] { 0.2f, 0.15f, 0.07f }), 0.2f);
            Approx("a real push sinks it by what is past the hold", (float)soil.Invoke(null, new object[] { 0.2f, 0.40f, 0.07f }), 0.33f);
            Approx("a real pull draws it out the same way", (float)soil.Invoke(null, new object[] { 0.2f, -0.05f, 0.07f }), 0.02f);

            // TEST 853: weapon pieces - a 20 cm crossguard on a 1.2 m sword is a
            // capsule across; the blade itself is not a piece.
            MethodInfo piece = typeof(VrMelee).Assembly.GetType("BannerlordVR.VR.VrBlade").GetMethod("PieceCapsule", Priv);
            object[] pc = { V(-0.1f, 0.08f, -0.012f), V(0.1f, 0.11f, 0.012f), 1.2f, null };
            Check("TEST 853: a crossguard is a piece", (bool)piece.Invoke(null, pc));
            object guard = pc[3];
            Vec3 ga = (Vec3)guard.GetType().GetField("A").GetValue(guard), gb = (Vec3)guard.GetType().GetField("B").GetValue(guard);
            float gr = (float)guard.GetType().GetField("R").GetValue(guard);
            Check("lying across the blade, as wide as the guard", Near(ga.y, gb.y) && Near(gb.x - ga.x + 2f * gr, 0.2f) && Near(gr, 0.015f));
            Check("the blade is not a piece", !(bool)piece.Invoke(null, new object[] { V(-0.02f, 0.1f, -0.003f), V(0.02f, 1.2f, 0.003f), 1.2f, null }));

            object[] v = { 1.26f, 0.74f, 0.5f, 33, 0, 0 };
            vertex.Invoke(null, v);
            Check("the terrain vertex nearest a point", (int)v[4] == 3 && (int)v[5] == 1);
            v = new object[] { 100f, -3f, 0.5f, 33, 0, 0 };
            vertex.Invoke(null, v);
            Check("a point off the node clamps to its edge", (int)v[4] == 32 && (int)v[5] == 0);
        }

        private sealed class WorldContacts : System.Runtime.Remoting.Proxies.RealProxy
        {
            internal Vec3[] Normals = { new Vec3(0f, 0f, 1f) };
            internal bool Present = true;
            internal float EdgeX = float.PositiveInfinity;
            internal bool ThinWall;
            internal float MaxRadius;
            internal WorldContacts(Type contract) : base(contract) { }

            public override System.Runtime.Remoting.Messaging.IMessage Invoke(System.Runtime.Remoting.Messaging.IMessage message)
            {
                var call = (System.Runtime.Remoting.Messaging.IMethodCallMessage)message;
                object[] args = call.Args;
                if (call.MethodName == "RayCastForClosestEntityOrTerrain")
                {
                    // TEST 850: a one-sided floor (the first normal): a sweep of
                    // radius `thick` meets it only coming down from above.
                    Vec3 p0 = (Vec3)args[1], p1 = (Vec3)args[2];
                    float thick = (float)args[3];
                    float h0 = Vec3.DotProduct(p0, Normals[0]), h1 = Vec3.DotProduct(p1, Normals[0]);
                    bool hit = Present && h0 > thick && h1 < thick;
                    if (hit)
                    {
                        args[4] = (h0 - thick) / (h0 - h1) * (p1 - p0).Length;
                        args[6] = UIntPtr.Zero;
                    }
                    return new System.Runtime.Remoting.Messaging.ReturnMessage(hit, args, args.Length, call.LogicalCallContext, call);
                }
                if (call.MethodName != "GenerateContactsWithCapsule")
                    throw new NotSupportedException(call.MethodName);

                var cap = (CapsuleData)args[1];
                var hits = (Intersection[])args[4];
                var pointers = (UIntPtr[])args[5];
                MaxRadius = Math.Max(MaxRadius, cap.Radius);
                int count = 0;
                if (ThinWall)
                {
                    Vec3 normal = new Vec3(cap.P1.x < 0.01f ? -1f : 1f, 0f, 0f);
                    float distance = normal.x < 0f ? -cap.P1.x : cap.P1.x - 0.02f;
                    float penetration = cap.Radius - distance;
                    if (penetration > 0f)
                    {
                        hits[0] = new Intersection { Penetration = penetration, IntersectionNormal = normal,
                            IntersectionPoint = cap.P1 - normal * cap.Radius, Type = IntersectionType.Body };
                        pointers[0] = UIntPtr.Zero;
                        count = 1;
                    }
                }
                else if (Present && cap.P1.x < EdgeX)
                foreach (Vec3 normal in Normals)
                {
                    Vec3 x = Vec3.DotProduct(cap.P1, normal) < Vec3.DotProduct(cap.P2, normal) ? cap.P1 : cap.P2;
                    float penetration = cap.Radius - Vec3.DotProduct(x, normal);
                    if (penetration <= 0f)
                        continue;
                    hits[count] = new Intersection { Penetration = penetration, IntersectionNormal = normal,
                        IntersectionPoint = x - normal * cap.Radius, Type = IntersectionType.Body };
                    pointers[count++] = UIntPtr.Zero;
                }
                return new System.Runtime.Remoting.Messaging.ReturnMessage(count, args, args.Length, call.LogicalCallContext, call);
            }
        }

        private static void SolidWorldContacts()
        {
            Section("solid world sustained contacts (TEST 839-841)");
            const BindingFlags Flags = BindingFlags.NonPublic | BindingFlags.Static;
            Type world = typeof(VrMelee).Assembly.GetType("BannerlordVR.VR.VrWorldCollide", true);
            Type handType = world.GetNestedType("Hand", BindingFlags.NonPublic);
            Type kindType = world.GetNestedType("Kind", BindingFlags.NonPublic);
            Type engine = typeof(Scene).Assembly.GetType("TaleWorlds.Engine.EngineApplicationInterface", true);
            Type library = typeof(TaleWorlds.DotNet.NativeObject).Assembly.GetType("TaleWorlds.DotNet.LibraryApplicationInterface", true);
            FieldInfo native = engine.GetField("IScene", Flags), managed = library.GetField("IManaged", Flags);
            object savedNative = native.GetValue(null), savedManaged = managed.GetValue(null);
            var rig = new WorldContacts(native.FieldType);
            var scene = (Scene)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(Scene));
            GC.SuppressFinalize(scene);
            try
            {
                managed.SetValue(null, new ArmSkeleton(managed.FieldType).GetTransparentProxy());
                native.SetValue(null, rig.GetTransparentProxy());
                object h = Activator.CreateInstance(handType, true);
                object kind = Enum.Parse(kindType, "Hand");
                MethodInfo add = world.GetMethod("Add", Flags), solve = world.GetMethod("Solve", Flags);
                float radius = 0.016f, skin = (float)world.GetField("Skin", Flags).GetValue(null);
                float rest = radius + skin;
                MatrixFrame start = new MatrixFrame(Mat3.Identity, new Vec3(0f, 0f, rest));
                add.Invoke(null, new object[] { h, start, kind, start.origin, start.origin, radius });

                MatrixFrame Run(MatrixFrame prev, Vec3 target, out bool held)
                {
                    handType.GetField("Queries").SetValue(h, 1);
                    object[] args = { scene, h, prev, new MatrixFrame(Mat3.Identity, target), false, 0f };
                    MatrixFrame result = (MatrixFrame)solve.Invoke(null, args);
                    held = (bool)args[4];
                    handType.GetField("Touching").SetValue(h, held);
                    return result;
                }

                MatrixFrame s = Run(start, new Vec3(0f, 0f, -0.6f), out bool touching);
                Check("a deep push first stops at the surface", touching && Near(s.origin.z, rest));
                rig.MaxRadius = 0f;
                bool stayed = true;
                for (int tick = 0; tick < 30; tick++)
                {
                    s = Run(s, new Vec3(0f, 0f, -0.6f), out touching);
                    stayed &= touching && Near(s.origin.z, rest);
                }
                Check("holding pressure never drops the contact on alternate ticks", stayed);
                Check("a resting deep push only asks about the local surface", rig.MaxRadius < 0.1f);

                s = Run(s, new Vec3(0.6f, 0f, -0.6f), out touching);
                Check("sustained pressure can still slide along the surface", touching && s.origin.x > 0.01f && Near(s.origin.z, rest));
                s = Run(s, new Vec3(s.origin.x, 0f, 0.2f), out touching);
                Check("pulling away clears the cached surface", !touching && s.origin.z > rest
                    && (int)handType.GetField("NormalCount").GetValue(h) == 0);

                s = Run(start, new Vec3(0f, 0f, -0.6f), out touching);
                rig.Present = false;
                s = Run(s, new Vec3(0f, 0f, -0.1f), out touching);
                Check("a removed surface releases even without a sideways move", !touching && Near(s.origin.z, -0.1f));

                rig.Present = true;
                rig.EdgeX = 0.15f;
                s = Run(start, new Vec3(0f, 0f, -0.1f), out touching);
                for (int tick = 0; tick < 20; tick++)
                    s = Run(s, new Vec3(0.6f, 0f, -0.1f), out touching);
                Check("sliding off an edge releases its cached plane", !touching && Near(s.origin.x, 0.6f) && Near(s.origin.z, -0.1f));
                rig.EdgeX = float.PositiveInfinity;
                rig.Normals = new[] { new Vec3(0f, 0f, 1f), new Vec3(0f, 1f, 0f) };
                handType.GetField("NormalCount").SetValue(h, 0);
                s = Run(new MatrixFrame(Mat3.Identity, new Vec3(0f, rest, rest)), new Vec3(0f, -0.5f, -0.5f), out touching);
                Check("a corner stops both directions", touching && Near(s.origin.y, rest) && Near(s.origin.z, rest));
                s = Run(s, new Vec3(0f, -0.5f, -0.5f), out touching);
                Check("both corner normals survive sustained pressure", touching && Near(s.origin.y, rest) && Near(s.origin.z, rest)
                    && (int)handType.GetField("NormalCount").GetValue(h) == 2);

                rig.Normals = new[] { new Vec3(0f, 0f, 1f) };
                foreach (string heldKind in new[] { "Blade", "Shield" })
                {
                    h = Activator.CreateInstance(handType, true);
                    add.Invoke(null, new object[] { h, start, kind, start.origin, start.origin, radius });
                    add.Invoke(null, new object[] { h, start, Enum.Parse(kindType, heldKind),
                        start.origin + new Vec3(0f, 0.2f, 0f), start.origin + new Vec3(0f, 1f, 0f), radius });
                    s = start;
                    stayed = true;
                    for (int tick = 0; tick < 30; tick++)
                    {
                        s = Run(s, new Vec3(0f, 0f, -0.6f), out touching);
                        stayed &= touching && s.origin.z >= rest - 0.0005f
                            && s.TransformToParent(new Vec3(0f, 0.2f, 0f)).z >= rest - 0.0005f
                            && s.TransformToParent(new Vec3(0f, 1f, 0f)).z >= rest - 0.0005f;
                    }
                    Check("the " + heldKind + " and its hand stay outside during sustained pressure", stayed);
                }

                handType.GetField("NormalCount").SetValue(h, 0);
                int cap = (int)world.GetField("QueryCap", Flags).GetValue(null);
                handType.GetField("Queries").SetValue(h, cap);
                object[] limited = { scene, h, start, new MatrixFrame(Mat3.Identity, new Vec3(0f, 0f, -1f)), false, 0f };
                s = (MatrixFrame)solve.Invoke(null, limited);
                Check("an exhausted query budget keeps the last resolved pose", Near(s.origin.z, rest)
                    && (int)handType.GetField("Queries").GetValue(h) == cap);

                handType.GetField("Queries").SetValue(h, cap - (int)handType.GetField("Count").GetValue(h));
                limited = new object[] { scene, h, start, new MatrixFrame(Mat3.Identity, new Vec3(0f, 0f, 0.2f)), false, 0f };
                s = (MatrixFrame)solve.Invoke(null, limited);
                Check("TEST 850: a pose out of budget for its final check keeps its plane-resolved move instead of freezing",
                    s.origin.z > start.origin.z + 0.01f);

                // A rotated/scaled wrist sits 9 cm behind the grip; replaying the target must reproduce its drawn collider.
                h = Activator.CreateInstance(handType, true);
                MatrixFrame targetFrame = new MatrixFrame(RotAbout(Mat3.Identity, new Vec3(0f, 0f, 1f), 0.7f), new Vec3(4f, -2f, 1f));
                MatrixFrame wrist = (MatrixFrame)typeof(VrArmIk).GetMethod("WristTarget", Flags).Invoke(null,
                    new object[] { targetFrame, new VrArmChain { ItemLocal = new Vec3(0.09f, 0f, 0f) } });
                wrist.rotation.s *= 1.06f; wrist.rotation.f *= 1.06f; wrist.rotation.u *= 1.06f;
                Vec3 drawnA = wrist.TransformToParent(new Vec3(0.04f, 0.01f, 0.03f));
                Vec3 drawnB = wrist.TransformToParent(new Vec3(0.17f, 0.01f, 0.03f));
                add.Invoke(null, new object[] { h, targetFrame, kind, drawnA, drawnB, radius });
                object col = ((Array)handType.GetField("Colliders").GetValue(h)).GetValue(0);
                Check("grip-frame colliders reproduce both drawn endpoints with the wrist offset and scale",
                    (targetFrame.TransformToParent((Vec3)col.GetType().GetField("A").GetValue(col)) - drawnA).Length < 1e-5f
                    && (targetFrame.TransformToParent((Vec3)col.GetType().GetField("B").GetValue(col)) - drawnB).Length < 1e-5f);

                h = Activator.CreateInstance(handType, true);
                MatrixFrame grip = new MatrixFrame(Mat3.Identity, new Vec3(0f, 0f, 0.45f));
                for (int row = 0; row < 4; row++)
                {
                    Vec3 palmPoint = grip.origin + new Vec3(-0.03f + row * 0.02f, 0f, 0f);
                    add.Invoke(null, new object[] { h, grip, kind, palmPoint, palmPoint, radius });
                }
                add.Invoke(null, new object[] { h, grip, Enum.Parse(kindType, "Blade"),
                    grip.origin + new Vec3(0f, 0.2f, 0f), grip.origin + new Vec3(0f, 1f, 0f), 0.008f });
                s = grip;
                bool bentAtGrip = true;
                float gripMiss = 0f, tipOverlap = 0f;
                for (int tick = 0; tick < 30; tick++)
                {
                    grip.origin = new Vec3(tick * 0.002f, 0f, 0.45f - tick * 0.002f);
                    Mat3 aim = RotAbout(Mat3.Identity, new Vec3(1f, 0f, 0f), -0.55f);
                    handType.GetField("Queries").SetValue(h, 1);
                    object[] bend = { scene, h, s, new MatrixFrame(aim, grip.origin), false, 0f };
                    s = (MatrixFrame)solve.Invoke(null, bend);
                    handType.GetField("Touching").SetValue(h, (bool)bend[4]);
                    gripMiss = Math.Max(gripMiss, (s.origin - grip.origin).Length);
                    tipOverlap = Math.Max(tipOverlap, 0.008f + skin - s.TransformToParent(new Vec3(0f, 1f, 0f)).z);
                    bentAtGrip &= (s.origin - grip.origin).Length < 0.001f
                        && s.TransformToParent(new Vec3(0f, 1f, 0f)).z >= 0.008f + skin - 0.001f;
                }
                Check($"a sword tip sliding bends at the grip (grip miss {gripMiss:F4} m, tip overlap {tipOverlap:F4} m)", bentAtGrip);

                // TEST 851: a shield's rim on the ground turns the shield about the
                // grip; the hand stays on its controller.
                h = Activator.CreateInstance(handType, true);
                grip = new MatrixFrame(Mat3.Identity, new Vec3(0f, 0f, 0.45f));
                add.Invoke(null, new object[] { h, grip, kind, grip.origin, grip.origin, radius });
                add.Invoke(null, new object[] { h, grip, Enum.Parse(kindType, "Shield"),
                    grip.origin + new Vec3(0f, 0.2f, 0f), grip.origin + new Vec3(0f, 0.55f, 0f), 0.015f });
                s = grip;
                float shieldGripMiss = 0f, rimLow = 1f;
                for (int tick = 0; tick < 20; tick++)
                {
                    handType.GetField("Queries").SetValue(h, 1);
                    object[] tilt = { scene, h, s, new MatrixFrame(RotAbout(Mat3.Identity, new Vec3(1f, 0f, 0f), -1.2f), grip.origin), false, 0f };
                    s = (MatrixFrame)solve.Invoke(null, tilt);
                    handType.GetField("Touching").SetValue(h, (bool)tilt[4]);
                    shieldGripMiss = Math.Max(shieldGripMiss, (s.origin - grip.origin).Length);
                    rimLow = Math.Min(rimLow, s.TransformToParent(new Vec3(0f, 0.55f, 0f)).z);
                }
                Check($"TEST 851: a shield rim on the ground turns about the grip (grip miss {shieldGripMiss:F4} m, rim {rimLow:F4} m)",
                    shieldGripMiss < 0.001f && rimLow >= 0.015f + skin - 0.001f);

                // A shield pressed flat on both sides of the hand cannot turn out:
                // the hand stops, and nothing digs in.
                h = Activator.CreateInstance(handType, true);
                start = new MatrixFrame(Mat3.Identity, new Vec3(0f, 0f, 0.015f + skin));
                add.Invoke(null, new object[] { h, start, Enum.Parse(kindType, "Shield"),
                    start.origin + new Vec3(0f, -0.5f, 0f), start.origin + new Vec3(0f, -0.2f, 0f), 0.015f });
                add.Invoke(null, new object[] { h, start, Enum.Parse(kindType, "Shield"),
                    start.origin + new Vec3(0f, 0.2f, 0f), start.origin + new Vec3(0f, 0.5f, 0f), 0.015f });
                s = start;
                stayed = true;
                for (int tick = 0; tick < 20; tick++)
                {
                    s = Run(s, new Vec3(0f, 0f, -0.3f), out touching);
                    stayed &= s.TransformToParent(new Vec3(0f, 0.5f, 0f)).z >= 0.015f + skin - 0.001f
                        && s.TransformToParent(new Vec3(0f, -0.5f, 0f)).z >= 0.015f + skin - 0.001f;
                }
                Check("TEST 851: a shield pressed flat stops the hand without digging either side in", stayed && touching);

                MethodInfo ease = world.GetMethod("Ease", Flags);
                Vec3 eased = (Vec3)ease.Invoke(null, new object[] { Vec3.Zero, new Vec3(0f, 0f, 0.1f), 0.2f });
                Check("TEST 851: a push out of a surface is never eased", Near(eased.z, 0.1f));
                eased = (Vec3)ease.Invoke(null, new object[] { new Vec3(0.05f, 0f, 0.1f), new Vec3(0f, 0f, 0.1f), 0.5f });
                Check("TEST 851: a slide along it is", Near(eased.x, 0.025f) && Near(eased.z, 0.1f));
                eased = (Vec3)ease.Invoke(null, new object[] { new Vec3(0f, 0f, 0.1f), Vec3.Zero, 0.5f });
                Check("TEST 851: and so is letting go", Near(eased.z, 0.05f));

                h = Activator.CreateInstance(handType, true);
                start = new MatrixFrame(Mat3.Identity, new Vec3(0f, 0f, 0.08f));
                add.Invoke(null, new object[] { h, start, Enum.Parse(kindType, "Blade"),
                    start.origin + new Vec3(0f, -0.3f, 0f), start.origin + new Vec3(0f, 0.8f, 0f), 0.008f });
                handType.GetField("Queries").SetValue(h, 1);
                object[] flip = { scene, h, start,
                    new MatrixFrame(RotAbout(Mat3.Identity, new Vec3(1f, 0f, 0f), 0.30f), start.origin), false, 0f };
                s = (MatrixFrame)solve.Invoke(null, flip);
                Check("a turn that changes the contacting end cannot put the other end through the surface",
                    s.TransformToParent(new Vec3(0f, -0.3f, 0f)).z >= 0.008f + skin - 0.001f
                    && s.TransformToParent(new Vec3(0f, 0.8f, 0f)).z >= 0.008f + skin - 0.001f);

                h = Activator.CreateInstance(handType, true);
                Type mesh = typeof(VrMelee).Assembly.GetType("BannerlordVR.VR.VrHandMesh", true);
                PropertyInfo live = mesh.GetProperty("Live", Flags);
                object wasLive = live.GetValue(null);
                try
                {
                    live.SetValue(null, false);
                    var slot = new VrHandSlot { Valid = true, Role = HandRole.Main, Controller = VrHand.Right };
                    world.GetMethod("HandCapsules", Flags).Invoke(null, new object[] { h, slot, MatrixFrame.Identity, MatrixFrame.Identity, 1f });
                    Array cols = (Array)handType.GetField("Colliders").GetValue(h);
                    int n = (int)handType.GetField("Count").GetValue(h);
                    bool filled = true;
                    for (int sample = 0; sample <= 20; sample++)
                    {
                        Vec3 point = new Vec3(0.09f, 0f, -0.025f + sample * 0.0025f);
                        bool covered = false;
                        for (int i = 0; i < n; i++)
                        {
                            object capsule = cols.GetValue(i);
                            Type type = capsule.GetType();
                            Vec3 a0 = (Vec3)type.GetField("A").GetValue(capsule), b0 = (Vec3)type.GetField("B").GetValue(capsule);
                            float rad = (float)type.GetField("R").GetValue(capsule);
                            float u = Math.Max(0f, Math.Min(1f, Vec3.DotProduct(point - a0, b0 - a0) / (b0 - a0).LengthSquared));
                            covered |= (a0 + (b0 - a0) * u - point).Length <= rad + 1e-5f;
                        }
                        filled &= covered;
                    }
                    Check("the palm collision shape has no hole through its middle", filled);
                }
                finally { live.SetValue(null, wasLive); }

                rig.Normals = new[] { new Vec3(0f, 0f, 1f) };
                h = Activator.CreateInstance(handType, true);
                object finger = Enum.Parse(kindType, "Finger");
                start = new MatrixFrame(Mat3.Identity, new Vec3(0f, 0f, 0.2f));
                add.Invoke(null, new object[] { h, start, finger, start.origin, start.origin, 0.1f });
                s = Run(start, new Vec3(0.08f, 0f, 0.03f), out touching);
                Check("TEST 879: a finger contact allows wrist translation without sticking or a slide normal",
                    !touching && (s.origin - new Vec3(0.08f, 0f, 0.03f)).Length < 0.001f
                    && (int)handType.GetField("NormalCount").GetValue(h) == 0);
                world.GetMethod("KeepPlanes", Flags).Invoke(null, new object[] { h, s, Stopwatch.GetTimestamp() });
                Check("TEST 879: a finger contact still supplies the surface to the bending solver",
                    (int)handType.GetField("Planes").GetValue(h) > 0);

                var rotated = new MatrixFrame(RotAbout(Mat3.Identity, new Vec3(1f, 0f, 0f), 0.6f), s.origin);
                handType.GetField("Queries").SetValue(h, 0);
                object[] sensorTurn = { scene, h, s, rotated, false, 0f };
                MatrixFrame freeTurn = (MatrixFrame)solve.Invoke(null, sensorTurn);
                Check("TEST 879: rotating a touching finger does not rotate the whole hand away from its target",
                    (freeTurn.origin - rotated.origin).Length < 0.001f
                    && (freeTurn.rotation.s - rotated.rotation.s).Length < 0.001f
                    && (freeTurn.rotation.u - rotated.rotation.u).Length < 0.001f);

                object[] sensorCross = { scene, h, start, new MatrixFrame(Mat3.Identity, new Vec3(0f, 0f, -0.2f)) };
                bool crossed = (bool)world.GetMethod("Cross", Flags).Invoke(null, sensorCross);
                Check("TEST 879: the rigid crossing guard ignores finger sensors", !crossed);

                h = Activator.CreateInstance(handType, true);
                add.Invoke(null, new object[] { h, MatrixFrame.Identity, kind, new Vec3(0f, 0f, 0.02f),
                    new Vec3(0f, 0f, 0.02f), radius });
                world.GetField("_contactCount", Flags).SetValue(null, 0);
                int weaponContact = (int)world.GetMethod("CapsuleContact", Flags).Invoke(null,
                    new object[] { 0, MatrixFrame.Identity, new Vec3(0f, 0f, 0.02f), new Vec3(0f, 0f, 0.02f),
                        0.12f, radius + skin, new Vec3(0f, 0f, 0.03f), new Vec3(0f, 0.3f, 0.03f), 0.01f, -3 });
                object[] weaponTouch = { h, MatrixFrame.Identity, MatrixFrame.Identity, MatrixFrame.Identity, 0f };
                bool weaponHeld = (bool)world.GetMethod("Push", Flags).Invoke(null, weaponTouch);
                // TEST 920: world_own_limbs is off by default - the weapon is felt
                // (a contact, for the fingers) but does not hold the forearm.
                Check("TEST 920: our own weapon is touched but does not hold a forearm off it",
                    weaponContact == 1 && !weaponHeld && ((MatrixFrame)weaponTouch[2]).origin.z > -0.001f);

                // TEST 921: the palm still stops on it, so the fingers cannot be carried through.
                handType.GetField("PalmTo").SetValue(h, 1);
                object[] palmTouch = { h, MatrixFrame.Identity, MatrixFrame.Identity, MatrixFrame.Identity, 0f };
                bool palmHeld = (bool)world.GetMethod("Push", Flags).Invoke(null, palmTouch);
                Check("TEST 921: our own weapon holds the palm off it",
                    palmHeld && ((MatrixFrame)palmTouch[2]).origin.z < -0.001f);

                var savedGpu = mesh.GetField("_gpu", Flags).GetValue(null);
                var shape = (float[])mesh.GetField("_shape", Flags).GetValue(null);
                var haveShape = (bool[])mesh.GetField("_haveShape", Flags).GetValue(null);
                var savedShape = (float[])shape.Clone();
                var savedHaveShape = (bool[])haveShape.Clone();
                try
                {
                    live.SetValue(null, true);
                    mesh.GetField("_gpu", Flags).SetValue(null, true);
                    Array.Copy(new[] { 0.02f, 0.1f, 0.19f, 0f, -0.045f, 0.045f, 0.016f }, 0, shape, 0, 7);
                    haveShape[0] = true;
                    h = Activator.CreateInstance(handType, true);
                    world.GetMethod("HandCapsules", Flags).Invoke(null, new object[] { h,
                        new VrHandSlot { Valid = true, Role = HandRole.Off, Controller = VrHand.Left },
                        MatrixFrame.Identity, MatrixFrame.Identity, 1f });
                    Array cols = (Array)handType.GetField("Colliders").GetValue(h);
                    int count = (int)handType.GetField("Count").GetValue(h), sensors = 0;
                    bool palmOnly = true;
                    for (int i = 0; i < count; i++)
                    {
                        object sensorCol = cols.GetValue(i);
                        Type t = sensorCol.GetType();
                        if (t.GetField("Kind").GetValue(sensorCol).Equals(finger))
                            sensors++;
                        else
                            palmOnly &= ((Vec3)t.GetField("B").GetValue(sensorCol)).x + (float)t.GetField("R").GetValue(sensorCol) <= 0.1001f;
                    }
                    Check("TEST 879: live GPU fingers use a sensor while the solid palm ends at the knuckles", sensors == 1 && palmOnly);
                    object mainHand = Activator.CreateInstance(handType, true);
                    handType.GetField("HaveOut").SetValue(mainHand, true);
                    handType.GetField("OutAt").SetValue(mainHand, Stopwatch.GetTimestamp());
                    Check("TEST 879: finger sensors do not make an empty hand look like it holds a weapon",
                        (bool)world.GetMethod("OwnWeaponSolid", Flags).Invoke(null, new[] { h, mainHand }));
                }
                finally
                {
                    live.SetValue(null, wasLive);
                    mesh.GetField("_gpu", Flags).SetValue(null, savedGpu);
                    Array.Copy(savedShape, shape, shape.Length);
                    Array.Copy(savedHaveShape, haveShape, haveShape.Length);
                }

                float axialCos = (float)world.GetField("AxialCos", Flags).GetValue(null);
                MethodInfo turns = world.GetMethod("TurnsOut", Flags, null,
                    new[] { typeof(MatrixFrame), typeof(Vec3), typeof(Vec3), typeof(Vec3), typeof(Vec3), typeof(float), typeof(float) }, null);
                Vec3 glancing = new Vec3(0f, -(float)Math.Cos(Math.PI / 12), (float)Math.Sin(Math.PI / 12));
                Check("an oblique tip touch can bend instead of being treated as a straight thrust",
                    (bool)turns.Invoke(null, new object[] { MatrixFrame.Identity, Vec3.Zero, new Vec3(0f, 1f, 0f),
                        new Vec3(0f, 1f, 0f), glancing, axialCos, 0.15f }));
                Check("a straight thrust still stops the hand",
                    !(bool)turns.Invoke(null, new object[] { MatrixFrame.Identity, Vec3.Zero, new Vec3(0f, 1f, 0f),
                        new Vec3(0f, 1f, 0f), new Vec3(0f, -1f, 0f), axialCos, 0.15f }));

                rig.ThinWall = true;
                h = Activator.CreateInstance(handType, true);
                start = new MatrixFrame(Mat3.Identity, new Vec3(-0.04f, 0f, 0f));
                add.Invoke(null, new object[] { h, start, kind, start.origin, start.origin, radius });
                s = start;
                stayed = true;
                for (int tick = 0; tick < 30; tick++)
                {
                    s = Run(s, new Vec3(0.4f, 0f, 0f), out touching);
                    stayed &= touching && s.origin.x <= -rest + 0.001f;
                }
                Check("a hand pressed through a thin wooden-wall fixture stays on the entry side", stayed);

                rig.ThinWall = false;
                foreach (string item in new[] { "empty hand", "sword", "shield" })
                {
                    h = Activator.CreateInstance(handType, true);
                    start = new MatrixFrame(Mat3.Identity, new Vec3(0f, 0f, -0.06f));
                    for (int row = 0; row < 4; row++)
                    {
                        Vec3 point = start.origin + new Vec3(row * 0.02f, 0f, 0f);
                        add.Invoke(null, new object[] { h, start, kind, point, point, radius });
                    }
                    if (item != "empty hand")
                        add.Invoke(null, new object[] { h, start, Enum.Parse(kindType, item == "sword" ? "Blade" : "Shield"),
                            start.origin + new Vec3(0f, 0.2f, 0f), start.origin + new Vec3(0f, 0.8f, 0f), radius });
                    handType.GetField("Touching").SetValue(h, true);
                    s = start;
                    for (int tick = 0; tick < 12; tick++)
                        s = Run(s, new Vec3(0f, 0f, rest + 0.004f), out touching);
                    Check("an overlapping " + item + " can lift just clear of the ground instead of freezing", s.origin.z >= rest);
                    s = Run(s, new Vec3(0f, 0f, 0.2f), out touching);
                    Check("withdrawing the " + item + " then follows the controller", s.origin.z >= 0.19f);
                }

                // TEST 850: the crossing guard - a pose the contacts let through a
                // face is stopped short of it, and the rest of the move slides.
                MethodInfo cross = world.GetMethod("Cross", Flags);
                h = Activator.CreateInstance(handType, true);
                start = new MatrixFrame(Mat3.Identity, new Vec3(0f, 0f, rest));
                add.Invoke(null, new object[] { h, start, kind, start.origin, start.origin + new Vec3(0.1f, 0f, 0f), radius });
                add.Invoke(null, new object[] { h, start, Enum.Parse(kindType, "Blade"),
                    start.origin + new Vec3(0f, 0.2f, 0f), start.origin + new Vec3(0f, 1f, 0f), 0.008f });
                object[] through = { scene, h, start, new MatrixFrame(Mat3.Identity, new Vec3(0f, 0f, -0.3f)) };
                bool stoppedThrough = (bool)cross.Invoke(null, through);
                s = (MatrixFrame)through[3];
                Check("TEST 850: a move straight through the floor is stopped above it",
                    stoppedThrough && s.origin.z >= radius && s.TransformToParent(new Vec3(0f, 1f, 0f)).z >= 0.008f);

                through = new object[] { scene, h, start, new MatrixFrame(Mat3.Identity, new Vec3(0.3f, 0.1f, -0.3f)) };
                cross.Invoke(null, through);
                s = (MatrixFrame)through[3];
                Check("TEST 850: the guarded rest of the move slides along the floor",
                    Near(s.origin.x, 0.3f) && Near(s.origin.y, 0.1f) && s.origin.z >= radius);

                Mat3 tipDown = RotAbout(Mat3.Identity, new Vec3(1f, 0f, 0f), -0.6f);
                through = new object[] { scene, h, start, new MatrixFrame(tipDown, start.origin) };
                cross.Invoke(null, through);
                s = (MatrixFrame)through[3];
                Check("TEST 850: a blade turned into the floor stops before its tip crosses",
                    s.TransformToParent(new Vec3(0f, 1f, 0f)).z >= 0.004f);

                through = new object[] { scene, h, start, new MatrixFrame(Mat3.Identity, new Vec3(0.2f, 0f, 0.3f)) };
                Check("TEST 850: moving clear of the floor is not touched",
                    !(bool)cross.Invoke(null, through) && Near(((MatrixFrame)through[3]).origin.z, 0.3f));

                through = new object[] { scene, h, new MatrixFrame(Mat3.Identity, new Vec3(0f, 0f, -0.2f)),
                    new MatrixFrame(Mat3.Identity, new Vec3(0f, 0f, 0.2f)) };
                Check("TEST 850: coming out from behind a one-sided face is free",
                    !(bool)cross.Invoke(null, through) && Near(((MatrixFrame)through[3]).origin.z, 0.2f));
            }
            finally
            {
                native.SetValue(null, savedNative);
                managed.SetValue(null, savedManaged);
            }
        }

        private static void Check(string what, bool ok) => Report(ok, what);

        /// <summary>TEST 1470: a co-op pose packet decodes to the frames that were
        /// encoded, and a truncated one is refused.</summary>
        private static void CoopPoseWire()
        {
            const BindingFlags S = BindingFlags.Static | BindingFlags.NonPublic;
            Type t = typeof(VrConfig).Assembly.GetType("BannerlordVR.VR.VrCoopPose");
            const BindingFlags SI = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
            MethodInfo header = t.GetMethod("Header", S), encode = t.GetMethod("EncodePose", SI), parse = t.GetMethod("Parse", SI);
            byte[] rx = (byte[])t.GetField("Rx", S).GetValue(null);

            // Bone 0 off its rest origin (sent), bone 1 on it (left to the receiver's rest).
            Mat3 a = Mat3.Identity; a.RotateAboutUp(0.7f); a.RotateAboutSide(-0.3f);
            Mat3 b = Mat3.Identity; b.RotateAboutForward(2.9f);
            var frames = new[] { new MatrixFrame(a, new Vec3(0.12f, -0.05f, 0.9f)), new MatrixFrame(b, new Vec3(0f, 0.31f, -0.002f)) };
            var rest = new[] { new Vec3(0f, 0f, 1f), new Vec3(0f, 0.31f, -0.002f) };

            Func<Action<System.IO.BinaryWriter>, byte[]> build = body =>
            {
                using (var ms = new MemoryStream())
                using (var w = new System.IO.BinaryWriter(ms))
                {
                    body(w);
                    w.Flush();
                    return ms.ToArray();
                }
            };
            Func<byte[], int, ulong, bool> feed = (bytes, len, from) =>
            {
                Array.Copy(bytes, rx, len);
                try { return (bool)parse.Invoke(null, new object[] { len, from, 1.0 }); }
                catch (TargetInvocationException) { return false; }
            };

            // TEST 1470c: one grip, off hand, slot 1 on bone 1.
            Type gripType = t.GetNestedType("Grip", BindingFlags.NonPublic | BindingFlags.Public);
            Array grips = Array.CreateInstance(gripType, 2);
            Mat3 gr = Mat3.Identity; gr.RotateAboutSide(1.1f);
            object grip = Activator.CreateInstance(gripType);
            gripType.GetField("On").SetValue(grip, true);
            gripType.GetField("Slot").SetValue(grip, (byte)1);
            gripType.GetField("Bone").SetValue(grip, (sbyte)1);
            gripType.GetField("Q").SetValue(grip, gr.ToQuaternion());
            gripType.GetField("O").SetValue(grip, new Vec3(0.03f, -0.11f, 0.2f));
            grips.SetValue(grip, 1);

            byte[] hello = build(w => { header.Invoke(null, new object[] { w, (byte)0 }); w.Write("main_hero"); });
            byte[] pose = build(w => encode.Invoke(null, new object[] { w, 7u, frames, rest, frames.Length, grips }));
            Check("coop pose: hello parses", feed(hello, hello.Length, 42UL));
            Check("coop pose: pose parses (" + pose.Length + " bytes for 2 bones + 1 grip)", feed(pose, pose.Length, 42UL));
            Check("coop pose: 4 bytes a rotation, origin only where it moved, 13 a grip",
                  pose.Length == 4 + 1 + 1 + 4 + 1 + 1 + 2 * 4 + 6 + 1 + 13);

            var peers = (System.Collections.IDictionary)t.GetField("Peers", S).GetValue(null);
            object peer = peers[42UL];
            Check("coop pose: hello sets the hero", (string)peer.GetType().GetField("Hero").GetValue(peer) == "main_hero");
            var cur = (Array)peer.GetType().GetField("Cur").GetValue(peer);
            for (int i = 0; i < frames.Length; i++)
            {
                object bone = cur.GetValue(i);
                Type bt = bone.GetType();
                var q = (Quaternion)bt.GetField("Q").GetValue(bone);
                bool hasO = (bool)bt.GetField("HasO").GetValue(bone);
                Mat3 r = q.ToMat3();
                Check("coop pose: bone " + i + " rotation within 0.01",
                      (r.f - frames[i].rotation.f).Length < 1e-2f && (r.u - frames[i].rotation.u).Length < 1e-2f);
                if (i == 0)
                    Check("coop pose: moved origin sent within 0.1 mm",
                          hasO && ((Vec3)bt.GetField("O").GetValue(bone) - frames[0].origin).Length < 1e-4f);
                else
                    Check("coop pose: rest origin not sent", !hasO);
            }

            var gotGrips = (Array)peer.GetType().GetField("CurGrip").GetValue(peer);
            object g0 = gotGrips.GetValue(0), g1 = gotGrips.GetValue(1);
            Mat3 gotRot = ((Quaternion)gripType.GetField("Q").GetValue(g1)).ToMat3();
            Check("coop pose: grip arrives on the off hand only",
                  !(bool)gripType.GetField("On").GetValue(g0) && (bool)gripType.GetField("On").GetValue(g1)
                  && (byte)gripType.GetField("Slot").GetValue(g1) == 1 && (sbyte)gripType.GetField("Bone").GetValue(g1) == 1);
            Check("coop pose: grip within 0.1 mm and 0.01",
                  ((Vec3)gripType.GetField("O").GetValue(g1) - new Vec3(0.03f, -0.11f, 0.2f)).Length < 1e-4f
                  && (gotRot.f - gr.f).Length < 1e-2f && (gotRot.u - gr.u).Length < 1e-2f);

            // A grip naming a bone past the skeleton is refused whole.
            byte[] badGrip = (byte[])pose.Clone();
            badGrip[badGrip.Length - 13 + 2] = 9;
            Check("coop pose: a grip on a missing bone is refused", !feed(badGrip, badGrip.Length, 44UL));

            Check("coop pose: a truncated packet is refused", !feed(pose, pose.Length - 3, 43UL));
        }

        /// <summary>TEST 960: a hand drawn turned by its held-hand pose leaves the
        /// weapon placed from it exactly where it was.</summary>
        private static void HeldHandPose()
        {
            Console.WriteLine();
            Console.WriteLine("TEST 960 held-hand pose");
            MethodInfo unshift = typeof(VrSkinnedWeapon).Assembly.GetType("BannerlordVR.VR.VrWeaponHands")
                ?.GetMethod("Unshift", BindingFlags.NonPublic | BindingFlags.Static);
            if (unshift == null)
            {
                Fail("VrWeaponHands.Unshift not found via reflection");
                return;
            }

            MatrixFrame posed = MatrixFrame.Identity;
            posed.rotation.RotateAboutUp(0.8f);
            posed.rotation.RotateAboutSide(-0.3f);
            posed.origin = new Vec3(2f, -1f, 1.3f);
            MatrixFrame pose = MatrixFrame.Identity;
            pose.rotation.RotateAboutForward(0.5f);
            pose.origin = new Vec3(0.02f, -0.03f, 0.05f);
            MatrixFrame shown = posed.TransformToParent(pose);

            // A bone rigid on the hand, its rotation carrying the agent's 1.06 scale.
            MatrixFrame inHand = new MatrixFrame(Mat3.Identity, new Vec3(0.01f, 0.09f, -0.02f));
            inHand.rotation.RotateAboutUp(0.4f);
            inHand.rotation.ApplyScaleLocal(1.06f);
            var back = (MatrixFrame)unshift.Invoke(null, new object[] { posed, shown, shown.TransformToParent(inHand) });
            MatrixFrame want = posed.TransformToParent(inHand);

            Report((back.origin - want.origin).Length < 1e-4f
                   && (back.rotation.f - want.rotation.f).Length < 1e-4f
                   && (back.rotation.u - want.rotation.u).Length < 1e-4f,
                   "the weapon is placed from the hand without its pose - only the drawn hand moves");

            // TEST 961: the finger bake's handle, shifted into the drawn hand's frame,
            // lands on the weapon where it really is.
            MatrixFrame drawnBone = shown.TransformToParent(inHand);
            var unshifted = (MatrixFrame)unshift.Invoke(null, new object[] { posed, shown, drawnBone });
            MatrixFrame shift = drawnBone.TransformToLocalNonOrthogonal(unshifted);
            Vec3 grip = new Vec3(0.03f, 0.08f, -0.01f);
            Vec3 real = unshifted.TransformToParent(grip);
            Report((drawnBone.TransformToParent(shift.TransformToParent(grip)) - real).Length < 1e-4f,
                   "the drawn hand's fingers close on the weapon where it is, not where the pose moved the hand");
        }

        /// <summary>TEST 962: the crossbow's stock as measured, and the main hand's
        /// fixed palm hold on it.</summary>
        private static void CrossbowStockGrip()
        {
            Console.WriteLine();
            Console.WriteLine("TEST 962 crossbow stock grip");
            Assembly mod = typeof(VrSkinnedWeapon).Assembly;
            MethodInfo profile = mod.GetType("BannerlordVR.VR.VrDrawnBow")
                ?.GetMethod("StockProfile", BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo palmTarget = mod.GetType("BannerlordVR.VR.VrCrossbow")
                ?.GetMethod("PalmTarget", BindingFlags.NonPublic | BindingFlags.Static);
            if (profile == null || palmTarget == null)
            {
                Fail("VrDrawnBow.StockProfile / VrCrossbow.PalmTarget not found via reflection");
                return;
            }

            // A plain box of a stock - vertices only at its two ends - and a prod
            // across x at z 0.5.
            var pts = new List<Vec3>();
            foreach (float z in new[] { 0f, 0.6f })
                foreach (float x in new[] { -0.02f, 0.02f })
                    foreach (float y in new[] { -0.03f, 0.01f })
                        pts.Add(new Vec3(x, y, z));
            foreach (float x in new[] { -0.35f, -0.2f, 0.2f, 0.35f })
                pts.Add(new Vec3(x, 0.05f, 0.5f));
            var args = new object[] { pts.ToArray(), 0, 0f, 0f, 0.6f, 0.06f, 0.02f, null, null };
            profile.Invoke(null, args);
            var lo = (Vec3[])args[7];
            var hi = (Vec3[])args[8];
            Vec3 l = lo[15], h = hi[15], lp = lo[25], hp = hi[25];
            Report(Near(l.x, -0.02f) && Near(h.x, 0.02f) && Near(l.y, -0.03f) && Near(h.y, 0.01f),
                   "a stock with vertices only at its ends is solid between them");
            Report(Near(lp.x, -0.02f) && Near(hp.x, 0.02f) && Near(hp.y, 0.01f),
                   "the prod's arms are not the stock - no grab out at them");

            // The palm hold: the stock's middle on the palm channel, along the thumb.
            Vec3 channel = new Vec3(0.08f, 0.015f, 0f);
            Vec3 normal = new Vec3(0f, 1f, 0f), fingers = new Vec3(1f, 0f, 0f), thumb = new Vec3(0f, 0f, 1f);
            Vec3 middle = new Vec3(0.005f, -0.01f, 0.12f);
            MatrixFrame boneInTarget = MatrixFrame.Identity;
            boneInTarget.rotation.RotateAboutUp(0.3f);
            boneInTarget.origin = new Vec3(-0.08f, 0.01f, 0.02f);
            MatrixFrame item = MatrixFrame.Identity;
            item.rotation.RotateAboutSide(0.4f);
            item.rotation.RotateAboutUp(-1.1f);
            item.origin = new Vec3(1f, 2f, 1.2f);

            var targetInItem = (MatrixFrame)palmTarget.Invoke(null,
                new object[] { channel, normal, fingers, thumb, middle, 0f, 0f, MatrixFrame.Identity, boneInTarget });
            MatrixFrame bone = item.TransformToParent(targetInItem).TransformToParent(boneInTarget);
            Report((bone.TransformToParent(channel) - item.TransformToParent(middle)).Length < 1e-3f
                   && (bone.rotation.TransformToParent(thumb) - item.rotation.u).Length < 1e-3f,
                   "the main hand's palm channel sits on the stock's middle, the stock along its thumb");
        }

        private static void LeftHandedMirror()
        {
            Section("left-handed: the left hand holds the mirror of the right, against its controller");
            const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Public;
            Type cal = typeof(VrHandCalibration), slots = typeof(VrHandSlots);
            var captured = (Mat3[])cal.GetField("_captured", flags).GetValue(null);
            var euler = (Vec3[])cal.GetField("_euler", flags).GetValue(null);
            var have = (bool[])cal.GetField("_have", flags).GetValue(null);
            PropertyInfo swapped = slots.GetProperty("Swapped", flags);
            var oldCaptured = (Mat3[])captured.Clone();
            var oldEuler = (Vec3[])euler.Clone();
            var oldHave = (bool[])have.Clone();
            object oldSwapped = swapped.GetValue(null);

            Func<Vec3, Vec3, Vec3, Vec3, MatrixFrame> frame = (s, f, u, o) => new MatrixFrame(new Mat3(s, f, u), o);
            Func<MatrixFrame, MatrixFrame, bool> close = (a, b) =>
                (a.rotation.s - b.rotation.s).Length < 1e-4f && (a.rotation.f - b.rotation.f).Length < 1e-4f
                && (a.rotation.u - b.rotation.u).Length < 1e-4f && (a.origin - b.origin).Length < 1e-4f;
            Func<Mat3, float> det = m => Vec3.DotProduct(Vec3.CrossProduct(m.s, m.f), m.u);
            Func<MatrixFrame, MatrixFrame> inverse = m => m.TransformToLocalNonOrthogonal(MatrixFrame.Identity);
            try
            {
                // A right hand turned in its controller; the left calibrated as its
                // exact mirror - the controller's side axis and the bone's u flipped.
                MatrixFrame flip = frame(new Vec3(-1f, 0f, 0f), new Vec3(0f, 1f, 0f), new Vec3(0f, 0f, 1f), Vec3.Zero);
                var boneFlip = (MatrixFrame)slots.GetField("BoneFlip", flags).GetValue(null);
                MatrixFrame gr = MatrixFrame.Identity;
                gr.rotation.RotateAboutUp(0.6f);
                gr.rotation.RotateAboutSide(-0.9f);
                gr.rotation.RotateAboutForward(0.3f);
                MatrixFrame gl = flip.TransformToParent(gr).TransformToParent(boneFlip);
                captured[0] = gr.rotation;
                captured[1] = gl.rotation;
                euler[0] = euler[1] = Vec3.Zero;
                have[0] = have[1] = true;
                swapped.SetValue(null, true);

                var args = new object[] { HandRole.Main, null, null };
                bool ok = (bool)slots.GetMethod("TryMirror", flags).Invoke(null, args);
                var q = (MatrixFrame)args[1];
                Check("mirror calibrations: q is the bone flip (det " + det(q.rotation).ToString("F3") + ")",
                      ok && close(q, boneFlip));

                // The right hand holds a sword at L in its bone's frame; the left holds
                // q x L, reflected across the blade's flat. Against its own controller
                // it is the right's hold with the side axis flipped - and a proper frame.
                MatrixFrame cr = frame(new Vec3(0f, 1f, 0f), new Vec3(-1f, 0f, 0f), new Vec3(0f, 0f, 1f), new Vec3(1f, 2f, 1.3f));
                MatrixFrame world = frame(new Vec3(-1f, 0f, 0f), new Vec3(0f, 1f, 0f), new Vec3(0f, 0f, 1f), Vec3.Zero);
                MatrixFrame cl = world.TransformToParent(cr).TransformToParent(flip);
                MatrixFrame l = MatrixFrame.Identity;
                l.rotation.RotateAboutSide(1.2f);
                l.origin = new Vec3(0.02f, 0.05f, -0.01f);
                MatrixFrame itemRight = cr.TransformToParent(gr).TransformToParent(l);
                int k = (int)typeof(VrSkinnedWeapon).GetMethod("Nearest", flags)
                    .Invoke(null, new object[] { l.rotation, (Vec3)args[2] });
                MatrixFrame reflect = MatrixFrame.Identity;
                if (k == 0) reflect.rotation.s = new Vec3(-1f, 0f, 0f);
                else if (k == 1) reflect.rotation.f = new Vec3(0f, -1f, 0f);
                else reflect.rotation.u = new Vec3(0f, 0f, -1f);
                MatrixFrame itemLeft = cl.TransformToParent(gl).TransformToParent(q).TransformToParent(l)
                    .TransformToParent(reflect);
                MatrixFrame want = flip.TransformToParent(inverse(cr).TransformToParent(itemRight)).TransformToParent(reflect);
                Check("left sword = the right's against the controller, side flipped (reflected axis " + k + ")",
                      close(inverse(cl).TransformToParent(itemLeft), want));
                Check("left sword is a proper frame (det " + det(itemLeft.rotation).ToString("F3") + ")",
                      Math.Abs(det(itemLeft.rotation) - 1f) < 1e-3f);

                // TEST 1013: the holsters take the body's facing as up x (r_ - l_).
                Check("up x right is forward (holster body facing)",
                      (Vec3.CrossProduct(new Vec3(0f, 0f, 1f), new Vec3(1f, 0f, 0f)) - new Vec3(0f, 1f, 0f)).Length < 1e-6f);

                var conjugate = typeof(VrSkinnedWeapon).GetMethod("Conjugate", flags);
                MatrixFrame pose = MatrixFrame.Identity;
                pose.rotation.RotateAboutForward(0.4f);
                pose.origin = new Vec3(0.01f, 0f, 0.03f);
                var mirrored = (MatrixFrame)conjugate.Invoke(null, new object[] { q, pose });
                Check("a held-hand pose mirrors to a proper one, nothing to nothing",
                      Math.Abs(det(mirrored.rotation) - 1f) < 1e-3f
                      && close((MatrixFrame)conjugate.Invoke(null, new object[] { q, MatrixFrame.Identity }), MatrixFrame.Identity));

                swapped.SetValue(null, false);
                Check("right-handed: nothing is mirrored",
                      !(bool)slots.GetMethod("TryMirror", flags).Invoke(null, new object[] { HandRole.Main, null, null }));
            }
            finally
            {
                Array.Copy(oldCaptured, captured, captured.Length);
                Array.Copy(oldEuler, euler, euler.Length);
                Array.Copy(oldHave, have, have.Length);
                swapped.SetValue(null, oldSwapped);
            }
        }

        // -- TEST 1612 flail handle alignment, TEST 1610 shield body onto its mesh ----
        private static void FlailAndShieldFit()
        {
            Section("flail handle + shield body fit (TEST 1610/1612)");
            const BindingFlags Any = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static;
            Type extras = typeof(VrSkinnedWeapon).Assembly.GetType("BannerlordVR.VR.VrHeldExtras");
            MethodInfo align = extras?.GetMethod("AlignHandle", Any);
            MethodInfo fit = typeof(VrBlade).GetMethod("FitBodyToMesh", Any);
            if (align == null || fit == null)
            {
                Fail("VrHeldExtras.AlignHandle / VrBlade.FitBodyToMesh not found via reflection");
                return;
            }

            // A handle from (0.3, 0, 0.5) running 0.7 m along -y: grip to the origin, top up +z.
            Vec3 grip = new Vec3(0.3f, 0f, 0.5f), top = grip + new Vec3(0f, -0.7f, 0f);
            var f = (MatrixFrame)align.Invoke(null, new object[] { grip, top });
            Check("the handle's grip end lands in the fist", f.TransformToParent(grip).Length < 1e-4f);
            Check("the handle runs up +z", (f.TransformToParent(top) - new Vec3(0f, 0f, 0.7f)).Length < 1e-4f);

            // A borrowed flat body (0.4 x 0.6 sheet at z 0) on a 0.6 x 1.0 x 0.1 mesh box.
            var body = new List<Vec3> { new Vec3(-0.2f, -0.3f, 0f), new Vec3(0.2f, -0.3f, 0f), new Vec3(0.2f, 0.3f, 0f), new Vec3(-0.2f, 0.3f, 0f) };
            var args = new object[] { body, new Vec3(-0.3f, -0.5f, -0.05f), new Vec3(0.3f, 0.5f, 0.05f), 0f, null };
            bool moved = (bool)fit.Invoke(null, args);
            Check("a body 10-20 cm short of its mesh is stretched", moved);
            Check("it now spans the mesh's face", Math.Abs(body[0].x + 0.3f) < 1e-4f && Math.Abs(body[2].y - 0.5f) < 1e-4f);
            Check("its flat depth stays inside the mesh", Math.Abs(body[0].z) < 1e-4f);
            var fits = new List<Vec3> { new Vec3(-0.29f, -0.49f, 0f), new Vec3(0.29f, 0.49f, 0f), new Vec3(0.29f, -0.49f, 0f) };
            // TEST 1613: a stretched link pulled back - the heavy ball (1/6) gives way
            // less than the link (1/1.5) does.
            MethodInfo weighted = extras.GetMethod("StepTreeWeighted", Any);
            var cp = new[] { Vec3.Zero, new Vec3(0.1f, 0f, 0f), new Vec3(0.3f, 0f, 0f) };
            var cprev = (Vec3[])cp.Clone();
            weighted.Invoke(null, new object[] { cp, cprev, new[] { true, false, false }, new sbyte[] { -1, 0, 1 },
                new[] { 0f, 0.1f, 0.1f }, new[] { 1f, 1f / 1.5f, 1f / 6f }, Vec3.Zero, 1f / 90f, 1f, 1 });
            Check("the heavy ball moves less than its link", (cp[2] - new Vec3(0.3f, 0f, 0f)).Length < (cp[1] - new Vec3(0.1f, 0f, 0f)).Length);

            // TEST 1616: a shell bowed 9 cm at its edges (n = -u^2), 0.6 x 0.8 m: its tiles
            // follow the bow - every surface point lies inside a tile, and the edge tiles
            // sit back where the edges are, not on the middle plane.
            MethodInfo tilesFn = typeof(VrBlade).GetMethod("Tiles", Any);
            var shell = new List<Vec3>();
            for (float u = -0.3f; u <= 0.3001f; u += 0.02f)
                for (float v = -0.4f; v <= 0.4001f; v += 0.02f)
                    shell.Add(new Vec3(u, v, -u * u));
            var tiles = (Array)tilesFn.Invoke(null, new object[] { shell, Vec3.Zero, new Vec3(1f, 0f, 0f), new Vec3(0f, 1f, 0f),
                new Vec3(0f, 0f, 1f), 0.1f, 0.006f });
            Type shapeType = tiles.GetType().GetElementType();
            FieldInfo fc = shapeType.GetField("Centre"), fa = shapeType.GetField("HalfA"), fb = shapeType.GetField("HalfB"), fn = shapeType.GetField("HalfN");
            bool covered = true;
            float edgeZ = 0f;
            foreach (Vec3 p in shell)
            {
                bool inside = false;
                foreach (object t in tiles)
                {
                    Vec3 c = (Vec3)fc.GetValue(t);
                    if (Math.Abs(p.x - c.x) <= (float)fa.GetValue(t) + 1e-4f && Math.Abs(p.y - c.y) <= (float)fb.GetValue(t) + 1e-4f
                        && Math.Abs(p.z - c.z) <= (float)fn.GetValue(t) + 1e-4f)
                        inside = true;
                }
                covered &= inside;
            }
            foreach (object t in tiles)
                if (((Vec3)fc.GetValue(t)).x > 0.2f) edgeZ = ((Vec3)fc.GetValue(t)).z;
            Check("every point of a bowed shield lies in a tile (" + tiles.Length + " tiles)", covered);
            Check("the edge tiles sit back with the bow (" + edgeZ.ToString("F3") + " m)", edgeZ < -0.06f);

            // TEST 1618: the ball on a 0.5 m rope, held still after a small push, settles
            // (no ring) and never ends further than the rope; a yanked rope does not stretch.
            MethodInfo swing = extras.GetMethod("SwingBall", Any);
            var sargs = new object[] { new Vec3(0.02f, 0f, -0.5f), new Vec3(0.019f, 0f, -0.5f), Vec3.Zero, Vec3.Zero, 0.5f,
                new Vec3(0f, 0f, -12.75f), 1f / 240f, 0.002f, 0.25f, 0.5f };
            for (int i = 0; i < 480; i++)
                sargs[0] = swing.Invoke(null, sargs);
            Vec3 sb = (Vec3)sargs[0];
            Check("a still hand: the ball settles under it (" + sb.x.ToString("F4") + " m off)", Math.Abs(sb.x) < 0.003f && sb.Length <= 0.5001f);
            sargs[0] = new Vec3(0f, 0f, -0.5f); sargs[1] = new Vec3(0f, 0f, -0.5f); sargs[2] = new Vec3(0f, 0f, 0.3f); sargs[3] = new Vec3(0f, 0f, 72f);
            Check("a yanked rope never stretches", ((Vec3)swing.Invoke(null, sargs) - new Vec3(0f, 0f, 0.3f)).Length <= 0.5001f);
            MethodInfo chainPt = extras.GetMethod("ChainPoint", Any);
            Vec3 taut = (Vec3)chainPt.Invoke(null, new object[] { Vec3.Zero, new Vec3(0.5f, 0f, 0f), 0.5f, 0.5f });
            Vec3 sag = (Vec3)chainPt.Invoke(null, new object[] { Vec3.Zero, new Vec3(0.4f, 0f, 0f), 0.5f, 0.5f });
            Check("a taut chain is straight, a slack one sags down", Math.Abs(taut.z) < 1e-5f && sag.z < -0.05f);

            // TEST 1622: a stick of radius 1.5 cm drawn 6 cm beside its bone line (0..0.7 m up z),
            // plus a ball far off the line: the fit finds the stick, not the bones or the ball.
            MethodInfo fitLine = extras.GetMethod("HandleLine", Any);
            var stick = new List<Vec3>();
            for (float z = 0f; z <= 0.6f; z += 0.02f)
                for (int k = 0; k < 8; k++)
                    stick.Add(new Vec3(0.06f + 0.015f * (float)Math.Cos(k * Math.PI / 4), 0.015f * (float)Math.Sin(k * Math.PI / 4), z));
            for (int k = 0; k < 40; k++)
                stick.Add(new Vec3(0.4f, 0f, 0.3f + k * 0.001f));
            // TEST 1650: a butt knob 6 cm under the root and chain links past the top bone.
            for (int k = 0; k < 8; k++)
                stick.Add(new Vec3(0.06f + 0.02f * (float)Math.Cos(k * Math.PI / 4), 0.02f * (float)Math.Sin(k * Math.PI / 4), -0.06f));
            for (float z = 0.72f; z <= 1.0f; z += 0.02f)
                stick.Add(new Vec3(0.06f, 0f, z));
            var largs = new object[] { stick, Vec3.Zero, new Vec3(0f, 0f, 0.7f), 0.12f, null, null, null, null };
            bool fitted = (bool)fitLine.Invoke(null, largs);
            Vec3 la = (Vec3)largs[4], lb = (Vec3)largs[5];
            Check("the flail handle fit finds the drawn stick (" + la.x.ToString("F3") + " m out, radius "
                  + ((float)largs[7]).ToString("F3") + ")",
                  fitted && Math.Abs(la.x - 0.06f) < 0.005f && Math.Abs(lb.x - 0.06f) < 0.005f && lb.z > 0.55f
                  && Math.Abs((float)largs[7] - 0.015f) < 0.002f);
            Check("TEST 1650: the stick runs butt to top, not into the chain (" + la.z.ToString("F3") + " .. "
                  + lb.z.ToString("F3") + " m)", Math.Abs(la.z + 0.06f) < 0.005f && lb.z < 0.705f);

            // TEST 1650: the stick's body ends at its ends, at its radius, all handle.
            MethodInfo stickBody = typeof(VrBlade).GetMethod("StickBody", Any);
            var sticks = (VrBlade.Piece[])stickBody.Invoke(null, new object[] { new Vec3(0f, 0f, -0.075f), new Vec3(0f, 0f, 0.728f), 0.016f });
            Check("TEST 1650: the flail stick is solid butt to ring (" + sticks.Length + " capsules)",
                  sticks.Length >= 2 && Math.Abs(sticks[0].A.z - sticks[0].R + 0.075f) < 1e-4f
                  && Math.Abs(sticks[sticks.Length - 1].B.z + sticks[0].R - 0.728f) < 1e-4f
                  && Math.Abs(sticks[0].R - 0.016f) < 1e-5f && Array.TrueForAll(sticks, p => p.Handle));

            // TEST 1651: the stick onto the palm channel - square to it beside the stick, kept
            // 5 cm inside the butt past its end.
            MethodInfo onto = typeof(VrSkinnedWeapon).Assembly.GetType("BannerlordVR.VR.VrHandMesh").GetMethod("OntoStick", Any);
            Vec3 sa = Vec3.Zero, sbEnd = new Vec3(0f, 0f, 0.8f);
            Vec3 beside = (Vec3)onto.Invoke(null, new object[] { sa, sbEnd, new Vec3(0.07f, 0f, 0.3f), 0.05f });
            Vec3 below = (Vec3)onto.Invoke(null, new object[] { sa, sbEnd, new Vec3(0.05f, 0f, -0.2f), 0.05f });
            Check("TEST 1651: a stick 7 cm beside the palm moves square onto it",
                  (beside - new Vec3(0.07f, 0f, 0f)).Length < 1e-4f);
            Check("TEST 1651: a palm past the butt takes the stick 5 cm in from its end",
                  (below - new Vec3(0.05f, 0f, -0.25f)).Length < 1e-4f);

            Check("a body that already fits is left alone",
                  !(bool)fit.Invoke(null, new object[] { fits, new Vec3(-0.3f, -0.5f, -0.05f), new Vec3(0.3f, 0.5f, 0.05f), 0f, null }));
        }

        // -- TEST 1122: the sling's string as a Verlet bone tree -----------------
        private static void SlingRopeTree()
        {
            Section("sling string physics (TEST 1122)");

            const BindingFlags Any = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static;
            Type extras = typeof(VrSkinnedWeapon).Assembly.GetType("BannerlordVR.VR.VrHeldExtras");
            MethodInfo step = extras?.GetMethod("StepTree", Any);
            MethodInfo fromTo = extras?.GetMethod("FromTo", Any);
            if (step == null || fromTo == null)
            {
                Fail("VrHeldExtras.StepTree/FromTo not found via reflection");
                return;
            }

            // A U: root and far end both held at the hand, 6 links of 0.1 m, laid out
            // straight sideways at rest. Under gravity the middle must sag below the hand.
            const int n = 7;
            var p = new Vec3[n];
            var prev = new Vec3[n];
            var pinned = new bool[n];
            var parent = new sbyte[n];
            var len = new float[n];
            for (int i = 0; i < n; i++)
            {
                p[i] = prev[i] = new Vec3(0.1f * i, 0f, 0f);
                parent[i] = (sbyte)(i - 1);
                len[i] = i == 0 ? 0f : 0.1f;
            }
            pinned[0] = pinned[n - 1] = true;
            p[n - 1] = prev[n - 1] = new Vec3(0.015f, 0f, 0f);   // the far end held at the hand too

            for (int t = 0; t < 600; t++)
                step.Invoke(null, new object[] { p, prev, pinned, parent, len, new Vec3(0f, 0f, -9.81f), 1f / 90f, 0.985f, 8 });

            float worst = 0f;
            for (int i = 1; i < n - 1; i++)
                worst = Math.Max(worst, Math.Abs((p[i] - p[i - 1]).Length - 0.1f));
            Check("free links keep their length within 5 mm", worst < 0.005f);
            Check("the pinned root never moves", (p[0] - Vec3.Zero).Length < 1e-6f);
            Check("the pouch hangs below the hand", p[3].z < -0.2f);
            Check("it settles (no runaway velocity)", (p[3] - prev[3]).Length < 0.002f);

            var args = new object[] { new Vec3(1f, 0f, 0f), new Vec3(0f, 0f, -2f), null, null, null };
            fromTo.Invoke(null, args);
            Vec3 axis = (Vec3)args[2], x = new Vec3(1f, 0f, 0f);
            float cos = (float)args[3], sin = (float)args[4];
            Vec3 turned = x * cos + Vec3.CrossProduct(axis, x) * sin + axis * (Vec3.DotProduct(axis, x) * (1f - cos));
            Check("FromTo turns +x onto -z", (turned - new Vec3(0f, 0f, -1f)).Length < 1e-4f);
            args = new object[] { new Vec3(1f, 0f, 0f), new Vec3(3f, 0f, 0f), null, null, null };
            fromTo.Invoke(null, args);
            Check("FromTo leaves agreeing directions alone", ((Vec3)args[2]).LengthSquared < 1e-8f && (float)args[3] == 1f);

            // TEST 1126: the manual sling's cords (VrSling: 11 points, both ends in the
            // fist, 0.55 m a side, 2 substeps of StepTree at 90 Hz keeping half the
            // velocity a second). Hanging or swayed, the pouch is under sling_min_mps;
            // the fist whirled round a 0.15 m circle at 2.5 turns a second winds it
            // to most of sling_full_mps (10).
            float still = SlingPouchSpeed(step, 0f, 2.5f), swayed = SlingPouchSpeed(step, 0.1f, 1.5f),
                  whirled = SlingPouchSpeed(step, 0.15f, 2.5f);
            Console.WriteLine("       pouch speed: hanging " + still.ToString("F2") + ", swayed " + swayed.ToString("F2")
                              + ", whirled " + whirled.ToString("F2") + " m/s");
            Check("a hanging sling's pouch is under sling_min_mps (3)", still < 3f);
            Check("a sway does not throw (under sling_min_mps)", swayed < 3f);
            Check("whirling winds the pouch to 8+ m/s", whirled > 8f);
        }

        /// <summary>Peak pouch speed over the last second of 3 s with the fist going
        /// round a horizontal circle of radius r at hz turns a second.</summary>
        private static float SlingPouchSpeed(MethodInfo step, float r, float hz)
        {
            const int n = 11, mid = n / 2, sub = 2;
            float seg = 2f * 0.55f / (n - 1), dt = 1f / 90f, peak = 0f;
            var p = new Vec3[n];
            var prev = new Vec3[n];
            var pin = new bool[n];
            var parent = new sbyte[n];
            var len = new float[n];
            for (int i = 0; i < n; i++)
            {
                p[i] = prev[i] = new Vec3(0f, 0f, -seg * (i <= mid ? i : n - 1 - i));
                parent[i] = (sbyte)(i - 1);
                len[i] = i == 0 ? 0f : seg;
            }
            Vec3 pouch = (p[mid - 1] + p[mid]) * 0.5f;
            float damp = (float)Math.Pow(0.5, dt / sub);
            for (int t = 0; t < 270; t++)
            {
                float a = 2f * (float)Math.PI * hz * (t + 1) * dt;
                Vec3 hand = new Vec3(r * (float)Math.Cos(a), r * (float)Math.Sin(a), 0f);
                for (int k = 0; k < sub; k++)
                {
                    p[0] = hand;
                    p[n - 1] = hand;
                    pin[0] = pin[n - 1] = true;
                    step.Invoke(null, new object[] { p, prev, pin, parent, len, new Vec3(0f, 0f, -9.81f), dt / sub, damp, 12 });
                }
                Vec3 now = (p[mid - 1] + p[mid]) * 0.5f;
                if (t >= 180)
                    peak = Math.Max(peak, (now - pouch).Length / dt);
                pouch = now;
            }
            return peak;
        }

        private static void LeftHandedPoses()
        {
            Section("left-handed: the tool saves the left hand's poses apart from the right's");
            const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
            Type skin = typeof(VrSkinnedWeapon);
            Type heldType = skin.GetNestedType("Held", BindingFlags.NonPublic);
            var held = (Array)skin.GetField("_held", flags).GetValue(null);
            var last = (Array)skin.GetField("_toolLast", flags).GetValue(null);
            var poses = (Dictionary<string, float[]>)skin.GetField("_poses", flags).GetValue(null);
            var config = (Dictionary<string, string>)typeof(VrConfig).GetField("Values", flags).GetValue(null);
            var oldConfig = new Dictionary<string, string>(config);
            var oldPoses = new Dictionary<string, float[]>(poses);
            var path = typeof(VrConfig).GetProperty("Path");
            var shipped = typeof(VrConfig).GetField("_shipped", flags);
            string oldPath = VrConfig.Path, oldShipped = (string)shipped.GetValue(null);
            object oldHeld = held.GetValue(0), oldLast = last.GetValue(0);
            string root = Path.Combine(Path.GetTempPath(), "bvr-left-poses-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                path.SetValue(null, Path.Combine(root, "personal.cfg"));
                shipped.SetValue(null, Path.Combine(root, "defaults.cfg"));
                bool fingers = (bool)typeof(VrSkinnedWeapon).Assembly.GetType("BannerlordVR.VR.VrHandMesh", true)
                    .GetProperty("Enabled", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static).GetValue(null);
                string f = fingers ? "f" : string.Empty;
                string rightKey = f + "item:lefty_test_sword", leftKey = f + "litem:lefty_test_sword";
                float[] right = { 0.01f, 0.02f, 0.03f, 4f, 5f, 6f };
                poses[rightKey] = (float[])right.Clone();

                object h = Activator.CreateInstance(heldType, true);
                heldType.GetField("ItemId").SetValue(h, "lefty_test_sword");
                heldType.GetField("Class").SetValue(h, "LeftyTestClass");
                heldType.GetField("Frozen").SetValue(h, true);
                heldType.GetField("Mirrored").SetValue(h, true);
                heldType.GetField("ItemLocal").SetValue(h, MatrixFrame.Identity);
                heldType.GetField("PoseKey").SetValue(h, rightKey);
                ((List<MetaMesh>)heldType.GetField("Copies").GetValue(h)).Add(null);
                held.SetValue(h, 0);
                last.SetValue(h, 0);
                var resolve = skin.GetMethod("ResolvePoseKey", flags);

                Check("left hand, nothing saved for it: the right hand's pose (mirrored)",
                      (string)resolve.Invoke(null, new object[] { h, 0 }) == rightKey);

                float[] moved = { -0.04f, 0.02f, 0.03f, 4f, 5f, 6f };
                var command = skin.GetMethod("ToolCommand", flags);
                command.Invoke(null, new object[] { 0, BvrToolCommand.SaveItem, moved });
                Check("a left save lands under " + leftKey + ", the right pose untouched",
                      poses.TryGetValue(leftKey, out float[] saved) && saved[0] == -0.04f
                      && poses[rightKey][0] == 0.01f && !config.ContainsKey(PrefixOf(rightKey) + "x"));
                Check("the left hand takes its own pose now",
                      (string)resolve.Invoke(null, new object[] { h, 0 }) == leftKey);

                heldType.GetField("Mirrored").SetValue(h, false);
                Check("the same weapon in the right hand keeps the right pose",
                      (string)resolve.Invoke(null, new object[] { h, 0 }) == rightKey);
            }
            finally
            {
                held.SetValue(oldHeld, 0);
                last.SetValue(oldLast, 0);
                poses.Clear();
                foreach (var kv in oldPoses) poses[kv.Key] = kv.Value;
                config.Clear();
                foreach (var kv in oldConfig) config[kv.Key] = kv.Value;
                path.SetValue(null, oldPath);
                shipped.SetValue(null, oldShipped);
                try { Directory.Delete(root, true); } catch (IOException) { }
            }
        }

        private static void NavalByHand()
        {
            Section("naval by hand: tiller angle, rope cut geometry (TESTs 1581-1583)");

            const BindingFlags Any = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static;
            Assembly asm = typeof(VrSkinnedWeapon).Assembly;
            MethodInfo pivot = asm.GetType("BannerlordVR.VR.VrHelm")?.GetMethod("PivotAngle", Any);
            MethodInfo wrap = asm.GetType("BannerlordVR.VR.VrHelm")?.GetMethod("Wrap", Any);
            MethodInfo closest = asm.GetType("BannerlordVR.VR.VrShipRope")?.GetMethod("Closest", Any);
            if (pivot == null || wrap == null || closest == null)
            {
                Fail("VrHelm.PivotAngle/Wrap or VrShipRope.Closest not found via reflection");
                return;
            }

            // The tiller turned by RotateAboutUp(a) moves its handle by exactly a about
            // the pivot as PivotAngle measures it - so the drawn tiller follows the hand.
            MatrixFrame rest = MatrixFrame.Identity;
            rest.rotation.RotateAboutUp(0.7f);
            rest.origin = new Vec3(2f, 3f, 1f, -1f);
            Vec3 handleLocal = new Vec3(0.9f, 0.25f, 0.1f, -1f);
            float A(Vec3 p) => (float)pivot.Invoke(null, new object[] { p, rest });
            foreach (float turn in new[] { 0.3f, -0.4f })
            {
                MatrixFrame turned = rest;
                turned.rotation.RotateAboutUp(turn);
                float got = A(turned.TransformToParent(handleLocal)) - A(rest.TransformToParent(handleLocal));
                Approx("tiller: RotateAboutUp(" + turn + ") is +" + turn + " about the pivot", got, turn);
            }
            Approx("tiller: height above the pivot does not turn it",
                   A(rest.TransformToParent(handleLocal) + rest.rotation.u * 0.5f), A(rest.TransformToParent(handleLocal)));
            // TEST 1589: the view's anchor tilted onto a rolled deck's up, about the feet.
            Type helmType = asm.GetType("BannerlordVR.VR.VrHelm");
            MethodInfo tilt = helmType.GetMethod("Tilt", Any);
            Vec3 deckUp = new Vec3(0.34f, 0f, 0.94f, -1f).NormalizedCopy();
            helmType.GetField("_shipUp", Any).SetValue(null, deckUp);
            helmType.GetField("_tiltBlend", Any).SetValue(null, 1f);
            MatrixFrame anchorIn = MatrixFrame.Identity;
            anchorIn.origin = new Vec3(5f, 6f, 1f, -1f);
            var tilted = (MatrixFrame)tilt.Invoke(null, new object[] { anchorIn });
            // TEST 1590: helm_tilt_with_ship 0.35 - a third of the deck's roll.
            float deckAngle = (float)Math.Acos(deckUp.z), viewAngle = (float)Math.Acos(Math.Min(1f, tilted.rotation.u.z));
            Approx("tilt: the view leans 0.35 of the deck's roll", viewAngle, 0.35f * deckAngle);
            Approx("tilt: ... toward the deck's side", Vec3.CrossProduct(tilted.rotation.u, deckUp).Length,
                   (float)Math.Sin(deckAngle - viewAngle));
            Approx("tilt: forward stays at right angles to it", Vec3.DotProduct(tilted.rotation.f, deckUp), 0f);
            Approx("tilt: about the anchor itself when there is no agent", tilted.origin.Distance(anchorIn.origin), 0f);
            helmType.GetField("_tiltBlend", Any).SetValue(null, 0f);
            helmType.GetField("_shipUp", Any).SetValue(null, Vec3.Up);
            Approx("wrap: 3.5 pi is -0.5 pi", (float)wrap.Invoke(null, new object[] { 3.5f * (float)Math.PI }), -0.5f * (float)Math.PI);

            float D(Vec3 p0, Vec3 p1, Vec3 q0, Vec3 q1, out float s)
            {
                object[] args = { p0, p1, q0, q1, 0f, 0f, 0f };
                closest.Invoke(null, args);
                s = (float)args[4];
                return (float)args[6];
            }
            float d = D(new Vec3(0f, -1f, 0f, -1f), new Vec3(0f, 1f, 0f, -1f),
                        new Vec3(-1f, 0f, 0.05f, -1f), new Vec3(1f, 0f, 0.05f, -1f), out float at);
            Approx("rope: a blade crossing 5 cm off the rope is 0.05 away", d, 0.05f);
            Approx("rope: ... at the middle of the blade", at, 0.5f);
            d = D(new Vec3(0f, 0f, 0f, -1f), new Vec3(0f, 1f, 0f, -1f),
                  new Vec3(0.3f, -2f, 0f, -1f), new Vec3(0.3f, 2f, 0f, -1f), out _);
            Approx("rope: a blade alongside it, 30 cm off, is 0.3 away", d, 0.3f);
            d = D(new Vec3(0f, 0f, 0f, -1f), new Vec3(0f, 1f, 0f, -1f),
                  new Vec3(-1f, 3f, 0f, -1f), new Vec3(1f, 3f, 0f, -1f), out at);
            Approx("rope: past the tip, it measures from the tip", d, 2f);
            MethodInfo saw = asm.GetType("BannerlordVR.VR.VrShipRope").GetMethod("SawWork", Any);
            float W(float across, float dt) => (float)saw.Invoke(null, new object[] { across, dt, 0.8f });
            Approx("TEST 1591 saw: a swing's 0.3 m in one 11 ms frame cuts only 0.009 m", W(0.3f, 0.011f), 0.0088f);
            Approx("TEST 1591 saw: a slow 5 mm stroke counts whole", W(0.005f, 0.011f), 0.005f);
            Approx("rope: ... the tip", at, 1f);
        }

        private static string PrefixOf(string key)
            => (string)typeof(VrSkinnedWeapon).GetMethod("Prefix", BindingFlags.NonPublic | BindingFlags.Static)
                .Invoke(null, new object[] { key });

        private static void Fail(string what) => Report(false, what);

        private static void Report(bool ok, string text)
        {
            if (!ok) _fail++;
            Console.WriteLine((ok ? "  ok   " : "  FAIL ") + text);
        }

        private static bool Near(float a, float b) => Math.Abs(a - b) < 1e-4f;
    }
}
