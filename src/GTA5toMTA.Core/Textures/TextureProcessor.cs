using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using BCnEncoder.Decoder;
using BCnEncoder.Encoder;
using BCnEncoder.Shared;
using BCnEncoder.Shared.ImageFiles;
using CodeWalker.GameFiles;
using CodeWalker.Utils;
using GTA5toMTA.Core.Config;
using GTA5toMTA.Core.Mesh;

namespace GTA5toMTA.Core.Textures
{
    public static class TextureProcessor
    {
        public static ConvertedTexture ConvertCodeWalkerTexture(
            Texture cwTexture,
            TextureNameMapper nameMapper,
            ConversionConfig config,
            List<string> warnings = null,
            TextureAlphaMode alphaMode = TextureAlphaMode.Keep,
            string outputOriginalName = null)
        {
            if (cwTexture == null) throw new ArgumentNullException(nameof(cwTexture));
            if (nameMapper == null) throw new ArgumentNullException(nameof(nameMapper));
            if (config == null) throw new ArgumentNullException(nameof(config));

            // outputOriginalName: write the texture under another name (an opaque copy of a texture that alpha
            // materials also use).
            string origName = outputOriginalName ?? cwTexture.Name ?? "texture";
            string normalizedName = nameMapper.RegisterOrGet(origName, out bool renamed);
            if (renamed)
            {
                warnings?.Add($"Texture '{origName}' renamed to '{normalizedName}' (lowercase/<=31/unique rule).");
            }

            if (cwTexture.Format == TextureFormat.D3DFMT_ATI1)
                warnings?.Add($"Texture '{origName}' is single-channel BC4 (ATI1): written as greyscale (grey = the stored channel).");
            else if (cwTexture.Format == TextureFormat.D3DFMT_ATI2)
                warnings?.Add($"Texture '{origName}' is two-channel BC5 (ATI2), normally a normal map: written as greyscale from its first channel. Check that this material picked the right diffuse texture.");
            var baseImage = DecodeToRgba(cwTexture);
            return EncodeFromImage(baseImage, origName, normalizedName, config, warnings, alphaMode);
        }

        /// <summary>
        /// A GTA V dirt decal texture is an opacity mask (tyre marks, stains), not a picture: SA would draw it as an
        /// opaque grey sheet. Writes it as <paramref name="colour"/> with the mask as alpha. The mask is the
        /// <paramref name="mask"/>-weighted sum of R, G, B, A; with a zero mask it is the alpha when the texture has
        /// alpha, else the grey level.
        /// </summary>
        public static ConvertedTexture ConvertDecalMask(
            Texture cwTexture,
            TextureNameMapper nameMapper,
            ConversionConfig config,
            System.Numerics.Vector4 mask,
            RgbaColor colour,
            List<string> warnings = null,
            string outputName = null)
        {
            if (cwTexture == null) throw new ArgumentNullException(nameof(cwTexture));
            string origName = outputName ?? cwTexture.Name ?? "texture";
            string normalizedName = nameMapper.RegisterOrGet(origName, out bool renamed);
            if (renamed) warnings?.Add($"Texture '{origName}' renamed to '{normalizedName}' (lowercase/<=31/unique rule).");
            var img = DecodeToRgba(cwTexture);
            MaskToAlpha(img, mask, colour);
            return EncodeFromImage(img, origName, normalizedName, config, warnings, TextureAlphaMode.Keep);
        }

        /// <summary>In place: alpha = mask value, RGB = colour (see <see cref="ConvertDecalMask"/>).</summary>
        public static void MaskToAlpha(RgbaImage img, System.Numerics.Vector4 mask, RgbaColor colour)
        {
            var d = img.Data;
            bool useMask = mask != System.Numerics.Vector4.Zero;
            bool srcAlpha = DetectAlpha(img);
            for (int i = 0; i < d.Length; i += 4)
            {
                float a;
                if (useMask) a = d[i] * mask.X + d[i + 1] * mask.Y + d[i + 2] * mask.Z + d[i + 3] * mask.W;
                else if (srcAlpha) a = d[i + 3];
                else a = 0.299f * d[i] + 0.587f * d[i + 1] + 0.114f * d[i + 2];
                d[i] = colour.R; d[i + 1] = colour.G; d[i + 2] = colour.B;
                d[i + 3] = (byte)Math.Clamp((int)MathF.Round(a), 0, 255);
            }
        }

