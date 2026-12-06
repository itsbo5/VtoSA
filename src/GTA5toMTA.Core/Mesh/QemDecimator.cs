using System;
using System.Collections.Generic;
using System.Numerics;

namespace GTA5toMTA.Core.Mesh
{
    /// <summary>Per-call decimation settings. All callbacks take a material index of the source mesh.</summary>
    public sealed class DecimationOptions
    {
        /// <summary>Stop once the weighted triangle count is at or below this.</summary>
        public int TargetTriangles { get; set; }

        /// <summary>Vertices touching a locked material never move (protect mask: lights, plates, badges...).</summary>
        public Func<int, bool> IsMaterialLocked { get; set; }

        /// <summary>Multiplies the collapse cost (lower = decimated earlier, e.g. hidden interior parts).</summary>
        public Func<int, double> MaterialImportance { get; set; }

        /// <summary>Vertices are only welded inside one group (e.g. one vehicle part). Default: one group.</summary>
        public Func<int, int> MaterialGroup { get; set; }

        /// <summary>How many triangles one source triangle counts as (e.g. 2 when a damaged copy reuses it).</summary>
        public Func<int, double> TriangleWeight { get; set; }

        /// <summary>Fraction of a material's triangles that must survive (0 = no floor). Keeps visible detail (lights) from being spent first.</summary>
        public Func<int, double> MaterialMinKeep { get; set; }

        /// <summary>Penalty keeping open borders (holes, panel edges) in place.</summary>
        public double BoundaryWeight { get; set; } = 1000.0;

        /// <summary>Penalty keeping the line between two materials in place.</summary>
        public double MaterialBorderWeight { get; set; } = 200.0;

        /// <summary>Penalty keeping UV / normal seams in place.</summary>
        public double SeamWeight { get; set; } = 20.0;

        /// <summary>Largest allowed normal change of a surviving triangle (cosine). Rejects folds and spikes.</summary>
        public double MinNormalDot { get; set; } = 0.5;

        /// <summary>
        /// Recompute normals around collapsed vertices from the new faces (records at one point whose normals agree
        /// within NormalSmoothAngle are averaged together, so UV seams stay smooth and hard edges stay hard).
        /// Kept source normals no longer match decimated faces and show up as dents.
        /// </summary>
        public bool RecomputeNormals { get; set; } = true;
        public float NormalSmoothAngle { get; set; } = 45f;

        /// <summary>Distance under which vertices count as the same point.</summary>
        public float WeldTolerance { get; set; } = 1e-5f;

        // ---- Part 12: quality-preserving mode (all off by default, so older callers are unchanged) ----

        /// <summary>
        /// Collapse an edge onto one of its two vertices (meshoptimizer style): surviving vertices stay exactly on source
        /// vertices with their own UVs and normals, so nothing slides off the surface and no attribute is averaged.
        /// </summary>
        public bool HalfEdgeCollapse { get; set; }

        /// <summary>
        /// Open borders, material borders and UV/normal seams are lines that may only shorten along themselves: a vertex on
        /// such a line can only be removed into its neighbour on the same line, and only while the line stays within the
        /// error limit. Corners (where lines meet or end) never move. Needs <see cref="HalfEdgeCollapse"/>.
        /// </summary>
        public bool PreserveFeatures { get; set; }

        /// <summary>Extra cost multiplier per source triangle (e.g. hidden or visible detail).</summary>
        public Func<int, double> TriangleImportance { get; set; }

        /// <summary>
        /// Hard geometric error limit in metres per source triangle (0 or less = none). A collapse is refused when a
        /// source vertex it removes (or removed earlier into the same vertex) would end up further than the smallest
        /// limit of the triangles around it from the new surface.
        /// </summary>
        public Func<int, double> TriangleMaxError { get; set; }

        /// <summary>Largest angle (degrees) between a surviving triangle and the same triangle in the source (0 = off).</summary>
        public double MaxNormalDeviationDeg { get; set; }

        /// <summary>Refuse collapses that make a needle (longest edge / height over this, longest edge over <see cref="SpikeMinEdge"/>). 0 = off.</summary>
        public float SpikeAspect { get; set; }
        public float SpikeMinEdge { get; set; }

        /// <summary>Largest change of a triangle's texture density (UV area / surface area), as a factor (0 = off). UV flips are always refused when on.</summary>
        public double MaxUvStretch { get; set; }

        /// <summary>
        /// When collapsing stalls short of the target, flip the long edge of needle triangles on nearly flat ground (same
        /// material and UVs on both sides, surface kept within the error limit) and try again. Needs <see cref="HalfEdgeCollapse"/>.
        /// </summary>
        public bool FlipNeedles { get; set; }

        /// <summary>
        /// Sharp dihedral crease threshold in degrees (0 = off). Adjacent triangles sharing an edge whose face normals
        /// turn more than this angle are preserved as feature ridge lines even if they share a vertex record.
        /// </summary>
        public double CreaseAngleDeg { get; set; }

        /// <summary>Penalty weight for sharp dihedral crease edges when <see cref="CreaseAngleDeg"/> is enabled.</summary>
        public double CreaseWeight { get; set; } = 150.0;

        /// <summary>
        /// Uses Garland-Heckbert optimal vertex placement on smooth interior surfaces (where neither endpoint lies on a
        /// border, material edge, UV seam, or sharp crease), preserving curved panels smoothly without dents.
        /// </summary>
        public bool OptimizeSmoothInteriorPositions { get; set; }
    }

    public sealed class DecimationStats
    {
        public double WeightedBefore { get; set; }
        public double WeightedAfter { get; set; }
        public int TrianglesBefore { get; set; }
        public int TrianglesAfter { get; set; }
        public int LockedVertices { get; set; }
        public int Collapses { get; set; }
        public bool ReachedTarget { get; set; }
        /// <summary>Collapses refused by each quality rule (Part 12 mode).</summary>
        public int RefusedError { get; set; }
        public int RefusedSpike { get; set; }
        public int RefusedNormal { get; set; }
        public int RefusedUv { get; set; }
        public int RefusedFeature { get; set; }
        public int Flips { get; set; }
        /// <summary>Largest measured distance of a removed source vertex from the new surface (metres).</summary>
        public double MaxError { get; set; }
    }

    /// <summary>
    /// Garland-Heckbert quadric error (QEM) edge-collapse decimator.
    /// Topology is built on welded positions, so the twins of a vertex on a UV or normal seam always move together
    /// (no cracks). Each corner keeps its own UV/normal record; records on the collapsed edge are merged per UV island.
    /// Open borders, material borders and seams get constraint planes so outlines stay put. A link-condition test and
    /// a normal-flip test keep the mesh manifold and fold-free.
    /// </summary>
    public static class QemDecimator
    {
        private struct Quadric
        {
            public double A00, A01, A02, A03, A11, A12, A13, A22, A23, A33;

            public static Quadric Plane(double a, double b, double c, double d, double w) => new Quadric
            {
                A00 = w * a * a, A01 = w * a * b, A02 = w * a * c, A03 = w * a * d,
                A11 = w * b * b, A12 = w * b * c, A13 = w * b * d,
                A22 = w * c * c, A23 = w * c * d,
                A33 = w * d * d
            };

            public void Add(in Quadric q)
            {
                A00 += q.A00; A01 += q.A01; A02 += q.A02; A03 += q.A03;
                A11 += q.A11; A12 += q.A12; A13 += q.A13;
                A22 += q.A22; A23 += q.A23; A33 += q.A33;
            }

            public static Quadric Sum(in Quadric x, in Quadric y)
            {
                var r = x;
                r.Add(y);
                return r;
            }

            public double Evaluate(Vector3 v)
            {
                double x = v.X, y = v.Y, z = v.Z;
                return A00 * x * x + 2 * A01 * x * y + 2 * A02 * x * z + 2 * A03 * x
                     + A11 * y * y + 2 * A12 * y * z + 2 * A13 * y
                     + A22 * z * z + 2 * A23 * z + A33;
            }

