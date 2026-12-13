using System;
using System.Collections.Generic;
using TaleWorlds.Library;

namespace BannerlordVR.VR
{
    /// <summary>
    /// TEST 890: a horse's own skin as its contact geometry - "make the horse body
    /// very very accurate, specially the head". TEST 880's authored rein capsules
    /// are the rein's collision body, not the hide; fingers sank into the cheek.
    ///
    /// Every vertex of the horse's meshes (bind pose - the engine hands out no skin
    /// weights) rides the bone whose segment is nearest it. Each bone's vertices
    /// become a radius map round an axis through them: slices along the axis, each
    /// with its own centre, holding the outermost vertex per angle. The map is in
    /// the bone's own frame, so the head's geometry goes down with the head as the
    /// horse grazes. Signed distance = radial excess over the map, capped at the
    /// slices' ends; normal = its gradient. Pure; the math tests build one.
    /// </summary>
    public static class VrHorseShape
    {
        public sealed class Map
        {
            public sbyte Bone;
            public Vec3 C, U, V, W;   // axis frame in the bone's rest frame
            public float T0, Dt;
            public int Slices, Angles;
            public float[] Cv, Cw;    // each slice's centre across the axis
            public float[] R;         // outermost radius, Slices x Angles
            public Vec3 Centre;       // bound in the bone's frame
            public float Bound;
            public int Points;

            // The vertices themselves, their normals and a grid over them: near
            // the skin the distance is to their planes, not to the map's bins.
            public Vec3[] P, N;
            public float[] S;   // TEST 895/896: each vertex's spacing to its neighbours (4th nearest distinct)
            public float MaxS;
            public float[] Kappa;   // TEST 896: curvature along the normal (negative = convex), 1/m
            public Dictionary<long, List<int>> Grid;
        }

        private const float Cell = 0.04f, Near = 0.03f;

        private const float TwoPi = (float)(2.0 * Math.PI);

        /// <summary>
        /// The maps of a mesh in model (bind) space. `rest` = each bone's rest frame,
        /// `parent` = its parent (-1 for the root, which owns nothing: it sits on
        /// the ground under the horse). A bone with fewer than minPoints vertices
        /// gives them to its runner-up.
        /// </summary>
        public static List<Map> Build(IList<Vec3> vertices, MatrixFrame[] rest, sbyte[] parent,
                                      float slice = 0.015f, int angles = 48, int minPoints = 12)
        {
            int bones = rest.Length;
            var segA = new List<Vec3>();
            var segB = new List<Vec3>();
            var segOwner = new List<sbyte>();
            for (sbyte i = 0; i < bones && i >= 0; i++)
            {
                sbyte p = parent[i];
                if (p >= 0 && p < bones && parent[p] >= 0)
                {
                    segA.Add(rest[p].origin);
                    segB.Add(rest[i].origin);
                    segOwner.Add(p);
                }

                bool leaf = true;
                for (int c = 0; c < bones && leaf; c++)
                    leaf = parent[c] != i;
                if (leaf && p >= 0)
                {
                    segA.Add(rest[i].origin);
                    segB.Add(rest[i].origin);
                    segOwner.Add(i);
                }
            }

            var maps = new List<Map>();
            if (segOwner.Count == 0 || vertices.Count == 0)
                return maps;

            var owner = new sbyte[vertices.Count];
            var second = new sbyte[vertices.Count];
            var count = new int[bones];
            for (int v = 0; v < vertices.Count; v++)
            {
                float best = float.MaxValue, next = float.MaxValue;
                sbyte b0 = -1, b1 = -1;
                for (int s = 0; s < segOwner.Count; s++)
                {
                    float d = SegmentDistanceSq(vertices[v], segA[s], segB[s]);
                    if (d < best)
                    {
                        if (segOwner[s] != b0)
                        {
                            next = best;
                            b1 = b0;
                        }
                        best = d;
                        b0 = segOwner[s];
                    }
                    else if (d < next && segOwner[s] != b0)
                    {
                        next = d;
                        b1 = segOwner[s];
                    }
                }

                owner[v] = b0;
                second[v] = b1;
                count[b0]++;
            }

            for (int v = 0; v < vertices.Count; v++)
            {
                if (count[owner[v]] < minPoints && second[v] >= 0 && count[second[v]] >= minPoints)
                    owner[v] = second[v];
            }

            var local = new List<Vec3>();
            for (sbyte b = 0; b < bones && b >= 0; b++)
            {
                local.Clear();
                for (int v = 0; v < vertices.Count; v++)
                {
                    if (owner[v] == b)
                        local.Add(rest[b].TransformToLocal(vertices[v]));
                }

                if (local.Count < minPoints)
                    continue;

                Vec3 child = Vec3.Zero;
                float far = 0f;
                for (int c = 0; c < bones; c++)
                {
                    if (parent[c] != b)
                        continue;
                    Vec3 l = rest[b].TransformToLocal(rest[c].origin);
                    if (l.Length > far)
                    {
                        far = l.Length;
                        child = l;
                    }
                }

                Map m = Fit(local, far > 0.03f ? child * (1f / far) : Vec3.Zero, slice, angles);
                m.Bone = b;
                maps.Add(m);
            }

            Outer(maps, rest);
            Neighbourhoods(maps, rest, false);
            Orient(maps, rest, segA, segB, segOwner);
            Neighbourhoods(maps, rest, true);
            return maps;
        }

