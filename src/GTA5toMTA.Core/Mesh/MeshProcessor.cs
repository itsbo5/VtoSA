using System;
using System.Collections.Generic;
using System.Numerics;
using GTA5toMTA.Core.Config;

namespace GTA5toMTA.Core.Mesh
{
    public static class MeshProcessor
    {
        public static MeshData Process(MeshData source, ConversionConfig config, out List<string> warnings)
            => Process(source, config, out warnings, null, null);

        /// <param name="lights">Lights in the mesh's coordinate space, baked into night colours (may be null).</param>
        /// <param name="logs">Receives the light-bake summary line (may be null).</param>
        /// <param name="extraOccluders">Triangles of nearby geometry not in this mesh (same space as lights), which block sky, sun and lights in the bake.</param>
        public static MeshData Process(MeshData source, ConversionConfig config, out List<string> warnings,
            IReadOnlyList<Lighting.SceneLight> lights, List<string> logs, IReadOnlyList<(Vector3, Vector3, Vector3)> extraOccluders = null)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            if (config == null) throw new ArgumentNullException(nameof(config));

            warnings = new List<string>();

            // 1. Apply scale factor (both GTA V and GTA SA use Z-up right-handed coordinates)
            if (Math.Abs(config.ScaleFactor - 1.0f) > 1e-6f)
            {
                float s = config.ScaleFactor;
                for (int i = 0; i < source.Vertices.Count; i++)
                {
                    var v = source.Vertices[i];
                    v.Position *= s;
                    source.Vertices[i] = v;
                }
                if (source.SourceBounds != null)
                {
                    source.SourceBounds = new BoundingBox3
                    {
                        Min = source.SourceBounds.Min * s,
                        Max = source.SourceBounds.Max * s
                    };
                }
            }

            // 2. Apply optional pivot centering (Center or BottomCenter)
            if (config.PivotMode != PivotMode.Keep && source.Vertices.Count > 0)
            {
                var bb = BoundingBox3.FromVertices(source.Vertices);
                var offset = config.PivotMode == PivotMode.Center
                    ? -bb.Center
                    : new Vector3(-bb.Center.X, -bb.Center.Y, -bb.Min.Z);

                if (offset.LengthSquared() > 1e-8f)
                {
                    for (int i = 0; i < source.Vertices.Count; i++)
                    {
                        var v = source.Vertices[i];
                        v.Position += offset;
                        source.Vertices[i] = v;
                    }
                    source.AppliedPivotOffset = offset;
                    if (source.SourceBounds != null)
                    {
                        source.SourceBounds = new BoundingBox3
                        {
                            Min = source.SourceBounds.Min + offset,
                            Max = source.SourceBounds.Max + offset
                        };
                    }
                    warnings.Add($"Applied pivot offset ({offset.X:F2}, {offset.Y:F2}, {offset.Z:F2}) for PivotMode={config.PivotMode}.");
                }
            }

            // 3. Remove degenerate triangles: repeated corner or EXACTLY zero area (they draw nothing). Small real triangles
            //    stay: an absolute area threshold (0.5 mm^2 before Part 10) deleted 13% of a detailed car's triangles.
            int removedDegenerate = RemoveDegenerateTriangles(source, out int removedNonFinite);
            if (removedDegenerate > 0)
            {
                warnings.Add($"Removed {removedDegenerate} zero-area triangle(s) (repeated corner or all corners on one line; they draw nothing).");
            }
            if (removedNonFinite > 0)
                warnings.Add($"Removed {removedNonFinite} triangle(s) with a NaN/infinite vertex position (broken source data).");

            // 4. Verify winding & outward normals (ensures valid normals before Day/Night lighting)
            if (config.VerifyNormals && source.Triangles.Count > 0)
            {
                EnsureOutwardNormals(source, config.AutoFlipInvertedNormals, warnings);
            }

