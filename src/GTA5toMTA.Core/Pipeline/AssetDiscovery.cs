using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CodeWalker.GameFiles;
using GTA5toMTA.Core.Config;
using GTA5toMTA.Core.Parsing;
using GTA5toMTA.Core.Reporting;

namespace GTA5toMTA.Core.Pipeline
{
    public sealed class ConversionJob
    {
        public string JobId { get; set; }
        public SourceAssetKind PrimaryKind { get; set; }
        public string PrimaryPath { get; set; }
        public string PairedYtdPath { get; set; }
        public string PairedYbnPath { get; set; }
        public string PairedHiYftPath { get; set; }

        // Optional RPF7 archive backing
        public RpfResourceFileEntry PrimaryRpfEntry { get; set; }
        public RpfResourceFileEntry PairedYtdRpfEntry { get; set; }
        public RpfResourceFileEntry PairedYbnRpfEntry { get; set; }
        public RpfResourceFileEntry PairedHiYftRpfEntry { get; set; }
        public string ArchivePath { get; set; }

        public string RelativeDirectory { get; set; }
        public string BaseName { get; set; }
    }

    public sealed class DiscoveredYmapSource
    {
        public string SourcePath { get; set; }
        public string BaseName { get; set; }
        public string RelativeDirectory { get; set; }
        public string LooseFilePath { get; set; }
        public RpfFileEntry RpfEntry { get; set; }
        public string ArchivePath { get; set; }
    }

    public sealed class DiscoveryResult
    {
        public List<ConversionJob> Jobs { get; } = new List<ConversionJob>();
        public List<AssetReport> ArchiveFailures { get; } = new List<AssetReport>();
        public List<string> LooseYtdPaths { get; } = new List<string>();
        /// <summary>Loose .ybn files paired with no model: candidate map collision (usually in world space).</summary>
        public List<string> UnpairedYbnPaths { get; } = new List<string>();
        public List<RpfResourceFileEntry> RpfYtdEntries { get; } = new List<RpfResourceFileEntry>();
        public List<DiscoveredYmapSource> YmapSources { get; } = new List<DiscoveredYmapSource>();
        public List<DiscoveredYmapSource> YtypSources { get; } = new List<DiscoveredYmapSource>();
        public Dictionary<string, ConversionJob> ModelArchetypesByName { get; } =
            new Dictionary<string, ConversionJob>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<uint, ConversionJob> ModelArchetypesByHash { get; } =
            new Dictionary<uint, ConversionJob>();
    }

    public static class AssetDiscovery
    {
        private static readonly HashSet<string> SupportedExtensions =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                ".ydr", ".ydd", ".yft", ".ytd", ".ybn", ".ymap", ".ytyp"
            };

        public static List<ConversionJob> DiscoverJobs(string inputPath, ConversionConfig config)
            => DiscoverAll(inputPath, config).Jobs;

