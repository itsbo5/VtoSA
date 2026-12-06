using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json;
using GTA5toMTA.Core.Config;
using GTA5toMTA.Core.Lighting;

namespace GTA5toMTA.Core.Pipeline
{
    /// <summary>One merged map chunk as the MTA resource needs it. Light positions are chunk-local.</summary>
    public sealed class MtaChunkOutput
    {
        public string Name { get; set; }
        public string DffPath { get; set; }
        public string TxdPath { get; set; }
        public string ColPath { get; set; }
        public string LodDffPath { get; set; }
        /// <summary>World position of the chunk origin in MTA (PlacementOffset).</summary>
        public Vector3 Position { get; set; }
        /// <summary>engineSetModelLODDistance of the HD model (0 = the HD_DISTANCE default).</summary>
        public float HdDistance { get; set; }
        /// <summary>engineSetModelLODDistance of the LOD model (0 = the LOD_DISTANCE default).</summary>
        public float LodDistance { get; set; }
        public float Radius { get; set; }
        public bool HasAlpha { get; set; }
        /// <summary>Set for an instanced model: one object per entry (Position is then the first one).</summary>
        public List<MtaInstance> Instances { get; set; }
        public List<SceneLight> Lights { get; set; } = new List<SceneLight>();
        public HashSet<string> EmissiveTextures { get; set; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Writes a ready-to-start MTA client resource for a converted map: meta.xml, client.lua, lights.json,
    /// copies of the chunk DFF/TXD/COL (+ LOD DFF) and optionally an emissive glow shader.
    /// </summary>
    public static class MtaResourceWriter
    {
        public const string GlowShaderFile = "emissive_glow.fx";

        /// <returns>The resource directory.</returns>
        public static string Write(string targetDir, string mapName, IReadOnlyList<MtaChunkOutput> chunks, ConversionConfig config)
        {
            string resName = SanitizeResourceName(mapName) + "_mta";
            string resDir = Path.Combine(targetDir, resName);
            Directory.CreateDirectory(resDir);

            var files = new List<string>();
            string CopyIn(string path)
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
                string name = Path.GetFileName(path);
                File.Copy(path, Path.Combine(resDir, name), overwrite: true);
                if (!files.Contains(name, StringComparer.OrdinalIgnoreCase)) files.Add(name);
                return name;
            }

            var luaChunks = new List<string>();
            var allLights = new List<(SceneLight L, Vector3 World, string Chunk)>();
            var emissive = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            var registry = string.IsNullOrWhiteSpace(config.ModelIdRegistryPath) ? null : ModelIdRegistry.Load(config.ModelIdRegistryPath);
            var objectList = new List<object>();
            foreach (var c in chunks)
            {
                string dff = CopyIn(c.DffPath);
                if (dff == null) continue;
                string txd = CopyIn(c.TxdPath);
                string col = CopyIn(c.ColPath);
                string lod = CopyIn(c.LodDffPath);
                int? hdId = registry?.Assign(c.Name);
                int? lodId = lod != null ? registry?.Assign(c.Name + "_lod") : null;
                bool instanced = c.Instances != null && c.Instances.Count > 0;
                objectList.Add(new { name = c.Name, id = hdId, lodName = lod != null ? c.Name + "_lod" : null, lodId, dff, txd, col, lod,
                                     position = new[] { c.Position.X, c.Position.Y, c.Position.Z }, drawDistance = c.HdDistance, lodDrawDistance = c.LodDistance,
                                     placements = instanced ? c.Instances.Select(p => new[] { p.Position.X, p.Position.Y, p.Position.Z, p.RotZ }).ToList() : null });
                string inst = instanced
                    ? "inst = { " + string.Join(", ", c.Instances.Select(p => $"{{ {F(p.Position.X)}, {F(p.Position.Y)}, {F(p.Position.Z)}, {F(p.RotZ)} }}")) + " }, "
                    : "";
                luaChunks.Add($"    {{ name = {LuaStr(c.Name)}, dff = {LuaStr(dff)}, txd = {LuaStr(txd)}, col = {LuaStr(col)}, lod = {LuaStr(lod)}, " +
                              (hdId.HasValue ? $"id = {hdId.Value}, " : "") + (lodId.HasValue ? $"lodId = {lodId.Value}, " : "") +
                              $"x = {F(c.Position.X)}, y = {F(c.Position.Y)}, z = {F(c.Position.Z)}, " + inst +
                              (c.HdDistance > 0 ? $"hd = {F(c.HdDistance)}, " : "") +
                              (c.LodDistance > 0 ? $"lodDist = {F(c.LodDistance)}, " : "") +
                              (c.Radius > 0 ? $"radius = {F(c.Radius)}, " : "") +
                              $"alpha = {(c.HasAlpha ? "true" : "false")} }},");
                if (instanced)
                {
                    foreach (var p in c.Instances)
                    {
                        var rot = Matrix4x4.CreateRotationZ(p.RotZ * (float)Math.PI / 180f);
                        foreach (var l in c.Lights)
                        {
                            var lr = l.Transformed(rot, Quaternion.CreateFromAxisAngle(Vector3.UnitZ, p.RotZ * (float)Math.PI / 180f), 1f);
                            allLights.Add((lr, p.Position + lr.Position, c.Name));
                        }
                    }
                }
                else
                    foreach (var l in c.Lights)
                        allLights.Add((l, c.Position + l.Position, c.Name));
                foreach (var t in c.EmissiveTextures) emissive.Add(t);
            }

            var luaLights = allLights.Select(x =>
            {
                var l = x.L;
                var col = LightOutput.ToRgba(l.Color);
                float corona = l.CoronaSize > 0.01f ? l.CoronaSize : Math.Clamp(l.Range * 0.06f, 0.25f, 1.2f);
                return $"    {{ x = {F(x.World.X)}, y = {F(x.World.Y)}, z = {F(x.World.Z)}, r = {col.R}, g = {col.G}, b = {col.B}, " +
                       $"range = {F(l.Range)}, corona = {F(corona)}, spot = {(l.Type == SceneLightType.Spot ? "true" : "false")}, " +
                       $"dx = {F(l.Direction.X)}, dy = {F(l.Direction.Y)}, dz = {F(l.Direction.Z)}, " +
                       $"day = {(l.OnAtDay ? "true" : "false")}, night = {(l.OnAtNight ? "true" : "false")} }},";
            }).ToList();

            bool glow = config.WriteHlslPack && emissive.Count > 0;
            if (glow)
            {
                File.WriteAllText(Path.Combine(resDir, GlowShaderFile), GlowShaderSource, new UTF8Encoding(false));
                files.Add(GlowShaderFile);
            }

            File.WriteAllText(Path.Combine(resDir, "client.lua"),
                BuildClientLua(luaChunks, luaLights, glow ? emissive.ToList() : new List<string>(), config), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(resDir, "meta.xml"), BuildMeta(mapName, files), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(resDir, "lights.json"), BuildLightsJson(allLights), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(resDir, "objects.json"),
                JsonSerializer.Serialize(new { modelIds = registry != null ? "registry " + Path.GetFileName(registry.Path) : "engineRequestModel", objects = objectList },
                    new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
            if (registry != null)
            {
                var (errors, _) = registry.Check();
                if (errors.Count > 0) throw new InvalidOperationException("Model ID registry: " + string.Join(" ", errors));
                registry.Save();
            }
            return resDir;
        }

        public static string BuildMeta(string mapName, IEnumerable<string> files)
        {
            var sb = new StringBuilder();
            sb.AppendLine("<meta>");
            sb.AppendLine($"    <info author=\"gta5tomta\" name=\"{Xml(mapName)}\" description=\"Converted GTA V map (models, lights)\" type=\"script\" version=\"1.0.0\" />");
            sb.AppendLine("    <min_mta_version client=\"1.5.9\" />");
            sb.AppendLine("    <script src=\"client.lua\" type=\"client\" />");
            foreach (var f in files)
                sb.AppendLine($"    <file src=\"{Xml(f)}\" />");
            sb.AppendLine("</meta>");
            return sb.ToString();
        }

        public static string BuildLightsJson(IEnumerable<(SceneLight L, Vector3 World, string Chunk)> lights)
        {
            var list = lights.Select(x => new
            {
                name = x.L.Name,
                origin = x.L.Origin,
                chunk = x.Chunk,
                type = x.L.Type.ToString().ToLowerInvariant(),
                position = new[] { x.World.X, x.World.Y, x.World.Z },
                direction = new[] { x.L.Direction.X, x.L.Direction.Y, x.L.Direction.Z },
                color = new[] { (int)LightOutput.ToRgba(x.L.Color).R, LightOutput.ToRgba(x.L.Color).G, LightOutput.ToRgba(x.L.Color).B },
                intensity = x.L.Intensity,
                range = x.L.Range,
                coneOuterDeg = x.L.ConeOuterDeg,
                coronaSize = x.L.CoronaSize,
                day = x.L.OnAtDay,
                night = x.L.OnAtNight
            });
            return JsonSerializer.Serialize(new { coordinateSpace = "MTA world (metres)", lights = list }, new JsonSerializerOptions { WriteIndented = true });
        }

        public static string BuildClientLua(IReadOnlyList<string> chunkRows, IReadOnlyList<string> lightRows, IReadOnlyList<string> emissiveTextures, ConversionConfig config)
        {
            var sb = new StringBuilder();
            sb.AppendLine("-- Generated by gta5tomta. Loads the converted map chunks (HD + LOD) and their lights.");
            sb.AppendLine("-- MTA lights (createLight) only light peds and vehicles, not objects: building light is baked into the");
            sb.AppendLine("-- models' night vertex colours, and the DFFs carry SA 2DFX coronas.");
            sb.AppendLine();
            sb.AppendLine("local USE_DYNAMIC_LIGHTS = true   -- createLight near the camera (peds/vehicles)");
            sb.AppendLine("local USE_MARKER_CORONAS = false  -- corona markers; turn on if the DFF 2DFX coronas do not show in game");
            sb.AppendLine($"local USE_GLOW_SHADER = {(emissiveTextures.Count > 0 ? "true" : "false")}");
            sb.AppendLine("local MAX_ACTIVE = 24             -- MTA draws at most 32 coronas; keep the nearest N lights active");
            sb.AppendLine("local ACTIVE_RADIUS = 250");
            sb.AppendLine("-- Defaults; each chunk carries its own hd / lodDist computed from its bounding radius.");
            sb.AppendLine("-- engineSetModelLODDistance: above 325 the HD fade breaks; low-LOD objects are drawn at 5x their setting.");
            sb.AppendLine($"local HD_DISTANCE = {F(config.HdDrawDistance)}");
            sb.AppendLine($"local LOD_DISTANCE = {F(config.LodDrawDistance)}");
            sb.AppendLine();
            sb.AppendLine("local CHUNKS = {");
            foreach (var r in chunkRows) sb.AppendLine(r);
            sb.AppendLine("}");
            sb.AppendLine();
            sb.AppendLine("local LIGHTS = {");
            foreach (var r in lightRows) sb.AppendLine(r);
            sb.AppendLine("}");
            sb.AppendLine();
            sb.AppendLine("local EMISSIVE_TEXTURES = {");
            foreach (var t in emissiveTextures) sb.AppendLine($"    {LuaStr(t)},");
            sb.AppendLine("}");
            sb.Append(LuaBody);
            return sb.ToString();
        }

        private const string LuaBody = @"
local models = {}
local active = {}
local glowShader = nil

local fixedModels = {}

-- fixedId: a model ID from the ID registry (replaced in place); nil = a new ID from engineRequestModel
local function loadModel(dffPath, txd, colPath, alpha, fixedId)
    local id = fixedId
    if id then
        fixedModels[#fixedModels + 1] = id
    else
        id = engineRequestModel(""object"")
        if not id then
            outputDebugString(""engineRequestModel failed for "" .. dffPath, 1)
            return nil
        end
        models[#models + 1] = id
    end
    -- engineRequestModel(""object"") copies model 1337 (a breakable, movable street bin) with its object.dat
    -- physics: map parts would break, fall over or be pushed. -1 = no physics group (MTA 1.6.0 r22485 and later).
    pcall(engineSetModelPhysicalPropertiesGroup, id, -1)
    if txd then
        engineImportTXD(txd, id)
    end
    if colPath then
        local col = engineLoadCOL(colPath)
        if col then
            engineReplaceCOL(col, id)
        end
    end
    local dff = engineLoadDFF(dffPath)
    if not dff or not engineReplaceModel(dff, id, alpha) then
        outputDebugString(""could not load "" .. dffPath, 1)
    end
    return id
end

-- Map parts are buildings: never broken, moved or knocked over (also on MTA builds without physics group -1).
local function makeStatic(obj)
    setObjectBreakable(obj, false)
    setElementFrozen(obj, true)
end

local function placeChunks()
    for _, c in ipairs(CHUNKS) do
        local txd = c.txd and engineLoadTXD(c.txd) or nil
        local hdId = loadModel(c.dff, txd, c.col, c.alpha, c.id)
        if hdId then
            local hdDist = c.hd or HD_DISTANCE
            engineSetModelLODDistance(hdId, hdDist, hdDist > 325)
            local lodId = nil
            if c.lod then
                lodId = loadModel(c.lod, txd, nil, c.alpha, c.lodId)
                if lodId then
                    engineSetModelLODDistance(lodId, c.lodDist or LOD_DISTANCE)
                end
            end
            -- a merged chunk is placed once; an instanced model (door, repeated prop) once per entry of c.inst
            local spots = c.inst or { { c.x, c.y, c.z, 0 } }
            for _, p in ipairs(spots) do
                local hd = createObject(hdId, p[1], p[2], p[3], 0, 0, p[4])
                if hd then
                    makeStatic(hd)
                    if not c.col then
                        -- no COL of its own: it would keep the collision of the model engineRequestModel copied
                        setElementCollisionsEnabled(hd, false)
                    end
                end
                if lodId then
                    local lo = createObject(lodId, p[1], p[2], p[3], 0, 0, p[4], true)
                    if lo then
                        makeStatic(lo)
                        setElementCollisionsEnabled(lo, false) -- the HD object (or none) carries the collision
                    end
                    if hd and lo then
                        setLowLODElement(hd, lo)
                    end
                end
            end
        end
    end
end

local function isNight()
    local h = getTime()
    return h >= 20 or h < 6
end

local function releaseLight(a)
    if a.light and isElement(a.light) then destroyElement(a.light) end
    if a.marker and isElement(a.marker) then destroyElement(a.marker) end
end

local function updateLights()
    local cx, cy, cz = getCameraMatrix()
    local night = isNight()
    local order = {}
    for i, L in ipairs(LIGHTS) do
        if (night and L.night) or ((not night) and L.day) then
            local d = getDistanceBetweenPoints3D(cx, cy, cz, L.x, L.y, L.z)
            if d < ACTIVE_RADIUS then
                order[#order + 1] = { i = i, d = d }
            end
        end
    end
    table.sort(order, function(a, b) return a.d < b.d end)
    local wanted = {}
    for k = 1, math.min(MAX_ACTIVE, #order) do
        wanted[order[k].i] = true
    end
    for i, a in pairs(active) do
        if not wanted[i] then
            releaseLight(a)
            active[i] = nil
        end
    end
    for i in pairs(wanted) do
        if not active[i] then
            local L = LIGHTS[i]
            local a = {}
            if USE_DYNAMIC_LIGHTS then
                if L.spot then
                    a.light = createLight(1, L.x, L.y, L.z, L.range, L.r, L.g, L.b, L.dx, L.dy, L.dz)
                else
                    a.light = createLight(0, L.x, L.y, L.z, L.range, L.r, L.g, L.b)
                end
            end
            if USE_MARKER_CORONAS and L.corona > 0 then
                a.marker = createMarker(L.x, L.y, L.z, ""corona"", L.corona, L.r, L.g, L.b, 160)
            end
            active[i] = a
        end
    end
    if glowShader then
        dxSetShaderValue(glowShader, ""gGlow"", night and 1.0 or 0.35)
    end
end

local function applyGlow()
    if not USE_GLOW_SHADER or #EMISSIVE_TEXTURES == 0 then return end
    glowShader = dxCreateShader(""emissive_glow.fx"", 0, 0, false, ""object"")
    if not glowShader then
        outputDebugString(""emissive_glow.fx could not be created"", 2)
        return
    end
    for _, tex in ipairs(EMISSIVE_TEXTURES) do
        engineApplyShaderToWorldTexture(glowShader, tex)
    end
end

addEventHandler(""onClientResourceStart"", resourceRoot, function()
    placeChunks()
    applyGlow()
    updateLights()
    setTimer(updateLights, 2000, 0)
end)

addEventHandler(""onClientResourceStop"", resourceRoot, function()
    for _, a in pairs(active) do
        releaseLight(a)
    end
    for _, id in ipairs(models) do
        engineFreeModel(id)
    end
    for _, id in ipairs(fixedModels) do
        engineRestoreModel(id)
        engineRestoreCOL(id)
    end
end)
";

        public const string GlowShaderSource = @"// Emissive glow for converted GTA V emissive surfaces (gta5tomta).
// Applied by client.lua with engineApplyShaderToWorldTexture to the emissive textures.
// gGlow: 1 = full glow (night), lower = closer to normal lighting (day).

texture gTexture0 < string textureState = ""0,Texture""; >;
float gGlow = 1.0;

sampler Sampler0 = sampler_state
{
    Texture = (gTexture0);
};

struct PSInput
{
    float4 Diffuse : COLOR0;
    float2 TexCoord : TEXCOORD0;
};

float4 PixelShaderFunction(PSInput PS) : COLOR0
{
    float4 tex = tex2D(Sampler0, PS.TexCoord);
    float g = saturate(gGlow);
    float3 light = lerp(PS.Diffuse.rgb, float3(1.0, 1.0, 1.0), g);
    float3 rgb = tex.rgb * light * (1.0 + 0.6 * g);
    return float4(saturate(rgb), tex.a * PS.Diffuse.a);
}

technique emissive_glow
{
    pass P0
    {
        PixelShader = compile ps_2_0 PixelShaderFunction();
    }
}

technique fallback
{
    pass P0
    {
    }
}
";

        private static string F(float v) => (float.IsNaN(v) || float.IsInfinity(v) ? 0f : v).ToString("0.###", CultureInfo.InvariantCulture);

        private static string LuaStr(string s)
        {
            if (s == null) return "nil";
            var sb = new StringBuilder("\"");
            foreach (char ch in s)
            {
                if (ch == '\\' || ch == '"') sb.Append('\\').Append(ch);
                else if (ch < 32) sb.Append("\\").Append(((int)ch).ToString(CultureInfo.InvariantCulture));
                else sb.Append(ch);
            }
            return sb.Append('"').ToString();
        }

        private static string Xml(string s) => System.Security.SecurityElement.Escape(s ?? string.Empty);

        public static string SanitizeResourceName(string s)
        {
            var sb = new StringBuilder();
            foreach (char ch in s ?? "map")
                sb.Append(char.IsLetterOrDigit(ch) || ch == '_' || ch == '-' ? char.ToLowerInvariant(ch) : '_');
            return sb.Length == 0 ? "map" : sb.ToString();
        }
    }
}
