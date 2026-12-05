using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using GTA5toMTA.Core.Mesh;

namespace GTA5toMTA.Core.Vehicles
{
    /// <summary>Quality of a generated _dam mesh compared with the undeformed mesh it was made from (same topology).</summary>
    public sealed class DamageMeshStats
    {
        public int Triangles { get; set; }
        public int SourceTriangles { get; set; }
        public float MaxEdge { get; set; }
        public float MeanEdge { get; set; }
        public float MaxMove { get; set; }
        /// <summary>Faces whose normal turned more than 90 degrees (inside out).</summary>
        public int InvertedFaces { get; set; }
        public int ZeroAreaOrNaN { get; set; }
        /// <summary>Edges whose fold angle grew by more than <see cref="DamageMeshCheck.CreaseLimitDeg"/> (new facets).</summary>
        public int NewCreases { get; set; }
        public float MaxFoldIncreaseDeg { get; set; }
        /// <summary>Vertex normals facing away from their own faces (draw as dark specks).</summary>
        public int BackfacingNormals { get; set; }
        public int BackfacingNormalsBefore { get; set; }
        /// <summary>Vertices that clearly faced their surface before (under 80 deg) and face away after.</summary>
        public int NewBackfacing { get; set; }
        /// <summary>Crossing triangle pairs (surface poking through surface) before and after deforming.</summary>
        public int IntersectionsBefore { get; set; }
        public int IntersectionsAfter { get; set; }
        /// <summary>Crossing pairs after deforming between faces that crossed nothing before (new poke-through).</summary>
        public int NewIntersections { get; set; }
        /// <summary>Gap (metres) under which faces count as touching layers (see <see cref="DamageMeshCheck.TouchingGap"/>).</summary>
        public float TouchingGap { get; set; }
        /// <summary>Largest gap (metres) a newly crossing pair had before deforming.</summary>
        public float MaxNewCrossingGap { get; set; }
        /// <summary>New crossings between faces that were within <see cref="DamageMeshCheck.TouchingGap"/> before (reported only).</summary>
        public int NewTouchingCrossings { get; set; }
        /// <summary>Deepest inward move (metres) and the limit it must stay under (engine-bay panel / interior).</summary>
        public float MaxInward { get; set; }
        public float InwardLimit { get; set; }
        /// <summary>The two faces at the edge with the largest fold increase (diagnostics).</summary>
        public string WorstFold { get; set; }
        /// <summary>The new crossing with the largest gap before (diagnostics).</summary>
        public string WorstNewCrossing { get; set; }
        /// <summary>A vertex whose normal newly turned away (diagnostics).</summary>
        public string WorstNewBackfacing { get; set; }

        /// <summary>Diagnostic details of the failures, for the log.</summary>
        public string Details()
        {
            var parts = new List<string>();
            if (NewCreases > 0) parts.Add("worst fold " + WorstFold);
            if (NewIntersections > 0) parts.Add("widest new crossing " + WorstNewCrossing);
            if (NewBackfacing > 0) parts.Add("turned normal " + WorstNewBackfacing);
            return parts.Count == 0 ? "" : "; " + string.Join("; ", parts);
        }

        public bool Passed => InvertedFaces == 0 && ZeroAreaOrNaN == 0 && NewCreases == 0 && NewBackfacing == 0
                              && NewIntersections == 0 && MaxInward <= InwardLimit + 1e-4f;

        public override string ToString() => string.Format(CultureInfo.InvariantCulture,
            "{0} triangles (from {1}), edges max {2:0} mm / mean {3:0} mm, moved up to {4:0.###} m, inward {5:0.###} m (limit {6:0.###}); " +
            "inverted {7}, zero-area/NaN {8}, new creases {9} (largest fold increase {10:0.#} deg), backfacing normals {11} (before {12}, newly turned {19}),crossings {13} (before {14}, new {15}{16}, new between layers within {18:0.##} mm {17})",
            Triangles, SourceTriangles, MaxEdge * 1000f, MeanEdge * 1000f, MaxMove, MaxInward, InwardLimit,
            InvertedFaces, ZeroAreaOrNaN, NewCreases, MaxFoldIncreaseDeg, BackfacingNormals, BackfacingNormalsBefore, IntersectionsAfter, IntersectionsBefore, NewIntersections,
            NewIntersections > 0 ? string.Format(CultureInfo.InvariantCulture, " up to {0:0.##} mm apart before", MaxNewCrossingGap * 1000f) : "", NewTouchingCrossings, TouchingGap * 1000f, NewBackfacing);
    }