        public static byte[] DecodeToPngBytes(Texture cwTexture, int maxDim = 256)
        {
            if (cwTexture == null) throw new ArgumentNullException(nameof(cwTexture));
            var img = DecodeToRgba(cwTexture);
            if (maxDim > 0 && (img.Width > maxDim || img.Height > maxDim))
            {
                float scale = Math.Min((float)maxDim / img.Width, (float)maxDim / img.Height);
                int w = Math.Max(4, (int)Math.Round(img.Width * scale));
                int h = Math.Max(4, (int)Math.Round(img.Height * scale));
                img = img.Resize(w, h, ResizeFilter.Triangle);
            }
            return img.ToPngBytes();
        }

        public static void GetVehicleFallbackRgba(string textureName, out byte r, out byte g, out byte b, out byte a)
        {
            string s = (textureName ?? string.Empty).ToLowerInvariant();
            // neutral grey by default: a near-white stand-in made rims and trims look blown out in game
            r = MissingTextures.StandInGrey; g = MissingTextures.StandInGrey; b = MissingTextures.StandInGrey; a = 255;
            if (s.Contains("glass") || s.Contains("window"))
            {
                // Opaque tint: glass transparency comes from the material alpha (Glass role), not the texture,
                // so material alpha x texture alpha no longer double-darkens the window.
                r = 62; g = 72; b = 82; a = 255;
            }
            else if (s.Contains("plate"))
            {
                r = 228; g = 228; b = 220; a = 255;
            }
            else if (s.Contains("tyre") || s.Contains("tire") || s.Contains("rubber"))
            {
                r = 28; g = 28; b = 30; a = 255;
            }
            else if (s.Contains("black") || s.Contains("carbon") || s.Contains("dark"))
            {
                r = 20; g = 20; b = 22; a = 255;
            }
            else if (s.Contains("alloy") || s.Contains("silver") || s.Contains("chrome") || s.Contains("metal"))
            {
                r = 195; g = 200; b = 208; a = 255;
            }
            else if (s.Contains("grey") || s.Contains("gray"))
            {
                r = 135; g = 138; b = 142; a = 255;
            }
            // no red/magenta stand-ins: in game they read as a colour bug
        }

        public static byte[] SolidColorToPngBytes(byte r, byte g, byte b, byte a, int dim = 16)
        {
            return new RgbaImage(dim, dim, r, g, b, a).ToPngBytes();
        }

        public static byte[] RgbaToPngBytes(byte[] rgbaBytes, int width, int height, int maxDim = 0)
        {
            var img = RgbaImage.FromRgba(rgbaBytes, width, height);
            if (maxDim > 0 && (img.Width > maxDim || img.Height > maxDim))
            {
                float scale = Math.Min((float)maxDim / img.Width, (float)maxDim / img.Height);
                int w = Math.Max(4, (int)Math.Round(img.Width * scale));
                int h = Math.Max(4, (int)Math.Round(img.Height * scale));
                img = img.Resize(w, h, ResizeFilter.Triangle);
            }
            return img.ToPngBytes();
        }

        public static ConvertedTexture EncodeFromRgba(
            byte[] rgbaBytes,
            int width,
            int height,
            string originalName,
            TextureNameMapper nameMapper,
            ConversionConfig config,
            List<string> warnings = null,
            TextureAlphaMode alphaMode = TextureAlphaMode.Keep)
        {
            string normalizedName = nameMapper.RegisterOrGet(originalName, out bool renamed);
            if (renamed)
            {
                warnings?.Add($"Texture '{originalName}' renamed to '{normalizedName}' (lowercase/<=31/unique rule).");
            }

            var img = RgbaImage.FromRgba(rgbaBytes, width, height);
            return EncodeFromImage(img, originalName, normalizedName, config, warnings, alphaMode);
        }

