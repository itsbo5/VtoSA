using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using BCnEncoder.Decoder;
using BCnEncoder.Encoder;
using BCnEncoder.Shared;
using CodeWalker.GameFiles;
using CodeWalker.Utils;
using GTA5toMTA.Core.Config;
using GTA5toMTA.Core.Mesh;
using GTA5toMTA.Core.Pipeline;
using GTA5toMTA.Core.Textures;
using Xunit;

namespace GTA5toMTA.Tests
{
    /// <summary>
    /// GTA V dirt decals (tyre marks, stains) keep their shape in an opacity mask. Converted as a picture, the mask
    /// showed in SA as white tracks on opaque black squares (Car Zone garage report).
    /// </summary>
    public class DecalTests
    {
        /// <summary>A greyscale tyre-mark mask without alpha: white stripe (the mark) on black, like the garage's skid textures.</summary>
        private static Texture MaskTexture(string name, CompressionFormat format = CompressionFormat.Bc1)
        {
            int w = 32, h = 32;
            var rgba = new byte[w * h * 4];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int i = (y * w + x) * 4;
                    byte v = x >= 12 && x < 20 ? (byte)255 : (byte)0;
                    rgba[i] = v; rgba[i + 1] = v; rgba[i + 2] = v; rgba[i + 3] = 255;
                }
            var enc = new BcEncoder { OutputOptions = { GenerateMipMaps = false, Format = format, Quality = CompressionQuality.Fast } };
            using var ms = new MemoryStream();
            enc.EncodeToDds(rgba, w, h, BCnEncoder.Encoder.PixelFormat.Rgba32).Write(ms);
            var t = DDSIO.GetTexture(ms.ToArray());
            t.Name = name;
            t.NameHash = JenkHash.GenHash(name.ToLowerInvariant());
            return t;
        }

        private static ColorRgba32[] Decode(ConvertedTexture ct)
        {
            var fmt = ct.Format == TxdCompressionFormat.Dxt3 ? CompressionFormat.Bc2 : ct.Format == TxdCompressionFormat.Dxt5 ? CompressionFormat.Bc3 : CompressionFormat.Bc1;
            return new BcDecoder().DecodeRaw(ct.MipLevels[0], ct.Width, ct.Height, fmt);
        }

        [Theory]
        [InlineData("decal_dirt decal_dirt.sps", DecalKind.Dirt)]
        [InlineData("decal decal.sps", DecalKind.Colour)]
        [InlineData("normal_spec_decal normal_spec_decal.sps", DecalKind.Colour)]
        [InlineData("decal_normal_only decal_normal_only.sps", DecalKind.Invisible)]
        [InlineData("decal_shadow_only decal_shadow_only.sps", DecalKind.Invisible)]
        [InlineData("decal_spec_only decal_spec_only.sps", DecalKind.Invisible)]
        [InlineData("normal_spec normal_spec.sps", DecalKind.None)]
        public void ShaderNames_AreClassified(string names, DecalKind expected)
        {
            Assert.Equal(expected, MeshExtractor.ClassifyDecal(names));
        }

        [Fact]
        public void DirtDecalMask_BecomesDarkColourWithTheMaskAsAlpha()
        {
            var tex = MaskTexture("skidmarks");
            var mat = new MeshMaterial { Name = "decal_dirt", DiffuseTextureName = "skidmarks", Decal = DecalKind.Dirt };
            var logs = new List<string>();
            var cfg = new ConversionConfig { GenerateMipmaps = false };
            var outTex = DecalTextures.ConvertAll(new[] { tex }, new[] { mat }, new TextureNameMapper(), cfg, new List<string>(), logs);

            var ct = Assert.Single(outTex);
            Assert.True(ct.HasAlpha);
            Assert.True(mat.HasAlpha);
            var px = Decode(ct);
            int w = ct.Width;
            var mark = px[16 * w + 16];      // inside the stripe: the tyre mark
            var floor = px[16 * w + 2];      // outside: the floor must show through
            Assert.True(mark.a > 200, $"mark alpha {mark.a}");
            Assert.True(floor.a < 30, $"floor alpha {floor.a}");
            Assert.True(mark.r < 60 && mark.g < 60 && mark.b < 60, $"mark colour {mark.r},{mark.g},{mark.b} should be dark dirt, not white");
            Assert.Contains(logs, l => l.Contains("dirt decal") && l.Contains("skidmarks"));
        }

