using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json;
using GTA5toMTA.Core.Config;
using GTA5toMTA.Core.RenderWare;

namespace GTA5toMTA.Core.Vehicles
{
    /// <summary>
    /// Writes everything needed to load and check a converted vehicle besides the DFF/TXD:
    /// self-check JSON, MTA test resource (meta.xml + client.lua), vehicles.ide line + notes, optional OBJ preview.
    /// </summary>
    public static class VehicleExtrasWriter
    {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        public static List<string> Write(string targetDir, string outName, VehicleConversionResult veh, IReadOnlyList<string> missingTextures, ConversionConfig config)
        {
            var written = new List<string>();
            var scene = veh.Scene;
            var world = ComputeFrameWorld(scene.Frames);
            var profile = veh.Profile ?? VehicleProfile.Default;

            Vector3 FramePos(string name)
            {
                int i = scene.Frames.FindIndex(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase));
                return i >= 0 ? world[i].Translation : Vector3.Zero;
            }

            string handlingIdRaw = outName.ToUpperInvariant();
            var handling = VehicleHandlingSuggestion.Build(handlingIdRaw.Length > 13 ? handlingIdRaw.Substring(0, 13) : handlingIdRaw,
                veh.OverallBounds, FramePos("wheel_lf_dummy").Y, FramePos("wheel_lb_dummy").Y, profile.Damage);

