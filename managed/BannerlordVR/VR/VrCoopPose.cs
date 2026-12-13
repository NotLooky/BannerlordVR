using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using Steamworks;
using TaleWorlds.Core;
using TaleWorlds.Engine;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;
using BinaryReader = System.IO.BinaryReader;
using BinaryWriter = System.IO.BinaryWriter;

namespace BannerlordVR.VR
{
    /// <summary>
    /// TEST 1470. Shows the other VR player's real pose in Bannerlord Co-op
    /// (Workshop module id "Coop").
    ///
    /// Co-op syncs where a player's agent stands and which animation it plays.
    /// The pose this mod writes on top (arms on the controllers, head, body IK)
    /// only exists on the machine that drew it. After our pipeline has posed the
    /// player's skeleton, each bone's local frame goes out over Steam P2P (20 Hz by
    /// default). Local frames are relative to the parent bone, so they don't depend
    /// on where Co-op places the body. A receiver blends between the last two poses
    /// and writes the result over the agent with the sender's hero id every tick,
    /// keeping its own root placement (TEST 206).
    ///
    /// Peers are Steam friends playing Bannerlord. A hello every 2 s carries the
    /// sender's hero id, and poses go only to peers whose hero has an agent in this
    /// mission, so a friend in another battle gets nothing but hellos.
    ///
    /// Wire size (TEST 1470b): rotation as smallest-three in 4 bytes; a bone's
    /// origin only when it is off its rest origin (in practice the pelvis). The
    /// receiver takes the rest origin from its own copy of the same skeleton.
    ///
    /// Weapon grip (TEST 1470c): each hand's visible weapon relative to the hand
    /// bone carrying it, 13 bytes a hand. The receiver puts the engine's own weapon
    /// entity there, before and after the renderer refresh, so the other player
    /// sees the sender's calibration, seat and slide. Mirrored (left-handed)
    /// weapons are not sent and keep the engine's grip.
    ///
    /// Hits need nothing from here. Co-op 0.1.7 intercepts Agent.RegisterBlow on
    /// an agent another machine controls and sends it to the owner
    /// (BattleBlowInterceptPatch), and every hit of ours ends in that call.
    ///
    /// Nothing of Co-op is referenced or touched: our own P2P channel (Co-op uses
    /// SteamNetworkingSockets) and the game's own hero ids.
    ///
    /// Steamworks is only reached through the NoInlining methods, so a game
    /// without Steam fails inside Tick's catch, not when this class loads.
    /// </summary>
    internal static class VrCoopPose
    {
        private const uint Magic = 0x50525642; // "BVRP"
        private const byte Version = 3;
        private const byte KindHello = 0;
        private const byte KindPose = 1;
        private const int Channel = 0x4256;
        private const int MaxBones = 80;
        private const int MaxHeroChars = 48;
        private const int MaxPeers = 16;
        private const uint BannerlordAppId = 261550;
        private const double StaleSeconds = 0.5;
        private const double DiscoverEvery = 2.0;
        private const double FindEvery = 1.0;
        private const float OriginEpsilon = 0.0005f;
        private const float Sqrt2 = 1.41421356f;

        private static readonly bool Wanted = VrConfig.Bool("coop_pose", true);
        private static readonly double SendEvery = 1.0 / Math.Max(1f, VrConfig.Float("coop_pose_hz", 20f));

        internal struct Bone
        {
            public Quaternion Q;
            public Vec3 O;
            public bool HasO;
        }

        /// <summary>TEST 1470c: where the sender's VISIBLE weapon sits (our copy,
        /// with its calibration, seat, slide and catch) relative to the hand bone
        /// carrying it. Indexed by HandRole.</summary>
        internal struct Grip
        {
            public bool On;
            public byte Slot;   // EquipmentIndex
            public sbyte Bone;
            public Quaternion Q;
            public Vec3 O;
        }

        internal sealed class Peer
        {
            public string Hero = string.Empty; // from its hello; empty while it has no agent
            public Agent Agent;                // that hero's agent in our mission
            public double NextFind;
            public uint Seq;
            public int Count;
            public double Time, PrevTime;
            public bool HasPose, HasPrev;
            public Bone[] Cur = new Bone[MaxBones], Prev = new Bone[MaxBones];
            public Grip[] CurGrip = new Grip[2], PrevGrip = new Grip[2];
            public bool Logged, LoggedMismatch, LoggedGrip;
        }

