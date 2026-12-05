using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using GTA5toMTA.Core.Mesh;

namespace GTA5toMTA.Core.DffOpt
{
    public sealed class DffOptRequest
    {
        /// <summary>Built-in profile name (vehicle, map, prop, ped), "auto" (by model kind), or null = auto.</summary>
        public string ProfileName { get; set; }
        /// <summary>A loaded profile file; when it has no "Base", the detected kind's profile is its base.</summary>
        public string ProfileJson { get; set; }
        public string ProfileSource { get; set; }
        public string Preset { get; set; }
        public int TargetTriangles { get; set; }
        public bool? RemoveHiddenFaces { get; set; }
        public bool ForceLossyOnSkinned { get; set; }
        public PrimitiveMode? Primitives { get; set; }
        /// <summary>Step switches from the command line (cleanup, index, trim) applied over the profile.</summary>
        public HashSet<string> DisabledSteps { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        /// <summary>Matching TXD, for opaque-texture checks and texture hints. Optional.</summary>
        public TxdFile Txd { get; set; }
        public string TxdName { get; set; }

        public DffOptProfile Resolve(DffModelKind detected)
        {
            DffOptProfile p;
            string kindName = (detected == DffModelKind.Auto ? DffModelKind.Map : detected).ToString().ToLowerInvariant();
            if (!string.IsNullOrEmpty(ProfileJson))
            {
                p = DffOptProfile.Parse(ProfileJson, ProfileSource ?? "profile");
                if (string.IsNullOrEmpty(p.Base))
                {
                    var node = System.Text.Json.Nodes.JsonNode.Parse(ProfileJson, documentOptions: new System.Text.Json.JsonDocumentOptions { CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true }).AsObject();
                    node["Base"] = kindName;
                    p = DffOptProfile.Parse(node.ToJsonString(), ProfileSource ?? "profile");
                }
            }
            else
            {
                string name = string.IsNullOrEmpty(ProfileName) || ProfileName.Equals("auto", StringComparison.OrdinalIgnoreCase) ? kindName : ProfileName;
                p = DffOptProfile.BuiltIn(name);
            }
            if (!string.IsNullOrEmpty(Preset)) p.ApplyPreset(Preset);
            if (TargetTriangles > 0) p.SimplifyTargetTriangles = TargetTriangles;
            if (RemoveHiddenFaces.HasValue) p.RemoveHiddenFaces = RemoveHiddenFaces.Value;
            if (ForceLossyOnSkinned) p.AllowLossyOnSkinned = true;
            if (Primitives.HasValue) p.Primitives = Primitives.Value;
            if (DisabledSteps.Contains("cleanup")) p.Cleanup = false;
            if (DisabledSteps.Contains("weld")) p.WeldVertices = false;
            if (DisabledSteps.Contains("index")) p.OptimizeIndices = false;
            if (DisabledSteps.Contains("trim")) p.TrimData = false;
            var errors = p.Validate();
            if (errors.Count > 0) throw new InvalidDataException("profile: " + string.Join("; ", errors));
            return p;
        }
    }

    /// <summary>A file that must not be written: the reason goes to the report.</summary>
    public sealed class DffOptFailure : Exception
    {
        public DffOptFailure(string message) : base(message) { }
    }

    /// <summary>
    /// Makes a DFF smaller without breaking it. Frames, atomics, collision, 2DFX, skin bone data and material chunks are
    /// copied as they are; only geometry data is rebuilt. The result is validated before it is returned.
    /// </summary>
    public static class DffOptimizer
    {
        internal static readonly (byte R, byte G, byte B)[] LightMarkers = { (255, 175, 0), (0, 255, 200), (185, 255, 0), (255, 60, 0) };

        public static DffModelKind DetectKind(DffDocument doc)
        {
            if (doc.Geometries.Any(g => g.IsSkinned)) return DffModelKind.Ped;
            foreach (var f in doc.Frames)
            {
                string n = (f.Name ?? "").ToLowerInvariant();
                if (n == "chassis_dummy" || n == "wheel_lf_dummy" || n == "wheel_rf_dummy") return DffModelKind.Vehicle;
            }
            return DffModelKind.Map;
        }

        /// <summary>
        /// Optimizes one DFF. Returns the new bytes, or null when the file fails (reason in the report) or nothing can be
        /// saved (status Unchanged).
        /// </summary>
        public static byte[] Optimize(byte[] input, DffOptRequest request, DffOptFileReport report)
        {
            var sw = Stopwatch.StartNew();
            report.SizeBefore = input.Length;
            try
            {
                var result = Run(input, request, report);
                report.ElapsedMs = sw.Elapsed.TotalMilliseconds;
                return result;
            }
            catch (Exception ex) when (ex is InvalidDataException || ex is DffOptFailure || ex is InvalidOperationException || ex is ArgumentException)
            {
                report.Status = "Failed";
                report.Reason = ex.Message;
                report.SizeAfter = input.Length;
                report.ElapsedMs = sw.Elapsed.TotalMilliseconds;
                return null;
            }
        }

