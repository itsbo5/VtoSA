using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using CodeWalker.GameFiles;
using GTA5toMTA.Core.Collision;
using GTA5toMTA.Core.Config;
using GTA5toMTA.Core.Mesh;
using GTA5toMTA.Core.Parsing;
using GTA5toMTA.Core.RenderWare;
using GTA5toMTA.Core.Reporting;
using GTA5toMTA.Core.Textures;
using GTA5toMTA.Core.Vehicles;

namespace GTA5toMTA.Core.Pipeline
{
    public static class SingleAssetConverter
    {
        public static List<AssetReport> ExecuteJob(
            ConversionJob job,
            string outputRoot,
            ConversionConfig config,
            bool dryRun,
            SharedTexturePool sharedTextures = null)
        {
            var reports = new List<AssetReport>();
            var sw = Stopwatch.StartNew();

            string targetDir = string.IsNullOrEmpty(job.RelativeDirectory)
                ? outputRoot
                : Path.Combine(outputRoot, job.RelativeDirectory);
            string reportDir = Path.Combine(outputRoot, "reports");

            try
            {
                switch (job.PrimaryKind)
                {
                    case SourceAssetKind.Ydr:
                    {
                        var ydr = job.PrimaryRpfEntry != null
                            ? RpfArchiveReader.LoadFromRpfEntry<YdrFile>(job.PrimaryRpfEntry)
                            : Rsc7Parser.LoadYdr(job.PrimaryPath);
                        var ytd = LoadOptionalYtd(job);
                        var ybn = LoadOptionalYbn(job);

                        string outName = config.FormatOutputName(job.BaseName);
                        var report = ConvertDrawableAsset(
                            ydr.Drawable,
                            ydr.Drawable?.Bound,
                            ytd,
                            ybn,
                            outName,
                            job,
                            targetDir,
                            config,
                            dryRun,
                            sharedTextures);
                        reports.Add(report);
                        break;
                    }
                    case SourceAssetKind.Yft:
                    {
                        var yft = job.PrimaryRpfEntry != null
                            ? RpfArchiveReader.LoadFromRpfEntry<YftFile>(job.PrimaryRpfEntry)
                            : Rsc7Parser.LoadYft(job.PrimaryPath);
                        var hiYft = LoadOptionalHiYft(job);
                        var ytd = LoadOptionalYtd(job);
                        var ybn = LoadOptionalYbn(job);

                        string outName = config.FormatOutputName(job.BaseName);
                        bool isVehicle = config.VehicleMode == VehicleConversionMode.ForceVehicle ||
                                         (config.VehicleMode == VehicleConversionMode.Auto && VehicleConverter.IsVehicleFragment(yft.Fragment));

                        if (isVehicle)
                        {
                            var report = ConvertVehicleAsset(
                                yft.Fragment,
                                hiYft?.Fragment,
                                ytd,
                                ybn,
                                outName,
                                job,
                                targetDir,
                                config,
                                dryRun,
                                sharedTextures);
                            reports.Add(report);
                        }
                        else
                        {
                            // Static prop geometry only: use main Drawable (or first DrawableArray fallback)
                            var drawable = yft.Fragment?.Drawable ?? yft.Fragment?.DrawableArray?.data_items?.FirstOrDefault();
                            if (drawable == null)
                                throw new InvalidDataException($"YFT '{job.PrimaryPath}' has no static Drawable.");

                            var embeddedBound = yft.Fragment?.PhysicsLODGroup?.PhysicsLOD1?.Bound ?? drawable.Bound;
                            var report = ConvertDrawableAsset(
                                drawable,
                                embeddedBound,
                                ytd,
                                ybn,
                                outName,
                                job,
                                targetDir,
                                config,
                                dryRun,
                                sharedTextures,
                                yft.Fragment?.LightAttributes?.data_items);
                            reports.Add(report);
                        }
                        break;
                    }
                    case SourceAssetKind.Ydd:
                    {
                        var ydd = job.PrimaryRpfEntry != null
                            ? RpfArchiveReader.LoadFromRpfEntry<YddFile>(job.PrimaryRpfEntry)
                            : Rsc7Parser.LoadYdd(job.PrimaryPath);
                        var ytd = LoadOptionalYtd(job);
                        var ybn = LoadOptionalYbn(job);

                        var drawables = ydd.Drawables;
                        if (drawables == null || drawables.Length == 0)
                            throw new InvalidDataException($"YDD '{job.PrimaryPath}' contains no drawables.");

                        var selectedDrawables = config.SkipLodAssets
                            ? drawables.Where(d => d != null && !AssetDiscovery.IsLodOrHelperName(d.Name)).ToArray()
                            : drawables;
                        if (selectedDrawables.Length == 0)
                            selectedDrawables = new[] { drawables.First(d => d != null) };

                        for (int i = 0; i < selectedDrawables.Length; i++)
                        {
                            var d = selectedDrawables[i];
                            if (d == null) continue;
                            string dName = CleanDrawableName(d.Name, selectedDrawables.Length == 1 ? job.BaseName : $"{job.BaseName}_{i}");
                            string outName = config.FormatOutputName(dName);
                            var report = ConvertDrawableAsset(
                                d,
                                d.Bound,
                                ytd,
                                ybn,
                                outName,
                                job,
                                targetDir,
                                config,
                                dryRun,
                                sharedTextures);
                            reports.Add(report);
                        }
                        break;
                    }
                    case SourceAssetKind.Ytd:
                    {
                        var ytd = job.PrimaryRpfEntry != null
                            ? RpfArchiveReader.LoadFromRpfEntry<YtdFile>(job.PrimaryRpfEntry)
                            : Rsc7Parser.LoadYtd(job.PrimaryPath);
                        string outName = config.FormatOutputName(job.BaseName);
                        reports.Add(ConvertStandaloneYtd(ytd, outName, job, targetDir, config, dryRun));
                        break;
                    }
                    case SourceAssetKind.Ybn:
                    {
                        var ybn = job.PrimaryRpfEntry != null
                            ? RpfArchiveReader.LoadFromRpfEntry<YbnFile>(job.PrimaryRpfEntry)
                            : Rsc7Parser.LoadYbn(job.PrimaryPath);
                        string outName = config.FormatOutputName(job.BaseName);
                        reports.Add(ConvertStandaloneYbn(ybn, outName, job, targetDir, config, dryRun));
                        break;
                    }
                }
            }
            catch (AssetProtectionException ex)
            {
                sw.Stop();
                var r = CreateBaseReport(config.FormatOutputName(job.BaseName), job);
                r.Status = AssetStatus.SkippedProtected;
                r.Errors.Add(ex.Message);
                r.ElapsedMs = sw.Elapsed.TotalMilliseconds;
                reports.Add(r);
            }
            catch (Exception ex)
            {
                sw.Stop();
                var r = CreateBaseReport(config.FormatOutputName(job.BaseName), job);
                r.Status = AssetStatus.Failed;
                r.Errors.Add($"{ex.GetType().Name}: {ex.Message}");
                r.ElapsedMs = sw.Elapsed.TotalMilliseconds;
                reports.Add(r);
            }

            if (!dryRun)
            {
                foreach (var r in reports)
                {
                    string safeName = SanitizeFileName($"{(string.IsNullOrEmpty(job.RelativeDirectory) ? "" : job.RelativeDirectory.Replace(Path.DirectorySeparatorChar, '_') + "_")}{r.AssetName}");
                    r.WriteToDisk(reportDir, safeName);
                }
            }

            return reports;
        }