        /// <summary>
        /// TEST 894: every vertex normal faces out of the horse, consistently over
        /// the surface. No rule per vertex holds in a concave spot (in the throat a
        /// neck vertex is nearer the head's bone, and faces it), so: from the
        /// vertices farthest from the horse's middle (there "out" is plain), the
        /// orientation spreads to neighbours along the surface - within OrientM and
        /// in the tangent plane, never across a gap to the surface facing it. A
        /// piece no spread reaches is turned away from its own bone's segments.
        /// TEST 895: a hair card or strap can still come out wrong here, so Skin
        /// checks it per query (a vote of the neighbours, and the outer shape).
        /// </summary>
        private static void Orient(List<Map> maps, MatrixFrame[] rest, List<Vec3> segA, List<Vec3> segB, List<sbyte> owner)
        {
            var at = new List<Vec3>();
            var nrm = new List<Vec3>();
            var from = new List<int>();
            var mapOf = new List<int>();
            for (int mi = 0; mi < maps.Count; mi++)
            {
                Map m = maps[mi];
                for (int i = 0; i < m.P.Length; i++)
                {
                    at.Add(rest[m.Bone].TransformToParent(m.P[i]));
                    nrm.Add(rest[m.Bone].rotation.TransformToParent(m.N[i]));
                    from.Add(i);
                    mapOf.Add(mi);
                }
            }

            int count = at.Count;
            if (count == 0)
                return;

            Vec3 middle = Vec3.Zero;
            foreach (Vec3 v in at)
                middle += v;
            middle *= 1f / count;

            var grid = new Dictionary<long, List<int>>();
            for (int i = 0; i < count; i++)
            {
                long key = Key((int)Math.Floor(at[i].x / OrientM), (int)Math.Floor(at[i].y / OrientM), (int)Math.Floor(at[i].z / OrientM));
                if (!grid.TryGetValue(key, out List<int> cell))
                    grid[key] = cell = new List<int>();
                cell.Add(i);
            }

            var order = new int[count];
            var far = new float[count];
            for (int i = 0; i < count; i++)
            {
                order[i] = i;
                far[i] = -(at[i] - middle).LengthSquared;
            }
            Array.Sort(far, order);

            var done = new bool[count];
            var queue = new Queue<int>();
            bool first = true;
            foreach (int seed in order)
            {
                if (done[seed])
                    continue;

                Vec3 outward = first ? at[seed] - middle : OwnOutward(at[seed], maps[mapOf[seed]].Bone, segA, segB, owner);
                first = false;
                if (Vec3.DotProduct(nrm[seed], outward) < 0f)
                    nrm[seed] = -nrm[seed];
                done[seed] = true;
                queue.Enqueue(seed);
                while (queue.Count > 0)
                {
                    int u = queue.Dequeue();
                    int cx = (int)Math.Floor(at[u].x / OrientM), cy = (int)Math.Floor(at[u].y / OrientM), cz = (int)Math.Floor(at[u].z / OrientM);
                    for (int dx = -1; dx <= 1; dx++)
                        for (int dy = -1; dy <= 1; dy++)
                            for (int dz = -1; dz <= 1; dz++)
                            {
                                if (!grid.TryGetValue(Key(cx + dx, cy + dy, cz + dz), out List<int> cell))
                                    continue;
                                foreach (int v in cell)
                                {
                                    if (done[v])
                                        continue;
                                    Vec3 r = at[v] - at[u];
                                    float l2 = r.LengthSquared;
                                    if (l2 >= OrientM * OrientM)
                                        continue;
                                    // Along the surface only: not out along the normal to a facing one.
                                    float up = Vec3.DotProduct(r, nrm[u]);
                                    if (up * up > 0.25f * l2)
                                        continue;
                                    if (Vec3.DotProduct(nrm[v], nrm[u]) < 0f)
                                        nrm[v] = -nrm[v];
                                    done[v] = true;
                                    queue.Enqueue(v);
                                }
                            }
                }
            }

            for (int i = 0; i < count; i++)
            {
                Map m = maps[mapOf[i]];
                m.N[from[i]] = rest[m.Bone].rotation.TransformToLocal(nrm[i]);
            }
        }

        private const float OrientM = 0.03f;

        private static Vec3 OwnOutward(Vec3 model, sbyte bone, List<Vec3> segA, List<Vec3> segB, List<sbyte> owner)
        {
            float best = float.MaxValue;
            Vec3 foot = model;
            for (int s = 0; s < segA.Count; s++)
            {
                if (owner[s] != bone)
                    continue;
                Vec3 ab = segB[s] - segA[s];
                float l = ab.LengthSquared;
                float t = l > 1e-10f ? Math.Max(0f, Math.Min(1f, Vec3.DotProduct(model - segA[s], ab) / l)) : 0f;
                Vec3 q = segA[s] + ab * t;
                float d = (q - model).LengthSquared;
                if (d < best)
                {
                    best = d;
                    foot = q;
                }
            }
            return model - foot;
        }

        /// <summary>TEST 894: only the outer skin touches - a vertex more than
        /// BuriedSelfM inside its own map (teeth, the mouth, hide under a strap) or
        /// BuriedOtherM inside another bone's (a surface tucked under the next) is
        /// dropped from the planes; the maps keep every vertex. A hand over a buried
        /// surface had its nearest vertex flip between it and the skin above: the
        /// normal swung 126 degrees in 2 mm.</summary>
        private static void Outer(List<Map> maps, MatrixFrame[] rest)
        {
            var kept = new List<Vec3>();
            foreach (Map m in maps)
            {
                kept.Clear();
                foreach (Vec3 p in m.P)
                {
                    bool buried = Eval(m, p) < -BuriedSelfM;
                    Vec3 model = rest[m.Bone].TransformToParent(p);
                    foreach (Map o in maps)
                    {
                        if (buried)
                            break;
                        if (o == m)
                            continue;
                        Vec3 q = rest[o.Bone].TransformToLocal(model);
                        buried = (q - o.Centre).LengthSquared < o.Bound * o.Bound && Eval(o, q) < -BuriedOtherM;
                    }
                    if (!buried)
                        kept.Add(p);
                }

                if (kept.Count >= 4 && kept.Count < m.P.Length)
                    Vertices(m, kept);
            }
        }

