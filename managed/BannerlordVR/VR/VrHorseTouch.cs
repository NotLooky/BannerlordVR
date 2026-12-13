using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Path = System.IO.Path;
using BinaryReader = System.IO.BinaryReader;
using BinaryWriter = System.IO.BinaryWriter;
using System.Threading.Tasks;
using BannerlordVR.Interop;
using TaleWorlds.Core;
using TaleWorlds.DotNet;
using TaleWorlds.Engine;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;

namespace BannerlordVR.VR
{
    /// <summary>
    /// TEST 875/876 (horse_touch): every horse within reach is solid to your hands -
    /// "I want to pet it". TEST 890: a horse is its own skin (VrHorseShape maps of
    /// its meshes, riding its live bones - Touch/Nearest); only when its meshes
    /// cannot be read is it, in the world solver (VrWorldCollide, beside your own
    /// shield and weapon), a few capsules rebuilt every tick:
    ///  * the barrel: the monster's own body_capsule (monsters.xml: horse r 0.4 at
    ///    1.15 m, 1.0 ahead .. 0.57 behind), its radius x horse_touch_body_scale - the
    ///    engine's is the collision hull, wider than the hide;
    ///  * the neck and head: the game's detailed ReinCollisionBody from cloth_bodies.xml,
    ///    skinned to this horse's current bones; bone bodies and the tapered neck
    ///    are fallbacks when that authored geometry is unavailable;
    /// each padded horse_touch_pad_m, all x the horse's scale. Only hand and forearm
    /// colliders stop on them - a blade swung from the saddle never catches its own
    /// horse's neck. A hand sliding along one strokes it (Stroke): a soft rumble while
    /// it moves, and a calm snort from the horse after horse_pet_snort_m of stroking,
    /// at most every horse_pet_gap_s.
    /// </summary>
    internal static class VrHorseTouch
    {
        internal static readonly bool Enabled = VrConfig.Bool("horse_touch", true);
        private static readonly float ReachM = VrConfig.Float("horse_touch_reach_m", 3.5f);
        private static readonly float BodyScale = VrConfig.Float("horse_touch_body_scale", 0.8f);
        private static readonly float PadM = VrConfig.Float("horse_touch_pad_m", 0.02f);
        private static readonly float NeckRoot = VrConfig.Float("rein_neck_r_root", 0.24f);
        private static readonly float NeckHead = VrConfig.Float("rein_neck_r_head", 0.12f);
        private static readonly float StrokeMps = VrConfig.Float("horse_pet_min_mps", 0.06f);
        private static readonly float RumbleAmp = VrConfig.Float("horse_pet_rumble", 0.12f);
        private static readonly float SnortM = VrConfig.Float("horse_pet_snort_m", 0.6f);
        private static readonly float SnortGapS = VrConfig.Float("horse_pet_gap_s", 5f);
        /// <summary>TEST 900: 0 = no horse is touchable; any other value = the one horse (yours, else the nearest).</summary>
        private static readonly int MaxHorses = Math.Max(0, (int)VrConfig.Float("horse_touch_max", 1f));

        /// <summary>TEST 890: the horse's own meshes as its contact shape
        /// (VrHorseShape), padded horse_touch_skin_pad_m; TEST 880's capsules only when
        /// its meshes cannot be read.</summary>
        private static readonly bool MeshOn = VrConfig.Bool("horse_touch_mesh", true);
        private static readonly float MeshPadM = VrConfig.Float("horse_touch_skin_pad_m", 0.003f);
        private static readonly float SliceM = Math.Max(0.005f, VrConfig.Float("horse_touch_slice_m", 0.015f));
        private static readonly int AngleBins = Math.Max(8, Math.Min(128, (int)VrConfig.Float("horse_touch_angles", 48f)));

        private struct Placed
        {
            public VrHorseShape.Placement Place;   // the map on its bone's world frame (unit axes) and scale
            public Vec3 Centre;
            public float Bound;
            public int Horse;
        }

        private static readonly List<Placed> _placed = new List<Placed>();
        private static readonly Dictionary<UIntPtr, List<VrHorseShape.Map>> _shapeOf = new Dictionary<UIntPtr, List<VrHorseShape.Map>>();
        private static readonly Dictionary<string, List<VrHorseShape.Map>> _shapeBy = new Dictionary<string, List<VrHorseShape.Map>>();
        private static bool _loggedScale;

        /// <summary>True when this tick has any horse geometry at all.</summary>
        internal static bool Any => Capsules.Count > 0 || _placed.Count > 0;

