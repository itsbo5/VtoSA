using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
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
    public sealed class EditorMaterialDto
    {
        public string Name { get; set; }
        public string DiffuseTextureName { get; set; }
        public int[] Color { get; set; } // [r, g, b, a]
        public bool HasAlpha { get; set; }
        public bool IsTwoSided { get; set; }
        public string Role { get; set; }
        public float ReflectionIntensity { get; set; }
        public float SpecularLevel { get; set; }
        public float EnvMapCoefficient { get; set; }
    }

    public sealed class EditorDummyDto
    {
        public string Name { get; set; }
        public float[] Position { get; set; }
    }

    public sealed class EditorLightDto
    {
        public float[] Position { get; set; }
        public int[] Color { get; set; }
        public float CoronaSize { get; set; }
    }

    public sealed class EditorColBoxDto
    {
        public float[] Min { get; set; }
        public float[] Max { get; set; }
    }

    public sealed class EditorColSphereDto
    {
        public float[] Center { get; set; }
        public float Radius { get; set; }
    }

    public sealed class EditorArchetypeDto
    {
        public int Index { get; set; }
        public string Key { get; set; }
        public string Name { get; set; }
        public bool IsVehicle { get; set; }
        public int VertexCount { get; set; }
        public int TriangleCount { get; set; }
        public float[] BoundsMin { get; set; }
        public float[] BoundsMax { get; set; }
        public List<EditorMaterialDto> Materials { get; } = new List<EditorMaterialDto>();
        public List<EditorDummyDto> Dummies { get; } = new List<EditorDummyDto>();
        public List<EditorLightDto> Lights { get; } = new List<EditorLightDto>();
        public List<EditorColBoxDto> ColBoxes { get; } = new List<EditorColBoxDto>();
        public List<EditorColSphereDto> ColSpheres { get; } = new List<EditorColSphereDto>();
        public int ColFaceCount { get; set; }
    }

    public sealed class EditorPlacementDto
    {
        public int Id { get; set; }
        public int ArchetypeIndex { get; set; }
        public string Name { get; set; }
        public string SourceYmap { get; set; }
        public float[] Position { get; set; }    // [x, y, z]
        public float[] RotationDeg { get; set; } // [pitch, roll, yaw] degrees
        public float[] Scale { get; set; }       // [x, y, z]
        public bool Enabled { get; set; } = true;
    }

    public sealed class EditorSceneMetadataDto
    {
        public string SessionId { get; set; }
        public bool HasYmapScene { get; set; }
        public string MapName { get; set; }
        public float[] DefaultAnchor { get; set; }
        public float[] SceneBoundsMin { get; set; }
        public float[] SceneBoundsMax { get; set; }
        public int TotalOriginalEntities { get; set; }
        public List<string> Warnings { get; } = new List<string>();
        public List<string> TextureNames { get; } = new List<string>();
        public List<EditorArchetypeDto> Archetypes { get; } = new List<EditorArchetypeDto>();
        public List<EditorPlacementDto> Placements { get; } = new List<EditorPlacementDto>();
    }

    public sealed class EditorPlacementOverride
    {
        public int Id { get; set; }
        public bool Enabled { get; set; } = true;
        public float[] Position { get; set; }
        public float[] RotationDeg { get; set; }
        public float[] Scale { get; set; }
    }

    public sealed class EditorMaterialOverride
    {
        public int ArchetypeIndex { get; set; }
        public int MaterialIndex { get; set; }
        public string MaterialName { get; set; }
        public int[] Color { get; set; }
        public bool ClearTexture { get; set; }
        public string ReplacementTextureName { get; set; }
        public float? ReflectionIntensity { get; set; }
        public float? SpecularLevel { get; set; }
        public float? EnvMapCoefficient { get; set; }
    }

    public sealed class EditorExportRequest
    {
        public ConversionConfig Config { get; set; }
        public float[] AnchorOverride { get; set; }
        public List<EditorPlacementOverride> Placements { get; set; } = new List<EditorPlacementOverride>();
        public List<EditorMaterialOverride> MaterialOverrides { get; set; } = new List<EditorMaterialOverride>();
        public List<EditorDummyDto> DummyOverrides { get; set; } = new List<EditorDummyDto>();
        public bool AcSkipBlurMeshes { get; set; } = true;
        public bool AcRightHandDrive { get; set; }
    }

    public sealed class EditorSession
    {
        public string SessionId { get; set; }
        public string InputDir { get; set; }
        public string WorkDir { get; set; }
        public ConversionConfig InitialConfig { get; set; }
        public DiscoveryResult Discovery { get; set; }
        public SharedTexturePool SharedTextures { get; set; }
        public bool HasYmapScene { get; set; }
        public string MapName { get; set; }
        public string PrimarySourcePath { get; set; }
        public string TargetRelDir { get; set; }
        public HashSet<string> UnresolvedNames { get; set; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> MissingMloDefs { get; set; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public List<string> YtypWarnings { get; set; } = new List<string>();
        public EditorSceneMetadataDto Metadata { get; set; }
        public byte[] GeometryPackBytes { get; set; }

        // Cached loaded data for instant export without re-parsing
        internal List<YmapMapMerger.CachedArchetype> LoadedArchetypes { get; } = new List<YmapMapMerger.CachedArchetype>();
        internal List<YmapMapMerger.PlacedEntity> OriginalPlacements { get; } = new List<YmapMapMerger.PlacedEntity>();
        internal List<ConversionJob> StandaloneJobs { get; } = new List<ConversionJob>();
        internal Dictionary<string, Texture> TextureByName { get; } = new Dictionary<string, Texture>(StringComparer.OrdinalIgnoreCase);
        internal ConcurrentDictionary<string, byte[]> PngCache { get; } = new ConcurrentDictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);

        public bool TryGetTexturePng(string texName, int maxDim, out byte[] pngBytes)
        {
            pngBytes = null;
            if (string.IsNullOrWhiteSpace(texName)) return false;
            string key = texName.Trim();
            if (TextureByName.TryGetValue(key, out var tex))
            {
                pngBytes = PngCache.GetOrAdd(key, _ => TextureProcessor.DecodeToPngBytes(tex, maxDim));
                return pngBytes != null;
            }

            // Synthesize fallback swatch / procedural pattern for missing GTA V shared/vehshare textures
            if (FallbackTextureNames.Contains(key))
            {
                pngBytes = PngCache.GetOrAdd(key, k =>
                {
                    string low = k.ToLowerInvariant();
                    if (GeneratedVehicleTextures.IsRuntimeRenderTarget(k))
                        return TextureProcessor.RgbaToPngBytes(GeneratedVehicleTextures.GaugeRgba(256), 256, 256);
                    if (low.Contains("carbon") || low.Contains("kevlar"))
                        return TextureProcessor.RgbaToPngBytes(GeneratedVehicleTextures.CarbonWeaveRgba(64), 64, 64);
                    if (low.Contains("tyre") || low.Contains("tire") || low.Contains("rubber"))
                        return TextureProcessor.RgbaToPngBytes(GeneratedVehicleTextures.TireTreadRgba(128), 128, 128);
                    if (low.Contains("grill") || low.Contains("mesh") || low.Contains("vent"))
                        return TextureProcessor.RgbaToPngBytes(GeneratedVehicleTextures.GrilleMeshRgba(64), 64, 64);
                    if (low.Contains("alloy") || low.Contains("silver") || low.Contains("rim") || low.Contains("chrome"))
                        return TextureProcessor.RgbaToPngBytes(GeneratedVehicleTextures.BrushedMetalRgba(64, low.Contains("chrome") ? (byte)215 : (byte)190), 64, 64);
                    if (low.Contains("plate"))
                        return TextureProcessor.RgbaToPngBytes(GeneratedVehicleTextures.PlateRgba(128, 64), 128, 64);

                    TextureProcessor.GetVehicleFallbackRgba(k, out byte r, out byte g, out byte b, out byte a);
                    return TextureProcessor.SolidColorToPngBytes(r, g, b, a);
                });
                return pngBytes != null;
            }
            return false;
        }

        internal HashSet<string> FallbackTextureNames { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public bool IsAssettoCorsa { get; set; }
        public string Kn5Path { get; set; }
        public string AcVehicleName { get; set; }
        public bool AcSkipBlurMeshes { get; set; } = true;
        public bool AcRightHandDrive { get; set; }
        public Dictionary<string, byte[]> AcExternalTextures { get; set; } = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        public List<AssettoCorsa.AcVehicleConverter.TextureSourceItem> AcRawTextureSources { get; set; } = new List<AssettoCorsa.AcVehicleConverter.TextureSourceItem>();
        public System.Collections.Concurrent.ConcurrentDictionary<string, byte[]> CustomTexturePngs { get; } = new System.Collections.Concurrent.ConcurrentDictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);

        public bool TryGetTexturePngOrCustom(string texName, int maxDim, out byte[] pngBytes)
        {
            pngBytes = null;
            if (string.IsNullOrWhiteSpace(texName)) return false;
            string clean = texName.Trim();
            string norm = TextureNameMapper.NormalizeName(clean);

            if (CustomTexturePngs.TryGetValue(clean, out pngBytes) ||
                CustomTexturePngs.TryGetValue(norm, out pngBytes))
                return true;

            if (AcRawTextureSources != null && AcRawTextureSources.Count > 0)
            {
                AssettoCorsa.AcVehicleConverter.TextureSourceItem found = null;
                foreach (var src in AcRawTextureSources)
                {
                    if (string.Equals(src.Name, clean, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(TextureNameMapper.NormalizeName(src.Name), norm, StringComparison.OrdinalIgnoreCase))
                    {
                        found = src;
                        break;
                    }
                }
                if (found != null && found.RawBytes != null)
                {
                    try
                    {
                        var img = TextureProcessor.DecodeRawFileToRgba(found.RawBytes, found.Name);
                        if (maxDim > 0 && (img.Width > maxDim || img.Height > maxDim))
                        {
                            double scale = (double)maxDim / Math.Max(img.Width, img.Height);
                            int nw = Math.Max(1, (int)Math.Round(img.Width * scale));
                            int nh = Math.Max(1, (int)Math.Round(img.Height * scale));
                            img = img.Resize(nw, nh, ResizeFilter.Triangle);
                        }
                        pngBytes = TextureProcessor.RgbaToPngBytes(img.Data, img.Width, img.Height, img.Width * 4);
                        CustomTexturePngs[clean] = pngBytes;
                        CustomTexturePngs[norm] = pngBytes;
                        return true;
                    }
                    catch { }
                }
            }

            if (TryGetTexturePng(clean, maxDim, out pngBytes))
                return true;

            // Procedural fallback preview for AC / unresolved materials
            if (IsAssettoCorsa)
            {
                try
                {
                    int size = 64;
                    byte[] rgba = null;
                    if (clean.Contains("carbon", StringComparison.OrdinalIgnoreCase))
                        rgba = GeneratedVehicleTextures.CarbonWeaveRgba(size);
                    else if (clean.Contains("grill", StringComparison.OrdinalIgnoreCase) || clean.Contains("mesh", StringComparison.OrdinalIgnoreCase))
                        rgba = GeneratedVehicleTextures.GrilleMeshRgba(size);
                    else if (clean.Contains("metal", StringComparison.OrdinalIgnoreCase) || clean.Contains("chrome", StringComparison.OrdinalIgnoreCase) || clean.Contains("alu", StringComparison.OrdinalIgnoreCase) || clean.Contains("rim", StringComparison.OrdinalIgnoreCase))
                        rgba = GeneratedVehicleTextures.BrushedMetalRgba(size);
                    else if (clean.Contains("tire", StringComparison.OrdinalIgnoreCase) || clean.Contains("tyre", StringComparison.OrdinalIgnoreCase) || clean.Contains("wheel", StringComparison.OrdinalIgnoreCase))
                    {
                        size = 128;
                        rgba = GeneratedVehicleTextures.TireTreadRgba(size);
                    }

                    if (rgba != null)
                    {
                        pngBytes = TextureProcessor.RgbaToPngBytes(rgba, size, size, size * 4);
                        CustomTexturePngs[clean] = pngBytes;
                        return true;
                    }
                }
                catch { }
            }

            return false;
        }
    }

    public static class EditorSceneService
    {
        private const int MaxPreviewVertsPerArchetype = 60000;

        public static EditorSession InspectWorkspace(string sessionId, string inputDir, string workDir, ConversionConfig config)
        {
            if (config == null) config = new ConversionConfig();
            config.Validate();

            var discovery = AssetDiscovery.DiscoverAll(inputDir, config);
            SharedTexturePool sharedTextures = SharedTexturePool.CreateForBatch(discovery, config);

            var session = new EditorSession
            {
                SessionId = sessionId,
                InputDir = inputDir,
                WorkDir = workDir,
                InitialConfig = config,
                Discovery = discovery,
                SharedTextures = sharedTextures,
                Metadata = new EditorSceneMetadataDto { SessionId = sessionId }
            };

            if (config.MergeYmapEntities && discovery.YmapSources.Count > 0)
            {
                BuildYmapEditorScene(session);
            }

            // Fallback to standalone vehicles/props if no YMAP entities resolved (or YMAP merging disabled)
            if (!session.HasYmapScene)
            {
                BuildStandaloneEditorScene(session);
            }

            ComputeSceneBounds(session);
            BuildGeometryPack(session);
            return session;
        }

        private static void BuildYmapEditorScene(EditorSession session)
        {
            var discovery = session.Discovery;
            var config = session.InitialConfig;

            foreach (var name in discovery.ModelArchetypesByName.Keys)
                JenkIndex.Ensure(name);

            var ytypIndex = YmapMapMerger.LoadYtypIndex(discovery.YtypSources);
            var allEntities = new List<YmapMapMerger.ParsedYmapEntity>();
            var missingMloDefs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var ymapSource in discovery.YmapSources)
            {
                try
                {
                    var ymapEnts = YmapMapMerger.LoadAndExpandYmapEntities(ymapSource, ytypIndex, missingMloDefs);
                    allEntities.AddRange(ymapEnts);
                }
                catch (Exception ex)
                {
                    session.Metadata.Warnings.Add($"{ymapSource.BaseName}: {ex.Message}");
                }
            }

            if (allEntities.Count == 0)
            {
                if (missingMloDefs.Count > 0)
                {
                    session.Metadata.Warnings.Add(
                        $"MLO interior(s) ({string.Join(", ", missingMloDefs.Take(4))}) need their .ytyp file to preview placed rooms; showing individual models instead.");
                }
                return;
            }

            var activeEntities = allEntities;
            if (config.SkipLodAssets)
            {
                var hdOnly = allEntities
                    .Where(e => e.LodLevel == rage__eLodType.LODTYPES_DEPTH_HD ||
                                e.LodLevel == rage__eLodType.LODTYPES_DEPTH_ORPHANHD)
                    .ToList();
                if (hdOnly.Count > 0)
                    activeEntities = hdOnly;
            }

            var archIndexMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var placedDedupe = new HashSet<string>(StringComparer.Ordinal);
            var unresolved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var ent in activeEntities)
            {
                var job = YmapMapMerger.ResolveArchetypeJob(ent, discovery);
                if (job == null)
                {
                    unresolved.Add(string.IsNullOrWhiteSpace(ent.ArchetypeName) ? $"0x{ent.ArchetypeHash:X8}" : ent.ArchetypeName);
                    continue;
                }

                string dedupeKey = $"{job.JobId}|{Math.Round(ent.Position.X * 100)}|{Math.Round(ent.Position.Y * 100)}|{Math.Round(ent.Position.Z * 100)}|{Math.Round(ent.Orientation.X * 1000)}|{Math.Round(ent.Orientation.Y * 1000)}|{Math.Round(ent.Orientation.Z * 1000)}|{Math.Round(ent.Orientation.W * 1000)}";
                if (!placedDedupe.Add(dedupeKey))
                    continue;

                if (!archIndexMap.TryGetValue(job.JobId, out int archIdx))
                {
                    var cached = YmapMapMerger.LoadArchetype(job, ent, ytypIndex, config, session.SharedTextures);
                    if (cached.IsProtected || !string.IsNullOrEmpty(cached.Error) || cached.RawMesh == null || cached.RawMesh.Vertices.Count == 0)
                    {
                        if (!string.IsNullOrEmpty(cached.Error))
                            session.Metadata.Warnings.Add($"{job.BaseName}: {cached.Error}");
                        continue;
                    }

                    archIdx = RegisterEditorArchetype(session, job.JobId, job.BaseName, cached.RawMesh, cached.Textures, cached.BaseCol, isVehicle: false, dummies: null, lights: null);
                    archIndexMap[job.JobId] = archIdx;
                    session.LoadedArchetypes.Add(cached);
                }

                var cachedArch = session.LoadedArchetypes[archIdx];
                session.OriginalPlacements.Add(new YmapMapMerger.PlacedEntity { Entity = ent, Archetype = cachedArch });

                int id = session.Metadata.Placements.Count;
                var rotDeg = QuaternionToEulerDeg(ent.Orientation);
                session.Metadata.Placements.Add(new EditorPlacementDto
                {
                    Id = id,
                    ArchetypeIndex = archIdx,
                    Name = job.BaseName,
                    SourceYmap = ent.SourceYmap ?? string.Empty,
                    Position = new[] { ent.Position.X, ent.Position.Y, ent.Position.Z },
                    RotationDeg = new[] { rotDeg.X, rotDeg.Y, rotDeg.Z },
                    Scale = new[] { ent.Scale.X, ent.Scale.Y, ent.Scale.Z },
                    Enabled = true
                });
            }

            if (session.OriginalPlacements.Count == 0)
            {
                session.LoadedArchetypes.Clear();
                session.Metadata.Archetypes.Clear();
                return;
            }

            session.HasYmapScene = true;
            session.MapName = YmapMapMerger.ComputeCombinedMapName(discovery.YmapSources);
            session.PrimarySourcePath = discovery.YmapSources.Count == 1
                ? discovery.YmapSources[0].SourcePath
                : string.Join(" | ", discovery.YmapSources.Select(y => y.BaseName).Take(5));
            session.TargetRelDir = YmapMapMerger.ComputeCommonRelativeDirectory(discovery.YmapSources);
            session.UnresolvedNames = unresolved;
            session.MissingMloDefs = missingMloDefs;
            session.YtypWarnings = ytypIndex.Warnings;

            var anchor = YmapMapMerger.ComputeCentroid(session.OriginalPlacements.Select(p => p.Entity.Position));
            session.Metadata.HasYmapScene = true;
            session.Metadata.MapName = session.MapName;
            session.Metadata.DefaultAnchor = new[] { anchor.X, anchor.Y, anchor.Z };
            session.Metadata.TotalOriginalEntities = session.OriginalPlacements.Count;

            if (unresolved.Count > 0)
                session.Metadata.Warnings.Add($"{unresolved.Count} external/base prop(s) referenced by YMAP were not uploaded and skipped.");
        }

        private static void BuildStandaloneEditorScene(EditorSession session)
        {
            var config = session.InitialConfig;
            float offsetX = 0f;

            foreach (var job in session.Discovery.Jobs)
            {
                if (job.PrimaryKind == SourceAssetKind.Ytd || job.PrimaryKind == SourceAssetKind.Ybn)
                    continue;

                try
                {
                    var ytd = SingleAssetConverter.LoadOptionalYtd(job);
                    var ybn = SingleAssetConverter.LoadOptionalYbn(job);

                    if (job.PrimaryKind == SourceAssetKind.Yft)
                    {
                        var yft = job.PrimaryRpfEntry != null
                            ? RpfArchiveReader.LoadFromRpfEntry<YftFile>(job.PrimaryRpfEntry)
                            : Rsc7Parser.LoadYft(job.PrimaryPath);

                        bool isVeh = config.VehicleMode == VehicleConversionMode.ForceVehicle ||
                                     (config.VehicleMode == VehicleConversionMode.Auto && VehicleConverter.IsVehicleFragment(yft.Fragment));

                        if (isVeh)
                        {
                            var vehResult = VehicleConverter.ConvertVehicle(yft.Fragment, null, job.BaseName, config);
                            var combinedMesh = FlattenVehicleSceneToMesh(vehResult.Scene, job.BaseName);
                            var textures = SingleAssetConverter.CollectTextures(yft.Fragment?.Drawable?.ShaderGroup?.TextureDictionary, ytd?.TextureDict);
                            ResolveSharedForEditor(combinedMesh, textures, session.SharedTextures);

                            ColModelData col = null;
                            if (config.CollisionMode != CollisionMode.Disabled && config.EmbedVehicleCollision)
                            {
                                col = ColConverter.ConvertVehicleBounds(yft.Fragment, ybn?.Bounds, vehResult.OverallBounds, combinedMesh, job.BaseName, config, null);
                            }

                            var dummies = ComputeWorldDummies(vehResult.Scene);
                            int archIdx = RegisterEditorArchetype(session, job.JobId, job.BaseName, combinedMesh, textures, col, isVehicle: true, dummies, vehResult.Scene.Lights2dfx);
                            session.LoadedArchetypes.Add(new YmapMapMerger.CachedArchetype { Job = job, RawMesh = combinedMesh, Textures = textures, BaseCol = col });
                            session.StandaloneJobs.Add(job);

                            float width = Math.Max(4f, (combinedMesh.SourceBounds?.Size.X ?? 3f) + 2f);
                            session.Metadata.Placements.Add(new EditorPlacementDto
                            {
                                Id = session.Metadata.Placements.Count,
                                ArchetypeIndex = archIdx,
                                Name = job.BaseName,
                                SourceYmap = "Vehicle (.yft)",
                                Position = new[] { offsetX, 0f, 0f },
                                RotationDeg = new[] { 0f, 0f, 0f },
                                Scale = new[] { 1f, 1f, 1f },
                                Enabled = true
                            });
                            offsetX += width;
                            continue;
                        }
                    }

                    DrawableBase drawable = null;
                    Bounds embeddedBounds = null;
                    if (job.PrimaryKind == SourceAssetKind.Ydr)
                    {
                        var ydr = job.PrimaryRpfEntry != null
                            ? RpfArchiveReader.LoadFromRpfEntry<YdrFile>(job.PrimaryRpfEntry)
                            : Rsc7Parser.LoadYdr(job.PrimaryPath);
                        drawable = ydr.Drawable;
                        embeddedBounds = ydr.Drawable?.Bound;
                    }
                    else if (job.PrimaryKind == SourceAssetKind.Yft)
                    {
                        var yft = job.PrimaryRpfEntry != null
                            ? RpfArchiveReader.LoadFromRpfEntry<YftFile>(job.PrimaryRpfEntry)
                            : Rsc7Parser.LoadYft(job.PrimaryPath);
                        drawable = yft.Fragment?.Drawable ?? yft.Fragment?.DrawableArray?.data_items?.FirstOrDefault();
                        embeddedBounds = yft.Fragment?.PhysicsLODGroup?.PhysicsLOD1?.Bound ?? (drawable as Drawable)?.Bound;
                    }
                    else if (job.PrimaryKind == SourceAssetKind.Ydd)
                    {
                        var ydd = job.PrimaryRpfEntry != null
                            ? RpfArchiveReader.LoadFromRpfEntry<YddFile>(job.PrimaryRpfEntry)
                            : Rsc7Parser.LoadYdd(job.PrimaryPath);
                        drawable = ydd.Drawables?.FirstOrDefault(d => d != null && (!config.SkipLodAssets || !AssetDiscovery.IsLodOrHelperName(d.Name)))
                                   ?? ydd.Drawables?.FirstOrDefault(d => d != null);
                        embeddedBounds = (drawable as Drawable)?.Bound;
                    }

                    if (drawable == null) continue;
                    var rawMesh = MeshExtractor.ExtractStaticMesh(drawable, job.BaseName, config.TargetLod, config.DecalLift);
                    if (rawMesh.Vertices.Count == 0) continue;

                    var texList = SingleAssetConverter.CollectTextures(drawable.ShaderGroup?.TextureDictionary, ytd?.TextureDict);
                    ResolveSharedForEditor(rawMesh, texList, session.SharedTextures);

                    ColModelData propCol = null;
                    if (config.CollisionMode != CollisionMode.Disabled)
                    {
                        propCol = ColConverter.Convert(ybn?.Bounds ?? embeddedBounds, rawMesh, job.BaseName, config, null);
                    }

                    int idx = RegisterEditorArchetype(session, job.JobId, job.BaseName, rawMesh, texList, propCol, isVehicle: false, dummies: null, lights: null);
                    session.LoadedArchetypes.Add(new YmapMapMerger.CachedArchetype { Job = job, RawMesh = rawMesh, Textures = texList, BaseCol = propCol });
                    session.StandaloneJobs.Add(job);

                    float spacing = Math.Max(3f, (rawMesh.SourceBounds?.Size.X ?? 2f) + 1.5f);
                    session.Metadata.Placements.Add(new EditorPlacementDto
                    {
                        Id = session.Metadata.Placements.Count,
                        ArchetypeIndex = idx,
                        Name = job.BaseName,
                        SourceYmap = job.PrimaryKind.ToString(),
                        Position = new[] { offsetX, 0f, 0f },
                        RotationDeg = new[] { 0f, 0f, 0f },
                        Scale = new[] { 1f, 1f, 1f },
                        Enabled = true
                    });
                    offsetX += spacing;
                }
                catch (Exception ex)
                {
                    session.Metadata.Warnings.Add($"{job.BaseName}: {ex.Message}");
                }
            }

            session.Metadata.HasYmapScene = false;
            session.Metadata.MapName = session.Metadata.Placements.Count == 1
                ? session.Metadata.Placements[0].Name
                : "Standalone Scene";
            session.Metadata.DefaultAnchor = new[] { 0f, 0f, 0f };
            session.Metadata.TotalOriginalEntities = session.Metadata.Placements.Count;
        }

        private static int RegisterEditorArchetype(
            EditorSession session,
            string key,
            string name,
            MeshData mesh,
            List<Texture> textures,
            ColModelData col,
            bool isVehicle,
            List<EditorDummyDto> dummies,
            List<DffLight2dfx> lights)
        {
            int idx = session.Metadata.Archetypes.Count;
            var bb = mesh.SourceBounds ?? BoundingBox3.FromVertices(mesh.Vertices);
            var dto = new EditorArchetypeDto
            {
                Index = idx,
                Key = key,
                Name = name,
                IsVehicle = isVehicle,
                VertexCount = mesh.Vertices.Count,
                TriangleCount = mesh.Triangles.Count,
                BoundsMin = new[] { bb.Min.X, bb.Min.Y, bb.Min.Z },
                BoundsMax = new[] { bb.Max.X, bb.Max.Y, bb.Max.Z },
                ColFaceCount = col?.Faces?.Count ?? 0
            };

            foreach (var mat in mesh.Materials)
            {
                dto.Materials.Add(new EditorMaterialDto
                {
                    Name = mat.Name ?? "mat",
                    DiffuseTextureName = mat.DiffuseTextureName,
                    Color = new[] { (int)mat.DiffuseColor.R, (int)mat.DiffuseColor.G, (int)mat.DiffuseColor.B, (int)mat.DiffuseColor.A },
                    HasAlpha = mat.HasAlpha,
                    IsTwoSided = mat.IsTwoSided,
                    Role = mat.Role,
                    ReflectionIntensity = mat.Effects?.ReflectionIntensity ?? 0f,
                    SpecularLevel = mat.Effects?.SpecularLevel ?? 0f,
                    EnvMapCoefficient = mat.Effects?.EnvMapCoefficient ?? 0f
                });
            }

            if (textures != null)
            {
                foreach (var t in textures)
                {
                    if (t == null || string.IsNullOrWhiteSpace(t.Name)) continue;
                    string tName = t.Name.Trim();
                    if (!session.TextureByName.ContainsKey(tName))
                    {
                        session.TextureByName[tName] = t;
                        if (!session.Metadata.TextureNames.Contains(tName, StringComparer.OrdinalIgnoreCase))
                            session.Metadata.TextureNames.Add(tName);
                    }
                }
            }

            if (isVehicle)
            {
                foreach (var mat in mesh.Materials)
                {
                    if (string.IsNullOrWhiteSpace(mat.DiffuseTextureName)) continue;
                    string tName = mat.DiffuseTextureName.Trim();
                    if (!session.TextureByName.ContainsKey(tName) && session.FallbackTextureNames.Add(tName))
                    {
                        if (!session.Metadata.TextureNames.Contains(tName, StringComparer.OrdinalIgnoreCase))
                            session.Metadata.TextureNames.Add(tName);
                    }
                }
            }

            if (dummies != null) dto.Dummies.AddRange(dummies);
            if (lights != null)
            {
                foreach (var l in lights)
                {
                    dto.Lights.Add(new EditorLightDto
                    {
                        Position = new[] { l.Position.X, l.Position.Y, l.Position.Z },
                        Color = new[] { (int)l.Color.R, (int)l.Color.G, (int)l.Color.B, (int)l.Color.A },
                        CoronaSize = l.CoronaSize
                    });
                }
            }
            if (col != null)
            {
                if (col.Boxes.Count == 0 && col.Spheres.Count == 0 && col.Faces.Count > 0 && col.Bounds != null)
                {
                    dto.ColBoxes.Add(new EditorColBoxDto
                    {
                        Min = new[] { col.Bounds.Min.X, col.Bounds.Min.Y, col.Bounds.Min.Z },
                        Max = new[] { col.Bounds.Max.X, col.Bounds.Max.Y, col.Bounds.Max.Z }
                    });
                }
                foreach (var b in col.Boxes.Take(40))
                {
                    dto.ColBoxes.Add(new EditorColBoxDto
                    {
                        Min = new[] { b.Min.X, b.Min.Y, b.Min.Z },
                        Max = new[] { b.Max.X, b.Max.Y, b.Max.Z }
                    });
                }
                foreach (var s in col.Spheres.Take(40))
                {
                    dto.ColSpheres.Add(new EditorColSphereDto
                    {
                        Center = new[] { s.Center.X, s.Center.Y, s.Center.Z },
                        Radius = s.Radius
                    });
                }
            }

            session.Metadata.Archetypes.Add(dto);
            return idx;
        }

        private static void BuildGeometryPack(EditorSession session)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);

            bw.Write(0x474D5441u); // "ATMG"
            bw.Write(session.LoadedArchetypes.Count);

            for (int ai = 0; ai < session.LoadedArchetypes.Count; ai++)
            {
                var mesh = PreparePreviewMesh(session.LoadedArchetypes[ai].RawMesh);
                var bb = mesh.SourceBounds ?? BoundingBox3.FromVertices(mesh.Vertices);

                // Group indices by material index so WebGL draws textured sub-ranges cleanly
                var matGroups = mesh.Triangles
                    .Select((t, idx) => (t, idx))
                    .GroupBy(x => x.t.MaterialIndex)
                    .OrderBy(g => g.Key)
                    .ToList();

                var orderedIndices = new List<ushort>(mesh.Triangles.Count * 3);
                var ranges = new List<(int matIdx, int start, int count)>();
                foreach (var grp in matGroups)
                {
                    int start = orderedIndices.Count;
                    foreach (var item in grp)
                    {
                        orderedIndices.Add((ushort)item.t.A);
                        orderedIndices.Add((ushort)item.t.B);
                        orderedIndices.Add((ushort)item.t.C);
                    }
                    ranges.Add((grp.Key, start, orderedIndices.Count - start));
                }

                bw.Write(mesh.Vertices.Count);
                bw.Write(orderedIndices.Count);
                bw.Write(ranges.Count);
                bw.Write(bb.Min.X); bw.Write(bb.Min.Y); bw.Write(bb.Min.Z);
                bw.Write(bb.Max.X); bw.Write(bb.Max.Y); bw.Write(bb.Max.Z);

                foreach (var r in ranges)
                {
                    bw.Write(r.matIdx);
                    bw.Write(r.start);
                    bw.Write(r.count);
                }

                foreach (var v in mesh.Vertices)
                {
                    bw.Write(v.Position.X); bw.Write(v.Position.Y); bw.Write(v.Position.Z);
                }
                foreach (var v in mesh.Vertices)
                {
                    bw.Write(v.Normal.X); bw.Write(v.Normal.Y); bw.Write(v.Normal.Z);
                }
                foreach (var v in mesh.Vertices)
                {
                    bw.Write(v.Uv.X); bw.Write(v.Uv.Y);
                }
                foreach (var v in mesh.Vertices)
                {
                    bool useDefaultWhite = !mesh.HasVertexColors ||
                                           (v.Color.R == 0 && v.Color.G == 0 && v.Color.B == 0 && v.Color.A == 0);
                    if (useDefaultWhite)
                    {
                        bw.Write((byte)255); bw.Write((byte)255); bw.Write((byte)255); bw.Write((byte)255);
                    }
                    else
                    {
                        bw.Write(v.Color.R); bw.Write(v.Color.G); bw.Write(v.Color.B); bw.Write(v.Color.A);
                    }
                }
                foreach (ushort idx in orderedIndices)
                {
                    bw.Write(idx);
                }
                // Keep ATMG stream 4-byte aligned so WebGL Float32Array views on subsequent archetypes never throw RangeError
                if ((orderedIndices.Count & 1) != 0)
                {
                    bw.Write((ushort)0);
                }
            }

            session.GeometryPackBytes = ms.ToArray();
        }

        private static MeshData PreparePreviewMesh(MeshData src)
        {
            const int MaxPreviewTrisPerArchetype = 45000;
            if (src.Vertices.Count <= MaxPreviewVertsPerArchetype && src.Triangles.Count <= MaxPreviewTrisPerArchetype)
                return src;

            // Fast O(V+T) spatial vertex clustering + material separation for responsive WebGL preview (< 65535 Uint16 indices)
            var bb = src.SourceBounds ?? BoundingBox3.FromVertices(src.Vertices);
            var span = bb.Max - bb.Min;
            float maxAxis = Math.Max(0.01f, Math.Max(span.X, Math.Max(span.Y, span.Z)));

            int vCount = src.Vertices.Count;
            var vertMat = new int[vCount];
            foreach (var tri in src.Triangles)
            {
                if ((uint)tri.A < (uint)vCount) vertMat[tri.A] = tri.MaterialIndex;
                if ((uint)tri.B < (uint)vCount) vertMat[tri.B] = tri.MaterialIndex;
                if ((uint)tri.C < (uint)vCount) vertMat[tri.C] = tri.MaterialIndex;
            }

            MeshData best = src;
            int[] gridResolutions = { 240, 140, 85, 50, 30 };
            foreach (int res in gridResolutions)
            {
                float invCell = res / maxAxis;
                var cellToNew = new Dictionary<(int, int, int, int), int>(Math.Min(vCount, 65536));
                var remap = new int[vCount];
                Array.Fill(remap, -1);
                var outVerts = new List<MeshVertex>(Math.Min(vCount, 65536));
                var outTris = new List<MeshTriangle>(Math.Min(src.Triangles.Count, 50000));

                foreach (var t in src.Triangles)
                {
                    int MapVert(int vi)
                    {
                        if ((uint)vi >= (uint)vCount) return -1;
                        int existing = remap[vi];
                        if (existing >= 0) return existing;

                        var v = src.Vertices[vi];
                        int gx = (int)MathF.Floor((v.Position.X - bb.Min.X) * invCell);
                        int gy = (int)MathF.Floor((v.Position.Y - bb.Min.Y) * invCell);
                        int gz = (int)MathF.Floor((v.Position.Z - bb.Min.Z) * invCell);
                        var key = (gx, gy, gz, vertMat[vi]);
                        if (!cellToNew.TryGetValue(key, out int newIdx))
                        {
                            newIdx = outVerts.Count;
                            cellToNew[key] = newIdx;
                            outVerts.Add(v);
                        }
                        remap[vi] = newIdx;
                        return newIdx;
                    }

                    int na = MapVert(t.A);
                    int nb = MapVert(t.B);
                    int nc = MapVert(t.C);
                    if (na >= 0 && nb >= 0 && nc >= 0 && na != nb && nb != nc && na != nc)
                    {
                        outTris.Add(new MeshTriangle(na, nb, nc, t.MaterialIndex));
                    }
                }

                best = new MeshData
                {
                    Name = src.Name,
                    Vertices = outVerts,
                    Triangles = outTris,
                    Materials = new List<MeshMaterial>(src.Materials),
                    SourceBounds = bb,
                    HasNormals = src.HasNormals,
                    HasTexCoords = src.HasTexCoords,
                    HasVertexColors = src.HasVertexColors,
                    HasNightVertexColors = src.HasNightVertexColors,
                    WindingFlipped = src.WindingFlipped,
                    WasDecimated = true,
                    OriginalTriangleCount = src.Triangles.Count
                };

                if (best.Vertices.Count <= MaxPreviewVertsPerArchetype && best.Triangles.Count <= MaxPreviewTrisPerArchetype)
                    return best;
            }

            // Hard safety cap for Uint16 WebGL indices if a high-poly submesh still exceeds limits
            if (best.Vertices.Count > MaxPreviewVertsPerArchetype || best.Triangles.Count > MaxPreviewTrisPerArchetype)
            {
                int targetTris = Math.Min(MaxPreviewTrisPerArchetype, 19500); // <= 58,500 worst-case unshared verts < 65535
                int step = Math.Max(1, (int)Math.Ceiling((double)best.Triangles.Count / targetTris));
                var capVerts = new List<MeshVertex>(Math.Min(best.Vertices.Count, MaxPreviewVertsPerArchetype));
                var capTris = new List<MeshTriangle>(targetTris);
                var capRemap = new int[best.Vertices.Count];
                Array.Fill(capRemap, -1);

                for (int i = 0; i < best.Triangles.Count && capVerts.Count + 3 <= MaxPreviewVertsPerArchetype; i += step)
                {
                    var t = best.Triangles[i];
                    int RemapCap(int vi)
                    {
                        if (capRemap[vi] >= 0) return capRemap[vi];
                        int ni = capVerts.Count;
                        capRemap[vi] = ni;
                        capVerts.Add(best.Vertices[vi]);
                        return ni;
                    }
                    int na = RemapCap(t.A), nb = RemapCap(t.B), nc = RemapCap(t.C);
                    if (na != nb && nb != nc && na != nc)
                        capTris.Add(new MeshTriangle(na, nb, nc, t.MaterialIndex));
                }

                best.Vertices = capVerts;
                best.Triangles = capTris;
            }

            return best;
        }

        public static BatchReport ExportEditedSession(EditorSession session, EditorExportRequest req, string outputRoot)
        {
            if (session == null) throw new ArgumentNullException(nameof(session));
            var sw = Stopwatch.StartNew();

            var cfg = req?.Config ?? session.InitialConfig ?? new ConversionConfig();
            cfg.Validate();

            // Apply material color/texture overrides cleanly onto a working copy of each archetype mesh
            var matOverrideLookup = new Dictionary<(int archIdx, int matIdx), EditorMaterialOverride>();
            if (req?.MaterialOverrides != null)
            {
                foreach (var mo in req.MaterialOverrides)
                    matOverrideLookup[(mo.ArchetypeIndex, mo.MaterialIndex)] = mo;
            }

            if (matOverrideLookup.Count > 0)
            {
                for (int ai = 0; ai < session.LoadedArchetypes.Count; ai++)
                {
                    var mats = session.LoadedArchetypes[ai].RawMesh?.Materials;
                    if (mats == null) continue;
                    for (int mi = 0; mi < mats.Count; mi++)
                    {
                        if (!matOverrideLookup.TryGetValue((ai, mi), out var ov)) continue;
                        if (ov.Color != null && ov.Color.Length >= 4)
                            mats[mi].DiffuseColor = new RgbaColor(
                                (byte)Math.Clamp(ov.Color[0], 0, 255),
                                (byte)Math.Clamp(ov.Color[1], 0, 255),
                                (byte)Math.Clamp(ov.Color[2], 0, 255),
                                (byte)Math.Clamp(ov.Color[3], 0, 255));
                        if (ov.ClearTexture)
                            mats[mi].DiffuseTextureName = null;
                    }
                }
            }

            var reportDir = Path.Combine(outputRoot, "reports");
            Directory.CreateDirectory(reportDir);

            var placementMap = new Dictionary<int, EditorPlacementOverride>();
            if (req?.Placements != null)
            {
                foreach (var p in req.Placements)
                    placementMap[p.Id] = p;
            }

            var allReports = new List<AssetReport>();

            if (session.HasYmapScene)
            {
                var editedPlaced = new List<YmapMapMerger.PlacedEntity>(session.OriginalPlacements.Count);
                for (int i = 0; i < session.OriginalPlacements.Count; i++)
                {
                    var orig = session.OriginalPlacements[i];
                    if (placementMap.TryGetValue(i, out var ov))
                    {
                        if (!ov.Enabled) continue;

                        Vector3 pos = (ov.Position != null && ov.Position.Length == 3)
                            ? new Vector3(ov.Position[0], ov.Position[1], ov.Position[2])
                            : orig.Entity.Position;
                        Quaternion ori = (ov.RotationDeg != null && ov.RotationDeg.Length == 3)
                            ? EulerDegToQuaternion(new Vector3(ov.RotationDeg[0], ov.RotationDeg[1], ov.RotationDeg[2]))
                            : orig.Entity.Orientation;
                        Vector3 scale = (ov.Scale != null && ov.Scale.Length == 3)
                            ? new Vector3(ov.Scale[0], ov.Scale[1], ov.Scale[2])
                            : orig.Entity.Scale;

                        editedPlaced.Add(new YmapMapMerger.PlacedEntity
                        {
                            Archetype = orig.Archetype,
                            Entity = new YmapMapMerger.ParsedYmapEntity
                            {
                                ArchetypeName = orig.Entity.ArchetypeName,
                                ArchetypeHash = orig.Entity.ArchetypeHash,
                                Position = pos,
                                Orientation = ori,
                                Scale = scale,
                                LodLevel = orig.Entity.LodLevel,
                                IsMlo = false,
                                SourceYmap = orig.Entity.SourceYmap
                            }
                        });
                    }
                    else
                    {
                        editedPlaced.Add(orig);
                    }
                }

                Vector3? customAnchor = (req?.AnchorOverride != null && req.AnchorOverride.Length == 3)
                    ? new Vector3(req.AnchorOverride[0], req.AnchorOverride[1], req.AnchorOverride[2])
                    : (Vector3?)null;

                if (editedPlaced.Count > 0)
                {
                    var ymapRes = YmapMapMerger.ExportPlacedChunks(
                        editedPlaced,
                        session.MapName,
                        session.PrimarySourcePath,
                        session.TargetRelDir,
                        outputRoot,
                        cfg,
                        dryRun: false,
                        session.SharedTextures,
                        session.UnresolvedNames,
                        session.MissingMloDefs,
                        session.YtypWarnings,
                        customAnchor);
                    allReports.AddRange(ymapRes.Reports);
                }
            }
            else if (session.IsAssettoCorsa)
            {
                var vehOverrides = BuildVehicleOverrides(session, req, cfg);
                using (vehOverrides.PushScope())
                {
                    var kn5 = AssettoCorsa.Kn5Reader.ReadFile(session.Kn5Path);
                    string vehName = SingleAssetConverter.SanitizeFileName(session.AcVehicleName ?? Path.GetFileNameWithoutExtension(session.Kn5Path));
                    if (!string.IsNullOrEmpty(cfg.OutputPrefix) || !string.IsNullOrEmpty(cfg.OutputSuffix))
                        vehName = $"{cfg.OutputPrefix}{vehName}{cfg.OutputSuffix}";
                    var conv = AssettoCorsa.AcVehicleConverter.ConvertKn5ToVehicle(
                        kn5, vehName, cfg, session.AcExternalTextures,
                        req?.AcSkipBlurMeshes ?? session.AcSkipBlurMeshes,
                        req?.AcRightHandDrive ?? session.AcRightHandDrive);
                    var acReport = AssettoCorsa.AcVehicleConverter.WriteConvertedVehicle(conv, outputRoot, vehName, cfg, dryRun: false);
                    string bankPath = AssettoCorsa.FmodBankExtractor.FindBankFile(session.InputDir);
                    if (!string.IsNullOrEmpty(bankPath))
                    {
                        if (cfg.IncludeVehicleSounds)
                        {
                            acReport.SoundFiles = AssettoCorsa.FmodBankExtractor.ExtractRoleSoundsToDirectory(
                                bankPath, outputRoot, vehName, acReport.Logs, acReport.Warnings);
                        }
                        else
                        {
                            acReport.Logs.Add($"FMOD .bank detected ({Path.GetFileName(bankPath)}), skipped because IncludeVehicleSounds is disabled.");
                        }
                    }
                    if (vehOverrides.Warnings.Count > 0)
                        acReport.Warnings.AddRange(vehOverrides.Warnings);
                    allReports.Add(acReport);
                }
            }
            else
            {
                // Standalone edited vehicles / props
                var vehOverrides = BuildVehicleOverrides(session, req, cfg);
                using (vehOverrides.PushScope())
                {
                    for (int i = 0; i < session.StandaloneJobs.Count; i++)
                    {
                        if (placementMap.TryGetValue(i, out var ov) && !ov.Enabled)
                            continue;

                        var job = session.StandaloneJobs[i];
                        var reports = SingleAssetConverter.ExecuteJob(job, outputRoot, cfg, dryRun: false, session.SharedTextures);
                        allReports.AddRange(reports);
                    }
                }
            }

            sw.Stop();
            var batch = new BatchReport
            {
                InputRoot = session.InputDir,
                OutputRoot = outputRoot,
                DryRun = false,
                TotalJobs = allReports.Count,
                TotalElapsedMs = sw.Elapsed.TotalMilliseconds
            };
            foreach (var r in allReports)
            {
                batch.Assets.Add(r);
                if (r.Status == AssetStatus.Success || r.Status == AssetStatus.DryRun) batch.Succeeded++;
                else if (r.Status == AssetStatus.SkippedProtected) batch.ProtectedSkipped++;
                else if (r.Status == AssetStatus.SkippedCached) batch.CachedSkipped++;
                else batch.Failed++;
            }
            batch.WriteToDisk(reportDir);
            return batch;
        }

        private static MeshData FlattenVehicleSceneToMesh(DffScene scene, string name)
        {
            var merged = new MeshData { Name = name, HasNormals = true, HasTexCoords = true };
            if (scene == null) return merged;

            var worldMats = ComputeFrameWorldMatrices(scene.Frames);
            foreach (var binding in scene.Geometries)
            {
                var src = binding.Mesh;
                if (src == null) continue;
                var mat = (binding.FrameIndex >= 0 && binding.FrameIndex < worldMats.Length)
                    ? worldMats[binding.FrameIndex]
                    : Matrix4x4.Identity;

                int matBase = merged.Materials.Count;
                merged.Materials.AddRange(src.Materials);
                merged.HasVertexColors |= src.HasVertexColors;
                int vBase = merged.Vertices.Count;

                foreach (var v in src.Vertices)
                {
                    bool hasColor = src.HasVertexColors && v.Color.A > 0;
                    merged.Vertices.Add(new MeshVertex
                    {
                        Position = Vector3.Transform(v.Position, mat),
                        Normal = Vector3.Normalize(Vector3.TransformNormal(v.Normal, mat)),
                        Uv = v.Uv,
                        Color = hasColor ? v.Color : RgbaColor.White,
                        NightColor = hasColor ? v.NightColor : RgbaColor.White
                    });
                }
                foreach (var t in src.Triangles)
                    merged.Triangles.Add(new MeshTriangle(vBase + t.A, vBase + t.B, vBase + t.C, matBase + t.MaterialIndex));
            }
            merged.SourceBounds = BoundingBox3.FromVertices(merged.Vertices);
            return merged;
        }

        private static List<EditorDummyDto> ComputeWorldDummies(DffScene scene)
        {
            var result = new List<EditorDummyDto>();
            if (scene?.Frames == null) return result;
            var worldMats = ComputeFrameWorldMatrices(scene.Frames);
            for (int i = 0; i < scene.Frames.Count; i++)
            {
                var p = Vector3.Transform(Vector3.Zero, worldMats[i]);
                result.Add(new EditorDummyDto { Name = scene.Frames[i].Name, Position = new[] { p.X, p.Y, p.Z } });
            }
            return result;
        }

        private static Matrix4x4[] ComputeFrameWorldMatrices(List<DffFrameNode> frames)
        {
            var world = new Matrix4x4[frames.Count];
            var done = new bool[frames.Count];
            Matrix4x4 GetWorld(int idx)
            {
                if (idx < 0 || idx >= frames.Count) return Matrix4x4.Identity;
                if (done[idx]) return world[idx];
                var f = frames[idx];
                var local = f.Rotation * Matrix4x4.CreateTranslation(f.Position);
                world[idx] = (f.ParentIndex >= 0 && f.ParentIndex != idx) ? local * GetWorld(f.ParentIndex) : local;
                done[idx] = true;
                return world[idx];
            }
            for (int i = 0; i < frames.Count; i++) GetWorld(i);
            return world;
        }

        private static void ResolveSharedForEditor(MeshData mesh, List<Texture> textures, SharedTexturePool shared)
        {
            if (shared == null || mesh?.Materials == null) return;
            var seen = new HashSet<string>(textures.Select(t => t?.Name ?? ""), StringComparer.OrdinalIgnoreCase);
            foreach (var mat in mesh.Materials)
            {
                if (string.IsNullOrWhiteSpace(mat.DiffuseTextureName)) continue;
                string key = mat.DiffuseTextureName.Trim();
                if (seen.Contains(key)) continue;
                if (shared.TryResolve(key, out var tex))
                {
                    textures.Add(tex);
                    seen.Add(key);
                }
            }
        }

        private static void ComputeSceneBounds(EditorSession session)
        {
            var min = new Vector3(float.MaxValue);
            var max = new Vector3(float.MinValue);
            bool any = false;

            foreach (var p in session.Metadata.Placements)
            {
                var a = session.Metadata.Archetypes[p.ArchetypeIndex];
                var pos = new Vector3(p.Position[0], p.Position[1], p.Position[2]);
                var scl = new Vector3(Math.Abs(p.Scale[0]), Math.Abs(p.Scale[1]), Math.Abs(p.Scale[2]));
                float rad = new Vector3(
                    (a.BoundsMax[0] - a.BoundsMin[0]) * scl.X,
                    (a.BoundsMax[1] - a.BoundsMin[1]) * scl.Y,
                    (a.BoundsMax[2] - a.BoundsMin[2]) * scl.Z).Length() * 0.5f;
                min = Vector3.Min(min, pos - new Vector3(rad));
                max = Vector3.Max(max, pos + new Vector3(rad));
                any = true;
            }

            if (!any) { min = Vector3.Zero; max = Vector3.Zero; }
            session.Metadata.SceneBoundsMin = new[] { min.X, min.Y, min.Z };
            session.Metadata.SceneBoundsMax = new[] { max.X, max.Y, max.Z };
        }

        private static Vector3 QuaternionToEulerDeg(Quaternion q)
        {
            q = Quaternion.Normalize(q);
            float sinr = 2f * (q.W * q.X + q.Y * q.Z);
            float cosr = 1f - 2f * (q.X * q.X + q.Y * q.Y);
            float pitch = (float)Math.Atan2(sinr, cosr);

            float sinp = 2f * (q.W * q.Y - q.Z * q.X);
            float roll = Math.Abs(sinp) >= 1f ? (float)Math.CopySign(Math.PI / 2, sinp) : (float)Math.Asin(sinp);

            float siny = 2f * (q.W * q.Z + q.X * q.Y);
            float cosy = 1f - 2f * (q.Y * q.Y + q.Z * q.Z);
            float yaw = (float)Math.Atan2(siny, cosy);

            const float radToDeg = 180f / (float)Math.PI;
            return new Vector3(pitch * radToDeg, roll * radToDeg, yaw * radToDeg);
        }

        private static Quaternion EulerDegToQuaternion(Vector3 deg)
        {
            const float degToRad = (float)Math.PI / 180f;
            float rx = deg.X * degToRad * 0.5f;
            float ry = deg.Y * degToRad * 0.5f;
            float rz = deg.Z * degToRad * 0.5f;

            float cx = (float)Math.Cos(rx), sx = (float)Math.Sin(rx);
            float cy = (float)Math.Cos(ry), sy = (float)Math.Sin(ry);
            float cz = (float)Math.Cos(rz), sz = (float)Math.Sin(rz);

            return Quaternion.Normalize(new Quaternion(
                sx * cy * cz - cx * sy * sz,
                cx * sy * cz + sx * cy * sz,
                cx * cy * sz - sx * sy * cz,
                cx * cy * cz + sx * sy * sz));
        }

        public static EditorSession InspectAssettoCorsaWorkspace(
            string sessionId,
            string inputDir,
            string workDir,
            ConversionConfig config,
            bool skipBlurMeshes = true,
            bool rightHandDrive = false)
        {
            if (config == null) config = new ConversionConfig();
            config.Validate();

            string kn5Path = AssettoCorsa.Kn5Reader.PickPrimaryKn5File(inputDir);
            if (string.IsNullOrEmpty(kn5Path))
                throw new InvalidOperationException("No .kn5 Assetto Corsa vehicle file was found in the uploaded files.");

            var extTextures = LoadAcExternalTextures(inputDir);
            string baseName = SingleAssetConverter.SanitizeFileName(Path.GetFileNameWithoutExtension(kn5Path));
            var kn5 = AssettoCorsa.Kn5Reader.ReadFile(kn5Path);

            var session = new EditorSession
            {
                SessionId = sessionId,
                InputDir = inputDir,
                WorkDir = workDir,
                InitialConfig = config,
                IsAssettoCorsa = true,
                Kn5Path = kn5Path,
                AcVehicleName = baseName,
                AcSkipBlurMeshes = skipBlurMeshes,
                AcRightHandDrive = rightHandDrive,
                AcExternalTextures = extTextures,
                Metadata = new EditorSceneMetadataDto { SessionId = sessionId }
            };

            BuildAcEditorScene(session, kn5);
            ComputeSceneBounds(session);
            BuildGeometryPack(session);
            return session;
        }

        private static void BuildAcEditorScene(EditorSession session, AssettoCorsa.Kn5Document kn5)
        {
            var cfg = session.InitialConfig ?? new ConversionConfig();
            var conv = AssettoCorsa.AcVehicleConverter.ConvertKn5ToVehicle(
                kn5, session.AcVehicleName ?? "ac_vehicle", cfg,
                session.AcExternalTextures, session.AcSkipBlurMeshes, session.AcRightHandDrive);

            session.AcRawTextureSources = conv.RawTextureSources ?? new List<AssettoCorsa.AcVehicleConverter.TextureSourceItem>();
            foreach (var w in conv.Report.Warnings)
                session.Metadata.Warnings.Add(w);

            var combinedMesh = FlattenVehicleSceneToMesh(conv.VehicleResult.Scene, session.AcVehicleName ?? "ac_vehicle");
            var dummies = ComputeWorldDummies(conv.VehicleResult.Scene);
            int archIdx = RegisterEditorArchetype(
                session, session.AcVehicleName ?? "ac_vehicle", session.AcVehicleName ?? "ac_vehicle",
                combinedMesh, new List<Texture>(), conv.VehicleResult.Collision,
                isVehicle: true, dummies, conv.VehicleResult.Scene.Lights2dfx);

            session.LoadedArchetypes.Add(new YmapMapMerger.CachedArchetype
            {
                RawMesh = combinedMesh,
                Textures = new List<Texture>(),
                BaseCol = conv.VehicleResult.Collision
            });

            session.Metadata.Placements.Add(new EditorPlacementDto
            {
                Id = 0,
                ArchetypeIndex = archIdx,
                Name = session.AcVehicleName ?? "ac_vehicle",
                SourceYmap = "Assetto Corsa (.kn5)",
                Position = new[] { 0f, 0f, 0f },
                RotationDeg = new[] { 0f, 0f, 0f },
                Scale = new[] { 1f, 1f, 1f },
                Enabled = true
            });
        }

        public static string ReplaceMaterialTexture(
            EditorSession session,
            int archIdx,
            int matIdx,
            string rawFileName,
            byte[] fileBytes)
        {
            if (session == null) throw new ArgumentNullException(nameof(session));
            if (archIdx < 0 || archIdx >= session.Metadata.Archetypes.Count)
                throw new ArgumentOutOfRangeException(nameof(archIdx));
            var archDto = session.Metadata.Archetypes[archIdx];
            if (matIdx < 0 || matIdx >= archDto.Materials.Count)
                throw new ArgumentOutOfRangeException(nameof(matIdx));
            if (fileBytes == null || fileBytes.Length == 0)
                throw new InvalidOperationException("Uploaded texture file is empty.");

            var img = TextureProcessor.DecodeRawFileToRgba(fileBytes, rawFileName ?? "custom.png");
            byte[] pngBytes = TextureProcessor.RgbaToPngBytes(img.Data, img.Width, img.Height, img.Width * 4);

            string stem = Path.GetFileNameWithoutExtension(rawFileName ?? string.Empty);
            if (string.IsNullOrWhiteSpace(stem)) stem = $"custom_mat_{matIdx}";
            string normName = TextureNameMapper.NormalizeName(stem);

            session.CustomTexturePngs[normName] = pngBytes;
            if (session.IsAssettoCorsa && session.AcExternalTextures != null)
            {
                session.AcExternalTextures[normName] = pngBytes;
                session.AcExternalTextures[normName + ".png"] = pngBytes;
            }

            archDto.Materials[matIdx].DiffuseTextureName = normName;
            if (archIdx < session.LoadedArchetypes.Count &&
                session.LoadedArchetypes[archIdx].RawMesh?.Materials != null &&
                matIdx < session.LoadedArchetypes[archIdx].RawMesh.Materials.Count)
            {
                session.LoadedArchetypes[archIdx].RawMesh.Materials[matIdx].DiffuseTextureName = normName;
            }

            return normName;
        }

        public static EditorSceneMetadataDto ReoptimizeSession(
            EditorSession session,
            ConversionConfig newConfig,
            bool? skipBlurMeshes = null,
            bool? rightHandDrive = null)
        {
            if (session == null) throw new ArgumentNullException(nameof(session));
            if (newConfig == null) newConfig = session.InitialConfig ?? new ConversionConfig();
            newConfig.Validate();

            session.InitialConfig = newConfig;
            if (skipBlurMeshes.HasValue) session.AcSkipBlurMeshes = skipBlurMeshes.Value;
            if (rightHandDrive.HasValue) session.AcRightHandDrive = rightHandDrive.Value;

            // Preserve custom textures uploaded by user in editor while rebuilding preview geometry/gloss
            session.LoadedArchetypes.Clear();
            session.StandaloneJobs.Clear();
            session.OriginalPlacements.Clear();
            session.Metadata.Archetypes.Clear();
            session.Metadata.Placements.Clear();
            session.Metadata.Warnings.Clear();
            session.FallbackTextureNames.Clear();

            if (session.IsAssettoCorsa)
            {
                var kn5 = AssettoCorsa.Kn5Reader.ReadFile(session.Kn5Path);
                BuildAcEditorScene(session, kn5);
            }
            else if (newConfig.MergeYmapEntities && session.Discovery?.YmapSources?.Count > 0)
            {
                session.HasYmapScene = false;
                BuildYmapEditorScene(session);
                if (!session.HasYmapScene)
                    BuildStandaloneEditorScene(session);
            }
            else
            {
                session.HasYmapScene = false;
                BuildStandaloneEditorScene(session);
            }

            ComputeSceneBounds(session);
            BuildGeometryPack(session);
            return session.Metadata;
        }

        public static Dictionary<string, byte[]> LoadAcExternalTextures(string inputDir)
        {
            var map = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(inputDir) || !Directory.Exists(inputDir))
                return map;

            var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".dds", ".png", ".jpg", ".jpeg", ".bmp", ".tga" };
            var files = Directory.EnumerateFiles(inputDir, "*.*", SearchOption.AllDirectories)
                .Where(f => allowed.Contains(Path.GetExtension(f)))
                .OrderBy(f => f.Contains("skins", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(f => f.Length)
                .ToList();

            foreach (var f in files)
            {
                try
                {
                    byte[] bytes = File.ReadAllBytes(f);
                    string fileName = Path.GetFileName(f);
                    string stem = Path.GetFileNameWithoutExtension(f);
                    map.TryAdd(fileName, bytes);
                    map.TryAdd(stem, bytes);
                }
                catch { }
            }
            return map;
        }

        private static Vehicles.VehicleEditorOverrides BuildVehicleOverrides(
            EditorSession session,
            EditorExportRequest req,
            ConversionConfig cfg)
        {
            var ovs = new Vehicles.VehicleEditorOverrides { Config = cfg };
            if (req?.MaterialOverrides != null)
            {
                foreach (var m in req.MaterialOverrides)
                {
                    string matName = m.MaterialName;
                    string origTex = null;
                    if (m.ArchetypeIndex >= 0 && m.ArchetypeIndex < session.Metadata.Archetypes.Count)
                    {
                        var mats = session.Metadata.Archetypes[m.ArchetypeIndex].Materials;
                        if (m.MaterialIndex >= 0 && m.MaterialIndex < mats.Count)
                        {
                            if (string.IsNullOrWhiteSpace(matName)) matName = mats[m.MaterialIndex].Name;
                            origTex = mats[m.MaterialIndex].DiffuseTextureName;
                        }
                    }

                    RgbaColor? col = null;
                    if (m.Color != null && m.Color.Length >= 4)
                    {
                        col = new RgbaColor(
                            (byte)Math.Clamp(m.Color[0], 0, 255),
                            (byte)Math.Clamp(m.Color[1], 0, 255),
                            (byte)Math.Clamp(m.Color[2], 0, 255),
                            (byte)Math.Clamp(m.Color[3], 0, 255));
                    }

                    ovs.MaterialEdits.Add(new Vehicles.VehicleMaterialEdit
                    {
                        MaterialIndex = m.MaterialIndex,
                        MaterialName = matName,
                        OriginalDiffuseTextureName = origTex,
                        Color = col,
                        ClearTexture = m.ClearTexture,
                        ReplacementTextureName = m.ReplacementTextureName,
                        ReflectionIntensity = m.ReflectionIntensity,
                        SpecularLevel = m.SpecularLevel,
                        EnvMapCoefficient = m.EnvMapCoefficient
                    });
                }
            }

            if (req?.DummyOverrides != null)
            {
                foreach (var d in req.DummyOverrides)
                {
                    if (!string.IsNullOrWhiteSpace(d?.Name) && d.Position != null && d.Position.Length >= 3)
                        ovs.DummyWorldPositions[d.Name.Trim()] = new Vector3(d.Position[0], d.Position[1], d.Position[2]);
                }
            }

            foreach (var kv in session.CustomTexturePngs)
            {
                ovs.CustomTextures[kv.Key] = kv.Value;
            }

            return ovs;
        }
    }
}