            public bool TrySolve(out Vector3 p)
            {
                double det = A00 * (A11 * A22 - A12 * A12) - A01 * (A01 * A22 - A12 * A02) + A02 * (A01 * A12 - A11 * A02);
                double scale = Math.Abs(A00) + Math.Abs(A11) + Math.Abs(A22);
                if (Math.Abs(det) <= 1e-12 * scale * scale * scale || scale <= 0)
                {
                    p = default;
                    return false;
                }
                double bx = -A03, by = -A13, bz = -A23;
                double x = (bx * (A11 * A22 - A12 * A12) - A01 * (by * A22 - A12 * bz) + A02 * (by * A12 - A11 * bz)) / det;
                double y = (A00 * (by * A22 - A12 * bz) - bx * (A01 * A22 - A12 * A02) + A02 * (A01 * bz - by * A02)) / det;
                double z = (A00 * (A11 * bz - by * A12) - A01 * (A01 * bz - by * A02) + bx * (A01 * A12 - A11 * A02)) / det;
                p = new Vector3((float)x, (float)y, (float)z);
                return !(float.IsNaN(p.X) || float.IsNaN(p.Y) || float.IsNaN(p.Z));
            }
        }

        private struct Candidate
        {
            public int Keep;
            public int Remove;
            public int VersionKeep;
            public int VersionRemove;
            public Vector3 Target;
        }

        /// <summary>Back-compatible entry point: plain triangle budget, no protect mask.</summary>
        public static MeshData Decimate(MeshData source, int targetTriangles)
        {
            return Decimate(source, new DecimationOptions { TargetTriangles = targetTriangles }, out _);
        }

        public static MeshData Decimate(MeshData source, DecimationOptions options, out DecimationStats stats)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            if (options == null) throw new ArgumentNullException(nameof(options));
            stats = new DecimationStats { TrianglesBefore = source.Triangles.Count };
            return DecimateCore(source, options, stats);
        }

