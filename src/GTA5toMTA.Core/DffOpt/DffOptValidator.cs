using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;

namespace GTA5toMTA.Core.DffOpt
{
    /// <summary>
    /// Checks a written DFF against its input by re-reading the output bytes. Nothing is trusted from the optimizer's
    /// in-memory state except which geometries it changed lossily.
    /// </summary>
    internal static class DffOptValidator
    {
        public static void Validate(byte[] input, byte[] output, DffOptContext ctx, DffOptProfile profile, DffOptFileReport report)
        {
            var checks = report.Validation;
            void Add(string name, bool ok, string detail) => checks.Add(new DffOptCheck { Name = name, Passed = ok, Detail = detail });

            DffDocument a, b;
            try { a = DffDocument.Parse(input); b = DffDocument.Parse(output); }
            catch (InvalidDataException ex) { Add("reload", false, ex.Message); return; }
            var map = ctx.OriginalOf; // output geometry -> input geometry
            bool mapOk = map.Count == b.Geometries.Count;
            Add("reload", mapOk && b.Geometries.Select((g, i) => g.Editable || !a.Geometries[map[i]].Editable).All(x => x),
                mapOk ? $"output parses; {b.Geometries.Count} geometries, {b.Atomics.Count} atomics" : "geometry count does not match the optimizer's map");
            if (!mapOk) return;

            // DffReader (the converter's own reader) must accept the output whenever it accepts the input
            try
            {
                bool inputOk = true;
                try { using var ms = new MemoryStream(input); RenderWare.DffReader.ReadAndValidate(ms); } catch (InvalidDataException) { inputOk = false; }
                if (inputOk) { using var ms = new MemoryStream(output); RenderWare.DffReader.ReadAndValidate(ms); Add("dff-reader", true, "accepted by DffReader"); }
                else Add("dff-reader", true, "not applicable (DffReader does not accept the input either)");
            }
            catch (InvalidDataException ex) { Add("dff-reader", false, ex.Message); }

            // frames: the FrameList chunk is never rewritten, so it must be byte-identical
            var fa = a.Clump.Find(ChunkIds.FrameList); var fb = b.Clump.Find(ChunkIds.FrameList);
            bool framesSame = fa != null && fb != null && fa.ToBytes().AsSpan().SequenceEqual(fb.ToBytes());
            Add("frames", framesSame, framesSame ? $"{b.Frames.Count} frames: names, parents, matrices and plugins identical" : "frame list changed");

            // atomics: same frames, flags and plugins; geometry index follows the map
            var problems = new List<string>();
            var dropped = new HashSet<int>(Enumerable.Range(0, a.Geometries.Count).Except(map));
            var expected = a.Atomics.Where(at => !dropped.Contains(DffDocument.AtomicIndices(at).Geometry)).ToList();
            if (expected.Count != b.Atomics.Count) problems.Add($"{b.Atomics.Count} atomics, expected {expected.Count}");
            else
                for (int i = 0; i < expected.Count; i++)
                {
                    var (fa1, ga1) = DffDocument.AtomicIndices(expected[i]);
                    var (fb1, gb1) = DffDocument.AtomicIndices(b.Atomics[i]);
                    if (fa1 != fb1) problems.Add($"atomic {i} frame {fa1} -> {fb1}");
                    if (map[gb1] != ga1) problems.Add($"atomic {i} geometry {ga1} -> {map[gb1]}");
                    var sa = expected[i].Find(ChunkIds.Struct).Data; var sb = b.Atomics[i].Find(ChunkIds.Struct).Data;
                    if (!sa.AsSpan(8).SequenceEqual(sb.AsSpan(8))) problems.Add($"atomic {i} flags changed");
                    var ea = expected[i].Find(ChunkIds.Extension)?.ToBytes(); var eb = b.Atomics[i].Find(ChunkIds.Extension)?.ToBytes();
                    if ((ea == null) != (eb == null) || (ea != null && !ea.AsSpan().SequenceEqual(eb))) problems.Add($"atomic {i} plugins changed");
                }
            Add("atomics", problems.Count == 0, problems.Count == 0 ? $"{b.Atomics.Count} atomics keep frame, flags and plugins" + (dropped.Count > 0 ? $" ({dropped.Count} empty geometries dropped)" : "") : string.Join("; ", problems.Take(5)));

            // everything else in the clump and file (collision, lights, other top-level chunks)
            problems.Clear();
            var otherA = a.Clump.Children.Where(c => c.Type != ChunkIds.FrameList && c.Type != ChunkIds.GeometryList && c.Type != ChunkIds.Atomic && c.Type != ChunkIds.Struct).ToList();
            var otherB = b.Clump.Children.Where(c => c.Type != ChunkIds.FrameList && c.Type != ChunkIds.GeometryList && c.Type != ChunkIds.Atomic && c.Type != ChunkIds.Struct).ToList();
            if (otherA.Count != otherB.Count || otherA.Zip(otherB, (x, y) => x.ToBytes().AsSpan().SequenceEqual(y.ToBytes())).Any(s => !s))
                problems.Add("clump plugins (collision, lights) changed");
            var topA = a.TopLevel.Where(c => c != a.Clump && !(c.Type == ChunkIds.Extension && c.PayloadSize == 0)).Select(c => Convert.ToBase64String(c.ToBytes()));
            var topB = b.TopLevel.Where(c => c != b.Clump && !(c.Type == ChunkIds.Extension && c.PayloadSize == 0)).Select(c => Convert.ToBase64String(c.ToBytes()));
            if (!topA.SequenceEqual(topB)) problems.Add("other top-level chunks changed");
            for (int i = 0; i < b.Geometries.Count; i++)
            {
                var gb = b.Geometries[i]; var ga = a.Geometries[map[i]];
                if (!ga.Editable) { if (!gb.Source.ToBytes().AsSpan().SequenceEqual(ga.Source.ToBytes())) problems.Add($"geometry {i} (not editable) changed"); continue; }
                var pa = ga.Extensions.Where(Kept).Select(e => Convert.ToBase64String(e.ToBytes()));
                var pb = gb.Extensions.Where(Kept).Select(e => Convert.ToBase64String(e.ToBytes()));
                if (!pa.SequenceEqual(pb)) problems.Add($"geometry {i}: 2DFX/plugin data changed");
                if (ga.Skin != null && (gb.Skin == null || !ga.Skin.Header.AsSpan().SequenceEqual(gb.Skin.Header) || !ga.Skin.Tail.AsSpan().SequenceEqual(gb.Skin.Tail)))
                    problems.Add($"geometry {i}: skin bones changed");
            }
            Add("plugins", problems.Count == 0, problems.Count == 0 ? (a.HasCollision ? "collision, 2DFX, skin bones and other plugins identical" : "2DFX, skin bones and other plugins identical") : string.Join("; ", problems.Take(5)));

            // materials: every geometry uses the same material chunks (bytes) and textures as before
            problems.Clear();
            int matsA = 0, matsB = 0;
            for (int i = 0; i < b.Geometries.Count; i++)
            {
                var gb = b.Geometries[i]; var ga = a.Geometries[map[i]];
                if (!gb.Editable) continue;
                var usedA = new HashSet<string>(ga.Triangles.Select(t => Convert.ToBase64String(ga.MaterialBytes(t.Mat))));
                var usedB = new HashSet<string>(gb.Triangles.Select(t => Convert.ToBase64String(gb.MaterialBytes(t.Mat))));
                matsA += usedA.Count; matsB += usedB.Count;
                if (!usedA.SetEquals(usedB)) problems.Add($"geometry {i}: {usedA.Except(usedB).Count()} material(s) lost, {usedB.Except(usedA).Count()} new");
            }
            Add("materials", problems.Count == 0, problems.Count == 0 ? $"{matsB} used materials identical (colours, textures, flags, reflection/specular plugins)" : string.Join("; ", problems.Take(5)));

            // numbers, degenerate triangles, limits, bounding spheres
            problems.Clear();
            int nan = 0, degen = 0, sphere = 0, limit = 0;
            for (int i = 0; i < b.Geometries.Count; i++)
            {
                var g = b.Geometries[i];
                if (!g.Editable) continue;
                if (g.VertexCount > 65535) limit++;
                foreach (var p in g.Positions) if (!Finite(p)) nan++;
                if (g.Normals != null) foreach (var n in g.Normals) if (!Finite(n)) nan++;
                foreach (var set in g.UvSets) foreach (var uv in set) if (!float.IsFinite(uv.X) || !float.IsFinite(uv.Y)) nan++;
                if (ctx.ContentChanged[map[i]]) foreach (var t in g.Triangles) if (GeometryOps.IsDegenerate(g.Positions, t)) degen++;
                var s = ReadSphere(g);
                var c = new Vector3(s.X, s.Y, s.Z);
                foreach (var p in g.Positions) if ((p - c).Length() > s.W * 1.0001f + 1e-5f) { sphere++; break; }
            }
            Add("numbers", nan == 0, nan == 0 ? "no NaN or infinite values" : $"{nan} NaN/infinite values");
            Add("degenerate", degen == 0, degen == 0 ? "no degenerate triangles in rewritten geometries" : $"{degen} degenerate triangles");
            Add("limits", limit == 0, limit == 0 ? $"largest geometry {b.Geometries.Where(g => g.Editable).Select(g => g.VertexCount).DefaultIfEmpty(0).Max()} vertices (limit 65535)" : $"{limit} geometries above 65535 vertices");
            Add("bounding-spheres", sphere == 0, sphere == 0 ? "every bounding sphere contains its vertices" : $"{sphere} spheres miss vertices");

            // model bounds (frame transforms applied)
            var ba = WorldBounds(a, Enumerable.Range(0, a.Geometries.Count).ToList());
            var bb = WorldBounds(b, map);
            float diag = (ba.Max - ba.Min).Length();
            float change = Math.Max((ba.Min - bb.Min).Length(), (ba.Max - bb.Max).Length());
            bool boundsOk = diag <= 0 || change <= profile.MaxBoundsChangeRatio * diag;
            Add("bounds", boundsOk, $"bounding box moved {change * 1000:0.###} mm ({(diag > 0 ? 100 * change / diag : 0):0.###}% of {diag:0.##} m, limit {100 * profile.MaxBoundsChangeRatio:0.##}%)");

            // lossless geometries must render the same triangles (ignoring trimmed attributes)
            problems.Clear();
            int compared = 0;
            for (int i = 0; i < b.Geometries.Count; i++)
            {
                int oi = map[i];
                var ga = a.Geometries[oi]; var gb = b.Geometries[i];
                if (!gb.Editable || ctx.Lossy[oi]) continue;
                compared++;
                var mask = new AttrMask { Night = !ctx.DroppedNight[oi], Prelit = !ctx.DroppedPrelit[oi], Normals = !ctx.DroppedNormals[oi], UvSets = ctx.KeptUvSets[oi] };
                var sa = RenderedSet(ga, mask, skipDegenerate: true);
                // a geometry written back unchanged still has its source's degenerate triangles (they draw nothing)
                var sb = RenderedSet(gb, mask, skipDegenerate: !ctx.ContentChanged[oi]);
                if (!sa.SetEquals(sb)) problems.Add($"geometry {i}: {sa.Except(sb).Count() + sb.Except(sa).Count()} triangles differ");
            }
            Add("same-render", problems.Count == 0, problems.Count == 0 ? $"{compared} lossless geometries draw exactly the same triangles (positions, normals, UVs, colours, materials, winding)" : string.Join("; ", problems.Take(5)));

            // lossy geometries: output surface stays within tolerance of the input surface
            problems.Clear();
            float worst = 0, worstRatio = 0;
            for (int i = 0; i < b.Geometries.Count; i++)
            {
                int oi = map[i];
                if (!ctx.Lossy[oi] || !b.Geometries[i].Editable) continue;
                var ga = a.Geometries[oi]; var gb = b.Geometries[i];
                var ta = SurfaceDistance.Triangles(ga.Positions, ga.Triangles.Where(t => !GeometryOps.IsDegenerate(ga.Positions, t)));
                var tb = SurfaceDistance.Triangles(gb.Positions, gb.Triangles);
                float d = SurfaceDistance.OneSided(tb, new ClosestPointBvh(ta));
                if (!ctx.HiddenRemoved[oi]) d = Math.Max(d, SurfaceDistance.OneSided(ta, new ClosestPointBvh(tb)));
                float gd = Math.Max(1e-6f, SurfaceDistance.Diagonal(ga.Positions));
                worst = Math.Max(worst, d); worstRatio = Math.Max(worstRatio, d / gd);
                if (d / gd > profile.MaxDeviationRatio) problems.Add($"geometry {i}: {d:0.####} m ({100 * d / gd:0.##}%)");
            }
            if (ctx.Lossy.Any(x => x))
                Add("deviation", problems.Count == 0, problems.Count == 0 ? $"max surface deviation {worst * 1000:0.##} mm = {100 * worstRatio:0.###}% of geometry size (limit {100 * profile.MaxDeviationRatio:0.##}%)" : string.Join("; ", problems.Take(5)));
            report.MaxDeviation = Math.Max(report.MaxDeviation, worst);
            report.MaxDeviationRatio = Math.Max(report.MaxDeviationRatio, worstRatio);
        }