        private const float BuriedSelfM = 0.02f, BuriedOtherM = 0.025f;

        /// <summary>One bone's map from its points (its own frame). The axis is the
        /// points' long axis when they are elongated (head, neck, legs), else the
        /// way to the bone's child (a slab of the barrel along the spine).</summary>
        public static Map Fit(List<Vec3> points, Vec3 childDir, float slice, int angles)
        {
            Vec3 mean = Vec3.Zero;
            foreach (Vec3 p in points)
                mean += p;
            mean *= 1f / points.Count;

            float xx = 0, xy = 0, xz = 0, yy = 0, yz = 0, zz = 0;
            foreach (Vec3 p in points)
            {
                Vec3 d = p - mean;
                xx += d.x * d.x; xy += d.x * d.y; xz += d.x * d.z;
                yy += d.y * d.y; yz += d.y * d.z; zz += d.z * d.z;
            }

            Vec3 Mul(Vec3 a) => new Vec3(xx * a.x + xy * a.y + xz * a.z, xy * a.x + yy * a.y + yz * a.z,
                                         xz * a.x + yz * a.y + zz * a.z);
            Vec3 e1 = Power(Mul, new Vec3(0.57f, 0.58f, 0.58f), Vec3.Zero, out float l1);
            Power(Mul, Perpendicular(e1), e1, out float l2);
            Vec3 u = l1 > 2.25f * l2 || childDir.LengthSquared < 0.5f ? e1 : childDir;

            Vec3 v = Perpendicular(u);
            Vec3 w = Vec3.CrossProduct(u, v);
            float t0 = float.MaxValue, t1 = float.MinValue;
            foreach (Vec3 p in points)
            {
                float t = Vec3.DotProduct(p - mean, u);
                t0 = Math.Min(t0, t);
                t1 = Math.Max(t1, t);
            }

            int n = Math.Max(1, Math.Min(96, (int)Math.Ceiling((t1 - t0) / slice)));
            var m = new Map
            {
                C = mean, U = u, V = v, W = w, T0 = t0, Dt = Math.Max(1e-3f, (t1 - t0) / n), Slices = n, Angles = angles,
                Cv = new float[n], Cw = new float[n], R = new float[n * angles], Points = points.Count,
            };

            // Each slice's centre: the middle of its points' extent across the axis.
            var lo = new Vec3[n];
            var hi = new Vec3[n];
            var has = new bool[n];
            foreach (Vec3 p in points)
            {
                Vec3 d = p - mean;
                int i = SliceOf(m, Vec3.DotProduct(d, u));
                float a = Vec3.DotProduct(d, v), b = Vec3.DotProduct(d, w);
                if (!has[i])
                {
                    lo[i] = hi[i] = new Vec3(a, b, 0f);
                    has[i] = true;
                    continue;
                }
                lo[i] = new Vec3(Math.Min(lo[i].x, a), Math.Min(lo[i].y, b), 0f);
                hi[i] = new Vec3(Math.Max(hi[i].x, a), Math.Max(hi[i].y, b), 0f);
            }

            for (int i = 0; i < n; i++)
            {
                if (has[i])
                {
                    m.Cv[i] = (lo[i].x + hi[i].x) * 0.5f;
                    m.Cw[i] = (lo[i].y + hi[i].y) * 0.5f;
                }
            }
            FillSlices(m.Cv, has);
            FillSlices(m.Cw, has);

            for (int k = 0; k < m.R.Length; k++)
                m.R[k] = -1f;
            foreach (Vec3 p in points)
            {
                Vec3 d = p - mean;
                int i = SliceOf(m, Vec3.DotProduct(d, u));
                float a = Vec3.DotProduct(d, v) - m.Cv[i], b = Vec3.DotProduct(d, w) - m.Cw[i];
                int bin = (int)((Math.Atan2(b, a) + Math.PI) / TwoPi * angles) % angles;
                float r = (float)Math.Sqrt(a * a + b * b);
                if (r > m.R[i * angles + bin])
                    m.R[i * angles + bin] = r;
            }

            FillRings(m);

            Vec3 centre = mean + u * ((t0 + t1) * 0.5f);
            float bound = 0f;
            foreach (Vec3 p in points)
                bound = Math.Max(bound, (p - centre).Length);
            m.Centre = centre;
            m.Bound = bound + 0.01f;
            Vertices(m, points);
            return m;
        }