            // 5. Day & Night vertex lighting (RpGeometryPrelit + ExtraVertColourPLG 0x0253F2F9)
            if (config.EnableDayNightLighting && source.Vertices.Count > 0 && source.Triangles.Count > 0)
            {
                var bakeLights = TransformLightsLikeMesh(lights, config.ScaleFactor, source.AppliedPivotOffset);
                if (bakeLights.Count > 0 && config.BakeTessellateMaxEdge > 0f && config.BakeTessellateMaxExtraTriangles > 0)
                {
                    int added = Lighting.LightingTessellator.Tessellate(source, bakeLights, config.BakeTessellateMaxEdge, config.BakeTessellateMaxExtraTriangles);
                    if (added > 0)
                        logs?.Add($"Light tessellation: +{added} triangles (edges over {config.BakeTessellateMaxEdge:0.##} m within light range) so light pools show in vertex colours.");
                }
                List<(Vector3, Vector3, Vector3)> occ = null;
                if (extraOccluders != null && extraOccluders.Count > 0)
                {
                    var m = Matrix4x4.CreateScale(config.ScaleFactor) * Matrix4x4.CreateTranslation(source.AppliedPivotOffset);
                    occ = new List<(Vector3, Vector3, Vector3)>(extraOccluders.Count);
                    foreach (var (a, b, c) in extraOccluders)
                        occ.Add((Vector3.Transform(a, m), Vector3.Transform(b, m), Vector3.Transform(c, m)));
                }
                var bakeStats = Lighting.VertexLightBaker.Bake(source, bakeLights, config.ToLightBakeSettings(), occ);
                logs?.Add(bakeStats.ToString());
            }

            // 6. Optimize & weld vertices / deduplicate materials
            if (config.OptimizeDff && source.Materials.Count > 1 && source.Triangles.Count > 0)
            {
                int savedMats = DeduplicateMaterials(source);
                if (savedMats > 0)
                    warnings.Add($"Optimized DFF materials: merged {savedMats} duplicate material(s).");
            }

            if ((config.WeldVertices || config.OptimizeDff) && source.Vertices.Count > 0 && source.Triangles.Count > 0)
            {
                int beforeVerts = source.Vertices.Count;
                int beforeTris = source.Triangles.Count;
                WeldIdenticalVertices(source, config.OptimizeDff);
                CompactUnusedVertices(source);
                int saved = beforeVerts - source.Vertices.Count;
                if (saved > 0 && source.Vertices.Count > 0)
                {
                    logs?.Add($"Welded {saved} duplicate vertices ({beforeVerts} -> {source.Vertices.Count}; positions exact{(config.OptimizeDff ? ", normals/UVs merged within OptimizeDff tolerance" : ", all attributes exact")}).");
                }
                if (source.Triangles.Count != beforeTris)
                    warnings.Add($"Welding removed {beforeTris - source.Triangles.Count} triangle(s) that collapsed.");
            }

            // 7. Optional poly budget decimation
            if (config.PolyBudget > 0 && source.Triangles.Count > config.PolyBudget)
            {
                int before = source.Triangles.Count;
                var pivot = source.AppliedPivotOffset;
                source = QemDecimator.Decimate(source, config.PolyBudget);
                source.AppliedPivotOffset = pivot;
                warnings.Add($"Mesh decimated from {before} to {source.Triangles.Count} triangles (budget={config.PolyBudget}).");
            }

            return source;
        }

        /// <summary>Applies the same scale and pivot offset that <see cref="Process"/> applies to vertices.</summary>
        public static List<Lighting.SceneLight> TransformLightsLikeMesh(IReadOnlyList<Lighting.SceneLight> lights, float scale, Vector3 pivotOffset)
        {
            var result = new List<Lighting.SceneLight>();
            if (lights == null) return result;
            var m = Matrix4x4.CreateScale(scale) * Matrix4x4.CreateTranslation(pivotOffset);
            foreach (var l in lights)
                if (l != null) result.Add(l.Transformed(m, Quaternion.Identity, scale));
            return result;
        }

        private static byte ClampByte(float val) =>
            (byte)Math.Max(0, Math.Min(255, (int)Math.Round(val)));

