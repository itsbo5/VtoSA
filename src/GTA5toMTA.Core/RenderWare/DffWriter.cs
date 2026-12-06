using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using GTA5toMTA.Core.Mesh;

namespace GTA5toMTA.Core.RenderWare
{
    public sealed class DffFrameNode
    {
        public string Name { get; set; } = "frame";
        public int ParentIndex { get; set; } = -1;
        public Vector3 Position { get; set; } = Vector3.Zero;
        public Matrix4x4 Rotation { get; set; } = Matrix4x4.Identity;
        public uint CreationFlags { get; set; }
    }

    public sealed class DffGeometryBinding
    {
        public MeshData Mesh { get; set; }
        public int FrameIndex { get; set; }
        public float Ambient { get; set; } = 1.0f;
        public float Specular { get; set; }
        public float Diffuse { get; set; } = 1.0f;
    }

    public sealed class DffLight2dfx
    {
        public Vector3 Position { get; set; }
        public RgbaColor Color { get; set; } = RgbaColor.White;
        public float CoronaFarClip { get; set; } = 100f;
        public float PointLightRange { get; set; } = 6f;
        public float CoronaSize { get; set; } = 0.6f;
        public float ShadowSize { get; set; } = 2.5f;
        public byte CoronaShowMode { get; set; }
        public byte CoronaEnableReflection { get; set; } = 1;
        public byte CoronaFlareType { get; set; }
        public byte ShadowColorMultiplier { get; set; } = 40;
        public byte Flags1 { get; set; } = 0x41; // CORONA_CHECK_OBSTACLES | AT_NIGHT
        public string CoronaTexName { get; set; } = "coronastar";
        public string ShadowTexName { get; set; } = "shad_exp";
        public byte ShadowZDistance { get; set; } = 10;
        public byte Flags2 { get; set; }
    }

    public sealed class DffScene
    {
        public List<DffFrameNode> Frames { get; } = new List<DffFrameNode>();
        public List<DffGeometryBinding> Geometries { get; } = new List<DffGeometryBinding>();
        public List<DffLight2dfx> Lights2dfx { get; } = new List<DffLight2dfx>();
        public byte[] EmbeddedCol3Bytes { get; set; }
        public bool OptimizeBinMeshStrips { get; set; }
        /// <summary>
        /// Write the SA vehicle atomic extension on every atomic: RightToRender {0x120, 0} + MatFX atomic flag 1.
        /// Without the MatFX atomic flag, material env maps are not rendered.
        /// </summary>
        public bool MatFxAtomics { get; set; }
        /// <summary>
        /// Write the Pipeline Set plugin (0x253F2F3) on atomics whose geometry has night colours, selecting SA's
        /// CustomBuildingDNPipeline (0x53F2009A) so the game blends day/night prelit colours.
        /// </summary>
        public bool BuildingDayNightPipeline { get; set; }
    }

    public static class DffWriter
    {
        public const uint RpGeometryPos = 0x00000002;
        public const uint RpGeometryTextured = 0x00000004;
        public const uint RpGeometryPrelit = 0x00000008;
        public const uint RpGeometryNormals = 0x00000010;
        public const uint RpGeometryLight = 0x00000020;
        public const uint RpGeometryModulateMaterialColor = 0x00000040;

        /// <summary>SA CustomBuildingDNPipeline id (day/night prelit blend).</summary>
        public const uint SaBuildingDnPipelineId = 0x53F2009A;

        public static byte[] Build(IReadOnlyList<MeshData> parts, string frameName = "prop", bool optimizeBinMeshStrips = false,
            IReadOnlyList<DffLight2dfx> lights2dfx = null, bool buildingDayNightPipeline = true)
        {
            if (parts == null || parts.Count == 0)
                throw new ArgumentException("At least one mesh part is required to write a DFF.", nameof(parts));

            var scene = new DffScene { OptimizeBinMeshStrips = optimizeBinMeshStrips, BuildingDayNightPipeline = buildingDayNightPipeline };
            if (lights2dfx != null) scene.Lights2dfx.AddRange(lights2dfx);
            scene.Frames.Add(new DffFrameNode
            {
                Name = string.IsNullOrWhiteSpace(frameName) ? "prop" : frameName,
                ParentIndex = -1
            });
            foreach (var part in parts)
            {
                scene.Geometries.Add(new DffGeometryBinding { Mesh = part, FrameIndex = 0 });
            }
            return BuildScene(scene);
        }