        public static DiscoveryResult DiscoverAll(string inputPath, ConversionConfig config)
        {
            var result = new DiscoveryResult();

            if (File.Exists(inputPath))
            {
                string ext = Path.GetExtension(inputPath).ToLowerInvariant();
                if (ext == ".rpf")
                {
                    DiscoverRpfArchive(Path.GetFullPath(inputPath), string.Empty, config, result);
                    return result;
                }

                if (!SupportedExtensions.Contains(ext))
                    throw new NotSupportedException($"Unsupported input file extension: {ext}");

                var dir = Path.GetDirectoryName(inputPath) ?? ".";
                var stem = Path.GetFileNameWithoutExtension(inputPath);
                var kind = ParseKind(ext);
                if (kind == SourceAssetKind.Ymap || kind == SourceAssetKind.Ytyp)
                {
                    var target = kind == SourceAssetKind.Ymap ? result.YmapSources : result.YtypSources;
                    target.Add(new DiscoveredYmapSource
                    {
                        SourcePath = Path.GetFullPath(inputPath),
                        BaseName = stem,
                        RelativeDirectory = string.Empty,
                        LooseFilePath = Path.GetFullPath(inputPath)
                    });
                    return result;
                }
                string ytd = (kind == SourceAssetKind.Ydr || kind == SourceAssetKind.Ydd || kind == SourceAssetKind.Yft)
                    ? FindCompanion(dir, stem, ".ytd")
                    : null;
                string ybn = (kind == SourceAssetKind.Ydr || kind == SourceAssetKind.Ydd || kind == SourceAssetKind.Yft)
                    ? FindCompanion(dir, stem, ".ybn")
                    : null;

                if (kind == SourceAssetKind.Ytd) result.LooseYtdPaths.Add(Path.GetFullPath(inputPath));
                if (ytd != null) result.LooseYtdPaths.Add(ytd);

                result.Jobs.Add(new ConversionJob
                {
                    JobId = Path.GetFullPath(inputPath),
                    PrimaryKind = kind,
                    PrimaryPath = Path.GetFullPath(inputPath),
                    PairedYtdPath = ytd,
                    PairedYbnPath = ybn,
                    RelativeDirectory = string.Empty,
                    BaseName = stem
                });
                return result;
            }

            if (!Directory.Exists(inputPath))
                throw new DirectoryNotFoundException($"Input directory not found: {inputPath}");

            string fullRoot = Path.GetFullPath(inputPath);
            var allFiles = Directory.EnumerateFiles(fullRoot, "*.*", SearchOption.AllDirectories)
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var looseFiles = new List<string>();
            var rpfFiles = new List<string>();

            foreach (var f in allFiles)
            {
                string ext = Path.GetExtension(f).ToLowerInvariant();
                if (ext == ".rpf") rpfFiles.Add(f);
                else if (SupportedExtensions.Contains(ext)) looseFiles.Add(f);
            }

            DiscoverLooseFiles(looseFiles, fullRoot, config, result);

            foreach (var rpfPath in rpfFiles)
            {
                string relDir = Path.GetRelativePath(fullRoot, Path.GetDirectoryName(rpfPath) ?? fullRoot);
                if (relDir == ".") relDir = string.Empty;
                string rpfSubDir = Path.Combine(relDir, Path.GetFileNameWithoutExtension(rpfPath));
                DiscoverRpfArchive(rpfPath, rpfSubDir, config, result);
            }

            return result;
        }

        private static void DiscoverLooseFiles(
            List<string> looseFiles,
            string fullRoot,
            ConversionConfig config,
            DiscoveryResult result)
        {
            var ytdByDirAndStem = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var ytdByStem = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            var ybnByDirAndStem = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var ybnByStem = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            var yftByDirAndStem = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var modelStemsByDir = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var f in looseFiles)
            {
                string ext = Path.GetExtension(f).ToLowerInvariant();
                string dir = Path.GetDirectoryName(f) ?? fullRoot;
                string stem = Path.GetFileNameWithoutExtension(f);
                string dirKey = $"{dir}|{stem}";

                if (ext == ".ytd")
                {
                    result.LooseYtdPaths.Add(f);
                    ytdByDirAndStem[dirKey] = f;
                    if (!ytdByStem.TryGetValue(stem, out var list)) ytdByStem[stem] = list = new List<string>();
                    list.Add(f);
                }
                else if (ext == ".ybn")
                {
                    ybnByDirAndStem[dirKey] = f;
                    if (!ybnByStem.TryGetValue(stem, out var list)) ybnByStem[stem] = list = new List<string>();
                    list.Add(f);
                }
                else if (ext == ".yft" || ext == ".ydr" || ext == ".ydd")
                {
                    modelStemsByDir.Add(dirKey);
                    if (ext == ".yft")
                        yftByDirAndStem[dirKey] = f;
                }
                else if (ext == ".ymap" || ext == ".ytyp")
                {
                    string relDir = Path.GetRelativePath(fullRoot, dir);
                    if (relDir == ".") relDir = string.Empty;
                    var target = ext == ".ymap" ? result.YmapSources : result.YtypSources;
                    target.Add(new DiscoveredYmapSource
                    {
                        SourcePath = f,
                        BaseName = stem,
                        RelativeDirectory = relDir,
                        LooseFilePath = f
                    });
                }
            }

