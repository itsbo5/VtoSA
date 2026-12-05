using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GTA5toMTA.Core.DffOpt
{
    public enum DffModelKind { Auto, Vehicle, Map, Prop, Ped }
    /// <summary>Auto: strips for vehicles, map objects and props (as stock SA), lists for skinned peds.</summary>
    public enum PrimitiveMode { Auto, Keep, List, Strip }
    public enum NightColorTrim { Never, WhenSameAsDay, Always }
    public enum PrelitTrim { Never, WhenWhite, Always }
    public enum NormalTrim { Never, WhenPrelitOnly, Always }

    /// <summary>
    /// Settings of one dffopt run. The built-in profiles (vehicle, map, prop, ped) differ only in safe defaults; a JSON
    /// profile file starts from one of them ("Base") and overrides keys. Unknown keys and out-of-range values are errors.
    /// </summary>
    public sealed class DffOptProfile
    {
        public string Base { get; set; }
        public DffModelKind Kind { get; set; } = DffModelKind.Auto;

        // 1. lossless cleanup
        public bool Cleanup { get; set; } = true;
        public bool WeldVertices { get; set; } = true;
        /// <summary>0 = only exactly equal vertices merge (lossless).</summary>
        public float WeldPositionTolerance { get; set; }
        public float WeldNormalTolerance { get; set; }
        public float WeldUvTolerance { get; set; }
        public int WeldColorTolerance { get; set; }
        public bool RemoveDegenerateTriangles { get; set; } = true;
        public bool RemoveDuplicateTriangles { get; set; } = true;
        public bool MergeIdenticalMaterials { get; set; } = true;
        public bool RemoveUnusedMaterials { get; set; } = true;
        public bool DropEmptyGeometries { get; set; } = true;
        /// <summary>Drops plugin chunks that carry nothing: an empty Breakable plugin (value 0), empty top-level extensions.</summary>
        public bool DropEmptyPlugins { get; set; } = true;
        public bool DropTrailingPadding { get; set; } = true;

        // 2. index order and primitive type
        public bool OptimizeIndices { get; set; } = true;
        public PrimitiveMode Primitives { get; set; } = PrimitiveMode.Auto;

        // 3. data trimming
        public bool TrimData { get; set; } = true;
        public NightColorTrim NightColors { get; set; } = NightColorTrim.Never;
        public PrelitTrim Prelit { get; set; } = PrelitTrim.Never;
        /// <summary>Drop UV sets after the first when no material of the geometry uses a MatFX dual/UV-transform effect.</summary>
        public bool DropUnusedUvSets { get; set; } = true;
        public NormalTrim Normals { get; set; } = NormalTrim.Never;

        // 4. hidden geometry
        public bool RemoveHiddenFaces { get; set; }
        /// <summary>A face is hidden only if it is enclosed within this distance (metres) in every direction.</summary>
        public float HiddenMaxCavity { get; set; } = 1.0f;
        /// <summary>Count textured materials as opaque occluders when no TXD is found (textures may have cut-out alpha).</summary>
        public bool AssumeTexturesOpaque { get; set; }

        // 5. simplification
        /// <summary>Fraction of triangles kept on each geometry that may be simplified (1 = off).</summary>
        public double SimplifyRatio { get; set; } = 1.0;
        /// <summary>Total triangle target for the simplifiable geometries (0 = use SimplifyRatio).</summary>
        public int SimplifyTargetTriangles { get; set; }
        /// <summary>Frame name patterns that may be simplified (* wildcard, case-insensitive). Empty = every frame.</summary>
        public List<string> SimplifyFrames { get; set; } = new List<string>();
        /// <summary>Frame name patterns never simplified or merged.</summary>
        public List<string> ProtectFrames { get; set; } = new List<string>();
        public int MinTrianglesToSimplify { get; set; } = 100;
        /// <summary>Never move vertices of materials coloured with an SA vehicle light marker.</summary>
        public bool ProtectLightMaterials { get; set; } = true;
        /// <summary>Allow lossy steps (simplify, hidden faces, welding tolerance) on skinned models.</summary>
        public bool AllowLossyOnSkinned { get; set; }

        // validation
        /// <summary>Largest allowed surface deviation, as a fraction of the geometry's bounding-box diagonal.</summary>
        public double MaxDeviationRatio { get; set; } = 0.01;
        /// <summary>Largest allowed change of the model's bounding box, as a fraction of its diagonal.</summary>
        public double MaxBoundsChangeRatio { get; set; } = 0.01;

        // texture hint
        public int MaxTextureSize { get; set; } = 1024;

        public static readonly string[] BuiltInNames = { "vehicle", "map", "prop", "ped" };

        public static DffOptProfile BuiltIn(string name)
        {
            var p = new DffOptProfile { Base = name.ToLowerInvariant() };
            switch (p.Base)
            {
                case "vehicle":
                    p.Kind = DffModelKind.Vehicle;
                    p.DropEmptyGeometries = false;   // keep every atomic of the SA vehicle layout
                    p.DropUnusedUvSets = false;      // stock vehicles keep their second UV set
                    p.NightColors = NightColorTrim.WhenSameAsDay;
                    p.SimplifyFrames = new List<string> { "chassis", "*_ok", "*_dam" };
                    p.ProtectFrames = new List<string> { "wheel*", "*light*", "windscreen*", "steer*", "*_vlo", "extra*" };
                    break;
                case "map":
                    p.Kind = DffModelKind.Map;
                    p.MaxTextureSize = 512;
                    break;
                case "prop":
                    p.Kind = DffModelKind.Prop;
                    p.NightColors = NightColorTrim.WhenSameAsDay;
                    p.MaxTextureSize = 512;
                    break;
                case "ped":
                    p.Kind = DffModelKind.Ped;
                    p.DropEmptyGeometries = false;
                    p.DropUnusedUvSets = false;
                    p.MaxTextureSize = 512;
                    break;
                default:
                    throw new InvalidDataException($"Unknown profile '{name}' (built-in: {string.Join(", ", BuiltInNames)}).");
            }
            return p;
        }

        /// <summary>Applies a preset: lossless, light (85%), medium (60%), heavy (35%) or a ratio such as 0.5.</summary>
        public void ApplyPreset(string preset)
        {
            switch ((preset ?? "").Trim().ToLowerInvariant())
            {
                case "lossless": case "none": case "": SimplifyRatio = 1.0; break;
                case "light": SimplifyRatio = 0.85; break;
                case "medium": SimplifyRatio = 0.60; break;
                case "heavy": SimplifyRatio = 0.35; break;
                default:
                    string s = preset.Trim().TrimEnd('%');
                    if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double r))
                    {
                        if (preset.Trim().EndsWith("%") || r > 1) r /= 100.0;
                        if (r > 0 && r <= 1) { SimplifyRatio = r; break; }
                    }
                    throw new ArgumentException($"Preset '{preset}' is not lossless, light, medium, heavy or a ratio (0.05-1, or 5%-100%).");
            }
        }

        public bool IsLossy => SimplifyRatio < 1.0 || SimplifyTargetTriangles > 0 || RemoveHiddenFaces
            || WeldPositionTolerance > 0 || WeldNormalTolerance > 0 || WeldUvTolerance > 0 || WeldColorTolerance > 1;

        public WeldTolerances Tolerances => new WeldTolerances
        {
            Position = WeldPositionTolerance, Normal = WeldNormalTolerance, Uv = WeldUvTolerance, Color = WeldColorTolerance
        };

        public List<string> Validate()
        {
            var e = new List<string>();
            if (SimplifyRatio <= 0 || SimplifyRatio > 1) e.Add("SimplifyRatio must be in (0, 1]");
            if (SimplifyRatio < 0.05) e.Add("SimplifyRatio below 0.05 would destroy the model");
            if (SimplifyTargetTriangles < 0) e.Add("SimplifyTargetTriangles cannot be negative");
            if (MinTrianglesToSimplify < 0) e.Add("MinTrianglesToSimplify cannot be negative");
            if (WeldPositionTolerance < 0 || WeldPositionTolerance > 0.05f) e.Add("WeldPositionTolerance must be 0..0.05 m");
            if (WeldNormalTolerance < 0 || WeldNormalTolerance > 0.5f) e.Add("WeldNormalTolerance must be 0..0.5");
            if (WeldUvTolerance < 0 || WeldUvTolerance > 0.05f) e.Add("WeldUvTolerance must be 0..0.05");
            if (WeldColorTolerance < 0 || WeldColorTolerance > 32) e.Add("WeldColorTolerance must be 0..32");
            if (HiddenMaxCavity <= 0 || HiddenMaxCavity > 20) e.Add("HiddenMaxCavity must be in (0, 20] m");
            if (MaxDeviationRatio <= 0 || MaxDeviationRatio > 0.2) e.Add("MaxDeviationRatio must be in (0, 0.2]");
            if (MaxBoundsChangeRatio <= 0 || MaxBoundsChangeRatio > 0.2) e.Add("MaxBoundsChangeRatio must be in (0, 0.2]");
            if (MaxTextureSize < 16 || MaxTextureSize > 4096) e.Add("MaxTextureSize must be 16..4096");
            foreach (var pat in SimplifyFrames.Concat(ProtectFrames))
                if (string.IsNullOrWhiteSpace(pat)) e.Add("frame patterns cannot be empty");
            return e;
        }

        // ------------------------------------------------------------------ JSON

        private static JsonSerializerOptions JsonOptions()
        {
            var o = new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                ReadCommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
                WriteIndented = true
            };
            o.Converters.Add(new JsonStringEnumConverter());
            return o;
        }

        public string ToJson() => JsonSerializer.Serialize(this, JsonOptions());

        public static DffOptProfile Load(string path)
        {
            if (!File.Exists(path)) throw new FileNotFoundException($"Profile file not found: {path}", path);
            return Parse(File.ReadAllText(path), path);
        }

        /// <summary>
        /// Parses a profile file. "Base" picks the built-in profile the other keys override (default: the auto-detected
        /// kind). Lists replace the base lists. Every unknown key and out-of-range value is reported at once.
        /// </summary>
        public static DffOptProfile Parse(string json, string sourceName = "profile")
        {
            var problems = new List<string>();
            string baseName = null;
            var known = typeof(DffOptProfile).GetProperties().Where(p => p.CanWrite).Select(p => p.Name).ToList();
            try
            {
                using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException($"{sourceName}: the file must be a JSON object.");
                foreach (var p in doc.RootElement.EnumerateObject())
                {
                    var match = known.FirstOrDefault(k => string.Equals(k, p.Name, StringComparison.OrdinalIgnoreCase));
                    if (match == null)
                    {
                        string near = known.OrderBy(k => Distance(k.ToLowerInvariant(), p.Name.ToLowerInvariant())).First();
                        problems.Add(Distance(near.ToLowerInvariant(), p.Name.ToLowerInvariant()) <= 3
                            ? $"unknown key '{p.Name}' (did you mean '{near}'?)" : $"unknown key '{p.Name}'");
                    }
                    else if (match == nameof(Base) && p.Value.ValueKind == JsonValueKind.String) baseName = p.Value.GetString();
                }
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException($"{sourceName}: not valid JSON (line {ex.LineNumber + 1}): {ex.Message}", ex);
            }
            if (problems.Count > 0) throw Problems(sourceName, problems);

            DffOptProfile result;
            try
            {
                var basis = BuiltIn(string.IsNullOrWhiteSpace(baseName) ? "prop" : baseName);
                // Overlay: serialize the base, merge the file's keys on top (lists replace), deserialize.
                var node = System.Text.Json.Nodes.JsonNode.Parse(basis.ToJson()).AsObject();
                var over = System.Text.Json.Nodes.JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }).AsObject();
                foreach (var kv in over)
                {
                    string key = known.First(k => string.Equals(k, kv.Key, StringComparison.OrdinalIgnoreCase));
                    node[key] = kv.Value?.DeepClone();
                }
                result = JsonSerializer.Deserialize<DffOptProfile>(node.ToJsonString(), JsonOptions());
                if (string.IsNullOrWhiteSpace(baseName)) result.Base = null;
            }
            catch (JsonException ex)
            {
                // ex.Message points into the merged document, not the user's file: name the key and the expected type
                string name = string.IsNullOrEmpty(ex.Path) ? null : ex.Path.TrimStart('$', '.').Split('[', '.')[0];
                var prop = name == null ? null : typeof(DffOptProfile).GetProperty(name);
                string expected = prop == null ? "" : prop.PropertyType == typeof(bool) ? " (expected true or false)"
                    : prop.PropertyType == typeof(int) ? " (expected a whole number)"
                    : prop.PropertyType == typeof(double) || prop.PropertyType == typeof(float) ? " (expected a number)"
                    : prop.PropertyType == typeof(string) ? " (expected text)"
                    : prop.PropertyType.IsEnum ? $" (expected one of {string.Join(", ", Enum.GetNames(prop.PropertyType))})"
                    : typeof(System.Collections.IEnumerable).IsAssignableFrom(prop.PropertyType) ? " (expected a list of text)" : "";
                throw new InvalidDataException($"{sourceName}: {(name != null ? name + ": " : "")}wrong value type{expected}.", ex);
            }
            var errors = result.Validate();
            if (errors.Count > 0) throw Problems(sourceName, errors);
            return result;
        }

        private static Exception Problems(string source, List<string> p) =>
            new InvalidDataException($"{source}: {p.Count} problem(s):" + Environment.NewLine + string.Join(Environment.NewLine, p.Select(x => "  - " + x)));

        private static int Distance(string a, string b)
        {
            var d = new int[a.Length + 1, b.Length + 1];
            for (int i = 0; i <= a.Length; i++) d[i, 0] = i;
            for (int j = 0; j <= b.Length; j++) d[0, j] = j;
            for (int i = 1; i <= a.Length; i++)
                for (int j = 1; j <= b.Length; j++)
                    d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            return d[a.Length, b.Length];
        }

        /// <summary>Case-insensitive match with * wildcards.</summary>
        public static bool MatchesPattern(string name, string pattern)
        {
            name = (name ?? "").ToLowerInvariant();
            pattern = pattern.ToLowerInvariant();
            var rx = "^" + System.Text.RegularExpressions.Regex.Escape(pattern).Replace("\\*", ".*") + "$";
            return System.Text.RegularExpressions.Regex.IsMatch(name, rx);
        }

        public DffOptProfile Clone() => JsonSerializer.Deserialize<DffOptProfile>(ToJson(), JsonOptions());
    }
}
