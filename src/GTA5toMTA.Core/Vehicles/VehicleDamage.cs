using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using GTA5toMTA.Core.Mesh;

namespace GTA5toMTA.Core.Vehicles
{
    /// <summary>Where each SA damage part came from, for the vehicle report.</summary>
    public sealed class DamagePartInfo
    {
        public string Part { get; set; }
        /// <summary>"bone" (GTA V bone / fragment child), "split" (separate mesh pieces moved out of the body) or "missing".</summary>
        public string Source { get; set; }
        public int Triangles { get; set; }
        /// <summary>"generated" (deformed copy), "copy" (intensity 0 or generation off) or "none".</summary>
        public string Damaged { get; set; }
        public float Intensity { get; set; }
        /// <summary>Largest vertex movement between _ok and _dam (metres).</summary>
        public float MaxDeformation { get; set; }
        public float[] HingeLocal { get; set; }
        /// <summary>Part 10 (B3): quality of the generated _dam mesh (null when not generated).</summary>
        public DamageMeshStats Check { get; set; }
    }

    /// <summary>
    /// Native SA crash-damage support for converted vehicles: finds panels that GTA V left inside the body mesh, and
    /// builds deformed _dam meshes. No shaders: SA swaps _ok for _dam, swings and detaches parts by itself.
    /// </summary>
    internal static class VehicleDamage
    {
        /// <summary>One connected piece of the body mesh (triangles sharing welded positions).</summary>
        internal sealed class Piece
        {
            public List<int> Triangles = new List<int>();
            public Vector3 Min = new Vector3(float.MaxValue), Max = new Vector3(float.MinValue);
            public float Area;
            /// <summary>Area-weighted |normal.Z|: 1 = flat horizontal panel, 0 = vertical.</summary>
            public float FlatNess;
            public bool HasGlass, HasLight, HasInterior, AllGlass;
            public Vector3 Center => (Min + Max) * 0.5f;
            public Vector3 Size => Max - Min;
        }

        /// <summary>Car layout used to recognise panels.</summary>
        internal sealed class BodyLayout
        {
            public BoundingBox3 Bounds;
            public float FrontAxleY, RearAxleY, WheelCenterZ, WheelRadius;
            public float? WindscreenY;
            public float HalfWidth => Math.Max(Math.Abs(Bounds.Min.X), Math.Abs(Bounds.Max.X));
            public float Width => Bounds.Size.X;
        }

        internal static List<Piece> FindPieces(VehicleConverter.PartMeshAccumulator acc)
        {
            var verts = acc.Vertices;
            var tris = acc.Triangles;
            // Connected = shares a position AND a normal: separately modelled panels that touch along a sharp edge
            // (bonnet against grille, bumper against body) stay apart, a smooth panel stays whole.
            var ids = new Dictionary<(long, long, long, int), int>();
            int Weld(MeshVertex v)
            {
                var p = v.Position; var n = v.Normal;
                int nk = (int)Math.Round(n.X * 6) * 169 + (int)Math.Round(n.Y * 6) * 13 + (int)Math.Round(n.Z * 6);
                var k = ((long)Math.Round(p.X * 1000), (long)Math.Round(p.Y * 1000), (long)Math.Round(p.Z * 1000), nk);
                if (!ids.TryGetValue(k, out int id)) ids[k] = id = ids.Count;
                return id;
            }
            var triW = new int[tris.Count * 3];
            for (int t = 0; t < tris.Count; t++)
            {
                triW[t * 3] = Weld(verts[tris[t].A]);
                triW[t * 3 + 1] = Weld(verts[tris[t].B]);
                triW[t * 3 + 2] = Weld(verts[tris[t].C]);
            }
            var parent = new int[ids.Count];
            for (int i = 0; i < parent.Length; i++) parent[i] = i;
            int Find(int x) { while (parent[x] != x) x = parent[x] = parent[parent[x]]; return x; }
            void Union(int a, int b) { a = Find(a); b = Find(b); if (a != b) parent[b] = a; }
            for (int t = 0; t < tris.Count; t++) { Union(triW[t * 3], triW[t * 3 + 1]); Union(triW[t * 3], triW[t * 3 + 2]); }

            var byRoot = new Dictionary<int, Piece>();
            var flatSum = new Dictionary<Piece, float>();
            for (int t = 0; t < tris.Count; t++)
            {
                int root = Find(triW[t * 3]);
                if (!byRoot.TryGetValue(root, out var pc)) byRoot[root] = pc = new Piece();
                pc.Triangles.Add(t);
                var tr = tris[t];
                var p0 = verts[tr.A].Position; var p1 = verts[tr.B].Position; var p2 = verts[tr.C].Position;
                pc.Min = Vector3.Min(pc.Min, Vector3.Min(p0, Vector3.Min(p1, p2)));
                pc.Max = Vector3.Max(pc.Max, Vector3.Max(p0, Vector3.Max(p1, p2)));
                var n = Vector3.Cross(p1 - p0, p2 - p0);
                float len = n.Length();
                float area = len * 0.5f;
                pc.Area += area;
                if (len > 0) pc.FlatNess += Math.Abs(n.Z / len) * area;
                var mat = acc.Materials[tr.MaterialIndex];
                string role = mat.Role ?? "";
                bool glass = role.Equals(nameof(VehicleMaterialRole.Glass), StringComparison.OrdinalIgnoreCase);
                pc.HasGlass |= glass;
                pc.HasLight |= role.Equals(nameof(VehicleMaterialRole.Lights), StringComparison.OrdinalIgnoreCase);
                pc.HasInterior |= role.Equals(nameof(VehicleMaterialRole.Interior), StringComparison.OrdinalIgnoreCase)
                                  || role.Equals(nameof(VehicleMaterialRole.Dash), StringComparison.OrdinalIgnoreCase);
                if (pc.Triangles.Count == 1) pc.AllGlass = glass; else pc.AllGlass &= glass;
            }
            foreach (var pc in byRoot.Values) pc.FlatNess = pc.Area > 0 ? pc.FlatNess / pc.Area : 0f;
            return byRoot.Values.ToList();
        }

