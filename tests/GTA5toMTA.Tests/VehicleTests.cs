using System;
using System.IO;
using System.Linq;
using CodeWalker.GameFiles;
using GTA5toMTA.Core.Config;
using GTA5toMTA.Core.Mesh;
using GTA5toMTA.Core.Pipeline;
using GTA5toMTA.Core.RenderWare;
using GTA5toMTA.Core.Reporting;
using GTA5toMTA.Core.Vehicles;
using SharpDX;
using Xunit;

namespace GTA5toMTA.Tests
{
    public class VehicleTests : IDisposable
    {
        private readonly string _tempRoot;

        public VehicleTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), "gta5tomta_veh_tests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempRoot);
        }

        public void Dispose()
        {
            try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        [Fact]
        public void VehicleYft_ConvertsWithSaDummies_PaintAndLightColors_2dfx_AndEmbeddedCol3()
        {
            string inputDir = Path.Combine(_tempRoot, "veh_in");
            string outputDir = Path.Combine(_tempRoot, "veh_out");
            Directory.CreateDirectory(inputDir);

            byte[] vehYft = CreateSampleVehicleYftRsc7();
            File.WriteAllBytes(Path.Combine(inputDir, "testcar.yft"), vehYft);
            File.WriteAllBytes(Path.Combine(inputDir, "testcar.ytd"), TestFixtures.CreateSampleYtdRsc7("car_body_tex", withAlpha: false));

            var report = BatchConverter.Run(inputDir, outputDir, new ConversionConfig { AllowTextureStandIns = true }, dryRun: false);
            Assert.True(report.Succeeded == 1, "conversion failed: " + string.Join(" | ", report.Assets.SelectMany(a => a.Errors)));
            Assert.Equal(0, report.Failed);

            var asset = report.Assets[0];
            Assert.True(asset.IsVehicle);
            Assert.True(asset.SelfCheckPassed);
            Assert.True(asset.HasEmbeddedCollision);
            Assert.True(asset.Light2dfxCount >= 2);

            string dffPath = Path.Combine(outputDir, "testcar.dff");
            var dff = DffReader.ReadAndValidate(dffPath);
            var frameNames = dff.Frames.Select(f => f.Name).ToList();

            // Verify GTA SA vehicle dummy hierarchy
            Assert.Contains("chassis_dummy", frameNames);
            Assert.Contains("chassis", frameNames);
            Assert.Contains("wheel_lf_dummy", frameNames);
            Assert.Contains("wheel_rf_dummy", frameNames);
            Assert.Contains("wheel", frameNames);
            Assert.Contains("wheel_lb_dummy", frameNames);
            Assert.Contains("wheel_rb_dummy", frameNames);
            Assert.Contains("door_lf_dummy", frameNames);
            Assert.Contains("door_lf_ok", frameNames);
            Assert.Contains("bonnet_dummy", frameNames);
            Assert.Contains("bonnet_ok", frameNames);
            Assert.Contains("boot_dummy", frameNames);
            Assert.Contains("boot_ok", frameNames);
            Assert.Contains("headlights", frameNames);
            Assert.Contains("taillights", frameNames);
            // headlights2/taillights2 are SA's SECONDARY light pair, not the other side; SA mirrors the main pair.
            Assert.DoesNotContain("headlights2", frameNames);
            Assert.DoesNotContain("taillights2", frameNames);
            Assert.True(dff.Frames.First(f => f.Name == "headlights").Position.X > 0f);
            // Panels get a *_dam twin (SA shows it when damaged; without it the panel disappears)
            Assert.Contains("door_lf_dam", frameNames);
            Assert.Contains("bonnet_dam", frameNames);
            // Door hinge = the GTA V bone position (no forced outward X offset)
            var doorDummy = dff.Frames.First(f => f.Name == "door_lf_dummy");
            Assert.InRange(doorDummy.Position.X, -0.801f, -0.799f);
            Assert.InRange(doorDummy.Position.Y, 0.499f, 0.501f);
            Assert.Contains("exhaust", frameNames);
            Assert.Contains("ped_frontseat", frameNames);

            // Verify GTA SA primary paint (60,255,0) & headlight/taillight material colors
            var allColors = dff.Geometries.SelectMany(g => g.MaterialColors).ToList();
            Assert.Contains(allColors, c => c.R == 60 && c.G == 255 && c.B == 0);   // Primary Paint
            Assert.Contains(allColors, c => c.R == 255 && c.G == 175 && c.B == 0);  // Headlight LF
            Assert.Contains(allColors, c => c.R == 0 && c.G == 255 && c.B == 200);  // Headlight RF
            Assert.Contains(allColors, c => c.R == 185 && c.G == 255 && c.B == 0);  // Taillight LR
            Assert.Contains(allColors, c => c.R == 255 && c.G == 60 && c.B == 0);   // Taillight RR

            // Verify embedded COL3 & standalone .col fit tightly inside vehicle envelope
            Assert.True(dff.HasEmbeddedCollision);
            Assert.NotNull(dff.EmbeddedCollision);
            Assert.True(dff.EmbeddedCollision.Bounds.Size.X <= 2.3f);
            Assert.True(dff.EmbeddedCollision.Bounds.Size.Y <= 4.9f);
            Assert.True(dff.EmbeddedCollision.Bounds.Size.Z <= 1.9f);

            // SA vehicle collision layout (as in a working SA car): CAR-surface spheres tagged with damage pieces,
            // above the wheel centres' floor, plus a closed shadow mesh (COL3 flag 0x10).
            var col = dff.EmbeddedCollision;
            Assert.True(col.Spheres.Count >= 4, $"{col.Spheres.Count} spheres");
            Assert.All(col.Spheres, s => Assert.Equal(VehicleCollisionBuilder.SurfaceCar, s.Surface.Material));
            Assert.True(col.ShadowFaceCount >= 4);
            Assert.True((col.Flags & 16u) != 0);
            Assert.All(col.FaceMaterials.Keys, m => Assert.Equal(VehicleCollisionBuilder.SurfaceCar, m));
            if (frameNames.Contains("door_lf_ok"))
                Assert.Contains(col.Spheres, s => s.Surface.Flag == VehicleCollisionBuilder.PieceIds["door_lf"]);
            Assert.Contains(asset.Logs, l => l.Contains("[QC pass] collision"));

            // GTA SA ped_frontseat stores +X (passenger) so driver spawns at -X behind steering wheel
            var frontSeat = dff.Frames.First(f => f.Name == "ped_frontseat");
            Assert.True(frontSeat.Position.X > 0.1f);
            // Vehicles must have NO prelit / night colours (prelit near-white = the blown-out white body bug)
            Assert.All(dff.Geometries, g => Assert.Equal(0u, g.Flags & DffWriter.RpGeometryPrelit));
            Assert.All(dff.Geometries, g => Assert.False(g.HasNightColors));
            Assert.All(dff.Geometries, g => Assert.NotEqual(0u, g.Flags & DffWriter.RpGeometryNormals));
            Assert.All(dff.Geometries, g => Assert.NotEqual(0u, g.Flags & DffWriter.RpGeometryModulateMaterialColor));

            // SA vehicle plugins: MatFX atomic flag + RightToRender(MatFX) on every atomic, reflection/specular on every material
            Assert.All(dff.Atomics, a => Assert.True(a.HasMatFxFlag));
            Assert.All(dff.Atomics, a => Assert.Equal(0x120u, a.RightToRenderPlugin));
            var mats = dff.Geometries.SelectMany(g => g.Materials).ToList();
            Assert.All(mats, m => Assert.NotNull(m.ReflectionIntensity));
            Assert.All(mats, m => Assert.Equal("vehiclespecdot64", m.SpecularTexture));
            var paint = mats.First(m => m.Color.R == 60 && m.Color.G == 255 && m.Color.B == 0);
            Assert.NotNull(paint.EnvMapCoefficient);
            Assert.Equal("vehicleenvmap128", paint.EnvMapTexture);

            // Glass: own atomic, translucent material, never shares a geometry with the opaque paint
            var glassGeoms = dff.Geometries.Where(g => g.Materials.Any(m => m.Color.A < 255)).ToList();
            Assert.NotEmpty(glassGeoms);
            Assert.All(glassGeoms, g => Assert.All(g.Materials, m => Assert.True(m.Color.A < 255 || m.TextureName != null)));
            Assert.DoesNotContain(glassGeoms, g => g.Materials.Any(m => m.Color.R == 60 && m.Color.G == 255 && m.Color.B == 0));

            Assert.True(File.Exists(Path.Combine(outputDir, "testcar.col")));
            Assert.True(File.Exists(Path.Combine(outputDir, "testcar.txd")));
            Assert.True(File.Exists(Path.Combine(outputDir, "testcar.vehicle-report.json")));
            Assert.True(File.Exists(Path.Combine(outputDir, "mta_testcar", "client.lua")));
            Assert.True(File.Exists(Path.Combine(outputDir, "mta_testcar", "testcar.dff")));
            Assert.Contains(asset.Logs, l => l.StartsWith("[QC pass] no-prelit"));
            Assert.Contains(asset.Logs, l => l.StartsWith("[QC pass] glass-alpha"));
            Assert.Contains(asset.Logs, l => l.StartsWith("[QC pass] texture-names"));
        }

        [Fact]
        public void BoundBvhInsideComposite_AppliesChildTransformOnceWithoutDoubling()
        {
            var composite = new BoundComposite();
            var bvh = new BoundBVH
            {
                CenterGeom = SharpDX.Vector3.Zero,
                Transform = SharpDX.Matrix.Translation(2f, 3f, 1f),
                Vertices = new[]
                {
                    new SharpDX.Vector3(-0.5f, -0.5f, -0.5f),
                    new SharpDX.Vector3( 0.5f, -0.5f, -0.5f),
                    new SharpDX.Vector3( 0.0f,  0.5f,  0.5f)
                }
            };
            var tri = new BoundPolygonTriangle { Owner = bvh, vertIndex1 = 0, vertIndex2 = 1, vertIndex3 = 2 };
            bvh.Polygons = new BoundPolygon[] { tri };
            composite.Children = new ResourcePointerArray64<Bounds> { data_items = new Bounds[] { bvh } };
            composite.ChildrenTransformation1 = new[]
            {
                new Matrix4F_s(SharpDX.Matrix.Translation(2f, 3f, 1f))
            };

            var col = GTA5toMTA.Core.Collision.ColConverter.ConvertFromBounds(composite, "comp_bvh", 1f);
            Assert.Equal(3, col.Vertices.Count);
            // Center of (-0.5..0.5) translated ONCE by (2, 3, 1) -> [1.5..2.5], NOT [3.5..4.5]
            Assert.InRange(col.Bounds.Center.X, 1.9f, 2.1f);
            Assert.InRange(col.Bounds.Center.Y, 2.9f, 3.1f);
            Assert.InRange(col.Bounds.Center.Z, 0.9f, 1.1f);
        }

        /// <summary>
        /// Turns the body shader into a livery paint (vehicle_paint3 + DiffuseSampler2) and gives the body geometry a
        /// second UV set whose U is mirrored (1 - u), so the test can tell UV2 from UV1.
        /// </summary>
        private static string AddLiveryToBodyXml(string xml)
        {
            xml = xml.Replace("<Name>vehicle_paint1</Name>\n    <FileName>vehicle_paint1.sps</FileName>",
                              "<Name>vehicle_paint3</Name>\n    <FileName>vehicle_paint3.sps</FileName>")
                     .Replace("<Name>vehicle_paint1</Name>\r\n    <FileName>vehicle_paint1.sps</FileName>",
                              "<Name>vehicle_paint3</Name>\r\n    <FileName>vehicle_paint3.sps</FileName>");
            int shaderAt = xml.IndexOf("vehicle_paint3.sps", StringComparison.Ordinal);
            int paramAt = xml.IndexOf("<Item name=\"DiffuseSampler\"", shaderAt, StringComparison.Ordinal);
            xml = xml.Insert(paramAt, "<Item name=\"DiffuseSampler2\" type=\"Texture\"><Name>testcar_sign</Name></Item>\n     ");

            int bodyAt = xml.IndexOf("<ShaderIndex value=\"0\" />", StringComparison.Ordinal);
            int flagsAt = xml.IndexOf("<Flags value=\"89\" />", bodyAt, StringComparison.Ordinal);
            xml = xml.Remove(flagsAt, "<Flags value=\"89\" />".Length).Insert(flagsAt, "<Flags value=\"217\" />");
            const string uv0 = "<TexCoord0>Float2</TexCoord0>";
            int layoutAt = xml.IndexOf(uv0, bodyAt, StringComparison.Ordinal);
            xml = xml.Insert(layoutAt + uv0.Length, "<TexCoord1>Float2</TexCoord1>");
            int dataAt = xml.IndexOf("<Data>", layoutAt, StringComparison.Ordinal) + "<Data>".Length;
            int dataEnd = xml.IndexOf("</Data>", dataAt, StringComparison.Ordinal);
            var lines = xml.Substring(dataAt, dataEnd - dataAt).Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                var parts = lines[i].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 12) continue;
                float u = float.Parse(parts[10], System.Globalization.CultureInfo.InvariantCulture);
                lines[i] = lines[i].TrimEnd('\r') + $"   {(1f - u).ToString(System.Globalization.CultureInfo.InvariantCulture)} {parts[11].TrimEnd('\r')}";
            }
            return xml.Substring(0, dataAt) + string.Join("\n", lines) + xml.Substring(dataEnd);
        }

        [Fact]
        public void VehicleLivery_DiffuseSampler2_BecomesDecalLayerOnUv2()
        {
            string inputDir = Path.Combine(_tempRoot, "liv_in");
            string outputDir = Path.Combine(_tempRoot, "liv_out");
            Directory.CreateDirectory(inputDir);
            File.WriteAllBytes(Path.Combine(inputDir, "testcar.yft"), CreateSampleVehicleYftRsc7(withLivery: true));
            File.WriteAllBytes(Path.Combine(inputDir, "testcar.ytd"), TestFixtures.CreateSampleYtdRsc7("car_body_tex", withAlpha: false));

            var report = BatchConverter.Run(inputDir, outputDir, new ConversionConfig { AllowTextureStandIns = true }, dryRun: false);
            Assert.True(report.Succeeded == 1, "conversion failed: " + string.Join(" | ", report.Assets.SelectMany(a => a.Errors)));
            var asset = report.Assets[0];
            Assert.Contains(asset.Logs, l => l.StartsWith("Livery: added ") && l.Contains("decal triangle"));

            var dff = DffReader.ReadAndValidate(Path.Combine(outputDir, "testcar.dff"));
            var mats = dff.Geometries.SelectMany(g => g.Materials).ToList();
            Assert.Contains(mats, m => m.TextureName == "car_body_tex");   // base paint keeps its own texture
            Assert.Contains(mats, m => m.TextureName == "testcar_sign");   // livery layer
            // The livery layer sits in its own (translucent) geometry, not mixed into the opaque body.
            var liveryGeom = dff.Geometries.First(g => g.Materials.Any(m => m.TextureName == "testcar_sign"));
            Assert.DoesNotContain(liveryGeom.Materials, m => m.TextureName == "car_body_tex");
        }

        internal static byte[] CreateSampleVehicleYftRsc7(bool withLivery = false, bool withoutLights = false)
        {
            // Build a valid FragType via XmlYdr + FragType wrapper
            string bodyXml = @"<?xml version=""1.0"" encoding=""UTF-8""?>
<Drawable>
 <Name>testcar</Name>
 <BoundingSphereCenter x=""0"" y=""0"" z=""0.6"" />
 <BoundingSphereRadius value=""2.5"" />
 <BoundingBoxMin x=""-0.9"" y=""-2.2"" z=""0"" />
 <BoundingBoxMax x=""0.9"" y=""2.2"" z=""1.4"" />
 <LodDistHigh value=""100"" />
 <FlagsHigh value=""1"" />
 <ShaderGroup>
  <Shaders>
   <Item>
    <Name>vehicle_paint1</Name>
    <FileName>vehicle_paint1.sps</FileName>
    <RenderBucket value=""0"" />
    <Parameters>
     <Item name=""DiffuseSampler"" type=""Texture""><Name>car_body_tex</Name></Item>
    </Parameters>
   </Item>
   <Item>
    <Name>vehicle_lightsemissive</Name>
    <FileName>vehicle_lightsemissive.sps</FileName>
    <RenderBucket value=""0"" />
    <Parameters>
     <Item name=""DiffuseSampler"" type=""Texture""><Name>car_body_tex</Name></Item>
    </Parameters>
   </Item>
   <Item>
    <Name>vehicle_vehglass</Name>
    <FileName>vehicle_vehglass.sps</FileName>
    <RenderBucket value=""1"" />
    <Parameters>
     <Item name=""DiffuseSampler"" type=""Texture""><Name>vehicle_generic_glasswindows2</Name></Item>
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
     <ShaderIndex value=""2"" />
     <BoundingBoxMin x=""-0.7"" y=""1.0"" z=""1.0"" />
     <BoundingBoxMax x=""0.7"" y=""1.0"" z=""1.3"" />
     <VertexBuffer>
      <Flags value=""89"" />
      <Layout type=""GTAV1"">
       <Position>Float3</Position><Normal>Float3</Normal><Colour0>Colour</Colour0><TexCoord0>Float2</TexCoord0>
      </Layout>
      <Data>
       -0.7 1.0 1.0   0 1 0   255 255 255 255   0 0
        0.7 1.0 1.0   0 1 0   255 255 255 255   1 0
        0.7 1.0 1.3   0 1 0   255 255 255 255   1 1
       -0.7 1.0 1.3   0 1 0   255 255 255 255   0 1
      </Data>
     </VertexBuffer>
     <IndexBuffer>
      <Data>
       0 1 2  0 2 3
      </Data>
     </IndexBuffer>
    </Item>
    <Item>
     <ShaderIndex value=""0"" />
     <BoundingBoxMin x=""-0.8"" y=""-2.0"" z=""0.3"" />
     <BoundingBoxMax x=""0.8"" y=""2.0"" z=""1.3"" />
     <VertexBuffer>
      <Flags value=""89"" />
      <Layout type=""GTAV1"">
       <Position>Float3</Position><Normal>Float3</Normal><Colour0>Colour</Colour0><TexCoord0>Float2</TexCoord0>
      </Layout>
      <Data>
       -0.8 -2.0 0.3   0 0 -1   255 255 255 255   0 0
        0.8 -2.0 0.3   0 0 -1   255 255 255 255   1 0
        0.8  2.0 0.3   0 0 -1   255 255 255 255   1 1
       -0.8  2.0 0.3   0 0 -1   255 255 255 255   0 1
       -0.8 -2.0 1.3   0 0  1   255 255 255 255   0 0
        0.8 -2.0 1.3   0 0  1   255 255 255 255   1 0
        0.8  2.0 1.3   0 0  1   255 255 255 255   1 1
       -0.8  2.0 1.3   0 0  1   255 255 255 255   0 1
      </Data>
     </VertexBuffer>
     <IndexBuffer>
      <Data>
       0 2 1  0 3 2
       4 5 6  4 6 7
      </Data>
     </IndexBuffer>
    </Item>
    <Item>
     <ShaderIndex value=""1"" />
     <BoundingBoxMin x=""-0.8"" y=""-2.1"" z=""0.6"" />
     <BoundingBoxMax x=""0.8"" y=""2.1"" z=""0.8"" />
     <VertexBuffer>
      <Flags value=""89"" />
      <Layout type=""GTAV1"">
       <Position>Float3</Position><Normal>Float3</Normal><Colour0>Colour</Colour0><TexCoord0>Float2</TexCoord0>
      </Layout>
      <Data>
       -0.7  2.1 0.6   0 1 0   255 255 255 255   0 0
       -0.5  2.1 0.6   0 1 0   255 255 255 255   1 0
       -0.6  2.1 0.8   0 1 0   255 255 255 255   0.5 1
        0.5  2.1 0.6   0 1 0   255 255 255 255   0 0
        0.7  2.1 0.6   0 1 0   255 255 255 255   1 0
        0.6  2.1 0.8   0 1 0   255 255 255 255   0.5 1
       -0.7 -2.1 0.6   0 -1 0  255 255 255 255   0 0
       -0.5 -2.1 0.6   0 -1 0  255 255 255 255   1 0
       -0.6 -2.1 0.8   0 -1 0  255 255 255 255   0.5 1
        0.5 -2.1 0.6   0 -1 0  255 255 255 255   0 0
        0.7 -2.1 0.6   0 -1 0  255 255 255 255   1 0
        0.6 -2.1 0.8   0 -1 0  255 255 255 255   0.5 1
      </Data>
     </VertexBuffer>
     <IndexBuffer>
      <Data>
       0 1 2
       3 4 5
       6 8 7
       9 11 10
      </Data>
     </IndexBuffer>
    </Item>
   </Geometries>
  </Item>
 </DrawableModelsHigh>
</Drawable>";

            if (withLivery) bodyXml = AddLiveryToBodyXml(bodyXml);
            if (withoutLights) bodyXml = bodyXml.Replace("vehicle_lightsemissive", "vehicle_mesh");
            var baseDr = XmlYdr.GetYdr(bodyXml).Drawable;
            string subXml = @"<?xml version=""1.0"" encoding=""UTF-8""?>
<Drawable>
 <Name>part</Name>
 <BoundingSphereCenter x=""0"" y=""0"" z=""0"" />
 <BoundingSphereRadius value=""0.5"" />
 <BoundingBoxMin x=""-0.3"" y=""-0.3"" z=""-0.3"" />
 <BoundingBoxMax x=""0.3"" y=""0.3"" z=""0.3"" />
 <LodDistHigh value=""100"" />
 <FlagsHigh value=""1"" />
 <ShaderGroup>
  <Shaders>
   <Item>
    <Name>vehicle_paint1</Name>
    <FileName>vehicle_paint1.sps</FileName>
    <RenderBucket value=""0"" />
    <Parameters>
     <Item name=""DiffuseSampler"" type=""Texture""><Name>car_body_tex</Name></Item>
    </Parameters>
   </Item>
  </Shaders>
 </ShaderGroup>
 <DrawableModelsHigh>
  <Item>
   <RenderMask value=""255"" /><Flags value=""0"" /><HasSkin value=""0"" /><BoneIndex value=""0"" />
   <Geometries>
    <Item>
     <ShaderIndex value=""0"" />
     <VertexBuffer>
      <Flags value=""89"" />
      <Layout type=""GTAV1""><Position>Float3</Position><Normal>Float3</Normal><Colour0>Colour</Colour0><TexCoord0>Float2</TexCoord0></Layout>
      <Data>
       -0.3 -0.3 -0.3  0 0 -1  255 255 255 255  0 0
        0.3 -0.3 -0.3  0 0 -1  255 255 255 255  1 0
        0.3  0.3 -0.3  0 0 -1  255 255 255 255  1 1
       -0.3 -0.3  0.3  0 0  1  255 255 255 255  0 0
        0.3  0.3  0.3  0 0  1  255 255 255 255  1 1
        0.3 -0.3  0.3  0 0  1  255 255 255 255  1 0
      </Data>
     </VertexBuffer>
     <IndexBuffer><Data>0 1 2  3 4 5</Data></IndexBuffer>
    </Item>
   </Geometries>
  </Item>
 </DrawableModelsHigh>
</Drawable>";
            var subDr = XmlYdr.GetYdr(subXml).Drawable;

            FragDrawable MakeSubDrawable(string name)
            {
                var d = new FragDrawable
                {
                    Name = name,
                    ShaderGroup = subDr.ShaderGroup,
                    DrawableModels = subDr.DrawableModels,
                    AllModels = subDr.AllModels,
                    BoundingBoxMin = new Vector3(-0.3f),
                    BoundingBoxMax = new Vector3(0.3f),
                    BoundingCenter = Vector3.Zero,
                    BoundingSphereRadius = 0.5f,
                    LodDistHigh = 100f
                };
                return d;
            }

            Bone MakeBone(short idx, short parent, string name, ushort tag, Vector3 pos) => new Bone
            {
                Index = idx,
                Index2 = idx,
                ParentIndex = parent,
                Name = name,
                Tag = tag,
                Translation = pos,
                Rotation = Quaternion.Identity,
                Scale = Vector3.One
            };

            var bones = new[]
            {
                MakeBone(0, -1, "chassis", 0, Vector3.Zero),
                MakeBone(1, 0, "wheel_lf", 101, new Vector3(-0.85f, 1.3f, 0.35f)),
                MakeBone(2, 0, "wheel_rf", 102, new Vector3(0.85f, 1.3f, 0.35f)),
                MakeBone(3, 0, "wheel_lr", 103, new Vector3(-0.85f, -1.3f, 0.35f)),
                MakeBone(4, 0, "wheel_rr", 104, new Vector3(0.85f, -1.3f, 0.35f)),
                MakeBone(5, 0, "door_dside_f", 105, new Vector3(-0.8f, 0.5f, 0.6f)),
                MakeBone(6, 0, "bonnet", 106, new Vector3(0f, 1.1f, 0.9f)),
                MakeBone(7, 0, "boot", 107, new Vector3(0f, -1.3f, 0.9f)),
                MakeBone(8, 0, "headlight_l", 108, new Vector3(-0.6f, 2.1f, 0.7f)),
                MakeBone(9, 0, "headlight_r", 109, new Vector3(0.6f, 2.1f, 0.7f)),
                MakeBone(10, 0, "taillight_l", 110, new Vector3(-0.6f, -2.1f, 0.7f)),
                MakeBone(11, 0, "taillight_r", 111, new Vector3(0.6f, -2.1f, 0.7f)),
                MakeBone(12, 0, "exhaust", 112, new Vector3(-0.4f, -2.15f, 0.25f)),
                MakeBone(13, 0, "seat_dside_f", 113, new Vector3(-0.4f, 0.0f, 0.6f))
            };

            var skel = new Skeleton
            {
                Bones = new SkeletonBonesBlock { Items = bones }
            };
            skel.BuildIndices();
            skel.BuildBoneTags();
            skel.AssignBoneParents();
            skel.BuildTransformations();
            skel.BuildBonesMap();

            var fragDr = new FragDrawable
            {
                Name = "testcar",
                Skeleton = skel,
                ShaderGroup = baseDr.ShaderGroup,
                DrawableModels = baseDr.DrawableModels,
                AllModels = baseDr.AllModels,
                BoundingBoxMin = new Vector3(-0.9f, -2.2f, 0f),
                BoundingBoxMax = new Vector3(0.9f, 2.2f, 1.4f),
                BoundingCenter = new Vector3(0f, 0f, 0.7f),
                BoundingSphereRadius = 2.5f,
                LodDistHigh = 100f
            };

            var groups = new[]
            {
                new FragPhysTypeGroup { Name = new FragPhysNameStruct_s("wheel_rf") },
                new FragPhysTypeGroup { Name = new FragPhysNameStruct_s("door_dside_f") },
                new FragPhysTypeGroup { Name = new FragPhysNameStruct_s("bonnet") },
                new FragPhysTypeGroup { Name = new FragPhysNameStruct_s("boot") }
            };

            var children = new[]
            {
                new FragPhysTypeChild { BoneTag = 102, GroupIndex = 0, Group = groups[0], Drawable1 = MakeSubDrawable("wheel_rf") },
                new FragPhysTypeChild { BoneTag = 105, GroupIndex = 1, Group = groups[1], Drawable1 = MakeSubDrawable("door_dside_f") },
                new FragPhysTypeChild { BoneTag = 106, GroupIndex = 2, Group = groups[2], Drawable1 = MakeSubDrawable("bonnet") },
                new FragPhysTypeChild { BoneTag = 107, GroupIndex = 3, Group = groups[3], Drawable1 = MakeSubDrawable("boot") }
            };

            var physLod = new FragPhysicsLOD
            {
                Groups = new ResourcePointerArray64<FragPhysTypeGroup> { data_items = groups },
                GroupNames = new FragPhysGroupNamesBlock
                {
                    Groups = groups,
                    data_items = groups.Select(g => g.Name).ToArray()
                },
                Children = new ResourcePointerArray64<FragPhysTypeChild> { data_items = children },
                Archetype1 = new FragPhysArchetype
                {
                    Name = "testcar",
                    Bound = new BoundBox
                    {
                        BoxMin = new Vector3(-0.9f, -2.2f, 0f),
                        BoxMax = new Vector3(0.9f, 2.2f, 1.4f),
                        SphereCenter = new Vector3(0f, 0f, 0.7f),
                        SphereRadius = 2.5f
                    }
                }
            };

            var lights = new[]
            {
                new LightAttributes { Position = new Vector3(-0.6f, 2.1f, 0.7f), ColorR = 255, ColorG = 240, ColorB = 200, CoronaSize = 0.6f, Falloff = 8f },
                new LightAttributes { Position = new Vector3(0.6f, 2.1f, 0.7f), ColorR = 255, ColorG = 240, ColorB = 200, CoronaSize = 0.6f, Falloff = 8f },
                new LightAttributes { Position = new Vector3(-0.6f, -2.1f, 0.7f), ColorR = 255, ColorG = 20, ColorB = 20, CoronaSize = 0.45f, Falloff = 4f }
            };

            var frag = new FragType
            {
                Name = "testcar",
                BoundingSphereCenter = new Vector3(0f, 0f, 0.7f),
                BoundingSphereRadius = 2.5f,
                Drawable = fragDr,
                PhysicsLODGroup = new FragPhysicsLODGroup { PhysicsLOD1 = physLod },
                LightAttributes = new ResourceSimpleList64<LightAttributes> { data_items = lights },
                Cloths = new ResourcePointerList64<EnvironmentCloth>(),
                FileVFT = 1079456040
            };
            frag.AssignChildrenSkeletonsAndBounds();
            frag.AssignChildrenShaders();

            var yft = new YftFile { Fragment = frag };
            return yft.Save();
        }
    }
}
