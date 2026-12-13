using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using BannerlordVR.Interop;
using TaleWorlds.Core;
using TaleWorlds.Engine;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;

namespace BannerlordVR.VR
{
    /// <summary>
    /// TEST 830-841: THE WORLD IS SOLID. Terrain, walls, trees, tables, gates,
    /// decks, barrels - anything the engine gave a collision body - stops the
    /// hands, the held weapon and the shield, Blade &amp; Sorcery style.
    ///
    /// The geometry is the engine's own: Scene.GenerateContactsWithCapsule is
    /// PhysX contact generation against the real bodies and the terrain, each
    /// contact a point, a normal and a depth. The exclude mask is the arrows' one
    /// (no invisible barriers, AI limiters, ragdolls, water, dropped items), less
    /// Dynamic and AgentOnly: physical props and walking collision bodies count too.
    ///
    /// Everything that collides is a capsule in the resolved grip target's frame,
    /// including the wrist-to-grip offset applied by the arm solve: the hand from the
    /// finger rig's own palm (to the knuckles, with separate finger sensors when
    /// GPU contact bending is live), the blade from VrBlade's measured segment, the shield as rows
    /// across its plate. Resolve runs at the VrCollide seam, after it.
    ///
    /// The user's rule (2026-10-24): a weapon touching the world sideways turns
    /// about the hand (TEST 335's feel), as far as world_turn_deg; past that, or
    /// for a thrust, the hand, the shield, THE HAND STOPS. TEST 838: "never let
    /// my hand go inside" - nothing ever lets a hand through: no let-go, no ghost.
    /// A hand that cannot start from a trusted pose (a teleport, a new mission)
    /// or is held far off its controller is re-seated on the line from its own
    /// shoulder to the controller, short of the first thing on it - always on the
    /// body's side of a wall.
    ///
    /// Cheap by construction: one query a hand a tick in open air; near
    /// something, one query per collider, from where it is, out to where it is
    /// going (speculative contacts, TEST 834) - it stops AT the surface.
    ///
    /// TEST 850: the meshes are one-sided, so a missed contact used to mean a
    /// hand inside a wall for good. Every collider end is now also swept from
    /// last tick's pose (Cross): no point ever crosses a face, whatever the
    /// contacts said. Long colliders and the gate go in short pieces, hands and
    /// shields glide (no friction), and a spent query budget no longer freezes
    /// the pose.
    /// </summary>
    internal static class VrWorldCollide
    {
        internal static bool Enabled = VrConfig.Bool("world", true);   // TEST 853: the VR panel's "Solid world" toggle
        private static readonly bool Probe = VrConfig.Bool("world_probe", true);

        /// <summary>TEST 834: the longest any collider point moves on one set of
        /// contacts, m. Each collider asks for everything within that move of it
        /// (speculative contacts), so a step this long still stops AT the surface.</summary>
        private static readonly float StepM = Math.Max(0.01f, VrConfig.Float("world_step_m", 0.25f));
        private static readonly int MaxSteps = Math.Max(1, (int)VrConfig.Float("world_max_steps", 4f));

        /// <summary>TEST 839: the step while a hand rests on something, m. Asked from
        /// the surface out to where the controller is (25 cm, a blade tip 1 m), each
        /// query caught every face round about and the deepest-first push took the
        /// wrong one - "it stops, then I go further and I am through". Resting, a
        /// step asks only this far, and never into the surfaces it rests on.</summary>
        private static readonly float StepContactM = Math.Max(0.005f, VrConfig.Float("world_step_contact_m", 0.05f));

        /// <summary>Solver queries one hand may make in a tick. At the limit it
        /// keeps the pose resolved so far (TEST 850: the crossing guard backs it);
        /// diagnostic queries may exceed it.</summary>
        private static readonly int QueryCap = Math.Max(2, (int)VrConfig.Float("world_query_cap", 64f));

        /// <summary>TEST 850: the longest one collider piece (and one piece of the
        /// open-air gate) may be, m. The engine's meshes are one-sided and a
        /// capsule whose middle is behind a face does not see that face: a 1.2 m
        /// blade or a 1 m shield row touching a wall near its end missed it.</summary>
        private static readonly float SegM = Math.Max(0.05f, VrConfig.Float("world_segment_m", 0.35f));

        /// <summary>How far off a surface a collider rests, m.</summary>
        private static readonly float Skin = Math.Max(0f, VrConfig.Float("world_skin_m", 0.003f));

        /// <summary>The blade's radius against the world, m (the measured radius
        /// when thinner).</summary>
        private static readonly float Edge = Math.Max(0.002f, VrConfig.Float("world_edge_m", 0.008f));

        /// <summary>A blade touch within this angle of the blade's own line is a
        /// thrust: the hand stops instead of the weapon turning.</summary>
        private static readonly float AxialCos =
            (float)Math.Cos(Math.Max(0f, Math.Min(89f, VrConfig.Float("world_axial_deg", 10f))) * DegToRad);

        /// <summary>The weapon turns about the hand at most this far off the
        /// controller against the world; the rest of the push stops the hand.
        /// TEST 1039 ("it bends a bit then stops"): 90 degrees (was 60), the wrist's give 45 (was 30).</summary>
        private static readonly float MaxTurn = Math.Max(0f, VrConfig.Float("world_turn_deg", 90f)) * DegToRad;

        /// <summary>A touch closer to the hand than this cannot be turned out of.</summary>
        private static readonly float TurnFromM = Math.Max(0f, VrConfig.Float("world_turn_from_m", 0.15f));

        /// <summary>TEST 838: held further than this off its controller for this
        /// long, a hand is re-seated from its shoulder (never let through).</summary>
        private static readonly float SeatM = Math.Max(0.05f, VrConfig.Float("world_break_m", 1.0f));
        private static readonly float SeatS = Math.Max(0f, VrConfig.Float("world_break_s", 0.25f));

        /// <summary>TEST 838: a hand or shield pressed on a surface grips it: it
        /// slides only once the slide exceeds this times how hard it is pressed
        /// (Coulomb friction). 0 = ice. TEST 850: 0 - hands and shields glide
        /// along whatever they press on, Half-Life: Alyx style.</summary>
        private static readonly float Friction = Math.Max(0f, VrConfig.Float("world_friction", 0f));

        /// <summary>TEST 838: a touch is felt - a tap as it lands, by how fast,
        /// and a light buzz while it is pressed.</summary>
        private static readonly float HapticTap = Math.Max(0f, Math.Min(1f, VrConfig.Float("world_haptic_tap", 0.6f)));
        private static readonly float HapticPress = Math.Max(0f, Math.Min(1f, VrConfig.Float("world_haptic_press", 0.12f)));

        /// <summary>TEST 851: how fast the drawn hand eases onto a new correction
        /// along a surface, and back onto the controller when it lets go (s). The
        /// push out of a surface is never eased - only what slides along it, so a
        /// rough wall's facets no longer shake the hand. 0 = off.</summary>
        private static readonly float SmoothS = Math.Max(0f, VrConfig.Float("world_smooth_ms", 45f)) * 0.001f;

        /// <summary>TEST 914: while touching, the slide eases over at least this
        /// (s), and the push out may lag by up to world_slide_sink_m - on an edge or
        /// a rough wall the push's direction swings within a tick, and taking all
        /// of it at once snapped the hand round every facet.</summary>
        private static readonly float SlideS = Math.Max(0f, VrConfig.Float("world_slide_smooth_ms", 70f)) * 0.001f;
        private static readonly float SlideSink = Math.Max(0f, VrConfig.Float("world_slide_sink_m", 0.004f));

        /// <summary>TEST 913: where the hand or its weapon presses, the hand turns
        /// about the touch so its wrist goes this share of the way back toward the
        /// controller's, at most world_bend_max_deg - the wrist gives a little
        /// instead of the whole hand standing off. Never when it would dig deeper.</summary>
        private static readonly float BendShare = Math.Max(0f, Math.Min(1f, VrConfig.Float("world_bend_share", 0.8f)));
        private static readonly float BendMax = Math.Max(0f, VrConfig.Float("world_bend_max_deg", 45f)) * DegToRad;

        /// <summary>TEST 851: a shield touched away from the hand turns about the
        /// grip, as a blade does, up to this far off the controller; only a face
        /// pressed flat (a turn that would just dig the other side in) stops the
        /// hand.</summary>
        private static readonly float ShieldTurn = Math.Max(0f, VrConfig.Float("world_shield_turn_deg", 60f)) * DegToRad;

        /// <summary>TEST 852: surface sounds - the engine's own
        /// impact/&lt;hand, weapon or shield&gt;/&lt;surface material&gt; one-shot for
        /// a touch landing at least this fast (m/s), at most one per hand per
        /// world_sound_gap_ms; and a hand or shield sliding faster than
        /// world_scrape_mps drags with the body-drag loop of that material.</summary>
        private static readonly float SoundMps = Math.Max(0f, VrConfig.Float("world_sound_mps", 0.5f));
        private static readonly float SoundGapS = Math.Max(0f, VrConfig.Float("world_sound_gap_ms", 150f)) * 0.001f;
        private static readonly bool ScrapeOn = VrConfig.Bool("world_scrape_sound", true);
        private static readonly float ScrapeMps = Math.Max(0.01f, VrConfig.Float("world_scrape_mps", 0.25f));
        private static readonly float ScrapeGain = Math.Max(0f, VrConfig.Float("world_scrape_gain", 1f));

        /// <summary>
        /// TEST 854: SOFT GROUND, Blade &amp; Sorcery style. A thrust - the tip
        /// leading within world_stab_deg of straight in, at world_stab_mps or more
        /// along the blade - into terrain where arrows stick (its material lacks
        /// DontStickMissiles) goes in. Then the blade is held on the line through
        /// its entry point: pushing sinks it against the soil's drag
        /// (world_stab_sink_ms), pulling draws it back out (world_stab_pull_ms),
        /// it keeps the pose it went in with - no tilt, no twist (TEST 859) - and a yank
        /// world_stab_break_m off that line tears it free. The hand rides the
        /// hilt, never deeper than world_stab_max_m.
        /// </summary>
        private static readonly bool StabOn = VrConfig.Bool("world_stab", true);
        private static readonly float StabMps = Math.Max(0f, VrConfig.Float("world_stab_mps", 0.5f));
        private static readonly float StabCos = (float)Math.Cos(Math.Max(0f, Math.Min(89f, VrConfig.Float("world_stab_deg", 60f))) * DegToRad);
        private static readonly float StabTipM = Math.Max(0.01f, VrConfig.Float("world_stab_tip_m", 0.25f));

        /// <summary>TEST 893 ("make stabbing the ground easier" - 0 stabs in two
        /// runs at 1.2 m/s / 45 deg): a slow push works too - the controller's tip this
        /// far past the soil's face, along its normal, starts the stab at any speed.</summary>
        private static readonly float StabPressM = Math.Max(0.005f, VrConfig.Float("world_stab_press_m", 0.03f));

        /// <summary>TEST 899: a stab lasts at least this, and another cannot start
        /// sooner after it (s); it comes out once the controller's tip is
        /// world_stab_out_m back above the entry.</summary>
        private static readonly float StabGapS = Math.Max(0f, VrConfig.Float("world_stab_gap_ms", 300f) * 0.001f);
        private static readonly float StabOutM = Math.Max(0f, VrConfig.Float("world_stab_out_m", 0.01f));
        private static readonly float StabMaxM = Math.Max(0.02f, VrConfig.Float("world_stab_max_m", 0.45f));
        private static readonly float StabSinkS = Math.Max(0.005f, VrConfig.Float("world_stab_sink_ms", 220f) * 0.001f);
        private static readonly float StabPullS = Math.Max(0.005f, VrConfig.Float("world_stab_pull_ms", 140f) * 0.001f);

        /// <summary>TEST 856: the soil holds the blade still - the controller has
        /// to push or pull this much past where the blade sits before it moves
        /// at all (static friction), m. TEST 854's blade followed every hand
        /// movement - "not a real stab".</summary>
        private static readonly float StabHoldM = Math.Max(0f, VrConfig.Float("world_stab_hold_m", 0.07f));

        /// <summary>TEST 862: drawn out of the ground, the weapon turns back from
        /// its stuck pose into the hand's own grip over this time constant (s).</summary>
        private static readonly float StabReturnS = Math.Max(0.01f, VrConfig.Float("world_stab_return_ms", 120f) * 0.001f);
        private static readonly float StabBreakM = Math.Max(0.05f, VrConfig.Float("world_stab_break_m", 0.45f));

        /// <summary>Without our hand mesh, the hand from the wrist: length, width,
        /// thickness (m).</summary>
        private static readonly float[] HandBox = VrConfig.Floats("world_hand_box_m", new[] { 0.17f, 0.09f, 0.035f });

        /// <summary>A hand holding something is a fist: it ends this far past the
        /// knuckles, at least this thick (radius), m.</summary>
        private static readonly float FistReachM = VrConfig.Float("world_hand_fist_m", 0.025f);
        private static readonly float FistRadius = VrConfig.Float("world_hand_fist_r", 0.022f);

        private const float DegToRad = (float)(Math.PI / 180.0);
        private const float JumpM = 1.0f;          // a target jump this big is a teleport, not a motion
        private const int Buffer = 128;            // vanilla's own buffers; native is never told the length
        private const int MaxColliders = 24;
        private const int MaxHandRows = 9;
        private const int MaxContacts = 512;       // TEST 850: 96 dropped the last colliders' contacts (the blade, the shield) near detailed walls
        private const int MaxNormals = 8;
        private const int Iterations = 6;

        private static readonly BodyFlags Exclude = BodyFlags.CommonCollisionExcludeFlagsForMissile
                                                   & ~(BodyFlags.Dynamic | BodyFlags.AgentOnly);

        private enum Kind : byte { Hand, Blade, Shield, Finger }

        private struct Collider
        {
            public Kind Kind;
            public Vec3 A;      // in the resolved grip target's frame
            public Vec3 B;
            public float R;
        }

        private struct Contact
        {
            public int K;           // which collider
            public Vec3 Local;      // the collider point it holds, in the target's frame
            public Vec3 N;          // out of the world
            public float Offset;    // the surface: the points y with y.N == Offset
            public float R;         // how far off it the point must stay
            public WeakGameEntity Ent;   // what it is (invalid: the terrain), for its sound
            public int Mat;              // TEST 866: the touched part's own physics material, -1 unknown, OwnShieldMat your shield
        }

        private sealed class Hand
        {
            public readonly Collider[] Colliders = new Collider[MaxColliders];
            public int Count;
            public string ItemKey = string.Empty;
            public int HandSource = -1;   // logged again when our hand mesh comes live
            public float HandR = 0.02f;

            // This tick's target as resolved.
            public bool HaveOut;
            public MatrixFrame Out;
            public long OutAt;

            // Last tick's resolved target, and the controller's target then.
            public bool HavePrev;
            public MatrixFrame Prev;
            public MatrixFrame WantPrev;
            public long PrevAt;
            public Mission PrevMission;

            // The shoulder as last drawn, and where the agent stood then.
            public bool HaveShoulder;
            public Vec3 Shoulder;
            public Vec3 ShoulderAgent;

            public long SeatSince;
            public bool Touching;
            public readonly Vec3[] Normals = new Vec3[MaxNormals];   // what it rested on last tick
            public int NormalCount;
            public long PressAt;
            public int Queries;

            // TEST 851: the drawn correction, eased (offset and turn off the controller).
            public Vec3 SmoothOff;
            public Vec3 SmoothTurn;

            // TEST 852: what it touched last, and its sounds.
            public Kind TouchKind;
            public Vec3 TouchAt;
            public Vec3 TouchN;

            /// <summary>TEST 913: the wrist bone in the grip's frame (from Learn).</summary>
            public Vec3 Wrist;
            public bool HaveWrist;

            /// <summary>TEST 916: the whole drawn limb in world space (palm to the
            /// fingertips, forearm to the elbow, upper arm to the shoulder) - what the
            /// other hand's weapon must not pass through.</summary>
            public readonly Vec3[] LimbA = new Vec3[MaxLimbs];
            public readonly Vec3[] LimbB = new Vec3[MaxLimbs];
            public readonly float[] LimbR = new float[MaxLimbs];
            public int LimbCount;
            public long LimbAt;
            public WeakGameEntity TouchEnt;
            public int TouchMat = -1;
            public bool TouchedNow;

            // TEST 1032: the main hand's drawn frame when this hand was last solved
            // clear of its weapon - which side of the blade it is on comes from there.
            public MatrixFrame BladeWas;
            public bool HaveBladeWas;
            public bool OnOwn;     // TEST 1050: last solve touched its own weapon (palm or fingers)
            public bool OwnWait;   // TEST 1037: let go of the shaft, not solid to it until clear

            // TEST 853: let go after being held a metre off; it collides again once clear.
            public bool Ghost;

            // TEST 854: in soft ground - the entry point, the entry line, how deep the tip is.
            public bool CanStab;
            public bool HasShield;        // TEST 861: this hand's colliders include a shield
            public Vec3 BladeA, BladeB;   // the whole blade, grip end and tip, in the target's frame
            public bool Stabbed;
            public bool PendingStab;      // TEST 856: caught back from planted, applied once the blade is learnt
            public long PendingAt;
            public Vec3 StabEntry;
            public string StabMat;   // TEST 866: what it went into, for the pull-out puff
            public Vec3 StabAxis;
            public Mat3 StabRot;          // TEST 859: the weapon's turn as it went in, kept until it comes out
            public bool PendingRot;       // TEST 862: a caught-back plant brings its own turn
            public long SlowUntil;        // TEST 862: drawn out - ease back into the grip until then
            public long DustAt;           // TEST 864: no burst again before then
            public float StabDepth;
            public float StabPullOff;     // TEST 1631: added to the controller tip's depth (other-grip regrab)
            // TEST 1632: a planted weapon taken back - its meshes where they stand (world, at
            // PlantDepth along PlantAxis); the hand is fitted to them. MeshLocal: the drawn
            // meshes in the hand's frame (MeshStamp: VrSkinnedWeapon's blade stamp it is from).
            public bool HavePlantMesh, HaveMeshLocal, SideTried;
            public MatrixFrame PlantMesh, MeshLocal;
            public Vec3 PlantAxis;
            public float PlantDepth;
            public int MeshStamp, FitStamp;
            public long StabBuzzAt;
            public long StabAt;           // TEST 899: when this stab went in
            public long StabNextAt;       // TEST 899: no new stab before then
            public string BladeSound = "metal_weapon";
            public string ShieldSound = "wood_shield";
            public long SoundAt;
            public SoundEvent Scrape;
            public string ScrapePath;

            // TEST 872: the surfaces round the hand after its solve (world planes),
            // for each finger to stop on.
            public readonly Vec3[] PlaneN = new Vec3[MaxFingerPlanes];
            public readonly float[] PlaneO = new float[MaxFingerPlanes];
            public bool PlanesOwn;   // TEST 930: one of them is our own weapon or arm - no finger tap
            public int Planes;
            public long PlanesAt;

            // TEST 891/892: the palm's colliders (HandCapsules), and the eased lean
            // toward a horse (magnet) and off what the fingers press on.
            public int PalmFrom, PalmTo;
            public Vec3 LeanOff;
            public bool Pressed;

            // TEST 897: held to a surface by the grip - its normal, and the pull back onto it (eased off on release).
            public bool Stuck;
            public Vec3 StickN;
            public Vec3 StickOff;
        }

        private const int MaxFingerPlanes = 16;
        private const float FingerPlaneM = 0.12f;

        private static readonly Hand[] _hands = { new Hand(), new Hand() };
        private static readonly Intersection[] _hits = new Intersection[Buffer];
        private static readonly WeakGameEntity[] _ents = new WeakGameEntity[Buffer];
        private static readonly UIntPtr[] _ptrs = new UIntPtr[Buffer];
        private static readonly Contact[] _contacts = new Contact[MaxContacts];
        private static int _contactCount;
        private static readonly Vec3[] _slide = new Vec3[MaxNormals];
        private static int _slideCount;

        // TEST 850: the last speculative gather - the pose it asked from, and per
        // collider how far it may move from there and still touch nothing
        // (-1: it touched something, ask again).
        private static MatrixFrame _specFrom;
        private static readonly float[] _specClear = new float[MaxColliders];

        private static readonly Dictionary<UIntPtr, bool> _skip = new Dictionary<UIntPtr, bool>();
        private static Mission _mission;
        private static UIntPtr _selfRoot, _mountRoot;
        private static bool _fixedTick;
        private static bool _broken;
        private static bool _loggedOn;

        // --- the seam --------------------------------------------------------------