        /// <summary>A weapon placed this tick, put back after the renderer refresh.</summary>
        private struct Placed
        {
            public Agent Agent;
            public EquipmentIndex Slot;
            public MatrixFrame World;
        }

        private static readonly Stopwatch Clock = Stopwatch.StartNew();
        private static readonly Dictionary<ulong, Peer> Peers = new Dictionary<ulong, Peer>();
        private static readonly List<ulong> Targets = new List<ulong>();
        private static readonly List<Agent> Applied = new List<Agent>();
        private static readonly List<Placed> Weapons = new List<Placed>();
        private static readonly Grip[] SendGrip = new Grip[2];
        private static readonly Grip[] ScratchGrip = new Grip[2];
        private static readonly Dictionary<UIntPtr, Vec3[]> RestCache = new Dictionary<UIntPtr, Vec3[]>();
        private static readonly MatrixFrame[] Entitial = new MatrixFrame[MaxBones];
        private static readonly MatrixFrame[] Local = new MatrixFrame[MaxBones];
        private static readonly Bone[] Scratch = new Bone[MaxBones];
        private static readonly byte[] Mask = new byte[(MaxBones + 7) / 8];
        private static readonly float[] Comp = new float[4];
        private static readonly byte[] Tx = new byte[1200];
        private static readonly byte[] Rx = new byte[1200];

        private static int _coop = -1; // -1 unknown, 0 no, 1 yes
        private static bool _broken;
        private static Mission _mission;
        private static double _nextSend, _nextDiscover;
        private static uint _seq;
        private static int _friendsInGame = -1;
        private static bool _loggedSend, _loggedTooMany;

        private static bool Active
        {
            get
            {
                if (!Wanted || _broken)
                    return false;
                if (_coop < 0)
                {
                    _coop = Array.IndexOf(Utilities.GetModulesNames() ?? new string[0], "Coop") >= 0 ? 1 : 0;
                    VrLog.Info("TEST 1470 coop pose: Co-op module " + (_coop == 1 ? "loaded; pose sync on." : "not loaded; off."));
                }
                return _coop == 1;
            }
        }

        /// <summary>AfterMissionTick, after the player's pose is final.</summary>
        public static void Tick(Mission mission)
        {
            if (!Active)
                return;

            try
            {
                if (!ReferenceEquals(mission, _mission))
                {
                    _mission = mission;
                    RestCache.Clear();
                    foreach (Peer p in Peers.Values)
                        p.Agent = null;
                }

                double now = Clock.Elapsed.TotalSeconds;
                Applied.Clear();
                Weapons.Clear();

                if (now >= _nextDiscover)
                {
                    _nextDiscover = now + DiscoverEvery;
                    Discover(mission.MainAgent?.Character?.StringId);
                }

                Receive(now);

                if (now >= _nextSend && VrMotionHands.ShouldPose)
                {
                    _nextSend = now + SendEvery;
                    SendPose(mission, now);
                }

                foreach (Peer p in Peers.Values)
                    if (p.HasPose && now - p.Time <= StaleSeconds)
                        Apply(mission, p, now);
            }
            catch (Exception ex)
            {
                _broken = true;
                VrLog.Error("TEST 1470 coop pose: failed; pose sync is off until the game restarts.", ex);
            }
        }

        /// <summary>Pre-display, beside our own weapon refresh (TEST 209): rebuilds
        /// the renderer data so held weapons follow the written hands.</summary>
        public static void LateRefresh()
        {
            if (_broken || Applied.Count == 0)
                return;
            try
            {
                foreach (Agent a in Applied)
                    if (a.IsActive())
                        a.AgentVisuals?.LazyUpdateAgentRendererData();

                // The refresh re-derives the weapon from the bones; the grip goes back
                // on after it, as VrWeaponEntity.ReapplyLast does for our own.
                foreach (Placed p in Weapons)
                {
                    if (!p.Agent.IsActive())
                        continue;
                    WeakGameEntity weapon = p.Agent.SafeGetWeaponEntityFromEquipmentSlot(p.Slot);
                    if (weapon.IsValid)
                    {
                        MatrixFrame world = p.World;
                        weapon.SetGlobalFrame(in world, isTeleportation: true);
                    }
                }
            }
            catch (Exception ex)
            {
                _broken = true;
                VrLog.Error("TEST 1470 coop pose: late refresh failed; pose sync is off.", ex);
            }
        }