        public static RgbaImage DecodeRawFileToRgba(byte[] rawBytes, string nameHint = null)
        {
            if (rawBytes == null || rawBytes.Length < 8)
                throw new InvalidDataException($"Texture '{nameHint}' has empty/invalid data.");

            // 1. DDS ("DDS ")
            if (rawBytes[0] == (byte)'D' && rawBytes[1] == (byte)'D' && rawBytes[2] == (byte)'S' && rawBytes[3] == (byte)' ')
            {
                if (rawBytes.Length >= 128 && BitConverter.ToUInt32(rawBytes, 84) == 0)
                {
                    if (TryDecodeUncompressedDdsToRgba(rawBytes, out var uncompImg))
                        return uncompImg;
                }
                using var ms = new MemoryStream(rawBytes);
                var dds = DdsFile.Load(ms);
                var decoder = new BcDecoder();
                ColorRgba32[] pixels = decoder.Decode(dds);
                byte[] rgba = MemoryMarshal.AsBytes(pixels.AsSpan()).ToArray();
                int w = (int)dds.header.dwWidth;
                int h = (int)dds.header.dwHeight;
                return RgbaImage.FromRgba(rgba, w, h);
            }

            // 2. PNG
            if (rawBytes[0] == 0x89 && rawBytes[1] == 0x50 && rawBytes[2] == 0x4E && rawBytes[3] == 0x47)
                return DecodePngToRgba(rawBytes, nameHint);

            // 3. BMP ("BM")
            if (rawBytes[0] == (byte)'B' && rawBytes[1] == (byte)'M' && rawBytes.Length >= 54)
                return DecodeBmpToRgba(rawBytes, nameHint);

            // 4. Uncompressed / RLE TGA (check extension or header signature)
            if (rawBytes.Length >= 18 &&
                (rawBytes[2] == 2 || rawBytes[2] == 3 || rawBytes[2] == 10 || rawBytes[2] == 11) &&
                (string.IsNullOrEmpty(nameHint) || nameHint.EndsWith(".tga", StringComparison.OrdinalIgnoreCase)))
            {
                return DecodeTgaToRgba(rawBytes, nameHint);
            }

            throw new NotSupportedException($"Unsupported raw texture format for '{nameHint ?? "texture"}'. Supported: DDS, PNG, BMP, TGA.");
        }

        private static bool TryDecodeUncompressedDdsToRgba(byte[] data, out RgbaImage image)
        {
            image = null;
            if (data.Length < 128) return false;
            int h = BitConverter.ToInt32(data, 12);
            int w = BitConverter.ToInt32(data, 16);
            int pfFlags = BitConverter.ToInt32(data, 80);
            int bpp = BitConverter.ToInt32(data, 88);
            uint rMask = BitConverter.ToUInt32(data, 92);
            uint gMask = BitConverter.ToUInt32(data, 96);
            uint bMask = BitConverter.ToUInt32(data, 100);
            uint aMask = BitConverter.ToUInt32(data, 104);
            if (w <= 0 || h <= 0 || (bpp != 8 && bpp != 16 && bpp != 24 && bpp != 32)) return false;

            int bytesPerPx = bpp / 8;
            int off = 128;
            if (off + (long)w * h * bytesPerPx > data.Length) return false;

            bool isLum = (pfFlags & 0x20000) != 0; // DDPF_LUMINANCE
            bool hasAlpha = (pfFlags & 0x1) != 0 && aMask != 0;
            byte[] rgba = new byte[w * h * 4];

            static byte ExtractMasked(uint val, uint mask)
            {
                if (mask == 0) return 0;
                int shift = 0;
                uint m = mask;
                while ((m & 1) == 0) { m >>= 1; shift++; }
                uint v = (val & mask) >> shift;
                if (m >= 255) return (byte)Math.Min(255, v);
                return (byte)Math.Round(v * 255.0 / m);
            }

            for (int p = 0; p < w * h; p++)
            {
                int src = off + p * bytesPerPx;
                uint px = 0;
                for (int k = 0; k < bytesPerPx; k++)
                    px |= ((uint)data[src + k]) << (k * 8);

                byte r, g, b, a;
                if (isLum)
                {
                    byte lum = rMask != 0 ? ExtractMasked(px, rMask) : (byte)(px & 0xFF);
                    r = lum; g = lum; b = lum;
                    a = hasAlpha ? ExtractMasked(px, aMask) : (byte)255;
                }
                else
                {
                    r = ExtractMasked(px, rMask);
                    g = ExtractMasked(px, gMask);
                    b = ExtractMasked(px, bMask);
                    a = hasAlpha ? ExtractMasked(px, aMask) : (byte)255;
                }

                int dst = p * 4;
                rgba[dst] = r; rgba[dst + 1] = g; rgba[dst + 2] = b; rgba[dst + 3] = a;
            }

            image = RgbaImage.FromRgba(rgba, w, h);
            return true;
        }

