using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GTA5toMTA.Core.Config;
using GTA5toMTA.Core.Reporting;

namespace GTA5toMTA.Core.Pipeline
{
    public readonly struct BatchProgress
    {
        public int Completed { get; }
        public int Total { get; }
        public string CurrentAsset { get; }
        public AssetStatus LastStatus { get; }

        public BatchProgress(int completed, int total, string currentAsset, AssetStatus lastStatus)
        {
            Completed = completed;
            Total = total;
            CurrentAsset = currentAsset;
            LastStatus = lastStatus;
        }
    }

    public static class BatchConverter
    {
        public static BatchReport Run(
            string inputPath,
            string outputPath,
            ConversionConfig config,
            bool dryRun = false,
            Action<BatchProgress> onProgress = null)
            => Run(inputPath, outputPath, config, dryRun, onProgress, CancellationToken.None);

        /// <summary>
        /// Converts everything under <paramref name="inputPath"/>. Cancelling stops new jobs from starting; jobs already
        /// running finish, the cache (with its journal) and the reports are still written, and the next run resumes.
        /// </summary>
        public static BatchReport Run(
            string inputPath,
            string outputPath,
            ConversionConfig config,
            bool dryRun,
            Action<BatchProgress> onProgress,
            CancellationToken cancellationToken)
        {
            if (config == null) throw new ArgumentNullException(nameof(config));
            config.Validate();

            var previousMonitor = MemoryMonitor.Current.Value;
            var memBaseline = new MemoryReport.Baseline();
            using var monitor = new MemoryMonitor();
            MemoryMonitor.Current.Value = monitor;
            try
            {
                return RunCore(inputPath, outputPath, config, dryRun, onProgress, cancellationToken, monitor, memBaseline);
            }
            finally
            {
                MemoryMonitor.Current.Value = previousMonitor;
            }
        }