        /// <summary>
        /// TEST 890: this horse's skin maps on its bones as they are now. Built once
        /// per horse model + harness (shared by every horse wearing the same), at
        /// most one build a tick; until built (or if its meshes cannot be read) the
        /// horse keeps TEST 880's capsules.
        /// </summary>
        private static bool PlaceShape(Agent horse, Skeleton skeleton)
        {
            if (!_shapeOf.TryGetValue(skeleton.Pointer, out List<VrHorseShape.Map> maps))
            {
                // TEST 898: never built in the frame - one horse at a time is read a
                // few thousand vertices a tick and fitted on a worker; it keeps its
                // capsules until then. 896's fit took ~1 s on the game thread.
                if (_pending == null)
                    Start(horse, skeleton);
                if (!_shapeOf.TryGetValue(skeleton.Pointer, out maps))
                    return false;
            }

            if (maps == null || maps.Count == 0)
                return false;

            GameEntity entity = horse.AgentVisuals?.GetEntity();
            if (entity == null)
                return false;

            int before = _placed.Count;
            sbyte bones = skeleton.GetBoneCount();
            MatrixFrame global = entity.GetGlobalFrame();
            foreach (VrHorseShape.Map map in maps)
            {
                if (map.Bone < 0 || map.Bone >= bones)
                    continue;

                MatrixFrame world = global.TransformToParent(skeleton.SafeGetBoneEntitialFrameWithIndex(map.Bone));

                float k = world.rotation.s.Length;
                if (!(k > 0.2f && k < 5f) || (world.origin - horse.Position).Length > 4f * k)
                    continue;

                MatrixFrame q = world;
                q.rotation.s *= 1f / k;
                q.rotation.f *= 1f / world.rotation.f.Length;
                q.rotation.u *= 1f / world.rotation.u.Length;
                Vec3 centre = world.TransformToParent(map.Centre);
                if (horse.Index == _cutHorse && Vec3.DotProduct(centre, _cutN) + map.Bound * k < _cutO)
                    continue;   // TEST 901: all of it behind the saddle cut
                _placed.Add(new Placed
                {
                    Place = new VrHorseShape.Placement { Map = map, Q = q, K = k },
                    Centre = centre, Bound = map.Bound * k, Horse = horse.Index,
                });
            }

            if (!_loggedScale && _placed.Count > before)
            {
                _loggedScale = true;
                VrLog.Info(string.Format(CultureInfo.InvariantCulture,
                    "TEST 890 horse skin: horse {0} placed {1} map(s); bone frame scale {2:F3}, agent scale {3:F3} (should match).",
                    horse.Index, _placed.Count - before, _placed[before].Place.K, horse.AgentScale));
            }

            return _placed.Count > before;
        }

        /// <summary>TEST 898: one horse's skin on its way - its meshes read a slice a
        /// tick (main thread, engine calls), then fitted on a worker.</summary>
        private sealed class Pending
        {
            public Mission Mission;
            public UIntPtr Skeleton;
            public string Key, Name, Names, Source, Head;
            public sbyte HeadBone;
            public readonly List<Mesh> Meshes = new List<Mesh>();
            public int Next;
            public Mesh Copy;
            public ManagedMeshEditOperations Ops;
            public int Count, V;
            public readonly List<Vec3> Vertices = new List<Vec3>();
            public MatrixFrame[] Rest;
            public sbyte[] Parent;
            public Task<List<VrHorseShape.Map>> Fit;
            public double ReadMs, MostMs;
            public bool Cached;
            public readonly System.Diagnostics.Stopwatch Clock = System.Diagnostics.Stopwatch.StartNew();
        }

        private static Pending _pending;

        /// <summary>TEST 899: each horse look's bind-pose vertices on disk, by its
        /// skeleton + mesh names. shortcut: keyed on names only - a game update that
        /// reshapes a mesh under the same name keeps the old cache; delete the folder
        /// (horse_skin_cache = 0 to bypass).</summary>
        private static readonly bool CacheOn = VrConfig.Bool("horse_skin_cache", true);

        private static string CacheFile(string key)
        {
            ulong hash = 14695981039346656037UL;
            foreach (char c in key)
            {
                hash ^= c;
                hash *= 1099511628211UL;
            }
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Mount and Blade II Bannerlord",
                                "BannerlordVR", "horse-skin", hash.ToString("x16", CultureInfo.InvariantCulture) + ".bin");
        }

        private const int CacheMagic = 0x31485642;   // "BVH1"

