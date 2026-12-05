using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using BCnEncoder.Encoder;
using BCnEncoder.Shared;
using CodeWalker.GameFiles;
using CodeWalker.Utils;
using GTA5toMTA.Core.Config;
using GTA5toMTA.Core.Mesh;
using GTA5toMTA.Core.Pipeline;
using GTA5toMTA.Core.RenderWare;
using GTA5toMTA.Core.Textures;
using GTA5toMTA.Core.Vehicles;
using Xunit;

namespace GTA5toMTA.Tests
{
    public class TextureStage3Tests
    {
        /// <summary>16x16: left half red, right half blue; alpha runs 0..255 across rows.</summary>
        private static byte[] AlphaGradient(int w = 16, int h = 16)
        {
            var rgba = new byte[w * h * 4];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int i = (y * w + x) * 4;
                    rgba[i] = x < w / 2 ? (byte)255 : (byte)0;
                    rgba[i + 2] = x < w / 2 ? (byte)0 : (byte)255;
                    rgba[i + 3] = (byte)(y * 255 / (h - 1));
                }
            return rgba;
        }

        private static TxdTextureInfo RoundTrip(ConvertedTexture ct)
        {
            using var ms = new MemoryStream(TxdWriter.Build(new[] { ct }));
            return TxdReader.ReadAndValidate(ms, decodePixels: true).Textures.Single();
        }

        private static Texture CwTexture(byte[] rgba, int w, int h, CompressionFormat format, string name)
        {
            var enc = new BcEncoder { OutputOptions = { GenerateMipMaps = false, Format = format, Quality = CompressionQuality.Fast } };
            using var ms = new MemoryStream();
            enc.EncodeToDds(rgba, w, h, PixelFormat.Rgba32).Write(ms);
            var t = DDSIO.GetTexture(ms.ToArray());
            t.Name = name;
            return t;
        }

        [Fact]
        public void Rgba8888_IsWrittenUncompressed_WithExactAlpha()
        {
            var cfg = new ConversionConfig { AllowTextureStandIns = true, AlphaTextureFormat = AlphaTextureFormat.Rgba8888, GenerateMipmaps = true };
            var src = AlphaGradient();
            var ct = TextureProcessor.EncodeFromRgba(src, 16, 16, "grad", new TextureNameMapper(), cfg);
            Assert.Equal(TxdCompressionFormat.Rgba8888, ct.Format);

            var info = RoundTrip(ct);
            Assert.Equal(TxdWriter.D3dFmtA8R8G8B8, info.D3dFormat);
            Assert.Equal(0x0500u, info.RasterFormat & 0x0F00u);
            Assert.True((info.RasterFormat & 0x8000u) != 0, "mipmapped");
            Assert.Equal(32, info.Depth);
            Assert.True(info.HasAlpha);
            Assert.Equal(5, info.MipMapCount); // 16, 8, 4, 2, 1
            Assert.Equal(src, info.Rgba);      // lossless, channel order restored (BGRA in the file)
        }

        [Fact]
        public void Dxt3_DefaultAlphaFormat_RoundTripsWithValidMipSizes()
        {
            var cfg = new ConversionConfig { AllowTextureStandIns = true, GenerateMipmaps = true };
            var ct = TextureProcessor.EncodeFromRgba(AlphaGradient(), 16, 16, "grad", new TextureNameMapper(), cfg);
            var info = RoundTrip(ct); // the reader checks every mip length against its size
            Assert.Equal(TxdWriter.FourCcDxt3, info.D3dFormat);
            Assert.Equal(0x0300u, info.RasterFormat & 0x0F00u);
            Assert.Equal(16, info.Depth);
            // DXT3 stores 4-bit alpha: row 15 is 255, row 0 is 0.
            Assert.Equal(255, info.Rgba[(15 * 16) * 4 + 3]);
            Assert.Equal(0, info.Rgba[3]);
        }

        [Fact]
        public void AlphaModes_StripAndCompositeOverWhite_GiveOpaqueDxt1()
        {
            var cfg = new ConversionConfig { AllowTextureStandIns = true };
            var stripped = RoundTrip(TextureProcessor.EncodeFromRgba(AlphaGradient(), 16, 16, "a", new TextureNameMapper(), cfg, null, TextureAlphaMode.Strip));
            Assert.Equal(TxdWriter.FourCcDxt1, stripped.D3dFormat);
            Assert.False(stripped.HasAlpha);
            // Strip keeps RGB: the transparent red row is still red.
            Assert.True(stripped.Rgba[0] > 240 && stripped.Rgba[2] < 15);

            var warnings = new List<string>();
            var painted = TextureProcessor.EncodeFromRgba(AlphaGradient(), 16, 16, "b", new TextureNameMapper(), cfg, warnings, TextureAlphaMode.CompositeOverWhite);
            Assert.True(painted.SourceHadAlpha);
            var info = RoundTrip(painted);
            Assert.False(info.HasAlpha);
            // Row 0 (alpha 0) is white = SA paint colour shows; row 15 (alpha 255) keeps the texture colour.
            Assert.True(info.Rgba[0] > 240 && info.Rgba[1] > 240 && info.Rgba[2] > 240, $"row0 {info.Rgba[0]},{info.Rgba[1]},{info.Rgba[2]}");
            int last = (15 * 16) * 4;
            Assert.True(info.Rgba[last] > 240 && info.Rgba[last + 1] < 15 && info.Rgba[last + 2] < 15);
            Assert.Contains(warnings, w => w.Contains("composited over white"));
        }

