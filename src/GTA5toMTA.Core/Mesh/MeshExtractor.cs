using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using CodeWalker.GameFiles;

namespace GTA5toMTA.Core.Mesh
{
    public static class MeshExtractor
    {
        private static readonly string[] DiffuseSamplerKeys =
        {
            "diffusesampler",
            "basesampler",
            "basetexturesampler",
            "diffusesampler_layer0",
            "texturesampler",
            "albedosampler"
        };

        static MeshExtractor()
        {
            // Sampler names must be in JenkIndex, or parameter hashes print as numbers and only the fallback applies.
            foreach (var n in new[]
            {
                "diffusesampler", "diffusesampler2", "diffusesampler3", "basesampler", "basetexturesampler",
                "texturesampler_layer0", "texturesampler_layer1", "texturesampler_layer2", "texturesampler_layer3",
                "bumpsampler", "bumpsampler_layer0", "bumpsampler_layer1", "bumpsampler_layer2", "bumpsampler_layer3",
                "specsampler", "detailsampler", "environmentsampler", "dirtsampler", "lookupsampler", "heightsampler",
                "tintpalettesampler", "distancemapsampler", "snowsampler", "noisesampler", "albedosampler",
                "emissivemultiplier", "dirtdecalmask"
            })
                JenkIndex.Ensure(n);
            GtaShaderNames.Register();
        }

        private static readonly string[] DiffuseColorKeys =
        {
            "matdiffusecolor",
            "diffusecolor",
            "matmaterialcolorscale"
        };

