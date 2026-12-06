using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GTA5toMTA.Core.Reporting
{
    public enum AssetStatus
    {
        Success,
        SkippedCached,
        SkippedProtected,
        DryRun,
        Failed
    }

    public sealed class BoundingBoxDto
    {
        public float[] Min { get; set; }
        public float[] Max { get; set; }
        public float[] Size { get; set; }

        public static BoundingBoxDto From(Mesh.BoundingBox3 bb)
        {
            if (bb == null) return null;
            return new BoundingBoxDto
            {
                Min = new[] { bb.Min.X, bb.Min.Y, bb.Min.Z },
                Max = new[] { bb.Max.X, bb.Max.Y, bb.Max.Z },
                Size = new[] { bb.Size.X, bb.Size.Y, bb.Size.Z }
            };
        }
    }

    public sealed class AssetReport
    {
        public string AssetName { get; set; }
        public string SourcePath { get; set; }
        public string PairedYtdPath { get; set; }
        public string PairedYbnPath { get; set; }

        [JsonConverter(typeof(JsonStringEnumConverter))]
        public AssetStatus Status { get; set; }

        public string DffPath { get; set; }
        public string TxdPath { get; set; }
        public string ColPath { get; set; }

        public long DffSizeBytes { get; set; }
        public long TxdSizeBytes { get; set; }
        public long ColSizeBytes { get; set; }
        /// <summary>Low-LOD model written next to a merged chunk (null if none).</summary>
        public string LodDffPath { get; set; }
        public long LodDffSizeBytes { get; set; }
        /// <summary>Converter memory while this asset ran (see MemoryStats.ConcurrentAssets).</summary>
        public MemoryStats Memory { get; set; }

        public int VertexCount { get; set; }
        public int PolyCount { get; set; }
        public int GeometryPartCount { get; set; }
        public int TextureCount { get; set; }
        public bool IsVehicle { get; set; }
        public int DummyCount { get; set; }
        public int Light2dfxCount { get; set; }
        public bool HasEmbeddedCollision { get; set; }
        public bool YmapMergedChunk { get; set; }
        public int YmapEntityCount { get; set; }
        public float[] PlacementOffset { get; set; }

        /// <summary>Textures written as neutral grey stand-ins because no dictionary had them.</summary>
        public int TextureStandIns { get; set; }
        /// <summary>Part 12: textures replaced by a generated equivalent (runtime render targets such as script_rt_*).</summary>
        public int TexturesReplaced { get; set; }
        /// <summary>Average day prelit colour of the written geometry (RGB, null = no prelit).</summary>
        public int[] AveragePrelit { get; set; }
        /// <summary>Average night vertex colour (RGB, null = none).</summary>
        public int[] AverageNightColor { get; set; }
        /// <summary>Streaming: bounding-sphere radius, draw distances and LOD size (map objects).</summary>
        public StreamingInfo Streaming { get; set; }

        public BoundingBoxDto SourceBounds { get; set; }
        public BoundingBoxDto OutputDffBounds { get; set; }
        public bool BoundsMatched { get; set; }
        public bool NormalsOutwardVerified { get; set; }
        public bool SelfCheckPassed { get; set; }

        public List<string> Warnings { get; } = new List<string>();
        public List<string> Errors { get; } = new List<string>();
        public List<string> Logs { get; } = new List<string>();
        /// <summary>Relative paths (under output root) of extracted MTA-ready vehicle audio clips, keyed by role (e.g. engine_idle, turbo, horn).</summary>
        public Dictionary<string, string> SoundFiles { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public double ElapsedMs { get; set; }

        public void WriteToDisk(string reportDirectory, string safeBaseName)
        {
            Directory.CreateDirectory(reportDirectory);
            var jsonOpts = new JsonSerializerOptions { WriteIndented = true };
            string jsonPath = Path.Combine(reportDirectory, $"{safeBaseName}.report.json");
            File.WriteAllText(jsonPath, JsonSerializer.Serialize(this, jsonOpts));

            var sb = new StringBuilder();
            sb.AppendLine($"Asset: {AssetName}");
            sb.AppendLine($"Source: {SourcePath}");
            sb.AppendLine($"Status: {Status} | SelfCheckPassed: {SelfCheckPassed} | Elapsed: {ElapsedMs:F1} ms");
            sb.AppendLine($"Counts: vertices={VertexCount}, polys={PolyCount}, parts={GeometryPartCount}, textures={TextureCount}");
            sb.AppendLine($"Sizes: dff={DffSizeBytes} B, txd={TxdSizeBytes} B, col={ColSizeBytes} B{(LodDffSizeBytes > 0 ? $", lod={LodDffSizeBytes} B" : "")}");
            if (Memory != null)
                sb.AppendLine($"Converter memory: allocated {Memory.AllocatedMB} MB, peak working set {Memory.PeakWorkingSetMB} MB, peak managed heap {Memory.PeakManagedHeapMB} MB (assets running at once: {Memory.ConcurrentAssets})");
            if (SourceBounds != null && OutputDffBounds != null)
            {
                sb.AppendLine($"SourceBounds Size: [{string.Join(", ", SourceBounds.Size)}] | OutputBounds Size: [{string.Join(", ", OutputDffBounds.Size)}] | Matched={BoundsMatched}");
            }
            if (AveragePrelit != null || TextureStandIns > 0)
                sb.AppendLine($"Colours: average prelit {(AveragePrelit != null ? string.Join(",", AveragePrelit) : "none")}, night {(AverageNightColor != null ? string.Join(",", AverageNightColor) : "none")}, texture stand-ins {TextureStandIns}");
            if (Streaming != null)
                sb.AppendLine($"Streaming: radius {Streaming.BoundingRadius:0.##} m, draw distance {Streaming.DrawDistance:0} m, LOD distance {Streaming.LodDrawDistance:0} m (MTA draws low-LOD objects at 5x), " +
                              $"HD triangles {Streaming.HdTriangles}, LOD triangles {Streaming.LodTriangles}, pivot offset from bounds centre [{string.Join(", ", (Streaming.PivotOffset ?? new float[0]).Select(v => v.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)))}]" +
                              (Streaming.LodPivotOffset != null ? $", LOD pivot offset [{string.Join(", ", Streaming.LodPivotOffset.Select(v => v.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)))}]" : ""));
            if (YmapMergedChunk && PlacementOffset != null && PlacementOffset.Length == 3)
            {
                sb.AppendLine($"YMAP Merged Chunk: entities={YmapEntityCount}, PlacementOffset=[{PlacementOffset[0]:F3}, {PlacementOffset[1]:F3}, {PlacementOffset[2]:F3}]");
            }
            foreach (var l in Logs) sb.AppendLine($"[INFO] {l}");
            foreach (var w in Warnings) sb.AppendLine($"[WARN] {w}");
            foreach (var e in Errors) sb.AppendLine($"[ERROR] {e}");

            string logPath = Path.Combine(reportDirectory, $"{safeBaseName}.report.log");
            File.WriteAllText(logPath, sb.ToString());
        }
    }

    public sealed class StreamingInfo
    {
        public float BoundingRadius { get; set; }
        public float DrawDistance { get; set; }
        public float LodDrawDistance { get; set; }
        public int LodTriangles { get; set; }
        public int HdTriangles { get; set; }
        /// <summary>Centre of the HD geometry's bounds relative to the pivot (0,0,0 = pivot at the centre).</summary>
        public float[] PivotOffset { get; set; }
        /// <summary>Centre of the LOD geometry's bounds relative to the pivot.</summary>
        public float[] LodPivotOffset { get; set; }
        public float LodBoundingRadius { get; set; }
    }

    public sealed class BatchReport
    {
        public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
        public string InputRoot { get; set; }
        public string OutputRoot { get; set; }
        public bool DryRun { get; set; }
        public int TotalJobs { get; set; }
        public int Succeeded { get; set; }
        public int CachedSkipped { get; set; }
        public int ProtectedSkipped { get; set; }
        public int Failed { get; set; }
        public double TotalElapsedMs { get; set; }
        /// <summary>The batch was cancelled: NotStarted jobs were never run (the next run picks them up).</summary>
        public bool Cancelled { get; set; }
        public int NotStarted { get; set; }
        /// <summary>Cache entries recovered from the journal of an earlier, interrupted run.</summary>
        public int ResumedFromJournal { get; set; }
        /// <summary>Jobs that waited for memory to drop under MaxMemoryMB before starting.</summary>
        public int MemoryWaits { get; set; }
        /// <summary>Also written on its own as memory-report.json/.txt.</summary>
        [JsonIgnore]
        public MemoryReport MemoryReport { get; set; }
        public List<AssetReport> Assets { get; } = new List<AssetReport>();

        public void WriteToDisk(string reportDirectory)
        {
            Directory.CreateDirectory(reportDirectory);
            var jsonOpts = new JsonSerializerOptions { WriteIndented = true };
            File.WriteAllText(Path.Combine(reportDirectory, "batch-report.json"), JsonSerializer.Serialize(this, jsonOpts));
        }
    }
}
