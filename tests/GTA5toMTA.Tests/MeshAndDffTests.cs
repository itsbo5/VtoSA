using System.Collections.Generic;
using System.IO;
using GTA5toMTA.Core.Config;
using GTA5toMTA.Core.Mesh;
using GTA5toMTA.Core.RenderWare;
using Xunit;

namespace GTA5toMTA.Tests
{
    public class MeshAndDffTests
    {
        [Fact]
        public void TestCube_RoundTripsDff_WithValidHeaderBoundsAndOutwardNormals()
        {
            var cube = TestFixtures.CreateTestCube(0.5f, invertWinding: false);
            var cfg = new ConversionConfig { AllowTextureStandIns = true, ScaleFactor = 1.0f };
            var processed = MeshProcessor.Process(cube, cfg, out _);
            Assert.False(processed.WindingFlipped);

            var parts = MeshSplitter.SplitByVertexLimit(processed);
            byte[] dffBytes = DffWriter.Build(parts, "test_cube");

            using var ms = new MemoryStream(dffBytes);
            var summary = DffReader.ReadAndValidate(ms);

            Assert.Equal(RwChunkHeader.SaVersion, summary.Version);
            Assert.Equal(1, summary.GeometryCount);
            Assert.Equal(24, summary.TotalVertices);
            Assert.Equal(12, summary.TotalTriangles);
            Assert.Equal(1.0f, summary.OverallBounds.Size.X, 0.001f);
            Assert.Equal(1.0f, summary.OverallBounds.Size.Y, 0.001f);
            Assert.Equal(1.0f, summary.OverallBounds.Size.Z, 0.001f);
            Assert.Equal(1.0f, summary.Geometries[0].OutwardNormalAgreement, 0.001f);
            Assert.Equal(36, summary.Geometries[0].BinMeshTotalIndices);
            Assert.Contains("cube_diffuse", summary.Geometries[0].TextureNames);
        }

        [Fact]
        public void InvertedWindingCube_AutoFlipsWindingToMatchOutwardNormals()
        {
            var inverted = TestFixtures.CreateTestCube(1.0f, invertWinding: true);
            var cfg = new ConversionConfig { AllowTextureStandIns = true, VerifyNormals = true, AutoFlipInvertedNormals = true };

            var processed = MeshProcessor.Process(inverted, cfg, out var warnings);
            Assert.True(processed.WindingFlipped);
            Assert.NotEmpty(warnings);

            byte[] dffBytes = DffWriter.Build(new List<MeshData> { processed }, "flipped_cube");
            using var ms = new MemoryStream(dffBytes);
            var summary = DffReader.ReadAndValidate(ms);
            Assert.Equal(1.0f, summary.Geometries[0].OutwardNormalAgreement, 0.001f);
        }

        [Fact]
        public void LargeMesh_Exceeding65535Vertices_SplitsByMaterialAndPassesDffValidation()
        {
            // 270 * 270 grid = 73,441 vertices > 65535
            var large = TestFixtures.CreateLargeGridMesh(270, 270, materialCount: 2);
            Assert.True(large.Vertices.Count > MeshSplitter.MaxDffVerticesPerGeometry);

            var parts = MeshSplitter.SplitByVertexLimit(large);
            Assert.True(parts.Count >= 2);
            foreach (var p in parts)
                Assert.InRange(p.Vertices.Count, 3, MeshSplitter.MaxDffVerticesPerGeometry);

            byte[] dffBytes = DffWriter.Build(parts, "large_prop");
            using var ms = new MemoryStream(dffBytes);
            var summary = DffReader.ReadAndValidate(ms);

            Assert.Equal(parts.Count, summary.GeometryCount);
            Assert.Equal(large.Triangles.Count, summary.TotalTriangles);
            foreach (var g in summary.Geometries)
                Assert.True(g.VertexCount <= MeshSplitter.MaxDffVerticesPerGeometry);
        }

        [Fact]
        public void QemDecimator_ReducesTrianglesWithinPolyBudget()
        {
            var grid = TestFixtures.CreateLargeGridMesh(20, 20, materialCount: 2); // 800 tris
            Assert.Equal(800, grid.Triangles.Count);

            var cfg = new ConversionConfig { AllowTextureStandIns = true, PolyBudget = 200 };
            var decimated = MeshProcessor.Process(grid, cfg, out var warnings);

            Assert.True(decimated.WasDecimated);
            Assert.True(decimated.Triangles.Count <= 200);
            Assert.NotEmpty(warnings);
        }

        [Fact]
        public void VertexWelding_AndPivotBottomCenter_UpdateMeshCleanly()
        {
            var cube = TestFixtures.CreateTestCube(0.5f);
            // Duplicate every vertex once without changing geometry
            int origCount = cube.Vertices.Count;
            cube.Vertices.AddRange(cube.Vertices);
            var cfg = new ConversionConfig { AllowTextureStandIns = true,
                WeldVertices = true,
                PivotMode = PivotMode.BottomCenter
            };

            var processed = MeshProcessor.Process(cube, cfg, out _);
            Assert.Equal(origCount, processed.Vertices.Count);
            var bb = BoundingBox3.FromVertices(processed.Vertices);
            Assert.Equal(0.0f, bb.Min.Z, 0.001f);
            Assert.Equal(1.0f, bb.Max.Z, 0.001f);
        }

