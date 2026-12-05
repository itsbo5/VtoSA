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

        private static ConvertedTexture EncodeFromImage(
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

            var working = image.Width != targetW || image.Height != targetH
                ? image.Resize(targetW, targetH, ResizeFilter.Lanczos3)
                : image.Clone();

            bool sourceAlpha = DetectAlpha(working);
            if (sourceAlpha && alphaMode != TextureAlphaMode.Keep)
            {
                FlattenAlpha(working, alphaMode == TextureAlphaMode.CompositeOverWhite);
                warnings?.Add(alphaMode == TextureAlphaMode.CompositeOverWhite
                    ? $"Texture '{normalizedName}': alpha composited over white (opaque paint material: low alpha = paint colour)."
                    : $"Texture '{normalizedName}': alpha removed (only opaque materials use it; alpha would make SA blend them).");
            }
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