    /// <summary>Part 10 (B3): automated checks of a generated damaged mesh.</summary>
    public static class DamageMeshCheck
    {
        /// <summary>An edge whose fold angle grows by more than this shows as a new facet line.</summary>
        public const float CreaseLimitDeg = 12f;

        /// <summary>cos 80 deg: a vertex normal within 80 deg of its surface before deforming "clearly faced" it.</summary>
        public const float ClearlyFacing = 0.1736f;

        /// <summary>
        /// Part 12: a vertex normal that faced its surface before deforming but faces away from it after (measured as
        /// <see cref="Measure"/> does: the well-shaped faces at that vertex) is set to that surface direction. Happens on
        /// thin lips of a simplified part, where the general normal repair's smooth reference also takes in the other side.
        /// Returns how many were set.
        /// </summary>
        public static int FixTurnedNormals(MeshData before, MeshData after)
        {
            var vis = VisibleFaces(before, false);
            var wellShaped = VisibleFaces(before, true);
            var cb = FacingCosines(before, wellShaped, vis);
            var ca = FacingCosines(after, wellShaped, vis);
            var acc = new Vector3[after.Vertices.Count];
            var accW = new Vector3[after.Vertices.Count];
            for (int f = 0; f < after.Triangles.Count; f++)
            {
                if (!vis[f]) continue;
                var t = after.Triangles[f];
                var n = Vector3.Cross(after.Vertices[t.B].Position - after.Vertices[t.A].Position, after.Vertices[t.C].Position - after.Vertices[t.A].Position);
                float len = n.Length();
                if (!(len > 1e-20f)) continue;
                n /= len;
                acc[t.A] += n; acc[t.B] += n; acc[t.C] += n;
                if (wellShaped[f]) { accW[t.A] += n; accW[t.B] += n; accW[t.C] += n; }
            }
            int fixedCount = 0;
            for (int i = 0; i < ca.Length; i++)
            {
                if (!(ca[i] < 0f) || !(cb[i] > ClearlyFacing)) continue;
                var r = accW[i] != Vector3.Zero ? accW[i] : acc[i];
                if (r.LengthSquared() < 1e-20f) continue;
                var v = after.Vertices[i];
                v.Normal = Vector3.Normalize(r);
                after.Vertices[i] = v;
                fixedCount++;
            }
            return fixedCount;
        }