        private static RgbaImage DecodePngToRgba(byte[] data, string nameHint)
        {
            int pos = 8;
            int width = 0, height = 0;
            byte bitDepth = 0, colorType = 0, interlace = 0;
            byte[] palette = null;
            byte[] trns = null;
            using var idat = new MemoryStream();

            while (pos + 12 <= data.Length)
            {
                uint len = (uint)((data[pos] << 24) | (data[pos + 1] << 16) | (data[pos + 2] << 8) | data[pos + 3]);
                string type = System.Text.Encoding.ASCII.GetString(data, pos + 4, 4);
                int payload = pos + 8;
                if (payload + len + 4 > data.Length) break;

                if (type == "IHDR" && len >= 13)
                {
                    width = (data[payload] << 24) | (data[payload + 1] << 16) | (data[payload + 2] << 8) | data[payload + 3];
                    height = (data[payload + 4] << 24) | (data[payload + 5] << 16) | (data[payload + 6] << 8) | data[payload + 7];
                    bitDepth = data[payload + 8];
                    colorType = data[payload + 9];
                    interlace = data[payload + 12];
                }
                else if (type == "PLTE")
                {
                    palette = new byte[len];
                    Buffer.BlockCopy(data, payload, palette, 0, (int)len);
                }
                else if (type == "tRNS")
                {
                    trns = new byte[len];
                    Buffer.BlockCopy(data, payload, trns, 0, (int)len);
                }
                else if (type == "IDAT")
                {
                    idat.Write(data, payload, (int)len);
                }
                else if (type == "IEND") break;

                pos = payload + (int)len + 4;
            }

            if (width <= 0 || height <= 0 || bitDepth != 8 || interlace != 0)
                throw new NotSupportedException($"Unsupported PNG parameters for '{nameHint}' ({width}x{height}, depth={bitDepth}, interlace={interlace}).");

            int channels = colorType switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, 6 => 4, _ => 0 };
            if (channels == 0)
                throw new NotSupportedException($"Unsupported PNG colorType {colorType} for '{nameHint}'.");

            idat.Position = 2; // skip zlib 2-byte header or use ZLibStream directly from 0
            idat.Position = 0;
            using var z = new System.IO.Compression.ZLibStream(idat, System.IO.Compression.CompressionMode.Decompress);
            int stride = width * channels;
            byte[] raw = new byte[(stride + 1) * height];
            int totalRead = 0;
            while (totalRead < raw.Length)
            {
                int r = z.Read(raw, totalRead, raw.Length - totalRead);
                if (r <= 0) break;
                totalRead += r;
            }

            byte[] prevRow = new byte[stride];
            byte[] curRow = new byte[stride];
            var outRgba = new byte[width * height * 4];

