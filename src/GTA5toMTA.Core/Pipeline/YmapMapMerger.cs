using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Xml.Linq;
using CodeWalker.GameFiles;
using GTA5toMTA.Core.Collision;
using GTA5toMTA.Core.Config;
using GTA5toMTA.Core.Lighting;
using GTA5toMTA.Core.Mesh;
using GTA5toMTA.Core.Parsing;
using GTA5toMTA.Core.RenderWare;
using GTA5toMTA.Core.Reporting;
using GTA5toMTA.Core.Textures;

namespace GTA5toMTA.Core.Pipeline
{
    public sealed class YmapMergeResult
    {
        public List<AssetReport> Reports { get; } = new List<AssetReport>();
        public HashSet<string> ConsumedJobIds { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        /// <summary>Files written besides the chunk DFF/TXD/COL/LOD (MTA resource), for the cache.</summary>
        public List<string> ExtraOutputFiles { get; } = new List<string>();
    }

    public static partial class YmapMapMerger
    {
        private const float Col3MaxCoord = 255.9f;
        private const float Col3SafeRadius = 240.0f;
        private const int SafeMtaObjectMaxVerts = 55000;
        private const int SafeMtaObjectMaxTris = 55000;

        internal sealed class ParsedYmapEntity
        {
            public string ArchetypeName { get; set; }
            public uint ArchetypeHash { get; set; }
            public Vector3 Position { get; set; }
            public Quaternion Orientation { get; set; } = Quaternion.Identity;
            public Vector3 Scale { get; set; } = Vector3.One;
            public rage__eLodType LodLevel { get; set; }
            /// <summary>CEntityDef.numChildren: &gt; 0 means this is a LOD proxy for HD children.</summary>
            public int NumChildren { get; set; }
            public bool IsMlo { get; set; }
            public string SourceYmap { get; set; }
            public List<uint> DefaultEntitySetHashes { get; } = new List<uint>();
            public List<string> DefaultEntitySetNames { get; } = new List<string>();
            /// <summary>The CMloInstanceDef this entity was expanded from (null outside interiors). Its interior
            /// collision (a .ybn named like the MLO archetype, in interior space) is placed with its transform.</summary>
            public ParsedYmapEntity MloParent { get; set; }
        }

        internal sealed class ParsedMloEntitySet
        {
            public string Name { get; set; }
            public uint NameHash { get; set; }
            public List<ParsedYmapEntity> Entities { get; } = new List<ParsedYmapEntity>();
        }

        internal sealed class ParsedMloDef
        {
            public string Name { get; set; }
            public uint Hash { get; set; }
            public List<ParsedYmapEntity> Entities { get; } = new List<ParsedYmapEntity>();
            public List<ParsedMloEntitySet> EntitySets { get; } = new List<ParsedMloEntitySet>();
        }

        internal sealed class YtypIndex
        {
            public Dictionary<uint, ParsedMloDef> MlosByHash { get; } = new Dictionary<uint, ParsedMloDef>();
            public Dictionary<string, ParsedMloDef> MlosByName { get; } = new Dictionary<string, ParsedMloDef>(StringComparer.OrdinalIgnoreCase);
            public Dictionary<uint, string> TextureDictHintsByArchHash { get; } = new Dictionary<uint, string>();
            public Dictionary<string, string> TextureDictHintsByArchName { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public List<string> Warnings { get; } = new List<string>();
        }

        internal sealed class CachedArchetype
        {
            public ConversionJob Job { get; set; }
            public MeshData RawMesh { get; set; }
            public List<Texture> Textures { get; set; } = new List<Texture>();
            public ColModelData BaseCol { get; set; }
            /// <summary>GTA V lights of the drawable, in the archetype's local space.</summary>
            public List<SceneLight> Lights { get; } = new List<SceneLight>();
            public bool IsProtected { get; set; }
            public string Error { get; set; }
            public List<string> Warnings { get; } = new List<string>();
            /// <summary>Set on a spatial piece of an oversized model: which piece and how many.</summary>
            public int PieceIndex { get; set; }
            public int PieceCount { get; set; } = 1;
            /// <summary>Piece centre in the archetype's local space (for spatial chunking).</summary>
            public Vector3 LocalCenter { get; set; }
        }

        internal sealed class PlacedEntity
        {
            public ParsedYmapEntity Entity { get; set; }
            public CachedArchetype Archetype { get; set; }

            /// <summary>Where this placement sits for chunking: the entity position, or a piece's world centre.</summary>
            public Vector3 SortPosition => Archetype != null && Archetype.PieceCount > 1
                ? Vector3.Transform(Archetype.LocalCenter * Entity.Scale, Entity.Orientation) + Entity.Position
                : Entity.Position;
        }

        public static YmapMergeResult ExecuteYmapMerges(
            DiscoveryResult discovery,
            string outputRoot,
            ConversionConfig config,
            bool dryRun,
            SharedTexturePool sharedTextures)
        {
            var overall = new YmapMergeResult();
            if (discovery == null || discovery.YmapSources.Count == 0)
                return overall;

            var sw = Stopwatch.StartNew();
            string reportDir = Path.Combine(outputRoot, "reports");

            // Pre-populate JenkIndex with all discovered model stems so hash-only archetypes resolve cleanly
            foreach (var name in discovery.ModelArchetypesByName.Keys)
                JenkIndex.Ensure(name);

            LightPresetTable lightPresets;
            try
            {
                lightPresets = LightPresetTable.Load(config.LightPresetsPath);
            }
            catch (Exception ex)
            {
                lightPresets = LightPresetTable.CreateDefault();
                Console.Error.WriteLine($"Light presets '{config.LightPresetsPath}' could not be read ({ex.Message}); using built-in presets.");
            }
            lightPresets.RegisterNames();

            // 1. Load all .ytyp files (MLO interiors & archetype texture dictionary hints)
            var ytypIndex = LoadYtypIndex(discovery.YtypSources);

            // 2. Parse and expand all entities across every discovered .ymap (including CMloInstanceDef via .ytyp)
            var allEntities = new List<ParsedYmapEntity>();
            var missingMloDefs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var parseErrors = new List<string>();
            int protectedYmaps = 0;

            foreach (var ymapSource in discovery.YmapSources)
            {
                try
                {
                    var ymapEnts = LoadAndExpandYmapEntities(ymapSource, ytypIndex, missingMloDefs);
                    allEntities.AddRange(ymapEnts);
                }
                catch (AssetProtectionException ex)
                {
                    protectedYmaps++;
                    parseErrors.Add(ex.Message);
                }
                catch (Exception ex)
                {
                    parseErrors.Add($"{ymapSource.BaseName}: {ex.Message}");
                }
            }

            string mergedBasePrefix = ComputeCombinedMapName(discovery.YmapSources);
            string primarySourcePath = discovery.YmapSources.Count == 1
                ? discovery.YmapSources[0].SourcePath
                : string.Join(" | ", discovery.YmapSources.Select(y => y.BaseName).Take(5));
            string targetRelDir = ComputeCommonRelativeDirectory(discovery.YmapSources);
            string targetDir = string.IsNullOrEmpty(targetRelDir)
                ? outputRoot
                : Path.Combine(outputRoot, targetRelDir);

            if (allEntities.Count == 0)
            {
                var emptyReport = new AssetReport
                {
                    AssetName = config.FormatOutputName(mergedBasePrefix),
                    SourcePath = primarySourcePath,
                    Status = protectedYmaps > 0 && protectedYmaps == discovery.YmapSources.Count
                        ? AssetStatus.SkippedProtected
                        : AssetStatus.Failed,
                    YmapMergedChunk = true
                };
                if (missingMloDefs.Count > 0)
                {
                    emptyReport.Errors.Add(
                        $"YMAP contains MLO interior instance(s) ({string.Join(", ", missingMloDefs.Take(5))}) but no matching .ytyp file was provided. Upload the .ytyp alongside the .ymap and .ydr files.");
                }
                else
                {
                    emptyReport.Errors.Add($"YMAP set ({discovery.YmapSources.Count} file(s)) contains 0 placed entities.");
                }
                if (parseErrors.Count > 0)
                    emptyReport.Errors.AddRange(parseErrors.Take(4));
                emptyReport.ElapsedMs = sw.Elapsed.TotalMilliseconds;
                overall.Reports.Add(emptyReport);
                if (!dryRun) emptyReport.WriteToDisk(reportDir, SingleAssetConverter.SanitizeFileName(emptyReport.AssetName));
                return overall;
            }

            // Skip GTA V LOD proxies (avoids double-placing them over their HD children). A LOD-level entity
            // with no children is not a proxy: custom maps often place their only geometry that way
            // (fury2.ymap: 14 LODTYPES_DEPTH_LOD entities with numChildren 0), so it is kept.
            var activeEntities = allEntities;
            if (config.SkipLodAssets)
            {
                var hdOnly = allEntities
                    .Where(e => e.LodLevel == rage__eLodType.LODTYPES_DEPTH_HD ||
                                e.LodLevel == rage__eLodType.LODTYPES_DEPTH_ORPHANHD ||
                                e.NumChildren == 0)
                    .ToList();
                if (hdOnly.Count > 0)
                    activeEntities = hdOnly;
            }

            // A merged chunk named like an input asset (fury2.ymap + fury2.ytd) would overwrite that asset's output.
            if (discovery.Jobs.Any(j => string.Equals(j.BaseName, mergedBasePrefix, StringComparison.OrdinalIgnoreCase)))
                mergedBasePrefix += "_map";

            // 3. Resolve archetypes and deduplicate overlapping placements across multiple YMAPs
            var archetypeCache = new Dictionary<string, CachedArchetype>(StringComparer.OrdinalIgnoreCase);
            var placed = new List<PlacedEntity>();
            var placedDedupe = new HashSet<string>(StringComparer.Ordinal);
            var unresolvedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var failedArchetypeMessages = new List<string>();
            int protectedCount = 0;
            var externalLights = new List<SceneLight>();
            var lightLog = new List<string>();
            var presetHits = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var heuristicHits = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            foreach (var ent in activeEntities)
            {
                var job = ResolveArchetypeJob(ent, discovery);
                if (job == null)
                {
                    string label = string.IsNullOrWhiteSpace(ent.ArchetypeName)
                        ? $"0x{ent.ArchetypeHash:X8}"
                        : ent.ArchetypeName;
                    var extLight = TryCreateExternalLight(ent, lightPresets, config, out bool heuristic);
                    if (extLight != null)
                    {
                        externalLights.Add(extLight);
                        var hits = heuristic ? heuristicHits : presetHits;
                        hits[label] = hits.TryGetValue(label, out int c) ? c + 1 : 1;
                        continue;
                    }
                    unresolvedNames.Add(label);
                    continue;
                }

                string dedupeKey = $"{job.JobId}|{Math.Round(ent.Position.X * 100)}|{Math.Round(ent.Position.Y * 100)}|{Math.Round(ent.Position.Z * 100)}|{Math.Round(ent.Orientation.X * 1000)}|{Math.Round(ent.Orientation.Y * 1000)}|{Math.Round(ent.Orientation.Z * 1000)}|{Math.Round(ent.Orientation.W * 1000)}";
                if (!placedDedupe.Add(dedupeKey))
                    continue;

                if (!archetypeCache.TryGetValue(job.JobId, out var cached))
                {
                    cached = LoadArchetype(job, ent, ytypIndex, config, sharedTextures);
                    archetypeCache[job.JobId] = cached;
                }

                if (cached.IsProtected)
                {
                    protectedCount++;
                    continue;
                }
                if (!string.IsNullOrEmpty(cached.Error) || cached.RawMesh == null || cached.RawMesh.Vertices.Count == 0)
                {
                    failedArchetypeMessages.Add($"{job.BaseName}: {cached.Error ?? "empty mesh"}");
                    continue;
                }

                placed.Add(new PlacedEntity { Entity = ent, Archetype = cached });
                overall.ConsumedJobIds.Add(job.JobId);
            }

            if (placed.Count == 0)
            {
                var failReport = new AssetReport
                {
                    AssetName = config.FormatOutputName(mergedBasePrefix),
                    SourcePath = primarySourcePath,
                    Status = protectedCount > 0 && failedArchetypeMessages.Count == 0
                        ? AssetStatus.SkippedProtected
                        : AssetStatus.Failed,
                    YmapMergedChunk = true
                };

                if (missingMloDefs.Count > 0)
                {
                    failReport.Errors.Add(
                        $"Missing .ytyp for MLO interior(s): {string.Join(", ", missingMloDefs.Take(5))}. Include the .ytyp file so interior props can be merged.");
                }
                if (unresolvedNames.Count > 0)
                {
                    failReport.Errors.Add(
                        $"Could not find matching .ydr/.ydd/.yft archetypes for YMAP entities ({unresolvedNames.Count} missing, e.g. {string.Join(", ", unresolvedNames.Take(5))}). Include the prop files alongside the .ymap.");
                }
                if (failedArchetypeMessages.Count > 0)
                    failReport.Errors.AddRange(failedArchetypeMessages.Take(5));
                if (protectedCount > 0)
                    failReport.Errors.Add($"Skipped {protectedCount} protected/encrypted archetype instances.");
                if (failReport.Errors.Count == 0)
                    failReport.Errors.Add($"No YMAP entity could be placed ({activeEntities.Count} considered, {externalLights.Count} became lights only).");

                failReport.ElapsedMs = sw.Elapsed.TotalMilliseconds;
                overall.Reports.Add(failReport);
                if (!dryRun) failReport.WriteToDisk(reportDir, SingleAssetConverter.SanitizeFileName(failReport.AssetName));
                return overall;
            }

            if (presetHits.Count > 0)
                lightLog.Add($"Lights from base-game light props (preset table): {presetHits.Values.Sum()} ({string.Join(", ", presetHits.OrderByDescending(k => k.Value).Select(k => $"{k.Key} x{k.Value}"))}).");
            if (heuristicHits.Count > 0)
                lightLog.Add($"HEURISTIC: {heuristicHits.Values.Sum()} unknown prop(s) in a YMAP named '*light*' became generic lights ({string.Join(", ", heuristicHits.OrderByDescending(k => k.Value).Select(k => $"{k.Key} x{k.Value}"))}). Add presets (LightPresetsPath) to set their colour/range, or set LightsFromUnknownPropsInLightYmaps=false.");

            // Map collision: loose .ybn files that belong to no model and lie where the map is (world space).
            ColPrimitiveSet mapCollision = null;
            if (config.UseMapCollisionYbn && config.CollisionMode != CollisionMode.Disabled && discovery.UnpairedYbnPaths.Count > 0)
            {
                mapCollision = LoadMapCollision(discovery.UnpairedYbnPaths, placed, lightLog);
                if (mapCollision != null)
                    foreach (var j in discovery.Jobs.Where(j => j.PrimaryKind == SourceAssetKind.Ybn &&
                                                                 mapCollision.Source.Split('|').Contains(j.PrimaryPath, StringComparer.OrdinalIgnoreCase)))
                        overall.ConsumedJobIds.Add(j.JobId);
            }

            // 4. Partition & write all resolved entities
            var exported = ExportPlacedChunks(
                placed,
                mergedBasePrefix,
                primarySourcePath,
                targetRelDir,
                outputRoot,
                config,
                dryRun,
                sharedTextures,
                unresolvedNames,
                missingMloDefs,
                ytypIndex.Warnings,
                customSpawnAnchor: null,
                externalWorldLights: externalLights,
                extraLogs: lightLog,
                mapCollision: mapCollision);
            foreach (var id in overall.ConsumedJobIds) exported.ConsumedJobIds.Add(id);
            return exported;
        }

