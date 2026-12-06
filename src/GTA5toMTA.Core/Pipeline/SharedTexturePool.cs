using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CodeWalker.GameFiles;
using GTA5toMTA.Core.Config;
using GTA5toMTA.Core.Parsing;

namespace GTA5toMTA.Core.Pipeline
{
    /// <summary>
    /// Thread-safe lazy lookup pool across all .ytd files and RPF .ytd entries in a batch so props and vehicles
    /// automatically resolve missing textures (exact, normalized, diffuse-suffix-stripped, and 31-char prefix match).
    /// </summary>
    public sealed class SharedTexturePool
    {
        private readonly IReadOnlyList<string> _ytdPaths;
        private readonly IReadOnlyList<RpfResourceFileEntry> _ytdRpfEntries;
        private readonly ConcurrentDictionary<string, Texture> _index =
            new ConcurrentDictionary<string, Texture>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, Texture> _normalizedIndex =
            new ConcurrentDictionary<string, Texture>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, Texture> _stemIndex =
            new ConcurrentDictionary<string, Texture>(StringComparer.OrdinalIgnoreCase);
        private readonly object _loadLock = new object();
        private int _loadedPathIndex;
        private int _loadedRpfIndex;
        private volatile bool _fullyLoaded;

        public SharedTexturePool(
            IReadOnlyList<string> ytdPaths,
            IReadOnlyList<RpfResourceFileEntry> ytdRpfEntries = null)
        {
            _ytdPaths = ytdPaths ?? Array.Empty<string>();
            _ytdRpfEntries = ytdRpfEntries ?? Array.Empty<RpfResourceFileEntry>();
        }

        public static SharedTexturePool CreateForBatch(DiscoveryResult discovery, ConversionConfig config)
        {
            if (config == null || !config.ResolveSharedTextures)
                return null;

            var ytdPaths = new List<string>();
            if (config.SharedYtdPaths != null)
            {
                foreach (var p in config.SharedYtdPaths.Where(s => !string.IsNullOrWhiteSpace(s)))
                {
                    string full = Path.GetFullPath(p);
                    if (!File.Exists(full))
                        throw new FileNotFoundException($"Shared YTD not found: {full}", full);
                    ytdPaths.Add(full);
                }
            }

            var rpfEntries = new List<RpfResourceFileEntry>();
            if (config.SharedYtdDirectories != null)
            {
                foreach (var dir in config.SharedYtdDirectories.Where(d => !string.IsNullOrWhiteSpace(d)))
                {
                    string fullDir = Path.GetFullPath(dir);
                    if (!Directory.Exists(fullDir)) continue;
                    foreach (var ytd in Directory.EnumerateFiles(fullDir, "*.ytd", SearchOption.AllDirectories))
                        ytdPaths.Add(ytd);
                    foreach (var rpf in Directory.EnumerateFiles(fullDir, "*.rpf", SearchOption.AllDirectories))
                    {
                        try
                        {
                            var entries = RpfArchiveReader.ScanUnencryptedRpf(rpf, null);
                            foreach (var e in entries)
                                if (e.Kind == SourceAssetKind.Ytd && e.Entry != null)
                                    rpfEntries.Add(e.Entry);
                        }
                        catch
                        {
                            // Ignore encrypted/unreadable extra RPFs during shared texture scan
                        }
                    }
                }
            }

            if (discovery != null)
            {
                ytdPaths.AddRange(discovery.LooseYtdPaths);
                rpfEntries.AddRange(discovery.RpfYtdEntries);
            }

            var distinctPaths = ytdPaths.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var distinctRpfs = rpfEntries.Distinct().ToList();
            if (distinctPaths.Count == 0 && distinctRpfs.Count == 0)
                return null;

            return new SharedTexturePool(distinctPaths, distinctRpfs);
        }

        public bool TryResolve(string textureName, out Texture texture)
            => TryResolve(textureName, out texture, out _);

