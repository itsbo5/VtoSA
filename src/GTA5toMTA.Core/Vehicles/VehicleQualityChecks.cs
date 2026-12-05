using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using GTA5toMTA.Core.Mesh;
using GTA5toMTA.Core.RenderWare;
using GTA5toMTA.Core.Reporting;

namespace GTA5toMTA.Core.Vehicles
{
    /// <summary>
    /// Quality gates for converted vehicles, run on the files actually written (re-parsed with DffReader/TxdReader).
    /// Failures mark the asset as failed; soft limits are warnings.
    /// </summary>
    public static class VehicleQualityChecks
    {
        public static readonly string[] RequiredFrames =
        {
            "chassis_dummy", "chassis", "wheel_lf_dummy", "wheel_rf_dummy", "wheel_lb_dummy", "wheel_rb_dummy",
            "headlights", "taillights", "ped_frontseat"
        };

        /// <summary>Soft triangle budget for a whole vehicle (reference SA vehicle: ~48k).</summary>
        public const int VehicleTriangleBudget = 60000;

        public static List<(string Check, bool Passed, string Detail)> Evaluate(string dffPath, string txdPath, VehicleConversionResult veh)
        {
            var results = new List<(string, bool, string)>();
            var dff = DffReader.ReadAndValidate(dffPath);
            var frameNames = new HashSet<string>(dff.Frames.Select(f => f.Name), StringComparer.OrdinalIgnoreCase);

            // 1. Frame tree
            var missingFrames = RequiredFrames.Where(f => !frameNames.Contains(f)).ToList();
            results.Add(("frame-tree", missingFrames.Count == 0,
                missingFrames.Count == 0 ? $"{dff.FrameCount} frames, all required SA dummies present" : "missing: " + string.Join(", ", missingFrames)));

            // 1b. Damage frames: every *_ok part has a *_dam twin, both children of their *_dummy, which is a child of
            // chassis_dummy; _ok and _dam share the dummy's pivot and have geometry with the same topology.
            var dmgProblems = new List<string>();
            int dmgParts = 0;
            int chassisDummy = dff.Frames.FindIndex(f => string.Equals(f.Name, "chassis_dummy", StringComparison.OrdinalIgnoreCase));
            for (int i = 0; i < dff.Frames.Count; i++)
            {
                string n = dff.Frames[i].Name;
                if (!n.EndsWith("_ok", StringComparison.OrdinalIgnoreCase)) continue;
                string stem = n.Substring(0, n.Length - 3);
                int parent = dff.Frames[i].ParentIndex;
                if (parent < 0 || !string.Equals(dff.Frames[parent].Name, stem + "_dummy", StringComparison.OrdinalIgnoreCase))
                    continue;   // sub-parts like plate_rear_ok hang under another part; only dummy-level parts are panels
                dmgParts++;
                if (dff.Frames[parent].ParentIndex != chassisDummy) dmgProblems.Add($"{stem}_dummy is not under chassis_dummy");
                int dam = dff.Frames.FindIndex(f => string.Equals(f.Name, stem + "_dam", StringComparison.OrdinalIgnoreCase));
                if (dam < 0) { if (veh.Profile?.EmitDamageParts != false) dmgProblems.Add($"{stem}_dam missing"); continue; }
                if (dff.Frames[dam].ParentIndex != parent) dmgProblems.Add($"{stem}_dam is not under {stem}_dummy");
                if (dff.Frames[i].Position.LengthSquared() > 1e-8f || dff.Frames[dam].Position.LengthSquared() > 1e-8f)
                    dmgProblems.Add($"{stem}_ok/_dam are offset from the dummy pivot");
                var okG = dff.Atomics.Where(a => a.FrameIndex == i).Select(a => dff.Geometries[a.GeometryIndex]).ToList();
                var damG = dff.Atomics.Where(a => a.FrameIndex == dam).Select(a => dff.Geometries[a.GeometryIndex]).ToList();
                if (okG.Count == 0) dmgProblems.Add($"{stem}_ok has no geometry");
                // Part 10: a generated _dam is subdivided before it is dented, so its counts differ from _ok (stock SA
                // _dam meshes differ too). It must have geometry and use the same textures, so the TXD matches.
                if (damG.Count == 0) dmgProblems.Add($"{stem}_dam has no geometry");
                var okTex = new HashSet<string>(okG.SelectMany(g => g.Materials).Select(m => m.TextureName ?? ""), StringComparer.OrdinalIgnoreCase);
                var damTex = new HashSet<string>(damG.SelectMany(g => g.Materials).Select(m => m.TextureName ?? ""), StringComparer.OrdinalIgnoreCase);
                if (!okTex.SetEquals(damTex)) dmgProblems.Add($"{stem}_dam uses other textures than {stem}_ok");
            }
            results.Add(("damage-frames", dmgProblems.Count == 0,
                dmgProblems.Count == 0 ? $"{dmgParts} damage part(s) with _ok/_dam under their dummy" : string.Join("; ", dmgProblems)));

            int wheelAtomics = dff.Atomics.Count(a => a.FrameIndex >= 0 && a.FrameIndex < dff.Frames.Count &&
                                                     string.Equals(dff.Frames[a.FrameIndex].Name, "wheel", StringComparison.OrdinalIgnoreCase));
            results.Add(("wheel-atomic", wheelAtomics > 0, $"{wheelAtomics} atomic(s) on 'wheel' frame(s)"));

            // 2. No prelit / pure-white vertex colours on vehicles (the blown-out-white bug)
            int prelitGeoms = dff.Geometries.Count(g => (g.Flags & DffWriter.RpGeometryPrelit) != 0);
            int nightGeoms = dff.Geometries.Count(g => g.HasNightColors);
            results.Add(("no-prelit", prelitGeoms == 0 && nightGeoms == 0,
                $"{prelitGeoms} prelit geometries, {nightGeoms} with night colours (vehicles must have none)"));

            // 3. Glass has alpha
            int glassMats = veh.AllMaterials.Count(m => m.Role == nameof(VehicleMaterialRole.Glass));
            var alphaMats = dff.Geometries.SelectMany(g => g.Materials).Count(m => m.Color.A < 255);
            HashSet<string> alphaTextures = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var txdNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrEmpty(txdPath) && File.Exists(txdPath))
            {
                foreach (var t in TxdReader.ReadAndValidate(txdPath).Textures)
                {
                    txdNames.Add(t.Name);
                    if (t.HasAlpha) alphaTextures.Add(t.Name);
                }
            }
            bool glassOk = glassMats == 0 || alphaMats > 0 ||
                           dff.Geometries.SelectMany(g => g.Materials).Any(m => m.TextureName != null && alphaTextures.Contains(m.TextureName));
            results.Add(("glass-alpha", glassOk, $"{glassMats} glass material(s); {alphaMats} DFF material(s) with alpha < 255"));

