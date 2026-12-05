using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using GTA5toMTA.Core.Mesh;

namespace GTA5toMTA.Core.Lighting
{
    /// <summary>
    /// Splits large triangles that local lights reach, so vertex lighting can show light pools (a 30 m floor quad
    /// has only its corners to carry colour). Red-green refinement: marked triangles split 1-to-4, neighbours
    /// that share a split edge split 1-to-2 or 1-to-3, so no T-junctions (cracks) are created.
    /// Edges are matched by position, so seams between materials/UV islands split consistently.
    /// </summary>
    public static class LightingTessellator
    {
        public static int Tessellate(MeshData mesh, IReadOnlyList<SceneLight> lights, float maxEdge, int maxExtraTriangles, int maxPasses = 6)
        {
            if (mesh == null || lights == null || lights.Count == 0 || maxEdge <= 0.05f || maxExtraTriangles <= 0)
                return 0;
            int start = mesh.Triangles.Count;
            int limit = start + maxExtraTriangles;
            float maxEdgeSq = maxEdge * maxEdge;

            for (int pass = 0; pass < maxPasses; pass++)
            {
                var verts = mesh.Vertices;
                var tris = mesh.Triangles;
                // Every triangle that has one more split edge becomes exactly one triangle more (1->2->3->4), so
                // marking an edge costs the number of triangles sharing it. That keeps the budget exact.
                var sharers = new Dictionary<(long, long), int>(tris.Count * 2);
                foreach (var t in tris)
                {
                    var a = verts[t.A].Position; var b = verts[t.B].Position; var c = verts[t.C].Position;
                    foreach (var e in new[] { EdgeKey(a, b), EdgeKey(b, c), EdgeKey(c, a) })
                        sharers[e] = sharers.TryGetValue(e, out int n) ? n + 1 : 1;
                }
                var marked = new HashSet<(long, long)>();
                int newTris = 0;
                foreach (var t in tris)
                {
                    var a = verts[t.A].Position; var b = verts[t.B].Position; var c = verts[t.C].Position;
                    float longest = Math.Max((a - b).LengthSquared(), Math.Max((b - c).LengthSquared(), (c - a).LengthSquared()));
                    if (longest <= maxEdgeSq || !ReachedByLight(a, b, c, lights)) continue;
                    var e1 = EdgeKey(a, b); var e2 = EdgeKey(b, c); var e3 = EdgeKey(c, a);
                    int cost = (marked.Contains(e1) ? 0 : sharers[e1]) + (marked.Contains(e2) ? 0 : sharers[e2]) +
                               (e3 == e1 || e3 == e2 || marked.Contains(e3) ? 0 : sharers[e3]);
                    if (tris.Count + newTris + cost > limit) continue;
                    marked.Add(e1); marked.Add(e2); marked.Add(e3);
                    newTris += cost;
                }
                if (marked.Count == 0) break;

                var mid = new Dictionary<(int, int), int>();
                int Mid(int i, int j)
                {
                    var key = i < j ? (i, j) : (j, i);
                    if (mid.TryGetValue(key, out int m)) return m;
                    var vi = verts[i]; var vj = verts[j];
                    var n = vi.Normal + vj.Normal;
                    var v = new MeshVertex
                    {
                        Position = (vi.Position + vj.Position) * 0.5f,
                        Normal = n.LengthSquared() > 1e-10f ? Vector3.Normalize(n) : vi.Normal,
                        Uv = (vi.Uv + vj.Uv) * 0.5f,
                        Uv2 = (vi.Uv2 + vj.Uv2) * 0.5f,
                        Color = Avg(vi.Color, vj.Color),
                        NightColor = Avg(vi.NightColor, vj.NightColor)
                    };
                    m = verts.Count;
                    verts.Add(v);
                    mid[key] = m;
                    return m;
                }

                var output = new List<MeshTriangle>(tris.Count + newTris * 2);
                foreach (var t in tris)
                {
                    var pa = verts[t.A].Position; var pb = verts[t.B].Position; var pc = verts[t.C].Position;
                    bool sab = marked.Contains(EdgeKey(pa, pb));
                    bool sbc = marked.Contains(EdgeKey(pb, pc));
                    bool sca = marked.Contains(EdgeKey(pc, pa));
                    int count = (sab ? 1 : 0) + (sbc ? 1 : 0) + (sca ? 1 : 0);
                    int mi = t.MaterialIndex;
                    if (count == 0) { output.Add(t); continue; }
                    if (count == 3)
                    {
                        int ab = Mid(t.A, t.B), bc = Mid(t.B, t.C), ca = Mid(t.C, t.A);
                        output.Add(new MeshTriangle(t.A, ab, ca, mi));
                        output.Add(new MeshTriangle(ab, t.B, bc, mi));
                        output.Add(new MeshTriangle(ca, bc, t.C, mi));
                        output.Add(new MeshTriangle(ab, bc, ca, mi));
                        continue;
                    }
                    // rotate so the split edge(s) start at a known corner: (a,b,c) with ab split (+ bc if two)
                    int A = t.A, B = t.B, C = t.C;
                    bool s1 = sab, s2 = sbc, s3 = sca;
                    for (int r = 0; r < 3; r++)
                    {
                        bool ok = count == 1 ? s1 : (s1 && s2);
                        if (ok) break;
                        (A, B, C) = (B, C, A);
                        (s1, s2, s3) = (s2, s3, s1);
                    }
                    if (count == 1)
                    {
                        int ab = Mid(A, B);
                        output.Add(new MeshTriangle(A, ab, C, mi));
                        output.Add(new MeshTriangle(ab, B, C, mi));
                    }
                    else
                    {
                        int ab = Mid(A, B), bc = Mid(B, C);
                        output.Add(new MeshTriangle(ab, B, bc, mi));
                        output.Add(new MeshTriangle(A, ab, bc, mi));
                        output.Add(new MeshTriangle(A, bc, C, mi));
                    }
                }
                mesh.Triangles = output;
                if (output.Count >= limit) break;
            }
            return mesh.Triangles.Count - start;
        }

        private static bool ReachedByLight(Vector3 a, Vector3 b, Vector3 c, IReadOnlyList<SceneLight> lights)
        {
            var min = Vector3.Min(a, Vector3.Min(b, c));
            var max = Vector3.Max(a, Vector3.Max(b, c));
            foreach (var l in lights)
            {
                if (!l.OnAtNight && !l.OnAtDay) continue;
                var closest = Vector3.Clamp(l.Position, min, max);
                if ((closest - l.Position).LengthSquared() < l.Range * l.Range) return true;
            }
            return false;
        }

        private static (long, long) EdgeKey(Vector3 a, Vector3 b)
        {
            long ka = Quant(a), kb = Quant(b);
            return ka < kb ? (ka, kb) : (kb, ka);
        }

        // 1 mm grid, 21 bits per axis (+-1 km): enough for chunk-local coordinates
        private static long Quant(Vector3 p)
        {
            long x = (long)MathF.Round(p.X * 1000f) & 0x1FFFFF;
            long y = (long)MathF.Round(p.Y * 1000f) & 0x1FFFFF;
            long z = (long)MathF.Round(p.Z * 1000f) & 0x1FFFFF;
            return (x << 42) | (y << 21) | z;
        }

        private static RgbaColor Avg(RgbaColor a, RgbaColor b) => new RgbaColor(
            (byte)((a.R + b.R + 1) / 2), (byte)((a.G + b.G + 1) / 2), (byte)((a.B + b.B + 1) / 2), (byte)((a.A + b.A + 1) / 2));
    }
}
