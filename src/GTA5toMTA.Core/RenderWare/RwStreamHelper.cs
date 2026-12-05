using System;
using System.IO;
using System.Text;

namespace GTA5toMTA.Core.RenderWare
{
    public enum RwChunkType : uint
    {
        Struct = 0x0001,
        String = 0x0002,
        Extension = 0x0003,
        Texture = 0x0006,
        Material = 0x0007,
        MaterialList = 0x0008,
        FrameList = 0x000E,
        Geometry = 0x000F,
        Clump = 0x0010,
        Atomic = 0x0014,
        TextureNative = 0x0015,
        TexDictionary = 0x0016,
        GeometryList = 0x001A,
        RightToRender = 0x001F,
        MaterialEffectsPLG = 0x0120,
        BinMeshPLG = 0x050E,
        SpecularMaterialPLG = 0x0253F2F6,
        ReflectionMaterialPLG = 0x0253F2FC,
        PipelineSetPLG = 0x0253F2F3,
        Effect2dPLG = 0x0253F2F8,
        ExtraVertColourPLG = 0x0253F2F9,
        CollisionModelPLG = 0x0253F2FA,
        FrameNamePLG = 0x0253F2FE
    }

    public readonly struct RwChunkHeader
    {
        public const uint SaVersion = 0x1803FFFF; // RenderWare 3.6.0.3 (San Andreas)

        public RwChunkType Type { get; }
        public uint Size { get; }
        public uint Version { get; }

        public RwChunkHeader(RwChunkType type, uint size, uint version = SaVersion)
        {
            Type = type;
            Size = size;
            Version = version;
        }

        public void Write(BinaryWriter bw)
        {
            bw.Write((uint)Type);
            bw.Write(Size);
            bw.Write(Version);
        }

        public static RwChunkHeader Read(BinaryReader br)
        {
            if (br.BaseStream.Position + 12 > br.BaseStream.Length)
                throw new InvalidDataException($"Unexpected EOF reading RenderWare chunk header at offset {br.BaseStream.Position}.");
            uint type = br.ReadUInt32();
            uint size = br.ReadUInt32();
            uint version = br.ReadUInt32();
            if (br.BaseStream.Position + size > br.BaseStream.Length)
                throw new InvalidDataException($"RenderWare chunk 0x{type:X} size {size} exceeds stream length at offset {br.BaseStream.Position}.");
            return new RwChunkHeader((RwChunkType)type, size, version);
        }
    }

    public static class RwStreamHelper
    {
        public static byte[] BuildChunk(RwChunkType type, Action<BinaryWriter> writePayload, uint version = RwChunkHeader.SaVersion)
        {
            using var payloadMs = new MemoryStream();
            using (var payloadBw = new BinaryWriter(payloadMs, Encoding.ASCII, leaveOpen: true))
            {
                writePayload(payloadBw);
            }
            var payload = payloadMs.ToArray();

            using var outMs = new MemoryStream(12 + payload.Length);
            using (var outBw = new BinaryWriter(outMs, Encoding.ASCII, leaveOpen: true))
            {
                new RwChunkHeader(type, (uint)payload.Length, version).Write(outBw);
                outBw.Write(payload);
            }
            return outMs.ToArray();
        }

        public static byte[] PadRwString(string value)
        {
            var raw = Encoding.ASCII.GetBytes(value ?? string.Empty);
            // At least 1 null terminator, padded to 4-byte boundary
            int total = ((raw.Length + 1 + 3) / 4) * 4;
            var buf = new byte[total];
            Buffer.BlockCopy(raw, 0, buf, 0, raw.Length);
            return buf;
        }

        public static string ReadRwString(byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0) return string.Empty;
            int len = Array.IndexOf(bytes, (byte)0);
            if (len < 0) len = bytes.Length;
            return Encoding.ASCII.GetString(bytes, 0, len);
        }

        public static string ReadFixedString(BinaryReader br, int byteCount)
        {
            var bytes = br.ReadBytes(byteCount);
            return ReadRwString(bytes);
        }

        public static void WriteFixedString(BinaryWriter bw, string value, int byteCount)
        {
            var buf = new byte[byteCount];
            if (!string.IsNullOrEmpty(value))
            {
                var raw = Encoding.ASCII.GetBytes(value);
                int copyLen = Math.Min(raw.Length, byteCount - 1);
                Buffer.BlockCopy(raw, 0, buf, 0, copyLen);
            }
            bw.Write(buf);
        }
    }
}
