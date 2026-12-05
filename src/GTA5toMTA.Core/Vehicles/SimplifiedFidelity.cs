using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using GTA5toMTA.Core.DffOpt;
using GTA5toMTA.Core.Mesh;

namespace GTA5toMTA.Core.Vehicles
{
    /// <summary>
    /// The converter's own meshes just before simplification (vehicle space), with each triangle's error limit. The
    /// unsimplified fidelity gate proves these equal the source plus the parts added on purpose (engine-bay panel), so the
    /// simplified output is measured against them.
    /// </summary>
    public sealed class SimplifyReference
    {
        public List<string> Parts { get; } = new List<string>();
        public Vector3[] A, B, C;
        public int[] Part;
        public float[] LimitMm;
        public SimplifyCategory[] Category;
        public float ErrorScale;
    }

    public sealed class SimplifiedPartResult
    {
        public string Part;
        public int ReferenceTriangles, OutputTriangles;
        /// <summary>Largest distance from the reference surface to the output (reference corners and centres), mm.</summary>
        public double MaxRefToOutMm;
        /// <summary>Largest distance from the output surface to the reference (output corners, edge middles, centres), mm.</summary>
        public double MaxOutToRefMm;
        /// <summary>Largest distance divided by the limit at that place (1 = exactly at the limit).</summary>
        public double WorstRatio;
        public string WorstAt;
        /// <summary>Sample points further than <see cref="SimplifiedFidelity.LimitFactor"/> times their limit.</summary>
        public int OverLimit;
        public double MeanNormalDeg;
        /// <summary>Share of output area whose normal is more than 45 degrees from the reference surface there.</summary>
        public double Over45Percent;
    }

    public sealed class SimplifiedFidelityReport
    {
        public List<SimplifiedPartResult> Parts { get; } = new List<SimplifiedPartResult>();
        /// <summary>Silhouette difference per view (side X, front Y, top Z): differing pixels / reference silhouette pixels, %.</summary>
        public double[] SilhouettePercent = new double[3];
        public int SilhouettePixels;
        public int NewSpikes;
        public bool Passed;
        public List<string> Failures { get; } = new List<string>();

        public string Summary()
        {
            var worst = Parts.OrderByDescending(p => p.WorstRatio).FirstOrDefault();
            double meanN = Parts.Sum(p => p.MeanNormalDeg * p.OutputTriangles) / Math.Max(1, Parts.Sum(p => p.OutputTriangles));
            return string.Format(CultureInfo.InvariantCulture,
                "{0}: {1} part(s); largest deviation {2:0.##} mm ({3} at {4:0.##}x its limit); normals mean {5:0.#} deg; silhouette side/front/top {6:0.##}/{7:0.##}/{8:0.##}%; new spikes {9}",
                Passed ? "PASS" : "FAIL", Parts.Count, Parts.Count == 0 ? 0 : Parts.Max(p => Math.Max(p.MaxRefToOutMm, p.MaxOutToRefMm)),
                worst?.Part ?? "-", worst?.WorstRatio ?? 0, meanN, SilhouettePercent[0], SilhouettePercent[1], SilhouettePercent[2], NewSpikes);
        }
    }

    /// <summary>
    /// Part 12 gate for simplified vehicles. Measured against <see cref="SimplifyReference"/>:
    /// - two-sided distance per part (Hausdorff-style, sampled): every sample within <see cref="LimitFactor"/> x its own
    ///   limit plus <see cref="SlackMm"/> (the simplifier checks removed vertices; edges and centres are sampled here);
    /// - normal deviation: area-weighted mean at most <see cref="MaxMeanNormalDeg"/>, at most <see cref="MaxOver45Percent"/>
    ///   of the area over 45 degrees;
    /// - silhouettes from the side, front and top: at most <see cref="MaxSilhouettePercent"/> of the pixels differ;
    /// - spikes: the same rule as unsimplified exports (no needle that is not in the source).
    /// </summary>
    public static class SimplifiedFidelity
    {
        public const double LimitFactor = 1.5;
        public const double SlackMm = 0.1;
        public const double MaxMeanNormalDeg = 10;
        public const double MaxOver45Percent = 2;
        public const double MaxSilhouettePercent = 1;
        public const int SilhouetteResolution = 512;

