using System;
using System.Collections.Generic;
using System.Numerics;
using GTA5toMTA.Core.Config;
using GTA5toMTA.Core.Mesh;
using GTA5toMTA.Core.RenderWare;
using GTA5toMTA.Core.Textures;

namespace GTA5toMTA.Core.Vehicles
{
    public sealed class VehicleMaterialEdit
    {
        public int MaterialIndex { get; set; } = -1;
        public string MaterialName { get; set; }
        public string OriginalDiffuseTextureName { get; set; }
        public RgbaColor? Color { get; set; }
        public bool ClearTexture { get; set; }
        public string ReplacementTextureName { get; set; }
        public float? ReflectionIntensity { get; set; }
        public float? SpecularLevel { get; set; }
        public float? EnvMapCoefficient { get; set; }
    }

    /// <summary>
    /// Thread-scoped and explicit overrides applied when exporting an edited vehicle/prop from the 3D Editor.
    /// Hooks cleanly into DffWriter.WriteSceneFile and TxdWriter.WriteFile so both GTA V and Assetto Corsa paths honor live edits.
    /// </summary>
    public sealed class VehicleEditorOverrides
    {
        [ThreadStatic]
        private static VehicleEditorOverrides _current;

        public static VehicleEditorOverrides Current => _current;

        public ConversionConfig Config { get; set; }
        public List<VehicleMaterialEdit> MaterialEdits { get; } = new List<VehicleMaterialEdit>();
        public Dictionary<string, Vector3> DummyWorldPositions { get; } = new Dictionary<string, Vector3>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, byte[]> CustomTextures { get; } = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        public List<string> Warnings { get; } = new List<string>();

        public IDisposable PushScope()
        {
            var prev = _current;
            _current = this;
            return new ScopePop(prev);
        }

        private sealed class ScopePop : IDisposable
        {
            private readonly VehicleEditorOverrides _prev;
            private bool _disposed;
            public ScopePop(VehicleEditorOverrides prev) => _prev = prev;
            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                _current = _prev;
            }
        }

        public void ApplyToScene(DffScene scene)
        {
            if (scene == null) return;

            if (MaterialEdits.Count > 0 && scene.Geometries != null)
            {
                int runningMatIdx = 0;
                foreach (var geo in scene.Geometries)
                {
                    if (geo?.Mesh?.Materials == null) continue;
                    foreach (var mat in geo.Mesh.Materials)
                    {
                        var edit = FindEdit(runningMatIdx, mat);
                        runningMatIdx++;
                        if (edit == null) continue;

                        if (edit.Color.HasValue)
                            mat.DiffuseColor = edit.Color.Value;

                        if (edit.ClearTexture)
                            mat.DiffuseTextureName = null;
                        else if (!string.IsNullOrWhiteSpace(edit.ReplacementTextureName))
                            mat.DiffuseTextureName = TextureNameMapper.NormalizeName(edit.ReplacementTextureName);

                        bool hasEffectEdit = edit.ReflectionIntensity.HasValue || edit.SpecularLevel.HasValue || edit.EnvMapCoefficient.HasValue;
                        if (hasEffectEdit)
                        {
                            if (mat.Effects == null)
                                mat.Effects = new SaMaterialEffects();

                            if (edit.ReflectionIntensity.HasValue)
                            {
                                float val = Math.Clamp(edit.ReflectionIntensity.Value, 0f, 1.5f);
                                if (string.Equals(mat.Role, nameof(VehicleMaterialRole.Lights), StringComparison.OrdinalIgnoreCase))
                                    val = Math.Min(val, 0.1f); // Keep lights compatible with SA vehicle QC
                                mat.Effects.ReflectionIntensity = val;
                            }
                            if (edit.SpecularLevel.HasValue)
                                mat.Effects.SpecularLevel = Math.Clamp(edit.SpecularLevel.Value, 0f, 1.5f);
                            if (edit.EnvMapCoefficient.HasValue)
                            {
                                float env = Math.Clamp(edit.EnvMapCoefficient.Value, 0f, 1.5f);
                                mat.Effects.EnvMapCoefficient = env;
                                if (env > 0f && string.IsNullOrEmpty(mat.Effects.EnvMapTexture))
                                    mat.Effects.EnvMapTexture = VehicleProfile.Load(Config?.VehicleProfilePath)?.EnvMapTexture ?? "vehicleenvmap128";
                            }
                        }
                    }
                }
            }

            if (DummyWorldPositions.Count > 0 && scene.Frames != null && scene.Frames.Count > 0)
            {
                var worldMats = ComputeWorldMatrices(scene.Frames);
                for (int i = 0; i < scene.Frames.Count; i++)
                {
                    var frame = scene.Frames[i];
                    if (string.IsNullOrWhiteSpace(frame.Name)) continue;
                    if (!DummyWorldPositions.TryGetValue(frame.Name.Trim(), out var targetWorldPos))
                        continue;

                    Matrix4x4 parentWorld = (frame.ParentIndex >= 0 && frame.ParentIndex < worldMats.Length && frame.ParentIndex != i)
                        ? worldMats[frame.ParentIndex]
                        : Matrix4x4.Identity;

                    if (Matrix4x4.Invert(parentWorld, out var invParent))
                        frame.Position = Vector3.Transform(targetWorldPos, invParent);
                    else
                        frame.Position = targetWorldPos;

                    // Recompute world matrices in case child frames depend on this dummy
                    worldMats = ComputeWorldMatrices(scene.Frames);
                }
            }
        }