        private static byte[] Run(byte[] input, DffOptRequest request, DffOptFileReport report)
        {
            var doc = DffDocument.Parse(input);
            var kind = DetectKind(doc);
            var profile = request.Resolve(kind);
            report.Kind = kind.ToString().ToLowerInvariant();
            report.Profile = (profile.Base ?? "custom") + (profile.SimplifyRatio < 1 ? $", simplify {profile.SimplifyRatio:0.##}" : "")
                + (profile.SimplifyTargetTriangles > 0 ? $", target {profile.SimplifyTargetTriangles} triangles" : "")
                + (profile.RemoveHiddenFaces ? ", hidden faces" : "");
            Count(doc, out int g0, out int t0, out int v0, out int m0);
            report.GeometriesBefore = g0; report.TrianglesBefore = t0; report.VerticesBefore = v0; report.MaterialsBefore = m0;
            foreach (var g in doc.Geometries)
                if (!g.Editable) report.Warnings.Add($"Geometry {doc.Geometries.IndexOf(g)} is copied unchanged: {g.NotEditableReason}.");

            bool skinned = doc.Geometries.Any(g => g.IsSkinned);
            bool lossyAllowed = !skinned || profile.AllowLossyOnSkinned;
            if (skinned && profile.IsLossy && !lossyAllowed)
                report.Warnings.Add("The model has skin data: only lossless steps were run (use --force-lossy-skinned to allow more).");

            var ctx = new DffOptContext(doc.Geometries.Count);
            var originalOf = Enumerable.Range(0, doc.Geometries.Count).ToList(); // current index -> input index
            long Size() => doc.Serialize(keepTrailingPadding: !profile.DropTrailingPadding).Length;
            void Changed(int gi) { var g = doc.Geometries[gi]; g.Modified = true; g.BinMeshSplits = null; ctx.ContentChanged[originalOf[gi]] = true; }

            // ---- 1. lossless cleanup
            var s1 = new DffOptStepReport { Step = 1, Name = "Lossless cleanup", Applied = profile.Cleanup };
            if (profile.Cleanup)
            {
                int welded = 0, degen = 0, dups = 0, unusedV = 0, mergedM = 0, removedM = 0, plugins = 0;
                var tol = profile.Tolerances;
                if (tol.Any && !lossyAllowed) tol = null;
                if (tol != null && tol.Any) foreach (var i in originalOf) ctx.Lossy[i] = true;
                for (int gi = 0; gi < doc.Geometries.Count; gi++)
                {
                    var g = doc.Geometries[gi];
                    if (!g.Editable) continue;
                    int w = profile.WeldVertices ? GeometryOps.Weld(g, tol != null && tol.Any ? tol : null) : 0;
                    int d = profile.RemoveDegenerateTriangles ? GeometryOps.RemoveDegenerate(g) : 0;
                    int u = profile.RemoveDuplicateTriangles ? GeometryOps.RemoveDuplicateTriangles(g) : 0;
                    int uv = UnusedVertexCount(g);
                    if (w > 0 || d > 0 || u > 0 || uv > 0) GeometryOps.CompactVertices(g);
                    var (mm, rm) = GeometryOps.CleanMaterials(g, profile.MergeIdenticalMaterials, profile.RemoveUnusedMaterials);
                    welded += w; degen += d; dups += u; unusedV += uv; mergedM += mm; removedM += rm;
                    if (w + d + u + uv + mm + rm > 0) Changed(gi);
                    if (profile.DropEmptyPlugins && g.Extensions.Any(DffDocument.IsEmptyBreakable))
                    {
                        g.DropEmptyBreakable = true;
                        g.Modified = true;
                        plugins++;
                    }
                }
                int droppedGeo = profile.DropEmptyGeometries ? DropEmptyGeometries(doc, originalOf, report.Warnings) : 0;
                int topExt = 0;
                if (profile.DropEmptyPlugins)
                    topExt = doc.TopLevel.RemoveAll(c => c != doc.Clump && c.Type == ChunkIds.Extension && c.PayloadSize == 0);
                var parts = new List<string>();
                if (welded > 0) parts.Add($"{welded} duplicate vertices welded");
                if (unusedV > 0) parts.Add($"{unusedV} unused vertices removed");
                if (degen > 0) parts.Add($"{degen} degenerate triangles removed");
                if (dups > 0) parts.Add($"{dups} duplicate triangles removed");
                if (mergedM > 0) parts.Add($"{mergedM} identical materials merged");
                if (removedM > 0) parts.Add($"{removedM} unused materials removed");
                if (droppedGeo > 0) parts.Add($"{droppedGeo} empty/unused geometries dropped");
                if (plugins > 0) parts.Add($"{plugins} empty Breakable plugins dropped");
                if (topExt > 0) parts.Add($"{topExt} empty top-level extension dropped");
                if (profile.DropTrailingPadding && doc.TrailingBytes > 0) parts.Add($"{doc.TrailingBytes} bytes of padding dropped");
                s1.Detail = parts.Count > 0 ? string.Join(", ", parts) : "nothing to clean";
            }
            s1.SizeAfter = Size();
            report.Steps.Add(s1);

            // ---- 3. data trimming
            var s3 = new DffOptStepReport { Step = 3, Name = "Data trimming", Applied = profile.TrimData };
            if (profile.TrimData) s3.Detail = Trim(doc, originalOf, profile, kind, ctx, Changed, report.Warnings);
            s3.SizeAfter = Size();
            report.Steps.Add(s3);

            // ---- 4. hidden faces
            var s4 = new DffOptStepReport { Step = 4, Name = "Hidden face removal", Applied = profile.RemoveHiddenFaces && lossyAllowed };
            if (s4.Applied)
            {
                var cands = new List<int>();
                for (int gi = 0; gi < doc.Geometries.Count; gi++)
                    if (doc.Geometries[gi].Editable && !IsProtected(doc, gi, profile)) cands.Add(gi);
                var alpha = request.Txd?.Textures.GroupBy(t => t.Name.ToLowerInvariant()).ToDictionary(gr => gr.Key, gr => gr.First().AlphaFlag || gr.First().FormatName == "A8R8G8B8" || gr.First().FormatName == "A1R5G5B5" || gr.First().FormatName == "A4R4G4B4" || gr.First().FormatName == "palette");
                var removed = HiddenFaceRemover.Run(doc, cands, profile, alpha, report.Warnings, protectLights: profile.ProtectLightMaterials && kind == DffModelKind.Vehicle);
                foreach (var kv in removed) { Changed(kv.Key); ctx.Lossy[originalOf[kv.Key]] = true; ctx.HiddenRemoved[originalOf[kv.Key]] = true; }
                foreach (var kv in removed) GeometryOps.CompactVertices(doc.Geometries[kv.Key]);
                s4.Detail = removed.Count == 0 ? "no enclosed faces found" : $"{removed.Values.Sum()} enclosed faces removed from {removed.Count} geometries";
            }
            else s4.Detail = profile.RemoveHiddenFaces ? "skipped (skinned model)" : "off";
            s4.SizeAfter = Size();
            report.Steps.Add(s4);

            // ---- 5. simplification
            bool simplify = profile.SimplifyRatio < 1.0 || profile.SimplifyTargetTriangles > 0;
            var s5 = new DffOptStepReport { Step = 5, Name = "Mesh simplification", Applied = simplify && lossyAllowed };
            if (s5.Applied) s5.Detail = Simplify(doc, originalOf, profile, kind, ctx, Changed, report);
            else s5.Detail = simplify ? "skipped (skinned model)" : "off (lossless preset)";
            s5.SizeAfter = Size();
            report.Steps.Add(s5);

            // ---- 2. index order + primitive type (last: it decides the final layout)
            var s2 = new DffOptStepReport { Step = 2, Name = "Index order and primitives", Applied = profile.OptimizeIndices };
            s2.Detail = Reindex(doc, originalOf, profile, kind, ctx);
            s2.SizeAfter = Size();
            report.Steps.Add(s2);

            ctx.OriginalOf = originalOf;
            var output = doc.Serialize(keepTrailingPadding: !profile.DropTrailingPadding);
            Count(doc, out int g1, out int t1, out int v1, out int m1);
            report.GeometriesAfter = g1; report.TrianglesAfter = t1; report.VerticesAfter = v1; report.MaterialsAfter = m1;
            report.SizeAfter = output.Length;
            report.MaxDeviation = ctx.MaxDeviation;
            report.MaxDeviationRatio = ctx.MaxDeviationRatio;

            if (request.Txd != null) TextureHints(doc, request, profile, report);

            DffOptValidator.Validate(input, output, ctx, profile, report);
            report.ValidationPassed = report.Validation.All(c => c.Passed);
            if (!report.ValidationPassed)
                throw new DffOptFailure("validation failed: " + string.Join("; ", report.Validation.Where(c => !c.Passed).Select(c => c.Name + ": " + c.Detail)));

            if (output.Length >= input.Length)
            {
                report.Status = "Unchanged";
                report.Reason = "no saving possible with these settings";
                report.SizeAfter = input.Length;
                return null;
            }
            report.Status = "Optimized";
            return output;
        }

