using System.Collections.Generic;
using System.IO;
using System.Linq;
using GTA5toMTA.Core.Collision;
using GTA5toMTA.Core.Config;
using GTA5toMTA.Core.RenderWare;
using GTA5toMTA.Core.Textures;
using Xunit;

namespace GTA5toMTA.Tests
{
    public class TxdAndColTests
    {
        [Fact]
        public void TextureProcessor_DownscalesGeneratesMipmaps_AndPreservesAlphaForDxt5()
        {
            // DXT5 stays available as an explicit option; DXT3 is the default (see the BC7 test below).
            var cfg = new ConversionConfig { AllowTextureStandIns = true, MaxTextureSize = 1024, GenerateMipmaps = true, AlphaTextureFormat = AlphaTextureFormat.Dxt5 };
            var mapper = new TextureNameMapper();

            byte[] opaqueRgba = TestFixtures.CreateRgbaChecker(2048, 1024, 255);
            byte[] alphaRgba = TestFixtures.CreateRgbaChecker(64, 64, 128);

            var warnings = new List<string>();
            var t1 = TextureProcessor.EncodeFromRgba(opaqueRgba, 2048, 1024, "VeryLong_UpperCase_Diffuse_Texture_Name_Alpha_A", mapper, cfg, warnings);
            var t2 = TextureProcessor.EncodeFromRgba(alphaRgba, 64, 64, "VeryLong_UpperCase_Diffuse_Texture_Name_Alpha_B", mapper, cfg, warnings);

            Assert.Equal(1024, t1.Width);
            Assert.Equal(512, t1.Height);
            Assert.Equal(TxdCompressionFormat.Dxt1, t1.Format);
            Assert.False(t1.HasAlpha);
            Assert.True(t1.MipLevels.Count > 1);

            Assert.Equal(TxdCompressionFormat.Dxt5, t2.Format);
            Assert.True(t2.HasAlpha);
            Assert.True(t2.MipLevels.Count > 1);

            // Lowercase, <=31 chars, unique
            Assert.NotEqual(t1.Name, t2.Name);
            Assert.True(t1.Name.Length <= 31);
            Assert.True(t2.Name.Length <= 31);
            Assert.Equal(t1.Name.ToLowerInvariant(), t1.Name);
            Assert.Equal(t2.Name.ToLowerInvariant(), t2.Name);

            byte[] txdBytes = TxdWriter.Build(new[] { t1, t2 });
            using var ms = new MemoryStream(txdBytes);
            var summary = TxdReader.ReadAndValidate(ms);

            Assert.Equal(RwChunkHeader.SaVersion, summary.Version);
            Assert.Equal(2, summary.Textures.Count);
            Assert.Equal(TxdWriter.FourCcDxt1, summary.Textures[0].D3dFormat);
            Assert.Equal(TxdWriter.FourCcDxt5, summary.Textures[1].D3dFormat);
            Assert.True(summary.Textures.All(x => x.MipMapCount > 1));
        }

        [Fact]
        public void Bc7YtdWithAlpha_DecodesAndConvertsToDxt3Txd_ByDefault()
        {
            byte[] ytdBytes = TestFixtures.CreateSampleYtdRsc7("bc7_glass_panel", withAlpha: true, useBc7: true);
            var ytd = GTA5toMTA.Core.Parsing.Rsc7Parser.LoadYtd(ytdBytes, "bc7_glass_panel.ytd");
            var mapper = new TextureNameMapper();
            var cfg = new ConversionConfig { AllowTextureStandIns = true, MaxTextureSize = 1024, GenerateMipmaps = true };

            var converted = TextureProcessor.ConvertCodeWalkerTexture(ytd.TextureDict.Textures.data_items[0], mapper, cfg);
            // SA convention (verified on a working SA vehicle TXD): alpha textures are DXT3, raster 0x0300 | mipmap.
            Assert.Equal(TxdCompressionFormat.Dxt3, converted.Format);
            Assert.True(converted.HasAlpha);

            byte[] txdBytes = TxdWriter.Build(new[] { converted });
            using var ms = new MemoryStream(txdBytes);
            var summary = TxdReader.ReadAndValidate(ms);
            Assert.Single(summary.Textures);
            Assert.Equal(TxdWriter.FourCcDxt3, summary.Textures[0].D3dFormat);
            Assert.Equal(0x8300u, summary.Textures[0].RasterFormat);
            Assert.True(summary.Textures[0].HasAlpha);
        }

        [Fact]
        public void ForcePowerOfTwo_SnapsNonPotAndIgnoresTinyAlphaNoise()
        {
            var cfg = new ConversionConfig { AllowTextureStandIns = true, MaxTextureSize = 1024, ForcePowerOfTwo = true };
            var mapper = new TextureNameMapper();
            byte[] nearlyOpaque = TestFixtures.CreateRgbaChecker(600, 300, 254);

            var converted = TextureProcessor.EncodeFromRgba(nearlyOpaque, 600, 300, "non_pot_tex", mapper, cfg);
            Assert.Equal(512, converted.Width);
            Assert.Equal(256, converted.Height);
            Assert.Equal(TxdCompressionFormat.Dxt1, converted.Format);
        }

        [Fact]
        public void ColConverter_GeneratesFallbackBoxAndConvexHull_AndValidatesCol3()
        {
            var cube = TestFixtures.CreateTestCube(1.0f);

            var boxCol = ColConverter.BuildBoxFallback(cube, "cube_box");
            byte[] boxBytes = Col3Writer.Build(boxCol);
            using (var ms = new MemoryStream(boxBytes))
            {
                var summary = Col3Reader.ReadAndValidate(ms);
                Assert.Equal("COL3", summary.FourCC);
                Assert.Equal(1, summary.BoxCount);
                Assert.Equal(2.0f, summary.Bounds.Size.X, 0.001f);
            }

            var hullCol = ColConverter.BuildConvexHullFallback(cube, "cube_hull");
            byte[] hullBytes = Col3Writer.Build(hullCol);
            using (var ms = new MemoryStream(hullBytes))
            {
                var summary = Col3Reader.ReadAndValidate(ms);
                Assert.Equal("COL3", summary.FourCC);
                Assert.True(summary.FaceCount >= 12);
                Assert.True(summary.VertexCount >= 8);
            }
        }
    }
}
