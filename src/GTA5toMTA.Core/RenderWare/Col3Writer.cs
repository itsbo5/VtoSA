using System;
using System.IO;
using System.Text;

namespace GTA5toMTA.Core.RenderWare
{
    public static class Col3Writer
    {
        public static byte[] Build(ColModelData model)
        {
            if (model == null) throw new ArgumentNullException(nameof(model));

            using var bodyMs = new MemoryStream();
            using var bodyBw = new BinaryWriter(bodyMs, Encoding.ASCII, leaveOpen: true);

            const uint headerSizeFromByte4 = 116; // 4 (Size) + 22 (Name) + 2 (ModelId) + 40 (Bounds) + 36 (COL2) + 12 (COL3)

            uint sphereOffset = headerSizeFromByte4;
            foreach (var s in model.Spheres)
            {
                bodyBw.Write(s.Center.X);
                bodyBw.Write(s.Center.Y);
                bodyBw.Write(s.Center.Z);
                bodyBw.Write(s.Radius);
                bodyBw.Write(s.Surface.Material);
                bodyBw.Write(s.Surface.Flag);
                bodyBw.Write(s.Surface.Brightness);
                bodyBw.Write(s.Surface.Light);
            }

            uint boxOffset = headerSizeFromByte4 + (uint)bodyMs.Position;
            foreach (var b in model.Boxes)
            {
                bodyBw.Write(b.Min.X);
                bodyBw.Write(b.Min.Y);
                bodyBw.Write(b.Min.Z);
                bodyBw.Write(b.Max.X);
                bodyBw.Write(b.Max.Y);
                bodyBw.Write(b.Max.Z);
                bodyBw.Write(b.Surface.Material);
                bodyBw.Write(b.Surface.Flag);
                bodyBw.Write(b.Surface.Brightness);
                bodyBw.Write(b.Surface.Light);
            }

            uint lineOffset = 0;

            uint vertexOffset = headerSizeFromByte4 + (uint)bodyMs.Position;
            foreach (var v in model.Vertices)
            {
                short sx = (short)Math.Max(short.MinValue, Math.Min(short.MaxValue, Math.Round(v.X * 128.0)));
                short sy = (short)Math.Max(short.MinValue, Math.Min(short.MaxValue, Math.Round(v.Y * 128.0)));
                short sz = (short)Math.Max(short.MinValue, Math.Min(short.MaxValue, Math.Round(v.Z * 128.0)));
                bodyBw.Write(sx);
                bodyBw.Write(sy);
                bodyBw.Write(sz);
            }

            if ((model.Vertices.Count * 6) % 4 != 0)
            {
                bodyBw.Write((ushort)0); // 4-byte align before faces
            }

            uint faceOffset = headerSizeFromByte4 + (uint)bodyMs.Position;
            foreach (var f in model.Faces)
            {
                bodyBw.Write(f.A);
                bodyBw.Write(f.B);
                bodyBw.Write(f.C);
                bodyBw.Write(f.Material);
                bodyBw.Write(f.Light);
            }

            // COL3 shadow mesh: vertices then faces, same encoding as above.
            uint shadowVertexOffset = 0, shadowFaceOffset = 0;
            bool hasShadow = model.ShadowFaces.Count > 0 && model.ShadowVertices.Count > 0;
            if (hasShadow)
            {
                shadowVertexOffset = headerSizeFromByte4 + (uint)bodyMs.Position;
                foreach (var v in model.ShadowVertices)
                {
                    bodyBw.Write(ToFixed(v.X));
                    bodyBw.Write(ToFixed(v.Y));
                    bodyBw.Write(ToFixed(v.Z));
                }
                if ((model.ShadowVertices.Count * 6) % 4 != 0)
                    bodyBw.Write((ushort)0);
                shadowFaceOffset = headerSizeFromByte4 + (uint)bodyMs.Position;
                foreach (var f in model.ShadowFaces)
                {
                    bodyBw.Write(f.A);
                    bodyBw.Write(f.B);
                    bodyBw.Write(f.C);
                    bodyBw.Write(f.Material);
                    bodyBw.Write(f.Light);
                }
            }

            byte[] bodyBytes = bodyMs.ToArray();

            uint totalSizeAfterHeaderSizeField = (headerSizeFromByte4 - 4) + (uint)bodyBytes.Length;
            uint flags = (model.Spheres.Count > 0 || model.Boxes.Count > 0 || model.Faces.Count > 0) ? 2u : 0u;
            if (hasShadow) flags |= 16u; // has shadow mesh

            using var outMs = new MemoryStream((int)totalSizeAfterHeaderSizeField + 8);
            using var bw = new BinaryWriter(outMs, Encoding.ASCII, leaveOpen: true);

            bw.Write(Encoding.ASCII.GetBytes("COL3"));
            bw.Write(totalSizeAfterHeaderSizeField);
            RwStreamHelper.WriteFixedString(bw, model.Name, 22);
            bw.Write((ushort)0); // ModelId

            // TBounds (40 bytes)
            bw.Write(model.Bounds.Min.X);
            bw.Write(model.Bounds.Min.Y);
            bw.Write(model.Bounds.Min.Z);
            bw.Write(model.Bounds.Max.X);
            bw.Write(model.Bounds.Max.Y);
            bw.Write(model.Bounds.Max.Z);
            var center = model.Bounds.Center;
            bw.Write(center.X);
            bw.Write(center.Y);
            bw.Write(center.Z);
            bw.Write(model.BoundingRadius);

            // Counts + flags + offsets
            bw.Write((ushort)model.Spheres.Count);
            bw.Write((ushort)model.Boxes.Count);
            bw.Write((ushort)model.Faces.Count);
            bw.Write((byte)0); // lineCount
            bw.Write((byte)0); // padding
            bw.Write(flags);

            bw.Write(sphereOffset);
            bw.Write(boxOffset);
            bw.Write(lineOffset);
            bw.Write(vertexOffset);
            bw.Write(faceOffset);
            bw.Write(0u); // trianglePlaneOffset

            // COL3 shadow mesh fields
            bw.Write(hasShadow ? (uint)model.ShadowFaces.Count : 0u);
            bw.Write(shadowVertexOffset);
            bw.Write(shadowFaceOffset);

            bw.Write(bodyBytes);
            return outMs.ToArray();
        }

        private static short ToFixed(float v) => (short)Math.Max(short.MinValue, Math.Min(short.MaxValue, Math.Round(v * 128.0)));

        public static void WriteFile(string outputPath, ColModelData model)
        {
            var dir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllBytes(outputPath, Build(model));
        }
    }
}