        private static MeshData DecimateCore(MeshData source, DecimationOptions options, DecimationStats stats)
        {

            int vCount = source.Vertices.Count;
            int tCount = source.Triangles.Count;
            Func<int, double> triWeight = options.TriangleWeight ?? (_ => 1.0);
            Func<int, int> groupOf = options.MaterialGroup ?? (_ => 0);
            Func<int, bool> lockedMat = options.IsMaterialLocked ?? (_ => false);
            Func<int, double> importanceOf = options.MaterialImportance ?? (_ => 1.0);
            int matCount = source.Materials.Count;
            foreach (var t in source.Triangles) matCount = Math.Max(matCount, t.MaterialIndex + 1);
            var matLive = new double[matCount];
            var matFloor = new double[matCount];

            double weighted = 0;
            for (int i = 0; i < tCount; i++) weighted += triWeight(source.Triangles[i].MaterialIndex);
            stats.WeightedBefore = weighted;
            stats.WeightedAfter = weighted;
            stats.TrianglesAfter = tCount;
            if (options.TargetTriangles <= 0 || weighted <= options.TargetTriangles || tCount == 0)
            {
                stats.ReachedTarget = true;
                return source;
            }
            var verts = source.Vertices.ToArray();

            // 1. Weld positions into nodes (per group).
            var vGroup = new int[vCount];
            Array.Fill(vGroup, int.MinValue);
            foreach (var t in source.Triangles)
            {
                int g = groupOf(t.MaterialIndex);
                if (vGroup[t.A] == int.MinValue) vGroup[t.A] = g;
                if (vGroup[t.B] == int.MinValue) vGroup[t.B] = g;
                if (vGroup[t.C] == int.MinValue) vGroup[t.C] = g;
            }

            float tol = Math.Max(1e-7f, options.WeldTolerance);
            var nodeOf = new int[vCount];
            var nodeKey = new Dictionary<(int, long, long, long), int>(vCount);
            var nodePosList = new List<Vector3>(vCount);
            var nodeVertsList = new List<List<int>>(vCount);
            for (int i = 0; i < vCount; i++)
            {
                if (vGroup[i] == int.MinValue) { nodeOf[i] = -1; continue; }
                var p = verts[i].Position;
                var key = (vGroup[i], (long)Math.Round(p.X / tol), (long)Math.Round(p.Y / tol), (long)Math.Round(p.Z / tol));
                if (!nodeKey.TryGetValue(key, out int n))
                {
                    n = nodePosList.Count;
                    nodeKey[key] = n;
                    nodePosList.Add(p);
                    nodeVertsList.Add(new List<int>(2));
                }
                nodeOf[i] = n;
                nodeVertsList[n].Add(i);
            }
            nodeKey = null;

            int nCount = nodePosList.Count;
            var nodePos = nodePosList.ToArray();
            var nodeVerts = nodeVertsList.ToArray();
            var nodeTris = new List<int>[nCount];
            for (int i = 0; i < nCount; i++) nodeTris[i] = new List<int>(6);
            var nodeDead = new bool[nCount];
            var nodeLocked = new bool[nCount];
            var nodeImportance = new double[nCount];
            var nodeVersion = new int[nCount];
            var quadric = new Quadric[nCount];
            // 2. Triangles on nodes. tv = corner vertex records, tn = corner nodes.
            var tv = new int[tCount * 3];
            var tn = new int[tCount * 3];
            var tm = new int[tCount];
            var tw = new double[tCount];
            var tDead = new bool[tCount];
            bool halfEdge = options.HalfEdgeCollapse;
            bool features = halfEdge && options.PreserveFeatures;
            bool errorLimit = options.TriangleMaxError != null;
            var nodeMaxErr = new double[nCount];
            Array.Fill(nodeMaxErr, double.PositiveInfinity);
            var absorbed = errorLimit ? new List<Vector3>[nCount] : null;
            var origN = options.MaxNormalDeviationDeg > 0 ? new Vector3[tCount] : null;
            var origUv = options.MaxUvStretch > 0 ? new double[tCount] : null;
            double cosMaxDev = Math.Cos(options.MaxNormalDeviationDeg * Math.PI / 180.0);
            for (int i = 0; i < tCount; i++)
            {
                var t = source.Triangles[i];
                tv[i * 3] = t.A; tv[i * 3 + 1] = t.B; tv[i * 3 + 2] = t.C;
                int a = nodeOf[t.A], b = nodeOf[t.B], c = nodeOf[t.C];
                tn[i * 3] = a; tn[i * 3 + 1] = b; tn[i * 3 + 2] = c;
                tm[i] = t.MaterialIndex;
                tw[i] = triWeight(t.MaterialIndex);
                matLive[t.MaterialIndex] += tw[i];
                if (a == b || b == c || a == c)
                {
                    tDead[i] = true;
                    weighted -= tw[i];
                    matLive[t.MaterialIndex] -= tw[i];
                    continue;
                }
                nodeTris[a].Add(i); nodeTris[b].Add(i); nodeTris[c].Add(i);

                bool locked = lockedMat(t.MaterialIndex);
                double imp = importanceOf(t.MaterialIndex) * (options.TriangleImportance?.Invoke(i) ?? 1.0);
                double maxErr = errorLimit ? options.TriangleMaxError(i) : 0;
                for (int k = 0; k < 3; k++)
                {
                    int n = tn[i * 3 + k];
                    nodeLocked[n] |= locked;
                    nodeImportance[n] = Math.Max(nodeImportance[n], imp);
                    if (maxErr > 0) nodeMaxErr[n] = Math.Min(nodeMaxErr[n], maxErr);
                }

                var p0 = nodePos[a]; var p1 = nodePos[b]; var p2 = nodePos[c];
                var cr = Vector3.Cross(p1 - p0, p2 - p0);
                if (origN != null && cr.LengthSquared() > 1e-30f) origN[i] = Vector3.Normalize(cr);
                // UV triangles under ~1/10 of a texel at 1024 have no usable direction or density: not checked
                if (origUv != null && UvArea(verts[t.A].Uv, verts[t.B].Uv, verts[t.C].Uv) > 1e-8)
                    origUv[i] = UvDensity(verts[t.A].Uv, verts[t.B].Uv, verts[t.C].Uv, p0, p1, p2);
                double len = cr.Length();
                if (len <= 1e-12) continue;
                var nrm = cr / (float)len;
                double area = len * 0.5;
                var q = Quadric.Plane(nrm.X, nrm.Y, nrm.Z, -Vector3.Dot(nrm, p0), area);
                quadric[a].Add(q); quadric[b].Add(q); quadric[c].Add(q);
            }
            if (options.MaterialMinKeep != null)
                for (int m = 0; m < matCount; m++) matFloor[m] = matLive[m] * Math.Clamp(options.MaterialMinKeep(m), 0.0, 1.0);
            for (int i = 0; i < nCount; i++)
            {
                if (nodeImportance[i] <= 0) nodeImportance[i] = 1.0;
                if (nodeLocked[i]) stats.LockedVertices++;
            }
            // 3. Edge classification -> constraint planes on borders and seams.
            var edges = new Dictionary<long, (int T0, int T1, int Count)>(tCount * 2, MixedLongComparer.Instance);
            for (int i = 0; i < tCount; i++)
            {
                if (tDead[i]) continue;
                for (int k = 0; k < 3; k++)
                {
                    long key = EdgeKey(tn[i * 3 + k], tn[i * 3 + (k + 1) % 3]);
                    if (edges.TryGetValue(key, out var e))
                        edges[key] = (e.T0, e.Count == 1 ? i : e.T1, e.Count + 1);
                    else
                        edges[key] = (i, -1, 1);
                }
            }

            // Feature lines (Part 12): per node, its neighbours along border / material-border / seam / crease edges and the kind.
            var featNbr = features ? new List<(int Node, int Kind)>[nCount] : null;
            var featLocked = features ? new bool[nCount] : null;
            double creaseCos = options.CreaseAngleDeg > 0.0 && options.CreaseAngleDeg < 179.0
                ? Math.Cos(options.CreaseAngleDeg * Math.PI / 180.0)
                : -2.0;

            foreach (var kv in edges)
            {
                int n0 = (int)(kv.Key >> 32), n1 = (int)(kv.Key & 0xFFFFFFFF);
                var (t0, t1, count) = kv.Value;
                double w; int kind;
                if (count != 2) { w = options.BoundaryWeight; kind = 1; }                       // open border or non-manifold
                else if (tm[t0] != tm[t1]) { w = options.MaterialBorderWeight; kind = 2; }      // material border
                else if (CornerVertex(tv, tn, t0, n0) != CornerVertex(tv, tn, t1, n0) ||
                         CornerVertex(tv, tn, t0, n1) != CornerVertex(tv, tn, t1, n1)) { w = options.SeamWeight; kind = 3; } // UV/normal seam
                else if (creaseCos > -1.5)
                {
                    var fn0 = FaceNormal(nodePos, tn, t0);
                    var fn1 = FaceNormal(nodePos, tn, t1);
                    if (fn0 != Vector3.Zero && fn1 != Vector3.Zero && Vector3.Dot(fn0, fn1) < creaseCos)
                    {
                        w = options.CreaseWeight;
                        kind = 4;
                    }
                    else continue;
                }
                else continue;

                AddEdgeConstraint(quadric, nodePos, tn, n0, n1, t0, w);
                if (count == 2) AddEdgeConstraint(quadric, nodePos, tn, n0, n1, t1, w);
                if (features)
                {
                    (featNbr[n0] ??= new List<(int, int)>(2)).Add((n1, kind));
                    (featNbr[n1] ??= new List<(int, int)>(2)).Add((n0, kind));
                    if (count > 2) { featLocked[n0] = true; featLocked[n1] = true; } // non-manifold: never touch
                }
            }
            if (features)
                for (int n = 0; n < nCount; n++) UpdateFeatureLock(n);

            // A node on a feature line can only slide along it: exactly two feature neighbours of the same kind.
            void UpdateFeatureLock(int n)
            {
                var l = featNbr[n];
                if (l == null || l.Count == 0) return;
                if (l.Count != 2 || l[0].Kind != l[1].Kind || l[0].Node == l[1].Node) featLocked[n] = true;
            }
            if (errorLimit)
            {
                for (int n = 0; n < nCount; n++) if (!double.IsPositiveInfinity(nodeMaxErr[n])) absorbed[n] = new List<Vector3>();
                // the surface between the vertices counts too: each triangle's centre and each edge's middle are tracked
                // like removed vertices (on one of their nodes), so a collapse cannot cut across a steep or curved face
                // whose corners all stay close
                for (int i = 0; i < tCount; i++)
                {
                    if (tDead[i]) continue;
                    int n0 = tn[i * 3], n1 = tn[i * 3 + 1], n2 = tn[i * 3 + 2];
                    int host = absorbed[n0] != null ? n0 : absorbed[n1] != null ? n1 : n2;
                    absorbed[host]?.Add((nodePos[n0] + nodePos[n1] + nodePos[n2]) / 3f);
                }
                foreach (var kv in edges)
                {
                    int n0 = (int)(kv.Key >> 32), n1 = (int)(kv.Key & 0xFFFFFFFF);
                    int host = absorbed[n0] != null ? n0 : n1;
                    absorbed[host]?.Add((nodePos[n0] + nodePos[n1]) * 0.5f);
                }
            }

            // May node r be removed into its neighbour k (half-edge mode)?
            bool CanRemove(int r, int k)
            {
                if (nodeLocked[r]) return false;
                if (!features) return true;
                if (featLocked[r]) return false;
                var l = featNbr[r];
                if (l == null || l.Count == 0) return true;
                return l[0].Node == k || l[1].Node == k;
            }
            // 4. Candidate queue.
            var heap = new PriorityQueue<Candidate, double>(edges.Count);
            foreach (var key in edges.Keys)
                PushEdge((int)(key >> 32), (int)(key & 0xFFFFFFFF));
            edges = null;

            void PushEdge(int a, int b)
            {
                if (a == b || nodeDead[a] || nodeDead[b]) return;
                if (halfEdge)
                {
                    var q2 = Quadric.Sum(quadric[a], quadric[b]);
                    bool ab = CanRemove(b, a), ba = CanRemove(a, b);
                    if (!ab && !ba) return;
                    double imp = Math.Max(nodeImportance[a], nodeImportance[b]);

                    // Smooth interior vertices (neither on any feature/crease/seam/border nor locked): allow optimal QEM
                    // placement along/near the edge so curved car body panels stay smooth instead of stepping/denting.
                    bool smoothInterior = options.OptimizeSmoothInteriorPositions && !nodeLocked[a] && !nodeLocked[b] &&
                                          (!features || ((featNbr[a] == null || featNbr[a].Count == 0) && (featNbr[b] == null || featNbr[b].Count == 0)));
                    if (smoothInterior && ab)
                    {
                        var pa0 = nodePos[a];
                        var pb0 = nodePos[b];
                        var mid0 = (pa0 + pb0) * 0.5f;
                        Vector3 bestPos = mid0;
                        double bestCost = q2.Evaluate(mid0);
                        double ca0 = q2.Evaluate(pa0), cb0 = q2.Evaluate(pb0);
                        if (ca0 < bestCost) { bestCost = ca0; bestPos = pa0; }
                        if (cb0 < bestCost) { bestCost = cb0; bestPos = pb0; }
                        if (q2.TrySolve(out var opt0))
                        {
                            float edgeLen0 = (pb0 - pa0).Length();
                            if ((opt0 - mid0).Length() <= edgeLen0 * 0.75f)
                            {
                                double co0 = q2.Evaluate(opt0);
                                if (co0 < bestCost) { bestCost = co0; bestPos = opt0; }
                            }
                        }
                        heap.Enqueue(new Candidate { Keep = a, Remove = b, VersionKeep = nodeVersion[a], VersionRemove = nodeVersion[b], Target = bestPos }, Math.Max(0.0, bestCost) * imp);
                        return;
                    }

                    // the target is always the kept node's own position; try both directions
                    // both directions are queued: when the cheaper one is refused (spike, UV...), the other may pass
                    if (ab) heap.Enqueue(new Candidate { Keep = a, Remove = b, VersionKeep = nodeVersion[a], VersionRemove = nodeVersion[b], Target = nodePos[a] }, Math.Max(0.0, q2.Evaluate(nodePos[a])) * imp);
                    if (ba) heap.Enqueue(new Candidate { Keep = b, Remove = a, VersionKeep = nodeVersion[b], VersionRemove = nodeVersion[a], Target = nodePos[b] }, Math.Max(0.0, q2.Evaluate(nodePos[b])) * imp);
                    return;
                }
                if (nodeLocked[a] && nodeLocked[b]) return;
                if (nodeLocked[b]) { int s = a; a = b; b = s; } // locked node survives, in place

                var q = Quadric.Sum(quadric[a], quadric[b]);
                var pa = nodePos[a];
                var pb = nodePos[b];
                Vector3 target;
                double cost;
                if (nodeLocked[a])
                {
                    target = pa;
                    cost = q.Evaluate(pa);
                }
                else
                {
                    target = (pa + pb) * 0.5f;
                    cost = q.Evaluate(target);
                    double ca = q.Evaluate(pa), cb = q.Evaluate(pb);
                    if (ca < cost) { cost = ca; target = pa; }
                    if (cb < cost) { cost = cb; target = pb; }
                    if (q.TrySolve(out var opt))
                    {
                        // Keep the optimum near the edge; far-away optima come from nearly flat quadrics.
                        float edgeLen = (pb - pa).Length();
                        var mid = (pa + pb) * 0.5f;
                        if ((opt - mid).Length() <= edgeLen)
                        {
                            double co = q.Evaluate(opt);
                            if (co < cost) { cost = co; target = opt; }
                        }
                    }
                }
                cost = Math.Max(0.0, cost) * Math.Max(nodeImportance[a], nodeImportance[b]);
                heap.Enqueue(new Candidate
                {
                    Keep = a,
                    Remove = b,
                    VersionKeep = nodeVersion[a],
                    VersionRemove = nodeVersion[b],
                    Target = target
                }, cost);
            }
            // Part 12 quality rules for one half-edge collapse b -> a (target = a's position).
            var qMap = new Dictionary<int, int>();
            var fan = new List<(Vector3, Vector3, Vector3)>();
            var triStamp = new int[tDead.Length];
            int patchStamp = 0;
            var patchNodes = new List<int>();
            var oldFan = new List<(Vector3, Vector3, Vector3)>();
            bool QualityOk(int a, int b, Vector3 targetPos)
            {
                qMap.Clear();
                foreach (int ti in nodeTris[b])
                {
                    if (tDead[ti]) continue;
                    if (tn[ti * 3] != a && tn[ti * 3 + 1] != a && tn[ti * 3 + 2] != a) continue;
                    int vb = CornerVertex(tv, tn, ti, b);
                    if (!qMap.ContainsKey(vb)) qMap[vb] = CornerVertex(tv, tn, ti, a);
                }
                double maxErr = Math.Min(nodeMaxErr[a], nodeMaxErr[b]);
                bool limited = errorLimit && !double.IsPositiveInfinity(maxErr);
                if (features && limited && featNbr[b] != null && featNbr[b].Count == 2)
                {
                    int other = featNbr[b][0].Node == a ? featNbr[b][1].Node : featNbr[b][0].Node;
                    if (SegmentDistance(nodePos[b], nodePos[a], nodePos[other]) > maxErr) { stats.RefusedFeature++; return false; }
                }
                fan.Clear();
                foreach (int ti in nodeTris[b])
                {
                    if (tDead[ti]) continue;
                    int n0 = tn[ti * 3], n1 = tn[ti * 3 + 1], n2 = tn[ti * 3 + 2];
                    if (n0 == a || n1 == a || n2 == a) continue; // dies
                    var q0 = n0 == b ? targetPos : nodePos[n0];
                    var q1 = n1 == b ? targetPos : nodePos[n1];
                    var q2 = n2 == b ? targetPos : nodePos[n2];
                    if (options.SpikeAspect > 0 && IsNeedle(q0, q1, q2, options.SpikeAspect, options.SpikeMinEdge)) { stats.RefusedSpike++; return false; }
                    var cr = Vector3.Cross(q1 - q0, q2 - q0);
                    if (origN != null && origN[ti] != Vector3.Zero)
                    {
                        float l = cr.Length();
                        if (l <= 1e-12f || Vector3.Dot(cr / l, origN[ti]) < cosMaxDev) { stats.RefusedNormal++; return false; }
                    }
                    if (origUv != null && Math.Abs(origUv[ti]) > 1e-9)
                    {
                        int r0 = tv[ti * 3], r1 = tv[ti * 3 + 1], r2 = tv[ti * 3 + 2];
                        if (qMap.TryGetValue(r0, out int m0)) r0 = m0;
                        if (qMap.TryGetValue(r1, out int m1)) r1 = m1;
                        if (qMap.TryGetValue(r2, out int m2)) r2 = m2;
                        double d = UvDensity(verts[r0].Uv, verts[r1].Uv, verts[r2].Uv, q0, q1, q2);
                        double ratio = d / origUv[ti];
                        if (!(ratio > 0) || ratio > options.MaxUvStretch || ratio < 1.0 / options.MaxUvStretch) { stats.RefusedUv++; return false; }
                    }
                    fan.Add((q0, q1, q2));
                }
                if (!limited) return true;
                int newCount = fan.Count;
                bool keptMoved = (targetPos - nodePos[a]).LengthSquared() > 1e-12f;
                foreach (int ti in nodeTris[a])
                {
                    if (tDead[ti]) continue;
                    int n0 = tn[ti * 3], n1 = tn[ti * 3 + 1], n2 = tn[ti * 3 + 2];
                    if (n0 == b || n1 == b || n2 == b) continue;
                    var q0 = (keptMoved && n0 == a) ? targetPos : nodePos[n0];
                    var q1 = (keptMoved && n1 == a) ? targetPos : nodePos[n1];
                    var q2 = (keptMoved && n2 == a) ? targetPos : nodePos[n2];
                    if (keptMoved)
                    {
                        if (options.SpikeAspect > 0 && IsNeedle(q0, q1, q2, options.SpikeAspect, options.SpikeMinEdge)) { stats.RefusedSpike++; return false; }
                        var cr = Vector3.Cross(q1 - q0, q2 - q0);
                        if (origN != null && origN[ti] != Vector3.Zero)
                        {
                            float l = cr.Length();
                            if (l <= 1e-12f || Vector3.Dot(cr / l, origN[ti]) < cosMaxDev) { stats.RefusedNormal++; return false; }
                        }
                        if (origUv != null && Math.Abs(origUv[ti]) > 1e-9)
                        {
                            int r0 = tv[ti * 3], r1 = tv[ti * 3 + 1], r2 = tv[ti * 3 + 2];
                            double d = UvDensity(verts[r0].Uv, verts[r1].Uv, verts[r2].Uv, q0, q1, q2);
                            double ratio = d / origUv[ti];
                            if (!(ratio > 0) || ratio > options.MaxUvStretch || ratio < 1.0 / options.MaxUvStretch) { stats.RefusedUv++; return false; }
                        }
                    }
                    fan.Add((q0, q1, q2));
                }
                if (keptMoved) newCount = fan.Count;
                double worst = PointFanDistance(nodePos[b], fan, maxErr);
                if (keptMoved) worst = Math.Max(worst, PointFanDistance(nodePos[a], fan, maxErr));
                if (worst <= maxErr && absorbed[b] != null)
                    foreach (var p in absorbed[b])
                    {
                        worst = Math.Max(worst, PointFanDistance(p, fan, maxErr));
                        if (worst > maxErr) break;
                    }
                if (worst <= maxErr && keptMoved && absorbed[a] != null)
                    foreach (var p in absorbed[a])
                    {
                        worst = Math.Max(worst, PointFanDistance(p, fan, maxErr));
                        if (worst > maxErr) break;
                    }
                if (worst > maxErr) { stats.RefusedError++; return false; }
                // the other way: the new triangles' centres and edge middles stay near the surface they replace
                oldFan.Clear();
                foreach (int ti in nodeTris[b]) if (!tDead[ti]) oldFan.Add((nodePos[tn[ti * 3]], nodePos[tn[ti * 3 + 1]], nodePos[tn[ti * 3 + 2]]));
                if (keptMoved)
                    foreach (int ti in nodeTris[a]) if (!tDead[ti]) oldFan.Add((nodePos[tn[ti * 3]], nodePos[tn[ti * 3 + 1]], nodePos[tn[ti * 3 + 2]]));
                for (int f = 0; f < newCount; f++)
                {
                    var (q0, q1, q2) = fan[f];
                    if (PointFanDistance((q0 + q1 + q2) / 3f, oldFan, maxErr) > maxErr ||
                        PointFanDistance((q0 + q1) * 0.5f, oldFan, maxErr) > maxErr ||
                        PointFanDistance((q1 + q2) * 0.5f, oldFan, maxErr) > maxErr ||
                        PointFanDistance((q2 + q0) * 0.5f, oldFan, maxErr) > maxErr) { stats.RefusedError++; return false; }
                }
                // The triangles around a and around every neighbour of b change too: the points those nodes absorbed
                // earlier must stay within their own limit of the surface (checked against the changed patch).
                patchStamp++;
                foreach (int ti in nodeTris[b]) if (!tDead[ti]) triStamp[ti] = patchStamp;
                foreach (int ti in nodeTris[a]) if (!tDead[ti]) triStamp[ti] = patchStamp;
                patchNodes.Clear();
                foreach (int ti in nodeTris[b])
                {
                    if (tDead[ti]) continue;
                    for (int k = 0; k < 3; k++) { int n = tn[ti * 3 + k]; if (n != a && n != b && !patchNodes.Contains(n)) patchNodes.Add(n); }
                }
                foreach (int n in patchNodes)
                    foreach (int ti in nodeTris[n])
                    {
                        if (tDead[ti] || triStamp[ti] == patchStamp) continue;
                        triStamp[ti] = patchStamp;
                        fan.Add((nodePos[tn[ti * 3]], nodePos[tn[ti * 3 + 1]], nodePos[tn[ti * 3 + 2]]));
                    }
                patchNodes.Add(a);
                foreach (int n in patchNodes)
                {
                    var pts = absorbed[n];
                    if (pts == null || pts.Count == 0) continue;
                    double lim = nodeMaxErr[n];
                    foreach (var p in pts)
                    {
                        double d = PointFanDistance(p, fan, lim);
                        if (d > lim) { stats.RefusedError++; return false; }
                        if (d > worst) worst = d;
                    }
                }
                stats.MaxError = Math.Max(stats.MaxError, worst);
                return true;
            }

            // 5. Collapse loop.
            var touched = new bool[nCount];
            var mark = new int[nCount];
            var mark2 = new int[nCount];
            int stamp = 0;
            var recordMap = new Dictionary<int, int>();
            var neighbors = new List<int>();
            double target = options.TargetTriangles;

            bool flipNeedles = halfEdge && options.FlipNeedles;
            for (int round = 0; ; round++)
            {
            while (weighted > target && heap.TryDequeue(out var c, out _))
            {
                int a = c.Keep, b = c.Remove;
                if (nodeDead[a] || nodeDead[b]) continue;
                if (nodeVersion[a] != c.VersionKeep || nodeVersion[b] != c.VersionRemove) continue;

                // Link condition: the only nodes adjacent to both a and b are the apexes of their shared triangles.
                stamp++;
                int shared = 0;
                foreach (int ti in nodeTris[a])
                {
                    if (tDead[ti]) continue;
                    bool hasB = false;
                    for (int k = 0; k < 3; k++)
                    {
                        int n = tn[ti * 3 + k];
                        if (n == b) hasB = true;
                        else if (n != a) mark[n] = stamp;
                    }
                    if (hasB) shared++;
                }
                if (shared == 0) continue;
                int common = 0;
                foreach (int ti in nodeTris[b])
                {
                    if (tDead[ti]) continue;
                    for (int k = 0; k < 3; k++)
                    {
                        int n = tn[ti * 3 + k];
                        if (n != a && n != b && mark[n] == stamp && mark2[n] != stamp)
                        {
                            mark2[n] = stamp;
                            common++;
                        }
                    }
                }
                if (common > shared) continue;

                if (WouldFold(a, b, c.Target, nodeTris, tDead, tn, nodePos, options.MinNormalDot)) continue;
                if (options.MaterialMinKeep != null && WouldBreakFloor(a, b, nodeTris, tDead, tn, tm, tw, matLive, matFloor)) continue;
                if (halfEdge && !QualityOk(a, b, c.Target)) continue;

                // Collapse b into a.
                var pa = nodePos[a];
                var pb = nodePos[b];
                var ab = pb - pa;
                float tl = ab.LengthSquared() > 1e-14f ? Math.Clamp(Vector3.Dot(c.Target - pa, ab) / ab.LengthSquared(), 0f, 1f) : 0f;

                recordMap.Clear();
                foreach (int ti in nodeTris[b])
                {
                    if (tDead[ti]) continue;
                    bool hasA = tn[ti * 3] == a || tn[ti * 3 + 1] == a || tn[ti * 3 + 2] == a;
                    if (!hasA) continue;
                    int va = CornerVertex(tv, tn, ti, a);
                    int vb = CornerVertex(tv, tn, ti, b);
                    if (!recordMap.ContainsKey(vb))
                    {
                        recordMap[vb] = va;
                        // Same UV island on both ends: blend the surviving record toward the removed one.
                        verts[va].Uv = Vector2.Lerp(verts[va].Uv, verts[vb].Uv, tl);
                        verts[va].Uv2 = Vector2.Lerp(verts[va].Uv2, verts[vb].Uv2, tl);
                        var nb = Vector3.Lerp(verts[va].Normal, verts[vb].Normal, tl);
                        if (nb.LengthSquared() > 1e-12f) verts[va].Normal = Vector3.Normalize(nb);
                        verts[va].Color = LerpColor(verts[va].Color, verts[vb].Color, tl);
                        verts[va].NightColor = LerpColor(verts[va].NightColor, verts[vb].NightColor, tl);
                    }
                    tDead[ti] = true;
                    weighted -= tw[ti];
                    matLive[tm[ti]] -= tw[ti];
                }

                foreach (int ti in nodeTris[b])
                {
                    if (tDead[ti]) continue;
                    for (int k = 0; k < 3; k++)
                    {
                        if (tn[ti * 3 + k] != b) continue;
                        tn[ti * 3 + k] = a;
                        if (recordMap.TryGetValue(tv[ti * 3 + k], out int mapped)) tv[ti * 3 + k] = mapped;
                    }
                    nodeTris[a].Add(ti);
                }

                foreach (int vi in nodeVerts[b])
                    if (!recordMap.ContainsKey(vi)) nodeVerts[a].Add(vi);
                nodePos[a] = c.Target;
                foreach (int vi in nodeVerts[a]) verts[vi].Position = c.Target;

                if (errorLimit && (absorbed[a] != null || absorbed[b] != null))
                {
                    var la = absorbed[a] ??= new List<Vector3>();
                    if (absorbed[b] != null) la.AddRange(absorbed[b]);
                    la.Add(pb);
                    if (la.Count > AbsorbedCap) Thin(la);
                    nodeMaxErr[a] = Math.Min(nodeMaxErr[a], nodeMaxErr[b]);
                    absorbed[b] = null;
                }
                if (features && featNbr[b] != null && featNbr[b].Count == 2)
                {
                    // b was on a line a - b - other: the line now runs a - other
                    var other = featNbr[b][0].Node == a ? featNbr[b][1] : featNbr[b][0];
                    var la = featNbr[a];
                    for (int i = 0; la != null && i < la.Count; i++) if (la[i].Node == b) la[i] = (other.Node, la[i].Kind);
                    var lo = featNbr[other.Node];
                    for (int i = 0; lo != null && i < lo.Count; i++) if (lo[i].Node == b) lo[i] = (a, lo[i].Kind);
                    UpdateFeatureLock(a); UpdateFeatureLock(other.Node);
                }
                quadric[a].Add(quadric[b]);
                nodeLocked[a] |= nodeLocked[b];
                nodeImportance[a] = Math.Max(nodeImportance[a], nodeImportance[b]);
                nodeDead[b] = true;
                nodeTris[b] = null;
                nodeVerts[b] = null;
                nodeVersion[a]++;
                stats.Collapses++;

                // Compact a's triangle list and re-queue its edges.
                nodeTris[a].RemoveAll(ti => tDead[ti]);
                neighbors.Clear();
                stamp++;
                foreach (int ti in nodeTris[a])
                {
                    for (int k = 0; k < 3; k++)
                    {
                        int n = tn[ti * 3 + k];
                        if (n != a && mark[n] != stamp)
                        {
                            mark[n] = stamp;
                            neighbors.Add(n);
                        }
                    }
                }
                touched[a] = true;
                foreach (int n in neighbors) { touched[n] = true; PushEdge(a, n); }
            }
                if (weighted <= target || !flipNeedles || round >= 4) break;
                int flipped = FlipPass();
                stats.Flips += flipped;
                if (flipped == 0) break;
                heap.Clear();
                stamp++;
                for (int n = 0; n < nCount; n++)
                {
                    if (nodeDead[n]) continue;
                    foreach (int ti in nodeTris[n])
                    {
                        if (tDead[ti]) continue;
                        for (int k = 0; k < 3; k++) { int m = tn[ti * 3 + k]; if (m > n) PushEdge(n, m); }
                    }
                }
            }

            // Flips the long edge of needles where the two triangles lie nearly flat, share material and UVs, and the
            // new diagonal stays within the error limit; never creates a needle, a fold or a duplicate edge.
            // the points the four corner nodes absorbed stay within their limits of the flipped patch
            bool FlipKeepsPoints(int ti, int tj, int n0, int n1, int nc, int nd, (Vector3, Vector3, Vector3) t1, (Vector3, Vector3, Vector3) t2)
            {
                fan.Clear(); fan.Add(t1); fan.Add(t2);
                patchStamp++;
                triStamp[ti] = triStamp[tj] = patchStamp;
                foreach (int n in new[] { n0, n1, nc, nd })
                    foreach (int t in nodeTris[n])
                    {
                        if (tDead[t] || triStamp[t] == patchStamp) continue;
                        triStamp[t] = patchStamp;
                        fan.Add((nodePos[tn[t * 3]], nodePos[tn[t * 3 + 1]], nodePos[tn[t * 3 + 2]]));
                    }
                foreach (int n in new[] { n0, n1, nc, nd })
                {
                    var pts = absorbed[n];
                    if (pts == null) continue;
                    foreach (var p in pts) if (PointFanDistance(p, fan, nodeMaxErr[n]) > nodeMaxErr[n]) return false;
                }
                return true;
            }
            int FlipPass()
            {
                int count = 0;
                float aspect = options.SpikeAspect > 0 ? options.SpikeAspect : 25f;
                for (int ti = 0; ti < tCount; ti++)
                {
                    if (tDead[ti]) continue;
                    var p0 = nodePos[tn[ti * 3]]; var p1 = nodePos[tn[ti * 3 + 1]]; var p2 = nodePos[tn[ti * 3 + 2]];
                    if (!IsNeedle(p0, p1, p2, aspect, 0f)) continue;
                    // the longest edge (k, k+1)
                    float l0 = Vector3.DistanceSquared(p0, p1), l1 = Vector3.DistanceSquared(p1, p2), l2 = Vector3.DistanceSquared(p2, p0);
                    int k = l0 >= l1 && l0 >= l2 ? 0 : l1 >= l2 ? 1 : 2;
                    int n0 = tn[ti * 3 + k], n1 = tn[ti * 3 + (k + 1) % 3], nc = tn[ti * 3 + (k + 2) % 3];
                    if (nodeLocked[n0] && nodeLocked[n1]) continue;
                    // neighbour across n0-n1, wound n1 -> n0
                    int tj = -1, nd = -1;
                    foreach (int t2 in nodeTris[n0])
                    {
                        if (t2 == ti || tDead[t2]) continue;
                        for (int m = 0; m < 3; m++)
                            if (tn[t2 * 3 + m] == n1 && tn[t2 * 3 + (m + 1) % 3] == n0) { tj = t2; nd = tn[t2 * 3 + (m + 2) % 3]; }
                        if (tj >= 0) break;
                    }
                    if (tj < 0 || tm[tj] != tm[ti] || nd == nc) continue;
                    // same records on the shared edge = no seam, no material border
                    if (CornerVertex(tv, tn, ti, n0) != CornerVertex(tv, tn, tj, n0) || CornerVertex(tv, tn, ti, n1) != CornerVertex(tv, tn, tj, n1)) continue;
                    // the edge must be an inner edge (exactly two triangles) and c-d must not exist yet
                    int onEdge = 0; bool cdExists = false;
                    foreach (int t2 in nodeTris[n0]) if (!tDead[t2] && (tn[t2 * 3] == n1 || tn[t2 * 3 + 1] == n1 || tn[t2 * 3 + 2] == n1)) onEdge++;
                    foreach (int t2 in nodeTris[nc]) if (!tDead[t2] && (tn[t2 * 3] == nd || tn[t2 * 3 + 1] == nd || tn[t2 * 3 + 2] == nd)) cdExists = true;
                    if (onEdge != 2 || cdExists) continue;
                    Vector3 a0 = nodePos[n0], a1 = nodePos[n1], ac = nodePos[nc], ad = nodePos[nd];
                    // new triangles (n0, nd, nc) and (n1, nc, nd)
                    var nOld1 = Vector3.Cross(a1 - a0, ac - a0); var nOld2 = Vector3.Cross(a0 - a1, ad - a1);
                    var nNew1 = Vector3.Cross(ad - a0, ac - a0); var nNew2 = Vector3.Cross(ac - a1, ad - a1);
                    if (nOld1.LengthSquared() < 1e-30f || nOld2.LengthSquared() < 1e-30f || nNew1.LengthSquared() < 1e-30f || nNew2.LengthSquared() < 1e-30f) continue;
                    nOld1 = Vector3.Normalize(nOld1); nOld2 = Vector3.Normalize(nOld2); nNew1 = Vector3.Normalize(nNew1); nNew2 = Vector3.Normalize(nNew2);
                    if (Vector3.Dot(nOld1, nOld2) < 0.94f) continue;                        // fairly flat (20 deg); the error limit below decides
                    var nAvg = Vector3.Normalize(nOld1 + nOld2);
                    if (Vector3.Dot(nNew1, nAvg) < 0.94f || Vector3.Dot(nNew2, nAvg) < 0.94f || Vector3.Dot(nNew1, nNew2) < 0.94f) continue;   // convex, no fold
                    if (origN != null && ((origN[ti] != Vector3.Zero && Vector3.Dot(nNew1, origN[ti]) < cosMaxDev) || (origN[tj] != Vector3.Zero && Vector3.Dot(nNew2, origN[tj]) < cosMaxDev))) continue;
                    if (IsNeedle(a0, ad, ac, aspect, 0f) || IsNeedle(a1, ac, ad, aspect, 0f)) continue;
                    // better shape: the worse of the two new triangles beats the needle
                    if (Aspect(a0, ad, ac) >= Aspect(a0, a1, ac) || Aspect(a1, ac, ad) >= Aspect(a0, a1, ac)) continue;
                    // the two diagonals stand this far apart: the surface moves at most this much
                    double lim = Math.Min(Math.Min(nodeMaxErr[n0], nodeMaxErr[n1]), Math.Min(nodeMaxErr[nc], nodeMaxErr[nd]));
                    if (double.IsPositiveInfinity(lim)) lim = 0.001;
                    if (SegmentSegmentDistance(a0, a1, ac, ad) > lim) continue;
                    int r0 = CornerVertex(tv, tn, ti, n0), r1 = CornerVertex(tv, tn, ti, n1), rc = CornerVertex(tv, tn, ti, nc), rd = CornerVertex(tv, tn, tj, nd);
                    if (origUv != null)
                    {
                        double u1 = UvDensity(verts[r0].Uv, verts[rd].Uv, verts[rc].Uv, a0, ad, ac), u2 = UvDensity(verts[r1].Uv, verts[rc].Uv, verts[rd].Uv, a1, ac, ad);
                        double s = origUv[ti] != 0 ? origUv[ti] : origUv[tj];
                        if (s != 0 && (u1 * s <= 0 || u2 * s <= 0)) continue;   // UV winding must not flip
                    }
                    if (errorLimit && !FlipKeepsPoints(ti, tj, n0, n1, nc, nd, (a0, ad, ac), (a1, ac, ad))) continue;
                    tn[ti * 3] = n0; tn[ti * 3 + 1] = nd; tn[ti * 3 + 2] = nc; tv[ti * 3] = r0; tv[ti * 3 + 1] = rd; tv[ti * 3 + 2] = rc;
                    tn[tj * 3] = n1; tn[tj * 3 + 1] = nc; tn[tj * 3 + 2] = nd; tv[tj * 3] = r1; tv[tj * 3 + 1] = rc; tv[tj * 3 + 2] = rd;
                    nodeTris[n0].Remove(tj); nodeTris[n1].Remove(ti);
                    nodeTris[nc].Add(tj); nodeTris[nd].Add(ti);
                    if (origUv != null)
                    {
                        // the stretch reference moves with the new shapes (both halves had the same density on flat ground)
                        double d1 = UvDensity(verts[r0].Uv, verts[rd].Uv, verts[rc].Uv, a0, ad, ac), d2 = UvDensity(verts[r1].Uv, verts[rc].Uv, verts[rd].Uv, a1, ac, ad);
                        if (origUv[ti] != 0) origUv[ti] = d1;
                        if (origUv[tj] != 0) origUv[tj] = d2;
                    }
                    nodeVersion[n0]++; nodeVersion[n1]++; nodeVersion[nc]++; nodeVersion[nd]++;
                    touched[n0] = touched[n1] = touched[nc] = touched[nd] = true;
                    count++;
                }
                return count;
            }
            if (options.RecomputeNormals)
                RecomputeTouchedNormals(verts, tv, tn, tDead, touched, nodePos, nCount, (float)Math.Cos(options.NormalSmoothAngle * Math.PI / 180.0));

            // 6. Compact.
            var remap = new int[vCount];
            Array.Fill(remap, -1);
            var outVerts = new List<MeshVertex>();
            var outTris = new List<MeshTriangle>();
            for (int i = 0; i < tCount; i++)
            {
                if (tDead[i]) continue;
                int na = Remap(tv[i * 3]), nb = Remap(tv[i * 3 + 1]), nc = Remap(tv[i * 3 + 2]);
                outTris.Add(new MeshTriangle(na, nb, nc, tm[i]));
            }

            int Remap(int old)
            {
                if (remap[old] >= 0) return remap[old];
                remap[old] = outVerts.Count;
                outVerts.Add(verts[old]);
                return remap[old];
            }

            stats.WeightedAfter = weighted;
            stats.TrianglesAfter = outTris.Count;
            stats.ReachedTarget = weighted <= target + 0.5;

            return new MeshData
            {
                Name = source.Name,
                Vertices = outVerts,
                Triangles = outTris,
                Materials = new List<MeshMaterial>(source.Materials),
                SourceBounds = source.SourceBounds,
                HasVertexColors = source.HasVertexColors,
                HasNightVertexColors = source.HasNightVertexColors,
                HasNormals = source.HasNormals,
                HasTexCoords = source.HasTexCoords,
                WindingFlipped = source.WindingFlipped,
                WasDecimated = true,
                OriginalTriangleCount = source.OriginalTriangleCount > 0 ? source.OriginalTriangleCount : tCount,
                AppliedPivotOffset = source.AppliedPivotOffset
            };
        }

