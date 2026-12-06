using System;
using System.Collections.Generic;
using System.Linq;
using CodeWalker.GameFiles;
using GTA5toMTA.Core.Config;
using GTA5toMTA.Core.Mesh;
using GTA5toMTA.Core.Textures;

namespace GTA5toMTA.Core.Pipeline
{
    /// <summary>
    /// Converts the textures of a map or prop mesh, writing GTA V decal masks as alpha.
    /// <para>GTA V <c>decal_dirt</c> (tyre marks, oil stains, grime) samples its texture as an opacity mask and draws
    /// dark dirt where it is set. Converted like a picture, the mask became an opaque grey sheet in SA: white tracks on
    /// black squares. Those textures are written as dirt colour with the mask as alpha, and their materials blend.
    /// A single-channel (BC4) texture on any other decal shader is a mask too.</para>
    /// </summary>
    public static class DecalTextures
    {
        /// <summary>Colour of a dirt decal: dark grime (SA multiplies the prelit light in).</summary>
        public static readonly RgbaColor DirtColour = new RgbaColor(24, 22, 20, 255);

        public static List<ConvertedTexture> ConvertAll(
            IReadOnlyList<Texture> sourceTextures,
            IList<MeshMaterial> materials,
            TextureNameMapper nameMapper,
            ConversionConfig config,
            List<string> warnings,
            List<string> logs,
            int skippedDecalTriangles = 0,
            int liftedDecalVertices = 0)
        {
            if (liftedDecalVertices > 0)
                logs?.Add($"Decal: moved {liftedDecalVertices} decal vertices {config.DecalLift * 1000f:0.#} mm along their normal (DecalLift): GTA V draws decals with a depth bias, SA has none, so a decal flush with the floor would flicker.");
            var byName = new Dictionary<string, Texture>(StringComparer.OrdinalIgnoreCase);
            foreach (var t in sourceTextures)
                if (t != null) byName[(t.Name ?? "").Trim()] = t;

            bool IsMaskUser(MeshMaterial m, Texture t) =>
                m.Decal == DecalKind.Dirt || (m.Decal == DecalKind.Colour && t.Format == TextureFormat.D3DFMT_ATI1);

            // texture key -> its decal-mask users and whether anything else uses it as a picture
            var maskUsers = new Dictionary<string, List<MeshMaterial>>(StringComparer.OrdinalIgnoreCase);
            var otherUsers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var m in materials)
            {
                string key = m.DiffuseTextureName?.Trim();
                if (string.IsNullOrEmpty(key) || !byName.TryGetValue(key, out var tex)) continue;
                if (IsMaskUser(m, tex))
                {
                    if (!maskUsers.TryGetValue(key, out var l)) maskUsers[key] = l = new List<MeshMaterial>();
                    l.Add(m);
                }
                else otherUsers.Add(key);
            }

            var taken = new HashSet<string>(byName.Keys, StringComparer.OrdinalIgnoreCase);
            var result = new List<ConvertedTexture>();
            foreach (var tex in sourceTextures)
            {
                if (tex == null) continue;
                string key = (tex.Name ?? "").Trim();
                try
                {
                    if (!maskUsers.TryGetValue(key, out var users))
                    {
                        result.Add(TextureProcessor.ConvertCodeWalkerTexture(tex, nameMapper, config, warnings));
                        continue;
                    }
                    string outName = key;
                    if (otherUsers.Contains(key))
                    {
                        // also drawn as a picture elsewhere: keep that one and give the decals their own copy
                        result.Add(TextureProcessor.ConvertCodeWalkerTexture(tex, nameMapper, config, warnings));
                        outName = key + "_dcl";
                        for (int i = 2; taken.Contains(outName); i++) outName = key + "_dcl" + i;
                        taken.Add(outName);
                    }
                    var first = users[0];
                    var mask = users.Select(u => u.DecalMask).FirstOrDefault(v => v != System.Numerics.Vector4.Zero);
                    // Not the shader's colour parameters: matMaterialColorScale (1,0,0,1) is a scale, read as colour it is red.
                    var colour = first.Decal == DecalKind.Dirt ? DirtColour : new RgbaColor(255, 255, 255, 255);
                    result.Add(TextureProcessor.ConvertDecalMask(tex, nameMapper, config, mask, colour, warnings, outName == key ? null : outName));
                    foreach (var u in users)
                    {
                        u.HasAlpha = true;
                        u.DiffuseTextureName = outName;
                    }
                    string maskText = mask == System.Numerics.Vector4.Zero ? "alpha or grey level" : $"channels R{mask.X:0.##} G{mask.Y:0.##} B{mask.Z:0.##} A{mask.W:0.##}";
                    logs?.Add($"Decal: '{key}' ({tex.Format}) is a {(first.Decal == DecalKind.Dirt ? "dirt decal" : "single-channel decal")} mask; written as colour {colour.R},{colour.G},{colour.B} with the mask ({maskText}) as alpha, {users.Count} material(s) blend" +
                              (outName != key ? $" (copy '{outName}': the texture is also used as a picture)" : "") + ".");
                }
                catch (Exception ex)
                {
                    warnings?.Add($"Failed converting texture '{tex.Name}': {ex.Message}");
                }
            }
            if (skippedDecalTriangles > 0)
                logs?.Add($"Decal: left out {skippedDecalTriangles} triangle(s) of lighting-only decals (decal_normal_only/shadow_only/amb_only/spec_only draw no colour; SA would show their texture as a sheet).");
            return result;
        }
    }
}