        private static void Count(DffDocument doc, out int geos, out int tris, out int verts, out int mats)
        {
            geos = doc.Geometries.Count; tris = 0; verts = 0; mats = 0;
            foreach (var g in doc.Geometries)
            {
                if (g.Editable) { tris += g.Triangles.Count; verts += g.VertexCount; mats += g.Materials.Count; }
                else
                {
                    var st = g.Source.Find(ChunkIds.Struct);
                    if (st != null && st.Data.Length >= 12) { tris += BitConverter.ToInt32(st.Data, 4); verts += BitConverter.ToInt32(st.Data, 8); }
                    mats += g.Materials.Count;
                }
            }
        }

        private static int UnusedVertexCount(EditableGeometry g)
        {
            var used = new bool[g.VertexCount];
            foreach (var t in g.Triangles) { used[t.A] = true; used[t.B] = true; used[t.C] = true; }
            return used.Count(u => !u);
        }

        private static int DropEmptyGeometries(DffDocument doc, List<int> originalOf, List<string> warnings)
        {
            var referenced = new HashSet<int>();
            foreach (var a in doc.Atomics) referenced.Add(DffDocument.AtomicIndices(a).Geometry);
            var drop = new HashSet<int>();
            for (int gi = 0; gi < doc.Geometries.Count; gi++)
            {
                var g = doc.Geometries[gi];
                if (!referenced.Contains(gi) || (g.Editable && g.Triangles.Count == 0)) drop.Add(gi);
            }
            if (drop.Count == 0) return 0;
            if (drop.Count == doc.Geometries.Count) { warnings.Add("Every geometry is empty; none was dropped."); return 0; }
            var newIndex = new int[doc.Geometries.Count];
            int k = 0;
            for (int gi = 0; gi < doc.Geometries.Count; gi++) newIndex[gi] = drop.Contains(gi) ? -1 : k++;
            doc.Atomics.RemoveAll(a => drop.Contains(DffDocument.AtomicIndices(a).Geometry));
            foreach (var a in doc.Atomics) DffDocument.SetAtomicGeometry(a, newIndex[DffDocument.AtomicIndices(a).Geometry]);
            for (int gi = doc.Geometries.Count - 1; gi >= 0; gi--)
                if (drop.Contains(gi)) { doc.Geometries.RemoveAt(gi); originalOf.RemoveAt(gi); }
            return drop.Count;
        }