        private static void RecomputeTouchedNormals(MeshVertex[] verts, int[] tv, int[] tn, bool[] tDead, bool[] touched, Vector3[] nodePos, int nCount, float cosLimit)
        {
            var faceSum = new Dictionary<int, Vector3>();
            var nodeRecords = new Dictionary<int, List<int>>();
            for (int ti = 0; ti < tDead.Length; ti++)
            {
                if (tDead[ti]) continue;
                int n0 = tn[ti * 3], n1 = tn[ti * 3 + 1], n2 = tn[ti * 3 + 2];
                if (!touched[n0] && !touched[n1] && !touched[n2]) continue;
                var fn = Vector3.Cross(nodePos[n1] - nodePos[n0], nodePos[n2] - nodePos[n0]); // area-weighted
                for (int k = 0; k < 3; k++)
                {
                    int n = tn[ti * 3 + k];
                    if (!touched[n]) continue;
                    int v = tv[ti * 3 + k];
                    if (faceSum.TryGetValue(v, out var acc)) faceSum[v] = acc + fn;
                    else
                    {
                        faceSum[v] = fn;
                        if (!nodeRecords.TryGetValue(n, out var list)) nodeRecords[n] = list = new List<int>(2);
                        list.Add(v);
                    }
                }
            }

            foreach (var kv in nodeRecords)
            {
                var recs = kv.Value;
                var clusterOf = new int[recs.Count];
                var clusterRef = new List<Vector3>();
                var clusterSum = new List<Vector3>();
                for (int i = 0; i < recs.Count; i++)
                {
                    var refN = verts[recs[i]].Normal;
                    int found = -1;
                    for (int c = 0; c < clusterRef.Count; c++)
                        if (Vector3.Dot(clusterRef[c], refN) >= cosLimit) { found = c; break; }
                    if (found < 0)
                    {
                        found = clusterRef.Count;
                        clusterRef.Add(refN);
                        clusterSum.Add(Vector3.Zero);
                    }
                    clusterOf[i] = found;
                    clusterSum[found] += faceSum[recs[i]];
                }
                for (int i = 0; i < recs.Count; i++)
                {
                    var s = clusterSum[clusterOf[i]];
                    if (s.LengthSquared() > 1e-20f)
                    {
                        var nn = Vector3.Normalize(s);
                        // keep the authored side: never flip a normal against its source direction
                        if (Vector3.Dot(nn, verts[recs[i]].Normal) < 0) nn = -nn;
                        verts[recs[i]].Normal = nn;
                    }
                }
            }
        }

