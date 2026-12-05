using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using GTA5toMTA.Core.Config;
using GTA5toMTA.Core.Mesh;
using GTA5toMTA.Core.RenderWare;
using GTA5toMTA.Core.Vehicles;
using Xunit;

namespace GTA5toMTA.Tests
{
    public class DecimationAndCollisionTests
    {
        /// <summary>20x20 grid (800 triangles) whose middle column is a UV seam: duplicated vertex records.</summary>
        private static MeshData GridWithUvSeam(int materialCount = 2)
        {
            var grid = TestFixtures.CreateLargeGridMesh(20, 20, materialCount);
            const int stride = 21;
            var twin = new Dictionary<int, int>();
            for (int y = 0; y <= 20; y++)
            {
                int i = y * stride + 10;
                var v = grid.Vertices[i];
                v.Uv += new Vector2(0.5f, 0f); // different UV island on the right side
                twin[i] = grid.Vertices.Count;
                grid.Vertices.Add(v);
            }
            for (int t = 0; t < grid.Triangles.Count; t++)
            {
                var tri = grid.Triangles[t];
                float cx = (grid.Vertices[tri.A].Position.X + grid.Vertices[tri.B].Position.X + grid.Vertices[tri.C].Position.X) / 3f;
                if (cx < 1.0f) continue; // left of the seam keeps the originals
                int R(int i) => twin.TryGetValue(i, out int j) ? j : i;
                grid.Triangles[t] = new MeshTriangle(R(tri.A), R(tri.B), R(tri.C), tri.MaterialIndex);
            }
            return grid;
        }

        private static List<(Vector3 A, Vector3 B)> OpenEdgesByPosition(MeshData mesh)
        {
            var key = new Func<Vector3, (long, long, long)>(p => ((long)Math.Round(p.X * 1e4), (long)Math.Round(p.Y * 1e4), (long)Math.Round(p.Z * 1e4)));
            var count = new Dictionary<((long, long, long), (long, long, long)), (int N, Vector3 A, Vector3 B)>();
            foreach (var t in mesh.Triangles)
            {
                var idx = new[] { t.A, t.B, t.C };
                for (int k = 0; k < 3; k++)
                {
                    var a = mesh.Vertices[idx[k]].Position;
                    var b = mesh.Vertices[idx[(k + 1) % 3]].Position;
                    var ka = key(a); var kb = key(b);
                    var e = ka.CompareTo(kb) < 0 ? (ka, kb) : (kb, ka);
                    count[e] = count.TryGetValue(e, out var c) ? (c.N + 1, c.A, c.B) : (1, a, b);
                }
            }
            return count.Values.Where(c => c.N == 1).Select(c => (c.A, c.B)).ToList();
        }

        [Fact]
        public void Qem_UvSeamTwinsMoveTogether_NoCracks()
        {
            var grid = GridWithUvSeam();
            var dec = QemDecimator.Decimate(grid, new DecimationOptions { TargetTriangles = 150 }, out var stats);

            Assert.True(dec.Triangles.Count <= 160, $"{dec.Triangles.Count} triangles");
            Assert.True(stats.ReachedTarget);
            // Every open edge must lie on the grid's outer border (x or y = 0 or 2): no holes along the UV seam.
            bool OnBorder(Vector3 p, Func<Vector3, float> axis, float v) => Math.Abs(axis(p) - v) < 1e-3f;
            foreach (var (a, b) in OpenEdgesByPosition(dec))
            {
                bool border =
                    (OnBorder(a, p => p.X, 0) && OnBorder(b, p => p.X, 0)) || (OnBorder(a, p => p.X, 2) && OnBorder(b, p => p.X, 2)) ||
                    (OnBorder(a, p => p.Y, 0) && OnBorder(b, p => p.Y, 0)) || (OnBorder(a, p => p.Y, 2) && OnBorder(b, p => p.Y, 2));
                Assert.True(border, $"crack: open edge {a} - {b} inside the mesh");
            }
            // The seam survives: coincident vertex records with different UVs (two islands, not one smeared one).
            var seamTwins = dec.Vertices.GroupBy(v => (Math.Round(v.Position.X, 4), Math.Round(v.Position.Y, 4), Math.Round(v.Position.Z, 4)))
                .Count(g => g.Select(v => Math.Round(v.Uv.X, 3)).Distinct().Count() > 1);
            Assert.True(seamTwins > 0, "UV seam collapsed into one island");
        }

