using System;
using System.Text;
using TaleWorlds.Core;
using BannerlordVR.Interop;
using TaleWorlds.Engine;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;

namespace BannerlordVR.VR
{
    /// <summary>
    /// Puts each hand where its controller is.
    ///
    /// HOW A WEAPON IS MOVED AT ALL
    ///
    /// The weapon is not an independent object that can be repositioned. It is
    /// parented to a bone under the hand - r_finger0 for a weapon, l_finger0 for a
    /// shield, per the game's own monsters.xml - so the only way to move it is to
    /// move the hand, after the engine has finished animating it, every frame.
    ///
    /// Skeleton.SetBoneLocalFrame takes a frame relative to the bone's PARENT, so
    /// the target has to be walked down into that space:
    ///
    ///     world  ->  agent entity  ->  parent bone  ->  local
    ///
    /// Each step is one TransformToLocal. The parent's entitial frame is read back
    /// from the skeleton in the same frame it was animated, so the hand lands where
    /// the controller is regardless of what the animation was doing.
    ///
    /// BOTH HANDS, AND WHICH CONTROLLER DRIVES WHICH
    ///
    /// This used to pose one bone, named in the config. That cannot express "the
    /// shield goes on the left and the sword on the right and the bow on the left
    /// even though the game keeps it in the main hand", so the decision moved out
    /// to VrHandSlots, which answers it from the equipment. This class no longer
    /// has an opinion about hands - it takes two slots and poses them.
    ///
    /// THE ARM, AND WHY IT IS NO LONGER THE PROBLEM
    ///
    /// Only the hand bones are posed, so the forearm, upper arm and clavicle stay
    /// wherever the animation put them. The arm therefore runs from a shoulder
    /// doing one thing to a hand doing another, and at first-person range that
    /// disagreement is most of what you can see.
    ///
    /// It was in the right place and it still looked wrong, which is worth being
    /// precise about: the weapon was tracking correctly the whole time and the
    /// body drawn around it was not.
    ///
    /// Solving the arm means two-bone IK - the elbow plane, a cross-body rule, and
    /// an answer for a target that is out of reach. VrBodyHide takes the other
    /// road and removes the body, which deletes the question rather than answering
    /// it, and leaves a floating weapon that tracks your hand. That is a complete
    /// thing in its own right and what a good many VR games ship on purpose.
    ///
    /// The IK is still worth doing later, and the bone table this class logs is
    /// what makes it something other than guesswork when it happens.
    /// </summary>
    public static class VrWeaponHands
    {
        public static bool Enabled { get; } = VrConfig.Bool("weapon_follow", true);

        /// <summary>Whether to pose hands and arms while mounted. On since TEST 206
        /// found what was actually dropping the rider and RestoreRoot put it back.
        /// Off leaves the rider entirely to the game.</summary>
        private static readonly bool PoseWhileMounted =
            VrConfig.Bool("motion_hands_mounted", true);

        /// <summary>Whether to put the engine's own root-bone placement back
        /// before rebuilding the entitial frames. On, because without it a rider
        /// drops onto the horse's ground position - TEST 206. Off reproduces the
        /// collapse.</summary>
        private static readonly bool RestoreRoot = VrConfig.Bool("root_lift_restore", true);

        /// <summary>TEST 206. Measures a rider instead of predicting one: whether
        /// the two routes into world space agree, and whether rebuilding the
        /// entitial frames is what drops the body. Writes no bone. See
        /// MountedProbe.</summary>
        private static readonly bool Probe = VrConfig.Bool("mounted_probe", false);

        private static int _probeTick;

        // The root bone, found once per mission. See RootBone.
        private static sbyte _root = -1;
        private static bool _haveRoot;

        private static bool _loggedMounted;
        private static int _mountYawTick;

        private static bool _broken;
        private static bool _loggedBones;
        private static bool _loggedDriving;

        // Whether the weapon pass ran this tick at all. When it did not - no
        // agent, nothing posed, calibration sampling - every held item is handed
        // back to the engine rather than left on the last pose (TEST 228).
        private static bool _droveWeapons;

        // Per hand: was it posed this tick, and the frame the entity drive would
        // use. The weapon pass runs after the entitial rebuild, and the bones it
        // reads are only this frame's once that has run, so the pose is written
        // down here and the weapons are placed from it there.
        private static readonly bool[] _posed = new bool[2];
        private static readonly MatrixFrame[] _posedWorld = new MatrixFrame[2];

        // TEST 960: per hand, the weapon role it holds (-1 none), and whether it is
        // drawn turned by its held-hand pose - then _shownWorld is where it was
        // drawn and _posedWorld where the weapon is placed from.
        private static readonly int[] _holds = { -1, -1 };
        private static readonly bool[] _shifted = new bool[2];
        private static readonly MatrixFrame[] _shownWorld = new MatrixFrame[2];

        // TEST 961: per controller (0 left, 1 right), the unshifted hand bone in the
        // drawn one's frame, and the pose that made it - the finger bake closes
        // on the weapon where it is, keyed on the pose (the measured frame wobbles).
        private static readonly bool[] _hasShift = new bool[2];
        private static readonly MatrixFrame[] _handShift = new MatrixFrame[2];
        private static readonly MatrixFrame[] _shiftPose = new MatrixFrame[2];

        internal static int HeldWeapon(int hand) => _holds[hand];

        // TEST 962: per hand, the hand bone in its target's frame, measured after
        // each solve that reached (Drive sets _solved) - what turns a hand placed
        // by its BONE (the crossbow's stock hold) into the target the arm takes.
        private static readonly bool[] _solved = new bool[2];
        private static readonly bool[] _haveBoneInTarget = new bool[2];
        private static readonly MatrixFrame[] _boneInTarget = new MatrixFrame[2];

        internal static bool TryBoneInTarget(HandRole hand, out MatrixFrame boneInTarget)
        {
            boneInTarget = _boneInTarget[(int)hand];
            return _haveBoneInTarget[(int)hand];
        }

        internal static bool TryHandShift(int controller, out MatrixFrame shift, out MatrixFrame pose)
        {
            shift = _handShift[controller];
            pose = _shiftPose[controller];
            return _hasShift[controller];
        }

        /// <summary>TEST 960: a bone of a hand drawn at <paramref name="shown"/>, back
        /// where it is with the hand at <paramref name="posed"/>. Pure; the math
        /// tests call it.</summary>
        internal static MatrixFrame Unshift(MatrixFrame posed, MatrixFrame shown, MatrixFrame bone)
            => posed.TransformToParent(shown.TransformToLocalNonOrthogonal(bone));

        private static readonly UIntPtr[] _heldSkeleton = new UIntPtr[2];
        private static readonly sbyte[,] _heldBones = new sbyte[2, 6];
        private static readonly MatrixFrame[,] _heldLocal = new MatrixFrame[2, 6];
        private static readonly VrHandSlot[] _heldSlot = new VrHandSlot[2];
        private static readonly bool[] _haveHeld = new bool[2];

        // Paused: which hands the last unpaused tick posed, and the clock that
        // tells a stopped mission from a ticking one.
        private static readonly bool[] _posedLast = new bool[2];
        private static readonly VrBodyFreeze.Pose _enginePose = new VrBodyFreeze.Pose();
        private static Agent _enginePoseAgent;
        private static float _missionTime = -1f;
        private static long _missionTimeMovedAt;
        private static bool _loggedPause;

        /// <summary>Which seam writes the weapons: "predisplay" (default) is the
        /// last hook before the frame is drawn, owned by VrLateWeapon; anything
        /// else leaves it at AfterMissionTick. Config-switchable so the two can
        /// be compared in one session - TEST 216 chose predisplay and the
        /// journal's live cfg carries it.</summary>
        private static readonly string Seam = VrConfig.String("weapon_seam", "predisplay")
            .Trim().ToLowerInvariant();
        private static readonly bool LateSeam = Seam == "predisplay";

        /// <summary>weapon_refresh: rebuild the agent's renderer data at the
        /// pre-display seam. TEST 209: that rebuild is what lands the write -
        /// the weapon read back 0.000 m from the hand, both hands, every sample.</summary>
        private static readonly bool RefreshRenderer = VrConfig.Bool("weapon_refresh", true);

