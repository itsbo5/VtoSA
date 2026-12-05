using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using GTA5toMTA.Core.Mesh;

namespace GTA5toMTA.Core.Vehicles
{
    /// <summary>SA material role assigned to a GTA V vehicle shader.</summary>
    public enum VehicleMaterialRole
    {
        Default,
        Paint1,
        Paint2,
        Paint3,
        Paint4,
        Chrome,
        Glass,
        Tire,
        Interior,
        Lights,
        Decal,
        Plate,
        Dash
    }

    public enum VehicleWheelMode
    {
        /// <summary>One "wheel" atomic under wheel_rf_dummy; SA clones it to the other dummies (stock SA layout).</summary>
        CloneSingle,
        /// <summary>A "wheel" atomic under each wheel dummy (for custom loaders; stock SA ignores the extra copies).</summary>
        ExplicitFour
    }

    public sealed class ShaderRoleRule
    {
        /// <summary>Case-insensitive substring matched against "shaderName fileName".</summary>
        public string Match { get; set; }
        public VehicleMaterialRole Role { get; set; }
    }

    public sealed class RgbaSetting
    {
        public byte R { get; set; }
        public byte G { get; set; }
        public byte B { get; set; }
        public byte A { get; set; } = 255;

        public RgbaSetting() { }
        public RgbaSetting(byte r, byte g, byte b, byte a = 255) { R = r; G = g; B = b; A = a; }
        public RgbaColor ToColor() => new RgbaColor(R, G, B, A);
    }

    /// <summary>How a role is written to the DFF material (colour, alpha, SA material plugins).</summary>
    public sealed class RoleSettings
    {
        /// <summary>Fixed material colour (SA paint/light marker). Null = white.</summary>
        public RgbaSetting MarkerColor { get; set; }
        /// <summary>Material alpha (255 = opaque). For glass: used when the texture itself has no alpha.</summary>
        public byte Alpha { get; set; } = 255;
        /// <summary>Drop the GTA V diffuse texture when it is a generic/utility placeholder (paint layers).</summary>
        public bool ClearGenericTexture { get; set; }
        /// <summary>Reflection Material plugin (0x253F2FC) intensity; null = no chunk.</summary>
        public float? Reflection { get; set; }
        /// <summary>Specular Material plugin (0x253F2F6) level; null = no chunk.</summary>
        public float? Specular { get; set; }
        /// <summary>MatFX env-map coefficient; null = no env map.</summary>
        public float? EnvMap { get; set; }
        /// <summary>Protect mask: decimation never moves vertices of this role (lights, plates, badges keep their outline).</summary>
        public bool LockGeometry { get; set; }
        /// <summary>Decimation cost multiplier: below 1 is simplified first (hidden interior), above 1 last.</summary>
        public float DecimationImportance { get; set; } = 1f;
        /// <summary>Minimum fraction of this role's triangles kept by decimation (0 = none).</summary>
        public float DecimationMinKeep { get; set; }
    }

    /// <summary>
    /// Tunable vehicle mapping tables (load with --vehicle-profile file.json). Every field has an SA-correct default;
    /// a JSON profile only needs the keys it overrides.
    /// </summary>
    public sealed class VehicleProfile
    {
        public List<ShaderRoleRule> ShaderRoles { get; set; } = new List<ShaderRoleRule>
        {
            // Order matters: first match wins.
            new ShaderRoleRule { Match = "vehglass", Role = VehicleMaterialRole.Glass },
            new ShaderRoleRule { Match = "vehicle_tire", Role = VehicleMaterialRole.Tire },
            new ShaderRoleRule { Match = "licenseplate", Role = VehicleMaterialRole.Plate },
            new ShaderRoleRule { Match = "lightsemissive", Role = VehicleMaterialRole.Lights },
            new ShaderRoleRule { Match = "vehicle_lights", Role = VehicleMaterialRole.Lights },
            new ShaderRoleRule { Match = "dash_emissive", Role = VehicleMaterialRole.Dash },
            new ShaderRoleRule { Match = "vehicle_paint2", Role = VehicleMaterialRole.Paint2 },
            new ShaderRoleRule { Match = "vehicle_paint3", Role = VehicleMaterialRole.Paint3 },
            new ShaderRoleRule { Match = "vehicle_paint4", Role = VehicleMaterialRole.Paint4 },
            new ShaderRoleRule { Match = "vehicle_paint", Role = VehicleMaterialRole.Paint1 },
            new ShaderRoleRule { Match = "chrome", Role = VehicleMaterialRole.Chrome },
            new ShaderRoleRule { Match = "vehicle_decal", Role = VehicleMaterialRole.Decal },
            new ShaderRoleRule { Match = "vehicle_badges", Role = VehicleMaterialRole.Decal },
            new ShaderRoleRule { Match = "vehicle_interior", Role = VehicleMaterialRole.Interior },
            new ShaderRoleRule { Match = "vehicle_mesh", Role = VehicleMaterialRole.Default },
            new ShaderRoleRule { Match = "vehicle_detail", Role = VehicleMaterialRole.Default }
        };