        public static SimplifiedFidelityReport Compare(SimplifyReference reference, byte[] dff, int newSpikes)
        {
            var rep = new SimplifiedFidelityReport { NewSpikes = newSpikes };
            var doc = DffDocument.Parse(dff);
            var world = doc.FrameWorldMatrices();
            var outA = new List<Vector3>(); var outB = new List<Vector3>(); var outC = new List<Vector3>(); var outPart = new List<int>();
            var partIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < reference.Parts.Count; i++) partIndex[reference.Parts[i]] = i;
            bool wheelSeen = false;
            foreach (var at in doc.Atomics)
            {
                var (fi, gi) = DffDocument.AtomicIndices(at);
                string frame = doc.Frames[fi].Name ?? "";
                var g = doc.Geometries[gi];
                if (!g.Editable || frame.EndsWith("_dam", StringComparison.OrdinalIgnoreCase)) continue;
                if (string.Equals(frame, "wheel", StringComparison.OrdinalIgnoreCase))
                {
                    // ExplicitFour writes the same wheel on every dummy: measure the first one (on wheel_rf_dummy)
                    int parent = doc.Frames[fi].Parent;
                    string pn = parent >= 0 ? doc.Frames[parent].Name ?? "" : "";
                    if (wheelSeen && !pn.Equals("wheel_rf_dummy", StringComparison.OrdinalIgnoreCase)) continue;
                    wheelSeen = true;
                }
                int part = partIndex.TryGetValue(frame, out int pi) ? pi : -1;
                foreach (var t in g.Triangles)
                {
                    outA.Add(Vector3.Transform(g.Positions[t.A], world[fi]));
                    outB.Add(Vector3.Transform(g.Positions[t.B], world[fi]));
                    outC.Add(Vector3.Transform(g.Positions[t.C], world[fi]));
                    outPart.Add(part);
                }
            }

            var refIndex = new TriangleGrid(reference.A, reference.B, reference.C);
            var outIndex = new TriangleGrid(outA.ToArray(), outB.ToArray(), outC.ToArray());
            int np = reference.Parts.Count;
            var rows = new SimplifiedPartResult[np];
            for (int p = 0; p < np; p++) rows[p] = new SimplifiedPartResult { Part = reference.Parts[p] };
            for (int i = 0; i < reference.A.Length; i++) rows[reference.Part[i]].ReferenceTriangles++;
            var area = new double[np]; var normSum = new double[np]; var over45 = new double[np];

            void Note(SimplifiedPartResult r, double d, double limitMm, Vector3 at, string dir, int refTri)
            {
                double ratio = d / Math.Max(1e-6, limitMm);
                if (ratio > r.WorstRatio)
                {
                    r.WorstRatio = ratio;
                    r.WorstAt = string.Format(CultureInfo.InvariantCulture, "({0:0.###},{1:0.###},{2:0.###}) {3} {4:0.##} mm, limit {5:0.##} mm{6}",
                        at.X, at.Y, at.Z, dir, d, limitMm, refTri >= 0 ? " " + reference.Category[refTri] + " in " + reference.Parts[reference.Part[refTri]] : "");
                }
                if (d > LimitFactor * limitMm + SlackMm) r.OverLimit++;
            }
            double maxLimit = reference.LimitMm.Length == 0 ? 0 : reference.LimitMm.Max();
            // an output sample is fine when it lies within tolerance of some reference triangle: where a tight and a
            // loose surface meet, the nearest one is not always the one it was simplified from
            void OutSample(SimplifiedPartResult r, Vector3 s, double d, int ni, double fallbackLimit)
            {
                double l = ni >= 0 ? reference.LimitMm[ni] : fallbackLimit;
                if (d > LimitFactor * l + SlackMm && maxLimit > l)
                {
                    double bestRatio = d / Math.Max(1e-6, l); int bi = ni; double bd = d;
                    refIndex.ForEachWithin(s, (LimitFactor * maxLimit + SlackMm) / 1000.0, (i, di) =>
                    {
                        double dm = di * 1000.0, ratio = dm / Math.Max(1e-6, reference.LimitMm[i]);
                        if (ratio < bestRatio) { bestRatio = ratio; bi = i; bd = dm; }
                    });
                    ni = bi; d = bd; l = reference.LimitMm[bi];
                }
                r.MaxOutToRefMm = Math.Max(r.MaxOutToRefMm, d);
                Note(r, d, l, s, "output->reference", ni);
            }

