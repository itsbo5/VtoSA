using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using GTA5toMTA.Core.Config;
using GTA5toMTA.Core.Pipeline;
using GTA5toMTA.Core.RenderWare;
using GTA5toMTA.Core.Vehicles;
using Xunit;

namespace GTA5toMTA.Tests
{
    /// <summary>Tests that swap Console.Out/Error run alone.</summary>
    [CollectionDefinition("Console", DisableParallelization = true)]
    public class ConsoleCollection { }

    public class VehicleProfileTests : IDisposable
    {
        private readonly string _tempRoot;

        public VehicleProfileTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), "gta5tomta_profile_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempRoot);
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempRoot, true); } catch { }
        }

        // ---------- loading rules ----------

        [Fact]
        public void PartialRole_ChangesOnlyTheGivenField()
        {
            var p = VehicleProfile.Parse("{ \"Roles\": { \"glass\": { \"Alpha\": 90 } } }");
            var glass = p.GetRole(VehicleMaterialRole.Glass);
            var def = VehicleProfile.Default.GetRole(VehicleMaterialRole.Glass);
            Assert.Equal(90, glass.Alpha);
            Assert.Equal(def.Reflection, glass.Reflection);   // stage 2 loader reset these to class defaults
            Assert.Equal(def.EnvMap, glass.EnvMap);
            Assert.Equal(def.DecimationImportance, glass.DecimationImportance);
            Assert.Equal(VehicleProfile.Default.Roles.Count, p.Roles.Count);
        }

        [Fact]
        public void ShaderRoles_GoFirst_ThenBuiltIns_OrReplaceThem()
        {
            var p = VehicleProfile.Parse("{ \"ShaderRoles\": [ { \"Match\": \"vehicle_paint1\", \"Role\": \"Paint2\" } ] }");
            Assert.Equal(VehicleProfile.Default.ShaderRoles.Count + 1, p.ShaderRoles.Count);
            Assert.Equal(VehicleMaterialRole.Paint2, p.ClassifyShader("vehicle_paint1", "vehicle_paint1.sps"));
            Assert.Equal(VehicleMaterialRole.Glass, p.ClassifyShader("vehicle_vehglass", "vehicle_vehglass.sps")); // built-ins still apply

            var r = VehicleProfile.Parse("{ \"ReplaceShaderRoles\": true, \"ShaderRoles\": [ { \"Match\": \"glass\", \"Role\": \"Glass\" } ] }");
            Assert.Single(r.ShaderRoles);
            Assert.Equal(VehicleMaterialRole.Default, r.ClassifyShader("vehicle_paint1", ""));

            // a dumped default profile does not double the rule list
            var d = VehicleProfile.Parse(VehicleProfile.Default.ToJson());
            Assert.Equal(VehicleProfile.Default.ShaderRoles.Count, d.ShaderRoles.Count);
            Assert.Equal(new[] { "Profile OK.", "No changes from the defaults." }, VehicleProfile.DescribeChanges(d));
        }

        [Fact]
        public void BoneMap_MergesAndNullRemoves()
        {
            var p = VehicleProfile.Parse("{ \"BoneMap\": { \"hood\": null, \"spoiler\": [\"boot_dummy\", \"boot_ok\"] } }");
            Assert.False(p.BoneMap.ContainsKey("hood"));
            Assert.True(p.TryMapBone("SPOILER", out var dummy, out var part)); // case-insensitive
            Assert.Equal("boot_dummy", dummy);
            Assert.Equal("boot_ok", part);
            Assert.True(p.TryMapBone("bonnet", out _, out _));                // untouched default kept
            Assert.Equal(VehicleProfile.Default.BoneMap.Count, p.BoneMap.Count);
        }

        [Fact]
        public void Errors_AreAllReportedTogether()
        {
            var ex = Assert.Throws<InvalidDataException>(() => VehicleProfile.Parse(
                "{ \"BoneMapp\": {}, \"Roles\": { \"Glas\": {}, \"Tire\": { \"Alpah\": 3, \"DecimationMinKeep\": 2 } }, " +
                "\"BoneMap\": { \"x\": [\"door_lf\", \"door_lf_ok\"] }, \"ReplaceModelId\": 9 }", "p.json"));
            Assert.StartsWith("p.json: 6 problem(s)", ex.Message);
            foreach (var s in new[] { "'BoneMapp'", "'Glas'", "'Alpah'", "DecimationMinKeep must be 0..1", "not a dummy frame name", "ReplaceModelId 9" })
                Assert.Contains(s, ex.Message);
        }

        [Theory]
        [InlineData("{ \"ShaderRoles\": [ { \"Match\": \"x\", \"Role\": \"Glasss\" } ] }", "expected a role")]
        [InlineData("{ \"Roles\": { \"Paint1\": { \"MarkerColor\": { \"R\": 300 } } } }", "expected a whole number 0..255")]
        [InlineData("{ \"Roles\": ", "not valid JSON")]
        [InlineData("[]", "must be a JSON object")]
        [InlineData("{ \"ShaderRoles\": [ { \"Match\": \"\", \"Role\": \"Glass\" } ] }", "Match is empty")]
        [InlineData("{ \"ReplaceShaderRoles\": true }", "has no ShaderRoles")]
        public void BadValues_GiveReadableErrors(string json, string expected)
        {
            var ex = Assert.Throws<InvalidDataException>(() => VehicleProfile.Parse(json));
            Assert.Contains(expected, ex.Message);
        }

        [Fact]
        public void Load_ReloadsWhenTheFileChanges_AndMissingFileIsAnError()
        {
            string path = Path.Combine(_tempRoot, "p.json");
            File.WriteAllText(path, "{ \"ReplaceModelId\": 400 }");
            Assert.Equal(400, VehicleProfile.Load(path).ReplaceModelId);
            File.WriteAllText(path, "{ \"ReplaceModelId\": 401 }");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(5));
            Assert.Equal(401, VehicleProfile.Load(path).ReplaceModelId);
            Assert.Throws<FileNotFoundException>(() => VehicleProfile.Load(Path.Combine(_tempRoot, "none.json")));
        }

        // ---------- end to end: the profile changes the written vehicle ----------

        private (string outDir, Core.Reporting.BatchReport report) ConvertTestCar(string profileJson, string name)
        {
            string inputDir = Path.Combine(_tempRoot, name + "_in");
            string outputDir = Path.Combine(_tempRoot, name + "_out");
            Directory.CreateDirectory(inputDir);
            File.WriteAllBytes(Path.Combine(inputDir, "testcar.yft"), VehicleTests.CreateSampleVehicleYftRsc7());
            File.WriteAllBytes(Path.Combine(inputDir, "testcar.ytd"), TestFixtures.CreateSampleYtdRsc7("car_body_tex", withAlpha: false));
            var cfg = new ConversionConfig { AllowTextureStandIns = true };
            if (profileJson != null)
            {
                string p = Path.Combine(_tempRoot, name + ".json");
                File.WriteAllText(p, profileJson);
                cfg.VehicleProfilePath = p;
            }
            var report = BatchConverter.Run(inputDir, outputDir, cfg, dryRun: false);
            Assert.True(report.Succeeded == 1, string.Join(" | ", report.Assets.SelectMany(a => a.Errors)));
            return (outputDir, report);
        }

        [Fact]
        public void Profile_ShaderRoleAndMarkerColours_ReachTheDff()
        {
            var (outDir, _) = ConvertTestCar(@"{
                ""ShaderRoles"": [ { ""Match"": ""vehicle_paint1"", ""Role"": ""Paint2"" } ],
                ""HeadlightLeft"": { ""R"": 250, ""G"": 170, ""B"": 5 },
                ""Roles"": { ""Glass"": { ""Alpha"": 90 } },
                ""GlassFallbackTint"": { ""R"": 10, ""G"": 20, ""B"": 30 }
            }", "roles");
            var dff = DffReader.ReadAndValidate(Path.Combine(outDir, "testcar.dff"));
            var colors = dff.Geometries.SelectMany(g => g.MaterialColors).ToList();
            Assert.Contains(colors, c => c.R == 255 && c.G == 0 && c.B == 175);       // secondary marker now
            Assert.DoesNotContain(colors, c => c.R == 60 && c.G == 255 && c.B == 0);  // no primary marker left
            Assert.Contains(colors, c => c.R == 250 && c.G == 170 && c.B == 5);       // custom headlight marker
            Assert.DoesNotContain(colors, c => c.R == 255 && c.G == 175 && c.B == 0);

            var glass = dff.Geometries.SelectMany(g => g.Materials).Where(m => m.Color.A < 255).ToList();
            Assert.NotEmpty(glass);
            Assert.All(glass, m => Assert.Equal(90, m.Color.A));

            // the missing glass texture's stand-in uses the profile tint
            var txd = TxdReader.ReadAndValidate(Path.Combine(outDir, "testcar.txd"), decodePixels: true);
            var glassTex = txd.Textures.Single(t => t.Name.Contains("glass"));
            Assert.InRange(glassTex.Rgba[0], 5, 15);
            Assert.InRange(glassTex.Rgba[1], 15, 25);
            Assert.InRange(glassTex.Rgba[2], 25, 35);
        }

        [Fact]
        public void Profile_BoneMap_MovesAPartToAnotherFrame_AndReplaceModelIdReachesLua()
        {
            var (outDir, _) = ConvertTestCar(@"{
                ""BoneMap"": { ""hood"": null, ""bonnet"": [""wing_lf_dummy"", ""wing_lf_ok""] },
                ""ReplaceModelId"": 400
            }", "bones");
            var dff = DffReader.ReadAndValidate(Path.Combine(outDir, "testcar.dff"));
            var names = dff.Frames.Select(f => f.Name).ToList();
            Assert.Contains("wing_lf_ok", names);
            Assert.Contains("wing_lf_dam", names);
            Assert.DoesNotContain("bonnet_ok", names);
            Assert.DoesNotContain("bonnet_dummy", names);
            var wing = dff.Frames.First(f => f.Name == "wing_lf_dummy");
            Assert.InRange(wing.Position.Y, 1.09f, 1.11f);    // the GTA V bonnet bone position (0, 1.1, 0.9)
            Assert.InRange(wing.Position.Z, 0.89f, 0.91f);

            string lua = File.ReadAllText(Path.Combine(outDir, "mta_testcar", "client.lua"));
            Assert.Contains("400", lua);
            Assert.DoesNotContain("579", lua);
        }

        [Fact]
        public void EditingTheProfile_InvalidatesTheCache()
        {
            string inputDir = Path.Combine(_tempRoot, "cache_in");
            string outputDir = Path.Combine(_tempRoot, "cache_out");
            Directory.CreateDirectory(inputDir);
            File.WriteAllBytes(Path.Combine(inputDir, "testcar.yft"), VehicleTests.CreateSampleVehicleYftRsc7());
            string p = Path.Combine(_tempRoot, "cache.json");
            File.WriteAllText(p, "{ \"ReplaceModelId\": 400 }");
            var cfg = new ConversionConfig { AllowTextureStandIns = true, VehicleProfilePath = p };
            Assert.Equal(1, BatchConverter.Run(inputDir, outputDir, cfg, false).Succeeded);
            Assert.Equal(1, BatchConverter.Run(inputDir, outputDir, cfg, false).CachedSkipped);
            File.WriteAllText(p, "{ \"ReplaceModelId\": 401 }");
            File.SetLastWriteTimeUtc(p, DateTime.UtcNow.AddSeconds(5));
            var third = BatchConverter.Run(inputDir, outputDir, cfg, false);
            Assert.Equal(1, third.Succeeded);
            Assert.Contains("401", File.ReadAllText(Path.Combine(outputDir, "mta_testcar", "client.lua")));
        }
    }

    public class ConfigFileTests
    {
        private static string FindRepoFile(string name)
        {
            for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            {
                string p = Path.Combine(d.FullName, name);
                if (File.Exists(p)) return p;
            }
            throw new FileNotFoundException(name);
        }

        [Fact]
        public void SampleConfig_Loads_AndEveryKeyIsKnown()
        {
            string path = FindRepoFile("config.sample.json");
            var cfg = ConversionConfig.LoadFromFile(path);
            Assert.NotNull(cfg);
        }

        [Fact]
        public void UnknownKeys_AreAllListed_WithSuggestions()
        {
            var ex = Assert.Throws<InvalidDataException>(() => ConversionConfig.Parse(
                "{ \"MaxTextureSiz\": 512, \"PolyBudget\": 100, \"threads\": 4, \"Banana\": 1 }", "c.json"));
            Assert.Contains("c.json: 3 problem(s)", ex.Message);
            Assert.Contains("'MaxTextureSiz' (did you mean 'MaxTextureSize'?)", ex.Message);
            Assert.Contains("unknown key 'Banana'", ex.Message);
            Assert.DoesNotContain("'Banana' (did you mean", ex.Message);
            Assert.Contains("'threads'", ex.Message);
        }

        [Fact]
        public void KnownKeys_AreCaseInsensitive_AndCommentsAllowed()
        {
            var cfg = ConversionConfig.Parse("{\n // comment\n \"maxtexturesize\": 512,\n \"CollisionMode\": \"YbnOnly\",\n}");
            Assert.Equal(512, cfg.MaxTextureSize);
            Assert.Equal(CollisionMode.YbnOnly, cfg.CollisionMode);
        }

        [Fact]
        public void ComputedProperties_AreNotKeys()
        {
            Assert.DoesNotContain("EffectiveThreadCount", ConversionConfig.KnownKeys());
            Assert.Contains("MaxThreads", ConversionConfig.KnownKeys());
        }

        [Theory]
        [InlineData("{ \"MaxTextureSize\": \"big\" }", "MaxTextureSize")]
        [InlineData("{ \"CollisionMode\": \"Sometimes\" }", "CollisionMode")]
        [InlineData("[1, 2]", "JSON object")]
        [InlineData("{ \"MaxTextureSize\": ", "not valid JSON")]
        public void BadValues_NameTheProblem(string json, string expected)
        {
            var ex = Assert.Throws<InvalidDataException>(() => ConversionConfig.Parse(json, "c.json"));
            Assert.Contains(expected, ex.Message);
        }
    }

    [Collection("Console")]
    public class CliTests : IDisposable
    {
        private readonly string _tempRoot;

        public CliTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), "gta5tomta_cli_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempRoot);
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempRoot, true); } catch { }
        }

        private static (int code, string stdout, string stderr) Run(params string[] args)
        {
            var oldOut = Console.Out; var oldErr = Console.Error;
            var o = new StringWriter(); var e = new StringWriter();
            Console.SetOut(o); Console.SetError(e);
            try
            {
                int code = GTA5toMTA.Cli.Program.Main(args);
                return (code, o.ToString(), e.ToString());
            }
            finally
            {
                Console.SetOut(oldOut); Console.SetError(oldErr);
            }
        }

        [Fact]
        public void DumpProfile_ThenCheckProfile_ReportsNoChanges()
        {
            string p = Path.Combine(_tempRoot, "profile.json");
            Assert.Equal(0, Run("dump-profile", p).code);
            var (code, stdout, _) = Run("check-profile", p);
            Assert.Equal(0, code);
            Assert.Contains("No changes from the defaults.", stdout);
        }

        [Fact]
        public void CheckProfile_BadFile_ExitsOneWithAllProblems()
        {
            string p = Path.Combine(_tempRoot, "bad.json");
            File.WriteAllText(p, "{ \"Rolez\": {}, \"ReplaceModelId\": 1 }");
            var (code, _, stderr) = Run("check-profile", p);
            Assert.Equal(1, code);
            Assert.Contains("2 problem(s)", stderr);
            Assert.Contains("'Rolez'", stderr);
        }

        [Fact]
        public void Convert_WithBadProfile_FailsBeforeConverting()
        {
            string input = Path.Combine(_tempRoot, "in");
            Directory.CreateDirectory(input);
            File.WriteAllBytes(Path.Combine(input, "testcar.yft"), VehicleTests.CreateSampleVehicleYftRsc7());
            string p = Path.Combine(_tempRoot, "bad.json");
            File.WriteAllText(p, "{ \"WheelMode\": \"Six\" }");
            string output = Path.Combine(_tempRoot, "out");
            var (code, _, stderr) = Run("convert", input, output, "--vehicle-profile", p);
            Assert.Equal(1, code);
            Assert.Contains("WheelMode", stderr);
            Assert.False(Directory.Exists(output));
        }

        [Fact]
        public void Convert_WithMisspelledConfigKey_FailsBeforeConverting()
        {
            string input = Path.Combine(_tempRoot, "in");
            Directory.CreateDirectory(input);
            File.WriteAllBytes(Path.Combine(input, "testcar.yft"), VehicleTests.CreateSampleVehicleYftRsc7());
            string c = Path.Combine(_tempRoot, "cfg.json");
            File.WriteAllText(c, "{ \"MaxTextureSiz\": 512 }");
            string output = Path.Combine(_tempRoot, "out");
            var (code, _, stderr) = Run("convert", input, output, "--config", c);
            Assert.Equal(1, code);
            Assert.Contains("unknown key 'MaxTextureSiz' (did you mean 'MaxTextureSize'?)", stderr);
            Assert.False(Directory.Exists(output));
        }

        [Fact]
        public void Convert_WithProfileAndOptions_Succeeds()
        {
            string input = Path.Combine(_tempRoot, "in");
            Directory.CreateDirectory(input);
            File.WriteAllBytes(Path.Combine(input, "testcar.yft"), VehicleTests.CreateSampleVehicleYftRsc7());
            string p = Path.Combine(_tempRoot, "p.json");
            File.WriteAllText(p, "{ \"ReplaceModelId\": 400 }");
            string output = Path.Combine(_tempRoot, "out");
            var (code, stdout, stderr) = Run("convert", input, output, "--vehicle-profile", p, "--threads", "1", "--decimate", "aggressive", "--no-cache", "--allow-standins");
            Assert.True(code == 0, stdout + stderr);
            Assert.Contains("Succeeded=1", stdout);
            Assert.Contains("Memory:", stdout);
            Assert.True(File.Exists(Path.Combine(output, "testcar.dff")));
        }

        [Theory]
        [InlineData("convert", "a", "b", "--bogus")]
        [InlineData("convert", "a", "b", "--threads", "x")]
        [InlineData("convert", "a", "b", "--decimate", "huge")]
        [InlineData("frobnicate")]
        public void BadArguments_ExitOne(params string[] args)
        {
            Assert.Equal(1, Run(args).code);
        }

        [Fact]
        public void Help_ListsTheStageOptions()
        {
            var (code, stdout, _) = Run("--help");
            Assert.Equal(0, code);
            foreach (var opt in new[] { "--vehicle-profile", "check-profile", "--threads", "--max-memory", "--light-presets", "--decimate", "--shared-ytd" })
                Assert.Contains(opt, stdout);
        }
    }
}