        private static List<string> FramesOf(DffDocument doc, int gi)
        {
            var l = new List<string>();
            foreach (var a in doc.Atomics)
            {
                var (fi, g) = DffDocument.AtomicIndices(a);
                if (g == gi) l.Add(doc.Frames[fi].Name);
            }
            return l;
        }

        private static bool IsProtected(DffDocument doc, int gi, DffOptProfile p) =>
            FramesOf(doc, gi).Any(f => p.ProtectFrames.Any(pat => DffOptProfile.MatchesPattern(f, pat)));

        private static bool HasDayNightPipeline(DffDocument doc, int gi)
        {
            foreach (var a in doc.Atomics)
            {
                if (DffDocument.AtomicIndices(a).Geometry != gi) continue;
                var ext = a.Find(ChunkIds.Extension);
                if (ext == null) continue;
                var data = ext.GetPayload();
                foreach (var e in RwChunk.ParseList(data, 0, data.Length, out _, allowTrailingPadding: false))
                    if (e.Type == 0x253F2F3) return true;
            }
            return false;
        }

        private static string Trim(DffDocument doc, List<int> originalOf, DffOptProfile p, DffModelKind kind, DffOptContext ctx, Action<int> changed, List<string> warnings)
        {
            int night = 0, prelit = 0, uv = 0, normals = 0;
            for (int gi = 0; gi < doc.Geometries.Count; gi++)
            {
                var g = doc.Geometries[gi];
                if (!g.Editable) continue;
                int oi = originalOf[gi];
                var facts = g.Materials.Select(GeometryOps.ReadMaterial).ToList();

                if (g.Night != null && p.NightColors != NightColorTrim.Never)
                {
                    bool same = g.Prelit != null && g.Night.AsSpan().SequenceEqual(g.Prelit);
                    if (p.NightColors == NightColorTrim.Always || same)
                    {
                        if (HasDayNightPipeline(doc, gi)) warnings.Add($"Geometry {gi}: night colours kept (its atomic selects the day/night pipeline).");
                        else
                        {
                            g.Night = null;
                            g.Extensions.RemoveAll(e => e.Type == ChunkIds.ExtraVertColour);
                            ctx.DroppedNight[oi] = true;
                            if (!same) ctx.Lossy[oi] = true;
                            changed(gi); night++;
                        }
                    }
                }
                if (g.Prelit != null && g.Night == null && p.Prelit != PrelitTrim.Never)
                {
                    bool white = g.Prelit.All(c => c == 0xFFFFFFFF);
                    if (p.Prelit == PrelitTrim.Always || white)
                    {
                        g.Prelit = null; ctx.DroppedPrelit[oi] = true; ctx.Lossy[oi] = true; changed(gi); prelit++;
                    }
                }
                if (p.DropUnusedUvSets && g.UvSets.Count > 1 && !facts.Any(f => f.NeedsSecondUvSet))
                {
                    g.UvSets.RemoveRange(1, g.UvSets.Count - 1);
                    ctx.KeptUvSets[oi] = 1; changed(gi); uv++;
                }
                if (g.Normals != null && !g.IsSkinned && p.Normals != NormalTrim.Never && kind != DffModelKind.Vehicle && kind != DffModelKind.Ped)
                {
                    bool prelitOnly = g.Prelit != null && !facts.Any(f => f.NeedsNormals);
                    if (p.Normals == NormalTrim.Always || prelitOnly)
                    {
                        g.Normals = null; ctx.DroppedNormals[oi] = true; ctx.Lossy[oi] = true; changed(gi); normals++;
                    }
                }
            }
            var parts = new List<string>();
            if (night > 0) parts.Add($"night colours dropped on {night} geometries");
            if (prelit > 0) parts.Add($"prelit colours dropped on {prelit}");
            if (uv > 0) parts.Add($"unused UV sets dropped on {uv}");
            if (normals > 0) parts.Add($"normals dropped on {normals}");
            return parts.Count > 0 ? string.Join(", ", parts)
                : $"nothing trimmed (night: {p.NightColors}, prelit: {p.Prelit}, extra UV sets: {(p.DropUnusedUvSets ? "when unused" : "kept")}, normals: {p.Normals})";
        }

