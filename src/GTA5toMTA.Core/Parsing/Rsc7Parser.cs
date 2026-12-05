using System;
using System.IO;
using System.Text;
using CodeWalker.GameFiles;

namespace GTA5toMTA.Core.Parsing
{
    public enum SourceAssetKind
    {
        Ydr,
        Ydd,
        Yft,
        Ytd,
        Ybn,
        Ymap,
        Ytyp
    }

    public sealed class AssetProtectionException : Exception
    {
        public string FilePath { get; }
        public AssetProtectionException(string filePath, string message, Exception inner = null)
            : base(message, inner)
        {
            FilePath = filePath;
        }
    }

    public static class Rsc7Parser
    {
        public const uint MagicRsc7 = 0x37435352; // "RSC7"
        public const uint MagicRsc8 = 0x38435352; // "RSC8"
        public const uint MagicFxap = 0x50415846; // "FXAP" (FiveM Asset Escrow)
        public const uint MagicRpf7 = 0x52504637; // "RPF7"

        public static void EnsureValidRsc7Container(byte[] data, string sourcePath)
        {
            if (data == null || data.Length < 16)
            {
                throw new InvalidDataException($"File '{sourcePath}' is too small ({data?.Length ?? 0} bytes) to be a valid RSC7 container.");
            }

            uint magic = BitConverter.ToUInt32(data, 0);
            if (magic == MagicFxap)
            {
                throw new AssetProtectionException(
                    sourcePath,
                    $"Asset '{Path.GetFileName(sourcePath)}' is protected by FiveM Asset Escrow (FXAP). Skipping without bypass.");
            }
            if (magic == MagicRsc8)
            {
                throw new AssetProtectionException(
                    sourcePath,
                    $"Asset '{Path.GetFileName(sourcePath)}' uses an RSC8/Gen9 encrypted or unsupported container. Skipping.");
            }
            if (magic == MagicRpf7)
            {
                throw new AssetProtectionException(
                    sourcePath,
                    $"File '{Path.GetFileName(sourcePath)}' is an RPF7 archive rather than an extracted RSC7 resource.");
            }
            if (magic != MagicRsc7)
            {
                var ascii = SafeAscii(data, 0, 4);
                throw new AssetProtectionException(
                    sourcePath,
                    $"Asset '{Path.GetFileName(sourcePath)}' is not an unencrypted RSC7 container (magic=0x{magic:X8} '{ascii}'). Possibly encrypted or corrupted; skipping.");
            }
        }

        public static YdrFile LoadYdr(string path) => LoadYdr(File.ReadAllBytes(path), path);

        public static YdrFile LoadYdr(byte[] data, string sourcePath = "<memory>")
        {
            EnsureValidRsc7Container(data, sourcePath);
            return InvokeLoader(sourcePath, () =>
            {
                var ydr = new YdrFile { Name = Path.GetFileName(sourcePath) };
                ydr.Load(data);
                if (ydr.Drawable == null)
                    throw new InvalidDataException($"YDR '{sourcePath}' loaded with null Drawable.");
                return ydr;
            });
        }

        public static YddFile LoadYdd(string path) => LoadYdd(File.ReadAllBytes(path), path);

        public static YddFile LoadYdd(byte[] data, string sourcePath = "<memory>")
        {
            EnsureValidRsc7Container(data, sourcePath);
            return InvokeLoader(sourcePath, () =>
            {
                var ydd = new YddFile { Name = Path.GetFileName(sourcePath) };
                ydd.Load(data);
                if (ydd.DrawableDict == null)
                    throw new InvalidDataException($"YDD '{sourcePath}' loaded with null DrawableDict.");
                return ydd;
            });
        }

        public static YftFile LoadYft(string path) => LoadYft(File.ReadAllBytes(path), path);

        public static YftFile LoadYft(byte[] data, string sourcePath = "<memory>")
        {
            EnsureValidRsc7Container(data, sourcePath);
            return InvokeLoader(sourcePath, () =>
            {
                var yft = new YftFile { Name = Path.GetFileName(sourcePath) };
                yft.Load(data);
                if (yft.Fragment == null)
                    throw new InvalidDataException($"YFT '{sourcePath}' loaded with null Fragment.");
                return yft;
            });
        }

        public static YtdFile LoadYtd(string path) => LoadYtd(File.ReadAllBytes(path), path);

        public static YtdFile LoadYtd(byte[] data, string sourcePath = "<memory>")
        {
            EnsureValidRsc7Container(data, sourcePath);
            return InvokeLoader(sourcePath, () =>
            {
                var ytd = new YtdFile { Name = Path.GetFileName(sourcePath) };
                ytd.Load(data);
                if (ytd.TextureDict == null)
                    throw new InvalidDataException($"YTD '{sourcePath}' loaded with null TextureDict.");
                return ytd;
            });
        }

        public static YbnFile LoadYbn(string path) => LoadYbn(File.ReadAllBytes(path), path);

        public static YbnFile LoadYbn(byte[] data, string sourcePath = "<memory>")
        {
            EnsureValidRsc7Container(data, sourcePath);
            return InvokeLoader(sourcePath, () =>
            {
                var ybn = new YbnFile { Name = Path.GetFileName(sourcePath) };
                ybn.Load(data);
                if (ybn.Bounds == null)
                    throw new InvalidDataException($"YBN '{sourcePath}' loaded with null Bounds.");
                return ybn;
            });
        }

        private static T InvokeLoader<T>(string sourcePath, Func<T> loader)
        {
            try
            {
                return loader();
            }
            catch (AssetProtectionException)
            {
                throw;
            }
            catch (InvalidDataException ex)
            {
                throw new AssetProtectionException(
                    sourcePath,
                    $"RSC7 payload in '{Path.GetFileName(sourcePath)}' failed decompression (likely encrypted or corrupted): {ex.Message}",
                    ex);
            }
            catch (Exception ex) when (ex.InnerException is InvalidDataException)
            {
                throw new AssetProtectionException(
                    sourcePath,
                    $"RSC7 payload in '{Path.GetFileName(sourcePath)}' failed decompression (likely encrypted or corrupted): {ex.InnerException.Message}",
                    ex);
            }
        }

        private static string SafeAscii(byte[] data, int offset, int length)
        {
            var sb = new StringBuilder(length);
            for (int i = 0; i < length && offset + i < data.Length; i++)
            {
                byte b = data[offset + i];
                sb.Append(b >= 32 && b <= 126 ? (char)b : '.');
            }
            return sb.ToString();
        }
    }
}
