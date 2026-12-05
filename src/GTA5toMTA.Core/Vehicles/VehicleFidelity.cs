using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using GTA5toMTA.Core.DffOpt;

namespace GTA5toMTA.Core.Vehicles
{
    /// <summary>A source triangle as read, placed in vehicle space (the DFF's world space).</summary>
    public readonly struct SourceTriangle
    {
        public readonly Vector3 A, B, C;
        public readonly int Source;
        public SourceTriangle(Vector3 a, Vector3 b, Vector3 c, int source) { A = a; B = b; C = c; Source = source; }
    }

    public sealed class FidelityReport
    {
        /// <summary>"pass", "fail", or "simplified" (decimation was asked for, so the output is reduced on purpose).</summary>
        public string Status { get; set; }
        public int SourceTriangles { get; set; }
        /// <summary>Source triangles with exactly zero area (they draw nothing; removing them is not a loss).</summary>
        public int SourceZeroArea { get; set; }
        public int OutputTriangles { get; set; }
        public int OutputDamagedTriangles { get; set; }
        public int Matched { get; set; }
        /// <summary>Matched after allowing for SA's mirrored wheel (the left wheel mesh mirrored onto the right side).</summary>
        public int MatchedMirroredWheel { get; set; }
        /// <summary>Source triangles (non-zero area) with no output triangle at the same place.</summary>
        public int Lost { get; set; }
        /// <summary>Source triangles of a separate rear wheel mesh. SA has one wheel model per vehicle, so they cannot be in
        /// the DFF; reported on their own (a SA limit, not a converter loss).</summary>
        public int RearWheelNotExported { get; set; }
        public SortedDictionary<string, int> RearWheelBySource { get; } = new SortedDictionary<string, int>(StringComparer.Ordinal);
        /// <summary>Output triangles that are not in the source (engine-bay panel, livery decals, wheel copies, decimation).</summary>
        public int Added { get; set; }
        public int ExpectedAdded { get; set; }
        /// <summary>Matched triangles drawn with the opposite winding (they would face the wrong way).</summary>
        public int Flipped { get; set; }
        /// <summary>Largest vertex distance between a source triangle and its output (metres).</summary>
        public float MaxVertexDeviation { get; set; }
        public int SourceSpikes { get; set; }
        public int OutputSpikes { get; set; }
        /// <summary>Spikes among output triangles that are not in the source (new spikes made by the converter).</summary>
        public int NewSpikes { get; set; }
        public SortedDictionary<string, int> LostBySource { get; } = new SortedDictionary<string, int>(StringComparer.Ordinal);
        public List<string> Notes { get; } = new List<string>();

        public string Summary() =>
            $"{Status.ToUpperInvariant()}: source {SourceTriangles} triangles ({SourceZeroArea} zero-area), output {OutputTriangles} (+{OutputDamagedTriangles} in _dam copies); " +
            $"matched {Matched}{(MatchedMirroredWheel > 0 ? $" (of which {MatchedMirroredWheel} on the mirrored wheel)" : "")}, lost {Lost}{(RearWheelNotExported > 0 ? $", separate rear wheel not exportable to SA {RearWheelNotExported}" : "")}, added {Added} (expected {ExpectedAdded}), flipped {Flipped}, " +
            $"max vertex deviation {MaxVertexDeviation * 1000f:0.###} mm; spikes source {SourceSpikes} / output {OutputSpikes} / new {NewSpikes}";
    }

    /// <summary>
    /// Part 10 fidelity gate: compares the source triangles with the triangles SA renders from the written DFF (BinMesh,
    /// frames applied). Matching is by position (any corner order), so it sees lost, moved, flipped and new triangles.
    /// </summary>
    public static class VehicleFidelity
    {
        /// <summary>Spike: a needle-thin triangle (longest edge / height above this) that is also long.</summary>
        public const float SpikeAspect = 25f;
        public const float SpikeMinEdge = 0.05f;
        /// <summary>
        /// Corners closer than this count as the same position: float noise from localizing parts to their frames and back
        /// (~1e-6 m). Kept far below the size of the smallest source triangles (corners 0.1 mm apart), so a neighbour is
        /// never taken for the triangle itself.
        /// </summary>
        public const float MatchTolerance = 0.00002f;

