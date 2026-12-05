using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using GTA5toMTA.Core.Config;
using GTA5toMTA.Core.Mesh;
using GTA5toMTA.Core.Pipeline;
using GTA5toMTA.Core.RenderWare;
using GTA5toMTA.Core.Vehicles;
using Xunit;

namespace GTA5toMTA.Tests
{
    /// <summary>Part 5: native SA crash damage (frames, _dam meshes, panel split, COL pieces, handling, MTA scripts).</summary>
    public class VehicleDamageTests : IDisposable
    {
        private readonly string _tempRoot;

        public VehicleDamageTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), "gta5tomta_dmg_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempRoot);
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempRoot, true); } catch { }
        }

        // ---------- end to end on the synthetic test car ----------

        private (string outDir, DffValidationSummary dff) ConvertTestCar(string profileJson = null)
        {
            string input = Path.Combine(_tempRoot, "in");
            string output = Path.Combine(_tempRoot, "out");
            Directory.CreateDirectory(input);
            File.WriteAllBytes(Path.Combine(input, "testcar.yft"), VehicleTests.CreateSampleVehicleYftRsc7());
            var cfg = new ConversionConfig { AllowTextureStandIns = true };
            if (profileJson != null)
            {
                string p = Path.Combine(_tempRoot, "profile.json");
                File.WriteAllText(p, profileJson);
                cfg.VehicleProfilePath = p;
            }
            var report = BatchConverter.Run(input, output, cfg, dryRun: false);
            Assert.True(report.Succeeded == 1, string.Join(" | ", report.Assets.SelectMany(a => a.Errors)));
            return (output, DffReader.ReadAndValidate(Path.Combine(output, "testcar.dff")));
        }

        private static Vector3 World(DffValidationSummary s, int frame)
        {
            var p = Vector3.Zero;
            for (int i = frame; i >= 0; i = s.Frames[i].ParentIndex) p += s.Frames[i].Position;
            return p;
        }

        private static List<DffGeometryInfo> GeomsOf(DffValidationSummary s, string frame)
        {
            int fi = s.Frames.FindIndex(f => f.Name == frame);
            return s.Atomics.Where(a => a.FrameIndex == fi).Select(a => s.Geometries[a.GeometryIndex]).ToList();
        }

        [Fact]
        public void EveryDamagePart_HasDummyWithOkAndDamChildren_UnderChassisDummy()
        {
            var (_, dff) = ConvertTestCar();
            int chassisDummy = dff.Frames.FindIndex(f => f.Name == "chassis_dummy");
            Assert.True(chassisDummy >= 0);
            foreach (var part in new[] { "door_lf", "bonnet", "boot" })
            {
                int dummy = dff.Frames.FindIndex(f => f.Name == part + "_dummy");
                Assert.True(dummy >= 0, part + "_dummy missing");
                Assert.Equal(chassisDummy, dff.Frames[dummy].ParentIndex);
                int ok = dff.Frames.FindIndex(f => f.Name == part + "_ok");
                int dam = dff.Frames.FindIndex(f => f.Name == part + "_dam");
                Assert.Equal(dummy, dff.Frames[ok].ParentIndex);
                Assert.Equal(dummy, dff.Frames[dam].ParentIndex);
                // _ok and _dam share the dummy's pivot
                Assert.Equal(Vector3.Zero, dff.Frames[ok].Position);
                Assert.Equal(Vector3.Zero, dff.Frames[dam].Position);
                Assert.NotEmpty(GeomsOf(dff, part + "_ok"));
                Assert.NotEmpty(GeomsOf(dff, part + "_dam"));
            }
        }

        [Fact]
        public void DamMesh_IsDeformed_KeepsMaterialsAndUvRange()
        {
            // Part 10: _dam is subdivided before it is dented, so its counts may differ from _ok; materials, textures and
            // the UV range stay the same, and the dented copy has no more holes than _ok.
            var (_, dff) = ConvertTestCar();
            foreach (var part in new[] { "door_lf", "bonnet", "boot" })
            {
                var ok = GeomsOf(dff, part + "_ok");
                var dam = GeomsOf(dff, part + "_dam");
                Assert.Equal(ok.Count, dam.Count);
                Assert.True(dam.Sum(g => g.TriangleCount) >= ok.Sum(g => g.TriangleCount));
                for (int g = 0; g < ok.Count; g++)
                {
                    Assert.Equal(ok[g].Materials.Select(m => m.TextureName), dam[g].Materials.Select(m => m.TextureName));
                    Assert.Equal(ok[g].Materials.Select(m => m.Color), dam[g].Materials.Select(m => m.Color));
                    float uMin = ok[g].Vertices.Min(v => v.Uv.X) - 1e-5f, uMax = ok[g].Vertices.Max(v => v.Uv.X) + 1e-5f;
                    float vMin = ok[g].Vertices.Min(v => v.Uv.Y) - 1e-5f, vMax = ok[g].Vertices.Max(v => v.Uv.Y) + 1e-5f;
                    Assert.All(dam[g].Vertices, v => { Assert.InRange(v.Uv.X, uMin, uMax); Assert.InRange(v.Uv.Y, vMin, vMax); });
                }
                // Every _ok corner survives subdivision and is moved by the dent, so the distance from an _ok corner to the
                // nearest _dam vertex bounds its move from above; the largest such distance shows the panel is dented.
                var damPos = dam.SelectMany(g => g.Vertices.Select(v => v.Position)).ToList();
                float maxMove = ok.SelectMany(g => g.Vertices).Max(v => damPos.Min(q => Vector3.Distance(v.Position, q)));
                Assert.True(maxMove > 0.005f, $"{part}_dam is not deformed (max move {maxMove})");
                Assert.True(maxMove < 0.5f, $"{part}_dam moved too far ({maxMove})");
            }
        }

        private static int OpenEdges(DffGeometryInfo g)
        {
            var ids = new Dictionary<(int, int, int), int>();
            int Id(Vector3 p) { var k = ((int)Math.Round(p.X * 1e4), (int)Math.Round(p.Y * 1e4), (int)Math.Round(p.Z * 1e4)); if (!ids.TryGetValue(k, out int i)) ids[k] = i = ids.Count; return i; }
            var edges = new Dictionary<(int, int), int>();
            foreach (var t in g.Triangles)
            {
                int a = Id(g.Vertices[t.A].Position), b = Id(g.Vertices[t.B].Position), c = Id(g.Vertices[t.C].Position);
                foreach (var (x, y) in new[] { (a, b), (b, c), (c, a) })
                {
                    var k = x < y ? (x, y) : (y, x);
                    edges[k] = edges.TryGetValue(k, out int n) ? n + 1 : 1;
                }
            }
            return edges.Values.Count(n => n == 1);
        }

        [Fact]
        public void NoPartMesh_IsAlsoBakedIntoTheChassis()
        {
            var (_, dff) = ConvertTestCar();
            int chassis = dff.Frames.FindIndex(f => f.Name == "chassis");
            var chassisTris = new HashSet<string>();
            Vector3 cOff = World(dff, chassis);
            foreach (var g in GeomsOf(dff, "chassis"))
                foreach (var t in g.Triangles)
                    chassisTris.Add(TriKey(g.Vertices[t.A].Position + cOff, g.Vertices[t.B].Position + cOff, g.Vertices[t.C].Position + cOff));
            foreach (var part in new[] { "door_lf_ok", "bonnet_ok", "boot_ok" })
            {
                int fi = dff.Frames.FindIndex(f => f.Name == part);
                var off = World(dff, fi);
                foreach (var g in GeomsOf(dff, part))
                    foreach (var t in g.Triangles)
                        Assert.DoesNotContain(TriKey(g.Vertices[t.A].Position + off, g.Vertices[t.B].Position + off, g.Vertices[t.C].Position + off), chassisTris);
            }
        }

        private static string TriKey(Vector3 a, Vector3 b, Vector3 c)
        {
            var k = new[] { a, b, c }.Select(p => $"{Math.Round(p.X, 3)},{Math.Round(p.Y, 3)},{Math.Round(p.Z, 3)}").OrderBy(x => x, StringComparer.Ordinal);
            return string.Join("|", k);
        }

        [Fact]
        public void IntensityZero_WritesAnExactCopy()
        {
            var (_, dff) = ConvertTestCar("{ \"Damage\": { \"Intensity\": { \"bonnet\": 0 } } }");
            var ok = GeomsOf(dff, "bonnet_ok");
            var dam = GeomsOf(dff, "bonnet_dam");
            for (int g = 0; g < ok.Count; g++)
                Assert.Equal(ok[g].Vertices.Select(v => v.Position), dam[g].Vertices.Select(v => v.Position));
        }

        [Fact]
        public void Report_Handling_AndMtaResource_AreWritten()
        {
            var (outDir, dff) = ConvertTestCar("{ \"ReplaceModelId\": 400, \"Damage\": { \"DetachForce\": 1200, \"CollisionDamageMultiplier\": 0.5 } }");
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(outDir, "testcar.vehicle-report.json")));
            var dmg = doc.RootElement.GetProperty("damage");
            Assert.Equal(400, dmg.GetProperty("replacedModelId").GetInt32());
            var parts = dmg.GetProperty("parts").EnumerateArray().ToDictionary(p => p.GetProperty("part").GetString(), p => p);
            Assert.Equal("bone", parts["bonnet"].GetProperty("source").GetString());
            Assert.Equal("generated", parts["bonnet"].GetProperty("damaged").GetString());
            Assert.Equal("missing", parts["bump_rear"].GetProperty("source").GetString());
            Assert.Contains("bonnet", dmg.GetProperty("fromGtaV").EnumerateArray().Select(e => e.GetString()));
            var handling = doc.RootElement.GetProperty("handling");
            Assert.Equal(0.5, handling.GetProperty("collisionDamageMultiplier").GetSingle(), 3);
            var col = doc.RootElement.GetProperty("collision");
            Assert.True(col.GetProperty("spheres").GetArrayLength() > 0);

            string line = File.ReadLines(Path.Combine(outDir, "testcar.handling.txt")).First(l => l.StartsWith("TESTCAR"));
            var cols = line.Split(' ');
            Assert.Equal(36, cols.Length);
            Assert.Equal("0.5", cols[29]);
            Assert.InRange(float.Parse(cols[1], System.Globalization.CultureInfo.InvariantCulture), 800f, 5000f);

            string res = Path.Combine(outDir, "mta_testcar");
            string meta = File.ReadAllText(Path.Combine(res, "meta.xml"));
            Assert.Contains("server.lua", meta);
            Assert.Contains("client.lua", meta);
            string server = File.ReadAllText(Path.Combine(res, "server.lua"));
            Assert.Contains("local MODEL = 400", server);
            Assert.Contains("DETACH_FORCE = 1200", server);
            Assert.Contains("collisionDamageMultiplier = 0.5", server);
            Assert.Contains("bonnet = { kind = \"door\", id = 0 }", server);
            Assert.DoesNotContain("bump_rear = {", server.Substring(server.IndexOf("PARTS = {", StringComparison.Ordinal), 400));
            Assert.Contains("getVehicleController(vehicle) ~= client", server);
            Assert.Contains("addCommandHandler(\"dmgtest\"", server);
            Assert.DoesNotContain("setElementData", server);
            string client = File.ReadAllText(Path.Combine(res, "client.lua"));
            Assert.Contains("onClientVehicleCollision", client);
            Assert.Contains("getVehicleComponents", client);
            Assert.DoesNotContain("setElementData", client);
            Assert.DoesNotContain("dxCreateShader", client);
        }

        // ---------- panel split on a synthetic body ----------

        private static readonly MeshMaterial Paint = new MeshMaterial { Name = "paint", Role = nameof(VehicleMaterialRole.Paint1), DiffuseColor = new RgbaColor(60, 255, 0, 255) };
        private static readonly MeshMaterial GlassMat = new MeshMaterial { Name = "glass", Role = nameof(VehicleMaterialRole.Glass), HasAlpha = true };

        // A flat rectangle (2 triangles sharing positions and normal) spanned by corner o and edges u, v.
        private static void Plate(VehicleConverter.PartMeshAccumulator acc, Vector3 o, Vector3 u, Vector3 v, MeshMaterial mat, int div = 4)
        {
            var n = Vector3.Normalize(Vector3.Cross(u, v));
            for (int i = 0; i < div; i++)
                for (int j = 0; j < div; j++)
                {
                    Vector3 P(int a, int b) => o + u * (a / (float)div) + v * (b / (float)div);
                    MeshVertex V(Vector3 p) => new MeshVertex { Position = p, Normal = n, Uv = new Vector2(p.X, p.Y) };
                    acc.AddTriangleWithMaterial(V(P(i, j)), V(P(i + 1, j)), V(P(i + 1, j + 1)), mat, false, VehicleProfile.Default);
                    acc.AddTriangleWithMaterial(V(P(i, j)), V(P(i + 1, j + 1)), V(P(i, j + 1)), mat, false, VehicleProfile.Default);
                }
        }

        private static (VehicleConverter.PartMeshAccumulator body, VehicleDamage.BodyLayout layout) SyntheticBody()
        {
            var body = new VehicleConverter.PartMeshAccumulator("chassis");
            // roof (flat, behind the windscreen) and two sides
            Plate(body, new Vector3(-0.9f, -2.2f, 1.2f), new Vector3(1.8f, 0, 0), new Vector3(0, 2.6f, 0), Paint);
            Plate(body, new Vector3(-0.95f, -2.4f, -0.3f), new Vector3(0, 4.8f, 0), new Vector3(0, 0, 1.5f), Paint);
            Plate(body, new Vector3(0.95f, -2.4f, -0.3f), new Vector3(0, 0, 1.5f), new Vector3(0, 4.8f, 0), Paint);
            // bonnet: flat, wide, in front of the windscreen (y 0.6), above the wheel tops
            Plate(body, new Vector3(-0.8f, 1.0f, 0.5f), new Vector3(1.6f, 0, 0), new Vector3(0, 1.3f, 0.05f), Paint);
            // a badge sitting on the bonnet
            Plate(body, new Vector3(-0.05f, 2.0f, 0.56f), new Vector3(0.1f, 0, 0), new Vector3(0, 0.1f, 0), Paint, 1);
            // rear bumper: wide, low, behind the rear axle
            Plate(body, new Vector3(-0.95f, -2.5f, -0.45f), new Vector3(1.9f, 0, 0), new Vector3(0, 0, 0.4f), Paint);
            // tailgate with its window: centred, behind the rear axle, above the bumper
            Plate(body, new Vector3(-0.7f, -2.45f, 0.0f), new Vector3(1.4f, 0, 0), new Vector3(0, 0, 0.5f), Paint);
            Plate(body, new Vector3(-0.6f, -2.42f, 0.55f), new Vector3(1.2f, 0, 0), new Vector3(0, 0, 0.45f), GlassMat);
            var layout = new VehicleDamage.BodyLayout
            {
                Bounds = BoundingBox3.FromVertices(body.Vertices),
                FrontAxleY = 1.4f, RearAxleY = -1.4f, WheelCenterZ = -0.3f, WheelRadius = 0.35f, WindscreenY = 0.6f
            };
            return (body, layout);
        }

        [Fact]
        public void PanelSplit_FindsBonnetBumperAndTailgate_AndLeavesTheRest()
        {
            var (body, layout) = SyntheticBody();
            int before = body.Triangles.Count;
            var pieces = VehicleDamage.FindPieces(body);
            var taken = new HashSet<VehicleDamage.Piece>();

            var bonnet = VehicleDamage.SelectPanel("bonnet_ok", pieces, layout, taken);
            Assert.NotNull(bonnet);
            Assert.Equal(2, bonnet.Count);                               // panel + badge on top
            var bb = new BoundingBox3 { Min = bonnet.Aggregate(new Vector3(float.MaxValue), (m, p) => Vector3.Min(m, p.Min)), Max = bonnet.Aggregate(new Vector3(float.MinValue), (m, p) => Vector3.Max(m, p.Max)) };
            Assert.InRange(bb.Min.Y, 0.99f, 1.01f);
            foreach (var p in bonnet) taken.Add(p);

            var bump = VehicleDamage.SelectPanel("bump_rear_ok", pieces, layout, taken);
            Assert.NotNull(bump);
            Assert.Single(bump);
            Assert.InRange(bump[0].Max.Z, -0.06f, -0.04f);
            foreach (var p in bump) taken.Add(p);

            var boot = VehicleDamage.SelectPanel("boot_ok", pieces, layout, taken);
            Assert.NotNull(boot);
            Assert.Equal(2, boot.Count);                                 // tailgate + its glass
            Assert.Contains(boot, p => p.AllGlass);

            Assert.Null(VehicleDamage.SelectPanel("bump_front_ok", pieces, layout, taken));   // nothing low at the front

            var acc = VehicleDamage.MovePieces(body, bonnet, "bonnet_ok");
            Assert.Equal(bonnet.Sum(p => p.Triangles.Count), acc.Triangles.Count);
            Assert.Equal(before - acc.Triangles.Count, body.Triangles.Count);

            int fill = VehicleDamage.AddEngineBayPanel(body, acc, 0.12f);
            Assert.True(fill > 0);
            var fillMat = body.Materials.Last();
            Assert.Equal("enginebay", fillMat.Name);
            Assert.Null(fillMat.DiffuseTextureName);
            Assert.NotEqual(Paint.DiffuseColor, fillMat.DiffuseColor);  // not an SA paint marker
            float fillTop = body.Triangles.Skip(body.Triangles.Count - fill).SelectMany(t => new[] { body.Vertices[t.A], body.Vertices[t.B], body.Vertices[t.C] }).Max(v => v.Position.Z);
            Assert.True(fillTop < BoundingBox3.FromVertices(acc.Vertices).Min.Z, "engine-bay panel must sit below the bonnet");
        }

        [Fact]
        public void Hinges_FollowTheStockSaLayout()
        {
            var bb = new BoundingBox3 { Min = new Vector3(-0.8f, 1.0f, 0.3f), Max = new Vector3(0.8f, 2.3f, 0.5f) };
            var bonnet = VehicleDamage.EstimateHinge("bonnet_ok", bb);
            Assert.True(bonnet.Y < 1.1f, "bonnet hinge is at its rear edge, by the windscreen");
            var bumpRear = VehicleDamage.EstimateHinge("bump_rear_ok", bb);
            Assert.True(bumpRear.X < -0.7f, "a bumper hangs from one end");
            var bootHinge = VehicleDamage.EstimateHinge("boot_ok", bb);
            Assert.True(bootHinge.Z > 0.4f && bootHinge.Y > 2.2f, "boot hinge is at its top front edge");
        }

        [Fact]
        public void MakeDamaged_MovesSharedPositionsTogether()
        {
            // a grid whose vertices are duplicated along a UV seam (same position, different UV)
            var mesh = TestFixtures.CreateLargeGridMesh(10, 10, materialCount: 1);
            var dup = mesh.Vertices.Select(v => { var c = v; c.Uv += new Vector2(0.5f, 0); return c; }).ToList();
            int n = mesh.Vertices.Count;
            mesh.Vertices.AddRange(dup);
            mesh.Triangles.AddRange(mesh.Triangles.ToList().Select(t => new MeshTriangle(t.A + n, t.B + n, t.C + n, t.MaterialIndex)));
            var settings = new DamageSettings();
            var dam = VehicleDamage.MakeDamaged(mesh, "door_lf_ok", 1f, 0.06f, 1, out float moved, settings, out var undeformed, out _);
            Assert.True(moved > 0.01f);
            for (int i = 0; i < n; i++)
                Assert.Equal(dam.Vertices[i].Position, dam.Vertices[i + n].Position);
            // every vertex that shared a position before (seams and subdivision midpoints) still shares it
            var byPos = new Dictionary<Vector3, Vector3>();
            for (int i = 0; i < undeformed.Vertices.Count; i++)
            {
                if (byPos.TryGetValue(undeformed.Vertices[i].Position, out var p)) Assert.Equal(p, dam.Vertices[i].Position);
                else byPos[undeformed.Vertices[i].Position] = dam.Vertices[i].Position;
            }
            Assert.Equal(undeformed.Triangles, dam.Triangles);
            Assert.Equal(undeformed.Vertices.Select(v => v.Uv), dam.Vertices.Select(v => v.Uv));
            Assert.Equal(mesh.Vertices.Select(v => v.Uv), dam.Vertices.Take(mesh.Vertices.Count).Select(v => v.Uv));
            // deterministic
            var again = VehicleDamage.MakeDamaged(mesh, "door_lf_ok", 1f, 0.06f, 1, out _, settings, out _, out _);
            Assert.Equal(dam.Vertices.Select(v => v.Position), again.Vertices.Select(v => v.Position));
        }

        // ---------- profile ----------

        [Fact]
        public void Profile_DamageSettings_MergeAndValidate()
        {
            var p = VehicleProfile.Parse("{ \"Damage\": { \"Intensity\": { \"Bonnet\": 0.2 } } }", "p.json");
            Assert.Equal(0.2f, p.Damage.GetIntensity("bonnet_ok"));
            Assert.Equal(0.5f, p.Damage.GetIntensity("door_rr_ok"));   // default kept
            Assert.True(p.Damage.GenerateDamagedMeshes);

            var ex = Assert.Throws<InvalidDataException>(() => VehicleProfile.Parse(
                "{ \"Damage\": { \"Intensity\": { \"roof\": 2 }, \"DetachForce\": 100, \"DamageForce\": 200, \"Bogus\": 1 } }", "p.json"));
            Assert.Contains("unknown part 'roof'", ex.Message);
            Assert.Contains("Damage.Intensity.roof must be 0..1", ex.Message);
            Assert.Contains("DetachForce must be above", ex.Message);
            Assert.Contains("unknown key 'Bogus'", ex.Message);
        }

        // ---------- reader ----------

        [Fact]
        public void DffReader_ReadsGeometryWithTwoUvSets()
        {
            var cube = MeshProcessor.Process(TestFixtures.CreateTestCube(), new ConversionConfig { AllowTextureStandIns = true, EnableDayNightLighting = false }, out _);
            byte[] one = DffWriter.Build(new List<MeshData> { cube }, "uv2");
            byte[] two = AddSecondUvSet(one, out int vertexCount);
            Assert.Equal(one.Length + vertexCount * 8, two.Length);

            var a = DffReader.ReadAndValidate(new MemoryStream(one));
            var b = DffReader.ReadAndValidate(new MemoryStream(two));
            Assert.Equal(2, b.Geometries[0].UvSetCount);
            Assert.Equal(a.Geometries[0].TriangleCount, b.Geometries[0].TriangleCount);
            Assert.Equal(a.Geometries[0].Vertices.Select(v => v.Position), b.Geometries[0].Vertices.Select(v => v.Position));
            Assert.Equal(a.Geometries[0].Vertices.Select(v => v.Uv), b.Geometries[0].Vertices.Select(v => v.Uv));
        }

        // Inserts a second UV set into the first geometry (as stock SA vehicle DFFs have) and fixes the chunk sizes.
        private static byte[] AddSecondUvSet(byte[] dff, out int vc)
        {
            var path = new List<int>();   // offsets of Clump, GeometryList, Geometry, Struct headers
            int Find(int start, int end, uint type)
            {
                for (int p = start; p + 12 <= end; p += 12 + BitConverter.ToInt32(dff, p + 4))
                    if (BitConverter.ToUInt32(dff, p) == type) return p;
                throw new InvalidDataException("chunk not found");
            }
            int clump = Find(0, dff.Length, 0x10); path.Add(clump);
            int gl = Find(clump + 12, clump + 12 + BitConverter.ToInt32(dff, clump + 4), 0x1A); path.Add(gl);
            int geo = Find(gl + 12, gl + 12 + BitConverter.ToInt32(dff, gl + 4), 0x0F); path.Add(geo);
            int st = Find(geo + 12, geo + 12 + BitConverter.ToInt32(dff, geo + 4), 0x01); path.Add(st);
            int data = st + 12;
            uint flags = BitConverter.ToUInt32(dff, data);
            vc = BitConverter.ToInt32(dff, data + 8);
            int uvStart = data + 16 + ((flags & 0x08) != 0 ? vc * 4 : 0);
            int insertAt = uvStart + vc * 8;
            var outBytes = new List<byte>(dff.Length + vc * 8);
            outBytes.AddRange(dff.Take(insertAt));
            for (int i = 0; i < vc; i++) { outBytes.AddRange(BitConverter.GetBytes(0.25f)); outBytes.AddRange(BitConverter.GetBytes(0.75f)); }
            outBytes.AddRange(dff.Skip(insertAt));
            var r = outBytes.ToArray();
            uint newFlags = (flags & ~0x00FF0000u) | (2u << 16);
            BitConverter.GetBytes(newFlags).CopyTo(r, data);
            foreach (int h in path) BitConverter.GetBytes(BitConverter.ToInt32(r, h + 4) + vc * 8).CopyTo(r, h + 4);
            return r;
        }
    }
}