        [Fact]
        public void Qem_LockedMaterialIsUntouched_AndFloorAndWeightsHold()
        {
            var grid = GridWithUvSeam();
            int lockedBefore = grid.Triangles.Count(t => t.MaterialIndex == 1);
            var lockedPositions = new HashSet<Vector3>(grid.Triangles.Where(t => t.MaterialIndex == 1)
                .SelectMany(t => new[] { t.A, t.B, t.C }).Select(i => grid.Vertices[i].Position));

            var locked = QemDecimator.Decimate(grid, new DecimationOptions { TargetTriangles = 100, IsMaterialLocked = m => m == 1 }, out _);
            Assert.Equal(lockedBefore, locked.Triangles.Count(t => t.MaterialIndex == 1));
            foreach (var t in locked.Triangles.Where(t => t.MaterialIndex == 1))
                foreach (int i in new[] { t.A, t.B, t.C })
                    Assert.Contains(locked.Vertices[i].Position, lockedPositions);

            // Keep floor: material 0 keeps at least half of its 400 triangles even with a target of 100.
            var floored = QemDecimator.Decimate(grid, new DecimationOptions { TargetTriangles = 100, MaterialMinKeep = m => m == 0 ? 0.5 : 0.0 }, out var fs);
            Assert.True(floored.Triangles.Count(t => t.MaterialIndex == 0) >= 200);
            Assert.False(fs.ReachedTarget);

            // Triangle weights: each triangle counts twice (a damaged copy), so a 400 budget keeps ~200 triangles.
            var weighted = QemDecimator.Decimate(grid, new DecimationOptions { TargetTriangles = 400, TriangleWeight = _ => 2.0 }, out var ws);
            Assert.True(weighted.Triangles.Count <= 200 && weighted.Triangles.Count >= 180, $"{weighted.Triangles.Count}");
            Assert.True(ws.WeightedAfter <= 400);
        }

        [Fact]
        public void Qem_IsFastOnLargeMeshes()
        {
            // Regression: long.GetHashCode collisions on edge keys made a 460k-triangle car take 380 s.
            var grid = TestFixtures.CreateLargeGridMesh(300, 300, materialCount: 3); // 180k triangles
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var dec = QemDecimator.Decimate(grid, new DecimationOptions { TargetTriangles = 20000 }, out var stats);
            sw.Stop();
            Assert.True(stats.ReachedTarget);
            Assert.True(sw.Elapsed.TotalSeconds < 20, $"took {sw.Elapsed.TotalSeconds:0.0}s");
        }

        [Fact]
        public void Col3_ShadowMeshAndSphereSurfaces_RoundTrip()
        {
            var col = new ColModelData { Name = "veh_col" };
            col.Spheres.Add(new ColSphere { Center = new Vector3(0.5f, 1.2f, 0.3f), Radius = 0.6f, Surface = new ColSurface { Material = 63, Flag = 5, Brightness = 187, Light = 64 } });
            col.Spheres.Add(new ColSphere { Center = new Vector3(-0.5f, -1.2f, 0.3f), Radius = 0.6f, Surface = new ColSurface { Material = 63, Flag = 2 } });
            var hull = VehicleCollisionBuilder.ConvexHull(new List<Vector3>
            {
                new Vector3(-1, -2, -0.5f), new Vector3(1, -2, -0.5f), new Vector3(1, 2, -0.5f), new Vector3(-1, 2, -0.5f),
                new Vector3(-1, -2, 1), new Vector3(1, -2, 1), new Vector3(1, 2, 1), new Vector3(-1, 2, 1),
                new Vector3(0, 0, 1) // coplanar with the top face: must not produce overlapping faces
            });
            Assert.Equal(12, hull.Faces.Count); // closed box hull, coplanar point ignored
            col.Vertices.AddRange(hull.Vertices);
            foreach (var f in hull.Faces) col.Faces.Add(new ColFace { A = f.A, B = f.B, C = f.C, Material = 63 });
            col.ShadowVertices.AddRange(hull.Vertices);
            foreach (var f in hull.Faces) col.ShadowFaces.Add(new ColFace { A = f.A, B = f.B, C = f.C, Material = 63 });
            GTA5toMTA.Core.Collision.ColConverter.FinalizeBounds(col);

            using var ms = new MemoryStream(Col3Writer.Build(col));
            var summary = Col3Reader.ReadAndValidate(ms);
            Assert.Equal(2, summary.SphereCount);
            Assert.Equal(5, summary.Spheres[0].Surface.Flag);
            Assert.Equal(187, summary.Spheres[0].Surface.Brightness);
            Assert.Equal(12, summary.FaceCount);
            Assert.Equal(12u, summary.ShadowFaceCount);
            Assert.Equal(8, summary.ShadowVertexCount);
            Assert.True((summary.Flags & 16u) != 0);
            Assert.Equal(12, summary.FaceMaterials[63]);
        }

        [Fact]
        public void DecimationPresets_MapToBudgets()
        {
            // Part 10: no decimation unless asked for (the source must come through triangle for triangle by default)
            Assert.Equal(0, new ConversionConfig { AllowTextureStandIns = true }.EffectiveVehicleTriangleBudget);
            Assert.Equal(100000, new ConversionConfig { AllowTextureStandIns = true, VehicleDecimation = DecimationPreset.Balanced }.EffectiveVehicleTriangleBudget);
            Assert.Equal(0, new ConversionConfig { AllowTextureStandIns = true, VehicleDecimation = DecimationPreset.Off }.EffectiveVehicleTriangleBudget);
            Assert.Equal(150000, new ConversionConfig { AllowTextureStandIns = true, VehicleDecimation = DecimationPreset.Light }.EffectiveVehicleTriangleBudget);
            Assert.Equal(60000, new ConversionConfig { AllowTextureStandIns = true, VehicleDecimation = DecimationPreset.Aggressive }.EffectiveVehicleTriangleBudget);
            Assert.Equal(45000, new ConversionConfig { AllowTextureStandIns = true, VehicleDecimation = DecimationPreset.Aggressive, VehicleTriangleBudget = 45000 }.EffectiveVehicleTriangleBudget);
        }
    }
}
