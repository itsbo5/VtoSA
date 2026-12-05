using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using GTA5toMTA.Core.Config;
using GTA5toMTA.Core.Mesh;
using GTA5toMTA.Core.RenderWare;

namespace GTA5toMTA.Core.Collision
{
    /// <summary>
    /// Collision from the render mesh when there is no YBN: the shell's own triangles (so rooms stay hollow and
    /// openings stay open), minus small connected parts (props) and door leaves. No hull, no box, no decimation:
    /// nothing can close a doorway.
    /// </summary>
    public static class RenderMeshCollision
    {
        public static ColModelData Build(MeshData mesh, string name, ConversionConfig config, out string log)
        {
            var parts = Components(mesh);
            int keptTris = 0, droppedSmall = 0, droppedDoors = 0, smallParts = 0, doorParts = 0;
            var set = new ColPrimitiveSet();
            foreach (var comp in parts)
            {
                var (min, max) = Bounds(mesh, comp);
                var ext = max - min;
                if (ext.Length() < config.CollisionMinPartSize)
                {
                    droppedSmall += comp.Count; smallParts++;
                    continue;
                }
                if (IsDoorLeaf(ext, config.DoorwayMinWidth))
                {
                    droppedDoors += comp.Count; doorParts++;
                    continue;
                }
                foreach (int ti in comp)
                {
                    var t = mesh.Triangles[ti];
                    set.AddTriangle(mesh.Vertices[t.A].Position, mesh.Vertices[t.B].Position, mesh.Vertices[t.C].Position, ColPrim.UnknownType);
                    keptTris++;
                }
            }
            var warnings = new List<string>();
            var col = ColConverter.ToColModel(set, Matrix4x4.Identity, name, null, warnings);
            log = $"{keptTris} of {mesh.Triangles.Count} triangles kept from {parts.Count} part(s); {smallParts} small part(s) under {config.CollisionMinPartSize:0.##} m dropped ({droppedSmall} triangles), " +
                  $"{doorParts} door leaf/leaves dropped ({droppedDoors} triangles)" + (warnings.Count > 0 ? "; " + string.Join(" ", warnings) : "") + ".";
            return col;
        }

        /// <summary>A thin upright slab, door-sized: 1.8-3.2 m tall, DoorwayMinWidth..2.6 m wide, under 0.15 m thick.</summary>
        internal static bool IsDoorLeaf(Vector3 ext, float minWidth)
        {
            float thin = Math.Min(ext.X, ext.Y), wide = Math.Max(ext.X, ext.Y);
            return ext.Z >= 1.8f && ext.Z <= 3.2f && thin < 0.15f && wide >= minWidth && wide <= 2.6f;
        }

        /// <summary>Triangles grouped into parts connected through shared positions (welded at 1 mm).</summary>
        internal static List<List<int>> Components(MeshData mesh)
        {
            var key = new Dictionary<(long, long, long), int>();
            var vid = new int[mesh.Vertices.Count];
            for (int i = 0; i < vid.Length; i++)
            {
                var p = mesh.Vertices[i].Position;
                var k = ((long)Math.Round(p.X * 1000), (long)Math.Round(p.Y * 1000), (long)Math.Round(p.Z * 1000));
                if (!key.TryGetValue(k, out int id)) { id = key.Count; key[k] = id; }
                vid[i] = id;
            }
            var parent = Enumerable.Range(0, key.Count).ToArray();
            int Find(int x) { while (parent[x] != x) { parent[x] = parent[parent[x]]; x = parent[x]; } return x; }
            void Union(int a, int b) { a = Find(a); b = Find(b); if (a != b) parent[a] = b; }
            foreach (var t in mesh.Triangles) { Union(vid[t.A], vid[t.B]); Union(vid[t.B], vid[t.C]); }
            var groups = new Dictionary<int, List<int>>();
            for (int ti = 0; ti < mesh.Triangles.Count; ti++)
            {
                int r = Find(vid[mesh.Triangles[ti].A]);
                if (!groups.TryGetValue(r, out var list)) groups[r] = list = new List<int>();
                list.Add(ti);
            }
            return groups.Values.ToList();
        }

