using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GTA5toMTA.Core.Pipeline
{
    /// <summary>
    /// Persistent model name -> MTA model ID table (JSON). Names keep their ID across conversions; new names take the
    /// lowest free ID of the pools, or "request" (engineRequestModel at runtime) when there are no pools or
    /// RequestByDefault is set. An ID is never given to two names: pinning a used ID is an error, and Check() reports
    /// duplicates in a hand-edited file.
    /// </summary>
    public sealed class ModelIdRegistry
    {
        public sealed class Pool
        {
            public int From { get; set; }
            public int To { get; set; }
            public bool Contains(int id) => id >= From && id <= To;
        }

        public sealed class Entry
        {
            /// <summary>Fixed model ID (engineReplaceModel on it); null = engineRequestModel at runtime.</summary>
            public int? Id { get; set; }
            /// <summary>Set by "ids assign" / by hand; kept even if outside the pools.</summary>
            public bool Pinned { get; set; }
        }

        public const int RequestedSentinel = -1;
        public const int MaxModelId = 19999;

        public List<Pool> Pools { get; set; } = new List<Pool>();
        public bool RequestByDefault { get; set; }
        public SortedDictionary<string, Entry> Models { get; set; } = new SortedDictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);

        [JsonIgnore] public string Path { get; private set; }

        private static readonly JsonSerializerOptions JsonOpts = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };

        public static ModelIdRegistry Load(string path)
        {
            ModelIdRegistry r;
            if (File.Exists(path))
            {
                r = JsonSerializer.Deserialize<ModelIdRegistry>(File.ReadAllText(path), JsonOpts) ?? new ModelIdRegistry();
                var models = new SortedDictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
                foreach (var kv in r.Models ?? new SortedDictionary<string, Entry>()) models[kv.Key] = kv.Value ?? new Entry();
                r.Models = models;
                r.Pools ??= new List<Pool>();
            }
            else r = new ModelIdRegistry();
            r.Path = path;
            return r;
        }

        public void Save(string path = null)
        {
            path ??= Path;
            if (string.IsNullOrEmpty(path)) throw new InvalidOperationException("No registry path.");
            string dir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(path, JsonSerializer.Serialize(this, JsonOpts), new UTF8Encoding(false));
            Path = path;
        }

        public string OwnerOf(int id) => Models.FirstOrDefault(kv => kv.Value.Id == id).Key;

        /// <summary>The ID of <paramref name="name"/>, assigning one if new. Null = engineRequestModel.</summary>
        public int? Assign(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("empty model name");
            if (Models.TryGetValue(name, out var e)) return e.Id;
            if (RequestByDefault || Pools.Count == 0)
            {
                Models[name] = new Entry();
                return null;
            }
            var used = new HashSet<int>(Models.Values.Where(v => v.Id.HasValue).Select(v => v.Id.Value));
            foreach (var p in Pools)
                for (int id = p.From; id <= p.To; id++)
                    if (!used.Contains(id))
                    {
                        Models[name] = new Entry { Id = id };
                        return id;
                    }
            throw new InvalidOperationException(
                $"Model ID pools are full ({string.Join(", ", Pools.Select(p => $"{p.From}-{p.To}"))}, {used.Count} IDs used); cannot give '{name}' an ID. Add a pool, free unused names (ids free), or set RequestByDefault.");
        }

        /// <summary>Pins <paramref name="name"/> to <paramref name="id"/>; fails if another name has it.</summary>
        public void Pin(string name, int id)
        {
            if (id < 0 || id > MaxModelId) throw new ArgumentOutOfRangeException(nameof(id), $"model ID {id} is outside 0..{MaxModelId}");
            string owner = OwnerOf(id);
            if (owner != null && !string.Equals(owner, name, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Model ID {id} already belongs to '{owner}'. Free it first (ids free {owner}).");
            Models[name] = new Entry { Id = id, Pinned = true };
        }

        public bool Free(string name) => Models.Remove(name);

        /// <summary>Errors (duplicates, invalid IDs) and warnings (outside pools, SA vehicle range, unused names).</summary>
        public (List<string> Errors, List<string> Warnings) Check(IEnumerable<string> namesInOutput = null)
        {
            var errors = new List<string>();
            var warnings = new List<string>();
            foreach (var g in Models.Where(kv => kv.Value.Id.HasValue).GroupBy(kv => kv.Value.Id.Value).Where(g => g.Count() > 1))
                errors.Add($"Model ID {g.Key} is used by {g.Count()} names: {string.Join(", ", g.Select(kv => kv.Key))}.");
            foreach (var kv in Models.Where(kv => kv.Value.Id.HasValue))
            {
                int id = kv.Value.Id.Value;
                if (id < 0 || id > MaxModelId) errors.Add($"'{kv.Key}': model ID {id} is outside 0..{MaxModelId}.");
                else if (id >= 400 && id <= 611) warnings.Add($"'{kv.Key}': model ID {id} is an SA vehicle model; replacing it with an object will break that vehicle.");
                else if (Pools.Count > 0 && !Pools.Any(p => p.Contains(id)))
                    warnings.Add($"'{kv.Key}': model ID {id} is outside the pools{(kv.Value.Pinned ? " (pinned)" : "")}; engineReplaceModel replaces the stock SA model with that ID everywhere it is used.");
            }
            for (int i = 0; i < Pools.Count; i++)
            {
                if (Pools[i].From > Pools[i].To) errors.Add($"Pool {Pools[i].From}-{Pools[i].To} is empty (from > to).");
                for (int j = i + 1; j < Pools.Count; j++)
                    if (Pools[i].From <= Pools[j].To && Pools[j].From <= Pools[i].To)
                        warnings.Add($"Pools {Pools[i].From}-{Pools[i].To} and {Pools[j].From}-{Pools[j].To} overlap.");
            }
            if (namesInOutput != null)
            {
                var present = new HashSet<string>(namesInOutput, StringComparer.OrdinalIgnoreCase);
                foreach (var name in Models.Keys.Where(n => !present.Contains(n)))
                    warnings.Add($"'{name}' is in the registry but not in the output (stale; ids free {name}).");
            }
            return (errors, warnings);
        }

        public IEnumerable<string> ListLines() => Models.Select(kv =>
            $"{(kv.Value.Id.HasValue ? kv.Value.Id.Value.ToString() : "request"),-8} {kv.Key}{(kv.Value.Pinned ? "  (pinned)" : "")}");
    }
}
