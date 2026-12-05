using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using GTA5toMTA.Core.DffOpt;
using GTA5toMTA.Core.Textures;

namespace GTA5toMTA.Core.Vehicles
{
    /// <summary>Part 12: warning limits for <see cref="VehicleSizeReport"/> (0 = no limit).</summary>
    public sealed class VehicleSizeLimits
    {
        public int MaxTriangles { get; set; } = 150000;
        public double MaxDffMB { get; set; } = 10;
        public double MaxTxdMB { get; set; } = 16;
        /// <summary>All textures decoded to RGBA8 with their mip chains.</summary>
        public double MaxTextureMemoryMB { get; set; } = 96;
        /// <summary>Estimated video memory: textures as stored (DXT stays compressed) + vertex and index buffers.</summary>
        public double MaxGpuMB { get; set; } = 48;

        public List<string> Validate()
        {
            var e = new List<string>();
            if (MaxTriangles < 0) e.Add("SizeLimits.MaxTriangles must be >= 0");
            foreach (var (n, v) in new[] { ("MaxDffMB", MaxDffMB), ("MaxTxdMB", MaxTxdMB), ("MaxTextureMemoryMB", MaxTextureMemoryMB), ("MaxGpuMB", MaxGpuMB) })
                if (double.IsNaN(v) || v < 0) e.Add($"SizeLimits.{n} must be >= 0");
            return e;
        }
    }

    /// <summary>
    /// Part 12 streaming and size report for one converted vehicle, measured on the written files: triangles and
    /// vertices (with and without _dam copies), DFF and TXD size, texture memory decoded and as stored, and an estimate
    /// of the video memory the model takes once loaded.
    /// </summary>
    public sealed class VehicleSizeReport
    {
        public int Triangles, TrianglesWithoutDam, Vertices, Atomics, Geometries;
        public long DffBytes, TxdBytes;
        public int Textures;
        public long TextureStoredBytes, TextureDecodedBytes, VertexBufferBytes, IndexBufferBytes;
        public long GpuBytes => TextureStoredBytes + VertexBufferBytes + IndexBufferBytes;
        public List<string> Warnings { get; } = new List<string>();
        public List<string> Notes { get; } = new List<string>();

        public static double MB(long b) => b / 1048576.0;

        public static VehicleSizeReport Measure(string dffPath, string txdPath, IReadOnlyList<ConvertedTexture> textures, VehicleSizeLimits limits)
        {
            var r = new VehicleSizeReport();
            byte[] dff = File.ReadAllBytes(dffPath);
            r.DffBytes = dff.Length;
            if (!string.IsNullOrEmpty(txdPath) && File.Exists(txdPath)) r.TxdBytes = new FileInfo(txdPath).Length;
            var doc = DffDocument.Parse(dff);
            r.Atomics = doc.Atomics.Count;
            r.Geometries = doc.Geometries.Count;
            var counted = new HashSet<int>();
            foreach (var at in doc.Atomics)
            {
                var (fi, gi) = DffDocument.AtomicIndices(at);
                var g = doc.Geometries[gi];
                int tris = g.Triangles?.Count ?? 0;
                r.Triangles += tris;
                if (!(doc.Frames[fi].Name ?? "").EndsWith("_dam", StringComparison.OrdinalIgnoreCase)) r.TrianglesWithoutDam += tris;
                if (!counted.Add(gi)) continue;   // one buffer per geometry, however many atomics draw it
                int nv = g.Positions?.Length ?? 0;
                r.Vertices += nv;
                int stride = 12 + (g.Normals != null ? 12 : 0) + (g.Prelit != null ? 4 : 0) + 8 * Math.Max(1, g.UvSets.Count);
                r.VertexBufferBytes += (long)nv * stride;
                r.IndexBufferBytes += (long)tris * 3 * (nv > 65535 ? 4 : 2);
            }
            foreach (var t in textures ?? Array.Empty<ConvertedTexture>())
            {
                r.Textures++;
                r.TextureStoredBytes += t.MipLevels.Sum(m => (long)m.Length);
                long w = Math.Max(1, t.Width), h = Math.Max(1, t.Height);
                int levels = Math.Max(1, t.MipLevels.Count);
                for (int i = 0; i < levels; i++) { r.TextureDecodedBytes += w * h * 4; w = Math.Max(1, w / 2); h = Math.Max(1, h / 2); }
            }

            limits ??= new VehicleSizeLimits();
            void Over(bool over, string what) { if (over) r.Warnings.Add(what); }
            Over(limits.MaxTriangles > 0 && r.Triangles > limits.MaxTriangles, $"{r.Triangles} triangles (with _dam copies) is over the limit of {limits.MaxTriangles}");
            Over(limits.MaxDffMB > 0 && MB(r.DffBytes) > limits.MaxDffMB, $"DFF {MB(r.DffBytes):0.0} MB is over the limit of {limits.MaxDffMB} MB");
            Over(limits.MaxTxdMB > 0 && MB(r.TxdBytes) > limits.MaxTxdMB, $"TXD {MB(r.TxdBytes):0.0} MB is over the limit of {limits.MaxTxdMB} MB");
            Over(limits.MaxTextureMemoryMB > 0 && MB(r.TextureDecodedBytes) > limits.MaxTextureMemoryMB, $"textures decoded {MB(r.TextureDecodedBytes):0.0} MB is over the limit of {limits.MaxTextureMemoryMB} MB");
            Over(limits.MaxGpuMB > 0 && MB(r.GpuBytes) > limits.MaxGpuMB, $"estimated video memory {MB(r.GpuBytes):0.0} MB is over the limit of {limits.MaxGpuMB} MB");

            // Notes on MTA streaming: general facts only; nothing here was measured in game.
            if (MB(r.DffBytes + r.TxdBytes) > 8)
                r.Notes.Add($"Every client downloads the DFF and TXD ({MB(r.DffBytes + r.TxdBytes):0.0} MB together) before the resource starts; large files slow joining on slow connections.");
            if (MB(r.DffBytes) > 8)
                r.Notes.Add("engineLoadDFF parses the whole file at once on the client; a file this size is likely to cause a visible hitch when the resource starts. Measure it with the test resource (mta-test/) before relying on it.");
            if (r.Triangles > 100000)
                r.Notes.Add("SA's renderer draws every atomic of the vehicle each frame (no LODs in a converted vehicle): many such vehicles on screen cost frame time.");
            return r;
        }

        public string Summary() => string.Format(CultureInfo.InvariantCulture,
            "{0} triangles ({1} without _dam), {2} vertices in {3} geometries; DFF {4:0.00} MB, TXD {5:0.00} MB ({6} textures); textures decoded {7:0.0} MB, as stored {8:0.0} MB; vertex+index buffers {9:0.0} MB; estimated video memory {10:0.0} MB",
            Triangles, TrianglesWithoutDam, Vertices, Geometries, MB(DffBytes), MB(TxdBytes), Textures, MB(TextureDecodedBytes), MB(TextureStoredBytes),
            MB(VertexBufferBytes + IndexBufferBytes), MB(GpuBytes));
    }
}