        /// <param name="before">The undeformed mesh (same vertex/triangle order as <paramref name="after"/>).</param>
        /// <param name="inward">Direction the part is pushed in by an impact (into the car).</param>
        /// <param name="chordError">How far a flat triangle stands off the curved deformation (from the generator; 0 if
        /// unknown). Faces closer than twice this before deforming count as touching layers.</param>
        public static DamageMeshStats Measure(MeshData before, MeshData after, int sourceTriangles, Vector3 inward, float inwardLimit, float chordError = 0f)
        {
            var st = new DamageMeshStats { Triangles = after.Triangles.Count, SourceTriangles = sourceTriangles, InwardLimit = inwardLimit,
                                           TouchingGap = Math.Max(TouchingGap, 2f * chordError) };
            int nt = after.Triangles.Count;
            var fb = new Vector3[nt];
            var fa = new Vector3[nt];
            var vis = VisibleFaces(before, false);
            var wellShaped = VisibleFaces(before, true);
            double edgeSum = 0; int edgeN = 0;
            for (int i = 0; i < nt; i++)
            {
                var t = after.Triangles[i];
                Vector3 a = after.Vertices[t.A].Position, b = after.Vertices[t.B].Position, c = after.Vertices[t.C].Position;
                fa[i] = Vector3.Cross(b - a, c - a);
                var tb = before.Triangles[i];
                fb[i] = Vector3.Cross(before.Vertices[tb.B].Position - before.Vertices[tb.A].Position, before.Vertices[tb.C].Position - before.Vertices[tb.A].Position);
                if (!float.IsFinite(fa[i].X) || !float.IsFinite(fa[i].Y) || !float.IsFinite(fa[i].Z) || (fa[i] == Vector3.Zero && fb[i] != Vector3.Zero)) st.ZeroAreaOrNaN++;
                else if (vis[i] && Vector3.Dot(fa[i], fb[i]) < 0f) st.InvertedFaces++;
                foreach (var (p, q) in new[] { (a, b), (b, c), (c, a) })
                {
                    float e = Vector3.Distance(p, q);
                    st.MaxEdge = Math.Max(st.MaxEdge, e);
                    edgeSum += e; edgeN++;
                }
            }
            st.MeanEdge = edgeN > 0 ? (float)(edgeSum / edgeN) : 0f;
            for (int i = 0; i < after.Vertices.Count; i++)
            {
                var d = after.Vertices[i].Position - before.Vertices[i].Position;
                st.MaxMove = Math.Max(st.MaxMove, d.Length());
                st.MaxInward = Math.Max(st.MaxInward, Vector3.Dot(d, inward));
            }

            // fold angle per shared edge (edges keyed by corner positions, so UV seams do not split them)
            var edges = new Dictionary<(Vector3, Vector3), (int First, int Second)>();
            for (int i = 0; i < nt; i++)
            {
                var t = before.Triangles[i];
                foreach (var (p, q) in new[] { (t.A, t.B), (t.B, t.C), (t.C, t.A) })
                {
                    Vector3 pp = before.Vertices[p].Position, qq = before.Vertices[q].Position;
                    var key = Less(pp, qq) ? (pp, qq) : (qq, pp);
                    if (edges.TryGetValue(key, out var e)) { if (e.Second < 0) edges[key] = (e.First, i); }
                    else edges[key] = (i, -1);
                }
            }
            foreach (var e in edges.Values)
            {
                if (e.Second < 0 || !wellShaped[e.First] || !wellShaped[e.Second]) continue;
                float foldB = Angle(fb[e.First], fb[e.Second]), foldA = Angle(fa[e.First], fa[e.Second]);
                if (float.IsNaN(foldB) || float.IsNaN(foldA)) continue;
                float inc = foldA - foldB;
                if (inc > st.MaxFoldIncreaseDeg)
                {
                    st.MaxFoldIncreaseDeg = inc;
                    st.WorstFold = Describe(before, e.First) + " / " + Describe(before, e.Second);
                }
                if (inc > CreaseLimitDeg) st.NewCreases++;
            }

            var cb = FacingCosines(before, wellShaped, vis);
            var ca = FacingCosines(after, wellShaped, vis);
            for (int i = 0; i < ca.Length; i++)
            {
                if (cb[i] < 0f) st.BackfacingNormalsBefore++;
                if (ca[i] < 0f)
                {
                    st.BackfacingNormals++;
                    if (cb[i] > ClearlyFacing)   // borderline ones (80-90 deg) tipping over are noise
                    {
                        st.NewBackfacing++;
                        var p = before.Vertices[i].Position;
                        st.WorstNewBackfacing = string.Format(CultureInfo.InvariantCulture, "vertex {0} at ({1:0.###},{2:0.###},{3:0.###}) cos {4:0.###} -> {5:0.###}",
                            i, p.X, p.Y, p.Z, cb[i], ca[i]);
                    }
                }
            }
            var pb = CrossingPairs(before, vis);
            var pa = CrossingPairs(after, vis);
            st.IntersectionsBefore = pb.Count;
            st.IntersectionsAfter = pa.Count;
            // a crossing that only moved along a seam that already crossed (trim set into a panel) is not new
            var involved = new HashSet<int>();
            foreach (var (i, j) in pb) { involved.Add(i); involved.Add(j); }
            foreach (var (i, j) in pa)
            {
                if (involved.Contains(i) || involved.Contains(j)) continue;
                float gap = Gap(before, before.Triangles[i], before.Triangles[j]);
                if (gap <= st.TouchingGap) st.NewTouchingCrossings++;   // layers that already (nearly) touched
                else
                {
                    st.NewIntersections++;
                    if (gap > st.MaxNewCrossingGap)
                    {
                        st.MaxNewCrossingGap = gap;
                        st.WorstNewCrossing = Describe(before, i) + " x " + Describe(before, j) + "; after: " + Describe(after, i) + " x " + Describe(after, j);
                    }
                }
            }
            return st;
        }