            // 3b. Opaque materials must not reference alpha textures: SA blends any material whose raster has alpha,
            // so GTA V diffuse alpha (paint masks) would make bodywork see-through.
            var leaks = veh.AllMaterials.Where(m => !m.HasAlpha && !string.IsNullOrEmpty(m.DiffuseTextureName) && alphaTextures.Contains(m.DiffuseTextureName))
                .Select(m => m.DiffuseTextureName).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            int opaqueMats = veh.AllMaterials.Count(m => !m.HasAlpha);
            results.Add(("opaque-alpha", leaks.Count == 0,
                leaks.Count == 0
                    ? $"{opaqueMats} opaque material(s), none uses an alpha texture; {alphaTextures.Count} alpha texture(s) in TXD"
                    : $"opaque materials use alpha textures: {string.Join(", ", leaks)}"));

            // 4. Texture names: every diffuse reference resolvable in the TXD, <= 31 chars
            var refs = dff.Geometries.SelectMany(g => g.Materials).Select(m => m.TextureName).Where(n => !string.IsNullOrEmpty(n))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var unresolved = refs.Where(n => !txdNames.Contains(n)).ToList();
            var tooLong = refs.Where(n => n.Length > 31).ToList();
            results.Add(("texture-names", unresolved.Count == 0 && tooLong.Count == 0,
                unresolved.Count == 0 && tooLong.Count == 0
                    ? $"{refs.Count} referenced textures all present in TXD"
                    : $"unresolved: {string.Join(", ", unresolved)}; too long: {string.Join(", ", tooLong)}"));

