using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using GTA5toMTA.Core.Textures;
using Xunit;

namespace GTA5toMTA.Tests
{
    /// <summary>RgbaImage replaces SixLabors.ImageSharp: resize and PNG output.</summary>
    public class RgbaImageTests
    {
        private static RgbaImage Checker(int w, int h, int cell)
        {
            var img = new RgbaImage(w, h);
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    byte v = ((x / cell + y / cell) & 1) == 0 ? (byte)255 : (byte)0;
                    img.SetPixel(x, y, v, (byte)(255 - v), 128, 255);
                }
            return img;
        }

        [Theory]
        [InlineData(ResizeFilter.Lanczos3, 64, 32, 16, 8)]
        [InlineData(ResizeFilter.Lanczos3, 64, 32, 96, 48)]
        [InlineData(ResizeFilter.Triangle, 50, 30, 17, 11)]
        public void Resize_KeepsAFlatColourExactly(ResizeFilter f, int w, int h, int nw, int nh)
        {
            var src = new RgbaImage(w, h, 200, 100, 50, 180);
            var dst = src.Resize(nw, nh, f);
            Assert.Equal(nw, dst.Width);
            Assert.Equal(nh, dst.Height);
            for (int i = 0; i < dst.Data.Length; i += 4)
                Assert.True(Math.Abs(dst.Data[i] - 200) <= 1 && Math.Abs(dst.Data[i + 1] - 100) <= 1 && Math.Abs(dst.Data[i + 2] - 50) <= 1 && Math.Abs(dst.Data[i + 3] - 180) <= 1,
                    $"pixel {i / 4}: {dst.Data[i]},{dst.Data[i + 1]},{dst.Data[i + 2]},{dst.Data[i + 3]}");
        }

        [Fact]
        public void Downscale_AveragesFineDetail_AndKeepsCoarseDetail()
        {
            // 1-pixel checker halved twice -> grey; 16-pixel checker halved -> still black and white blocks
            var fine = Checker(64, 64, 1).Resize(16, 16);
            Assert.All(Enumerable.Range(0, 256), p => Assert.InRange(fine.Data[p * 4], 110, 145));
            var coarse = Checker(64, 64, 16).Resize(32, 32);
            Assert.True(coarse.Data[(4 * 32 + 4) * 4] > 250 && coarse.Data[(4 * 32 + 12) * 4] < 5);
        }

        [Fact]
        public void Resize_TransparentPixelsDoNotBleedTheirColour()
        {
            // left half opaque white, right half fully transparent RED: the red must not tint the edge
            var img = new RgbaImage(32, 8);
            for (int y = 0; y < 8; y++)
                for (int x = 0; x < 32; x++)
                    img.SetPixel(x, y, x < 16 ? (byte)255 : (byte)255, x < 16 ? (byte)255 : (byte)0, x < 16 ? (byte)255 : (byte)0, x < 16 ? (byte)255 : (byte)0);
            var half = img.Resize(16, 4);
            for (int x = 0; x < 16; x++)
            {
                int i = (1 * 16 + x) * 4;
                if (half.Data[i + 3] < 32) continue;
                Assert.True(half.Data[i + 1] > 240 && half.Data[i + 2] > 240, $"x {x}: {half.Data[i]},{half.Data[i + 1]},{half.Data[i + 2]},{half.Data[i + 3]}");
            }
        }

        [Fact]
        public void Png_IsValid_AndHoldsTheExactPixels()
        {
            var img = Checker(13, 7, 2);
            img.SetPixel(3, 4, 1, 2, 3, 4);
            byte[] png = img.ToPngBytes();
            Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, png.Take(8).ToArray());

            int pos = 8;
            var idat = new MemoryStream();
            string last = null;
            while (pos < png.Length)
            {
                int len = (png[pos] << 24) | (png[pos + 1] << 16) | (png[pos + 2] << 8) | png[pos + 3];
                string type = System.Text.Encoding.ASCII.GetString(png, pos + 4, 4);
                uint crc = (uint)((png[pos + 8 + len] << 24) | (png[pos + 9 + len] << 16) | (png[pos + 10 + len] << 8) | png[pos + 11 + len]);
                uint expect = 0xFFFFFFFFu;
                for (int i = pos + 4; i < pos + 8 + len; i++)
                {
                    expect ^= png[i];
                    for (int k = 0; k < 8; k++) expect = (expect & 1) != 0 ? 0xEDB88320u ^ (expect >> 1) : expect >> 1;
                }
                Assert.Equal(expect ^ 0xFFFFFFFFu, crc);
                if (type == "IHDR")
                {
                    Assert.Equal(13, (png[pos + 8] << 24) | (png[pos + 9] << 16) | (png[pos + 10] << 8) | png[pos + 11]);
                    Assert.Equal(7, (png[pos + 12] << 24) | (png[pos + 13] << 16) | (png[pos + 14] << 8) | png[pos + 15]);
                    Assert.Equal(8, png[pos + 16]);  // bit depth
                    Assert.Equal(6, png[pos + 17]);  // RGBA
                }
                if (type == "IDAT") idat.Write(png, pos + 8, len);
                last = type;
                pos += 12 + len;
            }
            Assert.Equal("IEND", last);

            idat.Position = 0;
            using var z = new ZLibStream(idat, CompressionMode.Decompress);
            var raw = new MemoryStream();
            z.CopyTo(raw);
            var rows = raw.ToArray();
            Assert.Equal(7 * (1 + 13 * 4), rows.Length);
            for (int y = 0; y < 7; y++)
            {
                Assert.Equal(0, rows[y * 53]); // filter: none
                Assert.Equal(img.Data.Skip(y * 52).Take(52).ToArray(), rows.Skip(y * 53 + 1).Take(52).ToArray());
            }
        }

        [Fact]
        public void Resize_IsDeterministic()
        {
            var src = Checker(300, 200, 7);
            Assert.Equal(src.Resize(123, 77).Data, src.Resize(123, 77).Data);
        }
    }
}
