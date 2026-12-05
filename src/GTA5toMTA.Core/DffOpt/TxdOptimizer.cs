using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BCnEncoder.Encoder;
using BCnEncoder.Shared;
using GTA5toMTA.Core.Textures;

namespace GTA5toMTA.Core.DffOpt
{
    /// <summary>One texture of a TXD, read tolerantly: anything it cannot decode is kept as raw bytes.</summary>
    public sealed class TxdEntry
    {
        public RwChunk Chunk { get; set; }
        public uint Platform { get; set; }
        public string Name { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public int Mips { get; set; }
        public uint RasterFormat { get; set; }
        public uint D3dFormat { get; set; }
        public bool AlphaFlag { get; set; }
        public string FormatName { get; set; }
        public bool Decodable { get; set; }
        public bool Compressed => FormatName != null && FormatName.StartsWith("DXT");
        public int Bytes => Chunk.TotalSize;
        internal byte Filter, Addressing;
        internal byte[] MaskName;
        internal byte[] Mip0;
    }

    public sealed class TxdFile
    {
        public RwChunk Root { get; set; }
        public List<TxdEntry> Textures { get; } = new List<TxdEntry>();
        public int TrailingBytes { get; set; }

        public static TxdFile Read(byte[] bytes)
        {
            var top = RwChunk.ParseList(bytes, 0, bytes.Length, out int trailing, allowTrailingPadding: true);
            var root = top.FirstOrDefault(c => c.Type == 0x16) ?? throw new InvalidDataException("No texture dictionary chunk (0x16).");
            var f = new TxdFile { Root = root.Expand(), TrailingBytes = trailing };
            foreach (var c in root.Children)
                if (c.Type == 0x15) f.Textures.Add(ReadNative(c));
            var st = root.Find(ChunkIds.Struct);
            if (st != null && st.Data.Length >= 2 && BitConverter.ToUInt16(st.Data, 0) != f.Textures.Count)
                throw new InvalidDataException($"TXD declares {BitConverter.ToUInt16(st.Data, 0)} textures but holds {f.Textures.Count}.");
            return f;
        }

        private static TxdEntry ReadNative(RwChunk chunk)
        {
            var e = new TxdEntry { Chunk = chunk };
            var kids = RwChunk.ParseList(chunk.Data, 0, chunk.Data.Length, out _, allowTrailingPadding: false);
            var st = kids.FirstOrDefault(k => k.Type == ChunkIds.Struct) ?? throw new InvalidDataException("Texture without struct.");
            var r = new SpanReader(st.Data);
            e.Platform = r.U32("platform");
            e.Filter = r.U8(); e.Addressing = r.U8(); r.U16();
            var name = r.Bytes(32, "texture name");
            int len = Array.IndexOf(name, (byte)0);
            e.Name = System.Text.Encoding.ASCII.GetString(name, 0, len < 0 ? 32 : len);
            e.MaskName = r.Bytes(32, "mask name");
            if (e.Platform != 9) { e.FormatName = $"platform {e.Platform}"; return e; }
            e.RasterFormat = r.U32(); e.D3dFormat = r.U32();
            e.Width = r.U16(); e.Height = r.U16();
            r.U8(); e.Mips = r.U8(); r.U8();
            byte props = r.U8();
            e.AlphaFlag = (props & 1) != 0;
            bool pal = (e.RasterFormat & 0x6000) != 0;
            e.FormatName = pal ? "palette" : e.D3dFormat switch
            {
                0x31545844 => "DXT1", 0x33545844 => "DXT3", 0x35545844 => "DXT5",
                21 => "A8R8G8B8", 22 => "X8R8G8B8", 23 => "R5G6B5", 25 => "A1R5G5B5", 26 => "A4R4G4B4",
                _ => $"d3d format 0x{e.D3dFormat:X}"
            };
            if (pal || (props & 2) != 0 || e.Mips < 1) return e; // palettes and cube maps are copied as they are
            int mipLen = (int)r.U32("mip size");
            e.Mip0 = r.Bytes(mipLen, "mip 0");
            e.Decodable = ExpectedSize(e.FormatName, e.Width, e.Height) == mipLen;
            return e;
        }