        private static (Vector3, Vector3) Bounds(MeshData mesh, List<int> tris)
        {
            var min = new Vector3(float.MaxValue); var max = new Vector3(float.MinValue);
            foreach (int ti in tris)
            {
                var t = mesh.Triangles[ti];
                foreach (int v in new[] { t.A, t.B, t.C })
                {
                    min = Vector3.Min(min, mesh.Vertices[v].Position);
                    max = Vector3.Max(max, mesh.Vertices[v].Position);
                }
            }
            return (min, max);
        }
    }

    /// <summary>Ray casts against a COL3 model (faces, boxes, spheres), for checks and tests.</summary>
    public static class ColRaycast
    {
        /// <summary>Distance to the first hit along <paramref name="dir"/> (normalised), or null.</summary>
        public static float? Cast(ColModelData col, Vector3 origin, Vector3 dir, float maxDist = 1000f)
        {
            dir = Vector3.Normalize(dir);
            float best = maxDist;
            bool hit = false;
            foreach (var f in col.Faces)
            {
                if (RayTri(origin, dir, col.Vertices[f.A], col.Vertices[f.B], col.Vertices[f.C], out float t) && t < best) { best = t; hit = true; }
            }
            foreach (var b in col.Boxes)
            {
                if (RayBox(origin, dir, b.Min, b.Max, out float t) && t < best) { best = t; hit = true; }
            }
            foreach (var s in col.Spheres)
            {
                if (RaySphere(origin, dir, s.Center, s.Radius, out float t) && t < best) { best = t; hit = true; }
            }
            return hit ? best : (float?)null;
        }

        /// <summary>True if the point is inside a box or sphere (a solid block, as a box fallback makes).</summary>
        public static bool InsideSolid(ColModelData col, Vector3 p)
        {
            foreach (var b in col.Boxes)
                if (p.X > b.Min.X && p.Y > b.Min.Y && p.Z > b.Min.Z && p.X < b.Max.X && p.Y < b.Max.Y && p.Z < b.Max.Z) return true;
            foreach (var s in col.Spheres)
                if ((p - s.Center).Length() < s.Radius) return true;
            return false;
        }

        private static bool RayTri(Vector3 o, Vector3 d, Vector3 a, Vector3 b, Vector3 c, out float t)
        {
            t = 0;
            var e1 = b - a; var e2 = c - a;
            var p = Vector3.Cross(d, e2);
            float det = Vector3.Dot(e1, p);
            if (Math.Abs(det) < 1e-9f) return false;
            float inv = 1f / det;
            var s = o - a;
            float u = Vector3.Dot(s, p) * inv;
            if (u < 0 || u > 1) return false;
            var q = Vector3.Cross(s, e1);
            float v = Vector3.Dot(d, q) * inv;
            if (v < 0 || u + v > 1) return false;
            t = Vector3.Dot(e2, q) * inv;
            return t > 1e-4f;
        }

        private static bool RayBox(Vector3 o, Vector3 d, Vector3 min, Vector3 max, out float t)
        {
            float tmin = 0f, tmax = float.MaxValue;
            for (int i = 0; i < 3; i++)
            {
                float oi = i == 0 ? o.X : i == 1 ? o.Y : o.Z, di = i == 0 ? d.X : i == 1 ? d.Y : d.Z;
                float lo = i == 0 ? min.X : i == 1 ? min.Y : min.Z, hi = i == 0 ? max.X : i == 1 ? max.Y : max.Z;
                if (Math.Abs(di) < 1e-12f) { if (oi < lo || oi > hi) { t = 0; return false; } continue; }
                float t1 = (lo - oi) / di, t2 = (hi - oi) / di;
                if (t1 > t2) { var x = t1; t1 = t2; t2 = x; }
                tmin = Math.Max(tmin, t1); tmax = Math.Min(tmax, t2);
                if (tmin > tmax) { t = 0; return false; }
            }
            t = tmin;
            return true;
        }