        public static byte[] BuildScene(DffScene scene)
        {
            if (scene == null) throw new ArgumentNullException(nameof(scene));
            if (scene.Frames.Count == 0)
                throw new ArgumentException("DffScene requires at least one frame.", nameof(scene));
            if (scene.Geometries.Count == 0)
                throw new ArgumentException("DffScene requires at least one geometry.", nameof(scene));

            foreach (var binding in scene.Geometries)
            {
                if (binding.Mesh.Vertices.Count > MeshSplitter.MaxDffVerticesPerGeometry)
                    throw new InvalidOperationException(
                        $"Mesh part '{binding.Mesh.Name}' has {binding.Mesh.Vertices.Count} vertices, exceeding DFF limit of {MeshSplitter.MaxDffVerticesPerGeometry}.");
                if (binding.FrameIndex < 0 || binding.FrameIndex >= scene.Frames.Count)
                    throw new ArgumentOutOfRangeException(nameof(scene), $"Invalid FrameIndex {binding.FrameIndex}.");
            }

            return RwStreamHelper.BuildChunk(RwChunkType.Clump, bw =>
            {
                // Clump Struct: atomicCount, lightCount, cameraCount
                bw.Write(RwStreamHelper.BuildChunk(RwChunkType.Struct, sbw =>
                {
                    sbw.Write(scene.Geometries.Count);
                    sbw.Write(0);
                    sbw.Write(0);
                }));

                // FrameList
                bw.Write(BuildFrameList(scene.Frames));

                // GeometryList
                bw.Write(BuildGeometryList(scene.Frames, scene.Geometries, scene.Lights2dfx, scene.OptimizeBinMeshStrips));

                // Atomics
                for (int i = 0; i < scene.Geometries.Count; i++)
                {
                    int geomIndex = i;
                    int frameIndex = scene.Geometries[i].FrameIndex;
                    bw.Write(RwStreamHelper.BuildChunk(RwChunkType.Atomic, abw =>
                    {
                        abw.Write(RwStreamHelper.BuildChunk(RwChunkType.Struct, sbw =>
                        {
                            sbw.Write(frameIndex); // frameIndex
                            sbw.Write(geomIndex);  // geometryIndex
                            sbw.Write(5);          // rpATOMICCOLLISIONTEST | rpATOMICRENDER
                            sbw.Write(0);          // unused
                        }));
                        abw.Write(RwStreamHelper.BuildChunk(RwChunkType.Extension, ebw =>
                        {
                            if (scene.MatFxAtomics)
                            {
                                ebw.Write(RwStreamHelper.BuildChunk(RwChunkType.RightToRender, rbw =>
                                {
                                    rbw.Write((uint)RwChunkType.MaterialEffectsPLG);
                                    rbw.Write(0u);
                                }));
                                ebw.Write(RwStreamHelper.BuildChunk(RwChunkType.MaterialEffectsPLG, mbw => mbw.Write(1u)));
                            }
                            if (scene.BuildingDayNightPipeline && scene.Geometries[geomIndex].Mesh.HasNightVertexColors)
                            {
                                ebw.Write(RwStreamHelper.BuildChunk(RwChunkType.PipelineSetPLG, pbw => pbw.Write(SaBuildingDnPipelineId)));
                            }
                        }));
                    }));
                }

                // Clump trailing Extension (embeds COL3 for vehicles if provided)
                bw.Write(RwStreamHelper.BuildChunk(RwChunkType.Extension, ebw =>
                {
                    if (scene.EmbeddedCol3Bytes != null && scene.EmbeddedCol3Bytes.Length > 0)
                    {
                        ebw.Write(RwStreamHelper.BuildChunk(RwChunkType.CollisionModelPLG, cbw =>
                        {
                            cbw.Write(scene.EmbeddedCol3Bytes);
                        }));
                    }
                }));
            });
        }

        public static void WriteFile(string outputPath, IReadOnlyList<MeshData> parts, string frameName = "prop", bool optimizeBinMeshStrips = false,
            IReadOnlyList<DffLight2dfx> lights2dfx = null, bool buildingDayNightPipeline = true)
        {
            var dir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllBytes(outputPath, Build(parts, frameName, optimizeBinMeshStrips, lights2dfx, buildingDayNightPipeline));
        }