        /// <summary>TEST 662: the finger copies swap in LateWeaponPass, before its
        /// renderer rebuild (VrHandMesh.LateShow); off that seam, at AfterMissionTick.</summary>
        internal static bool ShowsFingersLate => LateSeam && RefreshRenderer;

        private static bool _loggedSeam;

        // Bones written this frame and the entitial frame each was aimed at, held
        // until the entitial frames have been recomputed. Two hands, so two slots.
        private static readonly sbyte[] _pendingBone = new sbyte[2];
        private static readonly MatrixFrame[] _pendingWanted = new MatrixFrame[2];
        private static readonly MatrixFrame[] _pendingWorld = new MatrixFrame[2];
        private static readonly sbyte[] _pendingGripBone = new sbyte[2];
        private static int _pendingCount;

        private static int _alignTick;

        public static void Tick()
        {
            _droveWeapons = false;
            _posed[0] = false;
            _posed[1] = false;

            // The weapon tuner, before anything of ours writes: TEST 229's
            // numpad keys move the LIVE copy, so it has to run while the copy is
            // what the last frame left, not what this frame is about to write.
            VrSkinnedWeapon.TuneTick();

            TickCore();

            // A frame that drove nothing gives the items back - including every
            // early return above, which is the whole point: a copy left behind
            // when a hand stops being driven is worse than the vanilla weapon.
            if (!_droveWeapons)
                VrSkinnedWeapon.Release(Mission.Current?.MainAgent);
        }

