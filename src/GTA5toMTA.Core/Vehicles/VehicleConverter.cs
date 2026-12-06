using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using CodeWalker.GameFiles;
using GTA5toMTA.Core.Config;
using GTA5toMTA.Core.Mesh;
using GTA5toMTA.Core.RenderWare;

namespace GTA5toMTA.Core.Vehicles
{
    public sealed class VehicleConversionResult
    {
        public DffScene Scene { get; set; }
        public List<MeshMaterial> AllMaterials { get; set; } = new List<MeshMaterial>();
        public BoundingBox3 OverallBounds { get; set; }
        public int DummyCount { get; set; }
        public int PartMeshCount { get; set; }
        public int Light2dfxCount { get; set; }
        /// <summary>GTA V LightAttributes on the fragment (0 = the source defines no lights).</summary>
        public int SourceLightCount { get; set; }
        /// <summary>2DFX coronas were requested (ExportVehicle2dfxLights) and the source has light data.</summary>
        public bool CoronasExpected { get; set; }
        /// <summary>Part 12: where the headlights/taillights dummies came from (bone, lens centre, bounds guess).</summary>
        public SortedDictionary<string, string> LightDummySources { get; } = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public List<string> Warnings { get; } = new List<string>();
        public List<string> Logs { get; } = new List<string>();
        public VehicleProfile Profile { get; set; }
        /// <summary>Wheel mesh size measured from the source mesh (metres); 0 when no wheel mesh was found.</summary>
        public float WheelDiameter { get; set; }
        public float WheelWidth { get; set; }
        /// <summary>Distance between the wheel mesh centre and its dummy (should be ~0).</summary>
        public float WheelCenterOffset { get; set; }
        /// <summary>A separate source rear wheel (GTA V wheel_lr/wheel_rr): its size, measured in vehicle space; 0 = none.
        /// SA has one wheel model per vehicle, so only this size is kept (wheelScaleRear, MTA "rear_axle").</summary>
        public float RearWheelDiameter { get; set; }
        public float RearWheelWidth { get; set; }
        /// <summary>Triangles of the source rear wheel mesh that SA cannot show (one wheel model per vehicle).</summary>
        public int RearWheelSourceTriangles { get; set; }
        /// <summary>Rear wheel scale for vehicles.ide / MTA: the measured rear diameter, or the front one without a rear mesh.</summary>
        public float RearWheelScale => RearWheelDiameter > 0f ? RearWheelDiameter : WheelDiameter;
        /// <summary>Shader name -> SA role; roles that fell through every rule are prefixed with "?".</summary>
        public SortedDictionary<string, string> ShaderRoles { get; } = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        /// <summary>Decimation result, counted as DFF triangles (damaged copies / extra wheels included). Null = not run.</summary>
        public VehicleDecimationInfo Decimation { get; set; }
        /// <summary>Collision written into the DFF (set by the pipeline after VehicleCollisionBuilder).</summary>
        public ColModelData Collision { get; set; }
        /// <summary>SA damage parts: where each came from and whether its _dam mesh was generated.</summary>
        public List<DamagePartInfo> DamageParts { get; } = new List<DamagePartInfo>();
        /// <summary>Triangles of the engine-bay panel added under a split bonnet (0 = none).</summary>
        public int EngineBayTriangles { get; set; }
        /// <summary>Normal quality of the part meshes before and after <see cref="NormalRepair"/>.</summary>
        public NormalStats NormalsBefore { get; set; }
        public NormalStats NormalsAfter { get; set; }
        public int NormalsRepaired { get; set; }
        /// <summary>Part 10: which file/drawable/LOD supplied the geometry, counts as read, and triangles after each stage.</summary>
        public List<string> GeometryTrace { get; } = new List<string>();
        /// <summary>Every source triangle as read and placed in vehicle space, before any processing (fidelity gate input).</summary>
        public List<SourceTriangle> SourceTriangles { get; } = new List<SourceTriangle>();
        /// <summary>Labels of <see cref="SourceTriangle.Source"/> (file + drawable).</summary>
        public List<string> SourceLabels { get; } = new List<string>();
        /// <summary>Source -> DFF comparison (set by the pipeline after the DFF is written).</summary>
        public FidelityReport Fidelity { get; set; }
        /// <summary>Triangles the converter adds on purpose: engine-bay panel, livery decal layer, wheel copies on the other wheel dummies.</summary>
        public int ExpectedAddedTriangles { get; set; }
        public bool Decimated { get; set; }
        /// <summary>Part 12: the meshes before simplification with their error limits (null without simplification).</summary>
        public SimplifyReference SimplifyReference { get; set; }
        /// <summary>Part 12: result of the simplified fidelity gate (set by the pipeline).</summary>
        public SimplifiedFidelityReport SimplifiedFidelity { get; set; }
        /// <summary>Part 12: sizes measured on the written files (set by the pipeline).</summary>
        public VehicleSizeReport Size { get; set; }

        internal void Stage(string stage, IEnumerable<MeshData> meshes, string note = null)
        {
            int t = 0, v = 0;
            foreach (var m in meshes) { t += m.Triangles.Count; v += m.Vertices.Count; }
            GeometryTrace.Add($"stage {stage}: {t} triangles, {v} vertices" + (note != null ? $" ({note})" : ""));
        }
    }

    public sealed class VehicleDecimationInfo
    {
        public int Budget { get; set; }
        public int TrianglesBefore { get; set; }
        public int TrianglesAfter { get; set; }
        public int LockedVertices { get; set; }
        public bool ReachedBudget { get; set; }
        public double Seconds { get; set; }
        /// <summary>Part name -> [before, after] (source triangles, one copy).</summary>
        public SortedDictionary<string, int[]> Parts { get; } = new SortedDictionary<string, int[]>(StringComparer.OrdinalIgnoreCase);
        /// <summary>Material role -> [before, after] DFF triangles.</summary>
        public SortedDictionary<string, int[]> Roles { get; } = new SortedDictionary<string, int[]>(StringComparer.OrdinalIgnoreCase);
        /// <summary>Part 12: simplify category -> [before, after] DFF triangles (without _dam copies).</summary>
        public SortedDictionary<SimplifyCategory, int[]> Categories { get; } = new SortedDictionary<SimplifyCategory, int[]>();
        /// <summary>Part 12: error-limit scale the budget was met at (1 = the profile limits).</summary>
        public float ErrorScale { get; set; } = 1f;
        /// <summary>Part 12: largest distance of a removed source vertex from the simplified surface.</summary>
        public double MaxErrorMm { get; set; }
        /// <summary>Part 12: total target, the share of it left for the _dam copies, and their triangles after capping.</summary>
        public int TotalBudget { get; set; }
        public int DamageAllowance { get; set; }
        public int DamageTriangles { get; set; }
        /// <summary>Part 12: error limit per category at the scale used (mm, before the per-piece relative limit).</summary>
        public SortedDictionary<SimplifyCategory, double> CategoryLimitMm { get; } = new SortedDictionary<SimplifyCategory, double>();
        /// <summary>Part 12: _dam part -> [cap, triangles].</summary>
        public SortedDictionary<string, int[]> DamageParts { get; } = new SortedDictionary<string, int[]>(StringComparer.OrdinalIgnoreCase);

        /// <summary>The per-part plan as text lines (printed by --dry-run, logged with "[plan]").</summary>
        public List<string> PlanLines()
        {
            var l = new List<string>();
            l.Add($"vehicle budget {TotalBudget}: {TrianglesAfter} DFF triangles without _dam (target {Budget}{(ReachedBudget ? ", reached" : ", NOT reached")}) + {DamageTriangles} in _dam copies (allowance {DamageAllowance}) = {TrianglesAfter + DamageTriangles}");
            l.Add($"error scale {ErrorScale:0.##} (1 = profile limits), largest error {MaxErrorMm:0.#} mm");
            l.Add(string.Format(CultureInfo.InvariantCulture, "{0,-16} {1,9} {2,9} {3,7}", "part", "source", "output", "kept"));
            foreach (var kv in Parts)
                l.Add(string.Format(CultureInfo.InvariantCulture, "{0,-16} {1,9} {2,9} {3,6:0.0}%", kv.Key, kv.Value[0], kv.Value[1], kv.Value[0] > 0 ? 100.0 * kv.Value[1] / kv.Value[0] : 0));
            l.Add(string.Format(CultureInfo.InvariantCulture, "{0,-16} {1,9} {2,9} {3,7} {4,9}", "category", "source", "output", "kept", "limit"));
            foreach (var kv in Categories)
                l.Add(string.Format(CultureInfo.InvariantCulture, "{0,-16} {1,9} {2,9} {3,6:0.0}% {4,6:0.##} mm", kv.Key, kv.Value[0], kv.Value[1], kv.Value[0] > 0 ? 100.0 * kv.Value[1] / kv.Value[0] : 0,
                    CategoryLimitMm.TryGetValue(kv.Key, out var lim) ? lim : 0));
            if (DamageParts.Count > 0)
            {
                l.Add(string.Format(CultureInfo.InvariantCulture, "{0,-16} {1,9} {2,9}", "_dam part", "cap", "output"));
                foreach (var kv in DamageParts)
                    l.Add(string.Format(CultureInfo.InvariantCulture, "{0,-16} {1,9} {2,9}{3}", kv.Key, kv.Value[0], kv.Value[1], kv.Value[1] > kv.Value[0] * 1.05 ? "  over the cap" : ""));
            }
            return l;
        }
    }

    public static class VehicleConverter
    {
        private static readonly HashSet<string> VehicleIndicatorBones =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "wheel_lf", "wheel_rf", "wheel_lr", "wheel_rr", "wheel_lb", "wheel_rb",
                "door_dside_f", "door_pside_f", "door_dside_r", "door_pside_r",
                "door_lf", "door_rf", "door_lr", "door_rr",
                "bonnet", "hood", "boot", "trunk", "bumper_f", "bumper_r",
                "headlight_l", "headlight_r", "taillight_l", "taillight_r",
                "chassis", "bodyshell"
            };

        static VehicleConverter()
        {
            RegisterKnownVehicleStrings();
        }

        private static void RegisterKnownVehicleStrings()
        {
            string[] names =
            {
                "vehicle_paint1", "vehicle_paint1.sps", "vehicle_paint1_enveff", "vehicle_paint1_enveff.sps",
                "vehicle_paint2", "vehicle_paint2.sps", "vehicle_paint2_enveff", "vehicle_paint2_enveff.sps",
                "vehicle_paint3", "vehicle_paint3.sps", "vehicle_paint3_enveff", "vehicle_paint3_enveff.sps",
                "vehicle_paint4", "vehicle_paint4.sps", "vehicle_paint5", "vehicle_paint5.sps",
                "vehicle_paint6", "vehicle_paint6.sps", "vehicle_paint7", "vehicle_paint7.sps",
                "vehicle_vehglass", "vehicle_vehglass.sps", "vehicle_vehglass_inner", "vehicle_vehglass_inner.sps",
                "vehicle_tire", "vehicle_tire.sps", "vehicle_tire_emissive", "vehicle_tire_emissive.sps",
                "vehicle_mesh", "vehicle_mesh.sps", "vehicle_mesh_enveff", "vehicle_mesh_enveff.sps",
                "vehicle_mesh2_enveff", "vehicle_mesh2_enveff.sps",
                "vehicle_interior", "vehicle_interior.sps", "vehicle_interior2", "vehicle_interior2.sps",
                "vehicle_lights", "vehicle_lights.sps", "vehicle_lightsemissive", "vehicle_lightsemissive.sps",
                "vehicle_dash_emissive", "vehicle_dash_emissive.sps", "vehicle_emissive_opaque", "vehicle_emissive_opaque.sps",
                "vehicle_badges", "vehicle_badges.sps", "vehicle_shuts", "vehicle_shuts.sps",
                "vehicle_licenseplate", "vehicle_licenseplate.sps", "vehicle_track", "vehicle_track.sps",
                "vehicle_decal", "vehicle_decal.sps", "vehicle_detail", "vehicle_detail.sps",
                "vehicle_detail2", "vehicle_detail2.sps", "vehicle_paint8", "vehicle_paint8.sps", "vehicle_paint9", "vehicle_paint9.sps",
                "vehicle_cutout", "vehicle_cutout.sps", "vehicle_blurredrotor", "vehicle_blurredrotor.sps",
                "vehicle_blurredrotor_emissive", "vehicle_blurredrotor_emissive.sps", "vehicle_cloth", "vehicle_cloth.sps",
                "vehicle_basic", "vehicle_basic.sps", "vehicle_generic", "vehicle_generic.sps",
                "vehicle_nosplash", "vehicle_nosplash.sps", "vehicle_nowater", "vehicle_nowater.sps",
                "vehicle_lightsemissive_siren", "vehicle_lightsemissive_siren.sps", "vehicle_emissive_alpha", "vehicle_emissive_alpha.sps",
                "vehicle_paint4_emissive", "vehicle_paint4_emissive.sps", "vehicle_paint4_enveff", "vehicle_paint4_enveff.sps",
                "vehicle_mesh_emissive", "vehicle_mesh_emissive.sps", "vehicle_track2", "vehicle_track2.sps",
                "vehicle_track_ammo", "vehicle_track_ammo.sps", "vehicle_decal2", "vehicle_decal2.sps",
                "diffusesampler", "diffusesampler2", "dirtsampler", "specsampler", "bumpsampler",
                "detailsampler", "environmentsampler", "platebgsampler", "fontsampler"
            };
            foreach (var n in names)
                JenkIndex.Ensure(n);
        }