        /// <summary>Signed UV area / surface area of a triangle (texture density; the sign is the UV winding).</summary>
        private static double UvDensity(Vector2 u0, Vector2 u1, Vector2 u2, Vector3 p0, Vector3 p1, Vector3 p2)
        {
            double uvArea = ((double)(u1.X - u0.X) * (u2.Y - u0.Y) - (double)(u1.Y - u0.Y) * (u2.X - u0.X)) * 0.5;
            double area = Vector3.Cross(p1 - p0, p2 - p0).Length() * 0.5;
            return area <= 1e-14 ? 0 : uvArea / area;
        }

        private static double UvArea(Vector2 u0, Vector2 u1, Vector2 u2) =>
            Math.Abs(((double)(u1.X - u0.X) * (u2.Y - u0.Y) - (double)(u1.Y - u0.Y) * (u2.X - u0.X)) * 0.5);

        /// <summary>Same rule as the fidelity gate's spike: longest edge / height over aspect, longest edge at least minEdge.</summary>
        internal static bool IsNeedle(Vector3 a, Vector3 b, Vector3 c, float aspect, float minEdge)
        {
            float ab = Vector3.Distance(a, b), bc = Vector3.Distance(b, c), ca = Vector3.Distance(c, a);
            float longest = Math.Max(ab, Math.Max(bc, ca));
            if (longest < minEdge) return false;
            float area2 = Vector3.Cross(b - a, c - a).Length();
            if (area2 <= 0f) return true;   // a collapse must never create a zero-area face
            return longest / (area2 / longest) > aspect;
        }