        private static int DeduplicateMaterials(MeshData mesh)
        {
            var keyToNewIdx = new Dictionary<string, int>(StringComparer.Ordinal);
            var oldToNew = new int[mesh.Materials.Count];
            var uniqueMats = new List<MeshMaterial>(mesh.Materials.Count);

            for (int i = 0; i < mesh.Materials.Count; i++)
            {
                var m = mesh.Materials[i];
                var fx = m.Effects;
                string fxKey = fx == null ? "" :
                    $"{fx.Ambient}|{fx.Specular}|{fx.Diffuse}|{fx.ReflectionIntensity}|{fx.SpecularLevel}|{fx.SpecularTexture}|{fx.EnvMapCoefficient}|{fx.EnvMapTexture}";
                string key = $"{m.DiffuseTextureName ?? ""}|{m.DiffuseColor.R},{m.DiffuseColor.G},{m.DiffuseColor.B},{m.DiffuseColor.A}|{m.HasAlpha}|{m.IsTwoSided}|{m.Role}|{m.Decal}|{m.DecalMask}|{fxKey}";
                if (!keyToNewIdx.TryGetValue(key, out int newIdx))
                {
                    newIdx = uniqueMats.Count;
                    uniqueMats.Add(m);
                    keyToNewIdx[key] = newIdx;
                }
                oldToNew[i] = newIdx;
            }

            int removed = mesh.Materials.Count - uniqueMats.Count;
            if (removed <= 0) return 0;

            for (int i = 0; i < mesh.Triangles.Count; i++)
            {
                var t = mesh.Triangles[i];
                int mi = (t.MaterialIndex >= 0 && t.MaterialIndex < oldToNew.Length) ? oldToNew[t.MaterialIndex] : 0;
                mesh.Triangles[i] = new MeshTriangle(t.A, t.B, t.C, mi);
            }
            mesh.Materials = uniqueMats;
            return removed;
        }

        private static void CompactUnusedVertices(MeshData mesh)
        {
            if (mesh.Triangles.Count == 0 || mesh.Vertices.Count == 0) return;
            var used = new bool[mesh.Vertices.Count];
            int usedCount = 0;
            for (int i = 0; i < mesh.Triangles.Count; i++)
            {
                var t = mesh.Triangles[i];
                if (!used[t.A]) { used[t.A] = true; usedCount++; }
                if (!used[t.B]) { used[t.B] = true; usedCount++; }
                if (!used[t.C]) { used[t.C] = true; usedCount++; }
            }
            if (usedCount == mesh.Vertices.Count) return;

            var remap = new int[mesh.Vertices.Count];
            var compact = new List<MeshVertex>(usedCount);
            for (int i = 0; i < mesh.Vertices.Count; i++)
            {
                if (used[i])
                {
                    remap[i] = compact.Count;
                    compact.Add(mesh.Vertices[i]);
                }
            }
            for (int i = 0; i < mesh.Triangles.Count; i++)
            {
                var t = mesh.Triangles[i];
                mesh.Triangles[i] = new MeshTriangle(remap[t.A], remap[t.B], remap[t.C], t.MaterialIndex);
            }
            mesh.Vertices = compact;
        }

        internal static int RemoveDegenerateTriangles(MeshData mesh, out int nonFinite)
        {
            int removed = 0;
            nonFinite = 0;
            var clean = new List<MeshTriangle>(mesh.Triangles.Count);
            for (int i = 0; i < mesh.Triangles.Count; i++)
            {
                var t = mesh.Triangles[i];
                if (t.A == t.B || t.B == t.C || t.A == t.C)
                {
                    removed++;
                    continue;
                }
                var p0 = mesh.Vertices[t.A].Position;
                var p1 = mesh.Vertices[t.B].Position;
                var p2 = mesh.Vertices[t.C].Position;
                if (!IsFinite(p0) || !IsFinite(p1) || !IsFinite(p2))
                {
                    nonFinite++;
                    continue;
                }
                // Exactly zero only (repeated position or collinear corners); never an absolute size threshold.
                if (Vector3.Cross(p1 - p0, p2 - p0) == Vector3.Zero)
                {
                    removed++;
                    continue;
                }
                clean.Add(t);
            }
            if (removed + nonFinite > 0)
                mesh.Triangles = clean;
            return removed;
        }

        private static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

