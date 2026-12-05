using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using CodeWalker.GameFiles;

namespace GTA5toMTA.Core.Lighting
{
    /// <summary>
    /// One light preset for a base-game light prop that is placed by a YMAP but not included in the input
    /// (MTA cannot spawn GTA V props, but where they stand tells us where the map's lights are).
    /// </summary>
    public sealed class LightPreset
    {
        /// <summary>Archetype name, or a pattern with * wildcards (patterns only match names that resolve).</summary>
        public string Match { get; set; }
        /// <summary>Optional explicit archetype hash (decimal) for props whose name is unknown.</summary>
        public uint? Hash { get; set; }
        public int[] Color { get; set; } = { 255, 214, 170 };
        public float Range { get; set; } = 8f;
        public float Intensity { get; set; } = 4f;
        /// <summary>"point" or "spot".</summary>
        public string Type { get; set; } = "point";
        /// <summary>Light position in the prop's local space (metres).</summary>
        public float[] Offset { get; set; } = { 0f, 0f, 0f };
        /// <summary>Spot direction in the prop's local space.</summary>
        public float[] Direction { get; set; } = { 0f, 0f, -1f };
        public float ConeOuter { get; set; } = 50f;
        public float CoronaSize { get; set; } = 0.5f;
        /// <summary>Move the light off the nearest wall (true for wall fixtures with unknown facing).</summary>
        public bool SnapOffSurface { get; set; } = true;
        public bool Day { get; set; }
        public bool Night { get; set; } = true;
        public string Note { get; set; }

        public SceneLight ToLocalLight(string name, string origin) => new SceneLight
        {
            Name = name,
            Origin = origin,
            Type = string.Equals(Type, "spot", StringComparison.OrdinalIgnoreCase) ? SceneLightType.Spot : SceneLightType.Point,
            Position = Offset != null && Offset.Length == 3 ? new Vector3(Offset[0], Offset[1], Offset[2]) : Vector3.Zero,
            Direction = Direction != null && Direction.Length == 3 && (Direction[0] != 0 || Direction[1] != 0 || Direction[2] != 0)
                ? Vector3.Normalize(new Vector3(Direction[0], Direction[1], Direction[2]))
                : -Vector3.UnitZ,
            Color = Color != null && Color.Length >= 3
                ? new Vector3(Math.Clamp(Color[0], 0, 255), Math.Clamp(Color[1], 0, 255), Math.Clamp(Color[2], 0, 255)) / 255f
                : Vector3.One,
            Range = Range > 0.1f ? Range : 6f,
            Intensity = Math.Max(0f, Intensity),
            ConeOuterDeg = ConeOuter > 1f ? ConeOuter : 50f,
            ConeInnerDeg = (ConeOuter > 1f ? ConeOuter : 50f) * 0.7f,
            CoronaSize = Math.Max(0f, CoronaSize),
            SnapOffSurface = SnapOffSurface,
            OnAtDay = Day,
            OnAtNight = Night
        };
    }

    public sealed class LightPresetTable
    {
        public List<LightPreset> Presets { get; set; } = new List<LightPreset>();