        // Wheels are structural (one source mesh mirrored/cloned), so their mapping is fixed here;
        // every other part comes from VehicleProfile.BoneMap.
        private static readonly Dictionary<string, (string DummyName, string PartName)> WheelBoneToSaPart =
            new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase)
            {
                ["wheel_rf"] = ("wheel_rf_dummy", "wheel"),
                ["wheel_front_r"] = ("wheel_rf_dummy", "wheel"),
                ["wheel_lf"] = ("wheel_lf_dummy", "wheel_lf_src"),
                ["wheel_front_l"] = ("wheel_lf_dummy", "wheel_lf_src"),
                ["wheel_lr"] = ("wheel_lb_dummy", "wheel_lb_src"),
                ["wheel_lb"] = ("wheel_lb_dummy", "wheel_lb_src"),
                ["wheel_rear_l"] = ("wheel_lb_dummy", "wheel_lb_src"),
                ["wheel_rr"] = ("wheel_rb_dummy", "wheel_rb_src"),
                ["wheel_rb"] = ("wheel_rb_dummy", "wheel_rb_src"),
                ["wheel_rear_r"] = ("wheel_rb_dummy", "wheel_rb_src")
            };

        public static bool IsVehicleFragment(FragType frag)
        {
            if (frag == null) return false;
            int hits = 0;
            var bones = frag.Drawable?.Skeleton?.Bones?.Items;
            if (bones != null)
            {
                foreach (var b in bones)
                {
                    if (b != null && !string.IsNullOrWhiteSpace(b.Name) && VehicleIndicatorBones.Contains(b.Name.Trim()))
                    {
                        hits++;
                        if (b.Name.StartsWith("wheel_", StringComparison.OrdinalIgnoreCase))
                            hits++;
                    }
                }
            }
            if (hits >= 3) return true;

            var groupNames = frag.PhysicsLODGroup?.PhysicsLOD1?.GroupNames?.data_items;
            if (groupNames != null)
            {
                foreach (var g in groupNames)
                {
                    var gn = g.ToString();
                    if (!string.IsNullOrWhiteSpace(gn) && VehicleIndicatorBones.Contains(gn.Trim()))
                        hits++;
                }
            }
            var shaders = frag.Drawable?.ShaderGroup?.Shaders?.data_items;
            if (shaders != null)
            {
                foreach (var sh in shaders)
                {
                    if (sh == null) continue;
                    string s = $"{sh.Name.ToCleanString()} {sh.FileName.ToCleanString()}".ToLowerInvariant();
                    if (s.Contains("vehicle_paint") || s.Contains("vehicle_tire") || s.Contains("vehicle_vehglass") || s.Contains("vehicle_interior"))
                        hits++;
                }
            }
            return hits >= 3;
        }

        public static VehicleConversionResult ConvertVehicle(
            FragType mainFrag,
            FragType hiFrag,
            string vehicleName,
            ConversionConfig config,
            ISet<string> cutoutTextures = null,
            string mainFileName = null,
            string hiFileName = null)
        {
            if (mainFrag == null) throw new ArgumentNullException(nameof(mainFrag));
            if (config == null) throw new ArgumentNullException(nameof(config));

            var profile = VehicleProfile.Load(config.VehicleProfilePath);
            var result = new VehicleConversionResult { Profile = profile };
            var primaryDrawable = mainFrag.Drawable ?? hiFrag?.Drawable;
            var meshDrawable = hiFrag?.Drawable ?? mainFrag.Drawable;
            if (meshDrawable == null)
                throw new InvalidOperationException($"Vehicle '{vehicleName}' has no Drawable.");

            // Ensure shaders/skeletons are linked
            mainFrag.AssignChildrenSkeletonsAndBounds();
            mainFrag.AssignChildrenShaders();
            if (hiFrag != null)
            {
                hiFrag.AssignChildrenSkeletonsAndBounds();
                hiFrag.AssignChildrenShaders();
            }

            var skeleton = primaryDrawable?.Skeleton ?? meshDrawable.Skeleton;
            var bones = skeleton?.Bones?.Items ?? Array.Empty<Bone>();
            var boneWorldMatrices = ComputeBoneWorldMatrices(bones, config.ScaleFactor);
            var boneWorldPositions = ExtractTranslationPositions(boneWorldMatrices);
            var boneByName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var boneByTag = new Dictionary<ushort, int>();
            for (int i = 0; i < bones.Length; i++)
            {
                if (bones[i] == null) continue;
                if (!string.IsNullOrWhiteSpace(bones[i].Name) && !boneByName.ContainsKey(bones[i].Name.Trim()))
                    boneByName[bones[i].Name.Trim()] = i;
                if (!boneByTag.ContainsKey(bones[i].Tag))
                    boneByTag[bones[i].Tag] = i;
            }

            var meshSkeleton = meshDrawable.Skeleton ?? skeleton;
            var meshBones = meshSkeleton?.Bones?.Items ?? bones;
            var meshBoneMatrices = object.ReferenceEquals(meshBones, bones)
                ? boneWorldMatrices
                : ComputeBoneWorldMatrices(meshBones, config.ScaleFactor);

            // Extract triangles bucketed by GTA SA part name ("chassis", "door_lf_ok", "wheel", etc.)
            var partBuckets = new Dictionary<string, PartMeshAccumulator>(StringComparer.OrdinalIgnoreCase);
            var ctx = new ExtractContext(profile, result, config) { CutoutTextures = cutoutTextures };
            string mainLabel = mainFileName ?? $"{vehicleName}.yft";
            string hiLabel = hiFileName ?? $"{vehicleName}_hi.yft";
            ExtractDrawableIntoParts(meshDrawable, meshBones, meshBoneMatrices, config, partBuckets, ctx,
                $"{(hiFrag?.Drawable != null ? hiLabel : mainLabel)} main drawable");
            if (hiFrag?.Drawable != null && mainFrag.Drawable != null)
                result.GeometryTrace.Add($"source {mainLabel} main drawable: not used, the _hi file supplies it ({LodSelection.Count(mainFrag.Drawable.DrawableModels?.High)} High there vs {LodSelection.Count(hiFrag.Drawable.DrawableModels?.High)} in _hi)");

            // Extract detachable physics children (hiFrag preferred, then mainFrag for any missing child part)
            var extractedChildKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (hiFrag != null)
                ExtractPhysicsChildrenIntoParts(hiFrag, hiFrag.Drawable?.Skeleton?.Bones?.Items ?? meshBones, config, partBuckets, extractedChildKeys, ctx, hiLabel);
            ExtractPhysicsChildrenIntoParts(mainFrag, bones, config, partBuckets, extractedChildKeys, ctx, mainLabel);
            result.GeometryTrace.Add($"stage read: {result.SourceTriangles.Count} source triangles placed in vehicle space");

            // Resolve wheel mesh: prefer wheel_rf ("wheel"), fallback to wheel_lf mirrored across X
            if (!partBuckets.ContainsKey("wheel") && partBuckets.TryGetValue("wheel_lf_src", out var lfWheel))
            {
                var rfAcc = new PartMeshAccumulator("wheel");
                Vector3 lfCenter = TryGetBonePos(boneByName, boneWorldPositions, "wheel_lf", out var lfp) ? lfp : lfWheel.ComputeCenter();
                Vector3 rfCenter = TryGetBonePos(boneByName, boneWorldPositions, "wheel_rf", out var rfp) ? rfp : new Vector3(-lfCenter.X, lfCenter.Y, lfCenter.Z);
                for (int i = 0; i < lfWheel.Vertices.Count; i++)
                {
                    var v = lfWheel.Vertices[i];
                    var local = v.Position - lfCenter;
                    v.Position = new Vector3(-local.X, local.Y, local.Z) + rfCenter;
                    v.Normal = new Vector3(-v.Normal.X, v.Normal.Y, v.Normal.Z);
                    rfAcc.Vertices.Add(v);
                }
                for (int i = 0; i < lfWheel.Triangles.Count; i++)
                {
                    var t = lfWheel.Triangles[i];
                    rfAcc.Triangles.Add(new MeshTriangle(t.A, t.C, t.B, t.MaterialIndex));
                }
                rfAcc.Materials.AddRange(lfWheel.Materials);
                partBuckets["wheel"] = rfAcc;
            }
            // SA draws one wheel model on every wheel dummy. A separate GTA V rear wheel cannot be exported; only its size
            // can be kept (vehicles.ide wheelScaleRear, MTA "rear_axle"). Say so instead of dropping it silently.
            foreach (var rearKey in new[] { "wheel_lb_src", "wheel_rb_src" })
            {
                if (!partBuckets.TryGetValue(rearKey, out var rear) || rear.Triangles.Count == 0) continue;
                var rb = BoundingBox3.FromVertices(rear.Vertices);
                if (result.RearWheelDiameter <= 0f)
                {
                    result.RearWheelDiameter = Math.Max(rb.Size.Y, rb.Size.Z);
                    result.RearWheelWidth = rb.Size.X;
                }
                result.RearWheelSourceTriangles += rear.Triangles.Count;
                result.Logs.Add($"Rear wheel mesh '{rearKey}' ({rear.Triangles.Count} triangles, diameter {Math.Max(rb.Size.Y, rb.Size.Z):0.###} m, width {rb.Size.X:0.###} m): not exported, SA uses one wheel model for all four wheels; its size goes to wheelScaleRear");
            }
            partBuckets.Remove("wheel_lf_src");
            partBuckets.Remove("wheel_lb_src");
            partBuckets.Remove("wheel_rb_src");

            // Damage parts the source keeps inside the body (no bone): move their separate mesh pieces out.
            var partSources = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var k in partBuckets.Keys) partSources[k] = "bone";
            if (profile.Damage.SplitPanelsFromBody && partBuckets.TryGetValue("chassis", out var bodyAcc) && bodyAcc.Triangles.Count > 0)
                SplitBodyPanels(bodyAcc, partBuckets, partSources, boneByName, boneWorldPositions, profile, result);

            result.GeometryTrace.Add($"stage parts: {partBuckets.Values.Sum(a => a.Triangles.Count)} triangles in {partBuckets.Count} part(s) " +
                $"({string.Join(", ", partBuckets.OrderBy(k => k.Key).Select(k => $"{k.Key} {k.Value.Triangles.Count}"))}); engine-bay panel +{result.EngineBayTriangles}");

            // Compute overall vehicle bounds in world/model space before localizing parts
            var allWorldVerts = new List<MeshVertex>();
            foreach (var acc in partBuckets.Values)
                allWorldVerts.AddRange(acc.Vertices);
            if (allWorldVerts.Count == 0)
                throw new InvalidOperationException($"Vehicle '{vehicleName}' produced zero triangles.");

            var overallBounds = BoundingBox3.FromVertices(allWorldVerts);
            result.OverallBounds = overallBounds;

            // Build GTA SA vehicle FrameList hierarchy
            var scene = new DffScene { OptimizeBinMeshStrips = config.OptimizeDff };
            int rootIdx = AddFrame(scene, CleanFrameName(vehicleName, "vehicle"), -1, Vector3.Zero);
            int chassisDummyIdx = AddFrame(scene, "chassis_dummy", rootIdx, Vector3.Zero);
            int chassisFrameIdx = AddFrame(scene, "chassis", chassisDummyIdx, Vector3.Zero);

            // Map dummy positions (in chassis_dummy local space)
            var partFrameMap = new Dictionary<string, (int FrameIdx, Vector3 WorldOrigin)>(StringComparer.OrdinalIgnoreCase)
            {
                ["chassis"] = (chassisFrameIdx, Vector3.Zero)
            };

            var damFrameMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var partHinges = new Dictionary<string, Vector3>(StringComparer.OrdinalIgnoreCase);

            void RegisterPartDummy(string saDummyName, string saPartName)
            {
                // Bone aliases for this SA part come from the profile bone map (first bone that exists wins).
                bool hasBone = false;
                Vector3 bonePos = Vector3.Zero;
                foreach (var kv in profile.BoneMap)
                {
                    if (kv.Value == null || kv.Value.Length < 2 ||
                        !string.Equals(kv.Value[1], saPartName, StringComparison.OrdinalIgnoreCase)) continue;
                    if (TryGetBonePos(boneByName, boneWorldPositions, kv.Key, out bonePos))
                    {
                        hasBone = true;
                        break;
                    }
                }
                bool hasMesh = partBuckets.ContainsKey(saPartName);
                if (!hasBone && !hasMesh) return;

                // The GTA V bone is the real hinge/pivot; only estimate one when the skeleton has no bone for it.
                Vector3 dummyPos = hasBone
                    ? bonePos
                    : VehicleDamage.EstimateHinge(saPartName, BoundingBox3.FromVertices(partBuckets[saPartName].Vertices));
                if (hasMesh) partHinges[saPartName] = dummyPos;

                int dummyIdx = AddFrame(scene, saDummyName, chassisDummyIdx, dummyPos);
                if (hasMesh)
                {
                    int partIdx = AddFrame(scene, saPartName, dummyIdx, Vector3.Zero);
                    partFrameMap[saPartName] = (partIdx, dummyPos);
                    if (profile.EmitDamageParts && saPartName.EndsWith("_ok", StringComparison.OrdinalIgnoreCase))
                    {
                        string damName = saPartName.Substring(0, saPartName.Length - 3) + "_dam";
                        damFrameMap[saPartName] = AddFrame(scene, damName, dummyIdx, Vector3.Zero);
                    }
                }
            }

            // Standard GTA SA wheel dummies
            int lfDummyIdx = RegisterWheelDummy(scene, chassisDummyIdx, "wheel_lf_dummy", new[] { "wheel_lf", "wheel_front_l", "hub_lf" }, boneByName, boneWorldPositions, overallBounds, -1, 1);
            int rfDummyIdx = RegisterWheelDummy(scene, chassisDummyIdx, "wheel_rf_dummy", new[] { "wheel_rf", "wheel_front_r", "hub_rf" }, boneByName, boneWorldPositions, overallBounds, 1, 1);
            int wheelFrameIdx = -1;
            if (partBuckets.ContainsKey("wheel"))
            {
                Vector3 rfOrigin = scene.Frames[rfDummyIdx].Position;
                wheelFrameIdx = AddFrame(scene, "wheel", rfDummyIdx, Vector3.Zero);
                partFrameMap["wheel"] = (wheelFrameIdx, rfOrigin);
            }
            int lbDummyIdx = RegisterWheelDummy(scene, chassisDummyIdx, "wheel_lb_dummy", new[] { "wheel_lr", "wheel_lb", "wheel_rear_l", "hub_lr", "hub_lb" }, boneByName, boneWorldPositions, overallBounds, -1, -1);
            int rbDummyIdx = RegisterWheelDummy(scene, chassisDummyIdx, "wheel_rb_dummy", new[] { "wheel_rr", "wheel_rb", "wheel_rear_r", "hub_rr", "hub_rb" }, boneByName, boneWorldPositions, overallBounds, 1, -1);

            // ExplicitFour: extra "wheel" atomics under the other dummies. Left wheels are rotated 180 degrees about Z
            // so the rim faces outward (same transform SA applies when it clones the right-front wheel).
            var extraWheelFrames = new List<int>();
            if (wheelFrameIdx >= 0 && profile.WheelMode == VehicleWheelMode.ExplicitFour)
            {
                var flipZ = Matrix4x4.CreateRotationZ((float)Math.PI);
                extraWheelFrames.Add(AddFrame(scene, "wheel", lfDummyIdx, Vector3.Zero, flipZ));
                extraWheelFrames.Add(AddFrame(scene, "wheel", lbDummyIdx, Vector3.Zero, flipZ));
                extraWheelFrames.Add(AddFrame(scene, "wheel", rbDummyIdx, Vector3.Zero));
            }

            // Movable / breakable vehicle parts (dummy + *_ok [+ *_dam]); the list of SA parts comes from the profile.
            var registeredParts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in profile.BoneMap.Values)
            {
                if (pair == null || pair.Length < 2 || !registeredParts.Add(pair[1])) continue;
                RegisterPartDummy(pair[0], pair[1]);
            }

            // Light, exhaust, seat, engine dummies
            AddLightAndUtilityDummies(scene, chassisDummyIdx, boneByName, boneWorldPositions, overallBounds, mainFrag.LightAttributes?.data_items, config.ScaleFactor);

            // Vehicles must NOT get baked prelit/night colours: SA's vehicle pipeline adds prelit on top of dynamic
            // lighting, so a near-white prelit set blows the car out to flat white. Winding is preserved as-is
            // (GTA V and SA share axes and D3D winding), so no global auto-flip either.
            var partProcConfig = new ConversionConfig
            {
                MaxTextureSize = config.MaxTextureSize,
                ForcePowerOfTwo = config.ForcePowerOfTwo,
                TargetLod = config.TargetLod,
                PolyBudget = config.PolyBudget,
                CollisionMode = config.CollisionMode,
                ScaleFactor = 1.0f,
                PivotMode = PivotMode.Keep,
                WeldVertices = config.WeldVertices,
                VerifyNormals = config.VerifyNormals,
                AutoFlipInvertedNormals = false,
                EnableDayNightLighting = false,
                NightLightScale = config.NightLightScale,
                OptimizeDff = config.OptimizeDff
            };

            // Finalize each part mesh (localize to dummy origin, weld, split >65535), then split translucent
            // materials (glass, decals, lenses) into their own atomic so SA sorts them after the opaque body.
            partProcConfig.PolyBudget = 0; // vehicles are decimated below, all parts against one budget
            var processedParts = new List<(string Key, MeshData Mesh, List<int> Frames)>();
            foreach (var kv in partBuckets)
            {
                if (!partFrameMap.TryGetValue(kv.Key, out var target))
                    target = partFrameMap["chassis"];

                var mesh = kv.Value.ToMeshData(kv.Key, target.WorldOrigin, overallBounds.Center);
                if (mesh.Triangles.Count == 0 || mesh.Vertices.Count == 0) continue;

                var processed = MeshProcessor.Process(mesh, partProcConfig, out var meshWarnings);
                result.Warnings.AddRange(meshWarnings);

                if (kv.Key == "wheel")
                    MeasureWheel(processed, result);

                var frameTargets = new List<int> { target.FrameIdx };
                if (damFrameMap.TryGetValue(kv.Key, out int damIdx)) frameTargets.Add(damIdx);
                if (kv.Key == "wheel") frameTargets.AddRange(extraWheelFrames);
                processedParts.Add((kv.Key, processed, frameTargets));
            }
            result.Stage("cleanup", processedParts.Select(p => p.Mesh),
                $"zero-area removal always; weld {(config.WeldVertices || config.OptimizeDff ? "on" : "off")}{(config.OptimizeDff ? ", OptimizeDff merges near-equal normals/UVs" : ", exact attributes only")}");

            int budget = config.EffectiveVehicleTriangleBudget;
            var simplify = profile.Simplify ?? new SimplifySettings();
            var damFrameIds = new HashSet<int>(damFrameMap.Values);
            bool damGenerated = profile.Damage.GenerateDamagedMeshes && damFrameIds.Count > 0;
            if (budget > 0)
            {
                // Part 12: the target covers everything in the DFF; the _dam copies get at most DamageShare on top of
                // the rest, so the rest is simplified to budget / (1 + share).
                int target = damGenerated ? (int)Math.Round(budget / (1.0 + simplify.DamageShare)) : budget;
                var sp = processedParts.Select(p => new SimplifyPart
                {
                    Key = p.Key,
                    Mesh = p.Mesh,
                    Copies = Math.Max(1, p.Frames.Count(f => !damFrameIds.Contains(f))),
                    Origin = partFrameMap.TryGetValue(p.Key, out var fm) ? fm.WorldOrigin : Vector3.Zero
                }).ToList();
                result.Decimation = VehicleSimplifier.Run(sp, target, profile, result.Logs, result.Warnings, out var simplifyRef);
                result.SimplifyReference = simplifyRef;
                result.Decimation.TotalBudget = budget;
                for (int i = 0; i < processedParts.Count; i++) processedParts[i] = (processedParts[i].Key, sp[i].Mesh, processedParts[i].Frames);
                result.Decimated = true;
                result.Stage("decimation", processedParts.Select(p => p.Mesh), $"vehicle target {budget} ({config.VehicleDecimation}{(config.VehicleTriangleBudget > 0 ? ", explicit" : "")}), {target} without _dam copies: the mesh is SIMPLIFIED");
                foreach (var kv in result.Decimation.Parts)
                    result.GeometryTrace.Add($"simplify part {kv.Key}: {kv.Value[0]} -> {kv.Value[1]}");
                foreach (var kv in result.Decimation.Categories)
                    result.GeometryTrace.Add($"simplify category {kv.Key}: {kv.Value[0]} -> {kv.Value[1]} DFF triangles");
            }
            else
                result.GeometryTrace.Add("stage decimation: off (no vehicle triangle budget)");

            // Normals: replace the ones that point into the surface or far off it (decimation leftovers, broken source
            // data). They show as dark spots and wobbly env-map reflections in SA. Authored normals that agree are kept.
            result.NormalsBefore = new NormalStats();
            result.NormalsAfter = new NormalStats();
            foreach (var part in processedParts)
            {
                result.NormalsBefore.Add(NormalRepair.Measure(part.Mesh.Vertices, part.Mesh.Triangles));
                if (config.VerifyNormals)   // Part 10: every optional stage follows its option
                    result.NormalsRepaired += NormalRepair.Repair(part.Mesh, profile.NormalHardEdgeAngle, profile.NormalReplaceAngle);
                result.NormalsAfter.Add(NormalRepair.Measure(part.Mesh.Vertices, part.Mesh.Triangles));
            }
            result.Logs.Add(config.VerifyNormals
                ? $"Normals before repair: {result.NormalsBefore}. Replaced {result.NormalsRepaired}; after: {result.NormalsAfter}."
                : $"Normal repair off (VerifyNormals): source normals kept as read ({result.NormalsBefore}).");

            int liveryTris = 0;
            foreach (var part in processedParts)
                liveryTris += AddLiveryLayers(part.Mesh, profile, config);
            if (liveryTris > 0)
                result.Logs.Add($"Livery: added {liveryTris} decal triangle(s) sampling DiffuseSampler2 on UV2.");
            result.Stage("normals+livery", processedParts.Select(p => p.Mesh), $"{result.NormalsRepaired} normals replaced (geometry unchanged), +{liveryTris} livery triangles");

            // Damaged (_dam) meshes: a deformed copy of the final _ok mesh, bound to the _dam frame only.
            var damaged = new List<(string Key, MeshData Mesh, List<int> Frames)>();
            // Part 12: the _dam copies together add at most DamageShare to the rest of the DFF; each generated part gets
            // a share of that in proportion to its _ok triangles, and is reduced to it after denting.
            int restTris = processedParts.Sum(p => p.Mesh.Triangles.Count * Math.Max(1, p.Frames.Count(f => !damFrameIds.Contains(f))));
            int damAllowance = (int)(simplify.DamageShare * restTris);
            int damSourceTris = processedParts.Where(p => damFrameMap.TryGetValue(p.Key, out int di) && p.Frames.Contains(di))
                                              .Sum(p => p.Mesh.Triangles.Count);
            for (int i = 0; i < processedParts.Count; i++)
            {
                var (key, mesh, frames) = processedParts[i];
                if (!damFrameMap.TryGetValue(key, out int damIdx) || !frames.Contains(damIdx)) continue;
                float intensity = profile.Damage.GenerateDamagedMeshes ? profile.Damage.GetIntensity(key) : 0f;
                int cap = damSourceTris > 0 ? Math.Max(4, (int)((long)damAllowance * mesh.Triangles.Count / damSourceTris)) : 0;
                var damMesh = VehicleDamage.MakeDamaged(mesh, key, intensity, profile.Damage.MaxDentDepth, profile.Damage.Seed, out float moved,
                    profile.Damage, out var undeformed, out float chordError, cap, out string reduceNote);
                if (reduceNote != null)
                    result.GeometryTrace.Add($"damage cap {key.Substring(0, key.Length - 3)}_dam: {reduceNote}");
                DamageMeshStats check = null;
                if (intensity > 0f)
                {
                    // The _dam copy is made after the normal repair of the parts, and subdividing/denting it can leave
                    // a few normals pointing into the surface (midpoints between diverging normals on coarse, decimated
                    // parts). They are generated normals, so they get the same repair whatever VerifyNormals says:
                    // a real car's QC failed on them (0.74% flipped, nearly all in door _dam copies).
                    var damBefore = NormalRepair.Measure(damMesh.Vertices, damMesh.Triangles);
                    int damFixed = NormalRepair.Repair(damMesh, profile.NormalHardEdgeAngle, profile.NormalReplaceAngle);
                    if (damFixed > 0)
                        result.GeometryTrace.Add($"damage normals {key.Substring(0, key.Length - 3)}_dam: replaced {damFixed} of {damMesh.Vertices.Count} " +
                                                 $"({damBefore.Flipped} flipped before, {NormalRepair.Measure(damMesh.Vertices, damMesh.Triangles).Flipped} after)");
                    int turned = DamageMeshCheck.FixTurnedNormals(undeformed, damMesh);
                    if (turned > 0)
                        result.GeometryTrace.Add($"damage normals {key.Substring(0, key.Length - 3)}_dam: {turned} normal(s) facing away from their well-shaped faces set to them");
                    check = DamageMeshCheck.Measure(undeformed, damMesh, mesh.Triangles.Count, -VehicleDamage.Outward(key),
                        VehicleDamage.InwardLimit(key, intensity, profile.Damage), chordError);
                    result.GeometryTrace.Add($"damage check {key.Substring(0, key.Length - 3)}_dam: {(check.Passed ? "pass" : "FAIL")}: {check}{check.Details()}");
                }
                frames.Remove(damIdx);
                damaged.Add((key + "#dam", damMesh, new List<int> { damIdx }));
                partHinges.TryGetValue(key, out var hinge);
                result.DamageParts.Add(new DamagePartInfo
                {
                    Part = key.Substring(0, key.Length - 3),
                    Source = partSources.TryGetValue(key, out var src) ? src : "bone",
                    Triangles = mesh.Triangles.Count,
                    Damaged = intensity > 0f ? "generated" : "copy",
                    Intensity = intensity,
                    MaxDeformation = moved,
                    HingeLocal = new[] { hinge.X, hinge.Y, hinge.Z },
                    Check = check
                });
            }
            processedParts.AddRange(damaged);
            int damTotal = damaged.Sum(d => d.Mesh.Triangles.Count);
            result.Logs.Add($"Damage copies: {damTotal} triangles in {damaged.Count} _dam part(s); allowance {damAllowance} ({simplify.DamageShare:0.##} x {restTris} other DFF triangles).");
            if (result.Decimation != null)
            {
                result.Decimation.DamageAllowance = damAllowance; result.Decimation.DamageTriangles = damTotal;
                foreach (var d in damaged)
                {
                    string ok = d.Key.Substring(0, d.Key.Length - 4);   // "<part>_ok#dam"
                    int okTris = processedParts.FirstOrDefault(p => p.Key == ok).Mesh?.Triangles.Count ?? 0;
                    int cap = damSourceTris > 0 ? Math.Max(4, (int)((long)damAllowance * okTris / damSourceTris)) : 0;
                    result.Decimation.DamageParts[ok.Substring(0, ok.Length - 3) + "_dam"] = new[] { cap, d.Mesh.Triangles.Count };
                }
                foreach (var line in result.Decimation.PlanLines()) result.Logs.Add("[plan] " + line);
            }
            if (damaged.Count > 0 && damTotal > damAllowance * 1.05)
                result.Warnings.Add($"The _dam copies have {damTotal} triangles, over their allowance of {damAllowance} ({simplify.DamageShare:0.##} x the rest of the DFF): " +
                                    "the damaged parts' clean meshes are already as coarse as the spike, UV and error rules allow, and a dented copy cannot be coarser than that. " +
                                    "The total is over the budget by that much; raise Simplify.DamageShare to make it official, or use a smaller preset only on vehicles whose damaged parts are lighter.");
            foreach (var missing in new[] { "bonnet_ok", "boot_ok", "bump_front_ok", "bump_rear_ok", "door_lf_ok", "door_rf_ok", "door_lr_ok", "door_rr_ok", "windscreen_ok" })
                if (!result.DamageParts.Any(d => d.Part + "_ok" == missing))
                    result.DamageParts.Add(new DamagePartInfo { Part = missing.Substring(0, missing.Length - 3), Source = "missing", Damaged = "none" });
            result.DamageParts.Sort((a, b) => string.CompareOrdinal(a.Part, b.Part));
            result.Logs.Add("Damage parts: " + string.Join(", ", result.DamageParts.Select(d =>
                d.Source == "missing" ? $"{d.Part}=missing" : $"{d.Part}={d.Source}/{d.Damaged}{(d.Damaged == "generated" ? $"({d.MaxDeformation:F3}m)" : "")}")));

            foreach (var (key, processed, frameTargets) in processedParts)
            {
                if (!key.EndsWith("#dam", StringComparison.Ordinal))   // a _dam mesh shares its _ok materials
                    foreach (var mat in processed.Materials)
                        result.AllMaterials.Add(mat);

                foreach (var layer in SplitOpaqueAndTranslucent(processed))
                {
                    var splitParts = MeshSplitter.SplitByVertexLimit(layer);
                    foreach (var sp in splitParts)
                    {
                        foreach (int frameIdx in frameTargets)
                        {
                            scene.Geometries.Add(new DffGeometryBinding
                            {
                                Mesh = sp,
                                FrameIndex = frameIdx,
                                Ambient = profile.SurfaceAmbient,
                                Specular = profile.SurfaceSpecular,
                                Diffuse = profile.SurfaceDiffuse
                            });
                        }
                    }
                    result.PartMeshCount += splitParts.Count;
                }
            }

            result.Stage("damage+split", processedParts.Select(p => p.Mesh), $"+{damaged.Sum(d => d.Mesh.Triangles.Count)} triangles in {damaged.Count} _dam copies");
            int wheelCopies = scene.Geometries.Where(g => extraWheelFrames.Contains(g.FrameIndex)).Sum(g => g.Mesh.Triangles.Count);
            result.ExpectedAddedTriangles = result.EngineBayTriangles + liveryTris + wheelCopies;
            result.GeometryTrace.Add($"stage scene: {scene.Geometries.Sum(g => g.Mesh.Triangles.Count)} triangles in {scene.Geometries.Count} atomic(s) " +
                $"(wheel mesh on {1 + extraWheelFrames.Count} wheel frame(s); geometries split at 65535 vertices)");

            // Opaque atomics first, translucent last (stable): matches SA's draw order expectations.
            var ordered = scene.Geometries.OrderBy(g => g.Mesh.Materials.Any(m => m.HasAlpha) ? 1 : 0).ToList();
            scene.Geometries.Clear();
            scene.Geometries.AddRange(ordered);
            scene.MatFxAtomics = true;

            // Convert Fragment LightAttributes to subtle 2DFX coronas (no permanent ground light shadows, which belong on headlights dummy)
            var srcLightAttrs = hiFrag?.LightAttributes?.data_items ?? mainFrag.LightAttributes?.data_items;
            result.SourceLightCount = srcLightAttrs?.Count(l => l != null) ?? 0;
            result.CoronasExpected = config.ExportVehicle2dfxLights && result.SourceLightCount > 0;
            if (config.ExportVehicle2dfxLights)
            {
                var lightAttrs = srcLightAttrs;
                if (lightAttrs != null)
                {
                    float minZ = overallBounds.Min.Z + Math.Min(0.25f, overallBounds.Size.Z * 0.15f);
                    foreach (var la in lightAttrs)
                    {
                        if (la == null) continue;
                        var pos = new Vector3(la.Position.X, la.Position.Y, la.Position.Z) * config.ScaleFactor;
                        if (la.BoneId != 0 && boneByTag.TryGetValue(la.BoneId, out int bIdx) && bIdx < boneWorldMatrices.Length)
                        {
                            pos = Vector3.Transform(pos, boneWorldMatrices[bIdx]);
                        }
                        if (pos.Z < minZ) continue;
                        scene.Lights2dfx.Add(new DffLight2dfx
                        {
                            Position = pos,
                            Color = new RgbaColor(la.ColorR, la.ColorG, la.ColorB, 255),
                            CoronaSize = Math.Max(0.18f, Math.Min(0.45f, la.CoronaSize > 0 ? la.CoronaSize * 0.6f : 0.30f)),
                            PointLightRange = 0f,
                            ShadowSize = 0f,
                            ShadowColorMultiplier = 0,
                            CoronaTexName = "coronastar",
                            ShadowTexName = string.Empty,
                            ShadowZDistance = 0,
                            CoronaFarClip = 90f
                        });
                    }
                }
            }

            PlaceLightDummiesOnLenses(scene, profile, boneByName, result);

            result.Scene = scene;
            result.DummyCount = scene.Frames.Count;
            result.Light2dfxCount = scene.Lights2dfx.Count;
            result.Logs.Add($"Vehicle mode: built {scene.Frames.Count} GTA SA frames/dummies, {result.PartMeshCount} geometry part(s), {result.Light2dfxCount} 2DFX light(s).");
            return result;
        }

        private static void ExtractDrawableIntoParts(
            DrawableBase drawable,
            Bone[] bones,
            Matrix4x4[] boneWorldMatrices,
            ConversionConfig config,
            Dictionary<string, PartMeshAccumulator> buckets,
            ExtractContext ctx,
            string label)
        {
            var models = LodSelection.Select(drawable, config.TargetLod, label, out string lodInfo);
            ctx.Result.GeometryTrace.Add("source " + lodInfo);
            if (models == null) return;
            int labelIdx = ctx.Label(label);
            int readTris = 0, readVerts = 0, skipIdx = 0, skipRange = 0;
            var shaders = drawable.ShaderGroup?.Shaders?.data_items;

            foreach (var model in models)
            {
                if (model?.Geometries == null) continue;
                int modelBoneIdx = model.BoneIndex;

                foreach (var geom in model.Geometries)
                {
                    if (geom?.VertexData == null || geom.IndexBuffer?.Indices == null) continue;
                    var vdata = geom.VertexData;
                    int vCount = vdata.VertexCount;
                    if (vCount == 0) continue;

                    var info = vdata.Info;
                    var posType = info.GetComponentType((int)VertexSemantics.Position);
                    if (posType == VertexComponentType.Nothing) continue;
                    var normType = info.GetComponentType((int)VertexSemantics.Normal);
                    var uvType = info.GetComponentType((int)VertexSemantics.TexCoord0);
                    var uv2Type = info.GetComponentType((int)VertexSemantics.TexCoord1);
                    var colType = info.GetComponentType((int)VertexSemantics.Colour0);
                    var blendIdxType = info.GetComponentType((int)VertexSemantics.BlendIndices);
                    var blendWgtType = info.GetComponentType((int)VertexSemantics.BlendWeights);

                    bool isSkinned = model.HasSkin != 0 && geom.BoneIds != null && geom.BoneIds.Length > 0 && blendIdxType != VertexComponentType.Nothing;

                    ShaderFX shader = geom.Shader;
                    if (shader == null && shaders != null && geom.ShaderID >= 0 && geom.ShaderID < shaders.Length)
                        shader = shaders[geom.ShaderID];

                    var verts = new MeshVertex[vCount];
                    var vertBoneIdx = new int[vCount];
                    // Livery (DiffuseSampler2) is mapped on the second UV set; read it only when the shader has one.
                    bool readUv2 = uv2Type != VertexComponentType.Nothing && shader != null && PickLiveryTexture(shader) != null;

                    bool hasModelBoneMatrix = !isSkinned && modelBoneIdx > 0 && modelBoneIdx < boneWorldMatrices.Length;
                    Matrix4x4 unskinnedMat = hasModelBoneMatrix ? boneWorldMatrices[modelBoneIdx] : Matrix4x4.Identity;

                    for (int v = 0; v < vCount; v++)
                    {
                        var rawPos = ReadVec3(vdata, v, (int)VertexSemantics.Position, posType) * config.ScaleFactor;
                        var pos = hasModelBoneMatrix ? Vector3.Transform(rawPos, unskinnedMat) : rawPos;

                        var rawNorm = normType != VertexComponentType.Nothing
                            ? SafeNormalize(ReadVec3(vdata, v, (int)VertexSemantics.Normal, normType))
                            : Vector3.UnitZ;
                        var norm = hasModelBoneMatrix
                            ? SafeNormalize(Vector3.TransformNormal(rawNorm, unskinnedMat))
                            : rawNorm;

                        var uv = uvType != VertexComponentType.Nothing
                            ? ReadVec2(vdata, v, (int)VertexSemantics.TexCoord0, uvType)
                            : Vector2.Zero;
                        var col = colType != VertexComponentType.Nothing
                            ? ReadColor(vdata, v, (int)VertexSemantics.Colour0, colType)
                            : RgbaColor.White;

                        var uv2 = readUv2 ? ReadVec2(vdata, v, (int)VertexSemantics.TexCoord1, uv2Type) : Vector2.Zero;
                        verts[v] = new MeshVertex { Position = pos, Normal = norm, Uv = uv, Uv2 = uv2, Color = col };

                        if (isSkinned)
                        {
                            int localBone = ResolveDominantBlendBoneIndex(vdata, v, blendIdxType, blendWgtType);
                            vertBoneIdx[v] = (localBone >= 0 && localBone < geom.BoneIds.Length) ? geom.BoneIds[localBone] : modelBoneIdx;
                        }
                        else
                        {
                            vertBoneIdx[v] = modelBoneIdx;
                        }
                    }

                    var indices = geom.IndexBuffer.Indices;
                    int triCount = indices.Length / 3;
                    readTris += triCount;
                    readVerts += vCount;
                    for (int t = 0; t < triCount; t++)
                    {
                        int i0 = indices[t * 3 + 0];
                        int i1 = indices[t * 3 + 1];
                        int i2 = indices[t * 3 + 2];
                        if (i0 >= vCount || i1 >= vCount || i2 >= vCount) { skipRange++; continue; }
                        if (i0 == i1 || i1 == i2 || i0 == i2) { skipIdx++; continue; }
                        ctx.Result.SourceTriangles.Add(new SourceTriangle(verts[i0].Position, verts[i1].Position, verts[i2].Position, labelIdx));

                        string p0 = ResolveSaPartForBone(bones, vertBoneIdx[i0], ctx.Profile);
                        string p1 = ResolveSaPartForBone(bones, vertBoneIdx[i1], ctx.Profile);
                        string p2 = ResolveSaPartForBone(bones, vertBoneIdx[i2], ctx.Profile);
                        string partName = SelectTrianglePartName(p0, p1, p2);

                        int repBone = p0 == partName ? vertBoneIdx[i0] : (p1 == partName ? vertBoneIdx[i1] : vertBoneIdx[i2]);
                        string boneName = (repBone >= 0 && repBone < bones.Length) ? bones[repBone]?.Name : null;

                        if (!buckets.TryGetValue(partName, out var acc))
                            buckets[partName] = acc = new PartMeshAccumulator(partName);

                        var baseMat = CreateVehicleMaterial(shader, geom.ShaderID, boneName, ctx);
                        acc.AddTriangleWithMaterial(verts[i0], verts[i1], verts[i2], baseMat, IsEmissiveLightShader(shader), ctx.Profile);
                    }
                }
            }
            ctx.Result.GeometryTrace.Add($"read {label}: {readTris} triangles, {readVerts} vertices; skipped {skipIdx} with a repeated index, {skipRange} with an index out of range");
        }

        private static int ResolveDominantBlendBoneIndex(VertexData vd, int v, VertexComponentType idxType, VertexComponentType wgtType)
        {
            var bi = (idxType == VertexComponentType.UByte4)
                ? vd.GetUByte4(v, (int)VertexSemantics.BlendIndices)
                : vd.GetColour(v, (int)VertexSemantics.BlendIndices);

            if (wgtType == VertexComponentType.Nothing)
                return bi.R;

            float w0, w1, w2, w3;
            switch (wgtType)
            {
                case VertexComponentType.Float4:
                    var fw = vd.GetVector4(v, (int)VertexSemantics.BlendWeights);
                    w0 = fw.X; w1 = fw.Y; w2 = fw.Z; w3 = fw.W;
                    break;
                case VertexComponentType.Half4:
                    var hw = vd.GetHalf4(v, (int)VertexSemantics.BlendWeights);
                    w0 = (float)hw.X; w1 = (float)hw.Y; w2 = (float)hw.Z; w3 = (float)hw.W;
                    break;
                case VertexComponentType.UByte4:
                case VertexComponentType.Colour:
                    var cw = wgtType == VertexComponentType.UByte4
                        ? vd.GetUByte4(v, (int)VertexSemantics.BlendWeights)
                        : vd.GetColour(v, (int)VertexSemantics.BlendWeights);
                    w0 = cw.R; w1 = cw.G; w2 = cw.B; w3 = cw.A;
                    break;
                default:
                    return bi.R;
            }

            int bestIdx = bi.R;
            float bestW = w0;
            if (w1 > bestW) { bestW = w1; bestIdx = bi.G; }
            if (w2 > bestW) { bestW = w2; bestIdx = bi.B; }
            if (w3 > bestW) { bestIdx = bi.A; }
            return bestIdx;
        }

        private static string SelectTrianglePartName(string p0, string p1, string p2)
        {
            if (p0 == p1 || p0 == p2)
            {
                if (p0 != "chassis") return p0;
            }
            if (p1 == p2 && p1 != "chassis") return p1;
            if (p0 != "chassis") return p0;
            if (p1 != "chassis") return p1;
            if (p2 != "chassis") return p2;
            return "chassis";
        }

        private static void ExtractPhysicsChildrenIntoParts(
            FragType frag,
            Bone[] bones,
            ConversionConfig config,
            Dictionary<string, PartMeshAccumulator> buckets,
            HashSet<string> extractedChildKeys,
            ExtractContext ctx,
            string fileLabel)
        {
            var children = frag.PhysicsLODGroup?.PhysicsLOD1?.Children?.data_items;
            if (children == null) return;
            int noDrawable = 0, toChassis = 0, duplicate = 0;

            var childBones = frag.Drawable?.Skeleton?.Bones?.Items ?? bones;
            var childBoneMatrices = ComputeBoneWorldMatrices(childBones, config.ScaleFactor);

            var tagToBoneIdx = new Dictionary<ushort, int>();
            for (int i = 0; i < childBones.Length; i++)
                if (childBones[i] != null && !tagToBoneIdx.ContainsKey(childBones[i].Tag))
                    tagToBoneIdx[childBones[i].Tag] = i;

            foreach (var child in children)
            {
                if (child?.Drawable1 == null) { noDrawable++; continue; }
                string boneName = child.GroupName;
                Matrix4x4 boneMat = Matrix4x4.Identity;
                string partName = "chassis";
                if (tagToBoneIdx.TryGetValue(child.BoneTag, out int bIdx))
                {
                    if (string.IsNullOrWhiteSpace(boneName)) boneName = childBones[bIdx]?.Name;
                    if (bIdx < childBoneMatrices.Length) boneMat = childBoneMatrices[bIdx];
                    partName = ResolveSaPartForBone(childBones, bIdx, ctx.Profile);
                }
                if (partName == "chassis")
                    partName = MapBoneToSaPartName(boneName, ctx.Profile);

                if (partName == "chassis")
                {
                    // A child that maps to the body is drawn by the main drawable (skinned to the same bone).
                    toChassis++;
                    if (child.Drawable1.DrawableModels?.High?.Length > 0)
                        ctx.Result.GeometryTrace.Add($"source {fileLabel} child '{boneName}': not used (maps to the body; its High models {LodSelection.Count(child.Drawable1.DrawableModels.High)} duplicate the main drawable)");
                    continue;
                }
                string childKey = $"{partName}|{child.BoneTag}|{(boneName ?? string.Empty).Trim()}";
                if (!extractedChildKeys.Add(childKey)) { duplicate++; continue; }

                string childLabel = $"{fileLabel} child '{boneName}' -> {partName}";
                var models = LodSelection.Select(child.Drawable1, config.TargetLod, childLabel, out string lodInfo);
                ctx.Result.GeometryTrace.Add("source " + lodInfo);
                if (models == null) continue;
                int labelIdx = ctx.Label(childLabel);
                var shaders = child.Drawable1.ShaderGroup?.Shaders?.data_items ?? frag.Drawable?.ShaderGroup?.Shaders?.data_items;

                var acc = buckets.TryGetValue(partName, out var existing) ? existing : new PartMeshAccumulator(partName);
                int addedTris = 0;
                foreach (var model in models)
                {
                    if (model?.Geometries == null) continue;
                    foreach (var geom in model.Geometries)
                    {
                        if (geom?.VertexData == null || geom.IndexBuffer?.Indices == null) continue;
                        var vd = geom.VertexData;
                        int vc = vd.VertexCount;
                        if (vc == 0) continue;
                        var info = vd.Info;
                        var posType = info.GetComponentType((int)VertexSemantics.Position);
                        if (posType == VertexComponentType.Nothing) continue;
                        var normType = info.GetComponentType((int)VertexSemantics.Normal);
                        var uvType = info.GetComponentType((int)VertexSemantics.TexCoord0);
                        var colType = info.GetComponentType((int)VertexSemantics.Colour0);

                        ShaderFX shader = geom.Shader;
                        if (shader == null && shaders != null && geom.ShaderID >= 0 && geom.ShaderID < shaders.Length)
                            shader = shaders[geom.ShaderID];

                        var verts = new MeshVertex[vc];
                        for (int v = 0; v < vc; v++)
                        {
                            var rawPos = ReadVec3(vd, v, (int)VertexSemantics.Position, posType) * config.ScaleFactor;
                            var rawNorm = normType != VertexComponentType.Nothing ? SafeNormalize(ReadVec3(vd, v, (int)VertexSemantics.Normal, normType)) : Vector3.UnitZ;
                            verts[v] = new MeshVertex
                            {
                                Position = Vector3.Transform(rawPos, boneMat),
                                Normal = SafeNormalize(Vector3.TransformNormal(rawNorm, boneMat)),
                                Uv = uvType != VertexComponentType.Nothing ? ReadVec2(vd, v, (int)VertexSemantics.TexCoord0, uvType) : Vector2.Zero,
                                Color = colType != VertexComponentType.Nothing ? ReadColor(vd, v, (int)VertexSemantics.Colour0, colType) : RgbaColor.White
                            };
                        }

                        var baseMat = CreateVehicleMaterial(shader, geom.ShaderID, boneName, ctx);
                        bool isLight = IsEmissiveLightShader(shader);
                        var indices = geom.IndexBuffer.Indices;
                        for (int t = 0; t < indices.Length / 3; t++)
                        {
                            int a = indices[t * 3 + 0], b = indices[t * 3 + 1], c = indices[t * 3 + 2];
                            if (a < vc && b < vc && c < vc && a != b && b != c && a != c)
                            {
                                ctx.Result.SourceTriangles.Add(new SourceTriangle(verts[a].Position, verts[b].Position, verts[c].Position, labelIdx));
                                acc.AddTriangleWithMaterial(verts[a], verts[b], verts[c], baseMat, isLight, ctx.Profile);
                                addedTris++;
                            }
                        }
                    }
                }
                ctx.Result.GeometryTrace.Add($"read {childLabel}: {addedTris} triangles");
                if (addedTris > 0)
                    buckets[partName] = acc;
            }
            ctx.Result.GeometryTrace.Add($"source {fileLabel}: {children.Length} physics children; {noDrawable} without a drawable, {toChassis} map to the body, {duplicate} already supplied by the _hi file");
        }

        private static int RegisterWheelDummy(
            DffScene scene,
            int parentIdx,
            string dummyName,
            string[] gtaVBoneAliases,
            Dictionary<string, int> boneByName,
            Vector3[] boneWorldPositions,
            BoundingBox3 bounds,
            float fallbackSideSign,
            float fallbackFrontSign)
        {
            Vector3 pos = Vector3.Zero;
            bool found = false;
            foreach (var alias in gtaVBoneAliases)
            {
                if (TryGetBonePos(boneByName, boneWorldPositions, alias, out pos))
                {
                    found = true;
                    break;
                }
            }
            if (!found)
            {
                var c = bounds.Center;
                var s = bounds.Size;
                pos = new Vector3(
                    c.X + fallbackSideSign * s.X * 0.42f,
                    c.Y + fallbackFrontSign * s.Y * 0.32f,
                    bounds.Min.Z + Math.Min(0.45f, s.Z * 0.25f));
            }
            return AddFrame(scene, dummyName, parentIdx, pos);
        }

        private static void AddLightAndUtilityDummies(
            DffScene scene,
            int chassisDummyIdx,
            Dictionary<string, int> boneByName,
            Vector3[] boneWorldPositions,
            BoundingBox3 bounds,
            LightAttributes[] lights,
            float scale)
        {
            var c = bounds.Center;
            var s = bounds.Size;

            bool TryResolveAny(string[] boneCandidates, out Vector3 found)
            {
                foreach (var bn in boneCandidates)
                    if (TryGetBonePos(boneByName, boneWorldPositions, bn, out found))
                        return true;
                found = Vector3.Zero;
                return false;
            }

            Vector3 ResolvePos(string[] boneCandidates, Vector3 fallback) =>
                TryResolveAny(boneCandidates, out var p) ? p : fallback;

            Vector3 hlLeft = ResolvePos(new[] { "headlight_l", "headlight_lf" }, new Vector3(c.X - s.X * 0.35f, bounds.Max.Y - 0.1f, c.Z));
            Vector3 hlRight = ResolvePos(new[] { "headlight_r", "headlight_rf" }, new Vector3(c.X + s.X * 0.35f, bounds.Max.Y - 0.1f, c.Z));
            Vector3 tlLeft = ResolvePos(new[] { "taillight_l", "brakelight_l" }, new Vector3(c.X - s.X * 0.35f, bounds.Min.Y + 0.1f, c.Z));
            Vector3 tlRight = ResolvePos(new[] { "taillight_r", "brakelight_r" }, new Vector3(c.X + s.X * 0.35f, bounds.Min.Y + 0.1f, c.Z));

            // SA mirrors the main light dummies across X, so one +X position per pair (headlights2/taillights2 are a
            // SECONDARY light pair in SA, not the other side; writing them duplicated every corona).
            Vector3 PositiveX(Vector3 a, Vector3 b) => new Vector3((Math.Abs(a.X) + Math.Abs(b.X)) * 0.5f, (a.Y + b.Y) * 0.5f, (a.Z + b.Z) * 0.5f);
            AddFrame(scene, "headlights", chassisDummyIdx, PositiveX(hlLeft, hlRight));
            AddFrame(scene, "taillights", chassisDummyIdx, PositiveX(tlLeft, tlRight));

            Vector3 exhaustPos = ResolvePos(new[] { "exhaust", "exhaust_1" }, new Vector3(c.X - s.X * 0.25f, bounds.Min.Y + 0.05f, bounds.Min.Z + 0.25f));
            AddFrame(scene, "exhaust", chassisDummyIdx, exhaustPos);
            if (TryGetBonePos(boneByName, boneWorldPositions, "exhaust_2", out var ex2))
                AddFrame(scene, "exhaust2", chassisDummyIdx, ex2);

            // GTA SA ped_frontseat: stores the RIGHT-HAND (+X) passenger coordinate; GTA SA automatically mirrors -X for the driver!
            // (For RHD cars where steeringwheel.X > +0.10, negate X so driver ends up on +X).
            float wheelZ = TryResolveAny(new[] { "wheel_lf", "wheel_rf" }, out var wl) ? wl.Z : (bounds.Min.Z + Math.Min(0.40f, s.Z * 0.22f));
            float minSeatZ = wheelZ + 0.08f;
            float maxSeatZ = bounds.Max.Z - 0.72f;
            if (maxSeatZ < minSeatZ) maxSeatZ = minSeatZ + 0.25f;

            bool hasSteer = TryResolveAny(new[] { "steeringwheel", "steering" }, out var steerPos);
            bool isRhd = hasSteer && steerPos.X > 0.12f;
            bool hasDriverBone = TryResolveAny(new[] { "seat_dside_f", "seat_front_l", "driver_seat" }, out var driverSeatBone);
            bool hasPassBone = TryResolveAny(new[] { "seat_pside_f", "seat_front_r" }, out var passSeatBone);

            Vector3 frontSeat;
            float seatAbsX = Math.Max(0.36f, s.X * 0.20f);
            if (hasPassBone && passSeatBone.LengthSquared() > 1e-4f)
                seatAbsX = Math.Max(0.32f, Math.Abs(passSeatBone.X));
            else if (hasDriverBone && driverSeatBone.LengthSquared() > 1e-4f)
                seatAbsX = Math.Max(0.32f, Math.Abs(driverSeatBone.X));
            else if (hasSteer)
                seatAbsX = Math.Max(0.32f, Math.Abs(steerPos.X));

            float seatY = c.Y + s.Y * 0.02f;
            float seatZ = minSeatZ + 0.14f;
            if (hasDriverBone && driverSeatBone.LengthSquared() > 1e-4f)
            {
                seatY = driverSeatBone.Y;
                seatZ = driverSeatBone.Z;
            }
            else if (hasSteer)
            {
                seatY = steerPos.Y - 0.38f;
                seatZ = Math.Max(minSeatZ, steerPos.Z - 0.34f);
            }

            if (hasSteer)
                seatY = Math.Max(steerPos.Y - 0.65f, Math.Min(steerPos.Y - 0.28f, seatY));
            seatZ = Math.Max(minSeatZ, Math.Min(maxSeatZ, seatZ));

            frontSeat = new Vector3(isRhd ? -seatAbsX : seatAbsX, seatY, seatZ);
            AddFrame(scene, "ped_frontseat", chassisDummyIdx, frontSeat);

            if (TryResolveAny(new[] { "seat_dside_r", "seat_pside_r", "seat_rear_l", "seat_rear_r" }, out var backSeat))
            {
                float bx = Math.Abs(backSeat.X) >= 0.15f ? Math.Abs(backSeat.X) : seatAbsX;
                backSeat.X = isRhd ? -bx : bx;
                backSeat.Z = Math.Max(minSeatZ, Math.Min(maxSeatZ, backSeat.Z));
                if (backSeat.Y > frontSeat.Y - 0.45f) backSeat.Y = frontSeat.Y - 0.78f;
                AddFrame(scene, "ped_backseat", chassisDummyIdx, backSeat);
            }

            Vector3 enginePos = ResolvePos(new[] { "engine" }, new Vector3(c.X, c.Y + s.Y * 0.3f, c.Z));
            AddFrame(scene, "engine", chassisDummyIdx, enginePos);
        }

        private sealed class ExtractContext
        {
            public VehicleProfile Profile { get; }
            public ConversionConfig Config { get; }
            /// <summary>Textures that are mostly transparent (cut-out stickers): their materials go to the translucent atomic.</summary>
            public ISet<string> CutoutTextures { get; set; }
            private readonly VehicleConversionResult _result;
            public ExtractContext(VehicleProfile profile, VehicleConversionResult result, ConversionConfig config = null)
            {
                Profile = profile;
                _result = result;
                Config = config;
            }
            public VehicleConversionResult Result => _result;

            public int Label(string label)
            {
                _result.SourceLabels.Add(label);
                return _result.SourceLabels.Count - 1;
            }

            public void RecordShaderRole(string shaderName, string fileName, VehicleMaterialRole role, VehicleProfile profile)
            {
                string key = string.IsNullOrEmpty(shaderName) ? fileName : shaderName;
                if (string.IsNullOrEmpty(key)) return;
                bool matched = profile.ShaderRoles != null && profile.ShaderRoles.Any(r =>
                    !string.IsNullOrEmpty(r?.Match) && $"{shaderName} {fileName}".ToLowerInvariant().Contains(r.Match.ToLowerInvariant()));
                lock (_result.ShaderRoles)
                    _result.ShaderRoles[key] = matched ? role.ToString() : "?" + role;
            }
        }

        /// <summary>Splits a part into an opaque mesh and a translucent mesh (materials with HasAlpha).</summary>
        internal static IEnumerable<MeshData> SplitOpaqueAndTranslucent(MeshData mesh)
        {
            bool anyAlpha = mesh.Materials.Any(m => m.HasAlpha);
            bool anyOpaque = mesh.Materials.Any(m => !m.HasAlpha);
            if (!anyAlpha || !anyOpaque)
            {
                yield return mesh;
                yield break;
            }
            foreach (bool alphaLayer in new[] { false, true })
            {
                var layer = new MeshData
                {
                    Name = mesh.Name + (alphaLayer ? "_alpha" : string.Empty),
                    HasNormals = mesh.HasNormals,
                    HasTexCoords = mesh.HasTexCoords,
                    HasVertexColors = mesh.HasVertexColors,
                    HasNightVertexColors = mesh.HasNightVertexColors,
                    OriginalTriangleCount = mesh.OriginalTriangleCount
                };
                var matRemap = new Dictionary<int, int>();
                var vertRemap = new Dictionary<int, int>();
                int Vert(int i)
                {
                    if (!vertRemap.TryGetValue(i, out int n))
                    {
                        n = layer.Vertices.Count;
                        layer.Vertices.Add(mesh.Vertices[i]);
                        vertRemap[i] = n;
                    }
                    return n;
                }
                foreach (var t in mesh.Triangles)
                {
                    var m = mesh.Materials[t.MaterialIndex];
                    if (m.HasAlpha != alphaLayer) continue;
                    if (!matRemap.TryGetValue(t.MaterialIndex, out int mi))
                    {
                        mi = layer.Materials.Count;
                        layer.Materials.Add(m);
                        matRemap[t.MaterialIndex] = mi;
                    }
                    layer.Triangles.Add(new MeshTriangle(Vert(t.A), Vert(t.B), Vert(t.C), mi));
                }
                if (layer.Triangles.Count == 0) continue;
                layer.SourceBounds = BoundingBox3.FromVertices(layer.Vertices);
                yield return layer;
            }
        }

        /// <summary>Records the wheel mesh size (local to its dummy): diameter from the Y/Z extent, width from X.</summary>
        internal static void MeasureWheel(MeshData wheel, VehicleConversionResult result)
        {
            if (wheel.Vertices.Count == 0) return;
            var bb = BoundingBox3.FromVertices(wheel.Vertices);
            result.WheelDiameter = Math.Max(bb.Size.Y, bb.Size.Z);
            result.WheelWidth = bb.Size.X;
            // Centre in the rolling plane (Y/Z). X may legitimately be offset (rim dish).
            result.WheelCenterOffset = new Vector2(bb.Center.Y, bb.Center.Z).Length();
            if (result.WheelCenterOffset > 0.01f)
                result.Warnings.Add($"Wheel mesh centre is {result.WheelCenterOffset * 100f:F1} cm from its dummy in the rolling plane; the wheel will wobble when it spins.");
        }

        internal static int AddFrame(DffScene scene, string name, int parentIndex, Vector3 pos, Matrix4x4 rotation)
        {
            int idx = scene.Frames.Count;
            scene.Frames.Add(new DffFrameNode
            {
                Name = name,
                ParentIndex = parentIndex,
                Position = pos,
                Rotation = rotation
            });
            return idx;
        }

        /// <summary>World matrices of the scene frames (local = rotation then translation, times the parent's).</summary>
        internal static Matrix4x4[] FrameWorld(DffScene scene)
        {
            var w = new Matrix4x4[scene.Frames.Count];
            for (int i = 0; i < w.Length; i++)
            {
                var f = scene.Frames[i];
                var local = f.Rotation * Matrix4x4.CreateTranslation(f.Position);
                w[i] = f.ParentIndex >= 0 && f.ParentIndex < i ? local * w[f.ParentIndex] : local;
            }
            return w;
        }

        /// <summary>Area-weighted centre of the triangles whose material carries the marker colour (vehicle space, no _dam).</summary>
        internal static bool LensCentre(DffScene scene, Matrix4x4[] world, RgbaSetting marker, out Vector3 centre, out int triangles)
        {
            centre = Vector3.Zero; triangles = 0;
            if (marker == null) return false;
            double area = 0; var sum = Vector3.Zero;
            foreach (var g in scene.Geometries)
            {
                string fn = g.FrameIndex >= 0 && g.FrameIndex < scene.Frames.Count ? scene.Frames[g.FrameIndex].Name ?? "" : "";
                if (fn.EndsWith("_dam", StringComparison.OrdinalIgnoreCase)) continue;
                var m = g.Mesh;
                foreach (var t in m.Triangles)
                {
                    var c = m.Materials[t.MaterialIndex].DiffuseColor;
                    if (c.R != marker.R || c.G != marker.G || c.B != marker.B) continue;
                    var a = Vector3.Transform(m.Vertices[t.A].Position, world[g.FrameIndex]);
                    var b = Vector3.Transform(m.Vertices[t.B].Position, world[g.FrameIndex]);
                    var d = Vector3.Transform(m.Vertices[t.C].Position, world[g.FrameIndex]);
                    float ar = Vector3.Cross(b - a, d - a).Length() * 0.5f;
                    sum += (a + b + d) / 3f * ar; area += ar; triangles++;
                }
            }
            if (area <= 0) return false;
            centre = sum / (float)area;
            return true;
        }

        /// <summary>
        /// Part 12: SA draws a vehicle's head and tail light coronas (and the headlight beam) at the "headlights" and
        /// "taillights" dummies, mirrored across X, and switches the lens materials by their marker colours. Without light
        /// bones the dummies stood at a guess from the bounds; they now go to the centre of the lens geometry itself.
        /// Brake, reverse and indicator lenses have no marker of their own in SA: they carry the tail (rear) or head
        /// (front) light marker of their side, so they light with those.
        /// </summary>
        internal static void PlaceLightDummiesOnLenses(DffScene scene, VehicleProfile profile, Dictionary<string, int> boneByName, VehicleConversionResult result)
        {
            var world = FrameWorld(scene);
            bool HasBone(params string[] n) => n.Any(x => boneByName != null && boneByName.ContainsKey(x));
            void Place(string dummy, RgbaSetting left, RgbaSetting right, bool bone)
            {
                int idx = scene.Frames.FindIndex(f => string.Equals(f.Name, dummy, StringComparison.OrdinalIgnoreCase));
                bool hasL = LensCentre(scene, world, left, out var cl, out int nl);
                bool hasR = LensCentre(scene, world, right, out var cr, out int nr);
                if (idx < 0) return;
                var at = Vector3.Transform(Vector3.Zero, world[idx]);
                if (bone) { result.LightDummySources[dummy] = "bone"; return; }
                if (!hasL && !hasR) { result.LightDummySources[dummy] = "bounds guess (no lens geometry)"; return; }
                // one +X position for the pair (SA mirrors it)
                Vector3 p = hasL && hasR ? new Vector3((Math.Abs(cl.X) + Math.Abs(cr.X)) * 0.5f, (cl.Y + cr.Y) * 0.5f, (cl.Z + cr.Z) * 0.5f)
                          : hasR ? new Vector3(Math.Abs(cr.X), cr.Y, cr.Z) : new Vector3(Math.Abs(cl.X), cl.Y, cl.Z);
                int parent = scene.Frames[idx].ParentIndex;
                Matrix4x4.Invert(parent >= 0 ? world[parent] : Matrix4x4.Identity, out var inv);
                scene.Frames[idx].Position = Vector3.Transform(p, inv);
                result.LightDummySources[dummy] = $"lens centre ({nl + nr} triangles)";
                result.Logs.Add(string.Format(CultureInfo.InvariantCulture, "Lights: '{0}' dummy moved from the bounds guess ({1:0.##},{2:0.##},{3:0.##}) to the lens centre ({4:0.##},{5:0.##},{6:0.##}).",
                    dummy, at.X, at.Y, at.Z, p.X, p.Y, p.Z));
            }
            Place("headlights", profile.HeadlightLeft, profile.HeadlightRight, HasBone("headlight_l", "headlight_lf", "headlight_r", "headlight_rf"));
            Place("taillights", profile.TaillightLeft, profile.TaillightRight, HasBone("taillight_l", "brakelight_l", "taillight_r", "brakelight_r"));

            // what the lens materials were in GTA V (by name), and the SA light they now switch with
            var kinds = new SortedDictionary<string, int>(StringComparer.Ordinal);
            foreach (var m in result.AllMaterials.Where(m => m.Role == nameof(VehicleMaterialRole.Lights)))
            {
                string n = ((m.Name ?? "") + " " + (m.DiffuseTextureName ?? "")).ToLowerInvariant();
                string k = n.Contains("brake") ? "brake" : n.Contains("revers") ? "reverse" : n.Contains("indicat") || n.Contains("turn") || n.Contains("blinker") ? "indicator"
                         : n.Contains("tail") ? "tail" : n.Contains("head") ? "head" : "lens";
                kinds[k] = kinds.TryGetValue(k, out int c) ? c + 1 : 1;
            }
            if (kinds.Count > 0)
                result.Logs.Add("Lights: lens materials by name: " + string.Join(", ", kinds.Select(kv => $"{kv.Key} {kv.Value}")) +
                                "; each carries the SA head (front half) or tail (rear half) marker of its side - SA has no separate brake, reverse or indicator lights (brake brightens the tail lights).");
        }

        internal static int AddFrame(DffScene scene, string name, int parentIndex, Vector3 pos)
        {
            int idx = scene.Frames.Count;
            scene.Frames.Add(new DffFrameNode
            {
                Name = name,
                ParentIndex = parentIndex,
                Position = pos,
                Rotation = Matrix4x4.Identity
            });
            return idx;
        }

        /// <summary>
        /// Moves bonnet / boot / bumper pieces out of the body when the source had no bone for them (many GTA V mods
        /// skin those panels to the chassis). Only whole connected pieces move, so no faces are cut.
        /// </summary>
        private static void SplitBodyPanels(PartMeshAccumulator body, Dictionary<string, PartMeshAccumulator> partBuckets,
            Dictionary<string, string> partSources, Dictionary<string, int> boneByName, Vector3[] boneWorldPositions,
            VehicleProfile profile, VehicleConversionResult result)
        {
            var bodyBounds = BoundingBox3.FromVertices(body.Vertices);
            float Y(string[] names, float fallback)
            {
                foreach (var n in names) if (TryGetBonePos(boneByName, boneWorldPositions, n, out var p)) return p.Y;
                return fallback;
            }
            var layout = new VehicleDamage.BodyLayout
            {
                Bounds = bodyBounds,
                FrontAxleY = Y(new[] { "wheel_lf", "wheel_rf" }, bodyBounds.Min.Y + bodyBounds.Size.Y * 0.8f),
                RearAxleY = Y(new[] { "wheel_lr", "wheel_rr", "wheel_lb", "wheel_rb" }, bodyBounds.Min.Y + bodyBounds.Size.Y * 0.2f),
            };
            float wheelZ = bodyBounds.Min.Z + 0.35f, wheelR = 0.35f;
            if (partBuckets.TryGetValue("wheel", out var wheel) && wheel.Vertices.Count > 0)
            {
                var wb = BoundingBox3.FromVertices(wheel.Vertices);
                wheelZ = wb.Center.Z; wheelR = wb.Size.Z * 0.5f;
            }
            if (TryGetBonePos(boneByName, boneWorldPositions, "wheel_lf", out var wl)) wheelZ = wl.Z;
            layout.WheelCenterZ = wheelZ;
            layout.WheelRadius = wheelR;
            if (TryGetBonePos(boneByName, boneWorldPositions, "windscreen", out var ws) || TryGetBonePos(boneByName, boneWorldPositions, "windscreen_f", out ws))
                layout.WindscreenY = ws.Y;

            var pieces = VehicleDamage.FindPieces(body);
            var taken = new HashSet<VehicleDamage.Piece>();
            foreach (var part in new[] { "bonnet_ok", "bump_front_ok", "bump_rear_ok", "boot_ok" })
            {
                if (partBuckets.ContainsKey(part)) continue;
                var sel = VehicleDamage.SelectPanel(part, pieces, layout, taken);
                if (sel == null) continue;
                foreach (var p in sel) taken.Add(p);
                var acc = VehicleDamage.MovePieces(body, sel, part);
                // MovePieces rebuilt the body's triangle list: recompute the remaining pieces' triangle indices.
                pieces = VehicleDamage.FindPieces(body);
                taken.Clear();
                partBuckets[part] = acc;
                partSources[part] = "split";
                result.Logs.Add($"Damage: '{part}' split from the body ({sel.Count} piece(s), {acc.Triangles.Count} triangles); the source has no bone for it.");
                if (part == "bonnet_ok" && profile.Damage.FillEngineBay)
                {
                    int n = VehicleDamage.AddEngineBayPanel(body, acc, profile.Damage.EngineBayDepth);
                    result.EngineBayTriangles = n;
                    if (n > 0) result.Logs.Add($"Damage: engine-bay panel of {n} triangles added {profile.Damage.EngineBayDepth:F2} m under the bonnet.");
                    pieces = VehicleDamage.FindPieces(body);
                }
            }
        }

        private static Matrix4x4[] ComputeBoneWorldMatrices(Bone[] bones, float scale)
        {
            var world = new Matrix4x4[bones.Length];
            var computed = new bool[bones.Length];

            Matrix4x4 GetWorld(int idx)
            {
                if (idx < 0 || idx >= bones.Length || bones[idx] == null)
                    return Matrix4x4.Identity;
                if (computed[idx])
                    return world[idx];

                var b = bones[idx];
                var q = new Quaternion(b.Rotation.X, b.Rotation.Y, b.Rotation.Z, b.Rotation.W);
                if (q.LengthSquared() < 1e-6f) q = Quaternion.Identity;
                else q = Quaternion.Normalize(q);

                var sc = new Vector3(
                    Math.Abs(b.Scale.X) > 1e-5f ? b.Scale.X : 1f,
                    Math.Abs(b.Scale.Y) > 1e-5f ? b.Scale.Y : 1f,
                    Math.Abs(b.Scale.Z) > 1e-5f ? b.Scale.Z : 1f);
                var local = Matrix4x4.CreateScale(sc) *
                            Matrix4x4.CreateFromQuaternion(q) *
                            Matrix4x4.CreateTranslation(b.Translation.X * scale, b.Translation.Y * scale, b.Translation.Z * scale);

                int p = b.ParentIndex;
                world[idx] = (p >= 0 && p < bones.Length && p != idx) ? local * GetWorld(p) : local;
                computed[idx] = true;
                return world[idx];
            }

            for (int i = 0; i < bones.Length; i++)
                GetWorld(i);
            return world;
        }

        private static Vector3[] ExtractTranslationPositions(Matrix4x4[] matrices)
        {
            var positions = new Vector3[matrices.Length];
            for (int i = 0; i < matrices.Length; i++)
                positions[i] = new Vector3(matrices[i].M41, matrices[i].M42, matrices[i].M43);
            return positions;
        }

        private static bool TryGetBonePos(Dictionary<string, int> boneByName, Vector3[] worldPositions, string name, out Vector3 pos)
        {
            if (boneByName.TryGetValue(name, out int idx) && idx >= 0 && idx < worldPositions.Length)
            {
                pos = worldPositions[idx];
                return true;
            }
            pos = Vector3.Zero;
            return false;
        }

        private static string ResolveSaPartForBone(Bone[] bones, int boneIdx, VehicleProfile profile)
        {
            if (bones == null || boneIdx < 0 || boneIdx >= bones.Length)
                return "chassis";

            int cur = boneIdx;
            int guard = 0;
            while (cur >= 0 && cur < bones.Length && bones[cur] != null && guard++ < 16)
            {
                string mapped = MapBoneToSaPartName(bones[cur].Name, profile);
                if (mapped != "chassis")
                    return mapped;
                int parent = bones[cur].ParentIndex;
                if (parent == cur) break;
                cur = parent;
            }
            return "chassis";
        }

        private static string MapBoneToSaPartName(string gtaVBoneName, VehicleProfile profile)
        {
            if (string.IsNullOrWhiteSpace(gtaVBoneName)) return "chassis";
            if (WheelBoneToSaPart.TryGetValue(gtaVBoneName.Trim(), out var wheel))
                return wheel.PartName;
            if (profile.TryMapBone(gtaVBoneName, out _, out string part))
                return part;
            return "chassis";
        }

        private static bool IsEmissiveLightShader(ShaderFX shader)
        {
            if (shader == null) return false;
            string s = $"{shader.Name.ToCleanString()} {shader.FileName.ToCleanString()}".ToLowerInvariant();
            return s.Contains("lightsemissive") || s.Contains("vehicle_lights");
        }

        /// <summary>
        /// Builds the SA material for a GTA V vehicle shader: diffuse texture only (never normal/spec/dirt maps),
        /// role from the profile, SA marker colour for paint layers, glass alpha, and the SA material plugins
        /// (Reflection / Specular / MatFX env map) the role asks for.
        /// </summary>
        private static MeshMaterial CreateVehicleMaterial(ShaderFX shader, int shaderId, string boneName, ExtractContext ctx)
        {
            var profile = ctx.Profile;
            var mat = new MeshMaterial { Name = $"mat_{shaderId}", DiffuseColor = RgbaColor.White };
            string sName = shader?.Name.ToCleanString() ?? string.Empty;
            string fName = shader?.FileName.ToCleanString() ?? string.Empty;
            var role = shader == null ? VehicleMaterialRole.Default : profile.ClassifyShader(sName, fName);

            if (shader != null)
            {
                mat.SourceShaderName = string.IsNullOrEmpty(fName) ? sName : fName;
                mat.Name = !string.IsNullOrEmpty(sName) ? sName : $"mat_{shaderId}";
                mat.DiffuseTextureName = PickDiffuseTexture(shader);
                mat.LiveryTextureName = PickLiveryTexture(shader);
                ctx.RecordShaderRole(sName, fName, role, profile);
            }

            var rs = profile.GetRole(role);
            mat.Role = role.ToString();
            if (rs.MarkerColor != null)
            {
                mat.DiffuseColor = rs.MarkerColor.ToColor();
                if (rs.ClearGenericTexture && (IsGenericVehiclePaintTex(mat.DiffuseTextureName) || IsUtilityVehicleTexture(mat.DiffuseTextureName)))
                    mat.DiffuseTextureName = null;
            }

            if (role == VehicleMaterialRole.Glass)
            {
                // Final alpha is decided once the texture is known (texture alpha wins; see SingleAssetConverter).
                mat.HasAlpha = true;
                mat.DiffuseColor = new RgbaColor(255, 255, 255, rs.Alpha);
            }
            else if (rs.Alpha < 255)
            {
                mat.HasAlpha = true;
                var c = mat.DiffuseColor;
                mat.DiffuseColor = new RgbaColor(c.R, c.G, c.B, rs.Alpha);
            }
            else if (shader != null && (shader.RenderBucket != 0 || role == VehicleMaterialRole.Decal))
            {
                // Alpha-tested/blended GTA V buckets (decals, lenses): keep them in the translucent atomic.
                mat.HasAlpha = true;
            }

            if (!mat.HasAlpha && mat.DiffuseTextureName != null && ctx.CutoutTextures != null && ctx.CutoutTextures.Contains(mat.DiffuseTextureName.Trim()))
                mat.HasAlpha = true; // cut-out sticker on an opaque GTA V shader: keep its alpha, draw it after the body

            mat.Effects = BuildEffects(role, rs, profile, ctx.Config);
            return mat;
        }

        internal static SaMaterialEffects BuildEffects(RoleSettings rs, VehicleProfile profile)
            => BuildEffects(VehicleMaterialRole.Default, rs, profile, null);

        internal static SaMaterialEffects BuildEffects(VehicleMaterialRole role, RoleSettings rs, VehicleProfile profile, ConversionConfig config)
        {
            float? refl = rs.Reflection;
            float? spec = rs.Specular;
            float? env = rs.EnvMap;

            if (config != null)
            {
                bool isPaint = role == VehicleMaterialRole.Paint1 || role == VehicleMaterialRole.Paint2 ||
                               role == VehicleMaterialRole.Paint3 || role == VehicleMaterialRole.Paint4;
                bool isMatteRole = role == VehicleMaterialRole.Tire || role == VehicleMaterialRole.Interior ||
                                   role == VehicleMaterialRole.Dash || role == VehicleMaterialRole.Plate;

                (float paintRefl, float paintSpec, float paintEnv, float chromeRefl, float glassRefl) = config.VehicleGloss switch
                {
                    VehicleGlossPreset.Matte => (0.0f, 0.04f, 0.0f, 0.15f, 0.04f),
                    VehicleGlossPreset.Satin => (0.045f, 0.12f, 0.45f, 0.32f, 0.06f),
                    VehicleGlossPreset.Glossy => (0.18f, 0.45f, 1.0f, 0.60f, 0.14f),
                    VehicleGlossPreset.Showroom => (0.30f, 0.75f, 1.0f, 0.75f, 0.20f),
                    _ => (-1f, -1f, -1f, -1f, -1f)
                };

                if (paintRefl >= 0f)
                {
                    if (isPaint)
                    {
                        refl = paintRefl;
                        spec = paintSpec;
                        env = paintEnv > 0f ? paintEnv : (float?)null;
                    }
                    else if (role == VehicleMaterialRole.Decal)
                    {
                        refl = paintRefl * 0.40f;
                        spec = Math.Min(paintSpec * 0.5f, 0.30f);
                        env = paintEnv > 0f ? paintEnv * 0.45f : (float?)null;
                    }
                    else if (role == VehicleMaterialRole.Chrome)
                    {
                        refl = chromeRefl;
                        spec = Math.Max(spec ?? 0.2f, paintSpec * 0.7f);
                        env = chromeRefl > 0.01f ? 1.0f : (float?)null;
                    }
                    else if (role == VehicleMaterialRole.Glass)
                    {
                        refl = glassRefl;
                    }
                }

                if (config.VehicleReflectionIntensity.HasValue)
                {
                    float v = Math.Clamp(config.VehicleReflectionIntensity.Value, 0f, 1f);
                    if (isPaint) refl = v;
                    else if (role == VehicleMaterialRole.Decal) refl = v * 0.40f;
                    else if (role == VehicleMaterialRole.Chrome && !config.VehicleChromeReflection.HasValue) refl = Math.Clamp(v * 2.2f, 0f, 1f);
                    else if (role == VehicleMaterialRole.Default && rs.Reflection.HasValue && rs.Reflection.Value > 0f) refl = Math.Min(v * 0.35f, 0.12f);
                }
                if (config.VehicleChromeReflection.HasValue && role == VehicleMaterialRole.Chrome)
                    refl = Math.Clamp(config.VehicleChromeReflection.Value, 0f, 1f);
                if (config.VehicleGlassReflection.HasValue && role == VehicleMaterialRole.Glass)
                    refl = Math.Clamp(config.VehicleGlassReflection.Value, 0f, 0.5f);
                if (config.VehicleSpecularIntensity.HasValue)
                {
                    float sp = Math.Clamp(config.VehicleSpecularIntensity.Value, 0f, 1.5f);
                    if (isPaint || role == VehicleMaterialRole.Chrome || role == VehicleMaterialRole.Glass)
                        spec = sp;
                    else if (role == VehicleMaterialRole.Decal)
                        spec = Math.Min(sp * 0.5f, 0.30f);
                    else if (role == VehicleMaterialRole.Default)
                        spec = Math.Min(sp * 0.25f, 0.15f);
                    else if (isMatteRole)
                        spec = Math.Min(sp * 0.15f, 0.12f);
                }
                if (config.VehicleEnvMapIntensity.HasValue)
                {
                    float ev = Math.Clamp(config.VehicleEnvMapIntensity.Value, 0f, 2f);
                    if (isPaint || role == VehicleMaterialRole.Chrome || role == VehicleMaterialRole.Glass)
                        env = ev > 0.005f ? ev : (float?)null;
                    else if (role == VehicleMaterialRole.Decal)
                        env = ev > 0.01f ? ev * 0.45f : (float?)null;
                }
                if (isMatteRole)
                {
                    refl = 0f;
                    env = null;
                }
                if (role == VehicleMaterialRole.Lights && refl.HasValue)
                    refl = Math.Min(refl.Value, profile.MaxLensReflection);
            }

            if (!refl.HasValue) refl = 0f;

            return new SaMaterialEffects
            {
                Ambient = profile.SurfaceAmbient,
                Specular = profile.SurfaceSpecular,
                Diffuse = profile.SurfaceDiffuse,
                ReflectionIntensity = refl,
                SpecularLevel = spec,
                SpecularTexture = profile.SpecularTexture,
                EnvMapCoefficient = env,
                EnvMapTexture = env.HasValue ? profile.EnvMapTexture : null
            };
        }

        /// <summary>Only the diffuse sampler is used for the SA diffuse slot; utility textures never win.</summary>
        private static string PickDiffuseTexture(ShaderFX shader)
        {
            var pblock = shader.ParametersList;
            if (pblock?.Parameters == null || pblock.Hashes == null) return null;
            string fallbackTex = null;
            for (int i = 0; i < pblock.Parameters.Length && i < pblock.Hashes.Length; i++)
            {
                if (pblock.Parameters[i].DataType != 0 || !(pblock.Parameters[i].Data is TextureBase tb) || string.IsNullOrWhiteSpace(tb.Name))
                    continue;
                string h = pblock.Hashes[i].ToString().ToLowerInvariant();
                string tName = tb.Name.Trim();
                bool isUtilityTex = IsUtilityVehicleTexture(tName);
                if (h == "diffusesampler2") continue; // livery: its own decal layer on UV2 (PickLiveryTexture)
                if (h == "diffusesampler" || h.Contains("diffuse") || h.Contains("albedo") || h.Contains("platebg"))
                {
                    if (!isUtilityTex) return tName;
                }
                else if (fallbackTex == null && !isUtilityTex &&
                         !h.Contains("bump") && !h.Contains("normal") && !h.Contains("spec") &&
                         !h.Contains("dirt") && !h.Contains("detail") && !h.Contains("env") && !h.Contains("mask") &&
                         !h.Contains("font") && !h.Contains("damage") && !h.Contains("tint"))
                {
                    fallbackTex = tName;
                }
            }
            return fallbackTex;
        }

        /// <summary>GTA V livery: DiffuseSampler2 (vehicle_paint3 / *_enveff and friends), sampled with TexCoord1.</summary>
        public static string PickLiveryTexture(ShaderFX shader)
        {
            var pblock = shader?.ParametersList;
            if (pblock?.Parameters == null || pblock.Hashes == null) return null;
            for (int i = 0; i < pblock.Parameters.Length && i < pblock.Hashes.Length; i++)
            {
                if (pblock.Parameters[i].DataType != 0 || !(pblock.Parameters[i].Data is TextureBase tb) || string.IsNullOrWhiteSpace(tb.Name))
                    continue;
                if (pblock.Hashes[i].ToString().ToLowerInvariant() != "diffusesampler2") continue;
                string tName = tb.Name.Trim();
                return IsUtilityVehicleTexture(tName) || IsGenericVehiclePaintTex(tName) ? null : tName;
            }
            return null;
        }

        /// <summary>
        /// Turns every triangle whose material carries a livery (<see cref="MeshMaterial.LiveryTextureName"/>) into a
        /// second, coplanar triangle with a Decal material that samples the livery texture on UV2. Runs after
        /// decimation, so both layers share exactly the same positions (no z-fighting from separate simplification).
        /// Returns the number of triangles added.
        /// </summary>
        public static int AddLiveryLayers(MeshData mesh, VehicleProfile profile, ConversionConfig config = null)
        {
            if (mesh?.Materials == null || !mesh.Materials.Any(m => !string.IsNullOrEmpty(m.LiveryTextureName))) return 0;
            var layerOf = new Dictionary<int, int>();
            int count = mesh.Triangles.Count, added = 0;
            var decalRole = profile.GetRole(VehicleMaterialRole.Decal);
            for (int t = 0; t < count; t++)
            {
                var tri = mesh.Triangles[t];
                var src = mesh.Materials[tri.MaterialIndex];
                if (string.IsNullOrEmpty(src.LiveryTextureName)) continue;
                if (!layerOf.TryGetValue(tri.MaterialIndex, out int li))
                {
                    li = mesh.Materials.Count;
                    mesh.Materials.Add(new MeshMaterial
                    {
                        Name = src.Name + "_livery",
                        DiffuseTextureName = src.LiveryTextureName,
                        DiffuseColor = RgbaColor.White,
                        HasAlpha = true,
                        SourceShaderName = src.SourceShaderName,
                        Role = nameof(VehicleMaterialRole.Decal),
                        Effects = BuildEffects(VehicleMaterialRole.Decal, decalRole, profile, config)
                    });
                    layerOf[tri.MaterialIndex] = li;
                }
                int b = mesh.Vertices.Count;
                foreach (int vi in new[] { tri.A, tri.B, tri.C })
                {
                    var v = mesh.Vertices[vi];
                    v.Uv = v.Uv2;
                    mesh.Vertices.Add(v);
                }
                mesh.Triangles.Add(new MeshTriangle(b, b + 1, b + 2, li));
                added++;
            }
            return added;
        }

        private static bool IsUtilityVehicleTexture(string texName)
        {
            if (string.IsNullOrWhiteSpace(texName)) return true;
            string s = texName.Trim().ToLowerInvariant();
            return s.Contains("smallspecmap") || s.Contains("mud") || s.Contains("blank_normal") ||
                   s.Contains("burnt_") || s.Contains("glassdirt") || s.Contains("detail2") ||
                   s == "spec" || s.EndsWith("_spec") || s.EndsWith("_n") || s.EndsWith("_nrm");
        }

        private static bool IsGenericVehiclePaintTex(string texName)
        {
            if (string.IsNullOrWhiteSpace(texName)) return true;
            string s = texName.Trim().ToLowerInvariant();
            return s.StartsWith("vehicle_generic") || s == "white" || s == "blank";
        }

        internal sealed class PartMeshAccumulator
        {
            private readonly string _name;
            public string Name => _name;
            public readonly List<MeshVertex> Vertices = new List<MeshVertex>();
            public readonly List<MeshTriangle> Triangles = new List<MeshTriangle>();
            public readonly List<MeshMaterial> Materials = new List<MeshMaterial>();
            private readonly Dictionary<string, int> _matKeyToIdx = new Dictionary<string, int>(StringComparer.Ordinal);

            public PartMeshAccumulator(string name) => _name = name;

            public Vector3 ComputeCenter()
            {
                if (Vertices.Count == 0) return Vector3.Zero;
                return BoundingBox3.FromVertices(Vertices).Center;
            }

            public void AddTriangleWithMaterial(MeshVertex v0, MeshVertex v1, MeshVertex v2, MeshMaterial baseMat, bool splitLightQuadrant, VehicleProfile profile)
            {
                MeshMaterial mat = baseMat;
                string key = $"{baseMat.Name}|{baseMat.DiffuseTextureName}|{baseMat.LiveryTextureName}|{baseMat.DiffuseColor.R},{baseMat.DiffuseColor.G},{baseMat.DiffuseColor.B},{baseMat.DiffuseColor.A}";
                if (splitLightQuadrant)
                {
                    var centroid = (v0.Position + v1.Position + v2.Position) / 3f;
                    bool front = centroid.Y >= 0f;
                    bool right = centroid.X >= 0f;
                    string quad = (front ? "F" : "R") + (right ? "R" : "L");
                    key += $"|LIGHT_{quad}";
                    if (!_matKeyToIdx.ContainsKey(key))
                    {
                        // SA light markers: SA swaps these materials on/off per light (and per side) at runtime.
                        var marker = front
                            ? (right ? profile.HeadlightRight : profile.HeadlightLeft)
                            : (right ? profile.TaillightRight : profile.TaillightLeft);
                        var lightColor = marker.ToColor();
                        mat = baseMat.CloneShallow();
                        mat.Name = $"{baseMat.Name}_{quad}";
                        mat.DiffuseColor = new RgbaColor(lightColor.R, lightColor.G, lightColor.B, baseMat.DiffuseColor.A);
                    }
                }

                if (!_matKeyToIdx.TryGetValue(key, out int matIdx))
                {
                    matIdx = Materials.Count;
                    Materials.Add(mat);
                    _matKeyToIdx[key] = matIdx;
                }

                int b = Vertices.Count;
                Vertices.Add(v0);
                Vertices.Add(v1);
                Vertices.Add(v2);
                Triangles.Add(new MeshTriangle(b, b + 1, b + 2, matIdx));
            }

            public MeshData ToMeshData(string partName, Vector3 dummyWorldOrigin, Vector3 vehicleCenter)
            {
                var outVerts = new List<MeshVertex>(Vertices.Count);
                for (int i = 0; i < Vertices.Count; i++)
                {
                    var v = Vertices[i];
                    v.Position -= dummyWorldOrigin;
                    outVerts.Add(v);
                }

                return new MeshData
                {
                    Name = partName,
                    Vertices = outVerts,
                    Triangles = new List<MeshTriangle>(Triangles),
                    Materials = new List<MeshMaterial>(Materials),
                    SourceBounds = BoundingBox3.FromVertices(outVerts),
                    HasNormals = true,
                    HasTexCoords = true,
                    // GTA V vehicle Colour0 encodes deformation/dirt shader masks, not GTA SA prelit lighting;
                    // exporting it as RpGeometryPrelit causes full-bright white glow in-game.
                    HasVertexColors = false,
                    OriginalTriangleCount = Triangles.Count
                };
            }
        }

        private static Vector3 ReadVec3(VertexData vd, int v, int semantic, VertexComponentType type)
        {
            switch (type)
            {
                case VertexComponentType.Float3:
                    var v3 = vd.GetVector3(v, semantic);
                    return new Vector3(v3.X, v3.Y, v3.Z);
                case VertexComponentType.Float4:
                    var v4 = vd.GetVector4(v, semantic);
                    return new Vector3(v4.X, v4.Y, v4.Z);
                case VertexComponentType.Half4:
                    var h4 = vd.GetHalf4(v, semantic);
                    return new Vector3((float)h4.X, (float)h4.Y, (float)h4.Z);
                case VertexComponentType.RGBA8SNorm:
                    var sn = vd.GetRGBA8SNorm(v, semantic);
                    return new Vector3(sn.X, sn.Y, sn.Z);
                default:
                    return Vector3.Zero;
            }
        }

        private static Vector2 ReadVec2(VertexData vd, int v, int semantic, VertexComponentType type)
        {
            switch (type)
            {
                case VertexComponentType.Float2:
                    var v2 = vd.GetVector2(v, semantic);
                    return new Vector2(v2.X, v2.Y);
                case VertexComponentType.Half2:
                    var h2 = vd.GetHalf2(v, semantic);
                    return new Vector2((float)h2.X, (float)h2.Y);
                default:
                    return Vector2.Zero;
            }
        }

        private static RgbaColor ReadColor(VertexData vd, int v, int semantic, VertexComponentType type)
        {
            var c = (type == VertexComponentType.UByte4) ? vd.GetUByte4(v, semantic) : vd.GetColour(v, semantic);
            return new RgbaColor(c.R, c.G, c.B, c.A);
        }

        private static Vector3 SafeNormalize(Vector3 v)
        {
            float len = v.Length();
            return len > 1e-6f ? v / len : Vector3.UnitZ;
        }

        internal static string CleanFrameName(string raw, string fallback)
        {
            if (string.IsNullOrWhiteSpace(raw)) return fallback;
            var s = System.IO.Path.GetFileNameWithoutExtension(raw.Trim());
            return string.IsNullOrWhiteSpace(s) ? fallback : s;
        }
    }
}
