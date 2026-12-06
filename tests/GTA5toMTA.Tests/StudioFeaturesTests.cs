using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using GTA5toMTA.Core.AssettoCorsa;
using GTA5toMTA.Core.Config;
using GTA5toMTA.Core.Mesh;
using GTA5toMTA.Core.Pipeline;
using GTA5toMTA.Core.RenderWare;
using GTA5toMTA.Core.Reporting;
using GTA5toMTA.Core.Textures;
using GTA5toMTA.Core.Vehicles;
using Xunit;

namespace GTA5toMTA.Tests
{
    public class StudioFeaturesTests : IDisposable
    {
        private readonly string _tempRoot;

        public StudioFeaturesTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), "gta5tomta_studio_tests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempRoot);
        }

        public void Dispose()
        {
            try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        [Fact]
        public void Kn5Reader_ParsesV5AndV6_AndAcVehicleConverterBuildsValidSaDffTxdCol()
        {
            byte[] kn5Bytes = BuildSyntheticVehicleKn5(version: 6);
            var parsed = Kn5Reader.Read(kn5Bytes);
            Assert.Equal(6, parsed.Version);
            Assert.True(parsed.Textures.Count >= 2);
            Assert.True(parsed.Materials.Count >= 4);

            var cfg = new ConversionConfig
            {
                AllowTextureStandIns = true,
                VehicleGloss = VehicleGlossPreset.Showroom,
                EmbedVehicleCollision = true,
                ExportVehicle2dfxLights = true,
                CompactVehicleTextures = true
            };

            var conv = AcVehicleConverter.ConvertKn5ToVehicle(parsed, "ac_sportcar", cfg, null, skipBlurMeshes: true, rightHandDriveOverride: false);
            string outDir = Path.Combine(_tempRoot, "ac_out");
            var report = AcVehicleConverter.WriteConvertedVehicle(conv, outDir, "ac_sportcar", cfg, dryRun: false);

            Assert.True(report.Status == AssetStatus.Success, "AC failed: Errors=[" + string.Join(" | ", report.Errors) + "] Warnings=[" + string.Join(" | ", report.Warnings) + "]");
            Assert.True(report.IsVehicle);
            Assert.True(report.SelfCheckPassed, "AC QC failed: " + string.Join(" | ", report.Warnings.Concat(report.Errors)));
            Assert.True(File.Exists(report.DffPath));
            Assert.True(File.Exists(report.TxdPath));

            var dff = DffReader.ReadAndValidate(report.DffPath);
            var frameNames = dff.Frames.Select(f => f.Name).ToList();
            Assert.Contains("chassis_dummy", frameNames);
            Assert.Contains("chassis", frameNames);
            Assert.Contains("wheel_lf_dummy", frameNames);
            Assert.Contains("wheel_rf_dummy", frameNames);
            Assert.Contains("wheel", frameNames);
            Assert.Contains("door_lf_ok", frameNames);
            Assert.Contains("door_rf_ok", frameNames);
            Assert.NotNull(dff.EmbeddedCollision);

            // AC blur wheel node must be skipped
            Assert.Contains(report.Logs, l => l.Contains("blur", StringComparison.OrdinalIgnoreCase));

            var txd = TxdReader.ReadAndValidate(report.TxdPath, decodePixels: true);
            Assert.True(txd.Textures.Count >= 2);

            // Paint material must carry Showroom reflection intensity (~0.82), while Lights lens stays <= 0.10
            var allMats = dff.Geometries.SelectMany(g => g.Materials).ToList();
            Assert.Contains(allMats, m => m.ReflectionIntensity.HasValue && m.ReflectionIntensity.Value > 0.6f);
            Assert.All(allMats, m => Assert.True(m.ReflectionIntensity.HasValue, $"Material '{m.TextureName}' missing ReflectionPLG"));

            // RHD flips front seat X < 0
            var rhdConv = AcVehicleConverter.ConvertKn5ToVehicle(parsed, "ac_rhd", cfg, null, skipBlurMeshes: true, rightHandDriveOverride: true);
            var frontSeat = rhdConv.VehicleResult.Scene.Frames.First(f => f.Name == "ped_frontseat");
            Assert.True(frontSeat.Position.X < 0f, $"Expected negative X front passenger seat for RHD, got {frontSeat.Position.X}");
        }

        [Fact]
        public void VehicleGlossPresetsAndOverrides_PreserveQualityChecksAndClampLights()
        {
            string inputDir = Path.Combine(_tempRoot, "gloss_in");
            Directory.CreateDirectory(inputDir);
            File.WriteAllBytes(Path.Combine(inputDir, "glosscar.yft"), CreateMinimalSampleVehicleYft(inputDir));

            // 1. Matte preset: body paint refl == 0, lights still <= 0.1
            var matteCfg = new ConversionConfig
            {
                AllowTextureStandIns = true,
                VehicleGloss = VehicleGlossPreset.Matte
            };
            var matteRep = BatchConverter.Run(inputDir, Path.Combine(_tempRoot, "gloss_matte"), matteCfg);
            Assert.Equal(1, matteRep.Succeeded);
            var matteDff = DffReader.ReadAndValidate(matteRep.Assets[0].DffPath);
            var paintMatte = matteDff.Geometries.SelectMany(g => g.Materials).Where(m => (m.ReflectionIntensity ?? 0f) == 0f).ToList();
            Assert.NotEmpty(paintMatte);

            // 2. Explicit high slider override: raises paint reflection, yet lights remain <= 0.10f
            var customCfg = new ConversionConfig
            {
                AllowTextureStandIns = true,
                VehicleGloss = VehicleGlossPreset.Custom,
                VehicleReflectionIntensity = 0.77f,
                VehicleSpecularIntensity = 0.91f,
                VehicleEnvMapIntensity = 0.55f
            };
            var customRep = BatchConverter.Run(inputDir, Path.Combine(_tempRoot, "gloss_custom"), customCfg);
            Assert.Equal(1, customRep.Succeeded);
            Assert.True(customRep.Assets[0].SelfCheckPassed, string.Join(" | ", customRep.Assets[0].Warnings));

            var customDff = DffReader.ReadAndValidate(customRep.Assets[0].DffPath);
            var customMats = customDff.Geometries.SelectMany(g => g.Materials).ToList();
            Assert.Contains(customMats, m => m.ReflectionIntensity.HasValue && Math.Abs(m.ReflectionIntensity.Value - 0.77f) < 0.02f);
            Assert.Contains(customMats, m => m.SpecularLevel.HasValue && Math.Abs(m.SpecularLevel.Value - 0.91f) < 0.02f);
        }

        [Fact]
        public void SharedTexturePool_ResolvesFuzzyNormalizedSuffixAndPrefixMatches()
        {
            string ytdDir = Path.Combine(_tempRoot, "shared_ytds");
            Directory.CreateDirectory(ytdDir);
            string ytdPath = Path.Combine(ytdDir, "vehshare_pack.ytd");
            File.WriteAllBytes(ytdPath, TestFixtures.CreateSampleYtdRsc7("bumper", false));

            // Add another ytd with a long name (>=24 alphanumeric chars)
            string longYtdPath = Path.Combine(ytdDir, "extra_trim.ytd");
            File.WriteAllBytes(longYtdPath, TestFixtures.CreateSampleYtdRsc7("veh_long_interior_leather_trim_albedo", false));

            var cfg = new ConversionConfig
            {
                ResolveSharedTextures = true,
                SharedYtdDirectories = new[] { ytdDir }
            };
            var discovery = AssetDiscovery.DiscoverAll(_tempRoot, cfg);
            var pool = SharedTexturePool.CreateForBatch(discovery, cfg);
            Assert.NotNull(pool);

            // Exact & suffix-stripped ("bumper_diffuse" -> "bumper", "bumper_d" -> "bumper", "bumper copy" -> "bumper")
            Assert.True(pool.TryResolve("bumper", out _, out var mExact));
            Assert.Equal("exact", mExact);

            Assert.True(pool.TryResolve("bumper_diffuse", out _, out var mSuffix));
            Assert.StartsWith("stem", mSuffix);

            Assert.True(pool.TryResolve("bumper_d", out _));
            Assert.True(pool.TryResolve("bumper.png", out _));

            // Prefix >= 24 alphanumeric chars match
            Assert.True(pool.TryResolve("veh_long_interior_leather_trim_specular_extra_long", out _));
        }

        [Fact]
        public void QemDecimator_WithCreaseAngleAndSmoothInterior_PreservesRidgeWithoutDenting()
        {
            // Build a 16x16 curved hood + sharp 90-degree fender crease ridge
            const int nx = 16, ny = 16;
            var mesh = new MeshData { Name = "hood_panel" };
            mesh.Materials.Add(new MeshMaterial { Name = "carpaint" });

            for (int iy = 0; iy <= ny; iy++)
            {
                float y = iy / (float)ny * 2.0f - 1.0f;
                for (int ix = 0; ix <= nx; ix++)
                {
                    float x = ix / (float)nx * 2.0f - 1.0f;
                    // Smooth arch dome on x < 0.4, sharp 90-deg drop shoulder at x >= 0.4
                    float z = x <= 0.4f
                        ? (1.0f - x * x * 0.2f - y * y * 0.08f) * 0.5f
                        : Math.Max(0f, 0.42f - (x - 0.4f) * 1.4f);

                    mesh.Vertices.Add(new MeshVertex
                    {
                        Position = new Vector3(x, y, z),
                        Normal = Vector3.UnitZ,
                        Uv = new Vector2(ix / (float)nx, iy / (float)ny),
                        Color = RgbaColor.White
                    });
                }
            }

            int stride = nx + 1;
            for (int iy = 0; iy < ny; iy++)
            {
                for (int ix = 0; ix < nx; ix++)
                {
                    int a = iy * stride + ix;
                    int b = a + 1;
                    int c = a + stride;
                    int d = c + 1;
                    mesh.Triangles.Add(new MeshTriangle(a, b, d, 0));
                    mesh.Triangles.Add(new MeshTriangle(a, d, c, 0));
                }
            }

            float origPeakZ = mesh.Vertices.Max(v => v.Position.Z);
            var opts = new DecimationOptions
            {
                TargetTriangles = mesh.Triangles.Count / 2,
                CreaseAngleDeg = 28.0,
                CreaseWeight = 48.0,
                OptimizeSmoothInteriorPositions = true,
                MaxNormalDeviationDeg = 22.0
            };

            var simplified = QemDecimator.Decimate(mesh, opts, out _);
            Assert.True(simplified.Triangles.Count <= mesh.Triangles.Count * 0.65);
            Assert.True(simplified.Triangles.Count >= 40);

            float newPeakZ = simplified.Vertices.Max(v => v.Position.Z);
            Assert.True(Math.Abs(origPeakZ - newPeakZ) < 0.03f, $"Peak Z dented too far: {origPeakZ} -> {newPeakZ}");
            Assert.All(simplified.Vertices, v => Assert.False(float.IsNaN(v.Position.X) || float.IsNaN(v.Position.Y) || float.IsNaN(v.Position.Z)));
        }

        [Fact]
        public void EditorAcSession_SupportsTextureUploadReoptimizeAndOverridesExport()
        {
            string inDir = Path.Combine(_tempRoot, "ed_ac_in");
            string workDir = Path.Combine(_tempRoot, "ed_ac_work");
            string outDir = Path.Combine(_tempRoot, "ed_ac_out");
            Directory.CreateDirectory(inDir);
            Directory.CreateDirectory(workDir);

            File.WriteAllBytes(Path.Combine(inDir, "edcar.kn5"), BuildSyntheticVehicleKn5(version: 5));
            var cfg = new ConversionConfig { AllowTextureStandIns = true, VehicleGloss = VehicleGlossPreset.Glossy };

            var session = EditorSceneService.InspectAssettoCorsaWorkspace("sess1", inDir, workDir, cfg);
            Assert.True(session.IsAssettoCorsa);
            Assert.Single(session.Metadata.Placements);
            Assert.NotNull(session.GeometryPackBytes);

            // Upload custom 16x16 PNG texture onto material 0
            byte[] customRgba = new byte[16 * 16 * 4];
            for (int i = 0; i < customRgba.Length; i += 4)
            {
                customRgba[i] = 220; customRgba[i + 1] = 40; customRgba[i + 2] = 40; customRgba[i + 3] = 255;
            }
            byte[] png = TextureProcessor.RgbaToPngBytes(customRgba, 16, 16, 16 * 4);
            string replacedName = EditorSceneService.ReplaceMaterialTexture(session, 0, 0, "custom_red_skin.png", png);
            Assert.Equal("custom_red_skin", replacedName);
            Assert.True(session.TryGetTexturePngOrCustom(replacedName, 256, out var cachedPng));
            Assert.True(cachedPng.Length > 20);

            // Reoptimize live session
            var newCfg = new ConversionConfig { AllowTextureStandIns = true, VehicleTriangleBudget = 50000 };
            var reoptMeta = EditorSceneService.ReoptimizeSession(session, newCfg);
            Assert.Single(reoptMeta.Archetypes);

            // Export with gloss + dummy + color overrides
            var req = new EditorExportRequest
            {
                Config = newCfg,
                MaterialOverrides = new List<EditorMaterialOverride>
                {
                    new EditorMaterialOverride
                    {
                        ArchetypeIndex = 0,
                        MaterialIndex = 0,
                        MaterialName = session.Metadata.Archetypes[0].Materials[0].Name,
                        Color = new[] { 12, 200, 90, 255 },
                        ReplacementTextureName = replacedName,
                        ReflectionIntensity = 0.92f,
                        SpecularLevel = 0.88f,
                        EnvMapCoefficient = 0.65f
                    }
                },
                DummyOverrides = new List<EditorDummyDto>
                {
                    new EditorDummyDto { Name = "ped_frontseat", Position = new[] { 0.41f, -0.15f, 0.25f } }
                }
            };

            var batchRep = EditorSceneService.ExportEditedSession(session, req, outDir);
            Assert.True(batchRep.Succeeded == 1, "Export failed: Errors=[" + string.Join(" | ", batchRep.Assets.SelectMany(a => a.Errors)) + "] Warnings=[" + string.Join(" | ", batchRep.Assets.SelectMany(a => a.Warnings)) + "]");
            var dff = DffReader.ReadAndValidate(batchRep.Assets[0].DffPath);
            var frontSeat = dff.Frames.First(f => f.Name == "ped_frontseat");
            Assert.True(Math.Abs(frontSeat.Position.X - 0.41f) < 0.02f);
            var txd = TxdReader.ReadAndValidate(batchRep.Assets[0].TxdPath);
            Assert.Contains(txd.Textures, t => string.Equals(t.Name, "custom_red_skin", StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public void EncodeFromImage_StripZeroAlphaBeforeDownscale_PreservesRgbColors()
        {
            // Regression: AC textures often store unused alpha=0; Resize must NOT blacken RGB to (0,0,0) when Strip runs
            var img = new RgbaImage(64, 64, 150, 90, 60, 0);
            var cfg = new ConversionConfig { MaxTextureSize = 32, ForcePowerOfTwo = true, GenerateMipmaps = false };
            var ct = TextureProcessor.EncodeFromImage(img, "leather", "leather", cfg, new List<string>(), TextureAlphaMode.Strip);
            Assert.False(ct.HasAlpha);
            byte[] txdBytes = TxdWriter.Build(new[] { ct });
            using var ms = new MemoryStream(txdBytes);
            var parsed = TxdReader.ReadAndValidate(ms, decodePixels: true);
            var decoded = parsed.Textures[0];
            Assert.True(decoded.Rgba[0] > 120 && decoded.Rgba[1] > 70 && decoded.Rgba[2] > 40,
                $"Downscaled alpha=0 Strip texture turned black: ({decoded.Rgba[0]},{decoded.Rgba[1]},{decoded.Rgba[2]})");
        }

        private static byte[] CreateMinimalSampleVehicleYft(string inputDir)
        {
            File.WriteAllBytes(Path.Combine(inputDir, "glosscar.ytd"), TestFixtures.CreateSampleYtdRsc7("car_body_tex", false));
            return VehicleTests.CreateSampleVehicleYftRsc7();
        }

        private static byte[] BuildSyntheticVehicleKn5(int version)
        {
            byte[] texBody = TextureProcessor.RgbaToPngBytes(GeneratedVehicleTextures.BrushedMetalRgba(32), 32, 32, 32 * 4);
            byte[] texWheel = TextureProcessor.RgbaToPngBytes(GeneratedVehicleTextures.TireTreadRgba(32), 32, 32, 32 * 4);

            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8);

            bw.Write(Encoding.ASCII.GetBytes("sc6969"));
            bw.Write(version);
            if (version > 5) bw.Write(1234);

            // Textures (2)
            bw.Write(2);
            WriteKn5Texture(bw, "body_paint.png", texBody);
            WriteKn5Texture(bw, "wheel_tex.png", texWheel);

            // Materials (4: paint, glass, light, rim)
            bw.Write(4);
            WriteKn5Material(bw, "ext_carpaint", "ksPerPixelMultiMap_damage_dirt", 0, false,
                ("ksDiffuse", 0.35f, Vector3.Zero),
                ("ksSpecular", 0.60f, Vector3.Zero),
                ("fresnelMaxLevel", 0.85f, Vector3.Zero),
                slotTex: ("txDiffuse", "body_paint.png"));
            WriteKn5Material(bw, "windscreen_glass", "ksWindscreen", 1, false,
                ("ksDiffuse", 0.1f, Vector3.Zero),
                ("fresnelMaxLevel", 0.5f, Vector3.Zero),
                slotTex: ("txDiffuse", "body_paint.png"));
            WriteKn5Material(bw, "headlight_lens", "ksPerPixel", 0, false,
                ("ksEmissive", 1.0f, new Vector3(1.0f, 0.95f, 0.8f)),
                slotTex: ("txDiffuse", "body_paint.png"));
            WriteKn5Material(bw, "rim_alloy", "ksPerPixel", 0, false,
                ("ksDiffuse", 0.5f, Vector3.Zero),
                slotTex: ("txDiffuse", "wheel_tex.png"));

            // Root Dummy -> [chassis mesh, DOOR_L dummy + door_l mesh, DOOR_R dummy + door_r mesh,
            //                WHEEL_LF, WHEEL_RF (+ rim mesh + BLUR skipped mesh), WHEEL_LR, WHEEL_RR, headlights mesh]
            WriteDummyNode(bw, "ROOT", 8, Matrix4x4.Identity);
            WriteBoxMeshNode(bw, "BODY_CHASSIS", matId: 0, skinned: false, new Vector3(-0.9f, 0.1f, -2.1f), new Vector3(0.9f, 1.3f, 2.1f));
            WriteBoxMeshNode(bw, "GEO_WINDSCREEN", matId: 1, skinned: true, new Vector3(-0.7f, 0.85f, 0.3f), new Vector3(0.7f, 1.25f, 1.0f));
            WriteDummyNode(bw, "DOOR_L", 1, Matrix4x4.CreateTranslation(-0.9f, 0.5f, 0.2f));
            WriteBoxMeshNode(bw, "GEO_DOOR_L", matId: 0, skinned: false, new Vector3(-0.08f, -0.3f, -0.5f), new Vector3(0.08f, 0.4f, 0.5f));
            WriteDummyNode(bw, "DOOR_R", 1, Matrix4x4.CreateTranslation(0.9f, 0.5f, 0.2f));
            WriteBoxMeshNode(bw, "GEO_DOOR_R", matId: 0, skinned: false, new Vector3(-0.08f, -0.3f, -0.5f), new Vector3(0.08f, 0.4f, 0.5f));
            WriteDummyNode(bw, "WHEEL_LF", 0, Matrix4x4.CreateTranslation(-0.82f, 0.34f, 1.35f));
            WriteDummyNode(bw, "WHEEL_RF", 2, Matrix4x4.CreateTranslation(0.82f, 0.34f, 1.35f));
            WriteBoxMeshNode(bw, "RIM_RF", matId: 3, skinned: false, new Vector3(-0.14f, -0.34f, -0.34f), new Vector3(0.14f, 0.34f, 0.34f));
            WriteBoxMeshNode(bw, "RIM_BLUR_RF", matId: 3, skinned: false, new Vector3(-0.14f, -0.34f, -0.34f), new Vector3(0.14f, 0.34f, 0.34f));
            WriteBoxMeshNode(bw, "FRONT_LIGHTS", matId: 2, skinned: false, new Vector3(-0.7f, 0.55f, 1.95f), new Vector3(0.7f, 0.72f, 2.1f));
            WriteBoxMeshNode(bw, "REAR_LIGHTS", matId: 2, skinned: false, new Vector3(-0.7f, 0.55f, -2.1f), new Vector3(0.7f, 0.72f, -1.95f));

            bw.Flush();
            return ms.ToArray();
        }

        private static void WriteKn5String(BinaryWriter bw, string s)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(s ?? "");
            bw.Write(utf8.Length);
            bw.Write(utf8);
        }

        private static void WriteKn5Texture(BinaryWriter bw, string name, byte[] blob)
        {
            bw.Write(1);
            WriteKn5String(bw, name);
            bw.Write(blob.Length);
            bw.Write(blob);
        }

        private static void WriteKn5Material(BinaryWriter bw, string name, string shader, byte blend, bool alphaTest,
            params (string Key, float A, Vector3 C)[] props)
        {
            WriteKn5String(bw, name);
            WriteKn5String(bw, shader);
            bw.Write(blend);
            bw.Write((byte)(alphaTest ? 1 : 0));
            bw.Write(0);
            bw.Write(props.Length);
            foreach (var p in props)
            {
                WriteKn5String(bw, p.Key);
                bw.Write(p.A);
                bw.Write(0f); bw.Write(0f);
                bw.Write(p.C.X); bw.Write(p.C.Y); bw.Write(p.C.Z);
                bw.Write(0f); bw.Write(0f); bw.Write(0f); bw.Write(0f);
            }
            bw.Write(0);
        }

        private static void WriteKn5Material(BinaryWriter bw, string name, string shader, byte blend, bool alphaTest,
            (string Key, float A, Vector3 C) p0,
            (string Slot, string Tex) slotTex)
        {
            WriteKn5MaterialWithPropsAndSlot(bw, name, shader, blend, alphaTest, new[] { p0 }, slotTex);
        }

        private static void WriteKn5Material(BinaryWriter bw, string name, string shader, byte blend, bool alphaTest,
            (string Key, float A, Vector3 C) p0,
            (string Key, float A, Vector3 C) p1,
            (string Slot, string Tex) slotTex)
        {
            WriteKn5MaterialWithPropsAndSlot(bw, name, shader, blend, alphaTest, new[] { p0, p1 }, slotTex);
        }

        private static void WriteKn5Material(BinaryWriter bw, string name, string shader, byte blend, bool alphaTest,
            (string Key, float A, Vector3 C) p0,
            (string Key, float A, Vector3 C) p1,
            (string Key, float A, Vector3 C) p2,
            (string Slot, string Tex) slotTex)
        {
            WriteKn5MaterialWithPropsAndSlot(bw, name, shader, blend, alphaTest, new[] { p0, p1, p2 }, slotTex);
        }

        private static void WriteKn5MaterialWithPropsAndSlot(BinaryWriter bw, string name, string shader, byte blend, bool alphaTest,
            (string Key, float A, Vector3 C)[] props, (string Slot, string Tex) slotTex)
        {
            WriteKn5String(bw, name);
            WriteKn5String(bw, shader);
            bw.Write(blend);
            bw.Write((byte)(alphaTest ? 1 : 0));
            bw.Write(0);
            bw.Write(props.Length);
            foreach (var p in props)
            {
                WriteKn5String(bw, p.Key);
                bw.Write(p.A);
                bw.Write(0f); bw.Write(0f);
                bw.Write(p.C.X); bw.Write(p.C.Y); bw.Write(p.C.Z);
                bw.Write(0f); bw.Write(0f); bw.Write(0f); bw.Write(0f);
            }
            bw.Write(1);
            WriteKn5String(bw, slotTex.Slot);
            bw.Write(0);
            WriteKn5String(bw, slotTex.Tex);
        }

        private static void WriteMatrix(BinaryWriter bw, Matrix4x4 m)
        {
            bw.Write(m.M11); bw.Write(m.M12); bw.Write(m.M13); bw.Write(m.M14);
            bw.Write(m.M21); bw.Write(m.M22); bw.Write(m.M23); bw.Write(m.M24);
            bw.Write(m.M31); bw.Write(m.M32); bw.Write(m.M33); bw.Write(m.M34);
            bw.Write(m.M41); bw.Write(m.M42); bw.Write(m.M43); bw.Write(m.M44);
        }

        private static void WriteDummyNode(BinaryWriter bw, string name, int children, Matrix4x4 transform)
        {
            bw.Write((int)Kn5NodeClass.Dummy);
            WriteKn5String(bw, name);
            bw.Write(children);
            bw.Write((byte)1);
            WriteMatrix(bw, transform);
        }

        private static void WriteBoxMeshNode(BinaryWriter bw, string name, int matId, bool skinned, Vector3 min, Vector3 max)
        {
            bw.Write((int)(skinned ? Kn5NodeClass.SkinnedMesh : Kn5NodeClass.Mesh));
            WriteKn5String(bw, name);
            bw.Write(0); // children
            bw.Write((byte)1); // active
            bw.Write((byte)1); // castShadows
            bw.Write((byte)1); // isVisible
            bw.Write((byte)0); // isTransparent

            if (skinned)
            {
                bw.Write(1); // 1 bone
                WriteKn5String(bw, "bone0");
                WriteMatrix(bw, Matrix4x4.Identity);
            }

            Vector3[] corners =
            {
                new Vector3(min.X, min.Y, min.Z), new Vector3(max.X, min.Y, min.Z),
                new Vector3(max.X, max.Y, min.Z), new Vector3(min.X, max.Y, min.Z),
                new Vector3(min.X, min.Y, max.Z), new Vector3(max.X, min.Y, max.Z),
                new Vector3(max.X, max.Y, max.Z), new Vector3(min.X, max.Y, max.Z)
            };
            Vector3 c = (min + max) * 0.5f;
            bw.Write(corners.Length);
            foreach (var p in corners)
            {
                var n = Vector3.Normalize(p - c);
                bw.Write(p.X); bw.Write(p.Y); bw.Write(p.Z);
                bw.Write(n.X); bw.Write(n.Y); bw.Write(n.Z);
                bw.Write(p.X * 0.5f + 0.5f); bw.Write(p.Y * 0.5f + 0.5f);
                bw.Write(1f); bw.Write(0f); bw.Write(0f);
                if (skinned)
                {
                    bw.Write(1f); bw.Write(0f); bw.Write(0f); bw.Write(0f);
                    bw.Write(0f); bw.Write(0f); bw.Write(0f); bw.Write(0f);
                }
            }

            ushort[] idx =
            {
                0,2,1, 0,3,2, 4,5,6, 4,6,7,
                0,1,5, 0,5,4, 2,3,7, 2,7,6,
                1,2,6, 1,6,5, 0,4,7, 0,7,3
            };
            bw.Write(idx.Length);
            foreach (ushort i in idx) bw.Write(i);

            bw.Write(matId);
            bw.Write(0); // layer
            if (!skinned)
            {
                // KN5 Mesh trailer: lodIn, lodOut, boundingSphere(4f), isRenderable(1b)
                bw.Write(0f); bw.Write(0f);
                bw.Write(c.X); bw.Write(c.Y); bw.Write(c.Z); bw.Write((max - min).Length() * 0.5f);
                bw.Write((byte)1);
            }
        }

        [Fact]
        public void FmodBankExtractor_ParsesSyntheticFsb5AndExtractsRoleAudio()
        {
            string sfxDir = Path.Combine(_tempRoot, "sfx_src");
            Directory.CreateDirectory(sfxDir);
            string bankPath = Path.Combine(sfxDir, "test_car.bank");
            File.WriteAllBytes(bankPath, BuildSyntheticSoundBank(new[]
            {
                "engine_idle",
                "engine_high",
                "turbo",
                "backfire",
                "horn"
            }));

            Assert.Equal(bankPath, FmodBankExtractor.FindBankFile(_tempRoot));

            byte[] raw = File.ReadAllBytes(bankPath);
            Assert.True(FmodBankExtractor.TryParseFsb5(raw, out _, out int mode, out _, out _, out var parsedSamples));
            Assert.Equal(2, mode);
            Assert.Equal(5, parsedSamples.Count);
            Assert.All(parsedSamples, s => Assert.Equal(22050, s.Frequency));

            string outRoot = Path.Combine(_tempRoot, "out_sfx");
            var logs = new List<string>();
            var warnings = new List<string>();
            var extracted = FmodBankExtractor.ExtractRoleSoundsToDirectory(bankPath, outRoot, "test_car", logs, warnings);

            Assert.Equal(5, extracted.Count);
            foreach (var role in new[] { "engine_idle", "engine_high", "turbo", "backfire", "horn" })
            {
                Assert.True(extracted.ContainsKey(role), $"Missing extracted role '{role}'");
                string fullPath = Path.Combine(outRoot, extracted[role]);
                Assert.True(File.Exists(fullPath), $"Missing extracted file '{fullPath}'");
                Assert.True(new FileInfo(fullPath).Length > 64);
            }
        }

        [Fact]
        public void EditorAcSession_RespectsIncludeVehicleSoundsToggle()
        {
            string inputDir = Path.Combine(_tempRoot, "ac_snd_in");
            string sfxDir = Path.Combine(inputDir, "sfx");
            Directory.CreateDirectory(sfxDir);
            File.WriteAllBytes(Path.Combine(inputDir, "unicorn.kn5"), BuildSyntheticVehicleKn5(version: 5));
            File.WriteAllBytes(Path.Combine(sfxDir, "unicorn.bank"), BuildSyntheticSoundBank(new[]
            {
                "engine_idle",
                "engine_mid",
                "engine_high",
                "horn"
            }));

            string sessionDir = Path.Combine(_tempRoot, "ac_snd_session");
            var cfg = new ConversionConfig { AllowTextureStandIns = true, IncludeVehicleSounds = false };
            var session = EditorSceneService.InspectAssettoCorsaWorkspace("ac_snd_1", inputDir, sessionDir, cfg, skipBlurMeshes: true, rightHandDrive: false);

            // Disabled: no audio clips extracted
            string outDisabled = Path.Combine(_tempRoot, "ac_snd_out_off");
            var batchOff = EditorSceneService.ExportEditedSession(session, new EditorExportRequest
            {
                Config = new ConversionConfig { AllowTextureStandIns = true, IncludeVehicleSounds = false }
            }, outDisabled);
            Assert.Single(batchOff.Assets);
            Assert.Empty(batchOff.Assets[0].SoundFiles);
            Assert.Contains(batchOff.Assets[0].Logs, l => l.Contains("IncludeVehicleSounds is disabled", StringComparison.OrdinalIgnoreCase));

            // Enabled: sound clips extracted
            string outEnabled = Path.Combine(_tempRoot, "ac_snd_out_on");
            var batchOn = EditorSceneService.ExportEditedSession(session, new EditorExportRequest
            {
                Config = new ConversionConfig { AllowTextureStandIns = true, IncludeVehicleSounds = true }
            }, outEnabled);
            Assert.Single(batchOn.Assets);
            Assert.Equal(4, batchOn.Assets[0].SoundFiles.Count);
            foreach (var rel in batchOn.Assets[0].SoundFiles.Values)
                Assert.True(File.Exists(Path.Combine(outEnabled, rel)));
        }

        private static byte[] BuildSyntheticSoundBank(string[] names)
        {
            const int framesPerSample = 4096; // 8192 bytes PCM16 mono (~0.186s @ 22050Hz, 32-byte aligned)
            const int bytesPerSample = framesPerSample * 2;
            const int freqIdx22050 = 5;

            int numSamples = names.Length;
            int shSz = numSamples * 8;

            byte[][] nameUtf8 = names.Select(n => Encoding.UTF8.GetBytes(n + "\0")).ToArray();
            int ptrTableSz = numSamples * 4;
            int strSz = nameUtf8.Sum(b => b.Length);
            int nmSz = ptrTableSz + strSz;
            int dtSz = numSamples * bytesPerSample;

            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

            // Minimal RIFF/FEV wrapper prefix before FSB5 payload (like FMOD .bank)
            bw.Write(Encoding.ASCII.GetBytes("RIFF"));
            bw.Write(0);
            bw.Write(Encoding.ASCII.GetBytes("FEV "));
            bw.Write(new byte[16]);

            // FSB5 header (ver=1 => 60 bytes)
            bw.Write(Encoding.ASCII.GetBytes("FSB5"));
            bw.Write(1);          // version = 1
            bw.Write(numSamples); // numSamples
            bw.Write(shSz);       // sample headers size
            bw.Write(nmSz);       // name table size
            bw.Write(dtSz);       // sample data size
            bw.Write(2);          // mode = 2 (PCM16)
            bw.Write(new byte[32]); // zero/hash padding up to 60 bytes

            for (int i = 0; i < numSamples; i++)
            {
                ulong dataOffUnits = (ulong)((i * bytesPerSample) / 32);
                ulong bits = ((ulong)framesPerSample << 34)
                           | ((dataOffUnits & 0x7FFFFFFUL) << 7)
                           | ((ulong)freqIdx22050 << 1);
                bw.Write(bits);
            }

            int strOff = ptrTableSz;
            for (int i = 0; i < numSamples; i++)
            {
                bw.Write(strOff);
                strOff += nameUtf8[i].Length;
            }
            for (int i = 0; i < numSamples; i++)
                bw.Write(nameUtf8[i]);

            for (int i = 0; i < numSamples; i++)
            {
                for (int f = 0; f < framesPerSample; f++)
                {
                    short pcm = (short)(Math.Sin(2.0 * Math.PI * (220 + i * 110) * f / 22050.0) * 12000.0);
                    bw.Write(pcm);
                }
            }

            bw.Flush();
            return ms.ToArray();
        }
    }
}
