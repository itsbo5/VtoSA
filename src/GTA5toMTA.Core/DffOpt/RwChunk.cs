using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;

namespace GTA5toMTA.Core.DffOpt
{
    /// <summary>
    /// A RenderWare chunk kept as raw bytes, or (after <see cref="Expand"/>) as a list of child chunks. Writing an
    /// unexpanded chunk gives back exactly the bytes that were read, so anything the optimizer does not touch (frames,
    /// plugins, collision, 2DFX, skin tail data) stays byte-identical.
    /// </summary>
    public sealed class RwChunk
    {
        public uint Type { get; set; }
        public uint Version { get; set; }
        /// <summary>Payload when the chunk is not expanded.</summary>
        public byte[] Data { get; set; }
        /// <summary>Children when the chunk is expanded; null otherwise.</summary>
        public List<RwChunk> Children { get; set; }

        public RwChunk(uint type, uint version, byte[] data)
        {
            Type = type;
            Version = version;
            Data = data ?? Array.Empty<byte>();
        }

        public static RwChunk Container(uint type, uint version, List<RwChunk> children)
        {
            return new RwChunk(type, version, null) { Children = children };
        }

        public int PayloadSize
        {
            get
            {
                if (Children == null) return Data.Length;
                int s = 0;
                foreach (var c in Children) s += 12 + c.PayloadSize;
                return s;
            }
        }

        public int TotalSize => 12 + PayloadSize;

        /// <summary>Parses the payload into child chunks. Throws when a child runs past the payload.</summary>
        public RwChunk Expand()
        {
            if (Children != null) return this;
            Children = ParseList(Data, 0, Data.Length, out int trailing, allowTrailingPadding: false);
            if (trailing != 0)
                throw new InvalidDataException($"Chunk 0x{Type:X} has {trailing} byte(s) that are not a chunk.");
            Data = null;
            return this;
        }

        public RwChunk Find(uint type)
        {
            if (Children == null) return null;
            foreach (var c in Children) if (c.Type == type) return c;
            return null;
        }

        /// <summary>The payload as bytes (serializes the children of an expanded chunk).</summary>
        public byte[] GetPayload()
        {
            if (Children == null) return Data;
            var buf = new byte[PayloadSize];
            int p = 0;
            foreach (var c in Children) p = c.WriteTo(buf, p);
            return buf;
        }

        public byte[] ToBytes()
        {
            var buf = new byte[TotalSize];
            WriteTo(buf, 0);
            return buf;
        }

