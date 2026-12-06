using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GTA5toMTA.Core.Config
{
    public enum YmapClusterPreset
    {
        Auto,
        Small,
        Medium,
        Large,
        Manual
    }

    public enum CollisionMode
    {
        Disabled,
        YbnOrBox,
        YbnOrConvexHull,
        YbnOnly,
        /// <summary>YBN, else render-mesh collision for big models (interiors stay hollow), else a box.</summary>
        YbnOrAuto
    }

    public enum PivotMode
    {
        Keep,
        Center,
        BottomCenter
    }

    public enum TextureQualityMode
    {
        Fast,
        Balanced,
        Best
    }

    public enum TargetLodLevel
    {
        High,
        Med,
        Low
    }

    public enum VehicleConversionMode
    {
        Auto,
        ForceVehicle,
        PropOnly
    }

    public enum AlphaTextureFormat
    {
        /// <summary>DXT3 (explicit 4-bit alpha, raster 0x0300): what SA vehicles/maps use.</summary>
        Dxt3,
        Dxt5,
        /// <summary>Uncompressed A8R8G8B8 (D3D format 21, raster 0x0500): exact alpha, 4 bytes per pixel.</summary>
        Rgba8888
    }

    /// <summary>Controls GTA:SA vehicle reflection / specular shine across paint, chrome, and glass.</summary>
    public enum VehicleGlossPreset
    {
        Factory,
        Matte,
        Satin,
        Glossy,
        Showroom,
        Custom
    }

    /// <summary>Vehicle triangle budgets, counted as triangles in the DFF (damaged copies and extra wheels included).</summary>
    public enum DecimationPreset
    {
        Off,
        /// <summary>Part 12: ~150k for the whole DFF (close-up / showroom cars).</summary>
        Light,
        /// <summary>Part 12: ~100k for the whole DFF.</summary>
        Balanced,
        /// <summary>Part 12: ~60k for the whole DFF (about a stock-quality SA mod car; the reference SUV is ~48k).</summary>
        Aggressive
    }

    public class ConversionConfig
    {
        /// <summary>
        /// Vehicle decimation preset (ignored when VehicleTriangleBudget > 0). Off by default (Part 10): decimation is a
        /// lossy simplification and runs only when asked for; a balanced default turned a 535k-triangle car into 60k
        /// with spiky interior details while every visible option said "no reduction".
        /// </summary>
        public DecimationPreset VehicleDecimation { get; set; } = DecimationPreset.Off;
        /// <summary>Write the source and output of each vehicle as OBJ (reports/&lt;name&gt;.fidelity-source.obj / -output.obj).</summary>
        public bool WriteFidelityObj { get; set; }
        /// <summary>Explicit vehicle triangle budget; overrides the preset when > 0.</summary>
        public int VehicleTriangleBudget { get; set; } = 0;

        /// <summary>Part 12: limits above which the vehicle size report warns (triangles, DFF/TXD MB, texture and video memory).</summary>
        public GTA5toMTA.Core.Vehicles.VehicleSizeLimits VehicleSizeLimits { get; set; } = new GTA5toMTA.Core.Vehicles.VehicleSizeLimits();

        /// <summary>Triangle budget for vehicles from the preset or the explicit value; 0 = no decimation.</summary>
        public int EffectiveVehicleTriangleBudget =>
            VehicleTriangleBudget > 0 ? VehicleTriangleBudget : VehicleDecimation switch
            {
                DecimationPreset.Light => 150000,
                DecimationPreset.Balanced => 100000,
                DecimationPreset.Aggressive => 60000,
                _ => 0
            };

        /// <summary>Optional vehicle profile JSON (shader roles, bone map, marker colours, plugin values).</summary>
        public string VehicleProfilePath { get; set; }
        /// <summary>Extra .ytd files (e.g. GTA V vehshare.ytd) searched for textures the asset's own YTD lacks.</summary>
        public string[] SharedYtdPaths { get; set; } = Array.Empty<string>();
        public AlphaTextureFormat AlphaTextureFormat { get; set; } = AlphaTextureFormat.Dxt3;
        /// <summary>Only pack textures that a DFF material actually references (drops unused normal/spec maps).</summary>
        public bool PackOnlyReferencedTextures { get; set; } = true;
        /// <summary>
        /// When a material's texture is in no dictionary: false (default) fails the asset with a message naming the
        /// object, material and texture; true writes a neutral grey 16x16 stand-in and warns.
        /// </summary>
        public bool AllowTextureStandIns { get; set; }
        /// <summary>Write an OBJ preview of the converted vehicle (frames applied) next to the DFF.</summary>
        public bool WriteDebugPreview { get; set; }

        public int MaxTextureSize { get; set; } = 1024;
        public bool ForcePowerOfTwo { get; set; } = true;
        public TextureQualityMode TextureQuality { get; set; } = TextureQualityMode.Balanced;
        public int PolyBudget { get; set; } = 0;
        public TargetLodLevel TargetLod { get; set; } = TargetLodLevel.High;
        public VehicleConversionMode VehicleMode { get; set; } = VehicleConversionMode.Auto;
        public VehicleGlossPreset VehicleGloss { get; set; } = VehicleGlossPreset.Factory;
        /// <summary>Optional direct paint reflection override (0..1, null = use VehicleGloss preset/profile).</summary>
        public float? VehicleReflectionIntensity { get; set; }
        /// <summary>Optional specular highlight override (0..1.5, null = use VehicleGloss preset/profile).</summary>
        public float? VehicleSpecularIntensity { get; set; }
        /// <summary>Optional MatFX env-map intensity override (0..2.0, null = use VehicleGloss preset/profile).</summary>
        public float? VehicleEnvMapIntensity { get; set; }
        public float? VehicleChromeReflection { get; set; }
        public float? VehicleGlassReflection { get; set; }
        /// <summary>Drop completely occluded hidden faces when simplifying a vehicle to save triangles without distortion.</summary>
        public bool CullHiddenVehicleFacesOnSimplify { get; set; } = true;
        /// <summary>When simplifying/optimizing vehicles, cap interior/tire/utility textures to 512px to trim TXD size while keeping paint/livery crisp.</summary>
        public bool CompactVehicleTextures { get; set; } = false;
        /// <summary>Optional extra folders searched recursively for missing/shared .ytd texture packs.</summary>
        public string[] SharedYtdDirectories { get; set; } = Array.Empty<string>();
        public bool EmbedVehicleCollision { get; set; } = true;
        /// <summary>When converting Assetto Corsa packages containing an FMOD .bank audio file, extract key engine/turbo/horn loops and wire MTA client sounds.</summary>
        public bool IncludeVehicleSounds { get; set; } = false;
        public bool ExportVehicle2dfxLights { get; set; } = true;
        public CollisionMode CollisionMode { get; set; } = CollisionMode.YbnOrAuto;
        public PivotMode PivotMode { get; set; } = PivotMode.Keep;
        public float ScaleFactor { get; set; } = 1.0f;
        public string OutputPrefix { get; set; } = string.Empty;
        public string OutputSuffix { get; set; } = string.Empty;
        public int MaxThreads { get; set; } = 0;
        public bool EnableCache { get; set; } = true;
        public bool GenerateMipmaps { get; set; } = true;
        public bool VerifyNormals { get; set; } = true;
        public bool AutoFlipInvertedNormals { get; set; } = true;
        public bool WeldVertices { get; set; } = true;
        public bool ResolveSharedTextures { get; set; } = true;
        /// <summary>Bake day (prelit) and night (ExtraVertColour) vertex colours for buildings/props.</summary>
        public bool EnableDayNightLighting { get; set; } = true;
        /// <summary>Night ambient scale; 0.45 = baker defaults (BakeNightMin/Max), lower = darker nights.</summary>
        public float NightLightScale { get; set; } = 0.45f;

        // ---- Stage 4: vertex light bake ----
        /// <summary>Ambient-occlusion rays per vertex; 0 = no AO and no sun shadows (fast).</summary>
        public int BakeAoRays { get; set; } = 16;
        public float BakeAoDistance { get; set; } = 4f;
        /// <summary>Direction towards the sun (x, y, z), any length.</summary>
        public float[] BakeSunDirection { get; set; } = { 0.35f, -0.45f, 0.82f };
        public float BakeDayMin { get; set; } = 60f;
        public float BakeDayMax { get; set; } = 200f;
        public float BakeNightMin { get; set; } = 14f;
        public float BakeNightMax { get; set; } = 72f;
        /// <summary>Multiplier for GTA V lights baked into night colours.</summary>
        public float BakeLocalLightStrength { get; set; } = 1f;
        /// <summary>Triangles reached by a light are split until no edge is longer than this (metres); 0 = off.</summary>
        public float BakeTessellateMaxEdge { get; set; } = 2f;
        /// <summary>Most triangles the light tessellation may add per model.</summary>
        public int BakeTessellateMaxExtraTriangles { get; set; } = 20000;

        // ---- Stage 4: lights, map resource, LOD ----
        /// <summary>Optional JSON file with extra/overriding light presets for base-game light props (see docs/STAGE4_LIGHTING.md).</summary>
        public string LightPresetsPath { get; set; }
        /// <summary>
        /// Entities in a YMAP whose file name contains "light" that match no preset and are not in the input become
        /// generic warm lights (heuristic, reported). Off = they are only listed.
        /// </summary>
        public bool LightsFromUnknownPropsInLightYmaps { get; set; } = true;
        /// <summary>Write SA 2DFX corona entries for lights into building DFFs.</summary>
        public bool ExportBuilding2dfx { get; set; } = true;
        /// <summary>Write Pipeline Set = CustomBuildingDNPipeline on atomics that have night colours.</summary>
        public bool WriteBuildingDnPipeline { get; set; } = true;
        /// <summary>Write an MTA resource (meta.xml + client.lua) and lights.json next to merged YMAP output.</summary>
        public bool WriteMtaResource { get; set; } = true;
        /// <summary>Write a decimated &lt;name&gt;_lod.dff per merged chunk, used as the MTA low-LOD object.</summary>
        public bool GenerateLodModels { get; set; } = true;
        /// <summary>LOD triangle count as a fraction of the HD chunk.</summary>
        public float LodTriangleRatio { get; set; } = 0.2f;
        /// <summary>
        /// Upper limit of the per-chunk HD draw distance (engineSetModelLODDistance). The MTA wiki recommends at most
        /// 170 (doubled by the client's draw-distance slider, capped at 325); above 325 the fade breaks.
        /// </summary>
        public float HdDrawDistance { get; set; } = 170f;
        /// <summary>Upper limit of the LOD object's setting (MTA draws low-LOD objects at 5x this value).</summary>
        public float LodDrawDistance { get; set; } = 300f;
        /// <summary>Per-chunk HD draw distance = bounding radius x this, clamped to [MinDrawDistance, HdDrawDistance].</summary>
        public float DrawDistanceRadiusMultiplier { get; set; } = 3f;
        /// <summary>Lower limit of the per-chunk HD draw distance.</summary>
        public float MinDrawDistance { get; set; } = 80f;
        /// <summary>Per-chunk LOD setting = bounding radius x this, clamped to [HD distance, LodDrawDistance].</summary>
        public float LodDrawDistanceRadiusMultiplier { get; set; } = 6f;
        /// <summary>
        /// Map chunks (and single placed models) whose bounding radius is above this are cut into tiles (metres,
        /// 0 = off). SA streams by the object's pivot, so a chunk much larger than its draw distance pops in late.
        /// </summary>
        public float MaxChunkRadius { get; set; } = 100f;

        // ---- Part 8: YMAP clustering ----
        /// <summary>
        /// How many clusters a merged YMAP becomes. Auto: from the map's triangle count and size (small = 1 DFF,
        /// medium = 2-3, large = N). Manual: YmapMergeTargetChunks. Safety splits (65535 vertices, safe triangle
        /// count, MaxChunkRadius) apply after any preset.
        /// </summary>
        public YmapClusterPreset ClusterPreset { get; set; } = YmapClusterPreset.Auto;
        /// <summary>
        /// Keep doors/gates/movables (SeparateModelPatterns) and props placed at least InstanceMinRepeats times out
        /// of the merge: one DFF each, placed once per entity. Only yaw-rotated, unscaled placements qualify.
        /// </summary>
        public bool InstanceRepeatedProps { get; set; } = true;
        public int InstanceMinRepeats { get; set; } = 3;
        /// <summary>Archetype name parts that always stay separate models (doors, gates, movable props).</summary>
        public string[] SeparateModelPatterns { get; set; } = { "door", "gate", "_dr_", "garage", "barrier" };
        /// <summary>The cluster report warns when a cluster's TXD is larger than this (MB); 0 = off.</summary>
        public double MaxClusterTextureMB { get; set; } = 16;

        // ---- Part 8: collision ----
        /// <summary>Path to GTA V's materials.dat, to name YBN material types and map them to SA surfaces.</summary>
        public string GtaMaterialsDatPath { get; set; }
        /// <summary>Surface overrides: key = GTA V material name or type index, value = SA surface ID (0..178).</summary>
        public Dictionary<string, int> SurfaceOverrides { get; set; }
        /// <summary>YbnOrAuto: models without a YBN at least this big (largest extent, m) get collision from their render mesh.</summary>
        public float MeshCollisionMinSize { get; set; } = 4f;
        /// <summary>Render-mesh collision drops connected parts whose bounds diagonal is below this (small props, m).</summary>
        public float CollisionMinPartSize { get; set; } = 1.0f;
        /// <summary>
        /// Render-mesh collision removes door leaves (thin upright slabs 1.8-3.2 m tall, at least this wide) so the
        /// doorway stays open. Openings in the shell are never filled.
        /// </summary>
        public float DoorwayMinWidth { get; set; } = 0.7f;
        /// <summary>
        /// GTA V decals (road markings, tyre marks, overlays) are drawn with a depth bias; SA has none, so a decal a
        /// fraction of a millimetre above the floor flickers. Decal vertices are moved this far (metres) along their
        /// normal. 0 = off. Every decal moves by the same amount, so stacked decals keep their order.
        /// </summary>
        public float DecalLift { get; set; } = 0.006f;
        /// <summary>Write &lt;name&gt;.col.obj next to each .col for checking the collision in a 3D viewer.</summary>
        public bool WriteCollisionPreview { get; set; } = true;
        /// <summary>Use loose .ybn files that belong to no model (map collision, world space) in merged YMAP chunks.</summary>
        public bool UseMapCollisionYbn { get; set; } = true;
        /// <summary>
        /// Model ID registry (JSON). Set: generated loaders use the IDs in it (assigning new ones from its pools) and
        /// the file is updated. Not set: every model uses engineRequestModel.
        /// </summary>
        public string ModelIdRegistryPath { get; set; }
        /// <summary>Also write an HLSL emissive glow shader and the Lua that applies it to emissive textures.</summary>
        public bool WriteHlslPack { get; set; }

        // ---- Stage 5: memory, threads, resume, map splitting ----
        /// <summary>
        /// Soft limit for the converter's working set (MB); 0 = off. A new job waits while the process is above it and
        /// another job is still running (one job always runs, so a single huge asset is never blocked).
        /// </summary>
        public int MaxMemoryMB { get; set; } = 0;
        /// <summary>memory-report.txt warns about any DFF or TXD larger than this (MB); 0 = no warning.</summary>
        public double MemoryWarnFileMB { get; set; } = 0;
        /// <summary>Build the chunks of a merged YMAP in parallel (up to the thread count).</summary>
        public bool ParallelYmapChunks { get; set; } = true;
        /// <summary>
        /// A placed model with more triangles than this is cut into spatial pieces (same placement) before chunking,
        /// so YmapSafeChunkSplit can keep every chunk under the safe MTA size. 0 = never cut.
        /// </summary>
        public int YmapMaxPieceTriangles { get; set; } = 40000;
        /// <summary>Bake AO, sun shadows and light occlusion against the geometry of the other chunks too.</summary>
        public bool BakeCrossChunkOcclusion { get; set; } = true;

        /// <summary>Options that change speed or memory but never the converted files; left out of the cache fingerprint.</summary>
        internal static readonly string[] RuntimeOnlyOptions =
            { nameof(MaxThreads), nameof(EffectiveThreadCount), nameof(MaxMemoryMB), nameof(MemoryWarnFileMB), nameof(ParallelYmapChunks), nameof(EnableCache) };

        public Lighting.LightBakeSettings ToLightBakeSettings()
        {
            float nightScale = Math.Max(0.05f, Math.Min(1f, NightLightScale)) / 0.45f;
            var sun = BakeSunDirection != null && BakeSunDirection.Length == 3
                ? new System.Numerics.Vector3(BakeSunDirection[0], BakeSunDirection[1], BakeSunDirection[2])
                : new System.Numerics.Vector3(0.35f, -0.45f, 0.82f);
            return new Lighting.LightBakeSettings
            {
                AoRays = Math.Max(0, Math.Min(256, BakeAoRays)),
                AoDistance = BakeAoDistance > 0.05f ? BakeAoDistance : 4f,
                SunDirection = sun,
                DayMin = BakeDayMin,
                DayMax = Math.Max(BakeDayMin, BakeDayMax),
                NightMin = BakeNightMin * nightScale,
                NightMax = Math.Max(BakeNightMin, BakeNightMax) * nightScale,
                LocalLightStrength = Math.Max(0f, BakeLocalLightStrength),
                MaxThreads = MaxThreads
            };
        }

        /// <summary>Shallow copy (arrays shared).</summary>
        public ConversionConfig Clone() => (ConversionConfig)MemberwiseClone();
        public bool OptimizeDff { get; set; } = true;
        public bool SkipLodAssets { get; set; } = true;
        public bool SkipStandaloneTexturesAndCollisions { get; set; } = false;
        public bool MergeYmapEntities { get; set; } = true;
        public int YmapMergeTargetChunks { get; set; } = 3;
        public bool SkipMergedYmapArchetypes { get; set; } = true;
        public bool YmapSafeChunkSplit { get; set; } = true;

        public string FormatOutputName(string baseName)
        {
            var sanitized = string.IsNullOrWhiteSpace(baseName) ? "asset" : baseName.Trim();
            return $"{OutputPrefix ?? string.Empty}{sanitized}{OutputSuffix ?? string.Empty}";
        }

        public int EffectiveThreadCount =>
            MaxThreads > 0 ? MaxThreads : Math.Max(1, Environment.ProcessorCount);

        public static ConversionConfig LoadFromFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                throw new ArgumentException("Config path cannot be empty.", nameof(path));
            if (!File.Exists(path))
                throw new FileNotFoundException($"Config file not found: {path}", path);

            return Parse(File.ReadAllText(path), path);
        }

        /// <summary>
        /// Parses a config file's text. Unknown keys are errors (all listed at once, with the closest known key), so a
        /// misspelled option cannot be silently ignored.
        /// </summary>
        public static ConversionConfig Parse(string json, string sourceName = "config")
        {
            var docOptions = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
            var problems = new System.Collections.Generic.List<string>();
            try
            {
                using var doc = JsonDocument.Parse(json, docOptions);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException($"{sourceName}: the file must be a JSON object {{ ... }}, not {doc.RootElement.ValueKind}.");
                var known = KnownKeys();
                foreach (var p in doc.RootElement.EnumerateObject())
                {
                    if (known.Contains(p.Name)) continue;
                    string near = ClosestKey(p.Name, known);
                    problems.Add(near != null ? $"unknown key '{p.Name}' (did you mean '{near}'?)" : $"unknown key '{p.Name}'");
                }
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException($"{sourceName}: not valid JSON (line {ex.LineNumber + 1}): {ex.Message}", ex);
            }
            if (problems.Count > 0)
                throw new InvalidDataException($"{sourceName}: {problems.Count} problem(s):" + Environment.NewLine
                    + string.Join(Environment.NewLine, problems.ConvertAll(p => "  - " + p)));

            var options = new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                ReadCommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true
            };
            options.Converters.Add(new JsonStringEnumConverter());

            ConversionConfig cfg;
            try
            {
                cfg = JsonSerializer.Deserialize<ConversionConfig>(json, options) ?? new ConversionConfig();
            }
            catch (JsonException ex)
            {
                string key = string.IsNullOrEmpty(ex.Path) ? "" : ex.Path.TrimStart('$', '.') + ": ";
                throw new InvalidDataException($"{sourceName}: {key}wrong value type (line {ex.LineNumber + 1}). {ex.Message}", ex);
            }
            cfg.Validate();
            return cfg;
        }

        /// <summary>Keys a config file may set: public settable properties that are not [JsonIgnore].</summary>
        public static System.Collections.Generic.HashSet<string> KnownKeys()
        {
            var set = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var prop in typeof(ConversionConfig).GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
            {
                if (prop.GetSetMethod() == null || prop.GetIndexParameters().Length > 0) continue;
                if (Attribute.IsDefined(prop, typeof(JsonIgnoreAttribute))) continue;
                set.Add(prop.Name);
            }
            return set;
        }

        private static string ClosestKey(string name, System.Collections.Generic.IEnumerable<string> known)
        {
            string best = null;
            int bestDist = int.MaxValue;
            foreach (var k in known)
            {
                int d = EditDistance(name.ToLowerInvariant(), k.ToLowerInvariant());
                if (d < bestDist) { bestDist = d; best = k; }
            }
            // Only suggest when it is plausibly a typo: at most 3 edits and less than half the name.
            return bestDist <= Math.Min(3, Math.Max(1, name.Length / 2)) ? best : null;
        }

        private static int EditDistance(string a, string b)
        {
            var prev = new int[b.Length + 1];
            var cur = new int[b.Length + 1];
            for (int j = 0; j <= b.Length; j++) prev[j] = j;
            for (int i = 1; i <= a.Length; i++)
            {
                cur[0] = i;
                for (int j = 1; j <= b.Length; j++)
                    cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
                var t = prev; prev = cur; cur = t;
            }
            return prev[b.Length];
        }

        public void Validate()
        {
            if (MaxTextureSize <= 0)
                throw new ArgumentOutOfRangeException(nameof(MaxTextureSize), "MaxTextureSize must be positive.");
            if (PolyBudget < 0)
                throw new ArgumentOutOfRangeException(nameof(PolyBudget), "PolyBudget cannot be negative.");
            if (VehicleTriangleBudget < 0)
                throw new ArgumentOutOfRangeException(nameof(VehicleTriangleBudget), "VehicleTriangleBudget cannot be negative.");
            var sizeErrors = (VehicleSizeLimits ?? new GTA5toMTA.Core.Vehicles.VehicleSizeLimits()).Validate();
            if (sizeErrors.Count > 0) throw new ArgumentException(string.Join("; ", sizeErrors));
            if (ScaleFactor <= 0f || float.IsNaN(ScaleFactor) || float.IsInfinity(ScaleFactor))
                throw new ArgumentOutOfRangeException(nameof(ScaleFactor), "ScaleFactor must be a finite positive number.");
            if (DecalLift < 0f || DecalLift > 0.1f || float.IsNaN(DecalLift))
                throw new ArgumentOutOfRangeException(nameof(DecalLift), "DecalLift must be between 0 and 0.1 metres.");
            if (NightLightScale < 0.05f || NightLightScale > 1.0f || float.IsNaN(NightLightScale))
                NightLightScale = Math.Max(0.05f, Math.Min(1.0f, float.IsNaN(NightLightScale) ? 0.45f : NightLightScale));
            if (YmapMergeTargetChunks < 1 || YmapMergeTargetChunks > 16)
                YmapMergeTargetChunks = Math.Max(1, Math.Min(16, YmapMergeTargetChunks));
            if (VehicleReflectionIntensity.HasValue)
                VehicleReflectionIntensity = Math.Clamp(VehicleReflectionIntensity.Value, 0f, 1f);
            if (VehicleSpecularIntensity.HasValue)
                VehicleSpecularIntensity = Math.Clamp(VehicleSpecularIntensity.Value, 0f, 1.5f);
            if (VehicleEnvMapIntensity.HasValue)
                VehicleEnvMapIntensity = Math.Clamp(VehicleEnvMapIntensity.Value, 0f, 2f);
            if (VehicleChromeReflection.HasValue)
                VehicleChromeReflection = Math.Clamp(VehicleChromeReflection.Value, 0f, 1f);
            if (VehicleGlassReflection.HasValue)
                VehicleGlassReflection = Math.Clamp(VehicleGlassReflection.Value, 0f, 0.5f);
        }

        public string ComputeFingerprint()
        {
            var options = new JsonSerializerOptions();
            options.Converters.Add(new JsonStringEnumConverter());
            var node = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(this, options)).AsObject();
            foreach (var k in RuntimeOnlyOptions) node.Remove(k);
            var json = node.ToJsonString();
            // A rebuilt converter or an edited profile/preset file must invalidate cached outputs, not only config changes.
            json += "|build:" + typeof(ConversionConfig).Assembly.ManifestModule.ModuleVersionId;
            if (!string.IsNullOrEmpty(VehicleProfilePath) && System.IO.File.Exists(VehicleProfilePath))
                json += "|profile:" + Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(System.IO.File.ReadAllBytes(VehicleProfilePath)));
            if (!string.IsNullOrEmpty(LightPresetsPath) && System.IO.File.Exists(LightPresetsPath))
                json += "|lights:" + Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(System.IO.File.ReadAllBytes(LightPresetsPath)));
            using var sha = System.Security.Cryptography.SHA256.Create();
            var hash = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(json));
            return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
        }
    }
}