        private struct VertexWeldKey : IEquatable<VertexWeldKey>
        {
            public readonly int Px, Py, Pz;
            public readonly int Nx, Ny, Nz;
            public readonly int U, V, U2, V2;
            public readonly uint Rgba;
            public readonly uint NightRgba;

            public VertexWeldKey(in MeshVertex v, bool optimize)
            {
                // Positions are compared bit-exactly: welding never snaps a vertex onto a neighbour (Part 10: no
                // position quantization). Without OptimizeDff every attribute is exact too, so welding only joins
                // true duplicates. OptimizeDff (an explicit size option) also joins normals within ~0.5 deg and UVs
                // within 1/2048, which can merge vertices of different smoothing groups.
                Px = Bits(v.Position.X);
                Py = Bits(v.Position.Y);
                Pz = Bits(v.Position.Z);
                if (optimize)
                {
                    Nx = (int)Math.Round(v.Normal.X * 128f);
                    Ny = (int)Math.Round(v.Normal.Y * 128f);
                    Nz = (int)Math.Round(v.Normal.Z * 128f);
                    U = (int)Math.Round(v.Uv.X * 2048f);
                    V = (int)Math.Round(v.Uv.Y * 2048f);
                    U2 = (int)Math.Round(v.Uv2.X * 2048f);
                    V2 = (int)Math.Round(v.Uv2.Y * 2048f);
                }
                else
                {
                    Nx = Bits(v.Normal.X); Ny = Bits(v.Normal.Y); Nz = Bits(v.Normal.Z);
                    U = Bits(v.Uv.X); V = Bits(v.Uv.Y); U2 = Bits(v.Uv2.X); V2 = Bits(v.Uv2.Y);
                }
                Rgba = ((uint)v.Color.R << 24) | ((uint)v.Color.G << 16) | ((uint)v.Color.B << 8) | v.Color.A;
                NightRgba = ((uint)v.NightColor.R << 24) | ((uint)v.NightColor.G << 16) | ((uint)v.NightColor.B << 8) | v.NightColor.A;
            }

            // -0 and +0 are the same position
            private static int Bits(float f) => f == 0f ? 0 : BitConverter.SingleToInt32Bits(f);

            public bool Equals(VertexWeldKey other) =>
                Px == other.Px && Py == other.Py && Pz == other.Pz &&
                Nx == other.Nx && Ny == other.Ny && Nz == other.Nz &&
                U == other.U && V == other.V && U2 == other.U2 && V2 == other.V2 && Rgba == other.Rgba && NightRgba == other.NightRgba;

            public override bool Equals(object obj) => obj is VertexWeldKey other && Equals(other);

            public override int GetHashCode()
            {
                unchecked
                {
                    int h = Px * 397 ^ Py;
                    h = h * 397 ^ Pz;
                    h = h * 397 ^ Nx;
                    h = h * 397 ^ Ny;
                    h = h * 397 ^ Nz;
                    h = h * 397 ^ U;
                    h = h * 397 ^ V;
                    h = h * 397 ^ U2;
                    h = h * 397 ^ V2;
                    h = h * 397 ^ (int)Rgba;
                    return h * 397 ^ (int)NightRgba;
                }
            }
        }

        private static void WeldIdenticalVertices(MeshData mesh, bool optimize)
        {
            var map = new Dictionary<VertexWeldKey, int>(mesh.Vertices.Count);
            var oldToNew = new int[mesh.Vertices.Count];
            var welded = new List<MeshVertex>(mesh.Vertices.Count);

            for (int i = 0; i < mesh.Vertices.Count; i++)
            {
                var vert = mesh.Vertices[i];
                var key = new VertexWeldKey(vert, optimize);
                if (!map.TryGetValue(key, out int newIdx))
                {
                    newIdx = welded.Count;
                    welded.Add(vert);
                    map[key] = newIdx;
                }
                oldToNew[i] = newIdx;
            }

            if (welded.Count == mesh.Vertices.Count) return;

            var newTris = new List<MeshTriangle>(mesh.Triangles.Count);
            for (int i = 0; i < mesh.Triangles.Count; i++)
            {
                var t = mesh.Triangles[i];
                int a = oldToNew[t.A];
                int b = oldToNew[t.B];
                int c = oldToNew[t.C];
                if (a != b && b != c && a != c)
                    newTris.Add(new MeshTriangle(a, b, c, t.MaterialIndex));
            }
            mesh.Vertices = welded;
            mesh.Triangles = newTris;
        }

