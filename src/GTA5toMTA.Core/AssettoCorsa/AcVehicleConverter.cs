using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using GTA5toMTA.Core.Collision;
using GTA5toMTA.Core.Config;
using GTA5toMTA.Core.Mesh;
using GTA5toMTA.Core.Pipeline;
using GTA5toMTA.Core.RenderWare;
using GTA5toMTA.Core.Reporting;
using GTA5toMTA.Core.Textures;
using GTA5toMTA.Core.Vehicles;

namespace GTA5toMTA.Core.AssettoCorsa
{
    /// <summary>
    /// Converts an Assetto Corsa (.kn5) vehicle + optional external skin/texture files into a complete
    /// GTA:SA / MTA:SA vehicle (.dff with embedded COL3 + dummies + damage + gloss, .txd, .col, extras).
    /// </summary>
    public static class AcVehicleConverter
    {
        public sealed class AcConversionOutput
        {
            public VehicleConversionResult VehicleResult { get; set; }
            public List<ConvertedTexture> Textures { get; set; } = new List<ConvertedTexture>();
            public List<TextureSourceItem> RawTextureSources { get; set; } = new List<TextureSourceItem>();
            public AssetReport Report { get; set; }
        }

        public sealed class TextureSourceItem
        {
            public string Name { get; set; }
            public string OriginalFileName { get; set; }
            public byte[] RawBytes { get; set; }
        }