        private static bool Inside(Piece small, Vector3 min, Vector3 max, float tol) =>
            small.Min.X >= min.X - tol && small.Max.X <= max.X + tol &&
            small.Min.Y >= min.Y - tol && small.Max.Y <= max.Y + tol &&
            small.Min.Z >= min.Z - tol && small.Max.Z <= max.Z + tol;

        /// <summary>
        /// Picks the body pieces that make up a panel. Returns null when nothing qualifies. Rules use the axles, the
        /// wheel top and the windscreen, so they follow the car's proportions instead of fixed coordinates.
        /// </summary>
        internal static List<Piece> SelectPanel(string part, List<Piece> pieces, BodyLayout b, HashSet<Piece> taken)
        {
            float wheelTop = b.WheelCenterZ + b.WheelRadius;
            var seeds = new List<Piece>();
            foreach (var p in pieces)
            {
                if (taken.Contains(p)) continue;
                var c = p.Center; var s = p.Size;
                switch (part)
                {
                    case "bonnet_ok":
                        // Flat, wide, centred panel in front of the windscreen and above the wheel tops.
                        float bonnetRear = (b.WindscreenY ?? (b.FrontAxleY - 0.6f)) + 0.15f;
                        if (!p.HasGlass && !p.HasLight && !p.HasInterior && p.Min.Y > bonnetRear && p.Max.Z > wheelTop
                            && p.FlatNess >= 0.65f && s.X >= 0.45f * b.Width && Math.Abs(c.X) < 0.15f * b.HalfWidth && p.Area >= 0.15f)
                            seeds.Add(p);
                        break;
                    case "boot_ok":
                        // Tailgate / boot lid: centred pieces behind the rear axle, above the bumper (glass included).
                        if (!p.HasLight && !p.HasInterior && c.Y < b.RearAxleY && p.Max.Y < b.RearAxleY + 0.3f
                            && p.Min.Z > b.WheelCenterZ + 0.5f * b.WheelRadius && Math.Abs(c.X) < 0.55f * b.HalfWidth)
                            seeds.Add(p);
                        break;
                    case "bump_rear_ok":
                        if (!p.HasGlass && c.Y < b.RearAxleY - 0.2f && p.Max.Z < wheelTop + 0.02f && p.Min.Z < b.WheelCenterZ + 0.2f
                            && s.X >= 0.5f * b.Width && p.Area >= 0.1f)
                            seeds.Add(p);
                        break;
                    case "bump_front_ok":
                        if (!p.HasGlass && c.Y > b.FrontAxleY + 0.2f && p.Max.Z < wheelTop + 0.15f && p.Min.Z < b.WheelCenterZ + 0.2f
                            && s.X >= 0.5f * b.Width && p.Area >= 0.1f)
                            seeds.Add(p);
                        break;
                }
            }
            if (seeds.Count == 0) return null;
            if (part == "boot_ok" && seeds.Sum(p => p.Area) < 0.1f) return null;

            // Small attachments (badges, trims, lenses) fully inside the panel's box go with it.
            var min = new Vector3(float.MaxValue); var max = new Vector3(float.MinValue);
            foreach (var p in seeds) { min = Vector3.Min(min, p.Min); max = Vector3.Max(max, p.Max); }
            float seedArea = seeds.Sum(p => p.Area);
            var result = new List<Piece>(seeds);
            foreach (var p in pieces)
            {
                if (taken.Contains(p) || result.Contains(p) || p.HasInterior) continue;
                if (p.Area < 0.2f * seedArea && Inside(p, min, max, 0.02f) && (part != "bonnet_ok" || p.Min.Z >= min.Z - 0.03f))
                    result.Add(p);
            }
            return result;
        }

        /// <summary>Moves the selected pieces' triangles from the body into a new part accumulator.</summary>
        internal static VehicleConverter.PartMeshAccumulator MovePieces(VehicleConverter.PartMeshAccumulator body, List<Piece> pieces, string partName)
        {
            var moved = new HashSet<int>(pieces.SelectMany(p => p.Triangles));
            var part = new VehicleConverter.PartMeshAccumulator(partName);
            var keepTris = new List<MeshTriangle>(body.Triangles.Count - moved.Count);
            var matMap = new Dictionary<int, int>();
            for (int t = 0; t < body.Triangles.Count; t++)
            {
                var tr = body.Triangles[t];
                if (!moved.Contains(t)) { keepTris.Add(tr); continue; }
                if (!matMap.TryGetValue(tr.MaterialIndex, out int mi))
                {
                    mi = part.Materials.Count;
                    part.Materials.Add(body.Materials[tr.MaterialIndex]);
                    matMap[tr.MaterialIndex] = mi;
                }
                int b = part.Vertices.Count;
                part.Vertices.Add(body.Vertices[tr.A]);
                part.Vertices.Add(body.Vertices[tr.B]);
                part.Vertices.Add(body.Vertices[tr.C]);
                part.Triangles.Add(new MeshTriangle(b, b + 1, b + 2, mi));
            }
            body.Triangles.Clear();
            body.Triangles.AddRange(keepTris);   // unused body vertices are dropped when the mesh is welded
            return part;
        }

