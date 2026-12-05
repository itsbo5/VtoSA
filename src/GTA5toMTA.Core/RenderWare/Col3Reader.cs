using System;
using System.IO;
using System.Numerics;
using System.Text;
using GTA5toMTA.Core.Mesh;

namespace GTA5toMTA.Core.RenderWare
{
    public sealed class ColValidationSummary
    {
        public string FourCC { get; set; }
        public uint DeclaredSize { get; set; }
        public string Name { get; set; }
        public BoundingBox3 Bounds { get; set; }
        public ushort SphereCount { get; set; }
        public ushort BoxCount { get; set; }
        public ushort FaceCount { get; set; }
        public int VertexCount { get; set; }
        public uint Flags { get; set; }
        public uint ShadowFaceCount { get; set; }
        public int ShadowVertexCount { get; set; }
        public System.Collections.Generic.List<ColSphere> Spheres { get; } = new System.Collections.Generic.List<ColSphere>();
        /// <summary>Surface material id -> face count.</summary>
        public System.Collections.Generic.Dictionary<byte, int> FaceMaterials { get; } = new System.Collections.Generic.Dictionary<byte, int>();
    }

    public static class Col3Reader
    {
        public static ColValidationSummary ReadAndValidate(string path)
        {
            using var fs = File.OpenRead(path);
            return ReadAndValidate(fs);
        }

        public static ColValidationSummary ReadAndValidate(Stream stream)
        {
            using var br = new BinaryReader(stream, Encoding.ASCII, leaveOpen: true);
            if (stream.Length < 120)
                throw new InvalidDataException($"COL3 stream too small ({stream.Length} bytes).");

            string fourCc = Encoding.ASCII.GetString(br.ReadBytes(4));
            if (fourCc != "COL3")
                throw new InvalidDataException($"Expected COL3 header, got '{fourCc}'.");

            uint size = br.ReadUInt32();
            if (size + 8 > stream.Length)
                throw new InvalidDataException($"COL3 declared size {size + 8} exceeds file length {stream.Length}.");

            string name = RwStreamHelper.ReadFixedString(br, 22);
            _ = br.ReadUInt16(); // modelId

            var min = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
            var max = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
            _ = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle()); // center
            _ = br.ReadSingle(); // radius

            ushort sphereCount = br.ReadUInt16();
            ushort boxCount = br.ReadUInt16();
            ushort faceCount = br.ReadUInt16();
            _ = br.ReadByte(); // lineCount
            _ = br.ReadByte(); // padding
            uint flags = br.ReadUInt32();

            uint sphereOffset = br.ReadUInt32();
            uint boxOffset = br.ReadUInt32();
            _ = br.ReadUInt32(); // lineOffset
            uint vertexOffset = br.ReadUInt32();
            uint faceOffset = br.ReadUInt32();
            _ = br.ReadUInt32(); // triPlaneOffset
            uint shadowFaceCount = br.ReadUInt32();
            uint shadowVertOffset = br.ReadUInt32();
            uint shadowFaceOffset = br.ReadUInt32();

            if (sphereCount > 0 && sphereOffset + 4 + sphereCount * 20L > stream.Length)
                throw new InvalidDataException("COL3 spheres exceed stream length.");
            if (boxCount > 0 && boxOffset + 4 + boxCount * 28L > stream.Length)
                throw new InvalidDataException("COL3 boxes exceed stream length.");
            if (faceCount > 0 && faceOffset + 4 + faceCount * 8L > stream.Length)
                throw new InvalidDataException("COL3 faces exceed stream length.");

            var spheres = new System.Collections.Generic.List<ColSphere>();
            if (sphereCount > 0)
            {
                stream.Position = sphereOffset + 4;
                for (int i = 0; i < sphereCount; i++)
                {
                    var c = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                    float r = br.ReadSingle();
                    var surf = new ColSurface { Material = br.ReadByte(), Flag = br.ReadByte(), Brightness = br.ReadByte(), Light = br.ReadByte() };
                    spheres.Add(new ColSphere { Center = c, Radius = r, Surface = surf });
                }
            }

            int shadowVerts = 0;
            if (shadowFaceCount > 0)
            {
                if (shadowFaceOffset + 4 + shadowFaceCount * 8L > stream.Length)
                    throw new InvalidDataException("COL3 shadow faces exceed stream length.");
                stream.Position = shadowFaceOffset + 4;
                int maxIdx = -1;
                for (int i = 0; i < shadowFaceCount; i++)
                {
                    maxIdx = Math.Max(maxIdx, Math.Max(br.ReadUInt16(), Math.Max(br.ReadUInt16(), br.ReadUInt16())));
                    br.ReadUInt16();
                }
                shadowVerts = maxIdx + 1;
                if (shadowVertOffset + 4 + shadowVerts * 6L > shadowFaceOffset + 4)
                    throw new InvalidDataException("COL3 shadow vertices overlap the shadow faces.");
            }

            var faceMats = new System.Collections.Generic.Dictionary<byte, int>();
            int maxVertIdx = -1;
            if (faceCount > 0)
            {
                stream.Position = faceOffset + 4;
                for (int i = 0; i < faceCount; i++)
                {
                    ushort a = br.ReadUInt16();
                    ushort b = br.ReadUInt16();
                    ushort c = br.ReadUInt16();
                    byte fm = br.ReadByte();
                    _ = br.ReadByte();
                    faceMats[fm] = faceMats.TryGetValue(fm, out int fc) ? fc + 1 : 1;
                    maxVertIdx = Math.Max(maxVertIdx, Math.Max(a, Math.Max(b, c)));
                }

                int vertexCount = maxVertIdx + 1;
                if (vertexOffset + 4 + vertexCount * 6L > stream.Length)
                    throw new InvalidDataException("COL3 vertices exceed stream length.");
            }

            var summary = new ColValidationSummary
            {
                Flags = flags,
                ShadowFaceCount = shadowFaceCount,
                ShadowVertexCount = shadowVerts,
                FourCC = fourCc,
                DeclaredSize = size,
                Name = name,
                Bounds = new BoundingBox3 { Min = min, Max = max },
                SphereCount = sphereCount,
                BoxCount = boxCount,
                FaceCount = faceCount,
                VertexCount = maxVertIdx >= 0 ? maxVertIdx + 1 : 0
            };
            summary.Spheres.AddRange(spheres);
            foreach (var kv in faceMats) summary.FaceMaterials[kv.Key] = kv.Value;
            return summary;
        }
    }
}