        public static AcConversionOutput ConvertKn5ToVehicle(
            Kn5Document kn5,
            string vehicleName,
            ConversionConfig config,
            IReadOnlyDictionary<string, byte[]> externalTextures = null,
            bool skipBlurMeshes = true,
            bool rightHandDriveOverride = false)
        {
            if (kn5 == null) throw new ArgumentNullException(nameof(kn5));
            if (config == null) throw new ArgumentNullException(nameof(config));
            config.Validate();

            var sw = Stopwatch.StartNew();
            var profile = VehicleProfile.Load(config.VehicleProfilePath);
            var result = new VehicleConversionResult { Profile = profile };

            var partBuckets = new Dictionary<string, VehicleConverter.PartMeshAccumulator>(StringComparer.OrdinalIgnoreCase);
            var chassisSplitFlags = new List<bool>();
            var acNodePositions = new Dictionary<string, Vector3>(StringComparer.OrdinalIgnoreCase);
            var dummyHints = new Dictionary<string, Vector3>(StringComparer.OrdinalIgnoreCase);

            var skippedBlurCount = 0;
            void WalkNode(Kn5Node node, Matrix4x4 parentWorld, string currentPart, bool insideInactiveOrHidden)
            {
                if (node == null) return;
                string upper = (node.Name ?? string.Empty).Trim().ToUpperInvariant();
                bool hidden = insideInactiveOrHidden || !node.Active || !node.IsVisible;

                if (ShouldSkipAcNode(upper, skipBlurMeshes))
                {
                    if (upper.Contains("BLUR", StringComparison.Ordinal)) skippedBlurCount++;
                    return;
                }

                Matrix4x4 world = node.NodeClass == Kn5NodeClass.Dummy
                    ? node.Transform * parentWorld
                    : parentWorld;

                Vector3 worldPosSa = AcToSaPos(world.Translation, config.ScaleFactor);
                if (!string.IsNullOrWhiteSpace(node.Name))
                    acNodePositions.TryAdd(node.Name.Trim(), worldPosSa);

                string nodePart = MapAcNodeToSaPart(upper, currentPart);

                // Track dummy center hints cleanly (ignore baked-origin (0,0,0) FBX container dummies)
                if (node.NodeClass == Kn5NodeClass.Dummy && worldPosSa.LengthSquared() > 0.01f)
                {
                    if (upper.Contains("WHEEL_LF") || upper.Contains("HUB_LF")) dummyHints.TryAdd("wheel_lf", worldPosSa);
                    else if (upper.Contains("WHEEL_RF") || upper.Contains("HUB_RF")) dummyHints.TryAdd("wheel_rf", worldPosSa);
                    else if (upper.Contains("WHEEL_LR") || upper.Contains("WHEEL_LB") || upper.Contains("HUB_LR")) dummyHints.TryAdd("wheel_lr", worldPosSa);
                    else if (upper.Contains("WHEEL_RR") || upper.Contains("WHEEL_RB") || upper.Contains("HUB_RR")) dummyHints.TryAdd("wheel_rr", worldPosSa);
                    else if (upper == "STEER_HR" || upper == "STEER_LR" || upper.Contains("STEERINGWHEEL") || (upper.Contains("STEER") && !upper.Contains("COLUMN"))) dummyHints.TryAdd("steeringwheel", worldPosSa);
                    else if (upper.Contains("EXHAUST")) dummyHints.TryAdd("exhaust", worldPosSa);
                    else if (upper.Contains("DOOR_LF") || upper == "DOOR_L" || upper == "GEO_DOOR_L") dummyHints.TryAdd("door_lf", worldPosSa);
                    else if (upper.Contains("DOOR_RF") || upper == "DOOR_R" || upper == "GEO_DOOR_R") dummyHints.TryAdd("door_rf", worldPosSa);
                    else if (upper.Contains("DOOR_LR") || upper.Contains("DOOR_LB")) dummyHints.TryAdd("door_lr", worldPosSa);
                    else if (upper.Contains("DOOR_RR") || upper.Contains("DOOR_RB")) dummyHints.TryAdd("door_rr", worldPosSa);
                    else if (upper == "HEADLIGHT_L" || upper == "POPUP_L" || upper == "POPUP_HEADLIGHT_L") dummyHints.TryAdd("headlight_l", worldPosSa);
                    else if (upper == "HEADLIGHT_R" || upper == "POPUP_R" || upper == "POPUP_HEADLIGHT_R") dummyHints.TryAdd("headlight_r", worldPosSa);
                    else if ((upper.Contains("HOOD") || upper.Contains("BONNET")) && !upper.Contains("SUB")) dummyHints.TryAdd("bonnet", worldPosSa);
                    else if ((upper.Contains("BOOT") || upper.Contains("TRUNK")) && !upper.Contains("SUB")) dummyHints.TryAdd("boot", worldPosSa);
                    else if ((upper.Contains("SEAT_L") || upper.Contains("DRIVER_SEAT")) && !upper.Contains("WINDOW") && !upper.Contains("GLASS") && !upper.Contains("LEXAN")) dummyHints.TryAdd("seat_l", worldPosSa);
                }

                if ((node.NodeClass == Kn5NodeClass.Mesh || node.NodeClass == Kn5NodeClass.SkinnedMesh) &&
                    !hidden && node.Vertices.Length > 0 && node.Indices.Length >= 3)
                {
                    if (nodePart == "wheel_lf_src" || nodePart == "wheel_rf_src" ||
                        nodePart == "wheel_lb_src" || nodePart == "wheel_rb_src")
                    {
                        // Store wheel under right-front "wheel" or wheel_lf_src
                        string bucketKey = nodePart == "wheel_rf_src" ? "wheel" : nodePart;
                        AddKn5MeshToBucket(kn5, node, world, config, profile, result, partBuckets, bucketKey);
                    }
                    else
                    {
                        int prevTriCount = string.Equals(nodePart, "chassis", StringComparison.OrdinalIgnoreCase) &&
                                           partBuckets.TryGetValue("chassis", out var chAcc)
                            ? chAcc.Triangles.Count
                            : 0;
                        AddKn5MeshToBucket(kn5, node, world, config, profile, result, partBuckets, nodePart);
                        if (string.Equals(nodePart, "chassis", StringComparison.OrdinalIgnoreCase) &&
                            partBuckets.TryGetValue("chassis", out var chAccAfter))
                        {
                            bool canSplit = IsMergedPanelSplitCandidate(node.Name);
                            while (chassisSplitFlags.Count < chAccAfter.Triangles.Count)
                                chassisSplitFlags.Add(canSplit);
                        }
                    }
                }

                foreach (var ch in node.Children)
                    WalkNode(ch, world, nodePart, hidden);
            }

            if (kn5.Root != null)
                WalkNode(kn5.Root, Matrix4x4.Identity, "chassis", false);

            if (skippedBlurCount > 0)
                result.Logs.Add($"Assetto Corsa: skipped {skippedBlurCount} wheel/rim blur mesh node(s).");

            // Ensure primary "wheel" comes from RF or mirrored LF
            if (!partBuckets.ContainsKey("wheel") && partBuckets.TryGetValue("wheel_lf_src", out var lfWheel))
            {
                var rfAcc = new VehicleConverter.PartMeshAccumulator("wheel");
                Vector3 lfCenter = dummyHints.TryGetValue("wheel_lf", out var lfc) ? lfc : lfWheel.ComputeCenter();
                Vector3 rfCenter = dummyHints.TryGetValue("wheel_rf", out var rfc) ? rfc : new Vector3(-lfCenter.X, lfCenter.Y, lfCenter.Z);
                for (int i = 0; i < lfWheel.Vertices.Count; i++)
                {
                    var v = lfWheel.Vertices[i];
                    var local = v.Position - lfCenter;
                    v.Position = new Vector3(-local.X, local.Y, local.Z) + rfCenter;
                    v.Normal = new Vector3(-v.Normal.X, v.Normal.Y, v.Normal.Z);
                    rfAcc.Vertices.Add(v);
                }
                foreach (var t in lfWheel.Triangles)
                    rfAcc.Triangles.Add(new MeshTriangle(t.A, t.C, t.B, t.MaterialIndex));
                rfAcc.Materials.AddRange(lfWheel.Materials);
                partBuckets["wheel"] = rfAcc;
            }
            foreach (var rearKey in new[] { "wheel_lb_src", "wheel_rb_src" })
            {
                if (partBuckets.TryGetValue(rearKey, out var rear) && rear.Triangles.Count > 0)
                {
                    var rb = BoundingBox3.FromVertices(rear.Vertices);
                    if (result.RearWheelDiameter <= 0f)
                    {
                        result.RearWheelDiameter = Math.Max(rb.Size.Y, rb.Size.Z);
                        result.RearWheelWidth = rb.Size.X;
                    }
                    result.RearWheelSourceTriangles += rear.Triangles.Count;
                }
            }
            partBuckets.Remove("wheel_lf_src");
            partBuckets.Remove("wheel_lb_src");
            partBuckets.Remove("wheel_rb_src");

            ExtractMergedAcBodyPanels(partBuckets, chassisSplitFlags, dummyHints, result, config.ScaleFactor);

            var allVerts = new List<MeshVertex>();
            foreach (var acc in partBuckets.Values) allVerts.AddRange(acc.Vertices);
            if (allVerts.Count == 0)
                throw new InvalidOperationException($"Assetto Corsa .kn5 '{vehicleName}' produced zero triangles.");

            var overallBounds = BoundingBox3.FromVertices(allVerts);
            result.OverallBounds = overallBounds;

            var scene = new DffScene { OptimizeBinMeshStrips = config.OptimizeDff };
            int rootIdx = VehicleConverter.AddFrame(scene, VehicleConverter.CleanFrameName(vehicleName, "ac_vehicle"), -1, Vector3.Zero);
            int chassisDummyIdx = VehicleConverter.AddFrame(scene, "chassis_dummy", rootIdx, Vector3.Zero);
            int chassisFrameIdx = VehicleConverter.AddFrame(scene, "chassis", chassisDummyIdx, Vector3.Zero);

            var partFrameMap = new Dictionary<string, (int FrameIdx, Vector3 WorldOrigin)>(StringComparer.OrdinalIgnoreCase)
            {
                ["chassis"] = (chassisFrameIdx, Vector3.Zero)
            };
            var damFrameMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            Vector3 ResolveWheelPos(string hintKey, float sx, float sy)
            {
                if (dummyHints.TryGetValue(hintKey, out var p)) return p;
                return new Vector3(
                    overallBounds.Center.X + sx * overallBounds.Size.X * 0.42f,
                    overallBounds.Center.Y + sy * overallBounds.Size.Y * 0.30f,
                    overallBounds.Min.Z + Math.Min(0.42f, overallBounds.Size.Z * 0.25f));
            }

            Vector3 lfW = ResolveWheelPos("wheel_lf", -1f, 1f);
            Vector3 rfW = ResolveWheelPos("wheel_rf", 1f, 1f);
            Vector3 lbW = ResolveWheelPos("wheel_lr", -1f, -1f);
            Vector3 rbW = ResolveWheelPos("wheel_rr", 1f, -1f);

            int lfDummyIdx = VehicleConverter.AddFrame(scene, "wheel_lf_dummy", chassisDummyIdx, lfW);
            int rfDummyIdx = VehicleConverter.AddFrame(scene, "wheel_rf_dummy", chassisDummyIdx, rfW);
            int wheelFrameIdx = -1;
            if (partBuckets.ContainsKey("wheel"))
            {
                wheelFrameIdx = VehicleConverter.AddFrame(scene, "wheel", rfDummyIdx, Vector3.Zero);
                partFrameMap["wheel"] = (wheelFrameIdx, rfW);
            }
            int lbDummyIdx = VehicleConverter.AddFrame(scene, "wheel_lb_dummy", chassisDummyIdx, lbW);
            int rbDummyIdx = VehicleConverter.AddFrame(scene, "wheel_rb_dummy", chassisDummyIdx, rbW);

            var extraWheelFrames = new List<int>();
            if (wheelFrameIdx >= 0 && profile.WheelMode == VehicleWheelMode.ExplicitFour)
            {
                var flipZ = Matrix4x4.CreateRotationZ((float)Math.PI);
                extraWheelFrames.Add(VehicleConverter.AddFrame(scene, "wheel", lfDummyIdx, Vector3.Zero, flipZ));
                extraWheelFrames.Add(VehicleConverter.AddFrame(scene, "wheel", lbDummyIdx, Vector3.Zero, flipZ));
                extraWheelFrames.Add(VehicleConverter.AddFrame(scene, "wheel", rbDummyIdx, Vector3.Zero));
            }

            void RegisterPart(string hintKey, string dummyName, string partName)
            {
                if (!partBuckets.TryGetValue(partName, out var acc) || acc.Vertices.Count == 0) return;
                Vector3 pos = dummyHints.TryGetValue(hintKey, out var h)
                    ? h
                    : VehicleDamage.EstimateHinge(partName, BoundingBox3.FromVertices(acc.Vertices));
                int dIdx = VehicleConverter.AddFrame(scene, dummyName, chassisDummyIdx, pos);
                int pIdx = VehicleConverter.AddFrame(scene, partName, dIdx, Vector3.Zero);
                partFrameMap[partName] = (pIdx, pos);
                if (profile.EmitDamageParts && partName.EndsWith("_ok", StringComparison.OrdinalIgnoreCase))
                {
                    string damName = partName.Substring(0, partName.Length - 3) + "_dam";
                    damFrameMap[partName] = VehicleConverter.AddFrame(scene, damName, dIdx, Vector3.Zero);
                }
            }

            RegisterPart("door_lf", "door_lf_dummy", "door_lf_ok");
            RegisterPart("door_rf", "door_rf_dummy", "door_rf_ok");
            RegisterPart("door_lr", "door_lr_dummy", "door_lr_ok");
            RegisterPart("door_rr", "door_rr_dummy", "door_rr_ok");
            RegisterPart("bonnet", "bonnet_dummy", "bonnet_ok");
            RegisterPart("boot", "boot_dummy", "boot_ok");
            RegisterPart("bump_f", "bump_front_dummy", "bump_front_ok");
            RegisterPart("bump_r", "bump_rear_dummy", "bump_rear_ok");
            RegisterPart("windscreen", "windscreen_dummy", "windscreen_ok");

            if (partBuckets.TryGetValue("misc_a", out var popupAcc) && popupAcc.Vertices.Count > 0)
            {
                Vector3 basePivot;
                if (dummyHints.TryGetValue("headlight_l", out var hlP) && dummyHints.TryGetValue("headlight_r", out var hrP))
                    basePivot = new Vector3(0f, (hlP.Y + hrP.Y) * 0.5f, (hlP.Z + hrP.Z) * 0.5f);
                else if (dummyHints.TryGetValue("headlight_l", out var hlOnly))
                    basePivot = new Vector3(0f, hlOnly.Y, hlOnly.Z);
                else if (dummyHints.TryGetValue("headlight_r", out var hrOnly))
                    basePivot = new Vector3(0f, hrOnly.Y, hrOnly.Z);
                else
                {
                    var bb = BoundingBox3.FromVertices(popupAcc.Vertices);
                    basePivot = new Vector3(0f, bb.Min.Y, bb.Max.Z);
                }
                // Tuck hinge slightly forward (+0.055 Y) and lower (-0.080 Z) inside bucket so ZR-350 (~45 deg) stays flush without flying too high
                Vector3 popupPivot = new Vector3(0f, basePivot.Y + 0.055f * config.ScaleFactor, basePivot.Z - 0.080f * config.ScaleFactor);
                int miscAIdx = VehicleConverter.AddFrame(scene, "misc_a", chassisDummyIdx, popupPivot);
                partFrameMap["misc_a"] = (miscAIdx, popupPivot);
                result.Logs.Add($"Popup headlights mapped to 'misc_a' at ({popupPivot.X:F2}, {popupPivot.Y:F2}, {popupPivot.Z:F2}) — use ID 477 (ZR-350) for automatic flip-up on lights ON.");
            }

            // Lights, exhaust, engine, ped seats
            var c = overallBounds.Center;
            var s = overallBounds.Size;
            VehicleConverter.AddFrame(scene, "headlights", chassisDummyIdx, new Vector3(s.X * 0.35f, overallBounds.Max.Y - 0.1f, c.Z));
            VehicleConverter.AddFrame(scene, "taillights", chassisDummyIdx, new Vector3(s.X * 0.35f, overallBounds.Min.Y + 0.1f, c.Z));
            Vector3 exPos = dummyHints.TryGetValue("exhaust", out var ex) ? ex : new Vector3(-s.X * 0.25f, overallBounds.Min.Y + 0.05f, overallBounds.Min.Z + 0.25f);
            VehicleConverter.AddFrame(scene, "exhaust", chassisDummyIdx, exPos);
            VehicleConverter.AddFrame(scene, "engine", chassisDummyIdx, new Vector3(c.X, c.Y + s.Y * 0.28f, c.Z));

            float wheelZ = (lfW.Z + rfW.Z) * 0.5f;
            float minSeatZ = wheelZ + 0.02f;
            float maxSeatZ = Math.Max(minSeatZ + 0.04f, overallBounds.Max.Z - 0.74f);
            bool hasSteer = dummyHints.TryGetValue("steeringwheel", out var steerPos);
            bool isRhd = rightHandDriveOverride || (hasSteer && steerPos.X > 0.12f);
            float seatAbsX = hasSteer ? Math.Clamp(Math.Abs(steerPos.X), 0.30f, s.X * 0.32f) : Math.Max(0.36f, s.X * 0.21f);
            float seatY = hasSteer ? steerPos.Y - 0.42f : c.Y - s.Y * 0.03f;
            float seatZ = hasSteer ? Math.Clamp(steerPos.Z - 0.35f, minSeatZ, maxSeatZ) : Math.Clamp(minSeatZ + 0.10f, minSeatZ, maxSeatZ);
            if (dummyHints.TryGetValue("seat_l", out var seatPos) && seatPos.LengthSquared() > 1e-4f && seatPos.Z <= maxSeatZ + 0.05f)
            {
                seatAbsX = Math.Clamp(Math.Abs(seatPos.X), 0.28f, s.X * 0.32f);
                seatY = seatPos.Y;
                seatZ = Math.Clamp(seatPos.Z, minSeatZ, maxSeatZ);
            }
            VehicleConverter.AddFrame(scene, "ped_frontseat", chassisDummyIdx, new Vector3(isRhd ? -seatAbsX : seatAbsX, seatY, seatZ));

            var partProcConfig = new ConversionConfig
            {
                MaxTextureSize = config.MaxTextureSize,
                ForcePowerOfTwo = config.ForcePowerOfTwo,
                TargetLod = config.TargetLod,
                PolyBudget = 0,
                CollisionMode = config.CollisionMode,
                ScaleFactor = 1.0f,
                PivotMode = PivotMode.Keep,
                WeldVertices = config.WeldVertices,
                VerifyNormals = config.VerifyNormals,
                AutoFlipInvertedNormals = false,
                EnableDayNightLighting = false,
                NightLightScale = config.NightLightScale,
                OptimizeDff = config.OptimizeDff
            };

            var processedParts = new List<(string Key, MeshData Mesh, List<int> Frames)>();
            foreach (var kv in partBuckets)
            {
                if (!partFrameMap.TryGetValue(kv.Key, out var target))
                    target = partFrameMap["chassis"];

                var mesh = kv.Value.ToMeshData(kv.Key, target.WorldOrigin, overallBounds.Center);
                if (mesh.Triangles.Count == 0 || mesh.Vertices.Count == 0) continue;

                var processed = MeshProcessor.Process(mesh, partProcConfig, out var meshWarnings);
                result.Warnings.AddRange(meshWarnings);
                if (kv.Key == "wheel")
                    VehicleConverter.MeasureWheel(processed, result);

                var frameTargets = new List<int> { target.FrameIdx };
                if (damFrameMap.TryGetValue(kv.Key, out int damIdx)) frameTargets.Add(damIdx);
                if (kv.Key == "wheel") frameTargets.AddRange(extraWheelFrames);
                processedParts.Add((kv.Key, processed, frameTargets));
            }

            int budget = config.EffectiveVehicleTriangleBudget;
            var simplify = profile.Simplify ?? new SimplifySettings();
            var damFrameIds = new HashSet<int>(damFrameMap.Values);
            bool damGenerated = profile.Damage.GenerateDamagedMeshes && damFrameIds.Count > 0;
            if (budget > 0)
            {
                int target = damGenerated ? (int)Math.Round(budget / (1.0 + simplify.DamageShare)) : budget;
                var sp = processedParts.Select(p => new SimplifyPart
                {
                    Key = p.Key,
                    Mesh = p.Mesh,
                    Copies = Math.Max(1, p.Frames.Count(f => !damFrameIds.Contains(f))),
                    Origin = partFrameMap.TryGetValue(p.Key, out var fm) ? fm.WorldOrigin : Vector3.Zero
                }).ToList();
                result.Decimation = VehicleSimplifier.Run(sp, target, profile, result.Logs, result.Warnings, out var simplifyRef);
                result.SimplifyReference = simplifyRef;
                result.Decimation.TotalBudget = budget;
                for (int i = 0; i < processedParts.Count; i++) processedParts[i] = (processedParts[i].Key, sp[i].Mesh, processedParts[i].Frames);
                result.Decimated = true;
            }

            foreach (var part in processedParts)
            {
                if (config.VerifyNormals)
                    result.NormalsRepaired += NormalRepair.Repair(part.Mesh, profile.NormalHardEdgeAngle, profile.NormalReplaceAngle);
            }

            // Generate _dam twins for openable/detachable parts
            int restTris = processedParts.Sum(p => p.Mesh.Triangles.Count * Math.Max(1, p.Frames.Count(f => !damFrameIds.Contains(f))));
            int damAllowance = (int)(simplify.DamageShare * restTris);
            int damSourceTris = processedParts.Where(p => damFrameMap.TryGetValue(p.Key, out int di) && p.Frames.Contains(di)).Sum(p => p.Mesh.Triangles.Count);
            var damaged = new List<(string Key, MeshData Mesh, List<int> Frames)>();
            foreach (var (key, mesh, frames) in processedParts)
            {
                if (!damFrameMap.TryGetValue(key, out int damIdx) || !frames.Contains(damIdx)) continue;
                float intensity = profile.Damage.GenerateDamagedMeshes ? profile.Damage.GetIntensity(key) : 0f;
                int cap = damSourceTris > 0 ? Math.Max(4, (int)((long)damAllowance * mesh.Triangles.Count / damSourceTris)) : 0;
                var damMesh = VehicleDamage.MakeDamaged(mesh, key, intensity, profile.Damage.MaxDentDepth, profile.Damage.Seed, out _,
                    profile.Damage, out var undeformed, out float chordError, cap, out _);
                if (intensity > 0f)
                {
                    NormalRepair.Repair(damMesh, profile.NormalHardEdgeAngle, profile.NormalReplaceAngle);
                    DamageMeshCheck.FixTurnedNormals(undeformed, damMesh);
                }
                frames.Remove(damIdx);
                damaged.Add((key + "#dam", damMesh, new List<int> { damIdx }));
            }
            processedParts.AddRange(damaged);

            foreach (var (key, processed, frameTargets) in processedParts)
            {
                if (!key.EndsWith("#dam", StringComparison.Ordinal))
                    foreach (var mat in processed.Materials)
                        result.AllMaterials.Add(mat);

                foreach (var layer in VehicleConverter.SplitOpaqueAndTranslucent(processed))
                {
                    var splitParts = MeshSplitter.SplitByVertexLimit(layer);
                    foreach (var sp in splitParts)
                    {
                        foreach (int frameIdx in frameTargets)
                        {
                            scene.Geometries.Add(new DffGeometryBinding
                            {
                                Mesh = sp,
                                FrameIndex = frameIdx,
                                Ambient = profile.SurfaceAmbient,
                                Specular = profile.SurfaceSpecular,
                                Diffuse = profile.SurfaceDiffuse
                            });
                        }
                    }
                    result.PartMeshCount += splitParts.Count;
                }
            }

            var ordered = scene.Geometries.OrderBy(g => g.Mesh.Materials.Any(m => m.HasAlpha) ? 1 : 0).ToList();
            scene.Geometries.Clear();
            scene.Geometries.AddRange(ordered);
            scene.MatFxAtomics = true;

            VehicleConverter.PlaceLightDummiesOnLenses(scene, profile, null, result);

            // If car has pop-up headlights (misc_a), place 'headlights' dummy at their OPEN (~45 deg) lens center so coronas align with raised pods
            if (partFrameMap.TryGetValue("misc_a", out var miscInfo))
            {
                var lensVerts = scene.Geometries
                    .Where(g => g.FrameIndex == miscInfo.FrameIdx && g.Mesh != null)
                    .SelectMany(g => g.Mesh.Triangles
                        .Where(t => (uint)t.MaterialIndex < (uint)g.Mesh.Materials.Count &&
                                    g.Mesh.Materials[t.MaterialIndex].Role == nameof(VehicleMaterialRole.Lights))
                        .SelectMany(t => new[] { g.Mesh.Vertices[t.A].Position, g.Mesh.Vertices[t.B].Position, g.Mesh.Vertices[t.C].Position }))
                    .Where(p => p.X > 0.05f)
                    .ToList();
                var fallbackVerts = lensVerts.Count > 0 ? lensVerts : scene.Geometries
                    .Where(g => g.FrameIndex == miscInfo.FrameIdx && g.Mesh != null)
                    .SelectMany(g => g.Mesh.Vertices.Select(v => v.Position))
                    .Where(p => p.X > 0.05f)
                    .ToList();
                if (fallbackVerts.Count > 0)
                {
                    Vector3 avgLocal = Vector3.Zero;
                    foreach (var v in fallbackVerts) avgLocal += v;
                    avgLocal /= fallbackVerts.Count;
                    Vector3 rotated = Vector3.Transform(avgLocal, Matrix4x4.CreateRotationX(0.785398f));
                    Vector3 openWorld = miscInfo.WorldOrigin + rotated;
                    var hlFrame = scene.Frames.FirstOrDefault(f => string.Equals(f.Name, "headlights", StringComparison.OrdinalIgnoreCase));
                    if (hlFrame != null)
                    {
                        hlFrame.Position = new Vector3(Math.Abs(openWorld.X), openWorld.Y, openWorld.Z);
                        result.Logs.Add($"Popup 'headlights' dummy raised to open lens center ({hlFrame.Position.X:F2}, {hlFrame.Position.Y:F2}, {hlFrame.Position.Z:F2}).");
                    }
                }
            }

            // Convert embedded KN5 textures + external skin overrides
            var nameMapper = new TextureNameMapper();
            var rawSources = BuildRawTextureMap(kn5, externalTextures);

            // Bake AC ksPerPixelMultiMap / NMDetail txDetail onto txDiffuse for non-paint materials (fixes white AO interiors/plastics/rims)
            BakeAcDetailTextures(kn5, rawSources, result, scene, config);

            // Separate shared atlas textures referenced by BOTH translucent & opaque materials into an opaque clone ("*_op")
            var hasTrans = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var hasOpaque = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var m in result.AllMaterials)
            {
                if (string.IsNullOrWhiteSpace(m.DiffuseTextureName)) continue;
                string k = m.DiffuseTextureName.Trim();
                if (m.HasAlpha) hasTrans.Add(k);
                else hasOpaque.Add(k);
            }

