using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;

namespace GTA5toMTA.Core.AssettoCorsa
{
    public enum Kn5NodeClass
    {
        Dummy = 1,
        Mesh = 2,
        SkinnedMesh = 3
    }

    public sealed class Kn5Texture
    {
        public string Name { get; set; }
        public int ActiveFlag { get; set; }
        public byte[] RawBytes { get; set; }
    }

    public sealed class Kn5MaterialProperty
    {
        public string Name { get; set; }
        public float ValueA { get; set; }
        public Vector2 ValueB { get; set; }
        public Vector3 ValueC { get; set; }
        public Vector4 ValueD { get; set; }
    }

    public sealed class Kn5MaterialTextureSlot
    {
        public string SlotName { get; set; }
        public int SlotIndex { get; set; }
        public string TextureName { get; set; }
    }

    public sealed class Kn5Material
    {
        public string Name { get; set; }
        public string ShaderName { get; set; }
        public byte BlendMode { get; set; } // 0=Opaque, 1=AlphaBlend, 2=AlphaToCoverage
        public bool AlphaTested { get; set; }
        public int DepthMode { get; set; }
        public List<Kn5MaterialProperty> Properties { get; } = new List<Kn5MaterialProperty>();
        public List<Kn5MaterialTextureSlot> Textures { get; } = new List<Kn5MaterialTextureSlot>();

        public Kn5MaterialProperty FindProperty(string name) =>
            Properties.Find(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));

        public string FindTexture(params string[] preferredSlots)
        {
            if (preferredSlots != null)
            {
                foreach (var slot in preferredSlots)
                {
                    var hit = Textures.Find(t => string.Equals(t.SlotName, slot, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(t.TextureName));
                    if (hit != null) return hit.TextureName.Trim();
                }
            }
            var first = Textures.Find(t => !string.IsNullOrWhiteSpace(t.TextureName) &&
                                           !t.SlotName.Contains("Normal", StringComparison.OrdinalIgnoreCase) &&
                                           !t.SlotName.Contains("Map", StringComparison.OrdinalIgnoreCase));
            return first?.TextureName?.Trim();
        }
    }

    public struct Kn5Vertex
    {
        public Vector3 Position;
        public Vector3 Normal;
        public Vector2 Uv;
        public Vector3 Tangent;
    }

    public sealed class Kn5Node
    {
        public Kn5NodeClass NodeClass { get; set; }
        public string Name { get; set; } = "node";
        public bool Active { get; set; } = true;
        public Matrix4x4 Transform { get; set; } = Matrix4x4.Identity;

        // Mesh fields (NodeClass == Mesh or SkinnedMesh)
        public bool CastShadows { get; set; }
        public bool IsVisible { get; set; } = true;
        public bool IsTransparent { get; set; }
        public int MaterialId { get; set; } = -1;
        public int Layer { get; set; }
        public Kn5Vertex[] Vertices { get; set; } = Array.Empty<Kn5Vertex>();
        public ushort[] Indices { get; set; } = Array.Empty<ushort>();

        public List<Kn5Node> Children { get; } = new List<Kn5Node>();
    }

    public sealed class Kn5Document
    {
        public int Version { get; set; }
        public List<Kn5Texture> Textures { get; } = new List<Kn5Texture>();
        public List<Kn5Material> Materials { get; } = new List<Kn5Material>();
        public Kn5Node Root { get; set; }
    }

    /// <summary>
    /// Binary reader for Kunos Simulazioni Assetto Corsa .kn5 files (v5 and v6).
    /// </summary>
    public static class Kn5Reader
    {
        private static readonly byte[] MagicBytes = Encoding.ASCII.GetBytes("sc6969");

        public static Kn5Document ReadFile(string path)
        {
            using var fs = File.OpenRead(path);
            return Read(fs);
        }

        public static Kn5Document Read(byte[] bytes)
        {
            using var ms = new MemoryStream(bytes);
            return Read(ms);
        }

