using System;
using System.IO;
using System.Linq;
using CodeWalker.GameFiles;

namespace GTA5toMTA.Core.Mesh
{
    /// <summary>
    /// Picks a drawable's model list for the requested Source LOD (Part 10). The rule is "never less detail than asked":
    /// a missing level may be replaced by a HIGHER-detail one (logged), never by a lower one. Asking for High on a drawable
    /// that has only lower levels fails loudly instead of silently converting a low-poly model.
    /// </summary>
    public static class LodSelection
    {
        public static DrawableModel[] Select(DrawableBase drawable, Config.TargetLodLevel target, string label, out string description)
        {
            var block = drawable?.DrawableModels;
            if (block == null)
            {
                var all = drawable?.AllModels;
                description = $"{label}: no LOD block, {all?.Length ?? 0} model(s) {Count(all)}";
                return all;
            }

            static bool Has(DrawableModel[] m) => m != null && m.Length > 0;
            string inventory = $"High {Count(block.High)}, Med {Count(block.Med)}, Low {Count(block.Low)}, VLow {Count(block.VLow)}";

            // levels from the requested one upwards in detail: Low -> Med -> High
            var order = target == Config.TargetLodLevel.Low ? new[] { ("Low", block.Low), ("Med", block.Med), ("High", block.High) }
                : target == Config.TargetLodLevel.Med ? new[] { ("Med", block.Med), ("High", block.High) }
                : new[] { ("High", block.High) };
            foreach (var (name, models) in order)
            {
                if (!Has(models)) continue;
                description = name == target.ToString()
                    ? $"{label}: {name} {Count(models)} (available: {inventory})"
                    : $"{label}: {target} requested but missing, used the more detailed {name} {Count(models)} (available: {inventory})";
                return models;
            }

            if (Has(block.High) || Has(block.Med) || Has(block.Low) || Has(block.VLow))
                throw new InvalidDataException(
                    $"{label}: Source LOD {target} was requested, but this drawable has no {target} models (available: {inventory}). " +
                    "The converter does not fall back to a lower level of detail; choose a lower Source LOD explicitly.");

            description = $"{label}: no models";
            return Array.Empty<DrawableModel>();
        }

        /// <summary>"Nm/Tt/Vv": models, triangles (index count / 3) and vertices, read straight from the buffers.</summary>
        public static string Count(DrawableModel[] models)
        {
            if (models == null || models.Length == 0) return "-";
            long t = 0, v = 0;
            foreach (var m in models)
                foreach (var g in m?.Geometries ?? Array.Empty<DrawableGeometry>())
                {
                    t += (g?.IndexBuffer?.Indices?.Length ?? 0) / 3;
                    v += g?.VertexData?.VertexCount ?? 0;
                }
            return $"{models.Length}m/{t}t/{v}v";
        }
    }
}