            var splitAtlas = new HashSet<string>(hasTrans.Where(k => hasOpaque.Contains(k)), StringComparer.OrdinalIgnoreCase);
            var forcedStripNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (splitAtlas.Count > 0)
            {
                var srcByKey = new Dictionary<string, TextureSourceItem>(StringComparer.OrdinalIgnoreCase);
                foreach (var rs in rawSources) srcByKey[rs.Name] = rs;
                foreach (var k in splitAtlas)
                {
                    if (!srcByKey.TryGetValue(k, out var origSrc)) continue;
                    string opName = k + "_op";
                    rawSources.Add(new TextureSourceItem { Name = opName, OriginalFileName = origSrc.OriginalFileName, RawBytes = origSrc.RawBytes });
                    forcedStripNames.Add(opName);
                }
                foreach (var m in result.AllMaterials)
                {
                    if (!m.HasAlpha && !string.IsNullOrWhiteSpace(m.DiffuseTextureName) && splitAtlas.Contains(m.DiffuseTextureName.Trim()))
                        m.DiffuseTextureName = m.DiffuseTextureName.Trim() + "_op";
                }
                foreach (var g in scene.Geometries)
                {
                    if (g?.Mesh?.Materials == null) continue;
                    foreach (var m in g.Mesh.Materials)
                    {
                        if (!m.HasAlpha && !string.IsNullOrWhiteSpace(m.DiffuseTextureName) && splitAtlas.Contains(m.DiffuseTextureName.Trim()))
                            m.DiffuseTextureName = m.DiffuseTextureName.Trim() + "_op";
                    }
                }
            }

