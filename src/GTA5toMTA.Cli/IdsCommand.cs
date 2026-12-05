using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using GTA5toMTA.Core.Pipeline;

namespace GTA5toMTA.Cli
{
    /// <summary>gta5tomta ids list | assign &lt;name&gt; &lt;id&gt; | free &lt;name&gt; | pool &lt;from&gt; &lt;to&gt; | check [--output dir]  [--registry file]</summary>
    public static class IdsCommand
    {
        public const string DefaultRegistryFile = "model_ids.json";

        public static int Run(string[] args)
        {
            var rest = new List<string>();
            string registryPath = DefaultRegistryFile;
            string outputDir = null;
            for (int i = 1; i < args.Length; i++)
            {
                if (string.Equals(args[i], "--registry", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) registryPath = args[++i].Trim('"');
                else if (string.Equals(args[i], "--output", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) outputDir = args[++i].Trim('"');
                else rest.Add(args[i]);
            }
            if (rest.Count == 0) return Usage();

            var reg = ModelIdRegistry.Load(registryPath);
            string sub = rest[0].ToLowerInvariant();
            try
            {
                switch (sub)
                {
                    case "list":
                        Console.WriteLine($"{registryPath}: {reg.Models.Count} model(s), pools {(reg.Pools.Count == 0 ? "none" : string.Join(", ", reg.Pools.Select(p => $"{p.From}-{p.To}")))}{(reg.RequestByDefault ? ", new names use engineRequestModel" : "")}");
                        foreach (var line in reg.ListLines()) Console.WriteLine("  " + line);
                        return 0;
                    case "assign":
                        if (rest.Count < 3 || !int.TryParse(rest[2], out int id)) return Usage();
                        reg.Pin(rest[1], id);
                        reg.Save(registryPath);
                        Console.WriteLine($"'{rest[1]}' -> {id} (pinned).");
                        return 0;
                    case "free":
                        if (rest.Count < 2) return Usage();
                        if (!reg.Free(rest[1])) { Console.Error.WriteLine($"'{rest[1]}' is not in {registryPath}."); return 1; }
                        reg.Save(registryPath);
                        Console.WriteLine($"'{rest[1]}' removed; its ID is free.");
                        return 0;
                    case "pool":
                        if (rest.Count < 3 || !int.TryParse(rest[1], out int from) || !int.TryParse(rest[2], out int to)) return Usage();
                        reg.Pools.Add(new ModelIdRegistry.Pool { From = from, To = to });
                        reg.Save(registryPath);
                        Console.WriteLine($"Pool {from}-{to} added.");
                        return 0;
                    case "check":
                    {
                        IEnumerable<string> names = outputDir != null ? NamesInOutput(outputDir) : null;
                        var (errors, warnings) = reg.Check(names);
                        foreach (var e in errors) Console.WriteLine("[ERROR] " + e);
                        foreach (var w in warnings) Console.WriteLine("[WARN] " + w);
                        Console.WriteLine(errors.Count == 0 ? $"OK: {reg.Models.Count} model(s), no ID conflicts." : $"{errors.Count} error(s).");
                        return errors.Count == 0 ? 0 : 2;
                    }
                    default:
                        return Usage();
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException || ex is ArgumentException)
            {
                Console.Error.WriteLine(ex.Message);
                return 1;
            }
        }

        /// <summary>Model names in the objects.json files of a conversion output.</summary>
        public static IEnumerable<string> NamesInOutput(string dir)
        {
            var names = new List<string>();
            foreach (var f in Directory.GetFiles(dir, "objects.json", SearchOption.AllDirectories))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(f));
                foreach (var o in doc.RootElement.GetProperty("objects").EnumerateArray())
                {
                    names.Add(o.GetProperty("name").GetString());
                    if (o.TryGetProperty("lodName", out var ln) && ln.ValueKind == JsonValueKind.String) names.Add(ln.GetString());
                }
            }
            return names;
        }

        private static int Usage()
        {
            Console.Error.WriteLine("Usage: gta5tomta ids list | assign <name> <id> | free <name> | pool <from> <to> | check [--output <dir>]  [--registry <file>] (default " + DefaultRegistryFile + ")");
            return 1;
        }
    }
}