        /// <summary>Each vertex's normal from its neighbours' plane (their least
        /// spread), turned outward by the map.</summary>
        private static void Vertices(Map m, List<Vec3> points)
        {
            m.P = points.ToArray();
            m.N = new Vec3[m.P.Length];
            m.S = new float[m.P.Length];
            m.Grid = new Dictionary<long, List<int>>();
            for (int i = 0; i < m.P.Length; i++)
            {
                long key = Key(m.P[i]);
                if (!m.Grid.TryGetValue(key, out List<int> cell))
                    m.Grid[key] = cell = new List<int>();
                cell.Add(i);
            }

            // TEST 896: each vertex's neighbourhood is its KNear nearest DISTINCT
            // vertices within NormalM - not everything within 3 cm. The body's mesh is
            // sparse (4-5 cm) and repeats vertices on UV seams: 895 took the smallest gap
            // (a seam twin, ~0) as the spacing and left sparse vertices with the coarse
            // shape's normal - the hide read 2.5 cm bumps under a sliding hand.
            var near = new List<int>();
            var byDistance = new List<KeyValuePair<float, int>>();
            for (int i = 0; i < m.P.Length; i++)
            {
                Gather(m, m.P[i], near, (int)Math.Ceiling(NormalM / Cell));
                byDistance.Clear();
                foreach (int j in near)
                {
                    float l2 = (m.P[j] - m.P[i]).LengthSquared;
                    if (l2 > TwinM * TwinM && l2 < NormalM * NormalM)
                        byDistance.Add(new KeyValuePair<float, int>(l2, j));
                }
                byDistance.Sort((x, y) => x.Key.CompareTo(y.Key));
                int k = Math.Min(KNear, byDistance.Count);
                m.S[i] = k >= 4 ? (float)Math.Sqrt(byDistance[3].Key) : NormalM;

                Vec3 outward = Gradient(m, m.P[i]);
                if (k < 3)
                {
                    m.N[i] = outward.LengthSquared > 1e-8f ? outward.NormalizedCopy() : m.U;
                    continue;
                }

                Vec3 mean = m.P[i];
                for (int q = 0; q < k; q++)
                    mean += m.P[byDistance[q].Value];
                mean *= 1f / (k + 1);
                float xx = 0, xy = 0, xz = 0, yy = 0, yz = 0, zz = 0;
                for (int q = -1; q < k; q++)
                {
                    Vec3 d = (q < 0 ? m.P[i] : m.P[byDistance[q].Value]) - mean;
                    xx += d.x * d.x; xy += d.x * d.y; xz += d.x * d.z;
                    yy += d.y * d.y; yz += d.y * d.z; zz += d.z * d.z;
                }

                // The least eigenvector = the largest of (trace - C).
                float tr = xx + yy + zz;
                Vec3 Mul(Vec3 a) => new Vec3((tr - xx) * a.x - xy * a.y - xz * a.z, -xy * a.x + (tr - yy) * a.y - yz * a.z,
                                             -xz * a.x - yz * a.y + (tr - zz) * a.z);
                Vec3 start = outward.LengthSquared > 1e-8f ? outward.NormalizedCopy() : new Vec3(0.57f, 0.58f, 0.58f);
                Vec3 normal = Power(Mul, start, Vec3.Zero, out _);
                if (Vec3.DotProduct(normal, outward) < 0f)
                    normal = -normal;
                m.N[i] = normal;
            }
        }

        private const float NormalM = 0.08f, TwinM = 0.001f;
        private const float BlendSpacing = 1.2f;
        private const int KNear = 10;

        /// <summary>
        /// TEST 896: each vertex's neighbourhood over EVERY bone's vertices (model
        /// space), not just its own bone's: at the seams between bones (25 on the
        /// horse) a one-sided neighbourhood tilted the normal and the curvature, and
        /// the hide stepped under a sliding hand. First pass: spacing (4th nearest
        /// distinct vertex) and the normal (least spread of the KNear nearest, turned
        /// out by its own bone's shape). Second (after Orient): the curvature along
        /// the final normal, mean of 2 (v_k - v).n / |v_k - v|^2, clamped to a 3 cm
        /// radius either way (negative where the hide curves away).
        /// </summary>
        private static void Neighbourhoods(List<Map> maps, MatrixFrame[] rest, bool curvature)
        {
            var at = new List<Vec3>();
            var mapOf = new List<int>();
            var from = new List<int>();
            for (int mi = 0; mi < maps.Count; mi++)
            {
                for (int i = 0; i < maps[mi].P.Length; i++)
                {
                    at.Add(rest[maps[mi].Bone].TransformToParent(maps[mi].P[i]));
                    mapOf.Add(mi);
                    from.Add(i);
                }
            }

            var grid = new Dictionary<long, List<int>>();
            for (int i = 0; i < at.Count; i++)
            {
                long key = Key(at[i]);
                if (!grid.TryGetValue(key, out List<int> cell))
                    grid[key] = cell = new List<int>();
                cell.Add(i);
            }

            int rings = (int)Math.Ceiling(NormalM / Cell);
            var byDistance = new List<KeyValuePair<float, int>>();
            foreach (Map m in maps)
            {
                if (curvature)
                    m.Kappa = new float[m.P.Length];
                m.MaxS = 0f;
            }

            for (int i = 0; i < at.Count; i++)
            {
                Map m = maps[mapOf[i]];
                MatrixFrame frame = rest[m.Bone];
                int vi = from[i];
                byDistance.Clear();
                int cx = (int)Math.Floor(at[i].x / Cell), cy = (int)Math.Floor(at[i].y / Cell), cz = (int)Math.Floor(at[i].z / Cell);
                for (int dx = -rings; dx <= rings; dx++)
                    for (int dy = -rings; dy <= rings; dy++)
                        for (int dz = -rings; dz <= rings; dz++)
                        {
                            if (!grid.TryGetValue(Key(cx + dx, cy + dy, cz + dz), out List<int> cell))
                                continue;
                            foreach (int j in cell)
                            {
                                float l2 = (at[j] - at[i]).LengthSquared;
                                if (l2 > TwinM * TwinM && l2 < NormalM * NormalM)
                                    byDistance.Add(new KeyValuePair<float, int>(l2, j));
                            }
                        }
                byDistance.Sort((x, y) => x.Key.CompareTo(y.Key));
                int k = Math.Min(KNear, byDistance.Count);

                if (curvature)
                {
                    if (k < 3)
                        continue;
                    Vec3 n = frame.rotation.TransformToParent(m.N[vi]);
                    float sum = 0f;
                    for (int q = 0; q < k; q++)
                        sum += 2f * Vec3.DotProduct(at[byDistance[q].Value] - at[i], n) / byDistance[q].Key;
                    m.Kappa[vi] = Math.Max(-33f, Math.Min(33f, sum / k));
                    continue;
                }

                m.S[vi] = k >= 4 ? (float)Math.Sqrt(byDistance[3].Key) : NormalM;
                m.MaxS = Math.Max(m.MaxS, m.S[vi]);
                Vec3 outward = frame.rotation.TransformToParent(Gradient(m, m.P[vi]));
                if (k < 3)
                {
                    m.N[vi] = frame.rotation.TransformToLocal(outward.LengthSquared > 1e-8f ? outward.NormalizedCopy()
                                                                                           : frame.rotation.TransformToParent(m.U));
                    continue;
                }

                Vec3 mean = at[i];
                for (int q = 0; q < k; q++)
                    mean += at[byDistance[q].Value];
                mean *= 1f / (k + 1);
                float xx = 0, xy = 0, xz = 0, yy = 0, yz = 0, zz = 0;
                for (int q = -1; q < k; q++)
                {
                    Vec3 d = (q < 0 ? at[i] : at[byDistance[q].Value]) - mean;
                    xx += d.x * d.x; xy += d.x * d.y; xz += d.x * d.z;
                    yy += d.y * d.y; yz += d.y * d.z; zz += d.z * d.z;
                }

                // The least eigenvector = the largest of (trace - C).
                float tr = xx + yy + zz;
                Vec3 Mul(Vec3 a) => new Vec3((tr - xx) * a.x - xy * a.y - xz * a.z, -xy * a.x + (tr - yy) * a.y - yz * a.z,
                                             -xz * a.x - yz * a.y + (tr - zz) * a.z);
                Vec3 start = outward.LengthSquared > 1e-8f ? outward.NormalizedCopy() : new Vec3(0.57f, 0.58f, 0.58f);
                Vec3 normal = Power(Mul, start, Vec3.Zero, out _);
                if (Vec3.DotProduct(normal, outward) < 0f)
                    normal = -normal;
                m.N[vi] = frame.rotation.TransformToLocal(normal);
            }
        }

