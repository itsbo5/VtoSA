using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using GTA5toMTA.Core.Mesh;

namespace GTA5toMTA.Core.Vehicles
{
    /// <summary>What a triangle is, for simplification. Hidden parts go first, visible detail last.</summary>
    public enum SimplifyCategory
    {
        /// <summary>Not visible from outside or through the glass (inner skins, sealed internals, backs of layers).</summary>
        Hidden,
        /// <summary>Faces down below the wheel centres (floor pan, exhaust, suspension).</summary>
        Underside,
        /// <summary>Under the bonnet (engine and bay), not the bonnet itself.</summary>
        EngineBay,
        /// <summary>Visible trim that is not paint, glass, interior or detail.</summary>
        Other,
        /// <summary>Visible cabin (seats, door cards, dash body).</summary>
        Interior,
        Glass,
        /// <summary>Visible paint and chrome panels.</summary>
        Body,
        /// <summary>The wheel mesh (drawn on every wheel).</summary>
        Wheel,
        /// <summary>Lights, decals, plates, dash/gauges, steering wheel, badges.</summary>
        Detail
    }

    public sealed class SimplifyCategorySettings
    {
        /// <summary>Cost multiplier: below 1 is simplified first, above 1 last.</summary>
        public float Importance { get; set; } = 1f;
        /// <summary>Hard limit of the distance between the source surface and the simplified one, in millimetres, at error scale 1.</summary>
        public float MaxErrorMm { get; set; } = 2f;
        /// <summary>The same limit as a fraction of the size (bounding-box diagonal) of the piece it belongs to; the smaller limit wins.</summary>
        public float RelativeError { get; set; } = 0.004f;
    }

    /// <summary>Profile "Simplify" section (Part 12).</summary>
    public sealed class SimplifySettings
    {
        public Dictionary<SimplifyCategory, SimplifyCategorySettings> Categories { get; set; } = new Dictionary<SimplifyCategory, SimplifyCategorySettings>
        {
            [SimplifyCategory.Hidden] = new SimplifyCategorySettings { Importance = 0.1f, MaxErrorMm = 15f, RelativeError = 0.02f },
            [SimplifyCategory.Underside] = new SimplifyCategorySettings { Importance = 0.3f, MaxErrorMm = 6f, RelativeError = 0.01f },
            [SimplifyCategory.EngineBay] = new SimplifyCategorySettings { Importance = 0.3f, MaxErrorMm = 6f, RelativeError = 0.01f },
            [SimplifyCategory.Other] = new SimplifyCategorySettings { Importance = 1f, MaxErrorMm = 2f, RelativeError = 0.004f },
            [SimplifyCategory.Interior] = new SimplifyCategorySettings { Importance = 1.5f, MaxErrorMm = 1.5f, RelativeError = 0.004f },
            [SimplifyCategory.Glass] = new SimplifyCategorySettings { Importance = 2f, MaxErrorMm = 1.5f, RelativeError = 0.003f },
            [SimplifyCategory.Body] = new SimplifyCategorySettings { Importance = 2.5f, MaxErrorMm = 1.5f, RelativeError = 0.003f },
            [SimplifyCategory.Wheel] = new SimplifyCategorySettings { Importance = 2f, MaxErrorMm = 1f, RelativeError = 0.003f },
            [SimplifyCategory.Detail] = new SimplifyCategorySettings { Importance = 4f, MaxErrorMm = 0.5f, RelativeError = 0.002f }
        };
        /// <summary>When a budget cannot be met at scale 1, every limit is multiplied by 1.6 and the run repeated, up to this scale.</summary>
        public float MaxErrorScale { get; set; } = 4f;
        /// <summary>Smallest limit of any piece (millimetres): tiny bolts are not simplified further than this.</summary>
        public float MinErrorMm { get; set; } = 0.05f;
        public float MaxNormalDeviationDeg { get; set; } = 25f;
        public float MaxUvStretch { get; set; } = 2f;
        /// <summary>Voxel size (metres) of the visibility test that finds hidden triangles.</summary>
        public float VoxelSize { get; set; } = 0.02f;
        /// <summary>Material or texture names containing one of these are Detail (steering wheel, gauges, badges).</summary>
        public string[] DetailNames { get; set; } = { "steer", "gauge", "dial", "needle", "speedo", "badge", "logo", "emblem", "script_rt" };
        /// <summary>The _dam copies may add at most this share to the rest of the vehicle's triangles.</summary>
        public float DamageShare { get; set; } = 0.3f;
        /// <summary>Refuse every collapse that leaves a needle triangle (the fidelity gate's spike rule). Off only for diagnostics.</summary>
        public bool RefuseNewSpikes { get; set; } = true;