            var consumedYtds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var consumedYbns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var consumedHiFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var f in looseFiles)
            {
                string ext = Path.GetExtension(f).ToLowerInvariant();
                if (ext != ".ydr" && ext != ".ydd" && ext != ".yft") continue;
                string dir = Path.GetDirectoryName(f) ?? fullRoot;
                string stem = Path.GetFileNameWithoutExtension(f);
                if (stem.EndsWith("_hi", StringComparison.OrdinalIgnoreCase))
                {
                    string baseStem = stem.Substring(0, stem.Length - 3);
                    if (modelStemsByDir.Contains($"{dir}|{baseStem}"))
                        consumedHiFiles.Add(f);
                }
            }

            int modelJobsAdded = 0;
            foreach (var f in looseFiles)
            {
                string ext = Path.GetExtension(f).ToLowerInvariant();
                if (ext != ".ydr" && ext != ".ydd" && ext != ".yft") continue;
                if (consumedHiFiles.Contains(f)) continue;

                string dir = Path.GetDirectoryName(f) ?? fullRoot;
                string stem = Path.GetFileNameWithoutExtension(f);
                if (config.SkipLodAssets && IsLodOrHelperName(stem)) continue;

                string relDir = Path.GetRelativePath(fullRoot, dir);
                if (relDir == ".") relDir = string.Empty;

                string ytd = ResolveCompanion(dir, stem, ytdByDirAndStem, ytdByStem)
                             ?? ResolveCompanion(dir, stem + "+hi", ytdByDirAndStem, ytdByStem);
                if (ytdByDirAndStem.TryGetValue($"{dir}|{stem}+hi", out var plusHiYtd))
                    consumedYtds.Add(plusHiYtd);
                if (ytdByDirAndStem.TryGetValue($"{dir}|{stem}_hi", out var underHiYtd))
                    consumedYtds.Add(underHiYtd);

                string ybn = ResolveCompanion(dir, stem, ybnByDirAndStem, ybnByStem);
                string hiYft = null;
                if (ext == ".yft" && config.VehicleMode != VehicleConversionMode.PropOnly)
                {
                    yftByDirAndStem.TryGetValue($"{dir}|{stem}_hi", out hiYft);
                }
                if (ytd != null) consumedYtds.Add(ytd);
                if (ybn != null) consumedYbns.Add(ybn);

                var job = new ConversionJob
                {
                    JobId = Path.GetRelativePath(fullRoot, f),
                    PrimaryKind = ParseKind(ext),
                    PrimaryPath = f,
                    PairedYtdPath = ytd,
                    PairedYbnPath = ybn,
                    PairedHiYftPath = hiYft,
                    RelativeDirectory = relDir,
                    BaseName = stem
                };
                result.Jobs.Add(job);
                RegisterArchetype(result, job);
                modelJobsAdded++;
            }

            foreach (var f in looseFiles)
                if (f.EndsWith(".ybn", StringComparison.OrdinalIgnoreCase) && !consumedYbns.Contains(f))
                    result.UnpairedYbnPaths.Add(f);

            bool skipHelpers = config.SkipStandaloneTexturesAndCollisions && modelJobsAdded > 0;
            if (!skipHelpers)
            {
                foreach (var f in looseFiles)
                {
                    if (!f.EndsWith(".ytd", StringComparison.OrdinalIgnoreCase)) continue;
                    if (consumedYtds.Contains(f)) continue;
                    string stem = Path.GetFileNameWithoutExtension(f);
                    if (config.SkipLodAssets && IsLodOrHelperName(stem)) continue;

                    string dir = Path.GetDirectoryName(f) ?? fullRoot;
                    string relDir = Path.GetRelativePath(fullRoot, dir);
                    if (relDir == ".") relDir = string.Empty;

                    result.Jobs.Add(new ConversionJob
                    {
                        JobId = Path.GetRelativePath(fullRoot, f),
                        PrimaryKind = SourceAssetKind.Ytd,
                        PrimaryPath = f,
                        RelativeDirectory = relDir,
                        BaseName = stem
                    });
                }

                if (config.CollisionMode != CollisionMode.Disabled)
                {
                    foreach (var f in looseFiles)
                    {
                        if (!f.EndsWith(".ybn", StringComparison.OrdinalIgnoreCase)) continue;
                        if (consumedYbns.Contains(f)) continue;
                        string stem = Path.GetFileNameWithoutExtension(f);
                        if (config.SkipLodAssets && IsLodOrHelperName(stem)) continue;

                        string dir = Path.GetDirectoryName(f) ?? fullRoot;
                        string relDir = Path.GetRelativePath(fullRoot, dir);
                        if (relDir == ".") relDir = string.Empty;

                        result.Jobs.Add(new ConversionJob
                        {
                            JobId = Path.GetRelativePath(fullRoot, f),
                            PrimaryKind = SourceAssetKind.Ybn,
                            PrimaryPath = f,
                            RelativeDirectory = relDir,
                            BaseName = stem
                        });
                    }
                }
            }
        }

        private static void DiscoverRpfArchive(
            string rpfPath,
            string rpfOutputSubDir,
            ConversionConfig config,
            DiscoveryResult result)
        {
            var scanWarnings = new List<string>();
            List<DiscoveredRpfEntry> entries;
            try
            {
                entries = RpfArchiveReader.ScanUnencryptedRpf(rpfPath, scanWarnings);
            }
            catch (AssetProtectionException ex)
            {
                var r = new AssetReport
                {
                    AssetName = Path.GetFileNameWithoutExtension(rpfPath),
                    SourcePath = rpfPath,
                    Status = AssetStatus.SkippedProtected
                };
                r.Errors.Add(ex.Message);
                result.ArchiveFailures.Add(r);
                return;
            }
            catch (Exception ex)
            {
                var r = new AssetReport
                {
                    AssetName = Path.GetFileNameWithoutExtension(rpfPath),
                    SourcePath = rpfPath,
                    Status = AssetStatus.Failed
                };
                r.Errors.Add($"{ex.GetType().Name}: {ex.Message}");
                result.ArchiveFailures.Add(r);
                return;
            }

            var ytdByDirAndStem = new Dictionary<string, DiscoveredRpfEntry>(StringComparer.OrdinalIgnoreCase);
            var ytdByStem = new Dictionary<string, List<DiscoveredRpfEntry>>(StringComparer.OrdinalIgnoreCase);
            var ybnByDirAndStem = new Dictionary<string, DiscoveredRpfEntry>(StringComparer.OrdinalIgnoreCase);
            var ybnByStem = new Dictionary<string, List<DiscoveredRpfEntry>>(StringComparer.OrdinalIgnoreCase);
            var yftByDirAndStem = new Dictionary<string, DiscoveredRpfEntry>(StringComparer.OrdinalIgnoreCase);
            var modelStemsByDir = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var item in entries)
            {
                var rawEntry = item.FileEntry ?? item.Entry;
                if (rawEntry == null) continue;

                string dir = GetVirtualDir(item.VirtualRelativePath);
                string stem = Path.GetFileNameWithoutExtension(rawEntry.NameLower);
                string dirKey = $"{dir}|{stem}";

                if (item.Kind == SourceAssetKind.Ymap || item.Kind == SourceAssetKind.Ytyp)
                {
                    var target = item.Kind == SourceAssetKind.Ymap ? result.YmapSources : result.YtypSources;
                    target.Add(new DiscoveredYmapSource
                    {
                        SourcePath = $"{rpfPath}::{item.VirtualRelativePath}",
                        BaseName = stem,
                        RelativeDirectory = CombineVirtualDir(rpfOutputSubDir, dir),
                        RpfEntry = rawEntry,
                        ArchivePath = rpfPath
                    });
                    continue;
                }

                if (item.Entry == null) continue;

                if (item.Kind == SourceAssetKind.Ytd)
                {
                    result.RpfYtdEntries.Add(item.Entry);
                    ytdByDirAndStem[dirKey] = item;
                    if (!ytdByStem.TryGetValue(stem, out var list)) ytdByStem[stem] = list = new List<DiscoveredRpfEntry>();
                    list.Add(item);
                }
                else if (item.Kind == SourceAssetKind.Ybn)
                {
                    ybnByDirAndStem[dirKey] = item;
                    if (!ybnByStem.TryGetValue(stem, out var list)) ybnByStem[stem] = list = new List<DiscoveredRpfEntry>();
                    list.Add(item);
                }
                else if (item.Kind == SourceAssetKind.Yft || item.Kind == SourceAssetKind.Ydr || item.Kind == SourceAssetKind.Ydd)
                {
                    modelStemsByDir.Add(dirKey);
                    if (item.Kind == SourceAssetKind.Yft)
                        yftByDirAndStem[dirKey] = item;
                }
            }

            var consumedYtds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var consumedYbns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var consumedHiFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var item in entries)
            {
                if (item.Kind != SourceAssetKind.Ydr && item.Kind != SourceAssetKind.Ydd && item.Kind != SourceAssetKind.Yft)
                    continue;
                string vDir = GetVirtualDir(item.VirtualRelativePath);
                string stem = Path.GetFileNameWithoutExtension(item.Entry.NameLower);
                if (stem.EndsWith("_hi", StringComparison.OrdinalIgnoreCase))
                {
                    string baseStem = stem.Substring(0, stem.Length - 3);
                    if (modelStemsByDir.Contains($"{vDir}|{baseStem}"))
                        consumedHiFiles.Add(item.VirtualRelativePath);
                }
            }

            int rpfModelJobs = 0;
            foreach (var item in entries)
            {
                if (item.Kind != SourceAssetKind.Ydr && item.Kind != SourceAssetKind.Ydd && item.Kind != SourceAssetKind.Yft)
                    continue;
                if (consumedHiFiles.Contains(item.VirtualRelativePath))
                    continue;

                string vDir = GetVirtualDir(item.VirtualRelativePath);
                string stem = Path.GetFileNameWithoutExtension(item.Entry.NameLower);
                if (config.SkipLodAssets && IsLodOrHelperName(stem))
                    continue;

                var ytd = ResolveCompanion(vDir, stem, ytdByDirAndStem, ytdByStem)
                          ?? ResolveCompanion(vDir, stem + "+hi", ytdByDirAndStem, ytdByStem);
                if (ytdByDirAndStem.TryGetValue($"{vDir}|{stem}+hi", out var plusHiYtd))
                    consumedYtds.Add(plusHiYtd.VirtualRelativePath);
                if (ytdByDirAndStem.TryGetValue($"{vDir}|{stem}_hi", out var underHiYtd))
                    consumedYtds.Add(underHiYtd.VirtualRelativePath);

                var ybn = ResolveCompanion(vDir, stem, ybnByDirAndStem, ybnByStem);
                DiscoveredRpfEntry hiYft = null;
                if (item.Kind == SourceAssetKind.Yft && config.VehicleMode != VehicleConversionMode.PropOnly)
                {
                    yftByDirAndStem.TryGetValue($"{vDir}|{stem}_hi", out hiYft);
                }
                if (ytd != null) consumedYtds.Add(ytd.VirtualRelativePath);
                if (ybn != null) consumedYbns.Add(ybn.VirtualRelativePath);

                string relDir = CombineVirtualDir(rpfOutputSubDir, vDir);
                var job = new ConversionJob
                {
                    JobId = $"{rpfPath}::{item.VirtualRelativePath}",
                    PrimaryKind = item.Kind,
                    PrimaryPath = $"{rpfPath}::{item.VirtualRelativePath}",
                    PairedYtdPath = ytd != null ? $"{rpfPath}::{ytd.VirtualRelativePath}" : null,
                    PairedYbnPath = ybn != null ? $"{rpfPath}::{ybn.VirtualRelativePath}" : null,
                    PairedHiYftPath = hiYft != null ? $"{rpfPath}::{hiYft.VirtualRelativePath}" : null,
                    PrimaryRpfEntry = item.Entry,
                    PairedYtdRpfEntry = ytd?.Entry,
                    PairedYbnRpfEntry = ybn?.Entry,
                    PairedHiYftRpfEntry = hiYft?.Entry,
                    ArchivePath = rpfPath,
                    RelativeDirectory = relDir,
                    BaseName = stem
                };
                result.Jobs.Add(job);
                RegisterArchetype(result, job);
                rpfModelJobs++;
            }

            bool skipHelpers = config.SkipStandaloneTexturesAndCollisions && rpfModelJobs > 0;
            if (!skipHelpers)
            {
                foreach (var item in entries)
                {
                    if (item.Kind != SourceAssetKind.Ytd || consumedYtds.Contains(item.VirtualRelativePath))
                        continue;
                    string stem = Path.GetFileNameWithoutExtension(item.Entry.NameLower);
                    if (config.SkipLodAssets && IsLodOrHelperName(stem))
                        continue;

                    string vDir = GetVirtualDir(item.VirtualRelativePath);
                    result.Jobs.Add(new ConversionJob
                    {
                        JobId = $"{rpfPath}::{item.VirtualRelativePath}",
                        PrimaryKind = SourceAssetKind.Ytd,
                        PrimaryPath = $"{rpfPath}::{item.VirtualRelativePath}",
                        PrimaryRpfEntry = item.Entry,
                        ArchivePath = rpfPath,
                        RelativeDirectory = CombineVirtualDir(rpfOutputSubDir, vDir),
                        BaseName = stem
                    });
                }

                if (config.CollisionMode != CollisionMode.Disabled)
                {
                    foreach (var item in entries)
                    {
                        if (item.Kind != SourceAssetKind.Ybn || consumedYbns.Contains(item.VirtualRelativePath))
                            continue;
                        string stem = Path.GetFileNameWithoutExtension(item.Entry.NameLower);
                        if (config.SkipLodAssets && IsLodOrHelperName(stem))
                            continue;

                        string vDir = GetVirtualDir(item.VirtualRelativePath);
                        result.Jobs.Add(new ConversionJob
                        {
                            JobId = $"{rpfPath}::{item.VirtualRelativePath}",
                            PrimaryKind = SourceAssetKind.Ybn,
                            PrimaryPath = $"{rpfPath}::{item.VirtualRelativePath}",
                            PrimaryRpfEntry = item.Entry,
                            ArchivePath = rpfPath,
                            RelativeDirectory = CombineVirtualDir(rpfOutputSubDir, vDir),
                            BaseName = stem
                        });
                    }
                }
            }
        }

        public static bool IsLodOrHelperName(string rawName)
        {
            if (string.IsNullOrWhiteSpace(rawName)) return false;
            string s = Path.GetFileNameWithoutExtension(rawName.Trim()).ToLowerInvariant();
            if (string.IsNullOrEmpty(s)) return false;

            if (s.StartsWith("lod_") || s.StartsWith("slod_") || s.StartsWith("vlo_") || s.StartsWith("hi@") || s.StartsWith("ma@"))
                return true;

            if (s.Contains("_slod") || s.Contains("_lod_"))
                return true;

            if (s.EndsWith("_lod") || s.EndsWith("_slod") || s.EndsWith("_proxy") || s.EndsWith("_shadow") ||
                s.EndsWith("_shad") || s.EndsWith("_vlo") || s.EndsWith("+hi") || s.EndsWith("+hidr"))
                return true;

            // Trailing _lod0..9 / _l0..9 / _slod0..9
            for (int i = 0; i <= 9; i++)
            {
                if (s.EndsWith($"_lod{i}") || s.EndsWith($"_slod{i}") || s.EndsWith($"_l{i}"))
                    return true;
            }
            return false;
        }

        private static string GetVirtualDir(string virtualRelPath)
        {
            int slash = virtualRelPath.LastIndexOf('/');
            return slash > 0 ? virtualRelPath.Substring(0, slash) : string.Empty;
        }

        private static string CombineVirtualDir(string rootSubDir, string virtualDir)
        {
            string v = (virtualDir ?? string.Empty).Replace('/', Path.DirectorySeparatorChar);
            if (string.IsNullOrEmpty(rootSubDir)) return v;
            if (string.IsNullOrEmpty(v)) return rootSubDir;
            return Path.Combine(rootSubDir, v);
        }

        private static string FindCompanion(string dir, string stem, string ext)
        {
            string candidate = Path.Combine(dir, stem + ext);
            return File.Exists(candidate) ? Path.GetFullPath(candidate) : null;
        }

        private static T ResolveCompanion<T>(
            string dir,
            string stem,
            Dictionary<string, T> byDirAndStem,
            Dictionary<string, List<T>> byStem) where T : class
        {
            if (byDirAndStem.TryGetValue($"{dir}|{stem}", out T exact))
                return exact;
            if (byStem.TryGetValue(stem, out var list) && list.Count == 1)
                return list[0];
            return null;
        }

        private static void RegisterArchetype(DiscoveryResult result, ConversionJob job)
        {
            if (result == null || job == null || string.IsNullOrWhiteSpace(job.BaseName)) return;
            string stem = job.BaseName.Trim();
            if (!result.ModelArchetypesByName.ContainsKey(stem))
                result.ModelArchetypesByName[stem] = job;
            uint hash = JenkHash.GenHash(stem.ToLowerInvariant());
            if (!result.ModelArchetypesByHash.ContainsKey(hash))
                result.ModelArchetypesByHash[hash] = job;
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
                default: throw new NotSupportedException($"Unsupported extension: {ext}");
            }
        }
    }
}
