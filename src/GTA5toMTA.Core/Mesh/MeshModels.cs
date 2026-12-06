using System;
using System.Collections.Generic;
using System.Numerics;

namespace GTA5toMTA.Core.Mesh
{
    public struct RgbaColor
    {
        public byte R;
        public byte G;
        public byte B;
        public byte A;

        public RgbaColor(byte r, byte g, byte b, byte a)
        {
            R = r;
            G = g;
            B = b;
            A = a;
        }

        public static RgbaColor White => new RgbaColor(255, 255, 255, 255);
    }

    public struct MeshVertex
    {
        public Vector3 Position;
        public Vector3 Normal;
        public Vector2 Uv;
        /// <summary>Second UV set (GTA V TexCoord1); only used for vehicle livery layers (DiffuseSampler2).</summary>
        public Vector2 Uv2;
        public RgbaColor Color;
        public RgbaColor NightColor;
    }

    public struct MeshTriangle
    {
        public int A;
        public int B;
        public int C;
        public int MaterialIndex;

        public MeshTriangle(int a, int b, int c, int materialIndex)
        {
            A = a;
            B = b;
            C = c;
            MaterialIndex = materialIndex;
        }
    }

    public sealed class MeshMaterial
    {
        public string Name { get; set; } = "material";
        public string DiffuseTextureName { get; set; }
        public RgbaColor DiffuseColor { get; set; } = RgbaColor.White;
        public bool HasAlpha { get; set; }
        public bool IsTwoSided { get; set; }
        public string SourceShaderName { get; set; }
        /// <summary>GTA V emissiveMultiplier shader parameter (0 = none). Used to keep glowing surfaces lit at night.</summary>
        public float EmissiveMultiplier { get; set; }
        /// <summary>GTA V DiffuseSampler2 (livery) texture drawn on UV2; turned into a decal layer after decimation.</summary>
        public string LiveryTextureName { get; set; }
        /// <summary>Vehicle material role name (diagnostics); null for non-vehicle materials.</summary>
        public string Role { get; set; }
        /// <summary>Optional SA material plugins/surface overrides; null = plain material (buildings/props).</summary>
        public SaMaterialEffects Effects { get; set; }
        /// <summary>GTA V colour parameter dropped because the material has a texture (diagnostics only).</summary>
        public RgbaColor? SourceTint { get; set; }
        /// <summary>What a GTA V decal shader draws (None for every other shader).</summary>
        public DecalKind Decal { get; set; }
        /// <summary>decal_dirt DirtDecalMask: weights of the texture's R, G, B, A that make the decal's opacity
        /// (zero = not set: alpha when the texture has it, else the grey level).</summary>
        public Vector4 DecalMask { get; set; }

        public MeshMaterial CloneShallow() => (MeshMaterial)MemberwiseClone();
    }

    /// <summary>GTA V decal shader families.</summary>
    public enum DecalKind
    {
        None,
        /// <summary>decal, normal_decal, …: the texture's colour and alpha are drawn.</summary>
        Colour,
        /// <summary>decal_dirt: the texture is an opacity mask (tyre marks, stains); the colour is dark dirt.</summary>
        Dirt,
        /// <summary>decal_normal_only / decal_shadow_only / decal_amb_only / decal_spec_only: change lighting only, draw no colour.
        /// SA cannot do that, so their triangles are left out.</summary>
        Invisible
    }

    /// <summary>SA RenderWare material extensions written by DffWriter.</summary>
    public sealed class SaMaterialEffects
    {
        public float? Ambient { get; set; }
        public float? Specular { get; set; }
        public float? Diffuse { get; set; }
        /// <summary>Reflection Material plugin (0x253F2FC) intensity.</summary>
        public float? ReflectionIntensity { get; set; }
        /// <summary>Specular Material plugin (0x253F2F6) level + texture.</summary>
        public float? SpecularLevel { get; set; }
        public string SpecularTexture { get; set; }
        /// <summary>MatFX (0x120) env-map coefficient + texture.</summary>
        public float? EnvMapCoefficient { get; set; }
        public string EnvMapTexture { get; set; }
    }

    public sealed class BoundingBox3
    {
        public Vector3 Min { get; set; }
        public Vector3 Max { get; set; }

        public Vector3 Center => (Min + Max) * 0.5f;
        public Vector3 Size => Max - Min;

        public float ComputeBoundingRadius(IReadOnlyList<MeshVertex> vertices)
        {
            if (vertices == null || vertices.Count == 0) return 0f;
            var center = Center;
            float maxDistSq = 0f;
            for (int i = 0; i < vertices.Count; i++)
            {
                float d = (vertices[i].Position - center).LengthSquared();
                if (d > maxDistSq) maxDistSq = d;
            }
            return (float)Math.Sqrt(maxDistSq);
        }

        public static BoundingBox3 FromVertices(IReadOnlyList<MeshVertex> vertices)
        {
            if (vertices == null || vertices.Count == 0)
                return new BoundingBox3 { Min = Vector3.Zero, Max = Vector3.Zero };

            var min = vertices[0].Position;
            var max = vertices[0].Position;
            for (int i = 1; i < vertices.Count; i++)
            {
                min = Vector3.Min(min, vertices[i].Position);
                max = Vector3.Max(max, vertices[i].Position);
            }
            return new BoundingBox3 { Min = min, Max = max };
        }
    }

    public sealed class MeshData
    {
        public string Name { get; set; } = "model";
        public List<MeshVertex> Vertices { get; set; } = new List<MeshVertex>();
        public List<MeshTriangle> Triangles { get; set; } = new List<MeshTriangle>();
        public List<MeshMaterial> Materials { get; set; } = new List<MeshMaterial>();
        public BoundingBox3 SourceBounds { get; set; }
        public bool HasVertexColors { get; set; }
        public bool HasNightVertexColors { get; set; }
        public bool HasNormals { get; set; }
        public bool HasTexCoords { get; set; }
        public bool WindingFlipped { get; set; }
        public bool WasDecimated { get; set; }
        public int OriginalTriangleCount { get; set; }
        public Vector3 AppliedPivotOffset { get; set; }
        /// <summary>Triangles of lighting-only GTA V decals left out at extraction (see <see cref="DecalKind.Invisible"/>).</summary>
        public int SkippedDecalTriangles { get; set; }
        /// <summary>Decal vertices moved along their normal by ConversionConfig.DecalLift.</summary>
        public int LiftedDecalVertices { get; set; }
    }
}
