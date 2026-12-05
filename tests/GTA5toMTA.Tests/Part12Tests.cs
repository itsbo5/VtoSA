using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using GTA5toMTA.Core.Config;
using GTA5toMTA.Core.Mesh;
using GTA5toMTA.Core.Pipeline;
using GTA5toMTA.Core.RenderWare;
using GTA5toMTA.Core.Reporting;
using GTA5toMTA.Core.Textures;
using GTA5toMTA.Core.Vehicles;
using MoonSharp.Interpreter;
using Xunit;

namespace GTA5toMTA.Tests
{
    /// <summary>
    /// Part 12: bounded-error vehicle simplification and its gate, the per-part plan, the size report, lights, the alpha
    /// policy, generated runtime textures and the MTA test resource's DFF reader.
    /// </summary>
    public class Part12Tests : IDisposable
    {
        private readonly string _tempRoot;

        public Part12Tests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), "gta5tomta_p12_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempRoot);
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempRoot, true); } catch { }
        }

        // ---------- simplifier: the error bound holds for vertices AND the surface between them ----------

        /// <summary>A dense, strongly curved 0.6 x 0.6 m dome (60 x 60 cells) with UVs.</summary>
        private static MeshData Dome(int n = 60)
        {
            var m = new MeshData { Name = "dome", HasNormals = true, HasTexCoords = true };
            m.Materials.Add(new MeshMaterial { Name = "paint" });
            for (int j = 0; j <= n; j++)
                for (int i = 0; i <= n; i++)
                {
                    float x = -0.3f + 0.6f * i / n, y = -0.3f + 0.6f * j / n;
                    float z = 0.15f * MathF.Exp(-(x * x + y * y) / 0.02f) + 0.02f * MathF.Sin(x * 40f);
                    m.Vertices.Add(new MeshVertex { Position = new Vector3(x, y, z), Normal = Vector3.UnitZ, Uv = new Vector2((float)i / n, (float)j / n), Color = RgbaColor.White });
                }
            for (int j = 0; j < n; j++)
                for (int i = 0; i < n; i++)
                {
                    int a = j * (n + 1) + i, b = a + 1, c = a + n + 2, d = a + n + 1;
                    m.Triangles.Add(new MeshTriangle(a, b, c, 0));
                    m.Triangles.Add(new MeshTriangle(a, c, d, 0));
                }
            return m;
        }

        private static double Nearest(Vector3 p, MeshData m)
        {
            double best = double.MaxValue;
            foreach (var t in m.Triangles)
                best = Math.Min(best, QemDecimator.PointTriangleDistance(p, m.Vertices[t.A].Position, m.Vertices[t.B].Position, m.Vertices[t.C].Position));
            return best;
        }

        [Fact]
        public void HalfEdgeSimplifier_KeepsSourceCornersCentresAndEdgesWithinTheLimit()
        {
            var src = Dome();
            const double limit = 0.002;
            var opt = new DecimationOptions
            {
                TargetTriangles = 300, HalfEdgeCollapse = true, PreserveFeatures = true,
                TriangleMaxError = _ => limit, MaxNormalDeviationDeg = 25, MinNormalDot = Math.Cos(25 * Math.PI / 180),
                SpikeAspect = VehicleFidelity.SpikeAspect, SpikeMinEdge = VehicleFidelity.SpikeMinEdge, MaxUvStretch = 2, FlipNeedles = true
            };
            var dec = QemDecimator.Decimate(src, opt, out var stats);
            Assert.True(dec.Triangles.Count < src.Triangles.Count / 3, $"only {dec.Triangles.Count} of {src.Triangles.Count}");
            // every source corner, triangle centre and edge middle lies within the limit of the result
            // (a small tolerance for the float math; before Part 12's centre tracking, centres reached several x the limit)
            double worst = 0;
            foreach (var t in src.Triangles)
            {
                var a = src.Vertices[t.A].Position; var b = src.Vertices[t.B].Position; var c = src.Vertices[t.C].Position;
                foreach (var p in new[] { a, (a + b + c) / 3f, (a + b) * 0.5f })
                    worst = Math.Max(worst, Nearest(p, dec));
            }
            Assert.True(worst <= limit * 1.05, $"worst {worst * 1000:0.###} mm, limit {limit * 1000} mm");
            Assert.True(stats.MaxError <= limit + 1e-9);
        }

        // ---------- the whole pipeline with simplification ----------

        private (AssetReport Asset, string Out) ConvertTestCar(ConversionConfig cfg, bool dryRun = false)
        {
            string input = Path.Combine(_tempRoot, "in");
            string output = Path.Combine(_tempRoot, "out" + Guid.NewGuid().ToString("N").Substring(0, 6));
            Directory.CreateDirectory(input);
            File.WriteAllBytes(Path.Combine(input, "testcar.yft"), VehicleTests.CreateSampleVehicleYftRsc7());
            var report = BatchConverter.Run(input, output, cfg, dryRun);
            return (Assert.Single(report.Assets), output);
        }

        [Fact]
        public void TestCar_Simplified_PassesTheSimplifiedGate_AndReportsPlanAndSizes()
        {
            var (asset, _) = ConvertTestCar(new ConversionConfig { AllowTextureStandIns = true, VehicleTriangleBudget = 12 });
            Assert.True(asset.Status == AssetStatus.Success, string.Join(" | ", asset.Errors));
            Assert.Contains(asset.Logs, l => l.StartsWith("[QC pass] fidelity-simplified: PASS", StringComparison.Ordinal));
            Assert.Contains(asset.Logs, l => l.StartsWith("[plan] vehicle budget 12", StringComparison.Ordinal));
            Assert.True(asset.Logs.Any(l => l.StartsWith("[plan] category", StringComparison.Ordinal)), string.Join("\n", asset.Logs.Where(l => l.StartsWith("[plan]") || l.Contains("[size]"))));
            Assert.True(asset.Logs.Any(l => l.StartsWith("[size] ", StringComparison.Ordinal) && l.Contains("estimated video memory")),
                string.Join("\n", asset.Warnings.Concat(asset.Logs.Where(l => l.Contains("size", StringComparison.OrdinalIgnoreCase)))));

            // the vehicle report carries the plan, the gate and the sizes
            string json = File.ReadAllText(Directory.GetFiles(Path.GetDirectoryName(asset.DffPath), "*.vehicle-report.json").Single());
            Assert.Contains("\"plan\"", json);
            Assert.Contains("\"simplifiedFidelity\"", json);
            Assert.Contains("\"estimatedGpuBytes\"", json);
        }

        [Fact]
        public void DryRun_WritesNothing_ButKeepsThePlan()
        {
            var (asset, output) = ConvertTestCar(new ConversionConfig { AllowTextureStandIns = true, VehicleTriangleBudget = 12 }, dryRun: true);
            Assert.Equal(AssetStatus.DryRun, asset.Status);
            Assert.Contains(asset.Logs, l => l.StartsWith("[plan] ", StringComparison.Ordinal));
            Assert.False(Directory.Exists(output) && Directory.EnumerateFiles(output, "*.dff", SearchOption.AllDirectories).Any());
        }

        [Fact]
        public void SizeReport_WarnsOverTheConfiguredLimits()
        {
            var (asset, _) = ConvertTestCar(new ConversionConfig
            {
                AllowTextureStandIns = true,
                VehicleSizeLimits = new VehicleSizeLimits { MaxTriangles = 10, MaxDffMB = 0.001, MaxTxdMB = 0, MaxTextureMemoryMB = 0, MaxGpuMB = 0 }
            });
            Assert.Contains(asset.Warnings, w => w.StartsWith("[size] ", StringComparison.Ordinal) && w.Contains("over the limit of 10"));
            Assert.Contains(asset.Warnings, w => w.StartsWith("[size] DFF", StringComparison.Ordinal));
            Assert.DoesNotContain(asset.Warnings, w => w.StartsWith("[size] TXD", StringComparison.Ordinal));   // 0 = no limit

            var size = VehicleSizeReport.Measure(asset.DffPath, asset.TxdPath, Array.Empty<ConvertedTexture>(), new VehicleSizeLimits());
            var doc = GTA5toMTA.Core.DffOpt.DffDocument.Parse(File.ReadAllBytes(asset.DffPath));
            Assert.Equal(doc.Atomics.Sum(a => { var (_, gi) = GTA5toMTA.Core.DffOpt.DffDocument.AtomicIndices(a); return doc.Geometries[gi].Triangles.Count; }), size.Triangles);
            Assert.Equal(new FileInfo(asset.DffPath).Length, size.DffBytes);
            Assert.True(size.VertexBufferBytes > 0 && size.IndexBufferBytes > 0);
        }

        [Fact]
        public void SizeLimits_RejectNegativeValues()
        {
            var cfg = new ConversionConfig { VehicleSizeLimits = new VehicleSizeLimits { MaxGpuMB = -1 } };
            Assert.Throws<ArgumentException>(() => cfg.Validate());
        }

        // ---------- lights ----------

        [Fact]
        public void TestCar_Lights_MarkersAndDummiesChecked()
        {
            var (asset, _) = ConvertTestCar(new ConversionConfig { AllowTextureStandIns = true });
            var line = Assert.Single(asset.Logs, l => l.Contains("] lights: "));
            Assert.Contains("dummies:", line);
            Assert.Contains(asset.Logs, l => l.StartsWith("[QC pass] lights: ", StringComparison.Ordinal));
        }

        // ---------- alpha policy ----------

        [Fact]
        public void AlphaPolicy_KeepsGlowsDecalsAndGlass_StripsOnlyOpaqueRoles_AndLogsWhy()
        {
            var mats = new List<MeshMaterial>
            {
                new MeshMaterial { Name = "glow", DiffuseTextureName = "blur_light_front", Role = nameof(VehicleMaterialRole.Default) },
                new MeshMaterial { Name = "lens", DiffuseTextureName = "lens_tex", Role = nameof(VehicleMaterialRole.Lights) },
                new MeshMaterial { Name = "sticker", DiffuseTextureName = "my_decal", Role = nameof(VehicleMaterialRole.Default) },
                new MeshMaterial { Name = "tint", DiffuseTextureName = "window_tint", Role = nameof(VehicleMaterialRole.Default) },
                new MeshMaterial { Name = "seat", DiffuseTextureName = "leather", Role = nameof(VehicleMaterialRole.Interior) },
                new MeshMaterial { Name = "body", DiffuseTextureName = "template", Role = nameof(VehicleMaterialRole.Paint1) },
                new MeshMaterial { Name = "glassmat", DiffuseTextureName = "glass_a", Role = nameof(VehicleMaterialRole.Glass) },
            };
            var logs = new List<string>();
            var byName = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var modes = SingleAssetConverter.VehicleTextureAlphaModes(mats, logs, byName);
            Assert.Equal(TextureAlphaMode.Keep, modes["blur_light_front"]);
            Assert.Equal(TextureAlphaMode.Keep, modes["lens_tex"]);
            Assert.Equal(TextureAlphaMode.Keep, modes["my_decal"]);
            Assert.Equal(TextureAlphaMode.Keep, modes["window_tint"]);
            Assert.Equal(TextureAlphaMode.Keep, modes["glass_a"]);
            Assert.Equal(TextureAlphaMode.Strip, modes["leather"]);
            Assert.Equal(TextureAlphaMode.CompositeOverWhite, modes["template"]);
            Assert.Contains("blur_light_front", byName);
            Assert.Contains("my_decal", byName);
            Assert.DoesNotContain("lens_tex", byName);   // kept by role, the material is already a lens
            Assert.Contains(logs, l => l.Contains("light glow texture") && l.Contains("blur_light_front"));
            Assert.Contains(logs, l => l.StartsWith("Alpha policy - strip: only opaque shaders use it (Interior)") && l.Contains("leather"));
        }

        // ---------- generated textures ----------

        [Fact]
        public void RuntimeRenderTarget_GetsAStaticGaugeFace()
        {
            Assert.True(GeneratedVehicleTextures.IsRuntimeRenderTarget("script_rt_dials_feroci"));
            Assert.False(GeneratedVehicleTextures.IsRuntimeRenderTarget("dials_feroci"));
            Assert.True(GeneratedVehicleTextures.IsDoorShut("vehicle_generic_doorshut"));
            var px = GeneratedVehicleTextures.GaugeRgba(256);
            int bright = 0, dark = 0, transparent = 0, red = 0;
            for (int i = 0; i < px.Length; i += 4)
            {
                if (px[i + 3] != 255) transparent++;
                if (px[i] > 200 && px[i + 1] > 200) bright++;
                if (px[i] < 40 && px[i + 1] < 40) dark++;
                if (px[i] > 200 && px[i + 1] < 100) red++;
            }
            Assert.Equal(0, transparent);              // opaque: no alpha to leak
            Assert.True(dark > px.Length / 4 / 2);     // mostly a dark face
            Assert.True(bright > 1000);                // tick ring
            Assert.True(red > 100);                    // needle
            var tex = GeneratedVehicleTextures.Gauge("script_rt_dials_feroci", new TextureNameMapper(), new ConversionConfig(), new List<string>());
            Assert.Equal(256, tex.Width);
            Assert.False(tex.HasAlpha);
        }

        // ---------- MTA test resource ----------

        private static Table RunDffStats(byte[] dff)
        {
            var script = new Script(CoreModules.Preset_Default);
            // MoonSharp's string.byte returns 63 ('?') for byte 255 (MTA's Lua 5.1 strings are raw bytes): use an exact
            // one so the reader is tested on the real data
            script.Globals.Get("string").Table["byte"] = (Func<string, int?, int?, DynValue>)((str, i, j) =>
            {
                int a = i ?? 1, b = j ?? a;
                if (a < 0) a = str.Length + a + 1;
                if (b < 0) b = str.Length + b + 1;
                a = Math.Max(1, a); b = Math.Min(str.Length, b);
                if (a > b) return DynValue.Nil;
                return DynValue.NewTuple(Enumerable.Range(a, b - a + 1).Select(k => DynValue.NewNumber(str[k - 1])).ToArray());
            });
            script.DoString(VehicleMtaScripts.DffStatsLua);
            var s = new string(dff.Select(b => (char)b).ToArray());
            return script.Call(script.Globals.Get("dffStats"), DynValue.NewString(s)).Table;
        }

        private static void AssertLuaMatches(byte[] dff)
        {
            var t = RunDffStats(dff);
            var doc = GTA5toMTA.Core.DffOpt.DffDocument.Parse(dff);
            int tris = 0, noDam = 0;
            var geoms = new HashSet<int>();
            int verts = 0;
            foreach (var a in doc.Atomics)
            {
                var (fi, gi) = GTA5toMTA.Core.DffOpt.DffDocument.AtomicIndices(a);
                int n = doc.Geometries[gi].Triangles.Count;
                tris += n;
                if (!(doc.Frames[fi].Name ?? "").EndsWith("_dam", StringComparison.OrdinalIgnoreCase)) noDam += n;
                if (geoms.Add(gi)) verts += doc.Geometries[gi].Positions.Length;
            }
            Assert.True(tris == (int)t.Get("triangles").Number, string.Join("; ", doc.Atomics.Select((a, i) =>
            {
                var (fi, gi) = GTA5toMTA.Core.DffOpt.DffDocument.AtomicIndices(a);
                var g = doc.Geometries[gi];
                return $"{doc.Frames[fi].Name}: doc {g.Triangles.Count} lua {(int)t.Get("atomics").Table.Get(i + 1).Table.Get("triangles").Number} editable {g.Editable} {g.NotEditableReason} binmesh {g.HasBinMesh} type {g.BinMeshType}";
            })));
            Assert.Equal(noDam, (int)t.Get("trianglesNoDam").Number);
            Assert.Equal(verts, (int)t.Get("vertices").Number);
            Assert.Equal(doc.Atomics.Count, t.Get("atomics").Table.Length);
            var first = t.Get("atomics").Table.Get(1).Table;
            var (f0, _) = GTA5toMTA.Core.DffOpt.DffDocument.AtomicIndices(doc.Atomics[0]);
            Assert.Equal(doc.Frames[f0].Name, first.Get("frame").String);
        }

        [Fact]
        public void MtaResource_LuaDffReader_MatchesTheConverter_OnTheTestCar()
        {
            var (asset, _) = ConvertTestCar(new ConversionConfig { AllowTextureStandIns = true });
            AssertLuaMatches(File.ReadAllBytes(asset.DffPath));

            // the generated client.lua (with the reader) is valid Lua and has the test commands
            string resDir = Directory.GetDirectories(Path.GetDirectoryName(asset.DffPath)!, "*", SearchOption.TopDirectoryOnly)
                .Concat(Directory.GetDirectories(Path.GetDirectoryName(Path.GetDirectoryName(asset.DffPath)!)!, "*", SearchOption.AllDirectories))
                .FirstOrDefault(d => File.Exists(Path.Combine(d, "client.lua")));
            Assert.NotNull(resDir);
            string client = File.ReadAllText(Path.Combine(resDir!, "client.lua"));
            new Script().LoadString(client);
            Assert.Contains("function dffStats", client);
            Assert.Contains("addCommandHandler(\"vstats\"", client);
            Assert.Contains("getTickCount()", client);
            Assert.Contains("addCommandHandler(\"dmgtest\"", File.ReadAllText(Path.Combine(resDir!, "server.lua")));
        }

        [Fact]
        public void MtaResource_LuaDffReader_MatchesTheConverter_OnARealVehicleDff()
        {
            // a real converted vehicle (the Patrol sample) when the repository has one; skipped otherwise
            string path = Path.Combine(FindRepoRoot(), "samples", "out", "mta_vtcss", "vtcss.dff");
            if (!File.Exists(path)) return;
            AssertLuaMatches(File.ReadAllBytes(path));
        }

        [Fact]
        public void FidelityGate_SeparateRearWheel_IsCountedApart_AndTheFrontWheelStillMatches()
        {
            // The C6 case: GTA V has a front wheel (wheel_lf) and a different rear wheel (wheel_lr). SA has one wheel model,
            // so the DFF carries the front wheel mirrored onto 'wheel'. The front must match exactly; the rear must be
            // reported as not exportable, not mixed into the wheel match (which made everything "lost" and "added").
            var wheel = TestFixtures.CreateLargeGridMesh(6, 6, materialCount: 1);
            foreach (var i in Enumerable.Range(0, wheel.Vertices.Count))
            {
                var v = wheel.Vertices[i];
                v.Position = new Vector3(0.85f + v.Position.X * 0.01f, 1.3f + v.Position.Y * 0.05f, 0.35f + v.Position.Z);
                wheel.Vertices[i] = v;
            }
            byte[] dff = DffWriter.Build(new List<MeshData> { wheel }, "wheel");
            var labels = new[] { "car_hi.yft child 'wheel_lf' -> wheel_lf_src", "car_hi.yft child 'wheel_lr' -> wheel_lb_src" };
            Vector3 M(Vector3 p) => new Vector3(-p.X, p.Y, p.Z);
            var src = new List<SourceTriangle>();
            foreach (var t in wheel.Triangles)   // left front = mirror of the exported wheel (winding swapped by the mirror)
                src.Add(new SourceTriangle(M(wheel.Vertices[t.A].Position), M(wheel.Vertices[t.C].Position), M(wheel.Vertices[t.B].Position), 0));
            int rearCount = 0;
            foreach (var t in wheel.Triangles.Take(40))   // a different, smaller rear wheel at the back
            {
                Vector3 R(Vector3 p) => new Vector3(-p.X, p.Y - 2.6f, p.Z * 1.1f);
                src.Add(new SourceTriangle(R(wheel.Vertices[t.A].Position), R(wheel.Vertices[t.C].Position), R(wheel.Vertices[t.B].Position), 1));
                rearCount++;
            }

            var rep = VehicleFidelity.Compare(src, labels, dff, expectedAdded: 0, decimated: false);
            Assert.Equal("pass", rep.Status);
            Assert.Equal(0, rep.Lost);
            Assert.Equal(0, rep.Added);
            Assert.Equal(wheel.Triangles.Count, rep.MatchedMirroredWheel);
            Assert.Equal(rearCount, rep.RearWheelNotExported);
            Assert.Equal(rearCount, rep.RearWheelBySource[labels[1]]);
            Assert.Contains("separate rear wheel not exportable to SA", rep.Summary());

            // a front-wheel triangle missing from the DFF is still a loss
            var broken = src.ToList();
            broken.Add(new SourceTriangle(new Vector3(-0.9f, 1.2f, 0.9f), new Vector3(-0.8f, 1.2f, 0.9f), new Vector3(-0.9f, 1.3f, 0.9f), 0));
            var r2 = VehicleFidelity.Compare(broken, labels, dff, 0, false);
            Assert.Equal("fail", r2.Status);
            Assert.Equal(1, r2.Lost);
        }

        private static string FindRepoRoot()
        {
            var d = new DirectoryInfo(AppContext.BaseDirectory);
            while (d != null && !Directory.Exists(Path.Combine(d.FullName, "samples"))) d = d.Parent;
            return d?.FullName ?? AppContext.BaseDirectory;
        }
    }
}