        /// <summary>
        /// Role settings. Marker colours are the SA ones: primary 60,255,0; secondary 255,0,175;
        /// tertiary 0,255,255; quaternary 255,0,255. Light markers are assigned per quadrant (see LightMarkers).
        /// Reflection/specular/env values are the ones stock SA cars use (measured on landstal.dff and sultan.dff from
        /// gta3.img): paint env 1.0 / reflection 0.08-0.09 / specular 0.2-0.3; interior, tyres and plastics reflection 0;
        /// glass env 0.5 / reflection 0.09; 0.5 reflection only on chrome. Every role keeps a Reflection chunk, as stock.
        /// (Before Part 8 every role used 0.5, copied from a community Land Cruiser model: that is the "chrome car" look.)
        /// </summary>
        public Dictionary<VehicleMaterialRole, RoleSettings> Roles { get; set; } = new Dictionary<VehicleMaterialRole, RoleSettings>
        {
            [VehicleMaterialRole.Default] = new RoleSettings { Reflection = 0f, Specular = 0.1f },
            [VehicleMaterialRole.Paint1] = new RoleSettings { MarkerColor = new RgbaSetting(60, 255, 0), ClearGenericTexture = true, Reflection = 0.09f, Specular = 0.2f, EnvMap = 1f },
            [VehicleMaterialRole.Paint2] = new RoleSettings { MarkerColor = new RgbaSetting(255, 0, 175), ClearGenericTexture = true, Reflection = 0.09f, Specular = 0.2f, EnvMap = 1f },
            [VehicleMaterialRole.Paint3] = new RoleSettings { MarkerColor = new RgbaSetting(0, 255, 255), ClearGenericTexture = true, Reflection = 0.09f, Specular = 0.2f, EnvMap = 1f },
            [VehicleMaterialRole.Paint4] = new RoleSettings { MarkerColor = new RgbaSetting(255, 0, 255), ClearGenericTexture = true, Reflection = 0.09f, Specular = 0.2f, EnvMap = 1f },
            [VehicleMaterialRole.Chrome] = new RoleSettings { Reflection = 0.5f, Specular = 0.3f, EnvMap = 1f },
            [VehicleMaterialRole.Glass] = new RoleSettings { Alpha = 110, Reflection = 0.09f, Specular = 0.3f, EnvMap = 0.5f },
            [VehicleMaterialRole.Tire] = new RoleSettings { Reflection = 0f, Specular = 0.1f },
            [VehicleMaterialRole.Interior] = new RoleSettings { Reflection = 0f, Specular = 0.1f },
            [VehicleMaterialRole.Lights] = new RoleSettings { Reflection = 0.08f, Specular = 0.2f, EnvMap = 0.5f },
            [VehicleMaterialRole.Decal] = new RoleSettings { Reflection = 0.09f, Specular = 0.2f, LockGeometry = true },
            [VehicleMaterialRole.Plate] = new RoleSettings { Reflection = 0f, Specular = 0.1f, LockGeometry = true },
            [VehicleMaterialRole.Dash] = new RoleSettings { Reflection = 0f, Specular = 0.1f, LockGeometry = true }
        };

        /// <summary>Largest Reflection allowed on light lenses (Lights role); higher values are a profile error.</summary>
        public float MaxLensReflection { get; set; } = 0.1f;
        /// <summary>Normals more than this far from their smooth surface normal are replaced (degrees).</summary>
        public float NormalReplaceAngle { get; set; } = NormalRepair.DefaultReplaceAngle;
        /// <summary>Faces meeting at a sharper angle than this keep a hard edge in the smooth reference normal (degrees).</summary>
        public float NormalHardEdgeAngle { get; set; } = NormalRepair.DefaultHardEdgeAngle;
        /// <summary>QC fails when more than this share of the written normals still point into the surface (percent).</summary>
        public float MaxFlippedNormalsPercent { get; set; } = 0.5f;

        /// <summary>SA light material markers by quadrant (front/rear, left/right of the car).</summary>
        public RgbaSetting HeadlightLeft { get; set; } = new RgbaSetting(255, 175, 0);
        public RgbaSetting HeadlightRight { get; set; } = new RgbaSetting(0, 255, 200);
        public RgbaSetting TaillightLeft { get; set; } = new RgbaSetting(185, 255, 0);
        public RgbaSetting TaillightRight { get; set; } = new RgbaSetting(255, 60, 0);