        private static AssetReport ConvertDrawableAsset(
            DrawableBase drawable,
            Bounds embeddedBounds,
            YtdFile pairedYtd,
            YbnFile pairedYbn,
            string outName,
            ConversionJob job,
            string targetDir,
            ConversionConfig config,
            bool dryRun,
            SharedTexturePool sharedTextures,
            LightAttributes[] extraLights = null)
        {
            var sw = Stopwatch.StartNew();
            var report = CreateBaseReport(outName, job);

            // GTA V lights of the drawable (or its fragment), in source mesh space
            var lights = new List<GTA5toMTA.Core.Lighting.SceneLight>();
            foreach (var a in ((drawable as Drawable)?.LightAttributes?.data_items ?? extraLights ?? Array.Empty<LightAttributes>()))
                if (a != null) lights.Add(GTA5toMTA.Core.Lighting.SceneLight.FromGtaV(a, outName));

            // 1. Extract and process static mesh (selected LOD)
            var rawMesh = MeshExtractor.ExtractStaticMesh(drawable, outName, config.TargetLod, config.DecalLift);
            var processedMesh = MeshProcessor.Process(rawMesh, config, out var meshWarnings, lights, report.Logs);
            var outLights = MeshProcessor.TransformLightsLikeMesh(lights, config.ScaleFactor, processedMesh.AppliedPivotOffset);
            report.Warnings.AddRange(meshWarnings);
            report.SourceBounds = BoundingBoxDto.From(processedMesh.SourceBounds);

            // 2. Gather textures (embedded ShaderGroup.TextureDictionary + paired .ytd + shared pool fallback)
            var nameMapper = new TextureNameMapper();
            var sourceTextures = CollectTextures(drawable.ShaderGroup?.TextureDictionary, pairedYtd?.TextureDict);
            var presentNames = new HashSet<string>(
                sourceTextures.Select(t => (t.Name ?? string.Empty).Trim()),
                StringComparer.OrdinalIgnoreCase);

            if (config.ResolveSharedTextures && sharedTextures != null)
            {
                foreach (var mat in processedMesh.Materials)
                {
                    if (string.IsNullOrWhiteSpace(mat.DiffuseTextureName)) continue;
                    string texKey = mat.DiffuseTextureName.Trim();
                    if (presentNames.Contains(texKey)) continue;
                    if (sharedTextures.TryResolve(texKey, out var sharedTex, out var matchedVia))
                    {
                        string resolvedName = (sharedTex.Name ?? texKey).Trim();
                        mat.DiffuseTextureName = resolvedName;
                        if (presentNames.Add(resolvedName))
                            sourceTextures.Add(sharedTex);
                        report.Logs.Add($"Resolved missing texture '{texKey}' -> '{resolvedName}' from shared .ytd ({matchedVia}).");
                    }
                }
            }

            if (config.PackOnlyReferencedTextures)
            {
                var referenced = new HashSet<string>(
                    processedMesh.Materials.Where(m => !string.IsNullOrWhiteSpace(m.DiffuseTextureName)).Select(m => m.DiffuseTextureName.Trim()),
                    StringComparer.OrdinalIgnoreCase);
                int before = sourceTextures.Count;
                sourceTextures = sourceTextures.Where(t => referenced.Contains((t.Name ?? string.Empty).Trim())).ToList();
                if (sourceTextures.Count < before)
                    report.Logs.Add($"Packed {sourceTextures.Count} referenced texture(s); skipped {before - sourceTextures.Count} unreferenced.");
            }

            var convertedTextures = DecalTextures.ConvertAll(sourceTextures, processedMesh.Materials, nameMapper, config, report.Warnings, report.Logs, rawMesh.SkippedDecalTriangles, rawMesh.LiftedDecalVertices);
            var convertedNames = new HashSet<string>(convertedTextures.Select(t => (t.OriginalName ?? "").Trim()), StringComparer.OrdinalIgnoreCase);
            var standIns = MissingTextures.Resolve(outName, processedMesh.Materials, convertedNames, nameMapper, config, report.Warnings);
            convertedTextures.AddRange(standIns);
            report.TextureStandIns = standIns.Count;

            // Update DFF material diffuse texture references to lowercase <=31 unique TXD names
            foreach (var mat in processedMesh.Materials)
            {
                if (!string.IsNullOrEmpty(mat.DiffuseTextureName))
                {
                    string orig = mat.DiffuseTextureName;
                    mat.DiffuseTextureName = nameMapper.ResolveForDff(orig);
                    if (!string.Equals(orig, mat.DiffuseTextureName, StringComparison.Ordinal))
                    {
                        report.Logs.Add($"Updated DFF material texture ref '{orig}' -> '{mat.DiffuseTextureName}'.");
                    }
                }
            }

            // 3. Split mesh to respect 65535 vertices per Geometry
            var parts = MeshSplitter.SplitByVertexLimit(processedMesh);
            if (parts.Count > 1)
                report.Logs.Add($"Split mesh into {parts.Count} geometry parts to stay within 65535 vertices/geometry.");
            ColorAudit.Run(outName, parts, report);

            // 4. Optional collision
            ColModelData colModel = null;
            if (config.CollisionMode != CollisionMode.Disabled)
            {
                Bounds activeBounds = pairedYbn?.Bounds ?? embeddedBounds;
                colModel = ColConverter.Convert(activeBounds, processedMesh, outName, config, report.Warnings);
            }

            if (dryRun)
            {
                sw.Stop();
                report.Status = AssetStatus.DryRun;
                report.VertexCount = parts.Sum(p => p.Vertices.Count);
                report.PolyCount = parts.Sum(p => p.Triangles.Count);
                report.GeometryPartCount = parts.Count;
                report.TextureCount = convertedTextures.Count;
                report.Logs.Add("[DRY-RUN] Skipped writing output files.");
                report.ElapsedMs = sw.Elapsed.TotalMilliseconds;
                return report;
            }

            // 5. Write .dff, .txd (if textures exist), .col (if enabled & generated)
            string dffPath = Path.Combine(targetDir, $"{outName}.dff");
            var fx = config.ExportBuilding2dfx && outLights.Count > 0 ? outLights.Select(GTA5toMTA.Core.Lighting.LightOutput.To2dfx).ToList() : null;
            DffWriter.WriteFile(dffPath, parts, outName, config.OptimizeDff, fx, config.WriteBuildingDnPipeline);
            report.DffPath = dffPath;
            if (fx != null) report.Logs.Add($"Wrote {fx.Count} 2DFX light(s) from the drawable's GTA V lights.");

            string txdPath = null;
            if (convertedTextures.Count > 0)
            {
                txdPath = Path.Combine(targetDir, $"{outName}.txd");
                TxdWriter.WriteFile(txdPath, convertedTextures);
                report.TxdPath = txdPath;
            }

            string colPath = null;
            if (colModel != null)
            {
                colPath = Path.Combine(targetDir, $"{outName}.col");
                Col3Writer.WriteFile(colPath, colModel);
                report.ColPath = colPath;
                foreach (var limitWarning in GTA5toMTA.Core.Collision.ColChecks.Limits(colModel)) report.Warnings.Add($"Collision '{outName}': {limitWarning}");
                if (config.WriteCollisionPreview) GTA5toMTA.Core.Collision.ColChecks.WriteObj(colModel, colPath + ".obj");
            }

            // 6. Self-check outputs
            AssetValidator.ValidateOutputs(report, processedMesh.SourceBounds, dffPath, txdPath, colPath);

            sw.Stop();
            report.Status = report.SelfCheckPassed ? AssetStatus.Success : AssetStatus.Failed;
            report.ElapsedMs = sw.Elapsed.TotalMilliseconds;
            return report;
        }