        private static void TickCore()
        {
            if (!Enabled || _broken)
                return;

            try
            {
                Agent agent = Mission.Current?.MainAgent;
                if (agent == null || !agent.IsActive() || !VrCameraDriver.HasPose)
                    return;

                MBAgentVisuals visuals = agent.AgentVisuals;
                if (visuals == null)
                    return;

                Skeleton skeleton = visuals.GetSkeleton();
                GameEntity entity = visuals.GetEntity();
                if (skeleton == null || entity == null)
                    return;

                if (NativeMethods.bvr_get_input_state(out BvrInputState input) != (int)BvrStatus.Ok)
                    return;

                BvrInputState physicalInput = input;
                VrGrip.Read(ref input, battle: true);
                DescribeSkeletonOnce(skeleton);

                // PAUSED, LIVE ARMS. The engine stops animating the skeleton while
                // paused, so it still carries our last pose and every pass would
                // stack on it. The engine's own pose from the last ticking frame goes
                // back first; then everything poses as usual - arms, hands and weapons
                // follow the controllers over a body that stays where it was.
                bool paused = Paused();
                bool pausedLive = paused && _enginePose.Fits(skeleton) && ReferenceEquals(_enginePoseAgent, agent);
                if (pausedLive)
                {
                    _enginePose.Restore(skeleton);
                    skeleton.UpdateEntitialFramesFromLocalFrames();
                }

                // TEST 384: the idle hold, before ANYTHING reads the bones - while
                // held, the engine has stopped animating and the skeleton still
                // carries our last pose, so the reference pose goes back first.
                VrBodyFreeze.Idle(agent, entity, skeleton);
                VrBodyFreeze.Cloth(agent, entity);

                // The pose a pause puts back: the animation's, before anything of ours.
                if (!paused && _enginePose.Take(skeleton))
                    _enginePoseAgent = agent;

                // Before anything is written this frame, so it sees the bones as
                // the animation left them. See VrArmSeam for what it is asking.
                VrArmSeam.BeforeWrites(skeleton);
                _pendingCount = 0;

                // THE ROOT'S PLACEMENT, CAPTURED BEFORE IT CAN BE LOST.
                //
                // TEST 206 measured this rather than arguing about it. On a horse
                // the engine places the rider by moving the ROOT bone, and that
                // placement does not live in a local frame:
                //
                //   rebuild with nothing written at all:
                //     root z 1.800 -> 0.915    head bone z 2.449 -> 1.564
                //
                // The root and the head fall by the SAME amount in every sample
                // (0.885, 0.885), and the after-value is the same 0.915 every
                // frame while the before-value breathes with the animation. So it
                // is one rigid translation carried on the root, recomputed per
                // frame by the engine, and UpdateEntitialFramesFromLocalFrames
                // below rebuilds the root from its static local frame and drops
                // the whole rider onto the horse's ground position.
                //
                // Because it is rigid and on the root, putting the root back puts
                // everything back - every other bone composes down from it. The
                // root is parentless, so its local frame IS its entitial frame and
                // the restore is a single write before the rebuild rather than a
                // second rebuild after it.
                //
                // Not gated on being mounted. A no-op on foot, where the two
                // values already agree, and correct anywhere else the engine
                // decides to place the root itself.
                sbyte root = RootBone(skeleton);
                MatrixFrame rootPlaced = root >= 0
                    ? skeleton.SafeGetBoneEntitialFrameWithIndex(root)
                    : MatrixFrame.Identity;

                // The body goes away here rather than in its own tick, because this
                // is where the agent, the visuals and the entity have all already
                // been resolved and checked.
                VrBodyHide.Tick(agent, visuals, entity, skeleton);

                // TEST 328/328b: before any write, so the bones are the ones the
                // engine hung the holsters from.
                VrHolsterView.Learn(agent, visuals, skeleton);

                // MOUNTED IS POSED LIKE ANYTHING ELSE NOW.
                //
                // It was not, for a long time, on the reasoning that posing bones
                // on a rider collapses the body onto the horse's ground position.
                // That much was true and the collapse was real. The half that was
                // missing was WHY, and it mattered, because the two candidates
                // wanted opposite fixes.
                //
                // TEST 206 settled it by measuring both at once:
                //
                //   entity.GetGlobalFrame() vs visuals.GetFrame():  0.000 m apart
                //   rebuild with nothing written:  root z 1.800 -> 0.915
                //                                  head z 2.449 -> 1.564
                //
                // So the conversion into entitial space was never wrong - the two
                // routes are the same frame - and the rebuild really was eating the
                // rider's placement. Root and head fall by an identical 0.885 m,
                // which is what says it is one rigid translation on the root rather
                // than something spread through the pose.
                //
                // RestoreRoot above puts that translation back, so there is nothing
                // left for a mounted special case to do. The probe stays behind
                // mounted_probe for whenever this needs measuring again.
                if (agent.HasMount)
                {
                    // Runs whether or not the posing does. The whole point of TEST
                    // 206 is to measure a rider this mod is NOT touching, so the
                    // probe has to sit on the near side of the early return.
                    MountedProbe(agent, visuals, entity, skeleton, input);

                    if (!PoseWhileMounted)
                    {
                        MountedOnce();
                        return;
                    }
                }

                if (!VrHandSlots.Resolve(agent, skeleton, out VrHandSlot main, out VrHandSlot off))
                    return;

                // TEST 351: the engine's own finger0, before anything is written.
                VrFingers.BeforeWrites(skeleton, main, off);

                // TEST 512: at a machine, the animated hands are its handles.
                VrSiege.Learn(agent, entity, skeleton, main, off);
                VrHelm.Learn(entity, skeleton, main, off);   // TEST 1641: the game's own tiller grip

                MatrixFrame agentGlobal = entity.GetGlobalFrame();

                // PAUSED WITHOUT AN ENGINE POSE TO PUT BACK: HOLD THE LAST POSE.
                // (With one, pausedLive above, the pose runs as usual.)
                //
                // AfterMissionTick runs every frame, paused or not, but the engine
                // stops animating the skeleton while paused - so every pass below
                // stacks this frame's correction on its own last output, and the
                // arms "explode into weird artifacts" until the game ticks again
                // (user, 2026-10-02; the arm solve's own stretch guard names the
                // same thing). Nothing is written: the bones keep the last pose
                // the game drew, and the weapons are kept on it.
                if (paused && !pausedLive)
                {
                    _posed[0] = _posedLast[0];
                    _posed[1] = _posedLast[1];
                    DriveWeapons(agent, visuals, skeleton, agentGlobal, main, off);
                    PlaceHeldAmmo(skeleton, agentGlobal, main, off);
                    return;
                }

                // TEST 290. The arm rules use the entity's axes; the hand targets
                // come through the view's anchor. On a horse those may face apart,
                // which would read as twisted elbows. Measured, every ~5 s.
                if (agent.HasMount && ++_mountYawTick >= 450)
                {
                    _mountYawTick = 0;
                    Vec3 ef = agentGlobal.rotation.f, af = VrCameraDriver.Anchor.rotation.f;
                    float yaw = (float)(Math.Atan2(ef.x * af.y - ef.y * af.x, ef.x * af.x + ef.y * af.y)
                                        * 180.0 / Math.PI);
                    VrLog.Info(string.Format(
                        "TEST 290 mounted: the view's anchor is turned {0:F0} deg from the rider's "
                        + "entity (the arm rules' frame); pitch f.z entity {1:F2} anchor {2:F2}.",
                        yaw, ef.z / Math.Max(1e-4f, ef.Length), af.z / Math.Max(1e-4f, af.Length)));
                }

                // TEST 252: nothing of the body plays the attack animation.
                // Snapshots the whole skeleton when the attack action appears and
                // holds it there until it ends; the arms, hands and chest are
                // written after this by the poses that are the player's own, so
                // they stay theirs. See VrBodyFreeze.
                //
                // TEST 266: NOW ALSO WHEN THE BODY IS DRAWN. This used to run only
                // while the body was hidden, on the reasoning that a visible body
                // would keep travelling with the agent (the attack step, every
                // footfall) while a camera that was NOT held would visibly
                // separate from it - true when this was written, because the
                // camera's own hold (VrCameraDriver) was ALSO restricted to a
                // hidden body at the time (TEST 259). TEST 266 lifted that
                // restriction on the camera side FIRST, on the belief that the
                // skeleton freeze already covered a visible body - a session log
                // (TEST 262/263) proved that false: with the body visible, this
                // line's own VrBodyHide.Hiding gate meant VrBodyFreeze.Apply was
                // never even called, so the camera held still while the real
                // skeleton kept animating underneath it - worse than before, not
                // better. Both sides now agree: melee_freeze_body freezes the
                // whole skeleton and the camera's own hold covers it, visible or
                // not. The cost (VrBodyFreeze's own header: the legs stop cycling
                // for the length of an attack, so a full-body player's crouch and
                // lean briefly hold too) is the same trade melee_freeze_body has
                // always made; it simply used to only be paid with a hidden body.
                //
                // STILL NOT WHEN ONLY THE LEGS ANIMATE. That mode already holds
                // everything above the legs, so the freeze has nothing left to
                // hide - and it would freeze the legs, the one thing meant to move.
                bool frozen = !VrBodyIk.HoldsUpperBody && VrBodyFreeze.Apply(agent, skeleton);

                // TEST 234's chest pin, RESTORED (TEST 250).
                //
                // It was dropped from this method when VrWeaponHands was recovered
                // from a decompile (commit cf1c4a7), so body_pin = 1 has been
                // doing nothing since: the chest and shoulders have been following
                // every animation - the walk's rock, and the lean of an attack
                // that the player is not watching. It goes where its own header
                // says it goes: before the arm solve, with the entitial frames
                // rebuilt behind it, because the solve reads the shoulder from
                // those frames. See VrUpperBody.
                bool pinned = VrUpperBody.Pin(visuals, skeleton);

                // TEST 253: the full body. It runs after the freeze and the pin -
                // so it has the last word on the bones it owns - and before the
                // rebuild, because the arm solve below reads the shoulder from the
                // rebuilt entitial frames. It moves the root itself (the pelvis is
                // the root), so what the restore puts back is OUR pelvis, offset
                // and all, not the animation's.
                MatrixFrame rootWanted = rootPlaced;

                // TEST 295c: with a shield up, the upright pelvis instead of the
                // stance's turned and pushed one. On foot only, so the rider's
                // root lift (TEST 206) never meets it.
                if (pinned && VrUpperBody.HasUprightRoot)
                    rootWanted = VrUpperBody.UprightRoot;

                bool body = VrBodyIk.Apply(visuals, skeleton, frozen, ref rootWanted, physicalInput);

                if (frozen || pinned || body)
                {
                    if (RestoreRoot && root >= 0)
                        skeleton.SetBoneLocalFrame(root, rootWanted);

                    skeleton.UpdateEntitialFramesFromLocalFrames();
                }

                // TEST 295: the head's move from standing the chest upright, for
                // the camera's next frame.
                VrUpperBody.MeasureHeadShift(skeleton, agentGlobal);

                // The automatic pass is started HERE rather than on a timer, on the
                // first frame there is actually something to watch. Begun any
                // earlier it would spend its whole window looking at a loading
                // screen and then honestly report that it saw nothing.
                if (VrHandCalibration.WantsAuto && Tracking(input, main, off))
                    VrHandCalibration.StartAuto(persist: false, onlyMissing: true);

                // Each hand is either being WATCHED or being POSED, never both.
                //
                // A hand that is sampling is deliberately left on its animation, so
                // that what gets read back is the animation's own orientation - the
                // one the weapon mesh is bound to, and therefore correct by
                // construction. A hand that is posed follows its controller.
                //
                // Per hand rather than all-or-nothing: a calibrated hand keeps
                // tracking while the other one samples, which is what makes a
                // mission-start pass on one hand invisible instead of a two-second
                // freeze of both.
                // Resolve the load before either hand requests its weighted target.
                VrWeight.BeginTick(agent, main, off);
                SendPrediction();

                // TEST 304: the off-hand trigger takes hold of a two-handed weapon
                // or lets go, before either hand is driven.
                VrTwoHand.Tick(agent, input, main, off, skeleton);

                // TEST 960: which weapon each hand holds, for its held-hand pose.
                VrFingers.Classify(main, off, out VrFingers.Grip mainGrip, out VrFingers.Grip offGrip,
                                   out bool offCarries, out bool twoHand);
                _holds[0] = VrFingers.Holds(mainGrip) ? 0 : -1;
                _holds[1] = !VrFingers.Holds(offGrip) ? -1 : offCarries || twoHand ? 0 : 1;

                bool posed = Drive(agent, visuals, input, skeleton, agentGlobal, main);
                posed |= Drive(agent, visuals, input, skeleton, agentGlobal, off);

                _posedLast[0] = _posed[0];
                _posedLast[1] = _posed[1];

                if (!posed)
                    return;

                // Put the engine's own root placement back first, so the rebuild
                // composes every bone down from where the rider actually is
                // instead of from the root's static rest height. See the capture
                // above and TEST 206.
                //
                // rootWanted, not rootPlaced: the arms were solved against it, and
                // putting the animation's root back here moved the whole body out
                // from under them (TEST 295c's upright pelvis; the body IK's pelvis
                // too). It IS rootPlaced whenever nothing overrides it.
                if (RestoreRoot && root >= 0)
                    skeleton.SetBoneLocalFrame(root, rootWanted);

                // Once, after both hands are set. The entitial frames are what the
                // renderer and the attached meshes read, and recomputing them per
                // hand would do the same walk down the skeleton twice.
                skeleton.UpdateEntitialFramesFromLocalFrames();

                // Only now do the entitial frames reflect this frame's writes, so
                // this is the one point where "did it land" is a real question.
                for (int i = 0; i < _pendingCount; i++)
                    VrArmSeam.AfterWrite(skeleton, _pendingBone[i], _pendingWanted[i]);

                for (int i = 0; i < 2; i++)
                {
                    VrHandSlot slot = i == 0 ? main : off;
                    BvrHandState hand = slot.Controller == VrHand.Left ? input.Left : input.Right;
                    if (!slot.Valid || !_posed[(int)slot.Role] || hand.IsActive == 0)
                        continue;
                    VrArmBones.TryChainForHand(agent, visuals, skeleton, slot.Bone, out VrArmChain heldChain);
                    RememberPose(skeleton, slot, heldChain);
                }

                // The weapons, now that the bones are this frame's: TEST 228's
                // own entity is placed from the hand bone, and a hand that was
                // not posed this tick has its item given back.
                DriveWeapons(agent, visuals, skeleton, agentGlobal, main, off);
                PlaceHeldAmmo(skeleton, agentGlobal, main, off);

                // TEST 480: finger0 only now - the weapons above were placed from
                // the animation's finger0, so no grip or tuned pose moves.
                VrFingers.AfterWeapons(skeleton, physicalInput, main, off);
                VrHandMesh.Tick(entity, skeleton, main, off);
                VrWorldCollide.Learn(agent, skeleton, agentGlobal, main, off);

                TraceAlignment(agent, skeleton, agentGlobal);
                VrBodyIk.ProbeFit(agent, visuals, skeleton);
                VrBodyIk.ProbeJitter(agent, visuals, skeleton);
                VrBodyHide.ProbeShoulders(agent, visuals, skeleton);   // TEST 825

                if (!_loggedDriving)
                {
                    _loggedDriving = true;
                    VrLog.Info(VrBodyHide.Enabled
                        ? "Hands are following the controllers, turned the way the animation "
                          + "holds them. The body is hidden, so what you see is the weapon and "
                          + "the shield alone - no arms to disagree with them. Press the "
                          + "calibration key to adjust a hand by eye."
                        : "Hands are following the controllers, turned the way the animation "
                          + "holds them and positioned where the controllers are. The ARMS will "
                          + "look wrong - only the hand bones are posed, so the forearms point "
                          + "wherever the animation left them. hide_body = 1 removes the "
                          + "argument entirely.");
                }
            }
            catch (Exception ex)
            {
                _broken = true;
                VrLog.Error("Hand posing failed; the arms go back to the game's own animation. "
                            + "Nothing else is affected.", ex);
            }
        }


