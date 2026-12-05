using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using GTA5toMTA.Core.Textures;

namespace GTA5toMTA.Core.RenderWare
{
    public sealed class TxdTextureInfo
    {
        public uint PlatformId { get; set; }
        public string Name { get; set; }
        public uint D3dFormat { get; set; }
        public uint RasterFormat { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public int MipMapCount { get; set; }
        public bool HasAlpha { get; set; }
        public int Depth { get; set; }
        /// <summary>Top mip decoded to RGBA (only when read with decodePixels).</summary>
        public byte[] Rgba { get; set; }
    }

    public sealed class TxdValidationSummary
    {
        public uint Version { get; set; }
        public ushort DeclaredTextureCount { get; set; }
        public List<TxdTextureInfo> Textures { get; } = new List<TxdTextureInfo>();
    }

    public static class TxdReader
    {
        public static TxdValidationSummary ReadAndValidate(string path, bool decodePixels = false)
        {
            using var fs = File.OpenRead(path);
            return ReadAndValidate(fs, decodePixels);
        }

        public static TxdValidationSummary ReadAndValidate(Stream stream, bool decodePixels = false)
        {
            using var br = new BinaryReader(stream, Encoding.ASCII, leaveOpen: true);
            var txdHdr = RwChunkHeader.Read(br);
            if (txdHdr.Type != RwChunkType.TexDictionary)
                throw new InvalidDataException($"Expected TexDictionary (0x16), got 0x{(uint)txdHdr.Type:X}.");
            if (txdHdr.Version != RwChunkHeader.SaVersion)
                throw new InvalidDataException($"Expected RW version 0x{RwChunkHeader.SaVersion:X8}, got 0x{txdHdr.Version:X8}.");

            long txdEnd = br.BaseStream.Position + txdHdr.Size;
            var summary = new TxdValidationSummary { Version = txdHdr.Version };
            var seenNames = new HashSet<string>(StringComparer.Ordinal);

            while (br.BaseStream.Position < txdEnd)
            {
                var child = RwChunkHeader.Read(br);
                long nextPos = br.BaseStream.Position + child.Size;

                if (child.Type == RwChunkType.Struct)
                {
                    summary.DeclaredTextureCount = br.ReadUInt16();
                    _ = br.ReadUInt16(); // deviceId
                }
                else if (child.Type == RwChunkType.TextureNative)
                {
                    var texInfo = ReadTextureNative(br, nextPos, decodePixels);
                    if (texInfo.Name != texInfo.Name.ToLowerInvariant())
                        throw new InvalidDataException($"TXD texture name '{texInfo.Name}' is not lowercase.");
                    if (texInfo.Name.Length > TextureNameMapper.MaxTextureNameLength)
                        throw new InvalidDataException($"TXD texture name '{texInfo.Name}' exceeds 31 chars.");
                    if (!seenNames.Add(texInfo.Name))
                        throw new InvalidDataException($"Duplicate TXD texture name '{texInfo.Name}'.");
                    summary.Textures.Add(texInfo);
                }

                br.BaseStream.Position = nextPos;
            }

            if (summary.Textures.Count != summary.DeclaredTextureCount)
                throw new InvalidDataException($"TXD header declared {summary.DeclaredTextureCount} textures, found {summary.Textures.Count}.");

            return summary;
        }

        private static TxdTextureInfo ReadTextureNative(BinaryReader br, long end, bool decodePixels)
        {
            TxdTextureInfo info = null;
            while (br.BaseStream.Position < end)
            {
                var c = RwChunkHeader.Read(br);
                long next = br.BaseStream.Position + c.Size;
                if (c.Type == RwChunkType.Struct)
                {
                    uint platformId = br.ReadUInt32();
                    if (platformId != TxdWriter.PlatformD3D9)
                        throw new InvalidDataException($"Expected D3D9 platform (9), got {platformId}.");
                    _ = br.ReadUInt32(); // filterFlags
                    string name = RwStreamHelper.ReadFixedString(br, 32);
                    _ = RwStreamHelper.ReadFixedString(br, 32);
                    uint rasterFormat = br.ReadUInt32();
                    uint d3dFormat = br.ReadUInt32();
                    if (d3dFormat != TxdWriter.FourCcDxt1 && d3dFormat != TxdWriter.FourCcDxt3 && d3dFormat != TxdWriter.FourCcDxt5 &&
                        d3dFormat != TxdWriter.D3dFmtA8R8G8B8)
                        throw new InvalidDataException($"Expected DXT1, DXT3, DXT5 or A8R8G8B8 format in TXD, got 0x{d3dFormat:X8}.");

                    ushort width = br.ReadUInt16();
                    ushort height = br.ReadUInt16();
                    byte depth = br.ReadByte();
                    byte mipCount = br.ReadByte();
                    _ = br.ReadByte(); // rasterType
                    byte props = br.ReadByte();

                    byte[] rgba = null;
                    for (int m = 0; m < mipCount; m++)
                    {
                        uint len = br.ReadUInt32();
                        if (br.BaseStream.Position + len > next)
                            throw new InvalidDataException($"Texture '{name}' mip level {m} length {len} exceeds chunk boundary.");
                        int mw = Math.Max(1, width >> m), mh = Math.Max(1, height >> m);
                        long expected = d3dFormat == TxdWriter.D3dFmtA8R8G8B8 ? (long)mw * mh * 4
                            : (long)Math.Max(1, (mw + 3) / 4) * Math.Max(1, (mh + 3) / 4) * (d3dFormat == TxdWriter.FourCcDxt1 ? 8 : 16);
                        if (len != expected)
                            throw new InvalidDataException($"Texture '{name}' mip {m} is {len} bytes, expected {expected} for {mw}x{mh}.");
                        if (m == 0 && decodePixels)
                            rgba = DecodeMip(br.ReadBytes((int)len), width, height, d3dFormat);
                        else
                            br.BaseStream.Position += len;
                    }

                    info = new TxdTextureInfo
                    {
                        PlatformId = platformId,
                        Name = name,
                        D3dFormat = d3dFormat,
                        Width = width,
                        Height = height,
                        MipMapCount = mipCount,
                        RasterFormat = rasterFormat,
                        HasAlpha = (props & 0x01) != 0,
                        Depth = depth,
                        Rgba = rgba
                    };
                }
                br.BaseStream.Position = next;
            }
            return info ?? throw new InvalidDataException("TextureNative missing Struct chunk.");
        }

        private static byte[] DecodeMip(byte[] data, int w, int h, uint d3dFormat)
        {
            if (d3dFormat == TxdWriter.D3dFmtA8R8G8B8)
            {
                var outp = (byte[])data.Clone();
                for (int p = 0; p < outp.Length; p += 4) (outp[p], outp[p + 2]) = (outp[p + 2], outp[p]); // BGRA -> RGBA
                return outp;
            }
            var fmt = d3dFormat == TxdWriter.FourCcDxt1 ? BCnEncoder.Shared.CompressionFormat.Bc1
                : d3dFormat == TxdWriter.FourCcDxt3 ? BCnEncoder.Shared.CompressionFormat.Bc2 : BCnEncoder.Shared.CompressionFormat.Bc3;
            var px = new BCnEncoder.Decoder.BcDecoder().DecodeRaw(data, w, h, fmt);
            var bytes = new byte[px.Length * 4];
            for (int i = 0; i < px.Length; i++)
            {
                bytes[i * 4] = px[i].r; bytes[i * 4 + 1] = px[i].g; bytes[i * 4 + 2] = px[i].b; bytes[i * 4 + 3] = px[i].a;
            }
            return bytes;
        }
    }
}