        /// <summary>
        /// World-space collision from unpaired .ybn files whose bounds overlap the placed geometry. A YBN far from
        /// the map (another map's, or one in model space next to no model) is skipped and logged.
        /// </summary>
        internal static ColPrimitiveSet LoadMapCollision(List<string> ybnPaths, List<PlacedEntity> placed, List<string> logs)
        {
            var world = WorldBounds(placed, null);
            var grow = new Vector3(50f);
            var set = new ColPrimitiveSet();
            var used = new List<string>();

            // MLO interiors: GTA V loads the interior collision from the .ybn named like the MLO archetype, in the
            // interior's own space, and places it with each CMloInstanceDef. Without this the interior walls and
            // floor had no collision (the YBN was "not where the map is").
            var mloInstances = placed.Select(p => p.Entity?.MloParent).Where(m => m != null).Distinct().ToList();

            foreach (var path in ybnPaths)
            {
                try
                {
                    var ybn = new YbnFile();
                    ybn.Load(File.ReadAllBytes(path));
                    if (ybn.Bounds == null) continue;

                    string stem = Path.GetFileNameWithoutExtension(path);
                    uint stemHash = JenkHash.GenHash(stem.ToLowerInvariant());
                    var owners = mloInstances.Where(m => m.ArchetypeHash == stemHash ||
                                                         string.Equals(m.ArchetypeName, stem, StringComparison.OrdinalIgnoreCase)).ToList();
                    if (owners.Count > 0)
                    {
                        int tris = 0, boxes = 0, spheres = 0;
                        foreach (var m in owners)
                        {
                            var xf = Matrix4x4.CreateScale(m.Scale) * Matrix4x4.CreateFromQuaternion(m.Orientation) * Matrix4x4.CreateTranslation(m.Position);
                            var inst = ColConverter.CollectPrimitives(ybn.Bounds, xf);
                            set.Triangles.AddRange(inst.Triangles);
                            set.Spheres.AddRange(inst.Spheres);
                            set.Boxes.AddRange(inst.Boxes);
                            tris += inst.Triangles.Count; boxes += inst.Boxes.Count; spheres += inst.Spheres.Count;
                        }
                        used.Add(path);
                        logs.Add($"Map collision: '{Path.GetFileName(path)}' is the interior collision of MLO '{stem}': placed with its {owners.Count} instance(s) " +
                                 $"at {string.Join("; ", owners.Select(o => $"({o.Position.X:0.###}, {o.Position.Y:0.###}, {o.Position.Z:0.###})"))} ({tris} triangles, {boxes} boxes, {spheres} spheres).");
                        continue;
                    }

                    var part = ColConverter.CollectPrimitives(ybn.Bounds, Matrix4x4.Identity);
                    if (part.IsEmpty) continue;
                    var b = part.ComputeBounds();
                    bool overlaps = b.Max.X >= world.Min.X - grow.X && b.Min.X <= world.Max.X + grow.X &&
                                    b.Max.Y >= world.Min.Y - grow.Y && b.Min.Y <= world.Max.Y + grow.Y &&
                                    b.Max.Z >= world.Min.Z - grow.Z && b.Min.Z <= world.Max.Z + grow.Z;
                    if (!overlaps)
                    {
                        logs.Add($"Map collision: '{Path.GetFileName(path)}' is not where the map is (bounds {b.Min} .. {b.Max}); not used.");
                        continue;
                    }
                    set.Triangles.AddRange(part.Triangles);
                    set.Spheres.AddRange(part.Spheres);
                    set.Boxes.AddRange(part.Boxes);
                    used.Add(path);
                    logs.Add($"Map collision: '{Path.GetFileName(path)}' ({part.Triangles.Count} triangles, {part.Boxes.Count} boxes, {part.Spheres.Count} spheres) is used for the merged chunks.");
                }
                catch (Exception ex)
                {
                    logs.Add($"Map collision: '{Path.GetFileName(path)}' could not be read ({ex.Message}).");
                }
            }
            if (set.IsEmpty) return null;
            set.Source = string.Join("|", used);
            return set;
        }

        internal static YmapMergeResult ExportPlacedChunks(
            List<PlacedEntity> placed,
            string mergedBasePrefix,
            string primarySourcePath,
            string targetRelDir,
            string outputRoot,
            ConversionConfig config,
            bool dryRun,
            SharedTexturePool sharedTextures,
            HashSet<string> unresolvedNames,
            HashSet<string> missingMloDefs,
            List<string> ytypWarnings,
            Vector3? customSpawnAnchor,
            List<SceneLight> externalWorldLights = null,
            List<string> extraLogs = null,
            ColPrimitiveSet mapCollision = null)
        {
            var overall = new YmapMergeResult();
            string reportDir = Path.Combine(outputRoot, "reports");
            string targetDir = string.IsNullOrEmpty(targetRelDir)
                ? outputRoot
                : Path.Combine(outputRoot, targetRelDir);

            foreach (var p in placed)
            {
                if (p?.Archetype?.Job != null)
                    overall.ConsumedJobIds.Add(p.Archetype.Job.JobId);
            }

            // A model too big for one safe MTA object is cut into spatial pieces that share its placement, so the
            // chunk split below can spread it over several objects (fury2_metal: 194,638 triangles in one entity).
            // Max chunk radius in GTA V units (MaxChunkRadius is in output metres).
            float maxWorldRadius = config.MaxChunkRadius > 0 ? config.MaxChunkRadius / Math.Max(1e-4f, config.ScaleFactor) : 0f;
            var boundsCache = new Dictionary<PlacedEntity, (Vector3 Min, Vector3 Max)>();

            // 8.8: doors, gates, movables and repeated props stay separate models (one DFF, one object per placement).
            var instanceGroups = new List<InstanceGroup>();
            var clusterNotes = new List<string>();
            placed = ExtractInstances(placed, config, instanceGroups, clusterNotes);
            var instancedEntities = instanceGroups.SelectMany(g => g.Placements).ToList();
            // the custom spawn anchor moves the whole map, instances included
            var fullAnchor = GeometryCenter(placed.Concat(instancedEntities), boundsCache);
            Vector3 spawnShift = customSpawnAnchor.HasValue ? customSpawnAnchor.Value - fullAnchor : Vector3.Zero;
            int requestedChunks = ChooseClusterCount(placed, config, boundsCache, out string presetLog);

            if (config.YmapSafeChunkSplit && config.YmapMaxPieceTriangles > 0)
            {
                placed = SplitOversizedPlacements(placed, Math.Min(config.YmapMaxPieceTriangles, SafeMtaObjectMaxTris), out var splitLogs, maxWorldRadius);
                if (splitLogs.Count > 0)
                {
                    extraLogs ??= new List<string>();
                    extraLogs.AddRange(splitLogs);
                }
            }

            requestedChunks = Math.Max(1, Math.Min(requestedChunks, placed.Count));
            var chunks = PartitionEntitiesSpatially(placed, requestedChunks);
            if (config.YmapSafeChunkSplit)
            {
                chunks = SubSplitOversizedChunks(chunks, SafeMtaObjectMaxVerts, SafeMtaObjectMaxTris, maxWorldRadius, boundsCache);
                // The binary sub-split leaves slivers (fury2: chunks of 100 and 960 triangles); merge neighbours back
                // while they stay under 3/4 of the safe size, which leaves room for light tessellation.
                chunks = MergeSmallNeighbourChunks(chunks, SafeMtaObjectMaxVerts * 3 / 4, SafeMtaObjectMaxTris * 3 / 4,
                    requestedChunks, maxWorldRadius, boundsCache);
            }

            // Each chunk's pivot is the centre of its own geometry: SA streams and fades an object by the distance to
            // its pivot, so a chunk placed at a shared map anchor 100 m from its geometry pops in at the wrong range.
            var globalAnchor = fullAnchor;

            // Map collision goes to the chunk whose geometry bounds contain (or are nearest to) each primitive's centre.
            var chunkMapCol = new ColPrimitiveSet[chunks.Count];
            BoundingBox3 mapColBounds = null;
            if (mapCollision != null && !mapCollision.IsEmpty)
            {
                mapColBounds = mapCollision.ComputeBounds();
                var boxes = chunks.Select(c => WorldBounds(c, boundsCache)).ToArray();
                for (int i = 0; i < chunks.Count; i++) chunkMapCol[i] = new ColPrimitiveSet();
                int Owner(Vector3 p)
                {
                    int best = 0; float bestD = float.MaxValue;
                    for (int i = 0; i < boxes.Length; i++)
                    {
                        var q = Vector3.Clamp(p, boxes[i].Min, boxes[i].Max);
                        float d = (q - p).LengthSquared() * 1000f + (p - (boxes[i].Min + boxes[i].Max) * 0.5f).LengthSquared() * 1e-3f;
                        if (d < bestD) { bestD = d; best = i; }
                    }
                    return best;
                }
                foreach (var t in mapCollision.Triangles) chunkMapCol[Owner(t.Centroid)].Triangles.Add(t);
                foreach (var s in mapCollision.Spheres) chunkMapCol[Owner(s.Center)].Spheres.Add(s);
                foreach (var b in mapCollision.Boxes) chunkMapCol[Owner(b.Center)].Boxes.Add(b);
            }
            var surfaceMapper = SurfaceMapper.FromConfig(config, extraLogs);

            // Lights in GTA V world space. Drawable lights belong to their entity's chunk; external (prop-less)
            // lights to the chunk of the nearest placed entity. Every chunk bakes all lights that reach it.
            var ownerChunk = new Dictionary<PlacedEntity, int>();
            for (int ci = 0; ci < chunks.Count; ci++)
                foreach (var p in chunks[ci]) ownerChunk[p] = ci;
            var worldLights = new List<WorldLight>();
            // instanced placements' lights still light the merged chunks (bake); their own objects emit them
            foreach (var p in placed.Concat(instancedEntities))
            {
                if (p.Archetype.Lights.Count == 0) continue;
                var ent = p.Entity;
                var world = Matrix4x4.CreateScale(ent.Scale) * Matrix4x4.CreateFromQuaternion(ent.Orientation) * Matrix4x4.CreateTranslation(ent.Position);
                float uni = (Math.Abs(ent.Scale.X) + Math.Abs(ent.Scale.Y) + Math.Abs(ent.Scale.Z)) / 3f;
                foreach (var l in p.Archetype.Lights)
                    worldLights.Add(new WorldLight { Light = l.Transformed(world, ent.Orientation, uni), Owner = p });
            }
            if (externalWorldLights != null)
            {
                foreach (var l in externalWorldLights)
                {
                    var nearest = placed.OrderBy(p => (p.SortPosition - l.Position).LengthSquared()).First();
                    worldLights.Add(new WorldLight { Light = l, Owner = nearest });
                }
            }

            // Base-game wall lamps have no geometry here: move them off the nearest placed surface once, in world
            // space, so the bake, the 2DFX coronas and the MTA lights share one position.
            // Opaque world-space triangles per chunk: light snapping, and occluders for the other chunks' bakes.
            bool needWorldTris = worldLights.Any(w => w.Light.SnapOffSurface) ||
                                 (config.BakeCrossChunkOcclusion && config.EnableDayNightLighting && chunks.Count > 1);
            var chunkWorldTris = new List<(Vector3, Vector3, Vector3)>[chunks.Count];
            if (needWorldTris)
            {
                for (int ci = 0; ci < chunks.Count; ci++)
                {
                    var list = chunkWorldTris[ci] = new List<(Vector3, Vector3, Vector3)>();
                    foreach (var p in chunks[ci])
                    {
                        var ent = p.Entity;
                        var m = p.Archetype.RawMesh;
                        var world = Matrix4x4.CreateScale(ent.Scale) * Matrix4x4.CreateFromQuaternion(ent.Orientation) * Matrix4x4.CreateTranslation(ent.Position);
                        foreach (var t in m.Triangles)
                        {
                            if (t.MaterialIndex >= 0 && t.MaterialIndex < m.Materials.Count && m.Materials[t.MaterialIndex].HasAlpha) continue;
                            list.Add((Vector3.Transform(m.Vertices[t.A].Position, world),
                                      Vector3.Transform(m.Vertices[t.B].Position, world),
                                      Vector3.Transform(m.Vertices[t.C].Position, world)));
                        }
                    }
                }
            }

            if (worldLights.Any(w => w.Light.SnapOffSurface))
            {
                var worldTris = chunkWorldTris.SelectMany(l => l).ToList();
                var snapped = VertexLightBaker.SnapLights(worldLights.Select(w => w.Light).ToList(), worldTris, out int moved);
                for (int i = 0; i < worldLights.Count; i++) worldLights[i].Light = snapped[i];
                extraLogs ??= new List<string>();
                extraLogs.Add($"Moved {moved} prop-less light(s) 0.3 m off the nearest surface (within 1.5 m).");
            }

            // Chunks are independent once lights and occluders are fixed: build them in parallel, report in order.
            var allLightList = worldLights.Select(w => w.Light).ToList();
            var results = new (AssetReport Report, MtaChunkOutput Output)[chunks.Count];
            float occluderReach = config.ToLightBakeSettings().SkyDistance + (allLightList.Count > 0 ? allLightList.Max(l => l.Range) : 0f);
            void BuildChunk(int chunkIdx)
            {
                var chunkEntities = chunks[chunkIdx];
                string chunkBaseName = chunks.Count == 1
                    ? mergedBasePrefix
                    : $"{mergedBasePrefix}_part{chunkIdx + 1}";
                string outName = config.FormatOutputName(chunkBaseName);

                Vector3 localAnchor = GeometryCenter(chunkEntities, boundsCache);

                Vector3 outputPlacementAnchor = customSpawnAnchor.HasValue
                    ? (customSpawnAnchor.Value + (localAnchor - globalAnchor))
                    : localAnchor;

                // Other chunks' triangles near this one (world space) block sky, sun and lights in this chunk's bake.
                List<(Vector3, Vector3, Vector3)> occluders = null;
                if (config.BakeCrossChunkOcclusion && chunks.Count > 1 && chunkWorldTris[chunkIdx] != null && chunkWorldTris[chunkIdx].Count > 0)
                {
                    var own = chunkWorldTris[chunkIdx];
                    var bmin = new Vector3(float.MaxValue); var bmax = new Vector3(float.MinValue);
                    foreach (var (a, b, c) in own)
                    {
                        bmin = Vector3.Min(bmin, Vector3.Min(a, Vector3.Min(b, c)));
                        bmax = Vector3.Max(bmax, Vector3.Max(a, Vector3.Max(b, c)));
                    }
                    bmin -= new Vector3(occluderReach); bmax += new Vector3(occluderReach);
                    occluders = new List<(Vector3, Vector3, Vector3)>();
                    for (int oc = 0; oc < chunks.Count; oc++)
                    {
                        if (oc == chunkIdx) continue;
                        foreach (var tri in chunkWorldTris[oc])
                        {
                            var tmin = Vector3.Min(tri.Item1, Vector3.Min(tri.Item2, tri.Item3));
                            var tmax = Vector3.Max(tri.Item1, Vector3.Max(tri.Item2, tri.Item3));
                            if (tmax.X < bmin.X || tmax.Y < bmin.Y || tmax.Z < bmin.Z || tmin.X > bmax.X || tmin.Y > bmax.Y || tmin.Z > bmax.Z) continue;
                            occluders.Add(tri);
                        }
                    }
                }

                using var memScope = MemoryMonitor.Begin();
                var chunkReport = BuildAndWriteChunk(
                    chunkEntities,
                    localAnchor,
                    outputPlacementAnchor,
                    outName,
                    primarySourcePath,
                    mergedBasePrefix,
                    targetDir,
                    config,
                    dryRun,
                    sharedTextures,
                    unresolvedNames,
                    missingMloDefs,
                    ytypWarnings,
                    worldLights.Where(w => ownerChunk.TryGetValue(w.Owner, out int oc) && oc == chunkIdx).Select(w => w.Light).ToList(),
                    allLightList,
                    occluders,
                    out var chunkOut,
                    chunkMapCol[chunkIdx],
                    mapColBounds,
                    surfaceMapper,
                    boundsCache);
                chunkReport.Memory = memScope.Finish();
                results[chunkIdx] = (chunkReport, chunkOut);
            }

            if (config.ParallelYmapChunks && chunks.Count > 1 && config.EffectiveThreadCount > 1)
                System.Threading.Tasks.Parallel.For(0, chunks.Count,
                    new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = config.EffectiveThreadCount }, BuildChunk);
            else
                for (int ci = 0; ci < chunks.Count; ci++) BuildChunk(ci);

            // Instanced models: one DFF each in the archetype's own space (pivot = the entity origin, so createObject
            // rotates it like GTA V does), one object per placement.
            var instanceResults = new List<(AssetReport Report, MtaChunkOutput Output, InstanceGroup Group)>();
            var usedInstanceNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var g in instanceGroups)
            {
                string baseName = $"{mergedBasePrefix}_{SingleAssetConverter.SanitizeFileName(g.Name)}";
                string nm = baseName;
                for (int k = 2; !usedInstanceNames.Add(nm); k++) nm = $"{baseName}_{k}";
                string outName = config.FormatOutputName(nm);
                var proto = new PlacedEntity
                {
                    Entity = new ParsedYmapEntity { ArchetypeName = g.Name, Position = Vector3.Zero, Orientation = Quaternion.Identity, Scale = Vector3.One },
                    Archetype = g.Archetype
                };
                var ownLights = g.Archetype.Lights.ToList();
                using var memScope = MemoryMonitor.Begin();
                var rep = BuildAndWriteChunk(new List<PlacedEntity> { proto }, Vector3.Zero, Vector3.Zero, outName, primarySourcePath, mergedBasePrefix,
                    targetDir, config, dryRun, sharedTextures, unresolvedNames, missingMloDefs, ytypWarnings, ownLights, ownLights, null,
                    out var instOut, null, null, surfaceMapper, null);
                rep.Memory = memScope.Finish();
                rep.YmapEntityCount = g.Placements.Count;
                rep.Logs.Add($"Instanced model '{outName}': {g.Reason}; {g.Placements.Count} placement(s), pivot at the model's own origin, " +
                             "rotation about Z only. Its night colours are baked from its own lights only.");
                if (instOut != null)
                {
                    instOut.Instances = g.Placements.Select(p =>
                    {
                        TryYawOnly(p.Entity, out float yaw);
                        return new MtaInstance { Position = (p.Entity.Position + spawnShift) * config.ScaleFactor, RotZ = yaw };
                    }).ToList();
                    instOut.Position = instOut.Instances[0].Position;
                }
                instanceResults.Add((rep, instOut, g));
            }

            // Cluster report + merged-vs-unmerged check: sampled source vertices (entity transform applied) must be in
            // the written DFF at the same world position.
            var clusterRows = new List<ClusterRow>();
            float sf = config.ScaleFactor;
            for (int ci = 0; ci < chunks.Count; ci++)
            {
                var (rep, outp) = results[ci];
                var row = RowFrom(rep, "merged", chunks[ci].Count, 1, null);
                if (!dryRun && outp != null)
                    row.VertexCheck = VertexCheckText(rep, chunks[ci], (p, w) => (w + spawnShift) * sf - outp.Position, outp.DffPath, config);
                CheckClusterLimits(row, config);
                clusterRows.Add(row);
            }
            foreach (var (rep, outp, g) in instanceResults)
            {
                var row = RowFrom(rep, "instanced", 1, g.Placements.Count, g.Reason);
                if (!dryRun && outp != null)
                {
                    row.VertexCheck = VertexCheckText(rep, g.Placements, (p, w) =>
                    {
                        TryYawOnly(p.Entity, out float yaw);
                        return Vector3.Transform((w - p.Entity.Position) * sf, Matrix4x4.CreateRotationZ(-yaw * (float)Math.PI / 180f));
                    }, outp.DffPath, config, instanced: true);
                }
                CheckClusterLimits(row, config);
                clusterRows.Add(row);
            }
            foreach (var row in clusterRows.Where(r => r.Problems.Count > 0))
            {
                var rep = results.Select(r => r.Report).Concat(instanceResults.Select(r => r.Report)).First(r => r.AssetName == row.Name);
                foreach (var p in row.Problems) rep.Warnings.Add($"Cluster '{row.Name}': {p}.");
            }
            extraLogs ??= new List<string>();
            extraLogs.Add(presetLog);
            extraLogs.AddRange(clusterNotes);
            extraLogs.Add($"Clusters: {chunks.Count} merged, {instanceResults.Count} instanced model(s) with {instancedEntities.Count} placement(s); " +
                          $"report: reports/{SingleAssetConverter.SanitizeFileName(mergedBasePrefix)}_clusters.txt");
            if (!dryRun)
                WriteClusterReport(reportDir, SingleAssetConverter.SanitizeFileName(mergedBasePrefix), presetLog, clusterRows, clusterNotes);

            var chunkOutputs = new List<MtaChunkOutput>();
            for (int chunkIdx = 0; chunkIdx < chunks.Count; chunkIdx++)
            {
                var (chunkReport, chunkOut) = results[chunkIdx];
                if (chunkIdx == 0 && extraLogs != null)
                    chunkReport.Logs.InsertRange(0, extraLogs);
                if (chunkOut != null) chunkOutputs.Add(chunkOut);
                overall.Reports.Add(chunkReport);
                if (!dryRun)
                {
                    string safeName = SingleAssetConverter.SanitizeFileName(
                        $"{(string.IsNullOrEmpty(targetRelDir) ? "" : targetRelDir.Replace(Path.DirectorySeparatorChar, '_') + "_")}{chunkReport.AssetName}");
                    chunkReport.WriteToDisk(reportDir, safeName);
                }
            }
            foreach (var (rep, outp, _) in instanceResults)
            {
                if (outp != null) chunkOutputs.Add(outp);
                overall.Reports.Add(rep);
                if (!dryRun)
                    rep.WriteToDisk(reportDir, SingleAssetConverter.SanitizeFileName(
                        $"{(string.IsNullOrEmpty(targetRelDir) ? "" : targetRelDir.Replace(Path.DirectorySeparatorChar, '_') + "_")}{rep.AssetName}"));
            }

            if (!dryRun && config.WriteMtaResource && chunkOutputs.Count > 0 && overall.Reports.Count > 0)
            {
                var first = overall.Reports[0];
                try
                {
                    string resDir = MtaResourceWriter.Write(targetDir, mergedBasePrefix, chunkOutputs, config);
                    overall.ExtraOutputFiles.AddRange(Directory.GetFiles(resDir, "*", SearchOption.AllDirectories));
                    first.Logs.Add($"MTA resource written: {resDir} (meta.xml, client.lua, lights.json, {chunkOutputs.Count} chunk(s), {chunkOutputs.Sum(c => c.Lights.Count)} light(s)).");
                }
                catch (Exception ex)
                {
                    first.Warnings.Add($"MTA resource could not be written: {ex.Message}");
                }
                if (!string.IsNullOrEmpty(first.AssetName))
                {
                    string safeName = SingleAssetConverter.SanitizeFileName(
                        $"{(string.IsNullOrEmpty(targetRelDir) ? "" : targetRelDir.Replace(Path.DirectorySeparatorChar, '_') + "_")}{first.AssetName}");
                    first.WriteToDisk(reportDir, safeName);
                }
            }

            return overall;
        }

        internal static YtypIndex LoadYtypIndex(List<DiscoveredYmapSource> ytypSources)
        {
            var index = new YtypIndex();
            if (ytypSources == null || ytypSources.Count == 0)
                return index;

            foreach (var src in ytypSources)
            {
                try
                {
                    byte[] data = src.RpfEntry != null
                        ? RpfArchiveReader.ExtractRawBytes(src.RpfEntry)
                        : File.ReadAllBytes(src.LooseFilePath);

                    if (data == null || data.Length < 4) continue;
                    uint magic = BitConverter.ToUInt32(data, 0);
                    if (magic == Rsc7Parser.MagicFxap || magic == Rsc7Parser.MagicRsc8)
                    {
                        index.Warnings.Add($"Skipped protected YTYP '{src.BaseName}'.");
                        continue;
                    }

                    if (LooksLikeXml(data))
                    {
                        ParseXmlYtyp(data, index);
                        continue;
                    }

                    var ytyp = new YtypFile();
                    if (src.RpfEntry != null)
                        ytyp.Load(data, src.RpfEntry);
                    else if (magic == Rsc7Parser.MagicRsc7)
                        ytyp.Load(data);
                    else
                        continue;

                    if (ytyp.Strings != null)
                    {
                        foreach (string s in ytyp.Strings)
                        {
                            if (!string.IsNullOrEmpty(s))
                                JenkIndex.Ensure(s);
                        }
                    }

                    if (ytyp.AllArchetypes == null) continue;
                    foreach (var arch in ytyp.AllArchetypes)
                    {
                        if (arch == null) continue;
                        string archName = NormalizeRawName(arch.Name);
                        uint archHash = arch.Hash;
                        string texDict = NormalizeRawName(arch._BaseArchetypeDef.textureDictionary.ToString());
                        if (!string.IsNullOrEmpty(texDict))
                        {
                            if (archHash != 0) index.TextureDictHintsByArchHash[archHash] = texDict;
                            if (!string.IsNullOrEmpty(archName)) index.TextureDictHintsByArchName[archName] = texDict;
                        }

                        if (!(arch is MloArchetype mlo)) continue;

                        var parsedMlo = new ParsedMloDef
                        {
                            Name = archName,
                            Hash = archHash != 0 ? archHash : (!string.IsNullOrEmpty(archName) ? JenkHash.GenHash(archName.ToLowerInvariant()) : 0u)
                        };

                        if (mlo.entities != null)
                        {
                            foreach (var me in mlo.entities)
                            {
                                if (me == null) continue;
                                var pe = ConvertRawCEntityDef(me._Data);
                                if (pe != null) parsedMlo.Entities.Add(pe);
                            }
                        }

                        if (mlo.entitySets != null)
                        {
                            foreach (var ms in mlo.entitySets)
                            {
                                if (ms == null) continue;
                                string setName = NormalizeRawName(ms._Data.name.ToString());
                                var pSet = new ParsedMloEntitySet
                                {
                                    Name = setName,
                                    NameHash = ms._Data.name.Hash != 0
                                        ? ms._Data.name.Hash
                                        : (!string.IsNullOrEmpty(setName) ? JenkHash.GenHash(setName.ToLowerInvariant()) : 0u)
                                };
                                if (ms.Entities != null)
                                {
                                    foreach (var se in ms.Entities)
                                    {
                                        if (se == null) continue;
                                        var pe = ConvertRawCEntityDef(se._Data);
                                        if (pe != null) pSet.Entities.Add(pe);
                                    }
                                }
                                parsedMlo.EntitySets.Add(pSet);
                            }
                        }

                        if (parsedMlo.Hash != 0 && !index.MlosByHash.ContainsKey(parsedMlo.Hash))
                            index.MlosByHash[parsedMlo.Hash] = parsedMlo;
                        if (!string.IsNullOrEmpty(parsedMlo.Name) && !index.MlosByName.ContainsKey(parsedMlo.Name))
                            index.MlosByName[parsedMlo.Name] = parsedMlo;
                    }
                }
                catch (Exception ex)
                {
                    index.Warnings.Add($"Failed reading YTYP '{src.BaseName}': {ex.Message}");
                }
            }

            return index;
        }

        private static void ParseXmlYtyp(byte[] data, YtypIndex index)
        {
            string xmlText = Encoding.UTF8.GetString(data).TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
            var doc = XDocument.Parse(xmlText);
            var root = doc.Root;
            var archsNode = root?.Element("archetypes");
            if (archsNode == null) return;

            foreach (var item in archsNode.Elements("Item"))
            {
                string typeAttr = item.Attribute("type")?.Value ?? string.Empty;
                string archText = item.Element("name")?.Value?.Trim();
                if (string.IsNullOrEmpty(archText)) continue;

                uint archHash = ParseXmlHash(archText);
                string archName = archText.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? null : archText;
                if (!string.IsNullOrEmpty(archName)) JenkIndex.Ensure(archName);

                string texDict = NormalizeRawName(item.Element("textureDictionary")?.Value?.Trim());
                if (!string.IsNullOrEmpty(texDict))
                {
                    if (archHash != 0) index.TextureDictHintsByArchHash[archHash] = texDict;
                    if (!string.IsNullOrEmpty(archName)) index.TextureDictHintsByArchName[archName] = texDict;
                }

                if (!typeAttr.Contains("CMloArchetypeDef", StringComparison.OrdinalIgnoreCase))
                    continue;

                var parsedMlo = new ParsedMloDef { Name = archName, Hash = archHash };
                var entsNode = item.Element("entities");
                if (entsNode != null)
                {
                    foreach (var entEl in entsNode.Elements("Item"))
                    {
                        var pe = ParseXmlEntityElement(entEl, isMloInstance: false);
                        if (pe != null) parsedMlo.Entities.Add(pe);
                    }
                }

                var setsNode = item.Element("entitySets");
                if (setsNode != null)
                {
                    foreach (var setEl in setsNode.Elements("Item"))
                    {
                        string setText = setEl.Element("name")?.Value?.Trim();
                        var pSet = new ParsedMloEntitySet
                        {
                            Name = string.IsNullOrEmpty(setText) || setText.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? null : setText,
                            NameHash = ParseXmlHash(setText)
                        };
                        var setEnts = setEl.Element("entities");
                        if (setEnts != null)
                        {
                            foreach (var entEl in setEnts.Elements("Item"))
                            {
                                var pe = ParseXmlEntityElement(entEl, isMloInstance: false);
                                if (pe != null) pSet.Entities.Add(pe);
                            }
                        }
                        parsedMlo.EntitySets.Add(pSet);
                    }
                }

                if (parsedMlo.Hash != 0 && !index.MlosByHash.ContainsKey(parsedMlo.Hash))
                    index.MlosByHash[parsedMlo.Hash] = parsedMlo;
                if (!string.IsNullOrEmpty(parsedMlo.Name) && !index.MlosByName.ContainsKey(parsedMlo.Name))
                    index.MlosByName[parsedMlo.Name] = parsedMlo;
            }
        }

        internal static List<ParsedYmapEntity> LoadAndExpandYmapEntities(
            DiscoveredYmapSource source,
            YtypIndex ytypIndex,
            HashSet<string> missingMloDefs)
        {
            var rawList = LoadYmapEntities(source);
            var expanded = new List<ParsedYmapEntity>(rawList.Count);

            foreach (var ent in rawList)
            {
                if (!ent.IsMlo)
                {
                    ent.SourceYmap = source.BaseName;
                    expanded.Add(ent);
                    continue;
                }

                ParsedMloDef mloDef = null;
                if (ent.ArchetypeHash != 0)
                    ytypIndex.MlosByHash.TryGetValue(ent.ArchetypeHash, out mloDef);
                if (mloDef == null && !string.IsNullOrWhiteSpace(ent.ArchetypeName))
                    ytypIndex.MlosByName.TryGetValue(ent.ArchetypeName, out mloDef);

                if (mloDef == null)
                {
                    missingMloDefs.Add(!string.IsNullOrWhiteSpace(ent.ArchetypeName)
                        ? ent.ArchetypeName
                        : $"0x{ent.ArchetypeHash:X8}");
                    continue;
                }

                foreach (var child in mloDef.Entities)
                {
                    var worldChild = TransformMloChild(ent, child);
                    worldChild.SourceYmap = source.BaseName;
                    expanded.Add(worldChild);
                }

                if (mloDef.EntitySets.Count > 0)
                {
                    var activeHashSet = new HashSet<uint>(ent.DefaultEntitySetHashes);
                    var activeNameSet = new HashSet<string>(ent.DefaultEntitySetNames, StringComparer.OrdinalIgnoreCase);

                    foreach (var set in mloDef.EntitySets)
                    {
                        bool isEnabled = (set.NameHash != 0 && activeHashSet.Contains(set.NameHash)) ||
                                         (!string.IsNullOrEmpty(set.Name) && activeNameSet.Contains(set.Name));
                        if (!isEnabled) continue;

                        foreach (var child in set.Entities)
                        {
                            var worldChild = TransformMloChild(ent, child);
                            worldChild.SourceYmap = source.BaseName;
                            expanded.Add(worldChild);
                        }
                    }
                }
            }

            return expanded;
        }

        private static ParsedYmapEntity TransformMloChild(ParsedYmapEntity parent, ParsedYmapEntity child)
        {
            Vector3 worldPos = parent.Position + Vector3.Transform(child.Position * parent.Scale, parent.Orientation);
            Quaternion worldOri = NormalizeSafe(Quaternion.Multiply(parent.Orientation, child.Orientation));
            Vector3 worldScale = SanitizeScale(parent.Scale * child.Scale);

            return new ParsedYmapEntity
            {
                ArchetypeName = child.ArchetypeName,
                ArchetypeHash = child.ArchetypeHash,
                Position = worldPos,
                Orientation = worldOri,
                Scale = worldScale,
                LodLevel = child.LodLevel,
                IsMlo = false,
                MloParent = parent
            };
        }

        private static ParsedYmapEntity ConvertRawCEntityDef(CEntityDef raw)
        {
            string name = NormalizeRawName(raw.archetypeName.ToString());
            Quaternion ori = new Quaternion(raw.rotation.X, raw.rotation.Y, raw.rotation.Z, raw.rotation.W);
            if (ori != Quaternion.Identity) ori = Quaternion.Inverse(NormalizeSafe(ori));

            return new ParsedYmapEntity
            {
                ArchetypeName = name,
                ArchetypeHash = raw.archetypeName.Hash,
                Position = new Vector3(raw.position.X, raw.position.Y, raw.position.Z),
                Orientation = NormalizeSafe(ori),
                Scale = SanitizeScale(new Vector3(raw.scaleXY, raw.scaleXY, raw.scaleZ)),
                LodLevel = raw.lodLevel,
                IsMlo = false
            };
        }

        private static List<ParsedYmapEntity> LoadYmapEntities(DiscoveredYmapSource source)
        {
            byte[] data = source.RpfEntry != null
                ? RpfArchiveReader.ExtractRawBytes(source.RpfEntry)
                : File.ReadAllBytes(source.LooseFilePath);

            if (data == null || data.Length < 4)
                throw new InvalidDataException($"YMAP file '{source.SourcePath}' is empty or invalid.");

            uint magic = BitConverter.ToUInt32(data, 0);
            if (magic == Rsc7Parser.MagicFxap)
                throw new AssetProtectionException(source.SourcePath, $"YMAP '{source.BaseName}' is protected by FXAP.");
            if (magic == Rsc7Parser.MagicRsc8)
                throw new AssetProtectionException(source.SourcePath, $"YMAP '{source.BaseName}' uses unsupported RSC8 container.");

            if (LooksLikeXml(data))
                return ParseXmlYmap(data);

            var ymap = new YmapFile();
            if (source.RpfEntry != null)
            {
                ymap.Load(data, source.RpfEntry);
            }
            else if (magic == Rsc7Parser.MagicRsc7)
            {
                ymap.Load(data);
            }
            else
            {
                var fakeEntry = new RpfBinaryFileEntry
                {
                    Name = Path.GetFileName(source.BaseName + ".ymap"),
                    NameLower = Path.GetFileName(source.BaseName + ".ymap").ToLowerInvariant()
                };
                ymap.Load(data, fakeEntry);
            }

            var list = new List<ParsedYmapEntity>();
            if (ymap.AllEntities != null)
            {
                foreach (var ent in ymap.AllEntities)
                {
                    if (ent == null) continue;
                    var pe = new ParsedYmapEntity
                    {
                        ArchetypeName = NormalizeRawName(ent.Name),
                        ArchetypeHash = ent._CEntityDef.archetypeName.Hash,
                        Position = ToSysVec3(ent.Position),
                        Orientation = NormalizeSafe(ToSysQuat(ent.Orientation)),
                        Scale = SanitizeScale(ToSysVec3(ent.Scale)),
                        LodLevel = ent._CEntityDef.lodLevel,
                        NumChildren = (int)ent._CEntityDef.numChildren,
                        IsMlo = ent.IsMlo
                    };

                    if (ent.IsMlo && ent.MloInstance?.defaultEntitySets != null)
                    {
                        foreach (var hs in ent.MloInstance.defaultEntitySets)
                        {
                            if (hs.Hash != 0) pe.DefaultEntitySetHashes.Add(hs.Hash);
                            string hsName = NormalizeRawName(hs.ToString());
                            if (!string.IsNullOrEmpty(hsName)) pe.DefaultEntitySetNames.Add(hsName);
                        }
                    }

                    list.Add(pe);
                }
            }

            return list;
        }

        private static bool LooksLikeXml(byte[] data)
        {
            int i = 0;
            if (data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF)
                i = 3;
            while (i < data.Length && (data[i] == ' ' || data[i] == '\t' || data[i] == '\r' || data[i] == '\n'))
                i++;
            return i < data.Length && data[i] == '<';
        }

        private static List<ParsedYmapEntity> ParseXmlYmap(byte[] data)
        {
            string xmlText = Encoding.UTF8.GetString(data).TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
            var doc = XDocument.Parse(xmlText);
            var root = doc.Root;
            var entitiesNode = root?.Element("entities");
            if (entitiesNode == null) return new List<ParsedYmapEntity>();

            var list = new List<ParsedYmapEntity>();
            foreach (var item in entitiesNode.Elements("Item"))
            {
                string typeAttr = item.Attribute("type")?.Value ?? string.Empty;
                bool isMloInst = typeAttr.Contains("CMloInstanceDef", StringComparison.OrdinalIgnoreCase);
                if (!string.IsNullOrEmpty(typeAttr) &&
                    !typeAttr.Contains("CEntityDef", StringComparison.OrdinalIgnoreCase) &&
                    !isMloInst)
                {
                    continue;
                }

                var pe = ParseXmlEntityElement(item, isMloInst);
                if (pe != null) list.Add(pe);
            }

            return list;
        }

        private static ParsedYmapEntity ParseXmlEntityElement(XElement item, bool isMloInstance)
        {
            string archText = item.Element("archetypeName")?.Value?.Trim();
            if (string.IsNullOrEmpty(archText)) return null;

            uint archHash = ParseXmlHash(archText);
            string archName = NormalizeRawName(archText);

            var posEl = item.Element("position");
            var rotEl = item.Element("rotation");
            Vector3 pos = new Vector3(
                ParseFloatAttr(posEl, "x", 0f),
                ParseFloatAttr(posEl, "y", 0f),
                ParseFloatAttr(posEl, "z", 0f));

            // CodeWalker XML exports raw _CEntityDef.rotation (inverted vs world orientation), whereas CMloInstanceDef is not inverted
            Quaternion rawRot = new Quaternion(
                ParseFloatAttr(rotEl, "x", 0f),
                ParseFloatAttr(rotEl, "y", 0f),
                ParseFloatAttr(rotEl, "z", 0f),
                ParseFloatAttr(rotEl, "w", 1f));
            Quaternion ori = (!isMloInstance && rawRot != Quaternion.Identity)
                ? Quaternion.Inverse(NormalizeSafe(rawRot))
                : NormalizeSafe(rawRot);

            float sxy = ParseFloatAttr(item.Element("scaleXY"), "value", 1f);
            float sz = ParseFloatAttr(item.Element("scaleZ"), "value", 1f);
            Vector3 scale = SanitizeScale(new Vector3(sxy, sxy, sz));

            string lodText = item.Element("lodLevel")?.Value?.Trim() ?? string.Empty;
            Enum.TryParse(lodText, ignoreCase: true, out rage__eLodType lodLevel);

            var pe = new ParsedYmapEntity
            {
                ArchetypeName = archName,
                ArchetypeHash = archHash,
                Position = pos,
                Orientation = NormalizeSafe(ori),
                Scale = scale,
                LodLevel = lodLevel,
                NumChildren = (int)ParseFloatAttr(item.Element("numChildren"), "value", 0f),
                IsMlo = isMloInstance
            };

            if (isMloInstance)
            {
                var defSets = item.Element("defaultEntitySets");
                if (defSets != null)
                {
                    foreach (var sEl in defSets.Elements("Item"))
                    {
                        string val = sEl.Value?.Trim();
                        if (string.IsNullOrEmpty(val)) continue;
                        uint h = ParseXmlHash(val);
                        if (h != 0) pe.DefaultEntitySetHashes.Add(h);
                        string clean = NormalizeRawName(val);
                        if (!string.IsNullOrEmpty(clean)) pe.DefaultEntitySetNames.Add(clean);
                    }
                }
            }

            return pe;
        }

        internal static ConversionJob ResolveArchetypeJob(ParsedYmapEntity ent, DiscoveryResult discovery)
        {
            if (!string.IsNullOrWhiteSpace(ent.ArchetypeName))
            {
                if (discovery.ModelArchetypesByName.TryGetValue(ent.ArchetypeName, out var exact))
                    return exact;
                string clean = Path.GetFileNameWithoutExtension(ent.ArchetypeName.Trim());
                if (discovery.ModelArchetypesByName.TryGetValue(clean, out var stemMatch))
                    return stemMatch;
                uint h = JenkHash.GenHash(clean.ToLowerInvariant());
                if (discovery.ModelArchetypesByHash.TryGetValue(h, out var hashFromName))
                    return hashFromName;
            }

            if (ent.ArchetypeHash != 0 && discovery.ModelArchetypesByHash.TryGetValue(ent.ArchetypeHash, out var hashMatch))
                return hashMatch;

            return null;
        }

        private static void AddLights(List<SceneLight> target, LightAttributes[] items, string name)
        {
            if (items == null) return;
            foreach (var a in items)
                if (a != null) target.Add(SceneLight.FromGtaV(a, name));
        }

        /// <summary>A light in GTA V world space, with the index of the chunk that emits it (2DFX/MTA).</summary>
        internal sealed class WorldLight
        {
            public SceneLight Light { get; set; }
            public PlacedEntity Owner { get; set; }
        }

        /// <summary>
        /// Lights for YMAP entities whose archetype is not in the input: base-game light props matched by the
        /// preset table, or (heuristic) any unknown prop in a YMAP whose name contains "light".
        /// </summary>
        internal static SceneLight TryCreateExternalLight(ParsedYmapEntity ent, LightPresetTable presets, ConversionConfig config, out bool heuristic)
        {
            heuristic = false;
            string label = string.IsNullOrWhiteSpace(ent.ArchetypeName) ? $"0x{ent.ArchetypeHash:X8}" : ent.ArchetypeName;
            var preset = presets?.Find(ent.ArchetypeName, ent.ArchetypeHash);
            if (preset == null && config.LightsFromUnknownPropsInLightYmaps &&
                (ent.SourceYmap ?? string.Empty).IndexOf("light", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                preset = LightPresetTable.GenericUnknown;
                heuristic = true;
            }
            if (preset == null) return null;

            var local = preset.ToLocalLight(label, heuristic ? "heuristic" : "preset");
            var world = Matrix4x4.CreateScale(ent.Scale) * Matrix4x4.CreateFromQuaternion(ent.Orientation) * Matrix4x4.CreateTranslation(ent.Position);
            return local.Transformed(world, ent.Orientation, 1f);
        }

        internal static CachedArchetype LoadArchetype(
            ConversionJob job,
            ParsedYmapEntity ent,
            YtypIndex ytypIndex,
            ConversionConfig config,
            SharedTexturePool sharedTextures)
        {
            var result = new CachedArchetype { Job = job };
            try
            {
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
                    AddLights(result.Lights, yft.Fragment?.LightAttributes?.data_items, job.BaseName);
                    embeddedBounds = yft.Fragment?.PhysicsLODGroup?.PhysicsLOD1?.Bound ?? (drawable as Drawable)?.Bound;
                }
                else if (job.PrimaryKind == SourceAssetKind.Ydd)
                {
                    var ydd = job.PrimaryRpfEntry != null
                        ? RpfArchiveReader.LoadFromRpfEntry<YddFile>(job.PrimaryRpfEntry)
                        : Rsc7Parser.LoadYdd(job.PrimaryPath);
                    var drawables = ydd.Drawables;
                    if (drawables != null && drawables.Length > 0)
                    {
                        drawable = (config.SkipLodAssets
                            ? drawables.FirstOrDefault(d => d != null && !AssetDiscovery.IsLodOrHelperName(d.Name))
                            : null) ?? drawables.FirstOrDefault(d => d != null);
                        embeddedBounds = (drawable as Drawable)?.Bound;
                    }
                }

                if (drawable == null)
                {
                    result.Error = "No Drawable geometry in archetype.";
                    return result;
                }

                var ytd = SingleAssetConverter.LoadOptionalYtd(job);
                var ybn = SingleAssetConverter.LoadOptionalYbn(job);

                result.RawMesh = MeshExtractor.ExtractStaticMesh(drawable, job.BaseName, config.TargetLod, config.DecalLift);
                if (result.Lights.Count == 0)
                    AddLights(result.Lights, (drawable as Drawable)?.LightAttributes?.data_items, job.BaseName);
                result.Textures = SingleAssetConverter.CollectTextures(drawable.ShaderGroup?.TextureDictionary, ytd?.TextureDict);

                // If YTYP declared a shared TextureDictionary for this archetype and no paired YTD was attached, SharedTexturePool resolves via material names
                if (result.Textures.Count == 0 && sharedTextures != null)
                {
                    string hintDict = null;
                    if (ent.ArchetypeHash != 0) ytypIndex.TextureDictHintsByArchHash.TryGetValue(ent.ArchetypeHash, out hintDict);
                    if (hintDict == null && !string.IsNullOrEmpty(job.BaseName))
                        ytypIndex.TextureDictHintsByArchName.TryGetValue(job.BaseName, out hintDict);

                    foreach (var mat in result.RawMesh.Materials)
                    {
                        if (string.IsNullOrWhiteSpace(mat.DiffuseTextureName)) continue;
                        if (sharedTextures.TryResolve(mat.DiffuseTextureName.Trim(), out var sharedTex) &&
                            !result.Textures.Any(t => string.Equals(t.Name, sharedTex.Name, StringComparison.OrdinalIgnoreCase)))
                        {
                            result.Textures.Add(sharedTex);
                        }
                    }
                }

                if (config.CollisionMode != CollisionMode.Disabled)
                {
                    var localColCfg = new ConversionConfig
                    {
                        CollisionMode = config.CollisionMode,
                        ScaleFactor = 1.0f,
                        PivotMode = PivotMode.Keep
                    };
                    Bounds activeBounds = ybn?.Bounds ?? embeddedBounds;
                    result.BaseCol = ColConverter.Convert(activeBounds, result.RawMesh, job.BaseName, localColCfg, result.Warnings);
                }
            }
            catch (AssetProtectionException ex)
            {
                result.IsProtected = true;
                result.Error = ex.Message;
            }
            catch (Exception ex)
            {
                result.Error = $"{ex.GetType().Name}: {ex.Message}";
            }

            return result;
        }

        private static List<List<PlacedEntity>> PartitionEntitiesSpatially(List<PlacedEntity> placed, int chunkCount)
        {
            if (chunkCount <= 1 || placed.Count <= 1)
                return new List<List<PlacedEntity>> { placed };

            int k = Math.Min(chunkCount, placed.Count);
            float minX = placed.Min(p => p.SortPosition.X);
            float maxX = placed.Max(p => p.SortPosition.X);
            float minY = placed.Min(p => p.SortPosition.Y);
            float maxY = placed.Max(p => p.SortPosition.Y);

            bool sortByX = (maxX - minX) >= (maxY - minY);
            var sorted = placed
                .OrderBy(p => sortByX ? p.SortPosition.X : p.SortPosition.Y)
                .ThenBy(p => sortByX ? p.SortPosition.Y : p.SortPosition.X)
                .ThenBy(p => p.SortPosition.Z)
                .ToList();

            int n = sorted.Count;
            var cumWeights = new long[n];
            long running = 0;
            for (int i = 0; i < n; i++)
            {
                running += Math.Max(1, sorted[i].Archetype.RawMesh.Vertices.Count);
                cumWeights[i] = running;
            }

            // Pick K-1 cut indices strictly inside [prevCut + 1 .. n - (K - c)] so all K chunks are guaranteed non-empty
            var cuts = new List<int>(k - 1);
            int prevCut = 0;
            for (int c = 1; c < k; c++)
            {
                long targetWeight = (running * c) / k;
                int minIdx = prevCut + 1;
                int maxIdx = n - (k - c);
                int bestIdx = minIdx;
                long bestDiff = long.MaxValue;

                for (int idx = minIdx; idx <= maxIdx; idx++)
                {
                    long diff = Math.Abs(cumWeights[idx - 1] - targetWeight);
                    if (diff < bestDiff)
                    {
                        bestDiff = diff;
                        bestIdx = idx;
                    }
                }

                cuts.Add(bestIdx);
                prevCut = bestIdx;
            }

            var chunks = new List<List<PlacedEntity>>(k);
            int start = 0;
            foreach (int cut in cuts)
            {
                chunks.Add(sorted.GetRange(start, cut - start));
                start = cut;
            }
            chunks.Add(sorted.GetRange(start, n - start));
            return chunks;
        }

        /// <summary>
        /// Replaces each placement of a model over <paramref name="maxTris"/> triangles by placements of spatial pieces
        /// (recursive median cut of triangle centres along the longest axis). Pieces keep the entity transform, so they
        /// line up exactly; shared border vertices are duplicated with the same position, so there are no cracks.
        /// Collision and drawable lights stay with piece 1.
        /// </summary>
        internal static List<PlacedEntity> SplitOversizedPlacements(List<PlacedEntity> placed, int maxTris, out List<string> logs, float maxRadius = 0f)
        {
            logs = new List<string>();
            var piecesOf = new Dictionary<CachedArchetype, List<CachedArchetype>>();
            var result = new List<PlacedEntity>(placed.Count);
            foreach (var p in placed)
            {
                var arch = p.Archetype;
                bool tooMany = arch?.RawMesh != null && arch.RawMesh.Triangles.Count > maxTris;
                bool tooBig = arch?.RawMesh != null && maxRadius > 0 && arch.RawMesh.Triangles.Count > 1 &&
                              LocalRadius(arch.RawMesh.Vertices.Select(v => v.Position)) * MaxAbs(p.Entity.Scale) > maxRadius;
                if (arch?.RawMesh == null || arch.PieceCount > 1 || (!tooMany && !tooBig))
                {
                    result.Add(p);
                    continue;
                }
                if (!piecesOf.TryGetValue(arch, out var pieces))
                {
                    float localMax = maxRadius > 0 ? maxRadius / Math.Max(1e-4f, MaxAbs(p.Entity.Scale)) : 0f;
                    pieces = SplitArchetype(arch, maxTris, localMax);
                    piecesOf[arch] = pieces;
                    logs.Add($"Split '{arch.Job?.BaseName ?? arch.RawMesh.Name}' ({arch.RawMesh.Triangles.Count} triangles, radius {LocalRadius(arch.RawMesh.Vertices.Select(v => v.Position)):0.#}) into {pieces.Count} spatial pieces of at most {maxTris} triangles" +
                             (localMax > 0 ? $" and radius {localMax:0.#}" : "") + $" ({string.Join(", ", pieces.Select(x => x.RawMesh.Triangles.Count))}).");
                }
                foreach (var piece in pieces)
                    result.Add(new PlacedEntity { Entity = p.Entity, Archetype = piece });
            }
            return result;
        }

        private static float MaxAbs(Vector3 v) => Math.Max(Math.Abs(v.X), Math.Max(Math.Abs(v.Y), Math.Abs(v.Z)));

        /// <summary>Half the diagonal of the axis-aligned bounds of the points.</summary>
        internal static float LocalRadius(IEnumerable<Vector3> points)
        {
            var min = new Vector3(float.MaxValue); var max = new Vector3(float.MinValue);
            bool any = false;
            foreach (var p in points) { any = true; min = Vector3.Min(min, p); max = Vector3.Max(max, p); }
            return any ? (max - min).Length() * 0.5f : 0f;
        }

        private static (Vector3 Min, Vector3 Max) EntityWorldBounds(PlacedEntity p, Dictionary<PlacedEntity, (Vector3 Min, Vector3 Max)> cache)
        {
            if (cache != null && cache.TryGetValue(p, out var b)) return b;
            var ent = p.Entity;
            var world = Matrix4x4.CreateScale(ent.Scale) * Matrix4x4.CreateFromQuaternion(ent.Orientation) * Matrix4x4.CreateTranslation(ent.Position);
            var min = new Vector3(float.MaxValue); var max = new Vector3(float.MinValue);
            var verts = p.Archetype?.RawMesh?.Vertices;
            if (verts == null || verts.Count == 0) { min = max = ent.Position; }
            else
                foreach (var v in verts)
                {
                    var w = Vector3.Transform(v.Position, world);
                    min = Vector3.Min(min, w); max = Vector3.Max(max, w);
                }
            b = (min, max);
            if (cache != null) cache[p] = b;
            return b;
        }

        private static (Vector3 Min, Vector3 Max) WorldBounds(IEnumerable<PlacedEntity> entities, Dictionary<PlacedEntity, (Vector3 Min, Vector3 Max)> cache)
        {
            var min = new Vector3(float.MaxValue); var max = new Vector3(float.MinValue);
            bool any = false;
            foreach (var p in entities)
            {
                var b = EntityWorldBounds(p, cache);
                min = Vector3.Min(min, b.Min); max = Vector3.Max(max, b.Max); any = true;
            }
            return any ? (min, max) : (Vector3.Zero, Vector3.Zero);
        }

        /// <summary>Centre of the world-space bounds of the entities' geometry (GTA V units).</summary>
        internal static Vector3 GeometryCenter(IEnumerable<PlacedEntity> entities, Dictionary<PlacedEntity, (Vector3 Min, Vector3 Max)> cache = null)
        {
            var b = WorldBounds(entities, cache);
            return (b.Min + b.Max) * 0.5f;
        }

        /// <summary>Half the diagonal of the world-space bounds of the entities' geometry (GTA V units).</summary>
        internal static float GeometryRadius(IEnumerable<PlacedEntity> entities, Dictionary<PlacedEntity, (Vector3 Min, Vector3 Max)> cache = null)
        {
            var b = WorldBounds(entities, cache);
            return (b.Max - b.Min).Length() * 0.5f;
        }

        private static List<CachedArchetype> SplitArchetype(CachedArchetype arch, int maxTris, float maxRadius = 0f)
        {
            var src = arch.RawMesh;
            var centers = new Vector3[src.Triangles.Count];
            for (int i = 0; i < centers.Length; i++)
            {
                var t = src.Triangles[i];
                centers[i] = (src.Vertices[t.A].Position + src.Vertices[t.B].Position + src.Vertices[t.C].Position) / 3f;
            }
            var groups = new List<int[]>();
            float VertexRadius(int[] tris)
            {
                var vmin = new Vector3(float.MaxValue); var vmax = new Vector3(float.MinValue);
                foreach (int ti in tris)
                {
                    var t = src.Triangles[ti];
                    foreach (int vi in new[] { t.A, t.B, t.C })
                    {
                        vmin = Vector3.Min(vmin, src.Vertices[vi].Position);
                        vmax = Vector3.Max(vmax, src.Vertices[vi].Position);
                    }
                }
                return (vmax - vmin).Length() * 0.5f;
            }
            void Cut(int[] tris)
            {
                bool tooBig = maxRadius > 0 && tris.Length > 1 && VertexRadius(tris) > maxRadius;
                if (tris.Length <= maxTris && !tooBig) { groups.Add(tris); return; }
                var min = new Vector3(float.MaxValue); var max = new Vector3(float.MinValue);
                foreach (int ti in tris) { min = Vector3.Min(min, centers[ti]); max = Vector3.Max(max, centers[ti]); }
                var ext = max - min;
                int axis = ext.X >= ext.Y && ext.X >= ext.Z ? 0 : (ext.Y >= ext.Z ? 1 : 2);
                float Key(int ti) => axis == 0 ? centers[ti].X : axis == 1 ? centers[ti].Y : centers[ti].Z;
                // Cut into ceil(n / max) slabs' worth: halves when even, else the first part holds whole pieces.
                // A cut for size only halves.
                int parts = Math.Max(2, (tris.Length + maxTris - 1) / maxTris);
                int left = (parts / 2) * (tris.Length / parts);
                if (left <= 0 || left >= tris.Length) left = tris.Length / 2;
                if (left <= 0) { groups.Add(tris); return; }
                var sorted = tris.OrderBy(Key).ThenBy(ti => ti).ToArray();
                Cut(sorted.Take(left).ToArray());
                Cut(sorted.Skip(left).ToArray());
            }
            Cut(Enumerable.Range(0, src.Triangles.Count).ToArray());

            var pieces = new List<CachedArchetype>(groups.Count);
            for (int gi = 0; gi < groups.Count; gi++)
            {
                var remap = new Dictionary<int, int>();
                var mesh = new MeshData
                {
                    Name = $"{src.Name}_p{gi + 1}",
                    Materials = src.Materials,
                    SourceBounds = src.SourceBounds,
                    HasNormals = src.HasNormals,
                    HasTexCoords = src.HasTexCoords,
                    HasVertexColors = src.HasVertexColors,
                    HasNightVertexColors = src.HasNightVertexColors
                };
                var c = Vector3.Zero;
                foreach (int ti in groups[gi])
                {
                    var t = src.Triangles[ti];
                    int Map(int v)
                    {
                        if (!remap.TryGetValue(v, out int nv))
                        {
                            nv = mesh.Vertices.Count;
                            remap[v] = nv;
                            mesh.Vertices.Add(src.Vertices[v]);
                        }
                        return nv;
                    }
                    mesh.Triangles.Add(new MeshTriangle(Map(t.A), Map(t.B), Map(t.C), t.MaterialIndex));
                    c += centers[ti];
                }
                var piece = new CachedArchetype
                {
                    Job = arch.Job,
                    RawMesh = mesh,
                    Textures = arch.Textures,
                    BaseCol = gi == 0 ? arch.BaseCol : null,
                    IsProtected = arch.IsProtected,
                    Error = arch.Error,
                    PieceIndex = gi,
                    PieceCount = groups.Count,
                    LocalCenter = c / Math.Max(1, groups[gi].Length)
                };
                if (gi == 0)
                {
                    piece.Lights.AddRange(arch.Lights);
                    piece.Warnings.AddRange(arch.Warnings);
                }
                pieces.Add(piece);
            }
            return pieces;
        }

        /// <summary>
        /// Greedily merges consecutive chunks (the list is in spatial order) while the result stays within the limits,
        /// smallest pairs first, but never below <paramref name="minChunks"/> chunks.
        /// </summary>
        internal static List<List<PlacedEntity>> MergeSmallNeighbourChunks(List<List<PlacedEntity>> chunks, int maxVerts, int maxTris, int minChunks,
            float maxRadius = 0f, Dictionary<PlacedEntity, (Vector3 Min, Vector3 Max)> boundsCache = null)
        {
            var list = chunks.Select(c => new List<PlacedEntity>(c)).ToList();
            int Tris(List<PlacedEntity> c) => c.Sum(p => p.Archetype.RawMesh.Triangles.Count);
            int Verts(List<PlacedEntity> c) => c.Sum(p => p.Archetype.RawMesh.Vertices.Count);
            while (list.Count > minChunks)
            {
                int best = -1, bestTris = int.MaxValue;
                for (int i = 0; i + 1 < list.Count; i++)
                {
                    int t = Tris(list[i]) + Tris(list[i + 1]);
                    if (t > maxTris || Verts(list[i]) + Verts(list[i + 1]) > maxVerts || t >= bestTris) continue;
                    var merged = list[i].Concat(list[i + 1]).ToList();
                    if (!AllEntitiesWithinRadius(merged, ComputeCentroid(merged.Select(p => p.Entity.Position)), Col3SafeRadius)) continue;
                    if (maxRadius > 0 && GeometryRadius(merged, boundsCache) > maxRadius) continue;
                    bestTris = t; best = i;
                }
                if (best < 0) break;
                list[best].AddRange(list[best + 1]);
                list.RemoveAt(best + 1);
            }
            return list;
        }

        private static List<List<PlacedEntity>> SubSplitOversizedChunks(
            List<List<PlacedEntity>> initialChunks,
            int maxVerts,
            int maxTris,
            float maxRadius = 0f,
            Dictionary<PlacedEntity, (Vector3 Min, Vector3 Max)> boundsCache = null)
        {
            var result = new List<List<PlacedEntity>>();
            bool TooBig(List<PlacedEntity> c) => maxRadius > 0 && GeometryRadius(c, boundsCache) > maxRadius;
            foreach (var chunk in initialChunks)
            {
                int totalVerts = chunk.Sum(p => p.Archetype.RawMesh.Vertices.Count);
                int totalTris = chunk.Sum(p => p.Archetype.RawMesh.Triangles.Count);
                if (chunk.Count <= 1 || (totalVerts <= maxVerts && totalTris <= maxTris && !TooBig(chunk)))
                {
                    result.Add(chunk);
                    continue;
                }

                int neededByVerts = (int)Math.Ceiling((double)totalVerts / maxVerts);
                int neededByTris = (int)Math.Ceiling((double)totalTris / maxTris);
                int subCount = Math.Min(chunk.Count, Math.Max(2, Math.Max(neededByVerts, neededByTris)));

                var subChunks = PartitionEntitiesSpatially(chunk, subCount);
                foreach (var sub in subChunks)
                {
                    int sv = sub.Sum(p => p.Archetype.RawMesh.Vertices.Count);
                    int st = sub.Sum(p => p.Archetype.RawMesh.Triangles.Count);
                    if (sub.Count > 1 && (sv > maxVerts || st > maxTris || TooBig(sub)))
                    {
                        // Binary split spatially if a single greedy slice exceeded budget due to uneven mesh sizes
                        int mid = sub.Count / 2;
                        result.AddRange(SubSplitOversizedChunks(
                            new List<List<PlacedEntity>>
                            {
                                sub.GetRange(0, mid),
                                sub.GetRange(mid, sub.Count - mid)
                            },
                            maxVerts,
                            maxTris,
                            maxRadius,
                            boundsCache));
                    }
                    else
                    {
                        result.Add(sub);
                    }
                }
            }
            return result;
        }

        private static AssetReport BuildAndWriteChunk(
            List<PlacedEntity> entities,
            Vector3 chunkAnchor,
            Vector3 outputPlacementAnchor,
            string outName,
            string sourcePath,
            string mapLabel,
            string targetDir,
            ConversionConfig config,
            bool dryRun,
            SharedTexturePool sharedTextures,
            HashSet<string> unresolvedNames,
            HashSet<string> missingMloDefs,
            List<string> ytypWarnings,
            List<SceneLight> ownedWorldLights,
            List<SceneLight> allWorldLights,
            List<(Vector3, Vector3, Vector3)> worldOccluders,
            out MtaChunkOutput chunkOutput,
            ColPrimitiveSet mapCollision = null,
            BoundingBox3 mapCollisionBounds = null,
            SurfaceMapper surfaces = null,
            Dictionary<PlacedEntity, (Vector3 Min, Vector3 Max)> boundsCache = null)
        {
            chunkOutput = null;
            var sw = Stopwatch.StartNew();
            var report = new AssetReport
            {
                AssetName = outName,
                SourcePath = sourcePath,
                YmapMergedChunk = true,
                YmapEntityCount = entities.Count,
                PlacementOffset = new[]
                {
                    outputPlacementAnchor.X * config.ScaleFactor,
                    outputPlacementAnchor.Y * config.ScaleFactor,
                    outputPlacementAnchor.Z * config.ScaleFactor
                }
            };

            foreach (var w in ytypWarnings)
            {
                if (!report.Warnings.Contains(w))
                    report.Warnings.Add(w);
            }
            if (missingMloDefs.Count > 0)
            {
                report.Warnings.Add(
                    $"{missingMloDefs.Count} MLO instance(s) had no matching .ytyp loaded ({string.Join(", ", missingMloDefs.Take(4))}).");
            }
            if (unresolvedNames.Count > 0)
            {
                report.Warnings.Add(
                    $"{unresolvedNames.Count} external/base archetype(s) in '{mapLabel}' were not in input and skipped (e.g. {string.Join(", ", unresolvedNames.Take(4))}).");
            }

            // 1. Merge visual meshes & collect unique textures across all placed entities in this chunk
            var mergedMesh = new MeshData
            {
                Name = outName,
                HasNormals = false,
                HasTexCoords = false,
                HasVertexColors = false,
                HasNightVertexColors = false
            };

            var textureList = new List<Texture>();
            var textureSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var placed in entities)
            {
                var arch = placed.Archetype;
                var ent = placed.Entity;
                var src = arch.RawMesh;

                foreach (var w in arch.Warnings)
                {
                    // the map YBN replaces per-model stand-ins (see BuildMergedCollision)
                    if (mapCollisionBounds != null && w.StartsWith("No YBN/embedded collision found", StringComparison.Ordinal)) continue;
                    if (!report.Warnings.Contains(w))
                        report.Warnings.Add(w);
                }

                foreach (var tex in arch.Textures)
                {
                    if (tex == null) continue;
                    string key = tex.Name ?? $"tex_{tex.NameHash}";
                    if (textureSeen.Add(key))
                        textureList.Add(tex);
                }

                int matBase = mergedMesh.Materials.Count;
                foreach (var mat in src.Materials)
                {
                    mergedMesh.Materials.Add(new MeshMaterial
                    {
                        Name = mat.Name,
                        DiffuseTextureName = mat.DiffuseTextureName,
                        DiffuseColor = mat.DiffuseColor,
                        HasAlpha = mat.HasAlpha,
                        IsTwoSided = mat.IsTwoSided,
                        SourceShaderName = mat.SourceShaderName,
                        EmissiveMultiplier = mat.EmissiveMultiplier,
                        SourceTint = mat.SourceTint,
                        Decal = mat.Decal,
                        DecalMask = mat.DecalMask
                    });
                }
                mergedMesh.SkippedDecalTriangles += src.SkippedDecalTriangles;
                mergedMesh.LiftedDecalVertices += src.LiftedDecalVertices;

                mergedMesh.HasNormals |= src.HasNormals;
                mergedMesh.HasTexCoords |= src.HasTexCoords;
                mergedMesh.HasVertexColors |= src.HasVertexColors;
                mergedMesh.HasNightVertexColors |= src.HasNightVertexColors;

                Vector3 relPos = (ent.Position - chunkAnchor) * config.ScaleFactor;
                Vector3 totalScale = ent.Scale * config.ScaleFactor;
                var rotMat = Matrix4x4.CreateFromQuaternion(ent.Orientation);
                var worldMat = Matrix4x4.CreateScale(totalScale) * rotMat * Matrix4x4.CreateTranslation(relPos);
                bool flipWinding = (totalScale.X * totalScale.Y * totalScale.Z) < 0f;
                Vector3 invScale = new Vector3(
                    Math.Abs(totalScale.X) > 1e-6f ? 1f / totalScale.X : 1f,
                    Math.Abs(totalScale.Y) > 1e-6f ? 1f / totalScale.Y : 1f,
                    Math.Abs(totalScale.Z) > 1e-6f ? 1f / totalScale.Z : 1f);

                int vertBase = mergedMesh.Vertices.Count;
                bool useSrcColors = src.HasVertexColors;
                for (int i = 0; i < src.Vertices.Count; i++)
                {
                    var v = src.Vertices[i];
                    var pos = Vector3.Transform(v.Position, worldMat);

                    Vector3 norm = v.Normal;
                    if (norm.LengthSquared() > 1e-8f)
                    {
                        norm = Vector3.Transform(norm * invScale, rotMat);
                        float len = norm.Length();
                        norm = len > 1e-6f ? norm / len : Vector3.UnitZ;
                    }
                    else
                    {
                        norm = Vector3.UnitZ;
                    }

                    mergedMesh.Vertices.Add(new MeshVertex
                    {
                        Position = pos,
                        Normal = norm,
                        Uv = v.Uv,
                        Color = useSrcColors ? v.Color : RgbaColor.White,
                        NightColor = useSrcColors ? v.NightColor : RgbaColor.White
                    });
                }

                foreach (var t in src.Triangles)
                {
                    int b = flipWinding ? t.C : t.B;
                    int c = flipWinding ? t.B : t.C;
                    mergedMesh.Triangles.Add(new MeshTriangle(
                        vertBase + t.A,
                        vertBase + b,
                        vertBase + c,
                        matBase + t.MaterialIndex));
                }
            }

            // 2. Run MeshProcessor (preserve exact chunk origin & pre-applied ScaleFactor!)
            var chunkCfg = CloneConfigForChunk(config);
            if (!config.YmapSafeChunkSplit && (mergedMesh.Triangles.Count > SafeMtaObjectMaxTris || mergedMesh.Vertices.Count > SafeMtaObjectMaxVerts))
            {
                chunkCfg.PolyBudget = chunkCfg.PolyBudget > 0
                    ? Math.Min(chunkCfg.PolyBudget, 50000)
                    : 50000;
            }
            // Lights -> chunk-local space (same transform as the vertices)
            var toLocal = Matrix4x4.CreateTranslation(-chunkAnchor) * Matrix4x4.CreateScale(config.ScaleFactor);
            SceneLight ToChunk(SceneLight l) => l.Transformed(toLocal, Quaternion.Identity, config.ScaleFactor);
            var emitLights = (ownedWorldLights ?? new List<SceneLight>()).Select(ToChunk).ToList();
            var bakeLights = new List<SceneLight>();
            if (mergedMesh.Vertices.Count > 0)
            {
                var mb = BoundingBox3.FromVertices(mergedMesh.Vertices);
                foreach (var l in (allWorldLights ?? new List<SceneLight>()).Select(ToChunk))
                {
                    var closest = Vector3.Clamp(l.Position, mb.Min, mb.Max);
                    if ((closest - l.Position).Length() < l.Range) bakeLights.Add(l);
                }
            }

            // keep the chunk under the safe MTA triangle count when tessellating for lights
            chunkCfg.BakeTessellateMaxExtraTriangles = Math.Min(config.BakeTessellateMaxExtraTriangles,
                Math.Max(0, SafeMtaObjectMaxTris - mergedMesh.Triangles.Count));
            List<(Vector3, Vector3, Vector3)> localOccluders = null;
            if (worldOccluders != null && worldOccluders.Count > 0)
            {
                localOccluders = new List<(Vector3, Vector3, Vector3)>(worldOccluders.Count);
                foreach (var (a, b, c) in worldOccluders)
                    localOccluders.Add((Vector3.Transform(a, toLocal), Vector3.Transform(b, toLocal), Vector3.Transform(c, toLocal)));
                report.Logs.Add($"Bake occluders from other chunks: {localOccluders.Count} triangle(s).");
            }
            var processedMesh = MeshProcessor.Process(mergedMesh, chunkCfg, out var meshWarnings, bakeLights, report.Logs, localOccluders);
            report.Warnings.AddRange(meshWarnings);
            report.SourceBounds = BoundingBoxDto.From(processedMesh.SourceBounds);
            if (allWorldLights != null && allWorldLights.Count > 0)
                report.Logs.Add($"Lights: {bakeLights.Count} baked into this chunk's night colours, {emitLights.Count} emitted as 2DFX/MTA lights.");

            // 3. Filter to textures actually referenced by diffuse materials, resolve shared fallback, & convert TXD
            var usedDiffuseNames = new HashSet<string>(
                processedMesh.Materials
                    .Where(m => !string.IsNullOrWhiteSpace(m.DiffuseTextureName))
                    .Select(m => m.DiffuseTextureName.Trim()),
                StringComparer.OrdinalIgnoreCase);

            textureList = textureList
                .Where(t => !string.IsNullOrWhiteSpace(t?.Name) && usedDiffuseNames.Contains(t.Name.Trim()))
                .ToList();
            textureSeen = new HashSet<string>(
                textureList.Select(t => t.Name.Trim()),
                StringComparer.OrdinalIgnoreCase);

            var nameMapper = new TextureNameMapper();
            if (config.ResolveSharedTextures && sharedTextures != null)
            {
                foreach (var texKey in usedDiffuseNames)
                {
                    if (textureSeen.Contains(texKey)) continue;
                    if (sharedTextures.TryResolve(texKey, out var sharedTex))
                    {
                        textureList.Add(sharedTex);
                        textureSeen.Add(texKey);
                        report.Logs.Add($"Resolved missing texture '{texKey}' from shared .ytd dictionary in batch.");
                    }
                }
            }

            var convertedTextures = DecalTextures.ConvertAll(textureList, processedMesh.Materials, nameMapper, config, report.Warnings, report.Logs, mergedMesh.SkippedDecalTriangles, mergedMesh.LiftedDecalVertices);
            var convertedNames = new HashSet<string>(convertedTextures.Select(t => (t.OriginalName ?? "").Trim()), StringComparer.OrdinalIgnoreCase);
            var standIns = MissingTextures.Resolve(outName, processedMesh.Materials, convertedNames, nameMapper, config, report.Warnings);
            convertedTextures.AddRange(standIns);
            report.TextureStandIns = standIns.Count;

            foreach (var mat in processedMesh.Materials)
            {
                if (!string.IsNullOrEmpty(mat.DiffuseTextureName))
                    mat.DiffuseTextureName = nameMapper.ResolveForDff(mat.DiffuseTextureName);
            }

            // 4. Split internal RW Geometry parts if chunk exceeds 65535 vertices (still emits ONE .dff!)
            var parts = MeshSplitter.SplitByVertexLimit(processedMesh);
            if (parts.Count > 1)
                report.Logs.Add($"Chunk '{outName}' merged {entities.Count} entities and split internally into {parts.Count} RW geometry parts.");
            else
                report.Logs.Add($"Chunk '{outName}' merged {entities.Count} entities into 1 optimized DFF.");
            ColorAudit.Run(outName, parts, report);

            // 5. Merge COL3 collision if enabled
            ColModelData colModel = null;
            if (config.CollisionMode != CollisionMode.Disabled)
            {
                colModel = BuildMergedCollision(entities, chunkAnchor, outName, config.ScaleFactor, report.Warnings,
                    mapCollision, mapCollisionBounds, surfaces, boundsCache, report.Logs);
                if (colModel != null)
                {
                    foreach (var w in ColChecks.Limits(colModel)) report.Warnings.Add($"Collision '{outName}': {w}");
                    report.Logs.Add($"Collision: {colModel.Faces.Count} faces, {colModel.Boxes.Count} boxes, {colModel.Spheres.Count} spheres" +
                                    (mapCollision != null ? $" ({mapCollision.Count} primitive(s) from the map YBN)" : "") + ".");
                }
                string surf = mapCollision != null && !mapCollision.IsEmpty ? surfaces?.Summary(mapCollision.TypeHistogram()) : null;
                if (surf != null) report.Logs.Add(surf);
            }

            if (dryRun)
            {
                sw.Stop();
                report.Status = AssetStatus.DryRun;
                report.VertexCount = parts.Sum(p => p.Vertices.Count);
                report.PolyCount = parts.Sum(p => p.Triangles.Count);
                report.GeometryPartCount = parts.Count;
                report.TextureCount = convertedTextures.Count;
                report.Logs.Add("[DRY-RUN] Skipped writing YMAP merged chunk output files.");
                report.ElapsedMs = sw.Elapsed.TotalMilliseconds;
                return report;
            }

            string dffPath = Path.Combine(targetDir, $"{outName}.dff");
            var fx = config.ExportBuilding2dfx ? emitLights.Select(LightOutput.To2dfx).ToList() : null;
            DffWriter.WriteFile(dffPath, parts, outName, config.OptimizeDff, fx, config.WriteBuildingDnPipeline);
            report.DffPath = dffPath;
            if (fx != null && fx.Count > 0)
                report.Logs.Add($"Wrote {fx.Count} 2DFX light(s) into '{outName}.dff'.");

            // LOD model: same materials/TXD, QEM-decimated, used by MTA as the low-LOD object.
            string lodPath = null;
            MeshData lodMesh = null;
            if (config.GenerateLodModels)
            {
                int hdTris = processedMesh.Triangles.Count;
                int lodTarget = Math.Max(64, (int)(hdTris * Math.Clamp(config.LodTriangleRatio, 0.02f, 0.9f)));
                if (hdTris >= 300 && lodTarget < hdTris)
                {
                    lodMesh = QemDecimator.Decimate(CloneMesh(processedMesh), lodTarget);
                    lodMesh.Name = outName + "_lod";
                    var lodParts = MeshSplitter.SplitByVertexLimit(lodMesh);
                    lodPath = Path.Combine(targetDir, $"{outName}_lod.dff");
                    DffWriter.WriteFile(lodPath, lodParts, outName + "_lod", config.OptimizeDff, null, config.WriteBuildingDnPipeline);
                    report.LodDffPath = lodPath;
                    report.LodDffSizeBytes = new FileInfo(lodPath).Length;
                    report.Logs.Add($"LOD: '{outName}_lod.dff' {lodParts.Sum(p => p.Triangles.Count)} triangles (HD {hdTris}, target {lodTarget}); shares '{outName}.txd'.");
                }
                else
                {
                    report.Logs.Add($"LOD: skipped for '{outName}' ({hdTris} triangles, too small to need one).");
                }
            }

            report.Streaming = StreamingPlanner.Plan(processedMesh, lodMesh, config, outName, report.Warnings);
            report.Logs.Add($"Streaming: radius {report.Streaming.BoundingRadius:0.#} m, HD draw distance {report.Streaming.DrawDistance:0} " +
                            (lodMesh != null ? $"(LOD setting {report.Streaming.LodDrawDistance:0}, drawn to {report.Streaming.LodDrawDistance * 5:0} m)" : "(no LOD)") +
                            $", pivot {new Vector3(report.Streaming.PivotOffset[0], report.Streaming.PivotOffset[1], report.Streaming.PivotOffset[2]).Length():0.##} m from the bounds centre.");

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
                if (config.WriteCollisionPreview)
                    ColChecks.WriteObj(colModel, colPath + ".obj");
            }