            static byte Paeth(byte a, byte b, byte c)
            {
                int p = a + b - c;
                int pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
                return (pa <= pb && pa <= pc) ? a : (pb <= pc ? b : c);
            }

            for (int y = 0; y < height; y++)
            {
                int rowStart = y * (stride + 1);
                byte filter = raw[rowStart];
                for (int x = 0; x < stride; x++)
                {
                    byte val = raw[rowStart + 1 + x];
                    byte left = x >= channels ? curRow[x - channels] : (byte)0;
                    byte up = prevRow[x];
                    byte upLeft = x >= channels ? prevRow[x - channels] : (byte)0;
                    curRow[x] = filter switch
                    {
                        1 => (byte)(val + left),
                        2 => (byte)(val + up),
                        3 => (byte)(val + ((left + up) >> 1)),
                        4 => (byte)(val + Paeth(left, up, upLeft)),
                        _ => val
                    };
                }
                Buffer.BlockCopy(curRow, 0, prevRow, 0, stride);

                for (int x = 0; x < width; x++)
                {
                    int oi = (y * width + x) * 4;
                    switch (colorType)
                    {
                        case 0:
                            byte g = curRow[x];
                            outRgba[oi] = g; outRgba[oi + 1] = g; outRgba[oi + 2] = g; outRgba[oi + 3] = 255;
                            break;
                        case 2:
                            outRgba[oi] = curRow[x * 3]; outRgba[oi + 1] = curRow[x * 3 + 1]; outRgba[oi + 2] = curRow[x * 3 + 2]; outRgba[oi + 3] = 255;
                            break;
                        case 3:
                            int idx = curRow[x];
                            if (palette != null && idx * 3 + 2 < palette.Length)
                            {
                                outRgba[oi] = palette[idx * 3]; outRgba[oi + 1] = palette[idx * 3 + 1]; outRgba[oi + 2] = palette[idx * 3 + 2];
                                outRgba[oi + 3] = (trns != null && idx < trns.Length) ? trns[idx] : (byte)255;
                            }
                            else outRgba[oi + 3] = 255;
                            break;
                        case 4:
                            byte ga = curRow[x * 2];
                            outRgba[oi] = ga; outRgba[oi + 1] = ga; outRgba[oi + 2] = ga; outRgba[oi + 3] = curRow[x * 2 + 1];
                            break;
                        case 6:
                            outRgba[oi] = curRow[x * 4]; outRgba[oi + 1] = curRow[x * 4 + 1]; outRgba[oi + 2] = curRow[x * 4 + 2]; outRgba[oi + 3] = curRow[x * 4 + 3];
                            break;
                    }
                }
            }
            return RgbaImage.FromRgba(outRgba, width, height);
        }

        private static RgbaImage DecodeBmpToRgba(byte[] data, string nameHint)
        {
            int pixelOffset = BitConverter.ToInt32(data, 10);
            int width = BitConverter.ToInt32(data, 18);
            int rawHeight = BitConverter.ToInt32(data, 22);
            bool topDown = rawHeight < 0;
            int height = Math.Abs(rawHeight);
            short bpp = BitConverter.ToInt16(data, 28);
            if (width <= 0 || height <= 0 || (bpp != 24 && bpp != 32))
                throw new NotSupportedException($"Unsupported BMP {bpp}bpp for '{nameHint}'.");

            int bytesPerPx = bpp / 8;
            int rowSize = ((width * bytesPerPx + 3) / 4) * 4;
            var outRgba = new byte[width * height * 4];
            for (int y = 0; y < height; y++)
            {
                int srcY = topDown ? y : (height - 1 - y);
                int srcRow = pixelOffset + srcY * rowSize;
                if (srcRow + width * bytesPerPx > data.Length) break;
                for (int x = 0; x < width; x++)
                {
                    int si = srcRow + x * bytesPerPx;
                    int di = (y * width + x) * 4;
                    outRgba[di] = data[si + 2];
                    outRgba[di + 1] = data[si + 1];
                    outRgba[di + 2] = data[si];
                    outRgba[di + 3] = bytesPerPx == 4 ? data[si + 3] : (byte)255;
                }
            }
            return RgbaImage.FromRgba(outRgba, width, height);
        }

