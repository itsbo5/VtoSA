using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using GTA5toMTA.Core.Config;
using GTA5toMTA.Core.DffOpt;
using GTA5toMTA.Core.Mesh;
using GTA5toMTA.Core.Pipeline;
using GTA5toMTA.Core.RenderWare;
using Xunit;

namespace GTA5toMTA.Tests
{
    /// <summary>
    /// Part 6, the DFF size reducer. Golden checks on DFFs made by our own converter (stock game files cannot ship
    /// with the tests): lossless runs draw the same triangles, the frame tree never changes, every output reloads,
    /// and a file that fails validation produces no output.
    /// </summary>
    public class DffOptTests : IDisposable
    {
        private readonly string _tempRoot;

        public DffOptTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), "gta5tomta_dffopt_tests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempRoot);
        }

        public void Dispose()
        {
            try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        // ------------------------------------------------------------------ fixtures

        /// <summary>A wavy grid prop (strips on) with a duplicated triangle on duplicated vertices.</summary>
        private static byte[] PropDff(int grid = 24)
        {
            var m = TestFixtures.CreateLargeGridMesh(grid, grid, 2);
            var t0 = m.Triangles[0];
            int b = m.Vertices.Count;
            m.Vertices.Add(m.Vertices[t0.A]); m.Vertices.Add(m.Vertices[t0.B]); m.Vertices.Add(m.Vertices[t0.C]);
            m.Triangles.Add(new MeshTriangle(b, b + 1, b + 2, t0.MaterialIndex));
            return DffWriter.Build(new List<MeshData> { m }, "testprop", optimizeBinMeshStrips: true);
        }

        private byte[] VehicleDff()
        {
            string inDir = Path.Combine(_tempRoot, "veh_in"), outDir = Path.Combine(_tempRoot, "veh_out");
            Directory.CreateDirectory(inDir);
            File.WriteAllBytes(Path.Combine(inDir, "testcar.yft"), VehicleTests.CreateSampleVehicleYftRsc7());
            File.WriteAllBytes(Path.Combine(inDir, "testcar.ytd"), TestFixtures.CreateSampleYtdRsc7("car_body_tex", withAlpha: false));
            var report = BatchConverter.Run(inDir, outDir, new ConversionConfig { AllowTextureStandIns = true }, dryRun: false);
            Assert.Equal(1, report.Succeeded);
            return File.ReadAllBytes(Path.Combine(outDir, "testcar.dff"));
        }

        /// <summary>The prop with a Skin plugin (2 bones, every vertex fully on bone 0) added to its geometry.</summary>
        private static byte[] SkinnedDff()
        {
            var doc = DffDocument.Parse(PropDff(16));
            var g = doc.Geometries[0];
            int nv = g.VertexCount;
            var data = new List<byte> { 2, 2, 2, 0, 0, 1 };
            for (int i = 0; i < nv; i++) data.AddRange(new byte[] { 0, 1, 0, 0 });
            for (int i = 0; i < nv; i++) { data.AddRange(BitConverter.GetBytes(1f)); data.AddRange(new byte[12]); }
            var tail = new byte[2 * 64 + 12];
            for (int i = 0; i < tail.Length; i++) tail[i] = (byte)(i * 7);
            data.AddRange(tail);
            var ext = g.Source.Find(3).Expand();
            ext.Children.Add(new RwChunk(ChunkIds.SkinPlg, g.Source.Version, data.ToArray()));
            return doc.Serialize(keepTrailingPadding: true);
        }

        private static byte[] Run(byte[] input, DffOptRequest req, out DffOptFileReport report)
        {
            report = new DffOptFileReport { File = "test.dff" };
            return DffOptimizer.Optimize(input, req, report);
        }

        private static DffOptCheck Check(DffOptFileReport r, string name) => r.Validation.Single(c => c.Name == name);

        private static List<string> FrameNames(DffDocument d) => d.Frames.Select(f => f.Name).ToList();

        // ------------------------------------------------------------------ chunk codec

        [Fact]
        public void ParseAndSerialize_UnchangedDocument_IsByteIdentical()
        {
            foreach (var bytes in new[] { PropDff(), VehicleDff(), SkinnedDff() })
            {
                var doc = DffDocument.Parse(bytes);
                Assert.Equal(bytes, doc.Serialize(keepTrailingPadding: true));
                Assert.All(doc.Geometries, g => Assert.True(g.Editable, g.NotEditableReason));
            }
        }

        [Fact]
        public void ParseAndSerialize_FullReEncode_KeepsTheSameTriangles()
        {
            var bytes = VehicleDff();
            var a = DffDocument.Parse(bytes);
            var b = DffDocument.Parse(bytes);
            foreach (var g in b.Geometries) g.Modified = true; // every geometry rebuilt from its decoded data
            var c = DffDocument.Parse(b.Serialize(keepTrailingPadding: true));
            Assert.Equal(a.Geometries.Count, c.Geometries.Count);
            for (int i = 0; i < a.Geometries.Count; i++)
            {
                string Key(EditableGeometry g, OptTriangle t) => $"{g.Positions[t.A]}|{g.Positions[t.B]}|{g.Positions[t.C]}|{t.Mat}";
                Assert.Equal(a.Geometries[i].Triangles.Select(t => Key(a.Geometries[i], t)).OrderBy(s => s),
                             c.Geometries[i].Triangles.Select(t => Key(c.Geometries[i], t)).OrderBy(s => s));
            }
        }

        // ------------------------------------------------------------------ lossless golden checks

        [Fact]
        public void Lossless_Prop_DrawsTheSameTriangles_KeepsFrames_AndReloads()
        {
            var input = PropDff();
            var output = Run(input, new DffOptRequest(), out var r);
            Assert.True(r.ValidationPassed, string.Join("; ", r.Validation.Where(c => !c.Passed).Select(c => c.Name + ": " + c.Detail)));
            Assert.NotNull(output);
            Assert.True(output.Length < input.Length);
            Assert.True(Check(r, "same-render").Passed);
            Assert.True(Check(r, "frames").Passed);

            var a = DffDocument.Parse(input);
            var b = DffDocument.Parse(output);
            Assert.Equal(FrameNames(a), FrameNames(b));
            Assert.Equal(a.Clump.Find(ChunkIds.FrameList).ToBytes(), b.Clump.Find(ChunkIds.FrameList).ToBytes());
            Assert.True(b.Geometries[0].Triangles.Count < a.Geometries[0].Triangles.Count); // the duplicate is gone
            string path = Path.Combine(_tempRoot, "prop_out.dff");
            File.WriteAllBytes(path, output);
            DffReader.ReadAndValidate(path); // our converter's reader accepts it
        }

        [Fact]
        public void Lossless_Vehicle_KeepsEveryFramePluginAndMaterial()
        {
            var input = VehicleDff();
            var output = Run(input, new DffOptRequest(), out var r) ?? input; // Unchanged is fine too
            Assert.True(r.ValidationPassed, string.Join("; ", r.Validation.Where(c => !c.Passed).Select(c => c.Name + ": " + c.Detail)));
            Assert.Equal("vehicle", r.Kind);
            foreach (var name in new[] { "frames", "atomics", "plugins", "materials", "same-render", "bounding-spheres" })
                Assert.True(Check(r, name).Passed, name + ": " + Check(r, name).Detail);

            var a = DffDocument.Parse(input);
            var b = DffDocument.Parse(output);
            Assert.Equal(FrameNames(a), FrameNames(b));
            Assert.Contains("wheel_lf_dummy", FrameNames(b));
            Assert.Contains("door_lf_dam", FrameNames(b));
            Assert.Equal(a.Geometries.Count, b.Geometries.Count); // vehicles keep every atomic
            Assert.Equal(a.HasCollision, b.HasCollision);
        }

        // ------------------------------------------------------------------ lossy

        [Fact]
        public void Lossy_Vehicle_SimplifiesOnlyBodyParts_AndLeavesProtectedFramesAlone()
        {
            var input = VehicleDff();
            var output = Run(input, new DffOptRequest { Preset = "heavy" }, out var r) ?? input;
            Assert.True(r.ValidationPassed, string.Join("; ", r.Validation.Where(c => !c.Passed).Select(c => c.Name + ": " + c.Detail)));
            var a = DffDocument.Parse(input);
            var b = DffDocument.Parse(output);
            Assert.Equal(a.Clump.Find(ChunkIds.FrameList).ToBytes(), b.Clump.Find(ChunkIds.FrameList).ToBytes());

            var profile = DffOptProfile.BuiltIn("vehicle");
            foreach (var at in a.Atomics)
            {
                var (fi, gi) = DffDocument.AtomicIndices(at);
                string frame = a.Frames[fi].Name;
                if (!profile.ProtectFrames.Any(p => DffOptProfile.MatchesPattern(frame, p))) continue;
                Assert.Equal(a.Geometries[gi].Triangles.Count, b.Geometries[gi].Triangles.Count);
                Assert.Equal(a.Geometries[gi].Positions.Distinct().OrderBy(p => p.X).ThenBy(p => p.Y).ThenBy(p => p.Z),
                             b.Geometries[gi].Positions.Distinct().OrderBy(p => p.X).ThenBy(p => p.Y).ThenBy(p => p.Z));
            }
            // SA light marker colours survive
            var colours = b.Geometries.SelectMany(g => g.Materials).Select(GeometryOps.ReadMaterial).Select(f => (f.R, f.G, f.B)).ToList();
            Assert.Contains(((byte)255, (byte)175, (byte)0), colours);
            Assert.Contains(((byte)255, (byte)60, (byte)0), colours);
        }

        [Fact]
        public void Lossy_Prop_ReducesTriangles_WithinTheDeviationLimit()
        {
            var input = PropDff(40);
            var output = Run(input, new DffOptRequest { Preset = "medium" }, out var r);
            Assert.NotNull(output);
            Assert.True(r.ValidationPassed, string.Join("; ", r.Validation.Where(c => !c.Passed).Select(c => c.Name + ": " + c.Detail)));
            Assert.True(r.TrianglesAfter < r.TrianglesBefore * 0.75, $"{r.TrianglesBefore} -> {r.TrianglesAfter}");
            Assert.True(Check(r, "deviation").Passed);
            Assert.InRange(r.MaxDeviationRatio, 0f, 0.01f);
            Assert.Equal(DffDocument.Parse(input).Geometries[0].Materials.Count, DffDocument.Parse(output).Geometries[0].Materials.Count);
        }

        [Fact]
        public void Lossy_TriangleTarget_IsReachedOnAFlatEnoughProp()
        {
            var input = PropDff(40);
            Run(input, new DffOptRequest { TargetTriangles = 2000 }, out var r);
            Assert.True(r.ValidationPassed);
            Assert.True(r.TrianglesAfter <= 2100, $"{r.TrianglesAfter} triangles");
        }

        // ------------------------------------------------------------------ skinned models

        [Fact]
        public void Skinned_LossyPreset_RunsLosslessOnly_UnlessForced()
        {
            var input = SkinnedDff();
            Assert.True(DffDocument.Parse(input).Geometries[0].IsSkinned);

            Run(input, new DffOptRequest { Preset = "heavy" }, out var r1);
            Assert.Equal("ped", r1.Kind);
            Assert.True(r1.ValidationPassed);
            // lossless only: at most the duplicate triangle goes (skinned geometry is written as lists, and a re-encode that
            // is not smaller keeps the original bytes)
            Assert.InRange(r1.TrianglesAfter, r1.TrianglesBefore - 1, r1.TrianglesBefore);
            Assert.True(Check(r1, "same-render").Passed);
            Assert.DoesNotContain(r1.Validation, c => c.Name == "deviation");
            Assert.Contains(r1.Warnings, w => w.Contains("skin"));

            var forced = Run(input, new DffOptRequest { Preset = "heavy", ForceLossyOnSkinned = true }, out var r2);
            Assert.True(r2.ValidationPassed, string.Join("; ", r2.Validation.Where(c => !c.Passed).Select(c => c.Name + ": " + c.Detail)));
            Assert.True(r2.TrianglesAfter < r1.TrianglesAfter);
            var a = DffDocument.Parse(input).Geometries[0].Skin;
            var g = DffDocument.Parse(forced).Geometries[0];
            Assert.Equal(g.VertexCount, g.Skin.BoneIndices.Length);
            Assert.Equal(a.Header, g.Skin.Header);
            Assert.Equal(a.Tail, g.Skin.Tail);
        }

        // ------------------------------------------------------------------ batch behaviour

        [Fact]
        public async System.Threading.Tasks.Task Batch_BadFileFails_GoodFileIsWritten_DryRunWritesNothing()
        {
            string inDir = Path.Combine(_tempRoot, "batch_in"), outDir = Path.Combine(_tempRoot, "batch_out");
            Directory.CreateDirectory(inDir);
            File.WriteAllBytes(Path.Combine(inDir, "good.dff"), PropDff());
            File.WriteAllBytes(Path.Combine(inDir, "broken.dff"), new byte[64]);

            var dry = await DffOptBatch.RunAsync(new DffOptBatchOptions { Inputs = { inDir }, OutputFolder = outDir, DryRun = true });
            Assert.Equal(2, dry.Files);
            Assert.False(Directory.Exists(outDir));

            var report = await DffOptBatch.RunAsync(new DffOptBatchOptions { Inputs = { inDir }, OutputFolder = outDir, Threads = 2 });
            Assert.Equal(1, report.Failed);
            Assert.Equal(1, report.Optimized);
            Assert.True(File.Exists(Path.Combine(outDir, "good.dff")));
            Assert.False(File.Exists(Path.Combine(outDir, "broken.dff")));
            Assert.True(File.Exists(Path.Combine(outDir, "dffopt-report.json")));
            Assert.Contains("Failed", File.ReadAllText(Path.Combine(outDir, "dffopt-report.txt")));
        }

        [Fact]
        public async System.Threading.Tasks.Task Batch_NeverOverwritesTheOriginal()
        {
            string dir = Path.Combine(_tempRoot, "same");
            Directory.CreateDirectory(dir);
            string file = Path.Combine(dir, "prop.dff");
            var original = PropDff();
            File.WriteAllBytes(file, original);
            var report = await DffOptBatch.RunAsync(new DffOptBatchOptions { Inputs = { file }, OutputFolder = dir });
            Assert.Equal(original, File.ReadAllBytes(file));
            Assert.All(report.Results, x => Assert.NotEqual("Optimized", x.Status));
        }

        // ------------------------------------------------------------------ strips

        [Fact]
        public void LongStrips_DecodeToTheSameTriangles_AndBeatLists()
        {
            var m = TestFixtures.CreateLargeGridMesh(30, 30, 1);
            var flat = m.Triangles.SelectMany(t => new[] { t.A, t.B, t.C }).ToList();
            var strip = TriStripper.BuildLong(flat);
            Assert.True(TriStripper.Verify(strip, flat));
            Assert.True(strip.Count < flat.Count * 0.8, $"{strip.Count} strip indices for {flat.Count} list indices");
        }

        // ------------------------------------------------------------------ profiles

        [Fact]
        public void Profiles_BuiltInsAreValid_AndBadFilesAreExplained()
        {
            foreach (var name in DffOptProfile.BuiltInNames)
                Assert.Empty(DffOptProfile.BuiltIn(name).Validate());

            var typo = Assert.Throws<InvalidDataException>(() => DffOptProfile.Parse("{ \"Base\": \"vehicle\", \"SimplfyRatio\": 0.5 }", "p.json"));
            Assert.Contains("did you mean 'SimplifyRatio'", typo.Message);
            var range = Assert.Throws<InvalidDataException>(() => DffOptProfile.Parse("{ \"SimplifyRatio\": 2 }", "p.json"));
            Assert.Contains("SimplifyRatio must be in (0, 1]", range.Message);
            var type = Assert.Throws<InvalidDataException>(() => DffOptProfile.Parse("{ \"Primitives\": \"fan\" }", "p.json"));
            Assert.Contains("expected one of Auto, Keep, List, Strip", type.Message);

            var p = DffOptProfile.Parse("{ \"Base\": \"vehicle\", \"ProtectFrames\": [\"bonnet*\"] }", "p.json");
            Assert.Equal(new[] { "bonnet*" }, p.ProtectFrames);   // lists replace the base list
            Assert.Equal(DffModelKind.Vehicle, p.Kind);
            Assert.Throws<ArgumentException>(() => DffOptProfile.BuiltIn("map").ApplyPreset("extreme"));
        }

        // ------------------------------------------------------------------ TXD

        [Fact]
        public void TxdOpt_ResizesAndKeepsNames()
        {
            string inDir = Path.Combine(_tempRoot, "txd_in"), outDir = Path.Combine(_tempRoot, "txd_out");
            Directory.CreateDirectory(inDir);
            File.WriteAllBytes(Path.Combine(inDir, "cube.ydr"), TestFixtures.CreateSampleCubeYdrRsc7("cube_tex"));
            File.WriteAllBytes(Path.Combine(inDir, "cube.ytd"), TestFixtures.CreateSampleYtdRsc7("cube_tex", withAlpha: true));
            BatchConverter.Run(inDir, outDir, new ConversionConfig { AllowTextureStandIns = true }, dryRun: false);
            var txdPath = Directory.EnumerateFiles(outDir, "*.txd", SearchOption.AllDirectories).First();
            var input = File.ReadAllBytes(txdPath);
            var before = TxdFile.Read(input);
            int max = Math.Max(4, before.Textures.Max(t => Math.Max(t.Width, t.Height)) / 2);

            var r = new TxdOptReport { File = "cube.txd" };
            var output = TxdOptimizer.Optimize(input, max, true, r);
            var after = TxdFile.Read(output);
            Assert.Equal(before.Textures.Select(t => t.Name), after.Textures.Select(t => t.Name));
            Assert.All(after.Textures, t => Assert.True(t.Width <= max && t.Height <= max, $"{t.Name} {t.Width}x{t.Height}"));
            Assert.Contains(r.Checks, c => c.StartsWith("strict TXD reader"));
        }
    }
}
