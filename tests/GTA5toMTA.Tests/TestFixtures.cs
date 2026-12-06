using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using BCnEncoder.Encoder;
using BCnEncoder.Shared;
using CodeWalker.GameFiles;
using CodeWalker.Utils;
using GTA5toMTA.Core.Mesh;

namespace GTA5toMTA.Tests
{
    public static class TestFixtures
    {
        public static MeshData CreateTestCube(float halfExtent = 0.5f, bool invertWinding = false, string texName = "cube_diffuse")
        {
            var mesh = new MeshData
            {
                Name = "test_cube",
                HasNormals = true,
                HasTexCoords = true,
                HasVertexColors = true,
                SourceBounds = new BoundingBox3
                {
                    Min = new Vector3(-halfExtent),
                    Max = new Vector3(halfExtent)
                }
            };
            mesh.Materials.Add(new MeshMaterial
            {
                Name = "cube_mat",
                DiffuseTextureName = texName,
                DiffuseColor = RgbaColor.White
            });

            void AddFace(Vector3 n, Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3)
            {
                int b = mesh.Vertices.Count;
                mesh.Vertices.Add(new MeshVertex { Position = p0, Normal = n, Uv = new Vector2(0, 0), Color = RgbaColor.White });
                mesh.Vertices.Add(new MeshVertex { Position = p1, Normal = n, Uv = new Vector2(1, 0), Color = RgbaColor.White });
                mesh.Vertices.Add(new MeshVertex { Position = p2, Normal = n, Uv = new Vector2(1, 1), Color = RgbaColor.White });
                mesh.Vertices.Add(new MeshVertex { Position = p3, Normal = n, Uv = new Vector2(0, 1), Color = RgbaColor.White });

                if (!invertWinding)
                {
                    mesh.Triangles.Add(new MeshTriangle(b + 0, b + 1, b + 2, 0));
                    mesh.Triangles.Add(new MeshTriangle(b + 0, b + 2, b + 3, 0));
                }
                else
                {
                    mesh.Triangles.Add(new MeshTriangle(b + 0, b + 2, b + 1, 0));
                    mesh.Triangles.Add(new MeshTriangle(b + 0, b + 3, b + 2, 0));
                }
            }

            float h = halfExtent;
            // CCW outward faces in right-handed Z-up
            AddFace(new Vector3(0, 0, 1), new Vector3(-h, -h, h), new Vector3(h, -h, h), new Vector3(h, h, h), new Vector3(-h, h, h));
            AddFace(new Vector3(0, 0, -1), new Vector3(-h, h, -h), new Vector3(h, h, -h), new Vector3(h, -h, -h), new Vector3(-h, -h, -h));
            AddFace(new Vector3(1, 0, 0), new Vector3(h, -h, -h), new Vector3(h, h, -h), new Vector3(h, h, h), new Vector3(h, -h, h));
            AddFace(new Vector3(-1, 0, 0), new Vector3(-h, h, -h), new Vector3(-h, -h, -h), new Vector3(-h, -h, h), new Vector3(-h, h, h));
            AddFace(new Vector3(0, 1, 0), new Vector3(h, h, -h), new Vector3(-h, h, -h), new Vector3(-h, h, h), new Vector3(h, h, h));
            AddFace(new Vector3(0, -1, 0), new Vector3(-h, -h, -h), new Vector3(h, -h, -h), new Vector3(h, -h, h), new Vector3(-h, -h, h));

            mesh.OriginalTriangleCount = mesh.Triangles.Count;
            return mesh;
        }