        public SimplifyCategorySettings Get(SimplifyCategory c) =>
            Categories != null && Categories.TryGetValue(c, out var s) && s != null ? s : new SimplifyCategorySettings();
    }

    /// <summary>One part of the vehicle as the simplifier sees it.</summary>
    internal sealed class SimplifyPart
    {
        public string Key;
        public MeshData Mesh;
        /// <summary>DFF triangles one mesh triangle becomes (wheel copies), not counting the _dam copy.</summary>
        public int Copies;
        /// <summary>Part origin in vehicle space (the mesh is local to its dummy).</summary>
        public Vector3 Origin;
    }

    /// <summary>
    /// Part 12 vehicle simplification: one quality-preserving QEM run over all parts (half-edge collapses, feature lines
    /// kept, no new spikes, limited normal turn and UV stretch), with a hard error limit and an importance per triangle
    /// from its <see cref="SimplifyCategory"/>. When the budget cannot be met within the limits, the limits are raised in
    /// steps up to <see cref="SimplifySettings.MaxErrorScale"/>; past that the result stays above budget (and says so).
    /// </summary>
    internal static class VehicleSimplifier
    {
        internal static VehicleDecimationInfo Run(List<SimplifyPart> parts, int target, VehicleProfile profile, List<string> logs, List<string> warnings) =>
            Run(parts, target, profile, logs, warnings, out _);