        public static FidelityReport Compare(IReadOnlyList<SourceTriangle> source, IReadOnlyList<string> sourceLabels, byte[] dff,
            int expectedAdded, bool decimated)
        {
            var rep = new FidelityReport { SourceTriangles = source.Count, ExpectedAdded = expectedAdded };
            var doc = DffDocument.Parse(dff);
            var world = doc.FrameWorldMatrices();
            var output = new List<(Vector3 A, Vector3 B, Vector3 C, string Frame)>();
            foreach (var at in doc.Atomics)
            {
                var (fi, gi) = DffDocument.AtomicIndices(at);
                string frame = doc.Frames[fi].Name ?? "";
                var g = doc.Geometries[gi];
                if (!g.Editable) { rep.Notes.Add($"geometry on '{frame}' not readable: {g.NotEditableReason}"); continue; }
                if (frame.EndsWith("_dam", StringComparison.OrdinalIgnoreCase)) { rep.OutputDamagedTriangles += g.Triangles.Count; continue; }
                foreach (var t in g.Triangles)
                    output.Add((Vector3.Transform(g.Positions[t.A], world[fi]), Vector3.Transform(g.Positions[t.B], world[fi]), Vector3.Transform(g.Positions[t.C], world[fi]), frame));
            }
            rep.OutputTriangles = output.Count;

            // source zero-area triangles are not expected in the output
            var live = new List<int>(source.Count);
            for (int i = 0; i < source.Count; i++)
            {
                var s = source[i];
                if (Vector3.Cross(s.B - s.A, s.C - s.A) == Vector3.Zero) rep.SourceZeroArea++;
                else live.Add(i);
            }

            // grid of source triangles by centroid
            const float cell = 0.004f;
            var grid = new Dictionary<(int, int, int), List<int>>();
            (int, int, int) Cell(Vector3 p) => ((int)MathF.Floor(p.X / cell), (int)MathF.Floor(p.Y / cell), (int)MathF.Floor(p.Z / cell));
            foreach (int i in live)
            {
                var s = source[i];
                var k = Cell((s.A + s.B + s.C) / 3f);
                if (!grid.TryGetValue(k, out var l)) grid[k] = l = new List<int>(2);
                l.Add(i);
            }
            var used = new bool[source.Count];
            var outMatched = new bool[output.Count];

            int TryMatch(Vector3 a, Vector3 b, Vector3 c, out float dev, out bool flipped)
            {
                // Prefer a source triangle with the same winding: double-sided source geometry has coincident
                // triangles facing both ways, and pairing them crosswise would report false flips.
                dev = 0f; flipped = false;
                int best = -1, flippedCandidate = -1; float bestDev = float.MaxValue, flippedDev = float.MaxValue;
                var no = Vector3.Cross(b - a, c - a);
                var k = Cell((a + b + c) / 3f);
                for (int dx = -1; dx <= 1; dx++)
                    for (int dy = -1; dy <= 1; dy++)
                        for (int dz = -1; dz <= 1; dz++)
                        {
                            if (!grid.TryGetValue((k.Item1 + dx, k.Item2 + dy, k.Item3 + dz), out var l)) continue;
                            foreach (int i in l)
                            {
                                if (used[i]) continue;
                                var s = source[i];
                                if (!SameCorners(s, a, b, c, out float d)) continue;
                                var ns = Vector3.Cross(s.B - s.A, s.C - s.A);
                                if (Vector3.Dot(ns, no) >= 0f) { if (d < bestDev) { best = i; bestDev = d; } }
                                else if (d < flippedDev) { flippedCandidate = i; flippedDev = d; }
                            }
                        }
                if (best >= 0) { dev = bestDev; return best; }
                if (flippedCandidate >= 0) { dev = flippedDev; flipped = true; }
                return flippedCandidate;
            }

            for (int o = 0; o < output.Count; o++)
            {
                var t = output[o];
                int i = TryMatch(t.A, t.B, t.C, out float dev, out bool flip);
                if (i < 0) continue;
                used[i] = true; outMatched[o] = true; rep.Matched++;
                if (flip) rep.Flipped++;
                rep.MaxVertexDeviation = Math.Max(rep.MaxVertexDeviation, dev);
            }

            // SA draws one wheel mesh on every wheel dummy (the converter mirrors the left source wheel onto 'wheel' when
            // the source has no right one). A source wheel triangle is accounted for when its mirror across the car's
            // centre plane is in the output. Only the exported wheel is compared: a separate rear wheel cannot be in a SA
            // DFF and is counted on its own (not hidden among lost triangles, and not mixed into the wheel placement).
            // The right front wheel ('-> wheel') is matched directly above; the left front is its mirror (or the source of
            // the mirrored copy); the rear wheels are not exportable.
            int labelCount = sourceLabels?.Count ?? 0;
            var wheelLabels = new HashSet<int>(Enumerable.Range(0, labelCount).Where(i => sourceLabels[i].EndsWith("-> wheel_lf_src", StringComparison.Ordinal)));
            var rearWheelLabels = new HashSet<int>(Enumerable.Range(0, labelCount).Where(i =>
                sourceLabels[i].EndsWith("-> wheel_lb_src", StringComparison.Ordinal) || sourceLabels[i].EndsWith("-> wheel_rb_src", StringComparison.Ordinal)));
            if (wheelLabels.Count > 0)
            {
                // The SA wheel sits on its dummy: compare shapes, not placement. Shift = source wheel centre minus the
                // mirrored output wheel centre (both as bounding-box centres).
                var srcW = live.Where(i => !used[i] && wheelLabels.Contains(source[i].Source)).ToList();
                // every triangle of the SA wheel: with a right front source wheel they are already matched directly, and
                // the left front is then checked against their mirror
                var outW = Enumerable.Range(0, output.Count).Where(o => output[o].Frame.StartsWith("wheel", StringComparison.OrdinalIgnoreCase)).ToList();
                Vector3 shift = Vector3.Zero;
                if (srcW.Count > 0 && outW.Count > 0)
                {
                    // Shift by vote: pair source and mirrored output triangles of the same shape and take the most common
                    // centre offset (0.1 mm bins). A bounding box would move with any stray or missing triangle and then
                    // nothing would match.
                    var byShape = new Dictionary<(int, int, int), List<Vector3>>();
                    foreach (int o in outW)
                    {
                        var t = output[o];
                        var key = Shape(t.A, t.B, t.C);
                        if (!byShape.TryGetValue(key, out var l)) byShape[key] = l = new List<Vector3>(1);
                        if (l.Count < 8) l.Add(new Vector3(-(t.A.X + t.B.X + t.C.X), t.A.Y + t.B.Y + t.C.Y, t.A.Z + t.B.Z + t.C.Z) / 3f);
                    }
                    var votes = new Dictionary<(int, int, int), (int N, Vector3 Sum)>();
                    int step = Math.Max(1, srcW.Count / 4000);
                    for (int n = 0; n < srcW.Count; n += step)
                    {
                        var s = source[srcW[n]];
                        if (!byShape.TryGetValue(Shape(s.A, s.B, s.C), out var l)) continue;
                        var sc = (s.A + s.B + s.C) / 3f;
                        foreach (var oc in l)
                        {
                            var d = sc - oc;
                            var bin = ((int)MathF.Round(d.X * 1e4f), (int)MathF.Round(d.Y * 1e4f), (int)MathF.Round(d.Z * 1e4f));
                            votes[bin] = votes.TryGetValue(bin, out var v) ? (v.N + 1, v.Sum + d) : (1, d);
                        }
                    }
                    if (votes.Count > 0)
                    {
                        var best = votes.Values.OrderByDescending(v => v.N).First();
                        shift = best.Sum / best.N;
                    }
                    rep.Notes.Add($"wheel: the source left front wheel is compared with the mirrored SA wheel; placement shift after mirroring {F(shift)} m (shape compared after removing it)");
                }
                var mirrorGridOut = new Dictionary<(int, int, int), List<int>>();
                for (int o = 0; o < output.Count; o++)
                {
                    var t = output[o];
                    var m = (new Vector3(-t.A.X, t.A.Y, t.A.Z) + new Vector3(-t.B.X, t.B.Y, t.B.Z) + new Vector3(-t.C.X, t.C.Y, t.C.Z)) / 3f + shift;
                    var k = Cell(m);
                    if (!mirrorGridOut.TryGetValue(k, out var l)) mirrorGridOut[k] = l = new List<int>(2);
                    l.Add(o);
                }
                var usedMirror = new bool[output.Count];
                foreach (int i in live)
                {
                    if (used[i] || !wheelLabels.Contains(source[i].Source)) continue;
                    var s = source[i];
                    var k = Cell((s.A + s.B + s.C) / 3f);
                    bool found = false;
                    for (int dx = -1; dx <= 1 && !found; dx++)
                        for (int dy = -1; dy <= 1 && !found; dy++)
                            for (int dz = -1; dz <= 1 && !found; dz++)
                            {
                                if (!mirrorGridOut.TryGetValue((k.Item1 + dx, k.Item2 + dy, k.Item3 + dz), out var l)) continue;
                                foreach (int o in l)
                                {
                                    if (usedMirror[o]) continue;
                                    var t = output[o];
                                    if (!t.Frame.StartsWith("wheel", StringComparison.OrdinalIgnoreCase)) continue;
                                    var ma = new Vector3(-t.A.X, t.A.Y, t.A.Z) + shift; var mb = new Vector3(-t.B.X, t.B.Y, t.B.Z) + shift; var mc = new Vector3(-t.C.X, t.C.Y, t.C.Z) + shift;
                                    if (!SameCorners(s, ma, mb, mc, out float dev)) continue;
                                    usedMirror[o] = true; used[i] = true; found = true; outMatched[o] = true;
                                    rep.Matched++; rep.MatchedMirroredWheel++;
                                    rep.MaxVertexDeviation = Math.Max(rep.MaxVertexDeviation, dev);
                                    break;
                                }
                            }
                }
                // mirrored copies on the output side are wheel copies, counted as added below unless already matched
            }

            // A separate rear wheel: SA has one wheel model per vehicle, so it cannot be in the DFF (its size is kept
            // through wheelScaleRear). Counted and named on its own, never as an unexplained loss.
            foreach (int i in live)
            {
                if (used[i] || !rearWheelLabels.Contains(source[i].Source)) continue;
                used[i] = true;
                rep.RearWheelNotExported++;
                string label = sourceLabels[source[i].Source];
                rep.RearWheelBySource[label] = rep.RearWheelBySource.TryGetValue(label, out int n) ? n + 1 : 1;
            }

            int examples = 0;
            foreach (int i in live)
            {
                if (used[i]) continue;
                if (examples < 6)
                {
                    examples++;
                    var s = source[i];
                    var cen = (s.A + s.B + s.C) / 3f;
                    float best = float.MaxValue; int bo = -1;
                    for (int o = 0; o < output.Count; o++)
                    {
                        float d = Vector3.DistanceSquared((output[o].A + output[o].B + output[o].C) / 3f, cen);
                        if (d < best) { best = d; bo = o; }
                    }
                    string near = bo < 0 ? "none" : $"nearest output triangle on '{output[bo].Frame}' {MathF.Sqrt(best) * 1000f:0.##} mm away, corners {F(output[bo].A)} {F(output[bo].B)} {F(output[bo].C)}";
                    rep.Notes.Add($"lost example: {F(s.A)} {F(s.B)} {F(s.C)} area {Vector3.Cross(s.B - s.A, s.C - s.A).Length() * 0.5e6f:0.###} mm2; {near}");
                }
                rep.Lost++;
                string label = sourceLabels != null && source[i].Source >= 0 && source[i].Source < sourceLabels.Count ? sourceLabels[source[i].Source] : "?";
                rep.LostBySource[label] = rep.LostBySource.TryGetValue(label, out int n) ? n + 1 : 1;
            }
            rep.Added = output.Count - outMatched.Count(x => x);

            // A spike is "new" when it is not in the source at all, not even moved: the engine-bay panel is a lowered copy
            // of the bonnet, so its thin triangles have the same shape as source ones (compared by edge lengths, 0.01 mm).
            var sourceSpikeShapes = new HashSet<(int, int, int)>();
            foreach (var s in source)
                if (IsSpike(s.A, s.B, s.C)) { rep.SourceSpikes++; sourceSpikeShapes.Add(Shape(s.A, s.B, s.C)); }
            for (int o = 0; o < output.Count; o++)
            {
                var t = output[o];
                if (!IsSpike(t.A, t.B, t.C)) continue;
                rep.OutputSpikes++;
                if (!outMatched[o] && !sourceSpikeShapes.Contains(Shape(t.A, t.B, t.C))) rep.NewSpikes++;
            }

            if (decimated)
                rep.Status = "simplified";
            else
                rep.Status = rep.Lost == 0 && rep.Flipped == 0 && rep.MaxVertexDeviation <= MatchTolerance && rep.NewSpikes == 0 && rep.Added <= rep.ExpectedAdded ? "pass" : "fail";
            if (decimated) rep.Notes.Add("decimation is on: the output is simplified on purpose, so lost/added triangles are expected");
            return rep;
        }

