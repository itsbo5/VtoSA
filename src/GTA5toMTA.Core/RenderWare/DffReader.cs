using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text;
using GTA5toMTA.Core.Mesh;

namespace GTA5toMTA.Core.RenderWare
{
    public sealed class DffGeometryInfo
    {
        public uint Flags { get; set; }
        public int VertexCount { get; set; }
        public int TriangleCount { get; set; }
        public int BinMeshFlags { get; set; }
        /// <summary>Number of UV sets stored in the geometry (the reader keeps the first).</summary>
        public int UvSetCount { get; set; }
        public int BinMeshSplitCount { get; set; }
        public int BinMeshTotalIndices { get; set; }
        public bool HasNightColors { get; set; }
        public int Light2dfxCount { get; set; }
        public List<(System.Numerics.Vector3 Position, RgbaColor Color, float Range, float CoronaSize, byte Flags1)> Lights2dfx { get; } = new List<(System.Numerics.Vector3, RgbaColor, float, float, byte)>();
        public List<string> TextureNames { get; } = new List<string>();
        public List<RgbaColor> MaterialColors { get; } = new List<RgbaColor>();
        public List<DffMaterialInfo> Materials { get; } = new List<DffMaterialInfo>();
        public List<MeshVertex> Vertices { get; } = new List<MeshVertex>();
        public List<MeshTriangle> Triangles { get; } = new List<MeshTriangle>();
        public BoundingBox3 Bounds { get; set; }
        public float OutwardNormalAgreement { get; set; }
    }

    public sealed class DffMaterialInfo
    {
        public RgbaColor Color { get; set; }
        public string TextureName { get; set; }
        public float Ambient { get; set; }
        public float Specular { get; set; }
        public float Diffuse { get; set; }
        public float? ReflectionIntensity { get; set; }
        public float? SpecularLevel { get; set; }
        public string SpecularTexture { get; set; }
        public float? EnvMapCoefficient { get; set; }
        public string EnvMapTexture { get; set; }
    }

    public sealed class DffAtomicInfo
    {
        public int FrameIndex { get; set; }
        public int GeometryIndex { get; set; }
        public bool HasMatFxFlag { get; set; }
        public uint RightToRenderPlugin { get; set; }
        /// <summary>Pipeline Set plugin (0x253F2F3) value, 0 when absent.</summary>
        public uint PipelineId { get; set; }
    }

    public sealed class DffValidationSummary
    {
        public uint Version { get; set; }
        public int AtomicCount { get; set; }
        public int FrameCount { get; set; }
        public int GeometryCount { get; set; }
        public List<DffFrameNode> Frames { get; } = new List<DffFrameNode>();
        public List<DffAtomicInfo> Atomics { get; } = new List<DffAtomicInfo>();
        public List<DffGeometryInfo> Geometries { get; } = new List<DffGeometryInfo>();
        public BoundingBox3 OverallBounds { get; set; }
        public int TotalVertices { get; set; }
        public int TotalTriangles { get; set; }
        public int TotalLight2dfxCount { get; set; }
        public bool HasEmbeddedCollision { get; set; }
        public ColValidationSummary EmbeddedCollision { get; set; }
    }

    public static class DffReader
    {
        public static DffValidationSummary ReadAndValidate(string path)
        {
            using var fs = File.OpenRead(path);
            return ReadAndValidate(fs);
        }

