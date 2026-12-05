using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using GTA5toMTA.Core.Collision;
using GTA5toMTA.Core.Mesh;
using GTA5toMTA.Core.RenderWare;

namespace GTA5toMTA.Core.Vehicles
{
    /// <summary>
    /// Builds an SA-style vehicle COL3 from the converted model, following a working SA vehicle collision
    /// (reference: 18 spheres, surface 63, damage piece in the sphere's second surface byte, a few roof faces):
    ///  * rows of spheres along the body, sized from the real cross-section, sitting above the wheel centres
    ///    so the car never scrapes the ground;
    ///  * each sphere tagged with the SA damage piece of the converted part it overlaps (doors, bonnet, boot,
    ///    bumpers, wings), which is what SA uses to damage / detach panels;
    ///  * the GTA V chassis faces (or a hull when there are none), surface 63;
    ///  * a closed low-poly shadow mesh (convex hull of the body and wheels).
    /// </summary>
    public static class VehicleCollisionBuilder
    {
        /// <summary>SA surface id for vehicle bodies (CAR); used by the reference vehicle's spheres and faces.</summary>
        public const byte SurfaceCar = 63;

        /// <summary>SA car piece ids stored in a sphere's surface flag byte (reference: 1 bonnet, 2 boot, 3/4 bumpers, 5-8 doors).</summary>
        public static readonly IReadOnlyDictionary<string, byte> PieceIds = new Dictionary<string, byte>(StringComparer.OrdinalIgnoreCase)
        {
            ["bonnet"] = 1, ["boot"] = 2, ["bump_front"] = 3, ["bump_rear"] = 4,
            ["door_lf"] = 5, ["door_rf"] = 6, ["door_lr"] = 7, ["door_rr"] = 8,
            ["wing_lf"] = 9, ["wing_rf"] = 10
        };

        public sealed class Options
        {
            /// <summary>Sphere bottoms stay this fraction of the wheel radius below the wheel centre (ground clearance).</summary>
            public float FloorBelowWheelCentre { get; set; } = 0.25f;
            public float RowSpacing { get; set; } = 0.75f;
            public int MinRows { get; set; } = 5;
            public int MaxRows { get; set; } = 10;
            public int ShadowDirections { get; set; } = 96;
        }

