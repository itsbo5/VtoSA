using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json;
using GTA5toMTA.Core.Config;
using GTA5toMTA.Core.RenderWare;
using GTA5toMTA.Core.Reporting;

namespace GTA5toMTA.Core.Pipeline
{
    /// <summary>One placement of an instanced (not merged) model, in MTA world space.</summary>
    public sealed class MtaInstance
    {
        public Vector3 Position { get; set; }
        /// <summary>Rotation about Z in degrees (createObject rz). Instanced placements are yaw-only.</summary>
        public float RotZ { get; set; }
    }

    /// <summary>Part 8.8: spatial clustering of merged YMAPs (presets, instanced props, cluster report, checks).</summary>
    public static partial class YmapMapMerger
    {
        internal sealed class InstanceGroup
        {
            public CachedArchetype Archetype { get; set; }
            public string Name { get; set; }
            public string Reason { get; set; }
            public List<PlacedEntity> Placements { get; } = new List<PlacedEntity>();
        }

        /// <summary>Cluster row of the cluster report.</summary>
        internal sealed class ClusterRow
        {
            public string Name { get; set; }
            public string Kind { get; set; }
            public int Entities { get; set; }
            public int Placements { get; set; }
            public int Vertices { get; set; }
            public int Triangles { get; set; }
            public int GeometryParts { get; set; }
            public float Radius { get; set; }
            public float[] Pivot { get; set; }
            public float HdDistance { get; set; }
            public float LodDistance { get; set; }
            public bool HasLod { get; set; }
            public int ColFaces { get; set; }
            public int ColBoxes { get; set; }
            public int Textures { get; set; }
            public double TxdMB { get; set; }
            public int Materials { get; set; }
            public string Reason { get; set; }
            public string VertexCheck { get; set; }
            public List<string> Problems { get; set; } = new List<string>();
        }

        private const float YawOnlyCos = 0.99996f; // cos(0.5 deg): tilt below this counts as yaw-only

        /// <summary>
        /// Yaw (degrees about +Z) of an unscaled, upright placement. False when the placement is tilted or scaled:
        /// createObject cannot reproduce non-uniform scale, and only yaw is placed (other angles stay merged).
        /// </summary>
        internal static bool TryYawOnly(ParsedYmapEntity ent, out float yawDeg)
        {
            yawDeg = 0f;
            var s = ent.Scale;
            if (Math.Abs(s.X - 1f) > 0.01f || Math.Abs(s.Y - 1f) > 0.01f || Math.Abs(s.Z - 1f) > 0.01f) return false;
            var q = Quaternion.Normalize(ent.Orientation);
            var up = Vector3.Transform(Vector3.UnitZ, q);
            if (up.Z < YawOnlyCos) return false;
            // the same quaternion -> matrix path the merge uses for vertices (Matrix4x4.CreateFromQuaternion)
            var x = Vector3.Transform(Vector3.UnitX, Matrix4x4.CreateFromQuaternion(q));
            yawDeg = (float)(Math.Atan2(x.Y, x.X) * 180.0 / Math.PI);
            return true;
        }

        internal static string SeparatePatternOf(string archetypeName, ConversionConfig config)
        {
            if (string.IsNullOrEmpty(archetypeName) || config.SeparateModelPatterns == null) return null;
            foreach (var p in config.SeparateModelPatterns)
                if (!string.IsNullOrWhiteSpace(p) && archetypeName.IndexOf(p.Trim(), StringComparison.OrdinalIgnoreCase) >= 0) return p.Trim();
            return null;
        }