        /// <summary>
        /// The skeleton's root: the one bone with no parent.
        ///
        /// Searched rather than assumed to be index 0. It always is in practice,
        /// but the whole restore hangs on this bone being parentless - that is what
        /// makes its local frame equal its entitial frame and the restore a single
        /// write - so it is worth establishing rather than hoping. A skeleton with
        /// no parentless bone returns -1 and the restore simply does not run.
        ///
        /// Cached per mission; a skeleton's hierarchy does not change under us, and
        /// this would otherwise walk the bone table every frame.
        /// </summary>
        private static sbyte RootBone(Skeleton skeleton)
        {
            if (_haveRoot)
                return _root;

            _haveRoot = true;
            _root = -1;

            int count = skeleton.GetBoneCount();
            for (sbyte i = 0; i < count && i >= 0; i++)
            {
                if (skeleton.GetParentBoneIndex(i) < 0)
                {
                    _root = i;
                    break;
                }
            }

            if (_root < 0)
                VrLog.Warn("No parentless bone in the player skeleton, so the engine's root "
                           + "placement cannot be restored. A rider will sit on the horse's "
                           + "ground position while the camera stays correct.");

            return _root;
        }
        /// <summary>The game is paused: the engine's own flag, or the mission
        /// clock standing still for a quarter second (a pause the flag does not
        /// see; one frame without a mission tick is not a pause).</summary>
        internal static bool Paused()
        {
            Mission mission = Mission.Current;
            if (mission == null)
                return false;

            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            float time = mission.CurrentTime;
            if (time != _missionTime)
            {
                _missionTime = time;
                _missionTimeMovedAt = now;
            }

            bool paused = MBCommon.IsPaused || VrPausedFrame.Idle
                          || now - _missionTimeMovedAt > System.Diagnostics.Stopwatch.Frequency / 4;

            if (paused && !_loggedPause)
            {
                _loggedPause = true;
                VrLog.Info("Paused: the arms hold their last pose (" + (MBCommon.IsPaused
                    ? "the engine's pause flag" : "the mission clock stopped") + "). Solving on a "
                    + "skeleton the game no longer animates stacks every frame on the last and "
                    + "shreds the arms.");
            }

            return paused;
        }

        /// <summary>Said once per mission, so "the arms stopped following me on the
        /// horse" is a decision in the log rather than a mystery.</summary>
        private static void MountedOnce()
        {
            if (_loggedMounted)
                return;

            _loggedMounted = true;
            VrLog.Info("Mounted: hands and arms are left to the game's own animation, because "
                       + "motion_hands_mounted is off. It no longer needs to be - TEST 206 found "
                       + "the engine's root-bone placement was what the entitial rebuild was "
                       + "throwing away, and root_lift_restore puts it back.");
        }

        /// <summary>
        /// TEST 206: what is actually different about a rider.
        ///
        /// Three questions, one sample, and the answers want opposite fixes - which
        /// is the whole reason this is measured rather than reasoned about.
        ///
        /// 1. DO THE TWO ROUTES INTO WORLD SPACE AGREE? The hands convert their
        ///    target through entity.GetGlobalFrame(). The engine's own first-person
        ///    camera - the one that is already mount-correct - composes the head
        ///    bone through AgentVisuals.GetFrame() instead. If those two frames
        ///    differ for a rider, every mounted hand target is wrong by the gap and
        ///    the arm solve drags the shoulder after it. That is a one-line fix in
        ///    Drive and it has nothing to do with the rebuild.
        ///
        /// 2. DOES THE REBUILD ALONE DROP THE BODY? UpdateEntitialFramesFromLocalFrames
        ///    is called here with NOTHING written, which is the experiment the guard
        ///    above was built on but never ran. If the root's entitial frame comes
        ///    back lower than it went in, the saddle lift does not live in a local
        ///    frame and has to be put back by hand. If it comes back unchanged, that
        ///    entire theory is dead and the guard was costing us the mounted arms
        ///    for nothing.
        ///
        /// 3. IS THE HAND'S WORLD POSE ALREADY RIGHT? The anchor and a controller
        ///    are printed too. They come through VrCameraDriver, which is the same
        ///    path the eyes use, so they should already be in the saddle - and if
        ///    they are, the fault is entirely in the conversion below them.
        ///
        /// The rebuild is a real call and this really does touch the skeleton, so it
        /// is behind mounted_probe and off by default. It writes no bone of its own:
        /// rebuilding from the local frames the animation just set is what the
        /// engine is about to do anyway.
        /// </summary>
        private static void MountedProbe(Agent agent, MBAgentVisuals visuals, GameEntity entity,
                                         Skeleton skeleton, BvrInputState input)
        {
            if (!Probe)
                return;

            if (++_probeTick < 90)
                return;
            _probeTick = 0;

            try
            {
                Vec3 entityOrigin = entity.GetGlobalFrame().origin;
                Vec3 visualsOrigin = visuals.GetFrame().origin;
                Vec3 gap = visualsOrigin - entityOrigin;

                Agent mount = agent.MountAgent;
                float mountZ = mount != null ? mount.Position.z : float.NaN;

                // The head bone rather than a hand: it is the bone the engine's own
                // camera is built from, so a collapse shows up there at full size,
                // and it exists on every monster that can ride.
                sbyte head = agent.Monster != null ? agent.Monster.HeadLookDirectionBoneIndex : (sbyte)-1;

                sbyte root = RootBone(skeleton);
                MatrixFrame rootBefore = root >= 0
                    ? skeleton.SafeGetBoneEntitialFrameWithIndex(root)
                    : MatrixFrame.Identity;
                MatrixFrame headBefore = head >= 0
                    ? skeleton.SafeGetBoneEntitialFrameWithIndex(head)
                    : MatrixFrame.Identity;

                // ---- the experiment ------------------------------------------------
                skeleton.UpdateEntitialFramesFromLocalFrames();

                MatrixFrame rootAfter = root >= 0
                    ? skeleton.SafeGetBoneEntitialFrameWithIndex(root)
                    : MatrixFrame.Identity;
                MatrixFrame headAfter = head >= 0
                    ? skeleton.SafeGetBoneEntitialFrameWithIndex(head)
                    : MatrixFrame.Identity;

                // Put it back before anyone else reads the skeleton. The rebuild
                // above is a real one, and with the posing on, the arm solve reads
                // the shoulder a few lines later - against a body this probe had
                // just dropped, for one frame in ninety. Restoring here is what
                // lets the probe claim it leaves nothing behind.
                if (root >= 0)
                {
                    skeleton.SetBoneLocalFrame(root, rootBefore);
                    skeleton.UpdateEntitialFramesFromLocalFrames();
                }

                VrLog.Info(string.Format(
                    "TEST 206 mounted: agent z {0:F3}, mount z {1:F3}. "
                    + "entity.GetGlobalFrame ({2}), visuals.GetFrame ({3}), they differ by "
                    + "{4:F3} m ({5:F3} m of it height) - if that is the saddle height the "
                    + "hands are converting through the wrong frame. "
                    + "Rebuild with nothing written: root z {6:F3} -> {7:F3}, head bone z "
                    + "{8:F3} -> {9:F3} - if those move, the lift is not in the local frames. "
                    + "Anchor z {10:F3}, right controller z {11:F3} in world.",
                    agent.Position.z, mountZ,
                    F(entityOrigin), F(visualsOrigin),
                    gap.Length, gap.z,
                    rootBefore.origin.z, rootAfter.origin.z,
                    headBefore.origin.z, headAfter.origin.z,
                    VrCameraDriver.Anchor.origin.z,
                    input.Right.IsActive != 0
                        ? VrCameraDriver.StageToHand(input.Right.GripOrientation,
                                                     input.Right.GripPosition).origin.z
                        : float.NaN));
            }
            catch (Exception ex)
            {
                // A probe must never be the thing that takes a mission down.
                VrLog.Error("TEST 206: the mounted probe failed; nothing else is affected.", ex);
            }
        }

