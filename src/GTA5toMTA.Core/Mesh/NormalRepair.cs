using System;
using System.Collections.Generic;
using System.Numerics;

namespace GTA5toMTA.Core.Mesh
{
    /// <summary>How well vertex normals agree with the surface they sit on.</summary>
    public sealed class NormalStats
    {
        public int Vertices { get; set; }
        /// <summary>Mean angle between each vertex normal and the area/angle-weighted normal of its own faces.</summary>
        public double MeanDeviationDeg { get; set; }
        public int Over60 { get; set; }
        /// <summary>Normals more than 90 degrees from their faces (pointing into the surface).</summary>
        public int Flipped { get; set; }
        public double FlippedPercent => Vertices == 0 ? 0 : 100.0 * Flipped / Vertices;
        public double Over60Percent => Vertices == 0 ? 0 : 100.0 * Over60 / Vertices;

        public void Add(NormalStats o)
        {
            if (o == null || o.Vertices == 0) return;
            MeanDeviationDeg = (MeanDeviationDeg * Vertices + o.MeanDeviationDeg * o.Vertices) / (Vertices + o.Vertices);
            Vertices += o.Vertices; Over60 += o.Over60; Flipped += o.Flipped;
        }

        public override string ToString() =>
            $"{Vertices} vertices, mean {MeanDeviationDeg:0.0} deg from surface, {Over60Percent:0.00}% over 60 deg, {FlippedPercent:0.00}% flipped";
    }

    /// <summary>
    /// Smooth-normal reference and repair. The reference normal of a vertex is the sum of the area- and corner-angle-weighted
    /// normals of the faces around its position whose own direction is within the hard-edge angle (so hard edges stay hard
    /// and UV seams stay smooth). Authored normals that agree with it are kept; normals that point into the surface or are
    /// far off it (decimation leftovers, broken source data) are replaced.
    /// </summary>
    public static class NormalRepair
    {
        public const float DefaultHardEdgeAngle = 45f;
        public const float DefaultReplaceAngle = 75f;

        public static NormalStats Measure(IReadOnlyList<MeshVertex> verts, IReadOnlyList<MeshTriangle> tris)
        {
            var own = OwnFaceNormals(verts, tris);
            var s = new NormalStats();
            double sum = 0;
            for (int i = 0; i < verts.Count; i++)
            {
                if (own[i].LengthSquared() < 1e-24f || verts[i].Normal.LengthSquared() < 1e-12f) continue;
                double ang = AngleDeg(Vector3.Normalize(own[i]), Vector3.Normalize(verts[i].Normal));
                s.Vertices++; sum += ang;
                if (ang > 60) s.Over60++;
                if (ang > 90) s.Flipped++;
            }
            s.MeanDeviationDeg = s.Vertices == 0 ? 0 : sum / s.Vertices;
            return s;
        }

        /// <summary>Replaces bad normals in place and returns how many were replaced.</summary>
        public static int Repair(MeshData mesh, float hardEdgeAngle = DefaultHardEdgeAngle, float replaceAngle = DefaultReplaceAngle)
        {
            if (mesh == null || mesh.Vertices.Count == 0 || mesh.Triangles.Count == 0) return 0;
            var verts = mesh.Vertices;
            var own = OwnFaceNormals(verts, mesh.Triangles);

            // vertices that share a position (UV seams, material borders)
            var groups = new Dictionary<(long, long, long), List<int>>();
            for (int i = 0; i < verts.Count; i++)
            {
                var p = verts[i].Position;
                var key = ((long)Math.Round(p.X * 1e4), (long)Math.Round(p.Y * 1e4), (long)Math.Round(p.Z * 1e4));
                if (!groups.TryGetValue(key, out var l)) groups[key] = l = new List<int>(2);
                l.Add(i);
            }

            float cosHard = MathF.Cos(hardEdgeAngle * MathF.PI / 180f);
            float cosReplace = MathF.Cos(replaceAngle * MathF.PI / 180f);
            int replaced = 0;
            foreach (var l in groups.Values)
            {
                foreach (int v in l)
                {
                    if (own[v].LengthSquared() < 1e-24f) continue;
                    var ov = Vector3.Normalize(own[v]);
                    var smooth = Vector3.Zero;
                    foreach (int u in l)
                    {
                        if (own[u].LengthSquared() < 1e-24f) continue;
                        if (u == v || Vector3.Dot(Vector3.Normalize(own[u]), ov) >= cosHard) smooth += own[u];
                    }
                    if (smooth.LengthSquared() < 1e-24f) continue;
                    smooth = Vector3.Normalize(smooth);
                    var n = verts[v].Normal;
                    bool bad = n.LengthSquared() < 1e-12f || float.IsNaN(n.X) || Vector3.Dot(Vector3.Normalize(n), smooth) < cosReplace;
                    if (!bad) continue;
                    var mv = verts[v];
                    mv.Normal = smooth;
                    verts[v] = mv;
                    replaced++;
                }
            }
            if (replaced > 0) mesh.HasNormals = true;
            return replaced;
        }

        private static Vector3[] OwnFaceNormals(IReadOnlyList<MeshVertex> verts, IReadOnlyList<MeshTriangle> tris)
        {
            var acc = new Vector3[verts.Count];
            foreach (var t in tris)
            {
                if ((uint)t.A >= verts.Count || (uint)t.B >= verts.Count || (uint)t.C >= verts.Count) continue;
                var a = verts[t.A].Position; var b = verts[t.B].Position; var c = verts[t.C].Position;
                var cross = Vector3.Cross(b - a, c - a);
                float len = cross.Length();
                if (len < 1e-12f) continue;
                // area-weighted face normal (cross) times the corner angle at each vertex
                acc[t.A] += cross * Corner(a, b, c);
                acc[t.B] += cross * Corner(b, c, a);
                acc[t.C] += cross * Corner(c, a, b);
            }
            return acc;
        }

        private static float Corner(Vector3 p, Vector3 q, Vector3 r)
        {
            var u = q - p; var w = r - p;
            float lu = u.Length(), lw = w.Length();
            if (lu < 1e-12f || lw < 1e-12f) return 0f;
            return MathF.Acos(Math.Clamp(Vector3.Dot(u, w) / (lu * lw), -1f, 1f));
        }

        private static double AngleDeg(Vector3 a, Vector3 b) => Math.Acos(Math.Clamp(Vector3.Dot(a, b), -1f, 1f)) * 180.0 / Math.PI;
    }
}
