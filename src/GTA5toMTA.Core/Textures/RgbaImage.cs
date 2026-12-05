using System;
using System.IO;
using System.IO.Compression;
using System.Threading.Tasks;

namespace GTA5toMTA.Core.Textures
{
    public enum ResizeFilter
    {
        /// <summary>Lanczos, 3 lobes (textures, mipmaps).</summary>
        Lanczos3,
        /// <summary>Linear tent (quick previews).</summary>
        Triangle
    }

    /// <summary>
    /// 8-bit RGBA image (row-major, R,G,B,A per pixel) with the only operations the converter needs: separable
    /// resampling and PNG output. Replaces SixLabors.ImageSharp (Part 8: its 2.x line has unfixed advisories and 3.x
    /// needs a licence key to build). The resize follows ImageSharp 2.x defaults so output stays close: alpha is
    /// premultiplied while filtering, the kernel is widened by the downscale ratio, weights are normalised per pixel,
    /// edges are clamped, and values are rounded once at the end.
    /// </summary>
    public sealed class RgbaImage
    {
        public int Width { get; }
        public int Height { get; }
        public byte[] Data { get; }

        public RgbaImage(int width, int height)
        {
            if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width), $"image size {width}x{height}");
            Width = width;
            Height = height;
            Data = new byte[checked(width * height * 4)];
        }

        public RgbaImage(int width, int height, byte r, byte g, byte b, byte a = 255) : this(width, height)
        {
            for (int i = 0; i < Data.Length; i += 4) { Data[i] = r; Data[i + 1] = g; Data[i + 2] = b; Data[i + 3] = a; }
        }

        /// <summary>Wraps a copy of <paramref name="rgba"/> (at least width*height*4 bytes).</summary>
        public static RgbaImage FromRgba(byte[] rgba, int width, int height)
        {
            var img = new RgbaImage(width, height);
            if (rgba == null || rgba.Length < img.Data.Length) throw new ArgumentException($"need {img.Data.Length} bytes of RGBA, got {rgba?.Length ?? 0}");
            Buffer.BlockCopy(rgba, 0, img.Data, 0, img.Data.Length);
            return img;
        }

        /// <summary>Copy of BGRA pixels as RGBA.</summary>
        public static RgbaImage FromBgra(byte[] bgra, int width, int height)
        {
            var img = FromRgba(bgra, width, height);
            var d = img.Data;
            for (int i = 0; i < d.Length; i += 4) (d[i], d[i + 2]) = (d[i + 2], d[i]);
            return img;
        }

        public RgbaImage Clone() => FromRgba(Data, Width, Height);

        public void SetPixel(int x, int y, byte r, byte g, byte b, byte a = 255)
        {
            int i = (y * Width + x) * 4;
            Data[i] = r; Data[i + 1] = g; Data[i + 2] = b; Data[i + 3] = a;
        }

        // ------------------------------------------------------------------ resize

        private static double Sinc(double x)
        {
            if (Math.Abs(x) < 1e-9) return 1.0;
            x *= Math.PI;
            return Math.Sin(x) / x;
        }

        private static double Kernel(ResizeFilter f, double x)
        {
            x = Math.Abs(x);
            switch (f)
            {
                case ResizeFilter.Triangle: return x < 1 ? 1 - x : 0;
                default: return x < 3 ? Sinc(x) * Sinc(x / 3) : 0;
            }
        }

        private static double Radius(ResizeFilter f) => f == ResizeFilter.Triangle ? 1 : 3;

        /// <summary>For each destination index: first source index and normalised weights.</summary>
        private static (int Start, float[] Weights)[] BuildMap(int src, int dst, ResizeFilter f)
        {
            double ratio = (double)src / dst;
            double scale = Math.Max(1.0, ratio);
            double radius = Math.Ceiling(scale * Radius(f));
            var map = new (int, float[])[dst];
            for (int i = 0; i < dst; i++)
            {
                double center = (i + 0.5) * ratio - 0.5;
                int left = Math.Max(0, (int)Math.Ceiling(center - radius));
                int right = Math.Min(src - 1, (int)Math.Floor(center + radius));
                if (right < left) { left = right = Math.Clamp((int)Math.Round(center), 0, src - 1); }
                var w = new double[right - left + 1];
                double sum = 0;
                for (int j = left; j <= right; j++) { w[j - left] = Kernel(f, (j - center) / scale); sum += w[j - left]; }
                var wf = new float[w.Length];
                if (Math.Abs(sum) < 1e-12)
                {
                    // degenerate (tiny kernel between samples): nearest source pixel
                    int n = Math.Clamp((int)Math.Round(center), left, right);
                    wf[n - left] = 1f;
                }
                else
                    for (int k = 0; k < w.Length; k++) wf[k] = (float)(w[k] / sum);
                map[i] = (left, wf);
            }
            return map;
        }

        /// <summary>New image resampled to <paramref name="width"/> x <paramref name="height"/>.</summary>
        public RgbaImage Resize(int width, int height, ResizeFilter filter = ResizeFilter.Lanczos3)
        {
            if (width == Width && height == Height) return Clone();
            var mapX = BuildMap(Width, width, filter);
            var mapY = BuildMap(Height, height, filter);

            // premultiplied float source
            int sw = Width, sh = Height;
            var src = new float[sw * sh * 4];
            for (int p = 0, n = sw * sh; p < n; p++)
            {
                int i = p * 4;
                float a = Data[i + 3] / 255f;
                src[i] = Data[i] / 255f * a;
                src[i + 1] = Data[i + 1] / 255f * a;
                src[i + 2] = Data[i + 2] / 255f * a;
                src[i + 3] = a;
            }

            // horizontal pass: sh rows x width
            var tmp = new float[width * sh * 4];
            Parallel.For(0, sh, y =>
            {
                int rowS = y * sw * 4, rowT = y * width * 4;
                for (int x = 0; x < width; x++)
                {
                    var (start, w) = mapX[x];
                    float r = 0, g = 0, b = 0, a = 0;
                    for (int k = 0; k < w.Length; k++)
                    {
                        int s = rowS + (start + k) * 4; float wk = w[k];
                        r += src[s] * wk; g += src[s + 1] * wk; b += src[s + 2] * wk; a += src[s + 3] * wk;
                    }
                    int t = rowT + x * 4;
                    tmp[t] = r; tmp[t + 1] = g; tmp[t + 2] = b; tmp[t + 3] = a;
                }
            });

            // vertical pass, un-premultiply, round once
            var dst = new RgbaImage(width, height);
            var d = dst.Data;
            Parallel.For(0, height, y =>
            {
                var (start, w) = mapY[y];
                for (int x = 0; x < width; x++)
                {
                    float r = 0, g = 0, b = 0, a = 0;
                    for (int k = 0; k < w.Length; k++)
                    {
                        int s = ((start + k) * width + x) * 4; float wk = w[k];
                        r += tmp[s] * wk; g += tmp[s + 1] * wk; b += tmp[s + 2] * wk; a += tmp[s + 3] * wk;
                    }
                    // As ImageSharp 2.x: divide by the filtered alpha before clamping it, also when Lanczos ringing
                    // pushed it above 1 or below 0 (matching this keeps opaque textures identical to the old output).
                    // Where the filtered alpha is ~0 the colour is float noise in both implementations; such pixels
                    // are written with alpha 0.
                    if (a != 0f) { r /= a; g /= a; b /= a; } else { r = g = b = 0f; }
                    int o = (y * width + x) * 4;
                    d[o] = ToByte(r); d[o + 1] = ToByte(g); d[o + 2] = ToByte(b); d[o + 3] = ToByte(a);
                }
            });
            return dst;
        }

        private static byte ToByte(float v) => (byte)Math.Clamp((int)MathF.Round(v * 255f, MidpointRounding.AwayFromZero), 0, 255);

        // ------------------------------------------------------------------ PNG

        private static readonly uint[] CrcTable = BuildCrcTable();

        private static uint[] BuildCrcTable()
        {
            var t = new uint[256];
            for (uint n = 0; n < 256; n++)
            {
                uint c = n;
                for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
                t[n] = c;
            }
            return t;
        }

        internal static uint Crc32(byte[] data, int offset, int count, uint crc = 0xFFFFFFFFu)
        {
            for (int i = offset; i < offset + count; i++) crc = CrcTable[(crc ^ data[i]) & 0xFF] ^ (crc >> 8);
            return crc;
        }

        private static void WriteChunk(Stream s, string type, byte[] payload)
        {
            var len = new byte[4];
            WriteU32(len, 0, (uint)payload.Length);
            s.Write(len, 0, 4);
            var typed = new byte[4 + payload.Length];
            for (int i = 0; i < 4; i++) typed[i] = (byte)type[i];
            Buffer.BlockCopy(payload, 0, typed, 4, payload.Length);
            s.Write(typed, 0, typed.Length);
            var crc = new byte[4];
            WriteU32(crc, 0, Crc32(typed, 0, typed.Length) ^ 0xFFFFFFFFu);
            s.Write(crc, 0, 4);
        }

        private static void WriteU32(byte[] b, int o, uint v)
        {
            b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v;
        }

        /// <summary>Writes an 8-bit RGBA PNG (colour type 6, no interlace, filter 0 on every row).</summary>
        public void SavePng(Stream stream)
        {
            stream.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, 0, 8);
            var ihdr = new byte[13];
            WriteU32(ihdr, 0, (uint)Width);
            WriteU32(ihdr, 4, (uint)Height);
            ihdr[8] = 8; ihdr[9] = 6; ihdr[10] = 0; ihdr[11] = 0; ihdr[12] = 0;
            WriteChunk(stream, "IHDR", ihdr);

            using (var raw = new MemoryStream())
            {
                using (var z = new ZLibStream(raw, CompressionLevel.Optimal, leaveOpen: true))
                {
                    int stride = Width * 4;
                    for (int y = 0; y < Height; y++)
                    {
                        z.WriteByte(0);
                        z.Write(Data, y * stride, stride);
                    }
                }
                WriteChunk(stream, "IDAT", raw.ToArray());
            }
            WriteChunk(stream, "IEND", Array.Empty<byte>());
        }

        public void SavePng(string path)
        {
            using var fs = File.Create(path);
            SavePng(fs);
        }

        public byte[] ToPngBytes()
        {
            using var ms = new MemoryStream();
            SavePng(ms);
            return ms.ToArray();
        }
    }
}
