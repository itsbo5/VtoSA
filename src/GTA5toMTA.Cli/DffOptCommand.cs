using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using GTA5toMTA.Core.DffOpt;

namespace GTA5toMTA.Cli
{
    /// <summary>The dffopt, txdopt and dump-dffopt-profile commands.</summary>
    internal static class DffOptCommand
    {
        private static void DffOptUsage()
        {
            Console.WriteLine("Usage: gta5tomta dffopt <file.dff|folder>... -o <output folder> [options]");
            Console.WriteLine("  Writes smaller copies of the DFFs; the originals are never modified. Folders are scanned recursively.");
            Console.WriteLine("  --preset lossless|light|medium|heavy|<ratio>   simplification: off (default), 85%, 60%, 35% of triangles, or e.g. 0.5 / 50%");
            Console.WriteLine("  --triangles N             total triangle target for the parts that may be simplified");
            Console.WriteLine("  --profile auto|vehicle|map|prop|ped|<file.json>   default auto (by model: vehicle frames, skin = ped, else map)");
            Console.WriteLine("  --remove-hidden           remove faces enclosed by opaque geometry (off by default)");
            Console.WriteLine("  --primitives auto|keep|list|strip                 BinMesh primitive type (auto: strips except skinned peds)");
            Console.WriteLine("  --no-cleanup  --no-weld  --no-index  --no-trim     turn single steps off");
            Console.WriteLine("  --force-lossy-skinned     allow lossy steps on skinned (ped) models");
            Console.WriteLine("  --txd <file.txd>          TXD for texture hints and opacity (default: <name>.txd next to each DFF)");
            Console.WriteLine("  --preview                 also write <name>.original.obj, <name>.optimized.obj and <name>.compare.png");
            Console.WriteLine("  --dry-run                 report the savings per step; write nothing");
            Console.WriteLine("  --threads N               files processed in parallel (default: all cores)");
            Console.WriteLine("  Reports: <output>/dffopt-report.json and dffopt-report.txt. Exit code 1 when any file failed, 2 when cancelled.");
        }