        private static bool Kept(RwChunk e) => e.Type != ChunkIds.BinMesh && e.Type != ChunkIds.ExtraVertColour && e.Type != ChunkIds.SkinPlg && !DffDocument.IsEmptyBreakable(e);

        private static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

        private static Vector4 ReadSphere(EditableGeometry g)
        {
            var st = g.Source.Find(ChunkIds.Struct).Data;
            // sphere follows flags/counts, optional surface props, prelit, UVs and triangles
            int off = 16 + (g.SurfaceProps != null ? 12 : 0) + (g.Prelit != null ? 4 * g.VertexCount : 0)
                + 8 * g.VertexCount * g.SourceUvSetCount + 8 * BitConverter.ToInt32(st, 4);
            return new Vector4(BitConverter.ToSingle(st, off), BitConverter.ToSingle(st, off + 4), BitConverter.ToSingle(st, off + 8), BitConverter.ToSingle(st, off + 12));
        }

        private static (Vector3 Min, Vector3 Max) WorldBounds(DffDocument d, List<int> indexMap)
        {
            var world = d.FrameWorldMatrices();
            var min = new Vector3(float.MaxValue); var max = new Vector3(float.MinValue);
            foreach (var at in d.Atomics)
            {
                var (fi, gi) = DffDocument.AtomicIndices(at);
                var g = d.Geometries[gi];
                if (!g.Editable) continue;
                foreach (var t in g.Triangles)
                    foreach (int v in new[] { t.A, t.B, t.C })
                    {
                        var p = Vector3.Transform(g.Positions[v], world[fi]);
                        min = Vector3.Min(min, p); max = Vector3.Max(max, p);
                    }
            }
            if (min.X > max.X) return (Vector3.Zero, Vector3.Zero);
            return (min, max);
        }

