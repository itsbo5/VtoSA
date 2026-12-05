using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using GTA5toMTA.Core.RenderWare;

namespace GTA5toMTA.Core.DffOpt
{
    /// <summary>Per-geometry operations of the DFF optimizer. All of them keep the arrays of a geometry in step.</summary>
    internal static class GeometryOps
    {
        // ------------------------------------------------------------------ vertex keys

        /// <summary>Byte key of one vertex: every stored attribute, optionally quantized by the weld tolerances.</summary>
        internal static byte[] VertexKey(EditableGeometry g, int i, WeldTolerances tol)
        {
            var w = new SpanWriter(64);
            bool q = tol != null && tol.Any;
            var p = g.Positions[i];
            if (q && tol.Position > 0) { w.I32(Q(p.X, tol.Position)); w.I32(Q(p.Y, tol.Position)); w.I32(Q(p.Z, tol.Position)); }
            else { w.F32(p.X); w.F32(p.Y); w.F32(p.Z); }
            if (g.Normals != null)
            {
                var n = g.Normals[i];
                if (q && tol.Normal > 0) { w.I32(Q(n.X, tol.Normal)); w.I32(Q(n.Y, tol.Normal)); w.I32(Q(n.Z, tol.Normal)); }
                else { w.F32(n.X); w.F32(n.Y); w.F32(n.Z); }
            }
            foreach (var set in g.UvSets)
            {
                var uv = set[i];
                if (q && tol.Uv > 0) { w.I32(Q(uv.X, tol.Uv)); w.I32(Q(uv.Y, tol.Uv)); }
                else { w.F32(uv.X); w.F32(uv.Y); }
            }
            if (g.Prelit != null) w.U32(QC(g.Prelit[i], q ? tol.Color : 0));
            if (g.Night != null) w.U32(QC(g.Night[i], q ? tol.Color : 0));
            if (g.Skin != null)
            {
                w.U32(g.Skin.BoneIndices[i]);
                w.Bytes(new ReadOnlySpan<byte>(g.Skin.Weights, i * 16, 16));
            }
            return w.ToArray();
        }

        private static int Q(float v, float step) => (int)Math.Round(v / step);

        private static uint QC(uint c, int step)
        {
            if (step <= 1) return c;
            uint r = 0;
            for (int k = 0; k < 4; k++)
            {
                uint ch = (c >> (8 * k)) & 0xFF;
                r |= (uint)((ch + step / 2) / step) << (8 * k);
            }
            return r;
        }

        internal sealed class ByteKeyComparer : IEqualityComparer<byte[]>
        {
            public static readonly ByteKeyComparer Instance = new ByteKeyComparer();
            public bool Equals(byte[] x, byte[] y) => x.AsSpan().SequenceEqual(y);
            public int GetHashCode(byte[] k)
            {
                var h = new HashCode();
                h.AddBytes(k);
                return h.ToHashCode();
            }
        }

        // ------------------------------------------------------------------ weld / clean

        /// <summary>Merges vertices whose every attribute is equal (or equal after quantizing by the tolerances).</summary>
        public static int Weld(EditableGeometry g, WeldTolerances tol)
        {
            int nv = g.VertexCount;
            var map = new int[nv];
            var seen = new Dictionary<byte[], int>(nv, ByteKeyComparer.Instance);
            int merged = 0;
            for (int i = 0; i < nv; i++)
            {
                var key = VertexKey(g, i, tol);
                if (seen.TryGetValue(key, out int first)) { map[i] = first; merged++; }
                else { seen[key] = i; map[i] = i; }
            }
            if (merged == 0) return 0;
            for (int t = 0; t < g.Triangles.Count; t++)
            {
                var tr = g.Triangles[t];
                g.Triangles[t] = new OptTriangle(map[tr.A], map[tr.B], map[tr.C], tr.Mat);
            }
            CompactVertices(g);
            return merged;
        }

        /// <summary>Removes triangles with a repeated index or no area. Returns the count removed.</summary>
        public static int RemoveDegenerate(EditableGeometry g)
        {
            int before = g.Triangles.Count;
            g.Triangles.RemoveAll(t => IsDegenerate(g.Positions, t));
            return before - g.Triangles.Count;
        }

        internal static bool IsDegenerate(Vector3[] pos, OptTriangle t)
        {
            if (t.A == t.B || t.B == t.C || t.A == t.C) return true;
            var a = pos[t.A]; var b = pos[t.B]; var c = pos[t.C];
            if (a == b || b == c || a == c) return true;
            var e1 = b - a; var e2 = c - a;
            float cross = Vector3.Cross(e1, e2).Length();
            float longest = Math.Max(e1.LengthSquared(), Math.Max(e2.LengthSquared(), (c - b).LengthSquared()));
            // collinear: the area is below float noise for the edge lengths involved
            return !(cross > longest * 1e-7f);
        }