            AssetValidator.ValidateOutputs(report, processedMesh.SourceBounds, dffPath, txdPath, colPath);
            sw.Stop();
            report.Status = report.SelfCheckPassed ? AssetStatus.Success : AssetStatus.Failed;
            report.ElapsedMs = sw.Elapsed.TotalMilliseconds;

            chunkOutput = new MtaChunkOutput
            {
                Name = outName,
                DffPath = dffPath,
                TxdPath = txdPath,
                ColPath = colPath,
                LodDffPath = lodPath,
                Position = new Vector3(report.PlacementOffset[0], report.PlacementOffset[1], report.PlacementOffset[2]),
                HdDistance = report.Streaming.DrawDistance,
                LodDistance = report.Streaming.LodDrawDistance,
                Radius = report.Streaming.BoundingRadius,
                HasAlpha = processedMesh.Materials.Any(m => m.HasAlpha),
                Lights = emitLights,
                EmissiveTextures = new HashSet<string>(
                    processedMesh.Materials
                        .Where(m => VertexLightBaker.IsEmissiveMaterial(m) && !string.IsNullOrWhiteSpace(m.DiffuseTextureName))
                        .Select(m => m.DiffuseTextureName.Trim()),
                    StringComparer.OrdinalIgnoreCase)
            };
            return report;
        }