        /// <summary>GTA V bone name -> [SA dummy, SA part]. Bones not listed inherit from their parent bone; the root is chassis.</summary>
        public Dictionary<string, string[]> BoneMap { get; set; } = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["door_dside_f"] = new[] { "door_lf_dummy", "door_lf_ok" },
            ["door_lf"] = new[] { "door_lf_dummy", "door_lf_ok" },
            ["door_front_l"] = new[] { "door_lf_dummy", "door_lf_ok" },
            ["door_pside_f"] = new[] { "door_rf_dummy", "door_rf_ok" },
            ["door_rf"] = new[] { "door_rf_dummy", "door_rf_ok" },
            ["door_front_r"] = new[] { "door_rf_dummy", "door_rf_ok" },
            ["door_dside_r"] = new[] { "door_lr_dummy", "door_lr_ok" },
            ["door_lr"] = new[] { "door_lr_dummy", "door_lr_ok" },
            ["door_rear_l"] = new[] { "door_lr_dummy", "door_lr_ok" },
            ["door_pside_r"] = new[] { "door_rr_dummy", "door_rr_ok" },
            ["door_rr"] = new[] { "door_rr_dummy", "door_rr_ok" },
            ["door_rear_r"] = new[] { "door_rr_dummy", "door_rr_ok" },
            ["bump_front"] = new[] { "bump_front_dummy", "bump_front_ok" },
            ["bump_rear"] = new[] { "bump_rear_dummy", "bump_rear_ok" },
            ["bonnet"] = new[] { "bonnet_dummy", "bonnet_ok" },
            ["hood"] = new[] { "bonnet_dummy", "bonnet_ok" },
            ["boot"] = new[] { "boot_dummy", "boot_ok" },
            ["trunk"] = new[] { "boot_dummy", "boot_ok" },
            ["bumper_f"] = new[] { "bump_front_dummy", "bump_front_ok" },
            ["bumper_r"] = new[] { "bump_rear_dummy", "bump_rear_ok" },
            ["windscreen"] = new[] { "windscreen_dummy", "windscreen_ok" },
            ["windscreen_f"] = new[] { "windscreen_dummy", "windscreen_ok" },
            ["wing_lf"] = new[] { "wing_lf_dummy", "wing_lf_ok" },
            ["wing_rf"] = new[] { "wing_rf_dummy", "wing_rf_ok" }
        };

        public VehicleWheelMode WheelMode { get; set; } = VehicleWheelMode.CloneSingle;
        /// <summary>Write a *_dam copy of each *_ok panel (SA shows _dam when the panel is damaged; without it the panel vanishes).</summary>
        public bool EmitDamageParts { get; set; } = true;
        /// <summary>Material surface properties (ambient, specular, diffuse). Reference SA vehicle: 0.45 / 1.0 / 1.0.</summary>
        public float SurfaceAmbient { get; set; } = 0.45f;
        public float SurfaceSpecular { get; set; } = 1.0f;
        public float SurfaceDiffuse { get; set; } = 1.0f;
        /// <summary>Env-map texture (SA vehicle.txd) and specular texture names written into the material plugins.</summary>
        public string EnvMapTexture { get; set; } = "vehicleenvmap128";
        public string SpecularTexture { get; set; } = "vehiclespecdot64";
        /// <summary>Tint used when a glass texture is missing (opaque texture; transparency comes from the Glass role alpha).</summary>
        public RgbaSetting GlassFallbackTint { get; set; } = new RgbaSetting(62, 72, 82);
        /// <summary>MTA model id the generated Lua loader replaces (579 = Huntley).</summary>
        public int ReplaceModelId { get; set; } = 579;
        /// <summary>Crash damage: damaged (_dam) meshes, panels split from the body, MTA runtime thresholds.</summary>
        public DamageSettings Damage { get; set; } = new DamageSettings();
        /// <summary>Part 12: simplification categories, error limits and the _dam share (used when a triangle target is set).</summary>
        public SimplifySettings Simplify { get; set; } = new SimplifySettings();

        public RoleSettings GetRole(VehicleMaterialRole role) =>
            Roles != null && Roles.TryGetValue(role, out var s) && s != null
                ? s
                : (Roles != null && Roles.TryGetValue(VehicleMaterialRole.Default, out var d) && d != null ? d : new RoleSettings());