        private static (int, int, int) Shape(Vector3 a, Vector3 b, Vector3 c)
        {
            var e = new[] { Vector3.Distance(a, b), Vector3.Distance(b, c), Vector3.Distance(c, a) };
            Array.Sort(e);
            return ((int)MathF.Round(e[0] * 1e4f), (int)MathF.Round(e[1] * 1e4f), (int)MathF.Round(e[2] * 1e4f));
        }

        private static string F(Vector3 v) => string.Format(CultureInfo.InvariantCulture, "({0:0.####},{1:0.####},{2:0.####})", v.X, v.Y, v.Z);

        private static bool SameCorners(in SourceTriangle s, Vector3 a, Vector3 b, Vector3 c, out float dev)
        {
            // try the three rotations and the three reflections of the corner order
            Span<(Vector3, Vector3, Vector3)> orders = stackalloc (Vector3, Vector3, Vector3)[]
            {
                (a, b, c), (b, c, a), (c, a, b), (a, c, b), (c, b, a), (b, a, c)
            };
            float tol2 = MatchTolerance * MatchTolerance;
            foreach (var (x, y, z) in orders)
            {
                float d0 = Vector3.DistanceSquared(s.A, x), d1 = Vector3.DistanceSquared(s.B, y), d2 = Vector3.DistanceSquared(s.C, z);
                if (d0 <= tol2 && d1 <= tol2 && d2 <= tol2)
                {
                    dev = MathF.Sqrt(Math.Max(d0, Math.Max(d1, d2)));
                    return true;
                }
            }
            dev = 0f;
            return false;
        }

