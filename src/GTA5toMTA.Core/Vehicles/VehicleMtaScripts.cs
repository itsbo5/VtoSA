using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace GTA5toMTA.Core.Vehicles
{
    /// <summary>
    /// MTA resource for a converted vehicle: meta.xml, client.lua (model replacement + collision reporting) and
    /// server.lua (handling, synced crash damage, /veh, /dmgtest, /dmgfix). Only standard MTA functions; no shaders
    /// and no element data. SA does the damage itself (it swaps _ok for _dam, swings and drops parts, smokes and burns
    /// at low health); the scripts only add the per-model detach thresholds and the test command.
    /// </summary>
    internal static class VehicleMtaScripts
    {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        /// <summary>SA part -> MTA id: doors (setVehicleDoorState) and panels (setVehiclePanelState).</summary>
        internal static readonly (string Part, string Kind, int Id)[] PartIds =
        {
            ("bonnet", "door", 0), ("boot", "door", 1), ("door_lf", "door", 2), ("door_rf", "door", 3),
            ("door_lr", "door", 4), ("door_rr", "door", 5),
            ("wing_lf", "panel", 0), ("wing_rf", "panel", 1), ("windscreen", "panel", 4),
            ("bump_front", "panel", 5), ("bump_rear", "panel", 6)
        };

        internal static string Meta(string name, int model) =>
$@"<meta>
    <info author=""GTA5toMTA"" type=""script"" name=""{name}"" description=""Converted vehicle {name} replacing model {model}, with crash damage"" />
    <script src=""client.lua"" type=""client"" />
    <script src=""server.lua"" type=""server"" />
    <file src=""{name}.txd"" />
    <file src=""{name}.dff"" />
</meta>
";

        private static string F(float v) => v.ToString("0.###", Inv);

        private static string Fill(string template, Dictionary<string, string> values)
        {
            var sb = new StringBuilder(template);
            foreach (var kv in values) sb.Replace("{{" + kv.Key + "}}", kv.Value);
            return sb.ToString();
        }

        private static Dictionary<string, string> Values(string name, VehicleConversionResult veh, VehicleProfile profile, VehicleHandlingSuggestion handling)
        {
            var present = new HashSet<string>(veh.DamageParts.Where(d => d.Source != "missing").Select(d => d.Part), StringComparer.OrdinalIgnoreCase);
            string parts = string.Join(",\n", PartIds.Where(p => present.Contains(p.Part))
                .Select(p => $"    {p.Part} = {{ kind = \"{p.Kind}\", id = {p.Id} }}"));
            var b = veh.OverallBounds;
            // headlight colour: average of the coronas in the front half (GTA V LightAttributes), else white
            var front = veh.Scene?.Lights2dfx?.Where(l => b == null || l.Position.Y > (b.Min.Y + b.Max.Y) * 0.5f).ToList()
                        ?? new List<RenderWare.DffLight2dfx>();
            int hr = 255, hg = 255, hb = 255;
            if (front.Count > 0)
            {
                hr = (int)front.Average(l => l.Color.R); hg = (int)front.Average(l => l.Color.G); hb = (int)front.Average(l => l.Color.B);
            }
            return new Dictionary<string, string>
            {
                ["HL_R"] = hr.ToString(Inv), ["HL_G"] = hg.ToString(Inv), ["HL_B"] = hb.ToString(Inv),
                ["HL_SOURCE"] = front.Count > 0 ? $"average of {front.Count} front light(s)" : "no front lights in the source: white",
                ["NAME"] = name,
                ["MODEL"] = profile.ReplaceModelId.ToString(Inv),
                ["WHEEL_SIZE"] = F(veh.WheelDiameter),
                ["REAR_WHEEL_SIZE"] = F(veh.RearWheelScale),
                ["EVENT"] = "gta5tomta:" + name + ":hit",
                ["PARTS"] = parts,
                ["DAMAGE_FORCE"] = F(profile.Damage.DamageForce),
                ["DETACH_FORCE"] = F(profile.Damage.DetachForce),
                ["HALF_LENGTH"] = F(Math.Max(0.5f, b.Size.Y * 0.5f)),
                ["HALF_WIDTH"] = F(Math.Max(0.3f, b.Size.X * 0.5f)),
                ["MASS"] = F(handling.Mass),
                ["TURN_MASS"] = F(handling.TurnMass),
                ["DRAG"] = F(handling.DragCoeff),
                ["COM_X"] = F(handling.CenterOfMass.X),
                ["COM_Y"] = F(handling.CenterOfMass.Y),
                ["COM_Z"] = F(handling.CenterOfMass.Z),
                ["COLL_DMG"] = F(handling.CollisionDamageMultiplier)
            };
        }

        internal static string Client(string name, VehicleConversionResult veh, VehicleProfile profile, VehicleHandlingSuggestion handling) =>
            Fill(ClientTemplate, Values(name, veh, profile, handling));

        internal static string Server(string name, VehicleConversionResult veh, VehicleProfile profile, VehicleHandlingSuggestion handling) =>
            Fill(ServerTemplate, Values(name, veh, profile, handling));

        /// <summary>
        /// Pure Lua 5.1 RenderWare DFF reader (no MTA functions): dffStats(data) returns
        /// { triangles, trianglesNoDam, vertices, atomics = { { frame, triangles, vertices } } }. Shared geometries count
        /// their vertices once. Tested under MoonSharp against converted DFFs.
        /// </summary>
        internal const string DffStatsLua =
@"local function u32(s, p)
    local a, b, c, d = string.byte(s, p, p + 3)
    if not d then error(""DFF truncated at byte "" .. p) end
    return a + b * 256 + c * 65536 + d * 16777216
end

-- chunk header at p: type, size, start of the data
local function chunk(s, p)
    return u32(s, p), u32(s, p + 4), p + 12
end

-- children of the chunk whose data runs from p to stop
local function children(s, p, stop)
    local list = {}
    while p + 12 <= stop do
        local t, size, data = chunk(s, p)
        list[#list + 1] = { type = t, size = size, data = data }
        p = data + size
    end
    return list
end

-- BinMesh PLG: flags (1 = strips), split count, index count, then per split: index count, material, indices.
-- Triangles with a repeated index (strip joins) are not counted.
local function binMeshTriangles(s, p)
    local flags = u32(s, p)
    local strip = (flags == 1)
    local splits = u32(s, p + 4)
    p = p + 12
    local tris = 0
    for _ = 1, splits do
        local n = u32(s, p)
        local q = p + 8
        if strip then
            local a, b = u32(s, q), u32(s, q + 4)
            for k = 2, n - 1 do
                local c = u32(s, q + k * 4)
                if a ~= b and b ~= c and a ~= c then tris = tris + 1 end
                a, b = b, c
            end
        else
            local k = 0
            while k + 2 < n do
                local a = u32(s, q + k * 4)
                local b = u32(s, q + k * 4 + 4)
                local c = u32(s, q + k * 4 + 8)
                if a ~= b and b ~= c and a ~= c then tris = tris + 1 end
                k = k + 3
            end
        end
        p = q + n * 4
    end
    return tris
end

function dffStats(s)
    local t, size, data = chunk(s, 1)
    if t ~= 0x10 then error(""not a clump (chunk type "" .. t .. "")"") end
    local frames, geoms, atomics = {}, {}, {}
    for _, c in ipairs(children(s, data, data + size)) do
        if c.type == 0x0E then              -- frame list: struct, then one extension per frame
            local kids = children(s, c.data, c.data + c.size)
            local count = u32(s, kids[1].data)
            for i = 1, count do
                local name = ""frame"" .. (i - 1)
                local ext = kids[1 + i]
                if ext and ext.type == 0x03 then
                    for _, e in ipairs(children(s, ext.data, ext.data + ext.size)) do
                        if e.type == 0x0253F2FE then name = string.sub(s, e.data, e.data + e.size - 1) end
                    end
                end
                frames[i] = name
            end
        elseif c.type == 0x1A then          -- geometry list: struct, then the geometries
            local kids = children(s, c.data, c.data + c.size)
            for i = 2, #kids do
                if kids[i].type == 0x0F then
                    local parts = children(s, kids[i].data, kids[i].data + kids[i].size)
                    local st = parts[1]
                    local g = { triangles = u32(s, st.data + 4), vertices = u32(s, st.data + 8) }
                    -- the BinMesh (what RenderWare draws) wins over the triangle array when there is one
                    for _, p in ipairs(parts) do
                        if p.type == 0x03 then
                            for _, e in ipairs(children(s, p.data, p.data + p.size)) do
                                if e.type == 0x050E then g.triangles = binMeshTriangles(s, e.data) end
                            end
                        end
                    end
                    geoms[#geoms + 1] = g
                end
            end
        elseif c.type == 0x14 then          -- atomic: struct with frame and geometry index
            local st = children(s, c.data, c.data + c.size)[1]
            atomics[#atomics + 1] = { frameIndex = u32(s, st.data), geometryIndex = u32(s, st.data + 4) }
        end
    end
    local out = { triangles = 0, trianglesNoDam = 0, vertices = 0, atomics = {} }
    local counted = {}
    for _, a in ipairs(atomics) do
        local g = geoms[a.geometryIndex + 1]
        if g then
            local frame = frames[a.frameIndex + 1] or (""frame"" .. a.frameIndex)
            out.triangles = out.triangles + g.triangles
            if not string.find(string.lower(frame), ""_dam$"") then out.trianglesNoDam = out.trianglesNoDam + g.triangles end
            if not counted[a.geometryIndex] then
                counted[a.geometryIndex] = true
                out.vertices = out.vertices + g.vertices
            end
            out.atomics[#out.atomics + 1] = { frame = frame, triangles = g.triangles, vertices = g.vertices }
        end
    end
    return out
end
";

        private const string ClientTemplate =
@"-- Generated by GTA5toMTA for '{{NAME}}'. Replaces vehicle model {{MODEL}} (change MODEL here and in server.lua).
local MODEL = {{MODEL}}
-- Wheel diameter measured from the source wheel mesh. Without this the replaced model's own wheel size
-- is used, which makes the wheels float, sink or look over/undersized.
local WHEEL_SIZE = {{WHEEL_SIZE}}
local REAR_WHEEL_SIZE = {{REAR_WHEEL_SIZE}} -- measured source rear wheel (SA has one wheel model; only the size differs)
local HIT_EVENT = ""{{EVENT}}""
-- Collision impulse (onClientVehicleCollision damageImpulseMag) below which hits are not reported.
local DAMAGE_FORCE = {{DAMAGE_FORCE}}
-- Half size of the model (metres), used to tell front/rear hits from side hits.
local HALF_LENGTH, HALF_WIDTH = {{HALF_LENGTH}}, {{HALF_WIDTH}}
-- Dummy frames that must exist for a zone to be reported (getVehicleComponents); a zone with none is skipped.
local ZONE_COMPONENTS = {
    front = { ""bonnet_dummy"", ""bump_front_dummy"", ""wing_lf_dummy"", ""wing_rf_dummy"", ""windscreen_dummy"" },
    rear = { ""boot_dummy"", ""bump_rear_dummy"" },
    left = { ""door_lf_dummy"", ""door_lr_dummy"", ""wing_lf_dummy"" },
    right = { ""door_rf_dummy"", ""door_rr_dummy"", ""wing_rf_dummy"" },
}

" + DffStatsLua + @"
-- Load timing (getTickCount, ms) and the model's counts, printed at start and by /vstats.
local loadInfo = {}
local function readFile(path)
    local f = fileOpen(path, true)
    if not f then return nil end
    local data = fileRead(f, fileGetSize(f))
    fileClose(f)
    return data
end

local function printStats()
    outputChatBox((""{{NAME}}: TXD %.0f ms (%.2f MB), DFF %.0f ms (%.2f MB), replace %.0f ms""):format(
        loadInfo.txdMs or -1, (loadInfo.txdBytes or 0) / 1048576, loadInfo.dffMs or -1, (loadInfo.dffBytes or 0) / 1048576, loadInfo.replaceMs or -1))
    local s = loadInfo.stats
    if not s then outputChatBox(""{{NAME}}: DFF counts unavailable ("" .. tostring(loadInfo.statsError) .. "")"") return end
    outputChatBox((""{{NAME}}: %d triangles (%d without _dam), %d vertices in %d atomics""):format(s.triangles, s.trianglesNoDam, s.vertices, #s.atomics))
    for _, a in ipairs(s.atomics) do
        outputConsole((""  %-20s %7d triangles %7d vertices""):format(a.frame, a.triangles, a.vertices))
    end
    outputChatBox(""(per-atomic counts are in the F8 console)"")
end

addEventHandler(""onClientResourceStart"", resourceRoot, function()
    local t0 = getTickCount()
    local txd = engineLoadTXD(""{{NAME}}.txd"")
    if not txd or not engineImportTXD(txd, MODEL) then outputDebugString(""{{NAME}}: TXD import failed"", 1) return end
    local t1 = getTickCount()
    local dff = engineLoadDFF(""{{NAME}}.dff"")
    local t2 = getTickCount()
    if not dff or not engineReplaceModel(dff, MODEL) then outputDebugString(""{{NAME}}: DFF replace failed"", 1) return end
    local t3 = getTickCount()
    loadInfo.txdMs, loadInfo.dffMs, loadInfo.replaceMs = t1 - t0, t2 - t1, t3 - t2
    -- Vehicle collision is embedded in the DFF (COL3 in the clump extension); no engineReplaceCOL needed.
    if WHEEL_SIZE > 0 then setVehicleModelWheelSize(MODEL, ""front_axle"", WHEEL_SIZE) end
    if REAR_WHEEL_SIZE > 0 then setVehicleModelWheelSize(MODEL, ""rear_axle"", REAR_WHEEL_SIZE) end
    local txdData = readFile(""{{NAME}}.txd"")
    loadInfo.txdBytes = txdData and #txdData or 0
    local data = readFile(""{{NAME}}.dff"")
    loadInfo.dffBytes = data and #data or 0
    if data then
        local ok, res = pcall(dffStats, data)
        if ok then loadInfo.stats = res else loadInfo.statsError = res end
    end
    outputChatBox(""{{NAME}} loaded on model "" .. MODEL .. "" (/veh spawns it, /dmgtest damages it step by step, /vstats prints counts)"")
    printStats()
end)

addCommandHandler(""vstats"", printStats)

local function zoneHasParts(vehicle, zone)
    local comps = getVehicleComponents(vehicle)
    if not comps then return false end
    for _, name in ipairs(ZONE_COMPONENTS[zone]) do
        if comps[name] ~= nil then return true end
    end
    return false
end

-- Only the driver reports a hit (the event fires on every client that has the vehicle streamed in); the server
-- applies the damage, so every player sees the same state.
local lastReport = {}
addEventHandler(""onClientVehicleCollision"", root, function(hitElement, impulse, bodyPart, cx, cy, cz)
    if getElementModel(source) ~= MODEL or getVehicleController(source) ~= localPlayer then return end
    if not impulse or impulse < DAMAGE_FORCE then return end
    local now = getTickCount()
    if lastReport[source] and now - lastReport[source] < 300 then return end

    local m = getElementMatrix(source)
    local px, py, pz = getElementPosition(source)
    local dx, dy, dz = cx - px, cy - py, cz - pz
    local right = dx * m[1][1] + dy * m[1][2] + dz * m[1][3]
    local forward = dx * m[2][1] + dy * m[2][2] + dz * m[2][3]
    local up = dx * m[3][1] + dy * m[3][2] + dz * m[3][3]
    local zone
    if math.abs(forward) / HALF_LENGTH >= math.abs(right) / HALF_WIDTH then
        zone = forward > 0 and ""front"" or ""rear""
    else
        zone = right > 0 and ""right"" or ""left""
    end
    if not zoneHasParts(source, zone) then return end
    lastReport[source] = now
    triggerServerEvent(HIT_EVENT, resourceRoot, source, zone, impulse, up)
end)

addEventHandler(""onClientElementDestroy"", root, function() lastReport[source] = nil end)

-- Optional lights helper (standard MTA functions only). Headlight colour from the GTA V light data
-- ({{HL_SOURCE}}); /vlights cycles the override of the car you drive: normal -> on -> off.
local LIGHT_HELPER = false
local HEADLIGHT_COLOR = { {{HL_R}}, {{HL_G}}, {{HL_B}} }
local function applyLightColor(vehicle)
    if LIGHT_HELPER and getElementModel(vehicle) == MODEL then
        setVehicleHeadLightColor(vehicle, HEADLIGHT_COLOR[1], HEADLIGHT_COLOR[2], HEADLIGHT_COLOR[3])
    end
end
addEventHandler(""onClientElementStreamIn"", root, function()
    if getElementType(source) == ""vehicle"" then applyLightColor(source) end
end)
addCommandHandler(""vlights"", function()
    if not LIGHT_HELPER then outputChatBox(""set LIGHT_HELPER = true in client.lua to use /vlights"") return end
    local v = getPedOccupiedVehicle(localPlayer)
    if not v or getElementModel(v) ~= MODEL then return end
    local nextState = { [0] = 2, [2] = 1, [1] = 0 }
    setVehicleOverrideLights(v, nextState[getVehicleOverrideLights(v)] or 0)
end)
";

        private const string ServerTemplate =
@"-- Generated by GTA5toMTA for '{{NAME}}'. Server side: handling, synced crash damage and test commands.
-- Native SA damage stays in charge (it swaps _ok/_dam, swings and drops parts, smokes below ~650 health and
-- burns below 250). This script adds the per-model thresholds below and syncs the result to every player.
local MODEL = {{MODEL}}
local HIT_EVENT = ""{{EVENT}}""

local CONFIG = {
    -- onClientVehicleCollision impulse: above DAMAGE_FORCE the hit zone's parts show their damaged (_dam) mesh,
    -- above DETACH_FORCE they are knocked off (SA spawns the falling part). DETACH_FORCE = 0 never detaches.
    DAMAGE_FORCE = {{DAMAGE_FORCE}},
    DETACH_FORCE = {{DETACH_FORCE}},
    -- Parts this model has (from the conversion). door ids: setVehicleDoorState, panel ids: setVehiclePanelState.
    PARTS = {
{{PARTS}}
    },
    -- Which parts each hit zone affects. Missing parts are skipped.
    ZONES = {
        front = { ""bonnet"", ""bump_front"", ""wing_lf"", ""wing_rf"" },
        rear = { ""boot"", ""bump_rear"" },
        left = { ""door_lf"", ""door_lr"", ""wing_lf"" },
        right = { ""door_rf"", ""door_rr"", ""wing_rf"" },
    },
    ZONE_LIGHTS = { front = { 0, 1 }, rear = { 2, 3 } },   -- setVehicleLightState: 0 FL, 1 FR, 2 RR, 3 RL
    -- Handling suggestion (see <name>.handling.txt). Applied to every vehicle of MODEL.
    HANDLING = {
        mass = {{MASS}},
        turnMass = {{TURN_MASS}},
        dragCoeff = {{DRAG}},
        centerOfMass = { {{COM_X}}, {{COM_Y}}, {{COM_Z}} },
        collisionDamageMultiplier = {{COLL_DMG}},
    },
}

addEventHandler(""onResourceStart"", resourceRoot, function()
    for property, value in pairs(CONFIG.HANDLING) do
        if not setModelHandling(MODEL, property, value) then
            outputDebugString(""{{NAME}}: setModelHandling failed for "" .. property, 2)
        end
    end
end)

addEventHandler(""onResourceStop"", resourceRoot, function()
    for property in pairs(CONFIG.HANDLING) do setModelHandling(MODEL, property, nil) end
end)

-- door states: 0 shut, 1 ajar, 2 shut+damaged, 3 ajar+damaged, 4 missing; panel states 0..3 (3 = falls off)
local function damagePart(vehicle, partName, detach)
    local part = CONFIG.PARTS[partName]
    if not part then return end
    if part.kind == ""door"" then
        local state = getVehicleDoorState(vehicle, part.id)
        if not state or state == 4 then return end
        if detach then
            setVehicleDoorState(vehicle, part.id, 4, true)
        elseif state < 2 then
            setVehicleDoorState(vehicle, part.id, state + 2)
        end
    else
        local state = getVehiclePanelState(vehicle, part.id)
        if not state then return end
        if detach then
            setVehiclePanelState(vehicle, part.id, 3)
        elseif state < 2 then
            setVehiclePanelState(vehicle, part.id, 2)
        end
    end
end

local lastHit = {}
addEvent(HIT_EVENT, true)
addEventHandler(HIT_EVENT, resourceRoot, function(vehicle, zone, impulse, up)
    -- Only trust the real sender: it must be driving this vehicle.
    if not client or not isElement(vehicle) or getElementType(vehicle) ~= ""vehicle"" then return end
    if getElementModel(vehicle) ~= MODEL or getVehicleController(vehicle) ~= client then return end
    if type(impulse) ~= ""number"" or impulse ~= impulse or not CONFIG.ZONES[zone] then return end
    local now = getTickCount()
    if lastHit[vehicle] and now - lastHit[vehicle] < 250 then return end
    lastHit[vehicle] = now

    if impulse < CONFIG.DAMAGE_FORCE then return end
    local detach = CONFIG.DETACH_FORCE > 0 and impulse >= CONFIG.DETACH_FORCE
    for _, partName in ipairs(CONFIG.ZONES[zone]) do damagePart(vehicle, partName, detach) end
    if zone == ""front"" and type(up) == ""number"" and up > 0.4 then damagePart(vehicle, ""windscreen"", false) end
    for _, light in ipairs(CONFIG.ZONE_LIGHTS[zone] or {}) do setVehicleLightState(vehicle, light, 1) end
end)

addEventHandler(""onElementDestroy"", root, function() lastHit[source] = nil end)

-- /veh: spawn the converted vehicle in front of you and put you in it.
addCommandHandler(""veh"", function(player)
    local x, y, z = getElementPosition(player)
    local rz = select(3, getElementRotation(player))
    local a = math.rad(rz + 90)
    local v = createVehicle(MODEL, x + math.cos(a) * 5, y + math.sin(a) * 5, z + 1, 0, 0, rz)
    if v then
        setVehicleColor(v, 255, 255, 255, 40, 40, 40)
        warpPedIntoVehicle(player, v)
    end
end)

local function playerVehicle(player)
    local v = getPedOccupiedVehicle(player)
    if v and getElementModel(v) == MODEL then return v end
    outputChatBox(""Get in the converted vehicle first (/veh)."", player, 255, 120, 0)
end

-- /dmgfix: repair the vehicle you are in.
addCommandHandler(""dmgfix"", function(player)
    local v = playerVehicle(player)
    if v then fixVehicle(v) end
end)

-- /dmgtest [ms]: damage every part step by step (default 1500 ms per step) for visual checking.
local tests = {}
addCommandHandler(""dmgtest"", function(player, _, ms)
    local v = playerVehicle(player)
    if not v then return end
    if tests[v] and isTimer(tests[v]) then killTimer(tests[v]) end
    local steps = { { ""repair"", function() fixVehicle(v) end } }
    local function add(label, fn) steps[#steps + 1] = { label, fn } end
    local order = { ""bump_front"", ""bonnet"", ""wing_lf"", ""wing_rf"", ""door_lf"", ""door_rf"", ""door_lr"", ""door_rr"", ""boot"", ""bump_rear"", ""windscreen"" }
    for _, name in ipairs(order) do
        local part = CONFIG.PARTS[name]
        if part and part.kind == ""door"" then
            add(name .. "": damaged (_dam)"", function() setVehicleDoorState(v, part.id, 2) end)
            add(name .. "": damaged, open"", function() setVehicleDoorState(v, part.id, 3); setVehicleDoorOpenRatio(v, part.id, 1, 500) end)
            add(name .. "": knocked off"", function() setVehicleDoorState(v, part.id, 4, true) end)
        elseif part then
            add(name .. "": damaged (_dam)"", function() setVehiclePanelState(v, part.id, 1) end)
            add(name .. "": badly damaged"", function() setVehiclePanelState(v, part.id, 2) end)
            add(name .. "": knocked off"", function() setVehiclePanelState(v, part.id, 3) end)
        end
    end
    add(""lights broken"", function() for i = 0, 3 do setVehicleLightState(v, i, 1) end end)
    add(""tyres flat"", function() setVehicleWheelStates(v, 1, 1, 1, 1) end)
    add(""health 600: white steam"", function() setElementHealth(v, 600) end)
    add(""health 300: black smoke"", function() setElementHealth(v, 300) end)
    add(""done - /dmgfix repairs it"", function() end)

    local i = 0
    local delay = math.max(250, tonumber(ms) or 1500)
    tests[v] = setTimer(function()
        i = i + 1
        if not isElement(v) or not steps[i] then
            if tests[v] and isTimer(tests[v]) then killTimer(tests[v]) end
            tests[v] = nil
            return
        end
        steps[i][2]()
        outputChatBox((""dmgtest %d/%d: %s""):format(i, #steps, steps[i][1]), player, 120, 200, 255)
    end, delay, #steps)
end)
";
    }
}