        /// <summary>Removes exact repeats of a triangle (same corners, same winding, same material).</summary>
        public static int RemoveDuplicateTriangles(EditableGeometry g)
        {
            var seen = new HashSet<(int, int, int, int)>();
            int before = g.Triangles.Count;
            g.Triangles.RemoveAll(t => !seen.Add(DffDocument.TriKey(t.A, t.B, t.C, t.Mat)));
            return before - g.Triangles.Count;
        }

        /// <summary>Drops unused vertices and renumbers the rest in first-use order (vertex fetch order).</summary>
        public static int CompactVertices(EditableGeometry g)
        {
            int nv = g.VertexCount;
            var remap = new int[nv];
            Array.Fill(remap, -1);
            var order = new List<int>(nv);
            int Map(int old)
            {
                if (remap[old] < 0) { remap[old] = order.Count; order.Add(old); }
                return remap[old];
            }
            for (int t = 0; t < g.Triangles.Count; t++)
            {
                var tr = g.Triangles[t];
                g.Triangles[t] = new OptTriangle(Map(tr.A), Map(tr.B), Map(tr.C), tr.Mat);
            }
            ApplyVertexOrder(g, order);
            return nv - order.Count;
        }

        internal static void ApplyVertexOrder(EditableGeometry g, List<int> newToOld)
        {
            T[] Pick<T>(T[] src)
            {
                if (src == null) return null;
                var r = new T[newToOld.Count];
                for (int i = 0; i < r.Length; i++) r[i] = src[newToOld[i]];
                return r;
            }
            g.Positions = Pick(g.Positions);
            g.Normals = Pick(g.Normals);
            g.Prelit = Pick(g.Prelit);
            g.Night = Pick(g.Night);
            for (int s = 0; s < g.UvSets.Count; s++) g.UvSets[s] = Pick(g.UvSets[s]);
            if (g.Skin != null)
            {
                g.Skin.BoneIndices = Pick(g.Skin.BoneIndices);
                var w = new byte[newToOld.Count * 16];
                for (int i = 0; i < newToOld.Count; i++) Buffer.BlockCopy(g.Skin.Weights, newToOld[i] * 16, w, i * 16, 16);
                g.Skin.Weights = w;
            }
        }

        /// <summary>Merges byte-identical materials and removes materials no triangle uses.</summary>
        public static (int Merged, int Removed) CleanMaterials(EditableGeometry g, bool merge, bool removeUnused)
        {
            int count = g.Materials.Count;
            var target = new int[count];
            var keep = new List<RwChunk>();
            var keepBytes = new List<byte[]>();
            var used = new bool[count];
            foreach (var t in g.Triangles) used[t.Mat] = true;
            int merged = 0, removed = 0;
            for (int i = 0; i < count; i++)
            {
                if (removeUnused && !used[i]) { target[i] = -1; removed++; continue; }
                var bytes = g.Materials[i].ToBytes();
                int found = -1;
                if (merge)
                    for (int k = 0; k < keep.Count; k++)
                        if (ReferenceEquals(keep[k], g.Materials[i]) || keepBytes[k].AsSpan().SequenceEqual(bytes)) { found = k; break; }
                if (found >= 0) { target[i] = found; merged++; continue; }
                target[i] = keep.Count;
                keep.Add(g.Materials[i]);
                keepBytes.Add(bytes);
            }
            if (merged == 0 && removed == 0) return (0, 0);
            if (keep.Count == 0) return (0, 0); // RW needs at least one material; nothing uses any
            for (int t = 0; t < g.Triangles.Count; t++)
            {
                var tr = g.Triangles[t];
                g.Triangles[t] = new OptTriangle(tr.A, tr.B, tr.C, target[tr.Mat]);
            }
            g.Materials = keep;
            return (merged, removed);
        }

        // ------------------------------------------------------------------ index order

        /// <summary>Average cache miss ratio (vertex transforms per triangle) for a FIFO cache of 16.</summary>
        public static double Acmr(IReadOnlyList<int> indices, bool strip)
        {
            var fifo = new Queue<int>();
            var inCache = new HashSet<int>();
            int misses = 0, tris = 0;
            void Touch(int v)
            {
                if (inCache.Contains(v)) return;
                misses++;
                fifo.Enqueue(v);
                inCache.Add(v);
                if (fifo.Count > 16) inCache.Remove(fifo.Dequeue());
            }
            if (strip)
            {
                for (int k = 0; k < indices.Count; k++)
                {
                    Touch(indices[k]);
                    if (k >= 2 && indices[k] != indices[k - 1] && indices[k] != indices[k - 2] && indices[k - 1] != indices[k - 2]) tris++;
                }
            }
            else
            {
                foreach (int v in indices) Touch(v);
                tris = indices.Count / 3;
            }
            return tris == 0 ? 0 : (double)misses / tris;
        }