        /// <summary>
        /// Dark panel under the bonnet: the bonnet's main pieces copied down by <paramref name="depth"/>, so the engine
        /// bay is closed when SA removes the bonnet. Added to the body.
        /// </summary>
        internal static int AddEngineBayPanel(VehicleConverter.PartMeshAccumulator body, VehicleConverter.PartMeshAccumulator bonnet, float depth)
        {
            if (bonnet.Triangles.Count == 0) return 0;
            // Copy the SA plugin settings (reflection/specular/MatFX) of an opaque bonnet material, then make it a plain
            // dark untextured surface. A non-marker colour, so SA does not repaint it.
            var src = bonnet.Materials.FirstOrDefault(m => !m.HasAlpha) ?? bonnet.Materials[0];
            var mat = src.CloneShallow();
            mat.Name = "enginebay";
            mat.DiffuseTextureName = null;
            mat.LiveryTextureName = null;
            mat.HasAlpha = false;
            mat.DiffuseColor = new RgbaColor(34, 34, 36, 255);
            mat.Role = nameof(VehicleMaterialRole.Default);
            if (src.Effects != null)
                mat.Effects = new SaMaterialEffects
                {
                    Ambient = src.Effects.Ambient,
                    Specular = src.Effects.Specular,
                    Diffuse = src.Effects.Diffuse,
                    ReflectionIntensity = src.Effects.ReflectionIntensity,
                    SpecularLevel = src.Effects.SpecularLevel,
                    SpecularTexture = src.Effects.SpecularTexture
                    // no env map: the engine bay is not shiny
                };
            int mi = body.Materials.Count;
            body.Materials.Add(mat);
            var bb = BoundingBox3.FromVertices(bonnet.Vertices);
            float floorZ = bb.Min.Z - depth;
            int added = 0;
            foreach (var tr in bonnet.Triangles)
            {
                var a = bonnet.Vertices[tr.A]; var bv = bonnet.Vertices[tr.B]; var c = bonnet.Vertices[tr.C];
                var n = Vector3.Cross(bv.Position - a.Position, c.Position - a.Position);
                if (n.LengthSquared() < 1e-12f || n.Z <= 0) continue;   // top-facing skin only
                MeshVertex Down(MeshVertex v)
                {
                    // Follow the bonnet's curve, but never higher than the bonnet's lowest point minus the depth.
                    float z = Math.Min(v.Position.Z - depth, Math.Max(floorZ, v.Position.Z - depth));
                    return new MeshVertex { Position = new Vector3(v.Position.X, v.Position.Y, z), Normal = Vector3.UnitZ, Uv = Vector2.Zero, Color = RgbaColor.White };
                }
                int b0 = body.Vertices.Count;
                body.Vertices.Add(Down(a)); body.Vertices.Add(Down(bv)); body.Vertices.Add(Down(c));
                body.Triangles.Add(new MeshTriangle(b0, b0 + 1, b0 + 2, mi));
                added++;
            }
            return added;
        }

        /// <summary>
        /// Hinge (dummy position) for a part with no GTA V bone, following the stock SA layout: bonnet at its rear edge by
        /// the windscreen, boot at its top-front edge, bumpers at one end so a loose bumper hangs from that end.
        /// </summary>
        internal static Vector3 EstimateHinge(string part, BoundingBox3 bb)
        {
            var c = bb.Center;
            switch (part)
            {
                case "door_lf_ok":
                case "door_lr_ok": return new Vector3(bb.Min.X, bb.Max.Y - 0.04f, c.Z);
                case "door_rf_ok":
                case "door_rr_ok": return new Vector3(bb.Max.X, bb.Max.Y - 0.04f, c.Z);
                case "bonnet_ok": return new Vector3(c.X, bb.Min.Y + 0.04f, bb.Max.Z - 0.05f);
                case "boot_ok": return new Vector3(c.X, bb.Max.Y - 0.04f, bb.Max.Z - 0.05f);
                case "bump_front_ok": return new Vector3(bb.Max.X - 0.05f, c.Y, c.Z);
                case "bump_rear_ok": return new Vector3(bb.Min.X + 0.05f, c.Y, c.Z);
                default: return c;
            }
        }

        /// <summary>
        /// Deformed copy of a part mesh (positions relative to the part's dummy = hinge). The displacement depends on
        /// the position only, so vertices that share a position stay together (no cracks). UVs, materials and the
        /// triangle list are unchanged, so the TXD still matches.
        /// </summary>
        /// <summary>Diagnostics only: use the pre-Part-10 generator (no subdivision, triangle-scale noise, unbounded dents).</summary>
        internal static bool UseLegacyGenerator = Environment.GetEnvironmentVariable("GTA5TOMTA_LEGACY_DAMAGE") == "1";

        /// <summary>Inward move a generated _dam part may not exceed (metres): bonnet stays above the engine-bay panel.</summary>
        internal static float InwardLimit(string part, float intensity, DamageSettings s)
        {
            float lim = s.MaxDentDepth * intensity * 1.25f;
            if (DamageSettings.PartKey(part) == "bonnet" && s.FillEngineBay) lim = Math.Min(lim, 0.5f * s.EngineBayDepth);
            return lim;
        }

        /// <summary>
        /// Part 10 (B2): deformed copy of a part mesh. The copy is first subdivided so no edge is longer than
        /// <see cref="DamageSettings.DamageSubdivideEdge"/> (UVs, colours and normals interpolated, materials kept), then
        /// moved by smooth, low-frequency dents and bends that depend on the position only (no cracks at UV seams).
        /// The inward move is soft-clamped to <see cref="InwardLimit"/>. Normals are the authored ones rotated by how much
        /// the angle-weighted surface normal at that position turned, so hard edges stay hard and smooth areas stay smooth.
        /// <paramref name="undeformed"/> is the subdivided copy before moving (same vertex/triangle order), for checks.
        /// </summary>
        internal static MeshData MakeDamaged(MeshData ok, string part, float intensity, float maxDent, int seed, out float maxMove,
            DamageSettings settings, out MeshData undeformed, out float chordError) =>
            MakeDamaged(ok, part, intensity, maxDent, seed, out maxMove, settings, out undeformed, out chordError, 0, out _);

