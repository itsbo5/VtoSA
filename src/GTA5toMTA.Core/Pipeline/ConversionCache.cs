using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace GTA5toMTA.Core.Pipeline
{
    public sealed class CacheEntry
    {
        public string InputHash { get; set; }
        public string ConfigFingerprint { get; set; }
        public List<string> OutputFiles { get; set; } = new List<string>();
        /// <summary>Extra data a cached step needs on a cache hit (YMAP merge: the job ids it consumed).</summary>
        public List<string> ConsumedJobIds { get; set; }
        /// <summary>Report files (.report.json) to reuse on a cache hit.</summary>
        public List<string> ReportFiles { get; set; }
    }

    /// <summary>
    /// Output cache keyed by job id + input hash + config fingerprint. Every Record is also appended to a journal
    /// (one JSON line, flushed) so a batch that is killed or cancelled keeps the jobs it finished: the next run loads
    /// the cache, replays the journal and skips them. Save() compacts both into the cache file (atomic replace).
    /// </summary>
    public sealed class ConversionCache
    {
        private readonly string _cacheFilePath;
        private readonly string _journalPath;
        private readonly ConcurrentDictionary<string, CacheEntry> _entries;
        private readonly object _ioLock = new object();
        private StreamWriter _journal;

        public ConversionCache(string cacheFilePath)
        {
            _cacheFilePath = cacheFilePath;
            _journalPath = cacheFilePath + ".journal";
            _entries = new ConcurrentDictionary<string, CacheEntry>(StringComparer.OrdinalIgnoreCase);
            Load();
        }

        /// <summary>Entries recovered from the journal of an interrupted run.</summary>
        public int ResumedEntries { get; private set; }
        public int Count => _entries.Count;
        public string JournalPath => _journalPath;

        private sealed class JournalLine
        {
            public string JobId { get; set; }
            public CacheEntry Entry { get; set; }
        }

        private void Load()
        {
            if (File.Exists(_cacheFilePath))
            {
                try
                {
                    var json = File.ReadAllText(_cacheFilePath);
                    var loaded = JsonSerializer.Deserialize<Dictionary<string, CacheEntry>>(json);
                    if (loaded != null)
                    {
                        foreach (var kv in loaded)
                            _entries[kv.Key] = kv.Value;
                    }
                }
                catch
                {
                    // Corrupt cache file is safely ignored and rebuilt
                }
            }

            if (File.Exists(_journalPath))
            {
                foreach (var line in File.ReadLines(_journalPath))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    try
                    {
                        var jl = JsonSerializer.Deserialize<JournalLine>(line);
                        if (jl?.JobId == null || jl.Entry == null) continue;
                        _entries[jl.JobId] = jl.Entry;
                        ResumedEntries++;
                    }
                    catch
                    {
                        // a line cut short by a kill: everything before it is still good
                    }
                }
            }
        }

        public bool IsUpToDate(string jobId, string inputHash, string configFingerprint)
            => TryGetUpToDate(jobId, inputHash, configFingerprint, out _);

        public bool TryGetUpToDate(string jobId, string inputHash, string configFingerprint, out CacheEntry entry)
        {
            if (!_entries.TryGetValue(jobId, out entry)) return false;
            if (!string.Equals(entry.InputHash, inputHash, StringComparison.Ordinal)) return false;
            if (!string.Equals(entry.ConfigFingerprint, configFingerprint, StringComparison.Ordinal)) return false;
            if (entry.OutputFiles == null || entry.OutputFiles.Count == 0) return false;
            return entry.OutputFiles.All(File.Exists);
        }

        public void Record(string jobId, string inputHash, string configFingerprint, IEnumerable<string> outputFiles)
            => Record(jobId, new CacheEntry
            {
                InputHash = inputHash,
                ConfigFingerprint = configFingerprint,
                OutputFiles = outputFiles?.ToList() ?? new List<string>()
            });

        public void Record(string jobId, CacheEntry entry)
        {
            entry.OutputFiles = (entry.OutputFiles ?? new List<string>())
                .Where(f => !string.IsNullOrEmpty(f)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            _entries[jobId] = entry;
            AppendJournal(jobId, entry);
        }

        private void AppendJournal(string jobId, CacheEntry entry)
        {
            try
            {
                lock (_ioLock)
                {
                    if (_journal == null)
                    {
                        var dir = Path.GetDirectoryName(_journalPath);
                        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                        _journal = new StreamWriter(new FileStream(_journalPath, FileMode.Append, FileAccess.Write, FileShare.Read), new UTF8Encoding(false));
                    }
                    _journal.WriteLine(JsonSerializer.Serialize(new JournalLine { JobId = jobId, Entry = entry }));
                    _journal.Flush();
                }
            }
            catch
            {
                // the journal only speeds up a resume; the final Save still records everything
            }
        }

        /// <summary>Writes the whole cache (temp file + replace) and removes the journal.</summary>
        public void Save()
        {
            lock (_ioLock)
            {
                var dir = Path.GetDirectoryName(_cacheFilePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var snapshot = _entries.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
                var json = JsonSerializer.Serialize(snapshot, new JsonSerializerOptions { WriteIndented = true });
                string tmp = _cacheFilePath + ".tmp";
                File.WriteAllText(tmp, json);
                File.Move(tmp, _cacheFilePath, true);
                _journal?.Dispose();
                _journal = null;
                if (File.Exists(_journalPath)) File.Delete(_journalPath);
            }
        }

        /// <summary>Closes the journal file without compacting it (the state a killed batch leaves). A later Record reopens it.</summary>
        public void CloseJournal()
        {
            lock (_ioLock)
            {
                _journal?.Dispose();
                _journal = null;
            }
        }

        public static string ComputeRpfJobHash(ConversionJob job)
        {
            using var sha = SHA256.Create();
            string archivePart = !string.IsNullOrEmpty(job.ArchivePath) && File.Exists(job.ArchivePath)
                ? $"{new FileInfo(job.ArchivePath).Length}:{new FileInfo(job.ArchivePath).LastWriteTimeUtc.Ticks}"
                : "none";
            string raw = $"{archivePart}|{job.JobId}|{job.PrimaryRpfEntry?.FileSize}|{job.PairedYtdRpfEntry?.FileSize}|{job.PairedYbnRpfEntry?.FileSize}";
            var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(raw));
            return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
        }

        public static string ComputeCompositeFileHash(params string[] paths)
        {
            using var sha = SHA256.Create();
            var sb = new StringBuilder();
            foreach (var p in paths.Where(x => !string.IsNullOrEmpty(x) && File.Exists(x)))
            {
                using var fs = File.OpenRead(p);
                var hash = sha.ComputeHash(fs);
                sb.Append(Path.GetFileName(p).ToLowerInvariant());
                sb.Append(':');
                sb.Append(BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant());
                sb.Append(';');
            }
            var finalBytes = sha.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString()));
            return BitConverter.ToString(finalBytes).Replace("-", "").ToLowerInvariant();
        }
    }
}