        /// <summary>The peer's hero agent in this mission, or null. Rescans at most
        /// once a second while missing.</summary>
        private static Agent FindAgent(Mission mission, Peer p, double now)
        {
            Agent a = p.Agent;
            if (a != null && a.IsActive() && a != mission.MainAgent && a.Character?.StringId == p.Hero)
                return a;
            p.Agent = null;
            if (p.Hero.Length == 0 || now < p.NextFind)
                return null;
            p.NextFind = now + FindEvery;
            foreach (Agent x in mission.Agents)
            {
                if (x.IsHuman && x.IsActive() && x != mission.MainAgent && x.Character?.StringId == p.Hero)
                    return p.Agent = x;
            }
            return null;
        }

        /// <summary>Each bone's rest origin in its parent's space, once per skeleton.</summary>
        private static Vec3[] RestOrigins(Skeleton sk, int n)
        {
            if (RestCache.TryGetValue(sk.Pointer, out Vec3[] rest) && rest.Length == n)
                return rest;
            rest = new Vec3[n];
            for (int i = 0; i < n; i++)
                Entitial[i] = sk.SafeGetBoneEntitialRestFrame((sbyte)i);
            for (int i = 0; i < n; i++)
            {
                sbyte p = sk.GetParentBoneIndex((sbyte)i);
                rest[i] = p < 0 || p >= n ? Entitial[i].origin : Entitial[p].TransformToLocal(Entitial[i]).origin;
            }
            RestCache[sk.Pointer] = rest;
            return rest;
        }

        // ---------------------------------------------------------------- send

        private static void SendPose(Mission mission, double now)
        {
            Targets.Clear();
            foreach (KeyValuePair<ulong, Peer> kv in Peers)
                if (FindAgent(mission, kv.Value, now) != null)
                    Targets.Add(kv.Key);
            if (Targets.Count == 0)
                return;

            Agent me = mission.MainAgent;
            if (me == null || !me.IsActive())
                return;
            Skeleton sk = me.AgentVisuals?.GetSkeleton();
            if (sk == null)
                return;

            int n = sk.GetBoneCount();
            if (n <= 0 || n > MaxBones)
            {
                if (!_loggedTooMany)
                {
                    _loggedTooMany = true;
                    VrLog.Warn("TEST 1470 coop pose: the player skeleton has " + n + " bones; the packet holds "
                               + MaxBones + ". Not sending.");
                }
                return;
            }

            Vec3[] rest = RestOrigins(sk, n);
            for (int i = 0; i < n; i++)
                Entitial[i] = sk.SafeGetBoneEntitialFrameWithIndex((sbyte)i);
            for (int i = 0; i < n; i++)
            {
                sbyte p = sk.GetParentBoneIndex((sbyte)i);
                Local[i] = p < 0 || p >= n ? Entitial[i] : Entitial[p].TransformToLocal(Entitial[i]);
            }

            CollectGrips(me, sk, n);

            int len;
            using (var ms = new MemoryStream(Tx))
            using (var w = new BinaryWriter(ms))
            {
                EncodePose(w, ++_seq, Local, rest, n, SendGrip);
                len = (int)ms.Position;
            }

            foreach (ulong id in Targets)
                SendTo(id, len, EP2PSend.k_EP2PSendUnreliableNoDelay);

            if (!_loggedSend)
            {
                _loggedSend = true;
                VrLog.Info("TEST 1470 coop pose: sending '" + me.Character?.StringId + "' (" + n + " bones, " + len
                           + " bytes) to " + Targets.Count + " peer(s) in this battle.");
            }
        }