        /// <summary>
        /// Two faces closer than this (metres), or than twice the generator's chord error (how far a flat triangle stands
        /// off the curved dent), before deforming already touch: such layers may cross by that much. They z-fight in the
        /// source already; reported, not failed.
        /// </summary>
        public const float TouchingGap = 0.5e-3f;

        /// <summary>Gap between two triangles that do not cross: the smallest corner-to-face or edge-to-edge distance.</summary>
        private static float Gap(MeshData m, MeshTriangle t, MeshTriangle u)
        {
            Vector3 a = m.Vertices[t.A].Position, b = m.Vertices[t.B].Position, c = m.Vertices[t.C].Position;
            Vector3 d = m.Vertices[u.A].Position, e = m.Vertices[u.B].Position, f = m.Vertices[u.C].Position;
            float g = float.MaxValue;
            foreach (var p in new[] { a, b, c }) g = Math.Min(g, PointTriangle(p, d, e, f));
            foreach (var p in new[] { d, e, f }) g = Math.Min(g, PointTriangle(p, a, b, c));
            foreach (var (p, q) in new[] { (a, b), (b, c), (c, a) })
                foreach (var (r, s) in new[] { (d, e), (e, f), (f, d) })
                    g = Math.Min(g, SegmentSegment(p, q, r, s));
            return g;
        }

        // closest distance between segments p1q1 and p2q2 (Ericson 5.1.9)
        private static float SegmentSegment(Vector3 p1, Vector3 q1, Vector3 p2, Vector3 q2)
        {
            Vector3 d1 = q1 - p1, d2 = q2 - p2, r = p1 - p2;
            float a = d1.LengthSquared(), e = d2.LengthSquared(), f = Vector3.Dot(d2, r);
            float s, t;
            if (a <= 1e-20f && e <= 1e-20f) return r.Length();
            if (a <= 1e-20f) { s = 0f; t = Math.Clamp(f / e, 0f, 1f); }
            else
            {
                float c = Vector3.Dot(d1, r);
                if (e <= 1e-20f) { t = 0f; s = Math.Clamp(-c / a, 0f, 1f); }
                else
                {
                    float b = Vector3.Dot(d1, d2), denom = a * e - b * b;
                    s = denom > 1e-20f ? Math.Clamp((b * f - c * e) / denom, 0f, 1f) : 0f;
                    t = (b * s + f) / e;
                    if (t < 0f) { t = 0f; s = Math.Clamp(-c / a, 0f, 1f); }
                    else if (t > 1f) { t = 1f; s = Math.Clamp((b - c) / a, 0f, 1f); }
                }
            }
            return Vector3.Distance(p1 + d1 * s, p2 + d2 * t);
        }