        /// <summary>
        /// Takes doors/gates/movables and repeated props out of the merge (one model, many placements). Returns the
        /// placements that stay merged. Placements that cannot be instanced (tilted, scaled, split, too big) stay merged.
        /// </summary>
        internal static List<PlacedEntity> ExtractInstances(List<PlacedEntity> placed, ConversionConfig config, List<InstanceGroup> groups, List<string> logs)
        {
            if (!config.InstanceRepeatedProps || placed.Count < 2) return placed;
            var byArch = placed.Where(p => p?.Archetype?.RawMesh != null).GroupBy(p => p.Archetype);
            var take = new HashSet<PlacedEntity>();
            int keptTilted = 0;
            foreach (var g in byArch)
            {
                var arch = g.Key;
                if (arch.PieceCount > 1 || arch.RawMesh.Triangles.Count == 0 || arch.RawMesh.Triangles.Count > SafeMtaObjectMaxTris ||
                    arch.RawMesh.Vertices.Count > SafeMtaObjectMaxVerts) continue;
                string name = g.First().Entity.ArchetypeName ?? arch.RawMesh.Name ?? "prop";
                string pattern = SeparatePatternOf(name, config);
                var yawOk = g.Where(p => TryYawOnly(p.Entity, out _)).ToList();
                keptTilted += g.Count() - yawOk.Count;
                string reason = pattern != null ? $"separate model (name contains '{pattern}')"
                    : yawOk.Count >= Math.Max(2, config.InstanceMinRepeats) ? $"repeated prop ({yawOk.Count} placements)" : null;
                if (reason == null || yawOk.Count == 0) continue;
                var grp = new InstanceGroup { Archetype = arch, Name = name, Reason = reason };
                grp.Placements.AddRange(yawOk);
                groups.Add(grp);
                foreach (var p in yawOk) take.Add(p);
            }
            if (take.Count == 0) return placed;
            var rest = placed.Where(p => !take.Contains(p)).ToList();
            if (rest.Count == 0)
            {
                groups.Clear();
                logs.Add("Instancing: every placement would be instanced; keeping them merged instead.");
                return placed;
            }
            logs.Add($"Instancing: {groups.Count} model(s) kept out of the merge as separate objects ({take.Count} placement(s)): " +
                     string.Join(", ", groups.Take(8).Select(g => $"{g.Name} x{g.Placements.Count}")) + (groups.Count > 8 ? ", ..." : "") + "." +
                     (keptTilted > 0 ? $" {keptTilted} tilted/scaled placement(s) of those models stay merged (createObject places yaw only)." : ""));
            return rest;
        }

        /// <summary>Cluster count from the preset (Auto picks small/medium/large from triangles and size).</summary>
        internal static int ChooseClusterCount(List<PlacedEntity> placed, ConversionConfig config,
            Dictionary<PlacedEntity, (Vector3 Min, Vector3 Max)> cache, out string log)
        {
            long tris = placed.Sum(p => (long)(p.Archetype?.RawMesh?.Triangles.Count ?? 0));
            float radius = GeometryRadius(placed, cache) * config.ScaleFactor;
            long perCluster = SafeMtaObjectMaxTris * 3 / 4;
            float rMax = config.MaxChunkRadius > 0 ? config.MaxChunkRadius : 100f;
            var preset = config.ClusterPreset;
            int n;
            if (preset == YmapClusterPreset.Manual)
            {
                n = config.YmapMergeTargetChunks;
                log = $"Clusters: manual, {n} requested ({tris} triangles, radius {radius:0.#} m).";
            }
            else
            {
                bool auto = preset == YmapClusterPreset.Auto;
                if (auto)
                    preset = tris <= perCluster && radius <= rMax ? YmapClusterPreset.Small
                        : tris <= 3 * perCluster && radius <= 2 * rMax ? YmapClusterPreset.Medium
                        : YmapClusterPreset.Large;
                int byTris = (int)Math.Ceiling(tris / (double)perCluster);
                int byArea = (int)Math.Ceiling(Math.Pow(radius / rMax, 2));
                n = preset == YmapClusterPreset.Small ? 1
                    : preset == YmapClusterPreset.Medium ? Math.Clamp(byTris, 2, 3)
                    : Math.Clamp(Math.Max(byTris, byArea), 2, 32);
                log = $"Clusters: preset {(auto ? "auto -> " : "")}{preset.ToString().ToLowerInvariant()}, {n} requested ({tris} triangles, radius {radius:0.#} m, " +
                      $"limits {SafeMtaObjectMaxVerts} vertices / {SafeMtaObjectMaxTris} triangles / radius {rMax:0} m per cluster).";
            }
            return Math.Max(1, Math.Min(n, placed.Count));
        }