        /// <summary>
        /// One hand's target, after VrCollide: moved and turned out of the world.
        /// True when it changed, so the two-hand grip follows the weapon.
        /// </summary>
        internal static bool Resolve(VrHandSlot slot, ref MatrixFrame world)
        {
            Hand h = _hands[(int)slot.Role];
            long now = Stopwatch.GetTimestamp();
            if (slot.Role == HandRole.Main)
                Yield(ref world, now);
            MatrixFrame want = world;

            h.Out = world;
            h.HaveOut = true;
            h.OutAt = now;

            Mission mission = Mission.Current;
            Agent player = mission?.MainAgent;
            if (!Enabled || _broken || player == null || !player.IsActive() || mission.Scene == null || h.Count == 0
                || Skipped(slot))
            {
                h.HavePrev = false;
                h.NormalCount = 0;
                h.SmoothOff = h.SmoothTurn = Vec3.Zero;
                h.Ghost = h.Stabbed = false;
                h.Stuck = false;
                h.StickOff = Vec3.Zero;
                h.HaveBladeWas = false;
                Feel(h, slot, false, 0f, 0f, now);
                StopScrape(h);
                return false;
            }

            try
            {
                Begin(mission, player);
                h.Queries = 0;
                Scene scene = mission.Scene;

                float dt = h.HavePrev ? (float)((now - h.PrevAt) / (double)Stopwatch.Frequency) : 0f;
                bool continuous = h.HavePrev && dt > 0f && dt < 2f && h.PrevMission == mission
                                  && (want.origin - h.WantPrev.origin).Length < JumpM;

                // TEST 838: no trusted pose to start from - seat it from the body.
                if (!continuous)
                {
                    Seat(scene, h, player, want, out h.Prev);
                    h.SeatSince = 0;
                    h.NormalCount = 0;
                    h.Touching = false;
                    h.SmoothOff = h.SmoothTurn = Vec3.Zero;
                    h.Ghost = h.Stabbed = false;
                    h.Stuck = false;
                    h.StickOff = Vec3.Zero;
                    h.HaveBladeWas = false;
                    dt = 0f;
                }

                // TEST 1044: resting on your own weapon, the hand rides with it - its
                // start pose and the faces it rests on carried by the weapon's move since
                // its last solve. At a gallop the horse moves both ~10 cm a tick; solved
                // from where the hand WAS in the world, that move was taken out as "into
                // the surface" and the hand fell behind, then jumped back.
                // TEST 1050: on any touch of it, fingers included - only a held palm rode
                // (h.Touching), so fingers on the blade at a gallop still lagged and jumped.
                if (continuous && h.OnOwn && h.HaveBladeWas)
                {
                    MatrixFrame bladeNow = _hands[(int)HandRole.Main].Out;
                    h.Prev = bladeNow.TransformToParent(h.BladeWas.TransformToLocalNonOrthogonal(h.Prev));
                    for (int i = 0; i < h.NormalCount; i++)
                        h.Normals[i] = bladeNow.rotation.TransformToParent(h.BladeWas.rotation.TransformToLocal(h.Normals[i]));
                    h.BladeWas = bladeNow;
                }

                MatrixFrame s = want;
                bool held = false;
                float impact = 0f;
                h.TouchedNow = false;

                // TEST 856: a planted weapon caught back goes on stuck where it stands.
                if (h.PendingStab && (h.CanStab || now - h.PendingAt > 2 * Stopwatch.Frequency))
                {
                    h.PendingStab = false;
                    if (h.CanStab)
                    {
                        // TEST 862: as it was left standing; only a plant with no
                        // turn of its own is turned onto its entry line from the grip.
                        Vec3 blade = want.TransformToParent(h.BladeB) - want.TransformToParent(h.BladeA);
                        h.StabPullOff = 0f;
                        if (h.HavePlantMesh && h.HaveMeshLocal)
                        {
                            Fit(h, want, slot.Role);   // TEST 1632: exactly where it stands, either grip, either hand
                        }
                        else if (!h.PendingRot)
                        {
                            h.StabRot = blade.LengthSquared > 1e-6f
                                ? VrWeight.Turn(want.rotation, Rotation(blade.NormalizedCopy(), h.StabAxis))
                                : want.rotation;
                            // TEST 1631: the other grip's controller tip sits off the stuck one
                            // (it came straight out at 1 cm); pulled out from where the hand closed.
                            h.StabPullOff = h.StabDepth - Vec3.DotProduct(want.TransformToParent(h.BladeB) - h.StabEntry, h.StabAxis);
                            VrLog.Info(string.Format(CultureInfo.InvariantCulture,
                                "TEST 1631: other-grip regrab - the controller tip reads {0:F3} m off the stuck depth {1:F3} m; pulled out from here.",
                                -h.StabPullOff, h.StabDepth));
                        }
                        h.PendingRot = false;
                        h.Stabbed = true;
                        h.Ghost = false;
                        if (!(h.HavePlantMesh && h.HaveMeshLocal))
                            VrThrow.Fitted(slot.Role);   // TEST 1635: the old stuck pose - no fit to wait for
                    }
                }
                if (h.Ghost)
                {
                    // TEST 853: let go - it glides onto the controller through
                    // whatever held it, and is solid again once nothing is round
                    // the controller's pose.
                    if (h.SmoothOff.Length < 0.02f && Gate(scene, h, want, want) == 0)
                        h.Ghost = false;
                }
                else if (!(h.Stabbed && Stab(h, slot, player, want, dt, now, ref s)))
                {
                    // TEST 851: touching last tick, there is no question whether
                    // something is near - and the gate, asked about the controller's
                    // pose deep in the wall, often could not see the face (one-sided).
                    h.Planes = 0;
                    if (h.Touching || h.NormalCount > 0 || NearOwnShield(h, h.Prev, want) || NearExtra(h, h.Prev, want)
                        || Gate(scene, h, h.Prev, want) > 0)
                    {
                        s = Solve(scene, h, h.Prev, want, out held, out impact);
                        KeepPlanes(h, s, now);
                        if (h.Planes > 0)
                            _fingerPlaneTicks++;
                    }
                    else
                    {
                        h.NormalCount = 0;
                    }

                    // TEST 854: a thrust into soft ground goes in.
                    StartStab(scene, mission, player, h, slot, want, s, dt, now);
                }

                held |= h.Stabbed;
                if (h.Stabbed) _stabbedAt[(int)slot.Role] = Stopwatch.GetTimestamp();

                // TEST 857: a light prop with live physics gets pushed by what presses on it.
                if (h.TouchedNow && !h.Stabbed)
                    Shove(h, want, s, dt > 1e-4f ? impact / dt : 0f);

                // TEST 851: the slide along the surface eased, the push out of it not.
                // TEST 859: a stuck weapon is never eased - it does not drift a hair.
                if (h.Stabbed)
                {
                    h.SmoothOff = s.origin - want.origin;
                    h.SmoothTurn = VrWeight.Between(want.rotation, s.rotation);
                }
                else
                {
                    // TEST 913: before the easing, so the give comes and goes smoothly.
                    if (!h.Ghost && h.TouchedNow)
                        Bend(h, want, ref s);
                    Smooth(h, want, ref s, dt, now < h.SlowUntil ? StabReturnS : SmoothS);
                }

                // TEST 897: the grip holds the palm on the surface it pressed on.
                Stick(scene, h, slot, ref s, dt);

                // TEST 891/892: drawn a little onto a horse, held a little off by the fingers.
                if (!h.Stabbed && !h.Ghost && !h.Stuck)
                    Lean(h, slot, ref s, dt);
                else
                    h.LeanOff = Vec3.Zero;

                // TEST 850: whatever the contacts missed, no point crosses a face.
                if (!h.Ghost && !h.Stabbed)
                    held |= Cross(scene, h, h.Prev, ref s);

                if (!held || h.Stabbed)
                    h.SeatSince = 0;
                else if (Stuck(h, s, want, now))
                {
                    // TEST 853: held a metre off its controller - behind a wall,
                    // round a post - it lets go rather than stay stuck there.
                    h.Ghost = true;
                    h.NormalCount = 0;
                    _reseats++;
                    if (Probe)
                        VrLog.Info("TEST 853 unstuck: your " + slot.Role + " hand was held over " + F(SeatM)
                                   + " m off its controller for " + F(SeatS) + " s; it lets go and glides to it.");
                }

                if (Probe && held)
                    Inside(scene, h, s);

                float moved = dt > 1e-4f ? (s.origin - h.Prev.origin).Length / dt : 0f;

                // TEST 876: a hand sliding along a horse strokes it.
                if (h.TouchedNow && h.TouchMat == HorseMat && dt > 1e-4f)
                {
                    Vec3 v = (s.origin - h.Prev.origin) * (1f / dt);
                    v -= h.TouchN * Vec3.DotProduct(v, h.TouchN);
                    VrHorseTouch.Stroke(slot.Controller == VrHand.Left ? 0 : 1, slot.Controller, h.TouchAt, v.Length, dt);
                }
                Sounds(h, mission, player, held, dt > 1e-4f ? impact / dt : 0f, moved, now);

                // TEST 924: the off palm held out of the weapon pushes it back a little.
                if (slot.Role == HandRole.Off && h.TouchedNow && h.TouchMat == OwnWeaponMat && YieldShare > 0f)
                {
                    // TEST 1031: the whole overlap = what the hand is held out plus what the
                    // weapon already gave - the hand's share alone shrank as the weapon
                    // gave, so it settled at share/(1+share) of a small push (unseen).
                    float press = Math.Max(0f, Vec3.DotProduct(s.origin - want.origin, h.TouchN)
                                               - Vec3.DotProduct(_yield, h.TouchN));
                    _yieldGoal = h.TouchN * -Math.Min(YieldMaxM, press * YieldShare);
                    _yieldLocal = _hands[(int)HandRole.Main].Out.TransformToLocal(h.TouchAt);
                    _yieldGoalAt = now;
                }

                h.Prev = s;
                h.WantPrev = want;
                h.PrevAt = now;
                h.PrevMission = mission;
                h.HavePrev = true;
                h.Out = s;
                Hand mainHand = _hands[(int)HandRole.Main];
                h.HaveBladeWas = h != mainHand && mainHand.HaveOut;
                h.BladeWas = mainHand.Out;
                // A wall touched wins: the hand stays in the world's frame then.
                h.OnOwn = h.TouchedNow ? h.TouchMat == OwnWeaponMat : h.Planes > 0 && h.PlanesOwn;

                Feel(h, slot, held, dt > 1e-4f ? impact / dt : 0f, (s.origin - want.origin).Length, now);
                Cost(h, now);

                world = s;
                return (s.origin - want.origin).LengthSquared > 1e-10f
                       || VrWeight.Between(want.rotation, s.rotation).LengthSquared > 1e-10f;
            }
            catch (Exception ex)
            {
                _broken = true;
                h.HavePrev = false;
                StopScrape(h);
                VrLog.Error("TEST 831: world collision failed; it is off for this session.", ex);
                return false;
            }
        }

        /// <summary>The hands that something else holds on its own body - the
        /// ladder, a siege machine, the helm, the reins, a crossbow's stock, the
        /// bow string, the shaft of a two-handed grip - are theirs, not ours.</summary>
        private static bool Skipped(VrHandSlot slot)
        {
            VrHand hand = slot.Controller;
            bool left = hand == VrHand.Left;
            return VrHandCalibration.Capturing || VrSkinnedWeapon.Gliding(slot.Role)
                   || VrSiege.Holds(left) || VrLadder.Holds(hand) || VrHelm.Holds(left) || VrRein.HeldBy == hand
                   || VrNet.Holds(hand)
                   || VrCrossbow.Holds(hand) || VrBow.StringController == hand
                   || (slot.Role == HandRole.Off && VrTwoHand.Active);
        }

        // --- the solve ---------------------------------------------------------------

        /// <summary>
        /// TEST 834: from last tick's resolved pose to the controller's, usually
        /// in ONE step. Each collider asks, from where it is (outside), for every
        /// surface within the distance it is about to move (speculative contacts);
        /// the move is then held off each of those planes - it stops AT a surface
        /// and slides along it. `held`: something held it back; `impact`: how far
        /// into a surface the controller tried to take it this tick (for the tap).
        ///
        /// TEST 839: resting on something (held last tick), the move into the
        /// surfaces it rests on is taken out before it is even asked about - it
        /// slides - and the steps are world_step_contact_m, so each query is a
        /// hand's width round it, not the 25 cm-1 m to a controller deep in a wall
        /// (which caught every face round about, and the push took the wrong one).
        /// Resting, there is no "rest of the way at once" either: the controller
        /// is in the wall, the hand stays out.
        /// </summary>
        private static MatrixFrame Solve(Scene scene, Hand h, MatrixFrame prev, MatrixFrame want, out bool held, out float impact)
        {
            MatrixFrame s = prev;
            held = false;
            impact = 0f;

            bool resting = h.Touching || h.NormalCount > 0;
            _slideCount = 0;
            if (resting)
            {
                for (int i = 0; i < h.NormalCount; i++)
                    _slide[_slideCount++] = h.Normals[i];
            }

            for (int step = 0; step < MaxSteps; step++)
            {
                MatrixFrame end = s;
                end.origin = s.origin + Slide(want.origin - s.origin, _slide, _slideCount);
                end.rotation = want.rotation;
                bool projected = (end.origin - want.origin).LengthSquared > 2.5e-7f;
                if (h.Queries + h.Count > QueryCap)
                {
                    _capHits++;
                    break;
                }

                float limit = resting ? StepContactM : StepM;
                float moving = (end.origin - s.origin).Length;
                MatrixFrame turning = s;
                turning.rotation = want.rotation;
                float turningTravel = Travel(h, s, turning);
                // A blocked tip must not consume the grip's movement budget on every sub-step.
                float moveF = moving < 0.0005f ? 1f : Math.Min(1f, limit / moving);
                float turnF = turningTravel < 0.0005f ? 1f
                    : Math.Min(1f, Math.Max(0f, limit - Math.Min(limit, moving)) / turningTravel);
                MatrixFrame aim = s;
                aim.origin = s.origin + (end.origin - s.origin) * moveF;
                aim.rotation = VrWeight.Blend(s.rotation, want.rotation, turnF);

                Gather(scene, h, s, aim);
                MatrixFrame c = aim;
                bool stopped = Push(h, s, ref c, want, ref impact);
                held |= stopped;
                _steps++;

                resting = Surfaces(h, c);
                held |= projected && resting;
                if (projected && resting && !stopped && Friction > 0f)
                {
                    for (int j = 0; j < _contactCount; j++)
                    {
                        Contact ct = _contacts[j];
                        if (!BlocksHand(h, ct) || h.Colliders[ct.K].Kind == Kind.Blade || Depth(ct, c) <= -0.002f)
                            continue;

                        float pressed = Math.Max(0f, Vec3.DotProduct(c.origin - want.origin, ct.N));
                        c.origin -= Grip(s.TransformToParent(ct.Local), end.TransformToParent(ct.Local), ct.N, pressed, Friction) * moveF;
                        break;
                    }
                }

                // Turning can change which end touches, or introduce a contact absent at the old pose.
                bool clear = false, budget = false;
                for (int pass = 0; pass < Iterations; pass++)
                {
                    if (!Recheck(scene, h, c))
                    {
                        budget = true;
                        break;
                    }
                    if (!Push(h, s, ref c, want, ref impact))
                    {
                        clear = true;
                        break;
                    }
                    stopped = true;
                }
                if (!clear)
                {
                    held = true;
                    if (budget)
                    {
                        // TEST 850: out of queries, the pose is still held off
                        // every plane gathered, and the crossing guard backs it -
                        // keep it rather than freeze the hand a tick (the jank).
                        _capHits++;
                        Surfaces(h, c);
                        s = c;
                    }
                    else
                        _slideCount = 0;
                    break;
                }

                resting = Surfaces(h, c);
                held |= stopped || (projected && resting);
                float went = Travel(h, s, c);
                float meant = Travel(h, s, aim);
                s = c;

                // A cached plane ended (an edge or a moving prop): try the full move again.
                if (projected && !resting)
                    continue;

                // Mostly held back: the rest of the way is into the same surface.
                if ((moveF >= 1f && turnF >= 1f)
                    || (stopped && went < 0.5f * meant && (s.origin - end.origin).LengthSquared < 2.5e-7f))
                    break;
            }

            h.NormalCount = 0;
            for (int i = 0; i < _slideCount && i < MaxNormals; i++)
                h.Normals[h.NormalCount++] = _slide[i];

            return s;
        }

        private static bool Surfaces(Hand h, MatrixFrame c)
        {
            _slideCount = 0;
            bool resting = false;
            for (int j = 0; j < _contactCount && _slideCount < MaxNormals; j++)
            {
                Contact ct = _contacts[j];
                if (!BlocksHand(h, ct) || Depth(ct, c) <= -0.002f)
                    continue;
                if (!resting)
                {
                    // TEST 852: where a slide is, for its sound.
                    h.TouchKind = h.Colliders[ct.K].Kind;
                    h.TouchAt = c.TransformToParent(ct.Local) - ct.N * ct.R;
                    h.TouchEnt = ct.Ent;
                    h.TouchMat = ct.Mat;
                    h.TouchN = ct.N;
                    h.TouchedNow = true;
                }

                resting = true;
                // Blade contact turns the weapon first, and (TEST 851) so does a
                // shield touched away from the hand; only the palm, the fist and a
                // shield pressed by its middle stop the grip.
                Kind kind = h.Colliders[ct.K].Kind;
                if (kind == Kind.Blade
                    || (kind == Kind.Shield && (c.TransformToParent(ct.Local) - c.origin).Length > TurnFromM))
                    continue;

                bool duplicate = false;
                for (int i = 0; i < _slideCount; i++)
                    duplicate |= Vec3.DotProduct(_slide[i], ct.N) > 0.99f;
                if (!duplicate)
                    _slide[_slideCount++] = ct.N;
            }
            return resting;
        }

        /// <summary>TEST 839, the check the user's report needs: after the solve,
        /// each collider asked at its own size - anything over 1 cm into it is a
        /// failure, counted with the deepest and what it was in.</summary>
        private static void Inside(Scene scene, Hand h, MatrixFrame s)
        {
            float worst = 0f;
            string what = null;
            for (int k = 0; k < h.Count; k++)
            {
                Collider col = h.Colliders[k];
                if (col.Kind == Kind.Finger)
                    continue;
                int n = Query(scene, h, s.TransformToParent(col.A), s.TransformToParent(col.B), col.R);
                for (int i = 0; i < n; i++)
                {
                    float pen = _hits[i].Penetration;
                    if (pen > worst && pen < 1f)
                    {
                        worst = pen;
                        what = col.Kind + " in " + (_ents[i].IsValid ? "'" + (_ents[i].Name ?? "?") + "'" : "the terrain");
                    }
                }
            }

            if (worst <= 0.01f)
                return;

            _inside++;
            if (worst > _insideDepth)
            {
                _insideDepth = worst;
                _insideName = what;
            }
        }

        /// <summary>A move with its push into each surface normal taken out -
        /// what is left slides along them. Pure, for the tests.</summary>
        internal static Vec3 Slide(Vec3 move, Vec3[] normals, int count)
        {
            for (int pass = 0; pass < 2; pass++)
            {
                for (int i = 0; i < count; i++)
                {
                    float into = Vec3.DotProduct(move, normals[i]);
                    if (into < 0f)
                        move -= normals[i] * into;
                }
            }

            return move;
        }

        /// <summary>Every collider's contacts, asked from pose `from` (outside)
        /// out to as far as that collider moves on the way to `to`.</summary>
        private static void Gather(Scene scene, Hand h, MatrixFrame from, MatrixFrame to)
        {
            _contactCount = 0;
            _specFrom = from;
            for (int k = 0; k < h.Count; k++)
            {
                float asked = Collect(scene, h, k, from, to, out int added);
                _specClear[k] = added == 0 ? asked - (h.Colliders[k].R + Skin) : -1f;
            }
        }

        /// <summary>TEST 850: a pose's own overlap check, asking again only the
        /// colliders that can touch anything - those the last speculative gather
        /// found something near, or that have since moved further than it looked.
        /// False (nothing asked) when that would pass the query budget.</summary>
        private static bool Recheck(Scene scene, Hand h, MatrixFrame c)
        {
            int need = 0;
            for (int k = 0; k < h.Count; k++)
            {
                if (Asks(h, k, c))
                    need++;
            }

            if (h.Queries + need > QueryCap)
                return false;

            _contactCount = 0;
            for (int k = 0; k < h.Count; k++)
            {
                if (Asks(h, k, c))
                    Collect(scene, h, k, c, c, out int _);
            }

            return true;
        }

        private static bool Asks(Hand h, int k, MatrixFrame c)
        {
            float clear = _specClear[k];
            if (clear < 0f)
                return true;

            Collider col = h.Colliders[k];
            return (c.TransformToParent(col.A) - _specFrom.TransformToParent(col.A)).Length > clear
                   || (c.TransformToParent(col.B) - _specFrom.TransformToParent(col.B)).Length > clear;
        }

        /// <summary>One collider's contacts, asked from `from` out to as far as it
        /// moves on the way to `to`; returns the radius asked.</summary>
        private static float Collect(Scene scene, Hand h, int k, MatrixFrame from, MatrixFrame to, out int added)
        {
            Collider col = h.Colliders[k];
            Vec3 a = from.TransformToParent(col.A);
            Vec3 b = from.TransformToParent(col.B);
            float reach = Math.Max((to.TransformToParent(col.A) - a).Length, (to.TransformToParent(col.B) - b).Length);
            float rest = col.R + Skin;
            float asked = rest + reach + 0.01f;
            added = 0;

            int n = Query(scene, h, a, b, asked);
            for (int i = 0; i < n; i++)
            {
                Intersection hit = _hits[i];
                Vec3 p = hit.IntersectionPoint;
                Vec3 normal = hit.IntersectionNormal;
                float length = normal.Length;
                if (!(length > 0.5f && length < 2f) || !Finite(p))
                    continue;

                normal *= 1f / length;
                Vec3 x = a + (b - a) * Along(a, b, p);
                if (!Plane(x, p, asked, hit.Penetration, ref normal, out float offset))
                    continue;

                added++;
                if (_contactCount >= MaxContacts)
                {
                    _dropped++;
                    continue;
                }

                Sample(col, hit, x, p, asked, normal, rest - (Vec3.DotProduct(x, normal) - offset));

                _contacts[_contactCount++] = new Contact
                {
                    K = k,
                    Local = from.TransformToLocal(x),
                    N = normal,
                    Offset = offset,
                    R = rest,
                    Ent = _ents[i],
                    Mat = HitMaterial(hit),
                };
            }

            if (col.Kind == Kind.Finger)
            {
                _fingerAsked++;
                if (added > 0)
                    _fingerWorld++;
            }

            added += OwnShieldContacts(h, k, from, a, b, asked, rest);
            added += ExtraContacts(h, k, from, a, b, asked, rest);
            return asked;
        }

        /// <summary>
        /// TEST 873/875: two more things solid to a HAND (its palm, fingers and
        /// forearm - never its weapon), exact capsule against capsule like your own
        /// shield: your own held weapon to the empty off hand ("make the hand touch my
        /// weapons"; not while it holds the shaft - VrTwoHand owns that hand then, see
        /// Skipped - nor for world_own_weapon 0), and every horse within reach
        /// (VrHorseTouch, "I want to pet it").
        /// </summary>
        private static int ExtraContacts(Hand h, int k, MatrixFrame from, Vec3 a, Vec3 b, float asked, float rest)
        {
            if (h.Colliders[k].Kind == Kind.Blade)
                return OwnLimbContacts(h, k, from, a, b, asked, rest);

            if (h.Colliders[k].Kind != Kind.Hand && h.Colliders[k].Kind != Kind.Finger)
                return 0;

            int added = CrossbowContacts(h, k, from, a, b, asked, rest);
            Hand main = _hands[(int)HandRole.Main];
            if (OwnWeaponSolid(h, main))
            {
                for (int j = 0; j < main.Count && _contactCount < MaxContacts; j++)
                {
                    Collider blade = main.Colliders[j];
                    if (blade.Kind == Kind.Blade)
                        added += MovingContact(k, from, a, b, asked, h.Colliders[k].Kind == Kind.Hand ? rest - OwnGive : rest,
                                               h.HaveBladeWas ? h.BladeWas : main.Out, main.Out, blade.A, blade.B, blade.R,
                                               OwnWeaponMat);
                }
            }

            // TEST 895: only the palm and fingers touch a horse. In the saddle the
            // forearm lies over the neck and mane as you reach for the face; pushed out
            // of the (now exact) skin it threw the whole hand off ("flies far away").
            if (h.Colliders[k].Kind == Kind.Hand && (k < h.PalmFrom || k >= h.PalmTo))
                return added;

            // TEST 899: the palm's two edge rows are enough for a horse - its four
            // overlapping rows asked the skin twice over (~0.65 ms a hand tick mounted).
            if (h.Colliders[k].Kind == Kind.Hand && k != h.PalmFrom && k != h.PalmTo - 1)
                return added;

            foreach (VrHorseTouch.Capsule c in VrHorseTouch.Capsules)
            {
                if (_contactCount >= MaxContacts)
                    break;
                added += CapsuleContact(k, from, a, b, asked, rest, c.A, c.B, c.R, HorseMat);
            }

            // TEST 890/894: the horse's own skin, at fixed points along the collider.
            int skin = VrHorseTouch.Touch(a, b, asked, _skinAt, _skinN, _skinD, _skinHorse);
            for (int i = 0; i < skin && _contactCount < MaxContacts; i++)
            {
                _contacts[_contactCount++] = new Contact
                {
                    K = k,
                    Local = from.TransformToLocal(_skinAt[i]),
                    N = _skinN[i],
                    Offset = Vec3.DotProduct(_skinAt[i], _skinN[i]) - _skinD[i],
                    R = rest,
                    Mat = HorseMat,
                };
                added++;
            }

            return added;
        }