        [Fact]
        public void ChannelPackedMagentaVertexColorProp_DropsPrelitToPreventPinkTint()
        {
            string ydrXml = @"<?xml version=""1.0"" encoding=""UTF-8""?>
<Drawable>
 <Name>pink_mask_prop</Name>
 <BoundingSphereCenter x=""0"" y=""0"" z=""0"" />
 <BoundingSphereRadius value=""2"" />
 <BoundingBoxMin x=""-1"" y=""-1"" z=""-1"" />
 <BoundingBoxMax x=""1"" y=""1"" z=""1"" />
 <LodDistHigh value=""100"" />
 <FlagsHigh value=""1"" />
 <ShaderGroup>
  <Shaders>
   <Item>
    <Name>default</Name>
    <FileName>default.sps</FileName>
    <RenderBucket value=""0"" />
    <Parameters>
     <Item name=""DiffuseSampler"" type=""Texture""><Name>panel_tex</Name></Item>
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
     <VertexBuffer>
      <Flags value=""0"" />
      <Layout type=""GTAV1"">
       <Position />
       <Normal />
       <Colour0 />
       <TexCoord0 />
      </Layout>
      <Data>
       -1 -1 0   0 0 1  255 0 255 255   0 0
        1 -1 0   0 0 1  255 0 255 255   1 0
        0  1 0   0 0 1  255 0 255 255   0.5 1
      </Data>
     </VertexBuffer>
     <IndexBuffer><Data>0 1 2</Data></IndexBuffer>
    </Item>
   </Geometries>
  </Item>
 </DrawableModelsHigh>
</Drawable>";

            var dr = CodeWalker.GameFiles.XmlYdr.GetYdr(ydrXml).Drawable;
            var mesh = MeshExtractor.ExtractStaticMesh(dr, "pink_mask_prop", TargetLodLevel.High);
            Assert.False(mesh.HasVertexColors);

            // When processed with Day & Night lighting, neon magenta shader mask is replaced by clean balanced Day/Night lighting
            var processed = MeshProcessor.Process(mesh, new ConversionConfig { AllowTextureStandIns = true, EnableDayNightLighting = true, NightLightScale = 0.45f }, out _);
            Assert.True(processed.HasVertexColors);
            Assert.True(processed.HasNightVertexColors);
            Assert.All(processed.Vertices, v => Assert.True(v.Color.G >= 180));
        }

        [Fact]
        public void DayNightLighting_AndDffOptimization_WriteExtraVertColour_AndShrinkDffSize()
        {
            var gridUnopt = TestFixtures.CreateLargeGridMesh(30, 30, materialCount: 1);
            var processedUnopt = MeshProcessor.Process(gridUnopt, new ConversionConfig { AllowTextureStandIns = true, EnableDayNightLighting = false, OptimizeDff = false, WeldVertices = false }, out _);
            byte[] dffUnopt = DffWriter.Build(new List<MeshData> { processedUnopt }, "grid_unopt", optimizeBinMeshStrips: false);

            var gridOpt = TestFixtures.CreateLargeGridMesh(30, 30, materialCount: 1);
            var processedOpt = MeshProcessor.Process(gridOpt, new ConversionConfig { AllowTextureStandIns = true, EnableDayNightLighting = true, NightLightScale = 0.40f, OptimizeDff = true }, out _);
            byte[] dffOpt = DffWriter.Build(new List<MeshData> { processedOpt }, "grid_opt", optimizeBinMeshStrips: true);

            using var ms = new MemoryStream(dffOpt);
            var summary = DffReader.ReadAndValidate(ms);
            Assert.True(summary.Geometries[0].HasNightColors);
            Assert.NotEqual(0u, summary.Geometries[0].Flags & DffWriter.RpGeometryPrelit);
            Assert.Equal(1, summary.Geometries[0].BinMeshFlags); // compressed to triangle strip!
            Assert.True(summary.Geometries[0].BinMeshTotalIndices < summary.TotalTriangles * 3);
            Assert.True(summary.Geometries[0].Vertices[0].NightColor.R < summary.Geometries[0].Vertices[0].Color.R);
            Assert.True(dffOpt.Length < dffUnopt.Length);
        }

        [Fact]
        public void ChannelPackedGreenVertexColor_AndSpecularFallback_ClearedToWhite()
        {
            string ydrXml = @"<?xml version=""1.0"" encoding=""UTF-8""?>
<Drawable>
 <Name>green_mask_wall</Name>
 <BoundingSphereCenter x=""0"" y=""0"" z=""0"" />
 <BoundingSphereRadius value=""2"" />
 <BoundingBoxMin x=""-1"" y=""-1"" z=""-1"" />
 <BoundingBoxMax x=""1"" y=""1"" z=""1"" />
 <LodDistHigh value=""100"" />
 <FlagsHigh value=""1"" />
 <ShaderGroup>
  <Shaders>
   <Item>
    <Name>default</Name>
    <FileName>default.sps</FileName>
    <RenderBucket value=""0"" />
    <Parameters>
     <Item name=""CustomTexParam"" type=""Texture""><Name>wall_white_s</Name></Item>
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
     <VertexBuffer>
      <Flags value=""0"" />
      <Layout type=""GTAV1"">
       <Position />
       <Normal />
       <Colour0 />
       <TexCoord0 />
      </Layout>
      <Data>
       -1 -1 0   0 0 1  1 128 0 255   0 0
        1 -1 0   0 0 1  1 127 0 255   1 0
        0  1 0   0 0 1  1 129 0 255   0.5 1
      </Data>
     </VertexBuffer>
     <IndexBuffer><Data>0 1 2</Data></IndexBuffer>
    </Item>
   </Geometries>
  </Item>
 </DrawableModelsHigh>
</Drawable>";

            var dr = CodeWalker.GameFiles.XmlYdr.GetYdr(ydrXml).Drawable;
            var mesh = MeshExtractor.ExtractStaticMesh(dr, "green_mask_wall", TargetLodLevel.High);
            Assert.False(mesh.HasVertexColors);
            Assert.All(mesh.Vertices, v => Assert.Equal(255, v.Color.R));
            Assert.Null(mesh.Materials[0].DiffuseTextureName);
        }
    }
}