        private static MeshData CloneMesh(MeshData m) => new MeshData
        {
            Name = m.Name,
            Vertices = new List<MeshVertex>(m.Vertices),
            Triangles = new List<MeshTriangle>(m.Triangles),
            Materials = m.Materials.Select(x => x.CloneShallow()).ToList(),
            SourceBounds = m.SourceBounds,
            HasVertexColors = m.HasVertexColors,
            HasNightVertexColors = m.HasNightVertexColors,
            HasNormals = m.HasNormals,
            HasTexCoords = m.HasTexCoords,
            AppliedPivotOffset = m.AppliedPivotOffset
        };

        internal static string ComputeCombinedMapName(List<DiscoveredYmapSource> sources)
        {
            if (sources == null || sources.Count == 0) return "merged_map";
            if (sources.Count == 1) return sources[0].BaseName;

            var names = sources.Select(s => s.BaseName).Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
            if (names.Count == 0) return "merged_map";

            string prefix = names[0];
            for (int i = 1; i < names.Count; i++)
            {
                int len = Math.Min(prefix.Length, names[i].Length);
                int j = 0;
                while (j < len && char.ToLowerInvariant(prefix[j]) == char.ToLowerInvariant(names[i][j]))
                    j++;
                prefix = prefix.Substring(0, j);
            }
            prefix = prefix.TrimEnd('_', '-', '.', ' ');
            return prefix.Length >= 3 ? prefix : names[0];
        }