        internal static VehicleDecimationInfo Run(List<SimplifyPart> parts, int target, VehicleProfile profile, List<string> logs, List<string> warnings,
            out SimplifyReference reference)
        {
            reference = null;
            var settings = profile.Simplify ?? new SimplifySettings();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            int before = parts.Sum(p => p.Mesh.Triangles.Count * p.Copies);
            var info = new VehicleDecimationInfo { Budget = target, TrianglesBefore = before, TrianglesAfter = before, ReachedBudget = before <= target };

            // merged mesh (one material per part material), categories and limits per triangle
            var merged = new MeshData { Name = "vehicle", HasNormals = true, HasTexCoords = true };
            var matPart = new List<int>();
            var matRole = new List<RoleSettings>();
            var triPart = new List<int>();
            for (int p = 0; p < parts.Count; p++)
            {
                var m = parts[p].Mesh;
                int vOff = merged.Vertices.Count, mOff = merged.Materials.Count;
                merged.Vertices.AddRange(m.Vertices);
                foreach (var t in m.Triangles)
                {
                    merged.Triangles.Add(new MeshTriangle(t.A + vOff, t.B + vOff, t.C + vOff, t.MaterialIndex + mOff));
                    triPart.Add(p);
                }
                foreach (var mat in m.Materials)
                {
                    merged.Materials.Add(mat);
                    matPart.Add(p);
                    matRole.Add(Enum.TryParse<VehicleMaterialRole>(mat.Role, true, out var role) ? profile.GetRole(role) : profile.GetRole(VehicleMaterialRole.Default));
                }
            }
            var cats = Classify(parts, merged, triPart, settings, out string classifyNote);
            logs.Add("Simplify categories: " + classifyNote);

            // piece size: bounding-box diagonal of each (part, material)
            var pieceMin = new Vector3[merged.Materials.Count];
            var pieceMax = new Vector3[merged.Materials.Count];
            for (int i = 0; i < pieceMin.Length; i++) { pieceMin[i] = new Vector3(float.MaxValue); pieceMax[i] = new Vector3(float.MinValue); }
            foreach (var t in merged.Triangles)
                foreach (int v in new[] { t.A, t.B, t.C })
                {
                    pieceMin[t.MaterialIndex] = Vector3.Min(pieceMin[t.MaterialIndex], merged.Vertices[v].Position);
                    pieceMax[t.MaterialIndex] = Vector3.Max(pieceMax[t.MaterialIndex], merged.Vertices[v].Position);
                }
            var pieceDiag = new float[pieceMin.Length];
            for (int i = 0; i < pieceDiag.Length; i++) pieceDiag[i] = pieceMax[i].X >= pieceMin[i].X ? Vector3.Distance(pieceMin[i], pieceMax[i]) : 0f;

            foreach (var kv in Count(merged, cats, triPart, parts)) info.Categories[kv.Key] = new[] { kv.Value, 0 };
            if (before <= target)
            {
                foreach (var p in parts) info.Parts[p.Key] = new[] { p.Mesh.Triangles.Count, p.Mesh.Triangles.Count };
                foreach (var k in info.Categories.Keys.ToList()) info.Categories[k][1] = info.Categories[k][0];
                return info;
            }

            double LimitMm(int tri, float scale)
            {
                var c = settings.Get(cats[tri]);
                int mi = merged.Triangles[tri].MaterialIndex;
                double rel = c.RelativeError * scale * pieceDiag[mi] * 1000.0;
                return Math.Max(settings.MinErrorMm, Math.Min(c.MaxErrorMm * scale, rel));
            }

            MeshData dec = null; DecimationStats stats = null; float usedScale = 1f;
            double normalDev = target > 0 && target <= 80000
                ? Math.Max(settings.MaxNormalDeviationDeg, 30.0)
                : settings.MaxNormalDeviationDeg;
            float maxErrScale = target > 0 && target <= 80000
                ? Math.Max(settings.MaxErrorScale, 6f)
                : settings.MaxErrorScale;
            float startScale = (target > 0 && before > target * 3.5) ? 1.4f : 1f;

            for (float scale = startScale; ; scale = Math.Min(maxErrScale, scale * 1.6f))
            {
                float s = scale;
                var options = new DecimationOptions
                {
                    TargetTriangles = target,
                    MaterialGroup = mi => matPart[mi],
                    TriangleWeight = mi => parts[matPart[mi]].Copies,
                    IsMaterialLocked = mi => matRole[mi]?.LockGeometry == true,
                    MaterialImportance = mi => Math.Max(0.01, matRole[mi]?.DecimationImportance ?? 1f),
                    MaterialMinKeep = matRole.Any(r => (r?.DecimationMinKeep ?? 0f) > 0f) ? mi => matRole[mi]?.DecimationMinKeep ?? 0f : (Func<int, double>)null,
                    HalfEdgeCollapse = true,
                    PreserveFeatures = true,
                    CreaseAngleDeg = 28.0,
                    OptimizeSmoothInteriorPositions = true,
                    TriangleImportance = ti => settings.Get(cats[ti]).Importance,
                    TriangleMaxError = ti => LimitMm(ti, s) / 1000.0,
                    MaxNormalDeviationDeg = normalDev,
                    SpikeAspect = settings.RefuseNewSpikes ? VehicleFidelity.SpikeAspect : 0f,
                    SpikeMinEdge = VehicleFidelity.SpikeMinEdge,
                    MaxUvStretch = settings.MaxUvStretch,
                    FlipNeedles = true,
                    MinNormalDot = Math.Cos(normalDev * Math.PI / 180.0)
                };
                dec = QemDecimator.Decimate(merged, options, out stats);
                usedScale = scale;
                logs.Add($"Simplify at error scale {scale:0.##}: {stats.WeightedAfter:0} DFF triangles (target {target}); refused collapses: error {stats.RefusedError}, spike {stats.RefusedSpike}, " +
                         $"normal {stats.RefusedNormal}, UV {stats.RefusedUv}, feature line {stats.RefusedFeature}; {stats.Flips} needle flips; largest error {stats.MaxError * 1000:0.##} mm");
                if (stats.ReachedTarget || scale >= maxErrScale) break;
            }

            // reference for the simplified fidelity gate: the meshes before simplification, in vehicle space, with the
            // limit each triangle had at the scale that was used
            {
                int nt = merged.Triangles.Count;
                reference = new SimplifyReference { A = new Vector3[nt], B = new Vector3[nt], C = new Vector3[nt], Part = new int[nt], LimitMm = new float[nt], Category = cats, ErrorScale = usedScale };
                foreach (var p in parts) reference.Parts.Add(p.Key);
                var origin = new Vector3[merged.Vertices.Count];
                int off = 0;
                foreach (var p in parts) { for (int i = 0; i < p.Mesh.Vertices.Count; i++) origin[off + i] = p.Origin; off += p.Mesh.Vertices.Count; }
                for (int i = 0; i < nt; i++)
                {
                    var t = merged.Triangles[i];
                    reference.A[i] = merged.Vertices[t.A].Position + origin[t.A];
                    reference.B[i] = merged.Vertices[t.B].Position + origin[t.B];
                    reference.C[i] = merged.Vertices[t.C].Position + origin[t.C];
                    reference.Part[i] = triPart[i];
                    reference.LimitMm[i] = (float)LimitMm(i, usedScale);
                }
            }

            // split back per part, counts per category
            var trisByPart = new List<(MeshTriangle T, int Src)>[parts.Count];
            for (int p = 0; p < parts.Count; p++) trisByPart[p] = new List<(MeshTriangle, int)>();
            var matStart = new int[parts.Count + 1];
            for (int mi = 0; mi < matPart.Count; mi++) matStart[matPart[mi] + 1]++;
            for (int p = 0; p < parts.Count; p++) matStart[p + 1] += matStart[p];
            foreach (var t in dec.Triangles) trisByPart[matPart[t.MaterialIndex]].Add((t, -1));

            // categories of output triangles: from the nearest source triangle's category is overkill; the surviving
            // triangle keeps the category of the source triangle at the same corners when there is one, else of its part
            var afterCats = CountOutputCategories(merged, dec, cats, matPart, parts);
            foreach (var kv in afterCats)
            {
                if (!info.Categories.TryGetValue(kv.Key, out var c)) info.Categories[kv.Key] = c = new int[2];
                c[1] = kv.Value;
            }

            for (int p = 0; p < parts.Count; p++)
            {
                var src = parts[p].Mesh;
                var remap = new Dictionary<int, int>();
                var outMesh = new MeshData
                {
                    Name = src.Name, Materials = src.Materials, SourceBounds = src.SourceBounds,
                    HasVertexColors = src.HasVertexColors, HasNightVertexColors = src.HasNightVertexColors,
                    HasNormals = src.HasNormals, HasTexCoords = src.HasTexCoords, WindingFlipped = src.WindingFlipped,
                    WasDecimated = true, OriginalTriangleCount = src.Triangles.Count, AppliedPivotOffset = src.AppliedPivotOffset
                };
                int Map(int v)
                {
                    if (!remap.TryGetValue(v, out int n)) { n = outMesh.Vertices.Count; remap[v] = n; outMesh.Vertices.Add(dec.Vertices[v]); }
                    return n;
                }
                foreach (var (t, _) in trisByPart[p])
                    outMesh.Triangles.Add(new MeshTriangle(Map(t.A), Map(t.B), Map(t.C), t.MaterialIndex - matStart[p]));
                info.Parts[parts[p].Key] = new[] { src.Triangles.Count, outMesh.Triangles.Count };
                parts[p].Mesh = outMesh;
            }

            sw.Stop();
            info.LockedVertices = stats.LockedVertices;
            info.TrianglesAfter = parts.Sum(p => p.Mesh.Triangles.Count * p.Copies);
            info.ReachedBudget = info.TrianglesAfter <= target;
            info.ErrorScale = usedScale;
            foreach (SimplifyCategory sc in Enum.GetValues(typeof(SimplifyCategory)))
                info.CategoryLimitMm[sc] = Math.Round(Math.Max(settings.MinErrorMm, settings.Get(sc).MaxErrorMm * usedScale), 2);
            info.MaxErrorMm = Math.Round(stats.MaxError * 1000, 3);
            info.Seconds = Math.Round(sw.Elapsed.TotalSeconds, 2);
            logs.Add($"Simplified vehicle {before} -> {info.TrianglesAfter} DFF triangles without _dam copies (target {target}, error scale {usedScale:0.##}, largest error {info.MaxErrorMm} mm, {info.Seconds}s).");
            if (!info.ReachedBudget)
                warnings.Add($"Simplification stopped at {info.TrianglesAfter} triangles, above the target of {target}: going further would exceed the error limits " +
                             $"(scale {settings.MaxErrorScale}, e.g. body {settings.Get(SimplifyCategory.Body).MaxErrorMm * settings.MaxErrorScale:0.#} mm) or make spikes. " +
                             "Raise Simplify.MaxErrorScale in the vehicle profile to allow a coarser result.");
            return info;
        }