        public static int RunDffOpt(string[] args)
        {
            var o = new DffOptBatchOptions();
            try
            {
                for (int i = 1; i < args.Length; i++)
                {
                    string a = args[i];
                    string Next()
                    {
                        if (i + 1 >= args.Length) throw new ArgumentException($"Missing value after {a}.");
                        return args[++i].Trim('"');
                    }
                    switch (a.ToLowerInvariant())
                    {
                        case "-h": case "--help": DffOptUsage(); return 0;
                        case "-o": case "--output": o.OutputFolder = Next(); break;
                        case "--preset":
                            o.Request.Preset = Next();
                            DffOptProfile.BuiltIn("prop").ApplyPreset(o.Request.Preset); // fail fast on a bad preset
                            break;
                        case "--triangles":
                            if (!int.TryParse(Next(), out int tris) || tris <= 0) throw new ArgumentException("--triangles expects a positive number.");
                            o.Request.TargetTriangles = tris;
                            break;
                        case "--profile":
                        {
                            string p = Next();
                            if (p.Equals("auto", StringComparison.OrdinalIgnoreCase) || DffOptProfile.BuiltInNames.Contains(p.ToLowerInvariant()))
                                o.Request.ProfileName = p.ToLowerInvariant();
                            else
                            {
                                o.Request.ProfileJson = File.ReadAllText(p);
                                o.Request.ProfileSource = p;
                                DffOptProfile.Parse(o.Request.ProfileJson, p); // validated at startup
                            }
                            break;
                        }
                        case "--remove-hidden": o.Request.RemoveHiddenFaces = true; break;
                        case "--primitives":
                            if (!Enum.TryParse<PrimitiveMode>(Next(), true, out var pm)) throw new ArgumentException("--primitives expects auto, keep, list or strip.");
                            o.Request.Primitives = pm;
                            break;
                        case "--no-cleanup": o.Request.DisabledSteps.Add("cleanup"); break;
                        case "--no-weld": o.Request.DisabledSteps.Add("weld"); break;
                        case "--no-index": o.Request.DisabledSteps.Add("index"); break;
                        case "--no-trim": o.Request.DisabledSteps.Add("trim"); break;
                        case "--force-lossy-skinned": o.Request.ForceLossyOnSkinned = true; break;
                        case "--txd": o.TxdPath = Next(); break;
                        case "--preview": o.Preview = true; break;
                        case "--dry-run": o.DryRun = true; break;
                        case "--threads":
                            if (!int.TryParse(Next(), out int th) || th < 0) throw new ArgumentException("--threads expects a number.");
                            o.Threads = th;
                            break;
                        default:
                            if (a.StartsWith("-")) throw new ArgumentException($"Unknown option '{a}' (see gta5tomta dffopt --help).");
                            o.Inputs.Add(a.Trim('"'));
                            break;
                    }
                }
                if (o.Inputs.Count == 0) throw new ArgumentException("No input DFF or folder given.");
                if (!o.DryRun && string.IsNullOrWhiteSpace(o.OutputFolder)) throw new ArgumentException("An output folder is required: -o <folder> (or use --dry-run).");
                // never write next to an input file under the same name
                foreach (var inp in o.Inputs)
                    if (!o.DryRun && File.Exists(inp) && string.Equals(Path.GetFullPath(Path.GetDirectoryName(Path.GetFullPath(inp))), Path.GetFullPath(o.OutputFolder).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
                        throw new ArgumentException($"The output folder holds the input '{Path.GetFileName(inp)}'; choose another folder so the original is not overwritten.");
                if (!string.IsNullOrEmpty(o.TxdPath) && !File.Exists(o.TxdPath)) throw new FileNotFoundException($"TXD not found: {o.TxdPath}");
            }
            catch (Exception ex) when (ex is ArgumentException || ex is IOException || ex is InvalidDataException)
            {
                Console.Error.WriteLine(ex.Message);
                return 1;
            }

            using var cts = new CancellationTokenSource();
            ConsoleCancelEventHandler onCancel = (s, e) => { if (!cts.IsCancellationRequested) { e.Cancel = true; cts.Cancel(); Console.Error.WriteLine("Cancelling after the running files..."); } };
            Console.CancelKeyPress += onCancel;
            DffOptBatchReport report;
            try
            {
                var progress = new SyncProgress(p => Console.WriteLine($"[{p.Done}/{p.Total}] {p.Status,-9} {p.File}"));
                report = DffOptBatch.RunAsync(o, progress, cts.Token).GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is ArgumentException || ex is IOException || ex is InvalidDataException)
            {
                Console.Error.WriteLine(ex.Message);
                return 1;
            }
            finally { Console.CancelKeyPress -= onCancel; }

            Console.WriteLine();
            Console.Write(DffOptBatch.ToText(report));
            if (!o.DryRun) Console.WriteLine($"Reports: {Path.Combine(report.OutputFolder, "dffopt-report.json")} and dffopt-report.txt");
            return report.Failed > 0 ? 1 : report.Cancelled ? 2 : 0;
        }

        public static int RunTxdOpt(string[] args)
        {
            var inputs = new List<string>();
            string output = null;
            int max = 1024;
            bool compress = true, dry = false;
            try
            {
                for (int i = 1; i < args.Length; i++)
                {
                    string a = args[i];
                    switch (a.ToLowerInvariant())
                    {
                        case "-h": case "--help":
                            Console.WriteLine("Usage: gta5tomta txdopt <file.txd|folder>... -o <output folder> [--max-size 1024] [--keep-uncompressed] [--dry-run]");
                            Console.WriteLine("  Halves textures larger than --max-size and turns uncompressed textures into DXT1 (opaque) / DXT5 (alpha).");
                            Console.WriteLine("  Texture names, flags and mip presence are kept; palettes and unknown formats are copied unchanged.");
                            return 0;
                        case "-o": case "--output": output = args[++i]; break;
                        case "--max-size":
                            if (i + 1 >= args.Length || !int.TryParse(args[++i], out max) || max < 16 || max > 4096) throw new ArgumentException("--max-size expects 16..4096.");
                            break;
                        case "--keep-uncompressed": compress = false; break;
                        case "--dry-run": dry = true; break;
                        default:
                            if (a.StartsWith("-")) throw new ArgumentException($"Unknown option '{a}'.");
                            inputs.Add(a);
                            break;
                    }
                }
                if (inputs.Count == 0) throw new ArgumentException("No input TXD given.");
                if (!dry && output == null) throw new ArgumentException("An output folder is required: -o <folder> (or use --dry-run).");
            }
            catch (ArgumentException ex) { Console.Error.WriteLine(ex.Message); return 1; }

            var files = new List<(string Path, string Rel)>();
            foreach (var inp in inputs)
            {
                if (File.Exists(inp)) files.Add((Path.GetFullPath(inp), Path.GetFileName(inp)));
                else if (Directory.Exists(inp)) foreach (var f in Directory.EnumerateFiles(inp, "*.txd", SearchOption.AllDirectories)) files.Add((f, Path.GetRelativePath(inp, f)));
                else { Console.Error.WriteLine($"Input not found: {inp}"); return 1; }
            }
            int failed = 0;
            long before = 0, after = 0;
            var reports = new List<TxdOptReport>();
            foreach (var (path, rel) in files)
            {
                var r = new TxdOptReport { File = rel };
                reports.Add(r);
                try
                {
                    var bytes = File.ReadAllBytes(path);
                    var outBytes = TxdOptimizer.Optimize(bytes, max, compress, r);
                    if (outBytes.Length >= bytes.Length) { r.Status = "Unchanged"; r.SizeAfter = bytes.Length; }
                    else if (dry) r.Status = "DryRun";
                    else
                    {
                        string op = Path.GetFullPath(Path.Combine(output, rel));
                        if (string.Equals(op, path, StringComparison.OrdinalIgnoreCase)) throw new IOException("the output path is the input file; originals are never overwritten");
                        Directory.CreateDirectory(Path.GetDirectoryName(op));
                        File.WriteAllBytes(op, outBytes);
                        r.Output = op;
                        r.Status = "Optimized";
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is InvalidDataException)
                {
                    r.Status = "Failed"; r.Reason = ex.Message; r.SizeAfter = r.SizeBefore; failed++;
                }
                before += r.SizeBefore; after += r.SizeAfter;
                Console.WriteLine($"== {rel}: {r.Status}{(r.Reason != null ? " (" + r.Reason + ")" : "")} {DffOptBatch.Kb(r.SizeBefore)} -> {DffOptBatch.Kb(r.SizeAfter)} ({r.SavedPercent:0.#}% saved)");
                foreach (var t in r.Textures.Where(t => t.Action != "kept")) Console.WriteLine($"   {t.Name}: {t.Before} -> {t.After}: {t.Action}");
                foreach (var c in r.Checks) Console.WriteLine($"   [ok] {c}");
            }
            Console.WriteLine($"Total {DffOptBatch.Kb(before)} -> {DffOptBatch.Kb(after)}; {failed} failed");
            if (!dry && output != null)
            {
                Directory.CreateDirectory(output);
                File.WriteAllText(Path.Combine(output, "txdopt-report.json"), DffOptBatch.ToJson(reports));
            }
            return failed > 0 ? 1 : 0;
        }

        public static int DumpProfile(string[] args)
        {
            if (args.Length < 3)
            {
                Console.Error.WriteLine("Usage: gta5tomta dump-dffopt-profile <vehicle|map|prop|ped> <file.json>");
                return 1;
            }
            try
            {
                File.WriteAllText(args[2], DffOptProfile.BuiltIn(args[1]).ToJson());
                Console.WriteLine($"Wrote the {args[1]} dffopt profile to {Path.GetFullPath(args[2])}");
                return 0;
            }
            catch (InvalidDataException ex) { Console.Error.WriteLine(ex.Message); return 1; }
        }

        /// <summary>IProgress that reports on the calling thread immediately (Progress&lt;T&gt; posts to the thread pool).</summary>
        private sealed class SyncProgress : IProgress<DffOptProgress>
        {
            private readonly Action<DffOptProgress> _a;
            private readonly object _lock = new object();
            public SyncProgress(Action<DffOptProgress> a) { _a = a; }
            public void Report(DffOptProgress value) { lock (_lock) _a(value); }
        }
    }
}