        private static AssetReport ConvertVehicleAsset(
            FragType mainFrag,
            FragType hiFrag,
            YtdFile pairedYtd,
            YbnFile pairedYbn,
            string outName,
            ConversionJob job,
            string targetDir,
            ConversionConfig config,
            bool dryRun,
            SharedTexturePool sharedTextures)
        {
            var sw = Stopwatch.StartNew();
            var report = CreateBaseReport(outName, job);
            report.IsVehicle = true;

            var cutouts = FindCutoutTextures(CollectTextures(mainFrag?.Drawable?.ShaderGroup?.TextureDictionary, pairedYtd?.TextureDict)
                .Concat(CollectTextures(hiFrag?.Drawable?.ShaderGroup?.TextureDictionary, null)), report.Logs);
            string FileLabel(string p) => string.IsNullOrEmpty(p) ? null : Path.GetFileName(p.Contains("::") ? p.Substring(p.LastIndexOf("::", StringComparison.Ordinal) + 2) : p);
            var vehResult = VehicleConverter.ConvertVehicle(mainFrag, hiFrag, outName, config, cutouts,
                FileLabel(job?.PrimaryPath), FileLabel(job?.PairedHiYftPath));
            report.Warnings.AddRange(vehResult.Warnings);
            report.Logs.AddRange(vehResult.Logs);
            report.Logs.AddRange(vehResult.GeometryTrace.Select(t => "[geometry] " + t));
            report.SourceBounds = BoundingBoxDto.From(vehResult.OverallBounds);

            var nameMapper = new TextureNameMapper();
            var sourceTextures = CollectTextures(mainFrag?.Drawable?.ShaderGroup?.TextureDictionary, pairedYtd?.TextureDict);
            if (hiFrag?.Drawable?.ShaderGroup?.TextureDictionary != null)
            {
                foreach (var t in CollectTextures(hiFrag.Drawable.ShaderGroup.TextureDictionary, null))
                {
                    if (!sourceTextures.Any(x => string.Equals(x.Name, t.Name, StringComparison.OrdinalIgnoreCase)))
                        sourceTextures.Add(t);
                }
            }

            var presentNames = new HashSet<string>(
                sourceTextures.Select(t => (t.Name ?? string.Empty).Trim()),
                StringComparer.OrdinalIgnoreCase);

            if (config.ResolveSharedTextures && sharedTextures != null)
            {
                foreach (var mat in vehResult.AllMaterials)
                {
                    if (string.IsNullOrWhiteSpace(mat.DiffuseTextureName)) continue;
                    string texKey = mat.DiffuseTextureName.Trim();
                    if (presentNames.Contains(texKey)) continue;
                    if (sharedTextures.TryResolve(texKey, out var sharedTex, out var matchedVia))
                    {
                        string resolvedName = (sharedTex.Name ?? texKey).Trim();
                        mat.DiffuseTextureName = resolvedName;
                        if (presentNames.Add(resolvedName))
                            sourceTextures.Add(sharedTex);
                        report.Logs.Add($"Resolved missing vehicle texture '{texKey}' -> '{resolvedName}' from shared .ytd ({matchedVia}).");
                    }
                }
            }

            var referencedNames = new HashSet<string>(
                vehResult.AllMaterials.Where(m => !string.IsNullOrWhiteSpace(m.DiffuseTextureName)).Select(m => m.DiffuseTextureName.Trim()),
                StringComparer.OrdinalIgnoreCase);
            if (config.PackOnlyReferencedTextures)
            {
                int before = sourceTextures.Count;
                sourceTextures = sourceTextures.Where(t => referencedNames.Contains((t.Name ?? string.Empty).Trim())).ToList();
                if (sourceTextures.Count < before)
                    report.Logs.Add($"Packed {sourceTextures.Count} referenced texture(s); skipped {before - sourceTextures.Count} unreferenced (normal/spec/dirt maps, unused copies).");
            }

            var translucentByName = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var alphaModes = VehicleTextureAlphaModes(vehResult.AllMaterials, report.Logs, translucentByName);
            var convertedTextures = new List<ConvertedTexture>();
            var convertedByOrig = new Dictionary<string, ConvertedTexture>(StringComparer.OrdinalIgnoreCase);
            foreach (var tex in sourceTextures)
            {
                try
                {
                    string cleanName = (tex.Name ?? string.Empty).Trim();
                    var mode = alphaModes.TryGetValue(cleanName, out var am) ? am : TextureAlphaMode.Keep;
                    var texCfg = config;
                    if (config.CompactVehicleTextures && config.MaxTextureSize > 512)
                    {
                        bool isHighResExterior = vehResult.AllMaterials.Any(m =>
                            string.Equals(m.DiffuseTextureName?.Trim(), cleanName, StringComparison.OrdinalIgnoreCase) &&
                            (m.Role == nameof(VehicleMaterialRole.Decal) || m.Role == nameof(VehicleMaterialRole.Plate) ||
                             m.Role != null && m.Role.StartsWith("Paint", StringComparison.Ordinal) ||
                             cleanName.Contains("template", StringComparison.OrdinalIgnoreCase) ||
                             cleanName.Contains("livery", StringComparison.OrdinalIgnoreCase)));
                        if (!isHighResExterior)
                        {
                            texCfg = config.Clone();
                            texCfg.MaxTextureSize = 512;
                        }
                    }
                    var ct = TextureProcessor.ConvertCodeWalkerTexture(tex, nameMapper, texCfg, report.Warnings, mode);
                    convertedTextures.Add(ct);
                    convertedByOrig[cleanName] = ct;
                }
                catch (Exception ex)
                {
                    report.Warnings.Add($"Failed converting vehicle texture '{tex.Name}': {ex.Message}");
                }
            }

            // glows, decals and tints by name: their materials blend when the texture really has alpha
            int madeTranslucent = 0;
            foreach (var mat in vehResult.AllMaterials)
            {
                string key = mat.DiffuseTextureName?.Trim();
                if (key == null || mat.HasAlpha || !translucentByName.Contains(key) || !convertedByOrig.TryGetValue(key, out var ctx) || !ctx.HasAlpha) continue;
                mat.HasAlpha = true; madeTranslucent++;
            }
            if (madeTranslucent > 0)
                report.Logs.Add($"Alpha policy: {madeTranslucent} material(s) made translucent: their texture is a glow/decal/tint/glass texture with alpha.");

            // A texture used by alpha materials and by opaque ones keeps its alpha for the former, so SA would blend
            // the opaque ones too (QC "opaque-alpha"). The opaque users get their own copy without alpha.
            var opaqueCopies = OpaqueCopiesForSharedAlphaTextures(vehResult.AllMaterials);
            foreach (var tex in sourceTextures)
            {
                string key = (tex.Name ?? string.Empty).Trim();
                if (!opaqueCopies.TryGetValue(key, out var copy) || !convertedByOrig.TryGetValue(key, out var kept) || !kept.HasAlpha) continue;
                try
                {
                    var ct = TextureProcessor.ConvertCodeWalkerTexture(tex, nameMapper, config, report.Warnings, copy.Mode, copy.Name);
                    convertedTextures.Add(ct);
                    convertedByOrig[copy.Name] = ct;
                    int moved = 0;
                    foreach (var mat in vehResult.AllMaterials)
                    {
                        if (!IsOpaqueUser(mat) || !string.Equals(mat.DiffuseTextureName?.Trim(), key, StringComparison.OrdinalIgnoreCase)) continue;
                        mat.DiffuseTextureName = copy.Name;
                        moved++;
                    }
                    report.Logs.Add($"Texture '{key}' is used by alpha and opaque materials: {moved} opaque material(s) now use the copy '{ct.Name}' without alpha.");
                }
                catch (Exception ex)
                {
                    report.Warnings.Add($"Failed writing an opaque copy of vehicle texture '{tex.Name}': {ex.Message}");
                }
            }

            // Missing textures (usually GTA V vehshare.ytd: tyre wall, generic glass, plate) get a 16x16 solid
            // stand-in. This is a visible quality loss, so it is a WARNING naming the fix (--shared-ytd vehshare.ytd).
            // Textures that failed to convert count as missing too.
            var convertedNames = new HashSet<string>(convertedTextures.Select(t => (t.OriginalName ?? "").Trim()), StringComparer.OrdinalIgnoreCase);
            // Paint takes its colour from the SA marker (setVehicleColor): a missing paint texture is dropped, because a
            // stand-in would be multiplied into the paint colour (a "black" stand-in made the body black).
            foreach (var mat in vehResult.AllMaterials)
            {
                if (string.IsNullOrWhiteSpace(mat.DiffuseTextureName) || convertedNames.Contains(mat.DiffuseTextureName.Trim())) continue;
                if (!Enum.TryParse<VehicleMaterialRole>(mat.Role, true, out var role) || !vehResult.Profile.GetRole(role).ClearGenericTexture) continue;
                report.Logs.Add($"Paint material '{mat.Name}': texture '{mat.DiffuseTextureName}' is in no dictionary; dropped (the paint colour comes from the marker).");
                mat.DiffuseTextureName = null;
            }
            // runtime render targets (script_rt_*: dials, screens drawn by GTA V scripts) -> a static gauge face
            foreach (var rt in vehResult.AllMaterials.Select(m => m.DiffuseTextureName?.Trim())
                         .Where(n => n != null && GeneratedVehicleTextures.IsRuntimeRenderTarget(n) && !convertedNames.Contains(n))
                         .Distinct(StringComparer.OrdinalIgnoreCase).ToList())
            {
                var g = GeneratedVehicleTextures.Gauge(rt, nameMapper, config, report.Warnings);
                convertedTextures.Add(g);
                convertedByOrig[rt] = g;
                convertedNames.Add(rt);
                report.TexturesReplaced++;
                report.Logs.Add($"Replaced runtime render target '{rt}' (drawn by GTA V scripts at runtime, in no dictionary) with a generated static gauge texture {g.Width}x{g.Height} '{g.Name}'.");
            }
            var standIns = MissingTextures.Resolve(outName, vehResult.AllMaterials, convertedNames, nameMapper, config, report.Warnings,
                (orig, mat) =>
                {
                    if (GeneratedVehicleTextures.IsDoorShut(orig))
                    {
                        var ds = GeneratedVehicleTextures.DoorShut(orig, nameMapper, config, report.Warnings);
                        convertedByOrig[orig] = ds;
                        report.Logs.Add($"'{orig}' is in GTA V's vehshare.ytd, which no shared dictionary supplied (--shared-ytd vehshare.ytd): dark door-seal stand-in used.");
                        return ds;
                    }
                    var glassTint = mat.Role == nameof(VehicleMaterialRole.Glass) ? vehResult.Profile.GlassFallbackTint : null;
                    var t = GeneratedVehicleTextures.SmartStandIn(orig, mat.Role, nameMapper, config, report.Warnings, glassTint);
                    convertedByOrig[orig] = t;
                    return t;
                });
            convertedTextures.AddRange(standIns);
            report.TextureStandIns = standIns.Count;

            // Glass: when the texture carries its own alpha, it controls transparency (material alpha 255);
            // otherwise the Glass role alpha from the profile makes the pane see-through.
            foreach (var mat in vehResult.AllMaterials)
            {
                if (mat.Role != nameof(VehicleMaterialRole.Glass)) continue;
                byte roleAlpha = vehResult.Profile.GetRole(VehicleMaterialRole.Glass).Alpha;
                bool texAlpha = !string.IsNullOrEmpty(mat.DiffuseTextureName) &&
                                convertedByOrig.TryGetValue(mat.DiffuseTextureName.Trim(), out var gt) && gt.HasAlpha;
                var c = mat.DiffuseColor;
                mat.DiffuseColor = new RgbaColor(c.R, c.G, c.B, texAlpha ? (byte)255 : roleAlpha);
                mat.HasAlpha = true;
            }

            foreach (var mat in vehResult.AllMaterials)
            {
                if (!string.IsNullOrEmpty(mat.DiffuseTextureName))
                {
                    string orig = mat.DiffuseTextureName;
                    mat.DiffuseTextureName = nameMapper.ResolveForDff(orig);
                    if (!string.Equals(orig, mat.DiffuseTextureName, StringComparison.Ordinal))
                        report.Logs.Add($"Updated vehicle DFF texture ref '{orig}' -> '{mat.DiffuseTextureName}'.");
                }
            }

            ColModelData colModel = null;
            if (config.CollisionMode != CollisionMode.Disabled || config.EmbedVehicleCollision)
            {
                var chassisVerts = vehResult.Scene.Geometries
                    .Where(g => g.FrameIndex >= 0 && g.FrameIndex < vehResult.Scene.Frames.Count &&
                                string.Equals(vehResult.Scene.Frames[g.FrameIndex].Name, "chassis", StringComparison.OrdinalIgnoreCase))
                    .SelectMany(g => g.Mesh.Vertices)
                    .ToList();
                var visualVerts = chassisVerts.Count > 0
                    ? chassisVerts
                    : vehResult.Scene.Geometries.SelectMany(g => g.Mesh.Vertices).ToList();

                var visualProxy = new MeshData
                {
                    Name = outName,
                    Vertices = visualVerts,
                    SourceBounds = vehResult.OverallBounds
                };
                // GTA V chassis faces (no doorway narrowing: the SA sphere layout covers the doors like stock cars),
                // then SA spheres with damage pieces + shadow mesh built from the converted model.
                colModel = ColConverter.ConvertVehicleBounds(mainFrag, pairedYbn?.Bounds, vehResult.OverallBounds, visualProxy, outName, config, report.Warnings, recessDoorways: false);
                colModel = VehicleCollisionBuilder.Build(vehResult, colModel, outName, report.Logs);
                vehResult.Collision = colModel;
                if (colModel != null && config.EmbedVehicleCollision)
                {
                    vehResult.Scene.EmbeddedCol3Bytes = Col3Writer.Build(colModel);
                    report.Logs.Add($"Embedded COL3 ({vehResult.Scene.EmbeddedCol3Bytes.Length} B) into vehicle DFF Clump extension.");
                }
            }

            if (dryRun)
            {
                sw.Stop();
                report.Status = AssetStatus.DryRun;
                report.VertexCount = vehResult.Scene.Geometries.Sum(g => g.Mesh.Vertices.Count);
                report.PolyCount = vehResult.Scene.Geometries.Sum(g => g.Mesh.Triangles.Count);
                report.GeometryPartCount = vehResult.Scene.Geometries.Count;
                report.TextureCount = convertedTextures.Count;
                report.DummyCount = vehResult.DummyCount;
                report.Light2dfxCount = vehResult.Light2dfxCount;
                report.HasEmbeddedCollision = vehResult.Scene.EmbeddedCol3Bytes != null;
                report.ElapsedMs = sw.Elapsed.TotalMilliseconds;
                return report;
            }

            string dffPath = Path.Combine(targetDir, $"{outName}.dff");
            DffWriter.WriteSceneFile(dffPath, vehResult.Scene);
            report.DffPath = dffPath;

            string txdPath = null;
            if (convertedTextures.Count > 0)
            {
                txdPath = Path.Combine(targetDir, $"{outName}.txd");
                TxdWriter.WriteFile(txdPath, convertedTextures);
                report.TxdPath = txdPath;
            }

            string colPath = null;
            if (colModel != null && config.CollisionMode != CollisionMode.Disabled)
            {
                colPath = Path.Combine(targetDir, $"{outName}.col");
                Col3Writer.WriteFile(colPath, colModel);
                report.ColPath = colPath;
                foreach (var limitWarning in GTA5toMTA.Core.Collision.ColChecks.Limits(colModel)) report.Warnings.Add($"Collision '{outName}': {limitWarning}");
                if (config.WriteCollisionPreview) GTA5toMTA.Core.Collision.ColChecks.WriteObj(colModel, colPath + ".obj");
            }

            AssetValidator.ValidateOutputs(report, vehResult.OverallBounds, dffPath, txdPath, colPath);
            VehicleQualityChecks.Run(report, dffPath, txdPath, vehResult);
            // after the validators: AssetValidator sets SelfCheckPassed from scratch
            RunFidelityGate(report, vehResult, dffPath, targetDir, outName, config);
            RunDamageMeshGate(report, vehResult);
            try
            {
                var size = VehicleSizeReport.Measure(dffPath, txdPath, convertedTextures, config.VehicleSizeLimits);
                vehResult.Size = size;
                report.Logs.Add("[size] " + size.Summary());
                foreach (var w in size.Warnings) report.Warnings.Add("[size] " + w);
                foreach (var n in size.Notes) report.Logs.Add("[size] note: " + n);
            }
            catch (Exception ex)
            {
                report.Warnings.Add($"Size report failed: {ex.Message}");
            }

            try
            {
                var extras = VehicleExtrasWriter.Write(targetDir, outName, vehResult, standIns.Select(t => t.OriginalName).ToList(), config);
                report.Logs.AddRange(extras.Select(p => $"Wrote {Path.GetFileName(p)}."));
            }
            catch (Exception ex)
            {
                report.Warnings.Add($"Failed writing vehicle extras: {ex.Message}");
            }
            sw.Stop();
            report.Status = report.SelfCheckPassed ? AssetStatus.Success : AssetStatus.Failed;
            report.ElapsedMs = sw.Elapsed.TotalMilliseconds;
            return report;
        }