        private static float Aspect(Vector3 a, Vector3 b, Vector3 c)
        {
            float longest = MathF.Sqrt(Math.Max(Vector3.DistanceSquared(a, b), Math.Max(Vector3.DistanceSquared(b, c), Vector3.DistanceSquared(c, a))));
            float area2 = Vector3.Cross(b - a, c - a).Length();
            return area2 <= 0f ? float.MaxValue : longest * longest / area2;
        }

        /// <summary>Closest distance between segments p1-q1 and p2-q2 (Ericson 5.1.9).</summary>
        private static double SegmentSegmentDistance(Vector3 p1, Vector3 q1, Vector3 p2, Vector3 q2)
        {
            Vector3 d1 = q1 - p1, d2 = q2 - p2, r = p1 - p2;
            float a = Vector3.Dot(d1, d1), e = Vector3.Dot(d2, d2), f = Vector3.Dot(d2, r);
            float s, t;
            if (a <= 1e-20f && e <= 1e-20f) return Vector3.Distance(p1, p2);
            if (a <= 1e-20f) { s = 0; t = Math.Clamp(f / e, 0f, 1f); }
            else
            {
                float c = Vector3.Dot(d1, r);
                if (e <= 1e-20f) { t = 0; s = Math.Clamp(-c / a, 0f, 1f); }
                else
                {
                    float b = Vector3.Dot(d1, d2), denom = a * e - b * b;
                    s = denom != 0f ? Math.Clamp((b * f - c * e) / denom, 0f, 1f) : 0f;
                    t = (b * s + f) / e;
                    if (t < 0f) { t = 0f; s = Math.Clamp(-c / a, 0f, 1f); }
                    else if (t > 1f) { t = 1f; s = Math.Clamp((b - c) / a, 0f, 1f); }
                }
            }
            return Vector3.Distance(p1 + d1 * s, p2 + d2 * t);
        }