        public static void EnsureOutwardNormals(MeshData mesh, bool autoFlip, List<string> warnings = null)
        {
            if (mesh.Triangles.Count == 0 || mesh.Vertices.Count == 0) return;

            double normalAlignmentScore = 0.0;
            double signedVolume6 = 0.0;

            for (int i = 0; i < mesh.Triangles.Count; i++)
            {
                var tri = mesh.Triangles[i];
                var p0 = mesh.Vertices[tri.A].Position;
                var p1 = mesh.Vertices[tri.B].Position;
                var p2 = mesh.Vertices[tri.C].Position;

                var e1 = p1 - p0;
                var e2 = p2 - p0;
                var fn = Vector3.Cross(e1, e2);

                signedVolume6 += Vector3.Dot(p0, Vector3.Cross(p1, p2));

                if (mesh.HasNormals)
                {
                    var avgN = mesh.Vertices[tri.A].Normal + mesh.Vertices[tri.B].Normal + mesh.Vertices[tri.C].Normal;
                    normalAlignmentScore += Vector3.Dot(fn, avgN);
                }
            }

            bool inverted = mesh.HasNormals
                ? normalAlignmentScore < -1e-6
                : signedVolume6 < -1e-6;

            if (inverted)
            {
                if (autoFlip)
                {
                    for (int i = 0; i < mesh.Triangles.Count; i++)
                    {
                        var tri = mesh.Triangles[i];
                        mesh.Triangles[i] = new MeshTriangle(tri.A, tri.C, tri.B, tri.MaterialIndex);
                    }
                    mesh.WindingFlipped = true;
                    warnings?.Add("Detected inverted triangle winding relative to outward normals; winding was flipped automatically.");
                }
                else
                {
                    warnings?.Add("Detected inverted triangle winding relative to outward normals (auto-flip disabled).");
                }
            }

            if (!mesh.HasNormals)
            {
                RecomputeSmoothNormals(mesh);
                mesh.HasNormals = true;
            }
        }

        public static float ComputeOutwardNormalAgreementRatio(MeshData mesh)
        {
            if (mesh == null || mesh.Triangles.Count == 0) return 1f;
            int valid = 0;
            int outward = 0;
            for (int i = 0; i < mesh.Triangles.Count; i++)
            {
                var t = mesh.Triangles[i];
                var p0 = mesh.Vertices[t.A].Position;
                var p1 = mesh.Vertices[t.B].Position;
                var p2 = mesh.Vertices[t.C].Position;
                var fn = Vector3.Cross(p1 - p0, p2 - p0);
                if (fn.LengthSquared() < 1e-12f) continue;

                var avgN = mesh.Vertices[t.A].Normal + mesh.Vertices[t.B].Normal + mesh.Vertices[t.C].Normal;
                if (avgN.LengthSquared() < 1e-12f) continue;

                valid++;
                if (Vector3.Dot(fn, avgN) > 0f) outward++;
            }
            return valid == 0 ? 1f : (float)outward / valid;
        }

        public static void RecomputeSmoothNormals(MeshData mesh)
        {
            var accum = new Vector3[mesh.Vertices.Count];
            for (int i = 0; i < mesh.Triangles.Count; i++)
            {
                var t = mesh.Triangles[i];
                var p0 = mesh.Vertices[t.A].Position;
                var p1 = mesh.Vertices[t.B].Position;
                var p2 = mesh.Vertices[t.C].Position;
                var fn = Vector3.Cross(p1 - p0, p2 - p0);
                accum[t.A] += fn;
                accum[t.B] += fn;
                accum[t.C] += fn;
            }

            for (int i = 0; i < mesh.Vertices.Count; i++)
            {
                var v = mesh.Vertices[i];
                float len = accum[i].Length();
                v.Normal = len > 1e-6f ? accum[i] / len : Vector3.UnitZ;
                mesh.Vertices[i] = v;
            }
        }
    }
}