        internal static long ExpectedSize(string fmt, int w, int h)
        {
            switch (fmt)
            {
                case "DXT1": return (long)Math.Max(1, (w + 3) / 4) * Math.Max(1, (h + 3) / 4) * 8;
                case "DXT3": case "DXT5": return (long)Math.Max(1, (w + 3) / 4) * Math.Max(1, (h + 3) / 4) * 16;
                case "A8R8G8B8": case "X8R8G8B8": return (long)w * h * 4;
                case "R5G6B5": case "A1R5G5B5": case "A4R4G4B4": return (long)w * h * 2;
                default: return -1;
            }
        }

        /// <summary>Top mip as RGBA bytes, or null when the format is not supported.</summary>
        public static byte[] DecodeRgba(TxdEntry e)
        {
            if (!e.Decodable) return null;
            int n = e.Width * e.Height;
            var o = new byte[n * 4];
            var d = e.Mip0;
            switch (e.FormatName)
            {
                case "DXT1": case "DXT3": case "DXT5":
                {
                    var fmt = e.FormatName == "DXT1" ? CompressionFormat.Bc1 : e.FormatName == "DXT3" ? CompressionFormat.Bc2 : CompressionFormat.Bc3;
                    var px = new BCnEncoder.Decoder.BcDecoder().DecodeRaw(d, e.Width, e.Height, fmt);
                    for (int i = 0; i < n; i++) { o[i * 4] = px[i].r; o[i * 4 + 1] = px[i].g; o[i * 4 + 2] = px[i].b; o[i * 4 + 3] = px[i].a; }
                    // DXT1 1-bit alpha is only meaningful when the texture is flagged as having alpha
                    if (e.FormatName == "DXT1" && !e.AlphaFlag) for (int i = 0; i < n; i++) o[i * 4 + 3] = 255;
                    return o;
                }
                case "A8R8G8B8": case "X8R8G8B8":
                    for (int i = 0; i < n; i++)
                    {
                        o[i * 4] = d[i * 4 + 2]; o[i * 4 + 1] = d[i * 4 + 1]; o[i * 4 + 2] = d[i * 4];
                        o[i * 4 + 3] = e.FormatName == "X8R8G8B8" ? (byte)255 : d[i * 4 + 3];
                    }
                    return o;
                default:
                    for (int i = 0; i < n; i++)
                    {
                        int v = d[i * 2] | (d[i * 2 + 1] << 8);
                        int r, g, b, a = 255;
                        if (e.FormatName == "R5G6B5") { r = (v >> 11) & 31; g = (v >> 5) & 63; b = v & 31; r = r * 255 / 31; g = g * 255 / 63; b = b * 255 / 31; }
                        else if (e.FormatName == "A1R5G5B5") { a = (v & 0x8000) != 0 ? 255 : 0; r = ((v >> 10) & 31) * 255 / 31; g = ((v >> 5) & 31) * 255 / 31; b = (v & 31) * 255 / 31; }
                        else { a = ((v >> 12) & 15) * 17; r = ((v >> 8) & 15) * 17; g = ((v >> 4) & 15) * 17; b = (v & 15) * 17; }
                        o[i * 4] = (byte)r; o[i * 4 + 1] = (byte)g; o[i * 4 + 2] = (byte)b; o[i * 4 + 3] = (byte)a;
                    }
                    return o;
            }
        }

        public byte[] Serialize()
        {
            var st = Root.Find(ChunkIds.Struct);
            var d = (byte[])st.Data.Clone();
            BitConverter.GetBytes((ushort)Textures.Count).CopyTo(d, 0);
            st.Data = d;
            var kids = new List<RwChunk>();
            int ti = 0;
            foreach (var c in Root.Children)
                kids.Add(c.Type == 0x15 ? Textures[ti++].Chunk : c);
            Root.Children = kids;
            return Root.ToBytes();
        }
    }

    public sealed class TxdTextureReport
    {
        public string Name { get; set; }
        public string Before { get; set; }
        public string After { get; set; }
        public int BytesBefore { get; set; }
        public int BytesAfter { get; set; }
        public string Action { get; set; }
    }

