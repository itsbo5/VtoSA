using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text;

namespace GTA5toMTA.Core.DffOpt
{
    internal static class ChunkIds
    {
        public const uint Struct = 0x01, String = 0x02, Extension = 0x03, Texture = 0x06, Material = 0x07, MaterialList = 0x08;
        public const uint FrameList = 0x0E, Geometry = 0x0F, Clump = 0x10, Atomic = 0x14, GeometryList = 0x1A;
        public const uint MorphPlg = 0x105, SkinPlg = 0x116, HAnimPlg = 0x11E, MatFx = 0x120, BinMesh = 0x50E, NativeData = 0x510;
        public const uint SpecularMat = 0x253F2F6, Effect2d = 0x253F2F8, ExtraVertColour = 0x253F2F9, Collision = 0x253F2FA;
        public const uint ReflectionMat = 0x253F2FC, Breakable = 0x253F2FD, FrameName = 0x253F2FE;

        public const uint GeoTriStrip = 0x01, GeoPositions = 0x02, GeoTextured = 0x04, GeoPrelit = 0x08, GeoNormals = 0x10;
        public const uint GeoTextured2 = 0x80, GeoNative = 0x01000000;
    }

    public enum TriangleArrayOrder
    {
        /// <summary>The file stores (a, b, mat, c) for the rendered triangle (a, b, c) (this converter's writer).</summary>
        AsWritten,
        /// <summary>The file stores (b, a, mat, c): RenderWare's own layout (v[1], v[0], mat, v[2]).</summary>
        RenderWare
    }

    public struct OptTriangle
    {
        public int A, B, C, Mat;
        public OptTriangle(int a, int b, int c, int mat) { A = a; B = b; C = c; Mat = mat; }
    }

    /// <summary>A geometry decoded into per-vertex arrays plus the triangles as they are rendered (from the BinMesh).</summary>
    public sealed class EditableGeometry
    {
        public RwChunk Source { get; set; }
        public uint Version { get; set; }
        public bool Editable { get; set; }
        public string NotEditableReason { get; set; }

        public uint Flags { get; set; }
        public bool UvCountInFlags { get; set; }
        public byte[] SurfaceProps { get; set; }
        public int HasPositionsValue { get; set; } = 1;
        public Vector4 SourceSphere { get; set; }

        public Vector3[] Positions { get; set; }
        public Vector3[] Normals { get; set; }
        public uint[] Prelit { get; set; }
        public List<Vector2[]> UvSets { get; set; } = new List<Vector2[]>();
        public uint[] Night { get; set; }
        public uint NightMagic { get; set; } = 1;
        public SkinData Skin { get; set; }

        public List<OptTriangle> Triangles { get; set; } = new List<OptTriangle>();
        public TriangleArrayOrder ArrayOrder { get; set; } = TriangleArrayOrder.RenderWare;
        public bool HasBinMesh { get; set; }
        /// <summary>0 = triangle list, 1 = triangle strip.</summary>
        public uint BinMeshType { get; set; }
        /// <summary>Rebuilt BinMesh splits (filled by the optimizer); null = build a list from <see cref="Triangles"/>.</summary>
        public List<(int Mat, int[] Indices)> BinMeshSplits { get; set; }

        public List<RwChunk> Materials { get; set; } = new List<RwChunk>();
        public uint MaterialListVersion { get; set; }
        public uint MaterialListStructVersion { get; set; }
        public uint StructVersion { get; set; }
        public uint ExtensionVersion { get; set; }
        /// <summary>Geometry extension children in file order. BinMesh, night colours and skin are re-encoded on write.</summary>
        public List<RwChunk> Extensions { get; set; } = new List<RwChunk>();
        public bool DropEmptyBreakable { get; set; }
        /// <summary>False until an operation changes the geometry; an unmodified geometry is written as read.</summary>
        public bool Modified { get; set; }
        /// <summary>Write the source bounding sphere instead of recomputing it (only for encoder round-trip checks).</summary>
        public bool KeepSourceSphere { get; set; }
        public uint SourceBinMeshType { get; set; }
        public int SourceUvSetCount { get; set; }

        public int VertexCount => Positions?.Length ?? 0;
        public bool IsSkinned => Skin != null;
        public bool IsNative => (Flags & ChunkIds.GeoNative) != 0;