        /// <summary>
        /// Compares sampled source vertices (entity transform applied, output units) with the written DFF.
        /// <paramref name="toOutput"/> maps a GTA V world vertex to the DFF's model space.
        /// </summary>
        internal static (int Checked, int Matched, float MaxError) VerifySampledVertices(
            IEnumerable<PlacedEntity> entities, Func<PlacedEntity, Vector3, Vector3> toOutput, string dffPath, int samples = 64)
        {
            if (string.IsNullOrEmpty(dffPath) || !File.Exists(dffPath)) return (0, 0, 0f);
            var dff = DffReader.ReadAndValidate(dffPath);
            const float cell = 0.05f;
            var grid = new Dictionary<(int, int, int), List<Vector3>>();
            (int, int, int) Key(Vector3 p) => ((int)Math.Floor(p.X / cell), (int)Math.Floor(p.Y / cell), (int)Math.Floor(p.Z / cell));
            foreach (var g in dff.Geometries)
                foreach (var v in g.Vertices)
                {
                    var k = Key(v.Position);
                    if (!grid.TryGetValue(k, out var l)) grid[k] = l = new List<Vector3>();
                    l.Add(v.Position);
                }
            var list = entities.ToList();
            long total = list.Sum(p => (long)(p.Archetype?.RawMesh?.Vertices.Count ?? 0));
            if (total == 0) return (0, 0, 0f);
            long step = Math.Max(1, total / samples);
            int chk = 0, ok = 0; float maxErr = 0f; long idx = 0;
            foreach (var p in list)
            {
                var verts = p.Archetype?.RawMesh?.Vertices;
                if (verts == null) continue;
                var ent = p.Entity;
                var world = Matrix4x4.CreateScale(ent.Scale) * Matrix4x4.CreateFromQuaternion(ent.Orientation) * Matrix4x4.CreateTranslation(ent.Position);
                for (int i = 0; i < verts.Count; i++, idx++)
                {
                    if (idx % step != 0) continue;
                    var expect = toOutput(p, Vector3.Transform(verts[i].Position, world));
                    var k = Key(expect);
                    float best = float.MaxValue;
                    for (int dx = -1; dx <= 1; dx++)
                        for (int dy = -1; dy <= 1; dy++)
                            for (int dz = -1; dz <= 1; dz++)
                                if (grid.TryGetValue((k.Item1 + dx, k.Item2 + dy, k.Item3 + dz), out var cellList))
                                    foreach (var q in cellList) best = Math.Min(best, (q - expect).Length());
                    chk++;
                    if (best <= 0.02f) ok++;
                    if (best < float.MaxValue) maxErr = Math.Max(maxErr, best);
                    else maxErr = float.PositiveInfinity;
                }
            }
            return (chk, ok, maxErr);
        }

        /// <summary>Runs <see cref="VerifySampledVertices"/> and logs/warns on the report; returns the report text.</summary>
        internal static string VertexCheckText(AssetReport rep, IEnumerable<PlacedEntity> entities, Func<PlacedEntity, Vector3, Vector3> toOutput,
            string dffPath, ConversionConfig config, bool instanced = false)
        {
            // an instanced DFF holds one copy of the model, a merged one every placement
            long srcTris = instanced
                ? entities.First().Archetype?.RawMesh?.Triangles.Count ?? 0
                : entities.Sum(p => (long)(p.Archetype?.RawMesh?.Triangles.Count ?? 0));
            if (config.PolyBudget > 0 || (rep.PolyCount > 0 && rep.PolyCount < srcTris * 0.98))
            {
                rep.Logs.Add("Vertex check: skipped (the mesh was decimated, source vertices moved).");
                return "skipped (decimated)";
            }
            var (chk, ok, maxErr) = VerifySampledVertices(entities, toOutput, dffPath);
            if (chk == 0) return "-";
            string text = $"{ok}/{chk} sampled vertices in place" + (float.IsInfinity(maxErr) ? "" : $" (max error {maxErr * 100:0.##} cm)");
            rep.Logs.Add("Vertex check: " + text + ".");
            if (ok < chk) rep.Warnings.Add($"Vertex check '{rep.AssetName}': {chk - ok} of {chk} sampled source vertices are not at their world position in the DFF.");
            return text;
        }