        public static bool IsSpike(Vector3 a, Vector3 b, Vector3 c)
        {
            float ab = Vector3.Distance(a, b), bc = Vector3.Distance(b, c), ca = Vector3.Distance(c, a);
            float longest = Math.Max(ab, Math.Max(bc, ca));
            if (longest < SpikeMinEdge) return false;
            float area2 = Vector3.Cross(b - a, c - a).Length();   // twice the area
            if (area2 <= 0f) return false;                          // zero-area: draws nothing
            float height = area2 / longest;
            return longest / height > SpikeAspect;
        }

        /// <summary>Writes the source triangles and the output (non-_dam) triangles as two OBJ files for a side-by-side check.</summary>
        public static void WriteObjs(IReadOnlyList<SourceTriangle> source, byte[] dff, string sourcePath, string outputPath)
        {
            var sb = new StringBuilder();
            sb.AppendLine("# GTA V source triangles as read (vehicle space, Z up)");
            int v = 1;
            foreach (var s in source)
            {
                AppendTri(sb, s.A, s.B, s.C, ref v);
            }
            File.WriteAllText(sourcePath, sb.ToString());

            sb.Clear();
            sb.AppendLine("# converted DFF as rendered (BinMesh, frames applied, _dam copies left out)");
            var doc = DffDocument.Parse(dff);
            var world = doc.FrameWorldMatrices();
            v = 1;
            foreach (var at in doc.Atomics)
            {
                var (fi, gi) = DffDocument.AtomicIndices(at);
                string frame = doc.Frames[fi].Name ?? "";
                var g = doc.Geometries[gi];
                if (!g.Editable || frame.EndsWith("_dam", StringComparison.OrdinalIgnoreCase)) continue;
                sb.AppendLine("o " + frame + "_g" + gi);
                foreach (var t in g.Triangles)
                    AppendTri(sb, Vector3.Transform(g.Positions[t.A], world[fi]), Vector3.Transform(g.Positions[t.B], world[fi]), Vector3.Transform(g.Positions[t.C], world[fi]), ref v);
            }
            File.WriteAllText(outputPath, sb.ToString());
        }

        private static void AppendTri(StringBuilder sb, Vector3 a, Vector3 b, Vector3 c, ref int v)
        {
            foreach (var p in new[] { a, b, c })
                sb.Append("v ").Append(p.X.ToString("R", CultureInfo.InvariantCulture)).Append(' ')
                  .Append(p.Y.ToString("R", CultureInfo.InvariantCulture)).Append(' ')
                  .Append(p.Z.ToString("R", CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("f ").Append(v).Append(' ').Append(v + 1).Append(' ').Append(v + 2).Append('\n');
            v += 3;
        }
    }
}