        private static long Key(Vec3 p) =>
            Key((int)Math.Floor(p.x / Cell), (int)Math.Floor(p.y / Cell), (int)Math.Floor(p.z / Cell));

        private static long Key(int x, int y, int z) =>
            ((long)x & 0x1FFFFF) | (((long)y & 0x1FFFFF) << 21) | (((long)z & 0x1FFFFF) << 42);

        private static void Gather(Map m, Vec3 p, List<int> into, int rings = 1)
        {
            into.Clear();
            for (int dx = -rings; dx <= rings; dx++)
                for (int dy = -rings; dy <= rings; dy++)
                    for (int dz = -rings; dz <= rings; dz++)
                    {
                        if (m.Grid.TryGetValue(Key(p + new Vec3(dx * Cell, dy * Cell, dz * Cell)), out List<int> cell))
                            into.AddRange(cell);
                    }
        }

        private static Vec3 Gradient(Map m, Vec3 p)
        {
            const float h = 0.004f;
            return new Vec3(
                Eval(m, p + new Vec3(h, 0f, 0f)) - Eval(m, p - new Vec3(h, 0f, 0f)),
                Eval(m, p + new Vec3(0f, h, 0f)) - Eval(m, p - new Vec3(0f, h, 0f)),
                Eval(m, p + new Vec3(0f, 0f, h)) - Eval(m, p - new Vec3(0f, 0f, h))) * (0.5f / h);
        }

        private static int SliceOf(Map m, float t) =>
            Math.Max(0, Math.Min(m.Slices - 1, (int)((t - m.T0) / m.Dt)));

        /// <summary>Angles no vertex fell in take the ring's neighbours across the
        /// gap. A sparse ring (an end of the bone's piece) borrows the nearest full
        /// ring's value instead when that is smaller - no bulge into the air.</summary>
        private static void FillRings(Map m)
        {
            int n = m.Slices, a = m.Angles;
            var filled = new int[n];
            for (int i = 0; i < n; i++)
            {
                for (int j = 0; j < a; j++)
                {
                    if (m.R[i * a + j] >= 0f)
                        filled[i]++;
                }
            }

            var raw = (float[])m.R.Clone();
            for (int i = 0; i < n; i++)
            {
                if (filled[i] == 0)
                    continue;

                int full = -1;
                if (filled[i] < a / 3)
                {
                    for (int k = 1; k < n && full < 0; k++)
                    {
                        if (i - k >= 0 && filled[i - k] >= a / 3)
                            full = i - k;
                        else if (i + k < n && filled[i + k] >= a / 3)
                            full = i + k;
                    }
                }

                for (int j = 0; j < a; j++)
                {
                    if (raw[i * a + j] >= 0f)
                        continue;

                    int back = 1, fwd = 1;
                    while (raw[i * a + (j - back + a) % a] < 0f)
                        back++;
                    while (raw[i * a + (j + fwd) % a] < 0f)
                        fwd++;
                    float rb = raw[i * a + (j - back + a) % a], rf = raw[i * a + (j + fwd) % a];
                    float r = (rb * fwd + rf * back) / (back + fwd);
                    if (full >= 0)
                    {
                        float there = raw[full * a + j];
                        if (there >= 0f)
                            r = Math.Min(r, there);
                    }
                    m.R[i * a + j] = r;
                }
            }

            // Empty rings (a gap along the axis): between their neighbours.
            var has = new bool[n];
            for (int i = 0; i < n; i++)
                has[i] = filled[i] > 0;
            var column = new float[n];
            for (int j = 0; j < a; j++)
            {
                for (int i = 0; i < n; i++)
                    column[i] = m.R[i * a + j];
                FillSlices(column, has);
                for (int i = 0; i < n; i++)
                    m.R[i * a + j] = Math.Max(0f, column[i]);
            }
        }

