using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace GTA5toMTA.Core.DffOpt
{
    public sealed class DffOptBatchOptions
    {
        public List<string> Inputs { get; } = new List<string>();
        public string OutputFolder { get; set; }
        public DffOptRequest Request { get; set; } = new DffOptRequest();
        public bool DryRun { get; set; }
        public int Threads { get; set; }
        /// <summary>Explicit TXD for every file; otherwise &lt;name&gt;.txd next to each DFF is used when present.</summary>
        public string TxdPath { get; set; }
        public bool Preview { get; set; }
    }

    public sealed class DffOptProgress
    {
        public int Done { get; set; }
        public int Total { get; set; }
        public string File { get; set; }
        public string Status { get; set; }
    }

    /// <summary>Runs dffopt over files and folders. The source files are only ever read.</summary>
    public static class DffOptBatch
    {
        public static List<(string Path, string Relative)> Collect(IEnumerable<string> inputs, string outputFolder)
        {
            string outFull = string.IsNullOrEmpty(outputFolder) ? null : Path.GetFullPath(outputFolder).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
            var list = new List<(string, string)>();
            foreach (var raw in inputs)
            {
                string full = Path.GetFullPath(raw);
                if (File.Exists(full)) list.Add((full, Path.GetFileName(full)));
                else if (Directory.Exists(full))
                {
                    foreach (var f in Directory.EnumerateFiles(full, "*.dff", SearchOption.AllDirectories).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                    {
                        // a rerun must not pick up its own earlier output
                        if (outFull != null && Path.GetFullPath(f).StartsWith(outFull, StringComparison.OrdinalIgnoreCase)) continue;
                        list.Add((f, Path.GetRelativePath(full, f)));
                    }
                }
                else throw new FileNotFoundException($"Input not found: {raw}", raw);
            }
            return list;
        }

        public static async Task<DffOptBatchReport> RunAsync(DffOptBatchOptions o, IProgress<DffOptProgress> progress = null, CancellationToken ct = default)
        {
            var sw = Stopwatch.StartNew();
            if (!o.DryRun && string.IsNullOrWhiteSpace(o.OutputFolder)) throw new ArgumentException("An output folder is required (-o <folder>).");
            var files = Collect(o.Inputs, o.OutputFolder);
            var report = new DffOptBatchReport
            {
                Input = string.Join("; ", o.Inputs),
                OutputFolder = o.OutputFolder == null ? null : Path.GetFullPath(o.OutputFolder),
                DryRun = o.DryRun,
                Preset = o.Request.TargetTriangles > 0 ? $"target {o.Request.TargetTriangles} triangles"
                    : o.Request.Preset ?? (string.IsNullOrEmpty(o.Request.ProfileJson) ? "lossless" : "from profile"),
                Files = files.Count
            };
            var results = new DffOptFileReport[files.Count];
            TxdFile sharedTxd = null;
            if (!string.IsNullOrEmpty(o.TxdPath)) sharedTxd = TxdFile.Read(File.ReadAllBytes(o.TxdPath));
            int done = 0;
            var po = new ParallelOptions { MaxDegreeOfParallelism = o.Threads > 0 ? o.Threads : Environment.ProcessorCount, CancellationToken = ct };
            try
            {
                await Parallel.ForEachAsync(Enumerable.Range(0, files.Count), po, (i, token) =>
                {
                    results[i] = ProcessOne(files[i].Path, files[i].Relative, o, sharedTxd);
                    int d = Interlocked.Increment(ref done);
                    progress?.Report(new DffOptProgress { Done = d, Total = files.Count, File = files[i].Relative, Status = results[i].Status });
                    return ValueTask.CompletedTask;
                });
            }
            catch (OperationCanceledException)
            {
                report.Cancelled = true;
            }
            foreach (var r in results)
            {
                if (r == null) continue;
                report.Results.Add(r);
                report.TotalBefore += r.SizeBefore;
                report.TotalAfter += r.SizeAfter;
                if (r.Status == "Failed") report.Failed++;
                else if (r.Status == "Unchanged") report.Unchanged++;
                else report.Optimized++;
            }
            report.ElapsedMs = sw.Elapsed.TotalMilliseconds;
            if (!o.DryRun)
            {
                Directory.CreateDirectory(o.OutputFolder);
                File.WriteAllText(Path.Combine(o.OutputFolder, "dffopt-report.json"), ToJson(report));
                File.WriteAllText(Path.Combine(o.OutputFolder, "dffopt-report.txt"), ToText(report));
            }
            return report;
        }

        private static DffOptFileReport ProcessOne(string path, string relative, DffOptBatchOptions o, TxdFile sharedTxd)
        {
            var r = new DffOptFileReport { File = relative };
            try
            {
                var input = File.ReadAllBytes(path);
                var req = CloneRequest(o.Request);
                if (sharedTxd != null) { req.Txd = sharedTxd; req.TxdName = Path.GetFileName(o.TxdPath); }
                else
                {
                    string txd = Path.ChangeExtension(path, ".txd");
                    if (File.Exists(txd))
                    {
                        try { req.Txd = TxdFile.Read(File.ReadAllBytes(txd)); req.TxdName = Path.GetFileName(txd); }
                        catch (InvalidDataException ex) { r.Warnings.Add($"{Path.GetFileName(txd)} could not be read: {ex.Message}"); }
                    }
                }
                var output = DffOptimizer.Optimize(input, req, r);
                if (o.DryRun)
                {
                    if (r.Status == "Optimized") r.Status = "DryRun";
                    return r;
                }
                if (output == null) return r; // failed or nothing to gain: no file is written
                string outPath = Path.GetFullPath(Path.Combine(o.OutputFolder, relative));
                if (string.Equals(outPath, Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
                {
                    r.Status = "Failed";
                    r.Reason = "the output path is the input file; originals are never overwritten";
                    r.SizeAfter = r.SizeBefore;
                    return r;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(outPath));
                File.WriteAllBytes(outPath, output);
                r.Output = outPath;
                if (o.Preview)
                {
                    string stem = Path.Combine(Path.GetDirectoryName(outPath), Path.GetFileNameWithoutExtension(outPath));
                    DffOptPreview.WriteObj(input, stem + ".original.obj");
                    DffOptPreview.WriteObj(output, stem + ".optimized.obj");
                    DffOptPreview.WritePng(input, output, stem + ".compare.png");
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException)
            {
                r.Status = "Failed";
                r.Reason = ex.Message;
                r.SizeAfter = r.SizeBefore;
            }
            catch (Exception ex)
            {
                // one bad file must not stop the batch
                r.Status = "Failed";
                r.Reason = $"internal error: {ex.GetType().Name}: {ex.Message}";
                r.SizeAfter = r.SizeBefore;
            }
            return r;
        }

        private static DffOptRequest CloneRequest(DffOptRequest s)
        {
            var c = new DffOptRequest
            {
                ProfileName = s.ProfileName, ProfileJson = s.ProfileJson, ProfileSource = s.ProfileSource, Preset = s.Preset,
                TargetTriangles = s.TargetTriangles, RemoveHiddenFaces = s.RemoveHiddenFaces, ForceLossyOnSkinned = s.ForceLossyOnSkinned,
                Primitives = s.Primitives
            };
            foreach (var d in s.DisabledSteps) c.DisabledSteps.Add(d);
            return c;
        }

        public static string ToJson(object report)
        {
            var opts = new JsonSerializerOptions { WriteIndented = true };
            opts.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
            return JsonSerializer.Serialize(report, report.GetType(), opts);
        }

        public static string Kb(long b) => b >= 1048576 ? $"{b / 1048576.0:0.00} MB" : $"{b / 1024.0:0.0} KB";

        public static string ToText(DffOptBatchReport r)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"dffopt {(r.DryRun ? "(dry run) " : "")}preset {r.Preset}: {r.Files} file(s), {r.Optimized} optimized, {r.Unchanged} unchanged, {r.Failed} failed{(r.Cancelled ? ", CANCELLED" : "")}");
            sb.AppendLine($"Total {Kb(r.TotalBefore)} -> {Kb(r.TotalAfter)} ({r.SavedPercent:0.##}% saved) in {r.ElapsedMs / 1000:0.0} s");
            foreach (var f in r.Results) { sb.AppendLine(); sb.Append(FileText(f)); }
            return sb.ToString();
        }

        public static string FileText(DffOptFileReport f)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"== {f.File}: {f.Status}" + (f.Reason != null ? $" ({f.Reason})" : ""));
            sb.AppendLine($"   kind {f.Kind}, profile {f.Profile}");
            sb.AppendLine($"   size {Kb(f.SizeBefore)} -> {Kb(f.SizeAfter)} ({f.SavedPercent:0.##}% saved)");
            if (f.GeometriesBefore > 0)
                sb.AppendLine($"   triangles {f.TrianglesBefore} -> {f.TrianglesAfter}, vertices {f.VerticesBefore} -> {f.VerticesAfter}, materials {f.MaterialsBefore} -> {f.MaterialsAfter}, geometries {f.GeometriesBefore} -> {f.GeometriesAfter}");
            foreach (var s in f.Steps)
                sb.AppendLine($"   step {s.Step} {s.Name}: {(s.Applied ? "" : "[off] ")}{s.Detail} -> {Kb(s.SizeAfter)}");
            if (f.Validation.Count > 0)
            {
                sb.AppendLine($"   validation: {(f.ValidationPassed ? "PASSED" : "FAILED")}");
                foreach (var c in f.Validation) sb.AppendLine($"     [{(c.Passed ? "ok" : "FAIL")}] {c.Name}: {c.Detail}");
            }
            foreach (var w in f.Warnings) sb.AppendLine($"   warning: {w}");
            foreach (var h in f.TextureHints) sb.AppendLine($"   texture {h.Texture}: {h.Issue}");
            return sb.ToString();
        }
    }
}