        public static MeshData ExtractStaticMesh(
            DrawableBase drawable,
            string fallbackName = "prop",
            Config.TargetLodLevel targetLod = Config.TargetLodLevel.High,
            float decalLift = 0f)
        {
            if (drawable == null)
                throw new ArgumentNullException(nameof(drawable));

            string drawableName = (drawable as Drawable)?.Name ?? (drawable as FragDrawable)?.Name;
            var models = SelectLodModels(drawable, targetLod);
            if (models == null || models.Length == 0)
                throw new InvalidDataException($"Drawable '{drawableName ?? fallbackName}' has no static geometry models.");

            var result = new MeshData
            {
                Name = CleanAssetName(drawableName, fallbackName),
                SourceBounds = new BoundingBox3
                {
                    Min = ToSysVec3(drawable.BoundingBoxMin),
                    Max = ToSysVec3(drawable.BoundingBoxMax)
                }
            };

            var shaders = drawable.ShaderGroup?.Shaders?.data_items;
            var shaderToMatIdx = new Dictionary<int, int>();
            var boneMatrices = ComputeBoneMatrices(drawable.Skeleton?.Bones?.Items);

            bool anyNormals = false;
            bool anyTexCoords = false;
            bool anyColors = false;

            foreach (var model in models)
            {
                if (model?.Geometries == null) continue;
                int modelBone = model.BoneIndex;
                bool hasBoneXform = model.HasSkin == 0 && boneMatrices != null && modelBone > 0 && modelBone < boneMatrices.Length;
                Matrix4x4 boneMat = hasBoneXform ? boneMatrices[modelBone] : Matrix4x4.Identity;

                foreach (var geom in model.Geometries)
                {
                    if (geom?.VertexData == null || geom.IndexBuffer?.Indices == null) continue;

                    int matIndex = ResolveMaterial(geom, shaders, shaderToMatIdx, result.Materials);
                    var vdata = geom.VertexData;
                    int vCount = vdata.VertexCount;
                    if (vCount == 0) continue;
                    if (result.Materials[matIndex].Decal == DecalKind.Invisible)
                    {
                        // lighting-only decal: SA would draw its texture as an opaque sheet
                        result.SkippedDecalTriangles += geom.IndexBuffer.Indices.Length / 3;
                        continue;
                    }

                    var info = vdata.Info;
                    var posType = info.GetComponentType((int)VertexSemantics.Position);
                    if (posType == VertexComponentType.Nothing) continue;

                    var normType = info.GetComponentType((int)VertexSemantics.Normal);
                    var uvType = info.GetComponentType((int)VertexSemantics.TexCoord0);
                    var colType = info.GetComponentType((int)VertexSemantics.Colour0);

                    if (normType != VertexComponentType.Nothing) anyNormals = true;
                    if (uvType != VertexComponentType.Nothing) anyTexCoords = true;
                    if (colType != VertexComponentType.Nothing) anyColors = true;

                    int baseVertex = result.Vertices.Count;
                    var decal = result.Materials[matIndex].Decal;
                    float lift = decal == DecalKind.Colour || decal == DecalKind.Dirt ? decalLift : 0f;
                    if (lift > 0f) result.LiftedDecalVertices += vCount;
                    for (int v = 0; v < vCount; v++)
                    {
                        var pos = ReadVec3(vdata, v, (int)VertexSemantics.Position, posType);
                        var norm = normType != VertexComponentType.Nothing
                            ? SafeNormalize(ReadVec3(vdata, v, (int)VertexSemantics.Normal, normType))
                            : Vector3.UnitZ;
                        if (hasBoneXform)
                        {
                            pos = Vector3.Transform(pos, boneMat);
                            norm = SafeNormalize(Vector3.TransformNormal(norm, boneMat));
                        }
                        if (lift > 0f) pos += norm * lift;   // decal: SA has no depth bias
                        var uv = uvType != VertexComponentType.Nothing
                            ? ReadVec2(vdata, v, (int)VertexSemantics.TexCoord0, uvType)
                            : Vector2.Zero;
                        var color = colType != VertexComponentType.Nothing
                            ? ReadColor(vdata, v, (int)VertexSemantics.Colour0, colType)
                            : RgbaColor.White;

                        result.Vertices.Add(new MeshVertex
                        {
                            Position = pos,
                            Normal = norm,
                            Uv = uv,
                            Color = color
                        });
                    }

                    var indices = geom.IndexBuffer.Indices;
                    int triCount = indices.Length / 3;
                    for (int t = 0; t < triCount; t++)
                    {
                        int i0 = indices[t * 3 + 0];
                        int i1 = indices[t * 3 + 1];
                        int i2 = indices[t * 3 + 2];

                        if (i0 >= vCount || i1 >= vCount || i2 >= vCount) continue;
                        if (i0 == i1 || i1 == i2 || i0 == i2) continue;

                        result.Triangles.Add(new MeshTriangle(
                            baseVertex + i0,
                            baseVertex + i1,
                            baseVertex + i2,
                            matIndex));
                    }
                }
            }

            if (result.Materials.Count == 0)
            {
                result.Materials.Add(new MeshMaterial { Name = "default" });
            }

            result.HasNormals = anyNormals;
            result.HasTexCoords = anyTexCoords;
            bool hasTexturedMat = result.Materials.Any(m => !string.IsNullOrEmpty(m.DiffuseTextureName));
            result.HasVertexColors = anyColors && HasUsableVertexColors(result.Vertices, hasTexturedMat);
            if (!result.HasVertexColors)
            {
                for (int i = 0; i < result.Vertices.Count; i++)
                {
                    var v = result.Vertices[i];
                    v.Color = RgbaColor.White;
                    v.NightColor = RgbaColor.White;
                    result.Vertices[i] = v;
                }
            }
            result.OriginalTriangleCount = result.Triangles.Count;

            if (result.SourceBounds.Size.LengthSquared() < 1e-8f && result.Vertices.Count > 0)
            {
                result.SourceBounds = BoundingBox3.FromVertices(result.Vertices);
            }

            return result;
        }

        private static bool HasUsableVertexColors(List<MeshVertex> vertices, bool hasTexturedMaterials)
        {
            // Guard against GTA V shaders that store zeroed Colour0 masks OR channel-packed RGB shader masks
            // (e.g. R=AO, G=0 wind, B=AO/emissive -> renders neon pink/red if used as RenderWare prelit!).
            if (vertices.Count == 0) return false;
            byte maxRgb = 0;
            int nonBlack = 0;
            int maskLike = 0;

            for (int i = 0; i < vertices.Count; i++)
            {
                var c = vertices[i].Color;
                byte hi = Math.Max(c.R, Math.Max(c.G, c.B));
                byte lo = Math.Min(c.R, Math.Min(c.G, c.B));
                if (hi > maxRgb) maxRgb = hi;
                if (hi < 8) continue;

                nonBlack++;
                bool magentaMask = c.R > 140 && c.G < 60 && c.B > 110;
                bool channelPackedMask = lo < 12 && (hi - lo) > 65;
                bool pureChannelMask = hasTexturedMaterials && (hi - lo > 65);
                if (magentaMask || channelPackedMask || pureChannelMask)
                    maskLike++;
            }

            if (maxRgb < 8 || nonBlack == 0)
                return false;

            // If >=5% of lit vertices carry magenta or extreme single/dual-channel shader masks, drop prelit colors
            if (maskLike * 20 >= nonBlack)
                return false;

            return true;
        }