        /// <summary>
        /// Built-in presets. The five named props were identified by hash in a real map (fury2_lights.ymap);
        /// colours/ranges are estimates, not read from the props (they are not in the input).
        /// </summary>
        public static LightPresetTable CreateDefault() => new LightPresetTable
        {
            Presets = new List<LightPreset>
            {
                new LightPreset { Match = "prop_wall_light_05a", Color = new[] { 255, 220, 180 }, Range = 7f, Intensity = 4f, CoronaSize = 0.4f, Note = "small wall lamp" },
                new LightPreset { Match = "prop_wall_light_13a", Color = new[] { 255, 226, 190 }, Range = 8f, Intensity = 4f, CoronaSize = 0.45f, Note = "wall lamp" },
                new LightPreset { Match = "prop_wall_light_15a", Color = new[] { 255, 230, 200 }, Range = 8f, Intensity = 4f, CoronaSize = 0.45f, Note = "wall lamp" },
                new LightPreset { Match = "prop_worklight_03a", Color = new[] { 255, 245, 225 }, Range = 14f, Intensity = 6f, CoronaSize = 0.8f, SnapOffSurface = false, Offset = new[] { 0f, 0f, 1.6f }, Note = "tripod work light; light head ~1.6 m up (estimate)" },
                new LightPreset { Match = "prop_studio_light_03", Color = new[] { 255, 248, 235 }, Range = 14f, Intensity = 6f, CoronaSize = 0.8f, SnapOffSurface = false, Offset = new[] { 0f, 0f, 1.8f }, Note = "studio light on stand; head ~1.8 m up (estimate)" },
                new LightPreset { Match = "*wall_light*", Range = 7f, Intensity = 4f, CoronaSize = 0.4f },
                new LightPreset { Match = "*worklight*", Color = new[] { 255, 245, 225 }, Range = 12f, Intensity = 5f, CoronaSize = 0.7f, SnapOffSurface = false, Offset = new[] { 0f, 0f, 1.5f } },
                new LightPreset { Match = "*streetlight*", Color = new[] { 255, 200, 140 }, Range = 16f, Intensity = 6f, CoronaSize = 0.9f, SnapOffSurface = false, Offset = new[] { 0f, 0f, 7f }, Type = "spot" },
                new LightPreset { Match = "*spotlight*", Color = new[] { 255, 245, 230 }, Range = 12f, Intensity = 5f, CoronaSize = 0.6f, Type = "spot" },
                new LightPreset { Match = "*lamp*", Range = 6f, Intensity = 3f, CoronaSize = 0.35f },
                new LightPreset { Match = "*light*", Range = 7f, Intensity = 3.5f, CoronaSize = 0.4f },
            }
        };

        /// <summary>Generic preset for unknown props in a "*light*" YMAP (heuristic).</summary>
        public static readonly LightPreset GenericUnknown = new LightPreset
        {
            Match = "<unknown prop in a lights YMAP>",
            Color = new[] { 255, 222, 185 },
            Range = 7f,
            Intensity = 3.5f,
            CoronaSize = 0.4f,
            Note = "heuristic"
        };

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        /// <summary>Defaults, with presets from <paramref name="path"/> placed first (so they win).</summary>
        public static LightPresetTable Load(string path)
        {
            var table = CreateDefault();
            if (string.IsNullOrWhiteSpace(path)) return table;
            var user = JsonSerializer.Deserialize<LightPresetTable>(File.ReadAllText(path), JsonOptions) ?? new LightPresetTable();
            table.Presets.InsertRange(0, user.Presets.Where(p => p != null && (!string.IsNullOrWhiteSpace(p.Match) || p.Hash.HasValue)));
            return table;
        }

        public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

        /// <summary>Registers exact preset names in JenkIndex so hash-only YMAP entities resolve to names.</summary>
        public void RegisterNames()
        {
            foreach (var p in Presets)
                if (!string.IsNullOrWhiteSpace(p.Match) && !p.Match.Contains('*'))
                    JenkIndex.Ensure(p.Match.Trim().ToLowerInvariant());
        }

        public LightPreset Find(string archetypeName, uint archetypeHash)
        {
            foreach (var p in Presets)
            {
                if (p.Hash.HasValue && p.Hash.Value == archetypeHash && archetypeHash != 0) return p;
                if (string.IsNullOrWhiteSpace(p.Match)) continue;
                string m = p.Match.Trim();
                if (!m.Contains('*'))
                {
                    if (archetypeHash != 0 && JenkHash.GenHash(m.ToLowerInvariant()) == archetypeHash) return p;
                    if (!string.IsNullOrEmpty(archetypeName) && string.Equals(archetypeName, m, StringComparison.OrdinalIgnoreCase)) return p;
                }
                else if (!string.IsNullOrEmpty(archetypeName) && WildcardMatch(archetypeName, m))
                {
                    return p;
                }
            }
            return null;
        }

        private static bool WildcardMatch(string text, string pattern) =>
            Regex.IsMatch(text, "^" + Regex.Escape(pattern).Replace("\\*", ".*") + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }
}