        [Fact]
        public void DirtDecalMask_UsesTheShaderChannelMask()
        {
            var img = RgbaImage.FromRgba(new byte[] { 255, 0, 0, 255, 0, 255, 0, 255 }, 2, 1);
            TextureProcessor.MaskToAlpha(img, new Vector4(0, 1, 0, 0), DecalTextures.DirtColour);
            Assert.Equal(0, img.Data[3]);       // red pixel: green channel 0 -> transparent
            Assert.Equal(255, img.Data[7]);     // green pixel -> opaque
            Assert.Equal(DecalTextures.DirtColour.R, img.Data[0]);
        }

        [Fact]
        public void TextureAlsoUsedAsPicture_DecalGetsItsOwnCopy_PictureStaysOpaque()
        {
            var tex = MaskTexture("stain");
            var dirt = new MeshMaterial { Name = "decal_dirt", DiffuseTextureName = "stain", Decal = DecalKind.Dirt };
            var wall = new MeshMaterial { Name = "default", DiffuseTextureName = "stain" };
            var outTex = DecalTextures.ConvertAll(new[] { tex }, new[] { dirt, wall }, new TextureNameMapper(), new ConversionConfig(), new List<string>(), new List<string>());

            Assert.Equal(2, outTex.Count);
            Assert.Equal("stain", wall.DiffuseTextureName);
            Assert.False(wall.HasAlpha);
            Assert.Equal("stain_dcl", dirt.DiffuseTextureName);
            Assert.False(outTex.Single(t => t.OriginalName == "stain").HasAlpha);
            Assert.True(outTex.Single(t => t.OriginalName == "stain_dcl").HasAlpha);
        }

        [Fact]
        public void ColourDecalWithAlpha_IsLeftAlone()
        {
            var tex = MaskTexture("logo");
            var mat = new MeshMaterial { Name = "decal", DiffuseTextureName = "logo", Decal = DecalKind.Colour, HasAlpha = true };
            var ct = Assert.Single(DecalTextures.ConvertAll(new[] { tex }, new[] { mat }, new TextureNameMapper(), new ConversionConfig(), new List<string>(), new List<string>()));
            Assert.False(ct.HasAlpha);   // a DXT1 picture stays a picture: only dirt or single-channel decals are masks
            Assert.Equal("logo", mat.DiffuseTextureName);
        }

        [Fact]
        public void DecalVertices_AreLiftedAlongTheirNormal_OtherShadersAreNot()
        {
            // the garage's road markings sit 0.4 mm above the floor: without GTA V's depth bias they flicker in SA
            var plain = new YdrFile(); plain.Load(TestFixtures.CreateSampleCubeYdrRsc7("t"));
            var decal = new YdrFile(); decal.Load(TestFixtures.CreateSampleCubeYdrRsc7("t", shaderName: "decal"));
            var a = MeshExtractor.ExtractStaticMesh(plain.Drawable, "a", TargetLodLevel.High, decalLift: 0.006f);
            var b = MeshExtractor.ExtractStaticMesh(decal.Drawable, "b", TargetLodLevel.High, decalLift: 0.006f);
            var c = MeshExtractor.ExtractStaticMesh(decal.Drawable, "c", TargetLodLevel.High, decalLift: 0f);
            Assert.Equal(0, a.LiftedDecalVertices);
            Assert.Equal(b.Vertices.Count, b.LiftedDecalVertices);
            for (int i = 0; i < b.Vertices.Count; i++)
            {
                var moved = b.Vertices[i].Position - c.Vertices[i].Position;
                Assert.InRange(moved.Length(), 0.0059f, 0.0061f);
                Assert.True(Vector3.Dot(Vector3.Normalize(moved), c.Vertices[i].Normal) > 0.999f);
                Assert.Equal(c.Vertices[i].Position, a.Vertices[i].Position);   // plain shader: untouched
            }
        }