        /// <summary>
        /// Part 10: source -> written DFF comparison on every vehicle export. Without decimation every non-zero-area source
        /// triangle must be in the DFF at the same place with the same winding, and no new spike may appear; otherwise the
        /// asset fails. With decimation the result is logged as "simplified".
        /// </summary>
        /// <summary>
        /// Part 10 (B3): every generated _dam mesh must be clean: no face turned inside out, no zero-area or NaN face, no
        /// new fold over <see cref="DamageMeshCheck.CreaseLimitDeg"/> degrees, no vertex normal newly facing away, no new
        /// poke-through, and the inward move within its limit. A failure fails the asset.
        /// </summary>
        private static void RunDamageMeshGate(AssetReport report, VehicleConversionResult veh)
        {
            var checkedParts = veh.DamageParts.Where(d => d.Check != null).ToList();
            if (checkedParts.Count == 0) return;
            var failed = checkedParts.Where(d => !d.Check.Passed).ToList();
            if (failed.Count == 0)
                report.Logs.Add($"[QC pass] damage-mesh: {checkedParts.Count} generated _dam part(s) clean (no inverted, zero-area or NaN faces, " +
                                $"no new folds over {DamageMeshCheck.CreaseLimitDeg} deg, no normals turned away, no new crossings, inward move within limits)");
            else
            {
                report.Errors.Add("[QC FAIL] damage-mesh: " + string.Join("; ", failed.Select(d => $"{d.Part}_dam: {d.Check}")));
                report.SelfCheckPassed = false;
            }
        }