            // 5. SA plugins: MatFX atomic flag + Reflection/Specular material plugins
            int atomicsWithFx = dff.Atomics.Count(a => a.HasMatFxFlag);
            int matsTotal = dff.Geometries.Sum(g => g.Materials.Count);
            int matsWithRefl = dff.Geometries.SelectMany(g => g.Materials).Count(m => m.ReflectionIntensity.HasValue);
            int matsWithEnv = dff.Geometries.SelectMany(g => g.Materials).Count(m => m.EnvMapCoefficient.HasValue);
            results.Add(("sa-plugins", atomicsWithFx == dff.Atomics.Count && matsWithRefl == matsTotal,
                $"MatFX atomics {atomicsWithFx}/{dff.Atomics.Count}; reflection materials {matsWithRefl}/{matsTotal}; env-mapped {matsWithEnv}"));

            // 5b. Light lenses must not mirror the environment (SA light markers identify them in the written DFF)
            var profile = veh.Profile ?? new VehicleProfile();
            var lightMarkers = new[] { profile.HeadlightLeft, profile.HeadlightRight, profile.TaillightLeft, profile.TaillightRight }
                .Where(c => c != null).Select(c => (c.R, c.G, c.B)).ToHashSet();
            var lensMats = dff.Geometries.SelectMany(g => g.Materials).Where(m => lightMarkers.Contains((m.Color.R, m.Color.G, m.Color.B))).ToList();
            var shinyLens = lensMats.Where(m => m.ReflectionIntensity > profile.MaxLensReflection + 1e-4f).ToList();
            results.Add(("lens-reflection", shinyLens.Count == 0,
                shinyLens.Count == 0
                    ? $"{lensMats.Count} light-marker material(s), reflection <= {profile.MaxLensReflection}"
                    : $"{shinyLens.Count} light-marker material(s) above {profile.MaxLensReflection}: max {shinyLens.Max(m => m.ReflectionIntensity):0.###}"));

            // 5d. Lights: SA switches head/tail lights by these marker materials; a car without them has no working
            // lights in game (0 lights is an error, a missing front or rear pair a failure too).
            var allMats = dff.Geometries.SelectMany(g => g.Materials).ToList();
            int Count(RgbaSetting c) => c == null ? 0 : allMats.Count(m => m.Color.R == c.R && m.Color.G == c.G && m.Color.B == c.B);
            int hl = Count(profile.HeadlightLeft), hr = Count(profile.HeadlightRight), tl = Count(profile.TaillightLeft), tr = Count(profile.TaillightRight);
            bool front = hl + hr > 0, rear = tl + tr > 0;
            // SA draws the head/tail coronas and the headlight beam at these dummies: both must be in the DFF
            bool dummies = frameNames.Contains("headlights") && frameNames.Contains("taillights");
            string dummyInfo = veh.LightDummySources.Count > 0 ? "; dummies: " + string.Join(", ", veh.LightDummySources.Select(kv => $"{kv.Key} from {kv.Value}")) : "";
            results.Add(("lights", front && rear && dummies,
                $"light-marker materials: headlight L {hl} / R {hr}, taillight L {tl} / R {tr}" + dummyInfo +
                (hl + hr + tl + tr == 0 ? " - the vehicle has 0 lights (no lens material uses a vehicle_lights/lightsemissive shader)"
                    : !front ? " - no headlight materials" : !rear ? " - no taillight materials" : !dummies ? " - headlights/taillights dummy missing" : "")));