            var referenced = new HashSet<string>(
                result.AllMaterials.Where(m => !string.IsNullOrWhiteSpace(m.DiffuseTextureName)).Select(m => m.DiffuseTextureName.Trim()),
                StringComparer.OrdinalIgnoreCase);

            var alphaModes = SingleAssetConverter.VehicleTextureAlphaModes(result.AllMaterials, result.Logs, hasTrans);
            foreach (var opName in forcedStripNames)
                alphaModes[opName] = TextureAlphaMode.Strip;
            // Force opaque-only AC materials (including opaque Lights/reflectors) to Strip alpha so opaque-alpha QC never fails
            foreach (var m in result.AllMaterials)
            {
                if (string.IsNullOrWhiteSpace(m.DiffuseTextureName)) continue;
                string k = m.DiffuseTextureName.Trim();
                if (!hasTrans.Contains(k) && (m.Role == null || !m.Role.StartsWith("Paint", StringComparison.Ordinal)))
                    alphaModes[k] = TextureAlphaMode.Strip;
            }
            var convertedTextures = new List<ConvertedTexture>();
            var convertedByOrig = new Dictionary<string, ConvertedTexture>(StringComparer.OrdinalIgnoreCase);

            foreach (var raw in rawSources)
            {
                if (config.PackOnlyReferencedTextures && !referenced.Contains(raw.Name)) continue;
                try
                {
                    var img = TextureProcessor.DecodeRawFileToRgba(raw.RawBytes, raw.OriginalFileName ?? raw.Name);
                    var mode = alphaModes.TryGetValue(raw.Name, out var am) ? am : TextureAlphaMode.Keep;
                    if (mode == TextureAlphaMode.CompositeOverWhite)
                    {
                        // If alpha is uniformly 0 across the entire AC Paint/AO texture, Strip preserves real panel shading while Paint1 marker tints it cleanly
                        bool anyNonZeroAlpha = false;
                        for (int p = 3; p < img.Data.Length; p += 4)
                        {
                            if (img.Data[p] > 0) { anyNonZeroAlpha = true; break; }
                        }
                        if (!anyNonZeroAlpha)
                            mode = TextureAlphaMode.Strip;
                    }
                    string normName = nameMapper.RegisterOrGet(raw.Name, out bool renamed);
                    if (renamed) result.Warnings.Add($"Texture '{raw.Name}' renamed to '{normName}'.");

                    var texCfg = config;
                    if (config.CompactVehicleTextures && config.MaxTextureSize > 512)
                    {
                        bool isHighResExterior = result.AllMaterials.Any(m =>
                            string.Equals(m.DiffuseTextureName?.Trim(), raw.Name, StringComparison.OrdinalIgnoreCase) &&
                            (m.Role == nameof(VehicleMaterialRole.Decal) || (m.Role != null && m.Role.StartsWith("Paint", StringComparison.Ordinal)) ||
                             raw.Name.Contains("skin", StringComparison.OrdinalIgnoreCase) || raw.Name.Contains("livery", StringComparison.OrdinalIgnoreCase)));
                        if (!isHighResExterior)
                        {
                            texCfg = config.Clone();
                            texCfg.MaxTextureSize = 512;
                        }
                    }

                    var ct = TextureProcessor.EncodeFromImage(img, raw.Name, normName, texCfg, result.Warnings, mode);
                    convertedTextures.Add(ct);
                    convertedByOrig[raw.Name] = ct;
                }
                catch (Exception texEx)
                {
                    result.Warnings.Add($"Failed converting AC texture '{raw.Name}': {texEx.Message}");
                }
            }

            // Fill any missing referenced textures cleanly with smart procedural stand-ins (with config fallback allowed or explicit standins)
            var standInConfig = config.Clone();
            standInConfig.AllowTextureStandIns = true;
            var present = new HashSet<string>(convertedTextures.Select(t => t.OriginalName), StringComparer.OrdinalIgnoreCase);
            var standIns = MissingTextures.Resolve(vehicleName, result.AllMaterials, present, nameMapper, standInConfig, result.Warnings,
                (orig, mat) =>
                {
                    var glassTint = mat.Role == nameof(VehicleMaterialRole.Glass) ? profile.GlassFallbackTint : null;
                    var st = GeneratedVehicleTextures.SmartStandIn(orig, mat.Role, nameMapper, standInConfig, result.Warnings, glassTint);
                    convertedByOrig[orig] = st;
                    return st;
                });
            convertedTextures.AddRange(standIns);

            foreach (var mat in result.AllMaterials)
            {
                if (mat.Role == nameof(VehicleMaterialRole.Glass))
                {
                    byte roleAlpha = profile.GetRole(VehicleMaterialRole.Glass).Alpha;
                    bool texAlpha = !string.IsNullOrEmpty(mat.DiffuseTextureName) &&
                                    convertedByOrig.TryGetValue(mat.DiffuseTextureName.Trim(), out var gt) && gt.HasAlpha;
                    var mc = mat.DiffuseColor;
                    mat.DiffuseColor = new RgbaColor(mc.R, mc.G, mc.B, texAlpha ? (byte)255 : roleAlpha);
                    mat.HasAlpha = true;
                }
                if (!string.IsNullOrEmpty(mat.DiffuseTextureName))
                    mat.DiffuseTextureName = nameMapper.ResolveForDff(mat.DiffuseTextureName);
            }

            result.Scene = scene;

            // Build GTA:SA vehicle COL3 (from visual proxy)
            if (config.CollisionMode != CollisionMode.Disabled || config.EmbedVehicleCollision)
            {
                var chassisVerts = scene.Geometries
                    .Where(g => g.FrameIndex >= 0 && g.FrameIndex < scene.Frames.Count &&
                                string.Equals(scene.Frames[g.FrameIndex].Name, "chassis", StringComparison.OrdinalIgnoreCase))
                    .SelectMany(g => g.Mesh.Vertices)
                    .ToList();
                var visualVerts = chassisVerts.Count > 0 ? chassisVerts : allVerts;
                var visualProxy = new MeshData { Name = vehicleName, Vertices = visualVerts, SourceBounds = overallBounds };
                var baseCol = ColConverter.Convert(null, visualProxy, vehicleName, config, result.Warnings);
                baseCol = VehicleCollisionBuilder.Build(result, baseCol, vehicleName, result.Logs);
                result.Collision = baseCol;
                if (baseCol != null && config.EmbedVehicleCollision)
                    scene.EmbeddedCol3Bytes = Col3Writer.Build(baseCol);
            }

            result.DummyCount = scene.Frames.Count;
            result.Light2dfxCount = scene.Lights2dfx.Count;

            sw.Stop();
            var report = new AssetReport
            {
                AssetName = vehicleName,
                SourcePath = vehicleName + ".kn5",
                Status = AssetStatus.Success,
                IsVehicle = true,
                DummyCount = result.DummyCount,
                Light2dfxCount = result.Light2dfxCount,
                HasEmbeddedCollision = scene.EmbeddedCol3Bytes != null,
                VertexCount = scene.Geometries.Sum(g => g.Mesh.Vertices.Count),
                PolyCount = scene.Geometries.Sum(g => g.Mesh.Triangles.Count),
                GeometryPartCount = scene.Geometries.Count,
                TextureCount = convertedTextures.Count,
                TextureStandIns = standIns.Count,
                SourceBounds = BoundingBoxDto.From(overallBounds),
                ElapsedMs = sw.Elapsed.TotalMilliseconds
            };
            report.Warnings.AddRange(result.Warnings);
            report.Logs.AddRange(result.Logs);

            return new AcConversionOutput
            {
                VehicleResult = result,
                Textures = convertedTextures,
                RawTextureSources = rawSources,
                Report = report
            };
        }

        public static AssetReport WriteConvertedVehicle(AcConversionOutput conv, string outputDir, string outName, ConversionConfig config, bool dryRun = false)
        {
            var report = conv.Report;
            report.AssetName = outName;
            if (dryRun)
            {
                report.Status = AssetStatus.DryRun;
                return report;
            }

            Directory.CreateDirectory(outputDir);
            string dffPath = Path.Combine(outputDir, $"{outName}.dff");
            DffWriter.WriteSceneFile(dffPath, conv.VehicleResult.Scene);
            report.DffPath = dffPath;

            string txdPath = null;
            if (conv.Textures.Count > 0)
            {
                txdPath = Path.Combine(outputDir, $"{outName}.txd");
                TxdWriter.WriteFile(txdPath, conv.Textures);
                report.TxdPath = txdPath;
            }

            string colPath = null;
            if (conv.VehicleResult.Collision != null && config.CollisionMode != CollisionMode.Disabled)
            {
                colPath = Path.Combine(outputDir, $"{outName}.col");
                Col3Writer.WriteFile(colPath, conv.VehicleResult.Collision);
                report.ColPath = colPath;
            }

            AssetValidator.ValidateOutputs(report, conv.VehicleResult.OverallBounds, dffPath, txdPath, colPath);
            VehicleQualityChecks.Run(report, dffPath, txdPath, conv.VehicleResult);
            try
            {
                var size = VehicleSizeReport.Measure(dffPath, txdPath, conv.Textures, config.VehicleSizeLimits);
                conv.VehicleResult.Size = size;
                report.Logs.Add("[size] " + size.Summary());
            }
            catch { }

            try
            {
                VehicleExtrasWriter.Write(outputDir, outName, conv.VehicleResult, new List<string>(), config);
            }
            catch { }

            report.Status = report.SelfCheckPassed ? AssetStatus.Success : AssetStatus.Failed;
            return report;
        }