        private static void SaveCache(string file, string key, List<Vec3> vertices)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                string temp = file + ".tmp";
                using (var w = new BinaryWriter(File.Create(temp)))
                {
                    w.Write(CacheMagic);
                    w.Write(key);
                    w.Write(vertices.Count);
                    foreach (Vec3 v in vertices)
                    {
                        w.Write(v.x);
                        w.Write(v.y);
                        w.Write(v.z);
                    }
                }
                if (File.Exists(file))
                    File.Delete(file);
                File.Move(temp, file);
            }
            catch (Exception)
            {
                // No cache: the next session reads the meshes again.
            }
        }

        private static bool LoadCache(string file, string key, List<Vec3> into)
        {
            using (var r = new BinaryReader(File.OpenRead(file)))
            {
                if (r.ReadInt32() != CacheMagic || r.ReadString() != key)
                    return false;
                int count = r.ReadInt32();
                if (count < 0 || count > 2000000)
                    return false;
                for (int i = 0; i < count; i++)
                    into.Add(new Vec3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle()));
                return true;
            }
        }
        private static readonly int ReadPerTick = Math.Max(200, (int)VrConfig.Float("horse_touch_read_per_tick", 3000f));

        private static void Start(Agent horse, Skeleton skeleton)
        {
            var job = new Pending { Mission = _mission, Skeleton = skeleton.Pointer, HeadBone = horse.Monster.HeadLookDirectionBoneIndex };
            var names = new List<string>();
            try
            {
                foreach (Mesh m in skeleton.GetAllMeshes())
                {
                    string name = m?.Name ?? string.Empty;
                    // Reins are VrRope's (and cloth); LODs repeat LOD0.
                    if (m == null || name.Contains(".lod") || name.IndexOf("rein", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        Release(m);
                        continue;
                    }
                    job.Meshes.Add(m);
                    names.Add(name);
                }

                names.Sort(StringComparer.Ordinal);
                job.Name = skeleton.GetName() ?? "?";
                job.Names = string.Join(", ", names);
                job.Key = job.Name + "|" + string.Join(",", names);
                if (_shapeBy.TryGetValue(job.Key, out List<VrHorseShape.Map> shared))
                {
                    _shapeOf[skeleton.Pointer] = shared;
                    Drop(job);
                    return;
                }

                sbyte count = skeleton.GetBoneCount();
                job.Rest = VrRope.RestFrames(skeleton, skeleton.GetName(), out job.Source);
                job.Parent = new sbyte[count];
                for (sbyte i = 0; i < count && i >= 0; i++)
                    job.Parent[i] = skeleton.GetParentBoneIndex(i);
                job.Head = job.HeadBone >= 0 && job.HeadBone < count ? skeleton.SafeGetBoneName(job.HeadBone) : "?";
                _pending = job;

                // TEST 899: read before (any session) - no engine copy at all; load and
                // fit on the worker. The copy is one ~20-25 ms engine call that cannot be split.
                string file = CacheFile(job.Key);
                if (CacheOn && File.Exists(file))
                {
                    Drop(job);
                    job.Cached = true;
                    string key = job.Key;
                    MatrixFrame[] rest = job.Rest;
                    sbyte[] parent = job.Parent;
                    float slice = SliceM;
                    int angles = AngleBins;
                    List<Vec3> into = job.Vertices;
                    job.Fit = Task.Run(() =>
                    {
                        if (!LoadCache(file, key, into))
                            throw new InvalidDataException("horse skin cache " + file + " does not match");
                        return into.Count >= 200 ? VrHorseShape.Build(into, rest, parent, slice, angles) : new List<VrHorseShape.Map>();
                    });
                }
            }
            catch (Exception ex)
            {
                Drop(job);
                _shapeOf[skeleton.Pointer] = null;
                VrLog.Error("TEST 890 horse skin: reading the horse's meshes failed; TEST 880 capsules instead.", ex);
            }
        }

        /// <summary>TEST 898: the pending horse a step on - up to ReadPerTick vertices
        /// read, or its worker's fit collected.</summary>
        private static void Advance()
        {
            Pending job = _pending;
            if (job == null)
                return;

            if (job.Fit == null)
            {
                long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                try
                {
                    int budget = ReadPerTick;
                    while (budget > 0 && job.Next <= job.Meshes.Count)
                    {
                        if (job.Ops == null)
                        {
                            if (job.Next == job.Meshes.Count)
                                break;
                            Open(job, job.Meshes[job.Next]);
                            if (job.Ops == null)
                            {
                                job.Next++;
                                continue;
                            }
                        }

                        for (; job.V < job.Count && budget > 0; job.V++, budget--)
                        {
                            Vec3 v = job.Ops.GetPositionOfVertex(job.V);
                            if (v.LengthSquared < 25f && !float.IsNaN(v.LengthSquared))
                                job.Vertices.Add(v);
                        }

                        if (job.V >= job.Count)
                        {
                            Close(job);
                            job.Next++;
                        }
                    }
                }
                catch (Exception ex)
                {
                    Drop(job);
                    _pending = null;
                    _shapeBy[job.Key] = new List<VrHorseShape.Map>();
                    VrLog.Error("TEST 890 horse skin: reading the horse's meshes failed; TEST 880 capsules instead.", ex);
                    return;
                }
                finally
                {
                    double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                    job.ReadMs += ms;
                    job.MostMs = Math.Max(job.MostMs, ms);
                }

                if (job.Next < job.Meshes.Count || job.Ops != null)
                    return;

                Drop(job);
                List<Vec3> vertices = job.Vertices;
                MatrixFrame[] rest = job.Rest;
                sbyte[] parent = job.Parent;
                float slice = SliceM;
                int angles = AngleBins;
                string cacheFile = CacheOn ? CacheFile(job.Key) : null, cacheKey = job.Key;
                job.Fit = Task.Run(() =>
                {
                    if (cacheFile != null && vertices.Count >= 200)
                        SaveCache(cacheFile, cacheKey, vertices);
                    return vertices.Count >= 200 ? VrHorseShape.Build(vertices, rest, parent, slice, angles) : new List<VrHorseShape.Map>();
                });
                return;
            }

            if (!job.Fit.IsCompleted)
                return;

            _pending = null;
            List<VrHorseShape.Map> maps;
            if (job.Fit.IsFaulted && job.Cached)
            {
                // A cache that does not load: read the horse the slow way after all.
                VrLog.Info("TEST 899 horse skin: the cache did not load (" + job.Fit.Exception?.GetBaseException().Message
                           + "); reading the horse's meshes instead.");
                try { File.Delete(CacheFile(job.Key)); } catch (Exception) { }
                _shapeBy.Remove(job.Key);
                return;
            }
            if (job.Fit.IsFaulted)
            {
                maps = new List<VrHorseShape.Map>();
                VrLog.Error("TEST 890 horse skin: fitting the horse's skin failed; TEST 880 capsules instead.",
                            job.Fit.Exception?.GetBaseException());
            }
            else
                maps = job.Fit.Result;

            _shapeBy[job.Key] = maps;
            if (ReferenceEquals(job.Mission, _mission))
                _shapeOf[job.Skeleton] = maps;

            int slices = 0;
            var head = string.Empty;
            foreach (VrHorseShape.Map map in maps)
            {
                slices += map.Slices;
                if (map.Bone == job.HeadBone)
                    head = string.Format(CultureInfo.InvariantCulture, "; head bone {0} has {1} vertices over {2:F2} m",
                                         job.Head, map.Points, map.Slices * map.Dt);
            }

            VrLog.Info(string.Format(CultureInfo.InvariantCulture,
                "TEST 890 horse skin: '{0}' {1} mesh(es) [{2}], {3} vertices -> {4} bone map(s), {5} slices x {6} angles{7}; "
                + "rest pose from {8}; TEST 898: read {9:F1} ms on the game thread (at most {10:F1} ms a tick, {11} a tick), "
                + "ready {12:F0} ms after it came near (fit on a worker){14}.{13}", job.Name, job.Meshes.Count, job.Names,
                job.Vertices.Count, maps.Count, slices, AngleBins, head, job.Source, job.ReadMs, job.MostMs, ReadPerTick,
                job.Clock.Elapsed.TotalMilliseconds, maps.Count == 0 ? " No skin: TEST 880 capsules instead." : string.Empty,
                job.Cached ? "; TEST 899: vertices from the disk cache, no engine copy" : "; TEST 899: vertices saved to the disk cache"));
        }

        /// <summary>A mesh's bind-pose copy to read vertices from (VrHandMesh.Read's).</summary>
        private static void Open(Pending job, Mesh source)
        {
            Material material = source.GetMaterial();
            if (material == null)
                return;

            job.Copy = Mesh.CreateMeshWithMaterial(material);
            Release(material);
            job.Ops = ManagedMeshEditOperations.Create(job.Copy);
            job.Ops.AddSkinnedMeshWithColor(source, MatrixFrame.Identity, new Vec3(1f, 1f, 1f));
            job.Count = Math.Max(0, VrDrawnBow.VertexCount(job.Ops));
            job.V = 0;
        }

        private static void Close(Pending job)
        {
            Release(job.Ops);
            Release(job.Copy);
            job.Ops = null;
            job.Copy = null;
        }

        /// <summary>Every engine reference the job holds let go (its vertices stay).</summary>
        private static void Drop(Pending job)
        {
            Close(job);
            foreach (Mesh m in job.Meshes)
                Release(m);
            job.Next = job.Meshes.Count;
        }

        private static void Release(NativeObject o)
        {
            try
            {
                o?.ManualInvalidate();
            }
            catch (Exception)
            {
                // Its scene took it already.
            }
        }

        /// <summary>
        /// TEST 890/894: the horse skin near segment a-b within `reach` of it, at
        /// fixed points along the segment (its ends and every ~2.5 cm between) - each
        /// point (`at`), the skin's outward normal and the distance to it (negative
        /// inside), as one blended surface over every bone map near (VrHorseShape.Skin).
        /// 890 slid one point per map along the segment by the map's coarse bins, so the
        /// push moved along the palm frame to frame and turned the hand: "jitter".
        /// Up to at.Length of them, the nearest kept.
        /// </summary>
        internal static int Touch(Vec3 a, Vec3 b, float reach, Vec3[] at, Vec3[] n, float[] d, int[] horse)
        {
            int count = 0;
            int max = Math.Min(Math.Min(at.Length, n.Length), Math.Min(d.Length, horse.Length));
            if (max <= 0 || !Candidates(a, b, reach))
                return 0;

            Vec3 ab = b - a;
            int samples = 1 + Math.Min(SamplesMax - 1, (int)Math.Ceiling(ab.Length / SampleM));
            for (int s = 0; s < samples; s++)
            {
                Vec3 x = samples == 1 ? a : a + ab * (s / (float)(samples - 1));
                if (!SkinAt(x, reach, out Vec3 normal, out float distance, out int who))
                    continue;

                int slot = count;
                if (count == max)
                {
                    slot = 0;
                    for (int j = 1; j < max; j++)
                    {
                        if (d[j] > d[slot])
                            slot = j;
                    }
                    if (d[slot] <= distance)
                        continue;
                }
                else
                    count++;

                at[slot] = x;
                n[slot] = normal;
                d[slot] = distance;
                horse[slot] = who;
            }

            return count;
        }

        /// <summary>TEST 890/891: the nearest horse skin to segment a-b within reach.</summary>
        internal static bool Nearest(Vec3 a, Vec3 b, float reach, out Vec3 at, out Vec3 normal, out float distance)
        {
            at = normal = Vec3.Zero;
            distance = float.MaxValue;
            if (!Candidates(a, b, reach))
                return false;

            Vec3 ab = b - a;
            int samples = 1 + Math.Min(SamplesMax - 1, (int)Math.Ceiling(ab.Length / SampleM));
            for (int s = 0; s < samples; s++)
            {
                Vec3 x = samples == 1 ? a : a + ab * (s / (float)(samples - 1));
                if (SkinAt(x, reach, out Vec3 nx, out float dx, out _) && dx < distance)
                {
                    at = x;
                    normal = nx;
                    distance = dx;
                }
            }

            return distance < float.MaxValue;
        }

        private const float SampleM = 0.035f;   // TEST 899: was 2.5 cm
        private const int SamplesMax = 9;
        private static readonly List<VrHorseShape.Placement> _cand = new List<VrHorseShape.Placement>();
        private static readonly List<int> _candHorse = new List<int>();

        /// <summary>The maps whose bound comes within reach of segment a-b (and the
        /// skin's blend), into _cand.</summary>
        private static bool Candidates(Vec3 a, Vec3 b, float reach)
        {
            _cand.Clear();
            _candHorse.Clear();
            float near = reach + 0.02f;
            foreach (Placed p in _placed)
            {
                if (VrHorseShape.SegmentDistanceSq(p.Centre, a, b) > (p.Bound + near) * (p.Bound + near))
                    continue;
                _cand.Add(p.Place);
                _candHorse.Add(p.Horse);
            }

            return _cand.Count > 0;
        }

        /// <summary>TEST 895: a horse is soft and alive - a point claimed deeper than
        /// horse_touch_max_depth_m in it (a misread, or the head swung through your
        /// hand) is no contact, and one inside is pushed out at most
        /// horse_touch_push_m a tick, never thrown.</summary>
        private static readonly float MaxDepthM = Math.Max(0.005f, VrConfig.Float("horse_touch_max_depth_m", 0.04f));
        private static readonly float MaxPushM = Math.Max(0.001f, VrConfig.Float("horse_touch_push_m", 0.01f));

        private static bool SkinAt(Vec3 x, float reach, out Vec3 normal, out float distance, out int horse)
        {
            horse = -1;
            if (!VrHorseShape.Skin(_cand, x, reach + MeshPadM, out distance, out normal, out int nearest))
                return false;

            distance -= MeshPadM;
            if (distance < -MaxDepthM)
                return false;
            distance = Math.Max(distance, -MaxPushM);
            horse = _candHorse[nearest];
            if (Behind(horse, x - normal * distance))
                return false;   // TEST 901: the touched skin is behind the saddle cut
            return distance < reach;
        }

        internal struct Capsule
        {
            public Vec3 A, B;
            public float R;
            public int Horse;   // agent index
        }

        internal static readonly List<Capsule> Capsules = new List<Capsule>();
        private static Mission _mission;
        private static float _stamp = -1f;
        private static bool _logged;
        private static readonly Dictionary<UIntPtr, List<VrRope.Collider>> _rigs = new Dictionary<UIntPtr, List<VrRope.Collider>>();
        private static readonly Dictionary<sbyte, MatrixFrame> _bones = new Dictionary<sbyte, MatrixFrame>();

        private static readonly float[] _stroked = new float[2];
        private static readonly long[] _rumbleAt = new long[2];
        private static readonly Dictionary<int, long> _snortAt = new Dictionary<int, long>();
        private static readonly Random _random = new Random();

        /// <summary>TEST 927: no horse is solid while you get on or off one (the
        /// animation swings the arms through it), nor for horse_touch_mount_grace_ms
        /// after - a hand that ends inside the horse is not shoved out.</summary>
        private static readonly float MountGraceS = Math.Max(0f, VrConfig.Float("horse_touch_mount_grace_ms", 400f) * 0.001f);
        private static long _mountingAt;

        private static bool Mounting(Agent player)
        {
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            bool mounting = VrRein.Mounting;
            try
            {
                for (int channel = 0; channel < 2 && !mounting; channel++)
                {
                    Agent.ActionCodeType type = player.GetCurrentActionType(channel);
                    mounting = type == Agent.ActionCodeType.Mount || type == Agent.ActionCodeType.Dismount;
                }
            }
            catch (Exception)
            {
                // No action to read: not mounting.
            }

            if (mounting)
                _mountingAt = now;
            return _mountingAt != 0 && now - _mountingAt < (long)(MountGraceS * System.Diagnostics.Stopwatch.Frequency);
        }

        /// <summary>This tick's horse capsules (built once per mission tick).</summary>
        internal static List<Capsule> Fill(Mission mission, Agent player)
        {
            if (!Enabled || mission == null || player == null || Mounting(player))
            {
                Capsules.Clear();
                _placed.Clear();
                return Capsules;
            }

            if (!ReferenceEquals(mission, _mission))
            {
                _mission = mission;
                _snortAt.Clear();
                _rigs.Clear();
                _shapeOf.Clear();   // skeleton pointers are reused by the next scene
                _stamp = -1f;
                if (_pending != null && _pending.Fit == null)
                {
                    Drop(_pending);   // still reading a horse of the old scene
                    _pending = null;
                }
            }

            if (mission.CurrentTime == _stamp)
                return Capsules;

            _stamp = mission.CurrentTime;
            Capsules.Clear();
            _placed.Clear();
            Advance();

            // TEST 900: ONE horse is touchable - your own while you ride it, else the
            // nearest within reach ("my horse or the one horse near me"; 898 took 2).
            Agent horse = player.MountAgent;
            if (horse == null || !horse.IsActive() || horse.Monster == null)
            {
                horse = null;
                Vec3 eye = player.GetEyeGlobalPosition();
                float best = ReachM;
                foreach (Agent agent in mission.Agents)
                {
                    if (agent == null || !agent.IsMount || !agent.IsActive() || agent.Monster == null)
                        continue;
                    float d = (agent.Position - eye).Length;
                    if (d <= best)
                    {
                        best = d;
                        horse = agent;
                    }
                }
            }

            int horses = 0;
            _cutHorse = -1;
            if (horse != null && MaxHorses > 0)
            {
                try
                {
                    Cut(horse, player);
                    if (Add(horse))
                        horses++;
                }
                catch (Exception)
                {
                    // That horse stays air this tick.
                }
            }

            if (!_logged && (Capsules.Count > 0 || _placed.Count > 0))
            {
                _logged = true;
                VrLog.Info(string.Format(CultureInfo.InvariantCulture,
                    "TEST 875 horse touch: {0} capsule(s) + {5} skin map(s) on {1} horse(s) within {2:F1} m (barrel radius x{3:F2}, "
                    + "pad {4:F3} m, skin pad {6:F3} m) - hands and forearms stop on them.", Capsules.Count, horses, ReachM, BodyScale,
                    PadM, _placed.Count, MeshPadM));
            }

            return Capsules;
        }

        /// <summary>
        /// TEST 901 ("when I'm riding, only from the head until before the saddle is
        /// touchable - the saddle causes a lot of jank"): the horse you ride is cut by a
        /// plane across it, horse_ride_touch_front_m ahead of the rider's seat bone,
        /// facing forward. Nothing behind it touches: no saddle, barrel or rump.
        /// </summary>
        private static readonly float RideFrontM = VrConfig.Float("horse_ride_touch_front_m", 0.30f);

        /// <summary>TEST 902 ("skip the whole saddle" - the hand still met its front
        /// arch): the cut is also at least this far ahead of the neck-root bone (the
        /// withers, where the saddle's front sits), whichever is further forward.</summary>
        private static readonly float RideNeckM = VrConfig.Float("horse_ride_touch_neck_m", 0.12f);
        private static bool _loggedCut;
        private static int _cutHorse = -1;
        private static Vec3 _cutN;
        private static float _cutO;

        private static void Cut(Agent horse, Agent player)
        {
            _cutHorse = -1;
            if (player == null || !ReferenceEquals(player.MountAgent, horse))
                return;

            MatrixFrame frame = horse.Frame;
            Vec3 forward = frame.rotation.f;
            forward.z = 0f;
            if (forward.Normalize() < 1e-3f)
                return;

            Vec3 seat = player.Position;
            sbyte bone = horse.Monster.RiderSitBoneIndex;
            if (VrRope.BoneWorld(horse, bone, out MatrixFrame sit))
                seat = sit.origin;
            float scale = horse.AgentScale > 0.1f ? horse.AgentScale : 1f;
            float bySeat = Vec3.DotProduct(seat, forward) + RideFrontM * scale;
            float byNeck = float.MinValue;
            if (VrRope.BoneWorld(horse, horse.Monster.NeckRootBoneIndex, out MatrixFrame neck))
                byNeck = Vec3.DotProduct(neck.origin, forward) + RideNeckM * scale;
            _cutHorse = horse.Index;
            _cutN = forward;
            _cutO = Math.Max(bySeat, byNeck);

            if (!_loggedCut)
            {
                _loggedCut = true;
                VrLog.Info(string.Format(CultureInfo.InvariantCulture,
                    "TEST 902 ride cut: neck root {0} m ahead of the seat bone; the cut is {1:F2} m ahead of the seat ({2}). "
                    + "horse_ride_touch_neck_m / horse_ride_touch_front_m move it.",
                    byNeck == float.MinValue ? "?" : (Vec3.DotProduct(neck.origin - seat, forward)).ToString("F2", CultureInfo.InvariantCulture),
                    _cutO - Vec3.DotProduct(seat, forward), byNeck >= bySeat ? "by the neck root" : "by the seat"));
            }
        }

        /// <summary>TEST 901: behind the ridden horse's cut (or not that horse: false).</summary>
        private static bool Behind(int horse, Vec3 p) => horse == _cutHorse && Vec3.DotProduct(p, _cutN) < _cutO;

        private static bool Add(Agent horse)
        {
            Monster m = horse.Monster;
            float scale = horse.AgentScale > 0.1f ? horse.AgentScale : 1f;
            MatrixFrame frame = horse.Frame;
            int before = Capsules.Count;

            Skeleton skin = horse.AgentVisuals?.GetSkeleton();
            if (MeshOn && skin != null && PlaceShape(horse, skin))
                return true;

            if (m.BodyCapsuleRadius > 0.05f && horse.Index != _cutHorse)
            {
                Capsules.Add(new Capsule
                {
                    A = frame.TransformToParent(m.BodyCapsulePoint1 * scale),
                    B = frame.TransformToParent(m.BodyCapsulePoint2 * scale),
                    R = (m.BodyCapsuleRadius * BodyScale + PadM) * scale,
                    Horse = horse.Index,
                });
            }

            MBAgentVisuals visuals = horse.AgentVisuals;
            Skeleton skeleton = visuals?.GetSkeleton();
            int bodies = 0;
            if (skeleton != null && !AddRig(horse, skeleton, scale))
            {
                sbyte count = skeleton.GetBoneCount();
                foreach (sbyte bone in new[] { m.ReinCollision1BoneIndex, m.ReinCollision2BoneIndex, m.HeadLookDirectionBoneIndex })
                {
                    if (bone < 0 || bone >= count || !VrRope.BoneWorld(horse, bone, out MatrixFrame world))
                        continue;

                    CapsuleData d = default;
                    skeleton.GetBoneBody(bone, ref d);
                    if (d.Radius < 0.01f || d.Radius > 0.6f)
                        continue;

                    Capsules.Add(new Capsule
                    {
                        A = world.TransformToParent(d.P1),
                        B = world.TransformToParent(d.P2),
                        R = (d.Radius + PadM) * scale,
                        Horse = horse.Index,
                    });
                    bodies++;
                }

                if (bodies == 0 && VrRope.BoneWorld(horse, m.NeckRootBoneIndex, out MatrixFrame root)
                    && VrRope.BoneWorld(horse, m.HeadLookDirectionBoneIndex, out MatrixFrame head))
                {
                    // shortcut: a mean-radius neck only when no authored shapes exist; fit a missing monster if it feels wrong.
                    Capsules.Add(new Capsule
                    {
                        A = root.origin, B = head.origin,
                        R = ((NeckRoot + NeckHead) * 0.5f + PadM) * scale,
                        Horse = horse.Index,
                    });
                }
            }

            // A capsule thrown far off (a bad bone frame) is dropped, not collided with.
            // TEST 901: and on the ridden horse, one with both ends behind the saddle cut.
            for (int i = Capsules.Count - 1; i >= before; i--)
            {
                if (Behind(horse.Index, Capsules[i].A) && Behind(horse.Index, Capsules[i].B))
                {
                    Capsules.RemoveAt(i);
                    continue;
                }
                if (!((Capsules[i].A - horse.Position).Length <= 4f * scale)
                    || !((Capsules[i].B - horse.Position).Length <= 4f * scale)
                    || !(Capsules[i].R > 0f && Capsules[i].R < scale))
                    Capsules.RemoveAt(i);
            }

            return Capsules.Count > before;
        }

        private static bool AddRig(Agent horse, Skeleton skeleton, float scale)
        {
            string body = horse.Monster.ReinCollisionBody;
            if (string.IsNullOrEmpty(body))
                return false;

            if (!_rigs.TryGetValue(skeleton.Pointer, out List<VrRope.Collider> rig))
            {
                rig = new List<VrRope.Collider>();
                _rigs[skeleton.Pointer] = rig;
                try
                {
                    string source = VrRope.LoadBody(body, skeleton, rig);
                    VrLog.Info("TEST 880 horse touch: " + source + "; horse " + horse.Index + ", scale "
                        + scale.ToString("F2", CultureInfo.InvariantCulture) + ".");
                }
                catch (Exception ex)
                {
                    rig.Clear();
                    VrLog.Info("TEST 880 horse touch: could not load '" + body + "'; bone-body fallback. " + ex.Message);
                }
            }

            int before = Capsules.Count;
            _bones.Clear();
            foreach (VrRope.Collider c in rig)
            {
                if (!VrRope.Place(horse, c.A, _bones, out Vec3 a) || !VrRope.Place(horse, c.B, _bones, out Vec3 b)
                    || !((a - horse.Position).Length < 4f * scale) || !((b - horse.Position).Length < 4f * scale))
                    continue;

                float radius = (Math.Max(c.RA, c.RB) + PadM) * scale;
                if (!(radius > 0f && radius < scale))
                    continue;
                Capsules.Add(new Capsule { A = a, B = b, R = radius, Horse = horse.Index });
            }

            return Capsules.Count > before;
        }

        /// <summary>The horse whose capsule is nearest a point, by agent index; -1 none.</summary>
        internal static int HorseAt(Vec3 p)
        {
            int best = -1;
            float bestD = float.MaxValue;
            if (Candidates(p, p, 0.3f) && SkinAt(p, 0.3f, out _, out float skin, out int who))
            {
                bestD = skin;
                best = who;
            }

            foreach (Capsule c in Capsules)
            {
                Vec3 ab = c.B - c.A;
                float t = ab.LengthSquared > 1e-8f ? Math.Max(0f, Math.Min(1f, Vec3.DotProduct(p - c.A, ab) / ab.LengthSquared)) : 0f;
                float d = (c.A + ab * t - p).Length - c.R;
                if (d < bestD)
                {
                    bestD = d;
                    best = c.Horse;
                }
            }

            return best;
        }

        /// <summary>
        /// TEST 876: hand `side` (0 left, 1 right) rests on a horse at `at`, sliding
        /// `speed` m/s along it. A stroke rumbles softly while it moves; enough of it
        /// and the horse snorts (its own idle vocal), never more often than SnortGapS.
        /// </summary>
        internal static void Stroke(int side, VrHand controller, Vec3 at, float speed, float dt)
        {
            if (!Enabled || side < 0 || side > 1)
                return;

            if (speed < StrokeMps || dt <= 0f)
            {
                _stroked[side] = Math.Max(0f, _stroked[side] - dt * 0.5f);
                return;
            }

            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (now >= _rumbleAt[side])
            {
                _rumbleAt[side] = now + System.Diagnostics.Stopwatch.Frequency / 20;
                try
                {
                    NativeMethods.bvr_trigger_haptic((int)controller, Math.Min(0.3f, RumbleAmp * (0.6f + speed)), 0.03f);
                }
                catch (Exception)
                {
                    // No pulse is ever worth a throw in the hand pass.
                }
            }

            _stroked[side] += speed * dt;
            if (_stroked[side] < SnortM)
                return;

            _stroked[side] = 0f;
            int horse = HorseAt(at);
            Mission mission = Mission.Current;
            if (horse < 0 || mission == null)
                return;

            if (_snortAt.TryGetValue(horse, out long last) && now - last < (long)(SnortGapS * System.Diagnostics.Stopwatch.Frequency))
                return;

            Agent agent = mission.FindAgentWithIndex(horse);
            if (agent == null || !agent.IsActive())
                return;

            _snortAt[horse] = now;
            Vec3 headAt = agent.GetEyeGlobalPosition();
            string path = _random.Next(2) == 0 ? "event:/mission/movement/foley/animals/horse/idle_a"
                                                : "event:/mission/movement/foley/animals/horse/idle_b";
            VrCombatSound.Play(mission, path, headAt, horse, -1);
            VrLog.Info("TEST 876 pet: stroked the horse (" + horse + ") - it snorts.");
        }

        internal static void Reset()
        {
            Capsules.Clear();
            _mission = null;
            _stamp = -1f;
            _rigs.Clear();
            _placed.Clear();
            _shapeOf.Clear();
            _snortAt.Clear();
            _stroked[0] = _stroked[1] = 0f;
        }
    }
}