        public static void WriteSceneFile(string outputPath, DffScene scene)
        {
            Vehicles.VehicleEditorOverrides.Current?.ApplyToScene(scene);
            var dir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllBytes(outputPath, BuildScene(scene));
        }

        private static byte[] BuildFrameList(IReadOnlyList<DffFrameNode> frames)
        {
            return RwStreamHelper.BuildChunk(RwChunkType.FrameList, bw =>
            {
                bw.Write(RwStreamHelper.BuildChunk(RwChunkType.Struct, sbw =>
                {
                    sbw.Write(frames.Count);
                    foreach (var f in frames)
                    {
                        var r = f.Rotation;
                        sbw.Write(r.M11); sbw.Write(r.M12); sbw.Write(r.M13);
                        sbw.Write(r.M21); sbw.Write(r.M22); sbw.Write(r.M23);
                        sbw.Write(r.M31); sbw.Write(r.M32); sbw.Write(r.M33);
                        sbw.Write(f.Position.X); sbw.Write(f.Position.Y); sbw.Write(f.Position.Z);
                        sbw.Write(f.ParentIndex);
                        sbw.Write(f.CreationFlags);
                    }
                }));

                foreach (var f in frames)
                {
                    bw.Write(RwStreamHelper.BuildChunk(RwChunkType.Extension, ebw =>
                    {
                        var nameBytes = Encoding.ASCII.GetBytes(string.IsNullOrWhiteSpace(f.Name) ? "frame" : f.Name);
                        ebw.Write(RwStreamHelper.BuildChunk(RwChunkType.FrameNamePLG, fbw => fbw.Write(nameBytes)));
                    }));
                }
            });
        }

        private static byte[] BuildGeometryList(
            IReadOnlyList<DffFrameNode> frames,
            IReadOnlyList<DffGeometryBinding> bindings,
            IReadOnlyList<DffLight2dfx> lights2dfx,
            bool optimizeStrips)
        {
            int lightsHostIdx = 0;
            for (int i = 0; i < bindings.Count; i++)
            {
                int fi = bindings[i].FrameIndex;
                if (fi >= 0 && fi < frames.Count &&
                    string.Equals(frames[fi].Name, "chassis", StringComparison.OrdinalIgnoreCase))
                {
                    lightsHostIdx = i;
                    break;
                }
            }

            return RwStreamHelper.BuildChunk(RwChunkType.GeometryList, bw =>
            {
                bw.Write(RwStreamHelper.BuildChunk(RwChunkType.Struct, sbw => sbw.Write(bindings.Count)));
                for (int i = 0; i < bindings.Count; i++)
                {
                    var b = bindings[i];
                    bw.Write(BuildGeometry(b.Mesh, b.Ambient, b.Specular, b.Diffuse, optimizeStrips, i == lightsHostIdx ? lights2dfx : null));
                }
            });
        }