        private static List<TextureSourceItem> BuildRawTextureMap(Kn5Document kn5, IReadOnlyDictionary<string, byte[]> externalTextures)
        {
            var map = new Dictionary<string, TextureSourceItem>(StringComparer.OrdinalIgnoreCase);
            foreach (var tex in kn5.Textures)
            {
                if (tex?.RawBytes == null || tex.RawBytes.Length == 0 || string.IsNullOrWhiteSpace(tex.Name)) continue;
                string orig = tex.Name.Trim();
                string key = Path.GetFileNameWithoutExtension(orig);
                if (string.IsNullOrWhiteSpace(key)) key = orig;
                map[key] = new TextureSourceItem { Name = key, OriginalFileName = orig, RawBytes = tex.RawBytes };
            }
            if (externalTextures != null)
            {
                foreach (var kv in externalTextures)
                {
                    if (kv.Value == null || kv.Value.Length == 0 || string.IsNullOrWhiteSpace(kv.Key)) continue;
                    string orig = kv.Key.Trim();
                    string key = Path.GetFileNameWithoutExtension(orig);
                    if (string.IsNullOrWhiteSpace(key)) key = orig;
                    map[key] = new TextureSourceItem { Name = key, OriginalFileName = orig, RawBytes = kv.Value };
                }
            }
            return map.Values.ToList();
        }

        private static void AddKn5MeshToBucket(
            Kn5Document kn5,
            Kn5Node node,
            Matrix4x4 world,
            ConversionConfig config,
            VehicleProfile profile,
            VehicleConversionResult result,
            Dictionary<string, VehicleConverter.PartMeshAccumulator> buckets,
            string partName)
        {
            Kn5Material km = (node.MaterialId >= 0 && node.MaterialId < kn5.Materials.Count) ? kn5.Materials[node.MaterialId] : null;
            var mat = CreateAcMaterial(km, node.Name, partName, config, profile, out bool isEmissive);

            if (!buckets.TryGetValue(partName, out var acc))
                buckets[partName] = acc = new VehicleConverter.PartMeshAccumulator(partName);

            int vc = node.Vertices.Length;
            var verts = new MeshVertex[vc];
            for (int i = 0; i < vc; i++)
            {
                var v = node.Vertices[i];
                Vector3 wp = Vector3.Transform(v.Position, world);
                Vector3 wn = Vector3.TransformNormal(v.Normal, world);
                Vector3 sp = AcToSaPos(wp, config.ScaleFactor);
                Vector3 sn = AcToSaPos(wn, 1f);
                if (sn.LengthSquared() > 1e-8f) sn = Vector3.Normalize(sn);
                else sn = Vector3.UnitZ;

                verts[i] = new MeshVertex
                {
                    Position = sp,
                    Normal = sn,
                    Uv = v.Uv,
                    Color = RgbaColor.White
                };
            }

            for (int t = 0; t + 2 < node.Indices.Length; t += 3)
            {
                int i0 = node.Indices[t], i1 = node.Indices[t + 1], i2 = node.Indices[t + 2];
                if (i0 >= vc || i1 >= vc || i2 >= vc || i0 == i1 || i1 == i2 || i0 == i2) continue;
                acc.AddTriangleWithMaterial(verts[i0], verts[i1], verts[i2], mat, isEmissive, profile);
            }
        }

        private static MeshMaterial CreateAcMaterial(
            Kn5Material km,
            string nodeName,
            string partName,
            ConversionConfig config,
            VehicleProfile profile,
            out bool isEmissive)
        {
            isEmissive = false;
            string mName = km?.Name ?? nodeName ?? "ac_mat";
            string shader = km?.ShaderName ?? string.Empty;
            string tex = km?.FindTexture("txDiffuse", "txMaps", "txDetail");
            string combined = $"{mName} {shader} {nodeName} {tex}".ToLowerInvariant();

            // Check emissive color scalar in AC material
            var emProp = km?.FindProperty("ksEmissive");
            bool hasEmissiveProp = emProp != null && emProp.ValueC.LengthSquared() > 0.05f;

            VehicleMaterialRole role = VehicleMaterialRole.Default;
            string matAndTex = $"{mName} {shader} {tex}".ToLowerInvariant();
            bool looksLikeMetalOrPlastic = mName.Contains("chrome", StringComparison.OrdinalIgnoreCase) ||
                                           mName.Contains("plastic", StringComparison.OrdinalIgnoreCase) ||
                                           mName.Contains("reflector", StringComparison.OrdinalIgnoreCase) ||
                                           tex?.Contains("body_ao", StringComparison.OrdinalIgnoreCase) == true;

            bool isLightLens = !looksLikeMetalOrPlastic &&
                               (matAndTex.Contains("light") || matAndTex.Contains("headlight") || matAndTex.Contains("taillight") ||
                                matAndTex.Contains("brakelight") || matAndTex.Contains("indicator") || matAndTex.Contains("blinker") ||
                                tex?.Contains("lights_", StringComparison.OrdinalIgnoreCase) == true || hasEmissiveProp);

            bool isMatteOrTrim = combined.Contains("plastic") || combined.Contains("black") || combined.Contains("rubber") ||
                                 combined.Contains("rough") || combined.Contains("rgh") || combined.Contains("matte") ||
                                 combined.Contains("carpet") || combined.Contains("fabric") || combined.Contains("alcantara") ||
                                 combined.Contains("stitch") || combined.Contains("backfacing") || combined.Contains("liner") ||
                                 combined.Contains("trunkbay") || combined.Contains("sill") || combined.Contains("wiper") ||
                                 combined.Contains("grill") || combined.Contains("lugs") || combined.Contains("enginelow") ||
                                 (mName.Equals("frame", StringComparison.OrdinalIgnoreCase));

            if (isLightLens)
            {
                if (combined.Contains("dash") || combined.Contains("gauge") || combined.Contains("speedo") ||
                    combined.Contains("interior") || combined.Contains("shift"))
                    role = VehicleMaterialRole.Dash;
                else
                {
                    role = VehicleMaterialRole.Lights;
                    isEmissive = true;
                }
            }
            else if (combined.Contains("windscreen") || combined.Contains("glass") || combined.Contains("window") ||
                     (km != null && km.BlendMode == 1 && !combined.Contains("decal") && !isMatteOrTrim &&
                      !combined.Contains("sticker") && !combined.Contains("symbol") && !combined.Contains("logo")))
            {
                role = VehicleMaterialRole.Glass;
            }
            else if (partName == "wheel" || partName.StartsWith("wheel_", StringComparison.OrdinalIgnoreCase) ||
                     shader.Contains("tyre", StringComparison.OrdinalIgnoreCase) || combined.Contains("tyre") || combined.Contains("tire"))
            {
                if (isMatteOrTrim || combined.Contains("caliper"))
                    role = VehicleMaterialRole.Default;
                else if (combined.Contains("rim") || combined.Contains("alloy") || combined.Contains("chrome") ||
                         mName.StartsWith("Material #267", StringComparison.OrdinalIgnoreCase))
                    role = VehicleMaterialRole.Chrome;
                else
                    role = VehicleMaterialRole.Tire;
            }
            else if (!isMatteOrTrim && (combined.Contains("chrome") || combined.Contains("mirror") || combined.Contains("exhaust") || combined.Contains("silver")))
            {
                role = VehicleMaterialRole.Chrome;
            }
            else if (combined.Contains("plate") || combined.Contains("targa") || combined.Contains("license"))
            {
                role = VehicleMaterialRole.Plate;
            }
            else if (combined.Contains("decal") || combined.Contains("logo") || combined.Contains("badge") ||
                     combined.Contains("emblem") || combined.Contains("sticker"))
            {
                role = VehicleMaterialRole.Decal;
            }
            else if (combined.Contains("cockpit") || combined.Contains("interior") || combined.Contains("leather") ||
                     combined.Contains("carpet") || combined.Contains("seat") || combined.Contains("steer") ||
                     combined.Contains("alcantara") || combined.Contains("symbol"))
            {
                role = VehicleMaterialRole.Interior;
            }
            else if (!isMatteOrTrim && (combined.Contains("carpaint") || combined.Contains("car_paint") ||
                     combined.Contains("paint") || combined.Contains("skin") ||
                     mName.Contains("carpaint", StringComparison.OrdinalIgnoreCase) ||
                     mName.Equals("body", StringComparison.OrdinalIgnoreCase) ||
                     nodeName.StartsWith("Body_SUB", StringComparison.OrdinalIgnoreCase)))
            {
                role = VehicleMaterialRole.Paint1;
            }
            else if (!isMatteOrTrim && !isLightLens && !matAndTex.Contains("reflector") && !matAndTex.Contains("tail_light") && !matAndTex.Contains("lights_") && km != null)
            {
                float fres = km.FindProperty("fresnelMaxLevel")?.ValueA ?? 0f;
                float exp = km.FindProperty("ksSpecularEXP")?.ValueA ?? 0f;
                if (fres >= 0.45f && exp >= 60f)
                    role = VehicleMaterialRole.Paint1;
            }

            var rs = profile.GetRole(role);
            var effects = VehicleConverter.BuildEffects(role, rs, profile, config);

            // Respect real Assetto Corsa physical shader shininess so matte plastics/rubber/interior never look chrome-dipped
            if (km != null && role != VehicleMaterialRole.Lights && role != VehicleMaterialRole.Glass)
            {
                float fres = km.FindProperty("fresnelMaxLevel")?.ValueA ?? -1f;
                float specP = km.FindProperty("ksSpecular")?.ValueA ?? -1f;
                float expP = km.FindProperty("ksSpecularEXP")?.ValueA ?? -1f;

                if (isMatteOrTrim || role == VehicleMaterialRole.Interior || role == VehicleMaterialRole.Tire || role == VehicleMaterialRole.Plate ||
                    (fres >= 0f && fres <= 0.14f && expP > 0f && expP <= 40f) ||
                    (specP >= 0f && specP <= 0.12f && expP > 0f && expP <= 25f))
                {
                    effects.ReflectionIntensity = 0f;
                    effects.EnvMapCoefficient = null;
                    effects.SpecularLevel = Math.Min(effects.SpecularLevel ?? 0.08f, 0.08f);
                }
                else if (fres > 0.14f && fres < 0.38f && role != VehicleMaterialRole.Chrome && role != VehicleMaterialRole.Paint1)
                {
                    effects.ReflectionIntensity = (effects.ReflectionIntensity ?? 0f) * 0.35f;
                    if (effects.EnvMapCoefficient.HasValue)
                        effects.EnvMapCoefficient = effects.EnvMapCoefficient.Value * 0.35f;
                    effects.SpecularLevel = Math.Min(effects.SpecularLevel ?? 0.25f, 0.25f);
                }
            }

            var mat = new MeshMaterial
            {
                Name = mName,
                SourceShaderName = shader,
                DiffuseTextureName = string.IsNullOrWhiteSpace(tex) ? null : Path.GetFileNameWithoutExtension(tex.Trim()),
                DiffuseColor = rs.MarkerColor?.ToColor() ?? RgbaColor.White,
                HasAlpha = role == VehicleMaterialRole.Glass || role == VehicleMaterialRole.Decal || (km != null && (km.BlendMode != 0 || km.AlphaTested)),
                Role = role.ToString(),
                Effects = effects
            };

            if (rs.ClearGenericTexture && !string.IsNullOrEmpty(mat.DiffuseTextureName))
            {
                string tLow = mat.DiffuseTextureName.ToLowerInvariant();
                if (tLow == "white" || tLow == "flat" || tLow.StartsWith("metal_detail") || tLow.Contains("noise"))
                    mat.DiffuseTextureName = null;
            }

            return mat;
        }