        private static RgbaImage DecodeTgaToRgba(byte[] data, string nameHint)
        {
            int idLen = data[0];
            int imgType = data[2];
            int width = data[12] | (data[13] << 8);
            int height = data[14] | (data[15] << 8);
            int bpp = data[16];
            bool topOrigin = (data[17] & 0x20) != 0;
            if (width <= 0 || height <= 0 || (bpp != 8 && bpp != 24 && bpp != 32))
                throw new NotSupportedException($"Unsupported TGA ({bpp}bpp, type={imgType}) for '{nameHint}'.");

            int pos = 18 + idLen;
            int bytesPerPx = bpp / 8;
            int pixelCount = width * height;
            var pixels = new byte[pixelCount * 4];
            int written = 0;

            void WritePx(int offset)
            {
                int di = written * 4;
                if (bytesPerPx == 1) { pixels[di] = pixels[di + 1] = pixels[di + 2] = data[offset]; pixels[di + 3] = 255; }
                else if (bytesPerPx == 3) { pixels[di] = data[offset + 2]; pixels[di + 1] = data[offset + 1]; pixels[di + 2] = data[offset]; pixels[di + 3] = 255; }
                else { pixels[di] = data[offset + 2]; pixels[di + 1] = data[offset + 1]; pixels[di + 2] = data[offset]; pixels[di + 3] = data[offset + 3]; }
                written++;
            }

            if (imgType == 10 || imgType == 11)
            {
                while (written < pixelCount && pos < data.Length)
                {
                    byte hdr = data[pos++];
                    int count = (hdr & 0x7F) + 1;
                    if ((hdr & 0x80) != 0)
                    {
                        for (int k = 0; k < count && written < pixelCount; k++) WritePx(pos);
                        pos += bytesPerPx;
                    }
                    else
                    {
                        for (int k = 0; k < count && written < pixelCount && pos + bytesPerPx <= data.Length; k++)
                        {
                            WritePx(pos);
                            pos += bytesPerPx;
                        }
                    }
                }
            }
            else
            {
                while (written < pixelCount && pos + bytesPerPx <= data.Length)
                {
                    WritePx(pos);
                    pos += bytesPerPx;
                }
            }

            if (topOrigin) return RgbaImage.FromRgba(pixels, width, height);
            var flipped = new byte[pixels.Length];
            int rowBytes = width * 4;
            for (int y = 0; y < height; y++)
                Buffer.BlockCopy(pixels, (height - 1 - y) * rowBytes, flipped, y * rowBytes, rowBytes);
            return RgbaImage.FromRgba(flipped, width, height);
        }