        /// <summary>
        /// Tom Forsyth's linear-speed vertex cache optimisation, per material (each material is one draw call). The
        /// triangles keep their corners and winding; only their order changes.
        /// </summary>
        public static void OptimizeTriangleOrder(EditableGeometry g)
        {
            var byMat = new SortedDictionary<int, List<OptTriangle>>();
            foreach (var t in g.Triangles)
            {
                if (!byMat.TryGetValue(t.Mat, out var l)) byMat[t.Mat] = l = new List<OptTriangle>();
                l.Add(t);
            }
            var result = new List<OptTriangle>(g.Triangles.Count);
            foreach (var kv in byMat) result.AddRange(Forsyth(kv.Value, g.VertexCount));
            g.Triangles = result;
        }

        private static List<OptTriangle> Forsyth(List<OptTriangle> tris, int vertexCount)
        {
            const int CacheSize = 32;
            int n = tris.Count;
            if (n < 3) return tris;
            var valence = new int[vertexCount];
            foreach (var t in tris) { valence[t.A]++; valence[t.B]++; valence[t.C]++; }
            var offset = new int[vertexCount + 1];
            for (int v = 0; v < vertexCount; v++) offset[v + 1] = offset[v] + valence[v];
            var vtTris = new int[offset[vertexCount]];
            var fill = new int[vertexCount];
            for (int i = 0; i < n; i++)
            {
                var t = tris[i];
                vtTris[offset[t.A] + fill[t.A]++] = i;
                vtTris[offset[t.B] + fill[t.B]++] = i;
                vtTris[offset[t.C] + fill[t.C]++] = i;
            }
            var remaining = (int[])valence.Clone();
            var cachePos = new int[vertexCount];
            Array.Fill(cachePos, -1);
            var vScore = new float[vertexCount];
            for (int v = 0; v < vertexCount; v++) vScore[v] = Score(-1, remaining[v]);
            var tScore = new float[n];
            var added = new bool[n];
            for (int i = 0; i < n; i++) tScore[i] = vScore[tris[i].A] + vScore[tris[i].B] + vScore[tris[i].C];

            static float Score(int pos, int rem)
            {
                if (rem == 0) return -1f;
                float s = 0f;
                if (pos >= 0)
                {
                    if (pos < 3) s = 0.75f;
                    else s = (float)Math.Pow(1.0 - (pos - 3) / (double)(CacheSize - 3), 1.5);
                }
                return s + 2.0f * (float)Math.Pow(rem, -0.5);
            }

            var cache = new List<int>(CacheSize + 3);
            var output = new List<OptTriangle>(n);
            int best = 0;
            for (int i = 1; i < n; i++) if (tScore[i] > tScore[best]) best = i;
            int scanFrom = 0;
            while (output.Count < n)
            {
                if (best < 0)
                {
                    // nothing in the cache neighbourhood: take the best remaining triangle
                    float bs = float.MinValue;
                    for (int i = scanFrom; i < n; i++)
                        if (!added[i] && tScore[i] > bs) { bs = tScore[i]; best = i; }
                    while (scanFrom < n && added[scanFrom]) scanFrom++;
                    if (best < 0) break;
                }
                var tr = tris[best];
                added[best] = true;
                output.Add(tr);
                foreach (int v in new[] { tr.A, tr.B, tr.C })
                {
                    remaining[v]--;
                    // remove the triangle from the vertex's live list
                    int o = offset[v], end = o + remaining[v] + 1;
                    for (int k = o; k < end; k++)
                        if (vtTris[k] == best) { vtTris[k] = vtTris[end - 1]; vtTris[end - 1] = best; break; }
                    int at = cache.IndexOf(v);
                    if (at >= 0) cache.RemoveAt(at);
                    cache.Insert(0, v);
                }
                // update scores of cached vertices and of those falling out
                var dropped = new List<int>();
                while (cache.Count > CacheSize) { dropped.Add(cache[cache.Count - 1]); cache.RemoveAt(cache.Count - 1); }
                foreach (int v in dropped) { cachePos[v] = -1; vScore[v] = Score(-1, remaining[v]); }
                for (int k = 0; k < cache.Count; k++)
                {
                    int v = cache[k];
                    cachePos[v] = k;
                    vScore[v] = Score(k, remaining[v]);
                }
                best = -1;
                float bestScore = float.MinValue;
                void Rescore(int v)
                {
                    for (int k = offset[v]; k < offset[v] + remaining[v]; k++)
                    {
                        int ti = vtTris[k];
                        var t = tris[ti];
                        float s = vScore[t.A] + vScore[t.B] + vScore[t.C];
                        tScore[ti] = s;
                        if (s > bestScore) { bestScore = s; best = ti; }
                    }
                }
                foreach (int v in cache) Rescore(v);
                foreach (int v in dropped) Rescore(v);
            }
            return output;
        }