        internal static string ComputeCommonRelativeDirectory(List<DiscoveredYmapSource> sources)
        {
            if (sources == null || sources.Count == 0) return string.Empty;
            string first = sources[0].RelativeDirectory ?? string.Empty;
            return sources.All(s => string.Equals(s.RelativeDirectory ?? string.Empty, first, StringComparison.OrdinalIgnoreCase))
                ? first
                : string.Empty;
        }

        private static ColModelData BuildMergedCollision(
            List<PlacedEntity> entities,
            Vector3 chunkAnchor,
            string outName,
            float scaleFactor,
            List<string> warnings,
            ColPrimitiveSet mapCollision = null,
            BoundingBox3 mapCollisionBounds = null,
            SurfaceMapper surfaces = null,
            Dictionary<PlacedEntity, (Vector3 Min, Vector3 Max)> boundsCache = null,
            List<string> logs = null)
        {
            string truncName = outName.Length > 21 ? outName.Substring(0, 21) : outName;
            var col = new ColModelData { Name = truncName };
            bool vertexLimitWarned = false;
            bool clampedWarned = false;

            // The map YBN first (chunk-local: minus the pivot, then scaled).
            if (mapCollision != null && !mapCollision.IsEmpty)
            {
                var toLocal = Matrix4x4.CreateTranslation(-chunkAnchor) * Matrix4x4.CreateScale(scaleFactor);
                ColConverter.ToColModel(mapCollision, toLocal, truncName, surfaces, warnings, col);
            }

            int fallbacksSkipped = 0;
            foreach (var placed in entities)
            {
                var srcCol = placed.Archetype.BaseCol;
                if (srcCol == null) continue;
                // A generated stand-in (box, hull, render mesh) is not used where the map YBN already covers the model:
                // a box over a room the YBN keeps hollow would fill it.
                if (srcCol.IsFallback && mapCollisionBounds != null)
                {
                    var eb = EntityWorldBounds(placed, boundsCache);
                    bool covered = eb.Max.X >= mapCollisionBounds.Min.X && eb.Min.X <= mapCollisionBounds.Max.X &&
                                   eb.Max.Y >= mapCollisionBounds.Min.Y && eb.Min.Y <= mapCollisionBounds.Max.Y &&
                                   eb.Max.Z >= mapCollisionBounds.Min.Z && eb.Min.Z <= mapCollisionBounds.Max.Z;
                    if (covered) { fallbacksSkipped++; continue; }
                }

                var ent = placed.Entity;
                Vector3 relPos = (ent.Position - chunkAnchor) * scaleFactor;
                Vector3 totalScale = ent.Scale * scaleFactor;
                var rotMat = Matrix4x4.CreateFromQuaternion(ent.Orientation);
                var worldMat = Matrix4x4.CreateScale(totalScale) * rotMat * Matrix4x4.CreateTranslation(relPos);
                bool flipWinding = (totalScale.X * totalScale.Y * totalScale.Z) < 0f;
                float avgScale = (Math.Abs(totalScale.X) + Math.Abs(totalScale.Y) + Math.Abs(totalScale.Z)) / 3f;

                foreach (var s in srcCol.Spheres)
                {
                    var center = ClampCol3(Vector3.Transform(s.Center, worldMat), ref clampedWarned);
                    col.Spheres.Add(new ColSphere
                    {
                        Center = center,
                        Radius = Math.Max(0.01f, s.Radius * avgScale),
                        Surface = s.Surface
                    });
                }

                bool nearIdentityRot = IsNearIdentityOrAxisAligned90(ent.Orientation);
                foreach (var b in srcCol.Boxes)
                {
                    if (nearIdentityRot)
                    {
                        var cMin = Vector3.Transform(b.Min, worldMat);
                        var cMax = Vector3.Transform(b.Max, worldMat);
                        col.Boxes.Add(new ColBox
                        {
                            Min = ClampCol3(Vector3.Min(cMin, cMax), ref clampedWarned),
                            Max = ClampCol3(Vector3.Max(cMin, cMax), ref clampedWarned),
                            Surface = b.Surface
                        });
                    }
                    else
                    {
                        AppendBoxAsFaces(col, b, worldMat, flipWinding, ref vertexLimitWarned, ref clampedWarned);
                    }
                }

                if (srcCol.Faces.Count > 0 && srcCol.Vertices.Count > 0)
                {
                    if (col.Vertices.Count + srcCol.Vertices.Count > ushort.MaxValue)
                    {
                        vertexLimitWarned = true;
                        continue;
                    }

                    int vertBase = col.Vertices.Count;
                    for (int i = 0; i < srcCol.Vertices.Count; i++)
                    {
                        col.Vertices.Add(ClampCol3(Vector3.Transform(srcCol.Vertices[i], worldMat), ref clampedWarned));
                    }

                    foreach (var f in srcCol.Faces)
                    {
                        ushort b = flipWinding ? f.C : f.B;
                        ushort c = flipWinding ? f.B : f.C;
                        col.Faces.Add(new ColFace
                        {
                            A = (ushort)(vertBase + f.A),
                            B = (ushort)(vertBase + b),
                            C = (ushort)(vertBase + c),
                            Material = f.Material,
                            Light = f.Light
                        });
                    }
                }
            }

            if (fallbacksSkipped > 0)
                logs?.Add($"Collision: {fallbacksSkipped} model(s) without their own YBN use the map YBN instead of a generated box/mesh.");
            if (vertexLimitWarned)
                warnings?.Add($"Merged COL3 for '{outName}' reached 65535 collision vertex limit; excess mesh collision faces were truncated.");
            if (clampedWarned)
                warnings?.Add($"Some collision coordinates in '{outName}' exceeded COL3 ±{Col3MaxCoord}m range and were clamped.");

            if (col.Spheres.Count == 0 && col.Boxes.Count == 0 && col.Faces.Count == 0)
                return null;

            ColConverter.FinalizeBounds(col);
            return col;
        }