        public static ColModelData Build(VehicleConversionResult veh, ColModelData sourceCol, string name, List<string> logs, Options options = null)
        {
            options ??= new Options();
            var scene = veh.Scene;
            var world = VehicleExtrasWriter.ComputeFrameWorld(scene.Frames);

            // 1. Body points (world space), per part bounds. Damaged copies and wheels are skipped.
            var body = new List<Vector3>();
            var partMin = new Dictionary<string, Vector3>(StringComparer.OrdinalIgnoreCase);
            var partMax = new Dictionary<string, Vector3>(StringComparer.OrdinalIgnoreCase);
            var seen = new HashSet<(int, int, int)>();
            foreach (var g in scene.Geometries)
            {
                string frame = scene.Frames[g.FrameIndex].Name ?? string.Empty;
                if (frame.Equals("wheel", StringComparison.OrdinalIgnoreCase) || frame.EndsWith("_dam", StringComparison.OrdinalIgnoreCase))
                    continue;
                string part = frame.EndsWith("_ok", StringComparison.OrdinalIgnoreCase) ? frame.Substring(0, frame.Length - 3) : frame;
                var m = world[g.FrameIndex];
                foreach (var v in g.Mesh.Vertices)
                {
                    var p = Vector3.Transform(v.Position, m);
                    // One point per position (1 mm): UV/normal seam twins and coplanar overlay layers (livery, decals)
                    // would otherwise weight the slice percentiles toward wherever the mesh has extra copies.
                    if (!seen.Add(((int)MathF.Round(p.X * 1000f), (int)MathF.Round(p.Y * 1000f), (int)MathF.Round(p.Z * 1000f))))
                        continue;
                    body.Add(p);
                    partMin[part] = partMin.TryGetValue(part, out var mn) ? Vector3.Min(mn, p) : p;
                    partMax[part] = partMax.TryGetValue(part, out var mx) ? Vector3.Max(mx, p) : p;
                }
            }
            if (body.Count == 0) return sourceCol;

            var bbMin = body.Aggregate(Vector3.Min);
            var bbMax = body.Aggregate(Vector3.Max);

            // 2. Wheels.
            var wheelDummies = new[] { "wheel_lf_dummy", "wheel_rf_dummy", "wheel_lb_dummy", "wheel_rb_dummy" }
                .Select(n => scene.Frames.FindIndex(f => string.Equals(f.Name, n, StringComparison.OrdinalIgnoreCase)))
                .Where(i => i >= 0).Select(i => world[i].Translation).ToList();
            float wheelR = veh.WheelDiameter > 0.05f ? veh.WheelDiameter * 0.5f : 0.35f;
            float wheelCentreZ = wheelDummies.Count > 0 ? wheelDummies.Average(p => p.Z) : bbMin.Z + wheelR;
            float floorZ = wheelCentreZ - options.FloorBelowWheelCentre * wheelR;

            var col = new ColModelData { Name = ColConverter.TruncateColName(name) };

            // 3. Sphere rows.
            float length = bbMax.Y - bbMin.Y;
            int rows = Math.Clamp((int)Math.Round(length / options.RowSpacing) + 1, options.MinRows, options.MaxRows);
            var front = SliceWidening(body, bbMax.Y - 0.3f, 0.3f, length, floorZ);
            var rear = SliceWidening(body, bbMin.Y + 0.3f, 0.3f, length, floorZ);
            float yFront = bbMax.Y - (front.HasValue ? front.Value.Radius : 0.4f);
            float yRear = bbMin.Y + (rear.HasValue ? rear.Value.Radius : 0.4f);
            float spacing = (yFront - yRear) / (rows - 1);
            float window = Math.Max(0.3f, spacing * 0.5f);

            for (int i = 0; i < rows; i++)
            {
                float y = yFront - spacing * i;
                var s = SliceWidening(body, y, window, length, floorZ);
                if (!s.HasValue) continue;
                var sl = s.Value;
                float r = sl.Radius;
                if (i == 0) y = Math.Min(y, bbMax.Y - r);
                if (i == rows - 1) y = Math.Max(y, bbMin.Y + r);
                float z = sl.ZLow + r;
                float off = sl.HalfWidth - r;

                if (off < 0.15f)
                {
                    AddSphere(col, new Vector3(sl.CenterX, y, z), r, sl.CenterX, partMin, partMax);
                }
                else
                {
                    AddSphere(col, new Vector3(sl.CenterX - off, y, z), r, sl.CenterX, partMin, partMax);
                    AddSphere(col, new Vector3(sl.CenterX + off, y, z), r, sl.CenterX, partMin, partMax);
                    if (off > r * 1.2f)
                        AddSphere(col, new Vector3(sl.CenterX, y, z), r, sl.CenterX, partMin, partMax);
                }
            }

            // 4. Faces: GTA V chassis faces when available, otherwise a coarse hull. Surface = CAR.
            if (sourceCol != null && sourceCol.Faces.Count > 0)
            {
                col.Vertices.AddRange(sourceCol.Vertices);
                foreach (var f in sourceCol.Faces)
                    col.Faces.Add(new ColFace { A = f.A, B = f.B, C = f.C, Material = SurfaceCar, Light = f.Light == 0 ? (byte)255 : f.Light });
            }
            else
            {
                var hull = ConvexHull(SupportPoints(body, 26));
                col.Vertices.AddRange(hull.Vertices);
                foreach (var f in hull.Faces)
                    col.Faces.Add(new ColFace { A = f.A, B = f.B, C = f.C, Material = SurfaceCar, Light = 255 });
            }

            // 5. Shadow mesh: hull of body + wheel rims.
            var shadowPts = new List<Vector3>(body);
            float halfWidth = Math.Max(0.05f, veh.WheelWidth * 0.5f);
            foreach (var wc in wheelDummies)
            {
                for (int k = 0; k < 16; k++)
                {
                    double a = k * Math.PI / 8;
                    float dy = (float)Math.Cos(a) * wheelR, dz = (float)Math.Sin(a) * wheelR;
                    shadowPts.Add(new Vector3(wc.X - halfWidth, wc.Y + dy, wc.Z + dz));
                    shadowPts.Add(new Vector3(wc.X + halfWidth, wc.Y + dy, wc.Z + dz));
                }
            }
            var shadow = ConvexHull(SupportPoints(shadowPts, options.ShadowDirections));
            col.ShadowVertices.AddRange(shadow.Vertices);
            foreach (var f in shadow.Faces)
                col.ShadowFaces.Add(new ColFace { A = f.A, B = f.B, C = f.C, Material = SurfaceCar, Light = 255 });

            // 6. Bounds: the whole visual model, wheels included (as in the reference).
            ColConverter.FinalizeBounds(col);
            var visMin = veh.OverallBounds != null ? Vector3.Min(veh.OverallBounds.Min, col.Bounds.Min) : col.Bounds.Min;
            var visMax = veh.OverallBounds != null ? Vector3.Max(veh.OverallBounds.Max, col.Bounds.Max) : col.Bounds.Max;
            col.Bounds = new BoundingBox3 { Min = visMin, Max = visMax };
            col.BoundingRadius = (visMax - visMin).Length() * 0.5f;

            var pieces = col.Spheres.GroupBy(s => s.Surface.Flag).OrderBy(g => g.Key)
                .Select(g => $"{PieceName(g.Key)}x{g.Count()}");
            logs?.Add($"Vehicle COL3: {col.Spheres.Count} spheres ({string.Join(", ", pieces)}), {col.Faces.Count} faces " +
                      $"({(sourceCol != null && sourceCol.Faces.Count > 0 ? "GTA V chassis bound" : "hull")}), shadow mesh {col.ShadowFaces.Count} faces; " +
                      $"sphere floor Z {floorZ:0.###} (wheel centre {wheelCentreZ:0.###}, radius {wheelR:0.###}).");
            return col;
        }

