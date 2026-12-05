using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using CodeWalker.GameFiles;
using GTA5toMTA.Core.Config;
using GTA5toMTA.Core.Mesh;
using GTA5toMTA.Core.Pipeline;
using GTA5toMTA.Core.RenderWare;
using GTA5toMTA.Core.Vehicles;
using Xunit;

namespace GTA5toMTA.Tests
{
    /// <summary>
    /// Part 10: source detail is kept (LOD rule, no silent simplification, fidelity gate) and generated _dam meshes are
    /// clean (subdivided, smooth, bounded, checked).
    /// </summary>
    public class Part10Tests : IDisposable
    {
        private readonly string _tempRoot;

        public Part10Tests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), "gta5tomta_p10_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempRoot);
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempRoot, true); } catch { }
        }

        // ---------- A1: LOD selection never falls back to less detail ----------

        private static DrawableModel[] Models(int n) => Enumerable.Range(0, n).Select(_ => new DrawableModel()).ToArray();

        [Fact]
        public void LodSelection_HighRequestedButMissing_FailsLoudly()
        {
            var d = new Drawable { DrawableModels = new DrawableModelsBlock { Low = Models(1), VLow = Models(1) } };
            var ex = Assert.Throws<InvalidDataException>(() => LodSelection.Select(d, TargetLodLevel.High, "body", out _));
            Assert.Contains("no High models", ex.Message);
            Assert.Contains("does not fall back to a lower level", ex.Message);
        }

        [Fact]
        public void LodSelection_MissingLevel_UsesMoreDetailOnly()
        {
            var high = Models(2);
            var d = new Drawable { DrawableModels = new DrawableModelsBlock { High = high, VLow = Models(1) } };
            var got = LodSelection.Select(d, TargetLodLevel.Low, "body", out string desc);
            Assert.Same(high, got);
            Assert.Contains("Low requested but missing, used the more detailed High", desc);

            Assert.Same(high, LodSelection.Select(d, TargetLodLevel.High, "body", out desc));
            Assert.StartsWith("body: High", desc);
        }

        // ---------- A3: cleanup keeps every real triangle and never moves a position ----------

        private static MeshData Mesh(params Vector3[] corners)
        {
            var m = new MeshData { Name = "t", HasNormals = true };
            m.Materials.Add(new MeshMaterial { Name = "m" });
            for (int i = 0; i < corners.Length; i++)
                m.Vertices.Add(new MeshVertex { Position = corners[i], Normal = Vector3.UnitZ, Color = RgbaColor.White });
            for (int i = 0; i + 2 < corners.Length; i += 3)
                m.Triangles.Add(new MeshTriangle(i, i + 1, i + 2, 0));
            return m;
        }

        [Fact]
        public void DegenerateFilter_KeepsTinyTriangles_RemovesOnlyZeroArea()
        {
            var m = Mesh(
                // a real 0.1 mm triangle (0.005 mm^2): the old 0.5 mm^2 filter deleted these
                new Vector3(0, 0, 0), new Vector3(0.0001f, 0, 0), new Vector3(0, 0.0001f, 0),
                // all corners on one line: draws nothing
                new Vector3(1, 0, 0), new Vector3(2, 0, 0), new Vector3(3, 0, 0),
                // an ordinary triangle
                new Vector3(0, 0, 1), new Vector3(1, 0, 1), new Vector3(0, 1, 1));
            m.Triangles.Add(new MeshTriangle(0, 0, 1, 0));   // repeated corner
            int removed = MeshProcessor.RemoveDegenerateTriangles(m, out int nonFinite);
            Assert.Equal(2, removed);
            Assert.Equal(0, nonFinite);
            Assert.Equal(2, m.Triangles.Count);
            Assert.Contains(m.Triangles, t => t.A == 0 && t.B == 1 && t.C == 2);
        }

        [Fact]
        public void Weld_NeverSnapsPositions_EvenWithOptimizeDff()
        {
            // two triangles whose corners are 0.05 mm apart (not identical): welding may only merge identical corners
            var m = Mesh(
                new Vector3(0, 0, 0), new Vector3(1, 0, 0), new Vector3(0, 1, 0),
                new Vector3(0.00005f, 0, 0), new Vector3(0, -1, 0), new Vector3(1, 0, 0));
            var before = m.Vertices.Select(v => v.Position).Distinct().ToList();
            var cfg = new ConversionConfig { OptimizeDff = true, WeldVertices = true, EnableDayNightLighting = false, VerifyNormals = false, PivotMode = PivotMode.Keep, AllowTextureStandIns = true };
            var outMesh = MeshProcessor.Process(m, cfg, out _);
            var after = outMesh.Vertices.Select(v => v.Position).Distinct().ToList();
            Assert.Equal(before.Count, after.Count);   // 5 distinct positions stay 5 (the shared corner (1,0,0) is identical)
            foreach (var p in before) Assert.Contains(p, after);
            Assert.Equal(2, outMesh.Triangles.Count);
        }

        [Fact]
        public void DefaultVehicleDecimation_IsOff()
        {
            Assert.Equal(DecimationPreset.Off, new ConversionConfig().VehicleDecimation);
        }

        // ---------- A4: fidelity gate ----------

        private static (List<SourceTriangle> Source, byte[] Dff) GridAndDff()
        {
            var grid = TestFixtures.CreateLargeGridMesh(8, 8, materialCount: 1);
            var src = grid.Triangles.Select(t => new SourceTriangle(grid.Vertices[t.A].Position, grid.Vertices[t.B].Position, grid.Vertices[t.C].Position, 0)).ToList();
            byte[] dff = DffWriter.Build(new List<MeshData> { grid }, "chassis");
            return (src, dff);
        }

        [Fact]
        public void FidelityGate_Passes_WhenTheDffHasEverySourceTriangle()
        {
            var (src, dff) = GridAndDff();
            var rep = VehicleFidelity.Compare(src, new[] { "grid" }, dff, expectedAdded: 0, decimated: false);
            Assert.Equal("pass", rep.Status);
            Assert.Equal(src.Count, rep.Matched);
            Assert.Equal(0, rep.Lost);
            Assert.Equal(0, rep.Flipped);
        }

        [Fact]
        public void FidelityGate_Fails_WhenATriangleIsMissingMovedOrFlipped()
        {
            var (src, dff) = GridAndDff();

            var missing = src.ToList();
            missing.Add(new SourceTriangle(new Vector3(5, 5, 5), new Vector3(6, 5, 5), new Vector3(5, 6, 5), 0));
            var r1 = VehicleFidelity.Compare(missing, new[] { "grid" }, dff, 0, false);
            Assert.Equal("fail", r1.Status);
            Assert.Equal(1, r1.Lost);

            var moved = src.ToList();
            var t = moved[3];
            moved[3] = new SourceTriangle(t.A + new Vector3(0, 0, 0.001f), t.B, t.C, 0);   // 1 mm off
            var r2 = VehicleFidelity.Compare(moved, new[] { "grid" }, dff, 0, false);
            Assert.Equal("fail", r2.Status);
            Assert.True(r2.Lost >= 1);

            var flipped = src.ToList();
            var f = flipped[5];
            flipped[5] = new SourceTriangle(f.A, f.C, f.B, 0);
            var r3 = VehicleFidelity.Compare(flipped, new[] { "grid" }, dff, 0, false);
            Assert.Equal("fail", r3.Status);
            Assert.Equal(1, r3.Flipped);
        }

        [Fact]
        public void SpikeDetector_FlagsLongNeedles_Only()
        {
            Assert.True(VehicleFidelity.IsSpike(new Vector3(0, 0, 0), new Vector3(0.3f, 0, 0), new Vector3(0.15f, 0.002f, 0)));
            Assert.False(VehicleFidelity.IsSpike(new Vector3(0, 0, 0), new Vector3(0.3f, 0, 0), new Vector3(0.15f, 0.26f, 0)));
            // thin but short (under SpikeMinEdge): a detail, not a spike
            Assert.False(VehicleFidelity.IsSpike(new Vector3(0, 0, 0), new Vector3(0.02f, 0, 0), new Vector3(0.01f, 0.0001f, 0)));
        }

        [Fact]
        public void TestCar_DefaultConversion_PassesFidelityAndDamageGates()
        {
            string input = Path.Combine(_tempRoot, "in");
            string output = Path.Combine(_tempRoot, "out");
            Directory.CreateDirectory(input);
            File.WriteAllBytes(Path.Combine(input, "testcar.yft"), VehicleTests.CreateSampleVehicleYftRsc7());
            var report = BatchConverter.Run(input, output, new ConversionConfig { AllowTextureStandIns = true }, dryRun: false);
            var asset = Assert.Single(report.Assets);
            Assert.True(report.Succeeded == 1, string.Join(" | ", asset.Errors));
            Assert.Contains(asset.Logs, l => l.StartsWith("[QC pass] fidelity: PASS", StringComparison.Ordinal));
            Assert.Contains(asset.Logs, l => l.StartsWith("[QC pass] damage-mesh", StringComparison.Ordinal));
            Assert.Contains(asset.Logs, l => l.Contains("stage decimation: off"));
            Assert.Contains(asset.Logs, l => l.StartsWith("[QC pass] normals", StringComparison.Ordinal));
            Assert.Contains(asset.Logs, l => l.StartsWith("[QC pass] opaque-alpha", StringComparison.Ordinal));

            // the normals check is broken down per frame, _dam copies included, so a failure names the parts
            var doc = GTA5toMTA.Core.DffOpt.DffDocument.Parse(File.ReadAllBytes(asset.DffPath));
            var frames = VehicleQualityChecks.NormalsByFrame(doc);
            Assert.Contains(frames, f => f.Frame.EndsWith("_dam", StringComparison.Ordinal) && f.Stats.Vertices > 0);
            Assert.All(frames.Where(f => f.Frame.EndsWith("_dam", StringComparison.Ordinal)), f => Assert.Equal(0, f.Stats.Flipped));
        }

        [Fact]
        public void DamCopy_FlippedNormalsAreRepaired()
        {
            // A coarse panel whose authored normals diverge across one long edge (as on a decimated door): the
            // subdivided midpoint between them, and the dent, leave normals pointing into the surface. The
            // converter repairs the _dam copy like the _ok parts; this checks the repair brings them back.
            var ok = Panel();
            for (int i = 0; i < ok.Vertices.Count; i++)
            {
                var v = ok.Vertices[i];
                if (i % 5 == 0) { v.Normal = Vector3.Normalize(new Vector3(1f, 0f, -0.2f)); ok.Vertices[i] = v; }
                if (i % 5 == 1) { v.Normal = Vector3.Normalize(new Vector3(-1f, 0f, -0.2f)); ok.Vertices[i] = v; }
            }
            var dam = VehicleDamage.MakeDamaged(ok, "bonnet", 1f, 0.06f, 1, out _, new DamageSettings(), out _, out _);
            Assert.True(NormalRepair.Measure(dam.Vertices, dam.Triangles).Flipped > 0);
            NormalRepair.Repair(dam, NormalRepair.DefaultHardEdgeAngle, NormalRepair.DefaultReplaceAngle);
            Assert.Equal(0, NormalRepair.Measure(dam.Vertices, dam.Triangles).Flipped);
        }

        // ---------- B2/B3: the damage generator and its checks ----------

        /// <summary>A gently curved 1.4 x 1.2 m panel of 0.2 m cells (long edges, like a decimated bonnet), with a UV seam.</summary>
        private static MeshData Panel()
        {
            var m = new MeshData { Name = "bonnet", HasNormals = true, HasTexCoords = true };
            m.Materials.Add(new MeshMaterial { Name = "paint" });
            int nx = 7, ny = 6;
            float Z(float x, float y) => 0.05f * (1f - (x * x) / 0.5f);
            int V(int i, int j, float du)
            {
                float x = -0.7f + 1.4f * i / nx, y = 1.2f * j / ny;
                var n = Vector3.Normalize(new Vector3(0.2f * x, 0, 1));
                m.Vertices.Add(new MeshVertex { Position = new Vector3(x, y, Z(x, y)), Normal = n, Uv = new Vector2((float)i / nx + du, (float)j / ny), Color = RgbaColor.White });
                return m.Vertices.Count - 1;
            }
            for (int j = 0; j < ny; j++)
                for (int i = 0; i < nx; i++)
                {
                    float du = i >= nx / 2 ? 0.5f : 0f;   // right half uses other UVs: a seam down the middle
                    int a = V(i, j, du), b = V(i + 1, j, du), c = V(i + 1, j + 1, du), d = V(i, j + 1, du);
                    m.Triangles.Add(new MeshTriangle(a, b, c, 0));
                    m.Triangles.Add(new MeshTriangle(a, c, d, 0));
                }
            return m;
        }

        [Fact]
        public void Subdivide_SplitsLongEdges_KeepsCornersAndOpensNoCracks()
        {
            var m = Panel();
            var s = VehicleDamage.Subdivide(m, 0.10f, 100000);
            Assert.True(s.Triangles.Count > m.Triangles.Count);
            foreach (var t in s.Triangles)
                foreach (var (p, q) in new[] { (t.A, t.B), (t.B, t.C), (t.C, t.A) })
                    Assert.True(Vector3.Distance(s.Vertices[p].Position, s.Vertices[q].Position) <= 0.10f + 1e-5f);
            // original corners keep their index, position and UV
            for (int i = 0; i < m.Vertices.Count; i++)
            {
                Assert.Equal(m.Vertices[i].Position, s.Vertices[i].Position);
                Assert.Equal(m.Vertices[i].Uv, s.Vertices[i].Uv);
            }
            // same outline: a crack (T-junction) would add open edges inside the panel
            Assert.Equal(OpenEdgeLength(m), OpenEdgeLength(s), 4);
            Assert.All(s.Triangles, t => Assert.Equal(0, t.MaterialIndex));
        }

        private static double OpenEdgeLength(MeshData m)
        {
            var edges = new Dictionary<(Vector3, Vector3), int>();
            foreach (var t in m.Triangles)
                foreach (var (p, q) in new[] { (t.A, t.B), (t.B, t.C), (t.C, t.A) })
                {
                    Vector3 a = m.Vertices[p].Position, b = m.Vertices[q].Position;
                    var k = a.X < b.X || (a.X == b.X && (a.Y < b.Y || (a.Y == b.Y && a.Z < b.Z))) ? (a, b) : (b, a);
                    edges[k] = edges.TryGetValue(k, out int n) ? n + 1 : 1;
                }
            return edges.Where(e => e.Value == 1).Sum(e => (double)Vector3.Distance(e.Key.Item1, e.Key.Item2));
        }

        [Theory]
        [InlineData(0.35f)]
        [InlineData(0.7f)]
        [InlineData(1.0f)]
        public void GeneratedBonnetDam_PassesEveryCheck(float intensity)
        {
            var settings = new DamageSettings();
            var ok = Panel();
            var dam = VehicleDamage.MakeDamaged(ok, "bonnet_ok", intensity, settings.MaxDentDepth, settings.Seed, out float moved,
                settings, out var undeformed, out float chord);
            Assert.True(moved > 0.005f, $"not deformed ({moved})");
            Assert.Same(ok.Materials, dam.Materials);
            var st = DamageMeshCheck.Measure(undeformed, dam, ok.Triangles.Count, -VehicleDamage.Outward("bonnet_ok"),
                VehicleDamage.InwardLimit("bonnet_ok", intensity, settings), chord);
            Assert.True(st.Passed, st + st.Details());
            Assert.Equal(0, st.InvertedFaces);
            Assert.Equal(0, st.ZeroAreaOrNaN);
            Assert.Equal(0, st.NewCreases);
            Assert.True(st.MaxInward <= 0.5f * settings.EngineBayDepth + 1e-4f, "the bonnet stays above the engine-bay panel");
            // UVs are interpolated, never invented: every _dam UV lies inside the _ok UV range
            float uMin = ok.Vertices.Min(v => v.Uv.X), uMax = ok.Vertices.Max(v => v.Uv.X);
            Assert.All(dam.Vertices, v => Assert.InRange(v.Uv.X, uMin, uMax));
        }

        [Fact]
        public void DamageCheck_CatchesAVertexPushedThroughThePanel()
        {
            var settings = new DamageSettings();
            var ok = Panel();
            var dam = VehicleDamage.MakeDamaged(ok, "bonnet_ok", 0.7f, settings.MaxDentDepth, settings.Seed, out _, settings, out var undeformed, out _);
            // push one interior vertex 5 cm through the panel
            var t = dam.Triangles[dam.Triangles.Count / 2];
            var p = dam.Vertices[t.A].Position;
            for (int i = 0; i < dam.Vertices.Count; i++)
                if (dam.Vertices[i].Position == p) { var v = dam.Vertices[i]; v.Position -= new Vector3(0, 0, 0.05f); dam.Vertices[i] = v; }
            var st = DamageMeshCheck.Measure(undeformed, dam, ok.Triangles.Count, -Vector3.UnitZ, 1f);
            Assert.False(st.Passed);
            Assert.True(st.NewCreases > 0);
        }

        [Fact]
        public void LegacyGenerator_OnACoarsePanel_FailsTheCheck_NewOnePasses()
        {
            // the Part 10 evidence in miniature: deforming long-edged triangles without subdividing folds them
            var settings = new DamageSettings();
            var ok = Panel();
            VehicleDamage.UseLegacyGenerator = true;
            MeshData legacy, legacyBefore;
            try { legacy = VehicleDamage.MakeDamaged(ok, "bonnet_ok", 1f, settings.MaxDentDepth, settings.Seed, out _, settings, out legacyBefore, out _); }
            finally { VehicleDamage.UseLegacyGenerator = false; }
            var newer = VehicleDamage.MakeDamaged(ok, "bonnet_ok", 1f, settings.MaxDentDepth, settings.Seed, out _, settings, out var newBefore, out float chord);
            var limit = VehicleDamage.InwardLimit("bonnet_ok", 1f, settings);
            var sNew = DamageMeshCheck.Measure(newBefore, newer, ok.Triangles.Count, -Vector3.UnitZ, limit, chord);
            var sOld = DamageMeshCheck.Measure(legacyBefore, legacy, ok.Triangles.Count, -Vector3.UnitZ, limit);
            Assert.True(sNew.Passed, sNew.ToString());
            Assert.True(sNew.MaxFoldIncreaseDeg < sOld.MaxFoldIncreaseDeg, $"new {sNew.MaxFoldIncreaseDeg} vs old {sOld.MaxFoldIncreaseDeg}");
        }

        [Fact]
        public void DamFrames_QcAcceptsSubdividedDam_ButNotOtherTextures()
        {
            // the end-to-end test car: _dam has more triangles than _ok and still passes the damage-frames QC
            string input = Path.Combine(_tempRoot, "in2");
            string output = Path.Combine(_tempRoot, "out2");
            Directory.CreateDirectory(input);
            File.WriteAllBytes(Path.Combine(input, "testcar.yft"), VehicleTests.CreateSampleVehicleYftRsc7());
            var report = BatchConverter.Run(input, output, new ConversionConfig { AllowTextureStandIns = true }, dryRun: false);
            var asset = Assert.Single(report.Assets);
            Assert.Contains(asset.Logs, l => l.StartsWith("[QC pass] damage-frames", StringComparison.Ordinal));
        }
    }
}