            // reference -> output: corners and centre of each reference triangle; the limit is that triangle's own
            double searchMax = Math.Min(0.5, reference.LimitMm.Max() * LimitFactor * 2 / 1000.0 + 0.01);
            for (int i = 0; i < reference.A.Length; i++)
            {
                var r = rows[reference.Part[i]];
                var cen = (reference.A[i] + reference.B[i] + reference.C[i]) / 3f;
                foreach (var s in new[] { reference.A[i], reference.B[i], reference.C[i], cen })
                {
                    double d = outIndex.Distance(s, searchMax, out _) * 1000.0;
                    r.MaxRefToOutMm = Math.Max(r.MaxRefToOutMm, d);
                    Note(r, d, reference.LimitMm[i], s, "reference->output", i);
                }
            }
            // output -> reference: corners, edge middles, centre; the limit is the nearest reference triangle's
            for (int o = 0; o < outA.Count; o++)
            {
                int p = outPart[o] >= 0 ? outPart[o] : 0;
                var r = rows[p];
                r.OutputTriangles++;
                Vector3 a = outA[o], b = outB[o], c = outC[o];
                var cen = (a + b + c) / 3f;
                double dc = refIndex.Distance(cen, searchMax, out int nearest) * 1000.0;
                double lim = nearest >= 0 ? reference.LimitMm[nearest] : 0;
                foreach (var s in new[] { a, b, c, (a + b) * 0.5f, (b + c) * 0.5f, (c + a) * 0.5f })
                {
                    double d = refIndex.Distance(s, searchMax, out int ni) * 1000.0;
                    OutSample(r, s, d, ni, lim);
                }
                OutSample(r, cen, dc, nearest, lim);
                // normal: the reference surface there is any reference triangle within tolerance of the centre (thin
                // two-sided panels and sharp edges have several); the best-matching one counts
                var no = Vector3.Cross(b - a, c - a);
                double ar = no.Length() * 0.5;
                if (nearest >= 0 && ar > 0)
                {
                    var nn = Vector3.Normalize(no);
                    double Angle(int i)
                    {
                        var nr = Vector3.Cross(reference.B[i] - reference.A[i], reference.C[i] - reference.A[i]);
                        if (nr.LengthSquared() <= 0) return 180;
                        return Math.Acos(Math.Clamp(Vector3.Dot(nn, Vector3.Normalize(nr)), -1f, 1f)) * 180 / Math.PI;
                    }
                    double ang = Angle(nearest);
                    if (ang > 20)
                    {
                        double radius = dc / 1000.0 + (LimitFactor * reference.LimitMm[nearest] + SlackMm) / 1000.0;
                        refIndex.ForEachWithin(cen, radius, (i, di) => { double ai = Angle(i); if (ai < ang) ang = ai; });
                    }
                    if (ang < 180)
                    {
                        area[p] += ar; normSum[p] += ang * ar;
                        if (ang > 45) over45[p] += ar;
                    }
                }
            }
            for (int p = 0; p < np; p++)
            {
                rows[p].MeanNormalDeg = area[p] > 0 ? normSum[p] / area[p] : 0;
                rows[p].Over45Percent = area[p] > 0 ? 100.0 * over45[p] / area[p] : 0;
                if (rows[p].ReferenceTriangles > 0 || rows[p].OutputTriangles > 0) rep.Parts.Add(rows[p]);
            }

