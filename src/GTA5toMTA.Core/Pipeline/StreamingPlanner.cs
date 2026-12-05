using System;
using System.Collections.Generic;
using System.Numerics;
using GTA5toMTA.Core.Config;
using GTA5toMTA.Core.Mesh;
using GTA5toMTA.Core.Reporting;

namespace GTA5toMTA.Core.Pipeline
{
    /// <summary>
    /// Per-object streaming values for MTA: bounding radius and pivot offset from the final geometry, the HD draw
    /// distance from the radius (engineSetModelLODDistance), the LOD setting, and warnings above safe limits.
    /// MTA wiki (engineSetModelLODDistance): above 325 the HD fade breaks, 170 is the recommended maximum (the
    /// client's draw-distance slider doubles it), and low-LOD objects are drawn at 5x their setting.
    /// </summary>
    public static class StreamingPlanner
    {
        public const float MtaFadeLimit = 325f;
        public const int SafeObjectTriangles = 55000;
        public const int SafeLodTriangles = 15000;

        /// <summary>Bounds centre and half-diagonal of the vertices, relative to the pivot (0,0,0).</summary>
        public static (Vector3 Center, float Radius) Measure(IReadOnlyList<MeshVertex> verts)
        {
            if (verts == null || verts.Count == 0) return (Vector3.Zero, 0f);
            var min = new Vector3(float.MaxValue); var max = new Vector3(float.MinValue);
            foreach (var v in verts) { min = Vector3.Min(min, v.Position); max = Vector3.Max(max, v.Position); }
            return ((min + max) * 0.5f, (max - min).Length() * 0.5f);
        }

        /// <summary>HD distance = radius x multiplier, clamped to [MinDrawDistance, HdDrawDistance].</summary>
        public static float HdDistance(float radius, ConversionConfig config)
        {
            float hi = Math.Max(1f, config.HdDrawDistance);
            float lo = Math.Min(Math.Max(0f, config.MinDrawDistance), hi);
            return Math.Clamp(radius * Math.Max(0f, config.DrawDistanceRadiusMultiplier), lo, hi);
        }

        /// <summary>LOD setting = radius x LOD multiplier, clamped to [HD distance, LodDrawDistance].</summary>
        public static float LodDistance(float radius, float hd, ConversionConfig config)
        {
            float hi = Math.Max(hd, config.LodDrawDistance);
            return Math.Clamp(radius * Math.Max(0f, config.LodDrawDistanceRadiusMultiplier), hd, hi);
        }

        public static StreamingInfo Plan(MeshData hd, MeshData lod, ConversionConfig config, string objectName, List<string> warnings)
        {
            var (c, r) = Measure(hd.Vertices);
            float hdDist = HdDistance(r, config);
            var info = new StreamingInfo
            {
                BoundingRadius = r,
                DrawDistance = hdDist,
                LodDrawDistance = lod != null ? LodDistance(r, hdDist, config) : 0f,
                HdTriangles = hd.Triangles.Count,
                LodTriangles = lod?.Triangles.Count ?? 0,
                PivotOffset = new[] { c.X, c.Y, c.Z }
            };
            if (lod != null)
            {
                var (lc, lr) = Measure(lod.Vertices);
                info.LodPivotOffset = new[] { lc.X, lc.Y, lc.Z };
                info.LodBoundingRadius = lr;
                if ((lc - c).Length() > Math.Max(0.5f, r * 0.05f))
                    warnings?.Add($"Object '{objectName}': LOD bounds centre is {(lc - c).Length():0.##} m from the HD bounds centre; HD and LOD do not line up.");
            }

            if (c.Length() > Math.Max(1f, r * 0.1f))
                warnings?.Add($"Object '{objectName}': pivot is {c.Length():0.#} m from the geometry centre (radius {r:0.#} m); SA streams by the pivot, so the object pops in at the wrong distance.");
            if (config.MaxChunkRadius > 0 && r > config.MaxChunkRadius * 1.05f)
                warnings?.Add($"Object '{objectName}': bounding radius {r:0.#} m is above MaxChunkRadius {config.MaxChunkRadius:0} m (could not be tiled further).");
            if (r >= hdDist)
                warnings?.Add($"Object '{objectName}': bounding radius {r:0.#} m is not below its draw distance {hdDist:0} m; its far side disappears while the near side is in view. Lower MaxChunkRadius or raise HdDrawDistance.");
            if (hdDist > MtaFadeLimit)
                warnings?.Add($"Object '{objectName}': draw distance {hdDist:0} is above {MtaFadeLimit:0}; MTA skips the fade (pop-in) and needs extendedLod.");
            if (hd.Triangles.Count > SafeObjectTriangles)
                warnings?.Add($"Object '{objectName}': {hd.Triangles.Count} triangles is above the streaming-safe {SafeObjectTriangles}.");
            if (lod != null && lod.Triangles.Count > SafeLodTriangles)
                warnings?.Add($"Object '{objectName}': LOD has {lod.Triangles.Count} triangles, above the streaming-safe {SafeLodTriangles} for a far model.");
            return info;
        }
    }
}