        public static ConvertedTexture EncodeFromImage(
            RgbaImage image,
            string originalName,
            string normalizedName,
            ConversionConfig config,
            List<string> warnings,
            TextureAlphaMode alphaMode)
        {
            // Downscale if exceeding MaxTextureSize, and ensure dimensions are >= 4 and multiples of 4 for DXT
            int targetW = image.Width;
            int targetH = image.Height;
            int maxDim = Math.Max(16, config.MaxTextureSize);

            if (targetW > maxDim || targetH > maxDim)
            {
                float scale = Math.Min((float)maxDim / targetW, (float)maxDim / targetH);
                targetW = Math.Max(4, (int)Math.Round(targetW * scale));
                targetH = Math.Max(4, (int)Math.Round(targetH * scale));
                warnings?.Add($"Downscaled texture '{normalizedName}' from {image.Width}x{image.Height} to {targetW}x{targetH}.");
            }

            if (config.ForcePowerOfTwo)
            {
                int potW = Math.Min(maxDim, NearestPowerOfTwo(targetW));
                int potH = Math.Min(maxDim, NearestPowerOfTwo(targetH));
                if (potW != targetW || potH != targetH)
                {
                    warnings?.Add($"Adjusted texture '{normalizedName}' to power-of-two {potW}x{potH} (from {targetW}x{targetH}).");
                    targetW = potW;
                    targetH = potH;
                }
            }

            targetW = AlignDxtDimension(targetW);
            targetH = AlignDxtDimension(targetH);

            bool sourceAlpha = DetectAlpha(image);
            var working = image.Clone();
            if (sourceAlpha && alphaMode != TextureAlphaMode.Keep)
            {
                // Flatten BEFORE Resize so RgbaImage.Resize's alpha premultiplication never turns alpha=0 pixels pure black (0,0,0)
                FlattenAlpha(working, alphaMode == TextureAlphaMode.CompositeOverWhite);
                warnings?.Add(alphaMode == TextureAlphaMode.CompositeOverWhite
                    ? $"Texture '{normalizedName}': alpha composited over white (opaque paint material: low alpha = paint colour)."
                    : $"Texture '{normalizedName}': alpha removed (only opaque materials use it; alpha would make SA blend them).");
            }
            if (working.Width != targetW || working.Height != targetH)
                working = working.Resize(targetW, targetH, ResizeFilter.Lanczos3);

            bool hasAlpha = sourceAlpha && alphaMode == TextureAlphaMode.Keep;
            var alphaFormat = config.AlphaTextureFormat;
            var format = !hasAlpha ? TxdCompressionFormat.Dxt1
                : alphaFormat == AlphaTextureFormat.Rgba8888 ? TxdCompressionFormat.Rgba8888
                : alphaFormat == AlphaTextureFormat.Dxt3 ? TxdCompressionFormat.Dxt3 : TxdCompressionFormat.Dxt5;
            var bcFormat = !hasAlpha ? CompressionFormat.Bc1 : (format == TxdCompressionFormat.Dxt3 ? CompressionFormat.Bc2 : CompressionFormat.Bc3);
            var quality = config.TextureQuality == TextureQualityMode.Fast
                ? CompressionQuality.Fast
                : config.TextureQuality == TextureQualityMode.Best
                    ? CompressionQuality.BestQuality
                    : CompressionQuality.Balanced;

            var encoder = new BcEncoder
            {
                OutputOptions =
                {
                    GenerateMipMaps = false,
                    Format = bcFormat,
                    Quality = quality
                }
            };

            var mips = new List<byte[]>();
            int mipW = working.Width;
            int mipH = working.Height;

            var mipImg = working;
            while (true)
            {
                byte[] rgba = ExtractRgbaBytes(mipImg);
                if (format == TxdCompressionFormat.Rgba8888)
                {
                    for (int p = 0; p < rgba.Length; p += 4) (rgba[p], rgba[p + 2]) = (rgba[p + 2], rgba[p]); // RGBA -> BGRA
                    mips.Add(rgba);
                }
                else
                {
                    mips.Add(encoder.EncodeToRawBytes(rgba, mipW, mipH, PixelFormat.Rgba32, 0, out _, out _));
                }

                if (!config.GenerateMipmaps || (mipW == 1 && mipH == 1))
                    break;

                int nextW = Math.Max(1, mipW >> 1);
                int nextH = Math.Max(1, mipH >> 1);
                mipImg = mipImg.Resize(nextW, nextH, ResizeFilter.Lanczos3);
                mipW = nextW;
                mipH = nextH;
            }

            return new ConvertedTexture
            {
                OriginalName = originalName,
                Name = normalizedName,
                Width = targetW,
                Height = targetH,
                Format = format,
                HasAlpha = hasAlpha,
                SourceHadAlpha = sourceAlpha,
                AlphaMode = alphaMode,
                MipLevels = mips
            };
        }