        public IReadOnlyList<ConvertedTexture> ApplyCustomTexturesToList(IReadOnlyList<ConvertedTexture> existing)
        {
            if (CustomTextures.Count == 0) return existing;

            var list = existing != null ? new List<ConvertedTexture>(existing) : new List<ConvertedTexture>();
            var cfg = Config ?? new ConversionConfig();
            var byName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < list.Count; i++)
            {
                if (!string.IsNullOrWhiteSpace(list[i]?.Name))
                    byName[list[i].Name] = i;
            }

            foreach (var kv in CustomTextures)
            {
                try
                {
                    var img = TextureProcessor.DecodeRawFileToRgba(kv.Value, kv.Key);
                    string norm = TextureNameMapper.NormalizeName(kv.Key);
                    var encoded = TextureProcessor.EncodeFromImage(img, kv.Key, norm, cfg, Warnings, TextureAlphaMode.Keep);
                    if (byName.TryGetValue(norm, out int idx))
                        list[idx] = encoded;
                    else
                    {
                        byName[norm] = list.Count;
                        list.Add(encoded);
                    }
                }
                catch (Exception ex)
                {
                    Warnings.Add($"Failed encoding custom editor texture '{kv.Key}': {ex.Message}");
                }
            }

            return list;
        }

        private VehicleMaterialEdit FindEdit(int matIdx, MeshMaterial mat)
        {
            VehicleMaterialEdit nameMatch = null;
            foreach (var e in MaterialEdits)
            {
                if (e.MaterialIndex == matIdx)
                    return e;
                if (nameMatch == null && !string.IsNullOrWhiteSpace(e.MaterialName) &&
                    string.Equals(e.MaterialName, mat.Name, StringComparison.OrdinalIgnoreCase))
                {
                    if (string.IsNullOrEmpty(e.OriginalDiffuseTextureName) ||
                        string.Equals(e.OriginalDiffuseTextureName, mat.DiffuseTextureName, StringComparison.OrdinalIgnoreCase))
                    {
                        nameMatch = e;
                    }
                }
            }
            return nameMatch;
        }

        private static Matrix4x4[] ComputeWorldMatrices(List<DffFrameNode> frames)
        {
            var world = new Matrix4x4[frames.Count];
            var done = new bool[frames.Count];
            Matrix4x4 GetWorld(int idx)
            {
                if (idx < 0 || idx >= frames.Count) return Matrix4x4.Identity;
                if (done[idx]) return world[idx];
                var f = frames[idx];
                var local = f.Rotation * Matrix4x4.CreateTranslation(f.Position);
                world[idx] = (f.ParentIndex >= 0 && f.ParentIndex != idx) ? local * GetWorld(f.ParentIndex) : local;
                done[idx] = true;
                return world[idx];
            }
            for (int i = 0; i < frames.Count; i++) GetWorld(i);
            return world;
        }
    }
}