        /// <summary>
        /// As above, with a triangle cap (Part 12; 0 = none). When the dented copy would exceed it, the undented copy is
        /// first simplified (quality-preserving, error limit 1-16 mm) and then subdivided in the dent region and dented,
        /// so the checks still compare one mesh before and after a pure deformation. <paramref name="note"/> says what was done.
        /// </summary>
        internal static MeshData MakeDamaged(MeshData ok, string part, float intensity, float maxDent, int seed, out float maxMove,
            DamageSettings settings, out MeshData undeformed, out float chordError, int cap, out string note)
        {
            chordError = 0f;
            note = null;
            if (UseLegacyGenerator || settings == null)
            {
                undeformed = ok;
                return MakeDamagedLegacy(ok, part, intensity, maxDent, seed, out maxMove);
            }
            maxMove = 0f;
            MeshData NewDam(MeshData from) => new MeshData
            {
                Name = ok.Name + "_dam",
                Vertices = new List<MeshVertex>(from.Vertices),
                Triangles = new List<MeshTriangle>(from.Triangles),
                Materials = ok.Materials,
                SourceBounds = ok.SourceBounds,
                HasNormals = ok.HasNormals,
                HasTexCoords = ok.HasTexCoords,
                HasVertexColors = ok.HasVertexColors,
                HasNightVertexColors = ok.HasNightVertexColors,
                OriginalTriangleCount = ok.OriginalTriangleCount
            };
            if (intensity <= 0f || ok.Vertices.Count == 0)
            {
                undeformed = ok;
                if (cap > 0 && ok.Triangles.Count > cap)
                {
                    var r = Simplify(ok, cap, out float e);
                    note = $"copy simplified {ok.Triangles.Count} -> {r.Triangles.Count} (cap {cap}, error limit {e:0.#} mm)";
                    return NewDam(r);
                }
                return NewDam(ok);
            }

            var bb = BoundingBox3.FromVertices(ok.Vertices);
            var size = bb.Size;
            float scale = Math.Max(0.1f, Math.Max(size.X, Math.Max(size.Y, size.Z)));
            string key = DamageSettings.PartKey(part) ?? "";
            string p = part.ToLowerInvariant();
            Vector3 outward = Outward(part);
            float limit = InwardLimit(part, intensity, settings);

            var rng = new Random(seed * 7919 + StableHash(p));
            int dentCount = 2 + rng.Next(2);
            var centres = new Vector3[dentCount];
            var radii = new float[dentCount];
            var depths = new float[dentCount];
            for (int i = 0; i < dentCount; i++)
            {
                var r = new Vector3((float)rng.NextDouble(), (float)rng.NextDouble(), (float)rng.NextDouble());
                var pt = bb.Min + size * (r * 0.6f + new Vector3(0.2f));
                if (outward.X > 0) pt.X = bb.Max.X; else if (outward.X < 0) pt.X = bb.Min.X;
                if (outward.Y > 0) pt.Y = bb.Max.Y; else if (outward.Y < 0) pt.Y = bb.Min.Y;
                if (outward.Z > 0) pt.Z = bb.Max.Z;
                centres[i] = pt;
                // wide, shallow dents: the radius is a large share of the panel, so the surface bends gently
                radii[i] = scale * (0.25f + 0.15f * (float)rng.NextDouble());
                depths[i] = maxDent * intensity * (0.5f + 0.5f * (float)rng.NextDouble());
            }

            Matrix4x4 bend = Matrix4x4.Identity;
            float deg = (float)(Math.PI / 180.0);
            if (key == "bump_front" || key == "bump_rear")
            {
                float farX = Math.Abs(bb.Min.X) > Math.Abs(bb.Max.X) ? bb.Min.X : bb.Max.X;
                bend = Matrix4x4.CreateRotationY(Math.Sign(farX) * 6f * deg * intensity);
            }
            else if (key == "door")
                bend = Matrix4x4.CreateRotationZ((outward.X < 0 ? -1f : 1f) * 2.5f * deg * intensity);
            else if (key == "boot")
                bend = Matrix4x4.CreateRotationX(-3f * deg * intensity);
            else if (key == "wing")
                bend = Matrix4x4.CreateRotationZ((outward.X < 0 ? -1f : 1f) * 1.5f * deg * intensity);

            // Everything below depends on the position across the panel only (the outward component removed), so all
            // layers stacked along the push direction (outer skin, inner skin, trim, glass channel) move by the same
            // amount and keep their order: the move is one-to-one and cannot make surfaces cross.
            Vector3 Across(Vector3 v) => v - outward * Vector3.Dot(v, outward);
            for (int i = 0; i < dentCount; i++) centres[i] = Across(centres[i]);
            Vector3 Displace(Vector3 v)
            {
                var lat = Across(v);
                float d = 0f;   // inward move
                for (int i = 0; i < dentCount; i++)
                    d += depths[i] * MathF.Exp(-Vector3.DistanceSquared(lat, centres[i]) / (radii[i] * radii[i]));
                // gentle waviness: wavelength about two thirds of the panel, small amplitude (no per-vertex noise)
                d += 0.08f * maxDent * intensity * (ValueNoise(lat * (1.5f / scale), seed) - 0.5f);
                if (key == "bonnet")
                {
                    // buckle: the middle rises, the front edge lifts slightly (Y lies across the bonnet)
                    float t = size.Y > 1e-4f ? (v.Y - bb.Min.Y) / size.Y : 0f;
                    d -= maxDent * 1.1f * intensity * MathF.Sin(MathF.PI * t) * 0.8f + maxDent * 0.4f * intensity * t * t;
                }
                // keep the inward move bounded (soft clamp: smooth, never past the limit)
                if (d > 0f && limit > 0f) d = limit * MathF.Tanh(d / limit);
                return Vector3.Transform(v, bend) - outward * d;
            }
            // Part 12: fine edges only where the dents are (within two radii of a dent centre, where a dent is still
            // over 2% deep); elsewhere only the gentle bend and wave act, so coarser edges are enough.
            float dentEdge = settings.DamageSubdivideEdge;
            float outsideEdge = settings.DamageSubdivideEdgeOutside;
            float Limit(Vector3 a, Vector3 b)
            {
                var lat = Across((a + b) * 0.5f);
                for (int i = 0; i < dentCount; i++)
                    if (Vector3.DistanceSquared(lat, centres[i]) < 4f * radii[i] * radii[i]) return dentEdge;
                return outsideEdge > 0f ? Math.Max(dentEdge, outsideEdge) : 0f;
            }
            if (cap <= 0 || cap > settings.DamageMaxTriangles) cap = settings.DamageMaxTriangles;
            undeformed = Subdivide(ok, dentEdge, int.MaxValue, Limit);
            if (undeformed.Triangles.Count > cap && dentEdge > 0f)
            {
                // Over the cap: first use longer edges in the dents (up to a third of the smallest dent radius, so a
                // dent still spans several triangles), then simplify the undented copy as well.
                float maxEdge = Math.Max(dentEdge, radii.Min() / 3f);
                while (undeformed.Triangles.Count > cap && dentEdge < maxEdge)
                {
                    dentEdge = Math.Min(maxEdge, dentEdge * 1.4f);
                    undeformed = Subdivide(ok, dentEdge, int.MaxValue, Limit);
                }
                // outside the dents only the bend and the wave act: edges up to 1.2 m follow them well enough
                while (undeformed.Triangles.Count > cap && outsideEdge > 0f && outsideEdge < 1.2f)
                {
                    outsideEdge = Math.Min(1.2f, outsideEdge * 2f);
                    undeformed = Subdivide(ok, dentEdge, int.MaxValue, Limit);
                }
                // then a coarser undented copy: a crumpled panel may lose more detail than the clean one (up to
                // DamageSimplifyMaxError)
                var baseMesh = ok; float err = 0f;
                for (int attempt = 0; attempt < 5 && undeformed.Triangles.Count > cap; attempt++)
                {
                    int want = Math.Max(4, (int)(baseMesh.Triangles.Count * (double)cap / undeformed.Triangles.Count * 0.95));
                    baseMesh = Simplify(baseMesh, want, out err, settings.DamageSimplifyMaxError);
                    undeformed = Subdivide(baseMesh, dentEdge, int.MaxValue, Limit);
                }
                note = $"dent edges {dentEdge * 100:0.#} cm, outside {outsideEdge * 100:0.#} cm" + (baseMesh != ok ? $", _ok {ok.Triangles.Count} simplified to {baseMesh.Triangles.Count} first (error limit {err:0.#} mm)" : "") +
                       $": {undeformed.Triangles.Count} triangles (cap {cap}{(undeformed.Triangles.Count > cap ? ", NOT reached: the spike, UV and error rules stop the simplification" : "")})";
            }
            var src = undeformed;
            var dam = NewDam(src);

            int nv = src.Vertices.Count;
            var newPos = new Vector3[nv];
            for (int i = 0; i < nv; i++)
            {
                newPos[i] = Displace(src.Vertices[i].Position);
                maxMove = Math.Max(maxMove, Vector3.Distance(newPos[i], src.Vertices[i].Position));
            }
            // How far a flat triangle stands off the curved dent: the move at an edge's middle against the average move
            // of its ends. Layers closer than twice this may touch after deforming (reported by DamageMeshCheck).
            chordError = 0f;
            foreach (var t in src.Triangles)
                foreach (var (i, j) in new[] { (t.A, t.B), (t.B, t.C), (t.C, t.A) })
                {
                    Vector3 pi = src.Vertices[i].Position, pj = src.Vertices[j].Position;
                    var mid = (pi + pj) * 0.5f;
                    var err = Displace(mid) - mid - ((newPos[i] - pi) + (newPos[j] - pj)) * 0.5f;
                    chordError = Math.Max(chordError, err.Length());
                }

            // Angle-weighted surface normal at each vertex, before and after, from every face at that position (so the
            // two sides of a UV seam turn alike) that faces the same way as the vertex's normal (so the outer skin and
            // the inner skin of a panel that share positions do not cancel out).
            var posId = new Dictionary<Vector3, int>();
            var vid = new int[nv];
            for (int i = 0; i < nv; i++)
            {
                if (!posId.TryGetValue(src.Vertices[i].Position, out int id)) posId[src.Vertices[i].Position] = id = posId.Count;
                vid[i] = id;
            }
            int ntri = src.Triangles.Count;
            var faceOld = new Vector3[ntri];
            var faceNew = new Vector3[ntri];
            var corners = new List<(int Face, float WOld, float WNew)>[posId.Count];
            // Needles (much longer than high) and specks flip their face normal under any bend; leave them out where a
            // vertex has other faces, or their wide corner (near 180 deg) would dominate the angle weighting.
            // Tiers per face: 2 = well shaped, 1 = visible needle, 0 = speck or sliver (no usable normal).
            var tier = new byte[ntri];
            for (int f = 0; f < ntri; f++)
            {
                var t = src.Triangles[f];
                Vector3 a = src.Vertices[t.A].Position, b = src.Vertices[t.B].Position, c = src.Vertices[t.C].Position;
                float area2 = Vector3.Cross(b - a, c - a).Length();
                float longest = MathF.Sqrt(Math.Max(Vector3.DistanceSquared(a, b), Math.Max(Vector3.DistanceSquared(b, c), Vector3.DistanceSquared(c, a))));
                float height = longest > 0f ? area2 / longest : 0f;
                bool visible = area2 >= 2f * DamageMeshCheck.MinVisibleArea && height >= DamageMeshCheck.MinVisibleHeight;
                tier[f] = (byte)(!visible ? 0 : longest <= DamageMeshCheck.NeedleAspect * height ? 2 : 1);
            }
            for (int f = 0; f < ntri; f++)
            {
                var t = src.Triangles[f];
                Vector3 a = src.Vertices[t.A].Position, b = src.Vertices[t.B].Position, c = src.Vertices[t.C].Position;
                Vector3 a2 = newPos[t.A], b2 = newPos[t.B], c2 = newPos[t.C];
                faceOld[f] = SafeNormalize(Vector3.Cross(b - a, c - a));
                faceNew[f] = SafeNormalize(Vector3.Cross(b2 - a2, c2 - a2));
                void Add(int vi, float wo, float wn) => (corners[vid[vi]] ??= new List<(int, float, float)>(6)).Add((f, wo, wn));
                Add(t.A, CornerAngle(a, b, c), CornerAngle(a2, b2, c2));
                Add(t.B, CornerAngle(b, c, a), CornerAngle(b2, c2, a2));
                Add(t.C, CornerAngle(c, a, b), CornerAngle(c2, a2, b2));
            }
            for (int i = 0; i < nv; i++)
            {
                var v = src.Vertices[i];
                v.Position = newPos[i];
                var list = corners[vid[i]];
                if (list != null && v.Normal.LengthSquared() > 1e-12f)
                {
                    Vector3 o = Vector3.Zero, n = Vector3.Zero;
                    // use the best tier of face present on this side (a vertex on specks only keeps its normal)
                    int best = 0;
                    foreach (var (f, _, _) in list)
                        if (Vector3.Dot(faceOld[f], v.Normal) > 0f) best = Math.Max(best, tier[f]);
                    float maxTurn;
                    float minDot = 1f;
                    foreach (var (f, wo, _) in list)
                    {
                        if (Vector3.Dot(faceOld[f], v.Normal) <= 0f) continue;   // the other skin
                        if (best == 0 || tier[f] != best) continue;
                        // the same weight before and after: the average changes only because the faces turned
                        o += faceOld[f] * wo;
                        n += faceNew[f] * wo;
                        if (faceOld[f] != Vector3.Zero && faceNew[f] != Vector3.Zero)
                            minDot = Math.Min(minDot, Vector3.Dot(faceOld[f], faceNew[f]));
                    }
                    maxTurn = MathF.Acos(Math.Clamp(minDot, -1f, 1f));
                    if (o.LengthSquared() > 1e-12f && n.LengthSquared() > 1e-12f)
                    {
                        Vector3 on = Vector3.Normalize(o), nn = Vector3.Normalize(n);
                        var rot = RotationBetween(on, nn);
                        // a vertex normal turns no further than the faces around it did (where they nearly cancel,
                        // their average can swing far on a small change)
                        float turn = MathF.Acos(Math.Clamp(Vector3.Dot(on, nn), -1f, 1f));
                        if (turn > maxTurn && turn > 1e-6f)
                            rot = Quaternion.Slerp(Quaternion.Identity, rot, maxTurn / turn);
                        v.Normal = Vector3.Normalize(Vector3.Transform(v.Normal, rot));
                    }
                }
                dam.Vertices[i] = v;
            }
            dam.SourceBounds = BoundingBox3.FromVertices(dam.Vertices);
            return dam;
        }