        private static double SegmentDistance(Vector3 p, Vector3 a, Vector3 b)
        {
            var ab = b - a;
            float l2 = ab.LengthSquared();
            float t = l2 <= 1e-20f ? 0f : Math.Clamp(Vector3.Dot(p - a, ab) / l2, 0f, 1f);
            return Vector3.Distance(p, a + ab * t);
        }

        /// <summary>Distance from p to the nearest triangle; stops at the first one within the limit.</summary>
        private static double PointFanDistance(Vector3 p, List<(Vector3 A, Vector3 B, Vector3 C)> fan, double limit)
        {
            double best = double.MaxValue;
            foreach (var (a, b, c) in fan)
            {
                double d = PointTriangleDistance(p, a, b, c);
                if (d < best) { best = d; if (best <= limit) return best; }
            }
            return best;
        }

        /// <summary>Ericson, Real-Time Collision Detection 5.1.5 (closest point on a triangle).</summary>
        internal static double PointTriangleDistance(Vector3 p, Vector3 a, Vector3 b, Vector3 c)
        {
            var ab = b - a; var ac = c - a; var ap = p - a;
            float d1 = Vector3.Dot(ab, ap), d2 = Vector3.Dot(ac, ap);
            if (d1 <= 0 && d2 <= 0) return Vector3.Distance(p, a);
            var bp = p - b;
            float d3 = Vector3.Dot(ab, bp), d4 = Vector3.Dot(ac, bp);
            if (d3 >= 0 && d4 <= d3) return Vector3.Distance(p, b);
            float vc = d1 * d4 - d3 * d2;
            if (vc <= 0 && d1 >= 0 && d3 <= 0) { float v = d1 / (d1 - d3); return Vector3.Distance(p, a + ab * v); }
            var cp = p - c;
            float d5 = Vector3.Dot(ab, cp), d6 = Vector3.Dot(ac, cp);
            if (d6 >= 0 && d5 <= d6) return Vector3.Distance(p, c);
            float vb = d5 * d2 - d1 * d6;
            if (vb <= 0 && d2 >= 0 && d6 <= 0) { float w = d2 / (d2 - d6); return Vector3.Distance(p, a + ac * w); }
            float va = d3 * d6 - d5 * d4;
            if (va <= 0 && (d4 - d3) >= 0 && (d5 - d6) >= 0) { float w = (d4 - d3) / ((d4 - d3) + (d5 - d6)); return Vector3.Distance(p, b + (c - b) * w); }
            float denom = 1f / (va + vb + vc);
            float vv = vb * denom, ww = vc * denom;
            if (float.IsNaN(vv) || float.IsInfinity(vv)) return Math.Min(Vector3.Distance(p, a), Math.Min(Vector3.Distance(p, b), Vector3.Distance(p, c)));
            return Vector3.Distance(p, a + ab * vv + ac * ww);
        }