            // silhouettes
            var min = new Vector3(float.MaxValue); var max = new Vector3(float.MinValue);
            foreach (var arr in new[] { reference.A, reference.B, reference.C }) foreach (var v in arr) { min = Vector3.Min(min, v); max = Vector3.Max(max, v); }
            float px = Math.Max(max.X - min.X, Math.Max(max.Y - min.Y, max.Z - min.Z)) / SilhouetteResolution;
            for (int view = 0; view < 3; view++)
            {
                var sr = Silhouette(reference.A, reference.B, reference.C, view, min, max, px, out int w, out int h);
                var so = Silhouette(outA.ToArray(), outB.ToArray(), outC.ToArray(), view, min, max, px, out _, out _);
                int refPix = 0, diff = 0;
                for (int i = 0; i < sr.Length; i++) { if (sr[i]) refPix++; if (sr[i] != so[i]) diff++; }
                rep.SilhouettePercent[view] = refPix == 0 ? 0 : 100.0 * diff / refPix;
                rep.SilhouettePixels = Math.Max(rep.SilhouettePixels, refPix);
            }

            foreach (var r in rep.Parts)
            {
                if (r.OverLimit > 0) rep.Failures.Add($"{r.Part}: {r.OverLimit} sample(s) over {LimitFactor}x their limit (worst {r.WorstRatio:0.##}x at {r.WorstAt})");
                if (r.MeanNormalDeg > MaxMeanNormalDeg) rep.Failures.Add($"{r.Part}: normals mean {r.MeanNormalDeg:0.#} deg (limit {MaxMeanNormalDeg})");
                if (r.Over45Percent > MaxOver45Percent) rep.Failures.Add($"{r.Part}: {r.Over45Percent:0.##}% of the area turned over 45 deg (limit {MaxOver45Percent}%)");
            }
            string[] views = { "side", "front", "top" };
            for (int v = 0; v < 3; v++)
                if (rep.SilhouettePercent[v] > MaxSilhouettePercent) rep.Failures.Add($"silhouette {views[v]}: {rep.SilhouettePercent[v]:0.##}% of pixels differ (limit {MaxSilhouettePercent}%)");
            if (newSpikes > 0) rep.Failures.Add($"{newSpikes} new spike(s)");
            rep.Passed = rep.Failures.Count == 0;
            return rep;
        }

        /// <summary>Orthographic coverage mask; view 0 looks along X, 1 along Y, 2 along Z. Pixel centres are tested.</summary>
        private static bool[] Silhouette(Vector3[] A, Vector3[] B, Vector3[] C, int view, Vector3 min, Vector3 max, float px, out int w, out int h)
        {
            Vector2 P(Vector3 v) => view == 0 ? new Vector2(v.Y, v.Z) : view == 1 ? new Vector2(v.X, v.Z) : new Vector2(v.X, v.Y);
            var lo = P(min); var hi = P(max);
            w = (int)Math.Ceiling((hi.X - lo.X) / px) + 2; h = (int)Math.Ceiling((hi.Y - lo.Y) / px) + 2;
            var mask = new bool[w * h];
            for (int i = 0; i < A.Length; i++)
            {
                var a = (P(A[i]) - lo) / px; var b = (P(B[i]) - lo) / px; var c = (P(C[i]) - lo) / px;
                float area = (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);
                if (Math.Abs(area) < 1e-12f) continue;
                int x0 = Math.Max(0, (int)Math.Floor(Math.Min(a.X, Math.Min(b.X, c.X)))), x1 = Math.Min(w - 1, (int)Math.Ceiling(Math.Max(a.X, Math.Max(b.X, c.X))));
                int y0 = Math.Max(0, (int)Math.Floor(Math.Min(a.Y, Math.Min(b.Y, c.Y)))), y1 = Math.Min(h - 1, (int)Math.Ceiling(Math.Max(a.Y, Math.Max(b.Y, c.Y))));
                for (int y = y0; y <= y1; y++)
                    for (int x = x0; x <= x1; x++)
                    {
                        float sx = x + 0.5f, sy = y + 0.5f;
                        float w0 = (b.X - a.X) * (sy - a.Y) - (b.Y - a.Y) * (sx - a.X);
                        float w1 = (c.X - b.X) * (sy - b.Y) - (c.Y - b.Y) * (sx - b.X);
                        float w2 = (a.X - c.X) * (sy - c.Y) - (a.Y - c.Y) * (sx - c.X);
                        if (area > 0 ? (w0 >= 0 && w1 >= 0 && w2 >= 0) : (w0 <= 0 && w1 <= 0 && w2 <= 0)) mask[y * w + x] = true;
                    }
            }
            return mask;
        }