        [Fact]
        public void BlendedMaterials_AreDrawnAfterOpaqueOnes()
        {
            // material 0 is a decal (blended), material 1 the floor: SA draws BinMesh splits in order, so the floor first
            var mesh = TestFixtures.CreateLargeGridMesh(4, 4, materialCount: 2);
            mesh.Materials[0].HasAlpha = true;
            byte[] dff = GTA5toMTA.Core.RenderWare.DffWriter.Build(new List<MeshData> { mesh }, "chunk");
            var g = GTA5toMTA.Core.DffOpt.DffDocument.Parse(dff).Geometries.Single();
            Assert.Equal(new[] { 1, 0 }, g.BinMeshSplits.Select(s => s.Mat).ToArray());
        }

        [Fact]
        public void DecalLift_OutOfRange_IsRejected()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new ConversionConfig { DecalLift = -0.001f }.Validate());
            Assert.Throws<ArgumentOutOfRangeException>(() => new ConversionConfig { DecalLift = 0.5f }.Validate());
        }

        [Fact]
        public void EndToEnd_DirtDecalProp_IsBlendedInTheTxd_AndLightingOnlyDecalIsLeftOut()
        {
            string dir = Path.Combine(Path.GetTempPath(), "gta5tomta_decal_" + Guid.NewGuid().ToString("N"));
            string input = Path.Combine(dir, "in"), output = Path.Combine(dir, "out");
            Directory.CreateDirectory(input);
            try
            {
                var tex = MaskTexture("prop_skid");
                var ytd = new YtdFile
                {
                    TextureDict = new TextureDictionary
                    {
                        Textures = new ResourcePointerList64<Texture> { data_items = new[] { tex } },
                        TextureNameHashes = new ResourceSimpleList64_uint { data_items = new[] { tex.NameHash } }
                    }
                };
                File.WriteAllBytes(Path.Combine(input, "prop_skid.ytd"), ytd.Save());
                File.WriteAllBytes(Path.Combine(input, "prop_skid.ydr"),
                    TestFixtures.CreateSampleCubeYdrRsc7("prop_skid", shaderName: "decal_dirt",
                        extraParamsXml: @"     <Item name=""DirtDecalMask"" type=""Vector"" x=""1"" y=""0"" z=""0"" w=""0"" />"));
                var cfg = new ConversionConfig { EnableDayNightLighting = false, AllowTextureStandIns = true };
                var batch = BatchConverter.Run(input, output, cfg, dryRun: false);
                Assert.Equal(1, batch.Succeeded);

                string log = File.ReadAllText(Directory.GetFiles(output, "prop_skid.report.log", SearchOption.AllDirectories).Single());
                Assert.Contains("Decal: 'prop_skid'", log);
                var txd = TestFixtures.ConvertedFiles(output, "prop_skid.txd").Single();
                var read = GTA5toMTA.Core.RenderWare.TxdReader.ReadAndValidate(txd, decodePixels: true);
                var t = read.Textures.Single();
                Assert.True(t.HasAlpha);

                // a lighting-only decal draws nothing in SA: its triangles are left out
                var ydr = new YdrFile();
                ydr.Load(TestFixtures.CreateSampleCubeYdrRsc7("prop_skid", shaderName: "decal_shadow_only"));
                var mesh = MeshExtractor.ExtractStaticMesh(ydr.Drawable, "prop_shadow");
                Assert.Empty(mesh.Triangles);
                Assert.Equal(12, mesh.SkippedDecalTriangles);
            }
            finally
            {
                try { Directory.Delete(dir, true); } catch { }
            }
        }
    }
}