        // distance from p to triangle abc (Ericson, Real-Time Collision Detection 5.1.5)
        private static float PointTriangle(Vector3 p, Vector3 a, Vector3 b, Vector3 c)
        {
            Vector3 ab = b - a, ac = c - a, ap = p - a;
            float d1 = Vector3.Dot(ab, ap), d2 = Vector3.Dot(ac, ap);
            if (d1 <= 0 && d2 <= 0) return ap.Length();
            Vector3 bp = p - b;
            float d3 = Vector3.Dot(ab, bp), d4 = Vector3.Dot(ac, bp);
            if (d3 >= 0 && d4 <= d3) return bp.Length();
            float vc = d1 * d4 - d3 * d2;
            if (vc <= 0 && d1 >= 0 && d3 <= 0) return Vector3.Distance(p, a + ab * (d1 / (d1 - d3)));
            Vector3 cp = p - c;
            float d5 = Vector3.Dot(ab, cp), d6 = Vector3.Dot(ac, cp);
            if (d6 >= 0 && d5 <= d6) return cp.Length();
            float vb = d5 * d2 - d1 * d6;
            if (vb <= 0 && d2 >= 0 && d6 <= 0) return Vector3.Distance(p, a + ac * (d2 / (d2 - d6)));
            float va = d3 * d6 - d5 * d4;
            if (va <= 0 && (d4 - d3) >= 0 && (d5 - d6) >= 0)
                return Vector3.Distance(p, b + (c - b) * ((d4 - d3) / ((d4 - d3) + (d5 - d6))));
            float denom = 1f / (va + vb + vc);
            return Vector3.Distance(p, a + ab * (vb * denom) + ac * (vc * denom));
        }

        private static string Describe(MeshData m, int tri)
        {
            var t = m.Triangles[tri];
            Vector3 a = m.Vertices[t.A].Position, b = m.Vertices[t.B].Position, c = m.Vertices[t.C].Position;
            float area = Vector3.Cross(b - a, c - a).Length() * 0.5f;
            float longest = Math.Max(Vector3.Distance(a, b), Math.Max(Vector3.Distance(b, c), Vector3.Distance(c, a)));
            var ctr = (a + b + c) / 3f;
            return string.Format(CultureInfo.InvariantCulture, "tri {0} at ({1:0.###},{2:0.###},{3:0.###}) {4:0.#} mm long, {5:0.##} mm high",
                tri, ctr.X, ctr.Y, ctr.Z, longest * 1000f, longest > 0 ? 2000f * area / longest : 0f);
        }

        /// <summary>
        /// Faces under 1 mm² or thinner than <see cref="MinVisibleHeight"/> cannot be seen and are not checked for
        /// inversion, folds or crossings (float rounding alone can turn them over). Needles, more than
        /// <see cref="NeedleAspect"/> times longer than high, are checked for inversion and crossings (a needle turned
        /// over is culled and leaves a gap) but not for folds: any bend folds a needle along its length (its middle
        /// leaves the straight line between its far ends by more than its own height), and SA lights the surface from
        /// the vertex normals, which the generator turns smoothly, so such a fold shows no shading line.
        /// </summary>
        public const float MinVisibleArea = 1e-6f;
        public const float MinVisibleHeight = 0.5e-3f;
        public const float NeedleAspect = 20f;

        private static bool[] VisibleFaces(MeshData m, bool excludeNeedles)
        {
            var vis = new bool[m.Triangles.Count];
            for (int i = 0; i < vis.Length; i++)
            {
                var t = m.Triangles[i];
                Vector3 a = m.Vertices[t.A].Position, b = m.Vertices[t.B].Position, c = m.Vertices[t.C].Position;
                float area = Vector3.Cross(b - a, c - a).Length() * 0.5f;
                float longest = Math.Max(Vector3.Distance(a, b), Math.Max(Vector3.Distance(b, c), Vector3.Distance(c, a)));
                float height = longest > 0f ? 2f * area / longest : 0f;
                vis[i] = area >= MinVisibleArea && height >= MinVisibleHeight && (!excludeNeedles || longest <= NeedleAspect * height);
            }
            return vis;
        }

        private static bool Less(Vector3 a, Vector3 b) => a.X != b.X ? a.X < b.X : a.Y != b.Y ? a.Y < b.Y : a.Z < b.Z;