        public static MeshData CreateLargeGridMesh(int gridX, int gridY, int materialCount = 2)
        {
            var mesh = new MeshData
            {
                Name = "large_grid",
                HasNormals = true,
                HasTexCoords = true
            };
            for (int m = 0; m < materialCount; m++)
                mesh.Materials.Add(new MeshMaterial { Name = $"mat_{m}", DiffuseTextureName = $"tex_{m}" });

            for (int y = 0; y <= gridY; y++)
            {
                for (int x = 0; x <= gridX; x++)
                {
                    mesh.Vertices.Add(new MeshVertex
                    {
                        Position = new Vector3(x * 0.1f, y * 0.1f, (float)Math.Sin(x * 0.2) * 0.2f),
                        Normal = Vector3.UnitZ,
                        Uv = new Vector2((float)x / gridX, (float)y / gridY),
                        Color = RgbaColor.White
                    });
                }
            }

            int stride = gridX + 1;
            for (int y = 0; y < gridY; y++)
            {
                for (int x = 0; x < gridX; x++)
                {
                    int i00 = y * stride + x;
                    int i10 = i00 + 1;
                    int i01 = i00 + stride;
                    int i11 = i01 + 1;
                    int mat = (y * materialCount) / gridY;
                    mesh.Triangles.Add(new MeshTriangle(i00, i10, i11, mat));
                    mesh.Triangles.Add(new MeshTriangle(i00, i11, i01, mat));
                }
            }
            mesh.SourceBounds = BoundingBox3.FromVertices(mesh.Vertices);
            mesh.OriginalTriangleCount = mesh.Triangles.Count;
            return mesh;
        }