        /// <summary>Values where !has, linear between the nearest that have one
        /// (held at the ends).</summary>
        private static void FillSlices(float[] values, bool[] has)
        {
            int n = values.Length;
            for (int i = 0; i < n; i++)
            {
                if (has[i])
                    continue;
                int b = i - 1, f = i + 1;
                while (b >= 0 && !has[b])
                    b--;
                while (f < n && !has[f])
                    f++;
                if (b < 0 && f >= n)
                    return;
                values[i] = b < 0 ? values[f] : f >= n ? values[b]
                          : values[b] + (values[f] - values[b]) * (i - b) / (float)(f - b);
            }
        }

        /// <summary>Signed distance-like value of a point in the bone's frame:
        /// negative inside. Radially it is the excess over the map; its gradient
        /// length corrects that to a distance (Distance).</summary>
        public static float Eval(Map m, Vec3 p)
        {
            Vec3 d = p - m.C;
            float t = Vec3.DotProduct(d, m.U);
            float t1 = m.T0 + m.Dt * m.Slices;
            float tc = Math.Max(m.T0, Math.Min(t1, t));
            float s = (tc - m.T0) / m.Dt - 0.5f;
            int i0 = Math.Max(0, Math.Min(m.Slices - 1, (int)Math.Floor(s)));
            int i1 = Math.Min(m.Slices - 1, i0 + 1);
            float fs = Math.Max(0f, Math.Min(1f, s - i0));

            float qv = Vec3.DotProduct(d, m.V) - (m.Cv[i0] + (m.Cv[i1] - m.Cv[i0]) * fs);
            float qw = Vec3.DotProduct(d, m.W) - (m.Cw[i0] + (m.Cw[i1] - m.Cw[i0]) * fs);
            float rho = (float)Math.Sqrt(qv * qv + qw * qw);
            float ang = (float)((Math.Atan2(qw, qv) + Math.PI) / TwoPi * m.Angles) - 0.5f;
            int a0 = (int)Math.Floor(ang);
            float fa = ang - a0;
            a0 = ((a0 % m.Angles) + m.Angles) % m.Angles;
            int a1 = (a0 + 1) % m.Angles;
            int n = m.Angles;
            float r0 = m.R[i0 * n + a0] + (m.R[i0 * n + a1] - m.R[i0 * n + a0]) * fa;
            float r1 = m.R[i1 * n + a0] + (m.R[i1 * n + a1] - m.R[i1 * n + a0]) * fa;
            float e = rho - (r0 + (r1 - r0) * fs);

            float axial = Math.Abs(t - tc);
            if (axial > 0f)
                return e <= 0f ? axial : (float)Math.Sqrt(axial * axial + e * e);
            return Math.Max(e, Math.Max(t - t1, m.T0 - t));
        }

        /// <summary>One map on its bone as it is now: the bone's world frame with
        /// unit axes and its scale.</summary>
        public struct Placement
        {
            public Map Map;
            public MatrixFrame Q;
            public float K;
        }

        /// <summary>Within this of a vertex the skin is the vertices' own planes.</summary>
        public const float MaxNear = 0.15f;

        /// <summary>Vertices this much further than the nearest still blend in.</summary>
        private const float BlendM = 0.02f;

        [ThreadStatic] private static Vec3[] _local;
        [ThreadStatic] private static bool[] _far;