        private static string F(Vec3 v)
        {
            return v.x.ToString("0.00") + "," + v.y.ToString("0.00") + "," + v.z.ToString("0.00");
        }

        /// <summary>Whether every hand we intend to drive has a controller tracking
        /// it. The precondition for starting an automatic pass: one that begins
        /// with a controller asleep spends its window half blind.</summary>
        private static bool Tracking(BvrInputState input, VrHandSlot main, VrHandSlot off)
        {
            if (main.Valid && !TryController(input, main, out _))
                return false;

            if (off.Valid && !TryController(input, off, out _))
                return false;

            return main.Valid || off.Valid;
        }

        /// <summary>
        /// Watches or poses one hand, whichever it is owed. Returns whether it
        /// wrote a bone, so the caller knows whether the entitial frames need
        /// recomputing.
        /// </summary>
        private static bool Drive(Agent agent, MBAgentVisuals visuals, BvrInputState input,
                                  Skeleton skeleton, MatrixFrame agentGlobal, VrHandSlot slot)
        {
            if (!slot.Valid)
                return false;
            HandRole calib = VrHandSlots.Side(slot.Role);
            if (!TryController(input, slot, out MatrixFrame world))
                return !VrHandCalibration.SamplingFor(calib) && HoldPose(skeleton, slot);

            if (VrHandCalibration.SamplingFor(calib))
            {
                // Left on its animation on purpose - that is the thing being
                // measured. One frame of the hand where the game put it is not
                // something anyone can see; two seconds of it is the price of a
                // calibration that does not disagree with itself.
                MatrixFrame animated = agentGlobal.TransformToParent(
                    skeleton.SafeGetBoneEntitialFrameWithIndex(slot.Bone));

                VrHandCalibration.Observe(calib, world, animated);

                // The same window is the only chance to measure where the weapon
                // sits relative to the bone: after this the weapon's frame is ours
                // and reading it back would return our own writing.
                ObserveBinding(agent, slot, animated);
                return false;
            }

            // Nothing captured and nothing saved: leave the arm on its animation.
            // Posing through a default grip would snap the hand to the controller
            // with an arbitrary rotation, which looks like a bug and is one - the
            // grip is not "no rotation", it is "not yet known".
            if (!VrHandCalibration.TryGrip(calib, out MatrixFrame grip))
                return false;

            // THE MESH BINDING, MEASURED HERE RATHER THAN IN THE CALIBRATION WINDOW.
            //
            // It used to be taken only while a hand was being SAMPLED, which meant
            // it was never taken at all for anyone with a calibration already
            // saved - and the log showed exactly that shape of failure:
            //
            //   Grip calibration loaded for the Main hand
            //   ...no "Weapon entity write" line, ever
            //
            // A saved calibration means no sampling window, no binding, and
            // VrWeaponEntity.Drive returning early on every single frame. The
            // weapon was never written once.
            //
            // The window was never the point. What the binding needs is a frame
            // where the bone and the weapon are both still the ANIMATION's, and
            // every frame before our first write is such a frame - we do not write
            // the weapon until we have the binding, so this cannot read back its
            // own output.
            if (!VrWeaponEntity.HasBinding(slot.Role))
            {
                MatrixFrame animatedBone = agentGlobal.TransformToParent(
                    skeleton.SafeGetBoneEntitialFrameWithIndex(slot.Bone));

                ObserveBinding(agent, slot, animatedBone);
            }

            VrBow.LockController(slot.Controller, ref world);     // TEST 1250: drawing, the hand's turn is locked
            MatrixFrame controller = world;
            world = Calibrated(world, grip, slot.Role);

            // TEST 1240: a held arrow's old controller spot, in the hand bone's frame -
            // through the grip calibration only. Not via `world`: its body offset
            // (grip_adjust_*) is in the BODY's axes, so it turned against the hand and
            // slid the arrow a few cm along the fist as the hand rotated (1240b).
            BvrHandState pad = slot.Controller == VrHand.Left ? input.Left : input.Right;
            _ammoInHand[(int)slot.Controller] = grip.TransformToLocalNonOrthogonal(
                VrAmmoPose.DefaultInGrip(controller, VrCameraDriver.StageToHand(pad.AimOrientation, pad.AimPosition)));
            VrWeight.Follow(slot.Role, ref world);

            // Keep the grab pose and both fists on the same weighted weapon frame.
            if (slot.Role == HandRole.Main)
                VrTwoHand.AdjustMain(ref world);
            else
                VrTwoHand.AdjustOff(ref world, controller);

            // Interaction constraints follow weight; they define where a held object stops the hand.
            VrCrossbow.AdjustHand(slot.Role, ref world);
            VrBow.AdjustHand(slot.Controller, ref world);
            VrHelm.AdjustHand(slot.Controller, ref world, controller);
            VrLadder.AdjustHand(slot.Controller, ref world);
            VrNet.AdjustHand(slot.Controller, ref world);
            VrSiege.AdjustHand(slot.Controller, ref world);
            bool moved = VrCollide.Resolve(slot.Role, ref world);
            // TEST 831/832: the world is solid - last, so nothing drawn is ever inside it.
            moved |= VrWorldCollide.Resolve(slot, ref world);
            if (moved && slot.Role == HandRole.Main)
                VrTwoHand.Redrawn(world);
            VrCollide.Settle(slot.Role, world);

            // TEST 960: the held-hand pose turns the hand drawn on the weapon, last,
            // so nothing physical sees it; DriveOneWeapon takes it back off the
            // bones it places the weapon from.
            int side = (int)slot.Role;
            MatrixFrame weaponWorld = world;
            _shifted[side] = false;
            MatrixFrame handPose = MatrixFrame.Identity;
            if ((_holds[side] >= 0 && VrSkinnedWeapon.TryHandPose(slot.Role, (HandRole)_holds[side], out handPose))
                || VrAmmoPose.TryHandPose(slot.Controller, out handPose))     // TEST 1240: holding an arrow or bolt
            {
                world = world.TransformToParent(handPose);
                _shifted[side] = true;
                _shiftPose[(int)slot.Controller] = handPose;
            }

            // world -> agent entity. Entitial space is where the arm is solved, and
            // it is also the space SetBoneLocalFrame's parent walk starts from.
            //
            // NonOrthogonal, deliberately, and this one cost a measured 28 cm.
            //
            // MatrixFrame.TransformToLocal multiplies by the TRANSPOSE, which is the
            // inverse only when the rotation is orthonormal. An agent entity's frame
            // carries the agent's SCALE, so the plain call is wrong by a factor of
            // scale squared on the distance from the agent's origin - and since the
            // hand is over a metre above that origin, a scale of 1.1 put it 28 cm
            // too high. Measured in the log as a steady miss of (-0.13, 0.01, 0.28)
            // m, the same sign on BOTH hands, which is what said it was here and not
            // in the arm chain: a bone error would mirror between left and right.
            //
            // It hid for so long because the old one-bone path then applied the same
            // transpose a second time, on the way down to the parent bone, and the
            // two errors partly cancelled. Drawing the arm is what took the cancel
            // away.
            MatrixFrame inAgent = agentGlobal.TransformToLocalNonOrthogonal(world);
            VrWorldCollide.AgentFrame = agentGlobal;   // TEST 858: the arm solve's space, for its world check

            // And the rotation comes back carrying 1/scale, which is an artifact
            // rather than anything real.
            //
            // A controller's orientation is a pure rotation, and in the entity's
            // frame it should still be one. But the inverse above has scale
            // 1/1.0615 for this agent, so the product with an orthonormal world
            // rotation lands at 0.942 - a 6 percent shrink written into the hand
            // bone every frame, which then propagates down the parent-local
            // conversions as a position error. This skeleton's entity-space frames
            // are unit scale (the shoulder rest sits at z = 1.414 and the entity
            // transform applies the 1.0615), so the scale does not belong here at
            // all and the honest thing is to drop it.
            inAgent.rotation.Orthonormalize();

            // The arm first, because it writes the hand itself - with the wrist
            // pinned to the target, which is the same thing the plain write below
            // does, reached through a solved shoulder and elbow instead of leaving
            // them wherever the animation had them. If it declines, nothing has
            // been written and the original one-bone path runs unchanged.
            // TEST 290: with a bow out, the string arm and the bow arm take the
            // archer's elbows. VrBow's StringController is null otherwise.
            VrHand? stringCtl = VrBow.StringController;
            ArmRole role = stringCtl == null ? ArmRole.None
                         : slot.Controller == stringCtl.Value ? ArmRole.String : ArmRole.Bow;

            VrArmChain chain;
            bool solved = VrArmBones.TryChainForHand(agent, visuals, skeleton, slot.Bone, out chain)
                          && VrArmIk.Solve(skeleton, chain, inAgent, role);

            if (!solved)
            {
                if (chain.Valid)
                    inAgent = VrArmIk.WristTarget(inAgent, chain);

                // Same correction as above: a bone frame carries scale too, so the
                // transpose is not its inverse.
                MatrixFrame parentFrame = skeleton.SafeGetBoneEntitialFrameWithIndex(slot.Parent);
                MatrixFrame local = parentFrame.TransformToLocalNonOrthogonal(inAgent);

                skeleton.SetBoneLocalFrame(slot.Bone, local);
            }

            // Remembered, not checked here: the entitial frames are still last
            // frame's until UpdateEntitialFramesFromLocalFrames runs, so reading
            // the bone back at this point would measure nothing.
            if (_pendingCount < _pendingBone.Length)
            {
                _pendingBone[_pendingCount] = slot.Bone;
                _pendingWanted[_pendingCount] = solved ? VrArmIk.WristTarget(inAgent, chain) : inAgent;
                _pendingWorld[_pendingCount] = world;

                // The bone that is supposed to end up ON the controller. Once the
                // wrist is set back by the grip offset that is the ITEM bone, not
                // the hand - measuring the hand against the controller would now
                // report the offset itself as an error.
                _pendingGripBone[_pendingCount] =
                    (chain.Valid && chain.Item >= 0) ? chain.Item : slot.Bone;

                _pendingCount++;
            }

            // The thing the player can actually see is placed in DriveWeapons,
            // after the entitial rebuild - the hand bone the copy is taken from
            // only reads this frame's pose once that has run. All that happens
            // here is remembering the hand as posed, and the frame the entity
            // drive would use if the skinning declines.
            _posed[side] = true;
            _posedWorld[side] = weaponWorld;
            _shownWorld[side] = world;
            _solved[side] = true;
            return true;
        }