        /// <summary>TEST 1470c: each hand's visible weapon (VrSkinnedWeapon's copy)
        /// relative to the hand bone that carries it. Needs Entitial filled.</summary>
        private static void CollectGrips(Agent me, Skeleton sk, int n)
        {
            SendGrip[0].On = SendGrip[1].On = false;
            GameEntity entity = me.AgentVisuals?.GetEntity();
            if (entity == null || !VrHandSlots.Resolve(me, sk, out VrHandSlot main, out VrHandSlot off))
                return;
            MatrixFrame agentGlobal = entity.GetGlobalFrame();

            for (int r = 0; r < 2; r++)
            {
                if (!VrSkinnedWeapon.TryMeshWorld((HandRole)r, out MatrixFrame mesh, out EquipmentIndex slot)
                    || (int)slot < 0 || (int)slot > 4)
                    continue;
                // A crossbow rides the off wrist (TEST 373c).
                sbyte bone = r == 0 && main.Carrier != HandRole.Off ? main.Bone : off.Bone;
                if (bone < 0 || bone >= n)
                    continue;
                MatrixFrame rel = agentGlobal.TransformToParent(Entitial[bone]).TransformToLocalNonOrthogonal(mesh);
                Mat3 m = rel.rotation;
                // Mirrored for the left-handed (a reflection): left on the engine's grip.
                if (Vec3.DotProduct(Vec3.CrossProduct(m.s, m.f), m.u) <= 0f)
                    continue;
                m.Orthonormalize();
                SendGrip[r] = new Grip { On = true, Slot = (byte)slot, Bone = bone, Q = m.ToQuaternion(), O = rel.origin };
            }
        }

        private static void Header(BinaryWriter w, byte kind)
        {
            w.Write(Magic);
            w.Write(Version);
            w.Write(kind);
        }

        /// <summary>seq, bone count, a bit per bone for "origin follows", every
        /// rotation (4 bytes), the flagged origins (0.1 mm, 6 bytes), then the
        /// grips: a count and 13 bytes each (role, slot, bone, rotation, origin).</summary>
        internal static void EncodePose(BinaryWriter w, uint seq, MatrixFrame[] local, Vec3[] rest, int n, Grip[] grips)
        {
            Header(w, KindPose);
            w.Write(seq);
            w.Write((byte)n);
            int maskLen = (n + 7) / 8;
            Array.Clear(Mask, 0, maskLen);
            for (int i = 0; i < n; i++)
                if ((local[i].origin - rest[i]).Length > OriginEpsilon)
                    Mask[i >> 3] |= (byte)(1 << (i & 7));
            w.Write(Mask, 0, maskLen);
            for (int i = 0; i < n; i++)
                w.Write(PackQuat(local[i].rotation.ToQuaternion()));
            for (int i = 0; i < n; i++)
            {
                if ((Mask[i >> 3] & (1 << (i & 7))) == 0)
                    continue;
                w.Write(Pack(local[i].origin.x));
                w.Write(Pack(local[i].origin.y));
                w.Write(Pack(local[i].origin.z));
            }

            w.Write((byte)((grips[0].On ? 1 : 0) + (grips[1].On ? 1 : 0)));
            for (int r = 0; r < 2; r++)
            {
                Grip g = grips[r];
                if (!g.On)
                    continue;
                w.Write((byte)r);
                w.Write(g.Slot);
                w.Write((byte)g.Bone);
                w.Write(PackQuat(g.Q));
                w.Write(Pack(g.O.x));
                w.Write(Pack(g.O.y));
                w.Write(Pack(g.O.z));
            }
        }

        private static short Pack(float metres)
        {
            float s = metres * 10000f; // 0.1 mm, +-3.27 m: bone offsets are under a metre
            if (!(s > -32767f)) return -32767; // NaN lands here too
            if (s > 32767f) return 32767;
            return (short)Math.Round(s);
        }

        /// <summary>Smallest three: 2 bits name the largest component (made
        /// positive, since q and -q are one rotation), 10 bits each for the other
        /// three, which a unit quaternion keeps within +-1/sqrt2.</summary>
        private static uint PackQuat(Quaternion q)
        {
            Comp[0] = q.X; Comp[1] = q.Y; Comp[2] = q.Z; Comp[3] = q.W;
            float m = (float)Math.Sqrt(Comp[0] * Comp[0] + Comp[1] * Comp[1] + Comp[2] * Comp[2] + Comp[3] * Comp[3]);
            if (!(m > 1e-6f)) { Comp[0] = Comp[1] = Comp[2] = 0f; Comp[3] = 1f; m = 1f; }
            int big = 0;
            for (int k = 1; k < 4; k++)
                if (Math.Abs(Comp[k]) > Math.Abs(Comp[big])) big = k;
            float sign = Comp[big] < 0f ? -1f : 1f;
            uint bits = (uint)big << 30;
            int shift = 20;
            for (int k = 0; k < 4; k++)
            {
                if (k == big) continue;
                float v = Comp[k] * sign / m * Sqrt2; // -1..1
                int u = (int)Math.Round((v + 1f) * 0.5f * 1023f);
                bits |= (uint)(u < 0 ? 0 : u > 1023 ? 1023 : u) << shift;
                shift -= 10;
            }
            return bits;
        }