        public static string PieceName(byte piece)
        {
            foreach (var kv in PieceIds)
                if (kv.Value == piece) return kv.Key;
            return piece == 0 ? "body" : "piece" + piece;
        }

        private struct SliceInfo
        {
            public float ZLow, ZTop, CenterX, HalfWidth, Radius;
        }

        /// <summary>Low-poly meshes can leave a row with too few vertices: widen the window until it has enough.</summary>
        private static SliceInfo? SliceWidening(List<Vector3> pts, float y, float halfWindow, float length, float floorZ)
        {
            for (float w = halfWindow; ; w *= 2f)
            {
                var s = Slice(pts, y, w, floorZ);
                if (s.HasValue || w >= length) return s;
            }
        }

        private static SliceInfo? Slice(List<Vector3> pts, float y, float halfWindow, float floorZ)
        {
            var xs = new List<float>();
            var zs = new List<float>();
            foreach (var p in pts)
            {
                if (Math.Abs(p.Y - y) > halfWindow) continue;
                xs.Add(p.X);
                zs.Add(p.Z);
            }
            if (xs.Count < 8) return null;
            xs.Sort();
            zs.Sort();
            float xMin = Percentile(xs, 0.02f), xMax = Percentile(xs, 0.98f);
            float zTop = Percentile(zs, 0.98f);
            float zLow = Math.Max(Percentile(zs, 0.03f), floorZ);
            float h = zTop - zLow;
            if (h < 0.1f) return null;
            float halfW = (xMax - xMin) * 0.5f;
            float r = Math.Clamp(h * 0.5f, 0.2f, 1.1f);
            r = Math.Min(r, Math.Max(0.2f, halfW));
            return new SliceInfo { ZLow = zLow, ZTop = zTop, CenterX = (xMin + xMax) * 0.5f, HalfWidth = halfW, Radius = r };
        }