        private static bool ShouldSkipAcNode(string upperName, bool skipBlur)
        {
            if (skipBlur && (upperName.Contains("BLUR") || upperName.Contains("_BLR")))
                return true;
            return upperName.Contains("COLLIDER") ||
                   upperName.Contains("AMBIENT_SHADOW") ||
                   upperName == "SHADOW" ||
                   upperName.Contains("CALIPER") ||
                   upperName.StartsWith("DRIVER", StringComparison.Ordinal);
        }

        private static string MapAcNodeToSaPart(string upper, string currentPart)
        {
            if (upper.Contains("WHEEL_RF") || upper.Contains("RIM_RF") || upper.Contains("TYRE_RF") || upper.Contains("DISC_RF") || upper.Contains("ROTOR_RF")) return "wheel_rf_src";
            if (upper.Contains("WHEEL_LF") || upper.Contains("RIM_LF") || upper.Contains("TYRE_LF") || upper.Contains("DISC_LF") || upper.Contains("ROTOR_LF")) return "wheel_lf_src";
            if (upper.Contains("WHEEL_RR") || upper.Contains("WHEEL_RB") || upper.Contains("RIM_RR") || upper.Contains("DISC_RR") || upper.Contains("DISC_RB") || upper.Contains("ROTOR_RR")) return "wheel_rb_src";
            if (upper.Contains("WHEEL_LR") || upper.Contains("WHEEL_LB") || upper.Contains("RIM_LR") || upper.Contains("DISC_LR") || upper.Contains("DISC_LB") || upper.Contains("ROTOR_LR")) return "wheel_lb_src";

            // Never detach inner bays, liners, sills, door cards, or speakers as movable exterior body panels
            if (upper.Contains("LINER") || upper.Contains("BAY") || upper.Contains("BACKFACING") ||
                upper.Contains("CARD") || upper.Contains("SILL") || upper.Contains("SPEAKER") ||
                upper.Contains("SEAL") || upper.Contains("HINGE") || upper.Contains("LATCH") || upper.Contains("UNDER"))
                return currentPart;

            if (upper.Contains("DOOR_LF") || upper == "DOOR_L" || upper == "GEO_DOOR_L") return "door_lf_ok";
            if (upper.Contains("DOOR_RF") || upper == "DOOR_R" || upper == "GEO_DOOR_R") return "door_rf_ok";
            if (upper.Contains("DOOR_LR") || upper.Contains("DOOR_LB")) return "door_lr_ok";
            if (upper.Contains("DOOR_RR") || upper.Contains("DOOR_RB")) return "door_rr_ok";
            if (upper == "HOOD" || upper == "BONNET" || upper.StartsWith("HOOD_", StringComparison.Ordinal) || upper.StartsWith("BONNET_", StringComparison.Ordinal) || upper.StartsWith("GEO_HOOD", StringComparison.Ordinal) || upper.StartsWith("GEO_BONNET", StringComparison.Ordinal)) return "bonnet_ok";
            if (upper == "BOOT" || upper == "TRUNK" || upper.StartsWith("BOOT_", StringComparison.Ordinal) || upper.StartsWith("TRUNK_", StringComparison.Ordinal) || upper.StartsWith("GEO_BOOT", StringComparison.Ordinal) || upper.StartsWith("GEO_TRUNK", StringComparison.Ordinal)) return "boot_ok";
            if (upper == "HEADLIGHT_L" || upper == "HEADLIGHT_R" || upper == "POPUP_L" || upper == "POPUP_R" ||
                upper == "POPUP_HEADLIGHT_L" || upper == "POPUP_HEADLIGHT_R" || upper == "LIGHTS_FLIP")
                return "misc_a";
            if (upper.Contains("BUMPER_F") || upper.Contains("FRONT_BUMPER")) return "bump_front_ok";
            if (upper.Contains("BUMPER_R") || upper.Contains("REAR_BUMPER")) return "bump_rear_ok";
            if (upper.Contains("WINDSCREEN")) return "windscreen_ok";
            return currentPart;
        }

        private static bool IsMergedPanelSplitCandidate(string nodeName)
        {
            if (string.IsNullOrWhiteSpace(nodeName)) return false;
            string u = nodeName.ToUpperInvariant();
            if (u.Contains("LINER") || u.Contains("BAY") || u.Contains("SILL") || u.Contains("PILLAR") ||
                u.Contains("ROCKER") || u.Contains("FRAME") || u.Contains("FLOOR") || u.Contains("CAGE") ||
                u.Contains("ROLL") || u.Contains("SEAT") || u.Contains("DASH") || u.Contains("CONSOLE") ||
                u.Contains("CARPET") || u.Contains("STEER") || u.Contains("COLUMN") || u.Contains("GAUGE") ||
                u.Contains("ENGINE") || u.Contains("CALIPER") || u.Contains("DISC") || u.Contains("ROTOR") ||
                u.Contains("SUSP") || u.Contains("EXHAUST") || u.Contains("BUMPER") || u.Contains("SPLITTER") ||
                u.Contains("DIFFUSER") || u.Contains("SPOILER") || u.Contains("WING") && !u.Contains("WINGMIRROR") ||
                u.Contains("GRILL") || u.Contains("WIPER") || u.Contains("REARVIEW") || u.Contains("LICENSE") ||
                u.Contains("PLATE") || u.Contains("LIGHT") || u.Contains("LAMP") || u.Contains("BULB") ||
                u.Contains("REFLECTOR") || u.Contains("INDICATOR") || u.Contains("WINDSCREEN") ||
                u.Contains("GLASS INT") || u.Contains("BLACK GLASS") || u.Contains("DEFROST") ||
                u.Contains("ROOF") || u.Contains("STITCH") || u.Contains("NEEDLE") || u.Contains("CLUSTER") ||
                u.Contains("CHASSIS"))
                return false;

            return u.Contains("BODY") || u.Contains("DOOR") || u.Contains("MIRROR") || u.Contains("LOCK") ||
                   u.Contains("HANDLE") || u.Contains("LEXAN") || u.Contains("WINDOW") ||
                   u.Contains("HOOD") || u.Contains("BONNET") || u.Contains("BOOT") || u.Contains("TRUNK");
        }