        public byte[] MaterialBytes(int index) => Materials[index].ToBytes();
    }

    public sealed class SkinData
    {
        public byte[] Header { get; set; }      // numBones, numUsedBones, maxWeights, pad + used bone list
        public uint[] BoneIndices { get; set; } // 4 bytes per vertex
        public byte[] Weights { get; set; }     // 16 bytes per vertex
        public byte[] Tail { get; set; }        // inverse bone matrices and split data, copied as is
        public uint ChunkVersion { get; set; }
    }

    /// <summary>A whole DFF file: top-level chunks (normally one clump), with the clump's geometries decoded.</summary>
    public sealed class DffDocument
    {
        public List<RwChunk> TopLevel { get; } = new List<RwChunk>();
        public int TrailingBytes { get; set; }
        public RwChunk Clump { get; set; }
        public RwChunk GeometryList { get; set; }
        public List<RwChunk> Atomics { get; } = new List<RwChunk>();
        public List<EditableGeometry> Geometries { get; } = new List<EditableGeometry>();
        public List<FrameInfo> Frames { get; } = new List<FrameInfo>();
        public uint ClumpVersion { get; set; }
        public bool HasCollision { get; set; }

        public sealed class FrameInfo
        {
            public string Name;
            public int Parent;
            public Matrix4x4 Local;
        }

        public static DffDocument Parse(byte[] file)
        {
            var doc = new DffDocument();
            doc.TopLevel.AddRange(RwChunk.ParseList(file, 0, file.Length, out int trailing, allowTrailingPadding: true));
            doc.TrailingBytes = trailing;
            int clumps = 0;
            foreach (var c in doc.TopLevel)
                if (c.Type == ChunkIds.Clump) { clumps++; if (doc.Clump == null) doc.Clump = c; }
            if (doc.Clump == null) throw new InvalidDataException("No Clump chunk (0x10): not a DFF model.");
            if (clumps > 1) throw new InvalidDataException($"The file holds {clumps} clumps; only single-clump DFFs are supported.");
            uint lib = RwChunk.LibraryVersion(doc.Clump.Version);
            if (lib < 0x34000 || lib >= 0x38000)
                throw new InvalidDataException($"RenderWare version 0x{lib:X5} is not supported (3.4-3.7 only).");
            doc.ClumpVersion = doc.Clump.Version;

            doc.Clump.Expand();
            foreach (var c in doc.Clump.Children)
            {
                switch (c.Type)
                {
                    case ChunkIds.FrameList: ReadFrames(c, doc); break;
                    case ChunkIds.GeometryList:
                        doc.GeometryList = c.Expand();
                        foreach (var g in c.Children)
                            if (g.Type == ChunkIds.Geometry) doc.Geometries.Add(DecodeGeometry(g));
                        break;
                    case ChunkIds.Atomic: doc.Atomics.Add(c.Expand()); break;
                    case ChunkIds.Extension:
                        var ext = RwChunk.ParseList(c.Data, 0, c.Data.Length, out _, allowTrailingPadding: false);
                        foreach (var e in ext) if (e.Type == ChunkIds.Collision) doc.HasCollision = true;
                        break;
                }
            }
            if (doc.GeometryList == null) throw new InvalidDataException("The clump has no GeometryList.");
            var gls = doc.GeometryList.Find(ChunkIds.Struct);
            if (gls == null || gls.Data.Length < 4) throw new InvalidDataException("GeometryList has no struct.");
            int declared = BitConverter.ToInt32(gls.Data, 0);
            if (declared != doc.Geometries.Count)
                throw new InvalidDataException($"GeometryList declares {declared} geometries but holds {doc.Geometries.Count}.");
            foreach (var a in doc.Atomics)
            {
                var (fi, gi) = AtomicIndices(a);
                if (fi < 0 || fi >= doc.Frames.Count) throw new InvalidDataException($"Atomic refers to frame {fi} of {doc.Frames.Count}.");
                if (gi < 0 || gi >= doc.Geometries.Count) throw new InvalidDataException($"Atomic refers to geometry {gi} of {doc.Geometries.Count}.");
            }
            return doc;
        }