        // ------------------------------------------------------------------ simplification

        private sealed class Snapshot
        {
            public Vector3[] Pos; public Vector3[] Nrm; public uint[] Prelit; public uint[] Night; public List<Vector2[]> Uv;
            public List<OptTriangle> Tris; public uint[] SkinIdx; public byte[] SkinW;
            public static Snapshot Of(EditableGeometry g) => new Snapshot
            {
                Pos = g.Positions, Nrm = g.Normals, Prelit = g.Prelit, Night = g.Night, Uv = new List<Vector2[]>(g.UvSets),
                Tris = new List<OptTriangle>(g.Triangles), SkinIdx = g.Skin?.BoneIndices, SkinW = g.Skin?.Weights
            };
            public void Restore(EditableGeometry g)
            {
                g.Positions = Pos; g.Normals = Nrm; g.Prelit = Prelit; g.Night = Night; g.UvSets = new List<Vector2[]>(Uv);
                g.Triangles = new List<OptTriangle>(Tris);
                if (g.Skin != null) { g.Skin.BoneIndices = SkinIdx; g.Skin.Weights = SkinW; }
            }
        }

        private static RgbaColor Col(uint c) => new RgbaColor((byte)c, (byte)(c >> 8), (byte)(c >> 16), (byte)(c >> 24));
        private static uint Pack(RgbaColor c) => (uint)(c.R | c.G << 8 | c.B << 16 | c.A << 24);