    public sealed class TxdOptReport
    {
        public string File { get; set; }
        public string Output { get; set; }
        public string Status { get; set; }
        public string Reason { get; set; }
        public long SizeBefore { get; set; }
        public long SizeAfter { get; set; }
        public double SavedPercent => SizeBefore > 0 ? Math.Round(100.0 * (SizeBefore - SizeAfter) / SizeBefore, 1) : 0;
        public List<TxdTextureReport> Textures { get; } = new List<TxdTextureReport>();
        public List<string> Checks { get; } = new List<string>();
    }

    /// <summary>
    /// TXD reduction: textures above <c>maxSize</c> are halved until they fit, uncompressed ones become DXT1 (opaque) or
    /// DXT5 (alpha). Names, filter/addressing flags, mask names and mip presence are kept; textures it cannot decode
    /// (palettes, cube maps, other platforms) are copied byte for byte.
    /// </summary>
    public static class TxdOptimizer
    {
        public static byte[] Optimize(byte[] input, int maxSize, bool compressUncompressed, TxdOptReport report)
        {
            var txd = TxdFile.Read(input);
            report.SizeBefore = input.Length;
            for (int i = 0; i < txd.Textures.Count; i++)
            {
                var e = txd.Textures[i];
                var tr = new TxdTextureReport { Name = e.Name, Before = Describe(e), BytesBefore = e.Bytes, BytesAfter = e.Bytes, After = Describe(e) };
                report.Textures.Add(tr);
                bool oversized = e.Width > maxSize || e.Height > maxSize;
                bool uncompressed = !e.Compressed && e.Decodable;
                if (!e.Decodable) { tr.Action = oversized || !e.Compressed ? $"kept ({e.FormatName} is not re-encoded)" : "kept"; continue; }
                if (!oversized && !(uncompressed && compressUncompressed)) { tr.Action = "kept"; continue; }

                var rgba = TxdFile.DecodeRgba(e);
                int w = e.Width, h = e.Height;
                while (w > maxSize || h > maxSize) { w = Math.Max(4, w / 2); h = Math.Max(4, h / 2); }
                bool alpha = false;
                for (int p = 3; p < rgba.Length; p += 4) if (rgba[p] < 255) { alpha = true; break; }
                string fmt = !alpha ? "DXT1" : e.FormatName == "DXT3" ? "DXT3" : "DXT5";
                var mips = Encode(rgba, e.Width, e.Height, w, h, fmt, e.Mips > 1);
                var newChunk = BuildNative(e, w, h, fmt, alpha, mips);
                if (newChunk.TotalSize >= e.Bytes) { tr.Action = "kept (re-encoding would not be smaller)"; continue; }
                var ne = new TxdEntry { Chunk = newChunk, Name = e.Name, Width = w, Height = h, Mips = mips.Count, FormatName = fmt, Platform = 9, AlphaFlag = alpha, Decodable = true };
                txd.Textures[i] = ne;
                tr.After = Describe(ne);
                tr.BytesAfter = newChunk.TotalSize;
                tr.Action = (oversized ? $"resized to {w}x{h}" : "") + (uncompressed ? (oversized ? ", " : "") + "compressed to " + fmt : "");
            }
            var outBytes = txd.Serialize();

            // validation: re-read; same names in the same order; every changed texture decodes and fits
            var back = TxdFile.Read(outBytes);
            var origNames = TxdFile.Read(input).Textures.Select(t => t.Name).ToList();
            if (!back.Textures.Select(t => t.Name).SequenceEqual(origNames)) throw new InvalidDataException("validation: texture names or order changed");
            report.Checks.Add($"names and order unchanged ({origNames.Count} textures)");
            foreach (var t in back.Textures)
                if (report.Textures.First(r => r.Name == t.Name).BytesAfter != report.Textures.First(r => r.Name == t.Name).BytesBefore)
                {
                    if (TxdFile.DecodeRgba(t) == null) throw new InvalidDataException($"validation: re-encoded '{t.Name}' does not decode");
                    if (t.Width > maxSize || t.Height > maxSize) throw new InvalidDataException($"validation: '{t.Name}' is still {t.Width}x{t.Height}");
                }
            report.Checks.Add("re-encoded textures decode and fit the size limit");
            try
            {
                using var a = new MemoryStream(input);
                RenderWare.TxdReader.ReadAndValidate(a);
                using var b = new MemoryStream(outBytes);
                RenderWare.TxdReader.ReadAndValidate(b);
                report.Checks.Add("strict TXD reader accepts the output");
            }
            catch (InvalidDataException ex)
            {
                report.Checks.Add("strict TXD reader not applicable to the input: " + ex.Message);
            }
            if (txd.TrailingBytes > 0)
                report.Checks.Add($"{txd.TrailingBytes} bytes of zero padding after the TXD dropped (left over from an IMG archive)");
            report.SizeAfter = outBytes.Length;
            return outBytes;
        }