        private static byte[] BuildGeometry(MeshData part, float defaultAmbient, float defaultSpecular, float defaultDiffuse, bool optimizeStrips, IReadOnlyList<DffLight2dfx> lights2dfx)
        {
            bool hasColors = part.HasVertexColors;
            bool hasNormals = part.HasNormals;
            bool hasTexCoords = part.HasTexCoords || part.Materials.Any(m => !string.IsNullOrEmpty(m.DiffuseTextureName));

            uint flags = RpGeometryPos | RpGeometryLight | RpGeometryModulateMaterialColor;
            if (hasColors) flags |= RpGeometryPrelit;
            if (hasTexCoords)
            {
                flags |= RpGeometryTextured;
                flags |= 1u << 16; // 1 UV layer
            }
            if (hasNormals) flags |= RpGeometryNormals;

            var bounds = BoundingBox3.FromVertices(part.Vertices);
            var center = bounds.Center;
            float radius = bounds.ComputeBoundingRadius(part.Vertices);

            return RwStreamHelper.BuildChunk(RwChunkType.Geometry, bw =>
            {
                bw.Write(RwStreamHelper.BuildChunk(RwChunkType.Struct, sbw =>
                {
                    sbw.Write(flags);
                    sbw.Write(part.Triangles.Count);
                    sbw.Write(part.Vertices.Count);
                    sbw.Write(1); // morphTargetCount

                    if (hasColors)
                    {
                        for (int i = 0; i < part.Vertices.Count; i++)
                        {
                            var c = part.Vertices[i].Color;
                            sbw.Write(c.R);
                            sbw.Write(c.G);
                            sbw.Write(c.B);
                            sbw.Write(c.A);
                        }
                    }

                    if (hasTexCoords)
                    {
                        for (int i = 0; i < part.Vertices.Count; i++)
                        {
                            var uv = part.Vertices[i].Uv;
                            sbw.Write(uv.X);
                            sbw.Write(uv.Y);
                        }
                    }

                    // RenderWare Triangle order: v1, v2, materialIndex, v3
                    for (int i = 0; i < part.Triangles.Count; i++)
                    {
                        var t = part.Triangles[i];
                        sbw.Write((ushort)t.A);
                        sbw.Write((ushort)t.B);
                        sbw.Write((ushort)t.MaterialIndex);
                        sbw.Write((ushort)t.C);
                    }

                    // MorphTarget[0] bounding sphere + flags + positions + normals
                    sbw.Write(center.X);
                    sbw.Write(center.Y);
                    sbw.Write(center.Z);
                    sbw.Write(radius);
                    sbw.Write(part.Vertices.Count > 0 ? 1 : 0); // hasPositions
                    sbw.Write(hasNormals ? 1 : 0);               // hasNormals

                    for (int i = 0; i < part.Vertices.Count; i++)
                    {
                        var p = part.Vertices[i].Position;
                        sbw.Write(p.X);
                        sbw.Write(p.Y);
                        sbw.Write(p.Z);
                    }

                    if (hasNormals)
                    {
                        for (int i = 0; i < part.Vertices.Count; i++)
                        {
                            var n = part.Vertices[i].Normal;
                            sbw.Write(n.X);
                            sbw.Write(n.Y);
                            sbw.Write(n.Z);
                        }
                    }
                }));

                // MaterialList
                bw.Write(BuildMaterialList(part.Materials, defaultAmbient, defaultSpecular, defaultDiffuse));

                // Geometry Extension -> BinMeshPLG (+ optional Night Vertex Colors + optional 2DFX lights)
                bw.Write(RwStreamHelper.BuildChunk(RwChunkType.Extension, ebw =>
                {
                    ebw.Write(BuildBinMeshPlg(part, optimizeStrips));
                    if (part.HasNightVertexColors && part.Vertices.Count > 0)
                    {
                        ebw.Write(BuildExtraVertColourPlg(part.Vertices));
                    }
                    if (lights2dfx != null && lights2dfx.Count > 0)
                    {
                        ebw.Write(Build2dfxPlg(lights2dfx));
                    }
                }));
            });
        }

        private static byte[] BuildMaterialList(IReadOnlyList<MeshMaterial> materials, float defaultAmbient, float defaultSpecular, float defaultDiffuse)
        {
            var mats = (materials == null || materials.Count == 0)
                ? new List<MeshMaterial> { new MeshMaterial { Name = "default" } }
                : materials;

            return RwStreamHelper.BuildChunk(RwChunkType.MaterialList, bw =>
            {
                bw.Write(RwStreamHelper.BuildChunk(RwChunkType.Struct, sbw =>
                {
                    sbw.Write(mats.Count);
                    for (int i = 0; i < mats.Count; i++)
                        sbw.Write(-1);
                }));

                foreach (var mat in mats)
                {
                    bw.Write(BuildMaterial(mat, defaultAmbient, defaultSpecular, defaultDiffuse));
                }
            });
        }