        /// <summary>Tracked points per node before every other one is dropped (bounds the cost on big flat areas).</summary>
        internal const int AbsorbedCap = 256;

        /// <summary>Keeps every other point (the absorbed-point list only needs to cover the area, not every vertex).</summary>
        private static void Thin(List<Vector3> l)
        {
            int w = 0;
            for (int i = 0; i < l.Count; i += 2) l[w++] = l[i];
            l.RemoveRange(w, l.Count - w);
        }

        private static bool WouldBreakFloor(int a, int b, List<int>[] nodeTris, bool[] tDead, int[] tn, int[] tm, double[] tw, double[] live, double[] floor)
        {
            foreach (int ti in nodeTris[b])
            {
                if (tDead[ti]) continue;
                if (tn[ti * 3] != a && tn[ti * 3 + 1] != a && tn[ti * 3 + 2] != a) continue;
                int m = tm[ti];
                if (floor[m] > 0 && live[m] - 2 * tw[ti] < floor[m]) return true; // a collapse removes up to 2 triangles
            }
            return false;
        }

        private static int CornerVertex(int[] tv, int[] tn, int tri, int node)
        {
            if (tn[tri * 3] == node) return tv[tri * 3];
            if (tn[tri * 3 + 1] == node) return tv[tri * 3 + 1];
            return tv[tri * 3 + 2];
        }

        private static Vector3 FaceNormal(Vector3[] pos, int[] tn, int tri)
        {
            var a = pos[tn[tri * 3]];
            var b = pos[tn[tri * 3 + 1]];
            var c = pos[tn[tri * 3 + 2]];
            var cr = Vector3.Cross(b - a, c - a);
            float l2 = cr.LengthSquared();
            return l2 > 1e-24f ? cr / MathF.Sqrt(l2) : Vector3.Zero;
        }

        private static void AddEdgeConstraint(Quadric[] quadric, Vector3[] pos, int[] tn, int n0, int n1, int tri, double weight)
        {
            var p0 = pos[n0];
            var p1 = pos[n1];
            var a = pos[tn[tri * 3]]; var b = pos[tn[tri * 3 + 1]]; var c = pos[tn[tri * 3 + 2]];
            var faceN = Vector3.Cross(b - a, c - a);
            var edge = p1 - p0;
            var n = Vector3.Cross(edge, faceN);
            float len = n.Length();
            if (len <= 1e-12f) return;
            n /= len;
            double w = weight * edge.LengthSquared();
            var q = Quadric.Plane(n.X, n.Y, n.Z, -Vector3.Dot(n, p0), w);
            quadric[n0].Add(q);
            quadric[n1].Add(q);
        }

        private static bool WouldFold(int a, int b, Vector3 target, List<int>[] nodeTris, bool[] tDead, int[] tn, Vector3[] pos, double minDot)
        {
            bool Check(List<int> list)
            {
                foreach (int ti in list)
                {
                    if (tDead[ti]) continue;
                    int n0 = tn[ti * 3], n1 = tn[ti * 3 + 1], n2 = tn[ti * 3 + 2];
                    bool hasA = n0 == a || n1 == a || n2 == a;
                    bool hasB = n0 == b || n1 == b || n2 == b;
                    if (hasA && hasB) continue; // removed by the collapse

                    var p0 = pos[n0]; var p1 = pos[n1]; var p2 = pos[n2];
                    var oldN = Vector3.Cross(p1 - p0, p2 - p0);
                    var q0 = (n0 == a || n0 == b) ? target : p0;
                    var q1 = (n1 == a || n1 == b) ? target : p1;
                    var q2 = (n2 == a || n2 == b) ? target : p2;
                    var newN = Vector3.Cross(q1 - q0, q2 - q0);
                    double lo = oldN.Length(), ln = newN.Length();
                    if (ln <= 1e-12) return true;               // would become degenerate
                    if (lo <= 1e-12) continue;
                    if (Vector3.Dot(oldN, newN) / (lo * ln) < minDot) return true;
                }
                return false;
            }
            return Check(nodeTris[a]) || Check(nodeTris[b]);
        }

        /// <summary>long.GetHashCode is lo ^ hi, which collides for edge keys of neighbouring indices (380 s on a 460k-triangle car).</summary>
        private sealed class MixedLongComparer : IEqualityComparer<long>
        {
            public static readonly MixedLongComparer Instance = new MixedLongComparer();
            public bool Equals(long x, long y) => x == y;
            public int GetHashCode(long k)
            {
                ulong h = (ulong)k * 0x9E3779B97F4A7C15UL;
                return (int)(h ^ (h >> 32));
            }
        }

        private static long EdgeKey(int a, int b)
        {
            uint lo = (uint)Math.Min(a, b), hi = (uint)Math.Max(a, b);
            return (long)(((ulong)lo << 32) | hi);
        }

        private static RgbaColor LerpColor(RgbaColor a, RgbaColor b, float t)
        {
            return new RgbaColor(
                (byte)Math.Round(a.R + (b.R - a.R) * t),
                (byte)Math.Round(a.G + (b.G - a.G) * t),
                (byte)Math.Round(a.B + (b.B - a.B) * t),
                (byte)Math.Round(a.A + (b.A - a.A) * t));
        }
    }
}