        private static void RunFidelityGate(AssetReport report, VehicleConversionResult veh, string dffPath, string targetDir, string outName, ConversionConfig config)
        {
            try
            {
                byte[] dff = File.ReadAllBytes(dffPath);
                var f = VehicleFidelity.Compare(veh.SourceTriangles, veh.SourceLabels, dff, veh.ExpectedAddedTriangles, veh.Decimated);
                veh.Fidelity = f;
                string line = $"fidelity: {f.Summary()}";
                if (f.Status == "pass") report.Logs.Add($"[QC pass] {line}");
                else if (f.Status == "simplified") report.Warnings.Add($"[QC] {line}. Decimation is on, so the shape is simplified; set it to off to keep the source detail.");
                else
                {
                    report.Errors.Add($"[QC FAIL] {line}");
                    report.SelfCheckPassed = false;
                }
                if (f.Status != "simplified")
                {
                    foreach (var kv in f.LostBySource) report.Logs.Add($"[geometry] lost from {kv.Key}: {kv.Value}");
                }
                if (f.RearWheelNotExported > 0)
                {
                    string src = string.Join(", ", f.RearWheelBySource.Select(kv => $"{kv.Key}: {kv.Value}"));
                    report.Warnings.Add($"[QC] wheels: the source has a separate rear wheel ({src}). SA uses one wheel model per vehicle, so the rear shows the front wheel, scaled to the rear diameter " +
                        $"{veh.RearWheelDiameter:0.###} m (front {veh.WheelDiameter:0.###} m) through wheelScaleRear and MTA's rear_axle wheel size. The rear rim/tyre shape is not in the DFF.");
                }
                foreach (var n in f.Notes) report.Logs.Add($"[geometry] {n}");

                // Part 12: a simplified export is measured against the converter's meshes before simplification
                if (veh.Decimated && veh.SimplifyReference != null)
                {
                    var sf = SimplifiedFidelity.Compare(veh.SimplifyReference, dff, f.NewSpikes);
                    veh.SimplifiedFidelity = sf;
                    string sline = $"fidelity-simplified: {sf.Summary()}";
                    if (sf.Passed) report.Logs.Add($"[QC pass] {sline}");
                    else
                    {
                        report.Errors.Add($"[QC FAIL] {sline}; " + string.Join("; ", sf.Failures.Take(12)));
                        report.SelfCheckPassed = false;
                    }
                    foreach (var p in sf.Parts.OrderBy(p => p.Part, StringComparer.Ordinal))
                        report.Logs.Add(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                            "[geometry] simplified {0}: {1} -> {2} triangles; deviation ref->out {3:0.##} mm, out->ref {4:0.##} mm, worst {5:0.##}x limit{6}; normals mean {7:0.#} deg, {8:0.##}% of area over 45 deg",
                            p.Part, p.ReferenceTriangles, p.OutputTriangles, p.MaxRefToOutMm, p.MaxOutToRefMm, p.WorstRatio, p.WorstAt != null ? " at " + p.WorstAt : "", p.MeanNormalDeg, p.Over45Percent));
                }

                if (config.WriteFidelityObj)
                {
                    string dir = Path.Combine(targetDir, "reports");
                    Directory.CreateDirectory(dir);
                    string src = Path.Combine(dir, $"{outName}.fidelity-source.obj"), dst = Path.Combine(dir, $"{outName}.fidelity-output.obj");
                    VehicleFidelity.WriteObjs(veh.SourceTriangles, dff, src, dst);
                    report.Logs.Add($"Wrote {Path.GetFileName(src)} and {Path.GetFileName(dst)}.");
                }
            }
            catch (Exception ex)
            {
                report.Errors.Add($"[QC FAIL] fidelity: the written DFF could not be compared with the source: {ex.Message}");
                report.SelfCheckPassed = false;
            }
        }