        private static string Simplify(DffDocument doc, List<int> originalOf, DffOptProfile p, DffModelKind kind, DffOptContext ctx, Action<int> changed, DffOptFileReport report)
        {
            var eligible = new List<int>();
            var reasons = new SortedDictionary<string, int>();
            void Skip(string why) => reasons[why] = reasons.TryGetValue(why, out int n) ? n + 1 : 1;
            int fixedTris = 0;
            for (int gi = 0; gi < doc.Geometries.Count; gi++)
            {
                var g = doc.Geometries[gi];
                var frames = FramesOf(doc, gi);
                string why = null;
                if (!g.Editable) why = "not editable";
                else if (frames.Count == 0) why = "no atomic";
                else if (g.IsSkinned && !p.AllowLossyOnSkinned) why = "skinned";
                else if (IsProtected(doc, gi, p)) why = "protected frame";
                else if (p.SimplifyFrames.Count > 0 && !frames.Any(f => p.SimplifyFrames.Any(pat => DffOptProfile.MatchesPattern(f, pat)))) why = "frame not in SimplifyFrames";
                else if (g.Triangles.Count < p.MinTrianglesToSimplify) why = $"under {p.MinTrianglesToSimplify} triangles";
                else if (g.UvSets.Count > 2) why = "more than 2 UV sets";
                if (why != null) { Skip(why); if (g.Editable) fixedTris += g.Triangles.Count; continue; }
                eligible.Add(gi);
            }
            if (eligible.Count == 0) return "nothing to simplify (" + string.Join(", ", reasons.Select(kv => $"{kv.Value} {kv.Key}")) + ")";

            int eligibleTris = eligible.Sum(gi => doc.Geometries[gi].Triangles.Count);
            double ratio = p.SimplifyRatio;
            if (p.SimplifyTargetTriangles > 0)
            {
                int want = p.SimplifyTargetTriangles - fixedTris;
                if (want <= 0) report.Warnings.Add($"Target {p.SimplifyTargetTriangles} triangles is below the {fixedTris} triangles that may not be simplified.");
                ratio = Math.Clamp((double)Math.Max(0, want) / Math.Max(1, eligibleTris), 0.05, 1.0);
            }

            int before = 0, after = 0, reverted = 0, backedOff = 0, simplified = 0;
            bool lockLights = p.ProtectLightMaterials && kind == DffModelKind.Vehicle;
            foreach (int gi in eligible)
            {
                var g = doc.Geometries[gi];
                string label = $"Geometry {gi} ({string.Join("/", FramesOf(doc, gi))})";
                var snap = Snapshot.Of(g);
                var facts = g.Materials.Select(GeometryOps.ReadMaterial).ToList();
                var locked = facts.Select(f => lockLights && LightMarkers.Any(m => m.R == f.R && m.G == f.G && m.B == f.B)).ToArray();
                var ta = SurfaceDistance.Triangles(snap.Pos, snap.Tris);
                var bvhA = new ClosestPointBvh(ta);
                float diag = Math.Max(1e-6f, SurfaceDistance.Diagonal(snap.Pos));

                // The requested ratio first; when that moves the surface more than the limit, a short binary search between
                // it and 1 finds the strongest ratio that stays within the limit; with none, the geometry is kept as it was.
                // One part that cannot take the full preset must not stop the rest of the model from being simplified.
                Snapshot best = null;
                float bestDev = 0;
                double lo = ratio, hi = 1.0, r = ratio;
                string lastProblem = null;
                for (int attempt = 0; attempt < 5; attempt++)
                {
                    if (attempt > 0)
                    {
                        if (attempt == 1 && best != null) break; // the requested ratio passed
                        r = (lo + hi) / 2;
                    }
                    int target = (int)Math.Ceiling(snap.Tris.Count * r);
                    if (target >= snap.Tris.Count) break;
                    snap.Restore(g);
                    var mesh = ToMesh(g);
                    var opts = new DecimationOptions
                    {
                        TargetTriangles = target,
                        IsMaterialLocked = m => m < locked.Length && locked[m],
                        MaterialMinKeep = _ => 0.05,
                        RecomputeNormals = g.Normals != null
                    };
                    var dec = QemDecimator.Decimate(mesh, opts, out _);
                    if (ReferenceEquals(dec, mesh) || dec.Triangles.Count >= snap.Tris.Count) break;
                    FromMesh(g, dec, snap);
                    // keep every material: a material that vanished would drop its texture from the model
                    var matsBefore = new HashSet<int>(snap.Tris.Select(t => t.Mat));
                    var matsAfter = new HashSet<int>(g.Triangles.Select(t => t.Mat));
                    GeometryOps.RemoveDegenerate(g);
                    bool ok = matsBefore.SetEquals(new HashSet<int>(g.Triangles.Select(t => t.Mat))) && matsBefore.SetEquals(matsAfter);
                    float dev = 0;
                    if (!ok) lastProblem = "simplification would remove a material entirely";
                    else
                    {
                        GeometryOps.Weld(g, null);
                        GeometryOps.CompactVertices(g);
                        // surface deviation, both ways
                        var tb = SurfaceDistance.Triangles(g.Positions, g.Triangles);
                        dev = Math.Max(SurfaceDistance.OneSided(ta, new ClosestPointBvh(tb)), SurfaceDistance.OneSided(tb, bvhA));
                        // 90% of the limit: the validator measures again against the untouched input (other samples,
                        // before cleanup), and a result right at the limit can land just over it there
                        ok = dev / diag <= p.MaxDeviationRatio * 0.9;
                        if (!ok) lastProblem = $"the surface would move {dev * 1000:0.#} mm = {100 * dev / diag:0.##}% of its size (limit {100 * p.MaxDeviationRatio:0.##}%)";
                    }
                    if (ok) { best = Snapshot.Of(g); bestDev = dev; hi = r; }
                    else lo = r;
                }
                if (best == null)
                {
                    snap.Restore(g);
                    if (lastProblem != null)
                    {
                        reverted++;
                        report.Warnings.Add($"{label}: kept unsimplified; {lastProblem}.");
                    }
                    continue;
                }
                best.Restore(g);
                if (bestDev > ctx.MaxDeviation) ctx.MaxDeviation = bestDev;
                if (bestDev / diag > ctx.MaxDeviationRatio) ctx.MaxDeviationRatio = bestDev / diag;
                if (hi > ratio)
                {
                    backedOff++;
                    report.Warnings.Add($"{label}: simplified to {100.0 * g.Triangles.Count / snap.Tris.Count:0}% instead of {100 * ratio:0}% to stay within the deviation limit.");
                }
                ctx.Lossy[originalOf[gi]] = true;
                ctx.Simplified[originalOf[gi]] = true;
                changed(gi);
                simplified++;
                before += snap.Tris.Count;
                after += g.Triangles.Count;
            }
            if (p.SimplifyTargetTriangles > 0)
            {
                int total = doc.Geometries.Where(x => x.Editable).Sum(x => x.Triangles.Count);
                if (total > p.SimplifyTargetTriangles)
                    report.Warnings.Add($"Target {p.SimplifyTargetTriangles} triangles not reached: {total} remain ({fixedTris} in parts that are not simplified, the rest held back by the deviation limit).");
            }
            string skipped = reasons.Count > 0 ? "; not simplified: " + string.Join(", ", reasons.Select(kv => $"{kv.Value} {kv.Key}")) : "";
            return $"{before} -> {after} triangles on {simplified} geometries (ratio {ratio:0.##}, max deviation {ctx.MaxDeviation * 1000:0.#} mm){skipped}"
                + (backedOff > 0 ? $"; {backedOff} simplified less to stay within the deviation limit" : "")
                + (reverted > 0 ? $"; {reverted} kept unsimplified (over the deviation limit or would lose a material)" : "");
        }