        internal static void RememberPose(Skeleton skeleton, VrHandSlot slot, VrArmChain chain)
        {
            int side = (int)slot.Role;
            _heldBones[side, 0] = chain.Valid ? chain.Clavicle : (sbyte)-1;
            _heldBones[side, 1] = chain.Valid ? chain.Upper : (sbyte)-1;
            _heldBones[side, 2] = chain.Valid ? chain.UpperTwist : (sbyte)-1;
            _heldBones[side, 3] = chain.Valid ? chain.Fore : (sbyte)-1;
            _heldBones[side, 4] = chain.Valid ? chain.ForeTwist : (sbyte)-1;
            _heldBones[side, 5] = slot.Bone;
            for (int i = 0; i < 6; i++)
            {
                sbyte bone = _heldBones[side, i];
                if (bone < 0) continue;
                sbyte parent = skeleton.GetParentBoneIndex(bone);
                MatrixFrame frame = skeleton.SafeGetBoneEntitialFrameWithIndex(bone);
                _heldLocal[side, i] = parent < 0 ? frame
                    : skeleton.SafeGetBoneEntitialFrameWithIndex(parent).TransformToLocalNonOrthogonal(frame);
                _heldLocal[side, i].rotation.Orthonormalize();
            }
            _heldSkeleton[side] = skeleton.Pointer;
            _heldSlot[side] = slot;
            _haveHeld[side] = true;
        }

        internal static bool HoldPose(Skeleton skeleton, VrHandSlot slot)
        {
            int side = (int)slot.Role;
            if (!_haveHeld[side] || _heldSkeleton[side] != skeleton.Pointer
                || _heldSlot[side].Bone != slot.Bone || _heldSlot[side].Controller != slot.Controller)
                return false;
            // Reapply the last solved joints; returning to animation or re-solving inferred tracking can flip the arm.
            for (int i = 0; i < 6; i++)
                if (_heldBones[side, i] >= 0)
                    skeleton.SetBoneLocalFrame(_heldBones[side, i], _heldLocal[side, i]);
            _posed[side] = true;
            return true;
        }

        /// <summary>
        /// Where the hand actually ended up, against where the controller is.
        ///
        /// WHY THIS IS TWO SEPARATE NUMBERS AND NOT ONE
        ///
        /// "The hand is in the wrong place" has two completely different causes and
        /// they need different fixes, so reporting a single error would just start
        /// an argument:
        ///
        ///   MISS is the bone against the target it was given. The arm solve pins
        ///   the wrist to the target, so this should be a fraction of a millimetre.
        ///   If it is not, the IK is at fault and no amount of calibration helps.
        ///
        ///   HEIGHT is the target against the player's own head, in the character's
        ///   frame. The hand is placed relative to the character's eye by however
        ///   far the controller is below the player's eye, so if the character's
        ///   eye anchor and the rendered view disagree vertically, the hands are
        ///   offset by exactly that much and the bones are innocent.
        ///
        /// The second one also distinguishes a CONSTANT offset from a SCALING
        /// error: reach out and back while watching it. Constant means the anchor
        /// is off and grip_offset_z corrects it exactly. Growing with reach means
        /// hand_scale or the eye height is wrong and an offset would only be right
        /// at one distance.
        /// </summary>
        private static void TraceAlignment(Agent agent, Skeleton skeleton, MatrixFrame agentGlobal)
        {
            if (!VrArmIk.Debug || _pendingCount == 0)
                return;

            if (++_alignTick < 90)
                return;
            _alignTick = 0;

            try
            {
                // Body axes, so "up" means up to the character rather than to the
                // world: the same frame the grip sliders are in.
                Mat3 body = VrCameraDriver.Anchor.rotation;

                for (int i = 0; i < _pendingCount; i++)
                {
                    MatrixFrame landed = agentGlobal.TransformToParent(
                        skeleton.SafeGetBoneEntitialFrameWithIndex(_pendingGripBone[i]));

                    Vec3 miss = body.TransformToLocal(landed.origin - _pendingWorld[i].origin);

                    Vec3 fromHead = body.TransformToLocal(
                        _pendingWorld[i].origin - VrCameraDriver.HeadFrame.origin);

                    VrLog.Info(string.Format(
                        "Arm align [{0}]: bone misses its target by ({1:F3}, {2:F3}, {3:F3}) m in "
                        + "body axes (right, forward, up) - this should be ~0. Controller sits "
                        + "({4:F3}, {5:F3}, {6:F3}) m from the rendered head. Agent eye {7:F3}, "
                        + "anchor {8:F3}, head {9:F3} in world z.",
                        _pendingBone[i], miss.x, miss.y, miss.z,
                        fromHead.x, fromHead.y, fromHead.z,
                        agent.GetEyeGlobalPosition().z,
                        VrCameraDriver.Anchor.origin.z,
                        VrCameraDriver.HeadFrame.origin.z));
                }
            }
            catch (Exception)
            {
                // Diagnostics only; never take the hands down for a log line.
            }
        }

        /// <summary>Measures where this hand's weapon sits relative to its bone,
        /// during the one window the animation still owns both.</summary>
        private static void ObserveBinding(Agent agent, VrHandSlot slot, MatrixFrame boneWorld)
        {
            if (slot.Equipment == EquipmentIndex.None)
                return;

            WeakGameEntity weapon = agent.SafeGetWeaponEntityFromEquipmentSlot(slot.Equipment);
            if (!weapon.IsValid)
                return;

            VrWeaponEntity.Observe(slot.Role, boneWorld, weapon.GetGlobalFrame());
        }

