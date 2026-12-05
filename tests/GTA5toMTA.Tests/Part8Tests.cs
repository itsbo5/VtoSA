using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using CodeWalker.GameFiles;
using GTA5toMTA.Core.Collision;
using GTA5toMTA.Core.Config;
using GTA5toMTA.Core.DffOpt;
using GTA5toMTA.Core.Mesh;
using GTA5toMTA.Core.Pipeline;
using GTA5toMTA.Core.RenderWare;
using GTA5toMTA.Core.Reporting;
using GTA5toMTA.Core.Textures;
using GTA5toMTA.Core.Vehicles;
using Xunit;

namespace GTA5toMTA.Tests
{
    /// <summary>Part 8: fixes from the in-game screenshots (red tint, chrome look, stand-ins, normals, markers).</summary>
    public class Part8Tests : IDisposable
    {
        private readonly string _tempRoot;

        public Part8Tests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), "gta5tomta_p8_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempRoot);
        }

        public void Dispose()
        {
            try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        // ---------------------------------------------------------------- 8.2 colours

        private static Texture SingleChannel(TextureFormat fmt, byte value, int w = 16, int h = 16)
        {
            int blockBytes = fmt == TextureFormat.D3DFMT_ATI1 ? 8 : 16;
            var data = new byte[(w / 4) * (h / 4) * blockBytes];
            for (int i = 0; i < data.Length; i += 8) { data[i] = value; data[i + 1] = value; } // both endpoints = value
            return new Texture
            {
                Name = "grey", Width = (ushort)w, Height = (ushort)h, Depth = 1, Levels = 1, Format = fmt,
                Stride = (ushort)(w / 4 * blockBytes), Data = new TextureData { FullData = data }
            };
        }

        [Theory]
        [InlineData(TextureFormat.D3DFMT_ATI1)]
        [InlineData(TextureFormat.D3DFMT_ATI2)]
        public void SingleChannelTexture_IsWrittenAsGrey_NotRed(TextureFormat fmt)
        {
            // Before the fix BC4 grey 200 decoded to RGBA(200,0,0): the pure red pillars and red-tinted boards in game.
            var warnings = new List<string>();
            var ct = TextureProcessor.ConvertCodeWalkerTexture(SingleChannel(fmt, 200), new TextureNameMapper(), new ConversionConfig(), warnings);
            using var ms = new MemoryStream(TxdWriter.Build(new[] { ct }));
            var px = TxdReader.ReadAndValidate(ms, decodePixels: true).Textures.Single().Rgba;
            Assert.InRange(px[0], 195, 205);
            Assert.InRange(px[1], 195, 205);
            Assert.InRange(px[2], 195, 205);
            Assert.Contains(warnings, w => w.Contains("greyscale"));
        }

        [Fact]
        public void PrelitNightAndMaterialColours_AreStoredRgbaInRenderWareOrder()
        {
            var mesh = new MeshData { Name = "c", HasNormals = true, HasVertexColors = true, HasNightVertexColors = true };
            mesh.Materials.Add(new MeshMaterial { Name = "m", DiffuseColor = new RgbaColor(50, 60, 70, 255) });
            for (int i = 0; i < 3; i++)
                mesh.Vertices.Add(new MeshVertex
                {
                    Position = new Vector3(i, i * i, 0), Normal = Vector3.UnitZ,
                    Color = new RgbaColor(10, 20, 200, 255), NightColor = new RgbaColor(30, 40, 220, 255)
                });
            mesh.Triangles.Add(new MeshTriangle(0, 1, 2, 0));
            var bytes = DffWriter.Build(new List<MeshData> { mesh }, "c");

            // Read back the raw bytes: RenderWare (and stock SA files) store R, G, B, A in that order.
            var doc = DffDocument.Parse(bytes);
            var g = doc.Geometries.Single();
            uint Rgba(byte r, byte gg, byte b, byte a) => (uint)(r | gg << 8 | b << 16 | a << 24);
            Assert.All(g.Prelit, c => Assert.Equal(Rgba(10, 20, 200, 255), c));
            Assert.All(g.Night, c => Assert.Equal(Rgba(30, 40, 220, 255), c));
            var matStruct = RwChunk.ParseList(g.Materials[0].GetPayload(), 0, g.Materials[0].GetPayload().Length, out _, true).First(c => c.Type == 1);
            Assert.Equal(new byte[] { 50, 60, 70, 255 }, matStruct.GetPayload().Skip(4).Take(4).ToArray());

            // and the project's reader agrees
            var r = DffReader.ReadAndValidate(new MemoryStream(bytes));
            var v = r.Geometries[0].Vertices[0];
            Assert.Equal((10, 20, 200), (v.Color.R, v.Color.G, v.Color.B));
            Assert.Equal((30, 40, 220), (v.NightColor.R, v.NightColor.G, v.NightColor.B));
        }

        [Fact]
        public void ColorAudit_WarnsOnRedDominantPrelit_NotOnNeutralOrBlueNight()
        {
            MeshData Mesh(RgbaColor day, RgbaColor night)
            {
                var m = new MeshData { HasVertexColors = true, HasNightVertexColors = true };
                m.Vertices.Add(new MeshVertex { Color = day, NightColor = night });
                return m;
            }
            var red = new AssetReport();
            ColorAudit.Run("pillar", new[] { Mesh(new RgbaColor(200, 30, 30, 255), new RgbaColor(90, 10, 10, 255)) }, red);
            Assert.Equal(new[] { 200, 30, 30 }, red.AveragePrelit);
            Assert.Equal(2, red.Warnings.Count(w => w.Contains("strongly red") && w.Contains("'pillar'")));

            var ok = new AssetReport();
            ColorAudit.Run("wall", new[] { Mesh(new RgbaColor(120, 118, 115, 255), new RgbaColor(20, 24, 60, 255)) }, ok);
            Assert.Empty(ok.Warnings);
        }

        // ---------------------------------------------------------------- 8.3 stand-ins

        private string WriteSampleVehicle(string name, bool withBodyTexture)
        {
            string dir = Path.Combine(_tempRoot, name);
            Directory.CreateDirectory(dir);
            File.WriteAllBytes(Path.Combine(dir, "testcar.yft"), VehicleTests.CreateSampleVehicleYftRsc7());
            if (withBodyTexture)
                File.WriteAllBytes(Path.Combine(dir, "testcar.ytd"), TestFixtures.CreateSampleYtdRsc7("car_body_tex", withAlpha: false));
            return dir;
        }

        [Fact]
        public void MissingTexture_FailsByDefault_NamingObjectMaterialAndTexture()
        {
            string input = WriteSampleVehicle("strict_in", withBodyTexture: true);
            string output = Path.Combine(_tempRoot, "strict_out");
            var report = BatchConverter.Run(input, output, new ConversionConfig(), dryRun: false);
            var asset = Assert.Single(report.Assets);
            Assert.Equal(AssetStatus.Failed, asset.Status);
            string err = string.Join(" ", asset.Errors);
            Assert.Contains("'testcar'", err);
            Assert.Contains("'vehicle_generic_glasswindows2'", err);
            Assert.Contains("material 'vehicle_vehglass'", err);
            Assert.Contains("--allow-standins", err);
            Assert.False(File.Exists(Path.Combine(output, "testcar.dff")));
        }

        [Fact]
        public void AllowedStandIns_AreNeutralGrey_AndCounted()
        {
            // the body (paint) texture is missing too: paint drops it instead of using a stand-in
            string input = WriteSampleVehicle("lax_in", withBodyTexture: false);
            string output = Path.Combine(_tempRoot, "lax_out");
            var report = BatchConverter.Run(input, output, new ConversionConfig { AllowTextureStandIns = true }, dryRun: false);
            var asset = Assert.Single(report.Assets);
            Assert.True(asset.Status == AssetStatus.Success, string.Join(" | ", asset.Errors));
            Assert.True(asset.TextureStandIns >= 1, asset.TextureStandIns.ToString());
            var standInWarning = Assert.Single(asset.Warnings, w => w.Contains("replaced by stand-ins"));
            Assert.Contains("'vehicle_generic_glasswindows2' (material 'vehicle_vehglass')", standInWarning);
            Assert.DoesNotContain("(material 'vehicle_paint1')", standInWarning);
            Assert.Contains(asset.Logs, l => l.Contains("'car_body_tex' is in no dictionary; dropped"));

            var dff = DffReader.ReadAndValidate(Path.Combine(output, "testcar.dff"));
            var paintMats = dff.Geometries.SelectMany(g => g.Materials).Where(m => m.Color.R == 60 && m.Color.G == 255 && m.Color.B == 0).ToList();
            Assert.NotEmpty(paintMats);
            Assert.All(paintMats, m => Assert.Null(m.TextureName)); // paint colour comes from the marker alone

            var tex = TxdReader.ReadAndValidate(Path.Combine(output, "testcar.txd"), decodePixels: true).Textures;
            Assert.DoesNotContain(tex, t => t.Rgba[0] > 200 && t.Rgba[1] < 60 && t.Rgba[2] < 60); // never a red stand-in
            // a non-glass stand-in is neutral grey 128
            var grey = MissingTextures.Solid("x", MissingTextures.StandInGrey, MissingTextures.StandInGrey, MissingTextures.StandInGrey, 255, new TextureNameMapper(), new ConversionConfig(), null);
            using var ms = new MemoryStream(TxdWriter.Build(new[] { grey }));
            var gpx = TxdReader.ReadAndValidate(ms, decodePixels: true).Textures.Single().Rgba;
            Assert.InRange(gpx[0], 124, 132);
            Assert.Equal(gpx[0], gpx[2]);
            TextureProcessor.GetVehicleFallbackRgba("some_unknown_tex", out byte r, out byte g, out byte b, out _);
            Assert.Equal((128, 128, 128), (r, g, b));
        }

        // ---------------------------------------------------------------- 8.1 reflection, specular, normals

        [Fact]
        public void DefaultProfile_UsesStockSaReflection_NotChrome()
        {
            var p = new VehicleProfile();
            Assert.Empty(p.Validate());
            foreach (var paint in new[] { VehicleMaterialRole.Paint1, VehicleMaterialRole.Paint2, VehicleMaterialRole.Paint3, VehicleMaterialRole.Paint4 })
            {
                Assert.InRange(p.GetRole(paint).Reflection ?? -1, 0.05f, 0.25f);
                Assert.InRange(p.GetRole(paint).Specular ?? -1, 0.05f, 0.35f);
            }
            Assert.Equal(0f, p.GetRole(VehicleMaterialRole.Interior).Reflection);
            Assert.Equal(0f, p.GetRole(VehicleMaterialRole.Tire).Reflection);
            Assert.Equal(0f, p.GetRole(VehicleMaterialRole.Default).Reflection);
            Assert.True(p.GetRole(VehicleMaterialRole.Chrome).Reflection > p.GetRole(VehicleMaterialRole.Paint1).Reflection);
            Assert.True(p.GetRole(VehicleMaterialRole.Lights).Reflection <= p.MaxLensReflection);

            p.Roles[VehicleMaterialRole.Lights].Reflection = 0.5f;
            Assert.Contains(p.Validate(), e => e.Contains("MaxLensReflection"));
        }

        [Fact]
        public void NormalRepair_ReplacesFlippedNormals_KeepsGoodOnes_AndHardEdges()
        {
            // a unit cube with split corners (hard edges), one normal flipped
            var m = new MeshData { HasNormals = true };
            var faces = new[]
            {
                (n: Vector3.UnitZ, c: new[] { new Vector3(0,0,1), new Vector3(1,0,1), new Vector3(1,1,1), new Vector3(0,1,1) }),
                (n: -Vector3.UnitZ, c: new[] { new Vector3(0,0,0), new Vector3(0,1,0), new Vector3(1,1,0), new Vector3(1,0,0) }),
                (n: Vector3.UnitX, c: new[] { new Vector3(1,0,0), new Vector3(1,1,0), new Vector3(1,1,1), new Vector3(1,0,1) }),
                (n: -Vector3.UnitX, c: new[] { new Vector3(0,0,0), new Vector3(0,0,1), new Vector3(0,1,1), new Vector3(0,1,0) }),
                (n: Vector3.UnitY, c: new[] { new Vector3(0,1,0), new Vector3(0,1,1), new Vector3(1,1,1), new Vector3(1,1,0) }),
                (n: -Vector3.UnitY, c: new[] { new Vector3(0,0,0), new Vector3(1,0,0), new Vector3(1,0,1), new Vector3(0,0,1) }),
            };
            foreach (var (n, c) in faces)
            {
                int b = m.Vertices.Count;
                foreach (var p in c) m.Vertices.Add(new MeshVertex { Position = p, Normal = n });
                m.Triangles.Add(new MeshTriangle(b, b + 1, b + 2, 0));
                m.Triangles.Add(new MeshTriangle(b, b + 2, b + 3, 0));
            }
            var flipped = m.Vertices[0]; flipped.Normal = -Vector3.UnitZ; m.Vertices[0] = flipped;

            var before = NormalRepair.Measure(m.Vertices, m.Triangles);
            Assert.Equal(1, before.Flipped);
            int replaced = NormalRepair.Repair(m);
            Assert.Equal(1, replaced);
            var after = NormalRepair.Measure(m.Vertices, m.Triangles);
            Assert.Equal(0, after.Flipped);
            // hard edges stay hard: the repaired corner points straight up, every other normal is untouched
            Assert.True(Vector3.Dot(m.Vertices[0].Normal, Vector3.UnitZ) > 0.999f);
            for (int i = 0; i < m.Vertices.Count; i++)
                Assert.True(Vector3.Dot(m.Vertices[i].Normal, faces[i / 4].n) > 0.999f, $"vertex {i}");
        }

        [Fact]
        public void ConvertedVehicle_PassesNormalAndLensQc_AndReportsNormalStats()
        {
            string input = WriteSampleVehicle("qc_in", withBodyTexture: true);
            string output = Path.Combine(_tempRoot, "qc_out");
            var report = BatchConverter.Run(input, output, new ConversionConfig { AllowTextureStandIns = true }, dryRun: false);
            var asset = Assert.Single(report.Assets);
            Assert.True(asset.SelfCheckPassed, string.Join(" | ", asset.Errors));
            Assert.Contains(asset.Logs, l => l.StartsWith("[QC pass] normals:"));
            Assert.Contains(asset.Logs, l => l.StartsWith("[QC pass] lens-reflection:"));
            Assert.Contains(asset.Logs, l => l.StartsWith("Normals before repair:"));

            var mats = DffReader.ReadAndValidate(Path.Combine(output, "testcar.dff")).Geometries.SelectMany(g => g.Materials).ToList();
            Assert.All(mats, m => Assert.True(m.ReflectionIntensity <= 0.5f));
            var paint = mats.Where(m => m.Color.R == 60 && m.Color.G == 255 && m.Color.B == 0).ToList();
            Assert.NotEmpty(paint);
            Assert.All(paint, m => Assert.InRange(m.ReflectionIntensity ?? -1, 0.05f, 0.25f));
        }

        // ---------------------------------------------------------------- 8.9 vehicle lights

        [Fact]
        public void ConvertedVehicle_HasLightFramesMarkersAndQc_LuaHelperLoads()
        {
            string input = WriteSampleVehicle("lights_in", withBodyTexture: true);
            string output = Path.Combine(_tempRoot, "lights_out");
            var report = BatchConverter.Run(input, output, new ConversionConfig { AllowTextureStandIns = true }, dryRun: false);
            var asset = Assert.Single(report.Assets);
            Assert.True(asset.SelfCheckPassed, string.Join(" | ", asset.Errors));
            Assert.Contains(asset.Logs, l => l.StartsWith("[QC pass] lights:"));
            Assert.Contains(asset.Logs, l => l.StartsWith("[QC pass] lens-alpha:"));
            Assert.Contains(asset.Logs, l => l.StartsWith("[QC pass] coronas:"));
            Assert.Contains(asset.Logs, l => l.StartsWith("[QC pass] no-prelit:"));

            var dff = DffReader.ReadAndValidate(Path.Combine(output, "testcar.dff"));
            Assert.Contains(dff.Frames, f => f.Name == "headlights");
            Assert.Contains(dff.Frames, f => f.Name == "taillights");
            var p = new VehicleProfile();
            var lens = dff.Geometries.SelectMany(g => g.Materials)
                .Where(m => new[] { p.HeadlightLeft, p.HeadlightRight, p.TaillightLeft, p.TaillightRight }.Any(c => c.R == m.Color.R && c.G == m.Color.G && c.B == m.Color.B)).ToList();
            Assert.NotEmpty(lens);
            Assert.All(lens, m => Assert.True(m.ReflectionIntensity <= p.MaxLensReflection, $"lens reflection {m.ReflectionIntensity}"));

            var lua = Directory.GetFiles(output, "client.lua", SearchOption.AllDirectories);
            Assert.NotEmpty(lua);
            string text = File.ReadAllText(lua[0]);
            Assert.Contains("local LIGHT_HELPER = false", text);
            Assert.Contains("setVehicleHeadLightColor", text);
            Assert.DoesNotContain("{{", text);
            new MoonSharp.Interpreter.Script().LoadString(text);
        }

        [Fact]
        public void VehicleWithoutLightMaterials_FailsQc_ZeroLights()
        {
            // the lens triangles use a plain body shader: no light-marker material can be made
            string input = Path.Combine(_tempRoot, "nolights_in");
            Directory.CreateDirectory(input);
            File.WriteAllBytes(Path.Combine(input, "testcar.yft"), VehicleTests.CreateSampleVehicleYftRsc7(withoutLights: true));
            File.WriteAllBytes(Path.Combine(input, "testcar.ytd"), TestFixtures.CreateSampleYtdRsc7("car_body_tex", withAlpha: false));
            string output = Path.Combine(_tempRoot, "nolights_out");
            var report = BatchConverter.Run(input, output, new ConversionConfig { AllowTextureStandIns = true }, dryRun: false);
            var asset = Assert.Single(report.Assets);
            Assert.False(asset.SelfCheckPassed, string.Join(" | ", asset.Logs.Concat(asset.Warnings).Where(l => l.Contains("QC") || l.Contains("rofile") || l.Contains("ight"))));
            Assert.Contains(asset.Errors, e => e.StartsWith("[QC FAIL] lights:") && e.Contains("0 lights"));
        }

        // ---------------------------------------------------------------- 8.4 markers

        [Fact]
        public void MarkerColours_MatchStockSa()
        {
            // Verified on all 12,964 DFFs of the stock gta3.img: paint 60,255,0 (173 vehicles), 255,0,175 (89),
            // 0,255,255 (6), 255,0,255 (2); lights 255,175,0 front-left, 0,255,200 front-right, 185,255,0 rear-left,
            // 255,60,0 rear-right (by the centroid of the faces using each colour).
            var p = new VehicleProfile();
            (byte, byte, byte) C(RgbaSetting s) => (s.R, s.G, s.B);
            Assert.Equal(((byte)60, (byte)255, (byte)0), C(p.GetRole(VehicleMaterialRole.Paint1).MarkerColor));
            Assert.Equal(((byte)255, (byte)0, (byte)175), C(p.GetRole(VehicleMaterialRole.Paint2).MarkerColor));
            Assert.Equal(((byte)0, (byte)255, (byte)255), C(p.GetRole(VehicleMaterialRole.Paint3).MarkerColor));
            Assert.Equal(((byte)255, (byte)0, (byte)255), C(p.GetRole(VehicleMaterialRole.Paint4).MarkerColor));
            Assert.Equal(((byte)255, (byte)175, (byte)0), C(p.HeadlightLeft));
            Assert.Equal(((byte)0, (byte)255, (byte)200), C(p.HeadlightRight));
            Assert.Equal(((byte)185, (byte)255, (byte)0), C(p.TaillightLeft));
            Assert.Equal(((byte)255, (byte)60, (byte)0), C(p.TaillightRight));
        }

        // ---------- 8.5 pivot, bounds, draw distance, tiling ----------

        private string WriteSpreadMap(string name, float spacing)
        {
            string inputDir = Path.Combine(_tempRoot, name + "_in");
            Directory.CreateDirectory(inputDir);
            for (int i = 0; i < 3; i++)
            {
                File.WriteAllBytes(Path.Combine(inputDir, $"prop_{i}.ydr"), TestFixtures.CreateSampleCubeYdrRsc7($"tex_{i}"));
                File.WriteAllBytes(Path.Combine(inputDir, $"prop_{i}.ytd"), TestFixtures.CreateSampleYtdRsc7($"tex_{i}"));
            }
            var items = string.Join("", Enumerable.Range(0, 9).Select(k => $@"
    <Item type=""CEntityDef"">
      <archetypeName>prop_{k % 3}</archetypeName>
      <position x=""{(1000 + k * spacing).ToString(System.Globalization.CultureInfo.InvariantCulture)}"" y=""-500.0"" z=""20.0"" />
      <rotation x=""0.0"" y=""0.0"" z=""0.0"" w=""1.0"" />
      <scaleXY value=""1.0"" /><scaleZ value=""1.0"" />
      <lodLevel>LODTYPES_DEPTH_HD</lodLevel>
    </Item>"));
            File.WriteAllText(Path.Combine(inputDir, name + ".ymap"), $@"<?xml version=""1.0"" encoding=""UTF-8""?>
<CMapData><name>{name}</name><entities>{items}
</entities></CMapData>");
            return inputDir;
        }

        private static (Vector3 Min, Vector3 Max) WorldBoundsOf(AssetReport chunk)
        {
            var b = DffReader.ReadAndValidate(chunk.DffPath).OverallBounds;
            var pivot = new Vector3(chunk.PlacementOffset[0], chunk.PlacementOffset[1], chunk.PlacementOffset[2]);
            return (b.Min + pivot, b.Max + pivot);
        }

        [Fact]
        public void YmapChunks_PivotAtOwnGeometryCentre_WorldGeometryUnchanged_DistancesInLoader()
        {
            string inputDir = WriteSpreadMap("spread", 12f);
            string outDir = Path.Combine(_tempRoot, "spread_out");
            var cfg = new ConversionConfig { AllowTextureStandIns = true, YmapMergeTargetChunks = 3, ClusterPreset = YmapClusterPreset.Manual, InstanceRepeatedProps = false, SkipStandaloneTexturesAndCollisions = true, EnableCache = false, GenerateLodModels = false };
            var r = BatchConverter.Run(inputDir, outDir, cfg, dryRun: false);
            Assert.Equal(0, r.Failed);
            var chunks = r.Assets.Where(a => a.YmapMergedChunk).ToList();
            Assert.Equal(3, chunks.Count);

            var pivots = new List<Vector3>();
            var union = (Min: new Vector3(float.MaxValue), Max: new Vector3(float.MinValue));
            foreach (var c in chunks)
            {
                Assert.NotNull(c.Streaming);
                // pivot at the centre of the chunk's own final geometry
                Assert.True(new Vector3(c.Streaming.PivotOffset[0], c.Streaming.PivotOffset[1], c.Streaming.PivotOffset[2]).Length() < 0.01f,
                    $"{c.AssetName} pivot offset {string.Join(",", c.Streaming.PivotOffset)}");
                var wb = WorldBoundsOf(c);
                var dffCentre = (wb.Min + wb.Max) * 0.5f;
                var pivot = new Vector3(c.PlacementOffset[0], c.PlacementOffset[1], c.PlacementOffset[2]);
                Assert.True((dffCentre - pivot).Length() < 0.01f, $"{c.AssetName}: DFF bounds centre {dffCentre} vs pivot {pivot}");
                Assert.InRange(c.Streaming.DrawDistance, cfg.MinDrawDistance, cfg.HdDrawDistance);
                pivots.Add(pivot);
                union = (Vector3.Min(union.Min, wb.Min), Vector3.Max(union.Max, wb.Max));
            }
            // chunks no longer share one anchor
            Assert.Equal(3, pivots.Select(p => Math.Round(p.X, 2)).Distinct().Count());

            // the placed geometry is where the YMAP puts it: 9 unit cubes (+-0.5) at x = 1000 .. 1096, y = -500, z = 20
            Assert.True(Math.Abs(union.Min.X - 999.5f) < 0.01f, $"min x {union.Min.X}");
            Assert.True(Math.Abs(union.Max.X - 1096.5f) < 0.01f, $"max x {union.Max.X}");
            Assert.True(Math.Abs(union.Min.Y + 500.5f) < 0.01f && Math.Abs(union.Max.Z - 20.5f) < 0.01f, $"{union.Min} {union.Max}");

            string lua = File.ReadAllText(Directory.GetFiles(outDir, "client.lua", SearchOption.AllDirectories).Single());
            Assert.Equal(3, System.Text.RegularExpressions.Regex.Matches(lua, @"hd = [\d.]+").Count);
            Assert.Contains("engineSetModelLODDistance(hdId, hdDist, hdDist > 325)", lua);
            new MoonSharp.Interpreter.Script().LoadString(lua);
        }

        [Fact]
        public void YmapChunks_AboveMaxChunkRadius_AreTiled()
        {
            string inputDir = WriteSpreadMap("wide", 30f); // 9 props over 240 m
            string outDir = Path.Combine(_tempRoot, "wide_out");
            var cfg = new ConversionConfig { AllowTextureStandIns = true, YmapMergeTargetChunks = 1, MaxChunkRadius = 40f, SkipStandaloneTexturesAndCollisions = true, EnableCache = false, GenerateLodModels = false };
            var r = BatchConverter.Run(inputDir, outDir, cfg, dryRun: false);
            Assert.Equal(0, r.Failed);
            var chunks = r.Assets.Where(a => a.YmapMergedChunk).ToList();
            Assert.True(chunks.Count >= 3, $"{chunks.Count} chunk(s)");
            Assert.All(chunks, c => Assert.True(c.Streaming.BoundingRadius <= 40f, $"{c.AssetName} radius {c.Streaming.BoundingRadius}"));
            Assert.Equal(9, chunks.Sum(c => c.YmapEntityCount));
        }

        // ---------- 8.8 clustering ----------

        /// <summary>One building, a chair placed 4x upright (yaw 0/45/90/30) + 1x tilted, one door.</summary>
        private string WriteInstanceMap(string name)
        {
            string inputDir = Path.Combine(_tempRoot, name + "_in");
            Directory.CreateDirectory(inputDir);
            foreach (var a in new[] { "bld_main", "prop_chair", "v_door_01" })
            {
                File.WriteAllBytes(Path.Combine(inputDir, a + ".ydr"), TestFixtures.CreateSampleCubeYdrRsc7("tex_" + a));
                File.WriteAllBytes(Path.Combine(inputDir, a + ".ytd"), TestFixtures.CreateSampleYtdRsc7("tex_" + a));
            }
            var ci = System.Globalization.CultureInfo.InvariantCulture;
            string Ent(string arch, float x, float y, Quaternion q) => $@"
    <Item type=""CEntityDef"">
      <archetypeName>{arch}</archetypeName>
      <position x=""{x.ToString(ci)}"" y=""{y.ToString(ci)}"" z=""20.0"" />
      <rotation x=""{q.X.ToString(ci)}"" y=""{q.Y.ToString(ci)}"" z=""{q.Z.ToString(ci)}"" w=""{q.W.ToString(ci)}"" />
      <scaleXY value=""1.0"" /><scaleZ value=""1.0"" />
      <lodLevel>LODTYPES_DEPTH_HD</lodLevel>
    </Item>";
            Quaternion Yaw(float deg) => Quaternion.CreateFromAxisAngle(Vector3.UnitZ, deg * (float)Math.PI / 180f);
            string items = Ent("bld_main", 1000, -500, Quaternion.Identity) +
                           Ent("prop_chair", 1003, -500, Yaw(0)) + Ent("prop_chair", 1006, -500, Yaw(45)) +
                           Ent("prop_chair", 1009, -500, Yaw(90)) + Ent("prop_chair", 1012, -500, Yaw(30)) +
                           Ent("prop_chair", 1015, -500, Quaternion.CreateFromAxisAngle(Vector3.UnitX, 0.5f)) +
                           Ent("v_door_01", 1000, -497, Yaw(0));
            File.WriteAllText(Path.Combine(inputDir, name + ".ymap"), $@"<?xml version=""1.0"" encoding=""UTF-8""?>
<CMapData><name>{name}</name><entities>{items}
</entities></CMapData>");
            return inputDir;
        }

        [Fact]
        public void YmapClusters_DoorsAndRepeatedPropsAreInstanced_TiltedStayMerged_VerticesInPlace()
        {
            string inputDir = WriteInstanceMap("inst");
            string outDir = Path.Combine(_tempRoot, "inst_out");
            var cfg = new ConversionConfig { AllowTextureStandIns = true, SkipStandaloneTexturesAndCollisions = true, EnableCache = false, GenerateLodModels = false };
            var r = BatchConverter.Run(inputDir, outDir, cfg, dryRun: false);
            Assert.Equal(0, r.Failed);
            var parts = r.Assets.Where(a => a.YmapMergedChunk).ToList();
            var log = string.Join("\n", parts.SelectMany(p => p.Logs));

            // small map (auto preset) -> 1 merged cluster with the building + the tilted chair; chair and door instanced
            var merged = parts.Where(p => !p.Logs.Any(l => l.StartsWith("Instanced model"))).ToList();
            var inst = parts.Except(merged).ToList();
            Assert.Single(merged);
            Assert.Equal(2, merged[0].YmapEntityCount);
            Assert.Equal(2, inst.Count);
            Assert.Contains("auto -> small", log);
            var chair = inst.Single(p => p.AssetName.Contains("prop_chair"));
            var door = inst.Single(p => p.AssetName.Contains("v_door_01"));
            Assert.Equal(4, chair.YmapEntityCount);
            Assert.Equal(1, door.YmapEntityCount);
            Assert.Contains("name contains 'door'", string.Join("\n", door.Logs));

            // instanced DFF: pivot at the model origin (unit cube around 0), not at a world position
            var cb = DffReader.ReadAndValidate(chair.DffPath).OverallBounds;
            Assert.True(cb.Min.Length() < 0.9f && cb.Max.Length() < 0.9f, $"{cb.Min} {cb.Max}");

            // sampled source vertices are at their world position in every output (merged and instanced)
            foreach (var p in parts)
            {
                var chk = p.Logs.Single(l => l.StartsWith("Vertex check:"));
                var m = System.Text.RegularExpressions.Regex.Match(chk, @"(\d+)/(\d+) sampled");
                Assert.True(m.Success && m.Groups[1].Value == m.Groups[2].Value && int.Parse(m.Groups[2].Value) > 0, $"{p.AssetName}: {chk}");
            }

            // loader: one object per placement with its yaw; world AABB of each placed chair = rotated unit cube
            string resDir = Path.GetDirectoryName(Directory.GetFiles(outDir, "client.lua", SearchOption.AllDirectories).Single());
            string lua = File.ReadAllText(Path.Combine(resDir, "client.lua"));
            new MoonSharp.Interpreter.Script().LoadString(lua);
            Assert.Contains("local spots = c.inst or", lua);
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(resDir, "objects.json")));
            var chairObj = doc.RootElement.GetProperty("objects").EnumerateArray().Single(o => o.GetProperty("name").GetString().Contains("prop_chair"));
            var placements = chairObj.GetProperty("placements").EnumerateArray().Select(a => a.EnumerateArray().Select(v => v.GetSingle()).ToArray()).ToList();
            Assert.Equal(4, placements.Count);
            var dffVerts = DffReader.ReadAndValidate(chair.DffPath).Geometries.SelectMany(g => g.Vertices).Select(v => v.Position).ToList();
            var expectedYaw = new Dictionary<float, float> { [1003] = 0, [1006] = 45, [1009] = 90, [1012] = 30 };
            foreach (var pl in placements)
            {
                float yaw = expectedYaw[(float)Math.Round(pl[0])];
                Assert.True(Math.Abs(Math.Abs(pl[3]) - yaw) < 0.05f, $"x {pl[0]}: rz {pl[3]} expected +-{yaw}");
                var rot = Matrix4x4.CreateRotationZ(pl[3] * (float)Math.PI / 180f);
                var w = dffVerts.Select(v => Vector3.Transform(v, rot) + new Vector3(pl[0], pl[1], pl[2])).ToList();
                float half = 0.5f * ((float)Math.Abs(Math.Cos(yaw * Math.PI / 180)) + (float)Math.Abs(Math.Sin(yaw * Math.PI / 180)));
                Assert.True(Math.Abs(w.Max(v => v.X) - pl[0] - half) < 0.01f && Math.Abs(w.Min(v => v.Z) - 19.5f) < 0.01f, $"x {pl[0]} yaw {yaw}");
            }

            // cluster report lists both kinds
            string report = File.ReadAllText(Directory.GetFiles(outDir, "*_clusters.txt", SearchOption.AllDirectories).Single());
            Assert.Contains("merged", report);
            Assert.Contains("instanced", report);
            Assert.Contains("repeated prop (4 placements)", report);
        }

        [Theory]
        [InlineData(YmapClusterPreset.Auto, 0f, 1, 1)]
        [InlineData(YmapClusterPreset.Small, 0f, 1, 1)]
        [InlineData(YmapClusterPreset.Medium, 0f, 2, 2)]
        [InlineData(YmapClusterPreset.Small, 20f, 3, 9)]   // user cluster radius override: limits still tile it
        public void YmapClusterPresets_ChooseClusterCount_LimitsStillApply(YmapClusterPreset preset, float radius, int minChunks, int maxChunks)
        {
            string inputDir = WriteSpreadMap("preset_" + preset + radius, 12f); // 9 cubes over 97 m
            string outDir = Path.Combine(_tempRoot, "preset_out_" + preset + radius);
            var cfg = new ConversionConfig { AllowTextureStandIns = true, ClusterPreset = preset, InstanceRepeatedProps = false, SkipStandaloneTexturesAndCollisions = true, EnableCache = false, GenerateLodModels = false };
            if (radius > 0) cfg.MaxChunkRadius = radius;
            var r = BatchConverter.Run(inputDir, outDir, cfg, dryRun: false);
            Assert.Equal(0, r.Failed);
            var chunks = r.Assets.Where(a => a.YmapMergedChunk).ToList();
            Assert.InRange(chunks.Count, minChunks, maxChunks);
            Assert.Equal(9, chunks.Sum(c => c.YmapEntityCount));
            if (radius > 0) Assert.All(chunks, c => Assert.True(c.Streaming.BoundingRadius <= radius, $"{c.AssetName} radius {c.Streaming.BoundingRadius}"));
        }

        // ---------- 8.6 collision ----------

        /// <summary>A hollow room as a world-space map YBN: composite of translated box children (floor, roof, 3 walls,
        /// south wall in two halves around a 1.0 m doorway, lintel). Interior x -4..4, y -3..3, z 0..3 around <paramref name="o"/>.</summary>
        internal static byte[] CreateRoomYbn(Vector3 o, int materialType)
        {
            var ci = System.Globalization.CultureInfo.InvariantCulture;
            string Box(Vector3 min, Vector3 max)
            {
                var c = (min + max) * 0.5f + o; var h = (max - min) * 0.5f;
                return $@"
   <Item type=""Box"">
    <BoxMin x=""{(-h.X).ToString(ci)}"" y=""{(-h.Y).ToString(ci)}"" z=""{(-h.Z).ToString(ci)}"" />
    <BoxMax x=""{h.X.ToString(ci)}"" y=""{h.Y.ToString(ci)}"" z=""{h.Z.ToString(ci)}"" />
    <BoxCenter x=""0"" y=""0"" z=""0"" />
    <SphereCenter x=""0"" y=""0"" z=""0"" />
    <SphereRadius value=""{h.Length().ToString(ci)}"" />
    <Margin value=""0.005"" />
    <MaterialIndex value=""{materialType}"" />
    <CompositeTransform>
     1 0 0 0
     0 1 0 0
     0 0 1 0
     {c.X.ToString(ci)} {c.Y.ToString(ci)} {c.Z.ToString(ci)} 1
    </CompositeTransform>
   </Item>";
            }
            string children =
                Box(new Vector3(-4.2f, -3.2f, -0.2f), new Vector3(4.2f, 3.2f, 0f)) +   // floor
                Box(new Vector3(-4.2f, -3.2f, 3f), new Vector3(4.2f, 3.2f, 3.2f)) +     // roof
                Box(new Vector3(-4.2f, 3f, 0f), new Vector3(4.2f, 3.2f, 3f)) +          // north
                Box(new Vector3(4f, -3f, 0f), new Vector3(4.2f, 3f, 3f)) +              // east
                Box(new Vector3(-4.2f, -3f, 0f), new Vector3(-4f, 3f, 3f)) +            // west
                Box(new Vector3(-4.2f, -3.2f, 0f), new Vector3(-0.5f, -3f, 3f)) +       // south, left of the door
                Box(new Vector3(0.5f, -3.2f, 0f), new Vector3(4.2f, -3f, 3f)) +         // south, right of the door
                Box(new Vector3(-0.5f, -3.2f, 2.1f), new Vector3(0.5f, -3f, 3f));       // lintel
            string xml = $@"<?xml version=""1.0"" encoding=""UTF-8""?>
<BoundsFile>
 <Bounds type=""Composite"">
  <BoxMin x=""{(o.X - 4.2f).ToString(ci)}"" y=""{(o.Y - 3.2f).ToString(ci)}"" z=""{(o.Z - 0.2f).ToString(ci)}"" />
  <BoxMax x=""{(o.X + 4.2f).ToString(ci)}"" y=""{(o.Y + 3.2f).ToString(ci)}"" z=""{(o.Z + 3.2f).ToString(ci)}"" />
  <BoxCenter x=""{o.X.ToString(ci)}"" y=""{o.Y.ToString(ci)}"" z=""{(o.Z + 1.5f).ToString(ci)}"" />
  <SphereCenter x=""{o.X.ToString(ci)}"" y=""{o.Y.ToString(ci)}"" z=""{(o.Z + 1.5f).ToString(ci)}"" />
  <SphereRadius value=""6"" />
  <Margin value=""0.005"" />
  <Children>{children}
  </Children>
 </Bounds>
</BoundsFile>";
            return XmlYbn.GetYbn(xml).Save();
        }

        private static void AssertHollowRoomWithOpenDoor(GTA5toMTA.Core.RenderWare.ColModelData col, Vector3 centre)
        {
            Assert.False(ColRaycast.InsideSolid(col, centre), "room centre is inside a solid primitive");
            Assert.InRange(ColRaycast.Cast(col, centre, Vector3.UnitY) ?? -1f, 2.9f, 3.1f);   // north wall
            Assert.InRange(ColRaycast.Cast(col, centre, Vector3.UnitX) ?? -1f, 3.9f, 4.1f);   // east wall
            Assert.InRange(ColRaycast.Cast(col, centre, -Vector3.UnitZ) ?? -1f, 0.9f, 1.1f);  // floor (centre at z = 1)
            // walking out through the doorway: ped width (+-0.35 m) at knee and head height, nothing in the way
            foreach (float x in new[] { -0.35f, 0f, 0.35f })
                foreach (float z in new[] { -0.5f, 0.7f })
                    Assert.Null(ColRaycast.Cast(col, centre + new Vector3(x, 0, z), -Vector3.UnitY, 10f));
            // beside the doorway the south wall is solid
            Assert.NotNull(ColRaycast.Cast(col, centre + new Vector3(2f, 0, 0), -Vector3.UnitY, 10f));
        }

        [Fact]
        public void MapYbn_CompositeChildTransforms_RoomStaysHollow_DoorOpen()
        {
            var o = new Vector3(1000, -500, 20);
            var ybn = new YbnFile();
            ybn.Load(CreateRoomYbn(o, 55));
            var set = GTA5toMTA.Core.Collision.ColConverter.CollectPrimitives(ybn.Bounds, Matrix4x4.Identity);
            Assert.Equal(8, set.Boxes.Count);
            var b = set.ComputeBounds();
            Assert.True(Math.Abs(b.Min.X - (o.X - 4.2f)) < 0.01f && Math.Abs(b.Max.Y - (o.Y + 3.2f)) < 0.01f, $"{b.Min} {b.Max}"); // child translations applied
            Assert.All(set.Boxes, x => Assert.Equal(55, x.GtaType));

            // into a chunk whose pivot is the room centre: COL3 is local, nothing clamped
            var warn = new List<string>();
            var col = GTA5toMTA.Core.Collision.ColConverter.ToColModel(set, Matrix4x4.CreateTranslation(-(o + new Vector3(0, 0, 1.5f))), "room", null, warn);
            Assert.Empty(warn);
            AssertHollowRoomWithOpenDoor(col, new Vector3(0, 0, -0.5f));

            // the old path: world coordinates straight into COL3 are clamped to +-255.9 (the fury2_col.col defect)
            var clamped = GTA5toMTA.Core.Collision.ColConverter.ToColModel(set, Matrix4x4.Identity, "room_world", null, warn);
            Assert.Contains(warn, w => w.Contains("outside the COL3 range"));
            Assert.True(clamped.Bounds.Max.X <= 255.9f);
        }

        [Fact]
        public void YmapMerge_UsesMapYbn_InsteadOfSolidFallbackBox()
        {
            string inputDir = Path.Combine(_tempRoot, "room_in");
            Directory.CreateDirectory(inputDir);
            // the room's render model: an 8 x 6 x 3 m cube-ish prop with no YBN of its own (scaled unit cube)
            File.WriteAllBytes(Path.Combine(inputDir, "room_shell.ydr"), TestFixtures.CreateSampleCubeYdrRsc7("room_tex"));
            File.WriteAllBytes(Path.Combine(inputDir, "room_shell.ytd"), TestFixtures.CreateSampleYtdRsc7("room_tex"));
            File.WriteAllBytes(Path.Combine(inputDir, "room_col.ybn"), CreateRoomYbn(new Vector3(1000, -500, 20), 55));
            File.WriteAllText(Path.Combine(inputDir, "room.ymap"), @"<?xml version=""1.0"" encoding=""UTF-8""?>
<CMapData><name>room</name><entities>
    <Item type=""CEntityDef"">
      <archetypeName>room_shell</archetypeName>
      <position x=""1000"" y=""-500"" z=""21.5"" />
      <rotation x=""0.0"" y=""0.0"" z=""0.0"" w=""1.0"" />
      <scaleXY value=""8.0"" /><scaleZ value=""3.0"" />
      <lodLevel>LODTYPES_DEPTH_HD</lodLevel>
    </Item>
</entities></CMapData>");
            string outDir = Path.Combine(_tempRoot, "room_out");
            var cfg = new ConversionConfig { AllowTextureStandIns = true, SkipStandaloneTexturesAndCollisions = false, EnableCache = false, GenerateLodModels = false, CollisionMode = CollisionMode.YbnOrBox };
            var r = BatchConverter.Run(inputDir, outDir, cfg, dryRun: false);
            Assert.Equal(0, r.Failed);
            var chunk = r.Assets.Single(a => a.YmapMergedChunk);
            Assert.Contains(chunk.Logs, l => l.Contains("Map collision: 'room_col.ybn'"));
            Assert.Contains(chunk.Logs, l => l.Contains("use the map YBN instead of a generated box"));
            Assert.DoesNotContain(chunk.Warnings, w => w.StartsWith("No YBN/embedded collision found"));
            var summary = GTA5toMTA.Core.RenderWare.Col3Reader.ReadAndValidate(chunk.ColPath);
            Assert.Equal(8, summary.BoxCount);                 // the 8 room boxes, no 9th solid fallback box
            Assert.InRange(summary.Bounds.Min.X, -4.3f, -4.1f); // local to the chunk pivot, not clamped world coordinates
            Assert.True(File.Exists(chunk.ColPath + ".obj"));
            // the map YBN is consumed by the merge, not also written as a broken standalone world-space .col
            Assert.DoesNotContain(r.Assets, a => a.AssetName == "room_col");
        }

        /// <summary>Room shell (one connected mesh, 1.0 m doorway in the south wall), a door leaf in the doorway,
        /// a small box prop and a table.</summary>
        private static MeshData CreateRoomRenderMesh()
        {
            var m = new MeshData();
            m.Materials.Add(new MeshMaterial { Name = "wall" });
            void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d)
            {
                int i = m.Vertices.Count;
                foreach (var p in new[] { a, b, c, d }) m.Vertices.Add(new MeshVertex { Position = p, Normal = Vector3.UnitZ });
                m.Triangles.Add(new MeshTriangle(i, i + 1, i + 2, 0));
                m.Triangles.Add(new MeshTriangle(i, i + 2, i + 3, 0));
            }
            void BoxMesh(Vector3 lo, Vector3 hi)
            {
                Vector3 P(int k) => new Vector3((k & 4) != 0 ? hi.X : lo.X, (k & 2) != 0 ? hi.Y : lo.Y, (k & 1) != 0 ? hi.Z : lo.Z);
                foreach (var q in new[] { new[] { 0, 2, 3, 1 }, new[] { 4, 5, 7, 6 }, new[] { 0, 1, 5, 4 }, new[] { 2, 6, 7, 3 }, new[] { 0, 4, 6, 2 }, new[] { 1, 3, 7, 5 } })
                    Quad(P(q[0]), P(q[1]), P(q[2]), P(q[3]));
            }
            Quad(new Vector3(-4, -3, 0), new Vector3(4, -3, 0), new Vector3(4, 3, 0), new Vector3(-4, 3, 0));   // floor
            Quad(new Vector3(-4, 3, 0), new Vector3(4, 3, 0), new Vector3(4, 3, 3), new Vector3(-4, 3, 3));     // north
            Quad(new Vector3(4, -3, 0), new Vector3(4, 3, 0), new Vector3(4, 3, 3), new Vector3(4, -3, 3));     // east
            Quad(new Vector3(-4, -3, 0), new Vector3(-4, 3, 0), new Vector3(-4, 3, 3), new Vector3(-4, -3, 3)); // west
            Quad(new Vector3(-4, -3, 0), new Vector3(-0.5f, -3, 0), new Vector3(-0.5f, -3, 3), new Vector3(-4, -3, 3)); // south left
            Quad(new Vector3(0.5f, -3, 0), new Vector3(4, -3, 0), new Vector3(4, -3, 3), new Vector3(0.5f, -3, 3));     // south right
            Quad(new Vector3(-0.5f, -3, 2.1f), new Vector3(0.5f, -3, 2.1f), new Vector3(0.5f, -3, 3), new Vector3(-0.5f, -3, 3)); // lintel
            Quad(new Vector3(-0.5f, -3, 3), new Vector3(0.5f, -3, 3), new Vector3(0.5f, 3, 3), new Vector3(-0.5f, 3, 3));        // roof strip joining lintel
            BoxMesh(new Vector3(-0.45f, -3.02f, 0.02f), new Vector3(0.45f, -2.98f, 2.07f)); // door leaf
            BoxMesh(new Vector3(2f, 2f, 0f), new Vector3(2.3f, 2.3f, 0.3f));               // small prop
            BoxMesh(new Vector3(-3f, 0f, 0f), new Vector3(-1.5f, 0.8f, 0.75f));             // table
            return m;
        }

        [Fact]
        public void RenderMeshCollision_KeepsShellHollow_DropsSmallPropsAndDoorLeaf()
        {
            var mesh = CreateRoomRenderMesh();
            var cfg = new ConversionConfig();
            var col = RenderMeshCollision.Build(mesh, "room_mesh", cfg, out var log);
            Assert.Contains("1 small part(s)", log);
            Assert.Contains("1 door leaf", log);
            Assert.Empty(col.Boxes);
            AssertHollowRoomWithOpenDoor(col, new Vector3(0, 0, 1f));
            Assert.NotNull(ColRaycast.Cast(col, new Vector3(-2.2f, 0.4f, 2f), -Vector3.UnitZ)); // the table is kept
            Assert.Empty(ColChecks.Limits(col));

            // without door-leaf removal the doorway would be shut
            var shut = RenderMeshCollision.Build(mesh, "room_mesh", new ConversionConfig { DoorwayMinWidth = 5f }, out _);
            Assert.NotNull(ColRaycast.Cast(shut, new Vector3(0, 0, 1f), -Vector3.UnitY, 10f));

            // through ColConverter: Auto picks the mesh for the room and a box for a 1 m cube; Box mode is solid
            var auto = GTA5toMTA.Core.Collision.ColConverter.Convert(null, mesh, "room", new ConversionConfig { CollisionMode = CollisionMode.YbnOrAuto }, new List<string>());
            Assert.True(auto.IsFallback);
            Assert.Empty(auto.Boxes);
            var box = GTA5toMTA.Core.Collision.ColConverter.Convert(null, mesh, "room", new ConversionConfig { CollisionMode = CollisionMode.YbnOrBox }, new List<string>());
            Assert.True(ColRaycast.InsideSolid(box, new Vector3(0, 0, 1f))); // the defect a box fallback causes
            var cube = TestFixtures.CreateTestCube(0.5f, invertWinding: false, texName: "t");
            Assert.Single(GTA5toMTA.Core.Collision.ColConverter.Convert(null, cube, "cube", new ConversionConfig(), new List<string>()).Boxes);

            string obj = Path.Combine(_tempRoot, "room.col.obj");
            ColChecks.WriteObj(col, obj);
            Assert.Contains("f ", File.ReadAllText(obj));
        }

        [Fact]
        public void SurfaceMapper_MapsByMaterialsDatName_OverridesWin_UnknownIsDefault()
        {
            string dat = "# header line\n" +
                         "DEFAULT          0 0 0 0 0 0 0 0 0 0 0\n" +
                         "CONCRETE         0 0 0 0 0 0 0 0 0 0 0\n" +
                         "GLASS_BULLETPROOF 0 0 0 0 0 0 0 0 0 0\n" +
                         "CARPET_SOLID     0 0 0 0 0 0 0 0 0 0 0\n" +
                         "WOOD_FLOOR_DUSTY 0 0 0 0 0 0 0 0 0 0 0\n" +
                         "METAL_SOLID_SMALL 0 0 0 0 0 0 0 0 0 0\n";
            var names = SurfaceMapper.ParseMaterialsDat(dat);
            Assert.Equal(new[] { "DEFAULT", "CONCRETE", "GLASS_BULLETPROOF", "CARPET_SOLID", "WOOD_FLOOR_DUSTY", "METAL_SOLID_SMALL" }, names);
            var m = new SurfaceMapper(names, new Dictionary<string, int> { ["CARPET_SOLID"] = 163, ["5"] = 162 });
            Assert.Equal(0, m.Map(0));
            Assert.Equal(89, m.Map(1));   // Concrete
            Assert.Equal(175, m.Map(2));  // Unbreakable Glass
            Assert.Equal(163, m.Map(3));  // override by name
            Assert.Equal(72, m.Map(4));   // Floorboard
            Assert.Equal(162, m.Map(5));  // override by index
            Assert.Equal(0, m.Map(99));   // no such row
            Assert.Contains("CONCRETE", m.Summary());

            var none = new SurfaceMapper();
            Assert.Equal(0, none.Map(55));
            Assert.Contains("materials.dat", none.Summary());
        }

        // ---------- 8.7 model ID registry ----------

        [Fact]
        public void ModelIdRegistry_PoolsPinsConflictsAndPersistence()
        {
            string path = Path.Combine(_tempRoot, "ids", "model_ids.json");
            var reg = ModelIdRegistry.Load(path);
            Assert.Null(reg.Assign("no_pool"));                // no pools: engineRequestModel
            reg.Free("no_pool");
            reg.Pools.Add(new ModelIdRegistry.Pool { From = 1337, To = 1339 });
            reg.Pin("pinned", 1338);
            Assert.Equal(1337, reg.Assign("a"));
            Assert.Equal(1339, reg.Assign("b"));               // 1338 is taken by the pin, never reused
            Assert.Equal(1337, reg.Assign("a"));               // stable
            var full = Assert.Throws<InvalidOperationException>(() => reg.Assign("c"));
            Assert.Contains("pools are full", full.Message);
            var clash = Assert.Throws<InvalidOperationException>(() => reg.Pin("other", 1337));
            Assert.Contains("already belongs to 'a'", clash.Message);
            reg.Save();

            var again = ModelIdRegistry.Load(path);           // persisted
            Assert.Equal(1338, again.Models["PINNED"].Id);    // names are case-insensitive
            Assert.True(again.Models["pinned"].Pinned);
            Assert.True(again.Free("b"));
            Assert.Equal(1339, again.Assign("c"));             // a freed ID can be given out again

            // a hand-edited file with a duplicate is an error; vehicle IDs and stale names are warnings
            again.Models["dup"] = new ModelIdRegistry.Entry { Id = 1337 };
            again.Models["car"] = new ModelIdRegistry.Entry { Id = 411, Pinned = true };
            var (errors, warnings) = again.Check(new[] { "a", "pinned", "c", "dup", "car" });
            Assert.Contains(errors, e => e.Contains("1337") && e.Contains("dup"));
            Assert.Contains(warnings, w => w.Contains("411") && w.Contains("vehicle"));
        }

        [Fact]
        public void MtaLoader_UsesRegistryIds_AndWritesObjectList()
        {
            string inputDir = WriteSpreadMap("reg", 12f);
            string regPath = Path.Combine(_tempRoot, "reg_ids.json");
            var seed = ModelIdRegistry.Load(regPath);
            seed.Pools.Add(new ModelIdRegistry.Pool { From = 1337, To = 1400 });
            seed.Pin("reg_part2", 1390);
            seed.Save();
            string outDir = Path.Combine(_tempRoot, "reg_out");
            var cfg = new ConversionConfig { AllowTextureStandIns = true, YmapMergeTargetChunks = 3, ClusterPreset = YmapClusterPreset.Manual, InstanceRepeatedProps = false, SkipStandaloneTexturesAndCollisions = true, EnableCache = false, GenerateLodModels = false, ModelIdRegistryPath = regPath };
            var r = BatchConverter.Run(inputDir, outDir, cfg, dryRun: false);
            Assert.Equal(0, r.Failed);
            string resDir = Path.GetDirectoryName(Directory.GetFiles(outDir, "client.lua", SearchOption.AllDirectories).Single());
            string lua = File.ReadAllText(Path.Combine(resDir, "client.lua"));
            Assert.Contains("name = \"reg_part2\"", lua);
            Assert.Matches(@"name = ""reg_part2""[^\n]*id = 1390", lua);
            Assert.Matches(@"name = ""reg_part1""[^\n]*id = 1337", lua);
            Assert.Contains("engineRestoreModel(id)", lua);
            new MoonSharp.Interpreter.Script().LoadString(lua);
            var names = GTA5toMTA.Cli.IdsCommand.NamesInOutput(outDir).ToList();
            Assert.Equal(3, names.Count);
            var reg = ModelIdRegistry.Load(regPath);
            Assert.Equal(3, reg.Models.Count);
            Assert.Empty(reg.Check(names).Errors);
        }

        [Fact]
        public void StreamingPlanner_DistancesFromRadius_WarnsOnFarPivotAndOversize()
        {
            var cfg = new ConversionConfig();
            Assert.Equal(cfg.MinDrawDistance, StreamingPlanner.HdDistance(2f, cfg));
            Assert.Equal(150f, StreamingPlanner.HdDistance(50f, cfg), 0.01f);
            Assert.Equal(cfg.HdDrawDistance, StreamingPlanner.HdDistance(500f, cfg));
            Assert.Equal(300f, StreamingPlanner.LodDistance(80f, 170f, cfg), 0.01f);

            // a 10 m box whose geometry sits 60 m from the pivot
            var mesh = new MeshData();
            foreach (var x in new[] { 55f, 65f })
                foreach (var y in new[] { -5f, 5f })
                    mesh.Vertices.Add(new MeshVertex { Position = new Vector3(x, y, 0) });
            mesh.Triangles.Add(new MeshTriangle(0, 1, 2, 0));
            var warn = new List<string>();
            var info = StreamingPlanner.Plan(mesh, null, cfg, "far_pivot", warn);
            Assert.Equal(60f, info.PivotOffset[0], 0.01f);
            Assert.Contains(warn, w => w.Contains("far_pivot") && w.Contains("pivot is 60"));

            // radius above the cap
            var big = new MeshData();
            big.Vertices.Add(new MeshVertex { Position = new Vector3(-300, 0, 0) });
            big.Vertices.Add(new MeshVertex { Position = new Vector3(300, 0, 0) });
            warn.Clear();
            StreamingPlanner.Plan(big, null, cfg, "huge", warn);
            Assert.Contains(warn, w => w.Contains("above MaxChunkRadius"));
            Assert.Contains(warn, w => w.Contains("not below its draw distance"));
        }
    }
}