        public static (int Frame, int Geometry) AtomicIndices(RwChunk atomic)
        {
            var s = atomic.Find(ChunkIds.Struct);
            if (s == null || s.Data.Length < 8) throw new InvalidDataException("Atomic without struct.");
            return (BitConverter.ToInt32(s.Data, 0), BitConverter.ToInt32(s.Data, 4));
        }

        public static void SetAtomicGeometry(RwChunk atomic, int geometryIndex)
        {
            var s = atomic.Find(ChunkIds.Struct);
            var d = (byte[])s.Data.Clone();
            BitConverter.GetBytes(geometryIndex).CopyTo(d, 4);
            s.Data = d;
        }

        private static void ReadFrames(RwChunk frameList, DffDocument doc)
        {
            var kids = RwChunk.ParseList(frameList.Data, 0, frameList.Data.Length, out _, allowTrailingPadding: false);
            int ext = 0;
            foreach (var k in kids)
            {
                if (k.Type == ChunkIds.Struct)
                {
                    var r = new SpanReader(k.Data);
                    int n = r.I32("frame count");
                    if (n < 0 || n > 100000) throw new InvalidDataException($"Bad frame count {n}.");
                    for (int i = 0; i < n; i++)
                    {
                        float[] m = new float[12];
                        for (int j = 0; j < 12; j++) m[j] = r.F32("frame matrix");
                        int parent = r.I32("frame parent");
                        r.U32("frame flags");
                        doc.Frames.Add(new FrameInfo
                        {
                            Name = "frame_" + i,
                            Parent = parent,
                            Local = new Matrix4x4(m[0], m[1], m[2], 0, m[3], m[4], m[5], 0, m[6], m[7], m[8], 0, m[9], m[10], m[11], 1)
                        });
                    }
                }
                else if (k.Type == ChunkIds.Extension)
                {
                    foreach (var e in RwChunk.ParseList(k.Data, 0, k.Data.Length, out _, allowTrailingPadding: false))
                        if (e.Type == ChunkIds.FrameName && ext < doc.Frames.Count)
                        {
                            int len = Array.IndexOf(e.Data, (byte)0);
                            doc.Frames[ext].Name = Encoding.ASCII.GetString(e.Data, 0, len < 0 ? e.Data.Length : len);
                        }
                    ext++;
                }
            }
        }

        /// <summary>World matrices of every frame (local × parent chain).</summary>
        public Matrix4x4[] FrameWorldMatrices()
        {
            var res = new Matrix4x4[Frames.Count];
            var state = new byte[Frames.Count];
            Matrix4x4 Get(int i)
            {
                if (state[i] == 2) return res[i];
                if (state[i] == 1) throw new InvalidDataException("Frame hierarchy has a cycle.");
                state[i] = 1;
                int p = Frames[i].Parent;
                res[i] = p >= 0 && p < Frames.Count && p != i ? Frames[i].Local * Get(p) : Frames[i].Local;
                state[i] = 2;
                return res[i];
            }
            for (int i = 0; i < Frames.Count; i++) Get(i);
            return res;
        }

        // ------------------------------------------------------------------ geometry decode

        internal static EditableGeometry DecodeGeometry(RwChunk chunk)
        {
            var g = new EditableGeometry { Source = chunk, Version = chunk.Version };
            try
            {
                chunk.Expand();
                DecodeInto(g, chunk);
                g.Editable = g.NotEditableReason == null;
            }
            catch (InvalidDataException ex)
            {
                g.Editable = false;
                g.NotEditableReason = ex.Message;
            }
            return g;
        }