        private static readonly int[] BoxTriIndices =
        {
            0, 2, 1, 1, 2, 3,
            4, 5, 6, 5, 7, 6,
            0, 1, 4, 1, 5, 4,
            2, 6, 3, 3, 6, 7,
            0, 4, 2, 2, 4, 6,
            1, 3, 5, 3, 7, 5
        };

        private static void AppendBoxAsFaces(
            ColModelData col,
            ColBox b,
            Matrix4x4 worldMat,
            bool flipWinding,
            ref bool vertexLimitWarned,
            ref bool clampedWarned)
        {
            if (col.Vertices.Count + 8 > ushort.MaxValue)
            {
                vertexLimitWarned = true;
                return;
            }

            int vBase = col.Vertices.Count;
            Vector3[] corners =
            {
                new Vector3(b.Min.X, b.Min.Y, b.Min.Z),
                new Vector3(b.Max.X, b.Min.Y, b.Min.Z),
                new Vector3(b.Min.X, b.Max.Y, b.Min.Z),
                new Vector3(b.Max.X, b.Max.Y, b.Min.Z),
                new Vector3(b.Min.X, b.Min.Y, b.Max.Z),
                new Vector3(b.Max.X, b.Min.Y, b.Max.Z),
                new Vector3(b.Min.X, b.Max.Y, b.Max.Z),
                new Vector3(b.Max.X, b.Max.Y, b.Max.Z)
            };

            for (int i = 0; i < 8; i++)
                col.Vertices.Add(ClampCol3(Vector3.Transform(corners[i], worldMat), ref clampedWarned));

            for (int t = 0; t < BoxTriIndices.Length; t += 3)
            {
                ushort a = (ushort)(vBase + BoxTriIndices[t]);
                ushort ib = (ushort)(vBase + BoxTriIndices[t + (flipWinding ? 2 : 1)]);
                ushort ic = (ushort)(vBase + BoxTriIndices[t + (flipWinding ? 1 : 2)]);
                col.Faces.Add(new ColFace
                {
                    A = a,
                    B = ib,
                    C = ic,
                    Material = b.Surface.Material,
                    Light = b.Surface.Light
                });
            }
        }