        /// <summary>
        /// Part 12: quality-preserving simplification of a part for its _dam copy (half-edge collapses, borders, seams and
        /// material lines kept, no new needles, normals within 25 deg). The error limit starts at 1 mm and doubles up to
        /// 16 mm until <paramref name="target"/> is met; past that the result stays above it.
        /// </summary>
        internal static MeshData Simplify(MeshData mesh, int target, out float errorMm, float maxError = 0.016f)
        {
            errorMm = 0f;
            if (target <= 0 || mesh.Triangles.Count <= target) return mesh;
            MeshData best = mesh;
            for (double err = 0.001; err <= maxError * 1.01; err *= 2)
            {
                double e = err;
                var opt = new DecimationOptions
                {
                    TargetTriangles = target,
                    HalfEdgeCollapse = true,
                    PreserveFeatures = true,
                    TriangleMaxError = _ => e,
                    MaxNormalDeviationDeg = 25,
                    MinNormalDot = Math.Cos(25 * Math.PI / 180.0),
                    SpikeAspect = VehicleFidelity.SpikeAspect,
                    SpikeMinEdge = VehicleFidelity.SpikeMinEdge,
                    MaxUvStretch = 2,
                    FlipNeedles = true
                };
                best = QemDecimator.Decimate(mesh, opt, out var st);
                errorMm = (float)(err * 1000);
                if (st.ReachedTarget) break;
            }
            best.Name = mesh.Name;
            best.SourceBounds = BoundingBox3.FromVertices(best.Vertices);
            return best;
        }