            // 1. Self-check report
            var trisPerFrame = new SortedDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var g in scene.Geometries)
            {
                string fn = scene.Frames[g.FrameIndex].Name;
                trisPerFrame[fn] = (trisPerFrame.TryGetValue(fn, out int n) ? n : 0) + g.Mesh.Triangles.Count;
            }
            var b = veh.OverallBounds;
            var report = new
            {
                vehicle = outName,
                boundsMeters = new { min = V(b.Min), max = V(b.Max), size = V(b.Size) },
                wheels = new
                {
                    diameter = Math.Round(veh.WheelDiameter, 3),
                    width = Math.Round(veh.WheelWidth, 3),
                    meshCenterOffsetCm = Math.Round(veh.WheelCenterOffset * 100f, 2),
                    rearScale = Math.Round(veh.RearWheelScale, 3),
                    sourceRearWheel = veh.RearWheelDiameter > 0
                        ? new { triangles = veh.RearWheelSourceTriangles, diameter = Math.Round(veh.RearWheelDiameter, 3), width = Math.Round(veh.RearWheelWidth, 3), exported = false, reason = "SA uses one wheel model per vehicle; only the size is kept (wheelScaleRear, MTA rear_axle)" }
                        : null,
                    mode = profile.WheelMode.ToString(),
                    dummies = new Dictionary<string, float[]>
                    {
                        ["wheel_lf_dummy"] = V(FramePos("wheel_lf_dummy")),
                        ["wheel_rf_dummy"] = V(FramePos("wheel_rf_dummy")),
                        ["wheel_lb_dummy"] = V(FramePos("wheel_lb_dummy")),
                        ["wheel_rb_dummy"] = V(FramePos("wheel_rb_dummy"))
                    }
                },
                counts = new
                {
                    frames = scene.Frames.Count,
                    atomics = scene.Geometries.Count,
                    vertices = scene.Geometries.Sum(g => g.Mesh.Vertices.Count),
                    triangles = scene.Geometries.Sum(g => g.Mesh.Triangles.Count),
                    trianglesPerFrame = trisPerFrame
                },
                decimation = veh.Decimation == null ? null : new
                {
                    budget = veh.Decimation.Budget,
                    trianglesBefore = veh.Decimation.TrianglesBefore,
                    trianglesAfter = veh.Decimation.TrianglesAfter,
                    reachedBudget = veh.Decimation.ReachedBudget,
                    protectedVertices = veh.Decimation.LockedVertices,
                    seconds = veh.Decimation.Seconds,
                    partsBeforeAfter = veh.Decimation.Parts,
                    rolesBeforeAfter = veh.Decimation.Roles,
                    totalBudget = veh.Decimation.TotalBudget,
                    errorScale = veh.Decimation.ErrorScale,
                    maxErrorMm = veh.Decimation.MaxErrorMm,
                    categoriesBeforeAfter = veh.Decimation.Categories.ToDictionary(kv => kv.Key.ToString(), kv => kv.Value),
                    categoryLimitMm = veh.Decimation.CategoryLimitMm.ToDictionary(kv => kv.Key.ToString(), kv => kv.Value),
                    damageAllowance = veh.Decimation.DamageAllowance,
                    damageTriangles = veh.Decimation.DamageTriangles,
                    damagePartsCapOutput = veh.Decimation.DamageParts,
                    plan = veh.Decimation.PlanLines()
                },
                size = veh.Size == null ? null : new
                {
                    triangles = veh.Size.Triangles,
                    trianglesWithoutDam = veh.Size.TrianglesWithoutDam,
                    vertices = veh.Size.Vertices,
                    geometries = veh.Size.Geometries,
                    dffBytes = veh.Size.DffBytes,
                    txdBytes = veh.Size.TxdBytes,
                    textures = veh.Size.Textures,
                    textureDecodedBytes = veh.Size.TextureDecodedBytes,
                    textureStoredBytes = veh.Size.TextureStoredBytes,
                    vertexBufferBytes = veh.Size.VertexBufferBytes,
                    indexBufferBytes = veh.Size.IndexBufferBytes,
                    estimatedGpuBytes = veh.Size.GpuBytes,
                    warnings = veh.Size.Warnings,
                    notes = veh.Size.Notes
                },
                simplifiedFidelity = veh.SimplifiedFidelity == null ? null : new
                {
                    passed = veh.SimplifiedFidelity.Passed,
                    summary = veh.SimplifiedFidelity.Summary(),
                    failures = veh.SimplifiedFidelity.Failures,
                    silhouettePercent = veh.SimplifiedFidelity.SilhouettePercent.Select(v => Math.Round(v, 3)).ToArray(),
                    parts = veh.SimplifiedFidelity.Parts.Select(p => new
                    {
                        part = p.Part,
                        referenceTriangles = p.ReferenceTriangles,
                        outputTriangles = p.OutputTriangles,
                        maxRefToOutMm = Math.Round(p.MaxRefToOutMm, 2),
                        maxOutToRefMm = Math.Round(p.MaxOutToRefMm, 2),
                        worstRatio = Math.Round(p.WorstRatio, 2),
                        worstAt = p.WorstAt,
                        meanNormalDeg = Math.Round(p.MeanNormalDeg, 2),
                        over45Percent = Math.Round(p.Over45Percent, 3)
                    }).ToList()
                },
                collision = veh.Collision == null ? null : new
                {
                    spheres = veh.Collision.Spheres.Select(s => new
                    {
                        center = V(s.Center),
                        radius = Math.Round(s.Radius, 3),
                        piece = VehicleCollisionBuilder.PieceName(s.Surface.Flag)
                    }).ToList(),
                    faces = veh.Collision.Faces.Count,
                    shadowFaces = veh.Collision.ShadowFaces.Count,
                    boundsMin = V(veh.Collision.Bounds.Min),
                    boundsMax = V(veh.Collision.Bounds.Max)
                },
                damage = new
                {
                    replacedModelId = profile.ReplaceModelId,
                    parts = veh.DamageParts.Select(d => new
                    {
                        part = d.Part,
                        source = d.Source,
                        triangles = d.Triangles,
                        damaged = d.Damaged,
                        intensity = d.Intensity,
                        maxDeformationM = Math.Round(d.MaxDeformation, 3),
                        hinge = d.HingeLocal
                    }).ToList(),
                    fromGtaV = veh.DamageParts.Where(d => d.Source == "bone").Select(d => d.Part).ToList(),
                    splitFromBody = veh.DamageParts.Where(d => d.Source == "split").Select(d => d.Part).ToList(),
                    missing = veh.DamageParts.Where(d => d.Source == "missing").Select(d => d.Part).ToList(),
                    engineBayPanelTriangles = veh.EngineBayTriangles
                },
                handling = new
                {
                    line = handling.Line,
                    mass = handling.Mass,
                    turnMass = handling.TurnMass,
                    dragCoeff = handling.DragCoeff,
                    centerOfMass = V(handling.CenterOfMass),
                    collisionDamageMultiplier = handling.CollisionDamageMultiplier
                },
                missingTextures,
                shaderRoles = veh.ShaderRoles,
                unmappedShaders = veh.ShaderRoles.Where(kv => kv.Value.StartsWith("?")).Select(kv => kv.Key).ToList(),
                frameTree = BuildFrameTree(scene.Frames)
            };
            string reportPath = Path.Combine(targetDir, $"{outName}.vehicle-report.json");
            File.WriteAllText(reportPath, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            written.Add(reportPath);

            // 2. vehicles.ide line + handling notes (measured values only; nothing invented)
            float wheelSize = veh.WheelDiameter > 0 ? veh.WheelDiameter : 0.7f;
            string upperName = outName.ToUpperInvariant();
            var ide = new StringBuilder();
            ide.AppendLine("# vehicles.ide (GTA SA) - id, model, txd, type, handlingId, gxtName, anims, class, freq, level, comprules, wheelModel, wheelScaleFront, wheelScaleRear, upgradeClass");
            // handling.cfg identifiers allow up to 13 characters; GXT keys only 7.
            string handlingId = upperName.Length > 13 ? upperName.Substring(0, 13) : upperName;
            string gxtName = upperName.Length > 7 ? upperName.Substring(0, 7) : upperName;
            float rearWheelSize = veh.RearWheelDiameter > 0 ? veh.RearWheelDiameter : wheelSize;
            ide.AppendLine(string.Format(Inv, "{0}, {1}, {1}, car, {2}, {4}, null, normal, 10, 0, 0, -1, {3:0.###}, {5:0.###}, -1",
                profile.ReplaceModelId, outName, handlingId, wheelSize, gxtName, rearWheelSize));
            if (veh.RearWheelDiameter > 0)
                ide.AppendLine(string.Format(Inv, "# The source has a separate rear wheel ({0} triangles, diameter {1:0.###} m, width {2:0.###} m). SA uses one wheel model, so the rear shows the front wheel scaled to this diameter.",
                    veh.RearWheelSourceTriangles, veh.RearWheelDiameter, veh.RearWheelWidth));
            ide.AppendLine();
            ide.AppendLine("# Measured from the converted model (use these when tuning handling.cfg / setModelHandling):");
            ide.AppendLine(string.Format(Inv, "#   size (m)            X={0:0.###} Y={1:0.###} Z={2:0.###}", b.Size.X, b.Size.Y, b.Size.Z));
            ide.AppendLine(string.Format(Inv, "#   wheel diameter (m)  {0:0.###}  width {1:0.###}", veh.WheelDiameter, veh.WheelWidth));
            var lf = FramePos("wheel_lf_dummy");
            var lb = FramePos("wheel_lb_dummy");
            ide.AppendLine(string.Format(Inv, "#   wheelbase (m)       {0:0.###}", Math.Abs(lf.Y - lb.Y)));
            ide.AppendLine(string.Format(Inv, "#   track (m)           {0:0.###}", Math.Abs(FramePos("wheel_rf_dummy").X - lf.X)));
            ide.AppendLine(string.Format(Inv, "#   wheel centre Z (m)  {0:0.###} (relative to model origin)", lf.Z));
            ide.AppendLine(string.Format(Inv, "#   wheel bottom Z (m)  {0:0.###}  lowest model point Z {1:0.###} (should be the wheel bottom or above)", lf.Z - wheelSize * 0.5f, b.Min.Z));
            ide.AppendLine("# Handling: start from the replaced model's handling line; SA derives wheel rest positions from the dummies above");
            ide.AppendLine("# and the radius from the wheel scale, so keep the IDE wheel scale equal to the measured diameter.");
            string idePath = Path.Combine(targetDir, $"{outName}.vehicles-ide.txt");
            File.WriteAllText(idePath, ide.ToString());
            written.Add(idePath);

            string handlingPath = Path.Combine(targetDir, $"{outName}.handling.txt");
            File.WriteAllText(handlingPath, handling.ToText(profile.ReplaceModelId));
            written.Add(handlingPath);

            // 3. MTA test resource (copies dff/txd so the folder works as-is in server/mods/deathmatch/resources)
            string resDir = Path.Combine(targetDir, $"mta_{outName}");
            Directory.CreateDirectory(resDir);
            foreach (var ext in new[] { ".dff", ".txd" })
            {
                string src = Path.Combine(targetDir, outName + ext);
                if (File.Exists(src)) File.Copy(src, Path.Combine(resDir, outName + ext), overwrite: true);
            }
            File.WriteAllText(Path.Combine(resDir, "meta.xml"), VehicleMtaScripts.Meta(outName, profile.ReplaceModelId));
            File.WriteAllText(Path.Combine(resDir, "client.lua"), VehicleMtaScripts.Client(outName, veh, profile, handling));
            File.WriteAllText(Path.Combine(resDir, "server.lua"), VehicleMtaScripts.Server(outName, veh, profile, handling));
            written.Add(Path.Combine(resDir, "meta.xml"));
            written.Add(Path.Combine(resDir, "client.lua"));
            written.Add(Path.Combine(resDir, "server.lua"));

            // 4. Optional OBJ preview (frames applied; one group per frame, one material per DFF material)
            if (config.WriteDebugPreview)
            {
                string objPath = Path.Combine(targetDir, $"{outName}.preview.obj");
                string texDir = $"{outName}.preview_textures";
                WriteObj(objPath, scene, world, texDir);
                written.Add(objPath);

                // Textures decoded from the TXD as written (not from the source), so the preview shows what SA gets.
                string txdPath = Path.Combine(targetDir, outName + ".txd");
                if (File.Exists(txdPath))
                {
                    string dir = Path.Combine(targetDir, texDir);
                    Directory.CreateDirectory(dir);
                    foreach (var t in TxdReader.ReadAndValidate(txdPath, decodePixels: true).Textures)
                    {
                        string png = Path.Combine(dir, t.Name + ".png");
                        Textures.RgbaImage.FromRgba(t.Rgba, t.Width, t.Height).SavePng(png);
                        written.Add(png);
                    }
                }
            }

            return written;
        }