        private static bool IsNearIdentityOrAxisAligned90(Quaternion q)
        {
            var m = Matrix4x4.CreateFromQuaternion(q);
            float[] entries = { m.M11, m.M12, m.M13, m.M21, m.M22, m.M23, m.M31, m.M32, m.M33 };
            foreach (float e in entries)
            {
                float a = Math.Abs(e);
                if (a > 0.02f && Math.Abs(a - 1.0f) > 0.02f)
                    return false;
            }
            return true;
        }

        private static Vector3 ClampCol3(Vector3 p, ref bool clampedWarned)
        {
            if (Math.Abs(p.X) > Col3MaxCoord || Math.Abs(p.Y) > Col3MaxCoord || Math.Abs(p.Z) > Col3MaxCoord)
            {
                clampedWarned = true;
                return new Vector3(
                    Math.Max(-Col3MaxCoord, Math.Min(Col3MaxCoord, p.X)),
                    Math.Max(-Col3MaxCoord, Math.Min(Col3MaxCoord, p.Y)),
                    Math.Max(-Col3MaxCoord, Math.Min(Col3MaxCoord, p.Z)));
            }
            return p;
        }

        /// <summary>Copy of the config for MeshProcessor on a merged chunk: scale/pivot already applied, no vehicle logic.</summary>
        private static ConversionConfig CloneConfigForChunk(ConversionConfig src)
        {
            var c = src.Clone();
            c.VehicleMode = VehicleConversionMode.PropOnly;
            c.EmbedVehicleCollision = false;
            c.ExportVehicle2dfxLights = false;
            c.PivotMode = PivotMode.Keep;
            c.ScaleFactor = 1.0f;
            return c;
        }

