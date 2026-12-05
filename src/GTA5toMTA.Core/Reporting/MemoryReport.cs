using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace GTA5toMTA.Core.Reporting
{
    /// <summary>
    /// Batch memory report (reports/memory-report.json + .txt):
    /// - converter: process peaks, total managed allocation, GC counts and pauses, per-asset peaks;
    /// - game side: bytes of DFF/TXD/COL/LOD files the player's client loads (MTA streams these from memory).
    /// </summary>
    public sealed class MemoryReport
    {
        public sealed class AssetMemoryRow
        {
            public string AssetName { get; set; }
            public string Status { get; set; }
            public long DffBytes { get; set; }
            public long TxdBytes { get; set; }
            public long ColBytes { get; set; }
            public long LodBytes { get; set; }
            public long OutputBytes => DffBytes + TxdBytes + ColBytes + LodBytes;
            public int Triangles { get; set; }
            public int Textures { get; set; }
            public MemoryStats Converter { get; set; }
        }

        public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
        public int Threads { get; set; }
        public int LogicalProcessors { get; set; } = Environment.ProcessorCount;
        public double ProcessPeakWorkingSetMB { get; set; }
        public double ProcessPeakManagedHeapMB { get; set; }
        public double TotalAllocatedMB { get; set; }
        public int Gen0Collections { get; set; }
        public int Gen1Collections { get; set; }
        public int Gen2Collections { get; set; }
        public double GcPauseMs { get; set; }
        public double TotalElapsedMs { get; set; }

        public long TotalDffBytes { get; set; }
        public long TotalTxdBytes { get; set; }
        public long TotalColBytes { get; set; }
        public long TotalLodBytes { get; set; }
        public long TotalOutputBytes => TotalDffBytes + TotalTxdBytes + TotalColBytes + TotalLodBytes;

        /// <summary>Assets whose single model file (DFF or TXD) is larger than MemoryWarnFileMB.</summary>
        public List<string> Warnings { get; } = new List<string>();
        public List<AssetMemoryRow> Assets { get; } = new List<AssetMemoryRow>();

        /// <summary>Snapshot of process-wide GC figures, taken at the start of a batch.</summary>
        public sealed class Baseline
        {
            internal long Allocated = GC.GetTotalAllocatedBytes(false);
            internal int G0 = GC.CollectionCount(0), G1 = GC.CollectionCount(1), G2 = GC.CollectionCount(2);
            internal TimeSpan Pause = GC.GetTotalPauseDuration();
        }

        public static MemoryReport Build(IEnumerable<AssetReport> assets, Baseline baseline, MemoryMonitor monitor,
            int threads, double elapsedMs, double warnFileMB)
        {
            baseline ??= new Baseline();
            var r = new MemoryReport
            {
                Threads = threads,
                TotalElapsedMs = Math.Round(elapsedMs, 1),
                TotalAllocatedMB = MemoryMonitor.Mb(GC.GetTotalAllocatedBytes(false) - baseline.Allocated),
                Gen0Collections = GC.CollectionCount(0) - baseline.G0,
                Gen1Collections = GC.CollectionCount(1) - baseline.G1,
                Gen2Collections = GC.CollectionCount(2) - baseline.G2,
                GcPauseMs = Math.Round((GC.GetTotalPauseDuration() - baseline.Pause).TotalMilliseconds, 1)
            };
            using (var p = Process.GetCurrentProcess())
                r.ProcessPeakWorkingSetMB = MemoryMonitor.Mb(p.PeakWorkingSet64);
            r.ProcessPeakManagedHeapMB = monitor?.PeakManagedHeapMB ?? MemoryMonitor.Mb(GC.GetTotalMemory(false));

            foreach (var a in assets ?? Enumerable.Empty<AssetReport>())
            {
                var row = new AssetMemoryRow
                {
                    AssetName = a.AssetName,
                    Status = a.Status.ToString(),
                    DffBytes = a.DffSizeBytes,
                    TxdBytes = a.TxdSizeBytes,
                    ColBytes = a.ColSizeBytes,
                    LodBytes = a.LodDffSizeBytes,
                    Triangles = a.PolyCount,
                    Textures = a.TextureCount,
                    Converter = a.Memory
                };
                r.Assets.Add(row);
                r.TotalDffBytes += row.DffBytes;
                r.TotalTxdBytes += row.TxdBytes;
                r.TotalColBytes += row.ColBytes;
                r.TotalLodBytes += row.LodBytes;
                if (warnFileMB > 0)
                {
                    long lim = (long)(warnFileMB * 1024 * 1024);
                    if (row.DffBytes > lim) r.Warnings.Add($"{row.AssetName}: DFF is {MemoryMonitor.Mb(row.DffBytes)} MB (over {warnFileMB} MB).");
                    if (row.TxdBytes > lim) r.Warnings.Add($"{row.AssetName}: TXD is {MemoryMonitor.Mb(row.TxdBytes)} MB (over {warnFileMB} MB).");
                }
            }
            r.Assets.Sort((x, y) => y.OutputBytes.CompareTo(x.OutputBytes));
            return r;
        }

        public void WriteToDisk(string reportDirectory)
        {
            Directory.CreateDirectory(reportDirectory);
            File.WriteAllText(Path.Combine(reportDirectory, "memory-report.json"),
                JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            File.WriteAllText(Path.Combine(reportDirectory, "memory-report.txt"), ToText());
        }

        public string ToText()
        {
            var sb = new StringBuilder();
            sb.AppendLine("Converter (this process)");
            sb.AppendLine($"  threads {Threads} of {LogicalProcessors}, elapsed {TotalElapsedMs / 1000.0:0.0} s");
            sb.AppendLine($"  peak working set {ProcessPeakWorkingSetMB} MB, peak managed heap {ProcessPeakManagedHeapMB} MB");
            sb.AppendLine($"  allocated {TotalAllocatedMB} MB; GC gen0/1/2 = {Gen0Collections}/{Gen1Collections}/{Gen2Collections}, pauses {GcPauseMs} ms");
            sb.AppendLine();
            sb.AppendLine("Game side (files the client loads)");
            sb.AppendLine($"  DFF {MemoryMonitor.Mb(TotalDffBytes)} MB, TXD {MemoryMonitor.Mb(TotalTxdBytes)} MB, COL {MemoryMonitor.Mb(TotalColBytes)} MB, LOD {MemoryMonitor.Mb(TotalLodBytes)} MB; total {MemoryMonitor.Mb(TotalOutputBytes)} MB");
            sb.AppendLine();
            sb.AppendLine("Largest outputs");
            sb.AppendLine($"  {"asset",-34} {"total MB",9} {"dff",8} {"txd",8} {"col",7} {"lod",7} {"tris",8}");
            foreach (var a in Assets.Take(15))
                sb.AppendLine($"  {Trunc(a.AssetName, 34),-34} {MemoryMonitor.Mb(a.OutputBytes),9} {MemoryMonitor.Mb(a.DffBytes),8} {MemoryMonitor.Mb(a.TxdBytes),8} {MemoryMonitor.Mb(a.ColBytes),7} {MemoryMonitor.Mb(a.LodBytes),7} {a.Triangles,8}");
            var conv = Assets.Where(a => a.Converter != null).OrderByDescending(a => a.Converter.AllocatedMB).Take(15).ToList();
            if (conv.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("Converter memory per asset (process-wide while the asset ran; exact only when 'at once' = 1)");
                sb.AppendLine($"  {"asset",-34} {"alloc MB",9} {"peak WS",8} {"heap",8} {"at once",8}");
                foreach (var a in conv)
                    sb.AppendLine($"  {Trunc(a.AssetName, 34),-34} {a.Converter.AllocatedMB,9} {a.Converter.PeakWorkingSetMB,8} {a.Converter.PeakManagedHeapMB,8} {a.Converter.ConcurrentAssets,8}");
            }
            if (Warnings.Count > 0)
            {
                sb.AppendLine();
                foreach (var w in Warnings) sb.AppendLine("[WARN] " + w);
            }
            return sb.ToString();
        }

        private static string Trunc(string s, int n) => string.IsNullOrEmpty(s) ? "" : (s.Length <= n ? s : s.Substring(0, n - 1) + "…");
    }
}
