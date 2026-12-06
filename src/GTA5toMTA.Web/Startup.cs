using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using GTA5toMTA.Core.Config;
using GTA5toMTA.Core.Pipeline;
using GTA5toMTA.Core.Reporting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace GTA5toMTA.Web
{
    public sealed class WebJobState
    {
        public string JobId { get; set; }
        public string WorkDir { get; set; }
        public string OutputDir { get; set; }
        public string ZipPath { get; set; }
        public BatchReport Report { get; set; }
        public List<string> OutputFiles { get; set; } = new List<string>();
    }

    public partial class Startup
    {
        private static readonly HashSet<string> AllowedInputExts =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".ydr", ".ydd", ".yft", ".ytd", ".ybn", ".ymap", ".ytyp", ".rpf" };

        private static readonly HashSet<string> AllowedOutputExts =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".dff", ".txd", ".col", ".ogg", ".wav" };

        private readonly ConcurrentDictionary<string, WebJobState> _jobs =
            new ConcurrentDictionary<string, WebJobState>(StringComparer.OrdinalIgnoreCase);

        private readonly ConcurrentDictionary<string, EditorSession> _editorSessions =
            new ConcurrentDictionary<string, EditorSession>(StringComparer.OrdinalIgnoreCase);

        public void ConfigureServices(IServiceCollection services)
        {
            services.Configure<FormOptions>(opts =>
            {
                opts.MultipartBodyLengthLimit = 2L * 1024 * 1024 * 1024;
                opts.ValueCountLimit = 10000;
            });
        }

        public void Configure(IApplicationBuilder app, IWebHostEnvironment env)
        {
            if (env.IsDevelopment())
                app.UseDeveloperExceptionPage();

            app.UseDefaultFiles();
            // The page must be revalidated on every load: a browser that keeps an old index.html after the converter is
            // rebuilt sends the old option set, and new options (e.g. grey stand-ins) never reach the server.
            app.UseStaticFiles(new StaticFileOptions
            {
                OnPrepareResponse = sf =>
                {
                    string ext = Path.GetExtension(sf.File.Name).ToLowerInvariant();
                    if (ext == ".html" || ext == ".js" || ext == ".css")
                        sf.Context.Response.Headers["Cache-Control"] = "no-cache";
                }
            });

            app.UseRouting();
            app.UseEndpoints(endpoints =>
            {
                endpoints.MapGet("/api/health", async ctx =>
                {
                    await WriteJsonAsync(ctx, new { ok = true, version = "1.0.0" });
                });

                endpoints.MapPost("/api/convert", HandleConvertAsync);
                endpoints.MapPost("/api/ac/convert", HandleAcConvertAsync);
                endpoints.MapPost("/api/ac/inspect", HandleAcInspectAsync);
                endpoints.MapPost("/api/editor/inspect", HandleEditorInspectAsync);
                endpoints.MapGet("/api/editor/{sessionId}/geometry", HandleEditorGeometryAsync);
                endpoints.MapGet("/api/editor/{sessionId}/texture/{*texName}", HandleEditorTextureAsync);
                endpoints.MapPost("/api/editor/{sessionId}/texture-upload/{archIdx:int}/{matIdx:int}", HandleEditorTextureUploadAsync);
                endpoints.MapPost("/api/editor/{sessionId}/reoptimize", HandleEditorReoptimizeAsync);
                endpoints.MapPost("/api/editor/{sessionId}/export", HandleEditorExportAsync);
                endpoints.MapGet("/api/download/{jobId}", HandleDownloadZipAsync);
                endpoints.MapGet("/api/download-mta/{jobId}", HandleDownloadMtaResourceAsync);
                endpoints.MapGet("/api/report/{jobId}", HandleDownloadReportAsync);
                endpoints.MapGet("/api/preview/{jobId}/{*relPath}", HandlePreviewDffAsync);
                endpoints.MapGet("/api/file/{jobId}/{*relPath}", HandleDownloadSingleFileAsync);
                endpoints.MapPost("/api/dffopt", HandleDffOptAsync);
                endpoints.MapGet("/api/dffopt/{jobId}/zip", HandleDffOptZipAsync);
                endpoints.MapGet("/api/dffopt/{jobId}/file/{*relPath}", HandleDffOptFileAsync);
            });
        }

        private async Task HandleConvertAsync(HttpContext ctx)
        {
            if (!ctx.Request.HasFormContentType)
            {
                ctx.Response.StatusCode = 400;
                await WriteJsonAsync(ctx, new { error = "Expected multipart/form-data upload." });
                return;
            }

            var form = await ctx.Request.ReadFormAsync();
            if (form.Files == null || form.Files.Count == 0)
            {
                ctx.Response.StatusCode = 400;
                await WriteJsonAsync(ctx, new { error = "Please upload at least one .ydr, .ydd, .yft, .ytd, .ybn, .ymap, .ytyp, or .rpf file." });
                return;
            }

            var config = ParseConfigFromForm(form);
            bool dryRun = string.Equals(form["dryRun"], "true", StringComparison.OrdinalIgnoreCase);
            Console.WriteLine($"convert: {form.Files.Count} file(s), grey stand-ins {(config.AllowTextureStandIns ? "on" : "off")}" +
                (form.ContainsKey("allowTextureStandIns") ? "" : " (the page did not send the option: reload it with Ctrl+F5)"));

            string jobId = Guid.NewGuid().ToString("N");
            string workDir = Path.Combine(Path.GetTempPath(), "GTA5toMTA_Web", jobId);
            string inputDir = Path.Combine(workDir, "input");
            string outputDir = Path.Combine(workDir, "output");
            int savedCount = await SaveUploadedAssetsAsync(form.Files, inputDir);

            if (savedCount == 0)
            {
                ctx.Response.StatusCode = 400;
                await WriteJsonAsync(ctx, new { error = "No supported GTA V asset files (.ydr, .ydd, .yft, .ytd, .ybn, .ymap, .ytyp, .rpf) were found in the upload." });
                return;
            }

            Directory.CreateDirectory(outputDir);
            var report = await Task.Run(() => BatchConverter.Run(inputDir, outputDir, config, dryRun));
            await FinalizeAndWriteJobResponseAsync(ctx, jobId, workDir, outputDir, savedCount, dryRun, report);
        }

        private async Task HandleEditorInspectAsync(HttpContext ctx)
        {
            if (!ctx.Request.HasFormContentType)
            {
                ctx.Response.StatusCode = 400;
                await WriteJsonAsync(ctx, new { error = "Expected multipart/form-data upload." });
                return;
            }

            try
            {
                var form = await ctx.Request.ReadFormAsync();
                if (form.Files == null || form.Files.Count == 0)
                {
                    ctx.Response.StatusCode = 400;
                    await WriteJsonAsync(ctx, new { error = "Please select GTA V assets before opening the editor." });
                    return;
                }

                var config = ParseConfigFromForm(form);
                string sessionId = Guid.NewGuid().ToString("N");
                string workDir = Path.Combine(Path.GetTempPath(), "GTA5toMTA_Web", "ed_" + sessionId);
                string inputDir = Path.Combine(workDir, "input");
                int savedCount = await SaveUploadedAssetsAsync(form.Files, inputDir);

                if (savedCount == 0)
                {
                    ctx.Response.StatusCode = 400;
                    await WriteJsonAsync(ctx, new { error = "No supported GTA V asset files found." });
                    return;
                }

                var session = await Task.Run(() => EditorSceneService.InspectWorkspace(sessionId, inputDir, workDir, config));
                _editorSessions[sessionId] = session;
                await WriteJsonAsync(ctx, session.Metadata);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[EditorInspect] Error: {ex}");
                ctx.Response.StatusCode = 500;
                await WriteJsonAsync(ctx, new { error = $"Editor inspect failed: {ex.Message}" });
            }
        }

        private async Task HandleEditorGeometryAsync(HttpContext ctx)
        {
            string sessionId = ctx.Request.RouteValues["sessionId"]?.ToString();
            if (string.IsNullOrEmpty(sessionId) || !_editorSessions.TryGetValue(sessionId, out var session) || session.GeometryPackBytes == null)
            {
                ctx.Response.StatusCode = 404;
                return;
            }
            ctx.Response.ContentType = "application/octet-stream";
            await ctx.Response.Body.WriteAsync(session.GeometryPackBytes, 0, session.GeometryPackBytes.Length);
        }

        private async Task HandleEditorTextureAsync(HttpContext ctx)
        {
            string sessionId = ctx.Request.RouteValues["sessionId"]?.ToString();
            string rawName = ctx.Request.RouteValues["texName"]?.ToString();
            if (string.IsNullOrEmpty(sessionId) || string.IsNullOrEmpty(rawName) || !_editorSessions.TryGetValue(sessionId, out var session))
            {
                ctx.Response.StatusCode = 404;
                return;
            }

            string texName = Uri.UnescapeDataString(rawName).Trim();
            if (!session.TryGetTexturePngOrCustom(texName, 512, out byte[] png))
            {
                ctx.Response.StatusCode = 404;
                return;
            }
            ctx.Response.Headers["Cache-Control"] = "no-store, max-age=0";
            ctx.Response.ContentType = "image/png";
            ctx.Response.Headers["Cache-Control"] = "public, max-age=3600";
            await ctx.Response.Body.WriteAsync(png, 0, png.Length);
        }

        private async Task HandleEditorExportAsync(HttpContext ctx)
        {
            string sessionId = ctx.Request.RouteValues["sessionId"]?.ToString();
            if (string.IsNullOrEmpty(sessionId) || !_editorSessions.TryGetValue(sessionId, out var session))
            {
                ctx.Response.StatusCode = 404;
                await WriteJsonAsync(ctx, new { error = "Editor session expired or not found. Re-open the files in Editor." });
                return;
            }

            var jsonOpts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            jsonOpts.Converters.Add(new JsonStringEnumConverter());
            var req = await JsonSerializer.DeserializeAsync<EditorExportRequest>(ctx.Request.Body, jsonOpts);

            string jobId = Guid.NewGuid().ToString("N");
            string outputDir = Path.Combine(session.WorkDir, "export_" + jobId.Substring(0, 8));
            Directory.CreateDirectory(outputDir);

            var report = await Task.Run(() => EditorSceneService.ExportEditedSession(session, req, outputDir));
            await FinalizeAndWriteJobResponseAsync(ctx, jobId, session.WorkDir, outputDir, session.Metadata.Placements.Count, dryRun: false, report);
        }

        private static async Task<int> SaveUploadedAssetsAsync(IFormFileCollection files, string inputDir)
        {
            Directory.CreateDirectory(inputDir);
            int savedCount = 0;
            foreach (var file in files)
            {
                string rawName = file.FileName ?? string.Empty;
                string safeRel = SanitizeRelativePath(rawName);
                if (string.IsNullOrEmpty(safeRel)) continue;

                string ext = Path.GetExtension(safeRel);
                if (!AllowedInputExts.Contains(ext)) continue;

                string dest = Path.Combine(inputDir, safeRel);
                Directory.CreateDirectory(Path.GetDirectoryName(dest) ?? inputDir);
                using (var fs = File.Create(dest))
                {
                    await file.CopyToAsync(fs);
                }
                savedCount++;
            }
            return savedCount;
        }

        private async Task FinalizeAndWriteJobResponseAsync(
            HttpContext ctx,
            string jobId,
            string workDir,
            string outputDir,
            int uploadedFiles,
            bool dryRun,
            BatchReport report)
        {
            var outputFiles = new List<string>();
            string zipPath = null;
            if (!dryRun && Directory.Exists(outputDir))
            {
                outputFiles = Directory.EnumerateFiles(outputDir, "*.*", SearchOption.AllDirectories)
                    .Where(f => AllowedOutputExts.Contains(Path.GetExtension(f)))
                    .Select(f => Path.GetRelativePath(outputDir, f).Replace('\\', '/'))
                    .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (outputFiles.Count > 0)
                {
                    zipPath = Path.Combine(workDir, $"gta5tomta_{jobId}.zip");
                    using var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);
                    foreach (var rel in outputFiles)
                    {
                        zip.CreateEntryFromFile(Path.Combine(outputDir, rel), rel, CompressionLevel.Optimal);
                    }
                }
            }

            var state = new WebJobState
            {
                JobId = jobId,
                WorkDir = workDir,
                OutputDir = outputDir,
                ZipPath = zipPath,
                Report = report,
                OutputFiles = outputFiles
            };
            _jobs[jobId] = state;

            await WriteJsonAsync(ctx, new
            {
                jobId,
                dryRun,
                uploadedFiles,
                totalJobs = report.TotalJobs,
                succeeded = report.Succeeded,
                protectedSkipped = report.ProtectedSkipped,
                failed = report.Failed,
                elapsedMs = report.TotalElapsedMs,
                hasZip = zipPath != null && File.Exists(zipPath),
                outputFiles,
                assets = report.Assets.Select(a => new
                {
                    a.AssetName,
                    sourceFile = Path.GetFileName(a.SourcePath),
                    status = a.Status.ToString(),
                    a.VertexCount,
                    a.PolyCount,
                    a.GeometryPartCount,
                    a.TextureCount,
                    a.DffSizeBytes,
                    a.TxdSizeBytes,
                    a.ColSizeBytes,
                    a.IsVehicle,
                    a.DummyCount,
                    a.Light2dfxCount,
                    a.HasEmbeddedCollision,
                    a.YmapMergedChunk,
                    a.YmapEntityCount,
                    a.PlacementOffset,
                    a.BoundsMatched,
                    a.NormalsOutwardVerified,
                    a.SelfCheckPassed,
                    hasPopupHeadlights = a.Logs.Any(l => l.Contains("misc_a", StringComparison.OrdinalIgnoreCase)),
                    soundFiles = a.SoundFiles,
                    a.Warnings,
                    a.Errors,
                    dffRel = ToRelOrNull(outputDir, a.DffPath),
                    txdRel = ToRelOrNull(outputDir, a.TxdPath),
                    colRel = ToRelOrNull(outputDir, a.ColPath)
                })
            });
        }

        private async Task HandleDownloadZipAsync(HttpContext ctx)
        {
            string jobId = ctx.Request.RouteValues["jobId"]?.ToString();
            if (string.IsNullOrEmpty(jobId) || !_jobs.TryGetValue(jobId, out var state) ||
                string.IsNullOrEmpty(state.ZipPath) || !File.Exists(state.ZipPath))
            {
                ctx.Response.StatusCode = 404;
                await ctx.Response.WriteAsync("Converted archive not found.");
                return;
            }

            ctx.Response.ContentType = "application/zip";
            ctx.Response.Headers["Content-Disposition"] = $"attachment; filename=\"gta5tomta_converted_{jobId.Substring(0, 8)}.zip\"";
            await ctx.Response.SendFileAsync(state.ZipPath);
        }

        private static readonly int[] DefaultVehicleIds =
        {
            400, 579, 560, 411, 402, 415, 429, 451, 489, 495, 506, 541, 562, 405, 426, 445, 507, 516, 540, 547
        };

        private static readonly int[] DefaultObjectIds =
        {
            1337, 1338, 1339, 1340, 1341, 1342, 1343, 1344, 1345, 1346, 1347, 1348, 1349,
            1438, 1439, 1440, 1441, 1446, 1447, 1448, 1449, 1450,
            1664, 1665, 1666, 1667, 1668, 1669, 1670, 1671,
            1853, 1854, 1855, 1856, 1857, 1858, 1859, 1860, 1861, 1862
        };

        private async Task HandleDownloadMtaResourceAsync(HttpContext ctx)
        {
            string jobId = ctx.Request.RouteValues["jobId"]?.ToString();
            if (string.IsNullOrEmpty(jobId) || !_jobs.TryGetValue(jobId, out var state) || state.Report == null)
            {
                ctx.Response.StatusCode = 404;
                await ctx.Response.WriteAsync("Conversion job not found.");
                return;
            }

            // Parse optional ?models=0:veh:400,1:obj:1337 (or legacy 0:400) overrides from UI table
            var customSpecs = new Dictionary<int, (bool? ForceIsVehicle, int? ModelId)>();
            string modelsParam = ctx.Request.Query["models"].ToString();
            if (!string.IsNullOrWhiteSpace(modelsParam))
            {
                foreach (var pair in modelsParam.Split(',', StringSplitOptions.RemoveEmptyEntries))
                {
                    var parts = pair.Split(':');
                    if (parts.Length == 3 &&
                        int.TryParse(parts[0], out int idx3))
                    {
                        bool? isVeh = parts[1].Equals("veh", StringComparison.OrdinalIgnoreCase)
                            ? true
                            : (parts[1].Equals("obj", StringComparison.OrdinalIgnoreCase) ? (bool?)false : null);
                        int? mId = int.TryParse(parts[2], out int v3) && v3 > 0 ? v3 : (int?)null;
                        customSpecs[idx3] = (isVeh, mId);
                    }
                    else if (parts.Length == 2 &&
                        int.TryParse(parts[0], out int idx2) &&
                        int.TryParse(parts[1], out int modelId) &&
                        modelId > 0)
                    {
                        customSpecs[idx2] = (null, modelId);
                    }
                }
            }

            bool? explicitDynamicIds = null;
            if (bool.TryParse(ctx.Request.Query["dynamicIds"], out bool dynFlag))
                explicitDynamicIds = dynFlag;

            int vehCursor = 0;
            int objCursor = 0;
            var usedIds = new HashSet<int>();
            var entries = new List<(int Id, bool UseRequestModel, bool IsVehicle, string Name, string DffRel, string TxdRel, string ColRel, float[] Offset, Dictionary<string, string> SoundFiles)>();

            int objectCount = 0;
            for (int i = 0; i < state.Report.Assets.Count; i++)
            {
                var a = state.Report.Assets[i];
                if (a.Status != AssetStatus.Success) continue;
                if (string.IsNullOrEmpty(ToRelOrNull(state.OutputDir, a.DffPath))) continue;
                customSpecs.TryGetValue(i, out var spec);
                if (!(spec.ForceIsVehicle ?? a.IsVehicle)) objectCount++;
            }

            for (int i = 0; i < state.Report.Assets.Count; i++)
            {
                var a = state.Report.Assets[i];
                if (a.Status != AssetStatus.Success) continue;
                string dffRel = ToRelOrNull(state.OutputDir, a.DffPath);
                if (string.IsNullOrEmpty(dffRel)) continue;

                customSpecs.TryGetValue(i, out var spec);
                bool isVehicle = spec.ForceIsVehicle ?? a.IsVehicle;
                string txdRel = ToRelOrNull(state.OutputDir, a.TxdPath);
                string colRel = isVehicle ? null : ToRelOrNull(state.OutputDir, a.ColPath);

                bool useRequest = explicitDynamicIds ?? (!isVehicle && objectCount > 1);
                int targetId;
                if (useRequest)
                {
                    targetId = isVehicle ? (spec.ModelId ?? 400) : 1337; // parent template ID for engineRequestModel
                }
                else if (spec.ModelId.HasValue)
                {
                    targetId = spec.ModelId.Value;
                }
                else if (isVehicle)
                {
                    if (a.Logs.Any(l => l.Contains("misc_a", StringComparison.OrdinalIgnoreCase)) && usedIds.Add(477))
                    {
                        targetId = 477; // ZR-350 supports automatic pop-up headlights (misc_a)
                    }
                    else
                    {
                        do
                        {
                            targetId = vehCursor < DefaultVehicleIds.Length
                                ? DefaultVehicleIds[vehCursor++]
                                : (400 + (vehCursor++ % 210));
                        } while (!usedIds.Add(targetId) && vehCursor < 300);
                    }
                }
                else if (objCursor < DefaultObjectIds.Length)
                {
                    targetId = DefaultObjectIds[objCursor++];
                    while (!usedIds.Add(targetId) && objCursor < DefaultObjectIds.Length)
                        targetId = DefaultObjectIds[objCursor++];
                }
                else
                {
                    useRequest = true;
                    targetId = 1337;
                }

                entries.Add((targetId, useRequest, isVehicle, a.AssetName ?? "model", dffRel, txdRel, colRel, a.PlacementOffset, a.SoundFiles));
            }

            if (entries.Count == 0)
            {
                ctx.Response.StatusCode = 400;
                await ctx.Response.WriteAsync("No convertible .dff models available for MTA resource packaging.");
                return;
            }

            var metaSb = new System.Text.StringBuilder();
            metaSb.AppendLine("<meta>");
            metaSb.AppendLine("  <info author=\"GTA5toMTA\" version=\"1.0.0\" type=\"misc\" name=\"GTA5toMTA Converted Pack\" />");
            metaSb.AppendLine("  <script src=\"client.lua\" type=\"client\" />");

            var luaSb = new System.Text.StringBuilder();
            luaSb.AppendLine("-- Generated by GTA5toMTA");
            luaSb.AppendLine("local MODELS = {");

            var uniqueFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool anyVehicleSounds = false;
            foreach (var e in entries)
            {
                string txdLua = e.TxdRel != null ? $"\"models/{EscapeLua(e.TxdRel)}\"" : "nil";
                string colLua = e.ColRel != null ? $"\"models/{EscapeLua(e.ColRel)}\"" : "nil";
                string dffLua = $"\"models/{EscapeLua(e.DffRel)}\"";
                string kind = e.IsVehicle ? "vehicle" : "object";
                string reqFlag = e.UseRequestModel ? "true" : "false";
                string coordsLua = (e.Offset != null && e.Offset.Length == 3)
                    ? string.Format(System.Globalization.CultureInfo.InvariantCulture,
                        ", x = {0:F3}, y = {1:F3}, z = {2:F3}", e.Offset[0], e.Offset[1], e.Offset[2])
                    : string.Empty;
                string soundsLua = string.Empty;
                if (e.IsVehicle && e.SoundFiles != null && e.SoundFiles.Count > 0)
                {
                    anyVehicleSounds = true;
                    var parts = new List<string>();
                    foreach (var kv in e.SoundFiles.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
                    {
                        if (string.IsNullOrWhiteSpace(kv.Value)) continue;
                        string relSound = kv.Value.Replace('\\', '/');
                        uniqueFiles.Add(relSound);
                        parts.Add($"{EscapeLua(kv.Key)} = \"models/{EscapeLua(relSound)}\"");
                    }
                    if (parts.Count > 0)
                        soundsLua = ", sounds = { " + string.Join(", ", parts) + " }";
                }
                luaSb.AppendLine($"  {{ id = {e.Id}, dynamic = {reqFlag}, kind = \"{kind}\", name = \"{EscapeLua(e.Name)}\", txd = {txdLua}, col = {colLua}, dff = {dffLua}{coordsLua}{soundsLua} }},");

                if (e.TxdRel != null) uniqueFiles.Add(e.TxdRel);
                if (e.ColRel != null) uniqueFiles.Add(e.ColRel);
                uniqueFiles.Add(e.DffRel);
            }

            luaSb.AppendLine("}");
            luaSb.AppendLine();
            luaSb.AppendLine("local allocatedIds = {}");
            luaSb.AppendLine("local spawnedObjects = {}");
            luaSb.AppendLine("local SOUND_MODELS = {}");
            luaSb.AppendLine();
            luaSb.AppendLine("addEventHandler(\"onClientResourceStart\", resourceRoot, function()");
            luaSb.AppendLine("  for _, m in ipairs(MODELS) do");
            luaSb.AppendLine("    local targetId = m.id");
            luaSb.AppendLine("    if m.dynamic and engineRequestModel then");
            luaSb.AppendLine("      local req = engineRequestModel(m.kind, m.id)");
            luaSb.AppendLine("      if req then");
            luaSb.AppendLine("        targetId = req");
            luaSb.AppendLine("        table.insert(allocatedIds, req)");
            luaSb.AppendLine("      else");
            luaSb.AppendLine("        outputDebugString(\"[GTA5toMTA] engineRequestModel failed for \" .. tostring(m.name), 2)");
            luaSb.AppendLine("        targetId = nil");
            luaSb.AppendLine("      end");
            luaSb.AppendLine("    end");
            luaSb.AppendLine("    if targetId then");
            luaSb.AppendLine("      if m.dynamic and m.kind == \"object\" then");
            luaSb.AppendLine("        -- the requested ID copies model 1337 (a breakable street bin) and its physics: map parts would break");
            luaSb.AppendLine("        pcall(engineSetModelPhysicalPropertiesGroup, targetId, -1)");
            luaSb.AppendLine("      end");
            luaSb.AppendLine("      if m.txd and fileExists(m.txd) then");
            luaSb.AppendLine("        local txd = engineLoadTXD(m.txd)");
            luaSb.AppendLine("        if txd then engineImportTXD(txd, targetId) end");
            luaSb.AppendLine("      end");
            luaSb.AppendLine("      if m.kind == \"object\" and m.col and fileExists(m.col) then");
            luaSb.AppendLine("        local col = engineLoadCOL(m.col)");
            luaSb.AppendLine("        if col then engineReplaceCOL(col, targetId) end");
            luaSb.AppendLine("      end");
            luaSb.AppendLine("      if m.dff and fileExists(m.dff) then");
            luaSb.AppendLine("        local dff = engineLoadDFF(m.dff)");
            luaSb.AppendLine("        if dff then");
            luaSb.AppendLine("          if m.kind == \"vehicle\" then");
            luaSb.AppendLine("            engineReplaceModel(dff, targetId)");
            luaSb.AppendLine("          else");
            luaSb.AppendLine("            engineReplaceModel(dff, targetId, true)");
            luaSb.AppendLine("          end");
            luaSb.AppendLine("        end");
            luaSb.AppendLine("      end");
            luaSb.AppendLine("      if m.kind == \"vehicle\" and m.sounds then");
            luaSb.AppendLine("        SOUND_MODELS[targetId] = m.sounds");
            luaSb.AppendLine("      end");
            luaSb.AppendLine("      if m.dynamic then");
            luaSb.AppendLine("        outputDebugString(\"[GTA5toMTA] Loaded \" .. tostring(m.name) .. \" (\" .. m.kind .. \") -> ID \" .. tostring(targetId), 3)");
            luaSb.AppendLine("      end");
            luaSb.AppendLine("      if m.kind == \"object\" and m.x and m.y and m.z then");
            luaSb.AppendLine("        if engineSetModelLODDistance then engineSetModelLODDistance(targetId, 300) end");
            luaSb.AppendLine("        local obj = createObject(targetId, m.x, m.y, m.z)");
            luaSb.AppendLine("        if obj then");
            luaSb.AppendLine("          setElementDoubleSided(obj, true)");
            luaSb.AppendLine("          setObjectBreakable(obj, false) -- map parts are buildings: never broken or moved");
            luaSb.AppendLine("          setElementFrozen(obj, true)");
            luaSb.AppendLine("          table.insert(spawnedObjects, obj)");
            luaSb.AppendLine("          outputDebugString(string.format(\"[GTA5toMTA] Spawned YMAP chunk %s at %.2f, %.2f, %.2f\", tostring(m.name), m.x, m.y, m.z), 3)");
            luaSb.AppendLine("        end");
            luaSb.AppendLine("      end");
            luaSb.AppendLine("    end");
            luaSb.AppendLine("  end");
            luaSb.AppendLine("end)");
            luaSb.AppendLine();
            luaSb.AppendLine("addEventHandler(\"onClientResourceStop\", resourceRoot, function()");
            luaSb.AppendLine("  if type(cleanupAllVehicleSounds) == \"function\" then cleanupAllVehicleSounds() end");
            luaSb.AppendLine("  for _, obj in ipairs(spawnedObjects) do");
            luaSb.AppendLine("    if isElement(obj) then destroyElement(obj) end");
            luaSb.AppendLine("  end");
            luaSb.AppendLine("  if engineFreeModel then");
            luaSb.AppendLine("    for _, id in ipairs(allocatedIds) do");
            luaSb.AppendLine("      engineFreeModel(id)");
            luaSb.AppendLine("    end");
            luaSb.AppendLine("  end");
            luaSb.AppendLine("end)");

            if (anyVehicleSounds)
                AppendMtaVehicleSoundLua(luaSb);

            foreach (var rel in uniqueFiles.OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                metaSb.AppendLine($"  <file src=\"models/{System.Security.SecurityElement.Escape(rel)}\" />");
            }
            metaSb.AppendLine("</meta>");

            using var ms = new MemoryStream();
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                AddTextZipEntry(zip, "meta.xml", metaSb.ToString());
                AddTextZipEntry(zip, "client.lua", luaSb.ToString());
                foreach (var rel in uniqueFiles)
                {
                    string src = Path.Combine(state.OutputDir, rel);
                    if (File.Exists(src))
                        zip.CreateEntryFromFile(src, "models/" + rel, CompressionLevel.Optimal);
                }
            }

            ms.Position = 0;
            ctx.Response.ContentType = "application/zip";
            ctx.Response.Headers["Content-Disposition"] = $"attachment; filename=\"gta5tomta_resource_{jobId.Substring(0, 8)}.zip\"";
            await ms.CopyToAsync(ctx.Response.Body);
        }

        private static void AppendMtaVehicleSoundLua(System.Text.StringBuilder sb)
        {
            sb.AppendLine();
            sb.AppendLine("-- Assetto Corsa .bank extracted 3D vehicle sound engine");
            sb.AppendLine("local vehAudioState = {}");
            sb.AppendLine("local vanillaEngineMuted = false");
            sb.AppendLine("local vanillaHornMuted = false");
            sb.AppendLine();
            sb.AppendLine("local function setVanillaAudioMuted(muteEngine, muteHorn)");
            sb.AppendLine("  if muteEngine ~= vanillaEngineMuted then");
            sb.AppendLine("    vanillaEngineMuted = muteEngine");
            sb.AppendLine("    local en = not muteEngine");
            sb.AppendLine("    for g = 7, 16 do setWorldSoundEnabled(g, en) end");
            sb.AppendLine("    setWorldSoundEnabled(40, en)");
            sb.AppendLine("  end");
            sb.AppendLine("  if muteHorn ~= vanillaHornMuted then");
            sb.AppendLine("    vanillaHornMuted = muteHorn");
            sb.AppendLine("    setWorldSoundEnabled(17, not muteHorn)");
            sb.AppendLine("  end");
            sb.AppendLine("end");
            sb.AppendLine();
            sb.AppendLine("local function stopVehicleAudio(veh)");
            sb.AppendLine("  local st = vehAudioState[veh]");
            sb.AppendLine("  if not st then return end");
            sb.AppendLine("  for _, snd in pairs(st.loops) do");
            sb.AppendLine("    if isElement(snd) then destroyElement(snd) end");
            sb.AppendLine("  end");
            sb.AppendLine("  if isElement(st.horn) then destroyElement(st.horn) end");
            sb.AppendLine("  vehAudioState[veh] = nil");
            sb.AppendLine("end");
            sb.AppendLine();
            sb.AppendLine("function cleanupAllVehicleSounds()");
            sb.AppendLine("  for veh in pairs(vehAudioState) do stopVehicleAudio(veh) end");
            sb.AppendLine("  setVanillaAudioMuted(false, false)");
            sb.AppendLine("end");
            sb.AppendLine();
            sb.AppendLine("local function playOneShotOnVehicle(veh, path, vol, speed)");
            sb.AppendLine("  if not path or not fileExists(path) then return end");
            sb.AppendLine("  local x, y, z = getElementPosition(veh)");
            sb.AppendLine("  local s = playSound3D(path, x, y, z, false)");
            sb.AppendLine("  if s then");
            sb.AppendLine("    attachElements(s, veh)");
            sb.AppendLine("    setSoundMinDistance(s, 10)");
            sb.AppendLine("    setSoundMaxDistance(s, 95)");
            sb.AppendLine("    setSoundVolume(s, vol or 0.75)");
            sb.AppendLine("    if speed then setSoundSpeed(s, speed) end");
            sb.AppendLine("  end");
            sb.AppendLine("end");
            sb.AppendLine();
            sb.AppendLine("addEventHandler(\"onClientRender\", root, function()");
            sb.AppendLine("  if not next(SOUND_MODELS) then return end");
            sb.AppendLine("  local myVeh = getPedOccupiedVehicle(localPlayer)");
            sb.AppendLine("  local mySpec = myVeh and isElement(myVeh) and SOUND_MODELS[getElementModel(myVeh)] or nil");
            sb.AppendLine("  setVanillaAudioMuted(mySpec ~= nil and getVehicleEngineState(myVeh) ~= false, mySpec ~= nil and mySpec.horn ~= nil)");
            sb.AppendLine("  local seen = {}");
            sb.AppendLine("  for _, veh in ipairs(getElementsByType(\"vehicle\", root, true)) do");
            sb.AppendLine("    local spec = SOUND_MODELS[getElementModel(veh)]");
            sb.AppendLine("    if spec and getVehicleEngineState(veh) ~= false then");
            sb.AppendLine("      seen[veh] = true");
            sb.AppendLine("      local st = vehAudioState[veh]");
            sb.AppendLine("      if not st then");
            sb.AppendLine("        st = { loops = {}, rpm = 0.08, revHold = 0, gear = 1, wasAccel = false, fxTick = 0 }");
            sb.AppendLine("        local x, y, z = getElementPosition(veh)");
            sb.AppendLine("        for _, key in ipairs({ \"engine_idle\", \"engine_low\", \"engine_mid\", \"engine_high\" }) do");
            sb.AppendLine("          local path = spec[key]");
            sb.AppendLine("          if path and fileExists(path) then");
            sb.AppendLine("            local s = playSound3D(path, x, y, z, true)");
            sb.AppendLine("            if s then");
            sb.AppendLine("              attachElements(s, veh)");
            sb.AppendLine("              setSoundMinDistance(s, 12)");
            sb.AppendLine("              setSoundMaxDistance(s, 110)");
            sb.AppendLine("              if veh == myVeh and setSoundPanningEnabled then pcall(setSoundPanningEnabled, s, false) end");
            sb.AppendLine("              setSoundVolume(s, key == \"engine_idle\" and 0.70 or 0)");
            sb.AppendLine("              st.loops[key] = s");
            sb.AppendLine("            end");
            sb.AppendLine("          end");
            sb.AppendLine("        end");
            sb.AppendLine("        st.gear = math.max(1, getVehicleCurrentGear(veh) or 1)");
            sb.AppendLine("        vehAudioState[veh] = st");
            sb.AppendLine("      end");
            sb.AppendLine("      local vx, vy, vz = getElementVelocity(veh)");
            sb.AppendLine("      local kmh = math.sqrt(vx * vx + vy * vy + vz * vz) * 180");
            sb.AppendLine("      local gear = math.max(1, getVehicleCurrentGear(veh) or 1)");
            sb.AppendLine("      local driver = getVehicleController(veh)");
            sb.AppendLine("      local accel = driver and isElement(driver) and getElementType(driver) == \"player\" and getPedControlState(driver, \"accelerate\") or false");
            sb.AppendLine("      if kmh < 7 and accel then");
            sb.AppendLine("        st.revHold = math.min(0.82, st.revHold + 0.032)");
            sb.AppendLine("      else");
            sb.AppendLine("        st.revHold = math.max(0, st.revHold - 0.04)");
            sb.AppendLine("      end");
            sb.AppendLine("      local gearFloor = (gear - 1) * 26");
            sb.AppendLine("      local gearSpan = 42 + gear * 12");
            sb.AppendLine("      local gearRatio = math.min(1.0, math.max(0.0, (kmh - gearFloor * 0.45) / gearSpan))");
            sb.AppendLine("      local targetRpm = math.min(1.0, math.max(0.05, gearRatio * 0.85 + st.revHold * 0.65 + (accel and 0.12 or 0)))");
            sb.AppendLine("      st.rpm = st.rpm + (targetRpm - st.rpm) * 0.14");
            sb.AppendLine("      local r = st.rpm");
            sb.AppendLine("      local idleW = math.max(0, 1.0 - r * 3.4)");
            sb.AppendLine("      local lowW  = math.max(0, 1.0 - math.abs(r - 0.28) * 3.3)");
            sb.AppendLine("      local midW  = math.max(0, 1.0 - math.abs(r - 0.58) * 3.1)");
            sb.AppendLine("      local highW = math.max(0, (r - 0.56) / 0.44)");
            sb.AppendLine("      local sumW = idleW + lowW + midW + highW");
            sb.AppendLine("      if sumW < 0.001 then sumW = 1 end");
            sb.AppendLine("      local master = accel and 0.90 or 0.72");
            sb.AppendLine("      if st.loops.engine_idle then setSoundVolume(st.loops.engine_idle, (idleW / sumW) * master); setSoundSpeed(st.loops.engine_idle, 0.94 + r * 0.28) end");
            sb.AppendLine("      if st.loops.engine_low  then setSoundVolume(st.loops.engine_low,  (lowW  / sumW) * master); setSoundSpeed(st.loops.engine_low,  0.88 + r * 0.34) end");
            sb.AppendLine("      if st.loops.engine_mid  then setSoundVolume(st.loops.engine_mid,  (midW  / sumW) * master); setSoundSpeed(st.loops.engine_mid,  0.86 + r * 0.36) end");
            sb.AppendLine("      if st.loops.engine_high then setSoundVolume(st.loops.engine_high, (highW / sumW) * master); setSoundSpeed(st.loops.engine_high, 0.86 + r * 0.38) end");
            sb.AppendLine("      local now = getTickCount()");
            sb.AppendLine("      if gear > st.gear and kmh > 18 and now - st.fxTick > 300 then");
            sb.AppendLine("        st.fxTick = now");
            sb.AppendLine("        playOneShotOnVehicle(veh, spec.gear, 0.65, 1.0)");
            sb.AppendLine("        playOneShotOnVehicle(veh, spec.turbo, 0.55, 1.02)");
            sb.AppendLine("      elseif st.wasAccel and not accel and r > 0.52 and now - st.fxTick > 450 then");
            sb.AppendLine("        st.fxTick = now");
            sb.AppendLine("        playOneShotOnVehicle(veh, spec.turbo, 0.55, 1.0)");
            sb.AppendLine("        playOneShotOnVehicle(veh, spec.backfire, 0.72, 1.0)");
            sb.AppendLine("      end");
            sb.AppendLine("      st.gear = gear");
            sb.AppendLine("      st.wasAccel = accel");
            sb.AppendLine("      if spec.horn and fileExists(spec.horn) then");
            sb.AppendLine("        local honk = (driver == localPlayer) and getPedControlState(localPlayer, \"horn\")");
            sb.AppendLine("        if honk and not isElement(st.horn) then");
            sb.AppendLine("          local x, y, z = getElementPosition(veh)");
            sb.AppendLine("          st.horn = playSound3D(spec.horn, x, y, z, true)");
            sb.AppendLine("          if st.horn then attachElements(st.horn, veh); setSoundMinDistance(st.horn, 12); setSoundMaxDistance(st.horn, 95); setSoundVolume(st.horn, 0.80) end");
            sb.AppendLine("        elseif not honk and isElement(st.horn) then");
            sb.AppendLine("          destroyElement(st.horn); st.horn = nil");
            sb.AppendLine("        end");
            sb.AppendLine("      end");
            sb.AppendLine("    end");
            sb.AppendLine("  end");
            sb.AppendLine("  for veh in pairs(vehAudioState) do");
            sb.AppendLine("    if not seen[veh] or not isElement(veh) then stopVehicleAudio(veh) end");
            sb.AppendLine("  end");
            sb.AppendLine("end)");
            sb.AppendLine();
            sb.AppendLine("addEventHandler(\"onClientElementDestroy\", root, function() if vehAudioState[source] then stopVehicleAudio(source) end end)");
            sb.AppendLine("addEventHandler(\"onClientElementStreamOut\", root, function() if vehAudioState[source] then stopVehicleAudio(source) end end)");
        }

        private static void AddTextZipEntry(ZipArchive zip, string entryName, string content)
        {
            var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
            using var writer = new StreamWriter(entry.Open(), new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            writer.Write(content);
        }

        private static string EscapeLua(string s) =>
            (s ?? string.Empty).Replace("\\", "/").Replace("\"", "\\\"");

        private async Task HandleDownloadReportAsync(HttpContext ctx)
        {
            string jobId = ctx.Request.RouteValues["jobId"]?.ToString();
            if (string.IsNullOrEmpty(jobId) || !_jobs.TryGetValue(jobId, out var state) || state.Report == null)
            {
                ctx.Response.StatusCode = 404;
                await ctx.Response.WriteAsync("Report not found.");
                return;
            }

            ctx.Response.ContentType = "application/json";
            ctx.Response.Headers["Content-Disposition"] = $"attachment; filename=\"batch-report_{jobId.Substring(0, 8)}.json\"";
            await WriteJsonAsync(ctx, state.Report);
        }

        private async Task HandlePreviewDffAsync(HttpContext ctx)
        {
            string jobId = ctx.Request.RouteValues["jobId"]?.ToString();
            string relPath = ctx.Request.RouteValues["relPath"]?.ToString();
            if (string.IsNullOrEmpty(jobId) || string.IsNullOrEmpty(relPath) || !_jobs.TryGetValue(jobId, out var state))
            {
                ctx.Response.StatusCode = 404;
                return;
            }

            string cleanRel = SanitizeRelativePath(relPath);
            string fullPath = Path.GetFullPath(Path.Combine(state.OutputDir, cleanRel));
            string fullRoot = Path.GetFullPath(state.OutputDir);
            if (!fullPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase) ||
                !fullPath.EndsWith(".dff", StringComparison.OrdinalIgnoreCase) ||
                !File.Exists(fullPath))
            {
                ctx.Response.StatusCode = 404;
                return;
            }

            var dff = Core.RenderWare.DffReader.ReadAndValidate(fullPath);
            var frameWorlds = new System.Numerics.Vector3[dff.Frames.Count];
            var frameDone = new bool[dff.Frames.Count];
            System.Numerics.Vector3 GetFramePos(int idx)
            {
                if (idx < 0 || idx >= dff.Frames.Count) return System.Numerics.Vector3.Zero;
                if (frameDone[idx]) return frameWorlds[idx];
                var f = dff.Frames[idx];
                frameWorlds[idx] = f.Position + (f.ParentIndex >= 0 && f.ParentIndex != idx ? GetFramePos(f.ParentIndex) : System.Numerics.Vector3.Zero);
                frameDone[idx] = true;
                return frameWorlds[idx];
            }
            for (int fi = 0; fi < dff.Frames.Count; fi++) GetFramePos(fi);

            var positions = new List<float>();
            var triangles = new List<int>();
            int vertBase = 0;
            const int maxPreviewTris = 15000;
            int totalTris = 0;

            for (int gi = 0; gi < dff.Geometries.Count; gi++)
            {
                var g = dff.Geometries[gi];
                var atomic = dff.Atomics.Find(a => a.GeometryIndex == gi);
                var offset = (atomic != null && atomic.FrameIndex >= 0 && atomic.FrameIndex < frameWorlds.Length)
                    ? frameWorlds[atomic.FrameIndex]
                    : System.Numerics.Vector3.Zero;

                foreach (var v in g.Vertices)
                {
                    positions.Add(v.Position.X + offset.X);
                    positions.Add(v.Position.Y + offset.Y);
                    positions.Add(v.Position.Z + offset.Z);
                }

                int step = g.Triangles.Count > maxPreviewTris ? Math.Max(1, g.Triangles.Count / maxPreviewTris) : 1;
                for (int i = 0; i < g.Triangles.Count && totalTris < maxPreviewTris; i += step)
                {
                    var t = g.Triangles[i];
                    triangles.Add(vertBase + t.A);
                    triangles.Add(vertBase + t.B);
                    triangles.Add(vertBase + t.C);
                    totalTris++;
                }
                vertBase += g.Vertices.Count;
            }

            await WriteJsonAsync(ctx, new
            {
                name = Path.GetFileName(fullPath),
                totalVertices = dff.TotalVertices,
                totalTriangles = dff.TotalTriangles,
                boundsMin = dff.OverallBounds != null ? new[] { dff.OverallBounds.Min.X, dff.OverallBounds.Min.Y, dff.OverallBounds.Min.Z } : new[] { 0f, 0f, 0f },
                boundsMax = dff.OverallBounds != null ? new[] { dff.OverallBounds.Max.X, dff.OverallBounds.Max.Y, dff.OverallBounds.Max.Z } : new[] { 0f, 0f, 0f },
                positions,
                triangles
            });
        }

        private async Task HandleDownloadSingleFileAsync(HttpContext ctx)
        {
            string jobId = ctx.Request.RouteValues["jobId"]?.ToString();
            string relPath = ctx.Request.RouteValues["relPath"]?.ToString();
            if (string.IsNullOrEmpty(jobId) || string.IsNullOrEmpty(relPath) || !_jobs.TryGetValue(jobId, out var state))
            {
                ctx.Response.StatusCode = 404;
                return;
            }

            string cleanRel = SanitizeRelativePath(relPath);
            string fullPath = Path.GetFullPath(Path.Combine(state.OutputDir, cleanRel));
            string fullRoot = Path.GetFullPath(state.OutputDir);
            if (!fullPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase) ||
                !AllowedOutputExts.Contains(Path.GetExtension(fullPath)) ||
                !File.Exists(fullPath))
            {
                ctx.Response.StatusCode = 404;
                return;
            }

            ctx.Response.ContentType = "application/octet-stream";
            ctx.Response.Headers["Content-Disposition"] = $"attachment; filename=\"{Path.GetFileName(fullPath)}\"";
            await ctx.Response.SendFileAsync(fullPath);
        }

        private async Task HandleAcConvertAsync(HttpContext ctx)
        {
            if (!ctx.Request.HasFormContentType)
            {
                ctx.Response.StatusCode = 400;
                await ctx.Response.WriteAsync("Expected multipart/form-data upload.");
                return;
            }

            var form = await ctx.Request.ReadFormAsync();
            if (form.Files.Count == 0)
            {
                ctx.Response.StatusCode = 400;
                await ctx.Response.WriteAsync("Upload a .kn5 file (and optional external skin/texture files).");
                return;
            }

            var cfg = ParseConfigFromForm(form);
            bool dryRun = string.Equals(form["dryRun"], "true", StringComparison.OrdinalIgnoreCase);
            bool skipBlurMeshes = !bool.TryParse(form["skipBlurMeshes"], out bool sb) || sb;
            bool rightHandDrive = bool.TryParse(form["rightHandDrive"], out bool rhd) && rhd;

            string jobId = Guid.NewGuid().ToString("N");
            string workDir = Path.Combine(Path.GetTempPath(), "gta5tomta_web", jobId);
            string inputDir = Path.Combine(workDir, "input");
            string outputDir = Path.Combine(workDir, "output");
            Directory.CreateDirectory(inputDir);
            Directory.CreateDirectory(outputDir);

            try
            {
                int savedCount = 0;
                foreach (var file in form.Files)
                {
                    if (file.Length <= 0) continue;
                    string rel = SanitizeRelativePath(file.FileName);
                    if (string.IsNullOrEmpty(rel)) rel = Path.GetFileName(file.FileName);
                    if (string.IsNullOrEmpty(rel)) continue;
                    string dest = Path.Combine(inputDir, rel);
                    Directory.CreateDirectory(Path.GetDirectoryName(dest) ?? inputDir);
                    using (var fs = File.Create(dest))
                    {
                        await file.CopyToAsync(fs);
                    }
                    savedCount++;
                }

                string kn5Path = Core.AssettoCorsa.Kn5Reader.PickPrimaryKn5File(inputDir);
                if (string.IsNullOrEmpty(kn5Path))
                {
                    ctx.Response.StatusCode = 400;
                    await ctx.Response.WriteAsync("No .kn5 Assetto Corsa file found in upload.");
                    return;
                }

                var sw = System.Diagnostics.Stopwatch.StartNew();
                var extTextures = EditorSceneService.LoadAcExternalTextures(inputDir);
                var kn5 = Core.AssettoCorsa.Kn5Reader.ReadFile(kn5Path);
                string baseName = SanitizeRelativePath(Path.GetFileNameWithoutExtension(kn5Path)).Replace('\\', '_').Replace('/', '_');
                if (string.IsNullOrWhiteSpace(baseName)) baseName = "ac_vehicle";
                string outName = $"{cfg.OutputPrefix}{baseName}{cfg.OutputSuffix}";

                var conv = Core.AssettoCorsa.AcVehicleConverter.ConvertKn5ToVehicle(
                    kn5, outName, cfg, extTextures, skipBlurMeshes, rightHandDrive);
                var assetReport = Core.AssettoCorsa.AcVehicleConverter.WriteConvertedVehicle(
                    conv, outputDir, outName, cfg, dryRun);

                string bankPath = Core.AssettoCorsa.FmodBankExtractor.FindBankFile(inputDir);
                if (!string.IsNullOrEmpty(bankPath))
                {
                    if (cfg.IncludeVehicleSounds)
                    {
                        if (dryRun)
                        {
                            assetReport.Logs.Add($"FMOD .bank detected: {Path.GetFileName(bankPath)} (audio extraction enabled on export).");
                        }
                        else
                        {
                            assetReport.SoundFiles = Core.AssettoCorsa.FmodBankExtractor.ExtractRoleSoundsToDirectory(
                                bankPath, outputDir, outName, assetReport.Logs, assetReport.Warnings);
                        }
                    }
                    else
                    {
                        assetReport.Logs.Add($"FMOD .bank detected ({Path.GetFileName(bankPath)}), skipped because IncludeVehicleSounds is disabled.");
                    }
                }

                sw.Stop();
                var batchReport = new BatchReport
                {
                    TotalJobs = 1,
                    Succeeded = assetReport.Status == AssetStatus.Success || assetReport.Status == AssetStatus.DryRun ? 1 : 0,
                    Failed = assetReport.Status == AssetStatus.Failed ? 1 : 0,
                    TotalElapsedMs = sw.Elapsed.TotalMilliseconds
                };
                batchReport.Assets.Add(assetReport);

                await FinalizeAndWriteJobResponseAsync(ctx, jobId, workDir, outputDir, savedCount, dryRun, batchReport);
            }
            catch (Exception ex)
            {
                ctx.Response.StatusCode = 500;
                await WriteJsonAsync(ctx, new { error = ex.Message });
            }
        }

        private async Task HandleAcInspectAsync(HttpContext ctx)
        {
            if (!ctx.Request.HasFormContentType)
            {
                ctx.Response.StatusCode = 400;
                await ctx.Response.WriteAsync("Expected multipart/form-data upload.");
                return;
            }

            var form = await ctx.Request.ReadFormAsync();
            if (form.Files.Count == 0)
            {
                ctx.Response.StatusCode = 400;
                await ctx.Response.WriteAsync("Upload a .kn5 file to inspect in the 3D Editor.");
                return;
            }

            var cfg = ParseConfigFromForm(form);
            bool skipBlurMeshes = !bool.TryParse(form["skipBlurMeshes"], out bool sb) || sb;
            bool rightHandDrive = bool.TryParse(form["rightHandDrive"], out bool rhd) && rhd;

            string sessionId = Guid.NewGuid().ToString("N");
            string workDir = Path.Combine(Path.GetTempPath(), "gta5tomta_editor", sessionId);
            string inputDir = Path.Combine(workDir, "input");
            Directory.CreateDirectory(inputDir);

            try
            {
                foreach (var file in form.Files)
                {
                    if (file.Length <= 0) continue;
                    string rel = SanitizeRelativePath(file.FileName);
                    if (string.IsNullOrEmpty(rel)) rel = Path.GetFileName(file.FileName);
                    if (string.IsNullOrEmpty(rel)) continue;
                    string dest = Path.Combine(inputDir, rel);
                    Directory.CreateDirectory(Path.GetDirectoryName(dest) ?? inputDir);
                    using (var fs = File.Create(dest))
                    {
                        await file.CopyToAsync(fs);
                    }
                }

                var session = EditorSceneService.InspectAssettoCorsaWorkspace(
                    sessionId, inputDir, workDir, cfg, skipBlurMeshes, rightHandDrive);
                _editorSessions[sessionId] = session;
                await WriteJsonAsync(ctx, session.Metadata);
            }
            catch (Exception ex)
            {
                ctx.Response.StatusCode = 500;
                await WriteJsonAsync(ctx, new { error = ex.Message });
            }
        }

        private sealed class EditorReoptimizeRequest
        {
            public ConversionConfig Config { get; set; }
            public bool? AcSkipBlurMeshes { get; set; }
            public bool? AcRightHandDrive { get; set; }
        }

        private async Task HandleEditorReoptimizeAsync(HttpContext ctx)
        {
            string sessionId = ctx.Request.RouteValues["sessionId"]?.ToString();
            if (string.IsNullOrEmpty(sessionId) || !_editorSessions.TryGetValue(sessionId, out var session))
            {
                ctx.Response.StatusCode = 404;
                await WriteJsonAsync(ctx, new { error = "Editor session not found or expired." });
                return;
            }

            try
            {
                var req = await JsonSerializer.DeserializeAsync<EditorReoptimizeRequest>(ctx.Request.Body, new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true
                });
                var cfg = req?.Config ?? session.InitialConfig ?? new ConversionConfig();
                var meta = EditorSceneService.ReoptimizeSession(session, cfg, req?.AcSkipBlurMeshes, req?.AcRightHandDrive);
                await WriteJsonAsync(ctx, meta);
            }
            catch (Exception ex)
            {
                ctx.Response.StatusCode = 500;
                await WriteJsonAsync(ctx, new { error = ex.Message });
            }
        }

        private async Task HandleEditorTextureUploadAsync(HttpContext ctx)
        {
            string sessionId = ctx.Request.RouteValues["sessionId"]?.ToString();
            if (string.IsNullOrEmpty(sessionId) || !_editorSessions.TryGetValue(sessionId, out var session))
            {
                ctx.Response.StatusCode = 404;
                await WriteJsonAsync(ctx, new { error = "Editor session not found." });
                return;
            }
            if (!int.TryParse(ctx.Request.RouteValues["archIdx"]?.ToString(), out int archIdx) ||
                !int.TryParse(ctx.Request.RouteValues["matIdx"]?.ToString(), out int matIdx))
            {
                ctx.Response.StatusCode = 400;
                await WriteJsonAsync(ctx, new { error = "Invalid material target indices." });
                return;
            }

            try
            {
                var form = await ctx.Request.ReadFormAsync();
                var file = form.Files.Count > 0 ? form.Files[0] : null;
                if (file == null || file.Length <= 0)
                {
                    ctx.Response.StatusCode = 400;
                    await WriteJsonAsync(ctx, new { error = "No texture file uploaded." });
                    return;
                }
                using var ms = new MemoryStream();
                await file.CopyToAsync(ms);
                string normName = EditorSceneService.ReplaceMaterialTexture(
                    session, archIdx, matIdx, file.FileName, ms.ToArray());
                await WriteJsonAsync(ctx, new { ok = true, textureName = normName });
            }
            catch (Exception ex)
            {
                ctx.Response.StatusCode = 500;
                await WriteJsonAsync(ctx, new { error = ex.Message });
            }
        }

        private static ConversionConfig ParseConfigFromForm(IFormCollection form)
        {
            var cfg = new ConversionConfig { EnableCache = false };
            if (int.TryParse(form["maxTextureSize"], out int maxTex) && maxTex >= 16)
                cfg.MaxTextureSize = maxTex;
            if (bool.TryParse(form["forcePowerOfTwo"], out bool pot))
                cfg.ForcePowerOfTwo = pot;
            if (Enum.TryParse<TextureQualityMode>(form["textureQuality"], true, out var texQual))
                cfg.TextureQuality = texQual;
            if (int.TryParse(form["polyBudget"], out int poly) && poly >= 0)
                cfg.PolyBudget = poly;
            if (Enum.TryParse<TargetLodLevel>(form["targetLod"], true, out var lod))
                cfg.TargetLod = lod;
            if (Enum.TryParse<VehicleConversionMode>(form["vehicleMode"], true, out var vehMode))
                cfg.VehicleMode = vehMode;
            if (Enum.TryParse<DecimationPreset>(form["vehicleDecimation"], true, out var vehDec))
                cfg.VehicleDecimation = vehDec;
            if (bool.TryParse(form["embedVehicleCollision"], out bool embedCol))
                cfg.EmbedVehicleCollision = embedCol;
            if (bool.TryParse(form["exportVehicle2dfxLights"], out bool export2dfx))
                cfg.ExportVehicle2dfxLights = export2dfx;
            if (Enum.TryParse<CollisionMode>(form["collisionMode"], true, out var colMode))
                cfg.CollisionMode = colMode;
            if (Enum.TryParse<PivotMode>(form["pivotMode"], true, out var pivotMode))
                cfg.PivotMode = pivotMode;
            if (float.TryParse(form["scaleFactor"], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float scale) && scale > 0f)
                cfg.ScaleFactor = scale;
            if (!string.IsNullOrEmpty(form["outputPrefix"]))
                cfg.OutputPrefix = form["outputPrefix"].ToString();
            if (!string.IsNullOrEmpty(form["outputSuffix"]))
                cfg.OutputSuffix = form["outputSuffix"].ToString();
            if (bool.TryParse(form["generateMipmaps"], out bool mips))
                cfg.GenerateMipmaps = mips;
            if (bool.TryParse(form["verifyNormals"], out bool vn))
                cfg.VerifyNormals = vn;
            if (bool.TryParse(form["autoFlipInvertedNormals"], out bool flip))
                cfg.AutoFlipInvertedNormals = flip;
            if (bool.TryParse(form["weldVertices"], out bool weld))
                cfg.WeldVertices = weld;
            if (bool.TryParse(form["resolveSharedTextures"], out bool shared))
                cfg.ResolveSharedTextures = shared;
            if (bool.TryParse(form["allowTextureStandIns"], out bool standIns))
                cfg.AllowTextureStandIns = standIns;
            if (bool.TryParse(form["enableDayNightLighting"], out bool dayNight))
                cfg.EnableDayNightLighting = dayNight;
            if (float.TryParse(form["nightLightScale"], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float nScale))
                cfg.NightLightScale = nScale;
            if (bool.TryParse(form["optimizeDff"], out bool optDff))
                cfg.OptimizeDff = optDff;
            if (bool.TryParse(form["skipLodAssets"], out bool skipLod))
                cfg.SkipLodAssets = skipLod;
            if (bool.TryParse(form["skipStandaloneTexturesAndCollisions"], out bool skipOrphan))
                cfg.SkipStandaloneTexturesAndCollisions = skipOrphan;
            if (bool.TryParse(form["mergeYmapEntities"], out bool mergeYmap))
                cfg.MergeYmapEntities = mergeYmap;
            if (int.TryParse(form["ymapMergeTargetChunks"], out int ymapChunks))
                cfg.YmapMergeTargetChunks = ymapChunks;
            if (bool.TryParse(form["skipMergedYmapArchetypes"], out bool skipMerged))
                cfg.SkipMergedYmapArchetypes = skipMerged;
            if (bool.TryParse(form["ymapSafeChunkSplit"], out bool safeSplit))
                cfg.YmapSafeChunkSplit = safeSplit;

            // Vehicle poly / file-size optimization
            if (int.TryParse(form["vehicleTriangleBudget"], out int vehTriBudget) && vehTriBudget >= 0)
                cfg.VehicleTriangleBudget = vehTriBudget;
            if (bool.TryParse(form["compactVehicleTextures"], out bool compactTex))
                cfg.CompactVehicleTextures = compactTex;
            if (bool.TryParse(form["cullHiddenVehicleFacesOnSimplify"], out bool cullHidden))
                cfg.CullHiddenVehicleFacesOnSimplify = cullHidden;
            if (bool.TryParse(form["includeVehicleSounds"], out bool includeSounds))
                cfg.IncludeVehicleSounds = includeSounds;

            // Vehicle gloss / shine / reflection controls
            if (Enum.TryParse<VehicleGlossPreset>(form["vehicleGloss"], true, out var glossPreset))
                cfg.VehicleGloss = glossPreset;
            if (float.TryParse(form["vehicleReflectionIntensity"], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float vRefl))
                cfg.VehicleReflectionIntensity = vRefl;
            if (float.TryParse(form["vehicleSpecularIntensity"], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float vSpec))
                cfg.VehicleSpecularIntensity = vSpec;
            if (float.TryParse(form["vehicleEnvMapIntensity"], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float vEnv))
                cfg.VehicleEnvMapIntensity = vEnv;
            if (float.TryParse(form["vehicleChromeReflection"], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float vChrome))
                cfg.VehicleChromeReflection = vChrome;
            if (float.TryParse(form["vehicleGlassReflection"], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float vGlass))
                cfg.VehicleGlassReflection = vGlass;

            // Extra shared texture directories (semicolon / newline separated)
            if (!string.IsNullOrWhiteSpace(form["sharedYtdDirectories"]))
            {
                var dirs = form["sharedYtdDirectories"].ToString()
                    .Split(new[] { ';', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(s => s.Trim())
                    .Where(s => !string.IsNullOrEmpty(s));
                cfg.SharedYtdDirectories = (cfg.SharedYtdDirectories ?? Array.Empty<string>()).Concat(dirs).ToArray();
            }

            cfg.Validate();
            return cfg;
        }

        private static string SanitizeRelativePath(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            var parts = raw.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries)
                .Where(p => p != "." && p != "..")
                .Select(p =>
                {
                    foreach (char c in Path.GetInvalidFileNameChars())
                        p = p.Replace(c, '_');
                    return p;
                })
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .ToArray();
            return parts.Length == 0 ? string.Empty : Path.Combine(parts);
        }

        private static string ToRelOrNull(string root, string full)
        {
            if (string.IsNullOrEmpty(full) || !File.Exists(full)) return null;
            return Path.GetRelativePath(root, full).Replace('\\', '/');
        }

        private static async Task WriteJsonAsync(HttpContext ctx, object value)
        {
            ctx.Response.ContentType = "application/json; charset=utf-8";
            var opts = new JsonSerializerOptions
            {
                WriteIndented = true,
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase
            };
            opts.Converters.Add(new JsonStringEnumConverter());
            await ctx.Response.WriteAsync(JsonSerializer.Serialize(value, opts));
        }
    }
}
