using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using GTA5toMTA.Core.Config;
using GTA5toMTA.Core.Mesh;

namespace GTA5toMTA.Core.Textures
{
    /// <summary>
    /// Materials whose texture is in no dictionary. SA draws such a material in its flat material colour, so a missing
    /// texture is never silent: the asset fails with a message naming the object, material and texture, unless the
    /// configuration allows stand-ins (<see cref="ConversionConfig.AllowTextureStandIns"/>), which are neutral grey.
    /// </summary>
    public static class MissingTextures
    {
        /// <summary>Neutral grey: never a debug colour (pure red/magenta stand-ins look like a colour bug in game).</summary>
        public const byte StandInGrey = 128;

        /// <param name="present">Original (GTA V) names of the textures that were converted.</param>
        /// <param name="makeStandIn">Builds the stand-in for one original texture name; null = neutral grey.</param>
        /// <returns>Stand-ins added (empty when nothing was missing).</returns>
        public static List<ConvertedTexture> Resolve(string objectName, IEnumerable<MeshMaterial> materials, ISet<string> present,
            TextureNameMapper nameMapper, ConversionConfig config, List<string> warnings, Func<string, MeshMaterial, ConvertedTexture> makeStandIn = null)
        {
            var missing = new List<(string Texture, MeshMaterial Material)>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var m in materials)
            {
                if (string.IsNullOrWhiteSpace(m.DiffuseTextureName)) continue;
                string t = m.DiffuseTextureName.Trim();
                if (present.Contains(t) || !seen.Add(t)) continue;
                missing.Add((t, m));
            }
            var added = new List<ConvertedTexture>();
            if (missing.Count == 0) return added;

            string list = string.Join(", ", missing.Select(x => $"'{x.Texture}' (material '{x.Material.Name}')"));
            if (!config.AllowTextureStandIns)
                throw new InvalidDataException(
                    $"Object '{objectName}': {missing.Count} texture(s) not found in any dictionary: {list}. " +
                    "Add the .ytd that holds them (--shared-ytd for GTA V shared dictionaries such as vehshare.ytd), " +
                    "or allow neutral grey stand-ins: --allow-standins on the command line, " +
                    "'Grey Stand-ins for Missing Textures' in the web page, AllowTextureStandIns in a config file.");

            foreach (var (tex, mat) in missing)
            {
                var st = makeStandIn?.Invoke(tex, mat) ?? Solid(tex, StandInGrey, StandInGrey, StandInGrey, 255, nameMapper, config, warnings);
                added.Add(st);
                present.Add(tex);
            }
            warnings?.Add($"Object '{objectName}': {missing.Count} missing texture(s) replaced by stand-ins: {list}.");
            return added;
        }

        public static ConvertedTexture Solid(string textureName, byte r, byte g, byte b, byte a, TextureNameMapper nameMapper, ConversionConfig config, List<string> warnings)
        {
            const int dim = 16;
            var rgba = new byte[dim * dim * 4];
            for (int i = 0; i < rgba.Length; i += 4) { rgba[i] = r; rgba[i + 1] = g; rgba[i + 2] = b; rgba[i + 3] = a; }
            return TextureProcessor.EncodeFromRgba(rgba, dim, dim, textureName, nameMapper, config, warnings);
        }
    }
}