        private static Quaternion UnpackQuat(uint bits)
        {
            int big = (int)(bits >> 30);
            float sum = 0f;
            int shift = 20;
            for (int k = 0; k < 4; k++)
            {
                if (k == big) continue;
                float v = (((bits >> shift) & 1023u) / 1023f * 2f - 1f) / Sqrt2;
                Comp[k] = v;
                sum += v * v;
                shift -= 10;
            }
            Comp[big] = (float)Math.Sqrt(Math.Max(0f, 1f - sum));
            return new Quaternion(Comp[0], Comp[1], Comp[2], Comp[3]); // the engine's order is (x, y, z, w)
        }

        // ------------------------------------------------------------- receive

        internal static bool Parse(int size, ulong from, double now)
        {
            using (var ms = new MemoryStream(Rx, 0, size))
            using (var r = new BinaryReader(ms))
            {
                if (size < 6 || r.ReadUInt32() != Magic || r.ReadByte() != Version)
                    return false;
                byte kind = r.ReadByte();
                if (kind != KindHello && kind != KindPose)
                    return false;

                if (!Peers.TryGetValue(from, out Peer peer))
                {
                    if (Peers.Count >= MaxPeers)
                        return false;
                    Peers[from] = peer = new Peer();
                    VrLog.Info("TEST 1470 coop pose: a Steam peer answered (" + Peers.Count + " now).");
                }

                if (kind == KindHello)
                {
                    string hero = r.ReadString();
                    if (hero.Length > MaxHeroChars)
                        return false;
                    if (hero != peer.Hero)
                    {
                        peer.Hero = hero;
                        peer.Agent = null;
                        peer.NextFind = 0;
                        peer.HasPose = peer.HasPrev = false;
                        peer.Logged = peer.LoggedMismatch = false;
                        if (hero.Length > 0)
                            VrLog.Info("TEST 1470 coop pose: a peer plays '" + hero + "'.");
                    }
                    return true;
                }

                uint seq = r.ReadUInt32();
                int n = r.ReadByte();
                int maskLen = (n + 7) / 8;
                if (n <= 0 || n > MaxBones || ms.Length - ms.Position < maskLen + 4 * n)
                    return false;
                r.Read(Mask, 0, maskLen);
                int flagged = 0;
                for (int i = 0; i < n; i++)
                    if ((Mask[i >> 3] & (1 << (i & 7))) != 0) flagged++;
                if (ms.Length - ms.Position < 4 * n + 6 * flagged + 1)
                    return false;
                // Unreliable packets can arrive out of order; a restarted sender starts low again.
                if (peer.HasPose && seq <= peer.Seq && peer.Seq - seq < 1000)
                    return true;

                // Decoded aside first: a bad packet must not leave a half-written pose.
                for (int i = 0; i < n; i++)
                    Scratch[i] = new Bone { Q = UnpackQuat(r.ReadUInt32()) };
                for (int i = 0; i < n; i++)
                {
                    if ((Mask[i >> 3] & (1 << (i & 7))) == 0)
                        continue;
                    Scratch[i].O = new Vec3(r.ReadInt16() / 10000f, r.ReadInt16() / 10000f, r.ReadInt16() / 10000f);
                    Scratch[i].HasO = true;
                }

                int grips = r.ReadByte();
                if (grips > 2 || ms.Length - ms.Position != 13 * grips)
                    return false;
                ScratchGrip[0].On = ScratchGrip[1].On = false;
                for (int k = 0; k < grips; k++)
                {
                    int role = r.ReadByte();
                    byte slot = r.ReadByte();
                    sbyte bone = (sbyte)r.ReadByte();
                    Quaternion q = UnpackQuat(r.ReadUInt32());
                    var o = new Vec3(r.ReadInt16() / 10000f, r.ReadInt16() / 10000f, r.ReadInt16() / 10000f);
                    if (role > 1 || ScratchGrip[role].On || slot > 4 || bone < 0 || bone >= n)
                        return false;
                    ScratchGrip[role] = new Grip { On = true, Slot = slot, Bone = bone, Q = q, O = o };
                }

                Grip[] oldGrip = peer.PrevGrip;
                peer.PrevGrip = peer.CurGrip;
                peer.CurGrip = oldGrip;
                Array.Copy(ScratchGrip, peer.CurGrip, 2);

                Bone[] old = peer.Prev;
                peer.Prev = peer.Cur;
                peer.Cur = old;
                Array.Copy(Scratch, peer.Cur, n);
                peer.HasPrev = peer.HasPose && peer.Count == n;
                peer.PrevTime = peer.Time;
                peer.Time = now;
                peer.Seq = seq;
                peer.Count = n;
                peer.HasPose = true;
                return true;
            }
        }

