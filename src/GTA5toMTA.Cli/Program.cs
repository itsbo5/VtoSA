using System;
using System.IO;
using System.Linq;
using GTA5toMTA.Core.Config;
using GTA5toMTA.Core.Pipeline;
using GTA5toMTA.Core.Reporting;

namespace GTA5toMTA.Cli
{
    public static class Program
    {
        public static int Main(string[] args)
        {
            bool ownHelp = args != null && args.Length > 0 && (string.Equals(args[0], "dffopt", StringComparison.OrdinalIgnoreCase) || string.Equals(args[0], "txdopt", StringComparison.OrdinalIgnoreCase));
            if (args != null && args.Length > 0 && !ownHelp && HasFlag(args, "-h", "--help"))
            {
                PrintUsage();
                return 0;
            }

            bool interactiveLaunch = false;
            string inputPath = null;
            string outputPath = null;
            string configPath = null;
            bool dryRun = false;
            string vehicleProfile = null;
            var sharedYtds = new System.Collections.Generic.List<string>();
            bool debugPreview = false;
            string decimate = null;
            string alphaFormat = null;
            string lightPresets = null;
            string idRegistry = null;
            string clusterPreset = null;
            var stage4Flags = new System.Collections.Generic.HashSet<string>();
            var numericOptions = new System.Collections.Generic.Dictionary<string, double>();

            if (args == null || args.Length == 0)
            {
                if (Console.IsInputRedirected)
                {
                    PrintUsage();
                    return 1;
                }

                interactiveLaunch = true;
                if (!PromptInteractive(out inputPath, out outputPath, out configPath, out dryRun))
                {
                    WaitBeforeExit();
                    return 1;
                }
            }
            else if (args.Length == 1 && !string.Equals(args[0], "convert", StringComparison.OrdinalIgnoreCase) && !args[0].StartsWith("-"))
            {
                // Support dragging & dropping a folder or file onto gta5tomta.exe
                interactiveLaunch = true;
                inputPath = StripQuotes(args[0]);
                outputPath = DefaultOutputPath(inputPath);
            }
            else if (string.Equals(args[0], "dump-profile", StringComparison.OrdinalIgnoreCase))
            {
                if (args.Length < 2)
                {
                    Console.Error.WriteLine("Usage: gta5tomta dump-profile <file.json>");
                    return 1;
                }
                File.WriteAllText(StripQuotes(args[1]), GTA5toMTA.Core.Vehicles.VehicleProfile.Default.ToJson());
                Console.WriteLine($"Wrote default vehicle profile to {Path.GetFullPath(StripQuotes(args[1]))}");
                return 0;
            }
            else if (string.Equals(args[0], "check-profile", StringComparison.OrdinalIgnoreCase))
            {
                if (args.Length < 2)
                {
                    Console.Error.WriteLine("Usage: gta5tomta check-profile <file.json>");
                    return 1;
                }
                try
                {
                    var prof = GTA5toMTA.Core.Vehicles.VehicleProfile.Load(StripQuotes(args[1]));
                    foreach (var line in GTA5toMTA.Core.Vehicles.VehicleProfile.DescribeChanges(prof))
                        Console.WriteLine(line);
                    return 0;
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine(ex.Message);
                    return 1;
                }
            }
            else if (string.Equals(args[0], "dffopt", StringComparison.OrdinalIgnoreCase))
            {
                return DffOptCommand.RunDffOpt(args);
            }
            else if (string.Equals(args[0], "txdopt", StringComparison.OrdinalIgnoreCase))
            {
                return DffOptCommand.RunTxdOpt(args);
            }
            else if (string.Equals(args[0], "ids", StringComparison.OrdinalIgnoreCase))
            {
                return IdsCommand.Run(args);
            }
            else if (string.Equals(args[0], "dump-dffopt-profile", StringComparison.OrdinalIgnoreCase))
            {
                return DffOptCommand.DumpProfile(args);
            }
            else if (string.Equals(args[0], "dump-light-presets", StringComparison.OrdinalIgnoreCase))
            {
                if (args.Length < 2)
                {
                    Console.Error.WriteLine("Usage: gta5tomta dump-light-presets <file.json>");
                    return 1;
                }
                File.WriteAllText(StripQuotes(args[1]), GTA5toMTA.Core.Lighting.LightPresetTable.CreateDefault().ToJson());
                Console.WriteLine($"Wrote built-in light presets to {Path.GetFullPath(StripQuotes(args[1]))}");
                return 0;
            }
            else
            {
                if (!string.Equals(args[0], "convert", StringComparison.OrdinalIgnoreCase))
                {
                    Console.Error.WriteLine($"Unknown command '{args[0]}'.");
                    PrintUsage();
                    return 1;
                }

                for (int i = 1; i < args.Length; i++)
                {
                    string arg = args[i];
                    if (string.Equals(arg, "--config", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(arg, "-c", StringComparison.OrdinalIgnoreCase))
                    {
                        if (i + 1 >= args.Length)
                        {
                            Console.Error.WriteLine("Missing path after --config.");
                            return 1;
                        }
                        configPath = StripQuotes(args[++i]);
                    }
                    else if (string.Equals(arg, "--dry-run", StringComparison.OrdinalIgnoreCase))
                    {
                        dryRun = true;
                    }
                    else if (string.Equals(arg, "--id-registry", StringComparison.OrdinalIgnoreCase))
                    {
                        if (i + 1 >= args.Length)
                        {
                            Console.Error.WriteLine("Missing path after --id-registry.");
                            return 1;
                        }
                        idRegistry = StripQuotes(args[++i]);
                    }
                    else if (string.Equals(arg, "--vehicle-profile", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(arg, "--shared-ytd", StringComparison.OrdinalIgnoreCase))
                    {
                        if (i + 1 >= args.Length)
                        {
                            Console.Error.WriteLine($"Missing path after {arg}.");
                            return 1;
                        }
                        string value = StripQuotes(args[++i]);
                        if (string.Equals(arg, "--vehicle-profile", StringComparison.OrdinalIgnoreCase))
                            vehicleProfile = value;
                        else
                            sharedYtds.Add(value);
                    }
                    else if (string.Equals(arg, "--decimate", StringComparison.OrdinalIgnoreCase))
                    {
                        if (i + 1 >= args.Length)
                        {
                            Console.Error.WriteLine("Missing value after --decimate (off|light|balanced|aggressive|<triangles>).");
                            return 1;
                        }
                        decimate = args[++i];
                    }
                    else if (string.Equals(arg, "--alpha-format", StringComparison.OrdinalIgnoreCase))
                    {
                        if (i + 1 >= args.Length)
                        {
                            Console.Error.WriteLine("Missing value after --alpha-format (dxt3|dxt5|8888).");
                            return 1;
                        }
                        alphaFormat = args[++i];
                    }
                    else if (string.Equals(arg, "--debug-preview", StringComparison.OrdinalIgnoreCase))
                    {
                        debugPreview = true;
                    }
                    else if (string.Equals(arg, "--hlsl", StringComparison.OrdinalIgnoreCase))
                    {
                        stage4Flags.Add("hlsl");
                    }
                    else if (string.Equals(arg, "--no-lod", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(arg, "--no-mta-resource", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(arg, "--no-light-bake", StringComparison.OrdinalIgnoreCase))
                    {
                        stage4Flags.Add(arg.ToLowerInvariant());
                    }
                    else if (string.Equals(arg, "--cluster", StringComparison.OrdinalIgnoreCase))
                    {
                        if (i + 1 >= args.Length || !Enum.TryParse(args[i + 1], true, out GTA5toMTA.Core.Config.YmapClusterPreset _))
                        {
                            Console.Error.WriteLine("--cluster expects auto|small|medium|large|manual.");
                            return 1;
                        }
                        clusterPreset = args[++i];
                    }
                    else if (string.Equals(arg, "--no-instancing", StringComparison.OrdinalIgnoreCase))
                    {
                        stage4Flags.Add("--no-instancing");
                    }
                    else if (string.Equals(arg, "--threads", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(arg, "--cluster-radius", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(arg, "--clusters", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(arg, "--max-memory", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(arg, "--memory-warn", StringComparison.OrdinalIgnoreCase))
                    {
                        if (i + 1 >= args.Length || !double.TryParse(args[i + 1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double num) || num < 0)
                        {
                            Console.Error.WriteLine($"{arg} expects a number (threads, MB).");
                            return 1;
                        }
                        i++;
                        numericOptions[arg.ToLowerInvariant()] = num;
                    }
                    else if (string.Equals(arg, "--no-cache", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(arg, "--allow-standins", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(arg, "--fidelity-obj", StringComparison.OrdinalIgnoreCase))
                    {
                        stage4Flags.Add(arg.ToLowerInvariant());
                    }
                    else if (string.Equals(arg, "--light-presets", StringComparison.OrdinalIgnoreCase))
                    {
                        if (i + 1 >= args.Length)
                        {
                            Console.Error.WriteLine("Missing path after --light-presets.");
                            return 1;
                        }
                        lightPresets = StripQuotes(args[++i]);
                    }
                    else if (arg.StartsWith("-"))
                    {
                        Console.Error.WriteLine($"Unknown option '{arg}'.");
                        return 1;
                    }
                    else if (inputPath == null)
                    {
                        inputPath = StripQuotes(arg);
                    }
                    else if (outputPath == null)
                    {
                        outputPath = StripQuotes(arg);
                    }
                    else
                    {
                        Console.Error.WriteLine($"Unexpected argument '{arg}'.");
                        return 1;
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(inputPath) || string.IsNullOrWhiteSpace(outputPath))
            {
                Console.Error.WriteLine("Both <input> and <output> paths are required.");
                PrintUsage();
                if (interactiveLaunch) WaitBeforeExit();
                return 1;
            }

            ConversionConfig config;
            try
            {
                config = string.IsNullOrEmpty(configPath)
                    ? new ConversionConfig()
                    : ConversionConfig.LoadFromFile(configPath);
                if (!string.IsNullOrEmpty(vehicleProfile))
                    config.VehicleProfilePath = vehicleProfile;
                if (sharedYtds.Count > 0)
                    config.SharedYtdPaths = (config.SharedYtdPaths ?? Array.Empty<string>()).Concat(sharedYtds).ToArray();
                if (debugPreview)
                    config.WriteDebugPreview = true;
                if (stage4Flags.Contains("hlsl")) config.WriteHlslPack = true;
                if (stage4Flags.Contains("--no-lod")) config.GenerateLodModels = false;
                if (stage4Flags.Contains("--no-mta-resource")) config.WriteMtaResource = false;
                if (stage4Flags.Contains("--no-light-bake")) config.EnableDayNightLighting = false;
                if (stage4Flags.Contains("--no-cache")) config.EnableCache = false;
                if (stage4Flags.Contains("--allow-standins")) config.AllowTextureStandIns = true;
                if (stage4Flags.Contains("--fidelity-obj")) config.WriteFidelityObj = true;
                if (idRegistry != null) config.ModelIdRegistryPath = idRegistry;
                if (clusterPreset != null) config.ClusterPreset = Enum.Parse<GTA5toMTA.Core.Config.YmapClusterPreset>(clusterPreset, true);
                if (stage4Flags.Contains("--no-instancing")) config.InstanceRepeatedProps = false;
                if (numericOptions.TryGetValue("--cluster-radius", out double nRad)) config.MaxChunkRadius = (float)nRad;
                if (numericOptions.TryGetValue("--clusters", out double nClusters))
                {
                    config.YmapMergeTargetChunks = Math.Max(1, (int)nClusters);
                    config.ClusterPreset = GTA5toMTA.Core.Config.YmapClusterPreset.Manual;
                }
                if (numericOptions.TryGetValue("--threads", out double nThreads)) config.MaxThreads = (int)nThreads;
                if (numericOptions.TryGetValue("--max-memory", out double nMem)) config.MaxMemoryMB = (int)nMem;
                if (numericOptions.TryGetValue("--memory-warn", out double nWarn)) config.MemoryWarnFileMB = nWarn;
                if (!string.IsNullOrEmpty(lightPresets))
                {
                    if (!File.Exists(lightPresets)) throw new FileNotFoundException($"Light presets file not found: {lightPresets}", lightPresets);
                    config.LightPresetsPath = lightPresets;
                }
                if (alphaFormat != null)
                {
                    string a = alphaFormat.Trim().ToLowerInvariant();
                    config.AlphaTextureFormat = a == "dxt3" ? AlphaTextureFormat.Dxt3
                        : a == "dxt5" ? AlphaTextureFormat.Dxt5
                        : a == "8888" || a == "rgba8888" ? AlphaTextureFormat.Rgba8888
                        : throw new ArgumentException($"--alpha-format expects dxt3, dxt5 or 8888, got '{alphaFormat}'.");
                }
                if (decimate != null)
                {
                    string dk = decimate.Trim().ToLowerInvariant();
                    if (dk.EndsWith("k") && int.TryParse(dk.Substring(0, dk.Length - 1), out int kTris) && kTris > 0)
                        config.VehicleTriangleBudget = kTris * 1000;   // 60k, 100k, 150k
                    else if (int.TryParse(decimate, out int tris) && tris > 0)
                        config.VehicleTriangleBudget = tris;
                    else if (Enum.TryParse<DecimationPreset>(decimate, true, out var preset) && !int.TryParse(decimate, out _))
                    {
                        config.VehicleDecimation = preset;
                        config.VehicleTriangleBudget = 0;
                    }
                    else
                        throw new ArgumentException($"--decimate expects off, 60k, 100k, 150k, light (150k), balanced (100k), aggressive (60k) or a triangle count, got '{decimate}'.");
                }
                if (!string.IsNullOrEmpty(config.VehicleProfilePath))
                    GTA5toMTA.Core.Vehicles.VehicleProfile.Load(config.VehicleProfilePath); // fail fast on a bad profile
                config.Validate();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Failed to load config: {ex.Message}");
                if (interactiveLaunch) WaitBeforeExit();
                return 1;
            }

            Console.WriteLine($"GTA5toMTA | Input: {Path.GetFullPath(inputPath)}");
            Console.WriteLine($"GTA5toMTA | Output: {Path.GetFullPath(outputPath)} | Threads: {config.EffectiveThreadCount} | DryRun: {dryRun}");

            object consoleLock = new object();
            bool interactiveConsole = !Console.IsOutputRedirected;

            // Ctrl+C: stop starting new jobs, let running ones finish, save the cache so the next run resumes.
            using var cts = new System.Threading.CancellationTokenSource();
            ConsoleCancelEventHandler onCancel = (s, e) =>
            {
                if (cts.IsCancellationRequested) return; // a second Ctrl+C kills the process
                e.Cancel = true;
                cts.Cancel();
                lock (consoleLock) Console.Error.WriteLine(Environment.NewLine + "Cancelling: finishing running jobs and saving the cache (Ctrl+C again to kill)...");
            };
            Console.CancelKeyPress += onCancel;

            BatchReport report;
            try
            {
                report = BatchConverter.Run(inputPath, outputPath, config, dryRun, p =>
                {
                    lock (consoleLock)
                    {
                        RenderProgress(p, interactiveConsole);
                    }
                }, cts.Token);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Fatal error: {ex.Message}");
                if (interactiveLaunch) WaitBeforeExit();
                return 1;
            }
            finally
            {
                Console.CancelKeyPress -= onCancel;
            }

            if (interactiveConsole && report.TotalJobs > 0)
                Console.WriteLine();

            Console.WriteLine(
                $"Done in {report.TotalElapsedMs / 1000.0:F2}s | Jobs={report.TotalJobs} | Succeeded={report.Succeeded} | Cached={report.CachedSkipped} | ProtectedSkipped={report.ProtectedSkipped} | Failed={report.Failed}");

            if (report.ResumedFromJournal > 0)
                Console.WriteLine($"Resumed: {report.ResumedFromJournal} finished job(s) recovered from the interrupted run's cache journal.");
            if (report.Cancelled)
                Console.WriteLine($"Cancelled: {report.NotStarted} job(s) not started. Run the same command again to resume.");
            if (report.MemoryReport != null)
            {
                var m = report.MemoryReport;
                Console.WriteLine($"Memory: converter peak {m.ProcessPeakWorkingSetMB} MB (allocated {m.TotalAllocatedMB} MB) | output {Math.Round(m.TotalOutputBytes / 1048576.0, 1)} MB" + (report.MemoryWaits > 0 ? $" | {report.MemoryWaits} job(s) waited for memory" : "") + (dryRun ? "" : " | reports/memory-report.txt"));
                foreach (var w in m.Warnings) Console.Error.WriteLine("[WARN] " + w);
            }

            // dry run: the vehicle simplification plan per part (nothing is written)
            if (dryRun)
                foreach (var asset in report.Assets)
                {
                    var plan = asset.Logs.Where(l => l.StartsWith("[plan] ", StringComparison.Ordinal)).ToList();
                    if (plan.Count == 0) continue;
                    Console.WriteLine($"Plan for {asset.AssetName}:");
                    foreach (var l in plan) Console.WriteLine("  " + l.Substring(7));
                    foreach (var w in asset.Warnings.Where(w => w.Contains("Simplification stopped") || w.Contains("_dam copies have"))) Console.WriteLine("  [WARN] " + w);
                }

            foreach (var asset in report.Assets)
            {
                if (asset.Status == AssetStatus.Failed || asset.Status == AssetStatus.SkippedProtected)
                {
                    Console.Error.WriteLine($"[{asset.Status}] {asset.AssetName} ({Path.GetFileName(asset.SourcePath)}): {string.Join("; ", asset.Errors)}");
                }
            }

            if (interactiveLaunch)
                WaitBeforeExit();

            return report.Failed > 0 ? 1 : (report.Cancelled ? 2 : 0);
        }

        private static bool PromptInteractive(out string inputPath, out string outputPath, out string configPath, out bool dryRun)
        {
            Console.WriteLine("=== GTA5toMTA Converter ===");
            Console.WriteLine("Tip: You can drag and drop a folder or file into this window, or run via CLI:");
            Console.WriteLine("  gta5tomta convert <input> <output> [--config config.json] [--dry-run]");
            Console.WriteLine();

            Console.Write("Input folder or file (.ydr/.ydd/.yft/.ytd/.ybn): ");
            inputPath = StripQuotes(Console.ReadLine());
            if (string.IsNullOrWhiteSpace(inputPath))
            {
                Console.Error.WriteLine("No input path provided.");
                outputPath = null;
                configPath = null;
                dryRun = false;
                return false;
            }

            string defaultOut = DefaultOutputPath(inputPath);
            Console.Write($"Output folder [{defaultOut}]: ");
            string outResp = StripQuotes(Console.ReadLine());
            outputPath = string.IsNullOrWhiteSpace(outResp) ? defaultOut : outResp;

            Console.Write("Config JSON path (optional, press Enter for defaults): ");
            string cfgResp = StripQuotes(Console.ReadLine());
            configPath = string.IsNullOrWhiteSpace(cfgResp) ? null : cfgResp;

            Console.Write("Dry run? (y/N): ");
            string dryResp = (Console.ReadLine() ?? string.Empty).Trim();
            dryRun = dryResp.Equals("y", StringComparison.OrdinalIgnoreCase) ||
                     dryResp.Equals("yes", StringComparison.OrdinalIgnoreCase);

            Console.WriteLine();
            return true;
        }

        private static string DefaultOutputPath(string inputPath)
        {
            string full = Path.GetFullPath(inputPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (File.Exists(full))
            {
                string dir = Path.GetDirectoryName(full) ?? ".";
                return Path.Combine(dir, Path.GetFileNameWithoutExtension(full) + "_mta");
            }
            return full + "_mta";
        }

        private static string StripQuotes(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return string.Empty;
            return value.Trim().Trim('"').Trim();
        }

        private static void WaitBeforeExit()
        {
            Console.WriteLine();
            Console.WriteLine("Press any key to exit...");
            try { Console.ReadKey(intercept: true); } catch { }
        }

        private static void RenderProgress(BatchProgress p, bool interactive)
        {
            if (p.Total <= 0) return;
            const int width = 28;
            double pct = (double)p.Completed / p.Total;
            int filled = Math.Min(width, (int)Math.Round(pct * width));
            string bar = new string('#', filled) + new string('-', width - filled);
            string line = $"[{bar}] {p.Completed}/{p.Total} ({pct * 100:F0}%) {p.LastStatus,-16} {p.CurrentAsset}";

            if (interactive)
            {
                int maxLen = Math.Max(40, Console.WindowWidth - 1);
                if (line.Length > maxLen) line = line.Substring(0, maxLen);
                Console.Write("\r" + line.PadRight(maxLen));
            }
            else
            {
                Console.WriteLine(line);
            }
        }

        private static bool HasFlag(string[] args, params string[] flags)
        {
            foreach (var a in args)
                foreach (var f in flags)
                    if (string.Equals(a, f, StringComparison.OrdinalIgnoreCase))
                        return true;
            return false;
        }

        private static void PrintUsage()
        {
            Console.WriteLine("Usage:");
            Console.WriteLine("  gta5tomta convert <input> <output> [--config config.json] [--dry-run]");
            Console.WriteLine("                    [--vehicle-profile profile.json] [--shared-ytd vehshare.ytd]... [--debug-preview]");
            Console.WriteLine("                    [--decimate off|light|balanced|aggressive|<triangles>]   vehicle budget, default off (source detail kept)");
            Console.WriteLine("                    [--fidelity-obj]   write each vehicle's source and output as OBJ (reports/) for comparison");
            Console.WriteLine("                    [--alpha-format dxt3|dxt5|8888]   format for textures with alpha, default dxt3");
            Console.WriteLine("                    [--light-presets presets.json] [--hlsl] [--no-lod] [--no-mta-resource] [--no-light-bake]");
            Console.WriteLine("                    [--threads N] [--max-memory MB] [--memory-warn MB] [--no-cache]");
            Console.WriteLine("                    [--allow-standins]   grey stand-ins for textures no dictionary has (default: the asset fails)");
            Console.WriteLine("                    [--id-registry model_ids.json]  fixed model IDs from a registry (default: engineRequestModel)");
            Console.WriteLine("                    [--cluster auto|small|medium|large|manual]  YMAP merge clusters (default auto: 1 / 2-3 / N by size)");
            Console.WriteLine("                    [--clusters N] [--cluster-radius M]  exact cluster count (manual) / max cluster radius in m (default 100)");
            Console.WriteLine("                    [--no-instancing]    merge doors and repeated props too (default: separate models, one per placement)");
            Console.WriteLine("  gta5tomta ids list | assign <name> <id> | free <name> | pool <from> <to> | check [--output <dir>] [--registry <file>]");
            Console.WriteLine("    Ctrl+C stops after the running jobs and saves the cache; run the same command again to resume.");
            Console.WriteLine("  gta5tomta dump-profile <file.json>   writes the default vehicle profile for editing");
            Console.WriteLine("  gta5tomta check-profile <file.json>  validates a profile and lists what it changes");
            Console.WriteLine("  gta5tomta dump-light-presets <file.json>   writes the built-in light presets for editing");
            Console.WriteLine("  gta5tomta dffopt <file.dff|folder>... -o <folder> [--preset lossless|light|medium|heavy|<ratio>] ...");
            Console.WriteLine("                    makes DFFs smaller; run 'gta5tomta dffopt --help' for every option");
            Console.WriteLine("  gta5tomta txdopt <file.txd|folder>... -o <folder> [--max-size 1024] [--keep-uncompressed] [--dry-run]");
            Console.WriteLine("  gta5tomta dump-dffopt-profile <vehicle|map|prop|ped> <file.json>   writes a dffopt profile for editing");
        }
    }
}
