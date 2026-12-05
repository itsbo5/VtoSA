using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Xml.Linq;
using CodeWalker.GameFiles;
using GTA5toMTA.Core.Config;
using GTA5toMTA.Core.Lighting;
using GTA5toMTA.Core.Mesh;
using GTA5toMTA.Core.Pipeline;
using GTA5toMTA.Core.RenderWare;
using Xunit;

namespace GTA5toMTA.Tests
{
    public class Stage4LightingTests : IDisposable
    {
        private readonly string _tempRoot;

        public Stage4LightingTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), "gta5tomta_stage4_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempRoot);
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempRoot, true); } catch { }
        }

        // ---------- helpers ----------

        /// <summary>Horizontal grid (normals up) of size x size metres at height z, cells of 'cell' metres.</summary>
        private static void AddGrid(MeshData m, float size, float cell, float z, int mat, bool facingDown = false)
        {
            int n = (int)Math.Round(size / cell);
            int baseIdx = m.Vertices.Count;
            for (int y = 0; y <= n; y++)
                for (int x = 0; x <= n; x++)
                    m.Vertices.Add(new MeshVertex
                    {
                        Position = new Vector3(x * cell - size / 2, y * cell - size / 2, z),
                        Normal = facingDown ? -Vector3.UnitZ : Vector3.UnitZ,
                        Uv = new Vector2(x / (float)n, y / (float)n),
                        Color = RgbaColor.White,
                        NightColor = RgbaColor.White
                    });
            for (int y = 0; y < n; y++)
                for (int x = 0; x < n; x++)
                {
                    int i0 = baseIdx + y * (n + 1) + x, i1 = i0 + 1, i2 = i0 + n + 1, i3 = i2 + 1;
                    if (facingDown)
                    {
                        m.Triangles.Add(new MeshTriangle(i0, i2, i1, mat));
                        m.Triangles.Add(new MeshTriangle(i1, i2, i3, mat));
                    }
                    else
                    {
                        m.Triangles.Add(new MeshTriangle(i0, i1, i2, mat));
                        m.Triangles.Add(new MeshTriangle(i1, i3, i2, mat));
                    }
                }
        }

        private static MeshData NewMesh(int materials = 1)
        {
            var m = new MeshData { HasNormals = true, HasTexCoords = true };
            for (int i = 0; i < materials; i++) m.Materials.Add(new MeshMaterial { Name = "m" + i, SourceShaderName = "normal_spec" });
            return m;
        }

        private static int NearestVertex(MeshData m, Vector3 p, Vector3? normal = null)
        {
            int best = -1; float bd = float.MaxValue;
            for (int i = 0; i < m.Vertices.Count; i++)
            {
                if (normal.HasValue && Vector3.Dot(m.Vertices[i].Normal, normal.Value) < 0.9f) continue;
                float d = (m.Vertices[i].Position - p).LengthSquared();
                if (d < bd) { bd = d; best = i; }
            }
            return best;
        }

        private static int Luma(RgbaColor c) => VertexLightBaker.Luma(c);

        // ---------- baker ----------

        [Fact]
        public void Baker_OverhangLowersDayLight_AndStaysInSaRange()
        {
            var m = NewMesh();
            AddGrid(m, 10f, 0.5f, 0f, 0);
            // 4 x 10 m roof slab 1.5 m above the floor's +X half, facing down
            int baseIdx = m.Vertices.Count;
            foreach (var p in new[] { new Vector3(1, -5, 1.5f), new Vector3(5, -5, 1.5f), new Vector3(1, 5, 1.5f), new Vector3(5, 5, 1.5f) })
                m.Vertices.Add(new MeshVertex { Position = p, Normal = -Vector3.UnitZ, Color = RgbaColor.White, NightColor = RgbaColor.White });
            m.Triangles.Add(new MeshTriangle(baseIdx, baseIdx + 2, baseIdx + 1, 0));
            m.Triangles.Add(new MeshTriangle(baseIdx + 1, baseIdx + 2, baseIdx + 3, 0));

            var s = new LightBakeSettings { SunDirection = new Vector3(0.2f, 0.1f, 1f) };
            VertexLightBaker.Bake(m, null, s);

            int open = Luma(m.Vertices[NearestVertex(m, new Vector3(-3, 0, 0), Vector3.UnitZ)].Color);
            int covered = Luma(m.Vertices[NearestVertex(m, new Vector3(3, 0, 0), Vector3.UnitZ)].Color);
            Assert.True(covered < open - 40, $"covered {covered} should be well below open {open}");
            Assert.InRange(open, 150, 205);
            Assert.True(m.Vertices.All(v => Luma(v.Color) >= 55 && Luma(v.Color) <= 205), "day prelit must stay within ~60..200");
            Assert.True(m.HasNightVertexColors);
            // night is darker than day and bluish (B >= R)
            var nOpen = m.Vertices[NearestVertex(m, new Vector3(-3, 0, 0), Vector3.UnitZ)].NightColor;
            Assert.True(Luma(nOpen) < open * 0.5);
            Assert.True(nOpen.B >= nOpen.R);
        }

        [Fact]
        public void Baker_SunFacingSideIsBrighter()
        {
            var cube = TestFixtures.CreateTestCube(1f);
            cube.Materials[0].SourceShaderName = "default";
            VertexLightBaker.Bake(cube, null, new LightBakeSettings { SunDirection = new Vector3(1f, 0f, 0.3f), AoRays = 8 });
            int px = Luma(cube.Vertices[NearestVertex(cube, new Vector3(1, 0, 0), Vector3.UnitX)].Color);
            int nx = Luma(cube.Vertices[NearestVertex(cube, new Vector3(-1, 0, 0), -Vector3.UnitX)].Color);
            Assert.True(px > nx + 30, $"sun side {px} vs shade side {nx}");
        }

        [Fact]
        public void Baker_NightLightRaisesNearbyNightColour_AndIsBlockedByWalls()
        {
            var m = NewMesh();
            AddGrid(m, 20f, 0.5f, 0f, 0);
            // wall at x = 0 (from y -10..10, z 0..4), double-sided occluder between light and the -X side
            int b = m.Vertices.Count;
            foreach (var p in new[] { new Vector3(0, -10, 0), new Vector3(0, 10, 0), new Vector3(0, -10, 4), new Vector3(0, 10, 4) })
                m.Vertices.Add(new MeshVertex { Position = p, Normal = Vector3.UnitX, Color = RgbaColor.White, NightColor = RgbaColor.White });
            m.Triangles.Add(new MeshTriangle(b, b + 1, b + 2, 0));
            m.Triangles.Add(new MeshTriangle(b + 1, b + 3, b + 2, 0));

            var light = new SceneLight { Position = new Vector3(3, 0, 1.5f), Color = new Vector3(1f, 0.8f, 0.5f), Range = 8f, Intensity = 4f };
            var stats = VertexLightBaker.Bake(m, new[] { light }, new LightBakeSettings());

            int near = Luma(m.Vertices[NearestVertex(m, new Vector3(3, 0, 0), Vector3.UnitZ)].NightColor);
            int far = Luma(m.Vertices[NearestVertex(m, new Vector3(9.5f, 9.5f, 0), Vector3.UnitZ)].NightColor);
            int behindWall = Luma(m.Vertices[NearestVertex(m, new Vector3(-2, 0, 0), Vector3.UnitZ)].NightColor);
            Assert.True(near > far + 80, $"near {near} vs far {far}");
            Assert.True(behindWall < near - 80, $"behind wall {behindWall} vs near {near}");
            var c = m.Vertices[NearestVertex(m, new Vector3(3, 0, 0), Vector3.UnitZ)].NightColor;
            Assert.True(c.R > c.B, "light colour (warm) shows in the night colour");
            Assert.Equal(1, stats.LightsUsed);
            Assert.True(stats.VerticesLitByLocalLights > 0);
        }

        [Fact]
        public void Baker_SpotLightOnlyLightsInsideCone()
        {
            var m = NewMesh();
            AddGrid(m, 20f, 0.5f, 0f, 0);
            var spot = new SceneLight
            {
                Type = SceneLightType.Spot, Position = new Vector3(0, 0, 4), Direction = -Vector3.UnitZ,
                ConeInnerDeg = 15, ConeOuterDeg = 20, Range = 12, Intensity = 6, Color = Vector3.One
            };
            VertexLightBaker.Bake(m, new[] { spot }, new LightBakeSettings());
            int inside = Luma(m.Vertices[NearestVertex(m, new Vector3(0, 0, 0))].NightColor);
            int outside = Luma(m.Vertices[NearestVertex(m, new Vector3(4, 0, 0))].NightColor); // 45 degrees off axis
            Assert.True(inside > outside + 100, $"inside {inside} outside {outside}");
        }

        [Fact]
        public void Baker_EmissiveMaterialsStayFullBright()
        {
            var m = NewMesh(2);
            m.Materials[1].SourceShaderName = "emissivenight";
            AddGrid(m, 4f, 1f, 0f, 0);
            AddGrid(m, 4f, 1f, 3f, 1);
            var mult = new MeshMaterial { Name = "show", SourceShaderName = "2462058153", EmissiveMultiplier = 10.24f };
            m.Materials.Add(mult);
            AddGrid(m, 2f, 1f, 6f, 2);
            var stats = VertexLightBaker.Bake(m, null, new LightBakeSettings());
            foreach (var t in m.Triangles.Where(t => t.MaterialIndex >= 1))
                foreach (int i in new[] { t.A, t.B, t.C })
                {
                    Assert.Equal(255, Luma(m.Vertices[i].Color));
                    Assert.Equal(255, Luma(m.Vertices[i].NightColor));
                }
            Assert.True(stats.EmissiveVertices > 0);
            Assert.True(VertexLightBaker.IsEmissiveMaterial(new MeshMaterial { SourceShaderName = "emissivestrong" }));
            Assert.False(VertexLightBaker.IsEmissiveMaterial(new MeshMaterial { SourceShaderName = "normal_spec", EmissiveMultiplier = 0.5f }));
        }

        [Fact]
        public void Tessellator_SplitsLitLargeTriangles_WithoutCracks()
        {
            var cube = TestFixtures.CreateTestCube(5f); // 10 m cube, 12 triangles, closed
            var light = new SceneLight { Position = new Vector3(0, 0, 6), Range = 6f };
            int added = LightingTessellator.Tessellate(cube, new[] { light }, 2f, 5000);
            Assert.True(added > 50, $"added {added}");
            // closed mesh: every edge (by position) must be shared by exactly two triangles, i.e. no T-junctions
            var edgeUse = new Dictionary<(Vector3, Vector3), int>();
            foreach (var t in cube.Triangles)
            {
                var p = new[] { cube.Vertices[t.A].Position, cube.Vertices[t.B].Position, cube.Vertices[t.C].Position };
                for (int e = 0; e < 3; e++)
                {
                    var a = Round(p[e]); var b = Round(p[(e + 1) % 3]);
                    var key = Compare(a, b) < 0 ? (a, b) : (b, a);
                    edgeUse[key] = edgeUse.TryGetValue(key, out int c) ? c + 1 : 1;
                }
            }
            Assert.All(edgeUse.Values, v => Assert.Equal(2, v));
            // the top face (in range) got split down to <= 2 m edges; the bottom face (out of range) did not
            float maxTopEdge = 0f;
            foreach (var t in cube.Triangles)
            {
                var a = cube.Vertices[t.A].Position; var b = cube.Vertices[t.B].Position; var c = cube.Vertices[t.C].Position;
                if (a.Z > 4.99f && b.Z > 4.99f && c.Z > 4.99f)
                    maxTopEdge = Math.Max(maxTopEdge, Math.Max((a - b).Length(), Math.Max((b - c).Length(), (c - a).Length())));
            }
            Assert.True(maxTopEdge <= 2.01f, $"top face longest edge {maxTopEdge}");
        }

        private static Vector3 Round(Vector3 v) => new Vector3(MathF.Round(v.X, 3), MathF.Round(v.Y, 3), MathF.Round(v.Z, 3));
        private static int Compare(Vector3 a, Vector3 b) => a.X != b.X ? a.X.CompareTo(b.X) : a.Y != b.Y ? a.Y.CompareTo(b.Y) : a.Z.CompareTo(b.Z);

        // ---------- lights ----------

        [Fact]
        public void TimeFlags_DecodeDayAndNight()
        {
            Assert.Equal((true, true), SceneLight.DecodeTimeFlags(0));
            uint nightOnly = 0; for (int h = 0; h < 24; h++) if (h >= 20 || h <= 5) nightOnly |= 1u << h;
            Assert.Equal((false, true), SceneLight.DecodeTimeFlags(nightOnly));
            Assert.Equal((true, true), SceneLight.DecodeTimeFlags(0xFFFFFF));
            Assert.Equal((true, false), SceneLight.DecodeTimeFlags(1u << 12));
        }

        [Fact]
        public void LightPresets_MatchByHashNameAndWildcard()
        {
            var table = LightPresetTable.CreateDefault();
            // hash seen in a real YMAP (fury2_lights.ymap), name found by brute force
            Assert.Equal(1976979908u, JenkHash.GenHash("prop_wall_light_05a"));
            var p = table.Find(null, 1976979908u);
            Assert.NotNull(p);
            Assert.Equal("prop_wall_light_05a", p.Match);
            Assert.Equal("*wall_light*", table.Find("prop_wall_light_99z", 0).Match);
            Assert.Null(table.Find(null, 12345u));
            Assert.Null(table.Find("prop_bench_01a", JenkHash.GenHash("prop_bench_01a")));

            string path = Path.Combine(_tempRoot, "presets.json");
            File.WriteAllText(path, "{ \"presets\": [ { \"match\": \"prop_bench_01a\", \"color\": [0, 0, 255], \"range\": 3 } ] }");
            var user = LightPresetTable.Load(path);
            var bench = user.Find("prop_bench_01a", 0);
            Assert.NotNull(bench);
            var l = bench.ToLocalLight("bench", "preset");
            Assert.Equal(new Vector3(0, 0, 1), l.Color);
            Assert.Equal(3f, l.Range);
            // round trip of the dump format
            var again = System.Text.Json.JsonSerializer.Deserialize<LightPresetTable>(table.ToJson(),
                new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            Assert.Equal(table.Presets.Count, again.Presets.Count);
        }

        [Fact]
        public void SnapOffSurface_MovesWallLampOutOfTheWall()
        {
            var tris = new List<(Vector3, Vector3, Vector3)>
            {
                (new Vector3(0, -5, 0), new Vector3(0, 5, 0), new Vector3(0, -5, 5)),
                (new Vector3(0, 5, 0), new Vector3(0, 5, 5), new Vector3(0, -5, 5))
            };
            var lamp = new SceneLight { Position = new Vector3(0.05f, 0, 2), SnapOffSurface = true };
            var snapped = VertexLightBaker.SnapLights(new[] { lamp }, tris, out int moved);
            Assert.Equal(1, moved);
            Assert.InRange(snapped[0].Position.X, 0.29f, 0.31f);
            Assert.False(snapped[0].SnapOffSurface);
        }

        [Fact]
        public void Dff_2dfxLightsAndDnPipeline_RoundTrip()
        {
            var cube = TestFixtures.CreateTestCube(1f);
            VertexLightBaker.Bake(cube, null, new LightBakeSettings { AoRays = 4 });
            var light = new SceneLight { Position = new Vector3(0.5f, -0.25f, 1.2f), Color = new Vector3(1f, 0.5f, 0.25f), Range = 9f, CoronaSize = 0.7f, OnAtNight = true, OnAtDay = false };
            byte[] bytes = DffWriter.Build(new[] { cube }, "chunk", false, new[] { LightOutput.To2dfx(light) }, true);
            var info = DffReader.ReadAndValidate(new MemoryStream(bytes));
            Assert.Equal(1, info.TotalLight2dfxCount);
            var l = info.Geometries[0].Lights2dfx.Single();
            Assert.Equal(light.Position, l.Position);
            Assert.Equal(255, l.Color.R); Assert.Equal(128, l.Color.G); Assert.Equal(64, l.Color.B);
            Assert.Equal(9f, l.Range);
            Assert.InRange(l.CoronaSize, 0.699f, 0.701f);
            Assert.Equal(0x41, l.Flags1); // check obstacles + night only
            Assert.Equal(DffWriter.SaBuildingDnPipelineId, info.Atomics.Single().PipelineId);
            Assert.True(info.Geometries[0].HasNightColors);

            // no night colours -> no pipeline plugin; pipeline can be turned off
            var plain = TestFixtures.CreateTestCube(1f);
            var info2 = DffReader.ReadAndValidate(new MemoryStream(DffWriter.Build(new[] { plain }, "p")));
            Assert.Equal(0u, info2.Atomics.Single().PipelineId);
            var info3 = DffReader.ReadAndValidate(new MemoryStream(DffWriter.Build(new[] { cube }, "p", false, null, false)));
            Assert.Equal(0u, info3.Atomics.Single().PipelineId);
            Assert.Equal(0x61, LightOutput.Flags1For(new SceneLight { OnAtDay = true, OnAtNight = true }));
        }

        // ---------- MTA resource ----------

        [Fact]
        public void MtaResourceWriter_WritesValidMetaLuaAndJson()
        {
            string dir = Path.Combine(_tempRoot, "res");
            Directory.CreateDirectory(dir);
            string dff = Path.Combine(dir, "map_part1.dff"), txd = Path.Combine(dir, "map_part1.txd"), lod = Path.Combine(dir, "map_part1_lod.dff");
            File.WriteAllBytes(dff, new byte[] { 1 }); File.WriteAllBytes(txd, new byte[] { 2 }); File.WriteAllBytes(lod, new byte[] { 3 });
            var chunk = new MtaChunkOutput
            {
                Name = "map_part1", DffPath = dff, TxdPath = txd, LodDffPath = lod, Position = new Vector3(100, 200, 10),
                Lights = new List<SceneLight>
                {
                    new SceneLight { Name = "prop_wall_light_05a", Origin = "preset", Position = new Vector3(1, 2, 3), Color = new Vector3(1, 0.5f, 0), Range = 7 },
                    new SceneLight { Name = "spot \"q\"", Type = SceneLightType.Spot, Position = new Vector3(0, 0, 5), Direction = -Vector3.UnitZ, OnAtDay = true }
                },
                EmissiveTextures = new HashSet<string> { "white_led" }
            };
            var cfg = new ConversionConfig { AllowTextureStandIns = true, WriteHlslPack = true };
            string res = MtaResourceWriter.Write(dir, "My Map", new[] { chunk }, cfg);

            Assert.Equal("my_map_mta", Path.GetFileName(res));
            var meta = XDocument.Load(Path.Combine(res, "meta.xml"));
            var files = meta.Root.Elements("file").Select(e => (string)e.Attribute("src")).ToList();
            Assert.Contains("map_part1.dff", files);
            Assert.Contains("map_part1.txd", files);
            Assert.Contains("map_part1_lod.dff", files);
            Assert.Contains(MtaResourceWriter.GlowShaderFile, files);
            Assert.All(files, f => Assert.True(File.Exists(Path.Combine(res, f)), f));
            Assert.Equal("client", (string)meta.Root.Element("script").Attribute("type"));

            string lua = File.ReadAllText(Path.Combine(res, "client.lua"));
            new MoonSharp.Interpreter.Script().LoadString(lua); // throws SyntaxErrorException on invalid Lua
            Assert.Contains("x = 101, y = 202, z = 13", lua); // world = chunk position + local light position
            Assert.Contains("engineRequestModel", lua);
            Assert.Contains("setLowLODElement", lua);
            Assert.Contains("\"white_led\"", lua);

            using (var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(res, "lights.json"))))
            {
                var lights = json.RootElement.GetProperty("lights");
                Assert.Equal(2, lights.GetArrayLength());
                Assert.Equal(101f, lights[0].GetProperty("position")[0].GetSingle());
                Assert.Equal("spot", lights[1].GetProperty("type").GetString());
            }
        }

        // ---------- full pipeline: YMAP with drawable lights, external light props, LOD ----------

        [Fact]
        public void YmapMerge_BakesLights_Writes2dfx_Lod_AndMtaResource()
        {
            string inputDir = Path.Combine(_tempRoot, "ymap_lights_in");
            string outputDir = Path.Combine(_tempRoot, "ymap_lights_out");
            Directory.CreateDirectory(inputDir);

            string lightXml = @" <Lights>
  <Item>
   <Position x=""0"" y=""0"" z=""0.8"" />
   <Colour r=""255"" g=""180"" b=""90"" />
   <Flashiness value=""0"" />
   <Intensity value=""5"" />
   <Flags value=""0"" />
   <BoneId value=""0"" />
   <Type>Point</Type>
   <GroupId value=""0"" />
   <TimeFlags value=""0"" />
   <Falloff value=""6"" />
   <FalloffExponent value=""8"" />
   <CoronaSize value=""0.5"" />
   <CoronaIntensity value=""1"" />
   <Direction x=""0"" y=""0"" z=""-1"" />
   <Tangent x=""1"" y=""0"" z=""0"" />
   <ConeInnerAngle value=""30"" />
   <ConeOuterAngle value=""45"" />
  </Item>
 </Lights>";
            File.WriteAllBytes(Path.Combine(inputDir, "prop_lamp.ydr"), TestFixtures.CreateSampleCubeYdrRsc7("lamp_tex", lightXml));
            File.WriteAllBytes(Path.Combine(inputDir, "prop_lamp.ytd"), TestFixtures.CreateSampleYtdRsc7("lamp_tex"));
            File.WriteAllBytes(Path.Combine(inputDir, "prop_floor.ydr"), TestFixtures.CreateSampleCubeYdrRsc7("floor_tex"));
            File.WriteAllBytes(Path.Combine(inputDir, "prop_floor.ytd"), TestFixtures.CreateSampleYtdRsc7("floor_tex"));

            // the floor cube is scaled to a 24 x 24 m slab (12 huge triangles) -> light tessellation + a LOD model
            string ymapXml = @"<?xml version=""1.0"" encoding=""UTF-8""?>
<CMapData>
  <name>lit_area</name>
  <entities>
    <Item type=""CEntityDef"">
      <archetypeName>prop_floor</archetypeName>
      <position x=""500"" y=""500"" z=""9.5"" />
      <rotation x=""0"" y=""0"" z=""0"" w=""1"" />
      <scaleXY value=""24"" />
      <scaleZ value=""1"" />
      <lodLevel>LODTYPES_DEPTH_LOD</lodLevel>
      <numChildren value=""0"" />
    </Item>
    <Item type=""CEntityDef"">
      <archetypeName>prop_lamp</archetypeName>
      <position x=""503"" y=""500"" z=""10.5"" />
      <rotation x=""0"" y=""0"" z=""0"" w=""1"" />
      <scaleXY value=""1"" />
      <scaleZ value=""1"" />
      <lodLevel>LODTYPES_DEPTH_ORPHANHD</lodLevel>
    </Item>
  </entities>
</CMapData>";
            File.WriteAllText(Path.Combine(inputDir, "lit_area.ymap"), ymapXml);
            // a second YMAP with a base-game wall lamp (not in the input) and an unknown prop
            string lightsYmap = @"<?xml version=""1.0"" encoding=""UTF-8""?>
<CMapData>
  <name>lit_area_lights</name>
  <entities>
    <Item type=""CEntityDef"">
      <archetypeName>prop_wall_light_05a</archetypeName>
      <position x=""495"" y=""500"" z=""12"" />
      <rotation x=""0"" y=""0"" z=""0"" w=""1"" />
      <scaleXY value=""1"" />
      <scaleZ value=""1"" />
      <lodLevel>LODTYPES_DEPTH_ORPHANHD</lodLevel>
    </Item>
    <Item type=""CEntityDef"">
      <archetypeName>hash_1234ABCD</archetypeName>
      <position x=""505"" y=""505"" z=""10.2"" />
      <rotation x=""0"" y=""0"" z=""0"" w=""1"" />
      <scaleXY value=""1"" />
      <scaleZ value=""1"" />
      <lodLevel>LODTYPES_DEPTH_ORPHANHD</lodLevel>
    </Item>
  </entities>
</CMapData>";
            File.WriteAllText(Path.Combine(inputDir, "lit_area_lights.ymap"), lightsYmap);

            var cfg = new ConversionConfig { AllowTextureStandIns = true,
                MergeYmapEntities = true,
                YmapMergeTargetChunks = 1,
                SkipMergedYmapArchetypes = true,
                SkipStandaloneTexturesAndCollisions = true,
                LodTriangleRatio = 0.3f,
                BakeTessellateMaxEdge = 1f
            };
            var report = BatchConverter.Run(inputDir, outputDir, cfg, dryRun: false);
            Assert.Equal(0, report.Failed);
            var chunk = report.Assets.Single(a => a.YmapMergedChunk);
            Assert.Equal(2, chunk.YmapEntityCount); // the LOD-level floor without children is kept
            string logs = string.Join("\n", chunk.Logs);
            Assert.Contains("Light tessellation", logs);
            Assert.Contains("prop_wall_light_05a x1", logs);
            Assert.Contains("HEURISTIC: 1 unknown prop", logs);

            var dff = DffReader.ReadAndValidate(chunk.DffPath);
            Assert.Equal(3, dff.TotalLight2dfxCount); // drawable light + preset lamp + heuristic
            Assert.All(dff.Atomics, a => Assert.Equal(DffWriter.SaBuildingDnPipelineId, a.PipelineId));

            // night colour near the drawable light (lamp at x=503 => chunk-local +X side) beats the far corner
            var g = dff.Geometries[0];
            var lampLocal = new Vector3(chunk.PlacementOffset[0], chunk.PlacementOffset[1], chunk.PlacementOffset[2]);
            var lightLocal = new Vector3(503, 500, 10.5f + 0.8f) - lampLocal;
            var top = Enumerable.Range(0, g.Vertices.Count).Where(i => g.Vertices[i].Normal.Z > 0.9f && g.Vertices[i].Position.Z > lightLocal.Z - 2f).ToList();
            int nearIdx = top.OrderBy(i => (g.Vertices[i].Position - lightLocal).LengthSquared()).First();
            int farIdx = top.OrderByDescending(i => (g.Vertices[i].Position - lightLocal).LengthSquared()).First();
            Assert.True(Luma(g.Vertices[nearIdx].NightColor) > Luma(g.Vertices[farIdx].NightColor) + 60,
                $"near {Luma(g.Vertices[nearIdx].NightColor)} far {Luma(g.Vertices[farIdx].NightColor)}");

            // LOD model next to the chunk, fewer triangles, same texture names
            string lodPath = Path.Combine(Path.GetDirectoryName(chunk.DffPath), Path.GetFileNameWithoutExtension(chunk.DffPath) + "_lod.dff");
            Assert.True(File.Exists(lodPath));
            var lodDff = DffReader.ReadAndValidate(lodPath);
            Assert.True(lodDff.TotalTriangles < dff.TotalTriangles);
            var hdTex = new HashSet<string>(dff.Geometries.SelectMany(x => x.Materials).Select(x => x.TextureName));
            Assert.All(lodDff.Geometries.SelectMany(x => x.Materials), m2 => Assert.Contains(m2.TextureName, hdTex));

            // MTA resource
            string resDir = Directory.GetDirectories(outputDir, "*_mta", SearchOption.AllDirectories).Single();
            new MoonSharp.Interpreter.Script().LoadString(File.ReadAllText(Path.Combine(resDir, "client.lua")));
            using (var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(resDir, "lights.json"))))
                Assert.Equal(3, json.RootElement.GetProperty("lights").GetArrayLength());
            Assert.True(File.Exists(Path.Combine(resDir, Path.GetFileName(lodPath))));
        }
    }
}