        private static float Percentile(List<float> sorted, float q) => sorted[Math.Clamp((int)(q * (sorted.Count - 1)), 0, sorted.Count - 1)];

        private static void AddSphere(ColModelData col, Vector3 c, float r, float centreX, Dictionary<string, Vector3> partMin, Dictionary<string, Vector3> partMax)
        {
            byte piece = PickPiece(c, r, centreX, partMin, partMax);
            col.Spheres.Add(new ColSphere
            {
                Center = c,
                Radius = r,
                // material, piece, lighting bytes as in the reference vehicle (63 / piece / 187 / 64)
                Surface = new ColSurface { Material = SurfaceCar, Flag = piece, Brightness = 187, Light = 64 }
            });
        }

        private static byte PickPiece(Vector3 c, float r, float centreX, Dictionary<string, Vector3> partMin, Dictionary<string, Vector3> partMax)
        {
            int side = Math.Abs(c.X - centreX) < 0.15f ? 0 : Math.Sign(c.X - centreX);

            bool InY(string part, float tol) =>
                partMin.TryGetValue(part, out var mn) && c.Y >= mn.Y - tol && c.Y <= partMax[part].Y + tol;
            bool OnSide(string part) =>
                partMin.TryGetValue(part, out var mn) && Math.Sign((mn.X + partMax[part].X) * 0.5f - centreX) == side;

            if (side != 0)
            {
                foreach (var door in new[] { "door_lf", "door_rf", "door_lr", "door_rr" })
                    if (InY(door, 0.05f) && OnSide(door)) return PieceIds[door];
            }
            if (partMin.TryGetValue("bump_front", out var bf) && c.Y + r * 0.5f >= bf.Y) return PieceIds["bump_front"];
            if (partMax.TryGetValue("bump_rear", out var br) && c.Y - r * 0.5f <= br.Y) return PieceIds["bump_rear"];
            if (side != 0)
            {
                foreach (var wing in new[] { "wing_lf", "wing_rf" })
                    if (InY(wing, 0.05f) && OnSide(wing)) return PieceIds[wing];
            }
            if (InY("bonnet", 0f)) return PieceIds["bonnet"];
            if (InY("boot", 0f)) return PieceIds["boot"];
            return 0;
        }

        /// <summary>Support points of the cloud along evenly spread directions (scaled to the cloud's extent).</summary>
        public static List<Vector3> SupportPoints(List<Vector3> pts, int directions)
        {
            var mn = pts.Aggregate(Vector3.Min);
            var mx = pts.Aggregate(Vector3.Max);
            var ext = Vector3.Max((mx - mn) * 0.5f, new Vector3(1e-3f));
            var result = new List<Vector3>();
            double golden = Math.PI * (3 - Math.Sqrt(5));
            for (int i = 0; i < directions; i++)
            {
                double yy = 1 - 2 * (i + 0.5) / directions;
                double rad = Math.Sqrt(1 - yy * yy);
                var d = new Vector3((float)(Math.Cos(golden * i) * rad), (float)yy, (float)(Math.Sin(golden * i) * rad));
                var dw = d / ext;
                float best = float.MinValue;
                Vector3 bp = pts[0];
                foreach (var p in pts)
                {
                    float dot = Vector3.Dot(p, dw);
                    if (dot > best) { best = dot; bp = p; }
                }
                if (!result.Exists(q => (q - bp).LengthSquared() < 1e-4f)) result.Add(bp);
            }
            return result;
        }