        // --------------------------------------------------------------- apply

        private static void Apply(Mission mission, Peer p, double now)
        {
            Agent a = FindAgent(mission, p, now);
            if (a == null)
                return;

            Skeleton sk = a.AgentVisuals?.GetSkeleton();
            if (sk == null)
                return;
            if (sk.GetBoneCount() != p.Count)
            {
                if (!p.LoggedMismatch)
                {
                    p.LoggedMismatch = true;
                    VrLog.Warn("TEST 1470 coop pose: '" + p.Hero + "' sends " + p.Count + " bones, the agent here has "
                               + sk.GetBoneCount() + ". Left on the game's animation.");
                }
                return;
            }

            // The engine places a rider by the root's ENTITIAL frame alone (TEST 206):
            // put it back as the root's local before the rebuild, as VrWeaponHands does.
            sbyte root = -1;
            for (int i = 0; i < p.Count; i++)
            {
                if (sk.GetParentBoneIndex((sbyte)i) < 0) { root = (sbyte)i; break; }
            }
            if (root < 0)
                return;
            MatrixFrame rootPlaced = sk.SafeGetBoneEntitialFrameWithIndex(root);
            Vec3[] rest = RestOrigins(sk, p.Count);

            // Shown one packet behind, blended from the previous pose to the latest
            // over the gap between them: smooth at 20 Hz, ~50 ms of delay.
            float t = 1f;
            if (p.HasPrev)
            {
                double gap = Math.Min(0.2, Math.Max(0.02, p.Time - p.PrevTime));
                t = (float)Math.Min(1.0, Math.Max(0.0, (now - p.Time) / gap));
            }

            for (int i = 0; i < p.Count; i++)
            {
                if (i == root)
                    continue;
                Bone c = p.Cur[i];
                Vec3 o = c.HasO ? c.O : rest[i];
                Quaternion q = c.Q;
                if (t < 1f)
                {
                    Bone b = p.Prev[i];
                    Vec3 po = b.HasO ? b.O : rest[i];
                    o = po + (o - po) * t;
                    q = Blend(b.Q, q, t);
                }
                sk.SetBoneLocalFrame((sbyte)i, new MatrixFrame(q.ToMat3(), o));
            }
            sk.SetBoneLocalFrame(root, rootPlaced);
            sk.UpdateEntitialFramesFromLocalFrames();
            Applied.Add(a);
            PlaceWeapons(a, sk, p, t);

            if (!p.Logged)
            {
                p.Logged = true;
                VrLog.Info("TEST 1470 coop pose: '" + p.Hero + "' drives agent [" + a.Index + "] " + (a.Name ?? "?")
                           + (a.HasMount ? " (mounted)" : string.Empty) + ".");
            }
        }