        private static void DecodeInto(EditableGeometry g, RwChunk chunk)
        {
            var st = chunk.Find(ChunkIds.Struct) ?? throw new InvalidDataException("Geometry without struct.");
            var ml = chunk.Find(ChunkIds.MaterialList) ?? throw new InvalidDataException("Geometry without material list.");
            var ext = chunk.Find(ChunkIds.Extension);
            foreach (var c in chunk.Children)
                if (c.Type != ChunkIds.Struct && c.Type != ChunkIds.MaterialList && c.Type != ChunkIds.Extension)
                    throw new InvalidDataException($"Geometry has an unexpected chunk 0x{c.Type:X}.");
            g.StructVersion = st.Version;
            g.ExtensionVersion = ext?.Version ?? chunk.Version;

            ReadMaterials(g, ml);

            var r = new SpanReader(st.Data);
            g.Flags = r.U32("geometry flags");
            int nt = r.I32("triangle count");
            int nv = r.I32("vertex count");
            int morphs = r.I32("morph target count");
            if (nt < 0 || nv < 0 || nv > 65535) throw new InvalidDataException($"Bad counts: {nv} vertices, {nt} triangles.");
            if (g.IsNative) { g.NotEditableReason = "native (platform-specific) geometry data"; return; }
            if (morphs != 1) { g.NotEditableReason = $"{morphs} morph targets (only 1 is supported)"; return; }
            if (RwChunk.LibraryVersion(st.Version) < 0x34000) g.SurfaceProps = r.Bytes(12, "surface properties");

            if ((g.Flags & ChunkIds.GeoPrelit) != 0)
            {
                g.Prelit = new uint[nv];
                for (int i = 0; i < nv; i++) g.Prelit[i] = r.U32("prelit colour");
            }
            int uvSets = (int)((g.Flags >> 16) & 0xFF);
            g.UvCountInFlags = uvSets != 0;
            if (uvSets == 0) uvSets = (g.Flags & ChunkIds.GeoTextured2) != 0 ? 2 : (g.Flags & ChunkIds.GeoTextured) != 0 ? 1 : 0;
            for (int s = 0; s < uvSets; s++)
            {
                var uv = new Vector2[nv];
                for (int i = 0; i < nv; i++) uv[i] = new Vector2(r.F32("uv"), r.F32("uv"));
                g.UvSets.Add(uv);
            }
            g.SourceUvSetCount = uvSets;
            var arrayTris = new List<(int X, int Y, int M, int Z)>(nt);
            for (int i = 0; i < nt; i++)
            {
                int x = r.U16("triangle"), y = r.U16("triangle"), m = r.U16("triangle"), z = r.U16("triangle");
                if (x >= nv || y >= nv || z >= nv) throw new InvalidDataException($"Triangle {i} uses vertex {Math.Max(x, Math.Max(y, z))} of {nv}.");
                if (m >= g.Materials.Count) throw new InvalidDataException($"Triangle {i} uses material {m} of {g.Materials.Count}.");
                arrayTris.Add((x, y, m, z));
            }
            g.SourceSphere = new Vector4(r.F32("sphere"), r.F32("sphere"), r.F32("sphere"), r.F32("sphere"));
            g.HasPositionsValue = r.I32("has positions");
            int hasNormals = r.I32("has normals");
            g.Positions = new Vector3[nv];
            if (g.HasPositionsValue != 0)
                for (int i = 0; i < nv; i++) g.Positions[i] = new Vector3(r.F32("position"), r.F32("position"), r.F32("position"));
            else if (nv > 0) throw new InvalidDataException("Geometry has vertices but no positions.");
            if (hasNormals != 0)
            {
                g.Normals = new Vector3[nv];
                for (int i = 0; i < nv; i++) g.Normals[i] = new Vector3(r.F32("normal"), r.F32("normal"), r.F32("normal"));
            }
            if (r.Remaining != 0) throw new InvalidDataException($"Geometry struct has {r.Remaining} unread byte(s).");

            // Extensions: BinMesh, night colours and skin are decoded; others must be ones whose data does not refer
            // to vertex indices, or the geometry is left untouched.
            List<int[]> binIdx = null;
            List<int> binMat = null;
            if (ext != null)
            {
                ext.Expand();
                foreach (var e in ext.Children)
                {
                    g.Extensions.Add(e);
                    switch (e.Type)
                    {
                        case ChunkIds.BinMesh:
                        {
                            var br = new SpanReader(e.Data);
                            g.BinMeshType = br.U32("binmesh flags");
                            int splits = (int)br.U32("binmesh splits");
                            br.U32("binmesh index count");
                            if (g.BinMeshType > 1) throw new InvalidDataException($"BinMesh type {g.BinMeshType} is unknown.");
                            binIdx = new List<int[]>(splits);
                            binMat = new List<int>(splits);
                            for (int s = 0; s < splits; s++)
                            {
                                int n = (int)br.U32("binmesh split size");
                                int m = (int)br.U32("binmesh split material");
                                if (m >= g.Materials.Count) throw new InvalidDataException($"BinMesh split uses material {m} of {g.Materials.Count}.");
                                if (n < 0 || n > br.Remaining / 4) throw new InvalidDataException("BinMesh split runs past the chunk (16-bit or native indices are not supported).");
                                var idx = new int[n];
                                for (int k = 0; k < n; k++)
                                {
                                    uint v = br.U32("binmesh index");
                                    if (v >= nv) throw new InvalidDataException($"BinMesh index {v} >= {nv} vertices.");
                                    idx[k] = (int)v;
                                }
                                binIdx.Add(idx);
                                binMat.Add(m);
                            }
                            if (br.Remaining != 0) throw new InvalidDataException($"BinMesh has {br.Remaining} unread byte(s).");
                            g.HasBinMesh = true;
                            break;
                        }
                        case ChunkIds.ExtraVertColour:
                        {
                            var er = new SpanReader(e.Data);
                            g.NightMagic = er.U32("night colour flag");
                            if (g.NightMagic != 0)
                            {
                                if (er.Remaining != nv * 4) throw new InvalidDataException($"Night colours hold {er.Remaining / 4} entries for {nv} vertices.");
                                g.Night = new uint[nv];
                                for (int i = 0; i < nv; i++) g.Night[i] = er.U32();
                            }
                            break;
                        }
                        case ChunkIds.SkinPlg:
                        {
                            var sr = new SpanReader(e.Data);
                            byte bones = sr.U8(), used = sr.U8(), maxW = sr.U8(), pad = sr.U8();
                            var usedList = sr.Bytes(used, "skin used bones");
                            var skin = new SkinData { ChunkVersion = e.Version };
                            var hdr = new byte[4 + used];
                            hdr[0] = bones; hdr[1] = used; hdr[2] = maxW; hdr[3] = pad;
                            Buffer.BlockCopy(usedList, 0, hdr, 4, used);
                            skin.Header = hdr;
                            skin.BoneIndices = new uint[nv];
                            for (int i = 0; i < nv; i++) skin.BoneIndices[i] = sr.U32("skin bone indices");
                            skin.Weights = sr.Bytes(nv * 16, "skin weights");
                            skin.Tail = sr.Bytes(sr.Remaining, "skin tail");
                            g.Skin = skin;
                            break;
                        }
                        case ChunkIds.Effect2d:
                        case ChunkIds.Breakable:
                        case ChunkIds.MorphPlg:
                            break; // no vertex references: copied as is
                        default:
                            g.NotEditableReason = $"geometry plugin 0x{e.Type:X} is not known to be safe to keep when vertices change";
                            break;
                    }
                }
            }

            if (binIdx != null)
            {
                g.BinMeshSplits = new List<(int, int[])>();
                for (int s = 0; s < binIdx.Count; s++)
                {
                    DecodeIndices(binIdx[s], binMat[s], g.BinMeshType == 1, g.Triangles);
                    g.BinMeshSplits.Add((binMat[s], binIdx[s]));
                }
                g.SourceBinMeshType = g.BinMeshType;
                g.ArrayOrder = MatchArrayOrder(g.Triangles, arrayTris, out string why);
                if (why != null) g.NotEditableReason = why;
            }
            else
            {
                foreach (var t in arrayTris)
                    if (t.X != t.Y && t.Y != t.Z && t.X != t.Z) g.Triangles.Add(new OptTriangle(t.Y, t.X, t.Z, t.M));
                g.ArrayOrder = TriangleArrayOrder.RenderWare;
            }
        }