        private static Matrix4x4[] ComputeBoneMatrices(Bone[] bones)
        {
            if (bones == null || bones.Length == 0) return null;
            var world = new Matrix4x4[bones.Length];
            var done = new bool[bones.Length];

            Matrix4x4 GetWorld(int idx)
            {
                if (idx < 0 || idx >= bones.Length || bones[idx] == null) return Matrix4x4.Identity;
                if (done[idx]) return world[idx];

                var b = bones[idx];
                var q = new Quaternion(b.Rotation.X, b.Rotation.Y, b.Rotation.Z, b.Rotation.W);
                q = q.LengthSquared() < 1e-6f ? Quaternion.Identity : Quaternion.Normalize(q);
                var sc = new Vector3(
                    Math.Abs(b.Scale.X) > 1e-5f ? b.Scale.X : 1f,
                    Math.Abs(b.Scale.Y) > 1e-5f ? b.Scale.Y : 1f,
                    Math.Abs(b.Scale.Z) > 1e-5f ? b.Scale.Z : 1f);
                var local = Matrix4x4.CreateScale(sc) *
                            Matrix4x4.CreateFromQuaternion(q) *
                            Matrix4x4.CreateTranslation(b.Translation.X, b.Translation.Y, b.Translation.Z);
                int p = b.ParentIndex;
                world[idx] = (p >= 0 && p < bones.Length && p != idx) ? local * GetWorld(p) : local;
                done[idx] = true;
                return world[idx];
            }

            for (int i = 0; i < bones.Length; i++)
                GetWorld(i);
            return world;
        }

        private static DrawableModel[] SelectLodModels(DrawableBase drawable, Config.TargetLodLevel targetLod)
        {
            return LodSelection.Select(drawable, targetLod, "drawable", out _);
        }

        private static int ResolveMaterial(
            DrawableGeometry geom,
            ShaderFX[] shaders,
            Dictionary<int, int> shaderToMatIdx,
            List<MeshMaterial> materials)
        {
            int shaderId = geom.ShaderID;
            if (shaderToMatIdx.TryGetValue(shaderId, out int existing))
                return existing;

            ShaderFX shader = geom.Shader;
            if (shader == null && shaders != null && shaderId >= 0 && shaderId < shaders.Length)
                shader = shaders[shaderId];

            var mat = ExtractDiffuseMaterial(shader, shaderId);
            int idx = materials.Count;
            materials.Add(mat);
            shaderToMatIdx[shaderId] = idx;
            return idx;
        }