        /// <summary>TEST 1470c: the engine's own weapon entity, put where the sender
        /// sees its weapon - the engine places it from the ANIMATED hand during its
        /// skeleton update (VrWeaponEntity), so our bone writes alone never move it.
        /// Only when this agent wields the same slot in that hand.
        /// ponytail: the entity is placed as the copy's mesh frame, i.e. the native
        /// metamesh's own frame is taken as identity - as AddCopy already treats it.</summary>
        private static void PlaceWeapons(Agent a, Skeleton sk, Peer p, float t)
        {
            GameEntity entity = a.AgentVisuals?.GetEntity();
            if (entity == null)
                return;
            MatrixFrame agentGlobal = entity.GetGlobalFrame();

            for (int r = 0; r < 2; r++)
            {
                Grip g = p.CurGrip[r];
                if (!g.On || g.Bone >= p.Count)
                    continue;
                EquipmentIndex wielded = r == 0 ? a.GetPrimaryWieldedItemIndex() : a.GetOffhandWieldedItemIndex();
                if ((int)wielded != g.Slot)
                    continue;
                WeakGameEntity weapon = a.SafeGetWeaponEntityFromEquipmentSlot(wielded);
                if (!weapon.IsValid)
                    continue;

                Vec3 o = g.O;
                Quaternion q = g.Q;
                Grip b = p.PrevGrip[r];
                if (t < 1f && b.On && b.Slot == g.Slot && b.Bone == g.Bone)
                {
                    o = b.O + (o - b.O) * t;
                    q = Blend(b.Q, q, t);
                }

                MatrixFrame world = agentGlobal.TransformToParent(sk.SafeGetBoneEntitialFrameWithIndex(g.Bone))
                                               .TransformToParent(new MatrixFrame(q.ToMat3(), o));
                weapon.SetGlobalFrame(in world, isTeleportation: true);
                Weapons.Add(new Placed { Agent = a, Slot = wielded, World = world });

                if (!p.LoggedGrip)
                {
                    p.LoggedGrip = true;
                    VrLog.Info("TEST 1470c coop pose: '" + p.Hero + "' holds slot " + wielded + " in the "
                               + (HandRole)r + " hand at the sender's grip.");
                }
            }
        }

        /// <summary>Normalised lerp on the short way round; the poses are 50 ms apart,
        /// where it and slerp agree.</summary>
        private static Quaternion Blend(Quaternion a, Quaternion b, float t)
        {
            float s = a.X * b.X + a.Y * b.Y + a.Z * b.Z + a.W * b.W < 0f ? -t : t;
            float x = a.X * (1f - t) + b.X * s, y = a.Y * (1f - t) + b.Y * s,
                  z = a.Z * (1f - t) + b.Z * s, w = a.W * (1f - t) + b.W * s;
            float m = (float)Math.Sqrt(x * x + y * y + z * z + w * w);
            return m > 1e-6f ? new Quaternion(x / m, y / m, z / m, w / m) : b;
        }

        // ---------------------------------------------------------------- steam

        /// <summary>Hello, with our hero id, to every Steam friend playing
        /// Bannerlord. Both sides doing it is what opens the P2P session: Steam
        /// accepts a peer you have already sent to.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Discover(string hero)
        {
            if (hero == null || hero.Length > MaxHeroChars)
                hero = string.Empty;
            int len;
            using (var ms = new MemoryStream(Tx))
            using (var w = new BinaryWriter(ms))
            {
                Header(w, KindHello);
                w.Write(hero);
                len = (int)ms.Position;
            }

            int count = SteamFriends.GetFriendCount(EFriendFlags.k_EFriendFlagImmediate);
            int inGame = 0;
            for (int i = 0; i < count; i++)
            {
                CSteamID f = SteamFriends.GetFriendByIndex(i, EFriendFlags.k_EFriendFlagImmediate);
                if (!SteamFriends.GetFriendGamePlayed(f, out FriendGameInfo_t g) || g.m_gameID.AppID().m_AppId != BannerlordAppId)
                    continue;
                inGame++;
                SteamNetworking.AcceptP2PSessionWithUser(f);
                SteamNetworking.SendP2PPacket(f, Tx, (uint)len, EP2PSend.k_EP2PSendUnreliable, Channel);
            }

            if (inGame != _friendsInGame)
            {
                _friendsInGame = inGame;
                VrLog.Info("TEST 1470 coop pose: " + inGame + " Steam friend(s) in Bannerlord; "
                           + Peers.Count + " answering.");
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Receive(double now)
        {
            for (int guard = 0; guard < 64 && SteamNetworking.IsP2PPacketAvailable(out uint size, Channel); guard++)
            {
                if (!SteamNetworking.ReadP2PPacket(Rx, (uint)Rx.Length, out size, out CSteamID from, Channel))
                    break;
                if (size > Rx.Length)
                    continue;
                try { Parse((int)size, from.m_SteamID, now); }
                catch (EndOfStreamException) { }
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SendTo(ulong id, int len, EP2PSend mode)
        {
            SteamNetworking.SendP2PPacket(new CSteamID(id), Tx, (uint)len, mode, Channel);
        }
    }
}