        public bool TryResolve(string textureName, out Texture texture, out string matchedVia)
        {
            texture = null;
            matchedVia = null;
            if (string.IsNullOrWhiteSpace(textureName)) return false;
            string key = textureName.Trim();

            if (TryLookupInLoadedIndexes(key, out texture, out matchedVia))
                return true;

            if (_fullyLoaded)
                return false;

            lock (_loadLock)
            {
                if (_index.TryGetValue(key, out texture))
                {
                    matchedVia = "exact";
                    return true;
                }

                while (_loadedPathIndex < _ytdPaths.Count)
                {
                    string path = _ytdPaths[_loadedPathIndex];
                    try
                    {
                        var ytd = Rsc7Parser.LoadYtd(path);
                        IndexTextures(ytd);
                    }
                    catch
                    {
                        // Ignore protected/broken shared YTDs during fallback lookup
                    }
                    finally
                    {
                        _loadedPathIndex++;
                    }

                    if (_index.TryGetValue(key, out texture))
                    {
                        matchedVia = "exact";
                        return true;
                    }
                }

                while (_loadedRpfIndex < _ytdRpfEntries.Count)
                {
                    var entry = _ytdRpfEntries[_loadedRpfIndex];
                    try
                    {
                        var ytd = RpfArchiveReader.LoadFromRpfEntry<YtdFile>(entry);
                        IndexTextures(ytd);
                    }
                    catch
                    {
                        // Ignore protected/broken shared RPF YTDs during fallback lookup
                    }
                    finally
                    {
                        _loadedRpfIndex++;
                    }

                    if (_index.TryGetValue(key, out texture))
                    {
                        matchedVia = "exact";
                        return true;
                    }
                }

                _fullyLoaded = true;
            }

            return TryLookupInLoadedIndexes(key, out texture, out matchedVia);
        }

        private bool TryLookupInLoadedIndexes(string key, out Texture texture, out string matchedVia)
        {
            if (_index.TryGetValue(key, out texture))
            {
                matchedVia = "exact";
                return true;
            }

            // Fuzzy passes only once all shared YTDs are indexed so an exact match elsewhere isn't shadowed
            if (!_fullyLoaded)
            {
                matchedVia = null;
                return false;
            }

            string norm = NormalizeKey(key);
            if (!string.IsNullOrEmpty(norm) && _normalizedIndex.TryGetValue(norm, out texture))
            {
                matchedVia = $"normalized ({texture.Name})";
                return true;
            }

            string stem = StripDiffuseSuffix(norm);
            if (!string.IsNullOrEmpty(stem) && _stemIndex.TryGetValue(stem, out texture))
            {
                matchedVia = $"stem ({texture.Name})";
                return true;
            }

            // RW 31-char truncation prefix match
            if (key.Length >= 24)
            {
                string prefix = key.Length > 31 ? key.Substring(0, 31) : key;
                foreach (var kv in _index)
                {
                    if (kv.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                        prefix.StartsWith(kv.Key, StringComparison.OrdinalIgnoreCase))
                    {
                        texture = kv.Value;
                        matchedVia = $"prefix ({texture.Name})";
                        return true;
                    }
                }
            }

            matchedVia = null;
            return false;
        }

        private void IndexTextures(YtdFile ytd)
        {
            var items = ytd?.TextureDict?.Textures?.data_items;
            if (items == null) return;
            foreach (var tex in items)
            {
                if (tex == null || string.IsNullOrWhiteSpace(tex.Name)) continue;
                string clean = tex.Name.Trim();
                _index.TryAdd(clean, tex);

                string norm = NormalizeKey(clean);
                if (!string.IsNullOrEmpty(norm))
                {
                    _normalizedIndex.TryAdd(norm, tex);
                    string stem = StripDiffuseSuffix(norm);
                    if (!string.IsNullOrEmpty(stem))
                        _stemIndex.TryAdd(stem, tex);
                }
            }
        }

        private static string NormalizeKey(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            string s = Path.GetFileNameWithoutExtension(raw.Trim()).ToLowerInvariant();
            s = s.Replace(" - copy", string.Empty, StringComparison.Ordinal);
            var sb = new System.Text.StringBuilder(s.Length);
            foreach (char ch in s)
                if (char.IsLetterOrDigit(ch)) sb.Append(ch);
            return sb.ToString();
        }

        private static string StripDiffuseSuffix(string norm)
        {
            if (string.IsNullOrEmpty(norm)) return string.Empty;
            string[] suffixes = { "diffuse", "albedo", "color", "base", "diff", "col", "d" };
            foreach (var suf in suffixes)
            {
                if (norm.Length > suf.Length + 2 && norm.EndsWith(suf, StringComparison.Ordinal))
                    return norm.Substring(0, norm.Length - suf.Length);
            }
            return norm;
        }
    }
}