        private static float Angle(Vector3 n1, Vector3 n2)
        {
            float l = n1.Length() * n2.Length();
            if (l <= 0f) return float.NaN;
            return MathF.Acos(Math.Clamp(Vector3.Dot(n1, n2) / l, -1f, 1f)) * 180f / MathF.PI;
        }

        /// <summary>
        /// Vertices whose normal points away from the average of the faces around them (by more than 90 deg). Only
        /// vertices with a clear surface direction count: at a knife edge the faces around a vertex nearly cancel
        /// (the average of their unit normals is shorter than 0.25) and the sign means nothing.
        /// </summary>
        private static int Backfacing(MeshData m)
        {
            int bad = 0;
            foreach (float c in FacingCosines(m, null, null)) if (c < 0f) bad++;
            return bad;
        }

        /// <summary>
        /// Per vertex: cosine between its normal and the average of the faces around it (NaN where undefined). With the
        /// masks, a vertex uses its well-shaped faces if it has any (needles flip under any bend and would swing the
        /// average), else its visible ones; a vertex on specks and slivers only has no defined surface (NaN).
        /// </summary>
        private static float[] FacingCosines(MeshData m, bool[] wellShaped, bool[] visible)
        {
            var acc = new Vector3[m.Vertices.Count];
            var cnt = new int[m.Vertices.Count];
            var accW = new Vector3[m.Vertices.Count];
            var cntW = new int[m.Vertices.Count];
            for (int f = 0; f < m.Triangles.Count; f++)
            {
                if (visible != null && !visible[f]) continue;
                var t = m.Triangles[f];
                var n = Vector3.Cross(m.Vertices[t.B].Position - m.Vertices[t.A].Position, m.Vertices[t.C].Position - m.Vertices[t.A].Position);
                float len = n.Length();
                if (!(len > 1e-20f)) continue;
                n /= len;
                acc[t.A] += n; acc[t.B] += n; acc[t.C] += n;
                cnt[t.A]++; cnt[t.B]++; cnt[t.C]++;
                if (wellShaped != null && wellShaped[f])
                {
                    accW[t.A] += n; accW[t.B] += n; accW[t.C] += n;
                    cntW[t.A]++; cntW[t.B]++; cntW[t.C]++;
                }
            }
            for (int i = 0; i < acc.Length; i++)
                if (cntW[i] > 0) { acc[i] = accW[i]; cnt[i] = cntW[i]; }
            var cos = new float[acc.Length];
            for (int i = 0; i < acc.Length; i++)
            {
                var n = m.Vertices[i].Normal;
                float al = acc[i].Length(), nl = n.Length();
                cos[i] = cnt[i] > 0 && al >= 0.25f * cnt[i] && nl > 0f ? Vector3.Dot(acc[i], n) / (al * nl) : float.NaN;
            }
            return cos;
        }

        /// <summary>Triangle pairs that cross (an edge of one passes through the other), ignoring pairs that share a corner position.</summary>
        public static int Crossings(MeshData m, bool[] only = null) => CrossingPairs(m, only).Count;