        private static float[] V(Vector3 v) => new[] { (float)Math.Round(v.X, 3), (float)Math.Round(v.Y, 3), (float)Math.Round(v.Z, 3) };

        public static Matrix4x4[] ComputeFrameWorld(IReadOnlyList<DffFrameNode> frames)
        {
            var world = new Matrix4x4[frames.Count];
            var done = new bool[frames.Count];
            Matrix4x4 Get(int i)
            {
                if (done[i]) return world[i];
                var f = frames[i];
                var local = f.Rotation;
                local.M41 = f.Position.X; local.M42 = f.Position.Y; local.M43 = f.Position.Z; local.M44 = 1f;
                world[i] = (f.ParentIndex >= 0 && f.ParentIndex < frames.Count && f.ParentIndex != i) ? local * Get(f.ParentIndex) : local;
                done[i] = true;
                return world[i];
            }
            for (int i = 0; i < frames.Count; i++) Get(i);
            return world;
        }

        private static List<string> BuildFrameTree(IReadOnlyList<DffFrameNode> frames)
        {
            var lines = new List<string>();
            void Walk(int idx, int depth)
            {
                var f = frames[idx];
                lines.Add(string.Format(Inv, "{0}{1} ({2:0.###}, {3:0.###}, {4:0.###})", new string(' ', depth * 2), f.Name, f.Position.X, f.Position.Y, f.Position.Z));
                for (int c = 0; c < frames.Count; c++)
                    if (frames[c].ParentIndex == idx && c != idx) Walk(c, depth + 1);
            }
            for (int i = 0; i < frames.Count; i++)
                if (frames[i].ParentIndex < 0) Walk(i, 0);
            return lines;
        }