        /// <summary>
        /// The controller pose for a slot, in world space.
        ///
        /// Routed through the SAME anchor the eyes use. Any other route and the
        /// hands sit at an angle to the view that changes as you turn.
        /// </summary>
        /// <summary>The controller times the calibrated grip, plus the slider
        /// offset in the BODY's frame rather than the controller's - applied
        /// through the anchor's rotation, which is the character's heading, so
        /// "up" is up and "forward" is the way they are facing however the
        /// controller is held. That is what makes a slider labelled Z mean
        /// anything - see VrHandCalibration.BodyOffset.</summary>
        private static MatrixFrame Calibrated(MatrixFrame controller, MatrixFrame grip, HandRole role)
        {
            MatrixFrame world = controller.TransformToParent(grip);

            Vec3 bodyOffset = VrHandCalibration.BodyOffset(VrHandSlots.Side(role));
            if (bodyOffset.LengthSquared > 1e-8f)
                world.origin += VrCameraDriver.Anchor.rotation.TransformToParent(bodyOffset);

            return world;
        }

        /// <summary>TEST 452: "circles with the hand jump, it feels like it skips",
        /// body IK on or off. The controllers were synced on the render thread at
        /// present and read here from whichever buffer it wrote last; the threads
        /// run in parallel, so a game frame could get the last one's sample again
        /// and the next jump two. Now located once per game frame on this thread.
        /// hand_latch = 0 goes back; zero lead requests the controller's current
        /// pose rather than predicting a flick beyond the real hand.</summary>
        /// <summary>TEST 827: "at low fps a flick overshoots". The runtime's display
        /// prediction extrapolates each controller over the whole frame latency;
        /// a hand holding something is capped at hand_predict_ms past now, a bare
        /// hand at hand_predict_bare_ms (below 0 = the full prediction, as before).</summary>
        private static void SendPrediction()
        {
            bool mainHolds = VrWeight.Holds(HandRole.Main), offHolds = VrWeight.Holds(HandRole.Off);
            bool leftHolds = VrHandSlots.MainController == VrHand.Left ? mainHolds : offHolds;
            bool rightHolds = VrHandSlots.MainController == VrHand.Right ? mainHolds : offHolds;
            NativeMethods.bvr_set_hand_predict(leftHolds ? PredictHeldMs : PredictBareMs,
                                               rightHolds ? PredictHeldMs : PredictBareMs);
        }

        private static readonly float PredictHeldMs = VrConfig.Float("hand_predict_ms", 10f);
        private static readonly float PredictBareMs = VrConfig.Float("hand_predict_bare_ms", -1f);

        internal static void LatchInput()
        {
            if (HandLatch)
                NativeMethods.bvr_latch_input(0f);
        }

        private static readonly bool HandLatch = VrConfig.Bool("hand_latch", true);

        /// <summary>TEST 318: where this controller's hand is drawn - the calibrated
        /// palm the arm is driven to - for the body zones (holsters, the quiver).
        /// The raw grip pose sits wherever each runtime puts it; the per-controller
        /// grip calibration is what puts the hand in the same place on every
        /// headset, so a zone measured from the raw pose moved with the headset.
        /// The raw pose while the hand has no grip yet.</summary>
        internal static Vec3 HandPoint(VrHand controller, BvrHandState state)
        {
            MatrixFrame world = VrCameraDriver.StageToHand(state.GripOrientation, state.GripPosition);
            HandRole role = controller == VrHandSlots.MainController ? HandRole.Main : HandRole.Off;

            return VrHandCalibration.TryGrip(VrHandSlots.Side(role), out MatrixFrame grip)
                ? Calibrated(world, grip, role).origin
                : world.origin;
        }

        /// <summary>Where a posed hand is driven this tick, before the arm solve
        /// (TEST 304 reads the off hand's ahead of its own pass).</summary>
        internal static bool TryTarget(BvrInputState input, VrHandSlot slot, out MatrixFrame world)
        {
            if (!slot.Valid || !TryController(input, slot, out world)
                || !VrHandCalibration.TryGrip(VrHandSlots.Side(slot.Role), out MatrixFrame grip))
            {
                world = MatrixFrame.Identity;
                return false;
            }

            world = Calibrated(world, grip, slot.Role);
            VrWeight.Follow(slot.Role, ref world);
            return true;
        }

        private static bool TryController(BvrInputState input, VrHandSlot slot, out MatrixFrame world)
        {
            world = MatrixFrame.Identity;

            BvrHandState hand = slot.Controller == VrHand.Left ? input.Left : input.Right;
            if (hand.IsActive == 0)
                return false;

            world = VrCameraDriver.StageToHand(hand.GripOrientation, hand.GripPosition);
            return true;
        }

        /// <summary>
        /// Prints the whole skeleton once.
        ///
        /// Every step after this - which bone an item hangs from, which two bones
        /// the arm solve moves, which way their rest frames point - is a question
        /// about this table, and asking it from a log beats three rounds of
        /// inference. It is what turned the hand search from a guess about
        /// 'hand_R' into reading main_hand_bone out of the monster definition.
        /// </summary>
        private static void DescribeSkeletonOnce(Skeleton skeleton)
        {
            if (_loggedBones)
                return;

            _loggedBones = true;

            int count = skeleton.GetBoneCount();
            VrLog.Info("Player skeleton has " + count + " bone(s):");

            var line = new StringBuilder();

            for (sbyte i = 0; i < count && i >= 0; i++)
            {
                line.Length = 0;
                line.Append("  [").Append(i).Append("] ")
                    .Append(skeleton.SafeGetBoneName(i) ?? "?")
                    .Append("  parent ").Append(skeleton.GetParentBoneIndex(i));

                VrLog.Info(line.ToString());
            }
        }

        /// <summary>
        /// Places each held item's visual, after the skeleton rebuild.
        ///
        /// The item is drawn on an entity of our own (VrSkinnedWeapon), placed
        /// from the CARRIER hand's bone; when that declines, the engine's own
        /// entity is driven instead (VrWeaponEntity, in the frame the hand was
        /// posed to). A hand that was not posed this tick - no controller, or
        /// sampling for calibration - has its item given back, because a copy
        /// left on the last pose while the animation takes the hand over is
        /// worse than the vanilla weapon. That is TEST 228's rule.
        /// </summary>
        private static void DriveWeapons(Agent agent, MBAgentVisuals visuals, Skeleton skeleton,
                                         MatrixFrame agentGlobal, VrHandSlot main, VrHandSlot off)
        {
            _droveWeapons = true;
            Shift(skeleton, agentGlobal, main);
            Shift(skeleton, agentGlobal, off);

            // A bow is a main-hand ITEM carried on the off (left) hand - TEST 231.
            bool offCarries = main.Carrier == HandRole.Off;
            DriveOneWeapon(agent, visuals, skeleton, agentGlobal, main,
                           offCarries ? off : main, offCarries ? main : off);
            DriveOneWeapon(agent, visuals, skeleton, agentGlobal, off, off, main);

            // TEST 1690: a weapon let go at its holster got the engine's meshes back
            // after this frame's holster pass ran, so the vanilla double was drawn for
            // one frame. The pass runs again now and takes them off before the render.
            if (VrSkinnedWeapon.TakeGaveBackSheathed())
                VrHolsterView.Learn(agent, visuals, skeleton);
        }

        /// <summary>TEST 961: this hand's shift for the finger bake, from the bones
        /// as drawn this frame.</summary>
        private static void Shift(Skeleton skeleton, MatrixFrame agentGlobal, VrHandSlot slot)
        {
            int r = (int)slot.Role, c = (int)slot.Controller;
            bool drawn = slot.Valid && slot.Bone >= 0 && _posed[r];
            bool solved = drawn && _solved[r];
            _solved[r] = false;
            _hasShift[c] = drawn && _shifted[r];
            if (!_hasShift[c] && !solved)
                return;

            MatrixFrame shown = agentGlobal.TransformToParent(skeleton.SafeGetBoneEntitialFrameWithIndex(slot.Bone));
            if (_hasShift[c])
                _handShift[c] = shown.TransformToLocalNonOrthogonal(Unshift(_posedWorld[r], _shownWorld[r], shown));

            // TEST 962: an arm out of reach leaves the bone short of its target -
            // not a measurement.
            MatrixFrame boneInTarget = _shownWorld[r].TransformToLocalNonOrthogonal(shown);
            if (solved && boneInTarget.origin.Length < 0.25f)
            {
                _boneInTarget[r] = boneInTarget;
                _haveBoneInTarget[r] = true;
            }
        }