        private sealed class AttrMask { public bool Night, Prelit, Normals; public int UvSets = -1; }

        /// <summary>Each rendered triangle as text of its corners' attributes + material bytes, rotation-normalised.</summary>
        private static HashSet<string> RenderedSet(EditableGeometry g, AttrMask m, bool skipDegenerate)
        {
            var matKey = new string[g.Materials.Count];
            for (int i = 0; i < matKey.Length; i++)
            {
                using var sha = System.Security.Cryptography.SHA256.Create();
                matKey[i] = Convert.ToBase64String(sha.ComputeHash(g.MaterialBytes(i)));
            }
            string Corner(int v)
            {
                var w = new SpanWriter(64);
                w.F32(g.Positions[v].X); w.F32(g.Positions[v].Y); w.F32(g.Positions[v].Z);
                if (m.Normals && g.Normals != null) { w.F32(g.Normals[v].X); w.F32(g.Normals[v].Y); w.F32(g.Normals[v].Z); }
                int sets = m.UvSets >= 0 ? Math.Min(m.UvSets, g.UvSets.Count) : g.UvSets.Count;
                for (int s = 0; s < sets; s++) { w.F32(g.UvSets[s][v].X); w.F32(g.UvSets[s][v].Y); }
                if (m.Prelit && g.Prelit != null) w.U32(g.Prelit[v]);
                if (m.Night && g.Night != null) w.U32(g.Night[v]);
                if (g.Skin != null) { w.U32(g.Skin.BoneIndices[v]); w.Bytes(new ReadOnlySpan<byte>(g.Skin.Weights, v * 16, 16)); }
                return Convert.ToBase64String(w.ToArray());
            }
            var set = new HashSet<string>();
            foreach (var t in g.Triangles)
            {
                if (skipDegenerate && GeometryOps.IsDegenerate(g.Positions, t)) continue;
                string a = Corner(t.A), b = Corner(t.B), c = Corner(t.C);
                // rotate so the smallest corner comes first (same triangle, same winding)
                if (string.CompareOrdinal(b, a) < 0 && string.CompareOrdinal(b, c) < 0) (a, b, c) = (b, c, a);
                else if (string.CompareOrdinal(c, a) < 0 && string.CompareOrdinal(c, b) < 0) (a, b, c) = (c, a, b);
                set.Add(a + "|" + b + "|" + c + "|" + matKey[t.Mat]);
            }
            return set;
        }
    }
}