        /// <summary>TEST 873: the off hand is empty (no weapon or shield among its
        /// colliders) and the main hand's weapon was resolved this tick.</summary>
        /// <summary>TEST 1046 ("add touching to crossbows"): the crossbow's stock and
        /// prod are solid to a hand that is not holding it nor pulling its string or
        /// a bolt (the palm stops, the fingers bend) - as drawn this tick.</summary>
        private static int CrossbowContacts(Hand h, int k, MatrixFrame from, Vec3 a, Vec3 b, float asked, float rest)
        {
            VrHand hand = h == _hands[(int)HandRole.Main] ? VrHandSlots.MainController : VrHandSlots.OffController;
            if (!VrCrossbow.Active || VrCrossbow.GripHeld(hand) || h.HasShield
                || !VrDrawnBow.TryBodyWorld(out Vec3 sa, out Vec3 sb, out float sr, out Vec3 pa, out Vec3 pb))
                return 0;

            float r = h.Colliders[k].Kind == Kind.Hand ? rest - OwnGive : rest;
            int added = 0;
            if (_contactCount < MaxContacts)
                added += CapsuleContact(k, from, a, b, asked, r, sa, sb, sr, OwnWeaponMat);
            if (_contactCount < MaxContacts)
                added += CapsuleContact(k, from, a, b, asked, r, pa, pb, CrossbowProdR, OwnWeaponMat);
            return added;
        }

        private static readonly float CrossbowProdR = Math.Max(0.005f, VrConfig.Float("xbow_touch_prod_r_m", 0.02f));

        /// <summary>TEST 1038: a weapon held to throw (javelin, throwing axe or knife) is
        /// solid like a melee one; bows and crossbows are not (the string and loading
        /// hands work at them), nor rocks (VrWeight's support hand goes under them).</summary>
        private static bool Thrown(WeaponComponentData usage) =>
            usage.WeaponClass == WeaponClass.Javelin || usage.WeaponClass == WeaponClass.ThrowingAxe
            || usage.WeaponClass == WeaponClass.ThrowingKnife;

        private static bool OwnWeaponSolid(Hand h, Hand main)
        {
            if (VrTwoHand.Active)
                h.OwnWait = true;
            if (!OwnWeapon || h == main || h.HasShield || !main.HaveOut
                || Stopwatch.GetTimestamp() - main.OutAt > Stopwatch.Frequency / 10 || VrTwoHand.Active)
                return false;

            for (int j = 0; j < h.Count; j++)
            {
                if (h.Colliders[j].Kind == Kind.Blade || h.Colliders[j].Kind == Kind.Shield)
                    return false;
            }

            // TEST 1037: a hand let go of the shaft is still in it - solid again only
            // once it is clear (pushed out of it, it popped to whichever side was nearer).
            if (h.OwnWait && h.HavePrev && InOwnWeapon(h, main))
                return false;
            h.OwnWait = false;
            return true;
        }

        private static bool InOwnWeapon(Hand h, Hand main)
        {
            for (int k = 0; k < h.Count; k++)
            {
                Collider col = h.Colliders[k];
                if (col.Kind != Kind.Hand && col.Kind != Kind.Finger)
                    continue;
                Vec3 a = h.Prev.TransformToParent(col.A), b = h.Prev.TransformToParent(col.B);
                for (int j = 0; j < main.Count; j++)
                {
                    Collider blade = main.Colliders[j];
                    if (blade.Kind != Kind.Blade)
                        continue;
                    Closest(a, b, main.Out.TransformToParent(blade.A), main.Out.TransformToParent(blade.B), out Vec3 x, out Vec3 y);
                    if ((x - y).Length < col.R + blade.R)
                        return true;
                }
            }

            return false;
        }

        private static readonly bool OwnWeapon = VrConfig.Bool("world_own_weapon", true);
        private const int SkinContacts = 6;
        private static readonly Vec3[] _skinAt = new Vec3[SkinContacts];
        private static readonly Vec3[] _skinN = new Vec3[SkinContacts];
        private static readonly float[] _skinD = new float[SkinContacts];
        private static readonly int[] _skinHorse = new int[SkinContacts];

        private static int CapsuleContact(int k, MatrixFrame from, Vec3 a, Vec3 b, float asked, float rest,
                                          Vec3 p, Vec3 q, float r, int mat)
        {
            if (!Closest(a, b, p, q, out Vec3 x, out Vec3 y))
                return 0;

            Vec3 gap = x - y;
            float distance = gap.Length;
            if (distance >= asked + r || distance < 1e-4f)
                return 0;

            Vec3 n = gap * (1f / distance);
            _contacts[_contactCount++] = new Contact
            {
                K = k,
                Local = from.TransformToLocal(x),
                N = n,
                Offset = Vec3.DotProduct(y + n * r, n),
                R = rest,
                Mat = mat,
            };
            return 1;
        }

        /// <summary>TEST 1032 ("the hand goes through the weapon when I push fast"):
        /// CapsuleContact against a capsule that moved from `was` to `now` (its ends
        /// in their frame). The side comes from where it WAS - a hand and blade that
        /// crossed axes within one tick were pushed out the far side - and the plane
        /// is carried rigidly onto where it is now. Pure, for the tests.</summary>
        internal static int MovingContact(int k, MatrixFrame from, Vec3 a, Vec3 b, float asked, float rest,
                                          MatrixFrame was, MatrixFrame now, Vec3 localA, Vec3 localB, float r, int mat)
        {
            Vec3 p0 = was.TransformToParent(localA), q0 = was.TransformToParent(localB);
            float moved = Math.Max((now.TransformToParent(localA) - p0).Length, (now.TransformToParent(localB) - q0).Length);
            if (!Closest(a, b, p0, q0, out Vec3 x, out Vec3 y))
                return 0;

            Vec3 gap = x - y;
            float distance = gap.Length;
            if (distance >= asked + r + moved || distance < 1e-4f || _contactCount >= MaxContacts)
                return 0;

            Vec3 n = now.rotation.TransformToParent(was.rotation.TransformToLocal(gap * (1f / distance)));
            Vec3 at = now.TransformToParent(was.TransformToLocal(y));
            _contacts[_contactCount++] = new Contact
            {
                K = k,
                Local = from.TransformToLocal(x),
                N = n,
                Offset = Vec3.DotProduct(at + n * r, n),
                R = rest,
                Mat = mat,
            };
            return 1;
        }