        private static MeshMaterial ExtractDiffuseMaterial(ShaderFX shader, int shaderId)
        {
            var mat = new MeshMaterial
            {
                Name = $"mat_{shaderId}",
                DiffuseColor = RgbaColor.White
            };

            if (shader == null) return mat;

            string shaderName = shader.Name.ToCleanString();
            string fileName = shader.FileName.ToCleanString();
            string combined = $"{shaderName} {fileName}".ToLowerInvariant();
            mat.SourceShaderName = string.IsNullOrEmpty(fileName) ? shaderName : fileName;
            mat.Name = !string.IsNullOrEmpty(shaderName) ? shaderName : $"mat_{shaderId}";

            mat.HasAlpha = shader.RenderBucket != 0 ||
                           combined.Contains("alpha") ||
                           combined.Contains("cutout") ||
                           combined.Contains("glass") ||
                           combined.Contains("decal") ||
                           combined.Contains("foliage");
            mat.Decal = ClassifyDecal(combined);

            mat.IsTwoSided = combined.Contains("twosided") ||
                             combined.Contains("2sided") ||
                             combined.Contains("double") ||
                             combined.Contains("foliage") ||
                             combined.Contains("trees") ||
                             combined.Contains("leaves") ||
                             combined.Contains("wire") ||
                             combined.Contains("fence");

            var pblock = shader.ParametersList;
            if (pblock?.Parameters == null || pblock.Hashes == null) return mat;

            var texParams = new List<(string Sampler, string Texture)>();
            for (int i = 0; i < pblock.Parameters.Length && i < pblock.Hashes.Length; i++)
            {
                var param = pblock.Parameters[i];
                var hashName = pblock.Hashes[i].ToString().ToLowerInvariant();

                if (param.DataType == 0)
                {
                    string texName = ExtractTextureName(param.Data);
                    if (!string.IsNullOrEmpty(texName)) texParams.Add((hashName, texName));
                }
                else if (param.DataType == 1 && hashName == "emissivemultiplier")
                {
                    if (TryExtractVec4(param.Data, out var em) && em.X > 0f && !float.IsNaN(em.X))
                        mat.EmissiveMultiplier = em.X;
                }
                else if (param.DataType == 1 && hashName == "dirtdecalmask")
                {
                    if (TryExtractVec4(param.Data, out var dm) && !float.IsNaN(dm.X + dm.Y + dm.Z + dm.W))
                        mat.DecalMask = new Vector4(dm.X, dm.Y, dm.Z, dm.W);
                }
                else if (param.DataType == 1 && DiffuseColorKeys.Any(k => hashName.Contains(k)))
                {
                    if (TryExtractVec4(param.Data, out var c))
                    {
                        byte r = ClampByte(c.X * 255f);
                        byte g = ClampByte(c.Y * 255f);
                        byte b = ClampByte(c.Z * 255f);
                        byte a = ClampByte(c.W * 255f);
                        bool magentaMaskTint = r > 150 && g < 45 && b > 120;
                        if (!magentaMaskTint)
                            mat.DiffuseColor = new RgbaColor(r, g, b, a);
                        if (a < 255) mat.HasAlpha = true;
                    }
                }
            }

            mat.DiffuseTextureName = PickDiffuseTexture(texParams);
            // A GTA V colour parameter is only a stand-in for a missing texture. With a texture, SA multiplies the
            // material colour into it, so a tint parameter would darken or colour the whole surface: keep it white.
            if (!string.IsNullOrEmpty(mat.DiffuseTextureName))
            {
                var c = mat.DiffuseColor;
                if (c.R != 255 || c.G != 255 || c.B != 255) mat.SourceTint = c;
                mat.DiffuseColor = new RgbaColor(255, 255, 255, c.A);
            }
            return mat;
        }

        /// <summary>GTA V decal family from the shader name and file name (lowercase).</summary>
        public static DecalKind ClassifyDecal(string shaderNames)
        {
            string s = (shaderNames ?? "").ToLowerInvariant();
            if (!s.Contains("decal")) return DecalKind.None;
            if (s.Contains("decal_normal_only") || s.Contains("decal_shadow_only") || s.Contains("decal_amb_only") || s.Contains("decal_spec_only"))
                return DecalKind.Invisible;
            if (s.Contains("decal_dirt")) return DecalKind.Dirt;
            return DecalKind.Colour;
        }

        /// <summary>
        /// Picks the SA diffuse texture from a shader's texture parameters (sampler name lowercased, texture name).
        /// Normal/spec/mask maps never win, even when they sit in a diffuse-named sampler (seen in ported props),
        /// and a second diffuse layer (DiffuseSampler2, *_layer1..3) only wins when nothing else is usable.
        /// </summary>
        public static string PickDiffuseTexture(IReadOnlyList<(string Sampler, string Texture)> texParams)
        {
            string secondary = null, fallback = null;
            foreach (var (sampler, tex) in texParams)
            {
                if (string.IsNullOrWhiteSpace(tex)) continue;
                bool nonDiffuseName = IsNonDiffuseTextureName(tex);
                bool diffuseSampler = DiffuseSamplerKeys.Any(k => sampler.Contains(k)) && !IsNonDiffuseSampler(sampler);
                if (diffuseSampler && !nonDiffuseName)
                {
                    bool secondLayer = sampler.EndsWith("2") || sampler.EndsWith("3") || sampler.Contains("layer1") ||
                                       sampler.Contains("layer2") || sampler.Contains("layer3");
                    if (!secondLayer) return tex;
                    secondary ??= tex;
                    continue;
                }
                if (fallback == null && !nonDiffuseName && !IsNonDiffuseSampler(sampler))
                    fallback = tex;
            }
            return secondary ?? fallback;
        }