        private static void ReadMaterials(EditableGeometry g, RwChunk ml)
        {
            g.MaterialListVersion = ml.Version;
            ml.Expand();
            var st = ml.Find(ChunkIds.Struct) ?? throw new InvalidDataException("Material list without struct.");
            g.MaterialListStructVersion = st.Version;
            var r = new SpanReader(st.Data);
            int count = r.I32("material count");
            if (count < 0 || count > 65535) throw new InvalidDataException($"Bad material count {count}.");
            var refs = new int[count];
            for (int i = 0; i < count; i++) refs[i] = r.I32("material index");
            var chunks = new List<RwChunk>();
            foreach (var c in ml.Children) if (c.Type == ChunkIds.Material) chunks.Add(c);
            int next = 0;
            for (int i = 0; i < count; i++)
            {
                if (refs[i] < 0)
                {
                    if (next >= chunks.Count) throw new InvalidDataException("Material list is missing material chunks.");
                    g.Materials.Add(chunks[next++]);
                }
                else
                {
                    if (refs[i] >= i) throw new InvalidDataException($"Material {i} refers to later material {refs[i]}.");
                    g.Materials.Add(g.Materials[refs[i]]);
                }
            }
            if (next != chunks.Count) throw new InvalidDataException($"Material list holds {chunks.Count} material chunks for {next} entries.");
        }