        private static AssetReport ConvertStandaloneYtd(
            YtdFile ytd,
            string outName,
            ConversionJob job,
            string targetDir,
            ConversionConfig config,
            bool dryRun)
        {
            var sw = Stopwatch.StartNew();
            var report = CreateBaseReport(outName, job);

            var nameMapper = new TextureNameMapper();
            var textures = CollectTextures(ytd.TextureDict, null);
            var converted = new List<ConvertedTexture>();
            foreach (var tex in textures)
            {
                try
                {
                    converted.Add(TextureProcessor.ConvertCodeWalkerTexture(tex, nameMapper, config, report.Warnings));
                }
                catch (Exception ex)
                {
                    report.Warnings.Add($"Failed converting texture '{tex.Name}': {ex.Message}");
                }
            }

            if (dryRun)
            {
                sw.Stop();
                report.Status = AssetStatus.DryRun;
                report.TextureCount = converted.Count;
                report.Logs.Add("[DRY-RUN] Skipped writing standalone TXD.");
                report.ElapsedMs = sw.Elapsed.TotalMilliseconds;
                return report;
            }

            string txdPath = Path.Combine(targetDir, $"{outName}.txd");
            TxdWriter.WriteFile(txdPath, converted);
            report.TxdPath = txdPath;

            AssetValidator.ValidateOutputs(report, null, null, txdPath, null);
            sw.Stop();
            report.Status = report.SelfCheckPassed ? AssetStatus.Success : AssetStatus.Failed;
            report.ElapsedMs = sw.Elapsed.TotalMilliseconds;
            return report;
        }

