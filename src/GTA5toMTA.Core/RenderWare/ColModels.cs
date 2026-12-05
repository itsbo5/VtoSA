using System.Collections.Generic;
using System.Numerics;
using GTA5toMTA.Core.Mesh;

namespace GTA5toMTA.Core.RenderWare
{
    public struct ColSurface
    {
        public byte Material;
        public byte Flag;
        public byte Brightness;
        public byte Light;

        public static ColSurface Default => new ColSurface { Material = 0, Flag = 0, Brightness = 0, Light = 0 };
    }

    public sealed class ColSphere
    {
        public Vector3 Center { get; set; }
        public float Radius { get; set; }
        public ColSurface Surface { get; set; } = ColSurface.Default;
    }

    public sealed class ColBox
    {
        public Vector3 Min { get; set; }
        public Vector3 Max { get; set; }
        public ColSurface Surface { get; set; } = ColSurface.Default;
    }

    public sealed class ColFace
    {
        public ushort A { get; set; }
        public ushort B { get; set; }
        public ushort C { get; set; }
        public byte Material { get; set; }
        public byte Light { get; set; }
    }

    public sealed class ColModelData
    {
        public string Name { get; set; } = "col";
        public BoundingBox3 Bounds { get; set; } = new BoundingBox3();
        public float BoundingRadius { get; set; }
        public List<ColSphere> Spheres { get; } = new List<ColSphere>();
        public List<ColBox> Boxes { get; } = new List<ColBox>();
        public List<Vector3> Vertices { get; } = new List<Vector3>();
        public List<ColFace> Faces { get; } = new List<ColFace>();
        /// <summary>COL3 shadow mesh (SA stencil shadows). Same vertex/face encoding as the collision mesh.</summary>
        public List<Vector3> ShadowVertices { get; } = new List<Vector3>();
        public List<ColFace> ShadowFaces { get; } = new List<ColFace>();
        /// <summary>Generated without a YBN (box, hull or render mesh); not written to the file.</summary>
        public bool IsFallback { get; set; }
    }
}