        /// <summary>TEST 873/875: whether any hand collider comes within reach of
        /// your own weapon or a horse on its way from `from` to `to` (the open-air
        /// gate asks only the engine).</summary>
        private static bool NearExtra(Hand h, MatrixFrame from, MatrixFrame to)
        {
            if (NearOwnLimbs(h, from, to))
                return true;

            Hand main = _hands[(int)HandRole.Main];
            bool weapon = OwnWeaponSolid(h, main);

            // TEST 1046: near the crossbow's stock or prod.
            if (VrCrossbow.Active && VrDrawnBow.TryBodyWorld(out Vec3 xa, out Vec3 xb, out float xr, out Vec3 pa, out Vec3 pb))
            {
                for (int k = 0; k < h.Count; k++)
                {
                    Collider col = h.Colliders[k];
                    if (col.Kind != Kind.Hand && col.Kind != Kind.Finger)
                        continue;
                    Vec3 a0 = from.TransformToParent(col.A), b0 = from.TransformToParent(col.B);
                    float reach = (to.origin - from.origin).Length + col.R + Skin + 0.05f;
                    Closest(a0, b0, xa, xb, out Vec3 x1, out Vec3 y1);
                    Closest(a0, b0, pa, pb, out Vec3 x2, out Vec3 y2);
                    if ((x1 - y1).Length < reach + xr || (x2 - y2).Length < reach + CrossbowProdR)
                        return true;
                }
            }

            if (!weapon && !VrHorseTouch.Any)
                return false;

            for (int k = 0; k < h.Count; k++)
            {
                Collider col = h.Colliders[k];
                if (col.Kind != Kind.Hand && col.Kind != Kind.Finger)
                    continue;

                Vec3 a0 = from.TransformToParent(col.A), b0 = from.TransformToParent(col.B);
                float reach = Math.Max((to.TransformToParent(col.A) - a0).Length, (to.TransformToParent(col.B) - b0).Length)
                              + col.R + Skin + 0.02f;
                for (int j = 0; weapon && j < main.Count; j++)
                {
                    Collider blade = main.Colliders[j];
                    if (blade.Kind != Kind.Blade)
                        continue;
                    Vec3 p = main.Out.TransformToParent(blade.A), q = main.Out.TransformToParent(blade.B);
                    // TEST 1032: a blade that swept past the hand this tick still wakes the solve.
                    float swept = h.HaveBladeWas
                        ? Math.Max((p - h.BladeWas.TransformToParent(blade.A)).Length, (q - h.BladeWas.TransformToParent(blade.B)).Length)
                        : 0f;
                    Closest(a0, b0, p, q, out Vec3 x, out Vec3 y);
                    if ((x - y).Length < reach + blade.R + swept)
                        return true;
                }

                // TEST 895/898: horses touch only the palm and fingers - in the saddle the
                // forearm by the neck woke the whole solve every frame.
                if (col.Kind == Kind.Hand && (k < h.PalmFrom || k >= h.PalmTo))
                    continue;

                foreach (VrHorseTouch.Capsule c in VrHorseTouch.Capsules)
                {
                    Closest(a0, b0, c.A, c.B, out Vec3 x, out Vec3 y);
                    if ((x - y).Length < reach + c.R)
                        return true;
                }

                if (VrHorseTouch.Nearest(a0, b0, reach, out _, out _, out _))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// TEST 861: YOUR OWN SHIELD IS SOLID TO YOUR WEAPON HAND - the whole of it:
        /// fist, forearm, guard, pommel and blade against the shield's rows and
        /// boss (TEST 642 stopped only the blade, from 12 cm past the hand, on a
        /// flat plate: the guard sank into the boss). Exact capsule against
        /// capsule, no engine query; the shield is where its hand was resolved.
        /// The panel's "Weapon hits my own shield" switches it with TEST 642.
        /// </summary>
        private static int OwnShieldContacts(Hand h, int k, MatrixFrame from, Vec3 a, Vec3 b, float asked, float rest)
        {
            Hand shield = _hands[(int)HandRole.Off];
            if (h == shield || !shield.HasShield || !shield.HaveOut || !VrCollide.OwnShield
                || Stopwatch.GetTimestamp() - shield.OutAt > Stopwatch.Frequency / 10)
                return 0;

            int added = 0;
            for (int j = 0; j < shield.Count && _contactCount < MaxContacts; j++)
            {
                Collider plate = shield.Colliders[j];
                if (plate.Kind != Kind.Shield)
                    continue;

                Vec3 p = shield.Out.TransformToParent(plate.A), q = shield.Out.TransformToParent(plate.B);
                if (!Closest(a, b, p, q, out Vec3 x, out Vec3 y))
                    continue;

                Vec3 gap = x - y;
                float distance = gap.Length;
                if (distance >= asked + plate.R || distance < 1e-4f)
                    continue;

                Vec3 n = gap * (1f / distance);
                _contacts[_contactCount++] = new Contact
                {
                    K = k,
                    Local = from.TransformToLocal(x),
                    N = n,
                    Offset = Vec3.DotProduct(y + n * plate.R, n),
                    R = rest,
                    Mat = OwnShieldMat,
                };
                added++;
            }

            return added;
        }

        /// <summary>TEST 861: whether any of this hand's colliders comes within
        /// reach of the player's own shield on its way from `from` to `to` - the
        /// open-air gate, which asks only the engine, cannot see it.</summary>
        private static bool NearOwnShield(Hand h, MatrixFrame from, MatrixFrame to)
        {
            Hand shield = _hands[(int)HandRole.Off];
            if (h == shield || !shield.HasShield || !shield.HaveOut || !VrCollide.OwnShield)
                return false;

            for (int k = 0; k < h.Count; k++)
            {
                Collider col = h.Colliders[k];
                Vec3 a0 = from.TransformToParent(col.A), b0 = from.TransformToParent(col.B);
                Vec3 a1 = to.TransformToParent(col.A), b1 = to.TransformToParent(col.B);
                float reach = Math.Max((a1 - a0).Length, (b1 - b0).Length) + col.R + Skin + 0.02f;
                for (int j = 0; j < shield.Count; j++)
                {
                    Collider plate = shield.Colliders[j];
                    if (plate.Kind != Kind.Shield)
                        continue;

                    Vec3 p = shield.Out.TransformToParent(plate.A), q = shield.Out.TransformToParent(plate.B);
                    Closest(a0, b0, p, q, out Vec3 x, out Vec3 y);
                    if ((x - y).Length < reach + plate.R)
                        return true;
                }
            }

            return false;
        }

        /// <summary>TEST 872: this hand's contacts within FingerPlaneM of their
        /// surface at the solved pose, as world planes (n.p = offset), nearly equal
        /// ones once.</summary>
        private static void KeepPlanes(Hand h, MatrixFrame c, long now)
        {
            h.Planes = 0;
            h.PlanesOwn = false;
            h.PlanesAt = now;
            for (int j = 0; j < _contactCount && h.Planes < MaxFingerPlanes; j++)
            {
                Contact ct = _contacts[j];
                if (h.Colliders[ct.K].Kind != Kind.Finger || Depth(ct, c) < -FingerPlaneM)
                    continue;

                bool same = false;
                for (int i = 0; i < h.Planes && !same; i++)
                    same = Vec3.DotProduct(h.PlaneN[i], ct.N) > 0.995f && Math.Abs(h.PlaneO[i] - ct.Offset) < 0.003f;
                if (same)
                    continue;

                h.PlanesOwn |= ct.Mat == OwnWeaponMat || ct.Mat == OwnLimbMat;
                h.PlaneN[h.Planes] = ct.N;
                h.PlaneO[h.Planes] = ct.Offset;
                h.Planes++;
            }
        }

        /// <summary>TEST 872: the surfaces round the hand on this controller, from
        /// its last solve (none if that is over 0.1 s old); their count.</summary>
        internal static int FingerPlanes(VrHand controller, Vec3[] n, float[] o)
        {
            Hand h = _hands[controller == VrHandSlots.MainController ? (int)HandRole.Main : (int)HandRole.Off];
            if (!Enabled || h.Planes == 0 || Stopwatch.GetTimestamp() - h.PlanesAt > Stopwatch.Frequency / 10)
                return 0;

            int count = Math.Min(h.Planes, Math.Min(n.Length, o.Length));
            Array.Copy(h.PlaneN, n, count);
            Array.Copy(h.PlaneO, o, count);
            return count;
        }

        /// <summary>The closest points x on a-b and y on p-q. Pure, for the tests.</summary>
        internal static bool Closest(Vec3 a, Vec3 b, Vec3 p, Vec3 q, out Vec3 x, out Vec3 y)
        {
            Vec3 d1 = b - a, d2 = q - p, r = a - p;
            float aa = Vec3.DotProduct(d1, d1), ee = Vec3.DotProduct(d2, d2), f = Vec3.DotProduct(d2, r);
            float s, t;
            if (aa < 1e-10f && ee < 1e-10f)
            {
                s = t = 0f;
            }
            else if (aa < 1e-10f)
            {
                s = 0f;
                t = Math.Max(0f, Math.Min(1f, f / ee));
            }
            else
            {
                float c = Vec3.DotProduct(d1, r);
                if (ee < 1e-10f)
                {
                    t = 0f;
                    s = Math.Max(0f, Math.Min(1f, -c / aa));
                }
                else
                {
                    float bb = Vec3.DotProduct(d1, d2);
                    float denom = aa * ee - bb * bb;
                    s = denom > 1e-10f ? Math.Max(0f, Math.Min(1f, (bb * f - c * ee) / denom)) : 0f;
                    t = (bb * s + f) / ee;
                    if (t < 0f)
                    {
                        t = 0f;
                        s = Math.Max(0f, Math.Min(1f, -c / aa));
                    }
                    else if (t > 1f)
                    {
                        t = 1f;
                        s = Math.Max(0f, Math.Min(1f, (bb - c) / aa));
                    }
                }
            }

            x = a + d1 * s;
            y = p + d2 * t;
            return true;
        }

        /// <summary>
        /// TEST 850, THE GUARD: the engine's meshes are one-sided, so a collider
        /// whose axis gets past a face - a contact missed for any reason - no
        /// longer sees that wall at all, and the hand is inside it for good (the
        /// "0 ticks inside" probe cannot see that either). Each collider end is
        /// swept from where it was to where it is going; a sweep that meets a
        /// surface stops the pose short of it, and the rest of the move slides
        /// across the way it was blocked. Coming out from behind a face is free
        /// (the face does not face the sweep). True if it held anything.
        /// </summary>
        private static bool Cross(Scene scene, Hand h, MatrixFrame from, ref MatrixFrame s)
        {
            float t = Crossing(scene, h, from, s, out int k, out Vec3 local, out Vec3 blocked);
            if (t >= 1f)
                return false;

            MatrixFrame stop = Lerp(from, s, t);
            Vec3 n = Facing(scene, h, h.Colliders[k], stop.TransformToParent(local), -blocked, out float lift, out int mat);
            stop.origin += n * lift;   // an oblique sweep stops it nearer than its radius
            Vec3 rest = s.origin - stop.origin;
            float into = Vec3.DotProduct(rest, n);
            if (into < 0f)
                rest -= n * into;

            if (rest.LengthSquared > 1e-8f)
            {
                MatrixFrame slid = stop;
                slid.origin += rest;
                float u = Crossing(scene, h, stop, slid, out int _, out Vec3 _, out Vec3 _);
                stop = u >= 1f ? slid : Lerp(stop, slid, u);
            }

            _crossed++;
            h.TouchKind = h.Colliders[k].Kind;
            h.TouchAt = _crossAt;
            h.TouchEnt = _crossEnt;
            h.TouchMat = mat;
            h.TouchN = n;
            h.TouchedNow = true;
            s = stop;
            return true;
        }

        /// <summary>The face a guarded point stopped at, as its outward normal:
        /// one small contact query round the point (now in front of it); the
        /// way back along the sweep if that finds nothing. `lift`: how much
        /// nearer the face than its radius the point is.</summary>
        private static Vec3 Facing(Scene scene, Hand h, Collider col, Vec3 p, Vec3 fallback, out float lift, out int mat)
        {
            mat = -1;
            const float Margin = 0.02f;
            float r = col.R + Skin + Margin;
            int n = Query(scene, h, p, p, r);
            Vec3 best = fallback;
            float deepest = 0f;
            for (int i = 0; i < n; i++)
            {
                Intersection hit = _hits[i];
                Vec3 normal = hit.IntersectionNormal;
                float length = normal.Length;
                if (!(length > 0.5f && length < 2f) || hit.Penetration <= deepest)
                    continue;

                normal *= 1f / length;
                if (!Plane(p, hit.IntersectionPoint, r, hit.Penetration, ref normal, out float _))
                    continue;

                deepest = hit.Penetration;
                best = normal;
                mat = HitMaterial(hit);
            }

            lift = Math.Max(0f, deepest - Margin);
            return best;
        }

        /// <summary>How far (0..1) from `from` to `to` every collider end can go
        /// before its sweep meets a surface, kept its radius off it; which
        /// collider end stopped first, and its sweep's direction.</summary>
        private static float Crossing(Scene scene, Hand h, MatrixFrame from, MatrixFrame to, out int which, out Vec3 at, out Vec3 blocked)
        {
            float t = 1f;
            which = 0;
            at = Vec3.Zero;
            blocked = Vec3.Zero;
            for (int k = 0; k < h.Count; k++)
            {
                Collider col = h.Colliders[k];
                if (col.Kind == Kind.Finger)
                    continue;
                for (int end = 0; end < 2; end++)
                {
                    // A split piece starts where the one before it ended.
                    if (end == 0 && k > 0 && (col.A - h.Colliders[k - 1].B).LengthSquared < 1e-6f)
                        continue;

                    Vec3 local = end == 0 ? col.A : col.B;
                    Vec3 p0 = from.TransformToParent(local);
                    Vec3 p1 = to.TransformToParent(local);
                    Vec3 d = p1 - p0;
                    float length = d.Length;

                    // Resting R off every surface, it cannot reach one in less.
                    if (length < 0.5f * col.R)
                        continue;

                    float thick = Math.Max(0.002f, 0.5f * col.R);
                    _rays++;
                    if (!scene.RayCastForClosestEntityOrTerrain(p0, p1, out float distance, out Vec3 _,
                                                                out WeakGameEntity entity, thick, Exclude)
                        || !(distance > 1e-3f) || distance >= length)
                        continue;   // a sweep that starts inside something has no side to keep

                    if (entity.IsValid ? Skip(entity, entity.Pointer, default(Intersection)) : Under(scene, p0))
                        continue;

                    float f = Math.Max(0f, (distance - (col.R + Skin - thick)) / length);
                    if (f < t)
                    {
                        t = f;
                        which = k;
                        at = local;
                        blocked = d * (1f / length);
                        _crossAt = p0 + blocked * distance;
                        _crossEnt = entity;
                        _crossedName = col.Kind + (entity.IsValid ? " at '" + (entity.Name ?? "?") + "'" : " at the terrain");
                    }
                }
            }

            return t;
        }

        /// <summary>Under the terrain already: a sweep up out of it is no crossing.</summary>
        private static bool Under(Scene scene, Vec3 p)
        {
            return _hasTerrain && scene.GetTerrainHeight(p.AsVec2) > p.z;
        }

        private static MatrixFrame Lerp(MatrixFrame a, MatrixFrame b, float t)
        {
            MatrixFrame m = a;
            m.origin = a.origin + (b.origin - a.origin) * t;
            m.rotation = VrWeight.Blend(a.rotation, b.rotation, t);
            return m;
        }

        /// <summary>
        /// The surface one contact stands for, as a plane: its normal out of the
        /// world (toward the collider's axis - TEST 830 found the engine's normal
        /// already faces that way and its point on the capsule's own surface) and
        /// its offset, from the engine's penetration of the asked capsule: the
        /// axis point x is `asked - penetration` off the surface. False for no
        /// penetration at all. Pure, for the tests.
        /// </summary>
        internal static bool Plane(Vec3 x, Vec3 p, float asked, float penetration, ref Vec3 normal, out float offset)
        {
            offset = 0f;
            if (float.IsNaN(penetration) || penetration <= 0f || penetration > asked + 0.6f)
                return false;

            if (Vec3.DotProduct(x - p, normal) < 0f)
                normal = -normal;

            offset = Vec3.DotProduct(x, normal) - (asked - penetration);
            return true;
        }

        /// <summary>The deepest held point first, a few times over the same set:
        /// each is re-measured on the moved pose, so one push that also clears
        /// another is not repeated. Then friction on the hand and the shield.
        /// True if anything held the pose back.</summary>
        private static bool Push(Hand h, MatrixFrame from, ref MatrixFrame c, MatrixFrame want, ref float impact)
        {
            int first = -1;
            float firstDepth = 0f;
            for (int it = 0; it < Iterations; it++)
            {
                int best = -1;
                float bestDepth = 0.0005f;
                for (int j = 0; j < _contactCount; j++)
                {
                    if (!BlocksHand(h, _contacts[j]))
                        continue;
                    float d = Depth(_contacts[j], c);
                    if (d > bestDepth)
                    {
                        bestDepth = d;
                        best = j;
                    }
                }

                if (best < 0)
                    break;

                if (first < 0)
                {
                    first = best;
                    firstDepth = bestDepth;
                }

                Respond(h, ref c, _contacts[best], bestDepth, want);
            }

            if (first < 0)
                return false;

            impact = Math.Max(impact, firstDepth);
            Contact ct = _contacts[first];
            h.TouchKind = h.Colliders[ct.K].Kind;
            h.TouchAt = c.TransformToParent(ct.Local) - ct.N * ct.R;
            h.TouchEnt = ct.Ent;
            h.TouchMat = ct.Mat;
            h.TouchN = ct.N;
            h.TouchedNow = true;
            if (Friction > 0f && h.Colliders[ct.K].Kind != Kind.Blade)
                c.origin -= Grip(from.TransformToParent(ct.Local), c.TransformToParent(ct.Local), ct.N, firstDepth, Friction);

            return true;
        }

        private static float Depth(Contact ct, MatrixFrame c)
        {
            return ct.R - (Vec3.DotProduct(c.TransformToParent(ct.Local), ct.N) - ct.Offset);
        }

        // Finger sensors and touches of our own weapon bend digits without steering the wrist.
        // TEST 916: your own weapon now holds the hand too (it may sink world_own_weapon_give_m).
        // TEST 921: and with world_own_limbs off the PALM still stops on it (not the
        // forearm) - an unheld palm went through the blade and took the fingers with it.
        private static bool BlocksHand(Hand h, Contact ct) =>
            h.Colliders[ct.K].Kind != Kind.Finger
            && (ct.Mat != OwnWeaponMat || OwnLimbsOn || (OwnPalm && ct.K >= h.PalmFrom && ct.K < h.PalmTo));

        private static readonly bool OwnPalm = VrConfig.Bool("world_own_weapon_palm", true);

        /// <summary>
        /// TEST 838, Coulomb friction: how much of a pressed point's slide along a
        /// surface (from `was` to `now`) to take back - all of it while the slide
        /// is within mu times how hard it was pressed (it grips), only that much
        /// once it is past (it drags). Pure, for the tests.
        /// </summary>
        internal static Vec3 Grip(Vec3 was, Vec3 now, Vec3 normal, float pressed, float mu)
        {
            Vec3 move = now - was;
            Vec3 slide = move - normal * Vec3.DotProduct(move, normal);
            float length = slide.Length;
            float hold = mu * Math.Max(0f, pressed);
            if (length < 1e-6f)
                return Vec3.Zero;

            return length <= hold ? slide : slide * (hold / length);
        }

        /// <summary>
        /// The user's rule: a blade touched from the side turns about the hand,
        /// and anything else - a thrust, a touch by the hilt, the hand, the shield
        /// - moves the hand out. TEST 838: the turn is only ever as much as keeps
        /// the weapon within world_turn_deg of the controller, and whatever it
        /// leaves moves the hand: one continuous response, so pushing harder
        /// never flips between the two (the "shake, then it goes through").
        /// </summary>
        private static void Respond(Hand h, ref MatrixFrame c, Contact ct, float depth, MatrixFrame want)
        {
            if (!BlocksHand(h, ct))
                return;
            Collider col = h.Colliders[ct.K];
            Vec3 x = c.TransformToParent(ct.Local);

            bool shield = col.Kind == Kind.Shield && (x - c.origin).Length > TurnFromM;
            if (shield || (col.Kind == Kind.Blade && TurnsOut(c, col, x, ct.N)))
            {
                MatrixFrame turned = c;
                VrCollide.Push(ref turned, x, ct.N, depth);
                Vec3 step = VrWeight.Between(c.rotation, turned.rotation);
                float share = TurnShare(VrWeight.Between(want.rotation, c.rotation).Length, step.Length,
                                        shield ? ShieldTurn : MaxTurn);
                turned = c;
                turned.rotation = VrWeight.Turn(c.rotation, step * share);

                // TEST 851: a plate pressed flat cannot turn out - the turn only
                // digs its other side in. Then the hand stops, as before.
                if (!shield || Worst(h, turned, Kind.Shield) < depth - 0.0005f)
                {
                    c = turned;
                    depth = Depth(ct, c);
                    if (depth <= 0.0005f)
                        return;
                }
            }

            c.origin += ct.N * depth;
        }

        /// <summary>The deepest any `kind` collider's contact sits at pose c.</summary>
        private static float Worst(Hand h, MatrixFrame c, Kind kind)
        {
            float worst = 0f;
            for (int j = 0; j < _contactCount; j++)
            {
                if (h.Colliders[_contacts[j].K].Kind == kind)
                    worst = Math.Max(worst, Depth(_contacts[j], c));
            }

            return worst;
        }

        /// <summary>How much of a turn `step` (rad) to take when the weapon is
        /// already `already` off the controller and may be at most `max`: all of
        /// it, part, or none. Pure, for the tests.</summary>
        internal static float TurnShare(float already, float step, float max)
        {
            if (step < 1e-6f)
                return 1f;

            return Math.Max(0f, Math.Min(1f, (max - already) / step));
        }

        /// <summary>Whether a blade touch can be turned out of: across the blade,
        /// and further out than world_turn_from_m. Pure, for the tests.</summary>
        internal static bool TurnsOut(MatrixFrame c, Vec3 a, Vec3 b, Vec3 x, Vec3 normal, float axialCos, float turnFrom)
        {
            Vec3 axis = c.rotation.TransformToParent(b - a);
            float length = axis.Length;
            if (length < 1e-4f)
                return false;

            axis *= 1f / length;
            return (x - c.origin).Length > turnFrom && Math.Abs(Vec3.DotProduct(axis, normal)) < axialCos;
        }

        private static bool TurnsOut(MatrixFrame c, Collider col, Vec3 x, Vec3 normal)
        {
            return TurnsOut(c, col.A, col.B, x, normal, AxialCos, TurnFromM);
        }

        /// <summary>Held more than world_break_m off its controller for
        /// world_break_s: time to re-seat it.</summary>
        private static bool Stuck(Hand h, MatrixFrame s, MatrixFrame want, long now)
        {
            if ((s.origin - want.origin).Length <= SeatM)
            {
                h.SeatSince = 0;
                return false;
            }

            if (h.SeatSince == 0)
            {
                h.SeatSince = now;
                return false;
            }

            if (now - h.SeatSince < (long)(SeatS * Stopwatch.Frequency))
                return false;

            h.SeatSince = 0;
            return true;
        }

        /// <summary>
        /// TEST 838: the controller's pose, moved back along the line from this
        /// arm's shoulder to it until short of the first thing on that line - a
        /// pose on the body's side of every wall, wherever the controller went.
        /// The shoulder is inside the agent's own capsule, which the engine keeps
        /// out of walls.
        /// </summary>
        private static bool Seat(Scene scene, Hand h, Agent player, MatrixFrame want, out MatrixFrame seat)
        {
            seat = want;
            if (!h.HaveShoulder)
                return false;

            Vec3 shoulder = h.Shoulder + (player.Position - h.ShoulderAgent);
            Vec3 line = want.origin - shoulder;
            float length = line.Length;
            if (length < 0.05f)
                return true;

            float thick = Math.Max(0.005f, h.HandR);
            if (!scene.RayCastForClosestEntityOrTerrain(shoulder, want.origin, out float distance, out Vec3 _,
                                                        out WeakGameEntity _, thick, Exclude)
                || distance >= length)
                return true;

            // Started inside something (a shoulder leaning into a wall): no line
            // to trust.
            if (!(distance > 1e-3f))
                return false;

            seat.origin = shoulder + line * (Math.Max(0f, distance - Skin) / length);
            return true;
        }

        /// <summary>TEST 854: this tick's blade touch, if it is a thrust into soft
        /// ground, starts the stab: the tip's entry point and line are kept.</summary>
        private static void StartStab(Scene scene, Mission mission, Agent player, Hand h, VrHandSlot slot,
                                      MatrixFrame want, MatrixFrame s, float dt, long now)
        {
            if (!StabOn || !h.CanStab || !h.TouchedNow || h.TouchKind != Kind.Blade || h.TouchEnt.IsValid
                || dt <= 1e-4f || player.MountAgent != null || now < h.StabNextAt)
                return;

            Vec3 tip = want.TransformToParent(h.BladeB);
            Vec3 axis = tip - want.TransformToParent(h.BladeA);
            float length = axis.Length;
            if (length < 0.2f || (h.TouchAt - s.TransformToParent(h.BladeB)).Length > StabTipM)
                return;

            axis *= 1f / length;
            Vec3 moved = (tip - h.WantPrev.TransformToParent(h.BladeB)) * (1f / dt);
            float speed = Vec3.DotProduct(moved, axis);
            float side = (moved - axis * speed).Length;
            if (!StabStarts(axis, h.TouchN, speed, Vec3.DotProduct(h.TouchAt - tip, h.TouchN), side))
                return;

            int material = !OnGround(scene, h.TouchAt) || h.TouchMat <= OwnShieldMat ? -1 : h.TouchMat >= 0 ? h.TouchMat : TerrainMaterialIndex(scene, h.TouchAt);
            if (material < 0 || (PhysicsMaterial.GetFlagsAtIndex(material) & PhysicsMaterialFlags.DontStickMissiles) != 0)
                return;

            // TEST 859: the weapon's pose as it went in is its pose until it comes
            // out - it only slides along its own line.
            Vec3 line = s.TransformToParent(h.BladeB) - s.TransformToParent(h.BladeA);
            h.Stabbed = true;
            h.StabEntry = h.TouchAt;
            h.StabMat = PhysicsMaterial.GetNameAtIndex(material);
            h.StabAxis = line.LengthSquared > 1e-6f ? line.NormalizedCopy() : axis;
            h.StabRot = s.rotation;
            h.StabPullOff = 0f;
            h.HavePlantMesh = false;
            h.StabDepth = 0f;
            h.StabAt = now;
            h.SoundAt = now;
            _stabs++;
            try
            {
                VrCombatSound.Surface(mission, h.TouchAt, h.BladeSound, PhysicsMaterial.GetNameAtIndex(material), player.Index);
                Dust(h, mission, "missile", PhysicsMaterial.GetNameAtIndex(material), h.TouchAt, h.TouchN, speed);
                NativeMethods.bvr_trigger_haptic((int)slot.Controller, Math.Min(1f, 0.5f + speed / 6f), 0.04f);
            }
            catch (Exception)
            {
                // Feedback is never worth a throw.
            }

            if (Probe && _stabs <= 5)
                VrLog.Info(string.Format(CultureInfo.InvariantCulture,
                    "TEST 854 stab: your {0} blade went into '{1}' at {2:F1} m/s, {3:F0} deg off straight in.",
                    slot.Role, PhysicsMaterial.GetNameAtIndex(material), speed,
                    Math.Acos(Math.Min(1f, Vec3.DotProduct(axis, -h.TouchN))) / DegToRad));
        }

        /// <summary>TEST 854/893: a blade along `axis`, its controller tip moving
        /// `speed` m/s along it and `press` m past a surface of normal n, goes in:
        /// within world_stab_deg of straight in, and fast enough or pushed deep
        /// enough. TEST 922: and moving like a thrust - the tip's speed across the
        /// blade (`side`, m/s) within world_stab_move_deg of its speed along it, or
        /// under world_stab_side_mps for a slow push. A swing into the ground moves
        /// the tip mostly across the blade; it stuck in as if stabbed. TEST 929: loose
        /// (60 deg, 1 m/s) - 922's 35 deg / 0.4 m/s also turned away angled VR thrusts,
        /// so a stab went in on one try and not the next. Only a swing is refused. Pure.</summary>
        internal static bool StabStarts(Vec3 axis, Vec3 n, float speed, float press, float side) =>
            Vec3.DotProduct(axis, -n) >= StabCos && speed > -0.05f && (speed >= StabMps || press >= StabPressM)
            && side <= Math.Max(StabSideMps, speed * StabMoveTan);

        private static readonly float StabMoveTan =
            (float)Math.Tan(Math.Max(1f, Math.Min(80f, VrConfig.Float("world_stab_move_deg", 60f))) * DegToRad);
        private static readonly float StabSideMps = Math.Max(0f, VrConfig.Float("world_stab_side_mps", 1.0f));

        /// <summary>TEST 854/859: one tick in the ground - the weapon frozen in the
        /// pose it went in with (no tilt, no twist), its tip as deep as the soil
        /// lets the controller push it. False when it came out (pulled back, or
        /// torn free - then it glides back to the controller).</summary>
        private static bool Stab(Hand h, VrHandSlot slot, Agent player, MatrixFrame want, float dt, long now, ref MatrixFrame s)
        {
            // TEST 1632: the hold changed under a planted weapon (its side turned) - fit again.
            if (h.HavePlantMesh && h.HaveMeshLocal && h.MeshStamp != h.FitStamp)
                Fit(h, want, slot.Role);

            float maxDepth = Math.Min(StabMaxM, (h.BladeB - h.BladeA).Length - TurnFromM);
            Vec3 grip = want.TransformToParent(h.BladeA) - h.StabEntry;
            float lateral = (grip - h.StabAxis * Vec3.DotProduct(grip, h.StabAxis)).Length;
            float target = Vec3.DotProduct(want.TransformToParent(h.BladeB) - h.StabEntry, h.StabAxis) + h.StabPullOff;
            if (lateral > StabBreakM || player.MountAgent != null || maxDepth <= 0f)
            {
                h.Stabbed = false;
                h.Ghost = true;   // torn out: glide back, solid again once clear
                h.StabNextAt = now + (long)(StabGapS * Stopwatch.Frequency);
                return false;
            }

            float was = h.StabDepth;
            float goal = Held(was, Math.Min(target, maxDepth), StabHoldM);
            float tau = goal > was ? StabSinkS : StabPullS;
            h.StabDepth = dt > 0f ? was + (goal - was) * (1f - (float)Math.Exp(-dt / tau)) : was;
            // TEST 899: drawn out = the CONTROLLER's tip back out of the soil (and not
            // in the first StabGapS). 854 asked the held depth, which the soil's static
            // friction keeps at 0 until a push passes world_stab_hold_m - so a fresh
            // stab ended the very next frame and began again: 48 stabs in 5 s, each
            // with its sound and dust burst - the hitch.
            if (h.StabDepth <= 0.003f && target < -StabOutM && now - h.StabAt > (long)(StabGapS * Stopwatch.Frequency))
            {
                h.StabNextAt = now + (long)(StabGapS * Stopwatch.Frequency);
                // Drawn back out: a puff where it comes out, and (TEST 862) the
                // weapon eases back into the hand's own grip rather than snapping.
                h.Stabbed = false;
                h.SlowUntil = now + (long)(3f * StabReturnS * Stopwatch.Frequency);
                Mission mission = Mission.Current;
                Dust(h, mission, "missile", h.StabMat, h.StabEntry, -h.StabAxis, 0f);
                return false;
            }

            s = Frozen(want, h.StabRot, h.BladeB, h.StabEntry, h.StabAxis, Math.Max(0f, h.StabDepth));

            // The soil's drag in the hand while it moves.
            float rate = dt > 0f ? Math.Abs(h.StabDepth - was) / dt : 0f;
            if (rate > 0.05f && now >= h.StabBuzzAt)
            {
                h.StabBuzzAt = now + Stopwatch.Frequency / 20;
                try { NativeMethods.bvr_trigger_haptic((int)slot.Controller, Math.Max(0.1f, Math.Min(0.5f, rate / 1.5f)), 0.03f); }
                catch (Exception) { }
            }

            return true;
        }

        /// <summary>TEST 1632: a planted weapon taken back - the hand's stuck pose is the one
        /// that draws its meshes exactly where they stand (moved along the plant's line by
        /// how far it has sunk or come up since), whatever grip or hand took it. 1546-1631
        /// rebuilt it from each hold's measured blade line (a box through tilted meshes), so
        /// each grip stood the weapon somewhere else, and another hand got the planting
        /// hand's turn and tore free. A hand turned over 90 deg from that pose takes the
        /// other side once (VrSkinnedWeapon.ForceSide), fitted again at its next measure.</summary>
        private static void Fit(Hand h, MatrixFrame want, HandRole role)
        {
            MatrixFrame mesh = h.PlantMesh;
            mesh.origin += h.PlantAxis * (h.StabDepth - h.PlantDepth);
            MatrixFrame fit = mesh.TransformToParent(h.MeshLocal.TransformToLocalNonOrthogonal(MatrixFrame.Identity));
            // TEST 1634: the weapon never turns (1633 rolled it to the hand - owner: "fixed").
            // A turned-over hand matches its line but not its edge (TEST 1506's reversed end is
            // rolled 180 about the shaft): the HOLD takes that half turn about the shaft in the
            // fist (VrSkinnedWeapon.ToggleShaftRoll), so the hand sits half a turn round the
            // handle and the meshes stay exactly where they stand.
            MatrixFrame rolled = AboutLine(mesh.rotation.u.NormalizedCopy(), (float)Math.PI, mesh.origin).TransformToParent(fit);
            bool roll = VrWeight.Between(want.rotation, rolled.rotation).Length
                        < VrWeight.Between(want.rotation, fit.rotation).Length;
            if (roll)
            {
                fit = rolled;
                VrSkinnedWeapon.ToggleShaftRoll(role);
            }
            Vec3 line = fit.TransformToParent(h.BladeB) - fit.TransformToParent(h.BladeA);
            h.FitStamp = h.MeshStamp;
            if (line.LengthSquared < 1e-6f)
                return;

            h.StabRot = fit.rotation;
            h.StabAxis = line.NormalizedCopy();
            h.StabEntry = fit.TransformToParent(h.BladeB) - h.StabAxis * h.StabDepth;
            // TEST 1631: pulled out from where the hand closed, not from the controller's tip.
            h.StabPullOff = h.StabDepth - Vec3.DotProduct(want.TransformToParent(h.BladeB) - h.StabEntry, h.StabAxis);
            float turn = VrWeight.Between(want.rotation, fit.rotation).Length;
            bool other = !h.SideTried && turn > (float)Math.PI * 0.5f;
            VrLog.Info(string.Format(CultureInfo.InvariantCulture,
                "TEST 1634: {0} hand fitted to the planted weapon{1} - {2:F0} deg from the controller, its tip {3:F3} m off the stuck depth{4}.",
                role, roll ? " (hold half a turn round the handle)" : string.Empty, turn / DegToRad, -h.StabPullOff, other ? "; turned over - the other side" : string.Empty));
            if (other)
            {
                h.SideTried = true;
                VrSkinnedWeapon.ForceSide(role);   // fitted again once the new side is measured
            }
            else
            {
                VrThrow.Fitted(role);   // TEST 1635: the hand's copy is drawn on the planted spot from now
            }
        }

        /// <summary>A turn of `angle` about the line through `at` along unit `axis`.</summary>
        private static MatrixFrame AboutLine(Vec3 axis, float angle, Vec3 at)
        {
            Mat3 m = Mat3.Identity;
            m.RotateAboutAnArbitraryVector(axis, angle);
            return new MatrixFrame(m, at - m.TransformToParent(at));
        }

        /// <summary>TEST 859: the stuck weapon - turned as it went in, its tip
        /// (b, in the target's frame) `depth` past the entry along the entry line.
        /// Pure, for the tests.</summary>
        internal static MatrixFrame Frozen(MatrixFrame want, Mat3 rotation, Vec3 b, Vec3 entry, Vec3 axis, float depth)
        {
            MatrixFrame s = want;
            s.rotation = rotation;
            s.origin += entry + axis * depth - s.TransformToParent(b);
            return s;
        }

        /// <summary>
        /// TEST 857: LIGHT PROPS MOVE. A body with live physics (a barrel, a crate,
        /// a bucket the engine simulates) of at most world_push_kg_max is still
        /// solid, but it is pushed: a knock on landing (its mass x the hand's
        /// speed x world_push_knock, capped at 4 m/s), and while pressed, a force
        /// of world_push_accel per full world_push_full_m the controller is
        /// pushed past it - so it slides away and the hand follows it.
        /// </summary>
        private static void Shove(Hand h, MatrixFrame want, MatrixFrame s, float speed)
        {
            if (!PushOn || !h.TouchEnt.IsValid)
                return;

            try
            {
                WeakGameEntity body = h.TouchEnt;
                if (!_pushable.TryGetValue(body.Pointer, out float mass))
                {
                    mass = body.HasDynamicRigidBody() ? body.GetMass() : 0f;
                    if (!(mass > 0f && mass <= PushMaxKg))
                        mass = 0f;
                    _pushable[body.Pointer] = mass;
                    if (Probe && mass > 0f)
                        VrLog.Info(string.Format(CultureInfo.InvariantCulture,
                            "TEST 857 push: '{0}' is a {1:F1} kg physics prop - it moves when pushed.", body.Name ?? "?", mass));
                }

                if (mass <= 0f || !body.HasDynamicRigidBodyAndActiveSimulation())
                    return;

                Vec3 local = body.GetGlobalFrame().TransformToLocal(h.TouchAt);
                float pressed = Math.Max(0f, Vec3.DotProduct(s.origin - want.origin, h.TouchN));
                if (!h.Touching && speed > 0.3f)
                    body.ApplyGlobalForceAtLocalPosToDynamicBody(local, -h.TouchN * (mass * Math.Min(4f, speed) * PushKnock),
                        GameEntityPhysicsExtensions.ForceMode.Impulse);
                if (pressed > 0.005f)
                    body.ApplyGlobalForceAtLocalPosToDynamicBody(local,
                        -h.TouchN * (mass * PushAccel * Math.Min(1f, pressed / PushFullM)),
                        GameEntityPhysicsExtensions.ForceMode.Force);
                _pushes++;
            }
            catch (Exception)
            {
                // A shove is never worth a throw.
            }
        }

        private static readonly bool PushOn = VrConfig.Bool("world_push", true);
        private static readonly float PushMaxKg = Math.Max(0f, VrConfig.Float("world_push_kg_max", 40f));
        private static readonly float PushKnock = Math.Max(0f, VrConfig.Float("world_push_knock", 0.5f));
        private static readonly float PushAccel = Math.Max(0f, VrConfig.Float("world_push_accel", 12f));
        private static readonly float PushFullM = Math.Max(0.01f, VrConfig.Float("world_push_full_m", 0.15f));
        private static readonly Dictionary<UIntPtr, float> _pushable = new Dictionary<UIntPtr, float>();
        private static int _pushes;

        /// <summary>TEST 858: the agent entity's frame the arm solve works in (set
        /// by VrWeaponHands just before it).</summary>
        internal static MatrixFrame AgentFrame;

        private static readonly bool ArmOn = VrConfig.Bool("world_arms", true);

        /// <summary>TEST 860: the forearm as a collider of its hand, from the wrist
        /// out this share of the way to the elbow (the elbow end is the arm pole's).</summary>
        private static readonly bool ForearmOn = VrConfig.Bool("world_forearm", true);

        /// <summary>TEST 916 ("never see my hand clip through my weapon"): a held
        /// weapon stops on your other hand's palm, fingers, forearm and upper arm
        /// and slips off them (turns about its grip, slides, no friction), and that
        /// hand stops on the weapon, sinking at most world_own_weapon_give_m - so the
        /// weapon does most of the giving and the hand only moves slightly.
        /// TEST 920: off by default on request ("disable the arm collision with
        /// weapons"); fingers still bend on touching the weapon (world_own_weapon).</summary>
        private static readonly bool OwnLimbsOn = VrConfig.Bool("world_own_limbs", false);
        private static readonly float OwnGive = Math.Max(0f, VrConfig.Float("world_own_weapon_give_m", 0.004f));

        /// <summary>TEST 924 ("the weapon pushes the hand with stutter"): against your
        /// own weapon the hand eases out over world_own_weapon_smooth_ms and may lag
        /// up to world_own_weapon_sink_m into it on the way - not all at once each
        /// tick, which followed every wobble of the moving blade.
        /// TEST 1032: sink 6 mm - a drawn hand 12 mm in (+4 mm give) sat within a
        /// hair of the blade's axis, where a fast push picks the far side.
        /// TEST 1030 ("the weapon pushes and bends the hand heavy and very smooth"): 130 ms.</summary>
        private static readonly float OwnSmoothS = Math.Max(0f, VrConfig.Float("world_own_weapon_smooth_ms", 130f)) * 0.001f;
        private static readonly float OwnSink = Math.Max(0f, VrConfig.Float("world_own_weapon_sink_m", 0.006f));

        /// <summary>TEST 924 ("let the hand push the weapon a little"): the off palm
        /// held out of your weapon pushes it back - world_own_weapon_yield of how far
        /// the controller is pressed in, at most world_own_weapon_yield_max_m at the
        /// touch, eased over world_own_weapon_yield_ms. The weapon turns about the main
        /// grip (moves, for a touch at the grip).
        /// TEST 1030 ("push and bend the weapon, heavy and very smooth, slightly hard"):
        /// share 0.5 of the overlap (TEST 1031: the whole overlap - the hand takes the
        /// rest), up to 0.15 m, on a critically damped spring of 120 ms - it starts
        /// slow and settles without a kink, like a heavy thing.
        /// TEST 1033 ("the hand is pushed too easily; bending the weapon lags"): share
        /// 0.7 (the hand takes 0.3), spring 60 ms.</summary>
        private static readonly float YieldShare = Math.Max(0f, Math.Min(0.9f, VrConfig.Float("world_own_weapon_yield", 0.7f)));
        private static readonly float YieldMaxM = Math.Max(0f, VrConfig.Float("world_own_weapon_yield_max_m", 0.15f));
        private static readonly float YieldS = Math.Max(0.005f, VrConfig.Float("world_own_weapon_yield_ms", 60f) * 0.001f);
        private static Vec3 _yieldGoal, _yield, _yieldVel, _yieldLocal;
        private static long _yieldGoalAt, _yieldAt;
        private const int MaxLimbs = 6;
        private static readonly float ForearmShare = Math.Max(0.2f, Math.Min(1f, VrConfig.Float("world_forearm_share", 0.8f)));
        private static readonly float ArmUpperR = Math.Max(0.01f, VrConfig.Float("world_arm_upper_r", 0.05f));
        private static readonly float ArmForeR = Math.Max(0.01f, VrConfig.Float("world_arm_fore_r", 0.035f));
        private static readonly float ArmPoleM = Math.Max(0.005f, VrConfig.Float("world_arm_pole_m", 0.04f));
        private static readonly float ArmEaseS = Math.Max(0.001f, VrConfig.Float("world_arm_ease_ms", 80f) * 0.001f);
        private static readonly Vec3[] _armElbow = new Vec3[2];
        private static readonly bool[] _armHave = new bool[2];
        private static readonly Vec3[] _armPole = new Vec3[2];
        private static readonly float[] _armWeight = new float[2];
        private static readonly long[] _armAt = new long[2];

        /// <summary>TEST 858: where the arm solve put this elbow (entity space).</summary>
        internal static void ArmSolved(int side, Vec3 elbow)
        {
            _armElbow[side] = elbow;
            _armHave[side] = true;
        }

        /// <summary>
        /// TEST 858: ARMS AGAINST THE WORLD. Last tick's upper arm and forearm, as
        /// capsules from this tick's shoulder through last tick's elbow to this
        /// tick's wrist, asked against the world. A touch gives the elbow a pull
        /// away from the surface, across the shoulder-to-wrist line - the elbow
        /// swings off a wall at your side, the hand stays where the hand resolve
        /// put it. Weighted by how far the arm is pressed in (full at
        /// world_arm_pole_m) and eased over world_arm_ease_ms.
        /// </summary>
        internal static bool ArmPole(int side, Vec3 shoulder, Vec3 wrist, out Vec3 pole, out float weight)
        {
            pole = Vec3.Zero;
            weight = 0f;
            if (!Enabled || _broken || !ArmOn || side < 0 || side > 1)
                return false;

            Mission mission = Mission.Current;
            if (mission?.Scene == null || mission.MainAgent == null || !_armHave[side])
                return false;

            try
            {
                long now = Stopwatch.GetTimestamp();
                float dt = _armAt[side] == 0 ? 0f : Math.Min(0.1f, (float)((now - _armAt[side]) / (double)Stopwatch.Frequency));
                _armAt[side] = now;

                MatrixFrame f = AgentFrame;
                Vec3 s = f.TransformToParent(shoulder), e = f.TransformToParent(_armElbow[side]), w = f.TransformToParent(wrist);
                Vec3 best = Vec3.Zero;
                float deepest = 0f;
                Hand h = _hands[0];
                for (int part = 0; part < 2; part++)
                {
                    int n = part == 0 ? Query(mission.Scene, h, s, e, ArmUpperR) : Query(mission.Scene, h, e, w, ArmForeR);
                    for (int i = 0; i < n; i++)
                    {
                        Intersection hit = _hits[i];
                        float length = hit.IntersectionNormal.Length;
                        if (hit.Penetration > deepest && length > 0.5f && length < 2f)
                        {
                            deepest = hit.Penetration;
                            best = hit.IntersectionNormal * (1f / length);
                        }
                    }
                }

                float want = 0f;
                Vec3 across = Vec3.Zero;
                if (deepest > 0f)
                {
                    Vec3 axis = (wrist - shoulder).NormalizedCopy();
                    Vec3 local = f.rotation.TransformToLocal(best);
                    across = local - axis * Vec3.DotProduct(local, axis);
                    if (across.Length > 0.2f)
                    {
                        across = across.NormalizedCopy();
                        want = Math.Min(1f, deepest / ArmPoleM) * 0.9f;
                    }
                }

                float a = dt > 0f ? 1f - (float)Math.Exp(-dt / ArmEaseS) : 1f;
                if (want > 0f)
                    _armPole[side] = _armWeight[side] > 0.01f ? (_armPole[side] + (across - _armPole[side]) * a).NormalizedCopy() : across;
                _armWeight[side] += (want - _armWeight[side]) * a;

                pole = _armPole[side];
                weight = _armWeight[side];
                return weight > 0.01f && pole.LengthSquared > 0.5f;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>TEST 856: where the soil lets a blade sitting `was` deep go
        /// when the controller asks for `asked`: nowhere within `hold` of it,
        /// beyond that only the excess. Pure, for the tests.</summary>
        internal static float Held(float was, float asked, float hold)
        {
            if (asked > was + hold)
                return asked - hold;
            if (asked < was - hold)
                return asked + hold;
            return was;
        }

        /// <summary>TEST 856: let go of a stuck weapon - its stab, handed to the
        /// planted copy (VrThrow). False when this hand's weapon is not stuck.</summary>
        internal static bool TakePlant(HandRole role, out Vec3 entry, out Vec3 axis, out float depth, out Mat3 rotation,
                                       out Vec3 bladeA, out Vec3 bladeB)
        {
            Hand h = _hands[(int)role];
            entry = h.StabEntry;
            axis = h.StabAxis;
            depth = h.StabDepth;
            rotation = h.StabRot;
            bladeA = h.BladeA;
            bladeB = h.BladeB;
            if (!h.Stabbed)
                return false;

            h.Stabbed = false;
            h.Ghost = false;
            return true;
        }

        /// <summary>TEST 856: a planted weapon caught back - it is still in the
        /// ground: the hand holds it stuck until it is pulled out.</summary>
        internal static void Restick(HandRole role, Vec3 entry, Vec3 axis, float depth, Mat3 rotation, bool sameGrip,
                                     MatrixFrame plantMesh)
        {
            Hand h = _hands[(int)role];
            h.HavePlantMesh = true;     // TEST 1632
            h.PlantMesh = plantMesh;
            h.PlantAxis = axis;
            h.PlantDepth = depth;
            h.SideTried = false;
            h.FitStamp = int.MinValue;
            h.PendingStab = true;
            // TEST 1630: the other grip turns the hand onto the entry line from where it is (TEST 862).
            h.PendingRot = sameGrip;
            h.StabRot = rotation;   // TEST 862: exactly as it was left standing
            h.PendingAt = Stopwatch.GetTimestamp();
            h.StabEntry = entry;
            h.StabAxis = axis;
            h.StabDepth = depth;
        }

        /// <summary>TEST 1630 (from 1553): which way the hand closes on a planted weapon - the
        /// plant's hand-local blade through the plant's stuck hand turn vs through the hand
        /// now. Above zero: the plant's own grip; below: the hand is turned over. TEST 1500's
        /// drawn-frame test misjudged planted weapons (1542 cos 0.99, 1552 cos 0.88).</summary>
        internal static float PlantGripCos(HandRole role, Mat3 plantRot, Vec3 bladeA, Vec3 bladeB)
        {
            Hand h = _hands[(int)role];
            Vec3 local = bladeB - bladeA;
            if (!h.HaveOut || local.LengthSquared < 1e-4f || Stopwatch.GetTimestamp() - h.OutAt > Stopwatch.Frequency / 10)
                return 1f;
            Vec3 then = plantRot.TransformToParent(local).NormalizedCopy();
            Vec3 now = h.Out.rotation.TransformToParent(local).NormalizedCopy();
            return Vec3.DotProduct(then, now);
        }

        /// <summary>The world rotation vector turning unit `from` onto unit `to`.</summary>
        private static Vec3 Rotation(Vec3 from, Vec3 to)
        {
            Vec3 axis = Vec3.CrossProduct(from, to);
            float sin = axis.Length;
            if (sin < 1e-6f)
                return Vec3.Zero;

            return axis * ((float)Math.Atan2(sin, Vec3.DotProduct(from, to)) / sin);
        }

        /// <summary>TEST 851: the drawn correction off the controller - offset and
        /// turn - eased over world_smooth_ms. What pushes it out of a surface is
        /// taken at once (Ease never lets it fall short along that push), so it
        /// stays outside; what slides along the surface, and the let-go back onto
        /// the controller, glide instead of jumping facet to facet.</summary>
        private static void Smooth(Hand h, MatrixFrame want, ref MatrixFrame s, float dt, float tau)
        {
            Vec3 off = s.origin - want.origin;
            Vec3 turn = VrWeight.Between(want.rotation, s.rotation);
            if (tau <= 0f || dt <= 0f)
            {
                h.SmoothOff = off;
                h.SmoothTurn = turn;
                return;
            }

            if (off.LengthSquared < 1e-12f && turn.LengthSquared < 1e-12f
                && h.SmoothOff.LengthSquared < 1e-8f && h.SmoothTurn.LengthSquared < 1e-8f)
            {
                h.SmoothOff = h.SmoothTurn = Vec3.Zero;
                return;
            }

            // TEST 914: touching, the slide eases slower and small facets may sink a hair.
            // TEST 924: our own weapon is softer still - it pushes, it does not pop.
            bool sliding = h.TouchedNow;
            bool own = sliding && h.TouchMat == OwnWeaponMat;
            float a = 1f - (float)Math.Exp(-dt / (own ? Math.Max(tau, OwnSmoothS) : sliding ? Math.Max(tau, SlideS) : tau));
            h.SmoothOff = EaseSoft(h.SmoothOff, off, a, own ? OwnSink : sliding ? SlideSink : 0f);
            // TEST 1031: your own weapon bends the wrist eased all the way - Ease's
            // instant catch-up made Bend's halving steps a per-tick jitter.
            h.SmoothTurn = own ? h.SmoothTurn + (turn - h.SmoothTurn) * a : Ease(h.SmoothTurn, turn, a);
            s.origin = want.origin + h.SmoothOff;
            s.rotation = VrWeight.Turn(want.rotation, h.SmoothTurn);
        }

        /// <summary>TEST 924: the main hand's target with the off palm's push on the
        /// weapon eased in (and out once nothing pushes - a push older than 0.1 s).</summary>
        private static void Yield(ref MatrixFrame world, long now)
        {
            float dt = _yieldAt == 0 ? 0f : Math.Min(0.1f, (float)((now - _yieldAt) / (double)Stopwatch.Frequency));
            _yieldAt = now;
            Vec3 goal = now - _yieldGoalAt < Stopwatch.Frequency / 10 ? _yieldGoal : Vec3.Zero;
            if (dt > 0f)
                VrWeight.Spring(ref _yield, ref _yieldVel, goal, 1f / YieldS, 1f, dt, true);
            if (_yield.LengthSquared < 1e-10f && goal.LengthSquared < 1e-10f)
            {
                _yield = _yieldVel = Vec3.Zero;
                return;
            }

            world = Yielded(world, world.TransformToParent(_yieldLocal), _yield);
        }

        /// <summary>TEST 924: a weapon held at `grip` whose point `at` is pushed by
        /// `push` - turned about the grip so that point moves by the push's part
        /// across the blade; moved whole when the push is at the grip. Pure, for the
        /// tests.</summary>
        internal static MatrixFrame Yielded(MatrixFrame grip, Vec3 at, Vec3 push)
        {
            Vec3 r = at - grip.origin;
            float rr = r.LengthSquared;
            if (rr < 0.12f * 0.12f)
            {
                grip.origin += push;
                return grip;
            }

            grip.rotation = VrWeight.Turn(grip.rotation, Vec3.CrossProduct(r, push) * (1f / rr));
            return grip;
        }

        /// <summary>TEST 913: the hand turned about the touch point so its wrist
        /// goes part of the way back toward the controller's - halved until it
        /// digs nothing deeper than it was, and never past world_turn_deg.</summary>
        private static void Bend(Hand h, MatrixFrame want, ref MatrixFrame s)
        {
            if (BendShare <= 0f || BendMax <= 0f || !h.HaveWrist || (h.TouchKind != Kind.Hand && h.TouchKind != Kind.Blade))
                return;

            Vec3 x = h.TouchAt;
            Vec3 v = BendTurn(x, s.TransformToParent(h.Wrist), want.TransformToParent(h.Wrist), BendShare, BendMax);
            if (v.LengthSquared < 1e-8f)
                return;

            float before = Deepest(h, s);
            for (int i = 0; i < 4; i++, v *= 0.5f)
            {
                MatrixFrame t = s;
                t.rotation = VrWeight.Turn(s.rotation, v);
                t.origin = x + VrWeight.Turn(Mat3.Identity, v).TransformToParent(s.origin - x);
                if (Deepest(h, t) <= before + 0.0005f && VrWeight.Between(want.rotation, t.rotation).Length <= MaxTurn)
                {
                    s = t;
                    _bends++;
                    return;
                }
            }
        }

        /// <summary>The deepest any contact that holds the hand sits at pose c.</summary>
        private static float Deepest(Hand h, MatrixFrame c)
        {
            float worst = 0f;
            for (int j = 0; j < _contactCount; j++)
            {
                if (BlocksHand(h, _contacts[j]))
                    worst = Math.Max(worst, Depth(_contacts[j], c));
            }

            return worst;
        }

        /// <summary>TEST 913: the rotation vector that turns a hand about pivot x so
        /// its wrist w moves `share` of the angle toward wWant, at most `max` rad.
        /// Zero when either is within 2 cm of the pivot. Pure, for the tests.</summary>
        internal static Vec3 BendTurn(Vec3 x, Vec3 w, Vec3 wWant, float share, float max)
        {
            Vec3 a = w - x, b = wWant - x;
            float la = a.Length, lb = b.Length;
            if (la < 0.02f || lb < 0.02f)
                return Vec3.Zero;

            a *= 1f / la;
            b *= 1f / lb;
            Vec3 axis = Vec3.CrossProduct(a, b);
            float sin = axis.Length;
            if (sin < 1e-5f)
                return Vec3.Zero;

            float angle = Math.Min(max, share * (float)Math.Atan2(sin, Vec3.DotProduct(a, b)));
            return axis * (angle / sin);
        }

        /// <summary>
        /// TEST 897 ("when I press and hold grip on any surface or object, stick my
        /// hand on the surface but I can slide it around"). A grip press nothing else
        /// takes (VrGrab: no weapon, rope, ladder, machine, ground item or pile) on a
        /// free hand whose palm is within stick_start_m of a surface - anything the
        /// engine collides, or a horse - sticks it. True when it did.
        /// </summary>
        internal static bool TryStick(VrHand controller)
        {
            if (!Enabled || !StickOn || _broken)
                return false;

            Hand h = _hands[controller == VrHandSlots.MainController ? (int)HandRole.Main : (int)HandRole.Off];
            Scene scene = Mission.Current?.Scene;
            if (scene == null || !h.HaveOut || Stopwatch.GetTimestamp() - h.OutAt > Stopwatch.Frequency / 10
                || h.Stabbed || h.Ghost || !FreeHand(h))
                return false;

            if (!Surface(scene, h, h.Out, StickStartM, Vec3.Zero, out Vec3 n, out float gap))
                return false;

            h.Stuck = true;
            h.StickN = n;
            _sticks++;
            try { NativeMethods.bvr_trigger_haptic((int)controller, 0.35f, 0.03f); }
            catch (Exception) { }
            if (Probe)
                VrLog.Info(string.Format(CultureInfo.InvariantCulture,
                    "TEST 897 stick: the {0} hand holds on, palm {1:F3} m off the surface (normal {2:F2}, {3:F2}, {4:F2}).",
                    controller, gap, n.x, n.y, n.z));
            return true;
        }

        /// <summary>
        /// TEST 897: while the grip holds, the palm stays on the surface: wherever the
        /// controller takes the hand (the solve has already kept it out of the surface),
        /// it is pulled back onto the nearest surface that faces the way the held one
        /// did (within 60 degrees - it follows a curve or a horse's flank), and slides
        /// with the controller along it. Grip let go, pulled more than stick_break_m
        /// off, or slid past the surface's edge: let go - the hand eases back to the
        /// controller over stick_release_ms.
        /// </summary>
        // TEST 1549: a hand closed on a stuck arrow (StuckMissiles) is held on
        // that spot of the shaft, wherever the body carries it, until it is
        // pulled out or the grip opens. Index = the controller (VrHand).
        // TEST 1550: when each role's weapon was last stuck in something (the trigger
        // flip is held off while it is, and a moment after it comes out).
        private static readonly long[] _stabbedAt = new long[2];
        internal static bool StuckWithin(HandRole role, float seconds) =>
            _stabbedAt[(int)role] != 0 && Stopwatch.GetTimestamp() - _stabbedAt[(int)role] < (long)(Stopwatch.Frequency * seconds);
        private static readonly bool[] _pinned = new bool[2], _pinSnap = new bool[2];
        private static readonly Vec3[] _pinAt = new Vec3[2];
        internal static void Pin(int controller, Vec3 at)
        {
            if (controller < 0 || controller > 1) return;
            _pinned[controller] = true;
            _pinAt[controller] = at;
        }
        // snap: the hand back on the controller at once (the arrow came out with it).
        internal static void Unpin(int controller, bool snap)
        {
            if (controller < 0 || controller > 1) return;
            _pinSnap[controller] = snap && _pinned[controller];
            _pinned[controller] = false;
        }

        private static void Stick(Scene scene, Hand h, VrHandSlot slot, ref MatrixFrame s, float dt)
        {
            int c = (int)slot.Controller;
            if (c >= 0 && c < 2 && (_pinned[c] || _pinSnap[c]))
            {
                h.Stuck = false;
                h.StickOff = _pinned[c] ? _pinAt[c] - s.origin : Vec3.Zero;
                _pinSnap[c] = false;
                s.origin += h.StickOff;
                return;
            }

            if (h.Stuck && (!VrGrab.GripDown(slot.Controller) || h.Stabbed || h.Ghost || !FreeHand(h)))
                h.Stuck = false;

            if (h.Stuck)
            {
                if (Surface(scene, h, s, StickBreakM, h.StickN, out Vec3 n, out float gap))
                {
                    h.StickN = n;
                    h.StickOff = gap > 0f ? -n * gap : Vec3.Zero;
                    _stuckTicks++;
                }
                else
                {
                    h.Stuck = false;
                    if (Probe)
                        VrLog.Info("TEST 897 stick: the " + slot.Controller + " hand came off (pulled over " + F(StickBreakM)
                                   + " m away or off the edge).");
                }
            }

            if (!h.Stuck)
                h.StickOff = dt > 0f ? h.StickOff * (float)Math.Exp(-dt / StickReleaseS) : Vec3.Zero;
            if (h.StickOff.LengthSquared < 1e-10f)
                h.StickOff = Vec3.Zero;
            s.origin += h.StickOff;
        }

        /// <summary>TEST 897: no weapon or shield in this hand, nothing in its grip.</summary>
        private static bool FreeHand(Hand h)
        {
            if (h.HasShield)
                return false;
            for (int k = 0; k < h.Count; k++)
            {
                if (h.Colliders[k].Kind == Kind.Blade || h.Colliders[k].Kind == Kind.Shield)
                    return false;
            }
            return true;
        }

        /// <summary>
        /// TEST 897: the surface nearest the palm's middle at pose `at` within `within`
        /// of the palm: its outward normal and the palm's gap to it (negative inside).
        /// The engine's contacts (point on the asked capsule, Penetration = how deep the
        /// surface reaches into it) and the horses' skins. With `facing` set, only a
        /// surface within 60 degrees of it.
        /// </summary>
        private static bool Surface(Scene scene, Hand h, MatrixFrame at, float within, Vec3 facing, out Vec3 normal,
                                    out float gap)
        {
            normal = Vec3.Zero;
            gap = float.MaxValue;
            if (h.PalmTo <= h.PalmFrom || h.PalmTo > h.Count)
                return false;

            Collider palm = h.Colliders[(h.PalmFrom + h.PalmTo - 1) / 2];
            Vec3 a = at.TransformToParent(palm.A), b = at.TransformToParent(palm.B);
            float asked = palm.R + within;
            int n = Query(scene, h, a, b, asked);
            for (int i = 0; i < n; i++)
            {
                Vec3 nn = _hits[i].IntersectionNormal;
                Vec3 p = _hits[i].IntersectionPoint;
                float length = nn.Length;
                if (!(length > 0.5f && length < 2f) || !Finite(p))
                    continue;
                nn *= 1f / length;
                // As Plane: out of the surface, toward the palm's axis; the axis is
                // asked - Penetration off the surface.
                Vec3 x = a + (b - a) * Along(a, b, p);
                if (!Plane(x, p, asked, _hits[i].Penetration, ref nn, out _))
                    continue;
                float g = asked - _hits[i].Penetration - palm.R;
                if (g < gap && (facing.LengthSquared < 0.5f || Vec3.DotProduct(nn, facing) > 0.5f))
                {
                    gap = g;
                    normal = nn;
                }
            }

            if (VrHorseTouch.Nearest(a, b, asked, out _, out Vec3 hn, out float hd)
                && hd - palm.R < gap && (facing.LengthSquared < 0.5f || Vec3.DotProduct(hn, facing) > 0.5f))
            {
                gap = hd - palm.R;
                normal = hn;
            }

            return gap < within && gap > -within;
        }

        private static readonly bool StickOn = VrConfig.Bool("stick_grip", true);
        private static readonly float StickStartM = Math.Max(0.005f, VrConfig.Float("stick_start_m", 0.05f));
        private static readonly float StickBreakM = Math.Max(0.05f, VrConfig.Float("stick_break_m", 0.25f));
        private static readonly float StickReleaseS = Math.Max(0.005f, VrConfig.Float("stick_release_ms", 80f) * 0.001f);

        /// <summary>
        /// TEST 891 ("very slight magnet feeling when I touch the horse, from 2 inches"):
        /// an empty hand whose palm is within horse_magnet_m of a horse's skin is drawn
        /// toward it, Magnet(gap) - most at mid-range, nothing at contact or at the edge.
        /// TEST 892 ("fingers: little resistance, much less than the palm"): free
        /// fingers that a surface bends open push the hand back off it by
        /// finger_resist x how far their tips were opened, at most finger_resist_max_m -
        /// the palm stops the hand dead, the fingers only lean on it. Both eased over
        /// world_lean_ms; a light tap when the fingers first press.
        /// </summary>
        private static void Lean(Hand h, VrHandSlot slot, ref MatrixFrame s, float dt)
        {
            Vec3 goal = Vec3.Zero;
            bool free = !h.HasShield && !VrWeight.Holds(slot.Role) && !VrTwoHand.Active;
            for (int k = 0; k < h.Count && free; k++)
                free = h.Colliders[k].Kind != Kind.Blade && h.Colliders[k].Kind != Kind.Shield;

            if (free && MagnetM > 0f && VrHorseTouch.Any)
            {
                float gap = float.MaxValue;
                Vec3 n = Vec3.Zero;
                for (int k = h.PalmFrom; k < h.PalmTo && k < h.Count; k++)
                {
                    Collider col = h.Colliders[k];
                    if (col.Kind == Kind.Hand
                        && VrHorseTouch.Nearest(s.TransformToParent(col.A), s.TransformToParent(col.B), col.R + MagnetM,
                                                out _, out Vec3 nk, out float d)
                        && d - col.R < gap)
                    {
                        gap = d - col.R;
                        n = nk;
                    }
                }

                if (gap < MagnetM)
                    goal -= n * Magnet(gap, MagnetM, MagnetShare);
            }

            // TEST 1031: not off your own weapon - the palm stop and the weapon's give
            // own that push; the fingers shoving the hand off the blade they wrap
            // fought them ("the hand stutters, tries to escape").
            float press = VrHandMesh.ContactLive && h.Planes > 0 && !h.PlanesOwn ? VrHandMesh.Press(slot.Controller) : 0f;
            if (press > 0f && Resist > 0f)
            {
                Vec3 n = Vec3.Zero;
                for (int i = 0; i < h.Planes; i++)
                    n += h.PlaneN[i];
                if (n.Normalize() > 1e-3f)
                    goal += n * Math.Min(ResistMaxM, Resist * press);
            }

            bool pressed = press > 0.005f;
            if (pressed && !h.Pressed && !h.PlanesOwn)
            {
                try { NativeMethods.bvr_trigger_haptic((int)slot.Controller, FingerTap, 0.015f); }
                catch (Exception) { }
            }
            h.Pressed = pressed;

            h.LeanOff = dt > 0f ? h.LeanOff + (goal - h.LeanOff) * (1f - (float)Math.Exp(-dt / LeanS)) : Vec3.Zero;
            s.origin += h.LeanOff;
        }

        /// <summary>TEST 891: how far the magnet draws a hand `gap` m off the skin
        /// (range m, share of the gap at most): share x gap x (1 - (gap/range)^2),
        /// zero touching, at the range and beyond, never the whole gap. Pure.</summary>
        internal static float Magnet(float gap, float range, float share)
        {
            if (!(gap > 0f) || !(gap < range))
                return 0f;
            float x = gap / range;
            return Math.Min(gap * 0.9f, share * gap * (1f - x * x));
        }

        private static readonly float MagnetM = Math.Max(0f, VrConfig.Float("horse_magnet_m", 0.05f));
        private static readonly float MagnetShare = Math.Max(0f, Math.Min(0.9f, VrConfig.Float("horse_magnet_share", 0.45f)));
        private static readonly float Resist = Math.Max(0f, VrConfig.Float("finger_resist", 0.25f));
        private static readonly float ResistMaxM = Math.Max(0f, VrConfig.Float("finger_resist_max_m", 0.02f));
        private static readonly float FingerTap = Math.Max(0f, Math.Min(1f, VrConfig.Float("finger_touch_haptic", 0.08f)));
        private static readonly float LeanS = Math.Max(0.005f, VrConfig.Float("world_lean_ms", 60f) * 0.001f);

        /// <summary>`was` eased a share `a` toward `now`, but never less than `now`
        /// along `now`'s own direction (the push out of a surface is never late).
        /// Pure, for the tests.</summary>
        internal static Vec3 Ease(Vec3 was, Vec3 now, float a) => EaseSoft(was, now, a, 0f);

        /// <summary>TEST 914: Ease whose push out may lag by up to `sink` - a small
        /// facet eases in instead of snapping. Pure, for the tests.</summary>
        internal static Vec3 EaseSoft(Vec3 was, Vec3 now, float a, float sink)
        {
            Vec3 e = was + (now - was) * a;
            float need = now.Length - sink;
            if (need > 1e-6f)
            {
                Vec3 n = now * (1f / now.Length);
                float along = Vec3.DotProduct(e, n);
                if (along < need)
                    e += n * (need - along);
            }

            return e;
        }

        /// <summary>
        /// TEST 852: the surfaces' sounds - the engine's own impact event for
        /// what touched (a bare hand is punch_weapon, a weapon or shield its item
        /// material) on what it touched (the body's physics material, or the
        /// terrain's), as a touch lands; and while a hand or shield slides, the
        /// body-drag loop of that material.
        /// </summary>
        private static void Sounds(Hand h, Mission mission, Agent player, bool held, float speed, float slide, long now)
        {
            if (!VrCombatSound.Enabled)
                return;

            // TEST 911: a horse is touched, never struck - no punch-on-flesh, no drag.
            // TEST 916: nor are your own arm and your own weapon.
            if (h.TouchMat == HorseMat || h.TouchMat == OwnLimbMat || h.TouchMat == OwnWeaponMat)
            {
                StopScrape(h);
                return;
            }

            try
            {
                if (held && !h.Touching && speed >= SoundMps
                    && now - h.SoundAt >= (long)(SoundGapS * Stopwatch.Frequency))
                {
                    h.SoundAt = now;
                    string striker = h.TouchKind == Kind.Blade ? h.BladeSound
                                   : h.TouchKind == Kind.Shield ? h.ShieldSound : "punch_weapon";
                    string material = Material(mission.Scene, h);
                    if (VrCombatSound.Surface(mission, h.TouchAt, striker, material, player.Index))
                        _sounds++;
                    // TEST 867: no dust off a shield - neither yours bashing the world nor your weapon on it.
                    if (speed >= DustMps && h.TouchKind != Kind.Shield && h.TouchMat > OwnShieldMat)
                        Dust(h, mission, h.TouchKind == Kind.Blade ? h.BladeSound : "missile", material, h.TouchAt, h.TouchN, speed);
                }

                bool drags = held && h.TouchKind != Kind.Blade && ScrapeOn
                             && slide >= (h.Scrape != null ? 0.5f * ScrapeMps : ScrapeMps);
                if (!drags)
                {
                    StopScrape(h);
                    return;
                }

                string path = VrCombatSound.DragPath(Material(mission.Scene, h));
                if (h.Scrape != null && h.ScrapePath != path)
                    StopScrape(h);

                if (h.Scrape == null)
                {
                    int id = path == null ? -1 : VrCombatSound.Id(path);
                    if (id < 0)
                        return;

                    h.Scrape = SoundEvent.CreateEvent(id, mission.Scene);
                    h.ScrapePath = path;
                    h.Scrape.SetParameter("BodydragSpeed", slide * ScrapeGain);
                    h.Scrape.PlayInPosition(h.TouchAt);
                    _scrapes++;
                    if (Probe && _loggedScrape.Add(path))
                        VrLog.Info("TEST 852 scrape: '" + path + "' playing while a hand or shield slides "
                                   + "(world_scrape_sound = 0 turns it off).");
                    return;
                }

                h.Scrape.SetPosition(h.TouchAt);
                h.Scrape.SetParameter("BodydragSpeed", slide * ScrapeGain);
            }
            catch (Exception)
            {
                // A sound is never worth a throw.
                StopScrape(h);
            }
        }

        private static readonly HashSet<string> _loggedScrape = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>
        /// TEST 863: THE VANILLA HIT DUST. The engine's own table of what bursts
        /// where - Modules/Native/ModuleData/collision_infos.xml, striker material
        /// by struck material to a particle system - read once. A metal weapon
        /// uses its own row (sparks off stone, splinters off wood, dust off dirt);
        /// a wooden weapon, a shield, a bare hand and a stab into soil use the
        /// arrow's (missile) row - the dust an arrow kicks up where it sticks. A
        /// material with no entry falls back as the sounds do, then to default;
        /// vanilla's "empty" particle means none (a wooden haft on a shield).
        /// </summary>
        private static void Dust(Hand h, Mission mission, string striker, string material, Vec3 at, Vec3 normal, float speed)
        {
            long now = Stopwatch.GetTimestamp();
            if (!DustOn || mission == null || now < h.DustAt)
                return;

            try
            {
                if (_dust == null)
                    _dust = LoadDust();

                // TEST 864: as big as the hit - "too much" at full arrow size.
                string particle = Graded(_dust, striker, material, speed, out float scale);
                if (particle == null)
                    return;

                h.DustAt = now + (long)(DustGapS * Stopwatch.Frequency);

                var frame = MatrixFrame.Identity;
                frame.origin = at;
                if (normal.LengthSquared > 0.25f)
                {
                    frame.rotation.u = normal.NormalizedCopy();
                    frame.rotation.f = Math.Abs(frame.rotation.u.z) < 0.9f ? new Vec3(0f, 0f, 1f) : new Vec3(1f, 0f, 0f);
                    frame.rotation.s = Vec3.CrossProduct(frame.rotation.f, frame.rotation.u).NormalizedCopy();
                    frame.rotation.f = Vec3.CrossProduct(frame.rotation.u, frame.rotation.s);
                }

                frame.rotation.s *= scale;
                frame.rotation.f *= scale;
                frame.rotation.u *= scale;

                mission.AddParticleSystemBurstByName(particle, frame, false);
                _dusts++;
                if (Probe && _loggedDust.Add(particle))
                    VrLog.Info(string.Format(CultureInfo.InvariantCulture,
                        "TEST 864 dust: '{0}' ({1} on {2} at {3:F1} m/s, shown x{4:F2}) - vanilla's own particle, graded by "
                        + "the hit. world_dust = 0 turns it off.", particle, striker, material, speed, scale));
            }
            catch (Exception)
            {
                // A missing burst is a cosmetic loss.
            }
        }

        /// <summary>
        /// TEST 864/865: the burst for a hit of `speed` m/s, and the scale it is
        /// shown at. Under world_dust_hard_mps it is vanilla's SMALL hoof puff of
        /// that ground (_col_s) or a small wood dust; a hard hit the ordinary hoof
        /// puff, except metal on stone or wood, which keeps vanilla's own sparks
        /// and splinters (collision_infos.xml). Scaled from world_dust_scale_min to
        /// world_dust_scale_max with the hit's speed. Pure, for the tests.
        /// </summary>
        internal static string Graded(Dictionary<string, Dictionary<string, string>> table, string striker, string material,
                                      float speed, out float scale)
        {
            float t = Math.Max(0f, Math.Min(1f, (speed - DustMps) / Math.Max(0.1f, DustHardMps * 1.5f - DustMps)));
            scale = DustScaleMin + (DustScaleMax - DustScaleMin) * t;
            // TEST 865: one step down ("reduce all by 50%"): light and medium are
            // the small puff, hard the ordinary one; only metal on stone, wood or
            // metal keeps vanilla's sparks/splinters for a hard hit.
            string ground = Ground(material);
            if (speed >= DustHardMps && striker == "metal_weapon" && (ground == "stone" || ground == "wood"))
                return DustFor(table, striker, material);

            bool light = speed < DustHardMps;
            switch (ground)
            {
                case "wood": return "psys_game_wood_dust_a";
                case "stone": return light ? "psys_game_hoof_stone_col_s" : "psys_game_hoof_stone_col";
                case "water": return light ? "psys_game_hoof_water_col_s" : "psys_game_hoof_water_coll";
                default: return "psys_game_hoof_" + ground + (light ? "_col_s" : "_col");
            }
        }

        /// <summary>The ground kind vanilla has hoof puffs for.</summary>
        private static string Ground(string material)
        {
            string m = string.IsNullOrEmpty(material) ? "default" : material;
            // TEST 866: every vanilla physics_materials.xml id lands on its family
            // (sound_fallback_material where it has one).
            if (m.StartsWith("wood", StringComparison.Ordinal) || m.StartsWith("straw", StringComparison.Ordinal)
                || m == "siege_engines" || m == "floatable_wood_debris")
                return "wood";
            if (m == "stone" || m.StartsWith("adobe", StringComparison.Ordinal) || m.StartsWith("metal", StringComparison.Ordinal)
                || m == "ice" || m.StartsWith("pot", StringComparison.Ordinal) || m.EndsWith("_stone", StringComparison.Ordinal))
                return "stone";
            if (m == "grass" || m == "rustle")
                return "grass";
            if (m == "sand" || m == "path")
                return "sand";
            if (m == "soil")
                return "soil";
            if (m == "mud")
                return "mud";
            if (m == "water")
                return "water";
            return "default";
        }

        /// <summary>The particle for striker on material from vanilla's table, or
        /// null for none. Pure, for the tests.</summary>
        internal static string DustFor(Dictionary<string, Dictionary<string, string>> table, string striker, string material)
        {
            string m = string.IsNullOrEmpty(material) ? "default" : material;
            int cut = m.IndexOf("_nonstick", StringComparison.Ordinal);
            string plain = cut > 0 ? m.Substring(0, cut) : m;
            foreach (string row in new[] { striker, "missile" })
            {
                if (row == null || !table.TryGetValue(row, out Dictionary<string, string> hits))
                    continue;

                if (hits.TryGetValue(m, out string p) || hits.TryGetValue(plain, out p))
                    return p == "psys_game_empty_particle" || p.Length == 0 ? null : p;
            }

            return table.TryGetValue("missile", out Dictionary<string, string> missile)
                   && missile.TryGetValue("default", out string fallback) && fallback.Length > 0 ? fallback : null;
        }

        private static Dictionary<string, Dictionary<string, string>> LoadDust()
        {
            var table = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
            string path = System.IO.Path.Combine(BasePath.Name, "Modules", "Native", "ModuleData", "collision_infos.xml");
            if (!System.IO.File.Exists(path))
            {
                VrLog.Warn("TEST 863 dust: no " + path + " - no hit dust.");
                return table;
            }

            var doc = new System.Xml.XmlDocument();
            doc.Load(path);
            foreach (System.Xml.XmlNode material in doc.GetElementsByTagName("material"))
            {
                string id = material.Attributes?["id"]?.Value;
                if (string.IsNullOrEmpty(id))
                    continue;

                var row = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (System.Xml.XmlNode info in material.SelectNodes("collision_info"))
                {
                    string second = info.Attributes?["second_material"]?.Value;
                    string particle = info.SelectSingleNode("collision_effect")?.Attributes?["particle"]?.Value;
                    if (!string.IsNullOrEmpty(second) && particle != null)
                        row[second] = particle;
                }

                table[id] = row;
            }

            VrLog.Info("TEST 863 dust: vanilla's collision particles read for " + table.Count + " striker material(s).");
            return table;
        }

        private static readonly bool DustOn = VrConfig.Bool("world_dust", true);
        private static readonly float DustMps = Math.Max(0f, VrConfig.Float("world_dust_mps", 1.0f));
        private static readonly float DustHardMps = Math.Max(0.1f, VrConfig.Float("world_dust_hard_mps", 6.0f));
        private static readonly float DustScaleMin = Math.Max(0.05f, VrConfig.Float("world_dust_scale_min", 0.11f));
        private static readonly float DustScaleMax = Math.Max(0.05f, VrConfig.Float("world_dust_scale_max", 0.24f));
        private static readonly float DustGapS = Math.Max(0f, VrConfig.Float("world_dust_gap_ms", 250f) * 0.001f);
        private static Dictionary<string, Dictionary<string, string>> _dust;
        private static readonly HashSet<string> _loggedDust = new HashSet<string>(StringComparer.Ordinal);
        private static int _dusts;

        private static void StopScrape(Hand h)
        {
            SoundEvent sound = h.Scrape;
            h.Scrape = null;
            h.ScrapePath = null;
            if (sound == null)
                return;

            try
            {
                sound.Stop();
            }
            catch (Exception)
            {
                // Gone with its scene.
            }
        }

        /// <summary>
        /// TEST 866: the material of the very part a contact touched - a rock in
        /// the flora, a stone wall's own face, a log - from the contact's
        /// rglIntersection::collided_material (the qword after `part`). It points
        /// into the engine's material table (TaleWorlds.Native get_physics_material_index:
        /// records of 0x68 bytes, the index at +0x60), so the index is read there and
        /// only trusted while the pointers sit on one table base. -1 when absent
        /// or off the table: the TEST 865 guess is used then.
        /// </summary>
        private static unsafe int HitMaterial(Intersection hit)
        {
            ulong p = (*(UIntPtr*)((byte*)&hit + 8)).ToUInt64();
            if (p < 0x10000 || (p & 7) != 0 || _matBroken)
                return -1;

            if (_matCount <= 0)
                _matCount = PhysicsMaterial.GetMaterialCount();
            int index = System.Runtime.InteropServices.Marshal.ReadInt32(new IntPtr((long)p + 0x60));
            if (index < 0 || index >= _matCount)
                return -1;

            ulong table = p - (ulong)index * 0x68;
            if (_matTable == 0)
                _matTable = table;
            else if (table != _matTable)
            {
                // The engine's default material lives outside the table; many
                // more off it means the layout is not what was read - stop trusting it.
                if (++_matOff > 50 && !_matBroken)
                {
                    _matBroken = true;
                    VrLog.Warn("TEST 866 material: contact material pointers are not on one table - "
                               + "back to the height guess for every surface.");
                }
                return -1;
            }

            return index;
        }

        /// <summary>The first few distinct things touched per mission, the
        /// material each gave, and whether it was the contact's own or a guess.</summary>
        private static void LogMaterial(WeakGameEntity entity, Vec3 at, string material, bool own)
        {
            if (_matLogged.Count >= 40)
                return;

            string what = entity.IsValid ? "'" + (entity.Name ?? "?") + "'" : "an entity-less body";
            if (!_matLogged.Add(what + "|" + material + "|" + own))
                return;

            VrLog.Info(string.Format(CultureInfo.InvariantCulture,
                "TEST 866 material: {0} at ({1:F1}, {2:F1}, {3:F1}) is '{4}' ({5}; {6} guess(es) so far).",
                what, at.x, at.y, at.z, material, own ? "the contact's own" : "GUESSED - no contact material",
                _matMisses));
        }

        /// <summary>TEST 867: a contact against your own shield (not a world material);
        /// TEST 873/875 your own weapon and a horse. All three: no dust, never a stab.</summary>
        private const int OwnShieldMat = -2, OwnWeaponMat = -3, HorseMat = -4, OwnLimbMat = -5;

        private static int _matCount;
        private static ulong _matTable;
        private static int _matOff;
        private static bool _matBroken;
        private static int _matMisses;
        private static readonly HashSet<string> _matLogged = new HashSet<string>();

        /// <summary>
        /// TEST 865: a contact with no entity is the terrain only AT the terrain -
        /// the engine's flora (trees, fallen logs, roots, bushes) has bodies but no
        /// entity either, and was read as the grass under it ("some wood has the
        /// grass effect"); a stab into a trunk even stuck as if into soil. Above
        /// the ground by more than world_flora_m it is flora, taken as wood.
        /// ponytail: a flora rock reads as wood too; the contact's own material
        /// pointer (Intersection.collided_material) would tell, if it is ever decoded.
        /// </summary>
        private static bool OnGround(Scene scene, Vec3 at)
        {
            return !_hasTerrain || at.z - scene.GetTerrainHeight(at.AsVec2) <= FloraM;
        }

        private static readonly float FloraM = Math.Max(0.01f, VrConfig.Float("world_flora_m", 0.08f));

        /// <summary>The physics material name of what was touched: the touched
        /// part's own (TEST 866), else a body's own, cached per body, or the
        /// terrain's under the point.</summary>
        private static string Material(Scene scene, Hand h)
        {
            WeakGameEntity entity = h.TouchEnt;
            Vec3 at = h.TouchAt;
            if (h.TouchMat == OwnShieldMat)
                return _hands[(int)HandRole.Off].ShieldSound ?? "wood_shield";
            if (h.TouchMat == OwnWeaponMat)
                return _hands[(int)HandRole.Main].BladeSound ?? "metal_weapon";
            if (h.TouchMat == HorseMat)
                return "flesh";

            if (h.TouchMat >= 0)
            {
                string own = PhysicsMaterial.GetNameAtIndex(h.TouchMat);
                if (!string.IsNullOrEmpty(own))
                {
                    LogMaterial(entity, at, own, true);
                    return own;
                }
            }

            _matMisses++;
            string guess = Guess(scene, entity, at);
            LogMaterial(entity, at, guess, false);
            return guess;
        }

        private static string Guess(Scene scene, WeakGameEntity entity, Vec3 at)
        {
            if (!entity.IsValid)
                return OnGround(scene, at) ? TerrainMaterial(scene, at) ?? "default" : "wood";

            if (!_materials.TryGetValue(entity.Pointer, out string name))
            {
                PhysicsMaterial material = entity.GetPhysicsMaterial();
                name = material.IsValid ? material.Name : null;
                if (string.IsNullOrEmpty(name))
                    name = "default";
                _materials[entity.Pointer] = name;
            }

            return name;
        }

        /// <summary>TEST 838: a tap as a touch lands, as strong as it came in
        /// fast, and a light buzz every 100 ms while it stays pressed.</summary>
        private static void Feel(Hand h, VrHandSlot slot, bool held, float speed, float separation, long now)
        {
            if (!held)
            {
                h.Touching = false;
                return;
            }

            // TEST 930: your own weapon (or arm) against your hand never buzzes it.
            bool quiet = h.TouchMat == OwnWeaponMat || h.TouchMat == OwnLimbMat;
            try
            {
                if (!h.Touching)
                {
                    h.Touching = true;
                    h.PressAt = now + Stopwatch.Frequency / 10;
                    if (HapticTap > 0f && !quiet)
                        NativeMethods.bvr_trigger_haptic((int)slot.Controller,
                            HapticTap * Math.Max(0.25f, Math.Min(1f, speed / 3f)), 0.03f);
                }
                else if (HapticPress > 0f && now >= h.PressAt && !quiet)
                {
                    h.PressAt = now + Stopwatch.Frequency / 10;
                    NativeMethods.bvr_trigger_haptic((int)slot.Controller,
                        HapticPress * Math.Max(0.4f, Math.Min(1f, separation * 10f)), 0.02f);
                }
            }
            catch (Exception)
            {
                // A pulse is never worth a throw.
            }
        }

        // --- queries -----------------------------------------------------------------

        /// <summary>
        /// One query round everything this hand sweeps this tick: a capsule from
        /// the hand to its farthest collider point, as thick as the farthest any
        /// collider point lies off that line at either pose. Zero (the common case,
        /// in open air) means nothing is in reach and nothing more is asked.
        /// </summary>
        private static int Gate(Scene scene, Hand h, MatrixFrame from, MatrixFrame to)
        {
            // TEST 851: along the pose it comes FROM (outside everything), wide
            // enough to take in where it is going - a capsule centred on the
            // controller's pose was behind the very face it was pushed into.
            Vec3 g0 = from.origin;
            Vec3 g1 = g0;
            float far = 0f;
            float round = 0f;
            for (int k = 0; k < h.Count; k++)
            {
                Collider col = h.Colliders[k];
                round = Math.Max(round, col.R);
                Far(from.TransformToParent(col.A), g0, ref g1, ref far);
                Far(from.TransformToParent(col.B), g0, ref g1, ref far);
            }

            float thick = 0f;
            for (int k = 0; k < h.Count; k++)
            {
                Collider col = h.Colliders[k];
                thick = Math.Max(thick, PointToSegment(to.TransformToParent(col.A), g0, g1));
                thick = Math.Max(thick, PointToSegment(to.TransformToParent(col.B), g0, g1));
                thick = Math.Max(thick, PointToSegment(from.TransformToParent(col.A), g0, g1));
                thick = Math.Max(thick, PointToSegment(from.TransformToParent(col.B), g0, g1));
            }

            // TEST 850: in pieces - the same volume, but a capsule's middle is what
            // sees a one-sided face, and one middle 60 cm out along a sword was
            // behind the wall its tip touched.
            float r = thick + round + Skin + 0.01f;
            Vec3 line = g1 - g0;
            int pieces = Math.Max(1, Math.Min(4, (int)Math.Ceiling(line.Length / SegM)));
            for (int i = 0; i < pieces; i++)
            {
                if (Query(scene, h, g0 + line * (i / (float)pieces), g0 + line * ((i + 1) / (float)pieces), r) > 0)
                    return 1;
            }

            return 0;
        }

        private static void Far(Vec3 p, Vec3 g0, ref Vec3 g1, ref float far)
        {
            float d = (p - g0).LengthSquared;
            if (d > far)
            {
                far = d;
                g1 = p;
            }
        }

        /// <summary>The engine's contacts for one capsule, our own entities and
        /// the player's own body taken out; the survivors are packed to the front.</summary>
        private static int Query(Scene scene, Hand h, Vec3 a, Vec3 b, float r)
        {
            var capsule = new CapsuleData(r, a, b);
            int n = scene.GenerateContactsWithCapsule(ref capsule, Exclude, _fixedTick, _hits, _ents, _ptrs);
            h.Queries++;
            _queries++;

            if (n >= Buffer)
                _full++;
            n = Math.Max(0, Math.Min(n, Buffer));
            int kept = 0;
            for (int i = 0; i < n; i++)
            {
                if (Skip(_ents[i], _ptrs[i], _hits[i]))
                    continue;

                _hits[kept] = _hits[i];
                _ptrs[kept] = _ptrs[i];
                _ents[kept] = _ents[i];
                kept++;
            }

            _contactsSeen += kept;
            return kept;
        }

        private static bool Skip(WeakGameEntity entity, UIntPtr pointer, Intersection hit)
        {
            if (pointer == UIntPtr.Zero || !entity.IsValid)
            {
                ProbeEntity(entity, pointer, hit);
                return false;
            }

            if (!_skip.TryGetValue(pointer, out bool skip))
            {
                UIntPtr root = entity.Root.Pointer;
                skip = root != UIntPtr.Zero && (root == _selfRoot || root == _mountRoot);
                _skip[pointer] = skip;
                if (!skip)
                    ProbeEntity(entity, pointer, hit);
            }

            return skip;
        }

        /// <summary>Per mission: the caches go, and the player's own body and
        /// mount are what the queries never stop on.</summary>
        private static void Begin(Mission mission, Agent player)
        {
            if (mission != _mission)
            {
                _mission = mission;
                _skip.Clear();
                _selfRoot = _mountRoot = UIntPtr.Zero;
                _probeNext = 0f;
                _terrainState = 0;
                _nodeCache.Clear();
                _nodeGrid.Clear();
                _seen.Clear();
                _seenTerrain = false;
                _excludedSeen.Clear();
                _materials.Clear();
                _matLogged.Clear();
                _matCount = 0;
                _matMisses = 0;
                _pushable.Clear();
                _hasTerrain = mission.Scene.ContainsTerrain && mission.Scene.HasTerrainHeightmap;
                StopScrape(_hands[0]);
                StopScrape(_hands[1]);
            }

            VrHorseTouch.Fill(mission, player);   // TEST 875: once per mission tick

            UIntPtr self = Root(player);
            UIntPtr mount = Root(player.MountAgent);
            if (self != _selfRoot || mount != _mountRoot)
            {
                _selfRoot = self;
                _mountRoot = mount;
                _skip.Clear();
            }

            if (!_loggedOn)
            {
                _loggedOn = true;
                VrLog.Info(string.Format(CultureInfo.InvariantCulture,
                    "TEST 850: world collision with a crossing guard (no collider end sweeps through a face), "
                    + "colliders and gate in pieces of at most {5:F2} m, query budget {6} "
                    + "(PhysX contacts against the engine's own "
                    + "bodies and terrain, exclude mask 0x{0:X8}). A blade turns about the hand up to {1:F0} deg, the rest "
                    + "of a push stops the hand; nothing lets a hand through - held over {2:F2} m off its controller "
                    + "for {3:F2} s it is re-seated from its shoulder. Friction {4:F2}. world = 0 turns it off.",
                    (uint)Exclude, MaxTurn / DegToRad, SeatM, SeatS, Friction, SegM, QueryCap));
            }

            ProbeTick(mission, player);
        }

        private static UIntPtr Root(Agent agent)
        {
            if (agent == null)
                return UIntPtr.Zero;

            GameEntity entity = agent.AgentVisuals?.GetEntity();
            return entity == null ? UIntPtr.Zero : entity.Root?.Pointer ?? entity.Pointer;
        }

        // --- what collides -----------------------------------------------------------

        /// <summary>
        /// After the drive, from this tick's drawn bones and items: each hand's
        /// capsules in the resolved grip target's frame, and its shoulder.
        /// </summary>
        internal static void Learn(Agent agent, Skeleton skeleton, MatrixFrame agentGlobal, VrHandSlot main, VrHandSlot off)
        {
            if (!Enabled || _broken || agent == null || skeleton == null)
                return;

            try
            {
                _hands[0].Count = _hands[1].Count = 0;
                _hands[0].LimbCount = _hands[1].LimbCount = 0;
                MBAgentVisuals visuals = agent.AgentVisuals;
                for (int i = 0; i < 2; i++)
                {
                    VrHandSlot slot = i == 0 ? main : off;
                    if (!slot.Valid || slot.Bone < 0)
                        continue;

                    Hand h = _hands[(int)slot.Role];
                    if (!h.HaveOut || Stopwatch.GetTimestamp() - h.OutAt > Stopwatch.Frequency / 10)
                        continue;

                    MatrixFrame bone = agentGlobal.TransformToParent(skeleton.SafeGetBoneEntitialFrameWithIndex(slot.Bone));
                    float scale = bone.rotation.s.Length;
                    MatrixFrame unit = bone;
                    unit.rotation.Orthonormalize();

                    // TEST 839: in the TARGET's frame. The target is the grip in the
                    // palm; the arm solve puts the wrist bone 9 cm behind it
                    // (VrArmIk.WristTarget) - TEST 838 took the two for one and had
                    // every collider 9 cm off what was drawn ("drawn hand off its
                    // target 0.090 m / 0.0 deg" all run).
                    HandCapsules(h, slot, bone, h.Out, scale);
                    ItemCapsules(h, agent, slot, h.Out);
                    h.Wrist = h.Out.TransformToLocal(unit.origin);
                    h.HaveWrist = true;

                    // The wrist-to-grip offset should be one rigid number; a spread
                    // means the solve did not put the hand where it was asked.
                    if (Probe)
                    {
                        float wristOffset = (unit.origin - h.Out.origin).Length;
                        _boneOff = Math.Max(_boneOff, wristOffset);
                        _boneMin = Math.Min(_boneMin, wristOffset);
                        _boneTurn = Math.Max(_boneTurn, VrWeight.Between(h.Out.rotation, unit.rotation).Length);
                    }

                    if (visuals != null && VrArmBones.TryChainForHand(agent, visuals, skeleton, slot.Bone, out VrArmChain chain)
                        && chain.Upper >= 0)
                    {
                        h.Shoulder = agentGlobal.TransformToParent(skeleton.SafeGetBoneEntitialFrameWithIndex(chain.Upper).origin);
                        h.ShoulderAgent = agent.Position;
                        h.HaveShoulder = true;

                        if (chain.Fore >= 0)
                        {
                            Vec3 elbow = agentGlobal.TransformToParent(skeleton.SafeGetBoneEntitialFrameWithIndex(chain.Fore).origin);
                            Vec3 along = elbow - bone.origin;
                            float length = along.Length;

                            // TEST 860: the forearm is solid too - it stops the hand,
                            // as the palm does ("my arm goes through a wooden pillar":
                            // TEST 858 only swung the elbow, nothing held the arm).
                            if (ForearmOn && length > 0.12f)
                                Add(h, h.Out, Kind.Hand, bone.origin + along * (0.04f / length),
                                    bone.origin + along * ForearmShare, ArmForeR);

                            // TEST 916: the whole arm, for the other hand's weapon.
                            AddLimb(h, bone.origin, elbow, ArmForeR * scale);
                            AddLimb(h, elbow, h.Shoulder, ArmUpperR * scale);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _broken = true;
                VrLog.Error("TEST 831: learning the hand colliders failed; world collision is off for this session.", ex);
            }
        }

        /// <summary>TEST 840/879: overlapping palm capsules end at the knuckles
        /// when GPU finger contact is live; a sensor supplies nearby surfaces for
        /// the digits without constraining the wrist. Legacy hands keep their full
        /// fingertip/fist collision shape. world_hand_box_m without
        /// our hand mesh. (TEST 831's box of every vertex was the curled bind pose,
        /// 11 cm thick: a 5.4 cm hand that stopped on air.)</summary>
        private static void HandCapsules(Hand h, VrHandSlot slot, MatrixFrame bone, MatrixFrame unit, float scale)
        {
            int side = slot.Controller == VrHand.Left ? 0 : 1;
            bool mesh = VrHandMesh.TryHandShape(side, out float wrist, out float knuckle, out float tip, out float yMid,
                                                out float zLo, out float zHi, out float half);
            if (!mesh)
            {
                float length = HandBox.Length > 0 ? HandBox[0] : 0.17f;
                float width = HandBox.Length > 1 ? HandBox[1] : 0.09f;
                float thick = HandBox.Length > 2 ? HandBox[2] : 0.035f;
                wrist = 0.02f;
                tip = wrist + length;
                knuckle = tip - 0.09f;
                yMid = 0f;
                zLo = -width * 0.5f;
                zHi = width * 0.5f;
                half = thick * 0.5f;
            }

            bool fingers = mesh && VrHandMesh.ContactLive;
            bool fist = !fingers && VrWeight.Holds(slot.Role);
            Palm(wrist, knuckle, fingers ? knuckle : tip, yMid, zLo, zHi, half, fist, FistReachM, FistRadius,
                 out Vec3 a0, out Vec3 b0, out Vec3 a1, out Vec3 b1, out float r);

            h.HandR = r * scale;
            h.PalmFrom = h.Count;
            int rows = Math.Min(MaxHandRows, 1 + (int)Math.Ceiling((a1 - a0).Length / (2f * r)));
            for (int i = 0; i < rows; i++)
            {
                float f = rows == 1 ? 0f : i / (float)(rows - 1);
                Add(h, unit, Kind.Hand, bone.TransformToParent(a0 + (a1 - a0) * f),
                    bone.TransformToParent(b0 + (b1 - b0) * f), r * scale);
            }
            h.PalmTo = h.Count;

            // TEST 916: for the other hand's weapon the hand is whole - palm to the
            // fingertips (a fist when it holds something), whatever the fingers do.
            Palm(wrist, knuckle, tip, yMid, zLo, zHi, half, VrWeight.Holds(slot.Role), FistReachM, FistRadius,
                 out Vec3 f0, out Vec3 g0, out Vec3 f1, out Vec3 g1, out float fr);
            AddLimb(h, bone.TransformToParent(f0), bone.TransformToParent(g0), fr * scale);
            AddLimb(h, bone.TransformToParent(f1), bone.TransformToParent(g1), fr * scale);

            if (fingers)
            {
                // Query from the knuckles so the sensor stays outside one-sided walls as fingers bend.
                // TEST 897: 2 cm long, along the fingers - asked as a point (both ends
                // equal) the engine's capsule has no axis, and walls never reached the fingers.
                Vec3 back = bone.TransformToParent(new Vec3(knuckle - 0.01f, yMid, (zLo + zHi) * 0.5f));
                Vec3 front = bone.TransformToParent(new Vec3(knuckle + 0.01f, yMid, (zLo + zHi) * 0.5f));
                float reach = (float)Math.Sqrt((tip - knuckle) * (tip - knuckle)
                    + (zHi - zLo) * (zHi - zLo) * 0.25f + half * half);
                Add(h, unit, Kind.Finger, back, front, reach * scale);
            }

            if (Probe && h.HandSource != (mesh ? 1 : 0))
            {
                h.HandSource = mesh ? 1 : 0;
                VrLog.Info(string.Format(CultureInfo.InvariantCulture,
                    "TEST 840 hand: the {0} hand collides as {9} overlapping capsules from {1}: wrist {2:F3} to knuckles {3:F3} to "
                    + "tips {4:F3} m, across {5:F3} m, palm {6:F3} m thick, radius {7:F3} m (fist {8:F3}).",
                    side == 0 ? "left" : "right", mesh ? "the finger rig's palm" : "world_hand_box_m (our hand mesh is not live)",
                    wrist, knuckle, tip, zHi - zLo, half * 2f, r * scale, Math.Max(r, FistRadius) * scale, rows));
            }
        }

        /// <summary>
        /// A hand in its bone's frame (x to the fingertips, y through the palm, z
        /// across it) as two capsules along x, side by side across z, each as thick
        /// as the palm: from the wrist to the fingertips open, to just past the
        /// knuckles (and thicker) as a fist. Pure, for the tests.
        /// </summary>
        internal static void Palm(float wrist, float knuckle, float tip, float yMid, float zLo, float zHi, float half,
                                  bool fist, float fistReach, float fistRadius,
                                  out Vec3 a0, out Vec3 b0, out Vec3 a1, out Vec3 b1, out float r)
        {
            r = Math.Max(0.006f, fist ? Math.Max(half, fistRadius) : half);
            float end = fist ? Math.Min(tip, knuckle + fistReach) : tip;
            float xa = Math.Min(wrist + r, (wrist + end) * 0.5f);
            float xb = Math.Max(end - r, xa);
            float mid = 0.5f * (zLo + zHi);
            float spread = Math.Max(0f, 0.5f * (zHi - zLo) - r);

            a0 = new Vec3(xa, yMid, mid + spread);
            b0 = new Vec3(xb, yMid, mid + spread);
            a1 = new Vec3(xa, yMid, mid - spread);
            b1 = new Vec3(xb, yMid, mid - spread);
        }

        /// <summary>TEST 832: what the hand holds - a melee weapon as its measured
        /// blade (VrBlade, grip end to tip, butt included), the player's own shield
        /// as rows across its plate. Bows and crossbows ride the other wrist and
        /// are left out.</summary>
        private static void ItemCapsules(Hand h, Agent agent, VrHandSlot slot, MatrixFrame unit)
        {
            string key = string.Empty;
            h.CanStab = false;
            h.HaveMeshLocal = false;
            h.HasShield = false;
            if (slot.Equipment != EquipmentIndex.None && slot.Carrier == slot.Role && !VrSkinnedWeapon.Gliding(slot.Role))
            {
                MissionWeapon weapon = agent.Equipment[slot.Equipment];
                WeaponComponentData usage = weapon.IsEmpty ? null : weapon.CurrentUsageItem;
                string id = weapon.Item?.StringId ?? string.Empty;

                if (usage != null)
                    h.BladeSound = h.ShieldSound = VrCombatSound.Material(usage, usage.IsShield);

                if (usage != null && usage.IsShield)
                {
                    if (slot.Role == HandRole.Off && VrBlade.TryGetOwnPlate(agent, out VrBlade.Plate plate))
                    {
                        int rows = ShieldRows(h, unit, plate);
                        h.HasShield = true;
                        key = string.Format(CultureInfo.InvariantCulture, "'{0}' (shield) as {1} rows across its "
                                            + "{2:F2} x {3:F2} m plate, {4:F3} m thick", id, rows,
                                            plate.HalfA * 2f, plate.HalfB * 2f, plate.HalfN * 2f);
                    }
                }
                else if (usage != null && (usage.IsMeleeWeapon || Thrown(usage)) && VrBlade.TryGet(agent, slot, out VrBlade.Segment blade))
                {
                    h.BladeA = unit.TransformToLocal(blade.GripWorld);
                    h.BladeB = unit.TransformToLocal(blade.TipWorld);
                    h.CanStab = usage.ThrustDamage > 0;
                    // TEST 1632: the drawn meshes in this frame, for fitting the hand to a planted weapon.
                    if (VrSkinnedWeapon.TryGetVisual(slot.Role, out MatrixFrame drawn, out List<MetaMesh> copies, out int stamp, out _)
                        && copies != null && copies.Count > 0 && copies[0] != null)
                    {
                        h.MeshLocal = unit.TransformToLocalNonOrthogonal(drawn.TransformToParent(copies[0].Frame));
                        h.MeshStamp = stamp;
                        h.HaveMeshLocal = true;
                    }

                    // TEST 912: the body fitted to the weapon's own vertices - its real
                    // width and tip - replaces the line and the guard pieces.
                    VrBlade.Piece[] body = blade.Body ?? new VrBlade.Piece[0];
                    // TEST 1038: the panel's toggle takes the shaft off two-handers and polearms.
                    bool shaft = VrBlade.SolidLongShafts || !(usage.IsTwoHanded || usage.IsPolearm);
                    if (body.Length > 0)
                    {
                        for (int i = 0; i < body.Length; i++)
                        {
                            if (body[i].Handle && !shaft)
                                continue;
                            Add(h, unit, Kind.Blade, blade.World.TransformToParent(body[i].A),
                                blade.World.TransformToParent(body[i].B), body[i].R);
                        }

                        key = string.Format(CultureInfo.InvariantCulture, "'{0}' as its fitted body (TEST 912), {1} capsule(s){2}",
                                            id, body.Length, h.CanStab ? ", can stab soft ground" : string.Empty);
                    }
                    else
                    {
                        float r = Math.Min(blade.Radius, Edge);
                        int pieces = AddSplit(h, unit, Kind.Blade, blade.GripWorld, blade.TipWorld, r);

                        // TEST 853: the guard, pommel and other pieces stop on the world
                        // too (a crossguard sank into a log wall: only the blade line was solid).
                        int parts = 0;
                        VrBlade.Piece[] extra = blade.Pieces ?? new VrBlade.Piece[0];
                        for (int i = 0; i < extra.Length; i++)
                        {
                            Add(h, unit, Kind.Blade, blade.World.TransformToParent(extra[i].A),
                                blade.World.TransformToParent(extra[i].B), extra[i].R);
                            parts++;
                        }

                        key = string.Format(CultureInfo.InvariantCulture, "'{0}' as its blade, {1:F2} m grip end to tip, "
                                            + "radius {2:F3} m, {3} piece(s), plus {4} guard/handle/pommel piece(s){5}",
                                            id, blade.Length, r, pieces, parts, h.CanStab ? ", can stab soft ground" : string.Empty);
                    }
                }
            }

            if (Probe && key.Length != 0 && key != h.ItemKey)
                VrLog.Info("TEST 832 item: the " + slot.Role + " hand's " + key + ".");
            if (key != h.ItemKey)
                h.Stabbed = false;
            h.ItemKey = key;
        }

        /// <summary>A shield as three rows along its long axis, across the short
        /// one, each as thick as the plate; a round one's outer rows are the
        /// circle's chords, not the box's corners.</summary>
        private static int ShieldRows(Hand h, MatrixFrame unit, VrBlade.Plate plate)
        {
            bool aLong = plate.HalfA >= plate.HalfB;
            Vec3 along = aLong ? plate.A : plate.B;
            Vec3 across = aLong ? plate.B : plate.A;
            float halfLong = aLong ? plate.HalfA : plate.HalfB;
            float halfShort = aLong ? plate.HalfB : plate.HalfA;
            float r = Math.Max(0.015f, plate.HalfN);   // TEST 832: a flat body measures 0 thick
            bool round = halfLong < halfShort * 1.15f;

            int rows = 0;
            for (int i = -1; i <= 1; i++)
            {
                float off = i * Math.Max(0f, halfShort - r) * (round ? 0.75f : 1f);
                float half = round ? halfLong * (float)Math.Sqrt(Math.Max(0.0, 1.0 - off * off / (halfShort * halfShort)))
                                   : halfLong;
                half = Math.Max(0f, half - r);
                Vec3 mid = plate.Centre + across * off;
                AddSplit(h, unit, Kind.Shield, mid - along * half, mid + along * half, r);
                rows++;
            }

            // TEST 861: the boss (what stands out of the face) is solid too.
            if (plate.Bumps != null)
            {
                foreach (VrBlade.Piece bump in plate.Bumps)
                    Add(h, unit, Kind.Shield, bump.A, bump.B, bump.R);
            }

            return rows;
        }

        /// <summary>TEST 850: a long collider as end-to-end pieces of at most
        /// world_segment_m (each piece's middle near what it touches).</summary>
        private static int AddSplit(Hand h, MatrixFrame unit, Kind kind, Vec3 worldA, Vec3 worldB, float r)
        {
            Vec3 line = worldB - worldA;
            int pieces = Math.Max(1, Math.Min(6, (int)Math.Ceiling(line.Length / SegM)));
            for (int i = 0; i < pieces; i++)
                Add(h, unit, kind, worldA + line * (i / (float)pieces), worldA + line * ((i + 1) / (float)pieces), r);

            return pieces;
        }

        private static void AddLimb(Hand h, Vec3 a, Vec3 b, float r)
        {
            if (h.LimbCount >= MaxLimbs || !Finite(a) || !Finite(b))
                return;
            h.LimbA[h.LimbCount] = a;
            h.LimbB[h.LimbCount] = b;
            h.LimbR[h.LimbCount] = r;
            h.LimbCount++;
            h.LimbAt = Stopwatch.GetTimestamp();
        }

        /// <summary>TEST 916: the other hand's limb is there to stop on - fresh, and
        /// not while both hands hold one weapon.</summary>
        private static Hand OtherLimbs(Hand h)
        {
            Hand other = _hands[ReferenceEquals(h, _hands[(int)HandRole.Main]) ? (int)HandRole.Off : (int)HandRole.Main];
            return OwnLimbsOn && !VrTwoHand.Active && other.LimbCount > 0
                   && Stopwatch.GetTimestamp() - other.LimbAt < Stopwatch.Frequency / 10 ? other : null;
        }

        /// <summary>TEST 916: a weapon collider against the other hand's whole limb.</summary>
        private static int OwnLimbContacts(Hand h, int k, MatrixFrame from, Vec3 a, Vec3 b, float asked, float rest)
        {
            Hand other = OtherLimbs(h);
            int added = 0;
            for (int i = 0; other != null && i < other.LimbCount && _contactCount < MaxContacts; i++)
                added += CapsuleContact(k, from, a, b, asked, rest, other.LimbA[i], other.LimbB[i], other.LimbR[i], OwnLimbMat);
            return added;
        }

        /// <summary>TEST 916: whether this hand's weapon comes within reach of the
        /// other hand's limb on its way from `from` to `to`.</summary>
        private static bool NearOwnLimbs(Hand h, MatrixFrame from, MatrixFrame to)
        {
            Hand other = OtherLimbs(h);
            for (int k = 0; other != null && k < h.Count; k++)
            {
                Collider col = h.Colliders[k];
                if (col.Kind != Kind.Blade)
                    continue;
                Vec3 a0 = from.TransformToParent(col.A), b0 = from.TransformToParent(col.B);
                float reach = Math.Max((to.TransformToParent(col.A) - a0).Length, (to.TransformToParent(col.B) - b0).Length)
                              + col.R + Skin + 0.02f;
                for (int i = 0; i < other.LimbCount; i++)
                {
                    Closest(a0, b0, other.LimbA[i], other.LimbB[i], out Vec3 x, out Vec3 y);
                    if ((x - y).Length < reach + other.LimbR[i])
                        return true;
                }
            }

            return false;
        }

        private static void Add(Hand h, MatrixFrame unit, Kind kind, Vec3 worldA, Vec3 worldB, float r)
        {
            if (h.Count >= MaxColliders)
                return;

            h.Colliders[h.Count++] = new Collider
            {
                Kind = kind,
                A = unit.TransformToLocal(worldA),
                B = unit.TransformToLocal(worldB),
                R = r,
            };
        }

        internal static void Reset()
        {
            VrHorseTouch.Reset();
            foreach (Hand h in _hands)
            {
                h.Count = 0;
                h.HaveOut = false;
                h.HavePrev = false;
                h.HaveShoulder = false;
                h.SeatSince = 0;
                h.Touching = false;
                h.NormalCount = 0;
                h.HandSource = -1;
                h.Planes = 0;
                h.PlanesAt = 0;
                h.ItemKey = string.Empty;
                h.SmoothOff = h.SmoothTurn = Vec3.Zero;
                h.Ghost = h.Stabbed = false;
                h.Stuck = false;
                h.StickOff = Vec3.Zero;
                StopScrape(h);
            }
        }

        private static string F(float v) => v.ToString("F2", CultureInfo.InvariantCulture);

        // --- geometry ----------------------------------------------------------------

        /// <summary>The farthest any collider point moves from pose a to pose b.</summary>
        private static float Travel(Hand h, MatrixFrame a, MatrixFrame b)
        {
            float most = 0f;
            for (int k = 0; k < h.Count; k++)
            {
                Collider col = h.Colliders[k];
                most = Math.Max(most, (b.TransformToParent(col.A) - a.TransformToParent(col.A)).LengthSquared);
                most = Math.Max(most, (b.TransformToParent(col.B) - a.TransformToParent(col.B)).LengthSquared);
            }

            return (float)Math.Sqrt(most);
        }

        /// <summary>Where along a -> b (0..1) the point nearest p is.</summary>
        internal static float Along(Vec3 a, Vec3 b, Vec3 p)
        {
            Vec3 d = b - a;
            float length = d.LengthSquared;
            if (length < 1e-10f)
                return 0f;

            return Math.Max(0f, Math.Min(1f, Vec3.DotProduct(p - a, d) / length));
        }

        private static float PointToSegment(Vec3 p, Vec3 a, Vec3 b)
        {
            return (a + (b - a) * Along(a, b, p) - p).Length;
        }

        private static bool Finite(Vec3 v)
        {
            return !(float.IsNaN(v.x) || float.IsNaN(v.y) || float.IsNaN(v.z)
                     || float.IsInfinity(v.x) || float.IsInfinity(v.y) || float.IsInfinity(v.z));
        }

        // --- TEST 830: the probe -------------------------------------------------------

        private static float _probeNext;
        private static int _fixedTries;
        private static bool _fixedDecided;
        private static readonly HashSet<UIntPtr> _seen = new HashSet<UIntPtr>();
        private static bool _seenTerrain;
        private static int _samples;

        // Cost, per hand per tick, over the last 5 s.
        private static readonly float[] _costUs = new float[4096];
        private static readonly float[] _costQ = new float[4096];
        private static readonly float[] _sorted = new float[4096];
        private static int _costN;
        private static long _costFrom;
        private static long _costLogAt;
        private static int _queries, _steps, _capHits, _reseats, _contactsSeen;
        private static float _boneOff, _boneTurn, _boneMin = float.MaxValue;
        private static int _inside;
        private static float _insideDepth;
        private static string _insideName;
        private static int _crossed, _rays, _full, _dropped;
        private static string _crossedName;
        private static Vec3 _crossAt;
        private static WeakGameEntity _crossEnt;
        private static int _sounds, _scrapes, _stabs;
        private static int _fingerAsked, _fingerWorld, _fingerPlaneTicks, _sticks, _stuckTicks, _bends;
        private static readonly Dictionary<UIntPtr, string> _materials = new Dictionary<UIntPtr, string>();
        private static bool _hasTerrain;

        private static void Cost(Hand h, long started)
        {
            if (!Probe)
                return;

            if (_costN < _costUs.Length)
            {
                _costUs[_costN] = (float)((Stopwatch.GetTimestamp() - started) * 1e6 / Stopwatch.Frequency);
                _costQ[_costN] = h.Queries;
                _costN++;
            }

            long now = Stopwatch.GetTimestamp();
            if (_costLogAt == 0)
            {
                _costLogAt = now + Stopwatch.Frequency * 5;
                _costFrom = now;
                return;
            }

            if (now < _costLogAt || _costN == 0)
                return;

            float seconds = (float)((now - _costFrom) / (double)Stopwatch.Frequency);
            VrLog.Info(string.Format(CultureInfo.InvariantCulture,
                "TEST 830 cost: {0} hand ticks in {1:F1} s - {2:F0}/{3:F0}/{4:F0} us (p50/p95/max) a hand tick, queries "
                + "{5:F0}/{6:F0}/{7:F0}, {8} contacts, {9} sub-steps, {10} cap hits (world_query_cap {11}), {12} unstick(s); "
                + "fixed-tick queries {13}; wrist off the grip target {16:F3}-{14:F3} m / up to {15:F1} deg (rigid = colliders on the drawn hand); {17} tick(s) ended over 1 cm inside something (deepest {18:F3} m, {19}); "
                + "TEST 850: {20} crossing(s) the contacts missed, stopped by the guard (last: {21}), {22} guard sweeps, {23} full engine buffers, {24} contacts over capacity; TEST 863: {29} dust burst(s); TEST 852: {25} surface sound(s), {26} scrape(s); TEST 854: {27} stab(s) into soft ground; TEST 857: {28} prop push tick(s); "
                + "TEST 897: finger sensor saw the world on {30} of {31} asks, fingers had surfaces on {32} hand tick(s); {33} grip stick(s), {34} stuck tick(s); TEST 913: the wrist gave on {35} tick(s).",
                _costN, seconds, Pct(_costUs, 0.5f), Pct(_costUs, 0.95f), Pct(_costUs, 1f),
                Pct(_costQ, 0.5f), Pct(_costQ, 0.95f), Pct(_costQ, 1f),
                _contactsSeen, _steps, _capHits, QueryCap, _reseats, _fixedTick ? "on" : "off", _boneOff, _boneTurn / DegToRad,
                _boneMin == float.MaxValue ? 0f : _boneMin, _inside, _insideDepth, _insideName ?? "-",
                _crossed, _crossedName ?? "-", _rays, _full, _dropped, _sounds, _scrapes, _stabs, _pushes, _dusts,
                _fingerWorld, _fingerAsked, _fingerPlaneTicks, _sticks, _stuckTicks, _bends));

            _costN = 0;
            _queries = _steps = _capHits = _reseats = _contactsSeen = 0;
            _crossed = _rays = _full = _dropped = _sounds = _scrapes = _stabs = _pushes = _dusts = 0;
            _fingerAsked = _fingerWorld = _fingerPlaneTicks = _sticks = _stuckTicks = _bends = 0;
            _crossedName = null;
            _boneOff = _boneTurn = 0f;
            _boneMin = float.MaxValue;
            _inside = 0;
            _insideDepth = 0f;
            _insideName = null;
            _costFrom = now;
            _costLogAt = now + Stopwatch.Frequency * 5;
        }

        private static float Pct(float[] values, float q)
        {
            Array.Copy(values, _sorted, _costN);
            Array.Sort(_sorted, 0, _costN);
            return _sorted[Math.Min(_costN - 1, (int)(q * (_costN - 1) + 0.5f))];
        }

        /// <summary>Twice a second for the first seconds of a mission: whether the
        /// queries answer with isFixedTick off or on (a capsule through the ground
        /// under the feet), and every 2 s the terrain material under them.</summary>
        private static void ProbeTick(Mission mission, Agent player)
        {
            float t = mission.CurrentTime;
            if (t < _probeNext)
                return;

            _probeNext = t + 0.5f;
            Scene scene = mission.Scene;
            Vec3 feet = player.Position;

            if (!_fixedDecided && _fixedTries < 20)
            {
                _fixedTries++;
                var capsule = new CapsuleData(0.05f, feet + new Vec3(0f, 0f, 0.5f), feet - new Vec3(0f, 0f, 0.25f));
                int off = Math.Max(0, Math.Min(Buffer, scene.GenerateContactsWithCapsule(ref capsule, Exclude, false, _hits, _ents, _ptrs)));
                int offTerrain = Terrains(off);
                int on = Math.Max(0, Math.Min(Buffer, scene.GenerateContactsWithCapsule(ref capsule, Exclude, true, _hits, _ents, _ptrs)));
                int onTerrain = Terrains(on);

                if (off > 0 || on > 0)
                {
                    _fixedDecided = true;
                    _fixedTick = off == 0;
                }

                if (Probe && (_fixedDecided || _fixedTries <= 2 || _fixedTries == 20))
                    VrLog.Info(string.Format(CultureInfo.InvariantCulture,
                        "TEST 830 fixed tick: a capsule through the ground under you gives {0} contact(s) ({1} terrain) "
                        + "with isFixedTick off, {2} ({3} terrain) with it on; {4}.",
                        off, offTerrain, on, onTerrain,
                        _fixedDecided ? "using " + (_fixedTick ? "on" : "off") : "undecided, using off"));
            }

            if (Probe && ((int)(t * 2f)) % 4 == 0)
                ProbeTerrain(scene, feet);

            if (Probe && ((int)(t * 2f)) % 4 == 2)
                ProbeExcluded(scene);
        }

        private static readonly HashSet<UIntPtr> _excludedSeen = new HashSet<UIntPtr>();

        /// <summary>TEST 838, "some objects don't collide": every 2 s a ray 0.6 m
        /// along each hand's fingers that ignores no flag at all; a body it finds
        /// that the mask leaves out is named once, with the bits that excluded it.
        /// (A thing with no body at all is invisible to every query - arrows pass
        /// it too.)</summary>
        private static void ProbeExcluded(Scene scene)
        {
            if (_excludedSeen.Count >= 30)
                return;

            for (int i = 0; i < 2; i++)
            {
                Hand h = _hands[i];
                if (!h.HaveOut)
                    continue;

                Vec3 from = h.Out.origin;
                Vec3 to = from + h.Out.rotation.s.NormalizedCopy() * 0.6f;
                if (!scene.RayCastForClosestEntityOrTerrain(from, to, out float distance, out Vec3 _, out WeakGameEntity hit,
                                                            0.01f, BodyFlags.None)
                    || !hit.IsValid || !_excludedSeen.Add(hit.Pointer))
                    continue;

                BodyFlags flags = hit.BodyFlag;
                BodyFlags why = flags & Exclude & BodyFlags.BodyFlagFilter;
                if (why == BodyFlags.None)
                    continue;

                VrLog.Info(string.Format(CultureInfo.InvariantCulture,
                    "TEST 838 excluded: '{0}' (root '{1}') {2:F2} m along your {3} hand's fingers has body flags "
                    + "0x{4:X8}; the world leaves it out for {5}.",
                    hit.Name ?? "?", hit.Root.IsValid ? hit.Root.Name ?? "?" : "-", distance, (HandRole)i, (uint)flags, why));
            }
        }

        private static int Terrains(int n)
        {
            int terrain = 0;
            for (int i = 0; i < n; i++)
            {
                if (_hits[i].Type == IntersectionType.Terrain)
                    terrain++;
            }

            return terrain;
        }

        /// <summary>The first 50 distinct things touched: what they are, their
        /// flags and material - invisible bodies, self-hits, gate doors show here.</summary>
        private static void ProbeEntity(WeakGameEntity entity, UIntPtr pointer, Intersection hit)
        {
            if (!Probe)
                return;

            if (pointer == UIntPtr.Zero || !entity.IsValid)
            {
                if (_seenTerrain)
                    return;
                _seenTerrain = true;
                VrLog.Info("TEST 830 entity: no entity (" + hit.Type + ", " + hit.Details + ") - the terrain.");
                return;
            }

            if (_seen.Count >= 50 || !_seen.Add(pointer))
                return;

            string name = entity.Name ?? "?";
            string root = entity.Root.IsValid ? entity.Root.Name ?? "?" : "-";
            BodyFlags flags = entity.BodyFlag;
            PhysicsMaterial material = entity.GetPhysicsMaterial();
            VrLog.Info(string.Format(CultureInfo.InvariantCulture,
                "TEST 830 entity: '{0}' (root '{1}'), {2}/{3}, body flags 0x{4:X8}, material {5}.",
                name, root, hit.Type, hit.Details, (uint)flags, MaterialText(material.Index)));
        }

        /// <summary>The first 20 contacts' raw numbers: whether the engine's point
        /// sits on the surface (its distance from the axis is the radius less the
        /// depth) and which way its normal faces.</summary>
        private static void Sample(Collider col, Intersection hit, Vec3 x, Vec3 p, float r, Vec3 normal, float depth)
        {
            if (!Probe || _samples >= 20)
                return;

            _samples++;
            Vec3 raw = hit.IntersectionNormal;
            VrLog.Info(string.Format(CultureInfo.InvariantCulture,
                "TEST 830 contact: {0} r {1:F3}, {2}/{3}, engine penetration {4:F4}, point {5:F4} m off the axis, raw "
                + "normal {6} the axis, used depth {7:F4}.",
                col.Kind, r, hit.Type, hit.Details, hit.Penetration, (x - p).Length,
                Vec3.DotProduct(raw, x - p) >= 0f ? "toward" : "away from", depth));
        }

        // The terrain material under the feet: TEST 835 decides the stab from it,
        // once this says which way the grid reads.
        private static int _terrainState;
        private static Vec2i _nodes;
        private static float _nodeSize;
        private static int _layers;
        private static readonly Dictionary<int, short[]> _nodeCache = new Dictionary<int, short[]>();
        private static readonly Dictionary<int, Vec2> _nodeGrid = new Dictionary<int, Vec2>();

        /// <summary>TEST 852: the terrain's physics material at a point, for its
        /// sound. The raw per-vertex value read as a material index, row-major:
        /// the probe's alternative reading (a layer index) gave snow in a desert
        /// castle, and the material reading gave grass/path/sand/stone there.
        /// ponytail: row- vs column-major is still unconfirmed (they disagree
        /// at some points); a wrong pick only swaps one ground sound for another.</summary>
        private static string TerrainMaterial(Scene scene, Vec3 at)
        {
            int value = TerrainMaterialIndex(scene, at);
            return value >= 0 ? PhysicsMaterial.GetNameAtIndex(value) : null;
        }

        /// <summary>The physics material index under a point; -1 for none.</summary>
        private static int TerrainMaterialIndex(Scene scene, Vec3 at)
        {
            if (!TerrainReady(scene, false) || !TerrainVertex(scene, at, out short[] data, out int i, out int j, out int n))
                return -1;

            int index = j * n + i;
            int value = index < data.Length ? data[index] : -1;
            return value >= 0 && value < PhysicsMaterial.GetMaterialCount() ? value : -1;
        }

        /// <summary>The terrain grid read once per mission; false without one.</summary>
        private static bool TerrainReady(Scene scene, bool log)
        {
            if (_terrainState != 0)
                return _terrainState > 0;

            _terrainState = -1;
            if (!scene.ContainsTerrain || !scene.HasTerrainHeightmap)
            {
                if (log)
                    VrLog.Info("TEST 830 terrain: this scene has no terrain heightmap.");
                return false;
            }

            scene.GetTerrainData(out _nodes, out _nodeSize, out _layers, out int _);
            _terrainState = _nodeSize > 0f && _nodes.X > 0 && _nodes.Y > 0 ? 1 : -1;
            return _terrainState > 0;
        }

        /// <summary>The node data and the nearest vertex under a point (bounded:
        /// the native accessors are not).</summary>
        private static bool TerrainVertex(Scene scene, Vec3 at, out short[] data, out int i, out int j, out int n)
        {
            data = null;
            i = j = n = 0;
            int nx = (int)Math.Floor(at.x / _nodeSize);
            int ny = (int)Math.Floor(at.y / _nodeSize);
            if (nx < 0 || ny < 0 || nx >= _nodes.X || ny >= _nodes.Y)
                return false;

            int key = ny * _nodes.X + nx;
            if (!_nodeCache.TryGetValue(key, out data))
            {
                scene.GetTerrainNodeData(nx, ny, out int verts, out float quad, out float _, out float _);
                data = scene.GetTerrainPhysicsMaterialIndexData(nx, ny);
                _nodeCache[key] = data;
                _nodeGrid[key] = new Vec2(verts, quad);
            }

            Vec2 grid = _nodeGrid[key];
            n = (int)grid.x;
            float q = grid.y;
            if (n <= 0 || q <= 0f || data == null || data.Length == 0)
                return false;

            NodeVertex(at.x - nx * _nodeSize, at.y - ny * _nodeSize, q, n, out i, out j);
            return true;
        }

        private static void ProbeTerrain(Scene scene, Vec3 at)
        {
            if (_terrainState == 0)
            {
                if (!TerrainReady(scene, true))
                    return;

                int count = PhysicsMaterial.GetMaterialCount();
                var layers = new System.Text.StringBuilder();
                for (int l = 0; l < _layers && l < 16; l++)
                {
                    PhysicsMaterial m = scene.GetTerrainPhysicsMaterialAtLayer(l);
                    layers.Append(l == 0 ? " " : ", ").Append(l).Append(' ').Append(MaterialText(m.Index));
                }

                VrLog.Info(string.Format(CultureInfo.InvariantCulture,
                    "TEST 830 terrain: {0} x {1} nodes of {2:F1} m, {3} layer(s), {4} physics materials; layers:{5}.",
                    _nodes.X, _nodes.Y, _nodeSize, _layers, count, layers));
                return;
            }

            if (_terrainState < 0 || !TerrainVertex(scene, at, out short[] data, out int i, out int j, out int n))
                return;

            int nx = (int)Math.Floor(at.x / _nodeSize);
            int ny = (int)Math.Floor(at.y / _nodeSize);
            float q = _nodeGrid[ny * _nodes.X + nx].y;
            int rowMajor = j * n + i;
            int columnMajor = i * n + j;
            int a = rowMajor < data.Length ? data[rowMajor] : -1;
            int b = columnMajor < data.Length ? data[columnMajor] : -1;

            VrLog.Info(string.Format(CultureInfo.InvariantCulture,
                "TEST 830 terrain under you at ({0:F1}, {1:F1}): node ({2}, {3}), {4} verts a side of {5:F2} m, {6} "
                + "entries; vertex ({7}, {8}) row-major {9} = material {10} / layer {11}; column-major {12} = material "
                + "{13} / layer {14}.",
                at.x, at.y, nx, ny, n, q, data.Length, i, j, a, MaterialText(a), LayerText(scene, a),
                b, MaterialText(b), LayerText(scene, b)));
        }

        /// <summary>The vertex nearest a point in a terrain node: x, y measured
        /// from the node's corner, quad the spacing, n vertices a side. Pure, for
        /// the tests.</summary>
        internal static void NodeVertex(float x, float y, float quad, int n, out int i, out int j)
        {
            i = Math.Max(0, Math.Min(n - 1, (int)Math.Round(x / quad)));
            j = Math.Max(0, Math.Min(n - 1, (int)Math.Round(y / quad)));
        }

        private static string MaterialText(int index)
        {
            if (index < 0 || index >= PhysicsMaterial.GetMaterialCount())
                return "-";

            PhysicsMaterialFlags flags = PhysicsMaterial.GetFlagsAtIndex(index);
            return "'" + PhysicsMaterial.GetNameAtIndex(index) + "'"
                   + ((flags & PhysicsMaterialFlags.DontStickMissiles) != 0 ? " (arrows bounce)" : " (arrows stick)");
        }

        private static string LayerText(Scene scene, int index)
        {
            return index < 0 || index >= _layers ? "-" : MaterialText(scene.GetTerrainPhysicsMaterialAtLayer(index).Index);
        }
    }
}