        internal static void DecodeIndices(int[] idx, int mat, bool strip, List<OptTriangle> into)
        {
            if (!strip)
            {
                if (idx.Length % 3 != 0) throw new InvalidDataException($"Triangle list split has {idx.Length} indices (not a multiple of 3).");
                for (int k = 0; k + 2 < idx.Length; k += 3)
                    if (idx[k] != idx[k + 1] && idx[k + 1] != idx[k + 2] && idx[k] != idx[k + 2])
                        into.Add(new OptTriangle(idx[k], idx[k + 1], idx[k + 2], mat));
                return;
            }
            for (int k = 0; k + 2 < idx.Length; k++)
            {
                int a = idx[k], b = idx[k + 1], c = idx[k + 2];
                if (a == b || b == c || a == c) continue;
                into.Add((k & 1) == 1 ? new OptTriangle(b, a, c, mat) : new OptTriangle(a, b, c, mat));
            }
        }

        internal static (int, int, int, int) TriKey(int a, int b, int c, int m)
        {
            if (b < a && b < c) return (b, c, a, m);
            if (c < a && c < b) return (c, a, b, m);
            return (a, b, c, m);
        }

        private static TriangleArrayOrder MatchArrayOrder(List<OptTriangle> rendered, List<(int X, int Y, int M, int Z)> array, out string problem)
        {
            problem = null;
            var want = new Dictionary<(int, int, int, int), int>();
            foreach (var t in rendered)
            {
                var k = TriKey(t.A, t.B, t.C, t.Mat);
                want[k] = want.TryGetValue(k, out int n) ? n + 1 : 1;
            }
            bool Matches(bool swapped)
            {
                var left = new Dictionary<(int, int, int, int), int>(want);
                int count = 0;
                foreach (var t in array)
                {
                    if (t.X == t.Y || t.Y == t.Z || t.X == t.Z) continue;
                    var k = swapped ? TriKey(t.Y, t.X, t.Z, t.M) : TriKey(t.X, t.Y, t.Z, t.M);
                    if (!left.TryGetValue(k, out int n) || n == 0) return false;
                    left[k] = n - 1;
                    count++;
                }
                return count == rendered.Count;
            }
            if (Matches(true)) return TriangleArrayOrder.RenderWare;
            if (Matches(false)) return TriangleArrayOrder.AsWritten;
            problem = $"the triangle array ({array.Count}) and the BinMesh ({rendered.Count} triangles) describe different triangles";
            return TriangleArrayOrder.RenderWare;
        }

        // ------------------------------------------------------------------ encode