        public VehicleMaterialRole ClassifyShader(string shaderName, string fileName)
        {
            string combined = $"{shaderName} {fileName}".ToLowerInvariant();
            if (ShaderRoles != null)
            {
                foreach (var rule in ShaderRoles)
                {
                    if (!string.IsNullOrEmpty(rule?.Match) && combined.Contains(rule.Match.ToLowerInvariant()))
                        return rule.Role;
                }
            }
            return VehicleMaterialRole.Default;
        }

        public bool TryMapBone(string boneName, out string dummyName, out string partName)
        {
            dummyName = partName = null;
            if (string.IsNullOrWhiteSpace(boneName) || BoneMap == null) return false;
            if (BoneMap.TryGetValue(boneName.Trim(), out var pair) && pair != null && pair.Length >= 2)
            {
                dummyName = pair[0];
                partName = pair[1];
                return true;
            }
            return false;
        }

        /// <summary>
        /// Profile files only: true = the file's ShaderRoles replace the built-in list; false (default) = they are
        /// checked first and the built-in rules still catch everything else.
        /// </summary>
        public bool ReplaceShaderRoles { get; set; }

        private static readonly ConcurrentDictionary<string, (DateTime Stamp, VehicleProfile Profile)> Cache =
            new ConcurrentDictionary<string, (DateTime, VehicleProfile)>(StringComparer.OrdinalIgnoreCase);

        public static VehicleProfile Default { get; } = new VehicleProfile();

        /// <summary>
        /// Loads a profile JSON (cached until the file changes); null/empty path returns the defaults.
        /// The file is merged onto the defaults key by key: objects (Roles, one role, a colour, BoneMap) are merged,
        /// so <c>{"Roles":{"Glass":{"Alpha":90}}}</c> changes only the glass alpha. ShaderRoles are put in front of the
        /// built-in rules (or replace them with ReplaceShaderRoles). A BoneMap entry set to null removes that bone.
        /// Unknown keys, unknown roles and out-of-range values are errors (all reported at once).
        /// </summary>
        public static VehicleProfile Load(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return Default;
            string full = Path.GetFullPath(path);
            if (!File.Exists(full)) throw new FileNotFoundException($"Vehicle profile not found: {full}", full);
            var stamp = File.GetLastWriteTimeUtc(full);
            if (Cache.TryGetValue(full, out var hit) && hit.Stamp == stamp) return hit.Profile;
            var profile = Parse(File.ReadAllText(full), full);
            Cache[full] = (stamp, profile);
            return profile;
        }

