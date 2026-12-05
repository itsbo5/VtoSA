using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Text;
using GTA5toMTA.Core.Textures;

namespace GTA5toMTA.Core.DffOpt
{
    /// <summary>Preview output: OBJ files (model space, frames applied) and a flat-shaded comparison PNG.</summary>
    public static class DffOptPreview
    {
        private static List<(Vector3 A, Vector3 B, Vector3 C, int Group)> WorldTriangles(byte[] dff, out List<string> groups)
        {
            var doc = DffDocument.Parse(dff);
            var world = doc.FrameWorldMatrices();
            var tris = new List<(Vector3, Vector3, Vector3, int)>();
            groups = new List<string>();
            foreach (var at in doc.Atomics)
            {
                var (fi, gi) = DffDocument.AtomicIndices(at);
                var g = doc.Geometries[gi];
                if (!g.Editable) continue;
                groups.Add($"{doc.Frames[fi].Name}_g{gi}");
                foreach (var t in g.Triangles)
                    tris.Add((Vector3.Transform(g.Positions[t.A], world[fi]), Vector3.Transform(g.Positions[t.B], world[fi]), Vector3.Transform(g.Positions[t.C], world[fi]), groups.Count - 1));
            }
            return tris;
        }

        public static void WriteObj(byte[] dff, string path)
        {
            var tris = WorldTriangles(dff, out var groups);
            var sb = new StringBuilder();
            sb.AppendLine("# dffopt preview: positions only, frames applied");
            int v = 1, group = -1;
            foreach (var t in tris)
            {
                if (t.Group != group) { group = t.Group; sb.AppendLine("o " + groups[group]); }
                foreach (var p in new[] { t.A, t.B, t.C })
                    sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "v {0:0.#####} {1:0.#####} {2:0.#####}", p.X, p.Z, -p.Y));
                sb.AppendLine($"f {v} {v + 1} {v + 2}");
                v += 3;
            }
            File.WriteAllText(path, sb.ToString());
        }

        /// <summary>Top row: original, bottom row: optimized; views: 3/4 front, side, top. Wireframe-free flat shading.</summary>
        public static void WritePng(byte[] original, byte[] optimized, string path, int cell = 420)
        {
            var a = WorldTriangles(original, out _);
            var b = WorldTriangles(optimized, out _);
            var min = new Vector3(float.MaxValue); var max = new Vector3(float.MinValue);
            foreach (var t in a) { min = Vector3.Min(min, Vector3.Min(t.A, Vector3.Min(t.B, t.C))); max = Vector3.Max(max, Vector3.Max(t.A, Vector3.Max(t.B, t.C))); }
            var center = (min + max) * 0.5f;
            float radius = Math.Max(0.01f, (max - min).Length() * 0.5f);
            float ppm = cell * 0.45f / radius;
            var views = new[] { Vector3.Normalize(new Vector3(-1, 1.2f, 0.8f)), new Vector3(-1, 0, 0), new Vector3(0, 0, 1) };
            var img = new RgbaImage(cell * 3, cell * 2, 248, 248, 248);
            for (int row = 0; row < 2; row++)
                for (int v = 0; v < 3; v++)
                {
                    var d = views[v];
                    var up = Math.Abs(d.Z) > 0.99f ? Vector3.UnitY : Vector3.UnitZ;
                    var m = Matrix4x4.CreateLookAt(center + d * radius * 4, center, up);
                    Draw(img, row == 0 ? a : b, m, v * cell, row * cell, cell, ppm, row == 0 ? ((byte)170, (byte)180, (byte)200) : ((byte)190, (byte)200, (byte)170));
                }
            img.SavePng(path);
        }

        private static void Draw(RgbaImage img, List<(Vector3 A, Vector3 B, Vector3 C, int G)> tris, Matrix4x4 view, int ox, int oy, int cell, float ppm, (byte R, byte G, byte B) baseCol)
        {
            var z = new float[cell * cell];
            Array.Fill(z, float.MinValue);
            var light = Vector3.Normalize(new Vector3(0.3f, 0.5f, 1f));
            foreach (var t in tris)
            {
                var a = Vector3.Transform(t.A, view); var b = Vector3.Transform(t.B, view); var c = Vector3.Transform(t.C, view);
                var n = Vector3.Cross(b - a, c - a);
                if (n.LengthSquared() < 1e-14f) continue;
                n = Vector3.Normalize(n);
                float shade = 0.3f + 0.7f * Math.Abs(Vector3.Dot(n, light));
                byte cr = (byte)(baseCol.R * shade), cg = (byte)(baseCol.G * shade), cb = (byte)(baseCol.B * shade);
                Vector2 S(Vector3 p) => new Vector2(cell / 2f + p.X * ppm, cell / 2f - p.Y * ppm);
                var sa = S(a); var sb = S(b); var sc = S(c);
                int x0 = Math.Max(0, (int)Math.Floor(Math.Min(sa.X, Math.Min(sb.X, sc.X)))), x1 = Math.Min(cell - 1, (int)Math.Ceiling(Math.Max(sa.X, Math.Max(sb.X, sc.X))));
                int y0 = Math.Max(0, (int)Math.Floor(Math.Min(sa.Y, Math.Min(sb.Y, sc.Y)))), y1 = Math.Min(cell - 1, (int)Math.Ceiling(Math.Max(sa.Y, Math.Max(sb.Y, sc.Y))));
                float area = (sb.X - sa.X) * (sc.Y - sa.Y) - (sb.Y - sa.Y) * (sc.X - sa.X);
                if (Math.Abs(area) < 1e-8f) continue;
                for (int y = y0; y <= y1; y++)
                    for (int x = x0; x <= x1; x++)
                    {
                        float px = x + 0.5f, py = y + 0.5f;
                        float w0 = ((sb.X - px) * (sc.Y - py) - (sb.Y - py) * (sc.X - px)) / area;
                        float w1 = ((sc.X - px) * (sa.Y - py) - (sc.Y - py) * (sa.X - px)) / area;
                        float w2 = 1 - w0 - w1;
                        if (w0 < 0 || w1 < 0 || w2 < 0) continue;
                        float depth = w0 * a.Z + w1 * b.Z + w2 * c.Z;
                        int i = y * cell + x;
                        if (depth <= z[i]) continue;
                        z[i] = depth;
                        img.SetPixel(ox + x, oy + y, cr, cg, cb);
                    }
            }
        }
    }
}