        public static Kn5Document Read(Stream stream)
        {
            if (stream == null) throw new ArgumentNullException(nameof(stream));
            using var br = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);

            byte[] magic = br.ReadBytes(6);
            if (magic.Length != 6 || !magic.AsSpan().SequenceEqual(MagicBytes))
                throw new InvalidDataException("Not a valid Assetto Corsa .kn5 file (missing 'sc6969' header).");

            int version = br.ReadInt32();
            if (version < 1 || version > 10)
                throw new InvalidDataException($"Unsupported .kn5 version: {version}.");
            if (version > 5)
                _ = br.ReadInt32(); // v6 extra header field

            var doc = new Kn5Document { Version = version };

            int texCount = br.ReadInt32();
            if (texCount < 0 || texCount > 50000)
                throw new InvalidDataException($"Invalid .kn5 texture count: {texCount}.");

            for (int i = 0; i < texCount; i++)
            {
                int activeFlag = br.ReadInt32();
                string texName = ReadKn5String(br);
                int dataLen = br.ReadInt32();
                if (dataLen < 0 || dataLen > 256 * 1024 * 1024)
                    throw new InvalidDataException($"Invalid .kn5 texture blob size ({dataLen}) for '{texName}'.");
                byte[] raw = br.ReadBytes(dataLen);
                doc.Textures.Add(new Kn5Texture { Name = texName, ActiveFlag = activeFlag, RawBytes = raw });
            }

            int matCount = br.ReadInt32();
            if (matCount < 0 || matCount > 50000)
                throw new InvalidDataException($"Invalid .kn5 material count: {matCount}.");

            for (int i = 0; i < matCount; i++)
            {
                var mat = new Kn5Material
                {
                    Name = ReadKn5String(br),
                    ShaderName = ReadKn5String(br),
                    BlendMode = br.ReadByte(),
                    AlphaTested = br.ReadByte() != 0,
                    DepthMode = br.ReadInt32()
                };

                int propCount = br.ReadInt32();
                for (int p = 0; p < propCount; p++)
                {
                    mat.Properties.Add(new Kn5MaterialProperty
                    {
                        Name = ReadKn5String(br),
                        ValueA = br.ReadSingle(),
                        ValueB = new Vector2(br.ReadSingle(), br.ReadSingle()),
                        ValueC = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle()),
                        ValueD = new Vector4(br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle())
                    });
                }

                int slotCount = br.ReadInt32();
                for (int s = 0; s < slotCount; s++)
                {
                    mat.Textures.Add(new Kn5MaterialTextureSlot
                    {
                        SlotName = ReadKn5String(br),
                        SlotIndex = br.ReadInt32(),
                        TextureName = ReadKn5String(br)
                    });
                }

                doc.Materials.Add(mat);
            }