        private static Dictionary<SimplifyCategory, int> Count(MeshData merged, SimplifyCategory[] cats, List<int> triPart, List<SimplifyPart> parts)
        {
            var d = new Dictionary<SimplifyCategory, int>();
            for (int i = 0; i < cats.Length; i++) d[cats[i]] = (d.TryGetValue(cats[i], out int n) ? n : 0) + parts[triPart[i]].Copies;
            return d;
        }

        /// <summary>Output categories: each output triangle takes the category of the source triangle that owns its first corner's record.</summary>
        private static Dictionary<SimplifyCategory, int> CountOutputCategories(MeshData merged, MeshData dec, SimplifyCategory[] cats, List<int> matPart, List<SimplifyPart> parts)
        {
            // map each source vertex record (by position+material) to a category via the triangles that use it
            var catByPos = new Dictionary<(Vector3, int), SimplifyCategory>();
            for (int i = 0; i < merged.Triangles.Count; i++)
            {
                var t = merged.Triangles[i];
                foreach (int v in new[] { t.A, t.B, t.C })
                {
                    var k = (merged.Vertices[v].Position, t.MaterialIndex);
                    if (!catByPos.TryGetValue(k, out var c) || cats[i] > c) catByPos[k] = cats[i];
                }
            }
            var d = new Dictionary<SimplifyCategory, int>();
            foreach (var t in dec.Triangles)
            {
                var cat = SimplifyCategory.Other;
                foreach (int v in new[] { t.A, t.B, t.C })
                    if (catByPos.TryGetValue((dec.Vertices[v].Position, t.MaterialIndex), out var c)) { cat = c; break; }
                d[cat] = (d.TryGetValue(cat, out int n) ? n : 0) + parts[matPart[t.MaterialIndex]].Copies;
            }
            return d;
        }