        /// <summary>Parses profile JSON text (see <see cref="Load"/>). <paramref name="sourceName"/> is used in error messages.</summary>
        public static VehicleProfile Parse(string json, string sourceName = "profile")
        {
            var docOptions = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
            System.Text.Json.Nodes.JsonNode userNode;
            try
            {
                userNode = System.Text.Json.Nodes.JsonNode.Parse(json, documentOptions: docOptions);
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException($"{sourceName}: not valid JSON ({ex.Message})", ex);
            }
            if (!(userNode is System.Text.Json.Nodes.JsonObject user))
                throw new InvalidDataException($"{sourceName}: the profile must be a JSON object.");

            var errors = new List<string>();
            var merged = System.Text.Json.Nodes.JsonNode.Parse(Default.ToJson()).AsObject();
            foreach (var kv in user)
            {
                if (string.Equals(kv.Key, nameof(ReplaceShaderRoles), StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                string key = FindKey(merged, kv.Key);
                if (key == null)
                {
                    errors.Add($"unknown key '{kv.Key}' (known: {string.Join(", ", merged.Select(p => p.Key))})");
                    continue;
                }
                if (key == nameof(ShaderRoles))
                {
                    if (!(kv.Value is System.Text.Json.Nodes.JsonArray rules)) { errors.Add("ShaderRoles must be an array of {\"Match\": ..., \"Role\": ...}"); continue; }
                    var list = new System.Text.Json.Nodes.JsonArray();
                    foreach (var r in rules) list.Add(r?.DeepClone());
                    if (!IsTrue(user, nameof(ReplaceShaderRoles)))
                    {
                        // built-in rules follow, minus exact repeats (a dumped default profile stays at 16 rules)
                        var seen = new HashSet<string>(rules.Select(RuleKey), StringComparer.OrdinalIgnoreCase);
                        foreach (var r in merged[key].AsArray())
                            if (seen.Add(RuleKey(r))) list.Add(r?.DeepClone());
                    }
                    merged[key] = list;
                    continue;
                }
                var value = kv.Value;
                if (key == nameof(Roles) && value is System.Text.Json.Nodes.JsonObject roles)
                {
                    var known = new System.Text.Json.Nodes.JsonObject();
                    foreach (var rk in roles)
                    {
                        if (Enum.TryParse<VehicleMaterialRole>(rk.Key, true, out var role) && Enum.IsDefined(typeof(VehicleMaterialRole), role))
                            known[role.ToString()] = rk.Value?.DeepClone();
                        else
                            errors.Add($"Roles: unknown role '{rk.Key}' (known: {string.Join(", ", Enum.GetNames(typeof(VehicleMaterialRole)))})");
                    }
                    value = known;
                }
                MergeInto(merged, key, value, key, errors);
            }
            if (IsTrue(user, nameof(ReplaceShaderRoles)) && !user.Any(p => string.Equals(p.Key, nameof(ShaderRoles), StringComparison.OrdinalIgnoreCase)))
                errors.Add("ReplaceShaderRoles is true but the profile has no ShaderRoles");

            // Deserialize even after key errors (unknown keys were skipped), so range problems are reported too.
            VehicleProfile profile = null;
            {
                var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                options.Converters.Add(new JsonStringEnumConverter());
                try
                {
                    profile = merged.Deserialize<VehicleProfile>(options);
                }
                catch (JsonException ex)
                {
                    errors.Add($"bad value at {ex.Path}: {ExplainJsonError(ex.Message)}");
                }
                catch (Exception ex) when (ex is InvalidOperationException || ex is FormatException || ex is OverflowException)
                {
                    errors.Add(ex.Message);
                }
            }
            if (profile != null)
            {
                profile.BoneMap = new Dictionary<string, string[]>(profile.BoneMap ?? new Dictionary<string, string[]>(), StringComparer.OrdinalIgnoreCase);
                if (profile.Damage?.Intensity != null)
                    profile.Damage.Intensity = new Dictionary<string, float>(profile.Damage.Intensity, StringComparer.OrdinalIgnoreCase);
                errors.AddRange(profile.Validate());
            }
            if (errors.Count > 0)
                throw new InvalidDataException($"{sourceName}: {errors.Count} problem(s):" + Environment.NewLine + "  - " + string.Join(Environment.NewLine + "  - ", errors));
            return profile;
        }

        private static string ExplainJsonError(string message)
        {
            const string marker = "could not be converted to ";
            int i = message.IndexOf(marker, StringComparison.Ordinal);
            if (i < 0) return message;
            string type = message.Substring(i + marker.Length);
            int end = type.IndexOf(". Path", StringComparison.Ordinal);
            if (end >= 0) type = type.Substring(0, end);
            if (type.EndsWith(nameof(VehicleMaterialRole))) return "expected a role: " + string.Join(", ", Enum.GetNames(typeof(VehicleMaterialRole)));
            if (type.EndsWith(nameof(VehicleWheelMode))) return "expected " + string.Join(" or ", Enum.GetNames(typeof(VehicleWheelMode)));
            if (type == "System.Byte") return "expected a whole number 0..255";
            if (type.StartsWith("System.Single") || type.StartsWith("System.Nullable`1[System.Single]")) return "expected a number";
            if (type == "System.Int32") return "expected a whole number";
            if (type == "System.Boolean") return "expected true or false";
            return "expected " + type.Substring(type.LastIndexOf('.') + 1);
        }

        private static string RuleKey(System.Text.Json.Nodes.JsonNode r)
        {
            string m = null, role = null;
            if (r is System.Text.Json.Nodes.JsonObject o)
                foreach (var kv in o)
                {
                    if (string.Equals(kv.Key, "Match", StringComparison.OrdinalIgnoreCase)) m = kv.Value?.ToString();
                    if (string.Equals(kv.Key, "Role", StringComparison.OrdinalIgnoreCase)) role = kv.Value?.ToString();
                }
            return (m ?? "").ToLowerInvariant() + "->" + (role ?? "").ToLowerInvariant();
        }

        private static bool IsTrue(System.Text.Json.Nodes.JsonObject o, string key)
        {
            foreach (var kv in o)
                if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase))
                    return kv.Value is System.Text.Json.Nodes.JsonValue v && v.TryGetValue(out bool b) && b;
            return false;
        }

