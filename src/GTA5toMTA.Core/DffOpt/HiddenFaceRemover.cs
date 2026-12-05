using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using GTA5toMTA.Core.Lighting;

namespace GTA5toMTA.Core.DffOpt
{
    /// <summary>
    /// Removes faces that can never be seen: from both sides, every test ray hits an opaque face of the model within
    /// <c>HiddenMaxCavity</c>. Such faces sit inside closed shells or are buried in other geometry; a room a camera
    /// could be in is larger than the cavity limit, so its walls stay. Only opaque materials occlude: untextured
    /// materials with alpha 255, and textured ones whose TXD texture has no alpha (or all textured ones when
    /// <c>AssumeTexturesOpaque</c>).
    /// </summary>
    internal static class HiddenFaceRemover
    {
        private static readonly Vector3[] Directions = Fibonacci(64);

        private static Vector3[] Fibonacci(int n)
        {
            var d = new Vector3[n];
            double golden = Math.PI * (3 - Math.Sqrt(5));
            for (int i = 0; i < n; i++)
            {
                double y = 1 - (i + 0.5) * 2.0 / n;
                double r = Math.Sqrt(1 - y * y);
                double th = golden * i;
                d[i] = Vector3.Normalize(new Vector3((float)(Math.Cos(th) * r), (float)y, (float)(Math.Sin(th) * r)));
            }
            return d;
        }

        /// <param name="candidates">Geometry indices whose faces may be removed.</param>
        /// <param name="textureHasAlpha">Texture name (lower case) â†’ alpha, from the matching TXD; null when none.</param>
        /// <param name="protectLights">Keep every face of a material in an SA light marker colour (vehicles).</param>
        /// <returns>Removed face count per geometry index.</returns>
        public static Dictionary<int, int> Run(DffDocument doc, ICollection<int> candidates, DffOptProfile profile,
            IReadOnlyDictionary<string, bool> textureHasAlpha, List<string> warnings, bool protectLights = false)
        {
            var removed = new Dictionary<int, int>();
            var world = doc.FrameWorldMatrices();
            var atomicsOf = new Dictionary<int, List<int>>();
            foreach (var a in doc.Atomics)
            {
                var (fi, gi) = DffDocument.AtomicIndices(a);
                if (!atomicsOf.TryGetValue(gi, out var l)) atomicsOf[gi] = l = new List<int>();
                l.Add(fi);
            }

            // occluders: opaque triangles of every editable geometry, in model space
            var occ = new List<(Vector3, Vector3, Vector3)>();
            var min = new Vector3(float.MaxValue); var max = new Vector3(float.MinValue);
            int unknownTextured = 0;
            for (int gi = 0; gi < doc.Geometries.Count; gi++)
            {
                var g = doc.Geometries[gi];
                if (!g.Editable || !atomicsOf.TryGetValue(gi, out var frames)) continue;
                var opaque = new bool[g.Materials.Count];
                for (int m = 0; m < g.Materials.Count; m++)
                {
                    var f = GeometryOps.ReadMaterial(g.Materials[m]);
                    bool texOk = string.IsNullOrEmpty(f.Texture) || profile.AssumeTexturesOpaque
                        || (textureHasAlpha != null && textureHasAlpha.TryGetValue(f.Texture.ToLowerInvariant(), out bool ha) && !ha);
                    if (!texOk && !string.IsNullOrEmpty(f.Texture)) unknownTextured++;
                    opaque[m] = f.A == 255 && texOk;
                }
                foreach (int fi in frames)
                {
                    var mtx = world[fi];
                    foreach (var t in g.Triangles)
                    {
                        var a = Vector3.Transform(g.Positions[t.A], mtx); var b = Vector3.Transform(g.Positions[t.B], mtx); var c = Vector3.Transform(g.Positions[t.C], mtx);
                        min = Vector3.Min(min, Vector3.Min(a, Vector3.Min(b, c))); max = Vector3.Max(max, Vector3.Max(a, Vector3.Max(b, c)));
                        if (opaque[t.Mat]) occ.Add((a, b, c));
                    }
                }
            }
            if (unknownTextured > 0)
                warnings.Add(textureHasAlpha == null
                    ? $"Hidden faces: no TXD found, so {unknownTextured} textured material(s) were not counted as occluders (pass --txd, or set AssumeTexturesOpaque)."
                    : $"Hidden faces: {unknownTextured} textured material(s) have alpha or are missing from the TXD and do not occlude.");
            if (occ.Count == 0) return removed;
            var bvh = new TriangleBvh(occ);
            float diag = (max - min).Length();
            float eps = Math.Max(1e-4f, diag * 1e-5f);
            float reach = profile.HiddenMaxCavity;

            foreach (int gi in candidates)
            {
                var g = doc.Geometries[gi];
                if (!g.Editable || !atomicsOf.TryGetValue(gi, out var frames) || frames.Count != 1) continue;
                var mtx = world[frames[0]];
                var hidden = new bool[g.Triangles.Count];
                var keepMat = new bool[g.Materials.Count];
                if (protectLights)
                    for (int m = 0; m < g.Materials.Count; m++)
                    {
                        var f = GeometryOps.ReadMaterial(g.Materials[m]);
                        keepMat[m] = DffOptimizer.LightMarkers.Any(k => k.R == f.R && k.G == f.G && k.B == f.B);
                    }
                Parallel.For(0, g.Triangles.Count, ti =>
                {
                    var t = g.Triangles[ti];
                    if (keepMat[t.Mat]) return;
                    var a = Vector3.Transform(g.Positions[t.A], mtx); var b = Vector3.Transform(g.Positions[t.B], mtx); var c = Vector3.Transform(g.Positions[t.C], mtx);
                    var n = Vector3.Cross(b - a, c - a);
                    if (n.LengthSquared() < 1e-20f) return;
                    n = Vector3.Normalize(n);
                    var cen = (a + b + c) / 3f;
                    var samples = new[] { cen, (cen + a) * 0.5f, (cen + b) * 0.5f, (cen + c) * 0.5f };
                    foreach (var p in samples)
                        foreach (var d in Directions)
                        {
                            float dn = Vector3.Dot(d, n);
                            if (Math.Abs(dn) < 0.05f) continue;
                            var origin = p + (dn > 0 ? n : -n) * eps;
                            if (!bvh.Occluded(origin, d, reach, eps * 0.5f)) return; // a ray escapes: visible
                        }
                    hidden[ti] = true;
                });
                int count = hidden.Count(h => h);
                if (count == 0) continue;
                var keep = new List<OptTriangle>(g.Triangles.Count - count);
                for (int i = 0; i < g.Triangles.Count; i++) if (!hidden[i]) keep.Add(g.Triangles[i]);
                if (keep.Count == 0) { warnings.Add($"Hidden faces: geometry {gi} would lose every face; kept."); continue; }
                g.Triangles = keep;
                removed[gi] = count;
            }
            return removed;
        }
    }
}