        private static MeshData ToMesh(EditableGeometry g)
        {
            var m = new MeshData { HasNormals = g.Normals != null, HasVertexColors = g.Prelit != null, HasNightVertexColors = g.Night != null, HasTexCoords = g.UvSets.Count > 0 };
            for (int i = 0; i < g.VertexCount; i++)
                m.Vertices.Add(new MeshVertex
                {
                    Position = g.Positions[i],
                    Normal = g.Normals != null ? g.Normals[i] : Vector3.Zero,
                    Uv = g.UvSets.Count > 0 ? g.UvSets[0][i] : Vector2.Zero,
                    Uv2 = g.UvSets.Count > 1 ? g.UvSets[1][i] : Vector2.Zero,
                    Color = g.Prelit != null ? Col(g.Prelit[i]) : RgbaColor.White,
                    NightColor = g.Night != null ? Col(g.Night[i]) : RgbaColor.White
                });
            foreach (var t in g.Triangles) m.Triangles.Add(new MeshTriangle(t.A, t.B, t.C, t.Mat));
            for (int i = 0; i < g.Materials.Count; i++) m.Materials.Add(new MeshMaterial { Name = "m" + i });
            return m;
        }

        private static void FromMesh(EditableGeometry g, MeshData m, Snapshot src)
        {
            int n = m.Vertices.Count;
            var pos = new Vector3[n];
            var nrm = g.Normals != null ? new Vector3[n] : null;
            var pre = g.Prelit != null ? new uint[n] : null;
            var ngt = g.Night != null ? new uint[n] : null;
            var uvs = g.UvSets.Select(_ => new Vector2[n]).ToList();
            for (int i = 0; i < n; i++)
            {
                var v = m.Vertices[i];
                pos[i] = v.Position;
                if (nrm != null) nrm[i] = v.Normal;
                if (pre != null) pre[i] = Pack(v.Color);
                if (ngt != null) ngt[i] = Pack(v.NightColor);
                if (uvs.Count > 0) uvs[0][i] = v.Uv;
                if (uvs.Count > 1) uvs[1][i] = v.Uv2;
            }
            if (g.Skin != null)
            {
                // forced on a skinned model: each new vertex takes the bone data of the nearest source vertex
                var idx = new uint[n];
                var w = new byte[n * 16];
                for (int i = 0; i < n; i++)
                {
                    int best = 0; float bd = float.MaxValue;
                    for (int j = 0; j < src.Pos.Length; j++)
                    {
                        float d = (src.Pos[j] - pos[i]).LengthSquared();
                        if (d < bd) { bd = d; best = j; if (d == 0) break; }
                    }
                    idx[i] = src.SkinIdx[best];
                    Buffer.BlockCopy(src.SkinW, best * 16, w, i * 16, 16);
                }
                g.Skin.BoneIndices = idx;
                g.Skin.Weights = w;
            }
            g.Positions = pos; g.Normals = nrm; g.Prelit = pre; g.Night = ngt; g.UvSets = uvs;
            g.Triangles = m.Triangles.Select(t => new OptTriangle(t.A, t.B, t.C, t.MaterialIndex)).ToList();
        }

        // ------------------------------------------------------------------ index order

