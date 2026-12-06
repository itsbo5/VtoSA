using System;
using System.Collections.Generic;
using System.IO;
using GTA5toMTA.Core.Textures;

namespace GTA5toMTA.Core.RenderWare
{
    public static class TxdWriter
    {
        public const uint PlatformD3D9 = 9;
        public const uint FourCcDxt1 = 0x31545844; // "DXT1"
        public const uint FourCcDxt3 = 0x33545844; // "DXT3"
        public const uint FourCcDxt5 = 0x35545844; // "DXT5"
        public const uint D3dFmtA8R8G8B8 = 21;

        public static byte[] Build(IReadOnlyList<ConvertedTexture> textures)
        {
            if (textures == null) throw new ArgumentNullException(nameof(textures));

            return RwStreamHelper.BuildChunk(RwChunkType.TexDictionary, bw =>
            {
                bw.Write(RwStreamHelper.BuildChunk(RwChunkType.Struct, sbw =>
                {
                    sbw.Write((ushort)textures.Count);
                    sbw.Write((ushort)2); // deviceId = 2 (D3D9)
                }));

                foreach (var tex in textures)
                {
                    bw.Write(BuildTextureNative(tex));
                }

                bw.Write(RwStreamHelper.BuildChunk(RwChunkType.Extension, _ => { }));
            });
        }

        public static void WriteFile(string outputPath, IReadOnlyList<ConvertedTexture> textures)
        {
            textures = Vehicles.VehicleEditorOverrides.Current?.ApplyCustomTexturesToList(textures) ?? textures;
            var dir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllBytes(outputPath, Build(textures));
        }

        private static byte[] BuildTextureNative(ConvertedTexture tex)
        {
            if (tex.Name.Length > TextureNameMapper.MaxTextureNameLength)
                throw new InvalidOperationException($"Texture name '{tex.Name}' exceeds 31 chars.");
            if (tex.MipLevels == null || tex.MipLevels.Count == 0)
                throw new InvalidOperationException($"Texture '{tex.Name}' has no mip levels.");

            bool hasAlpha = tex.Format != TxdCompressionFormat.Dxt1;
            bool raw = tex.Format == TxdCompressionFormat.Rgba8888;
            uint d3dFormat = raw ? D3dFmtA8R8G8B8
                : tex.Format == TxdCompressionFormat.Dxt5 ? FourCcDxt5
                : tex.Format == TxdCompressionFormat.Dxt3 ? FourCcDxt3
                : FourCcDxt1;
            int mipCount = tex.MipLevels.Count;

            // Raster format as SA TXDs write it: DXT1 -> 565 (0x0200), DXT3 -> 4444 (0x0300), DXT5 and A8R8G8B8 -> 8888
            // (0x0500), plus RASTER_MIPMAP (0x8000).
            uint baseRaster = raw || tex.Format == TxdCompressionFormat.Dxt5 ? 0x0500u
                : tex.Format == TxdCompressionFormat.Dxt3 ? 0x0300u
                : 0x0200u;
            uint rasterFlags = baseRaster | (mipCount > 1 ? 0x8000u : 0u);
            byte filterMode = mipCount > 1 ? (byte)0x06 : (byte)0x02;
            byte uvAddressing = 0x11;
            byte platformProps = (byte)((raw ? 0x00 : 0x08) | (hasAlpha ? 0x01 : 0x00)); // compressed | alpha

            return RwStreamHelper.BuildChunk(RwChunkType.TextureNative, bw =>
            {
                bw.Write(RwStreamHelper.BuildChunk(RwChunkType.Struct, sbw =>
                {
                    sbw.Write(PlatformD3D9);
                    sbw.Write(filterMode);
                    sbw.Write(uvAddressing);
                    sbw.Write((ushort)0); // padding

                    RwStreamHelper.WriteFixedString(sbw, tex.Name, 32);
                    RwStreamHelper.WriteFixedString(sbw, string.Empty, 32);

                    sbw.Write(rasterFlags);
                    sbw.Write(d3dFormat);
                    sbw.Write((ushort)tex.Width);
                    sbw.Write((ushort)tex.Height);
                    sbw.Write((byte)(raw ? 32 : 16)); // depth
                    sbw.Write((byte)mipCount);
                    sbw.Write((byte)4);  // TEX_2D
                    sbw.Write(platformProps);

                    for (int m = 0; m < mipCount; m++)
                    {
                        byte[] mip = tex.MipLevels[m];
                        sbw.Write((uint)mip.Length);
                        sbw.Write(mip);
                    }
                }));

                bw.Write(RwStreamHelper.BuildChunk(RwChunkType.Extension, _ => { }));
            });
        }
    }
}