        /// <summary>Uniform grid of triangles for nearest-surface queries.</summary>
        private sealed class TriangleGrid
        {
            private readonly Vector3[] _a, _b, _c;
            private readonly float _cell;
            private readonly Vector3 _min;
            private readonly Dictionary<(int, int, int), List<int>> _cells = new Dictionary<(int, int, int), List<int>>();

            public TriangleGrid(Vector3[] a, Vector3[] b, Vector3[] c, float cell = 0.04f)
            {
                _a = a; _b = b; _c = c; _cell = cell;
                _min = new Vector3(float.MaxValue);
                for (int i = 0; i < a.Length; i++) _min = Vector3.Min(_min, Vector3.Min(a[i], Vector3.Min(b[i], c[i])));
                for (int i = 0; i < a.Length; i++)
                {
                    var lo = Vector3.Min(a[i], Vector3.Min(b[i], c[i])); var hi = Vector3.Max(a[i], Vector3.Max(b[i], c[i]));
                    var k0 = Key(lo); var k1 = Key(hi);
                    for (int x = k0.Item1; x <= k1.Item1; x++)
                        for (int y = k0.Item2; y <= k1.Item2; y++)
                            for (int z = k0.Item3; z <= k1.Item3; z++)
                            {
                                if (!_cells.TryGetValue((x, y, z), out var l)) _cells[(x, y, z)] = l = new List<int>(4);
                                l.Add(i);
                            }
                }
            }

            private (int, int, int) Key(Vector3 p) => ((int)Math.Floor((p.X - _min.X) / _cell), (int)Math.Floor((p.Y - _min.Y) / _cell), (int)Math.Floor((p.Z - _min.Z) / _cell));

            /// <summary>Calls <paramref name="visit"/> for every triangle within <paramref name="radius"/> of <paramref name="p"/>.</summary>
            public void ForEachWithin(Vector3 p, double radius, Action<int, double> visit)
            {
                if (_a.Length == 0) return;
                var lo = Key(p - new Vector3((float)radius)); var hi = Key(p + new Vector3((float)radius));
                var seen = new HashSet<int>();
                for (int x = lo.Item1; x <= hi.Item1; x++)
                    for (int y = lo.Item2; y <= hi.Item2; y++)
                        for (int z = lo.Item3; z <= hi.Item3; z++)
                        {
                            if (!_cells.TryGetValue((x, y, z), out var l)) continue;
                            foreach (int i in l)
                            {
                                if (!seen.Add(i)) continue;
                                double d = QemDecimator.PointTriangleDistance(p, _a[i], _b[i], _c[i]);
                                if (d <= radius) visit(i, d);
                            }
                        }
            }

            /// <summary>Distance to the nearest triangle (searched up to <paramref name="maxDist"/>; beyond that the value is a lower bound).</summary>
            public double Distance(Vector3 p, double maxDist, out int nearest)
            {
                nearest = -1;
                if (_a.Length == 0) return maxDist;
                var k = Key(p);
                double best = double.MaxValue;
                int maxRing = Math.Max(1, (int)Math.Ceiling(maxDist / _cell)) + 1;
                for (int ring = 0; ring <= maxRing; ring++)
                {
                    for (int x = k.Item1 - ring; x <= k.Item1 + ring; x++)
                        for (int y = k.Item2 - ring; y <= k.Item2 + ring; y++)
                            for (int z = k.Item3 - ring; z <= k.Item3 + ring; z++)
                            {
                                if (Math.Max(Math.Abs(x - k.Item1), Math.Max(Math.Abs(y - k.Item2), Math.Abs(z - k.Item3))) != ring) continue;
                                if (!_cells.TryGetValue((x, y, z), out var l)) continue;
                                foreach (int i in l)
                                {
                                    double d = QemDecimator.PointTriangleDistance(p, _a[i], _b[i], _c[i]);
                                    if (d < best) { best = d; nearest = i; }
                                }
                            }
                    // every cell within ring*cell of p has been searched
                    if (best <= ring * _cell) break;
                }
                return Math.Min(best, Math.Max(maxDist, best == double.MaxValue ? maxDist : best));
            }
        }
    }
}