        internal static ClusterRow RowFrom(AssetReport r, string kind, int entities, int placements, string reason)
        {
            var row = new ClusterRow
            {
                Name = r.AssetName,
                Kind = kind,
                Entities = entities,
                Placements = placements,
                Vertices = r.VertexCount,
                Triangles = r.PolyCount,
                GeometryParts = r.GeometryPartCount,
                Radius = r.Streaming?.BoundingRadius ?? 0f,
                Pivot = r.PlacementOffset,
                HdDistance = r.Streaming?.DrawDistance ?? 0f,
                LodDistance = r.Streaming?.LodDrawDistance ?? 0f,
                HasLod = !string.IsNullOrEmpty(r.LodDffPath),
                Textures = r.TextureCount,
                TxdMB = !string.IsNullOrEmpty(r.TxdPath) && File.Exists(r.TxdPath) ? new FileInfo(r.TxdPath).Length / (1024.0 * 1024.0) : 0,
                Reason = reason
            };
            if (!string.IsNullOrEmpty(r.ColPath) && File.Exists(r.ColPath))
            {
                try
                {
                    var col = Col3Reader.ReadAndValidate(r.ColPath);
                    row.ColFaces = col.FaceCount;
                    row.ColBoxes = col.BoxCount;
                }
                catch (Exception ex) { row.Problems.Add("COL unreadable: " + ex.Message); }
            }
            return row;
        }

        internal static void CheckClusterLimits(ClusterRow row, ConversionConfig config)
        {
            // the hard limit is per RW geometry (u16 indices); the splitter keeps every part under it
            if (row.Vertices > 65535L * Math.Max(1, row.GeometryParts)) row.Problems.Add($"{row.Vertices} vertices in {Math.Max(1, row.GeometryParts)} geometry part(s): above 65535 per part");
            if (row.Triangles > SafeMtaObjectMaxTris) row.Problems.Add($"{row.Triangles} triangles (safe limit {SafeMtaObjectMaxTris})");
            if (config.MaxChunkRadius > 0 && row.Radius > config.MaxChunkRadius * 1.05f) row.Problems.Add($"radius {row.Radius:0.#} m above MaxChunkRadius {config.MaxChunkRadius:0}");
            if (config.MaxClusterTextureMB > 0 && row.TxdMB > config.MaxClusterTextureMB) row.Problems.Add($"TXD {row.TxdMB:0.#} MB above {config.MaxClusterTextureMB:0.#} MB");
            if (row.HdDistance > 0 && row.Radius >= row.HdDistance) row.Problems.Add($"radius {row.Radius:0.#} m not below draw distance {row.HdDistance:0}");
        }

        internal static void WriteClusterReport(string reportDir, string baseName, string presetLog, List<ClusterRow> rows, List<string> notes)
        {
            Directory.CreateDirectory(reportDir);
            var sb = new StringBuilder();
            sb.AppendLine($"Cluster report: {baseName}");
            sb.AppendLine(presetLog);
            foreach (var n in notes) sb.AppendLine(n);
            sb.AppendLine();
            sb.AppendLine($"{"name",-40} {"kind",-9} {"ent",5} {"place",5} {"verts",7} {"tris",7} {"radius",7} {"hd",5} {"lod",5} {"col f/b",9} {"tex",4} {"txd MB",7}  check");
            foreach (var r in rows)
            {
                sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "{0,-40} {1,-9} {2,5} {3,5} {4,7} {5,7} {6,7:0.0} {7,5:0} {8,5:0} {9,9} {10,4} {11,7:0.00}  {12}",
                    r.Name, r.Kind, r.Entities, r.Placements, r.Vertices, r.Triangles, r.Radius, r.HdDistance,
                    r.HasLod ? r.LodDistance : 0f, $"{r.ColFaces}/{r.ColBoxes}", r.Textures, r.TxdMB, r.VertexCheck ?? "-"));
                if (!string.IsNullOrEmpty(r.Reason)) sb.AppendLine($"    {r.Reason}");
                foreach (var p in r.Problems) sb.AppendLine($"    [WARN] {p}");
            }
            File.WriteAllText(Path.Combine(reportDir, baseName + "_clusters.txt"), sb.ToString(), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(reportDir, baseName + "_clusters.json"),
                JsonSerializer.Serialize(new { map = baseName, preset = presetLog, notes, clusters = rows }, new JsonSerializerOptions { WriteIndented = true }),
                new UTF8Encoding(false));
        }
    }
}