        private static List<(int, int)> CrossingPairs(MeshData m, bool[] only)
        {
            int n = m.Triangles.Count;
            var pairs = new List<(int, int)>();
            if (n < 2) return pairs;
            var mins = new Vector3[n]; var maxs = new Vector3[n];
            var bb = BoundingBox3.FromVertices(m.Vertices);
            float cell = Math.Max(0.02f, Math.Max(bb.Size.X, Math.Max(bb.Size.Y, bb.Size.Z)) / 64f);
            var grid = new Dictionary<(int, int, int), List<int>>();
            for (int i = 0; i < n; i++)
            {
                if (only != null && !only[i]) continue;
                var t = m.Triangles[i];
                Vector3 a = m.Vertices[t.A].Position, b = m.Vertices[t.B].Position, c = m.Vertices[t.C].Position;
                mins[i] = Vector3.Min(a, Vector3.Min(b, c)); maxs[i] = Vector3.Max(a, Vector3.Max(b, c));
                for (int x = (int)MathF.Floor(mins[i].X / cell); x <= (int)MathF.Floor(maxs[i].X / cell); x++)
                    for (int y = (int)MathF.Floor(mins[i].Y / cell); y <= (int)MathF.Floor(maxs[i].Y / cell); y++)
                        for (int z = (int)MathF.Floor(mins[i].Z / cell); z <= (int)MathF.Floor(maxs[i].Z / cell); z++)
                        {
                            if (!grid.TryGetValue((x, y, z), out var l)) grid[(x, y, z)] = l = new List<int>(4);
                            l.Add(i);
                        }
            }
            var seen = new HashSet<long>();
            foreach (var l in grid.Values)
                for (int p = 0; p < l.Count; p++)
                    for (int q = p + 1; q < l.Count; q++)
                    {
                        int i = Math.Min(l[p], l[q]), j = Math.Max(l[p], l[q]);
                        if (mins[i].X > maxs[j].X || mins[j].X > maxs[i].X || mins[i].Y > maxs[j].Y || mins[j].Y > maxs[i].Y || mins[i].Z > maxs[j].Z || mins[j].Z > maxs[i].Z) continue;
                        if (!seen.Add((long)i * n + j)) continue;
                        if (Cross(m, m.Triangles[i], m.Triangles[j])) pairs.Add((i, j));
                    }
            return pairs;
        }

        private static bool Cross(MeshData m, MeshTriangle t, MeshTriangle u)
        {
            Vector3 a = m.Vertices[t.A].Position, b = m.Vertices[t.B].Position, c = m.Vertices[t.C].Position;
            Vector3 d = m.Vertices[u.A].Position, e = m.Vertices[u.B].Position, f = m.Vertices[u.C].Position;
            // neighbours (a shared corner position) touch by construction
            foreach (var p in new[] { a, b, c })
                if (p == d || p == e || p == f) return false;
            return SegTri(a, b, d, e, f) || SegTri(b, c, d, e, f) || SegTri(c, a, d, e, f)
                || SegTri(d, e, a, b, c) || SegTri(e, f, a, b, c) || SegTri(f, d, a, b, c);
        }

        // Möller–Trumbore on a segment, strictly inside both (touching does not count). In double precision, relative to
        // a, so thin faces a few metres from the origin do not cross by rounding.
        private static bool SegTri(Vector3 p, Vector3 q, Vector3 a, Vector3 b, Vector3 c)
        {
            D3 P = D3.Of(p - a), Q = D3.Of(q - a), E1 = D3.Of(b - a), E2 = D3.Of(c - a);
            var dir = Q - P;
            var h = D3.Cross(dir, E2);
            double det = D3.Dot(E1, h);
            double scale = D3.Dot(E1, E1) * Math.Sqrt(D3.Dot(dir, dir)) + 1e-300;
            if (Math.Abs(det) < 1e-9 * scale) return false;   // parallel / coplanar
            double inv = 1.0 / det;
            var s = P;
            double u = inv * D3.Dot(s, h);
            if (u <= 1e-4 || u >= 1 - 1e-4) return false;
            var qv = D3.Cross(s, E1);
            double v = inv * D3.Dot(dir, qv);
            if (v <= 1e-4 || u + v >= 1 - 1e-4) return false;
            double tt = inv * D3.Dot(E2, qv);
            return tt > 1e-4 && tt < 1 - 1e-4;
        }

        private readonly struct D3
        {
            public readonly double X, Y, Z;
            public D3(double x, double y, double z) { X = x; Y = y; Z = z; }
            public static D3 Of(Vector3 v) => new D3(v.X, v.Y, v.Z);
            public static D3 operator -(D3 a, D3 b) => new D3(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
            public static double Dot(D3 a, D3 b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;
            public static D3 Cross(D3 a, D3 b) => new D3(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);
        }
    }
}