        private static Vector3 SafeNormalize(Vector3 n)
        {
            float len = n.Length();
            return len > 1e-20f && float.IsFinite(len) ? n / len : Vector3.Zero;
        }

        private static float CornerAngle(Vector3 at, Vector3 p, Vector3 q)
        {
            var u = p - at; var w = q - at;
            float l = u.Length() * w.Length();
            return l > 0f ? MathF.Acos(Math.Clamp(Vector3.Dot(u, w) / l, -1f, 1f)) : 0f;
        }

        /// <summary>Shortest rotation taking unit vector <paramref name="from"/> to unit vector <paramref name="to"/>.</summary>
        private static Quaternion RotationBetween(Vector3 from, Vector3 to)
        {
            float d = Vector3.Dot(from, to);
            if (d > 0.999999f) return Quaternion.Identity;
            if (d < -0.999999f)
            {
                var axis = Vector3.Cross(Vector3.UnitX, from);
                if (axis.LengthSquared() < 1e-6f) axis = Vector3.Cross(Vector3.UnitY, from);
                return Quaternion.CreateFromAxisAngle(Vector3.Normalize(axis), MathF.PI);
            }
            var c = Vector3.Cross(from, to);
            return Quaternion.Normalize(new Quaternion(c, 1f + d));
        }