        private static BatchReport RunCore(
            string inputPath,
            string outputPath,
            ConversionConfig config,
            bool dryRun,
            Action<BatchProgress> onProgress,
            CancellationToken cancellationToken,
            MemoryMonitor monitor,
            MemoryReport.Baseline memBaseline)
        {
            var sw = Stopwatch.StartNew();
            var discovery = AssetDiscovery.DiscoverAll(inputPath, config);
            var jobs = discovery.Jobs;
            string fullOut = Path.GetFullPath(outputPath);
            string reportDir = Path.Combine(fullOut, "reports");
            string cachePath = Path.Combine(reportDir, ".gta5tomta-cache.json");

            SharedTexturePool sharedTextures = null;
            var extraYtds = (config.SharedYtdPaths ?? Array.Empty<string>())
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Select(p => Path.GetFullPath(p))
                .ToList();
            foreach (var missing in extraYtds.Where(p => !File.Exists(p)))
                throw new FileNotFoundException($"Shared YTD not found: {missing}", missing);

            if (config.ResolveSharedTextures && (discovery.LooseYtdPaths.Count > 0 || discovery.RpfYtdEntries.Count > 0 || extraYtds.Count > 0))
            {
                // Explicit shared YTDs (e.g. vehshare.ytd) are searched first, then every YTD found in the batch.
                sharedTextures = new SharedTexturePool(
                    extraYtds.Concat(discovery.LooseYtdPaths).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                    discovery.RpfYtdEntries);
            }

            var cache = config.EnableCache ? new ConversionCache(cachePath) : null;
            string configFp = config.ComputeFingerprint();

            var allReports = new ConcurrentBag<AssetReport>();
            foreach (var archFail in discovery.ArchiveFailures)
            {
                allReports.Add(archFail);
                if (!dryRun)
                    archFail.WriteToDisk(reportDir, $"rpf_{archFail.AssetName}");
            }

            // Input hashes of every job, up front: the YMAP merge depends on all of them.
            var jobHashes = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            Parallel.ForEach(jobs, new ParallelOptions { MaxDegreeOfParallelism = config.EffectiveThreadCount }, job =>
                jobHashes[job.JobId] = ComputeJobHash(job));

            bool cancelled = false;
            int ymapReportCount = 0;
            if (config.MergeYmapEntities && discovery.YmapSources.Count > 0 && !cancellationToken.IsCancellationRequested)
            {
                string ymapKey = "ymap:" + string.Join("+", discovery.YmapSources.Select(y => y.SourcePath).OrderBy(s => s, StringComparer.OrdinalIgnoreCase));
                string ymapHash = ComputeYmapSetHash(discovery, jobHashes, extraYtds);
                List<AssetReport> ymapReports;
                IEnumerable<string> consumed;
                if (cache != null && !dryRun && cache.TryGetUpToDate(ymapKey, ymapHash, configFp, out var hit))
                {
                    var cachedReport = new AssetReport
                    {
                        AssetName = config.FormatOutputName(YmapMapMerger.ComputeCombinedMapName(discovery.YmapSources)),
                        SourcePath = discovery.YmapSources[0].SourcePath,
                        Status = AssetStatus.SkippedCached,
                        YmapMergedChunk = true,
                        SelfCheckPassed = true
                    };
                    cachedReport.Logs.Add($"Skipped unchanged YMAP merge ({hit.OutputFiles.Count} output file(s); SHA-256 cache hit on every YMAP/YTYP and model input).");
                    ymapReports = new List<AssetReport> { cachedReport };
                    consumed = hit.ConsumedJobIds ?? new List<string>();
                }
                else
                {
                    var ymapResult = YmapMapMerger.ExecuteYmapMerges(discovery, fullOut, config, dryRun, sharedTextures);
                    ymapReports = ymapResult.Reports;
                    consumed = ymapResult.ConsumedJobIds;
                    if (cache != null && !dryRun && ymapReports.Count > 0 && ymapReports.All(r => r.Status == AssetStatus.Success))
                    {
                        var outputs = ymapReports.SelectMany(r => new[] { r.DffPath, r.TxdPath, r.ColPath, r.LodDffPath })
                            .Concat(ymapResult.ExtraOutputFiles)
                            .Where(p => !string.IsNullOrEmpty(p)).ToList();
                        cache.Record(ymapKey, new CacheEntry
                        {
                            InputHash = ymapHash,
                            ConfigFingerprint = configFp,
                            OutputFiles = outputs,
                            ConsumedJobIds = ymapResult.ConsumedJobIds.ToList()
                        });
                    }
                }
                ymapReportCount = ymapReports.Count;
                foreach (var r in ymapReports)
                    allReports.Add(r);

                var consumedSet = new HashSet<string>(consumed, StringComparer.OrdinalIgnoreCase);
                if (config.SkipMergedYmapArchetypes && consumedSet.Count > 0)
                    jobs = jobs.Where(j => !consumedSet.Contains(j.JobId)).ToList();
            }

            int completed = 0;
            int running = 0;
            long memLimit = config.MaxMemoryMB > 0 ? config.MaxMemoryMB * 1024L * 1024L : 0;
            int memoryWaits = 0;

            var parallelOpts = new ParallelOptions
            {
                MaxDegreeOfParallelism = config.EffectiveThreadCount,
                CancellationToken = cancellationToken
            };

            try
            {
            Parallel.ForEach(jobs, parallelOpts, job =>
            {
                string inputHash = jobHashes.TryGetValue(job.JobId, out var h) ? h : ComputeJobHash(job);

                if (cache != null && !dryRun && cache.IsUpToDate(job.JobId, inputHash, configFp))
                {
                    var cachedReport = new AssetReport
                    {
                        AssetName = config.FormatOutputName(job.BaseName),
                        SourcePath = job.PrimaryPath,
                        PairedYtdPath = job.PairedYtdPath,
                        PairedYbnPath = job.PairedYbnPath,
                        Status = AssetStatus.SkippedCached,
                        SelfCheckPassed = true
                    };
                    cachedReport.Logs.Add("Skipped unchanged asset (SHA-256 cache hit).");
                    allReports.Add(cachedReport);
                    int done = Interlocked.Increment(ref completed);
                    onProgress?.Invoke(new BatchProgress(done, jobs.Count, cachedReport.AssetName, AssetStatus.SkippedCached));
                    return;
                }

                // Memory gate: wait while over the limit and another job can still free memory by finishing.
                if (memLimit > 0)
                {
                    bool waited = false;
                    while (Environment.WorkingSet > memLimit && Volatile.Read(ref running) > 0 && !cancellationToken.IsCancellationRequested)
                    {
                        waited = true;
                        Thread.Sleep(50);
                    }
                    if (waited) Interlocked.Increment(ref memoryWaits);
                }
                if (cancellationToken.IsCancellationRequested) return;

                Interlocked.Increment(ref running);
                List<AssetReport> jobReports;
                MemoryStats mem;
                try
                {
                    using var scope = MemoryMonitor.Begin();
                    jobReports = SingleAssetConverter.ExecuteJob(job, fullOut, config, dryRun, sharedTextures);
                    mem = scope.Finish();
                }
                finally
                {
                    Interlocked.Decrement(ref running);
                }
                foreach (var r in jobReports)
                {
                    r.Memory ??= mem;
                    allReports.Add(r);
                }

                if (cache != null && !dryRun && jobReports.Count > 0 && jobReports.All(r => r.Status == AssetStatus.Success))
                {
                    var outputs = jobReports
                        .SelectMany(r => new[] { r.DffPath, r.TxdPath, r.ColPath })
                        .Where(p => !string.IsNullOrEmpty(p));
                    cache.Record(job.JobId, inputHash, configFp, outputs);
                }

                int doneCount = Interlocked.Increment(ref completed);
                var last = jobReports.LastOrDefault();
                onProgress?.Invoke(new BatchProgress(
                    doneCount,
                    jobs.Count,
                    last?.AssetName ?? job.BaseName,
                    last?.Status ?? AssetStatus.Failed));
            });
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
            }
            cancelled |= cancellationToken.IsCancellationRequested;

            if (cache != null && !dryRun)
            {
                cache.Save();
            }

            sw.Stop();
            var batchReport = new BatchReport
            {
                InputRoot = Path.GetFullPath(inputPath),
                OutputRoot = fullOut,
                DryRun = dryRun,
                Cancelled = cancelled,
                ResumedFromJournal = cache?.ResumedEntries ?? 0,
                MemoryWaits = memoryWaits,
                TotalJobs = jobs.Count + ymapReportCount + discovery.ArchiveFailures.Count,
                TotalElapsedMs = sw.Elapsed.TotalMilliseconds
            };
            if (cancelled)
                batchReport.NotStarted = Math.Max(0, jobs.Count - Volatile.Read(ref completed));

            foreach (var r in allReports.OrderBy(r => r.SourcePath, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.AssetName, StringComparer.OrdinalIgnoreCase))
            {
                batchReport.Assets.Add(r);
                switch (r.Status)
                {
                    case AssetStatus.Success:
                    case AssetStatus.DryRun:
                        batchReport.Succeeded++;
                        break;
                    case AssetStatus.SkippedCached:
                        batchReport.CachedSkipped++;
                        break;
                    case AssetStatus.SkippedProtected:
                        batchReport.ProtectedSkipped++;
                        break;
                    case AssetStatus.Failed:
                        batchReport.Failed++;
                        break;
                }
            }

            batchReport.MemoryReport = MemoryReport.Build(batchReport.Assets, memBaseline, monitor,
                config.EffectiveThreadCount, sw.Elapsed.TotalMilliseconds, config.MemoryWarnFileMB);
            if (!dryRun)
            {
                batchReport.WriteToDisk(reportDir);
                batchReport.MemoryReport.WriteToDisk(reportDir);
            }

            return batchReport;
        }