        // ------------------------------------------------------------------ categories

        internal static SimplifyCategory[] Classify(List<SimplifyPart> parts, MeshData merged, List<int> triPart, SimplifySettings settings, out string note)
        {
            int n = merged.Triangles.Count;
            var cats = new SimplifyCategory[n];
            var world = new Vector3[merged.Vertices.Count];
            {
                int off = 0;
                foreach (var p in parts)
                {
                    for (int i = 0; i < p.Mesh.Vertices.Count; i++) world[off + i] = p.Mesh.Vertices[i].Position + p.Origin;
                    off += p.Mesh.Vertices.Count;
                }
            }
            // solid = blocks the view: everything except glass and other see-through materials
            var solid = new bool[n];
            for (int i = 0; i < n; i++)
            {
                var mat = merged.Materials[merged.Triangles[i].MaterialIndex];
                solid[i] = !mat.HasAlpha && mat.Role != nameof(VehicleMaterialRole.Glass);
            }
            var exposed = Exposure(merged, world, solid, settings.VoxelSize, out string voxNote);

            float wheelZ;
            var wheel = parts.FirstOrDefault(p => p.Key == "wheel");
            var min = new Vector3(float.MaxValue); var max = new Vector3(float.MinValue);
            foreach (var w in world) { min = Vector3.Min(min, w); max = Vector3.Max(max, w); }
            wheelZ = wheel != null ? wheel.Origin.Z : min.Z + 0.25f * (max.Z - min.Z);
            var bonnet = parts.FirstOrDefault(p => p.Key == "bonnet_ok");
            Vector3 bMin = default, bMax = default;
            if (bonnet != null)
            {
                bMin = new Vector3(float.MaxValue); bMax = new Vector3(float.MinValue);
                foreach (var v in bonnet.Mesh.Vertices) { bMin = Vector3.Min(bMin, v.Position + bonnet.Origin); bMax = Vector3.Max(bMax, v.Position + bonnet.Origin); }
            }
            var words = settings.DetailNames ?? Array.Empty<string>();
            bool IsDetailName(MeshMaterial m)
            {
                string s = ((m.Name ?? "") + " " + (m.DiffuseTextureName ?? "")).ToLowerInvariant();
                foreach (var w in words) if (!string.IsNullOrEmpty(w) && s.Contains(w.ToLowerInvariant())) return true;
                return false;
            }

            for (int i = 0; i < n; i++)
            {
                var t = merged.Triangles[i];
                var mat = merged.Materials[t.MaterialIndex];
                string role = mat.Role ?? "";
                var part = parts[triPart[i]];
                var a = world[t.A]; var b = world[t.B]; var c = world[t.C];
                var cen = (a + b + c) / 3f;
                var nrm = Vector3.Cross(b - a, c - a);
                if (nrm.LengthSquared() > 1e-30f) nrm = Vector3.Normalize(nrm);
                SimplifyCategory cat;
                if (role == nameof(VehicleMaterialRole.Glass)) cat = SimplifyCategory.Glass;
                else if (part.Key == "wheel" || role == nameof(VehicleMaterialRole.Tire)) cat = SimplifyCategory.Wheel;
                else if (role == nameof(VehicleMaterialRole.Lights) || role == nameof(VehicleMaterialRole.Decal) || role == nameof(VehicleMaterialRole.Plate) ||
                         role == nameof(VehicleMaterialRole.Dash) || IsDetailName(mat)) cat = SimplifyCategory.Detail;
                else if (!exposed[i]) cat = SimplifyCategory.Hidden;
                else if (cen.Z < wheelZ && nrm.Z < -0.3f) cat = SimplifyCategory.Underside;
                else if (bonnet != null && part.Key != "bonnet_ok" && !role.StartsWith("Paint", StringComparison.Ordinal) &&
                         cen.X > bMin.X && cen.X < bMax.X && cen.Y > bMin.Y && cen.Y < bMax.Y && cen.Z < bMin.Z - 0.03f && cen.Z > wheelZ - 0.15f)
                    cat = SimplifyCategory.EngineBay;
                else if (role == nameof(VehicleMaterialRole.Interior)) cat = SimplifyCategory.Interior;
                else if (role.StartsWith("Paint", StringComparison.Ordinal) || role == nameof(VehicleMaterialRole.Chrome)) cat = SimplifyCategory.Body;
                else cat = SimplifyCategory.Other;
                cats[i] = cat;
            }
            note = voxNote + "; " + string.Join(", ", Enum.GetValues(typeof(SimplifyCategory)).Cast<SimplifyCategory>()
                .Select(c => $"{c} {cats.Count(x => x == c)}"));
            return cats;
        }