        /// <summary>
        /// Splits every edge longer than <paramref name="maxEdge"/> at its middle, repeatedly, until none is left (or the
        /// triangle cap is reached). A midpoint depends only on the edge's corner positions, so the two sides of a UV
        /// seam get the same position and no T-junction or crack appears. UV, UV2, colours and normals are interpolated;
        /// winding and material are kept.
        /// </summary>
        internal static MeshData Subdivide(MeshData m, float maxEdge, int maxTriangles, Func<Vector3, Vector3, float> edgeLimit = null)
        {
            var verts = new List<MeshVertex>(m.Vertices);
            var tris = new List<MeshTriangle>(m.Triangles);
            if (maxEdge <= 0f) return Copy(m, verts, tris);
            float max2 = maxEdge * maxEdge;
            for (int pass = 0; pass < 8; pass++)
            {
                var mids = new Dictionary<(int, int), int>();
                int Mid(int i, int j)
                {
                    var k = i < j ? (i, j) : (j, i);
                    if (mids.TryGetValue(k, out int id)) return id;
                    MeshVertex a = verts[k.Item1], b = verts[k.Item2];
                    var n = a.Normal + b.Normal;
                    var v = new MeshVertex
                    {
                        Position = (a.Position + b.Position) * 0.5f,
                        Normal = n.LengthSquared() > 1e-12f ? Vector3.Normalize(n) : a.Normal,
                        Uv = (a.Uv + b.Uv) * 0.5f,
                        Uv2 = (a.Uv2 + b.Uv2) * 0.5f,
                        Color = Avg(a.Color, b.Color),
                        NightColor = Avg(a.NightColor, b.NightColor)
                    };
                    verts.Add(v);
                    mids[k] = verts.Count - 1;
                    return verts.Count - 1;
                }
                // The split decision depends on the edge's corner positions only, so every triangle on an edge (both
                // sides of a UV seam too) agrees and no T-junction appears.
                bool Long(int i, int j)
                {
                    Vector3 pi = verts[i].Position, pj = verts[j].Position;
                    if (edgeLimit == null) return Vector3.DistanceSquared(pi, pj) > max2;
                    float lim = edgeLimit(pi, pj);   // symmetric in its two ends: both sides of a seam agree
                    return lim > 0f && Vector3.DistanceSquared(pi, pj) > lim * lim;
                }
                // a whole pass or none: stopping half way would leave T-junctions (cracks)
                int grow = 0;
                foreach (var t in tris)
                    grow += (Long(t.A, t.B) ? 1 : 0) + (Long(t.B, t.C) ? 1 : 0) + (Long(t.C, t.A) ? 1 : 0);
                if (grow == 0 || tris.Count + 3 * grow > maxTriangles) break;
                var next = new List<MeshTriangle>(tris.Count * 2);
                bool any = false;
                foreach (var t in tris)
                {
                    bool sab = Long(t.A, t.B), sbc = Long(t.B, t.C), sca = Long(t.C, t.A);
                    int count = (sab ? 1 : 0) + (sbc ? 1 : 0) + (sca ? 1 : 0);
                    if (count == 0) { next.Add(t); continue; }
                    any = true;
                    int mt = t.MaterialIndex;
                    if (count == 3)
                    {
                        int ab = Mid(t.A, t.B), bc = Mid(t.B, t.C), ca = Mid(t.C, t.A);
                        next.Add(new MeshTriangle(t.A, ab, ca, mt));
                        next.Add(new MeshTriangle(ab, t.B, bc, mt));
                        next.Add(new MeshTriangle(ca, bc, t.C, mt));
                        next.Add(new MeshTriangle(ab, bc, ca, mt));
                        continue;
                    }
                    // rotate so the split edge(s) start at corner 0: (a,b,c) with ab split (and maybe bc)
                    int a = t.A, b = t.B, c = t.C; bool s1 = sab, s2 = sbc;
                    if (count == 1) { if (sbc) { a = t.B; b = t.C; c = t.A; } else if (sca) { a = t.C; b = t.A; c = t.B; } s1 = true; s2 = false; }
                    else { if (sbc && sca) { a = t.B; b = t.C; c = t.A; } else if (sca && sab) { a = t.C; b = t.A; c = t.B; } s1 = true; s2 = true; }
                    if (s1 && !s2)
                    {
                        int ab = Mid(a, b);
                        next.Add(new MeshTriangle(a, ab, c, mt));
                        next.Add(new MeshTriangle(ab, b, c, mt));
                    }
                    else
                    {
                        // ab and bc split: corner triangle at b, the rest is a quad a-ab-bc-c cut on its shorter diagonal
                        int ab = Mid(a, b), bc = Mid(b, c);
                        next.Add(new MeshTriangle(ab, b, bc, mt));
                        if (Vector3.DistanceSquared(verts[a].Position, verts[bc].Position) <= Vector3.DistanceSquared(verts[ab].Position, verts[c].Position))
                        { next.Add(new MeshTriangle(a, ab, bc, mt)); next.Add(new MeshTriangle(a, bc, c, mt)); }
                        else
                        { next.Add(new MeshTriangle(a, ab, c, mt)); next.Add(new MeshTriangle(ab, bc, c, mt)); }
                    }
                }
                tris = next;
                if (!any) break;
            }
            return Copy(m, verts, tris);
        }

        private static RgbaColor Avg(RgbaColor a, RgbaColor b) =>
            new RgbaColor((byte)((a.R + b.R + 1) / 2), (byte)((a.G + b.G + 1) / 2), (byte)((a.B + b.B + 1) / 2), (byte)((a.A + b.A + 1) / 2));

        private static MeshData Copy(MeshData m, List<MeshVertex> verts, List<MeshTriangle> tris) => new MeshData
        {
            Name = m.Name,
            Vertices = verts,
            Triangles = tris,
            Materials = m.Materials,
            SourceBounds = m.SourceBounds,
            HasNormals = m.HasNormals,
            HasTexCoords = m.HasTexCoords,
            HasVertexColors = m.HasVertexColors,
            HasNightVertexColors = m.HasNightVertexColors,
            OriginalTriangleCount = m.OriginalTriangleCount
        };