        private static void FlattenAlpha(RgbaImage img, bool overWhite)
        {
            var d = img.Data;
            for (int i = 0; i < d.Length; i += 4)
            {
                if (overWhite)
                {
                    int a = d[i + 3], ia = 255 - a;
                    d[i] = (byte)((d[i] * a + 255 * ia + 127) / 255);
                    d[i + 1] = (byte)((d[i + 1] * a + 255 * ia + 127) / 255);
                    d[i + 2] = (byte)((d[i + 2] * a + 255 * ia + 127) / 255);
                }
                d[i + 3] = 255;
            }
        }

        /// <summary>Alpha statistics of a GTA V texture (for diagnostics and tests).</summary>
        public static (int Min, double Mean, double FractionBelow128) AlphaStats(Texture cwTexture)
        {
            byte[] buf = DecodeToRgba(cwTexture).Data;
            int min = 255, below = 0; long sum = 0; int n = buf.Length / 4;
            for (int i = 3; i < buf.Length; i += 4)
            {
                min = Math.Min(min, buf[i]);
                sum += buf[i];
                if (buf[i] < 128) below++;
            }
            return (min, n == 0 ? 255 : (double)sum / n, n == 0 ? 0 : (double)below / n);
        }

        private static RgbaImage DecodeToRgba(Texture cwTexture)
        {
            // Try BCnEncoder via DDSIO.GetDDSFile first (supports BC1..BC7)
            try
            {
                byte[] ddsBytes = DDSIO.GetDDSFile(cwTexture);
                using var ms = new MemoryStream(ddsBytes);
                var dds = DdsFile.Load(ms);
                var decoder = new BcDecoder();
                ColorRgba32[] pixels = decoder.Decode(dds);
                // BC4 (ATI1) and BC5 (ATI2) decode into the red (and green) channel only, which turned greyscale
                // GTA V textures pure red in SA. GTA V samples them as greyscale: copy the first channel to R, G and B.
                if (cwTexture.Format == TextureFormat.D3DFMT_ATI1 || cwTexture.Format == TextureFormat.D3DFMT_ATI2)
                    for (int i = 0; i < pixels.Length; i++)
                    {
                        byte l = pixels[i].r;
                        pixels[i] = new ColorRgba32(l, l, l, 255);
                    }
                byte[] rawRgba = MemoryMarshal.AsBytes(pixels.AsSpan()).ToArray();
                return RgbaImage.FromRgba(rawRgba, cwTexture.Width, cwTexture.Height);
            }
            catch
            {
                // Fallback to CodeWalker DDSIO.GetPixels (handles legacy D3D9 uncompressed formats; returns BGRA)
                byte[] bgra = DDSIO.GetPixels(cwTexture, 0);
                if (bgra == null || bgra.Length < cwTexture.Width * cwTexture.Height * 4)
                {
                    throw new InvalidDataException($"Unable to decode texture '{cwTexture.Name}' (format={cwTexture.Format}, {cwTexture.Width}x{cwTexture.Height}).");
                }
                return RgbaImage.FromBgra(bgra, cwTexture.Width, cwTexture.Height);
            }
        }

        private static bool DetectAlpha(RgbaImage img)
        {
            // Ignore negligible 1-3 bit decompression noise (>= 252) on opaque textures so DXT1 stays compact
            byte[] buf = img.Data;
            for (int i = 3; i < buf.Length; i += 4)
            {
                if (buf[i] < 252) return true;
            }
            return false;
        }

        private static int NearestPowerOfTwo(int value)
        {
            if (value <= 4) return 4;
            int lower = 4;
            while ((lower << 1) <= value) lower <<= 1;
            int upper = lower << 1;
            return (value - lower) < (upper - value) ? lower : upper;
        }

        private static byte[] ExtractRgbaBytes(RgbaImage img) => (byte[])img.Data.Clone();

        private static int AlignDxtDimension(int dim)
        {
            if (dim <= 4) return 4;
            return ((dim + 3) / 4) * 4;
        }
    }
}