        /// <summary>
        /// Visibility by flood fill: the vehicle is voxelized (see-through materials left out), the air reachable from
        /// outside is marked, and a triangle is exposed when a point a little in front of it lies in that air.
        /// </summary>
        internal static bool[] Exposure(MeshData merged, Vector3[] world, bool[] solid, float voxel, out string note)
        {
            int n = merged.Triangles.Count;
            var exposed = new bool[n];
            var min = new Vector3(float.MaxValue); var max = new Vector3(float.MinValue);
            foreach (var w in world) { min = Vector3.Min(min, w); max = Vector3.Max(max, w); }
            var size = max - min;
            voxel = Math.Max(voxel, Math.Max(size.X, Math.Max(size.Y, size.Z)) / 400f);
            min -= new Vector3(3 * voxel); max += new Vector3(3 * voxel);
            int nx = (int)Math.Ceiling((max.X - min.X) / voxel) + 1, ny = (int)Math.Ceiling((max.Y - min.Y) / voxel) + 1, nz = (int)Math.Ceiling((max.Z - min.Z) / voxel) + 1;
            var grid = new byte[nx * ny * nz];  // 1 solid, 2 outside air
            int Idx(int x, int y, int z) => (z * ny + y) * nx + x;
            bool Cell(Vector3 p, out int x, out int y, out int z)
            {
                x = (int)((p.X - min.X) / voxel); y = (int)((p.Y - min.Y) / voxel); z = (int)((p.Z - min.Z) / voxel);
                return x >= 0 && y >= 0 && z >= 0 && x < nx && y < ny && z < nz;
            }
            for (int i = 0; i < n; i++)
            {
                if (!solid[i]) continue;
                var t = merged.Triangles[i];
                Vector3 a = world[t.A], b = world[t.B], c = world[t.C];
                float longest = Math.Max(Vector3.Distance(a, b), Math.Max(Vector3.Distance(b, c), Vector3.Distance(c, a)));
                int steps = Math.Max(1, (int)Math.Ceiling(longest / (voxel * 0.5f)));
                for (int u = 0; u <= steps; u++)
                    for (int v = 0; v <= steps - u; v++)
                    {
                        float fu = (float)u / steps, fv = (float)v / steps;
                        var p = a + (b - a) * fu + (c - a) * fv;
                        if (Cell(p, out int x, out int y, out int z)) grid[Idx(x, y, z)] = 1;
                    }
            }
            // flood the outside air from a corner (the border is padded, so it is air)
            var queue = new Queue<int>();
            grid[0] = 2; queue.Enqueue(0);
            while (queue.Count > 0)
            {
                int id = queue.Dequeue();
                int x = id % nx, y = (id / nx) % ny, z = id / (nx * ny);
                void Try(int xx, int yy, int zz)
                {
                    if (xx < 0 || yy < 0 || zz < 0 || xx >= nx || yy >= ny || zz >= nz) return;
                    int j = Idx(xx, yy, zz);
                    if (grid[j] != 0) return;
                    grid[j] = 2; queue.Enqueue(j);
                }
                Try(x - 1, y, z); Try(x + 1, y, z); Try(x, y - 1, z); Try(x, y + 1, z); Try(x, y, z - 1); Try(x, y, z + 1);
            }
            int exposedCount = 0;
            for (int i = 0; i < n; i++)
            {
                var t = merged.Triangles[i];
                Vector3 a = world[t.A], b = world[t.B], c = world[t.C];
                var nrm = Vector3.Cross(b - a, c - a);
                if (nrm.LengthSquared() < 1e-30f) { exposed[i] = true; exposedCount++; continue; }
                nrm = Vector3.Normalize(nrm);
                var cen = (a + b + c) / 3f;
                bool hit = false;
                foreach (var s in new[] { cen, cen + (a - cen) * 0.6f, cen + (b - cen) * 0.6f, cen + (c - cen) * 0.6f })
                {
                    foreach (float k in new[] { 1.5f, 3f, 5f })
                        if (Cell(s + nrm * (k * voxel), out int x, out int y, out int z) && grid[Idx(x, y, z)] == 2) { hit = true; break; }
                    if (hit) break;
                }
                exposed[i] = hit;
                if (hit) exposedCount++;
            }
            note = $"visibility voxels {voxel * 100:0.#} cm ({nx}x{ny}x{nz}), {n - exposedCount} of {n} triangles hidden";
            return exposed;
        }
    }
}
