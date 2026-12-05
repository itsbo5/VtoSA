using System;
using System.Collections.Generic;
using System.Numerics;
using GTA5toMTA.Core.Mesh;
using GTA5toMTA.Core.RenderWare;

namespace GTA5toMTA.Core.Collision
{
    /// <summary>GTA V physics material type index of a primitive; 255 = not known.</summary>
    public struct ColPrim
    {
        public const byte UnknownType = 255;
    }

    public struct ColTri
    {
        public Vector3 A, B, C;
        public byte GtaType;
        public Vector3 Centroid => (A + B + C) / 3f;
    }

    public struct ColSphereP
    {
        public Vector3 Center;
        public float Radius;
        public byte GtaType;
    }

    public struct ColBoxP
    {
        public Vector3 Min, Max;
        public byte GtaType;
        public Vector3 Center => (Min + Max) * 0.5f;
    }

    /// <summary>
    /// Collision primitives in full float precision and any coordinate range (e.g. a map YBN in GTA V world space),
    /// before they are moved into an object's local space and quantised to COL3 (int16 / 128, +-256 m).
    /// </summary>
    public sealed class ColPrimitiveSet
    {
        public List<ColTri> Triangles { get; } = new List<ColTri>();
        public List<ColSphereP> Spheres { get; } = new List<ColSphereP>();
        public List<ColBoxP> Boxes { get; } = new List<ColBoxP>();
        public string Source { get; set; }

        public bool IsEmpty => Triangles.Count == 0 && Spheres.Count == 0 && Boxes.Count == 0;
        public int Count => Triangles.Count + Spheres.Count + Boxes.Count;

        public BoundingBox3 ComputeBounds()
        {
            var min = new Vector3(float.MaxValue); var max = new Vector3(float.MinValue);
            foreach (var t in Triangles) { min = Vector3.Min(min, Vector3.Min(t.A, Vector3.Min(t.B, t.C))); max = Vector3.Max(max, Vector3.Max(t.A, Vector3.Max(t.B, t.C))); }
            foreach (var s in Spheres) { min = Vector3.Min(min, s.Center - new Vector3(s.Radius)); max = Vector3.Max(max, s.Center + new Vector3(s.Radius)); }
            foreach (var b in Boxes) { min = Vector3.Min(min, b.Min); max = Vector3.Max(max, b.Max); }
            if (IsEmpty) min = max = Vector3.Zero;
            return new BoundingBox3 { Min = min, Max = max };
        }

        public void AddTriangle(Vector3 a, Vector3 b, Vector3 c, byte gtaType) =>
            Triangles.Add(new ColTri { A = a, B = b, C = c, GtaType = gtaType });

        /// <summary>The GTA V material types used and how many primitives use each.</summary>
        public Dictionary<byte, int> TypeHistogram()
        {
            var h = new Dictionary<byte, int>();
            void Add(byte t) => h[t] = h.TryGetValue(t, out int n) ? n + 1 : 1;
            foreach (var t in Triangles) Add(t.GtaType);
            foreach (var s in Spheres) Add(s.GtaType);
            foreach (var b in Boxes) Add(b.GtaType);
            return h;
        }
    }
}