        // TEST 1240: per controller, the held arrow's default nock frame in the hand bone's frame.
        private static readonly MatrixFrame[] _ammoInHand = { MatrixFrame.Identity, MatrixFrame.Identity };

        /// <summary>TEST 1240: a held arrow or bolt on the drawn hand bone, as it is
        /// drawn this frame - placed like the weapons, from the hand without its
        /// held-hand pose, so it cannot slide against the hand.</summary>
        private static void PlaceHeldAmmo(Skeleton skeleton, MatrixFrame agentGlobal, VrHandSlot main, VrHandSlot off)
        {
            VrHand? by = VrAmmoPose.HeldBy;
            if (by == null)
                return;

            VrHandSlot slot = main.Controller == by.Value ? main : off;
            int r = (int)slot.Role;
            if (!slot.Valid || slot.Bone < 0 || slot.Controller != by.Value || !_posed[r])
                return;

            MatrixFrame hand = agentGlobal.TransformToParent(skeleton.SafeGetBoneEntitialFrameWithIndex(slot.Bone));
            if (_shifted[r])
                hand = Unshift(_posedWorld[r], _shownWorld[r], hand);
            hand.rotation.Orthonormalize();     // the agent's scale is not the arrow's
            VrBow.PlaceHeld(VrAmmoPose.Place(hand, _ammoInHand[(int)by.Value]));
        }

        private static void DriveOneWeapon(Agent agent, MBAgentVisuals visuals, Skeleton skeleton,
                                           MatrixFrame agentGlobal, VrHandSlot slot,
                                           VrHandSlot carrier, VrHandSlot other)
        {
            if (!slot.Valid || !carrier.Valid || carrier.Bone < 0 || !_posed[(int)carrier.Role])
            {
                VrSkinnedWeapon.Drop(agent, slot.Role);
                return;
            }

            // The item bone, not the hand: TEST 230 - the item bone is the one
            // the authored grip was measured against, and it is also the one the
            // animation's fingers move. weapon_skinned_steady freezes its offset
            // against the wrist instead of following it.
            sbyte itemBone = carrier.Bone;
            if (VrArmBones.TryChainForHand(agent, visuals, skeleton, carrier.Bone,
                                           out VrArmChain chain)
                && chain.Valid && chain.Item >= 0)
                itemBone = chain.Item;

            MatrixFrame itemWorld = agentGlobal.TransformToParent(
                skeleton.SafeGetBoneEntitialFrameWithIndex(itemBone));
            MatrixFrame handWorld = agentGlobal.TransformToParent(
                skeleton.SafeGetBoneEntitialFrameWithIndex(carrier.Bone));

            // TEST 960: from the hand as it would be without its held-hand pose.
            int c = (int)carrier.Role;
            if (_shifted[c])
            {
                itemWorld = Unshift(_posedWorld[c], _shownWorld[c], itemWorld);
                handWorld = Unshift(_posedWorld[c], _shownWorld[c], handWorld);
            }

            // Left-handed: the engine still animates its right-handed hold, on the
            // OTHER hand's bones - the grip is read there and mirrored into this hand.
            var mirror = default(VrSkinnedWeapon.Mirror);
            if (other.Valid && other.Bone >= 0
                && VrHandSlots.TryMirror(carrier.Role, out MatrixFrame q, out Vec3 normal))
            {
                sbyte otherItem = other.Bone;
                if (VrArmBones.TryChainForHand(agent, visuals, skeleton, other.Bone, out VrArmChain otherChain)
                    && otherChain.Valid && otherChain.Item >= 0)
                    otherItem = otherChain.Item;

                MatrixFrame grip = skeleton.SafeGetBoneEntitialFrameWithIndex(other.Bone)
                    .TransformToLocalNonOrthogonal(skeleton.SafeGetBoneEntitialFrameWithIndex(otherItem));
                mirror = new VrSkinnedWeapon.Mirror { On = true, Q = q, Normal = normal };
                itemWorld = handWorld.TransformToParent(q).TransformToParent(grip);
            }

            if (!VrSkinnedWeapon.Drive(agent, slot, handWorld, itemWorld, mirror))
                VrWeaponEntity.Drive(agent, slot, _posedWorld[(int)carrier.Role]);
        }

        /// <summary>
        /// TEST 209/211: the pre-display seam, run by VrLateWeapon. The engine
        /// rebuilds the agent's renderer data after our tick and before the
        /// frame is drawn, and that pass is what puts a weapon back on the
        /// animated hand - so the last write has to be downstream of it. Writing
        /// from here, then asking the engine to rebuild its renderer data, is
        /// what made the write stick (TEST 209: 0.000 m, both hands). Does
        /// nothing unless weapon_seam = predisplay.
        /// </summary>
        public static void LateWeaponPass()
        {
            if (!LateSeam || !Enabled || _broken || !VrMotionHands.ShouldPose)
                return;

            try
            {
                Agent agent = Mission.Current?.MainAgent;
                if (agent == null || !agent.IsActive() || !VrCameraDriver.HasPose)
                    return;

                MBAgentVisuals visuals = agent.AgentVisuals;
                Skeleton skeleton = visuals?.GetSkeleton();
                VrHandSlot main;
                VrHandSlot off;
                if (visuals == null || skeleton == null
                    || !VrHandSlots.Resolve(agent, skeleton, out main, out off))
                    return;

                GameEntity entity = visuals.GetEntity();
                if (entity != null)
                {
                    MatrixFrame agentGlobal = entity.GetGlobalFrame();
                    VrWeaponAttach.DriveAll(agent, visuals, skeleton, entity, agentGlobal, main);
                }

                // TEST 662: the finger copies swap in the same rebuild as the weapons.
                if (ShowsFingersLate)
                    VrHandMesh.LateShow();

                if (RefreshRenderer)
                    visuals.LazyUpdateAgentRendererData();

                VrWeaponEntity.ReapplyLast(agent, main);
                VrWeaponEntity.ReapplyLast(agent, off);
                VrWeaponEntity.CheckAfterRefresh(agent, main);
                VrWeaponEntity.CheckAfterRefresh(agent, off);
                LogSeamOnce();
            }
            catch (Exception ex)
            {
                _broken = true;
                VrLog.Error("The pre-display weapon pass failed; weapons go back to the "
                            + "game's own animation. Nothing else is affected.", ex);
            }
        }

        private static void LogSeamOnce()
        {
            if (_loggedSeam)
                return;

            _loggedSeam = true;
            VrLog.Info("Weapons are being written at the PRE-DISPLAY seam, after the renderer "
                       + "data is built, rather than at AfterMissionTick. weapon_seam = "
                       + "aftertick goes back.");
        }

        /// <summary>VrHandSlots swapped the hand roles: what each role remembered
        /// about its hand belongs to the other arm now.</summary>
        internal static void HandsSwapped()
        {
            for (int i = 0; i < 2; i++)
            {
                _posedLast[i] = _haveHeld[i] = _haveBoneInTarget[i] = _shifted[i] = _solved[i] = false;
                _holds[i] = -1;
            }

            // Not VrArmIk: its state is per ARM (chain side), and resetting it snapped
            // the elbows on every swap (TEST 455 'arm snap' at each one, TEST 1013).
            VrWeight.Reset();
            VrCollide.Reset();
            VrWorldCollide.Reset();
            VrTwoHand.Drop();
        }

        public static void Reset()
        {
            _loggedDriving = false;
            _loggedMounted = false;
            _loggedSeam = false;
            _pendingCount = 0;
            _haveHeld[0] = _haveHeld[1] = false;
            _haveRoot = false;
            _root = -1;
            VrArmSeam.Reset();
            VrArmBones.Reset();
            VrArmIk.Reset();
            VrFingers.Reset();
            VrHandMesh.Reset();
            VrHandSlots.Reset();
            VrSkinnedWeapon.Reset();
            VrWeight.Reset();
            VrCollide.Reset();
            VrWorldCollide.Reset();
        }
    }
}