        private static AssetReport ConvertStandaloneYbn(
            YbnFile ybn,
            string outName,
            ConversionJob job,
            string targetDir,
            ConversionConfig config,
            bool dryRun)
        {
            var sw = Stopwatch.StartNew();
            var report = CreateBaseReport(outName, job);

            var colModel = ColConverter.ConvertFromBounds(ybn.Bounds, outName, config.ScaleFactor, report.Warnings);
            if (dryRun)
            {
                sw.Stop();
                report.Status = AssetStatus.DryRun;
                report.Logs.Add("[DRY-RUN] Skipped writing standalone COL3.");
                report.ElapsedMs = sw.Elapsed.TotalMilliseconds;
                return report;
            }

            string colPath = Path.Combine(targetDir, $"{outName}.col");
            Col3Writer.WriteFile(colPath, colModel);
            report.ColPath = colPath;
            foreach (var limitWarning in GTA5toMTA.Core.Collision.ColChecks.Limits(colModel)) report.Warnings.Add($"Collision '{outName}': {limitWarning}");
            if (config.WriteCollisionPreview) GTA5toMTA.Core.Collision.ColChecks.WriteObj(colModel, colPath + ".obj");

            AssetValidator.ValidateOutputs(report, null, null, null, colPath);
            sw.Stop();
            report.Status = report.SelfCheckPassed ? AssetStatus.Success : AssetStatus.Failed;
            report.ElapsedMs = sw.Elapsed.TotalMilliseconds;
            return report;
        }

        /// <summary>Share of pixels with alpha &lt; 128 above which a texture counts as a cut-out (sticker, mesh grille).</summary>
        public const double CutoutTransparentFraction = 0.25;

