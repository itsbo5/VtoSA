using System;
using System.Collections.Generic;
using System.IO;
using CodeWalker.GameFiles;

namespace GTA5toMTA.Core.Parsing
{
    public sealed class DiscoveredRpfEntry
    {
        public string ArchivePath { get; set; }
        public string VirtualRelativePath { get; set; }
        public RpfResourceFileEntry Entry { get; set; }
        public RpfFileEntry FileEntry { get; set; }
        public SourceAssetKind Kind { get; set; }
    }

    public static class RpfArchiveReader
    {
        private static readonly HashSet<string> SupportedResourceExts =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".ydr", ".ydd", ".yft", ".ytd", ".ybn", ".ymap", ".ytyp" };

        public static void EnsureUnencryptedRpfHeader(string rpfPath)
        {
            using var fs = new FileStream(rpfPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (fs.Length < 16)
                throw new InvalidDataException($"RPF file '{Path.GetFileName(rpfPath)}' is too small ({fs.Length} bytes).");

            using var br = new BinaryReader(fs);
            uint version = br.ReadUInt32();
            _ = br.ReadUInt32(); // entryCount
            _ = br.ReadUInt32(); // namesLength
            var encryption = (RpfEncryption)br.ReadUInt32();

            if (version != Rsc7Parser.MagicRpf7)
            {
                throw new AssetProtectionException(
                    rpfPath,
                    $"File '{Path.GetFileName(rpfPath)}' is not a valid RPF7 archive (magic=0x{version:X8}). Skipping.");
            }

            if (encryption != RpfEncryption.OPEN && encryption != RpfEncryption.NONE)
            {
                throw new AssetProtectionException(
                    rpfPath,
                    $"RPF7 archive '{Path.GetFileName(rpfPath)}' is encrypted ({encryption}). Only unencrypted OPEN/NONE RPF archives are supported; skipping without bypass.");
            }
        }

        public static List<DiscoveredRpfEntry> ScanUnencryptedRpf(string rpfPath, List<string> warnings)
        {
            EnsureUnencryptedRpfHeader(rpfPath);

            var rpf = new RpfFile(rpfPath, Path.GetFileName(rpfPath));
            var scanErrors = new List<string>();
            rpf.ScanStructure(null, err => scanErrors.Add(err));

            if (rpf.LastException != null)
            {
                throw new AssetProtectionException(
                    rpfPath,
                    $"Failed scanning RPF7 archive '{Path.GetFileName(rpfPath)}': {rpf.LastException.Message}",
                    rpf.LastException);
            }

            foreach (var err in scanErrors)
                warnings?.Add($"RPF scan warning in '{Path.GetFileName(rpfPath)}': {err}");

            var results = new List<DiscoveredRpfEntry>();
            CollectEntriesRecursive(rpf, rpfPath, results, warnings);
            return results;
        }

        private static void CollectEntriesRecursive(
            RpfFile rpf,
            string rootArchivePath,
            List<DiscoveredRpfEntry> results,
            List<string> warnings)
        {
            if (rpf.Encryption != RpfEncryption.OPEN && rpf.Encryption != RpfEncryption.NONE)
            {
                warnings?.Add($"Skipped encrypted nested RPF '{rpf.Path}' ({rpf.Encryption}) without bypass.");
                return;
            }

            if (rpf.AllEntries != null)
            {
                foreach (var entry in rpf.AllEntries)
                {
                    if (!(entry is RpfFileEntry fileEntry)) continue;
                    string ext = Path.GetExtension(fileEntry.NameLower ?? string.Empty);
                    if (!SupportedResourceExts.Contains(ext)) continue;

                    var res = entry as RpfResourceFileEntry;
                    if (res == null &&
                        !string.Equals(ext, ".ymap", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(ext, ".ytyp", StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (fileEntry.IsEncrypted)
                    {
                        warnings?.Add($"Skipped encrypted RPF entry '{fileEntry.Path}' without bypass.");
                        continue;
                    }

                    string relPath = NormalizeVirtualPath(fileEntry.Path, rpf.GetTopParent().Path);
                    results.Add(new DiscoveredRpfEntry
                    {
                        ArchivePath = rootArchivePath,
                        VirtualRelativePath = relPath,
                        Entry = res,
                        FileEntry = fileEntry,
                        Kind = ParseKind(ext)
                    });
                }
            }

            if (rpf.Children != null)
            {
                foreach (var child in rpf.Children)
                    CollectEntriesRecursive(child, rootArchivePath, results, warnings);
            }
        }

        public static byte[] ExtractRawBytes(RpfFileEntry entry)
        {
            if (entry == null) throw new ArgumentNullException(nameof(entry));
            if (entry.IsEncrypted)
            {
                throw new AssetProtectionException(
                    entry.Path,
                    $"RPF resource '{entry.Name}' is marked encrypted. Skipping without bypass.");
            }

            byte[] data;
            lock (entry.File.GetTopParent())
            {
                if (entry is RpfResourceFileEntry resEntry)
                {
                    uint originalSize = resEntry.FileSize;
                    data = entry.File.ExtractFile(entry);
                    resEntry.FileSize = originalSize;
                }
                else
                {
                    data = entry.File.ExtractFile(entry);
                }
            }
            if (data == null || data.Length == 0)
            {
                throw new AssetProtectionException(
                    entry.Path,
                    $"Unable to extract/decompress RPF resource '{entry.Name}' (possibly encrypted or corrupted). Skipping.");
            }

            if (data.Length >= 4 && BitConverter.ToUInt32(data, 0) == Rsc7Parser.MagicFxap)
            {
                throw new AssetProtectionException(
                    entry.Path,
                    $"RPF resource '{entry.Name}' is protected by FiveM Asset Escrow (FXAP). Skipping without bypass.");
            }

            return data;
        }

        public static T LoadFromRpfEntry<T>(RpfResourceFileEntry entry) where T : class, PackedFile, new()
        {
            byte[] data = ExtractRawBytes(entry);

            try
            {
                var file = new T();
                file.Load(data, entry);
                return file;
            }
            catch (AssetProtectionException)
            {
                throw;
            }
            catch (InvalidDataException ex)
            {
                throw new AssetProtectionException(
                    entry.Path,
                    $"RPF resource '{entry.Name}' failed decompression (likely encrypted or corrupted): {ex.Message}",
                    ex);
            }
        }

        private static string NormalizeVirtualPath(string entryPath, string rootPrefix)
        {
            string p = (entryPath ?? string.Empty).Replace('\\', '/');
            string root = (rootPrefix ?? string.Empty).Replace('\\', '/').TrimEnd('/');
            if (!string.IsNullOrEmpty(root) && p.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase))
                p = p.Substring(root.Length + 1);
            return p.TrimStart('/');
        }

        private static SourceAssetKind ParseKind(string ext)
        {
            switch (ext.ToLowerInvariant())
            {
                case ".ydr": return SourceAssetKind.Ydr;
                case ".ydd": return SourceAssetKind.Ydd;
                case ".yft": return SourceAssetKind.Yft;
                case ".ytd": return SourceAssetKind.Ytd;
                case ".ybn": return SourceAssetKind.Ybn;
                case ".ymap": return SourceAssetKind.Ymap;
                case ".ytyp": return SourceAssetKind.Ytyp;
                default: throw new NotSupportedException($"Unsupported RPF entry extension: {ext}");
            }
        }
    }
}