        private static bool IsNonDiffuseSampler(string s) =>
            s.Contains("bump") || s.Contains("normal") || s.Contains("spec") || s.Contains("env") || s.Contains("detail") ||
            s.Contains("mask") || s.Contains("tint") || s.Contains("emissive") || s.Contains("palette") || s.Contains("lut") ||
            s.Contains("ao") || s.Contains("dirt") || s.Contains("damage") || s.Contains("noise") || s.Contains("height") ||
            s.Contains("distance") || s.Contains("snow") || s.Contains("wrinkle") || s.Contains("lookup");

        private static bool IsNonDiffuseTextureName(string texName)
        {
            if (string.IsNullOrWhiteSpace(texName)) return true;
            string s = System.IO.Path.GetFileNameWithoutExtension(texName.Trim()).ToLowerInvariant();
            return s.EndsWith("_s") || s.EndsWith("_n") || s.EndsWith("_nrm") || s.EndsWith("_spec") ||
                   s.EndsWith("_specular") || s.EndsWith("_normal") || s.EndsWith("_bump") ||
                   s.EndsWith("_mask") || s.EndsWith("_ao") || s.EndsWith("_gloss") ||
                   s.EndsWith("_rough") || s.EndsWith("_roughness") || s.EndsWith("_metallic");
        }

        private static string ExtractTextureName(object data)
        {
            if (data is TextureBase tb && !string.IsNullOrWhiteSpace(tb.Name))
                return tb.Name.Trim();
            return null;
        }

        private static bool TryExtractVec4(object data, out Vector4 vec)
        {
            if (data is SharpDX.Vector4 sv)
            {
                vec = new Vector4(sv.X, sv.Y, sv.Z, sv.W);
                return true;
            }
            if (data is SharpDX.Vector4[] sva && sva.Length > 0)
            {
                vec = new Vector4(sva[0].X, sva[0].Y, sva[0].Z, sva[0].W);
                return true;
            }
            vec = Vector4.One;
            return false;
        }

        private static Vector3 ReadVec3(VertexData vd, int v, int semantic, VertexComponentType type)
        {
            switch (type)
            {
                case VertexComponentType.Float3:
                    return ToSysVec3(vd.GetVector3(v, semantic));
                case VertexComponentType.Float4:
                    var v4 = vd.GetVector4(v, semantic);
                    return new Vector3(v4.X, v4.Y, v4.Z);
                case VertexComponentType.Half4:
                    var h4 = vd.GetHalf4(v, semantic);
                    return new Vector3((float)h4.X, (float)h4.Y, (float)h4.Z);
                case VertexComponentType.RGBA8SNorm:
                    var sn = vd.GetRGBA8SNorm(v, semantic);
                    return new Vector3(sn.X, sn.Y, sn.Z);
                default:
                    return Vector3.Zero;
            }
        }

        private static Vector2 ReadVec2(VertexData vd, int v, int semantic, VertexComponentType type)
        {
            switch (type)
            {
                case VertexComponentType.Float2:
                    var v2 = vd.GetVector2(v, semantic);
                    return new Vector2(v2.X, v2.Y);
                case VertexComponentType.Half2:
                    var h2 = vd.GetHalf2(v, semantic);
                    return new Vector2((float)h2.X, (float)h2.Y);
                case VertexComponentType.Float3:
                case VertexComponentType.Float4:
                    var v3 = vd.GetVector3(v, semantic);
                    return new Vector2(v3.X, v3.Y);
                default:
                    return Vector2.Zero;
            }
        }

        private static RgbaColor ReadColor(VertexData vd, int v, int semantic, VertexComponentType type)
        {
            var c = (type == VertexComponentType.UByte4) ? vd.GetUByte4(v, semantic) : vd.GetColour(v, semantic);
            return new RgbaColor(c.R, c.G, c.B, c.A);
        }

        private static Vector3 ToSysVec3(SharpDX.Vector3 v) => new Vector3(v.X, v.Y, v.Z);

        private static Vector3 SafeNormalize(Vector3 v)
        {
            float len = v.Length();
            return len > 1e-6f ? v / len : Vector3.UnitZ;
        }

        private static byte ClampByte(float val) =>
            (byte)Math.Max(0, Math.Min(255, (int)Math.Round(val)));

        private static string CleanAssetName(string raw, string fallback)
        {
            if (string.IsNullOrWhiteSpace(raw)) return fallback;
            var name = System.IO.Path.GetFileNameWithoutExtension(raw.Trim());
            return string.IsNullOrWhiteSpace(name) ? fallback : name;
        }
    }
}