        public static DffValidationSummary ReadAndValidate(Stream stream)
        {
            using var br = new BinaryReader(stream, Encoding.ASCII, leaveOpen: true);
            var clumpHdr = RwChunkHeader.Read(br);
            if (clumpHdr.Type != RwChunkType.Clump)
                throw new InvalidDataException($"Expected Clump (0x10), got 0x{(uint)clumpHdr.Type:X}.");
            if (clumpHdr.Version != RwChunkHeader.SaVersion)
                throw new InvalidDataException($"Expected RW version 0x{RwChunkHeader.SaVersion:X8}, got 0x{clumpHdr.Version:X8}.");

            long clumpEnd = br.BaseStream.Position + clumpHdr.Size;
            var summary = new DffValidationSummary { Version = clumpHdr.Version };

            while (br.BaseStream.Position < clumpEnd)
            {
                var child = RwChunkHeader.Read(br);
                long nextPos = br.BaseStream.Position + child.Size;

                switch (child.Type)
                {
                    case RwChunkType.Struct:
                        summary.AtomicCount = br.ReadInt32();
                        break;

                    case RwChunkType.FrameList:
                        ReadFrameList(br, nextPos, summary);
                        break;

                    case RwChunkType.GeometryList:
                        ReadGeometryList(br, nextPos, summary);
                        break;

                    case RwChunkType.Atomic:
                        ReadAtomic(br, nextPos, summary);
                        break;

                    case RwChunkType.Extension:
                        ReadClumpExtension(br, nextPos, summary);
                        break;
                }

                br.BaseStream.Position = nextPos;
            }

            if (summary.Geometries.Count != summary.GeometryCount)
                throw new InvalidDataException($"GeometryList declared {summary.GeometryCount} geometries, found {summary.Geometries.Count}.");

            if (summary.Geometries.Count > 0)
            {
                var frameWorlds = ComputeFrameWorldOffsets(summary.Frames);
                var min = new Vector3(float.MaxValue);
                var max = new Vector3(float.MinValue);
                for (int gi = 0; gi < summary.Geometries.Count; gi++)
                {
                    var g = summary.Geometries[gi];
                    summary.TotalVertices += g.VertexCount;
                    summary.TotalTriangles += g.TriangleCount;
                    summary.TotalLight2dfxCount += g.Light2dfxCount;
                    if (g.VertexCount > 0)
                    {
                        var atomic = summary.Atomics.Find(a => a.GeometryIndex == gi);
                        Vector3 offset = (atomic != null && atomic.FrameIndex >= 0 && atomic.FrameIndex < frameWorlds.Length)
                            ? frameWorlds[atomic.FrameIndex]
                            : Vector3.Zero;
                        min = Vector3.Min(min, g.Bounds.Min + offset);
                        max = Vector3.Max(max, g.Bounds.Max + offset);
                    }
                }
                summary.OverallBounds = summary.TotalVertices > 0
                    ? new BoundingBox3 { Min = min, Max = max }
                    : new BoundingBox3 { Min = Vector3.Zero, Max = Vector3.Zero };
            }

            return summary;
        }

        private static Vector3[] ComputeFrameWorldOffsets(List<DffFrameNode> frames)
        {
            var res = new Vector3[frames.Count];
            var done = new bool[frames.Count];
            Vector3 GetPos(int idx)
            {
                if (idx < 0 || idx >= frames.Count) return Vector3.Zero;
                if (done[idx]) return res[idx];
                var f = frames[idx];
                res[idx] = f.Position + (f.ParentIndex >= 0 && f.ParentIndex != idx ? GetPos(f.ParentIndex) : Vector3.Zero);
                done[idx] = true;
                return res[idx];
            }
            for (int i = 0; i < frames.Count; i++) GetPos(i);
            return res;
        }