        internal static RwChunk EncodeGeometry(EditableGeometry g)
        {
            if (!g.Editable || !g.Modified) return g.Source;
            int nv = g.VertexCount;
            if (nv > 65535) throw new InvalidOperationException($"Geometry has {nv} vertices (limit 65535).");

            // A flag bit only changes when the optimizer changed the data it describes; files whose bits disagree with
            // their data (e.g. the strip bit on a list) keep them as they were.
            uint flags = g.Flags;
            if (g.HasBinMesh && g.BinMeshType != g.SourceBinMeshType)
                flags = g.BinMeshType == 1 ? flags | ChunkIds.GeoTriStrip : flags & ~ChunkIds.GeoTriStrip;
            if (g.Prelit == null) flags &= ~ChunkIds.GeoPrelit;
            if (g.Normals == null) flags &= ~ChunkIds.GeoNormals;
            int sets = g.UvSets.Count;
            if (sets != g.SourceUvSetCount)
            {
                flags &= ~(ChunkIds.GeoTextured | ChunkIds.GeoTextured2 | 0x00FF0000u);
                if (sets == 1) flags |= ChunkIds.GeoTextured;
                else if (sets >= 2) flags |= ChunkIds.GeoTextured2;
                if (g.UvCountInFlags || sets > 2) flags |= (uint)sets << 16;
            }

            var w = new SpanWriter(64 + nv * 48 + g.Triangles.Count * 8);
            w.U32(flags);
            w.I32(g.Triangles.Count);
            w.I32(nv);
            w.I32(1);
            if (g.SurfaceProps != null) w.Bytes(g.SurfaceProps);
            if (g.Prelit != null) foreach (var c in g.Prelit) w.U32(c);
            foreach (var set in g.UvSets) foreach (var uv in set) { w.F32(uv.X); w.F32(uv.Y); }
            foreach (var t in g.Triangles)
            {
                if (g.ArrayOrder == TriangleArrayOrder.RenderWare) { w.U16((ushort)t.B); w.U16((ushort)t.A); }
                else { w.U16((ushort)t.A); w.U16((ushort)t.B); }
                w.U16((ushort)t.Mat);
                w.U16((ushort)t.C);
            }
            var sphere = g.KeepSourceSphere ? g.SourceSphere : ComputeSphere(g.Positions);
            w.F32(sphere.X); w.F32(sphere.Y); w.F32(sphere.Z); w.F32(sphere.W);
            w.I32(g.HasPositionsValue);
            w.I32(g.Normals != null ? 1 : 0);
            foreach (var p in g.Positions) { w.F32(p.X); w.F32(p.Y); w.F32(p.Z); }
            if (g.Normals != null) foreach (var n in g.Normals) { w.F32(n.X); w.F32(n.Y); w.F32(n.Z); }

            var children = new List<RwChunk>
            {
                new RwChunk(ChunkIds.Struct, g.StructVersion, w.ToArray()),
                EncodeMaterialList(g)
            };

            var ext = new List<RwChunk>();
            foreach (var e in g.Extensions)
            {
                switch (e.Type)
                {
                    case ChunkIds.BinMesh: ext.Add(EncodeBinMesh(g, e.Version)); break;
                    case ChunkIds.ExtraVertColour:
                        if (g.NightMagic == 0) ext.Add(e);
                        else if (g.Night != null)
                        {
                            var nw = new SpanWriter(4 + nv * 4);
                            nw.U32(g.NightMagic);
                            foreach (var c in g.Night) nw.U32(c);
                            ext.Add(new RwChunk(e.Type, e.Version, nw.ToArray()));
                        }
                        break;
                    case ChunkIds.SkinPlg:
                    {
                        var s = g.Skin;
                        var sw = new SpanWriter(s.Header.Length + nv * 20 + s.Tail.Length);
                        sw.Bytes(s.Header);
                        foreach (var b in s.BoneIndices) sw.U32(b);
                        sw.Bytes(s.Weights);
                        sw.Bytes(s.Tail);
                        ext.Add(new RwChunk(e.Type, e.Version, sw.ToArray()));
                        break;
                    }
                    case ChunkIds.Breakable:
                        if (g.DropEmptyBreakable && IsEmptyBreakable(e)) break;
                        ext.Add(e);
                        break;
                    default: ext.Add(e); break;
                }
            }
            children.Add(RwChunk.Container(ChunkIds.Extension, g.ExtensionVersion, ext));
            return RwChunk.Container(ChunkIds.Geometry, g.Version, children);
        }

        internal static bool IsEmptyBreakable(RwChunk e) => e.Type == ChunkIds.Breakable && e.Data != null && e.Data.Length == 4 && BitConverter.ToUInt32(e.Data, 0) == 0;

        internal static Vector4 ComputeSphere(Vector3[] pos)
        {
            if (pos == null || pos.Length == 0) return Vector4.Zero;
            var min = pos[0]; var max = pos[0];
            foreach (var p in pos) { min = Vector3.Min(min, p); max = Vector3.Max(max, p); }
            var c = (min + max) * 0.5f;
            float r2 = 0;
            foreach (var p in pos) r2 = Math.Max(r2, (p - c).LengthSquared());
            // a hair larger so float rounding never leaves a vertex outside
            float r = (float)Math.Sqrt(r2);
            return new Vector4(c, r + Math.Max(1e-6f, r * 1e-6f));
        }

