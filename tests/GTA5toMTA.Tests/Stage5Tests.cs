using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Threading;
using GTA5toMTA.Core.RenderWare;
using GTA5toMTA.Core.Config;
using GTA5toMTA.Core.Lighting;
using GTA5toMTA.Core.Mesh;
using GTA5toMTA.Core.Pipeline;
using GTA5toMTA.Core.Reporting;
using Xunit;

namespace GTA5toMTA.Tests
{
    public class Stage5Tests : IDisposable
    {
        private readonly string _tempRoot;

        public Stage5Tests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), "gta5tomta_stage5_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempRoot);
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempRoot, true); } catch { }
        }

        private string MakePropInput(string name, int count)
        {
            string inputDir = Path.Combine(_tempRoot, name);
            Directory.CreateDirectory(inputDir);
            for (int i = 0; i < count; i++)
            {
                File.WriteAllBytes(Path.Combine(inputDir, $"prop_{i:00}.ydr"), TestFixtures.CreateSampleCubeYdrRsc7($"tex_{i:00}"));
                File.WriteAllBytes(Path.Combine(inputDir, $"prop_{i:00}.ytd"), TestFixtures.CreateSampleYtdRsc7($"tex_{i:00}"));
            }
            return inputDir;
        }

        // ---------- resume ----------

        [Fact]
        public void Cache_JournalSurvivesKill_AndCutLineIsIgnored()
        {
            string path = Path.Combine(_tempRoot, "reports", ".cache.json");
            string outFile = Path.Combine(_tempRoot, "a.dff");
            File.WriteAllText(outFile, "x");

            var c1 = new ConversionCache(path);
            c1.Record("job_a", "hashA", "fp", new[] { outFile });
            c1.Record("job_b", "hashB", "fp", new[] { outFile });
            c1.CloseJournal(); // killed: no Save()
            File.AppendAllText(c1.JournalPath, "{\"JobId\":\"job_c\",\"Entry\":{\"InputHa"); // write cut short by the kill
            Assert.False(File.Exists(path));

            var c2 = new ConversionCache(path);
            Assert.Equal(2, c2.ResumedEntries);
            Assert.True(c2.IsUpToDate("job_a", "hashA", "fp"));
            Assert.True(c2.IsUpToDate("job_b", "hashB", "fp"));
            Assert.False(c2.IsUpToDate("job_b", "changed", "fp"));

            c2.Save();
            Assert.True(File.Exists(path));
            Assert.False(File.Exists(c2.JournalPath));
            var c3 = new ConversionCache(path);
            Assert.Equal(0, c3.ResumedEntries);
            Assert.True(c3.IsUpToDate("job_a", "hashA", "fp"));
        }

        [Fact]
        public void Batch_CancelThenRerun_ResumesWithoutRedoingFinishedJobs()
        {
            string inputDir = MakePropInput("resume_in", 6);
            string outputDir = Path.Combine(_tempRoot, "resume_out");
            var cfg = new ConversionConfig { AllowTextureStandIns = true, MaxThreads = 1, SkipStandaloneTexturesAndCollisions = true };

            using var cts = new CancellationTokenSource();
            var r1 = BatchConverter.Run(inputDir, outputDir, cfg, false, p => { if (p.Completed >= 2) cts.Cancel(); }, cts.Token);
            Assert.True(r1.Cancelled);
            int done1 = r1.Succeeded;
            Assert.InRange(done1, 2, 5);
            Assert.Equal(6 - done1, r1.NotStarted);
            Assert.True(File.Exists(Path.Combine(outputDir, "reports", "batch-report.json")));

            var r2 = BatchConverter.Run(inputDir, outputDir, cfg, dryRun: false);
            Assert.False(r2.Cancelled);
            Assert.Equal(done1, r2.CachedSkipped);
            Assert.Equal(6 - done1, r2.Succeeded);
            Assert.Equal(0, r2.Failed);
            Assert.Equal(6, TestFixtures.ConvertedFiles(outputDir, "*.dff").Length);
        }

        [Fact]
        public void Fingerprint_IgnoresThreadAndMemoryOptions_ButNotOutputOptions()
        {
            var a = new ConversionConfig { AllowTextureStandIns = true };
            var b = a.Clone(); b.MaxThreads = 3; b.MaxMemoryMB = 900; b.MemoryWarnFileMB = 4; b.ParallelYmapChunks = false;
            var c = a.Clone(); c.LodTriangleRatio = 0.3f;
            var d = a.Clone(); d.YmapMaxPieceTriangles = 20000;
            Assert.Equal(a.ComputeFingerprint(), b.ComputeFingerprint());
            Assert.NotEqual(a.ComputeFingerprint(), c.ComputeFingerprint());
            Assert.NotEqual(a.ComputeFingerprint(), d.ComputeFingerprint());
        }

        // ---------- memory report ----------

        [Fact]
        public void Batch_WritesMemoryReport_WithPerAssetFiguresAndOutputSizes()
        {
            string inputDir = MakePropInput("mem_in", 3);
            string outputDir = Path.Combine(_tempRoot, "mem_out");
            var cfg = new ConversionConfig { AllowTextureStandIns = true, MaxThreads = 1, SkipStandaloneTexturesAndCollisions = true, MemoryWarnFileMB = 0.0001 };
            var report = BatchConverter.Run(inputDir, outputDir, cfg, dryRun: false);

            Assert.Equal(3, report.Succeeded);
            Assert.True(File.Exists(Path.Combine(outputDir, "reports", "memory-report.json")));
            string txt = File.ReadAllText(Path.Combine(outputDir, "reports", "memory-report.txt"));
            Assert.Contains("peak working set", txt);

            var mem = report.MemoryReport;
            Assert.NotNull(mem);
            Assert.Equal(1, mem.Threads);
            Assert.True(mem.ProcessPeakWorkingSetMB > 0);
            Assert.True(mem.TotalAllocatedMB > 0);
            foreach (var a in report.Assets)
            {
                Assert.NotNull(a.Memory);
                Assert.Equal(1, a.Memory.ConcurrentAssets); // one thread: the figures belong to this asset alone
                Assert.True(a.Memory.PeakWorkingSetMB > 0);
            }
            long onDisk = TestFixtures.ConvertedFiles(outputDir, "*.dff").Concat(TestFixtures.ConvertedFiles(outputDir, "*.txd"))
                .Concat(TestFixtures.ConvertedFiles(outputDir, "*.col")).Sum(f => new FileInfo(f).Length);
            Assert.Equal(onDisk, mem.TotalOutputBytes);
            Assert.NotEmpty(mem.Warnings); // every file is over the tiny threshold
        }

        [Fact]
        public void MemoryMonitor_ScopesSeeConcurrencyAndAllocation()
        {
            using var mon = new MemoryMonitor(5);
            var s1 = mon.BeginScope();
            var s2 = mon.BeginScope();
            var junk = new byte[8 * 1024 * 1024];
            junk[0] = 1;
            var r2 = s2.Finish();
            var r1 = s1.Finish();
            Assert.Equal(2, r1.ConcurrentAssets);
            Assert.Equal(2, r2.ConcurrentAssets);
            Assert.True(r1.AllocatedMB >= 7.9, $"allocated {r1.AllocatedMB}");
            Assert.Same(r1, s1.Finish()); // idempotent
            GC.KeepAlive(junk);
        }

        // ---------- map splitting ----------

        private static YmapMapMerger.PlacedEntity Place(MeshData mesh, Vector3 pos, string name = "big")
        {
            var arch = new YmapMapMerger.CachedArchetype
            {
                Job = new ConversionJob { JobId = name, BaseName = name },
                RawMesh = mesh,
                BaseCol = new ColModelData { Name = name }
            };
            arch.Lights.Add(new SceneLight { Position = Vector3.Zero, Range = 5, Intensity = 1, OnAtNight = true });
            return new YmapMapMerger.PlacedEntity
            {
                Entity = new YmapMapMerger.ParsedYmapEntity { ArchetypeName = name, Position = pos },
                Archetype = arch
            };
        }

        [Fact]
        public void SplitOversizedPlacements_CutsIntoSpatialPieces_LosslessAndUnderLimit()
        {
            var grid = TestFixtures.CreateLargeGridMesh(60, 40, materialCount: 2); // 4,800 triangles, 6 x 4 m
            var big = Place(grid, new Vector3(100, 200, 10));
            var small = Place(TestFixtures.CreateLargeGridMesh(4, 4, 1), new Vector3(0, 0, 0), "small");

            var result = YmapMapMerger.SplitOversizedPlacements(new List<YmapMapMerger.PlacedEntity> { big, small }, 1000, out var logs);

            var pieces = result.Where(p => p.Archetype.Job.JobId == "big").ToList();
            Assert.Equal(5, pieces.Count);
            Assert.Contains(small, result);
            Assert.All(pieces, p => Assert.InRange(p.Archetype.RawMesh.Triangles.Count, 1, 1000));
            Assert.Equal(grid.Triangles.Count, pieces.Sum(p => p.Archetype.RawMesh.Triangles.Count));
            Assert.All(pieces, p => Assert.Same(big.Entity, p.Entity)); // same placement -> pieces line up exactly
            Assert.Single(pieces, p => p.Archetype.BaseCol != null);   // collision and lights only once
            Assert.Equal(1, pieces.Sum(p => p.Archetype.Lights.Count));
            Assert.Single(logs);

            // every source triangle is in exactly one piece, with its corners unchanged
            var srcKeys = grid.Triangles.Select(t => Key(grid, t)).OrderBy(k => k).ToList();
            var pieceKeys = pieces.SelectMany(p => p.Archetype.RawMesh.Triangles.Select(t => Key(p.Archetype.RawMesh, t))).OrderBy(k => k).ToList();
            Assert.Equal(srcKeys, pieceKeys);

            // pieces are spatial: their centres are spread along the grid's long (X) axis, in different places
            var xs = pieces.Select(p => p.SortPosition.X).OrderBy(x => x).ToList();
            Assert.True(xs.Last() - xs.First() > 3f, string.Join(", ", xs));
        }

        private static string Key(MeshData m, MeshTriangle t)
        {
            string P(int i) { var p = m.Vertices[i].Position; return $"{p.X:F4},{p.Y:F4},{p.Z:F4}"; }
            return $"{P(t.A)}|{P(t.B)}|{P(t.C)}|{t.MaterialIndex}";
        }

        [Fact]
        public void MergeSmallNeighbourChunks_MergesSliversButKeepsLimitAndMinimum()
        {
            YmapMapMerger.PlacedEntity P(int tris, float x)
            {
                var m = TestFixtures.CreateLargeGridMesh(tris / 2, 1, 1);
                return Place(m, new Vector3(x, 0, 0), "e" + x);
            }
            var chunks = new List<List<YmapMapMerger.PlacedEntity>>
            {
                new List<YmapMapMerger.PlacedEntity> { P(900, 0) },
                new List<YmapMapMerger.PlacedEntity> { P(40, 10) },
                new List<YmapMapMerger.PlacedEntity> { P(60, 20) },
                new List<YmapMapMerger.PlacedEntity> { P(900, 30) },
            };
            var merged = YmapMapMerger.MergeSmallNeighbourChunks(chunks, 100000, 999, 1);
            Assert.Equal(new[] { 900, 100, 900 }.ToList(), merged.Select(c => c.Sum(p => p.Archetype.RawMesh.Triangles.Count)).ToList());
            var kept = YmapMapMerger.MergeSmallNeighbourChunks(chunks, 100000, 999, 4);
            Assert.Equal(2, YmapMapMerger.MergeSmallNeighbourChunks(chunks, 100000, 1000, 1).Count); // 900 + 100 fits exactly
            Assert.Equal(4, kept.Count);
        }

        // ---------- bake ----------

        [Fact]
        public void Tessellator_NeverExceedsItsBudget()
        {
            // one 40 m quad pair: every refinement pass also splits neighbours, which the old estimate ignored
            var m = new MeshData();
            m.Materials.Add(new MeshMaterial { Name = "m" });
            foreach (var p in new[] { new Vector3(-20, -20, 0), new Vector3(20, -20, 0), new Vector3(-20, 20, 0), new Vector3(20, 20, 0) })
                m.Vertices.Add(new MeshVertex { Position = p, Normal = Vector3.UnitZ, Color = RgbaColor.White, NightColor = RgbaColor.White });
            m.Triangles.Add(new MeshTriangle(0, 1, 2, 0));
            m.Triangles.Add(new MeshTriangle(1, 3, 2, 0));
            var light = new SceneLight { Position = new Vector3(0, 0, 2), Range = 30, Intensity = 2, OnAtNight = true };
            foreach (int budget in new[] { 7, 50, 333, 2000 })
            {
                var copy = new MeshData { Vertices = new List<MeshVertex>(m.Vertices), Triangles = new List<MeshTriangle>(m.Triangles), Materials = m.Materials };
                int added = LightingTessellator.Tessellate(copy, new[] { light }, 0.5f, budget);
                Assert.InRange(added, 1, budget);
                Assert.Equal(2 + added, copy.Triangles.Count);
            }
        }

        [Fact]
        public void Baker_ExtraOccludersDarkenLikeOwnGeometry()
        {
            MeshData Floor()
            {
                var m = new MeshData { HasNormals = true };
                m.Materials.Add(new MeshMaterial { Name = "m" });
                int n = 10;
                for (int y = 0; y <= n; y++)
                    for (int x = 0; x <= n; x++)
                        m.Vertices.Add(new MeshVertex { Position = new Vector3(x - 5, y - 5, 0), Normal = Vector3.UnitZ, Color = RgbaColor.White, NightColor = RgbaColor.White });
                for (int y = 0; y < n; y++)
                    for (int x = 0; x < n; x++)
                    {
                        int i = y * (n + 1) + x;
                        m.Triangles.Add(new MeshTriangle(i, i + 1, i + n + 1, 0));
                        m.Triangles.Add(new MeshTriangle(i + 1, i + n + 2, i + n + 1, 0));
                    }
                return m;
            }
            // a roof 2 m above, belonging to "another chunk"
            var roof = new List<(Vector3, Vector3, Vector3)>
            {
                (new Vector3(-8, -8, 2), new Vector3(-8, 8, 2), new Vector3(8, -8, 2)),
                (new Vector3(8, -8, 2), new Vector3(-8, 8, 2), new Vector3(8, 8, 2))
            };
            var light = new SceneLight { Position = new Vector3(0, 0, 4), Range = 10, Intensity = 4, OnAtNight = true };
            var open = Floor(); var covered = Floor();
            var s = new LightBakeSettings { SunDirection = new Vector3(0.1f, 0.1f, 1f) };
            VertexLightBaker.Bake(open, new[] { light }, s);
            var stats = VertexLightBaker.Bake(covered, new[] { light }, s, roof);

            Assert.Equal(2, stats.ExtraOccluders);
            double Mean(MeshData m, bool night) => m.Vertices.Average(v => VertexLightBaker.Luma(night ? v.NightColor : v.Color));
            Assert.True(Mean(covered, false) < Mean(open, false) - 40, $"day covered {Mean(covered, false):0} open {Mean(open, false):0}");
            Assert.True(Mean(covered, true) < Mean(open, true) - 20, $"night covered {Mean(covered, true):0} open {Mean(open, true):0} (the light above the roof is blocked)");
        }

        // ---------- threads ----------

        [Fact]
        public void YmapMerge_OutputIsByteIdentical_ForOneAndManyThreads()
        {
            string inputDir = Path.Combine(_tempRoot, "det_in");
            Directory.CreateDirectory(inputDir);
            for (int i = 0; i < 3; i++)
            {
                File.WriteAllBytes(Path.Combine(inputDir, $"prop_{i}.ydr"), TestFixtures.CreateSampleCubeYdrRsc7($"tex_{i}"));
                File.WriteAllBytes(Path.Combine(inputDir, $"prop_{i}.ytd"), TestFixtures.CreateSampleYtdRsc7($"tex_{i}"));
            }
            var items = string.Join("", Enumerable.Range(0, 9).Select(k => $@"
    <Item type=""CEntityDef"">
      <archetypeName>prop_{k % 3}</archetypeName>
      <position x=""{k * 7 - 30}.0"" y=""{(k % 2) * 3}.0"" z=""10.0"" />
      <rotation x=""0.0"" y=""0.0"" z=""0.0"" w=""1.0"" />
      <scaleXY value=""1.0"" /><scaleZ value=""1.0"" />
      <lodLevel>LODTYPES_DEPTH_HD</lodLevel>
    </Item>"));
            File.WriteAllText(Path.Combine(inputDir, "det_map.ymap"), $@"<?xml version=""1.0"" encoding=""UTF-8""?>
<CMapData><name>det_map</name><entities>{items}
</entities></CMapData>");

            Dictionary<string, string> Run(int threads)
            {
                string outDir = Path.Combine(_tempRoot, "det_out_" + threads);
                var cfg = new ConversionConfig { AllowTextureStandIns = true, MaxThreads = threads, YmapMergeTargetChunks = 3, ClusterPreset = YmapClusterPreset.Manual, InstanceRepeatedProps = false, SkipStandaloneTexturesAndCollisions = true, EnableCache = false };
                var r = BatchConverter.Run(inputDir, outDir, cfg, dryRun: false);
                Assert.Equal(0, r.Failed);
                Assert.Equal(3, r.Assets.Count(a => a.YmapMergedChunk));
                string lua = File.ReadAllText(Directory.GetFiles(outDir, "client.lua", SearchOption.AllDirectories).Single());
                Assert.Contains("setElementCollisionsEnabled(lo, false)", lua);
                Assert.Contains("if not c.col then", lua);
                Assert.Contains("makeStatic(hd)", lua);
                new MoonSharp.Interpreter.Script().LoadString(lua); // parses
                return Directory.GetFiles(outDir, "*", SearchOption.AllDirectories)
                    .Where(f => !f.Contains(Path.DirectorySeparatorChar + "reports" + Path.DirectorySeparatorChar))
                    .ToDictionary(f => f.Substring(outDir.Length), f => Convert.ToBase64String(SHA256.HashData(File.ReadAllBytes(f))));
            }
            var one = Run(1);
            var many = Run(6);
            Assert.True(one.Count >= 9, $"{one.Count} files");
            Assert.Equal(one.OrderBy(k => k.Key), many.OrderBy(k => k.Key));
        }
    }
}