        private static void ReadFrameList(BinaryReader br, long end, DffValidationSummary summary)
        {
            int extIndex = 0;
            while (br.BaseStream.Position < end)
            {
                var c = RwChunkHeader.Read(br);
                long next = br.BaseStream.Position + c.Size;
                if (c.Type == RwChunkType.Struct)
                {
                    summary.FrameCount = br.ReadInt32();
                    for (int i = 0; i < summary.FrameCount; i++)
                    {
                        var r = new Matrix4x4(
                            br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), 0f,
                            br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), 0f,
                            br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), 0f,
                            0f, 0f, 0f, 1f);
                        var pos = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                        int parent = br.ReadInt32();
                        uint flags = br.ReadUInt32();
                        summary.Frames.Add(new DffFrameNode
                        {
                            Rotation = r,
                            Position = pos,
                            ParentIndex = parent,
                            CreationFlags = flags,
                            Name = $"frame_{i}"
                        });
                    }
                }
                else if (c.Type == RwChunkType.Extension)
                {
                    while (br.BaseStream.Position < next)
                    {
                        var sub = RwChunkHeader.Read(br);
                        long subNext = br.BaseStream.Position + sub.Size;
                        if (sub.Type == RwChunkType.FrameNamePLG && extIndex < summary.Frames.Count)
                        {
                            var nameBytes = br.ReadBytes((int)sub.Size);
                            summary.Frames[extIndex].Name = RwStreamHelper.ReadRwString(nameBytes);
                        }
                        br.BaseStream.Position = subNext;
                    }
                    extIndex++;
                }
                br.BaseStream.Position = next;
            }
        }

        private static void ReadAtomic(BinaryReader br, long end, DffValidationSummary summary)
        {
            while (br.BaseStream.Position < end)
            {
                var c = RwChunkHeader.Read(br);
                long next = br.BaseStream.Position + c.Size;
                if (c.Type == RwChunkType.Struct)
                {
                    int frameIdx = br.ReadInt32();
                    int geomIdx = br.ReadInt32();
                    summary.Atomics.Add(new DffAtomicInfo { FrameIndex = frameIdx, GeometryIndex = geomIdx });
                }
                else if (c.Type == RwChunkType.Extension && summary.Atomics.Count > 0)
                {
                    var atomic = summary.Atomics[summary.Atomics.Count - 1];
                    while (br.BaseStream.Position < next)
                    {
                        var sub = RwChunkHeader.Read(br);
                        long subNext = br.BaseStream.Position + sub.Size;
                        if (sub.Type == RwChunkType.MaterialEffectsPLG && sub.Size >= 4)
                            atomic.HasMatFxFlag = br.ReadUInt32() != 0;
                        else if (sub.Type == RwChunkType.RightToRender && sub.Size >= 4)
                            atomic.RightToRenderPlugin = br.ReadUInt32();
                        else if (sub.Type == RwChunkType.PipelineSetPLG && sub.Size >= 4)
                            atomic.PipelineId = br.ReadUInt32();
                        br.BaseStream.Position = subNext;
                    }
                }
                br.BaseStream.Position = next;
            }
        }

        private static void ReadClumpExtension(BinaryReader br, long end, DffValidationSummary summary)
        {
            while (br.BaseStream.Position < end)
            {
                var c = RwChunkHeader.Read(br);
                long next = br.BaseStream.Position + c.Size;
                if (c.Type == RwChunkType.CollisionModelPLG)
                {
                    byte[] colBytes = br.ReadBytes((int)c.Size);
                    using var ms = new MemoryStream(colBytes);
                    summary.EmbeddedCollision = Col3Reader.ReadAndValidate(ms);
                    summary.HasEmbeddedCollision = true;
                }
                br.BaseStream.Position = next;
            }
        }

        private static void ReadGeometryList(BinaryReader br, long end, DffValidationSummary summary)
        {
            while (br.BaseStream.Position < end)
            {
                var c = RwChunkHeader.Read(br);
                long next = br.BaseStream.Position + c.Size;
                if (c.Type == RwChunkType.Struct)
                {
                    summary.GeometryCount = br.ReadInt32();
                }
                else if (c.Type == RwChunkType.Geometry)
                {
                    summary.Geometries.Add(ReadGeometry(br, next));
                }
                br.BaseStream.Position = next;
            }
        }

        private static DffGeometryInfo ReadGeometry(BinaryReader br, long end)
        {
            var info = new DffGeometryInfo();
            while (br.BaseStream.Position < end)
            {
                var c = RwChunkHeader.Read(br);
                long next = br.BaseStream.Position + c.Size;

                if (c.Type == RwChunkType.Struct)
                {
                    info.Flags = br.ReadUInt32();
                    info.TriangleCount = br.ReadInt32();
                    info.VertexCount = br.ReadInt32();
                    int morphCount = br.ReadInt32();

                    if (info.VertexCount > MeshSplitter.MaxDffVerticesPerGeometry)
                        throw new InvalidDataException($"DFF geometry vertex count {info.VertexCount} exceeds 65535.");

                    var colors = new RgbaColor[info.VertexCount];
                    bool native = (info.Flags & 0x01000000) != 0; // rpGEOMETRYNATIVE: platform data, no vertex/triangle arrays here
                    if (!native && (info.Flags & DffWriter.RpGeometryPrelit) != 0)
                    {
                        for (int i = 0; i < info.VertexCount; i++)
                            colors[i] = new RgbaColor(br.ReadByte(), br.ReadByte(), br.ReadByte(), br.ReadByte());
                    }
                    else
                    {
                        Array.Fill(colors, RgbaColor.White);
                    }

                    // RW 3.6: bits 16-23 hold the number of UV sets; when 0, the Textured (1 set) / Textured2 (2 sets)
                    // flags decide. Only the first set is kept, the others are skipped.
                    var uvs = new Vector2[info.VertexCount];
                    int uvSets = (int)((info.Flags >> 16) & 0xFF);
                    if (uvSets == 0)
                        uvSets = (info.Flags & 0x80) != 0 ? 2 : (info.Flags & DffWriter.RpGeometryTextured) != 0 ? 1 : 0;
                    info.UvSetCount = uvSets;
                    if (!native)
                    {
                        for (int set = 0; set < uvSets; set++)
                            for (int i = 0; i < info.VertexCount; i++)
                            {
                                var uv = new Vector2(br.ReadSingle(), br.ReadSingle());
                                if (set == 0) uvs[i] = uv;
                            }
                    }

                    for (int i = 0; i < (native ? 0 : info.TriangleCount); i++)
                    {
                        ushort v1 = br.ReadUInt16();
                        ushort v2 = br.ReadUInt16();
                        ushort mat = br.ReadUInt16();
                        ushort v3 = br.ReadUInt16();
                        if (v1 >= info.VertexCount || v2 >= info.VertexCount || v3 >= info.VertexCount)
                            throw new InvalidDataException($"Triangle {i} index out of bounds ({v1},{v2},{v3} >= {info.VertexCount}).");
                        info.Triangles.Add(new MeshTriangle(v1, v2, v3, mat));
                    }

                    // MorphTarget[0]
                    _ = br.ReadSingle(); _ = br.ReadSingle(); _ = br.ReadSingle(); _ = br.ReadSingle();
                    int hasPos = br.ReadInt32();
                    int hasNorm = br.ReadInt32();

                    var positions = new Vector3[info.VertexCount];
                    if (hasPos != 0)
                    {
                        for (int i = 0; i < info.VertexCount; i++)
                            positions[i] = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                    }
                    var normals = new Vector3[info.VertexCount];
                    if (hasNorm != 0)
                    {
                        for (int i = 0; i < info.VertexCount; i++)
                            normals[i] = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                    }

                    for (int i = 0; i < info.VertexCount; i++)
                    {
                        info.Vertices.Add(new MeshVertex
                        {
                            Position = positions[i],
                            Normal = normals[i],
                            Uv = uvs[i],
                            Color = colors[i]
                        });
                    }
                    info.Bounds = BoundingBox3.FromVertices(info.Vertices);
                    info.OutwardNormalAgreement = MeshProcessor.ComputeOutwardNormalAgreementRatio(new MeshData
                    {
                        Vertices = info.Vertices,
                        Triangles = info.Triangles,
                        HasNormals = hasNorm != 0
                    });
                }
                else if (c.Type == RwChunkType.MaterialList)
                {
                    ReadMaterialList(br, next, info);
                }
                else if (c.Type == RwChunkType.Extension)
                {
                    ReadGeometryExtension(br, next, info);
                }

                br.BaseStream.Position = next;
            }
            return info;
        }

        private static void ReadMaterialList(BinaryReader br, long end, DffGeometryInfo info)
        {
            while (br.BaseStream.Position < end)
            {
                var c = RwChunkHeader.Read(br);
                long next = br.BaseStream.Position + c.Size;
                if (c.Type == RwChunkType.Material)
                {
                    ReadMaterial(br, next, info);
                }
                br.BaseStream.Position = next;
            }
        }

        private static void ReadMaterial(BinaryReader br, long end, DffGeometryInfo info)
        {
            var mat = new DffMaterialInfo();
            info.Materials.Add(mat);
            while (br.BaseStream.Position < end)
            {
                var c = RwChunkHeader.Read(br);
                long next = br.BaseStream.Position + c.Size;
                if (c.Type == RwChunkType.Struct)
                {
                    _ = br.ReadInt32(); // flags
                    byte r = br.ReadByte();
                    byte g = br.ReadByte();
                    byte b = br.ReadByte();
                    byte a = br.ReadByte();
                    info.MaterialColors.Add(new RgbaColor(r, g, b, a));
                    mat.Color = new RgbaColor(r, g, b, a);
                    _ = br.ReadInt32(); // unused
                    _ = br.ReadInt32(); // textured
                    mat.Ambient = br.ReadSingle();
                    mat.Specular = br.ReadSingle();
                    mat.Diffuse = br.ReadSingle();
                }
                else if (c.Type == RwChunkType.Texture)
                {
                    mat.TextureName = ReadTextureName(br, next);
                    if (!string.IsNullOrEmpty(mat.TextureName))
                        info.TextureNames.Add(mat.TextureName);
                }
                else if (c.Type == RwChunkType.Extension)
                {
                    ReadMaterialExtension(br, next, mat);
                }
                br.BaseStream.Position = next;
            }
        }

        private static void ReadMaterialExtension(BinaryReader br, long end, DffMaterialInfo mat)
        {
            while (br.BaseStream.Position < end)
            {
                var c = RwChunkHeader.Read(br);
                long next = br.BaseStream.Position + c.Size;
                if (c.Type == RwChunkType.ReflectionMaterialPLG && c.Size >= 20)
                {
                    br.BaseStream.Position += 16;
                    mat.ReflectionIntensity = br.ReadSingle();
                }
                else if (c.Type == RwChunkType.SpecularMaterialPLG && c.Size >= 4)
                {
                    mat.SpecularLevel = br.ReadSingle();
                    if (c.Size >= 28) mat.SpecularTexture = RwStreamHelper.ReadFixedString(br, 24);
                }
                else if (c.Type == RwChunkType.MaterialEffectsPLG && c.Size >= 8)
                {
                    uint effectType = br.ReadUInt32();
                    uint first = br.ReadUInt32();
                    if (effectType == 2 && first == 2 && c.Size >= 20)
                    {
                        mat.EnvMapCoefficient = br.ReadSingle();
                        _ = br.ReadUInt32(); // fb alpha
                        uint hasTex = br.ReadUInt32();
                        if (hasTex != 0)
                        {
                            var tex = RwChunkHeader.Read(br);
                            long texEnd = br.BaseStream.Position + tex.Size;
                            if (tex.Type == RwChunkType.Texture)
                                mat.EnvMapTexture = ReadTextureName(br, texEnd);
                            br.BaseStream.Position = texEnd;
                        }
                    }
                }
                br.BaseStream.Position = next;
            }
        }

        private static string ReadTextureName(BinaryReader br, long end)
        {
            while (br.BaseStream.Position < end)
            {
                var c = RwChunkHeader.Read(br);
                long next = br.BaseStream.Position + c.Size;
                if (c.Type == RwChunkType.String)
                    return RwStreamHelper.ReadRwString(br.ReadBytes((int)c.Size));
                br.BaseStream.Position = next;
            }
            return null;
        }

        private static void ReadGeometryExtension(BinaryReader br, long end, DffGeometryInfo info)
        {
            while (br.BaseStream.Position < end)
            {
                var c = RwChunkHeader.Read(br);
                long next = br.BaseStream.Position + c.Size;
                if (c.Type == RwChunkType.BinMeshPLG)
                {
                    info.BinMeshFlags = (int)br.ReadUInt32(); // 0 = TriList, 1 = TriStrip
                    info.BinMeshSplitCount = (int)br.ReadUInt32();
                    info.BinMeshTotalIndices = (int)br.ReadUInt32();
                }
                else if (c.Type == RwChunkType.ExtraVertColourPLG)
                {
                    uint magic = br.ReadUInt32();
                    if (magic != 0)
                    {
                        long expectedBytes = 4L + (long)info.VertexCount * 4L;
                        if (c.Size != expectedBytes)
                            throw new InvalidDataException($"ExtraVertColourPLG size {c.Size} != expected {expectedBytes} for {info.VertexCount} vertices.");
                        for (int i = 0; i < info.VertexCount && i < info.Vertices.Count; i++)
                        {
                            var v = info.Vertices[i];
                            v.NightColor = new RgbaColor(br.ReadByte(), br.ReadByte(), br.ReadByte(), br.ReadByte());
                            info.Vertices[i] = v;
                        }
                        info.HasNightColors = true;
                    }
                }
                else if (c.Type == RwChunkType.Effect2dPLG)
                {
                    info.Light2dfxCount = (int)br.ReadUInt32();
                    long entriesEnd = next;
                    for (int li = 0; li < info.Light2dfxCount; li++)
                    {
                        if (br.BaseStream.Position + 20 > entriesEnd)
                            throw new InvalidDataException($"2DFX entry {li} header runs past the 2DFX chunk.");
                        var pos = new System.Numerics.Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                        uint entryType = br.ReadUInt32();
                        uint entrySize = br.ReadUInt32();
                        long entryNext = br.BaseStream.Position + entrySize;
                        if (entryNext > entriesEnd)
                            throw new InvalidDataException($"2DFX entry {li} (type {entryType}, {entrySize} bytes) runs past the 2DFX chunk.");
                        if (entryType == 0)
                        {
                            if (entrySize != 76) throw new InvalidDataException($"2DFX light entry {li} is {entrySize} bytes, SA expects 76.");
                            var col = new RgbaColor(br.ReadByte(), br.ReadByte(), br.ReadByte(), br.ReadByte());
                            br.ReadSingle(); // corona far clip
                            float range = br.ReadSingle();
                            float corona = br.ReadSingle();
                            br.ReadSingle(); // shadow size
                            br.ReadBytes(4); // show mode, reflection, flare, shadow multiplier
                            byte flags1 = br.ReadByte();
                            info.Lights2dfx.Add((pos, col, range, corona, flags1));
                        }
                        br.BaseStream.Position = entryNext;
                    }
                    if (br.BaseStream.Position != entriesEnd)
                        throw new InvalidDataException($"2DFX chunk has {entriesEnd - br.BaseStream.Position} unread trailing byte(s).");
                }
                br.BaseStream.Position = next;
            }
        }
    }
}