        private static RwChunk EncodeMaterialList(EditableGeometry g)
        {
            var w = new SpanWriter(4 + g.Materials.Count * 4);
            w.I32(g.Materials.Count);
            var children = new List<RwChunk> { null };
            for (int i = 0; i < g.Materials.Count; i++)
            {
                int first = g.Materials.IndexOf(g.Materials[i]); // reference equality: an instanced material stays instanced
                if (first < i) w.I32(first);
                else { w.I32(-1); children.Add(g.Materials[i]); }
            }
            children[0] = new RwChunk(ChunkIds.Struct, g.MaterialListStructVersion, w.ToArray());
            return RwChunk.Container(ChunkIds.MaterialList, g.MaterialListVersion, children);
        }

        private static RwChunk EncodeBinMesh(EditableGeometry g, uint version)
        {
            var splits = g.BinMeshSplits;
            if (splits == null)
            {
                splits = new List<(int, int[])>();
                var byMat = new SortedDictionary<int, List<int>>();
                foreach (var t in g.Triangles)
                {
                    if (!byMat.TryGetValue(t.Mat, out var l)) byMat[t.Mat] = l = new List<int>();
                    l.Add(t.A); l.Add(t.B); l.Add(t.C);
                }
                foreach (var kv in byMat) splits.Add((kv.Key, kv.Value.ToArray()));
                g.BinMeshType = 0;
            }
            int total = 0;
            foreach (var s in splits) total += s.Indices.Length;
            var w = new SpanWriter(12 + splits.Count * 8 + total * 4);
            w.U32(g.BinMeshType);
            w.U32((uint)splits.Count);
            w.U32((uint)total);
            foreach (var s in splits)
            {
                w.U32((uint)s.Indices.Length);
                w.U32((uint)s.Mat);
                foreach (int i in s.Indices) w.U32((uint)i);
            }
            return new RwChunk(ChunkIds.BinMesh, version, w.ToArray());
        }

        /// <summary>Serializes the document. Geometries are re-encoded; every other chunk is written as read.</summary>
        public byte[] Serialize(bool keepTrailingPadding)
        {
            var geoChunks = new List<RwChunk>();
            var gls = GeometryList.Find(ChunkIds.Struct);
            var glStruct = (byte[])gls.Data.Clone();
            BitConverter.GetBytes(Geometries.Count).CopyTo(glStruct, 0);
            geoChunks.Add(new RwChunk(ChunkIds.Struct, gls.Version, glStruct));
            foreach (var g in Geometries) geoChunks.Add(EncodeGeometry(g));
            var newGl = RwChunk.Container(ChunkIds.GeometryList, GeometryList.Version, geoChunks);

            var clumpKids = new List<RwChunk>();
            bool atomicsWritten = false;
            foreach (var c in Clump.Children)
            {
                if (c.Type == ChunkIds.Struct)
                {
                    var d = (byte[])c.Data.Clone();
                    if (d.Length >= 4) BitConverter.GetBytes(Atomics.Count).CopyTo(d, 0);
                    clumpKids.Add(new RwChunk(c.Type, c.Version, d));
                }
                else if (c.Type == ChunkIds.GeometryList) clumpKids.Add(newGl);
                else if (c.Type == ChunkIds.Atomic)
                {
                    if (!atomicsWritten) { clumpKids.AddRange(Atomics); atomicsWritten = true; }
                }
                else clumpKids.Add(c);
            }
            var clump = RwChunk.Container(ChunkIds.Clump, Clump.Version, clumpKids);

            var parts = new List<byte[]>();
            int total = 0;
            foreach (var t in TopLevel)
            {
                var b = t == Clump ? clump.ToBytes() : t.ToBytes();
                parts.Add(b);
                total += b.Length;
            }
            if (keepTrailingPadding) total += TrailingBytes;
            var outp = new byte[total];
            int p = 0;
            foreach (var b in parts) { Buffer.BlockCopy(b, 0, outp, p, b.Length); p += b.Length; }
            return outp;
        }
    }
}