        private static byte[] BuildMaterial(MeshMaterial mat, float defaultAmbient, float defaultSpecular, float defaultDiffuse)
        {
            bool textured = !string.IsNullOrEmpty(mat.DiffuseTextureName);
            var fx = mat.Effects;
            // Texture flags 0x0001 (= mipmapped sampling) as written by SA vehicle exporters; props keep the legacy 0.
            ushort texFlags = fx != null ? (ushort)1 : (ushort)0;
            return RwStreamHelper.BuildChunk(RwChunkType.Material, bw =>
            {
                bw.Write(RwStreamHelper.BuildChunk(RwChunkType.Struct, sbw =>
                {
                    sbw.Write(0); // flags
                    sbw.Write(mat.DiffuseColor.R);
                    sbw.Write(mat.DiffuseColor.G);
                    sbw.Write(mat.DiffuseColor.B);
                    sbw.Write(mat.DiffuseColor.A);
                    sbw.Write(1); // unused (1)
                    sbw.Write(textured ? 1 : 0);
                    sbw.Write(fx?.Ambient ?? defaultAmbient);
                    sbw.Write(fx?.Specular ?? defaultSpecular);
                    sbw.Write(fx?.Diffuse ?? defaultDiffuse);
                }));

                if (textured)
                    bw.Write(BuildTextureChunk(mat.DiffuseTextureName, texFlags));

                // Extension order matches SA vehicle exporters: MatFX, Reflection Material, Specular Material.
                bw.Write(RwStreamHelper.BuildChunk(RwChunkType.Extension, ebw =>
                {
                    if (fx == null) return;
                    if (fx.EnvMapCoefficient.HasValue)
                        ebw.Write(BuildMatFxEnvMap(fx.EnvMapCoefficient.Value, fx.EnvMapTexture));
                    if (fx.ReflectionIntensity.HasValue)
                    {
                        ebw.Write(RwStreamHelper.BuildChunk(RwChunkType.ReflectionMaterialPLG, rbw =>
                        {
                            rbw.Write(1f); rbw.Write(1f); // env map scale X/Y
                            rbw.Write(1f); rbw.Write(1f); // env map offset X/Y
                            rbw.Write(fx.ReflectionIntensity.Value);
                            rbw.Write(0); // texture pointer placeholder
                        }));
                    }
                    if (fx.SpecularLevel.HasValue)
                    {
                        ebw.Write(RwStreamHelper.BuildChunk(RwChunkType.SpecularMaterialPLG, sbw =>
                        {
                            sbw.Write(fx.SpecularLevel.Value);
                            RwStreamHelper.WriteFixedString(sbw, fx.SpecularTexture ?? "vehiclespecdot64", 24);
                        }));
                    }
                }));
            });
        }

        private static byte[] BuildTextureChunk(string textureName, ushort flags)
        {
            return RwStreamHelper.BuildChunk(RwChunkType.Texture, tbw =>
            {
                tbw.Write(RwStreamHelper.BuildChunk(RwChunkType.Struct, sbw =>
                {
                    sbw.Write((byte)0x06); // FILTER_LINEAR_MIP_LINEAR
                    sbw.Write((byte)0x11); // U=WRAP, V=WRAP
                    sbw.Write(flags);
                }));
                tbw.Write(RwStreamHelper.BuildChunk(RwChunkType.String, s =>
                    s.Write(RwStreamHelper.PadRwString(textureName))));
                tbw.Write(RwStreamHelper.BuildChunk(RwChunkType.String, s =>
                    s.Write(RwStreamHelper.PadRwString(string.Empty))));
                tbw.Write(RwStreamHelper.BuildChunk(RwChunkType.Extension, _ => { }));
            });
        }

        /// <summary>
        /// MatFX material data: effect type ENVMAP(2), effect 1 = env map (coefficient, fbAlpha 0, texture), effect 2 = none.
        /// Byte layout verified against a working SA vehicle DFF.
        /// </summary>
        private static byte[] BuildMatFxEnvMap(float coefficient, string envTexture)
        {
            return RwStreamHelper.BuildChunk(RwChunkType.MaterialEffectsPLG, bw =>
            {
                bw.Write(2u);           // rpMATFXEFFECTENVMAP
                bw.Write(2u);           // effect 1 type: env map
                bw.Write(coefficient);
                bw.Write(0u);           // use frame-buffer alpha
                bool hasTex = !string.IsNullOrEmpty(envTexture);
                bw.Write(hasTex ? 1u : 0u);
                if (hasTex)
                    bw.Write(BuildTextureChunk(envTexture, 1));
                bw.Write(0u);           // effect 2 type: none
            });
        }