        /// <summary>
        /// TEST 894 ("touching the horse, hand and fingers jitter and shake"): the
        /// skin of all these maps as ONE surface - the distance from `world` and the
        /// outward normal, both smooth as the point moves. 890 asked each bone map on
        /// its own and switched to the map's ~1 cm bins at 3 cm off the skin (where a
        /// touching palm's axis sits), and every overlapping map added a contact of its
        /// own. Here: the nearest vertex of any map within MaxNear (ring by ring), then
        /// every vertex of every map within BlendM past it, a point-to-plane distance
        /// weighted 1/r^4 tapering to 0 at the cut. No vertex near: inside a map is a
        /// hit by that map's value, else air. `nearest` = the map index the nearest
        /// vertex came from.
        /// </summary>
        public static bool Skin(IList<Placement> maps, Vec3 world, float reach, out float distance, out Vec3 normal,
                                out int nearest)
        {
            distance = float.MaxValue;
            normal = Vec3.Zero;
            nearest = -1;
            int count = maps.Count;
            if (count == 0)
                return false;
            if (_local == null || _local.Length < count)
            {
                _local = new Vec3[Math.Max(count, 64)];
                _far = new bool[_local.Length];
            }

            float limit = Math.Max(0.01f, Math.Min(MaxNear, reach + BlendM));
            float r0sq = limit * limit;
            Vec3 n0 = Vec3.Zero, r0w = Vec3.Zero;
            float s0 = 0f;
            for (int i = 0; i < count; i++)
            {
                Placement pl = maps[i];
                _local[i] = pl.Q.rotation.TransformToLocal(world - pl.Q.origin) * (1f / pl.K);
                float centre = (_local[i] - pl.Map.Centre).Length;
                _far[i] = centre > pl.Map.Bound + limit / pl.K;
                if (pl.Map.P == null || _far[i])
                    continue;
                float d2 = NearestSq(pl.Map, _local[i], (float)Math.Sqrt(r0sq) / pl.K, out int j0) * pl.K * pl.K;
                if (d2 < r0sq)
                {
                    r0sq = d2;
                    nearest = i;
                    n0 = pl.Q.rotation.TransformToParent(pl.Map.N[j0]);
                    s0 = pl.Map.S[j0] * pl.K;
                    r0w = pl.Q.rotation.TransformToParent((_local[i] - pl.Map.P[j0]) * pl.K);
                }
            }

            // TEST 898: the skin is within the nearest vertex's spacing of it, so past
            // reach + that there is no contact - unless the point is deep inside.
            if (nearest >= 0 && (float)Math.Sqrt(r0sq) - s0 > reach && UnionValue(maps, count) > -SureOutsideM)
                return false;

            if (nearest >= 0)
            {
                float vote = 0f;
                float r0 = (float)Math.Sqrt(r0sq);
                float sw = 0f, sd = 0f;
                Vec3 sn = Vec3.Zero;
                for (int i = 0; i < count; i++)
                {
                    Placement pl = maps[i];
                    if (pl.Map.P == null || _far[i])
                        continue;
                    Map m = pl.Map;
                    Vec3 p = _local[i];
                    // TEST 896: each vertex blends out to its own reach - r0 plus its
                    // spacing (a sparse body patch reaches further than the dense head);
                    // nothing here hangs on WHICH vertex is nearest, so the surface does
                    // not jump when that changes (895: 8 -> 4 mm in one 2 mm slide).
                    // TEST 898: as wide as the vertices HERE need (the nearest's spacing,
                    // with room), not the bone's widest - 343 grid cells a point on the body.
                    float gatherL = (r0 + Math.Min(Math.Max(BlendM, 1.5f * BlendSpacing * s0),
                                                   Math.Max(BlendM, BlendSpacing * m.MaxS * pl.K))) / pl.K;
                    int rings = (int)Math.Ceiling(gatherL / Cell);
                    int cx = (int)Math.Floor(p.x / Cell), cy = (int)Math.Floor(p.y / Cell), cz = (int)Math.Floor(p.z / Cell);
                    for (int dx = -rings; dx <= rings; dx++)
                        for (int dy = -rings; dy <= rings; dy++)
                            for (int dz = -rings; dz <= rings; dz++)
                            {
                                if (!m.Grid.TryGetValue(Key(cx + dx, cy + dy, cz + dz), out List<int> cell))
                                    continue;
                                foreach (int j in cell)
                                {
                                    Vec3 r = (p - m.P[j]) * pl.K;
                                    float r2 = r.LengthSquared;
                                    float sj = m.S[j] * pl.K;
                                    float cutJ = r0 + Math.Max(BlendM, BlendSpacing * sj);
                                    if (r2 >= cutJ * cutJ)
                                        continue;

                                    // Only the nearest vertex's own surface: full weight to
                                    // 45 degrees off it, none past 60 (a seam, a mane card, a
                                    // strap's edge) - and its own sheet: full weight within
                                    // SheetM (+ curvature) of its tangent plane, none at twice
                                    // that (a saddle flap's far side, the hide under a strap).
                                    Vec3 rw = pl.Q.rotation.TransformToParent(r);
                                    Vec3 along = r0w - rw;   // nearest vertex -> this one
                                    float tol = SheetM + along.LengthSquared * SheetCurve;
                                    float sheet = Math.Max(0f, Math.Min(1f, 2f - Math.Abs(Vec3.DotProduct(along, n0)) / tol));
                                    if (sheet <= 0f)
                                        continue;
                                    Vec3 nl = m.N[j];
                                    Vec3 nj = pl.Q.rotation.TransformToParent(nl);
                                    float c = Vec3.DotProduct(nj, n0);
                                    bool against = c < 0f;
                                    float kj = m.Kappa[j] / pl.K;
                                    if (against)
                                    {
                                        nl = -nl;
                                        nj = -nj;
                                        c = -c;
                                        kj = -kj;
                                    }
                                    float agree = Math.Max(0f, Math.Min(1f, (c - 0.5f) / 0.2f));
                                    float taper = 1f - r2 / (cutJ * cutJ);
                                    float shape = taper * taper * agree * agree * sheet * sheet;
                                    // 1/r^4 softened by the vertex's own spacing: on a sparse hide
                                    // the nearest vertex no longer owns the plane outright.
                                    float soft = r2 + 0.25f * sj * sj;
                                    float w = shape / (soft * soft + 1e-14f);
                                    vote += against ? -shape : shape;   // the vote: every neighbour alike, not 1/r^4

                                    // TEST 896: the vertex's own curvature carries its plane round
                                    // the hide - flat planes from vertices 4-5 cm apart cut inside a
                                    // curved body and read it ~6 mm near.
                                    float h = Vec3.DotProduct(r, nl);
                                    float lateral2 = Math.Max(0f, r2 - h * h);
                                    float bend = Math.Max(-0.02f, Math.Min(0.02f, -0.5f * kj * lateral2));
                                    sw += w;
                                    sd += w * (h + bend);
                                    sn += nj * w;
                                }
                            }
                }

                if (sw > 0f && sn.Normalize() > 1e-6f)
                {
                    normal = sn;
                    distance = sd / sw;

                    // TEST 895: which way is out is checked here, per query - 894 trusted
                    // the stored signs, and a hair card or strap edge can turn a patch
                    // inside out: a hand in the air read as deep inside and was thrown
                    // ("the hand flies far away"). The neighbours vote; then a point
                    // clearly outside the outer shapes (past their bins' error) is outside.
                    if (vote < 0f)
                    {
                        distance = -distance;
                        normal = -normal;
                    }
                    if (distance < 0f && UnionValue(maps, count) > SureOutsideM)
                    {
                        distance = -distance;
                        normal = -normal;
                    }
                    // TEST 895: outside, never nearer than the nearest vertex less its
                    // spacing - a hair card's plane runs off through the air.
                    if (distance > 0f)
                        distance = Math.Max(distance, (float)Math.Sqrt(r0sq) - s0);
                    return true;
                }
            }

            // Far from every vertex: only being inside counts.
            for (int i = 0; i < count; i++)
            {
                float f = Eval(maps[i].Map, _local[i]) * maps[i].K;
                if (f < distance)
                {
                    distance = f;
                    nearest = i;
                }
            }

            if (!(distance < 0f))
            {
                distance = float.MaxValue;
                nearest = -1;
                return false;
            }

            Placement inside = maps[nearest];
            Vec3 g = Gradient(inside.Map, _local[nearest]);
            float gl = g.Length;
            normal = gl > 1e-4f ? inside.Q.rotation.TransformToParent(g * (1f / gl)) : inside.Q.rotation.TransformToParent(inside.Map.U);
            distance /= Math.Max(1f, Math.Min(3f, gl));
            return true;
        }