        // ------------------------------------------------------------------ primitives

        /// <summary>
        /// Writes the BinMesh splits as strips or lists. Strips are used when allowed and smaller; each strip
        /// is verified to decode to the same triangles with the same winding.
        /// </summary>
        public static void BuildBinMesh(EditableGeometry g, bool allowStrips, out bool usedStrips)
        {
            var byMat = new SortedDictionary<int, List<int>>();
            foreach (var t in g.Triangles)
            {
                if (!byMat.TryGetValue(t.Mat, out var l)) byMat[t.Mat] = l = new List<int>();
                l.Add(t.A); l.Add(t.B); l.Add(t.C);
            }
            var lists = new List<(int, int[])>();
            int listTotal = 0;
            foreach (var kv in byMat) { lists.Add((kv.Key, kv.Value.ToArray())); listTotal += kv.Value.Count; }
            usedStrips = false;
            if (allowStrips && g.Triangles.Count >= 2)
            {
                var strips = new List<(int, int[])>();
                int stripTotal = 0;
                bool ok = true;
                foreach (var kv in byMat)
                {
                    var s = TriStripper.BuildLong(kv.Value);
                    if (!TriStripper.Verify(s, kv.Value)) { ok = false; break; }
                    strips.Add((kv.Key, s.ToArray()));
                    stripTotal += s.Count;
                }
                if (ok && stripTotal < listTotal)
                {
                    g.BinMeshSplits = strips;
                    g.BinMeshType = 1;
                    usedStrips = true;
                    return;
                }
            }
            g.BinMeshSplits = lists;
            g.BinMeshType = 0;
        }

        // ------------------------------------------------------------------ materials

        /// <summary>What the optimizer needs to know about a material chunk (read without changing it).</summary>
        internal sealed class MaterialFacts
        {
            public byte R, G, B, A;
            public string Texture;
            public uint MatFxType; // 0 = none
            public bool HasReflection, HasSpecular;
            public bool NeedsSecondUvSet => MatFxType == 4 || MatFxType == 5 || MatFxType == 6;
            public bool NeedsNormals => MatFxType != 0 || HasReflection || HasSpecular;
        }

        internal static MaterialFacts ReadMaterial(RwChunk material)
        {
            var f = new MaterialFacts();
            var data = material.Children != null ? material.GetPayload() : material.Data;
            foreach (var c in RwChunk.ParseList(data, 0, data.Length, out _, allowTrailingPadding: false))
            {
                if (c.Type == ChunkIds.Struct && c.Data.Length >= 8)
                {
                    f.R = c.Data[4]; f.G = c.Data[5]; f.B = c.Data[6]; f.A = c.Data[7];
                }
                else if (c.Type == ChunkIds.Texture)
                {
                    foreach (var t in RwChunk.ParseList(c.Data, 0, c.Data.Length, out _, allowTrailingPadding: false))
                        if (t.Type == ChunkIds.String)
                        {
                            int len = Array.IndexOf(t.Data, (byte)0);
                            f.Texture = System.Text.Encoding.ASCII.GetString(t.Data, 0, len < 0 ? t.Data.Length : len);
                            break;
                        }
                }
                else if (c.Type == ChunkIds.Extension)
                {
                    foreach (var e in RwChunk.ParseList(c.Data, 0, c.Data.Length, out _, allowTrailingPadding: false))
                    {
                        if (e.Type == ChunkIds.MatFx && e.Data.Length >= 4) f.MatFxType = BitConverter.ToUInt32(e.Data, 0);
                        else if (e.Type == ChunkIds.ReflectionMat) f.HasReflection = true;
                        else if (e.Type == ChunkIds.SpecularMat) f.HasSpecular = true;
                    }
                }
            }
            return f;
        }
    }

    public sealed class WeldTolerances
    {
        public float Position { get; set; }
        public float Normal { get; set; }
        public float Uv { get; set; }
        public int Color { get; set; }
        public bool Any => Position > 0 || Normal > 0 || Uv > 0 || Color > 1;
    }
}