            // 5e. Lenses keep their alpha. Only real alpha data counts: material alpha < 255 must survive as material
            // alpha on the light-marker materials. (Lenses translucent only by GTA V render bucket have no alpha to keep;
            // texture alpha is kept by the texture step, which strips it only from textures no translucent material uses.)
            var srcLens = veh.AllMaterials.Where(m => m.Role == nameof(VehicleMaterialRole.Lights)).ToList();
            int srcMatAlpha = srcLens.Count(m => m.DiffuseColor.A < 255);
            int bucketOnly = srcLens.Count(m => m.HasAlpha && m.DiffuseColor.A == 255);
            int outMatAlpha = lensMats.Count(m => m.Color.A < 255);
            int outTexAlpha = lensMats.Count(m => m.Color.A == 255 && m.TextureName != null && alphaTextures.Contains(m.TextureName));
            results.Add(("lens-alpha", srcMatAlpha == 0 || outMatAlpha > 0,
                $"source lenses: {srcMatAlpha} with material alpha, {bucketOnly} translucent by render bucket only (no alpha data); " +
                $"DFF light-marker materials: {outMatAlpha} with material alpha, {outTexAlpha} with an alpha texture"));

            // 5f. Coronas from the GTA V light data
            results.Add(("coronas", !veh.CoronasExpected || dff.TotalLight2dfxCount > 0,
                veh.CoronasExpected
                    ? $"{dff.TotalLight2dfxCount} 2DFX corona(s) written from {veh.SourceLightCount} GTA V light(s)"
                    : $"{dff.TotalLight2dfxCount} extra 2DFX corona(s); {(veh.SourceLightCount == 0 ? "the source has no light data" : "export off (ExportVehicle2dfxLights)")} " +
                      "(the head/tail light coronas do not need 2DFX: SA draws them at the headlights/taillights dummies when the lights are on)"));

            // 5c. Normals of the written geometry: none (or almost none) may point into the surface
            var normals = new NormalStats();
            var doc = DffOpt.DffDocument.Parse(File.ReadAllBytes(dffPath));
            var byFrame = NormalsByFrame(doc);
            foreach (var f in byFrame) normals.Add(f.Stats);
            // name the frames that hold the flipped normals, so a failure says where to look
            var worst = byFrame.Where(f => f.Stats.Flipped > 0).OrderByDescending(f => f.Stats.Flipped).Take(6)
                .Select(f => $"{f.Frame} {f.Stats.Flipped}/{f.Stats.Vertices}").ToList();
            results.Add(("normals", normals.FlippedPercent <= profile.MaxFlippedNormalsPercent,
                $"{normals} (limit {profile.MaxFlippedNormalsPercent}% flipped)" +
                (worst.Count > 0 ? $"; most flipped in: {string.Join(", ", worst)}" : "")));

            // 6. Limits
            int maxVerts = dff.Geometries.Count == 0 ? 0 : dff.Geometries.Max(g => g.VertexCount);
            results.Add(("geometry-limits", maxVerts <= 65535, $"max {maxVerts} vertices in one geometry"));

            // 7. Embedded collision (re-read from the DFF): SA sphere layout, clearance, damage pieces, shadow mesh
            var col = dff.EmbeddedCollision;
            if (col == null)
            {
                results.Add(("collision", false, "no COL3 embedded in the DFF"));
            }
            else
            {
                var problems = new List<string>();
                if (col.Spheres.Count < 4) problems.Add($"only {col.Spheres.Count} spheres");
                if (col.Spheres.Any(s => s.Surface.Material != VehicleCollisionBuilder.SurfaceCar)) problems.Add("sphere surface is not CAR (63)");

                var world = VehicleExtrasWriter.ComputeFrameWorld(veh.Scene.Frames);
                var wheelZ = veh.Scene.Frames.Select((f, i) => (f, i))
                    .Where(x => x.f.Name != null && x.f.Name.StartsWith("wheel_", StringComparison.OrdinalIgnoreCase) && x.f.Name.EndsWith("_dummy", StringComparison.OrdinalIgnoreCase))
                    .Select(x => world[x.i].Translation.Z).ToList();
                float lowestSphere = col.Spheres.Count > 0 ? col.Spheres.Min(s => s.Center.Z - s.Radius) : 0f;
                if (wheelZ.Count > 0 && veh.WheelDiameter > 0)
                {
                    float wheelBottom = wheelZ.Average() - veh.WheelDiameter * 0.5f;
                    if (lowestSphere < wheelBottom + 0.1f)
                        problems.Add($"sphere bottom {lowestSphere:0.###} is within 10 cm of the wheel bottom {wheelBottom:0.###} (car would scrape)");
                }

                var pieces = new HashSet<byte>(col.Spheres.Select(s => s.Surface.Flag));
                foreach (var door in new[] { "door_lf", "door_rf", "door_lr", "door_rr" })
                    if (frameNames.Contains(door + "_ok") && !pieces.Contains(VehicleCollisionBuilder.PieceIds[door]))
                        problems.Add($"no sphere tagged {door}");
                if (col.ShadowFaceCount == 0) problems.Add("no shadow mesh");

                string pieceList = string.Join(", ", col.Spheres.GroupBy(s => s.Surface.Flag).OrderBy(g => g.Key)
                    .Select(g => $"{VehicleCollisionBuilder.PieceName(g.Key)}x{g.Count()}"));
                results.Add(("collision", problems.Count == 0, problems.Count == 0
                    ? $"{col.Spheres.Count} spheres ({pieceList}), {col.FaceCount} faces, {col.ShadowFaceCount} shadow faces, lowest sphere Z {lowestSphere:0.###}"
                    : string.Join("; ", problems)));
            }