        public int WriteTo(byte[] buf, int pos)
        {
            var span = buf.AsSpan(pos);
            BinaryPrimitives.WriteUInt32LittleEndian(span, Type);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(4), (uint)PayloadSize);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(8), Version);
            pos += 12;
            if (Children == null)
            {
                Buffer.BlockCopy(Data, 0, buf, pos, Data.Length);
                return pos + Data.Length;
            }
            foreach (var c in Children) pos = c.WriteTo(buf, pos);
            return pos;
        }

        /// <summary>
        /// Reads consecutive chunks from <paramref name="buf"/>[start..end). With <paramref name="allowTrailingPadding"/>, a
        /// zero header or fewer than 12 remaining bytes end the list (IMG sector padding); the byte count is returned in
        /// <paramref name="trailing"/>.
        /// </summary>
        public static List<RwChunk> ParseList(byte[] buf, int start, int end, out int trailing, bool allowTrailingPadding)
        {
            var list = new List<RwChunk>();
            int p = start;
            trailing = 0;
            while (p < end)
            {
                if (end - p < 12)
                {
                    if (allowTrailingPadding) { trailing = end - p; break; }
                    throw new InvalidDataException($"{end - p} stray byte(s) at offset {p}.");
                }
                uint type = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(p));
                uint size = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(p + 4));
                uint ver = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(p + 8));
                if (allowTrailingPadding && type == 0 && size == 0 && ver == 0)
                {
                    trailing = end - p;
                    break;
                }
                if ((long)p + 12 + size > end)
                    throw new InvalidDataException($"Chunk 0x{type:X} at offset {p} declares {size} bytes but only {end - p - 12} remain.");
                var data = new byte[size];
                Buffer.BlockCopy(buf, p + 12, data, 0, (int)size);
                list.Add(new RwChunk(type, ver, data));
                p += 12 + (int)size;
            }
            return list;
        }

        /// <summary>RenderWare library version (e.g. 0x36003) from a chunk version stamp.</summary>
        public static uint LibraryVersion(uint stamp)
        {
            if ((stamp & 0xFFFF0000) == 0) return stamp << 8;
            return ((stamp >> 14) & 0x3FF00) + 0x30000 | ((stamp >> 16) & 0x3F);
        }
    }

    /// <summary>Little-endian reader over a byte array with bounds checks that name what was being read.</summary>
    internal sealed class SpanReader
    {
        private readonly byte[] _buf;
        public int Pos;
        public int End;

        public SpanReader(byte[] buf, int start = 0, int end = -1)
        {
            _buf = buf;
            Pos = start;
            End = end < 0 ? buf.Length : end;
        }

        public int Remaining => End - Pos;

        private void Need(int n, string what)
        {
            if (n < 0 || Pos + n > End)
                throw new InvalidDataException($"Unexpected end of data reading {what} (need {n} byte(s), {End - Pos} left).");
        }

        public uint U32(string what = "uint32") { Need(4, what); uint v = BinaryPrimitives.ReadUInt32LittleEndian(_buf.AsSpan(Pos)); Pos += 4; return v; }
        public int I32(string what = "int32") { Need(4, what); int v = BinaryPrimitives.ReadInt32LittleEndian(_buf.AsSpan(Pos)); Pos += 4; return v; }
        public ushort U16(string what = "uint16") { Need(2, what); ushort v = BinaryPrimitives.ReadUInt16LittleEndian(_buf.AsSpan(Pos)); Pos += 2; return v; }
        public float F32(string what = "float") { Need(4, what); float v = BinaryPrimitives.ReadSingleLittleEndian(_buf.AsSpan(Pos)); Pos += 4; return v; }
        public byte U8(string what = "byte") { Need(1, what); return _buf[Pos++]; }

        public byte[] Bytes(int n, string what)
        {
            Need(n, what);
            var b = new byte[n];
            Buffer.BlockCopy(_buf, Pos, b, 0, n);
            Pos += n;
            return b;
        }
    }

    /// <summary>Little-endian writer into a growable buffer.</summary>
    internal sealed class SpanWriter
    {
        private byte[] _buf;
        public int Length { get; private set; }

        public SpanWriter(int capacity = 256) { _buf = new byte[Math.Max(16, capacity)]; }

        private Span<byte> Grow(int n)
        {
            if (Length + n > _buf.Length) Array.Resize(ref _buf, Math.Max(_buf.Length * 2, Length + n));
            var s = _buf.AsSpan(Length, n);
            Length += n;
            return s;
        }

        public void U32(uint v) => BinaryPrimitives.WriteUInt32LittleEndian(Grow(4), v);
        public void I32(int v) => BinaryPrimitives.WriteInt32LittleEndian(Grow(4), v);
        public void U16(ushort v) => BinaryPrimitives.WriteUInt16LittleEndian(Grow(2), v);
        public void F32(float v) => BinaryPrimitives.WriteSingleLittleEndian(Grow(4), v);
        public void U8(byte v) => Grow(1)[0] = v;
        public void Bytes(byte[] b) { if (b.Length > 0) b.AsSpan().CopyTo(Grow(b.Length)); }
        public void Bytes(ReadOnlySpan<byte> b) { if (b.Length > 0) b.CopyTo(Grow(b.Length)); }

        public byte[] ToArray()
        {
            var r = new byte[Length];
            Buffer.BlockCopy(_buf, 0, r, 0, Length);
            return r;
        }
    }
}