        private static byte[] BuildBinMeshPlg(MeshData part, bool optimizeStrips)
        {
            // SA draws the splits in this order. Blended materials (decals, glass) go after the opaque ones, so a decal is
            // never drawn before the floor under it (its depth writes would hide the floor through its clear pixels).
            bool Blended(int mi) => mi >= 0 && mi < part.Materials.Count && part.Materials[mi].HasAlpha;
            var groups = part.Triangles
                .GroupBy(t => t.MaterialIndex)
                .OrderBy(g => Blended(g.Key) ? 1 : 0)
                .ThenBy(g => g.Key)
                .ToList();

            uint totalListIndices = (uint)(part.Triangles.Count * 3);
            if (optimizeStrips && part.Triangles.Count >= 6 &&
                TryBuildMaterialStrips(groups, out var stripSplits, out uint totalStripIndices) &&
                totalStripIndices < totalListIndices * 0.90)
            {
                return RwStreamHelper.BuildChunk(RwChunkType.BinMeshPLG, bw =>
                {
                    bw.Write(1u); // flags = 1 (triangle strip)
                    bw.Write((uint)stripSplits.Count);
                    bw.Write(totalStripIndices);

                    foreach (var split in stripSplits)
                    {
                        bw.Write((uint)split.Indices.Count);
                        bw.Write((uint)split.MaterialIndex);
                        foreach (int idx in split.Indices)
                            bw.Write((uint)idx);
                    }
                });
            }

            return RwStreamHelper.BuildChunk(RwChunkType.BinMeshPLG, bw =>
            {
                bw.Write(0u); // flags = 0 (triangle list)
                bw.Write((uint)groups.Count);
                bw.Write(totalListIndices);

                foreach (var grp in groups)
                {
                    var tris = grp.ToList();
                    bw.Write((uint)(tris.Count * 3));
                    bw.Write((uint)grp.Key);
                    foreach (var t in tris)
                    {
                        bw.Write((uint)t.A);
                        bw.Write((uint)t.B);
                        bw.Write((uint)t.C);
                    }
                }
            });
        }

        private static bool TryBuildMaterialStrips(
            List<IGrouping<int, MeshTriangle>> groups,
            out List<(int MaterialIndex, List<int> Indices)> splits,
            out uint totalIndices)
        {
            splits = new List<(int, List<int>)>(groups.Count);
            totalIndices = 0;

            foreach (var grp in groups)
            {
                var flat = new List<int>();
                foreach (var t in grp) { flat.Add(t.A); flat.Add(t.B); flat.Add(t.C); }
                var strip = TriStripper.Build(flat);
                if (strip == null || !TriStripper.Verify(strip, flat))
                    return false;
                splits.Add((grp.Key, strip));
                totalIndices += (uint)strip.Count;
            }
            return true;
        }

        private static byte[] BuildExtraVertColourPlg(IReadOnlyList<MeshVertex> vertices)
        {
            return RwStreamHelper.BuildChunk(RwChunkType.ExtraVertColourPLG, bw =>
            {
                bw.Write(1u); // magic != 0 indicates vertex night colors follow
                for (int i = 0; i < vertices.Count; i++)
                {
                    var nc = vertices[i].NightColor;
                    bw.Write(nc.R);
                    bw.Write(nc.G);
                    bw.Write(nc.B);
                    bw.Write(nc.A);
                }
            });
        }

        private static byte[] Build2dfxPlg(IReadOnlyList<DffLight2dfx> lights)
        {
            return RwStreamHelper.BuildChunk(RwChunkType.Effect2dPLG, bw =>
            {
                bw.Write((uint)lights.Count);
                foreach (var l in lights)
                {
                    bw.Write(l.Position.X);
                    bw.Write(l.Position.Y);
                    bw.Write(l.Position.Z);
                    bw.Write(0u);    // entry_type = 0 (Light2dfx)
                    bw.Write(76u);   // payload size = 76 bytes

                    bw.Write(l.Color.R);
                    bw.Write(l.Color.G);
                    bw.Write(l.Color.B);
                    bw.Write(l.Color.A);
                    bw.Write(l.CoronaFarClip);
                    bw.Write(l.PointLightRange);
                    bw.Write(l.CoronaSize);
                    bw.Write(l.ShadowSize);
                    bw.Write(l.CoronaShowMode);
                    bw.Write(l.CoronaEnableReflection);
                    bw.Write(l.CoronaFlareType);
                    bw.Write(l.ShadowColorMultiplier);
                    bw.Write(l.Flags1);
                    RwStreamHelper.WriteFixedString(bw, l.CoronaTexName, 24);
                    RwStreamHelper.WriteFixedString(bw, l.ShadowTexName, 24);
                    bw.Write(l.ShadowZDistance);
                    bw.Write(l.Flags2);
                    bw.Write((byte)0); // 1-byte padding to complete 76 bytes
                }
            });
        }
    }
}