        private static MeshData MakeDamagedLegacy(MeshData ok, string part, float intensity, float maxDent, int seed, out float maxMove)
        {
            maxMove = 0f;
            var dam = new MeshData
            {
                Name = ok.Name + "_dam",
                Vertices = new List<MeshVertex>(ok.Vertices),
                Triangles = new List<MeshTriangle>(ok.Triangles),
                Materials = ok.Materials,
                SourceBounds = ok.SourceBounds,
                HasNormals = ok.HasNormals,
                HasTexCoords = ok.HasTexCoords,
                HasVertexColors = ok.HasVertexColors,
                HasNightVertexColors = ok.HasNightVertexColors,
                OriginalTriangleCount = ok.OriginalTriangleCount
            };
            if (intensity <= 0f || ok.Vertices.Count == 0) return dam;

            var bb = BoundingBox3.FromVertices(ok.Vertices);
            var size = bb.Size;
            float scale = Math.Max(size.X, Math.Max(size.Y, size.Z));
            string key = DamageSettings.PartKey(part) ?? "";
            string p = part.ToLowerInvariant();

            // Outward direction of the impact side (dents push against it).
            Vector3 outward = Outward(part);

            // Dent centres on the outer face of the part's box, picked with a fixed seed.
            var rng = new Random(seed * 7919 + StableHash(p));
            int dentCount = 3 + rng.Next(3);
            var centres = new Vector3[dentCount];
            var radii = new float[dentCount];
            var depths = new float[dentCount];
            for (int i = 0; i < dentCount; i++)
            {
                var r = new Vector3((float)rng.NextDouble(), (float)rng.NextDouble(), (float)rng.NextDouble());
                var pt = bb.Min + size * (r * 0.8f + new Vector3(0.1f));
                // put the centre on the outer face
                if (outward.X > 0) pt.X = bb.Max.X; else if (outward.X < 0) pt.X = bb.Min.X;
                if (outward.Y > 0) pt.Y = bb.Max.Y; else if (outward.Y < 0) pt.Y = bb.Min.Y;
                if (outward.Z > 0) pt.Z = bb.Max.Z;
                centres[i] = pt;
                radii[i] = scale * (0.15f + 0.15f * (float)rng.NextDouble());
                depths[i] = maxDent * intensity * (0.5f + 0.5f * (float)rng.NextDouble());
            }

            // Part-wide bend: bumpers droop away from their hinge end, doors open slightly, bonnet buckles up,
            // boot lid sags at its free edge.
            Matrix4x4 bend = Matrix4x4.Identity;
            float deg = (float)(Math.PI / 180.0);
            if (key == "bump_front" || key == "bump_rear")
            {
                // Hinge is at one end (x≈0 locally); the far end drops.
                float farX = Math.Abs(bb.Min.X) > Math.Abs(bb.Max.X) ? bb.Min.X : bb.Max.X;
                bend = Matrix4x4.CreateRotationY(Math.Sign(farX) * 6f * deg * intensity);
            }
            else if (key == "door")
                // Hinge at the front edge (local y≈0), door towards -Y: rotate so the rear edge moves outward.
                bend = Matrix4x4.CreateRotationZ((outward.X < 0 ? -1f : 1f) * 2.5f * deg * intensity);
            else if (key == "boot")
                bend = Matrix4x4.CreateRotationX(-3f * deg * intensity);
            else if (key == "wing")
                bend = Matrix4x4.CreateRotationZ((outward.X < 0 ? -1f : 1f) * 1.5f * deg * intensity);

            Vector3 Displace(Vector3 v)
            {
                var q = Vector3.Transform(v, bend);
                float d = 0f;
                for (int i = 0; i < dentCount; i++)
                {
                    float dist2 = Vector3.DistanceSquared(v, centres[i]);
                    d += depths[i] * (float)Math.Exp(-dist2 / (radii[i] * radii[i]));
                }
                // small crumple noise (position-only, deterministic)
                d += 0.25f * maxDent * intensity * (ValueNoise(v * (6f / Math.Max(scale, 0.1f)), seed) - 0.5f);
                q -= outward * d;
                if (key == "bonnet")
                {
                    // buckle: the middle of the bonnet rises, the front edge lifts slightly
                    float t = size.Y > 1e-4f ? (v.Y - bb.Min.Y) / size.Y : 0f;
                    q.Z += maxDent * 1.4f * intensity * (float)Math.Sin(Math.PI * t) * 0.8f + maxDent * 0.5f * intensity * t * t;
                }
                return q;
            }

            // Move positions; re-orient normals by how much each face turned (keeps hard edges).
            var newPos = new Vector3[ok.Vertices.Count];
            for (int i = 0; i < newPos.Length; i++)
            {
                newPos[i] = Displace(ok.Vertices[i].Position);
                maxMove = Math.Max(maxMove, Vector3.Distance(newPos[i], ok.Vertices[i].Position));
            }
            var oldN = new Vector3[newPos.Length];
            var newN = new Vector3[newPos.Length];
            foreach (var t in ok.Triangles)
            {
                var o = Vector3.Cross(ok.Vertices[t.B].Position - ok.Vertices[t.A].Position, ok.Vertices[t.C].Position - ok.Vertices[t.A].Position);
                var n = Vector3.Cross(newPos[t.B] - newPos[t.A], newPos[t.C] - newPos[t.A]);
                oldN[t.A] += o; oldN[t.B] += o; oldN[t.C] += o;
                newN[t.A] += n; newN[t.B] += n; newN[t.C] += n;
            }
            for (int i = 0; i < newPos.Length; i++)
            {
                var v = ok.Vertices[i];
                v.Position = newPos[i];
                if (oldN[i].LengthSquared() > 1e-20f && newN[i].LengthSquared() > 1e-20f && v.Normal.LengthSquared() > 1e-12f)
                {
                    var delta = Vector3.Normalize(newN[i]) - Vector3.Normalize(oldN[i]);
                    var nn = v.Normal + delta;
                    if (nn.LengthSquared() > 1e-12f) v.Normal = Vector3.Normalize(nn);
                }
                dam.Vertices[i] = v;
            }
            dam.SourceBounds = BoundingBox3.FromVertices(dam.Vertices);
            return dam;
        }

        /// <summary>Outward direction of a damage part's impact side (dents push against it).</summary>
        internal static Vector3 Outward(string part)
        {
            string key = DamageSettings.PartKey(part) ?? "";
            string p = part.ToLowerInvariant();
            if (key == "bonnet") return Vector3.UnitZ;
            if (key == "boot") return -Vector3.UnitY;
            if (key == "bump_front") return Vector3.UnitY;
            if (key == "bump_rear") return -Vector3.UnitY;
            if (key == "door" || key == "wing") return (p.Contains("_lf") || p.Contains("_lr") || p.Contains("_lb")) ? -Vector3.UnitX : Vector3.UnitX;
            return Vector3.UnitZ;
        }

        private static int StableHash(string s)
        {
            unchecked
            {
                int h = 17;
                foreach (char ch in s) h = h * 31 + ch;
                return h & 0x7FFFFFFF;
            }
        }

        // 3D value noise in 0..1, a function of position only.
        private static float ValueNoise(Vector3 p, int seed)
        {
            int x0 = (int)Math.Floor(p.X), y0 = (int)Math.Floor(p.Y), z0 = (int)Math.Floor(p.Z);
            float fx = p.X - x0, fy = p.Y - y0, fz = p.Z - z0;
            float sx = fx * fx * (3 - 2 * fx), sy = fy * fy * (3 - 2 * fy), sz = fz * fz * (3 - 2 * fz);
            float L(int x, int y, int z) => Hash01(x, y, z, seed);
            float x00 = Lerp(L(x0, y0, z0), L(x0 + 1, y0, z0), sx);
            float x10 = Lerp(L(x0, y0 + 1, z0), L(x0 + 1, y0 + 1, z0), sx);
            float x01 = Lerp(L(x0, y0, z0 + 1), L(x0 + 1, y0, z0 + 1), sx);
            float x11 = Lerp(L(x0, y0 + 1, z0 + 1), L(x0 + 1, y0 + 1, z0 + 1), sx);
            return Lerp(Lerp(x00, x10, sy), Lerp(x01, x11, sy), sz);
        }

        private static float Lerp(float a, float b, float t) => a + (b - a) * t;

        private static float Hash01(int x, int y, int z, int seed)
        {
            unchecked
            {
                uint h = (uint)(x * 374761393 + y * 668265263 + z * 2147483647 + seed * 144269504);
                h = (h ^ (h >> 13)) * 1274126177u;
                h ^= h >> 16;
                return (h & 0xFFFFFF) / (float)0xFFFFFF;
            }
        }
    }
}