            return results;
        }

        /// <summary>Normal statistics of each written geometry, under the name of the frame its atomic hangs on.</summary>
        public static List<(string Frame, NormalStats Stats)> NormalsByFrame(DffOpt.DffDocument doc)
        {
            var frameOf = new Dictionary<int, string>();
            foreach (var a in doc.Atomics)
            {
                var (fi, gi) = DffOpt.DffDocument.AtomicIndices(a);
                if (!frameOf.ContainsKey(gi)) frameOf[gi] = doc.Frames[fi].Name ?? $"frame{fi}";
            }
            var list = new List<(string, NormalStats)>();
            for (int gi = 0; gi < doc.Geometries.Count; gi++)
            {
                var g = doc.Geometries[gi];
                if (!g.Editable || g.Normals == null) continue;
                var mv = new List<MeshVertex>(g.VertexCount);
                for (int i = 0; i < g.VertexCount; i++) mv.Add(new MeshVertex { Position = g.Positions[i], Normal = g.Normals[i] });
                list.Add((frameOf.TryGetValue(gi, out var n) ? n : $"geometry{gi}",
                    NormalRepair.Measure(mv, g.Triangles.Select(t => new MeshTriangle(t.A, t.B, t.C, t.Mat)).ToList())));
            }
            return list;
        }

        public static void Run(AssetReport report, string dffPath, string txdPath, VehicleConversionResult veh)
        {
            if (string.IsNullOrEmpty(dffPath) || !File.Exists(dffPath)) return;
            try
            {
                foreach (var (check, passed, detail) in Evaluate(dffPath, txdPath, veh))
                {
                    if (passed) report.Logs.Add($"[QC pass] {check}: {detail}");
                    else
                    {
                        report.Errors.Add($"[QC FAIL] {check}: {detail}");
                        report.SelfCheckPassed = false;
                    }
                }
                // the whole DFF (with _dam copies) against the whole budget
                int budget = veh.Decimation?.TotalBudget > 0 ? veh.Decimation.TotalBudget : veh.Decimation?.Budget > 0 ? veh.Decimation.Budget : VehicleTriangleBudget;
                if (report.PolyCount > budget)
                    report.Warnings.Add($"[QC] {report.PolyCount} triangles (with _dam copies) exceeds the vehicle budget of {budget} (reference SA vehicle ~48k). " +
                                        (veh.Decimation == null ? "Enable simplification (--decimate 150k / 100k / 60k)."
                                            : "The simplifier stopped at its error, spike and UV limits; see the [plan] lines for where the triangles are."));
                else
                    report.Logs.Add($"[QC pass] triangle-budget: {report.PolyCount} DFF triangles <= {budget}");
            }
            catch (Exception ex)
            {
                report.Errors.Add($"[QC FAIL] could not re-read output: {ex.Message}");
                report.SelfCheckPassed = false;
            }
        }
    }
}