        private static string FindKey(System.Text.Json.Nodes.JsonObject o, string key)
        {
            foreach (var kv in o)
                if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase)) return kv.Key;
            return null;
        }

        /// <summary>Deep merge: objects merge key by key, everything else replaces. Unknown keys are errors except in maps.</summary>
        private static void MergeInto(System.Text.Json.Nodes.JsonObject target, string key, System.Text.Json.Nodes.JsonNode value, string path, List<string> errors)
        {
            var existing = target[key];
            bool isMap = path == nameof(BoneMap) || path == nameof(Roles)
                || string.Equals(path, nameof(Damage) + "." + nameof(DamageSettings.Intensity), StringComparison.OrdinalIgnoreCase);
            if (value is System.Text.Json.Nodes.JsonObject src && existing is System.Text.Json.Nodes.JsonObject dst)
            {
                foreach (var kv in src)
                {
                    string k = FindKey(dst, kv.Key);
                    if (k == null)
                    {
                        if (!isMap)
                        {
                            errors.Add($"{path}: unknown key '{kv.Key}' (known: {string.Join(", ", dst.Select(p => p.Key))})");
                            continue;
                        }
                        k = kv.Key;
                    }
                    if (kv.Value == null && path == nameof(BoneMap)) { dst.Remove(k); continue; }   // null removes a bone
                    if (kv.Value is System.Text.Json.Nodes.JsonObject && path == nameof(Roles) && dst[k] == null)
                        dst[k] = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(new RoleSettings(), RoleJsonOptions));
                    if (dst[k] is System.Text.Json.Nodes.JsonObject && kv.Value is System.Text.Json.Nodes.JsonObject)
                        MergeInto(dst, k, kv.Value, path + "." + k, errors);
                    else
                        dst[k] = kv.Value?.DeepClone();
                }
                return;
            }
            target[key] = value?.DeepClone();
        }

        private static readonly JsonSerializerOptions RoleJsonOptions = new JsonSerializerOptions();

        /// <summary>Range and consistency checks; returns one message per problem.</summary>
        public List<string> Validate()
        {
            var e = new List<string>();
            if (ShaderRoles == null || ShaderRoles.Count == 0) e.Add("ShaderRoles is empty: every material would be Default");
            else
                for (int i = 0; i < ShaderRoles.Count; i++)
                    if (ShaderRoles[i] == null || string.IsNullOrWhiteSpace(ShaderRoles[i].Match))
                        e.Add($"ShaderRoles[{i}]: Match is empty (it would match every shader)");
            if (Roles != null)
                foreach (var kv in Roles)
                {
                    var r = kv.Value;
                    if (r == null) { e.Add($"Roles.{kv.Key} is null"); continue; }
                    if (r.DecimationImportance <= 0 || float.IsNaN(r.DecimationImportance)) e.Add($"Roles.{kv.Key}.DecimationImportance must be > 0");
                    if (r.DecimationMinKeep < 0 || r.DecimationMinKeep > 1 || float.IsNaN(r.DecimationMinKeep)) e.Add($"Roles.{kv.Key}.DecimationMinKeep must be 0..1");
                    if (r.Reflection.HasValue && (r.Reflection < 0 || r.Reflection > 1)) e.Add($"Roles.{kv.Key}.Reflection must be 0..1");
                    if (r.Specular.HasValue && (r.Specular < 0 || r.Specular > 1)) e.Add($"Roles.{kv.Key}.Specular must be 0..1");
                    if (r.EnvMap.HasValue && (r.EnvMap < 0 || r.EnvMap > 1)) e.Add($"Roles.{kv.Key}.EnvMap must be 0..1");
                }
            if (BoneMap != null)
                foreach (var kv in BoneMap)
                {
                    var v = kv.Value;
                    if (v == null || v.Length != 2 || string.IsNullOrWhiteSpace(v[0]) || string.IsNullOrWhiteSpace(v[1]))
                    {
                        e.Add($"BoneMap.{kv.Key} must be [\"<sa>_dummy\", \"<sa>_ok\"]");
                        continue;
                    }
                    if (!v[0].EndsWith("_dummy", StringComparison.OrdinalIgnoreCase)) e.Add($"BoneMap.{kv.Key}: '{v[0]}' is not a dummy frame name (SA dummies end in _dummy)");
                    if (!v[1].EndsWith("_ok", StringComparison.OrdinalIgnoreCase)) e.Add($"BoneMap.{kv.Key}: '{v[1]}' is not a part name (SA parts end in _ok; the _dam twin is added)");
                    if (v[0].Length > 23 || v[1].Length > 23) e.Add($"BoneMap.{kv.Key}: SA frame names are at most 23 characters");
                }
            if (MaxLensReflection < 0 || MaxLensReflection > 1 || float.IsNaN(MaxLensReflection)) e.Add("MaxLensReflection must be 0..1");
            else if (Roles != null && Roles.TryGetValue(VehicleMaterialRole.Lights, out var lens) && lens?.Reflection > MaxLensReflection)
                e.Add($"Roles.Lights.Reflection {lens.Reflection} is above MaxLensReflection {MaxLensReflection}: light lenses would mirror the sky");
            if (NormalReplaceAngle < 30 || NormalReplaceAngle > 180 || float.IsNaN(NormalReplaceAngle)) e.Add("NormalReplaceAngle must be 30..180 degrees (180 = never replace)");
            if (NormalHardEdgeAngle < 1 || NormalHardEdgeAngle > 90 || float.IsNaN(NormalHardEdgeAngle)) e.Add("NormalHardEdgeAngle must be 1..90 degrees");
            if (MaxFlippedNormalsPercent < 0 || MaxFlippedNormalsPercent > 100 || float.IsNaN(MaxFlippedNormalsPercent)) e.Add("MaxFlippedNormalsPercent must be 0..100");
            if (SurfaceAmbient < 0 || SurfaceAmbient > 1 || SurfaceSpecular < 0 || SurfaceSpecular > 1 || SurfaceDiffuse < 0 || SurfaceDiffuse > 1)
                e.Add("SurfaceAmbient/SurfaceSpecular/SurfaceDiffuse must be 0..1");
            if (ReplaceModelId < 400 || ReplaceModelId > 611) e.Add($"ReplaceModelId {ReplaceModelId} is not an SA vehicle model id (400..611)");
            if (string.IsNullOrWhiteSpace(EnvMapTexture) || EnvMapTexture.Length > 31) e.Add("EnvMapTexture must be 1..31 characters");
            if (string.IsNullOrWhiteSpace(SpecularTexture) || SpecularTexture.Length > 31) e.Add("SpecularTexture must be 1..31 characters");
            if (Damage == null) e.Add("Damage is null");
            else
            {
                if (Damage.Intensity != null)
                    foreach (var kv in Damage.Intensity)
                    {
                        if (!DamageSettings.PartKeys.Contains(kv.Key))
                            e.Add($"Damage.Intensity: unknown part '{kv.Key}' (known: {string.Join(", ", DamageSettings.PartKeys)})");
                        if (kv.Value < 0 || kv.Value > 1 || float.IsNaN(kv.Value)) e.Add($"Damage.Intensity.{kv.Key} must be 0..1");
                    }
                if (Damage.MaxDentDepth < 0 || Damage.MaxDentDepth > 0.3f || float.IsNaN(Damage.MaxDentDepth)) e.Add("Damage.MaxDentDepth must be 0..0.3 (metres)");
                if (float.IsNaN(Damage.DamageSubdivideEdge) || (Damage.DamageSubdivideEdge != 0 && (Damage.DamageSubdivideEdge < 0.02f || Damage.DamageSubdivideEdge > 1f)))
                    e.Add("Damage.DamageSubdivideEdge must be 0 (off) or 0.02..1 (metres)");
                if (float.IsNaN(Damage.DamageSubdivideEdgeOutside) || (Damage.DamageSubdivideEdgeOutside != 0 && (Damage.DamageSubdivideEdgeOutside < 0.02f || Damage.DamageSubdivideEdgeOutside > 2f)))
                    e.Add("Damage.DamageSubdivideEdgeOutside must be 0 (off) or 0.02..2 (metres)");
                if (float.IsNaN(Damage.DamageSimplifyMaxError) || Damage.DamageSimplifyMaxError < 0.001f || Damage.DamageSimplifyMaxError > 0.2f)
                    e.Add("Damage.DamageSimplifyMaxError must be 0.001..0.2 (metres)");
                if (Damage.DamageMaxTriangles < 1000 || Damage.DamageMaxTriangles > 1000000) e.Add("Damage.DamageMaxTriangles must be 1000..1000000");
                if (Simplify != null)
                {
                    var s = Simplify;
                    if (!(s.MaxErrorScale >= 1f && s.MaxErrorScale <= 50f)) e.Add("Simplify.MaxErrorScale must be 1..50");
                    if (!(s.MinErrorMm >= 0f && s.MinErrorMm <= 10f)) e.Add("Simplify.MinErrorMm must be 0..10");
                    if (!(s.MaxNormalDeviationDeg >= 5f && s.MaxNormalDeviationDeg <= 89f)) e.Add("Simplify.MaxNormalDeviationDeg must be 5..89");
                    if (!(s.MaxUvStretch >= 1.1f && s.MaxUvStretch <= 100f)) e.Add("Simplify.MaxUvStretch must be 1.1..100");
                    if (!(s.VoxelSize >= 0.005f && s.VoxelSize <= 0.2f)) e.Add("Simplify.VoxelSize must be 0.005..0.2 (metres)");
                    if (!(s.DamageShare >= 0f && s.DamageShare <= 1f)) e.Add("Simplify.DamageShare must be 0..1");
                    if (s.Categories != null)
                        foreach (var kv in s.Categories)
                        {
                            if (kv.Value == null) continue;
                            if (!(kv.Value.Importance > 0f)) e.Add($"Simplify.Categories.{kv.Key}.Importance must be > 0");
                            if (!(kv.Value.MaxErrorMm > 0f && kv.Value.MaxErrorMm <= 200f)) e.Add($"Simplify.Categories.{kv.Key}.MaxErrorMm must be 0..200");
                            if (!(kv.Value.RelativeError > 0f && kv.Value.RelativeError <= 0.5f)) e.Add($"Simplify.Categories.{kv.Key}.RelativeError must be 0..0.5");
                        }
                }
                if (Damage.EngineBayDepth < 0.02f || Damage.EngineBayDepth > 0.6f || float.IsNaN(Damage.EngineBayDepth)) e.Add("Damage.EngineBayDepth must be 0.02..0.6 (metres)");
                if (Damage.CollisionDamageMultiplier < 0.05f || Damage.CollisionDamageMultiplier > 5f) e.Add("Damage.CollisionDamageMultiplier must be 0.05..5");
                if (Damage.DetachForce < 0 || Damage.DamageForce < 0) e.Add("Damage.DetachForce and Damage.DamageForce must be >= 0");
                else if (Damage.DetachForce > 0 && Damage.DetachForce <= Damage.DamageForce) e.Add("Damage.DetachForce must be above Damage.DamageForce (or 0 to never detach)");
            }
            return e;
        }

        /// <summary>Human-readable list of what a profile changes compared with the defaults.</summary>
        public static List<string> DescribeChanges(VehicleProfile p)
        {
            var lines = new List<string> { "Profile OK." };
            var def = System.Text.Json.Nodes.JsonNode.Parse(Default.ToJson()).AsObject();
            var cur = System.Text.Json.Nodes.JsonNode.Parse(p.ToJson()).AsObject();
            int defRules = Default.ShaderRoles.Count;
            if (p.ShaderRoles.Count != defRules || !System.Text.Json.Nodes.JsonNode.DeepEquals(def[nameof(ShaderRoles)], cur[nameof(ShaderRoles)]))
            {
                var builtIn = new HashSet<string>(Default.ShaderRoles.Select(r => r.Match + "->" + r.Role), StringComparer.OrdinalIgnoreCase);
                var own = p.ShaderRoles.Where(r => !builtIn.Contains(r.Match + "->" + r.Role)).ToList();
                lines.Add($"ShaderRoles: {p.ShaderRoles.Count} rules ({own.Count} of yours, checked in order): " +
                          string.Join(", ", own.Select(r => $"'{r.Match}' -> {r.Role}")));
            }
            foreach (var role in Enum.GetValues(typeof(VehicleMaterialRole)).Cast<VehicleMaterialRole>())
            {
                var a = def[nameof(Roles)]?[role.ToString()];
                var b = cur[nameof(Roles)]?[role.ToString()];
                if (!System.Text.Json.Nodes.JsonNode.DeepEquals(a, b))
                {
                    var changed = b is System.Text.Json.Nodes.JsonObject bo
                        ? bo.Where(kv => !System.Text.Json.Nodes.JsonNode.DeepEquals(kv.Value, a?[kv.Key])).Select(kv => $"{kv.Key}={kv.Value?.ToJsonString() ?? "null"}")
                        : new[] { "(removed)" };
                    lines.Add($"Roles.{role}: {string.Join(", ", changed)}");
                }
            }
            foreach (var kv in p.BoneMap)
                if (!Default.BoneMap.TryGetValue(kv.Key, out var d) || !d.SequenceEqual(kv.Value, StringComparer.OrdinalIgnoreCase))
                    lines.Add($"BoneMap: {kv.Key} -> {kv.Value[0]} / {kv.Value[1]}");
            foreach (var k in Default.BoneMap.Keys)
                if (!p.BoneMap.ContainsKey(k)) lines.Add($"BoneMap: {k} removed");
            foreach (var kv in cur)
            {
                if (kv.Key == nameof(ShaderRoles) || kv.Key == nameof(Roles) || kv.Key == nameof(BoneMap) || kv.Key == nameof(ReplaceShaderRoles)) continue;
                if (!System.Text.Json.Nodes.JsonNode.DeepEquals(kv.Value, def[kv.Key]))
                    lines.Add($"{kv.Key}: {kv.Value?.ToJsonString()} (default {def[kv.Key]?.ToJsonString()})");
            }
            if (lines.Count == 1) lines.Add("No changes from the defaults.");
            return lines;
        }

        public string ToJson()
        {
            var options = new JsonSerializerOptions { WriteIndented = true };
            options.Converters.Add(new JsonStringEnumConverter());
            return JsonSerializer.Serialize(this, options);
        }
    }
}