        internal static string ComputeJobHash(ConversionJob job)
        {
            return job.PrimaryRpfEntry != null
                ? ConversionCache.ComputeRpfJobHash(job)
                : ConversionCache.ComputeCompositeFileHash(
                    job.PrimaryPath,
                    job.PairedYtdPath,
                    job.PairedYbnPath,
                    job.PairedHiYftPath);
        }

        /// <summary>Hash of a YMAP merge's inputs: YMAP/YTYP files, every model job (any may be placed) and shared YTDs.</summary>
        internal static string ComputeYmapSetHash(DiscoveryResult discovery, IDictionary<string, string> jobHashes, IEnumerable<string> extraYtds)
        {
            var sb = new System.Text.StringBuilder();
            foreach (var src in discovery.YmapSources.Concat(discovery.YtypSources).OrderBy(s => s.SourcePath, StringComparer.OrdinalIgnoreCase))
            {
                sb.Append(src.SourcePath).Append('=');
                if (!string.IsNullOrEmpty(src.LooseFilePath) && File.Exists(src.LooseFilePath))
                    sb.Append(ConversionCache.ComputeCompositeFileHash(src.LooseFilePath));
                else if (!string.IsNullOrEmpty(src.ArchivePath) && File.Exists(src.ArchivePath))
                {
                    var fi = new FileInfo(src.ArchivePath);
                    sb.Append(fi.Length).Append(':').Append(fi.LastWriteTimeUtc.Ticks);
                }
                sb.Append(';');
            }
            foreach (var kv in jobHashes.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
                sb.Append(kv.Key).Append('=').Append(kv.Value).Append(';');
            foreach (var y in (extraYtds ?? Enumerable.Empty<string>()).OrderBy(s => s, StringComparer.OrdinalIgnoreCase))
                sb.Append(y).Append('=').Append(ConversionCache.ComputeCompositeFileHash(y)).Append(';');
            using var sha = System.Security.Cryptography.SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(sb.ToString()))).Replace("-", "").ToLowerInvariant();
        }
    }
}