        /// <summary>The outer shapes' union (min over the near maps of Eval, world m)
        /// at the point already in _local; past SureOutsideM it is outside for certain.</summary>
        private static float UnionValue(IList<Placement> maps, int count)
        {
            float best = float.MaxValue;
            for (int i = 0; i < count; i++)
            {
                if (!_far[i])
                    best = Math.Min(best, Eval(maps[i].Map, _local[i]) * maps[i].K);
            }
            return best;
        }

        private const float SureOutsideM = 0.015f;

        /// <summary>TEST 896: a vertex is on the nearest vertex's sheet within SheetM
        /// of its tangent plane, plus the drop of an 8 cm curve over how far along it lies.</summary>
        private const float SheetM = 0.003f, SheetCurve = 1f / (2f * 0.08f);   // a hide curving no tighter than 8 cm

        /// <summary>The squared distance from p to the map's nearest vertex within
        /// `limit` (bone frame), ring by ring; MaxValue when none.</summary>
        private static float NearestSq(Map m, Vec3 p, float limit, out int index)
        {
            index = -1;
            float best = limit * limit;
            bool found = false;
            int rings = (int)Math.Ceiling(limit / Cell);
            int cx = (int)Math.Floor(p.x / Cell), cy = (int)Math.Floor(p.y / Cell), cz = (int)Math.Floor(p.z / Cell);
            for (int r = 0; r <= rings; r++)
            {
                // Every vertex of ring r is at least (r - 1) cells away.
                if (found && r >= 1 && best <= (r - 1) * Cell * (r - 1) * Cell)
                    break;
                for (int dx = -r; dx <= r; dx++)
                    for (int dy = -r; dy <= r; dy++)
                        for (int dz = -r; dz <= r; dz++)
                        {
                            if (Math.Max(Math.Abs(dx), Math.Max(Math.Abs(dy), Math.Abs(dz))) != r
                                || !m.Grid.TryGetValue(Key(cx + dx, cy + dy, cz + dz), out List<int> cell))
                                continue;
                            foreach (int j in cell)
                            {
                                float d2 = (m.P[j] - p).LengthSquared;
                                if (d2 < best)
                                {
                                    best = d2;
                                    index = j;
                                    found = true;
                                }
                            }
                        }
            }

            return found ? best : float.MaxValue;
        }

        /// <summary>The distance from p (bone frame) to one map's skin and the
        /// outward normal (bone frame); Skin with that map alone.</summary>
        public static float Distance(Map m, Vec3 p, out Vec3 normal)
        {
            var one = new[] { new Placement { Map = m, Q = MatrixFrame.Identity, K = 1f } };
            if (Skin(one, p, MaxNear, out float d, out normal, out _))
                return d;

            float f = Eval(m, p);
            Vec3 g = Gradient(m, p);
            float length = g.Length;
            if (!(length > 1e-4f))
            {
                normal = m.U;
                return f;
            }

            normal = g * (1f / length);
            return f / Math.Max(1f, Math.Min(3f, length));
        }

        private static Vec3 Power(Func<Vec3, Vec3> mul, Vec3 start, Vec3 deflate, out float lambda)
        {
            Vec3 x = start;
            lambda = 0f;
            for (int it = 0; it < 40; it++)
            {
                if (deflate.LengthSquared > 0f)
                    x -= deflate * Vec3.DotProduct(x, deflate);
                Vec3 y = mul(x);
                float l = y.Length;
                if (!(l > 1e-12f))
                    return start;
                x = y * (1f / l);
                lambda = l;
            }
            return x;
        }

        private static Vec3 Perpendicular(Vec3 u)
        {
            Vec3 a = Math.Abs(u.x) < 0.6f ? new Vec3(1f, 0f, 0f) : new Vec3(0f, 1f, 0f);
            Vec3 v = a - u * Vec3.DotProduct(a, u);
            return v.NormalizedCopy();
        }

        internal static float SegmentDistanceSq(Vec3 p, Vec3 a, Vec3 b)
        {
            Vec3 ab = b - a;
            float l = ab.LengthSquared;
            float t = l > 1e-10f ? Math.Max(0f, Math.Min(1f, Vec3.DotProduct(p - a, ab) / l)) : 0f;
            return (a + ab * t - p).LengthSquared;
        }
    }
}