        private static void ExtractMergedAcBodyPanels(
            Dictionary<string, VehicleConverter.PartMeshAccumulator> partBuckets,
            List<bool> chassisSplitFlags,
            Dictionary<string, Vector3> dummyHints,
            VehicleConversionResult result,
            float scale)
        {
            if (!partBuckets.TryGetValue("chassis", out var chassis) || chassis.Triangles.Count == 0) return;
            bool needLf = !partBuckets.ContainsKey("door_lf_ok");
            bool needRf = !partBuckets.ContainsKey("door_rf_ok");
            bool needBonnet = !partBuckets.ContainsKey("bonnet_ok");
            bool needBoot = !partBuckets.ContainsKey("boot_ok");
            if (!needLf && !needRf && !needBonnet && !needBoot) return;

            int vCount = chassis.Vertices.Count;
            var keyToWeld = new Dictionary<(int, int, int), int>(vCount);
            var vToWeld = new int[vCount];
            for (int i = 0; i < vCount; i++)
            {
                var p = chassis.Vertices[i].Position;
                var k = ((int)MathF.Round(p.X * 1000f), (int)MathF.Round(p.Y * 1000f), (int)MathF.Round(p.Z * 1000f));
                if (!keyToWeld.TryGetValue(k, out int wid))
                {
                    wid = keyToWeld.Count;
                    keyToWeld[k] = wid;
                }
                vToWeld[i] = wid;
            }

            int weldCount = keyToWeld.Count;
            var parent = new int[weldCount];
            for (int i = 0; i < weldCount; i++) parent[i] = i;
            int FindRoot(int x)
            {
                while (parent[x] != x) { parent[x] = parent[parent[x]]; x = parent[x]; }
                return x;
            }
            void Union(int a, int b)
            {
                int ra = FindRoot(a), rb = FindRoot(b);
                if (ra != rb) parent[rb] = ra;
            }

            int triCount = chassis.Triangles.Count;
            for (int ti = 0; ti < triCount; ti++)
            {
                var t = chassis.Triangles[ti];
                int wa = vToWeld[t.A], wb = vToWeld[t.B], wc = vToWeld[t.C];
                Union(wa, wb);
                Union(wb, wc);
            }

            var islandTris = new Dictionary<int, List<int>>();
            var islandMins = new Dictionary<int, Vector3>();
            var islandMaxs = new Dictionary<int, Vector3>();
            var islandEligible = new Dictionary<int, int>();

            for (int ti = 0; ti < triCount; ti++)
            {
                var t = chassis.Triangles[ti];
                int root = FindRoot(vToWeld[t.A]);
                if (!islandTris.TryGetValue(root, out var list))
                {
                    list = new List<int>();
                    islandTris[root] = list;
                    islandMins[root] = new Vector3(float.MaxValue);
                    islandMaxs[root] = new Vector3(float.MinValue);
                    islandEligible[root] = 0;
                }
                list.Add(ti);
                if (ti < chassisSplitFlags.Count && chassisSplitFlags[ti])
                    islandEligible[root]++;

                Vector3 p0 = chassis.Vertices[t.A].Position;
                Vector3 p1 = chassis.Vertices[t.B].Position;
                Vector3 p2 = chassis.Vertices[t.C].Position;
                islandMins[root] = Vector3.Min(islandMins[root], Vector3.Min(p0, Vector3.Min(p1, p2)));
                islandMaxs[root] = Vector3.Max(islandMaxs[root], Vector3.Max(p0, Vector3.Max(p1, p2)));
            }

            var chassisBb = BoundingBox3.FromVertices(chassis.Vertices);
            float halfW = MathF.Max(MathF.Abs(chassisBb.Min.X), MathF.Abs(chassisBb.Max.X));
            float sizeZ = MathF.Max(0.1f, chassisBb.Size.Z);
            float wheelR = 0.34f * scale;
            float frontWheelY = dummyHints.TryGetValue("wheel_lf", out var wlf) ? wlf.Y
                : (dummyHints.TryGetValue("wheel_rf", out var wrf) ? wrf.Y : chassisBb.Center.Y + chassisBb.Size.Y * 0.30f);
            float rearWheelY = dummyHints.TryGetValue("wheel_lr", out var wlr) ? wlr.Y
                : (dummyHints.TryGetValue("wheel_rr", out var wrr) ? wrr.Y : chassisBb.Center.Y - chassisBb.Size.Y * 0.28f);
            float frontDoorMaxY = frontWheelY - wheelR * 1.10f;
            float rearDoorMinY = rearWheelY + wheelR * 0.80f;

            var eligibleIslands = new List<(int Root, BoundingBox3 Bb, int Tris)>();
            foreach (var kv in islandTris)
            {
                int tc = kv.Value.Count;
                if (tc < 4) continue;
                int elig = islandEligible[kv.Key];
                if (elig * 2 < tc) continue;
                var bb = new BoundingBox3 { Min = islandMins[kv.Key], Max = islandMaxs[kv.Key] };
                eligibleIslands.Add((kv.Key, bb, tc));
            }

            // Pass 1: find main skin island for each missing openable panel
            int doorLfPrimary = -1, doorRfPrimary = -1, bonnetPrimary = -1, bootPrimary = -1;
            int bestLf = 0, bestRf = 0, bestBonnet = 0, bestBoot = 0;

            foreach (var isl in eligibleIslands)
            {
                var bb = isl.Bb;
                if (needLf && isl.Tris > bestLf &&
                    bb.Max.X < -halfW * 0.42f &&
                    bb.Min.Y >= rearDoorMinY && bb.Max.Y <= frontDoorMaxY &&
                    bb.Size.Y >= 0.55f * scale && bb.Size.Z >= 0.32f * scale &&
                    bb.Max.Z >= chassisBb.Min.Z + sizeZ * 0.48f &&
                    isl.Tris >= 150)
                {
                    bestLf = isl.Tris;
                    doorLfPrimary = isl.Root;
                }

                if (needRf && isl.Tris > bestRf &&
                    bb.Min.X > halfW * 0.42f &&
                    bb.Min.Y >= rearDoorMinY && bb.Max.Y <= frontDoorMaxY &&
                    bb.Size.Y >= 0.55f * scale && bb.Size.Z >= 0.32f * scale &&
                    bb.Max.Z >= chassisBb.Min.Z + sizeZ * 0.48f &&
                    isl.Tris >= 150)
                {
                    bestRf = isl.Tris;
                    doorRfPrimary = isl.Root;
                }

                if (needBonnet && isl.Tris > bestBonnet &&
                    MathF.Abs(bb.Center.X) < halfW * 0.20f &&
                    bb.Size.X >= halfW * 0.80f && bb.Size.X <= halfW * 1.80f &&
                    bb.Min.Y >= frontDoorMaxY * 0.40f && bb.Max.Y <= chassisBb.Max.Y - 0.08f * scale &&
                    bb.Size.Y >= 0.50f * scale &&
                    bb.Min.Z >= chassisBb.Min.Z + sizeZ * 0.30f && bb.Size.Z <= sizeZ * 0.52f &&
                    isl.Tris >= 150)
                {
                    bestBonnet = isl.Tris;
                    bonnetPrimary = isl.Root;
                }

                if (needBoot && isl.Tris > bestBoot &&
                    MathF.Abs(bb.Center.X) < halfW * 0.20f &&
                    bb.Size.X >= halfW * 0.70f && bb.Size.X <= halfW * 1.80f &&
                    bb.Max.Y <= rearDoorMinY * 0.65f && bb.Min.Y >= chassisBb.Min.Y + 0.08f * scale &&
                    bb.Size.Y >= 0.32f * scale &&
                    bb.Min.Z >= chassisBb.Min.Z + sizeZ * 0.42f && bb.Size.Z <= sizeZ * 0.48f &&
                    isl.Tris >= 100)
                {
                    bestBoot = isl.Tris;
                    bootPrimary = isl.Root;
                }
            }

            var islandTarget = new Dictionary<int, string>();
            BoundingBox3 lfBb = null, rfBb = null, bonnetBb = null, bootBb = null;
            if (doorLfPrimary >= 0) { islandTarget[doorLfPrimary] = "door_lf_ok"; lfBb = new BoundingBox3 { Min = islandMins[doorLfPrimary], Max = islandMaxs[doorLfPrimary] }; }
            if (doorRfPrimary >= 0) { islandTarget[doorRfPrimary] = "door_rf_ok"; rfBb = new BoundingBox3 { Min = islandMins[doorRfPrimary], Max = islandMaxs[doorRfPrimary] }; }
            if (bonnetPrimary >= 0) { islandTarget[bonnetPrimary] = "bonnet_ok"; bonnetBb = new BoundingBox3 { Min = islandMins[bonnetPrimary], Max = islandMaxs[bonnetPrimary] }; }
            if (bootPrimary >= 0) { islandTarget[bootPrimary] = "boot_ok"; bootBb = new BoundingBox3 { Min = islandMins[bootPrimary], Max = islandMaxs[bootPrimary] }; }

            if (islandTarget.Count == 0) return;

            // Pass 2: attach matching side-door mirrors, handles, inner trims, and door glass windows
            bool BelongsInsideDoor(BoundingBox3 bb, BoundingBox3 doorBb, bool isLeft)
            {
                if (doorBb == null) return false;
                if (isLeft && bb.Max.X >= -halfW * 0.38f) return false;
                if (!isLeft && bb.Min.X <= halfW * 0.38f) return false;
                if (bb.Min.Y < doorBb.Min.Y - 0.08f * scale || bb.Max.Y > doorBb.Max.Y + 0.08f * scale) return false;
                if (bb.Min.Z < doorBb.Min.Z - 0.06f * scale || bb.Max.Z > chassisBb.Max.Z + 0.02f * scale) return false;
                // Exclude full-length low side skirts sitting below beltline
                if (bb.Size.Y > doorBb.Size.Y * 0.80f && bb.Max.Z < doorBb.Min.Z + doorBb.Size.Z * 0.40f) return false;
                return true;
            }

            foreach (var isl in eligibleIslands)
            {
                if (islandTarget.ContainsKey(isl.Root)) continue;
                if (lfBb != null && BelongsInsideDoor(isl.Bb, lfBb, isLeft: true))
                    islandTarget[isl.Root] = "door_lf_ok";
                else if (rfBb != null && BelongsInsideDoor(isl.Bb, rfBb, isLeft: false))
                    islandTarget[isl.Root] = "door_rf_ok";
            }

            // Compute precise A-pillar door hinge pivots from primary door skin front edge (excluding mirrors)
            if (lfBb != null)
                dummyHints["door_lf"] = new Vector3(lfBb.Min.X + 0.04f * scale, lfBb.Max.Y - 0.05f * scale, lfBb.Center.Z);
            if (rfBb != null)
                dummyHints["door_rf"] = new Vector3(rfBb.Max.X - 0.04f * scale, rfBb.Max.Y - 0.05f * scale, rfBb.Center.Z);

            var triTarget = new string[triCount];
            var extractedCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in islandTarget)
            {
                foreach (int ti in islandTris[kv.Key])
                {
                    triTarget[ti] = kv.Value;
                    extractedCounts[kv.Value] = extractedCounts.GetValueOrDefault(kv.Value) + 1;
                }
            }