            doc.Root = ReadNode(br);
            return doc;
        }

        private static Kn5Node ReadNode(BinaryReader br)
        {
            var nodeClass = (Kn5NodeClass)br.ReadInt32();
            string name = ReadKn5String(br);
            int childCount = br.ReadInt32();
            bool active = br.ReadByte() != 0;

            var node = new Kn5Node
            {
                NodeClass = nodeClass,
                Name = string.IsNullOrWhiteSpace(name) ? "node" : name.Trim(),
                Active = active
            };

            switch (nodeClass)
            {
                case Kn5NodeClass.Dummy:
                    node.Transform = ReadMatrix(br);
                    break;

                case Kn5NodeClass.Mesh:
                    node.CastShadows = br.ReadByte() != 0;
                    node.IsVisible = br.ReadByte() != 0;
                    node.IsTransparent = br.ReadByte() != 0;
                    ReadMeshBuffers(br, node, skinned: false);
                    node.MaterialId = br.ReadInt32();
                    node.Layer = br.ReadInt32();
                    // KN5 Mesh trailer: lodIn(4), lodOut(4), boundingSphere(16), isRenderable(1)
                    if (br.BaseStream.Position + 25 <= br.BaseStream.Length)
                        br.BaseStream.Position += 25;
                    break;

                case Kn5NodeClass.SkinnedMesh:
                    node.CastShadows = br.ReadByte() != 0;
                    node.IsVisible = br.ReadByte() != 0;
                    node.IsTransparent = br.ReadByte() != 0;
                    int boneCount = br.ReadInt32();
                    for (int b = 0; b < boneCount; b++)
                    {
                        _ = ReadKn5String(br);
                        _ = ReadMatrix(br);
                    }
                    ReadMeshBuffers(br, node, skinned: true);
                    node.MaterialId = br.ReadInt32();
                    node.Layer = br.ReadInt32();
                    break;

                default:
                    throw new InvalidDataException($"Unknown .kn5 node class {(int)nodeClass} on '{name}'.");
            }

            for (int i = 0; i < childCount; i++)
                node.Children.Add(ReadNode(br));

            return node;
        }

        private static void ReadMeshBuffers(BinaryReader br, Kn5Node node, bool skinned)
        {
            int vCount = br.ReadInt32();
            if (vCount < 0 || vCount > 2_000_000)
                throw new InvalidDataException($"Invalid .kn5 vertex count {vCount} on '{node.Name}'.");

            var verts = new Kn5Vertex[vCount];
            for (int v = 0; v < vCount; v++)
            {
                verts[v] = new Kn5Vertex
                {
                    Position = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle()),
                    Normal = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle()),
                    Uv = new Vector2(br.ReadSingle(), br.ReadSingle()),
                    Tangent = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle())
                };
                if (skinned)
                    br.BaseStream.Position += 32; // weights[4] + indices[4]
            }
            node.Vertices = verts;

            int iCount = br.ReadInt32();
            if (iCount < 0 || iCount > 6_000_000)
                throw new InvalidDataException($"Invalid .kn5 index count {iCount} on '{node.Name}'.");

            var indices = new ushort[iCount];
            for (int i = 0; i < iCount; i++)
                indices[i] = br.ReadUInt16();
            node.Indices = indices;
        }

        private static Matrix4x4 ReadMatrix(BinaryReader br) => new Matrix4x4(
            br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle(),
            br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle(),
            br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle(),
            br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle());

        private static string ReadKn5String(BinaryReader br)
        {
            int len = br.ReadInt32();
            if (len <= 0) return string.Empty;
            if (len > 32768) throw new InvalidDataException($"Invalid .kn5 string length {len}.");
            byte[] bytes = br.ReadBytes(len);
            return Encoding.UTF8.GetString(bytes);
        }

        /// <summary>
        /// Picks the primary HD vehicle .kn5 file inside a folder, ignoring collider.kn5 and _lod_b/c/d files.
        /// </summary>
        public static string PickPrimaryKn5File(string inputDir)
        {
            if (string.IsNullOrWhiteSpace(inputDir) || !Directory.Exists(inputDir))
                return null;
            var all = Directory.EnumerateFiles(inputDir, "*.kn5", SearchOption.AllDirectories).ToList();
            if (all.Count == 0) return null;

            bool IsAux(string p)
            {
                string fn = Path.GetFileNameWithoutExtension(p).ToLowerInvariant();
                return fn == "collider" || fn.Contains("collider") ||
                       fn.EndsWith("_lod_b") || fn.EndsWith("_lod_c") || fn.EndsWith("_lod_d") ||
                       fn.EndsWith("_lodb") || fn.EndsWith("_lodc") || fn.EndsWith("_lodd");
            }

            var primary = all.Where(p => !IsAux(p)).OrderByDescending(p => new FileInfo(p).Length).FirstOrDefault();
            return primary ?? all.OrderByDescending(p => new FileInfo(p).Length).FirstOrDefault();
        }
    }
}