        public static byte[] CreateRgbaChecker(int width, int height, byte alpha)
        {
            var rgba = new byte[width * height * 4];
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    bool white = ((x / 8) + (y / 8)) % 2 == 0;
                    int idx = (y * width + x) * 4;
                    rgba[idx + 0] = white ? (byte)220 : (byte)40;
                    rgba[idx + 1] = white ? (byte)180 : (byte)90;
                    rgba[idx + 2] = white ? (byte)60 : (byte)200;
                    rgba[idx + 3] = alpha;
                }
            }
            return rgba;
        }

        public static byte[] CreateSampleYtdRsc7(string texName = "Prop_Long_Texture_Name_Exceeding_31_Characters_Test", bool withAlpha = false, bool useBc7 = false)
        {
            int w = 64, h = 64;
            byte[] rgba = CreateRgbaChecker(w, h, withAlpha ? (byte)160 : (byte)255);
            var format = useBc7 ? CompressionFormat.Bc7 : (withAlpha ? CompressionFormat.Bc3 : CompressionFormat.Bc1);
            var encoder = new BcEncoder
            {
                OutputOptions =
                {
                    GenerateMipMaps = false,
                    Format = format,
                    Quality = CompressionQuality.Fast
                }
            };
            using var ddsMs = new MemoryStream();
            var dds = encoder.EncodeToDds(rgba, w, h, PixelFormat.Rgba32);
            dds.Write(ddsMs);
            var cwTex = DDSIO.GetTexture(ddsMs.ToArray());
            cwTex.Name = texName;
            cwTex.NameHash = JenkHash.GenHash(texName.ToLowerInvariant());

            var dict = new TextureDictionary
            {
                Textures = new ResourcePointerList64<Texture> { data_items = new[] { cwTex } },
                TextureNameHashes = new ResourceSimpleList64_uint { data_items = new[] { cwTex.NameHash } }
            };
            var ytd = new YtdFile { TextureDict = dict };
            return ytd.Save();
        }

        public static byte[] CreateSampleCubeYdrRsc7(string textureRefName = "Prop_Long_Texture_Name_Exceeding_31_Characters_Test", string lightsXml = null,
            string shaderName = "default", string extraParamsXml = null)
        {
            var cube = CreateTestCube(0.5f, invertWinding: false, texName: textureRefName);
            var sbVerts = new StringBuilder();
            for (int i = 0; i < cube.Vertices.Count; i++)
            {
                var v = cube.Vertices[i];
                sbVerts.AppendLine(
                    $"    {v.Position.X:F4} {v.Position.Y:F4} {v.Position.Z:F4}   {v.Normal.X:F4} {v.Normal.Y:F4} {v.Normal.Z:F4}   255 255 255 255   {v.Uv.X:F4} {v.Uv.Y:F4}");
            }
            var sbIdx = new StringBuilder();
            foreach (var t in cube.Triangles)
                sbIdx.AppendLine($"    {t.A} {t.B} {t.C}");

            string xml = $@"<?xml version=""1.0"" encoding=""UTF-8""?>
<Drawable>
 <Name>prop_test_cube</Name>
 <BoundingSphereCenter x=""0"" y=""0"" z=""0"" />
 <BoundingSphereRadius value=""0.866025"" />
 <BoundingBoxMin x=""-0.5"" y=""-0.5"" z=""-0.5"" />
 <BoundingBoxMax x=""0.5"" y=""0.5"" z=""0.5"" />
 <LodDistHigh value=""100"" />
 <LodDistMed value=""200"" />
 <LodDistLow value=""300"" />
 <LodDistVlow value=""400"" />
 <FlagsHigh value=""1"" />
 <FlagsMed value=""0"" />
 <FlagsLow value=""0"" />
 <FlagsVlow value=""0"" />
 <ShaderGroup>
  <Shaders>
   <Item>
    <Name>{shaderName}</Name>
    <FileName>{shaderName}.sps</FileName>
    <RenderBucket value=""0"" />
    <Parameters>
     <Item name=""DiffuseSampler"" type=""Texture"">
      <Name>{textureRefName}</Name>
     </Item>
     <Item name=""matDiffuseColor"" type=""Vector"" x=""1"" y=""1"" z=""1"" w=""1"" />
{extraParamsXml ?? string.Empty}
    </Parameters>
   </Item>
  </Shaders>
 </ShaderGroup>
 <DrawableModelsHigh>
  <Item>
   <RenderMask value=""255"" />
   <Flags value=""0"" />
   <HasSkin value=""0"" />
   <BoneIndex value=""0"" />
   <Geometries>
    <Item>
     <ShaderIndex value=""0"" />
     <BoundingBoxMin x=""-0.5"" y=""-0.5"" z=""-0.5"" />
     <BoundingBoxMax x=""0.5"" y=""0.5"" z=""0.5"" />
     <VertexBuffer>
      <Flags value=""89"" />
      <Layout type=""GTAV1"">
       <Position>Float3</Position>
       <Normal>Float3</Normal>
       <Colour0>Colour</Colour0>
       <TexCoord0>Float2</TexCoord0>
      </Layout>
      <Data>
{sbVerts}
      </Data>
     </VertexBuffer>
     <IndexBuffer>
      <Data>
{sbIdx}
      </Data>
     </IndexBuffer>
    </Item>
   </Geometries>
  </Item>
 </DrawableModelsHigh>
{lightsXml ?? string.Empty}
</Drawable>";

            var ydr = XmlYdr.GetYdr(xml);
            return ydr.Save();
        }

        /// <summary>Converted output files, excluding the copies inside the generated MTA resource folder(s).</summary>
        public static string[] ConvertedFiles(string outputDir, string pattern) =>
            System.IO.Directory.GetFiles(outputDir, pattern, System.IO.SearchOption.AllDirectories)
                .Where(f => !System.IO.Path.GetDirectoryName(f).EndsWith("_mta", System.StringComparison.OrdinalIgnoreCase))
                .ToArray();

        public static byte[] CreateSampleYbnRsc7()
        {
            string xml = @"<?xml version=""1.0"" encoding=""UTF-8""?>
<BoundsFile>
 <Bounds type=""Composite"">
  <BoxMin x=""-0.5"" y=""-0.5"" z=""-0.5"" />
  <BoxMax x=""0.5"" y=""0.5"" z=""0.5"" />
  <BoxCenter x=""0"" y=""0"" z=""0"" />
  <SphereCenter x=""0"" y=""0"" z=""0"" />
  <SphereRadius value=""0.866025"" />
  <Margin value=""0.005"" />
  <Children>
   <Item type=""Box"">
    <BoxMin x=""-0.5"" y=""-0.5"" z=""-0.5"" />
    <BoxMax x=""0.5"" y=""0.5"" z=""0.5"" />
    <BoxCenter x=""0"" y=""0"" z=""0"" />
    <SphereCenter x=""0"" y=""0"" z=""0"" />
    <SphereRadius value=""0.866025"" />
    <Margin value=""0.005"" />
    <CompositeTransform>
     1 0 0 0
     0 1 0 0
     0 0 1 0
     0 0 0 1
    </CompositeTransform>
   </Item>
  </Children>
 </Bounds>
</BoundsFile>";

            var ybn = XmlYbn.GetYbn(xml);
            return ybn.Save();
        }
    }
}