        internal static Vector3 ComputeCentroid(IEnumerable<Vector3> positions)
        {
            var min = new Vector3(float.MaxValue);
            var max = new Vector3(float.MinValue);
            bool any = false;
            foreach (var p in positions)
            {
                any = true;
                min = Vector3.Min(min, p);
                max = Vector3.Max(max, p);
            }
            return any ? (min + max) * 0.5f : Vector3.Zero;
        }

        private static bool AllEntitiesWithinRadius(List<PlacedEntity> placed, Vector3 center, float radius)
        {
            float rSq = radius * radius;
            foreach (var p in placed)
            {
                if ((p.Entity.Position - center).LengthSquared() > rSq)
                    return false;
            }
            return true;
        }

        private static string NormalizeRawName(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            raw = raw.Trim();
            if (raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase) || raw.StartsWith("hash_", StringComparison.OrdinalIgnoreCase))
                return null;
            if (uint.TryParse(raw, out _)) // numeric hash fallback string from MetaHash.ToString()
                return null;
            return raw;
        }

        private static Vector3 ToSysVec3(SharpDX.Vector3 v) => new Vector3(v.X, v.Y, v.Z);
        private static Quaternion ToSysQuat(SharpDX.Quaternion q) => new Quaternion(q.X, q.Y, q.Z, q.W);

        private static Quaternion NormalizeSafe(Quaternion q)
        {
            float lenSq = q.LengthSquared();
            if (lenSq < 1e-8f || float.IsNaN(lenSq)) return Quaternion.Identity;
            return Quaternion.Normalize(q);
        }

        private static Vector3 SanitizeScale(Vector3 s)
        {
            float x = (float.IsNaN(s.X) || Math.Abs(s.X) < 1e-4f) ? 1f : s.X;
            float y = (float.IsNaN(s.Y) || Math.Abs(s.Y) < 1e-4f) ? 1f : s.Y;
            float z = (float.IsNaN(s.Z) || Math.Abs(s.Z) < 1e-4f) ? 1f : s.Z;
            return new Vector3(x, y, z);
        }

        private static float ParseFloatAttr(XElement el, string attrName, float fallback)
        {
            if (el == null) return fallback;
            var val = el.Attribute(attrName)?.Value;
            if (float.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out float f) && !float.IsNaN(f) && !float.IsInfinity(f))
                return f;
            return fallback;
        }

        private static uint ParseXmlHash(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return 0;
            text = text.Trim();
            if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                uint.TryParse(text.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint hexHash);
                return hexHash;
            }
            if (text.StartsWith("hash_", StringComparison.OrdinalIgnoreCase))
            {
                uint.TryParse(text.Substring(5), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint hexHash);
                return hexHash;
            }
            if (uint.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint decHash))
                return decHash;
            return JenkHash.GenHash(text.ToLowerInvariant());
        }
    }
}