        [Fact]
        public void VehicleAlphaModes_FollowTheMaterialsThatUseEachTexture()
        {
            var mats = new List<MeshMaterial>
            {
                new MeshMaterial { DiffuseTextureName = "body", Role = "Paint1" },
                new MeshMaterial { DiffuseTextureName = "trim", Role = "Default" },
                new MeshMaterial { DiffuseTextureName = "lens", Role = "Lights", HasAlpha = true },
                new MeshMaterial { DiffuseTextureName = "shared", Role = "Default" },
                new MeshMaterial { DiffuseTextureName = "SHARED", Role = "Glass", HasAlpha = true }
            };
            var modes = SingleAssetConverter.VehicleTextureAlphaModes(mats);
            Assert.Equal(TextureAlphaMode.CompositeOverWhite, modes["body"]);
            Assert.Equal(TextureAlphaMode.Strip, modes["trim"]);
            Assert.Equal(TextureAlphaMode.Keep, modes["lens"]);
            Assert.Equal(TextureAlphaMode.Keep, modes["shared"]);
        }

        [Fact]
        public void TextureSharedByAlphaAndOpaqueMaterials_GetsAnOpaqueCopy()
        {
            // QC "opaque-alpha" failed on a real car: lock_002 was used by an alpha material and an opaque one,
            // kept its alpha for the first, and SA would have blended the second.
            var mats = new List<MeshMaterial>
            {
                new MeshMaterial { DiffuseTextureName = "lock_002", Role = "Default", HasAlpha = true },
                new MeshMaterial { DiffuseTextureName = "lock_002", Role = "Default" },
                new MeshMaterial { DiffuseTextureName = "badge", Role = "Paint1" },
                new MeshMaterial { DiffuseTextureName = "badge", Role = "Lights", HasAlpha = true },
                new MeshMaterial { DiffuseTextureName = "lens", Role = "Lights", HasAlpha = true },
                new MeshMaterial { DiffuseTextureName = "glassy", Role = "Glass" },
                new MeshMaterial { DiffuseTextureName = "glassy", Role = "Lights", HasAlpha = true },
                new MeshMaterial { DiffuseTextureName = "lock_002_op", Role = "Default" }
            };
            var copies = SingleAssetConverter.OpaqueCopiesForSharedAlphaTextures(mats);
            Assert.Equal(2, copies.Count);
            Assert.Equal(("lock_002_op2", TextureAlphaMode.Strip), copies["lock_002"]); // "lock_002_op" is taken
            Assert.Equal(("badge_op", TextureAlphaMode.CompositeOverWhite), copies["badge"]);
            Assert.False(copies.ContainsKey("glassy")); // glass becomes alpha later

            var cfg = new ConversionConfig { AllowTextureStandIns = true };
            var mapper = new TextureNameMapper();
            var tex = new Texture { Name = "lock_002", Width = 16, Height = 16, Depth = 1, Levels = 1, Format = TextureFormat.D3DFMT_A8R8G8B8, Stride = 64, Data = new TextureData { FullData = Bgra(AlphaGradient()) } };
            var kept = TextureProcessor.ConvertCodeWalkerTexture(tex, mapper, cfg, null, TextureAlphaMode.Keep);
            var copy = TextureProcessor.ConvertCodeWalkerTexture(tex, mapper, cfg, null, TextureAlphaMode.Strip, "lock_002_op2");
            Assert.Equal("lock_002", kept.Name);
            Assert.Equal("lock_002_op2", copy.Name);
            Assert.True(RoundTrip(kept).HasAlpha);
            Assert.False(RoundTrip(copy).HasAlpha);
        }

        private static byte[] Bgra(byte[] rgba)
        {
            var b = (byte[])rgba.Clone();
            for (int i = 0; i < b.Length; i += 4) { b[i] = rgba[i + 2]; b[i + 2] = rgba[i]; }
            return b;
        }