        /// <summary>Incremental 3D convex hull (closed, outward-wound, no overlapping faces). Fine for a few hundred points.</summary>
        public static (List<Vector3> Vertices, List<ColFace> Faces) ConvexHull(List<Vector3> pts)
        {
            var empty = (new List<Vector3>(), new List<ColFace>());
            if (pts.Count < 4) return empty;
            var mn = pts.Aggregate(Vector3.Min);
            var mx = pts.Aggregate(Vector3.Max);
            float eps = Math.Max(1e-5f, (mx - mn).Length() * 1e-5f);

            // Initial tetrahedron.
            int i0 = 0;
            for (int i = 1; i < pts.Count; i++) if (pts[i].X < pts[i0].X) i0 = i;
            int i1 = -1; float best = -1;
            for (int i = 0; i < pts.Count; i++) { float d = (pts[i] - pts[i0]).LengthSquared(); if (d > best) { best = d; i1 = i; } }
            int i2 = -1; best = -1;
            for (int i = 0; i < pts.Count; i++)
            {
                float d = Vector3.Cross(pts[i1] - pts[i0], pts[i] - pts[i0]).LengthSquared();
                if (d > best) { best = d; i2 = i; }
            }
            var n012 = Vector3.Cross(pts[i1] - pts[i0], pts[i2] - pts[i0]);
            int i3 = -1; best = -1;
            for (int i = 0; i < pts.Count; i++)
            {
                float d = Math.Abs(Vector3.Dot(n012, pts[i] - pts[i0]));
                if (d > best) { best = d; i3 = i; }
            }
            if (best <= eps * n012.Length()) return empty;

            var faces = new List<int[]>();
            var interior = (pts[i0] + pts[i1] + pts[i2] + pts[i3]) * 0.25f;
            void AddFace(int a, int b, int c)
            {
                var n = Vector3.Cross(pts[b] - pts[a], pts[c] - pts[a]);
                if (Vector3.Dot(n, interior - pts[a]) > 0) faces.Add(new[] { a, c, b });
                else faces.Add(new[] { a, b, c });
            }
            AddFace(i0, i1, i2); AddFace(i0, i1, i3); AddFace(i0, i2, i3); AddFace(i1, i2, i3);

            for (int p = 0; p < pts.Count; p++)
            {
                if (p == i0 || p == i1 || p == i2 || p == i3) continue;
                var visible = new List<int>();
                for (int f = 0; f < faces.Count; f++)
                {
                    var fa = faces[f];
                    var n = Vector3.Cross(pts[fa[1]] - pts[fa[0]], pts[fa[2]] - pts[fa[0]]);
                    float len = n.Length();
                    if (len <= 1e-12f) continue;
                    if (Vector3.Dot(n / len, pts[p] - pts[fa[0]]) > eps) visible.Add(f);
                }
                if (visible.Count == 0) continue;

                var edges = new HashSet<(int, int)>();
                foreach (int f in visible)
                {
                    var fa = faces[f];
                    for (int k = 0; k < 3; k++) edges.Add((fa[k], fa[(k + 1) % 3]));
                }
                var horizon = edges.Where(e => !edges.Contains((e.Item2, e.Item1))).ToList();
                foreach (int f in visible.OrderByDescending(x => x)) faces.RemoveAt(f);
                foreach (var e in horizon) faces.Add(new[] { e.Item1, e.Item2, p });
            }

            var map = new Dictionary<int, ushort>();
            var verts = new List<Vector3>();
            var outFaces = new List<ColFace>();
            ushort M(int i)
            {
                if (!map.TryGetValue(i, out var n)) { n = (ushort)verts.Count; map[i] = n; verts.Add(pts[i]); }
                return n;
            }
            foreach (var f in faces) outFaces.Add(new ColFace { A = M(f[0]), B = M(f[1]), C = M(f[2]) });
            return (verts, outFaces);
        }
    }
}
