using System;
using System.IO;
using System.Linq;
using System.Text;
using CodeWalker.GameFiles;
using GTA5toMTA.Core.Config;
using GTA5toMTA.Core.Pipeline;
using GTA5toMTA.Core.RenderWare;
using GTA5toMTA.Core.Reporting;
using Xunit;

namespace GTA5toMTA.Tests
{
    public class BatchPipelineTests : IDisposable
    {
        private readonly string _tempRoot;

        public BatchPipelineTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), "gta5tomta_tests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempRoot);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_tempRoot))
                    Directory.Delete(_tempRoot, recursive: true);
            }
            catch
            {
                // Best-effort temp cleanup
            }
        }

        [Fact]
        public void EndToEnd_Rsc7Prop_FaultIsolation_AndHashCache()
        {
            string inputDir = Path.Combine(_tempRoot, "stream");
            string subDir = Path.Combine(inputDir, "props");
            string outputDir = Path.Combine(_tempRoot, "out");
            Directory.CreateDirectory(subDir);

            // 1. Valid RSC7 prop (.ydr + .ytd + .ybn) with >31-char mixed-case texture name
            const string longTexName = "Prop_Long_Texture_Name_Exceeding_31_Characters_Test";
            File.WriteAllBytes(Path.Combine(subDir, "prop_cube.ydr"), TestFixtures.CreateSampleCubeYdrRsc7(longTexName));
            File.WriteAllBytes(Path.Combine(subDir, "prop_cube.ytd"), TestFixtures.CreateSampleYtdRsc7(longTexName, withAlpha: false));
            File.WriteAllBytes(Path.Combine(subDir, "prop_cube.ybn"), TestFixtures.CreateSampleYbnRsc7());

            // 2. FiveM FXAP protected asset (must be skipped cleanly with clear error, never stopping batch)
            byte[] fxap = Encoding.ASCII.GetBytes("FXAP\0\0\0\0encrypted_escrow_payload_padding");
            File.WriteAllBytes(Path.Combine(subDir, "protected_prop.ydr"), fxap);

            // 3. Corrupt / unreadable asset (must fail cleanly, never stopping batch)
            byte[] corrupt = Encoding.ASCII.GetBytes("RSC7\x01\0\0\0\0\0\0\0\0\0\0\0corrupt_zlib_stream_data");
            File.WriteAllBytes(Path.Combine(subDir, "broken_prop.ydr"), corrupt);

            var cfg = new ConversionConfig { AllowTextureStandIns = true,
                MaxTextureSize = 512,
                CollisionMode = CollisionMode.YbnOrBox,
                OutputPrefix = "gta5_",
                OutputSuffix = "_sa",
                EnableCache = true
            };

            // First run
            var report1 = BatchConverter.Run(inputDir, outputDir, cfg, dryRun: false);
            Assert.Equal(3, report1.TotalJobs);
            Assert.Equal(1, report1.Succeeded);
            Assert.Equal(1, report1.ProtectedSkipped);
            Assert.Equal(1, report1.Failed);

            string expectedDff = Path.Combine(outputDir, "props", "gta5_prop_cube_sa.dff");
            string expectedTxd = Path.Combine(outputDir, "props", "gta5_prop_cube_sa.txd");
            string expectedCol = Path.Combine(outputDir, "props", "gta5_prop_cube_sa.col");

            Assert.True(File.Exists(expectedDff));
            Assert.True(File.Exists(expectedTxd));
            Assert.True(File.Exists(expectedCol));

            // Verify DFF material texture reference matches renamed <=31 char lowercase TXD texture name
            var dffInfo = DffReader.ReadAndValidate(expectedDff);
            var txdInfo = TxdReader.ReadAndValidate(expectedTxd);
            var colInfo = Col3Reader.ReadAndValidate(expectedCol);

            Assert.Single(txdInfo.Textures);
            string actualTxdTex = txdInfo.Textures[0].Name;
            Assert.True(actualTxdTex.Length <= 31);
            Assert.Equal(actualTxdTex.ToLowerInvariant(), actualTxdTex);
            Assert.Contains(actualTxdTex, dffInfo.Geometries[0].TextureNames);
            Assert.Equal(1, colInfo.BoxCount);

            var propReport = report1.Assets.Single(a => a.AssetName == "gta5_prop_cube_sa");
            Assert.Equal(AssetStatus.Success, propReport.Status);
            Assert.True(propReport.SelfCheckPassed);
            Assert.True(propReport.BoundsMatched);
            Assert.True(propReport.NormalsOutwardVerified);

            var protectedReport = report1.Assets.Single(a => a.SourcePath.EndsWith("protected_prop.ydr"));
            Assert.Equal(AssetStatus.SkippedProtected, protectedReport.Status);
            Assert.Contains("Escrow", protectedReport.Errors[0], StringComparison.OrdinalIgnoreCase);

            // Second run should hit SHA-256 cache for the valid prop
            var report2 = BatchConverter.Run(inputDir, outputDir, cfg, dryRun: false);
            Assert.Equal(1, report2.CachedSkipped);
        }

        [Fact]
        public void DryRun_DoesNotWriteConvertedFiles()
        {
            string inputDir = Path.Combine(_tempRoot, "dry_in");
            string outputDir = Path.Combine(_tempRoot, "dry_out");
            Directory.CreateDirectory(inputDir);

            File.WriteAllBytes(Path.Combine(inputDir, "cube.ydr"), TestFixtures.CreateSampleCubeYdrRsc7());
            var report = BatchConverter.Run(inputDir, outputDir, new ConversionConfig { AllowTextureStandIns = true }, dryRun: true);

            Assert.Equal(1, report.Succeeded);
            Assert.Equal(AssetStatus.DryRun, report.Assets[0].Status);
            Assert.False(Directory.Exists(outputDir));
        }

        [Fact]
        public void CollisionDisabled_ProducesDffOnlyWithoutCol()
        {
            string inputDir = Path.Combine(_tempRoot, "nocol_in");
            string outputDir = Path.Combine(_tempRoot, "nocol_out");
            Directory.CreateDirectory(inputDir);

            File.WriteAllBytes(Path.Combine(inputDir, "cube.ydr"), TestFixtures.CreateSampleCubeYdrRsc7());
            File.WriteAllBytes(Path.Combine(inputDir, "cube.ybn"), TestFixtures.CreateSampleYbnRsc7());

            var cfg = new ConversionConfig { AllowTextureStandIns = true, CollisionMode = CollisionMode.Disabled };
            var report = BatchConverter.Run(inputDir, outputDir, cfg, dryRun: false);

            Assert.Equal(1, report.Succeeded);
            Assert.True(File.Exists(Path.Combine(outputDir, "cube.dff")));
            Assert.False(File.Exists(Path.Combine(outputDir, "cube.col")));
        }

        [Fact]
        public void SharedTexturePool_AndPivotBottomCenter_WorkEndToEnd()
        {
            string inputDir = Path.Combine(_tempRoot, "shared_in");
            string outputDir = Path.Combine(_tempRoot, "shared_out");
            Directory.CreateDirectory(inputDir);

            const string sharedTexName = "shared_wood_diffuse";
            // Put texture in a differently named shared YTD (not cube.ytd!)
            File.WriteAllBytes(Path.Combine(inputDir, "cube.ydr"), TestFixtures.CreateSampleCubeYdrRsc7(sharedTexName));
            File.WriteAllBytes(Path.Combine(inputDir, "common_props_pack.ytd"), TestFixtures.CreateSampleYtdRsc7(sharedTexName, withAlpha: false));
            File.WriteAllBytes(Path.Combine(inputDir, "cube.ybn"), TestFixtures.CreateSampleYbnRsc7());

            var cfg = new ConversionConfig { AllowTextureStandIns = true,
                ResolveSharedTextures = true,
                PivotMode = PivotMode.BottomCenter,
                CollisionMode = CollisionMode.YbnOrBox
            };

            var report = BatchConverter.Run(inputDir, outputDir, cfg, dryRun: false);
            Assert.Equal(2, report.Succeeded); // cube.ydr + standalone common_props_pack.ytd

            string dffPath = Path.Combine(outputDir, "cube.dff");
            string txdPath = Path.Combine(outputDir, "cube.txd");
            string colPath = Path.Combine(outputDir, "cube.col");
            Assert.True(File.Exists(dffPath));
            Assert.True(File.Exists(txdPath));
            Assert.True(File.Exists(colPath));

            var dff = DffReader.ReadAndValidate(dffPath);
            var txd = TxdReader.ReadAndValidate(txdPath);
            var col = Col3Reader.ReadAndValidate(colPath);

            Assert.Contains(sharedTexName, txd.Textures[0].Name);
            Assert.Contains(sharedTexName, dff.Geometries[0].TextureNames);
            // Both DFF and COL shifted to z in [0, 1]
            Assert.Equal(0.0f, dff.OverallBounds.Min.Z, 0.01f);
            Assert.Equal(0.0f, col.Bounds.Min.Z, 0.01f);
        }

        [Fact]
        public void OpenRpfArchive_WithNestedRpf_ConvertsAssets_AndSkipsEncryptedRpf()
        {
            string inputDir = Path.Combine(_tempRoot, "rpf_in");
            string outputDir = Path.Combine(_tempRoot, "rpf_out");
            Directory.CreateDirectory(inputDir);

            // 1. Create an unencrypted OPEN RPF7 archive with a nested RPF containing .ydr + .ytd + .ybn
            var rootRpf = RpfFile.CreateNew(inputDir, "props_mod.rpf", RpfEncryption.OPEN);
            var subRpf = RpfFile.CreateNew(rootRpf.Root, "nested_props.rpf", RpfEncryption.OPEN);
            RpfFile.CreateFile(subRpf.Root, "rpf_cube.ydr", TestFixtures.CreateSampleCubeYdrRsc7("rpf_tex"));
            RpfFile.CreateFile(subRpf.Root, "rpf_cube.ytd", TestFixtures.CreateSampleYtdRsc7("rpf_tex", withAlpha: false));
            RpfFile.CreateFile(subRpf.Root, "rpf_cube.ybn", TestFixtures.CreateSampleYbnRsc7());

            // 2. Create an AES-encrypted RPF7 header file (must be skipped cleanly with clear error)
            string encRpfPath = Path.Combine(inputDir, "encrypted_pack.rpf");
            using (var bw = new BinaryWriter(File.Create(encRpfPath)))
            {
                bw.Write(0x52504637u); // "RPF7"
                bw.Write(0u);
                bw.Write(0u);
                bw.Write((uint)RpfEncryption.AES);
            }

            var report = BatchConverter.Run(inputDir, outputDir, new ConversionConfig { AllowTextureStandIns = true }, dryRun: false);
            Assert.Equal(1, report.Succeeded);
            Assert.Equal(1, report.ProtectedSkipped);
            Assert.Equal(0, report.Failed);

            var dffFiles = TestFixtures.ConvertedFiles(outputDir, "*.dff");
            var txdFiles = TestFixtures.ConvertedFiles(outputDir, "*.txd");
            var colFiles = TestFixtures.ConvertedFiles(outputDir, "*.col");
            Assert.Single(dffFiles);
            Assert.Single(txdFiles);
            Assert.Single(colFiles);

            var dffInfo = DffReader.ReadAndValidate(dffFiles[0]);
            Assert.Contains("rpf_tex", dffInfo.Geometries[0].TextureNames);
        }

        [Fact]
        public void SkipLodAndOrphanHelpers_FiltersLodSlodHiAndOrphanYtdYbnInRpfAndFolder()
        {
            string inputDir = Path.Combine(_tempRoot, "lod_filter_in");
            string outputDir = Path.Combine(_tempRoot, "lod_filter_out");
            Directory.CreateDirectory(inputDir);

            // Real base prop + companion textures
            File.WriteAllBytes(Path.Combine(inputDir, "station_pod.ydr"), TestFixtures.CreateSampleCubeYdrRsc7("pod_tex"));
            File.WriteAllBytes(Path.Combine(inputDir, "station_pod.ytd"), TestFixtures.CreateSampleYtdRsc7("pod_tex", withAlpha: false));
            File.WriteAllBytes(Path.Combine(inputDir, "station_pod+hi.ytd"), TestFixtures.CreateSampleYtdRsc7("pod_tex", withAlpha: false));
            // LOD / SLOD / proxy / hi duplicates and orphan map sectors that should be skipped
            File.WriteAllBytes(Path.Combine(inputDir, "station_pod_lod.ydr"), TestFixtures.CreateSampleCubeYdrRsc7("pod_tex"));
            File.WriteAllBytes(Path.Combine(inputDir, "station_pod_slod.ydr"), TestFixtures.CreateSampleCubeYdrRsc7("pod_tex"));
            File.WriteAllBytes(Path.Combine(inputDir, "station_pod_hi.ydr"), TestFixtures.CreateSampleCubeYdrRsc7("pod_tex"));
            File.WriteAllBytes(Path.Combine(inputDir, "hi@sector_01.ybn"), TestFixtures.CreateSampleYbnRsc7());
            File.WriteAllBytes(Path.Combine(inputDir, "shared_extra.ytd"), TestFixtures.CreateSampleYtdRsc7("extra_tex", withAlpha: false));

            var cfg = new ConversionConfig { AllowTextureStandIns = true,
                SkipLodAssets = true,
                SkipStandaloneTexturesAndCollisions = true
            };

            var report = BatchConverter.Run(inputDir, outputDir, cfg, dryRun: false);
            Assert.Equal(1, report.TotalJobs);
            Assert.Equal(1, report.Succeeded);
            Assert.Equal("station_pod", report.Assets[0].AssetName);
        }

        [Fact]
        public void YmapMapMerger_XmlYmap_MergesSixPlacedPropsIntoThreeChunks()
        {
            string inputDir = Path.Combine(_tempRoot, "ymap_xml_in");
            string outputDir = Path.Combine(_tempRoot, "ymap_xml_out");
            Directory.CreateDirectory(inputDir);

            File.WriteAllBytes(Path.Combine(inputDir, "prop_crate.ydr"), TestFixtures.CreateSampleCubeYdrRsc7("crate_tex"));
            File.WriteAllBytes(Path.Combine(inputDir, "prop_crate.ytd"), TestFixtures.CreateSampleYtdRsc7("crate_tex", withAlpha: false));
            File.WriteAllBytes(Path.Combine(inputDir, "prop_crate.ybn"), TestFixtures.CreateSampleYbnRsc7());

            File.WriteAllBytes(Path.Combine(inputDir, "prop_pillar.ydr"), TestFixtures.CreateSampleCubeYdrRsc7("pillar_tex"));
            File.WriteAllBytes(Path.Combine(inputDir, "prop_pillar.ytd"), TestFixtures.CreateSampleYtdRsc7("pillar_tex", withAlpha: false));
            File.WriteAllBytes(Path.Combine(inputDir, "prop_pillar.ybn"), TestFixtures.CreateSampleYbnRsc7());

            // 6 instances spread across X = -30 .. +30, including 45-degree Z rotation (sin/cos 22.5 deg)
            string ymapXml = @"<?xml version=""1.0"" encoding=""UTF-8""?>
<CMapData>
  <name>custom_arena</name>
  <entities>
    <Item type=""CEntityDef"">
      <archetypeName>prop_crate</archetypeName>
      <position x=""-30.0"" y=""0.0"" z=""10.0"" />
      <rotation x=""0.0"" y=""0.0"" z=""0.0"" w=""1.0"" />
      <scaleXY value=""1.0"" />
      <scaleZ value=""1.0"" />
      <lodLevel>LODTYPES_DEPTH_ORPHANHD</lodLevel>
    </Item>
    <Item type=""CEntityDef"">
      <archetypeName>prop_pillar</archetypeName>
      <position x=""-20.0"" y=""2.0"" z=""10.0"" />
      <rotation x=""0.0"" y=""0.0"" z=""-0.3826834"" w=""0.9238795"" />
      <scaleXY value=""1.5"" />
      <scaleZ value=""2.0"" />
      <lodLevel>LODTYPES_DEPTH_ORPHANHD</lodLevel>
    </Item>
    <Item type=""CEntityDef"">
      <archetypeName>prop_crate</archetypeName>
      <position x=""-2.0"" y=""0.0"" z=""10.0"" />
      <rotation x=""0.0"" y=""0.0"" z=""0.0"" w=""1.0"" />
      <scaleXY value=""1.0"" />
      <scaleZ value=""1.0"" />
      <lodLevel>LODTYPES_DEPTH_HD</lodLevel>
    </Item>
    <Item type=""CEntityDef"">
      <archetypeName>prop_pillar</archetypeName>
      <position x=""2.0"" y=""-2.0"" z=""10.0"" />
      <rotation x=""0.0"" y=""0.0"" z=""0.0"" w=""1.0"" />
      <scaleXY value=""1.0"" />
      <scaleZ value=""1.0"" />
      <lodLevel>LODTYPES_DEPTH_HD</lodLevel>
    </Item>
    <Item type=""CEntityDef"">
      <archetypeName>prop_crate</archetypeName>
      <position x=""22.0"" y=""4.0"" z=""10.0"" />
      <rotation x=""0.0"" y=""0.0"" z=""-0.3826834"" w=""0.9238795"" />
      <scaleXY value=""1.0"" />
      <scaleZ value=""1.0"" />
      <lodLevel>LODTYPES_DEPTH_ORPHANHD</lodLevel>
    </Item>
    <Item type=""CEntityDef"">
      <archetypeName>prop_pillar</archetypeName>
      <position x=""30.0"" y=""0.0"" z=""10.0"" />
      <rotation x=""0.0"" y=""0.0"" z=""0.0"" w=""1.0"" />
      <scaleXY value=""1.0"" />
      <scaleZ value=""1.0"" />
      <lodLevel>LODTYPES_DEPTH_ORPHANHD</lodLevel>
    </Item>
  </entities>
</CMapData>";
            File.WriteAllText(Path.Combine(inputDir, "custom_arena.ymap"), ymapXml);

            var cfg = new ConversionConfig { AllowTextureStandIns = true,
                MergeYmapEntities = true,
                YmapMergeTargetChunks = 3, ClusterPreset = YmapClusterPreset.Manual, InstanceRepeatedProps = false,
                SkipMergedYmapArchetypes = true,
                SkipStandaloneTexturesAndCollisions = true
            };

            var report = BatchConverter.Run(inputDir, outputDir, cfg, dryRun: false);
            Assert.Equal(3, report.Succeeded);
            Assert.Equal(0, report.Failed);
            Assert.All(report.Assets, a => Assert.True(a.YmapMergedChunk));
            Assert.Equal(6, report.Assets.Sum(a => a.YmapEntityCount));
            Assert.Equal(6 * 12, report.Assets.Sum(a => a.PolyCount));

            var dffs = TestFixtures.ConvertedFiles(outputDir, "*.dff");
            var txds = TestFixtures.ConvertedFiles(outputDir, "*.txd");
            var cols = TestFixtures.ConvertedFiles(outputDir, "*.col");
            Assert.Equal(3, dffs.Length);
            Assert.Equal(3, txds.Length);
            Assert.Equal(3, cols.Length);

            foreach (var dffPath in dffs)
            {
                var info = DffReader.ReadAndValidate(dffPath);
                Assert.True(info.TotalVertices > 0);
            }
            foreach (var colPath in cols)
            {
                var col = Col3Reader.ReadAndValidate(colPath);
                Assert.True(col.BoxCount + col.FaceCount > 0);
            }
        }

        [Fact]
        public void YmapMapMerger_BinaryRsc7YmapInsideRpf_MergesIntoTwoChunks()
        {
            string inputDir = Path.Combine(_tempRoot, "ymap_rpf_in");
            string outputDir = Path.Combine(_tempRoot, "ymap_rpf_out");
            Directory.CreateDirectory(inputDir);

            var ymap = new YmapFile { Name = "rpf_arena.ymap" };
            ymap._CMapData.name = JenkHash.GenHash("rpf_arena");
            var ents = new YmapEntityDef[4];
            for (int i = 0; i < 4; i++)
            {
                var raw = new CEntityDef
                {
                    archetypeName = JenkHash.GenHash("rpf_box"),
                    position = new SharpDX.Vector3(-15f + i * 10f, 0f, 5f),
                    rotation = new SharpDX.Vector4(0f, 0f, 0f, 1f),
                    scaleXY = 1f,
                    scaleZ = 1f,
                    lodLevel = rage__eLodType.LODTYPES_DEPTH_ORPHANHD
                };
                ents[i] = new YmapEntityDef(ymap, i, ref raw);
            }
            ymap.AllEntities = ents;
            byte[] ymapBytes = ymap.Save();

            var rpf = RpfFile.CreateNew(inputDir, "arena_pack.rpf", RpfEncryption.OPEN);
            RpfFile.CreateFile(rpf.Root, "rpf_box.ydr", TestFixtures.CreateSampleCubeYdrRsc7("rpf_box_tex"));
            RpfFile.CreateFile(rpf.Root, "rpf_box.ytd", TestFixtures.CreateSampleYtdRsc7("rpf_box_tex", withAlpha: false));
            RpfFile.CreateFile(rpf.Root, "rpf_arena.ymap", ymapBytes);

            var cfg = new ConversionConfig { AllowTextureStandIns = true,
                MergeYmapEntities = true,
                YmapMergeTargetChunks = 2, ClusterPreset = YmapClusterPreset.Manual, InstanceRepeatedProps = false,
                SkipMergedYmapArchetypes = true,
                SkipStandaloneTexturesAndCollisions = true
            };

            var report = BatchConverter.Run(inputDir, outputDir, cfg, dryRun: false);
            Assert.Equal(2, report.Succeeded);
            Assert.Equal(0, report.Failed);
            Assert.Equal(4, report.Assets.Sum(a => a.YmapEntityCount));
            Assert.Equal(2, TestFixtures.ConvertedFiles(outputDir, "*.dff").Length);
            Assert.Equal(2, TestFixtures.ConvertedFiles(outputDir, "*.col").Length);
        }

        [Fact]
        public void YmapMapMerger_MloYtypAndMultipleYmaps_MergesIntoThreeChunks()
        {
            string inputDir = Path.Combine(_tempRoot, "ymap_mlo_in");
            string outputDir = Path.Combine(_tempRoot, "ymap_mlo_out");
            Directory.CreateDirectory(inputDir);

            // Simulate a FiveM MLO pack with 4 props, 1 .ytyp defining the MLO, 1 MLO placement .ymap, and 1 exterior .ymap
            File.WriteAllBytes(Path.Combine(inputDir, "hsp_shell.ydr"), TestFixtures.CreateSampleCubeYdrRsc7("hsp_tex"));
            File.WriteAllBytes(Path.Combine(inputDir, "hsp_bed.ydr"), TestFixtures.CreateSampleCubeYdrRsc7("hsp_tex"));
            File.WriteAllBytes(Path.Combine(inputDir, "hsp_chair.ydr"), TestFixtures.CreateSampleCubeYdrRsc7("hsp_tex"));
            File.WriteAllBytes(Path.Combine(inputDir, "hsp_sign.ydr"), TestFixtures.CreateSampleCubeYdrRsc7("hsp_tex"));
            File.WriteAllBytes(Path.Combine(inputDir, "hsp_shared.ytd"), TestFixtures.CreateSampleYtdRsc7("hsp_tex", withAlpha: false));

            string ytypXml = @"<?xml version=""1.0"" encoding=""UTF-8""?>
<CMapTypes>
  <archetypes>
    <Item type=""CMloArchetypeDef"">
      <name>kivo_hsp_mlo</name>
      <entities>
        <Item type=""CEntityDef"">
          <archetypeName>hsp_shell</archetypeName>
          <position x=""0.0"" y=""0.0"" z=""0.0"" />
          <rotation x=""0.0"" y=""0.0"" z=""0.0"" w=""1.0"" />
          <scaleXY value=""1.0"" /><scaleZ value=""1.0"" />
          <lodLevel>LODTYPES_DEPTH_ORPHANHD</lodLevel>
        </Item>
        <Item type=""CEntityDef"">
          <archetypeName>hsp_bed</archetypeName>
          <position x=""-10.0"" y=""0.0"" z=""0.0"" />
          <rotation x=""0.0"" y=""0.0"" z=""0.0"" w=""1.0"" />
          <scaleXY value=""1.0"" /><scaleZ value=""1.0"" />
          <lodLevel>LODTYPES_DEPTH_ORPHANHD</lodLevel>
        </Item>
        <Item type=""CEntityDef"">
          <archetypeName>hsp_chair</archetypeName>
          <position x=""10.0"" y=""0.0"" z=""0.0"" />
          <rotation x=""0.0"" y=""0.0"" z=""0.0"" w=""1.0"" />
          <scaleXY value=""1.0"" /><scaleZ value=""1.0"" />
          <lodLevel>LODTYPES_DEPTH_ORPHANHD</lodLevel>
        </Item>
      </entities>
    </Item>
  </archetypes>
</CMapTypes>";
            File.WriteAllText(Path.Combine(inputDir, "kivo_hsp.ytyp"), ytypXml);

            string mloYmapXml = @"<?xml version=""1.0"" encoding=""UTF-8""?>
<CMapData>
  <name>kivo_hsp_placement1</name>
  <entities>
    <Item type=""CMloInstanceDef"">
      <archetypeName>kivo_hsp_mlo</archetypeName>
      <position x=""100.0"" y=""200.0"" z=""20.0"" />
      <rotation x=""0.0"" y=""0.0"" z=""0.0"" w=""1.0"" />
      <scaleXY value=""1.0"" /><scaleZ value=""1.0"" />
      <lodLevel>LODTYPES_DEPTH_ORPHANHD</lodLevel>
    </Item>
  </entities>
</CMapData>";
            File.WriteAllText(Path.Combine(inputDir, "kivo_hsp_placement1.ymap"), mloYmapXml);

            string extYmapXml = @"<?xml version=""1.0"" encoding=""UTF-8""?>
<CMapData>
  <name>kivo_hsp_extplacement</name>
  <entities>
    <Item type=""CEntityDef"">
      <archetypeName>hsp_sign</archetypeName>
      <position x=""125.0"" y=""200.0"" z=""20.0"" />
      <rotation x=""0.0"" y=""0.0"" z=""0.0"" w=""1.0"" />
      <scaleXY value=""1.0"" /><scaleZ value=""1.0"" />
      <lodLevel>LODTYPES_DEPTH_ORPHANHD</lodLevel>
    </Item>
  </entities>
</CMapData>";
            File.WriteAllText(Path.Combine(inputDir, "kivo_hsp_extplacement.ymap"), extYmapXml);

            var cfg = new ConversionConfig { AllowTextureStandIns = true,
                MergeYmapEntities = true,
                YmapMergeTargetChunks = 3, ClusterPreset = YmapClusterPreset.Manual, InstanceRepeatedProps = false,
                SkipMergedYmapArchetypes = true,
                SkipStandaloneTexturesAndCollisions = true
            };

            var report = BatchConverter.Run(inputDir, outputDir, cfg, dryRun: false);
            Assert.Equal(3, report.Succeeded);
            Assert.Equal(0, report.Failed);
            Assert.Equal(4, report.Assets.Sum(a => a.YmapEntityCount));
            Assert.Equal(3, TestFixtures.ConvertedFiles(outputDir, "*.dff").Length);
            Assert.Equal(3, TestFixtures.ConvertedFiles(outputDir, "*.txd").Length);
            Assert.Equal(3, TestFixtures.ConvertedFiles(outputDir, "*.col").Length);
        }

        [Fact]
        public void EditorSceneService_InspectAndExportEditedYmap_AppliesDeletionsAndCustomAnchor()
        {
            string inputDir = Path.Combine(_tempRoot, "ed_in");
            string outputDir = Path.Combine(_tempRoot, "ed_out");
            Directory.CreateDirectory(inputDir);

            File.WriteAllBytes(Path.Combine(inputDir, "ed_cube.ydr"), TestFixtures.CreateSampleCubeYdrRsc7("ed_tex"));
            File.WriteAllBytes(Path.Combine(inputDir, "ed_cube.ytd"), TestFixtures.CreateSampleYtdRsc7("ed_tex", withAlpha: false));
            File.WriteAllBytes(Path.Combine(inputDir, "ed_cube.ybn"), TestFixtures.CreateSampleYbnRsc7());

            string ymapXml = @"<?xml version=""1.0"" encoding=""UTF-8""?>
<CMapData>
  <name>ed_scene</name>
  <entities>
    <Item type=""CEntityDef"">
      <archetypeName>ed_cube</archetypeName>
      <position x=""-10.0"" y=""0.0"" z=""5.0"" />
      <rotation x=""0.0"" y=""0.0"" z=""0.0"" w=""1.0"" />
      <scaleXY value=""1.0"" /><scaleZ value=""1.0"" />
      <lodLevel>LODTYPES_DEPTH_ORPHANHD</lodLevel>
    </Item>
    <Item type=""CEntityDef"">
      <archetypeName>ed_cube</archetypeName>
      <position x=""10.0"" y=""0.0"" z=""5.0"" />
      <rotation x=""0.0"" y=""0.0"" z=""0.0"" w=""1.0"" />
      <scaleXY value=""1.0"" /><scaleZ value=""1.0"" />
      <lodLevel>LODTYPES_DEPTH_ORPHANHD</lodLevel>
    </Item>
  </entities>
</CMapData>";
            File.WriteAllText(Path.Combine(inputDir, "ed_scene.ymap"), ymapXml);

            var cfg = new ConversionConfig { AllowTextureStandIns = true, MergeYmapEntities = true, YmapMergeTargetChunks = 1 };
            var session = EditorSceneService.InspectWorkspace("sess1", inputDir, _tempRoot, cfg);

            Assert.True(session.HasYmapScene);
            Assert.Equal(2, session.Metadata.Placements.Count);
            Assert.NotNull(session.GeometryPackBytes);
            Assert.Equal(0x474D5441u, BitConverter.ToUInt32(session.GeometryPackBytes, 0));

            Assert.True(session.TryGetTexturePng("ed_tex", 128, out byte[] png));
            Assert.True(png.Length > 8 && png[0] == 0x89 && png[1] == 0x50); // PNG signature

            // Hide 1st entity and move map spawn anchor to (1200, -1300, 15)
            var req = new EditorExportRequest
            {
                Config = cfg,
                AnchorOverride = new[] { 1200f, -1300f, 15f },
                Placements =
                {
                    new EditorPlacementOverride { Id = 0, Enabled = false },
                    new EditorPlacementOverride { Id = 1, Enabled = true, Position = new[] { 12f, 0f, 5f } }
                }
            };

            var report = EditorSceneService.ExportEditedSession(session, req, outputDir);
            Assert.Equal(1, report.Succeeded);
            Assert.Equal(1, report.Assets[0].YmapEntityCount);
            Assert.Equal(12, report.Assets[0].PolyCount); // only 1 cube exported!
            Assert.Equal(1200f, report.Assets[0].PlacementOffset[0], 0.01f);
            Assert.Equal(-1300f, report.Assets[0].PlacementOffset[1], 0.01f);
            Assert.Equal(15f, report.Assets[0].PlacementOffset[2], 0.01f);
        }
    }
}
