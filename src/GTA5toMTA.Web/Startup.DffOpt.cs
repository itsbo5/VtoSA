using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;
using GTA5toMTA.Core.DffOpt;
using Microsoft.AspNetCore.Http;

namespace GTA5toMTA.Web
{
    /// <summary>The DFF size reducer page: POST /api/dffopt, then downloads per job.</summary>
    public partial class Startup
    {
        private sealed class DffOptJob
        {
            public string WorkDir, OutputDir, ZipPath;
            public List<string> Files = new List<string>();
        }

        private static readonly HashSet<string> DffOptUploadExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".dff", ".txd" };
        private static readonly HashSet<string> DffOptDownloadExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".dff", ".txd", ".png", ".obj", ".json", ".txt" };

        private readonly ConcurrentDictionary<string, DffOptJob> _dffOptJobs = new ConcurrentDictionary<string, DffOptJob>(StringComparer.OrdinalIgnoreCase);

        private async Task HandleDffOptAsync(HttpContext ctx)
        {
            if (!ctx.Request.HasFormContentType)
            {
                ctx.Response.StatusCode = 400;
                await WriteJsonAsync(ctx, new { error = "Expected multipart/form-data upload." });
                return;
            }
            var form = await ctx.Request.ReadFormAsync();

            // options, checked before anything is saved
            var o = new DffOptBatchOptions();
            int txdMax = 0;
            try
            {
                string preset = form["preset"].ToString().Trim();
                if (!string.IsNullOrEmpty(preset))
                {
                    DffOptProfile.BuiltIn("prop").ApplyPreset(preset); // throws on a bad preset
                    o.Request.Preset = preset;
                }
                if (int.TryParse(form["triangles"], out int tris) && tris > 0) o.Request.TargetTriangles = tris;
                string profile = form["profile"].ToString().Trim().ToLowerInvariant();
                if (!string.IsNullOrEmpty(profile) && profile != "auto")
                {
                    if (!DffOptProfile.BuiltInNames.Contains(profile)) throw new ArgumentException($"Unknown profile '{profile}'.");
                    o.Request.ProfileName = profile;
                }
                string profileJson = form["profileJson"].ToString();
                if (!string.IsNullOrWhiteSpace(profileJson))
                {
                    DffOptProfile.Parse(profileJson, "profile JSON"); // validated before the run
                    o.Request.ProfileJson = profileJson;
                    o.Request.ProfileSource = "profile JSON";
                }
                if (Flag(form, "removeHidden")) o.Request.RemoveHiddenFaces = true;
                if (Flag(form, "forceLossySkinned")) o.Request.ForceLossyOnSkinned = true;
                string prim = form["primitives"].ToString();
                if (!string.IsNullOrEmpty(prim))
                {
                    if (!Enum.TryParse<PrimitiveMode>(prim, true, out var pm)) throw new ArgumentException("primitives must be auto, keep, list or strip.");
                    o.Request.Primitives = pm;
                }
                foreach (var step in new[] { "cleanup", "weld", "index", "trim" })
                    if (Flag(form, "no-" + step)) o.Request.DisabledSteps.Add(step);
                o.DryRun = Flag(form, "dryRun");
                o.Preview = Flag(form, "preview");
                if (int.TryParse(form["txdMaxSize"], out int tm) && tm > 0)
                {
                    if (tm < 16 || tm > 4096) throw new ArgumentException("txdMaxSize must be 16..4096.");
                    txdMax = tm;
                }
            }
            catch (Exception ex) when (ex is ArgumentException || ex is InvalidDataException)
            {
                ctx.Response.StatusCode = 400;
                await WriteJsonAsync(ctx, new { error = ex.Message });
                return;
            }

            string jobId = Guid.NewGuid().ToString("N");
            string workDir = Path.Combine(Path.GetTempPath(), "GTA5toMTA_Web", "opt_" + jobId);
            string inputDir = Path.Combine(workDir, "input");
            string outputDir = Path.Combine(workDir, "output");
            Directory.CreateDirectory(inputDir);
            int dffs = 0;
            var txds = new List<string>();
            foreach (var file in form.Files)
            {
                string rel = SanitizeRelativePath(file.FileName ?? "");
                if (string.IsNullOrEmpty(rel) || !DffOptUploadExts.Contains(Path.GetExtension(rel))) continue;
                string dest = Path.Combine(inputDir, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dest) ?? inputDir);
                using (var fs = File.Create(dest)) await file.CopyToAsync(fs);
                if (string.Equals(Path.GetExtension(rel), ".dff", StringComparison.OrdinalIgnoreCase)) dffs++;
                else txds.Add(rel);
            }
            if (dffs == 0 && (txdMax == 0 || txds.Count == 0))
            {
                ctx.Response.StatusCode = 400;
                await WriteJsonAsync(ctx, new { error = txds.Count > 0 ? "Only TXDs were uploaded: set a maximum texture size to shrink them, or add .dff files." : "Please upload at least one .dff file." });
                return;
            }

            o.Inputs.Add(inputDir);
            o.OutputFolder = outputDir;
            DffOptBatchReport report = null;
            if (dffs > 0)
            {
                try
                {
                    report = await DffOptBatch.RunAsync(o, null, ctx.RequestAborted);
                }
                catch (Exception ex) when (ex is ArgumentException || ex is IOException || ex is InvalidDataException)
                {
                    ctx.Response.StatusCode = 400;
                    await WriteJsonAsync(ctx, new { error = ex.Message });
                    return;
                }
            }

            // optional TXD reduction (the uploaded TXDs; the DFF step above only reads them for hints and opacity)
            var txdReports = new List<TxdOptReport>();
            if (txdMax > 0)
                foreach (var rel in txds)
                {
                    var r = new TxdOptReport { File = rel.Replace('\\', '/') };
                    txdReports.Add(r);
                    try
                    {
                        var bytes = File.ReadAllBytes(Path.Combine(inputDir, rel));
                        var outBytes = await Task.Run(() => TxdOptimizer.Optimize(bytes, txdMax, true, r));
                        if (outBytes.Length >= bytes.Length) { r.Status = "Unchanged"; r.SizeAfter = bytes.Length; }
                        else if (o.DryRun) r.Status = "DryRun";
                        else
                        {
                            string op = Path.Combine(outputDir, rel);
                            Directory.CreateDirectory(Path.GetDirectoryName(op) ?? outputDir);
                            File.WriteAllBytes(op, outBytes);
                            r.Status = "Optimized";
                        }
                    }
                    catch (Exception ex) when (ex is IOException || ex is InvalidDataException)
                    {
                        r.Status = "Failed"; r.Reason = ex.Message; r.SizeAfter = r.SizeBefore;
                    }
                }
            if (txdReports.Count > 0 && !o.DryRun)
            {
                Directory.CreateDirectory(outputDir);
                File.WriteAllText(Path.Combine(outputDir, "txdopt-report.json"), DffOptBatch.ToJson(txdReports));
            }

            var job = new DffOptJob { WorkDir = workDir, OutputDir = outputDir };
            if (!o.DryRun && Directory.Exists(outputDir))
            {
                job.Files = Directory.EnumerateFiles(outputDir, "*.*", SearchOption.AllDirectories)
                    .Where(f => DffOptDownloadExts.Contains(Path.GetExtension(f)))
                    .Select(f => Path.GetRelativePath(outputDir, f).Replace('\\', '/'))
                    .OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
                if (job.Files.Any(f => f.EndsWith(".dff", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".txd", StringComparison.OrdinalIgnoreCase)))
                {
                    job.ZipPath = Path.Combine(workDir, $"dffopt_{jobId}.zip");
                    using var zip = ZipFile.Open(job.ZipPath, ZipArchiveMode.Create);
                    foreach (var rel in job.Files.Where(f => !f.EndsWith(".obj", StringComparison.OrdinalIgnoreCase)))
                        zip.CreateEntryFromFile(Path.Combine(outputDir, rel), rel, CompressionLevel.Optimal);
                }
            }
            _dffOptJobs[jobId] = job;

            await WriteJsonAsync(ctx, new
            {
                jobId,
                dryRun = o.DryRun,
                hasZip = job.ZipPath != null,
                files = job.Files,
                report,
                txd = txdReports
            });
        }

        private static bool Flag(IFormCollection form, string key)
        {
            string v = form[key].ToString();
            return v.Equals("true", StringComparison.OrdinalIgnoreCase) || v == "1" || v.Equals("on", StringComparison.OrdinalIgnoreCase);
        }

        private async Task HandleDffOptZipAsync(HttpContext ctx)
        {
            string jobId = ctx.Request.RouteValues["jobId"]?.ToString();
            if (string.IsNullOrEmpty(jobId) || !_dffOptJobs.TryGetValue(jobId, out var job) || job.ZipPath == null || !File.Exists(job.ZipPath))
            {
                ctx.Response.StatusCode = 404;
                await ctx.Response.WriteAsync("Archive not found.");
                return;
            }
            ctx.Response.ContentType = "application/zip";
            ctx.Response.Headers["Content-Disposition"] = $"attachment; filename=\"dffopt_{jobId.Substring(0, 8)}.zip\"";
            await ctx.Response.SendFileAsync(job.ZipPath);
        }

        private async Task HandleDffOptFileAsync(HttpContext ctx)
        {
            string jobId = ctx.Request.RouteValues["jobId"]?.ToString();
            string relPath = ctx.Request.RouteValues["relPath"]?.ToString();
            if (string.IsNullOrEmpty(jobId) || string.IsNullOrEmpty(relPath) || !_dffOptJobs.TryGetValue(jobId, out var job))
            {
                ctx.Response.StatusCode = 404;
                return;
            }
            string full = Path.GetFullPath(Path.Combine(job.OutputDir, SanitizeRelativePath(Uri.UnescapeDataString(relPath))));
            string root = Path.GetFullPath(job.OutputDir) + Path.DirectorySeparatorChar;
            string ext = Path.GetExtension(full);
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !DffOptDownloadExts.Contains(ext) || !File.Exists(full))
            {
                ctx.Response.StatusCode = 404;
                return;
            }
            if (ext.Equals(".png", StringComparison.OrdinalIgnoreCase)) ctx.Response.ContentType = "image/png";
            else
            {
                ctx.Response.ContentType = ext.Equals(".json", StringComparison.OrdinalIgnoreCase) ? "application/json" : ext.Equals(".txt", StringComparison.OrdinalIgnoreCase) ? "text/plain; charset=utf-8" : "application/octet-stream";
                ctx.Response.Headers["Content-Disposition"] = $"attachment; filename=\"{Path.GetFileName(full)}\"";
            }
            await ctx.Response.SendFileAsync(full);
        }
    }
}