            // Partition chassis into newChassis + extracted part accumulators
            var rebuiltChassis = new VehicleConverter.PartMeshAccumulator("chassis");
            var targetAccs = new Dictionary<string, VehicleConverter.PartMeshAccumulator>(StringComparer.OrdinalIgnoreCase);
            foreach (int ti in Enumerable.Range(0, triCount))
            {
                var t = chassis.Triangles[ti];
                MeshMaterial mat = (t.MaterialIndex >= 0 && t.MaterialIndex < chassis.Materials.Count)
                    ? chassis.Materials[t.MaterialIndex]
                    : new MeshMaterial { Name = "chassis_mat" };

                string dstName = triTarget[ti];
                VehicleConverter.PartMeshAccumulator dstAcc;
                if (dstName == null)
                {
                    dstAcc = rebuiltChassis;
                }
                else
                {
                    if (!targetAccs.TryGetValue(dstName, out dstAcc))
                        targetAccs[dstName] = dstAcc = new VehicleConverter.PartMeshAccumulator(dstName);
                }

                dstAcc.AddTriangleWithMaterial(
                    chassis.Vertices[t.A], chassis.Vertices[t.B], chassis.Vertices[t.C],
                    mat, splitLightQuadrant: false, profile: null);
            }

            partBuckets["chassis"] = rebuiltChassis;
            foreach (var kv in targetAccs)
                partBuckets[kv.Key] = kv.Value;

            result.Logs.Add("Assetto Corsa merged-body panel splitter: detached " +
                string.Join(", ", extractedCounts.OrderBy(k => k.Key).Select(k => $"{k.Key} ({k.Value} tris)")));
        }

        internal static Vector3 AcToSaPos(Vector3 ac, float scale) =>
            new Vector3(-ac.X * scale, ac.Z * scale, ac.Y * scale);

        private static void BakeAcDetailTextures(
            Kn5Document kn5,
            List<TextureSourceItem> rawSources,
            VehicleConversionResult result,
            DffScene scene,
            ConversionConfig config)
        {
            var srcByName = new Dictionary<string, TextureSourceItem>(StringComparer.OrdinalIgnoreCase);
            foreach (var rs in rawSources)
                srcByName[rs.Name] = rs;

            // Gather non-paint materials with active useDetail > 0 and distinct txDetail
            var matBindings = new Dictionary<string, (string DiffKey, string DetKey, float Mult)>(StringComparer.OrdinalIgnoreCase);
            foreach (var km in kn5.Materials)
            {
                if (string.IsNullOrWhiteSpace(km?.Name)) continue;
                float useDet = km.FindProperty("useDetail")?.ValueA ?? 0f;
                if (useDet <= 0f) continue;

                string diff = km.FindTexture("txDiffuse", "txMaps");
                string det = km.FindTexture("txDetail");
                if (string.IsNullOrWhiteSpace(diff) || string.IsNullOrWhiteSpace(det)) continue;

                string diffKey = Path.GetFileNameWithoutExtension(diff.Trim());
                string detKey = Path.GetFileNameWithoutExtension(det.Trim());
                if (string.Equals(diffKey, detKey, StringComparison.OrdinalIgnoreCase)) continue;
                if (!srcByName.ContainsKey(diffKey) || !srcByName.ContainsKey(detKey)) continue;

                float mult = km.FindProperty("detailUVMultiplier")?.ValueA ?? 1f;
                matBindings[km.Name] = (diffKey, detKey, mult);
            }
            if (matBindings.Count == 0) return;

            var imgCache = new Dictionary<string, RgbaImage>(StringComparer.OrdinalIgnoreCase);
            RgbaImage GetDecoded(string key)
            {
                if (imgCache.TryGetValue(key, out var cached)) return cached;
                var item = srcByName[key];
                var dec = TextureProcessor.DecodeRawFileToRgba(item.RawBytes, item.OriginalFileName ?? item.Name);
                imgCache[key] = dec;
                return dec;
            }

            var bakedCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string EnsureBaked(string diffKey, string detKey, float multRaw)
            {
                int tileMult = Math.Clamp((int)Math.Round(multRaw > 0.5f ? Math.Min(multRaw, 8f) : 1f), 1, 8);
                string cacheKey = $"{diffKey}|{detKey}|{tileMult}";
                if (bakedCache.TryGetValue(cacheKey, out var existing))
                    return existing;

                try
                {
                    var detImg = GetDecoded(detKey);
                    // Only bake neutral albedo / grain / black / chrome / leather / plastic detail maps (skip colored channel masks)
                    long rS = 0, gS = 0, bS = 0;
                    int detN = Math.Max(1, detImg.Width * detImg.Height);
                    for (int p = 0; p < detImg.Data.Length; p += 4)
                    {
                        rS += detImg.Data[p]; gS += detImg.Data[p + 1]; bS += detImg.Data[p + 2];
                    }
                    double rAvg = (double)rS / detN, gAvg = (double)gS / detN, bAvg = (double)bS / detN;
                    if (Math.Max(Math.Abs(rAvg - gAvg), Math.Max(Math.Abs(gAvg - bAvg), Math.Abs(rAvg - bAvg))) > 45.0)
                    {
                        bakedCache[cacheKey] = null;
                        return null;
                    }

                    var diffImg = GetDecoded(diffKey);
                    int outW = Math.Min(diffImg.Width, Math.Max(256, config?.MaxTextureSize ?? 1024));
                    int outH = Math.Min(diffImg.Height, Math.Max(256, config?.MaxTextureSize ?? 1024));
                    var baseImg = (diffImg.Width != outW || diffImg.Height != outH)
                        ? RgbaImage.FromRgba((byte[])diffImg.Data.Clone(), diffImg.Width, diffImg.Height)
                        : diffImg;

                    // Flatten zero alpha before resize so base AO RGB isn't zeroed
                    if (baseImg.Width != outW || baseImg.Height != outH)
                    {
                        for (int p = 3; p < baseImg.Data.Length; p += 4) baseImg.Data[p] = 255;
                        baseImg = baseImg.Resize(outW, outH, ResizeFilter.Lanczos3);
                    }

                    byte[] dst = new byte[outW * outH * 4];
                    byte[] bData = baseImg.Data;
                    byte[] dData = detImg.Data;
                    int dw = detImg.Width, dh = detImg.Height;

                    for (int y = 0; y < outH; y++)
                    {
                        int dy = ((y * dh * tileMult) / outH) % dh;
                        for (int x = 0; x < outW; x++)
                        {
                            int dx = ((x * dw * tileMult) / outW) % dw;
                            int bi = (y * outW + x) * 4;
                            int di = (dy * dw + dx) * 4;

                            // Blend detail (88%) onto base AO with 0.14 floor so dark AC plastics/rims keep crisp 3D shading in GTA:SA
                            float mr = Math.Clamp(1f - 0.88f * (1f - dData[di] / 255f), 0.14f, 1f);
                            float mg = Math.Clamp(1f - 0.88f * (1f - dData[di + 1] / 255f), 0.14f, 1f);
                            float mb = Math.Clamp(1f - 0.88f * (1f - dData[di + 2] / 255f), 0.14f, 1f);

                            dst[bi] = (byte)Math.Clamp((int)Math.Round(bData[bi] * mr), 0, 255);
                            dst[bi + 1] = (byte)Math.Clamp((int)Math.Round(bData[bi + 1] * mg), 0, 255);
                            dst[bi + 2] = (byte)Math.Clamp((int)Math.Round(bData[bi + 2] * mb), 0, 255);
                            dst[bi + 3] = 255;
                        }
                    }

                    byte[] pngBytes = TextureProcessor.RgbaToPngBytes(dst, outW, outH, outW * 4);
                    string shortDiff = diffKey.Length > 15 ? diffKey.Substring(0, 15) : diffKey;
                    string shortDet = detKey.Length > 12 ? detKey.Substring(0, 12) : detKey;
                    string bakedName = $"{shortDiff}_{shortDet}";
                    int dup = 1;
                    while (srcByName.ContainsKey(bakedName))
                        bakedName = $"{shortDiff}_{dup++}";

                    var newItem = new TextureSourceItem { Name = bakedName, OriginalFileName = bakedName + ".png", RawBytes = pngBytes };
                    srcByName[bakedName] = newItem;
                    rawSources.Add(newItem);
                    bakedCache[cacheKey] = bakedName;
                    return bakedName;
                }
                catch
                {
                    bakedCache[cacheKey] = null;
                    return null;
                }
            }

            int bakedCount = 0;
            void RewriteMat(MeshMaterial m)
            {
                if (m == null || string.IsNullOrWhiteSpace(m.Name) || m.HasAlpha) return;
                if (m.Role != null && (m.Role.StartsWith("Paint", StringComparison.Ordinal) || m.Role == nameof(VehicleMaterialRole.Glass) || m.Role == nameof(VehicleMaterialRole.Lights)))
                    return;
                if (!matBindings.TryGetValue(m.Name, out var b)) return;
                if (!string.Equals(m.DiffuseTextureName?.Trim(), b.DiffKey, StringComparison.OrdinalIgnoreCase)) return;

                string baked = EnsureBaked(b.DiffKey, b.DetKey, b.Mult);
                if (!string.IsNullOrEmpty(baked))
                {
                    m.DiffuseTextureName = baked;
                    bakedCount++;
                }
            }

            foreach (var m in result.AllMaterials) RewriteMat(m);
            foreach (var g in scene.Geometries)
                if (g?.Mesh?.Materials != null)
                    foreach (var m in g.Mesh.Materials) RewriteMat(m);

            if (bakedCount > 0)
                result.Logs.Add($"Assetto Corsa: composited txDetail onto txDiffuse for {bakedCount} multi-map material(s).");
        }
    }
}