        private static bool RaySphere(Vector3 o, Vector3 d, Vector3 c, float r, out float t)
        {
            var m = o - c;
            float b = Vector3.Dot(m, d), cc = Vector3.Dot(m, m) - r * r;
            t = 0;
            if (cc > 0 && b > 0) return false;
            float disc = b * b - cc;
            if (disc < 0) return false;
            t = Math.Max(0f, -b - (float)Math.Sqrt(disc));
            return true;
        }
    }

    /// <summary>COL3 limits and a Wavefront OBJ preview of a collision model.</summary>
    public static class ColChecks
    {
        public static List<string> Limits(ColModelData col)
        {
            var w = new List<string>();
            if (col.Vertices.Count > 65535) w.Add($"{col.Vertices.Count} collision vertices (COL3 face indices are 16-bit, max 65535).");
            if (col.Faces.Count > 65535) w.Add($"{col.Faces.Count} collision faces (over 65535).");
            if (col.Spheres.Count > 65535 || col.Boxes.Count > 65535) w.Add("over 65535 spheres or boxes.");
            const float lim = 255.9f;
            bool Out(Vector3 p) => Math.Abs(p.X) > lim || Math.Abs(p.Y) > lim || Math.Abs(p.Z) > lim;
            if (col.Vertices.Any(Out) || col.Boxes.Any(b => Out(b.Min) || Out(b.Max)) || col.Spheres.Any(s => Out(s.Center)))
                w.Add("coordinates beyond +-256 m (COL3 stores vertices as int16 / 128).");
            return w;
        }

        public static void WriteObj(ColModelData col, string path)
        {
            var ci = CultureInfo.InvariantCulture;
            var sb = new StringBuilder();
            sb.AppendLine($"# collision preview of '{col.Name}' (gta5tomta): {col.Faces.Count} faces, {col.Boxes.Count} boxes, {col.Spheres.Count} spheres");
            sb.AppendLine($"o {col.Name}_mesh");
            foreach (var v in col.Vertices) sb.AppendLine(string.Format(ci, "v {0:0.####} {1:0.####} {2:0.####}", v.X, v.Y, v.Z));
            foreach (var f in col.Faces) sb.AppendLine($"f {f.A + 1} {f.B + 1} {f.C + 1}");
            int baseV = col.Vertices.Count;
            int bi = 0;
            foreach (var b in col.Boxes)
            {
                sb.AppendLine($"o box_{bi++}");
                for (int i = 0; i < 8; i++)
                    sb.AppendLine(string.Format(ci, "v {0:0.####} {1:0.####} {2:0.####}", (i & 4) != 0 ? b.Max.X : b.Min.X, (i & 2) != 0 ? b.Max.Y : b.Min.Y, (i & 1) != 0 ? b.Max.Z : b.Min.Z));
                foreach (var q in new[] { new[] { 0, 2, 3, 1 }, new[] { 4, 5, 7, 6 }, new[] { 0, 1, 5, 4 }, new[] { 2, 6, 7, 3 }, new[] { 0, 4, 6, 2 }, new[] { 1, 3, 7, 5 } })
                    sb.AppendLine($"f {baseV + q[0] + 1} {baseV + q[1] + 1} {baseV + q[2] + 1} {baseV + q[3] + 1}");
                baseV += 8;
            }
            int si = 0;
            foreach (var s in col.Spheres)
            {
                sb.AppendLine($"o sphere_{si++}");
                var c = s.Center; float r = s.Radius;
                var pts = new[] { c + new Vector3(r, 0, 0), c - new Vector3(r, 0, 0), c + new Vector3(0, r, 0), c - new Vector3(0, r, 0), c + new Vector3(0, 0, r), c - new Vector3(0, 0, r) };
                foreach (var p in pts) sb.AppendLine(string.Format(ci, "v {0:0.####} {1:0.####} {2:0.####}", p.X, p.Y, p.Z));
                foreach (var tri in new[] { (0, 2, 4), (2, 1, 4), (1, 3, 4), (3, 0, 4), (2, 0, 5), (1, 2, 5), (3, 1, 5), (0, 3, 5) })
                    sb.AppendLine($"f {baseV + tri.Item1 + 1} {baseV + tri.Item2 + 1} {baseV + tri.Item3 + 1}");
                baseV += 6;
            }
            File.WriteAllText(path, sb.ToString());
        }
    }
}