        /// <summary>
        /// Textures that are mostly transparent. GTA V sometimes puts them on opaque vehicle shaders (interior stickers);
        /// stripping their alpha would show the background as a solid square, so their materials keep alpha instead.
        /// DXT1 sources are skipped (1-bit alpha at most, and decoding every texture twice is slow).
        /// </summary>
        public static HashSet<string> FindCutoutTextures(IEnumerable<Texture> textures, List<string> logs = null)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var t in textures)
            {
                if (t == null || string.IsNullOrWhiteSpace(t.Name) || t.Format == TextureFormat.D3DFMT_DXT1) continue;
                if (set.Contains(t.Name.Trim())) continue;
                try
                {
                    var (_, _, below) = TextureProcessor.AlphaStats(t);
                    if (below >= CutoutTransparentFraction)
                    {
                        set.Add(t.Name.Trim());
                        logs?.Add($"Texture '{t.Name}' is a cut-out ({below:P0} transparent): its materials keep alpha.");
                    }
                }
                catch
                {
                    // Undecodable textures are reported when they are converted.
                }
            }
            return set;
        }

        internal static List<Texture> CollectTextures(TextureDictionary dict1, TextureDictionary dict2)
        {
            var result = new List<Texture>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void AddFromDict(TextureDictionary dict)
            {
                var items = dict?.Textures?.data_items;
                if (items == null) return;
                foreach (var t in items)
                {
                    if (t == null) continue;
                    string key = t.Name ?? $"tex_{t.NameHash}";
                    if (seen.Add(key))
                        result.Add(t);
                }
            }

            AddFromDict(dict1);
            AddFromDict(dict2);
            return result;
        }

        private static AssetReport CreateBaseReport(string assetName, ConversionJob job)
        {
            return new AssetReport
            {
                AssetName = assetName,
                SourcePath = job.PrimaryPath,
                PairedYtdPath = job.PairedYtdPath,
                PairedYbnPath = job.PairedYbnPath
            };
        }

        private static YftFile LoadOptionalHiYft(ConversionJob job)
        {
            if (job.PairedHiYftRpfEntry != null)
                return RpfArchiveReader.LoadFromRpfEntry<YftFile>(job.PairedHiYftRpfEntry);
            if (!string.IsNullOrEmpty(job.PairedHiYftPath))
                return Rsc7Parser.LoadYft(job.PairedHiYftPath);
            return null;
        }

        internal static YtdFile LoadOptionalYtd(ConversionJob job)
        {
            if (job.PairedYtdRpfEntry != null)
                return RpfArchiveReader.LoadFromRpfEntry<YtdFile>(job.PairedYtdRpfEntry);
            if (!string.IsNullOrEmpty(job.PairedYtdPath))
                return Rsc7Parser.LoadYtd(job.PairedYtdPath);
            return null;
        }

        internal static YbnFile LoadOptionalYbn(ConversionJob job)
        {
            if (job.PairedYbnRpfEntry != null)
                return RpfArchiveReader.LoadFromRpfEntry<YbnFile>(job.PairedYbnRpfEntry);
            if (!string.IsNullOrEmpty(job.PairedYbnPath))
                return Rsc7Parser.LoadYbn(job.PairedYbnPath);
            return null;
        }

        private static string CleanDrawableName(string raw, string fallback)
        {
            if (string.IsNullOrWhiteSpace(raw) || raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                return fallback;
            var clean = Path.GetFileNameWithoutExtension(raw.Trim());
            return string.IsNullOrWhiteSpace(clean) ? fallback : clean;
        }

        internal static string SanitizeFileName(string name)
        {
            foreach (char c in Path.GetInvalidFileNameChars())
                name = name.Replace(c, '_');
            return name;
        }

        /// <summary>
        /// Per texture, from the materials that use it: keep alpha if any of them is translucent/alpha-tested;
        /// otherwise drop it (SA would blend the opaque material). Opaque paint layers composite over white
        /// instead, because in GTA V paint shaders low diffuse alpha means "show the paint colour".
        /// </summary>
        /// <summary>Opaque in SA: not alpha and not glass (glass materials are made alpha after the textures).</summary>
        private static bool IsOpaqueUser(MeshMaterial m) => !m.HasAlpha && m.Role != nameof(VehicleMaterialRole.Glass);

        /// <summary>
        /// Textures used by both alpha materials and opaque ones: name and alpha mode of the opaque copy to write.
        /// </summary>
        public static Dictionary<string, (string Name, TextureAlphaMode Mode)> OpaqueCopiesForSharedAlphaTextures(IEnumerable<MeshMaterial> materials)
        {
            var copies = new Dictionary<string, (string, TextureAlphaMode)>(StringComparer.OrdinalIgnoreCase);
            var taken = new HashSet<string>(materials.Where(m => !string.IsNullOrWhiteSpace(m.DiffuseTextureName)).Select(m => m.DiffuseTextureName.Trim()),
                StringComparer.OrdinalIgnoreCase);
            foreach (var group in materials.Where(m => !string.IsNullOrWhiteSpace(m.DiffuseTextureName))
                         .GroupBy(m => m.DiffuseTextureName.Trim(), StringComparer.OrdinalIgnoreCase))
            {
                if (!group.Any(m => m.HasAlpha) || !group.Any(IsOpaqueUser)) continue;
                string name = group.Key + "_op";
                for (int i = 2; taken.Contains(name); i++) name = group.Key + "_op" + i;
                taken.Add(name);
                var mode = group.Where(IsOpaqueUser).Any(m => m.Role != null && m.Role.StartsWith("Paint", StringComparison.Ordinal))
                    ? TextureAlphaMode.CompositeOverWhite : TextureAlphaMode.Strip;
                copies[group.Key] = (name, mode);
            }
            return copies;
        }

        public static Dictionary<string, TextureAlphaMode> VehicleTextureAlphaModes(IEnumerable<MeshMaterial> materials)
            => VehicleTextureAlphaModes(materials, null);

        /// <summary>Texture names whose alpha is the point of the texture: light glows, decals, tints, glass.</summary>
        internal static string AlphaByNameReason(string textureName)
        {
            string n = (textureName ?? "").Trim().ToLowerInvariant();
            if (n.StartsWith("blur_light") || n.Contains("glow") || n.Contains("corona")) return "light glow texture";
            if (n.Contains("decal") || n.Contains("sticker") || n.Contains("livery") || n.Contains("badge") || n.Contains("logo")) return "decal texture";
            if (n.Contains("tint")) return "tint texture";
            if (n.Contains("glass") || n.Contains("window") || n.Contains("lens")) return "glass/lens texture";
            return null;
        }

        /// <summary>
        /// Part 12 alpha policy, per texture:
        /// - kept for glass, lenses, glows (blur_light_*), decals and tints: by the role of a material that uses it, by a
        ///   translucent material, or by the texture's name; opaque materials using such a texture by name become
        ///   translucent with it (the alpha is the point of the texture);
        /// - composited over white for paint (the alpha is GTA V's paint mask, the colour comes from the SA marker);
        /// - stripped only when every user is opaque by its shader role (Chrome, Tire, Interior, Plate, Dash, Default with
        ///   an opaque shader).
        /// Every decision is logged with its reason when <paramref name="logs"/> is given.
        /// </summary>
        public static Dictionary<string, TextureAlphaMode> VehicleTextureAlphaModes(IEnumerable<MeshMaterial> materials, List<string> logs, HashSet<string> translucentByName = null)
        {
            var keepRoles = new HashSet<string>(new[] { nameof(VehicleMaterialRole.Glass), nameof(VehicleMaterialRole.Lights), nameof(VehicleMaterialRole.Decal) }, StringComparer.Ordinal);
            var modes = new Dictionary<string, TextureAlphaMode>(StringComparer.OrdinalIgnoreCase);
            var reasons = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            void Why(string mode, string reason, string tex) { if (!reasons.TryGetValue(mode + ": " + reason, out var l)) reasons[mode + ": " + reason] = l = new List<string>(); l.Add(tex); }
            foreach (var group in materials.Where(m => !string.IsNullOrWhiteSpace(m.DiffuseTextureName))
                         .GroupBy(m => m.DiffuseTextureName.Trim(), StringComparer.OrdinalIgnoreCase))
            {
                var roleKeep = group.FirstOrDefault(m => m.Role != null && keepRoles.Contains(m.Role));
                string byName = AlphaByNameReason(group.Key);
                if (group.Any(m => m.HasAlpha))
                {
                    modes[group.Key] = TextureAlphaMode.Keep;
                    Why("keep", "a translucent material uses it", group.Key);
                }
                else if (roleKeep != null)
                {
                    modes[group.Key] = TextureAlphaMode.Keep;
                    Why("keep", $"{roleKeep.Role} material", group.Key);
                }
                else if (byName != null && !group.Any(m => m.Role != null && m.Role.StartsWith("Paint", StringComparison.Ordinal)))
                {
                    modes[group.Key] = TextureAlphaMode.Keep;
                    translucentByName?.Add(group.Key);   // its materials blend when the texture has alpha (set by the caller)
                    Why("keep", byName + " (its materials blend when the texture has alpha)", group.Key);
                }
                else if (group.Any(m => m.Role != null && m.Role.StartsWith("Paint", StringComparison.Ordinal)))
                {
                    modes[group.Key] = TextureAlphaMode.CompositeOverWhite;
                    Why("composite over white", "paint (alpha is the paint mask; colour from the SA marker)", group.Key);
                }
                else
                {
                    modes[group.Key] = TextureAlphaMode.Strip;
                    var roles = group.Select(m => m.Role ?? "Default").Distinct().OrderBy(r => r, StringComparer.Ordinal);
                    Why("strip", "only opaque shaders use it (" + string.Join("/", roles) + ")", group.Key);
                }
            }
            if (logs != null)
                foreach (var kv in reasons.OrderBy(k => k.Key, StringComparer.Ordinal))
                    logs.Add($"Alpha policy - {kv.Key}: {kv.Value.Count} texture(s): {string.Join(", ", kv.Value.Take(12))}{(kv.Value.Count > 12 ? ", ..." : "")}");
            return modes;
        }

        private static ConvertedTexture CreateVehicleFallbackTexture(
            string textureName,
            TextureNameMapper nameMapper,
            ConversionConfig config,
            List<string> warnings,
            RgbaSetting glassTint = null)
        {
            TextureProcessor.GetVehicleFallbackRgba(textureName, out byte r, out byte g, out byte b, out byte a);
            if (glassTint != null)
            {
                // profile GlassFallbackTint (opaque: the Glass role's material alpha makes the pane see-through)
                r = glassTint.R; g = glassTint.G; b = glassTint.B; a = 255;
            }

            const int dim = 16;
            byte[] rgba = new byte[dim * dim * 4];
            for (int i = 0; i < rgba.Length; i += 4)
            {
                rgba[i + 0] = r;
                rgba[i + 1] = g;
                rgba[i + 2] = b;
                rgba[i + 3] = a;
            }
            return TextureProcessor.EncodeFromRgba(rgba, dim, dim, textureName, nameMapper, config, warnings);
        }
    }
}
