using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using CodeWalker.GameFiles;
using GTA5toMTA.Core.Parsing;

namespace GTA5toMTA.Core.Pipeline
{
    /// <summary>
    /// Thread-safe lazy lookup pool across all .ytd files and RPF .ytd entries in a batch so props
    /// referencing shared texture dictionaries automatically resolve missing textures.
    /// </summary>
    public sealed class SharedTexturePool
    {
        private readonly IReadOnlyList<string> _ytdPaths;
        private readonly IReadOnlyList<RpfResourceFileEntry> _ytdRpfEntries;
        private readonly ConcurrentDictionary<string, Texture> _index =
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

        public bool TryResolve(string textureName, out Texture texture)
        {
            texture = null;
            if (string.IsNullOrWhiteSpace(textureName)) return false;
            string key = textureName.Trim();

            if (_index.TryGetValue(key, out texture))
                return true;

            if (_fullyLoaded)
                return false;

            lock (_loadLock)
            {
                if (_index.TryGetValue(key, out texture))
                    return true;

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
                        return true;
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
                        return true;
                }

                _fullyLoaded = true;
            }

            return _index.TryGetValue(key, out texture);
        }

        private void IndexTextures(YtdFile ytd)
        {
            var items = ytd?.TextureDict?.Textures?.data_items;
            if (items == null) return;
            foreach (var tex in items)
            {
                if (tex != null && !string.IsNullOrWhiteSpace(tex.Name))
                    _index.TryAdd(tex.Name.Trim(), tex);
            }
        }
    }
}