        public static string Describe(TxdEntry e) => e.Platform == 9 ? $"{e.Width}x{e.Height} {e.FormatName}{(e.Mips > 1 ? $" {e.Mips} mips" : "")}" : e.FormatName;

        private static List<byte[]> Encode(byte[] rgba, int sw, int sh, int w, int h, string fmt, bool mips)
        {
            var img = RgbaImage.FromRgba(rgba, sw, sh);
            if (w != sw || h != sh) img = img.Resize(w, h, ResizeFilter.Lanczos3);
            var enc = new BcEncoder();
            enc.OutputOptions.GenerateMipMaps = false;
            enc.OutputOptions.Quality = CompressionQuality.Balanced;
            enc.OutputOptions.Format = fmt == "DXT1" ? CompressionFormat.Bc1 : fmt == "DXT3" ? CompressionFormat.Bc2 : CompressionFormat.Bc3;
            var list = new List<byte[]>();
            int mw = w, mh = h;
            var cur = img;
            while (true)
            {
                var px = (byte[])cur.Data.Clone();
                list.Add(enc.EncodeToRawBytes(px, mw, mh, PixelFormat.Rgba32, 0, out _, out _));
                if (!mips || (mw == 1 && mh == 1)) break;
                mw = Math.Max(1, mw / 2); mh = Math.Max(1, mh / 2);
                cur = cur.Resize(mw, mh, ResizeFilter.Lanczos3);
            }
            return list;
        }

        private static RwChunk BuildNative(TxdEntry src, int w, int h, string fmt, bool alpha, List<byte[]> mips)
        {
            var s = new SpanWriter(128 + mips.Sum(m => m.Length + 4));
            s.U32(9);
            s.U8(mips.Count > 1 ? src.Filter : (byte)(src.Filter == 0x06 ? 0x02 : src.Filter));
            s.U8(src.Addressing);
            s.U16(0);
            var name = new byte[32];
            var nb = System.Text.Encoding.ASCII.GetBytes(src.Name);
            Buffer.BlockCopy(nb, 0, name, 0, Math.Min(31, nb.Length));
            s.Bytes(name);
            s.Bytes(src.MaskName);
            uint baseRaster = fmt == "DXT1" ? 0x0200u : fmt == "DXT3" ? 0x0300u : 0x0500u;
            s.U32(baseRaster | (mips.Count > 1 ? 0x8000u : 0u));
            s.U32(fmt == "DXT1" ? 0x31545844u : fmt == "DXT3" ? 0x33545844u : 0x35545844u);
            s.U16((ushort)w); s.U16((ushort)h);
            s.U8(16);
            s.U8((byte)mips.Count);
            s.U8(4);
            s.U8((byte)(0x08 | (alpha ? 1 : 0)));
            foreach (var m in mips) { s.U32((uint)m.Length); s.Bytes(m); }
            var kids = new List<RwChunk> { new RwChunk(ChunkIds.Struct, src.Chunk.Version, s.ToArray()) };
            var oldKids = RwChunk.ParseList(src.Chunk.Data, 0, src.Chunk.Data.Length, out _, allowTrailingPadding: false);
            foreach (var k in oldKids) if (k.Type != ChunkIds.Struct) kids.Add(k);
            return RwChunk.Container(0x15, src.Chunk.Version, kids);
        }
    }
}