        [Fact]
        public void A8R8G8B8Source_KeepsChannelOrder()
        {
            // GTA V D3DFMT_A8R8G8B8 stores BGRA. A pure red texture must stay red (not blue) after conversion.
            int w = 8, h = 8;
            var bgra = new byte[w * h * 4];
            for (int i = 0; i < bgra.Length; i += 4) { bgra[i] = 0; bgra[i + 1] = 0; bgra[i + 2] = 255; bgra[i + 3] = 255; }
            var tex = new Texture { Name = "red", Width = (ushort)w, Height = (ushort)h, Depth = 1, Levels = 1, Format = TextureFormat.D3DFMT_A8R8G8B8, Stride = (ushort)(w * 4), Data = new TextureData { FullData = bgra } };
            var info = RoundTrip(TextureProcessor.ConvertCodeWalkerTexture(tex, new TextureNameMapper(), new ConversionConfig { AllowTextureStandIns = true }));
            Assert.Equal(TxdWriter.FourCcDxt1, info.D3dFormat);
            Assert.True(info.Rgba[0] > 240 && info.Rgba[1] < 15 && info.Rgba[2] < 15, $"got {info.Rgba[0]},{info.Rgba[1]},{info.Rgba[2]}");
        }

        [Fact]
        public void Bc7Source_DecodesWithoutGammaShift()
        {
            // GTA V colour textures (BC7 included) hold sRGB-encoded values; SA (D3D9, no sRGB sampling) wants exactly
            // those values, so the converter must not linearize or re-encode. Mid grey must stay mid grey.
            int w = 16, h = 16;
            var rgba = new byte[w * h * 4];
            for (int i = 0; i < rgba.Length; i += 4) { rgba[i] = 128; rgba[i + 1] = 64; rgba[i + 2] = 200; rgba[i + 3] = 255; }
            var tex = CwTexture(rgba, w, h, CompressionFormat.Bc7, "bc7tex");
            Assert.Equal(TextureFormat.D3DFMT_BC7, tex.Format);
            var info = RoundTrip(TextureProcessor.ConvertCodeWalkerTexture(tex, new TextureNameMapper(), new ConversionConfig { AllowTextureStandIns = true }));
            Assert.InRange(info.Rgba[0], 122, 134);
            Assert.InRange(info.Rgba[1], 58, 70);
            Assert.InRange(info.Rgba[2], 194, 206);
        }

        [Fact]
        public void PropDiffusePick_NeverChoosesNormalOrSpecMaps()
        {
            // Diffuse-named sampler holding a normal map, then the real diffuse in a generic sampler.
            Assert.Equal("wall_d", MeshExtractor.PickDiffuseTexture(new List<(string, string)>
            {
                ("bumpsampler", "wall_n"), ("diffusesampler", "wall_nrm"), ("12345678", "wall_d")
            }));
            // A second layer only wins when nothing else is usable.
            Assert.Equal("base", MeshExtractor.PickDiffuseTexture(new List<(string, string)> { ("diffusesampler2", "livery"), ("diffusesampler", "base") }));
            Assert.Equal("layer1", MeshExtractor.PickDiffuseTexture(new List<(string, string)> { ("specsampler", "x_spec"), ("texturesampler_layer1", "layer1") }));
            Assert.Null(MeshExtractor.PickDiffuseTexture(new List<(string, string)> { ("specsampler", "a"), ("bumpsampler", "b_n") }));
        }

        [Fact]
        public void LiveryLayer_DuplicatesTrianglesOnUv2_AsDecal()
        {
            var mesh = TestFixtures.CreateLargeGridMesh(4, 4, materialCount: 2);
            for (int i = 0; i < mesh.Vertices.Count; i++)
            {
                var v = mesh.Vertices[i];
                v.Uv2 = new Vector2(v.Position.X * 0.25f + 0.5f, v.Position.Y * 0.25f);
                mesh.Vertices[i] = v;
            }
            mesh.Materials[0].LiveryTextureName = "sign_1";
            mesh.Materials[0].Role = "Paint1";
            int paintTris = mesh.Triangles.Count(t => t.MaterialIndex == 0);
            int before = mesh.Triangles.Count;

            int added = VehicleConverter.AddLiveryLayers(mesh, VehicleProfile.Default);
            Assert.Equal(paintTris, added);
            Assert.Equal(before + paintTris, mesh.Triangles.Count);
            var layer = mesh.Materials.Last();
            Assert.Equal("sign_1", layer.DiffuseTextureName);
            Assert.True(layer.HasAlpha);
            Assert.Equal("Decal", layer.Role);
            Assert.Null(layer.LiveryTextureName);
            // Same positions as the paint triangle, UV taken from UV2.
            var src = mesh.Triangles.First(t => t.MaterialIndex == 0);
            var dup = mesh.Triangles[before];
            Assert.Equal(mesh.Vertices[src.A].Position, mesh.Vertices[dup.A].Position);
            Assert.Equal(mesh.Vertices[src.A].Uv2, mesh.Vertices[dup.A].Uv);
            // Idempotent on meshes without liveries.
            Assert.Equal(0, VehicleConverter.AddLiveryLayers(TestFixtures.CreateLargeGridMesh(2, 2), VehicleProfile.Default));
        }
    }
}