        private static void WriteObj(string path, DffScene scene, Matrix4x4[] world, string texDir)
        {
            var sb = new StringBuilder();
            var mtl = new StringBuilder();
            string mtlName = Path.GetFileNameWithoutExtension(path) + ".mtl";
            sb.AppendLine($"mtllib {mtlName}");
            var matNames = new Dictionary<string, string>();
            int vBase = 1;
            int gi = 0;
            foreach (var g in scene.Geometries)
            {
                var m = world[g.FrameIndex];
                sb.AppendLine($"g {scene.Frames[g.FrameIndex].Name}_{gi++}");
                foreach (var v in g.Mesh.Vertices)
                {
                    var p = Vector3.Transform(v.Position, m);
                    sb.AppendLine(string.Format(Inv, "v {0:0.#####} {1:0.#####} {2:0.#####}", p.X, p.Y, p.Z));
                }
                foreach (var v in g.Mesh.Vertices)
                    sb.AppendLine(string.Format(Inv, "vt {0:0.#####} {1:0.#####}", v.Uv.X, 1f - v.Uv.Y)); // OBJ is bottom-left origin
                foreach (var v in g.Mesh.Vertices)
                {
                    var n = Vector3.Normalize(Vector3.TransformNormal(v.Normal, m));
                    sb.AppendLine(string.Format(Inv, "vn {0:0.####} {1:0.####} {2:0.####}", n.X, n.Y, n.Z));
                }
                foreach (var grp in g.Mesh.Triangles.GroupBy(t => t.MaterialIndex))
                {
                    var mat = g.Mesh.Materials[grp.Key];
                    string key = $"{mat.DiffuseTextureName}|{mat.DiffuseColor.R},{mat.DiffuseColor.G},{mat.DiffuseColor.B},{mat.DiffuseColor.A}";
                    if (!matNames.TryGetValue(key, out string mn))
                    {
                        mn = $"m{matNames.Count}_{mat.DiffuseTextureName ?? "untextured"}";
                        matNames[key] = mn;
                        mtl.AppendLine($"newmtl {mn}");
                        mtl.AppendLine(string.Format(Inv, "Kd {0:0.###} {1:0.###} {2:0.###}", mat.DiffuseColor.R / 255f, mat.DiffuseColor.G / 255f, mat.DiffuseColor.B / 255f));
                        mtl.AppendLine(string.Format(Inv, "d {0:0.###}", mat.DiffuseColor.A / 255f));
                        if (!string.IsNullOrEmpty(mat.DiffuseTextureName)) mtl.AppendLine($"map_Kd {texDir}/{mat.DiffuseTextureName}.png");
                        mtl.AppendLine();
                    }
                    sb.AppendLine($"usemtl {mn}");
                    foreach (var t in grp)
                    {
                        int a = t.A + vBase, b = t.B + vBase, c = t.C + vBase;
                        sb.AppendLine($"f {a}/{a}/{a} {b}/{b}/{b} {c}/{c}/{c}");
                    }
                }
                vBase += g.Mesh.Vertices.Count;
            }
            File.WriteAllText(path, sb.ToString());
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(path) ?? ".", mtlName), mtl.ToString());
        }
    }
}