        private static string Reindex(DffDocument doc, List<int> originalOf, DffOptProfile p, DffModelKind kind, DffOptContext ctx)
        {
            int strips = 0, lists = 0, reverted = 0;
            double acmrBefore = 0, acmrAfter = 0; int acmrN = 0;
            for (int gi = 0; gi < doc.Geometries.Count; gi++)
            {
                var g = doc.Geometries[gi];
                if (!g.Editable) continue;
                bool content = ctx.ContentChanged[originalOf[gi]];
                if (!p.OptimizeIndices && !g.Modified) continue;
                bool allowStrips;
                switch (p.Primitives)
                {
                    case PrimitiveMode.List: allowStrips = false; break;
                    case PrimitiveMode.Strip: allowStrips = true; break;
                    case PrimitiveMode.Keep: allowStrips = g.SourceBinMeshType == 1; break;
                    default: allowStrips = !(kind == DffModelKind.Ped || g.IsSkinned); break;
                }
                if (!p.OptimizeIndices) allowStrips = g.SourceBinMeshType == 1;
                var flatBefore = g.Triangles.SelectMany(t => new[] { t.A, t.B, t.C }).ToList();
                if (p.OptimizeIndices)
                {
                    GeometryOps.OptimizeTriangleOrder(g);
                    GeometryOps.CompactVertices(g);
                }
                GeometryOps.BuildBinMesh(g, allowStrips, out bool usedStrip);
                var wasModified = g.Modified;
                g.Modified = true;
                // A geometry that only had lossless edits (welds, duplicate triangles, reorder) is kept re-encoded only
                // when that makes it smaller; otherwise the original bytes are written. Trimmed, hidden-face or
                // simplified geometries always keep their edits.
                int oi = originalOf[gi];
                bool losslessOnly = !ctx.Lossy[oi] && !ctx.HiddenRemoved[oi] && !ctx.DroppedNight[oi] && !ctx.DroppedPrelit[oi]
                    && !ctx.DroppedNormals[oi] && ctx.KeptUvSets[oi] < 0;
                if ((!content || losslessOnly) && DffDocument.EncodeGeometry(g).TotalSize >= g.Source.TotalSize)
                {
                    g.Modified = false;
                    if (content) { doc.Geometries[gi] = DffDocument.DecodeGeometry(g.Source); ctx.ContentChanged[oi] = false; }
                    reverted++;
                    continue;
                }
                if (usedStrip) strips++; else lists++;
                if (g.Triangles.Count > 0)
                {
                    acmrBefore += GeometryOps.Acmr(flatBefore, false);
                    acmrAfter += GeometryOps.Acmr(g.Triangles.SelectMany(t => new[] { t.A, t.B, t.C }).ToList(), false);
                    acmrN++;
                }
            }
            string acmr = acmrN > 0 ? $", vertex cache misses per triangle {acmrBefore / acmrN:0.00} -> {acmrAfter / acmrN:0.00}" : "";
            return $"{strips} geometries as triangle strips, {lists} as lists{acmr}" + (reverted > 0 ? $"; {reverted} kept byte-for-byte as they were (re-encoding them was not smaller, so their lossless edits were dropped)" : "");
        }

        // ------------------------------------------------------------------ texture hints

        private static void TextureHints(DffDocument doc, DffOptRequest req, DffOptProfile p, DffOptFileReport report)
        {
            report.Txd = req.TxdName;
            var used = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var g in doc.Geometries)
                foreach (var m in g.Materials.Distinct())
                {
                    var t = GeometryOps.ReadMaterial(m).Texture;
                    if (!string.IsNullOrEmpty(t)) used.Add(t);
                }
            var byName = req.Txd.Textures.GroupBy(t => t.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(gr => gr.Key, gr => gr.First(), StringComparer.OrdinalIgnoreCase);
            foreach (var name in used)
            {
                if (!byName.TryGetValue(name, out var e)) { report.TextureHints.Add(new DffOptTextureHint { Texture = name, Issue = $"not in {req.TxdName} (it may come from another TXD)" }); continue; }
                if (e.Width > p.MaxTextureSize || e.Height > p.MaxTextureSize)
                    report.TextureHints.Add(new DffOptTextureHint { Texture = name, Issue = $"{e.Width}x{e.Height} is above {p.MaxTextureSize}; `txdopt --max-size {p.MaxTextureSize}` would shrink it ({e.Bytes / 1024} KB now)" });
                if (e.Decodable && !e.Compressed)
                    report.TextureHints.Add(new DffOptTextureHint { Texture = name, Issue = $"uncompressed {e.FormatName} ({e.Bytes / 1024} KB); DXT would be 4-8 times smaller" });
            }
            int unused = byName.Keys.Count(k => !used.Contains(k));
            if (unused > 0)
                report.TextureHints.Add(new DffOptTextureHint { Texture = "*", Issue = $"{unused} texture(s) in {req.TxdName} are not used by this model (the TXD may be shared with other models)" });
        }
    }

    /// <summary>What the optimizer did to each input geometry (by input index), for validation.</summary>
    public sealed class DffOptContext
    {
        public DffOptContext(int n)
        {
            ContentChanged = new bool[n]; Lossy = new bool[n]; Simplified = new bool[n]; HiddenRemoved = new bool[n];
            DroppedNight = new bool[n]; DroppedPrelit = new bool[n]; DroppedNormals = new bool[n]; KeptUvSets = new int[n];
            for (int i = 0; i < n; i++) KeptUvSets[i] = -1;
        }
        public bool[] ContentChanged, Lossy, Simplified, HiddenRemoved, DroppedNight, DroppedPrelit, DroppedNormals;
        public int[] KeptUvSets;
        public List<int> OriginalOf;
        public float MaxDeviation, MaxDeviationRatio;
    }
}
