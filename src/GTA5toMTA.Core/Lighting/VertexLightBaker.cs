using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using GTA5toMTA.Core.Mesh;

namespace GTA5toMTA.Core.Lighting
{
    /// <summary>Settings for <see cref="VertexLightBaker"/>. Defaults target SA building prelit ranges.</summary>
    public sealed class LightBakeSettings
    {
        /// <summary>Ambient-occlusion rays per vertex (cosine-weighted hemisphere). 0 disables AO and shadows.</summary>
        public int AoRays { get; set; } = 16;
        /// <summary>Occluders further than this (metres) do not darken AO.</summary>
        public float AoDistance { get; set; } = 4f;
        /// <summary>Rays that hit geometry within this distance (but past AoDistance) count as indoors, not sky.</summary>
        public float SkyDistance { get; set; } = 60f;
        /// <summary>Direction towards the sun (normalized internally).</summary>
        public Vector3 SunDirection { get; set; } = new Vector3(0.35f, -0.45f, 0.82f);
        public float SunShadowDistance { get; set; } = 150f;
        /// <summary>Day prelit range (0..255) between fully occluded and fully lit.</summary>
        public float DayMin { get; set; } = 60f;
        public float DayMax { get; set; } = 200f;
        /// <summary>Night ambient range (0..255) before local lights are added.</summary>
        public float NightMin { get; set; } = 14f;
        public float NightMax { get; set; } = 72f;
        /// <summary>Scale for baked local lights (1 = a light at intensity 4 adds up to ~200 at its centre).</summary>
        public float LocalLightStrength { get; set; } = 1f;
        public Vector3 SkyTint { get; set; } = new Vector3(0.93f, 0.97f, 1.0f);
        public Vector3 SunTint { get; set; } = new Vector3(1.0f, 0.96f, 0.88f);
        public Vector3 NightTint { get; set; } = new Vector3(0.74f, 0.82f, 1.0f);
        /// <summary>A material with an emissiveMultiplier at or above this counts as emissive.</summary>
        public float EmissiveMultiplierThreshold { get; set; } = 1f;
        public int MaxThreads { get; set; }
    }

    public sealed class LightBakeStats
    {
        public int Vertices { get; set; }
        public int UniqueSamples { get; set; }
        public int EmissiveVertices { get; set; }
        public int LightsUsed { get; set; }
        public int VerticesLitByLocalLights { get; set; }
        public long RaysCast { get; set; }
        public int ExtraOccluders { get; set; }
        public double ElapsedMs { get; set; }
        public (byte Min, double Mean, byte Max) DayLuma { get; set; }
        public (byte Min, double Mean, byte Max) NightLuma { get; set; }

        public override string ToString() =>
            $"Light bake: {Vertices} verts ({UniqueSamples} unique samples), {RaysCast:N0} rays, {LightsUsed} light(s) " +
            $"lighting {VerticesLitByLocalLights} vert(s), {EmissiveVertices} emissive vert(s); " +
            $"day luma {DayLuma.Min}/{DayLuma.Mean:0}/{DayLuma.Max}, night luma {NightLuma.Min}/{NightLuma.Mean:0}/{NightLuma.Max} (min/mean/max); {ElapsedMs:0} ms";
    }

    /// <summary>
    /// Bakes SA day (prelit) and night (ExtraVertColour) vertex colours from geometry:
    /// day = sky visibility (ray-cast AO) + sun with a shadow ray; night = dim bluish sky visibility + local lights
    /// (range falloff, spot cone, occlusion ray). Emissive materials stay full-bright day and night.
    /// MTA's createLight does not light objects, so this bake is what makes building lights visible on walls.
    /// </summary>
    public static class VertexLightBaker
    {
        public static bool IsEmissiveMaterial(MeshMaterial m, float multiplierThreshold = 1f)
        {
            if (m == null) return false;
            string s = $"{m.SourceShaderName} {m.Name}".ToLowerInvariant();
            if (s.Contains("emissive") || s.Contains("neon") || s.Contains("glow")) return true;
            return m.EmissiveMultiplier >= multiplierThreshold;
        }

        /// <param name="extraOccluders">Triangles not in the mesh (e.g. neighbouring chunks) that also block sky, sun and lights.</param>
        public static LightBakeStats Bake(MeshData mesh, IReadOnlyList<SceneLight> lights, LightBakeSettings settings,
            IReadOnlyList<(Vector3, Vector3, Vector3)> extraOccluders = null)
        {
            if (mesh == null) throw new ArgumentNullException(nameof(mesh));
            settings ??= new LightBakeSettings();
            lights ??= Array.Empty<SceneLight>();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var stats = new LightBakeStats { Vertices = mesh.Vertices.Count };
            if (mesh.Vertices.Count == 0) return stats;

            // 1. Emissive flags and occluder triangles (translucent materials do not cast shadows/AO)
            var emissiveMat = mesh.Materials.Select(m => IsEmissiveMaterial(m, settings.EmissiveMultiplierThreshold)).ToArray();
            var isEmissiveVert = new bool[mesh.Vertices.Count];
            var occluders = new List<(Vector3, Vector3, Vector3)>(mesh.Triangles.Count);
            foreach (var t in mesh.Triangles)
            {
                bool inRange = t.MaterialIndex >= 0 && t.MaterialIndex < mesh.Materials.Count;
                if (inRange && emissiveMat[t.MaterialIndex])
                {
                    isEmissiveVert[t.A] = true; isEmissiveVert[t.B] = true; isEmissiveVert[t.C] = true;
                }
                if (inRange && mesh.Materials[t.MaterialIndex].HasAlpha) continue;
                occluders.Add((mesh.Vertices[t.A].Position, mesh.Vertices[t.B].Position, mesh.Vertices[t.C].Position));
            }
            if (extraOccluders != null) occluders.AddRange(extraOccluders);
            stats.ExtraOccluders = extraOccluders?.Count ?? 0;
            var bvh = new TriangleBvh(occluders);

            // 2. Lights: snap prop-less lights off walls, drop lights that are off at night and day
            var active = new List<SceneLight>();
            foreach (var l in lights)
            {
                if (l == null || l.Range <= 0.05f || (!l.OnAtNight && !l.OnAtDay)) continue;
                var lit = l.SnapOffSurface ? SnapOffSurface(l, bvh) : l;
                active.Add(lit);
            }
            stats.LightsUsed = active.Count;

            // 3. Unique samples (welding has not run yet, so many vertices share position+normal)
            var keyToSample = new Dictionary<(int, int, int, int, int, int, bool), int>();
            var sampleOf = new int[mesh.Vertices.Count];
            var samplePos = new List<Vector3>();
            var sampleNrm = new List<Vector3>();
            var sampleEmissive = new List<bool>();
            for (int i = 0; i < mesh.Vertices.Count; i++)
            {
                var v = mesh.Vertices[i];
                var n = v.Normal.LengthSquared() > 1e-8f ? Vector3.Normalize(v.Normal) : Vector3.UnitZ;
                var key = ((int)MathF.Round(v.Position.X * 1000f), (int)MathF.Round(v.Position.Y * 1000f), (int)MathF.Round(v.Position.Z * 1000f),
                           (int)MathF.Round(n.X * 100f), (int)MathF.Round(n.Y * 100f), (int)MathF.Round(n.Z * 100f), isEmissiveVert[i]);
                if (!keyToSample.TryGetValue(key, out int s))
                {
                    s = samplePos.Count;
                    keyToSample[key] = s;
                    samplePos.Add(v.Position);
                    sampleNrm.Add(n);
                    sampleEmissive.Add(isEmissiveVert[i]);
                }
                sampleOf[i] = s;
            }
            stats.UniqueSamples = samplePos.Count;

            var dirs = CosineDirections(Math.Max(0, settings.AoRays));
            var sun = settings.SunDirection.LengthSquared() > 1e-8f ? Vector3.Normalize(settings.SunDirection) : Vector3.UnitZ;
            var dayOut = new Vector3[samplePos.Count];
            var nightOut = new Vector3[samplePos.Count];
            var litByLight = new bool[samplePos.Count];
            long rays = 0;

            var po = new ParallelOptions { MaxDegreeOfParallelism = settings.MaxThreads > 0 ? settings.MaxThreads : Environment.ProcessorCount };
            Parallel.For(0, samplePos.Count, po, () => 0L, (s, _, localRays) =>
            {
                if (sampleEmissive[s])
                {
                    dayOut[s] = new Vector3(255f);
                    nightOut[s] = new Vector3(255f);
                    return localRays;
                }

                var p = samplePos[s];
                var n = sampleNrm[s];
                var origin = p + n * 0.01f;

                // Sky visibility: cosine-weighted hemisphere rays, rotated per sample to avoid banding.
                // Unblocked rays weigh more when they point up (sky) than sideways/down (ground bounce);
                // blocked rays still count a little (light bounced off the occluder).
                float sky;
                if (dirs.Length > 0)
                {
                    BuildBasis(n, s, out var tx, out var ty);
                    float acc = 0f;
                    foreach (var d in dirs)
                    {
                        var w = Vector3.Normalize(tx * d.X + ty * d.Y + n * d.Z);
                        float hit = bvh.NearestHit(origin, w, settings.SkyDistance);
                        localRays++;
                        if (hit < settings.AoDistance) acc += 0.18f;            // contact occlusion
                        else if (hit < settings.SkyDistance) acc += 0.34f;      // under a roof / indoors
                        else acc += 0.55f + 0.45f * (Math.Clamp(w.Z, -1f, 1f) + 1f) * 0.5f; // open sky
                    }
                    sky = Math.Clamp(acc / dirs.Length, 0f, 1f);
                }
                else
                {
                    sky = 0.78f + 0.22f * n.Z;
                }

                float nl = Vector3.Dot(n, sun);
                float sunVis = 0f;
                if (nl > 0f)
                {
                    sunVis = 1f;
                    if (dirs.Length > 0)
                    {
                        localRays++;
                        if (bvh.Occluded(origin, sun, settings.SunShadowDistance)) sunVis = 0f;
                    }
                }

                var dayLight = settings.SkyTint * (0.62f * sky) + settings.SunTint * (0.48f * nl * sunVis);
                dayOut[s] = new Vector3(settings.DayMin) + (settings.DayMax - settings.DayMin) * Vector3.Clamp(dayLight, Vector3.Zero, Vector3.One);

                var night = settings.NightTint * (settings.NightMin + (settings.NightMax - settings.NightMin) * sky);
                var dayLocal = Vector3.Zero;
                foreach (var l in active)
                {
                    var toL = l.Position - p;
                    float dist = toL.Length();
                    if (dist >= l.Range || dist < 1e-4f) continue;
                    var ldir = toL / dist;
                    float ndl = Vector3.Dot(n, ldir);
                    // slight wrap so surfaces right next to a fixture still pick up some light
                    float lambert = Math.Clamp((ndl + 0.2f) / 1.2f, 0f, 1f);
                    if (lambert <= 0f) continue;
                    float spot = 1f;
                    if (l.Type == SceneLightType.Spot)
                    {
                        float cosA = Vector3.Dot(-ldir, l.Direction);
                        float cosOuter = MathF.Cos(l.ConeOuterDeg * MathF.PI / 180f);
                        float cosInner = MathF.Cos(Math.Min(l.ConeInnerDeg, l.ConeOuterDeg - 0.5f) * MathF.PI / 180f);
                        spot = SmoothStep(cosOuter, cosInner, cosA);
                        if (spot <= 0f) continue;
                    }
                    float x = dist / l.Range;
                    float window = (1f - x * x);
                    float atten = window * window / (1f + 4f * x * x * (l.FalloffExponent / 8f));
                    // Stop the shadow ray short of the light so the fixture's own housing does not block it.
                    float shadowLen = dist - Math.Min(0.3f, dist * 0.5f);
                    if (shadowLen > 0.02f)
                    {
                        localRays++;
                        if (bvh.Occluded(origin, ldir, shadowLen)) continue;
                    }
                    float strength = settings.LocalLightStrength * Math.Clamp(l.Intensity / 4f, 0.25f, 3f);
                    var add = l.Color * (200f * strength * atten * lambert * spot);
                    if (l.OnAtNight) night += add;
                    // By day a light matters where daylight does not reach: day-on lights count 35% outdoors,
                    // and any light counts up to 60% in enclosed spots (scaled by 1 - sky visibility).
                    float dayShare = Math.Max(l.OnAtDay ? 0.35f : 0f, 0.6f * Math.Clamp(1f - sky, 0f, 1f));
                    dayLocal += add * dayShare;
                    if (add.X + add.Y + add.Z > 3f) litByLight[s] = true;
                }
                dayOut[s] += dayLocal;
                nightOut[s] = night;
                return localRays;
            }, r => System.Threading.Interlocked.Add(ref rays, r));
            stats.RaysCast = rays;
            stats.VerticesLitByLocalLights = litByLight.Count(b => b);

            // 4. Write back, modulated by usable GTA V vertex colours (kept from extraction) and keeping alpha
            bool useSrc = mesh.HasVertexColors;
            int emissiveCount = 0;
            long daySum = 0, nightSum = 0;
            byte dMin = 255, dMax = 0, nMin = 255, nMax = 0;
            for (int i = 0; i < mesh.Vertices.Count; i++)
            {
                var v = mesh.Vertices[i];
                int s = sampleOf[i];
                var src = useSrc && !isEmissiveVert[i]
                    ? new Vector3(v.Color.R, v.Color.G, v.Color.B) / 255f
                    : Vector3.One;
                byte a = useSrc ? v.Color.A : (byte)255;
                var day = ToColor(dayOut[s] * src, a);
                var night = ToColor(nightOut[s] * src, a);
                v.Color = day;
                v.NightColor = night;
                mesh.Vertices[i] = v;
                if (isEmissiveVert[i]) emissiveCount++;

                byte dl = Luma(day), nlm = Luma(night);
                daySum += dl; nightSum += nlm;
                dMin = Math.Min(dMin, dl); dMax = Math.Max(dMax, dl);
                nMin = Math.Min(nMin, nlm); nMax = Math.Max(nMax, nlm);
            }
            mesh.HasVertexColors = true;
            mesh.HasNightVertexColors = true;
            stats.EmissiveVertices = emissiveCount;
            stats.DayLuma = (dMin, daySum / (double)mesh.Vertices.Count, dMax);
            stats.NightLuma = (nMin, nightSum / (double)mesh.Vertices.Count, nMax);
            stats.ElapsedMs = sw.Elapsed.TotalMilliseconds;
            return stats;
        }

        /// <summary>
        /// Snaps every light with <see cref="SceneLight.SnapOffSurface"/> against the given triangles and returns
        /// new lights (snap flag cleared), so baking, 2DFX and MTA lights all use the same position.
        /// </summary>
        public static List<SceneLight> SnapLights(IReadOnlyList<SceneLight> lights, IReadOnlyList<(Vector3, Vector3, Vector3)> triangles, out int moved)
        {
            moved = 0;
            var result = new List<SceneLight>(lights.Count);
            if (!lights.Any(l => l.SnapOffSurface))
            {
                result.AddRange(lights);
                return result;
            }
            var bvh = new TriangleBvh(triangles);
            foreach (var l in lights)
            {
                if (!l.SnapOffSurface) { result.Add(l); continue; }
                var s = SnapOffSurface(l, bvh);
                if (!ReferenceEquals(s, l)) moved++;
                s = ReferenceEquals(s, l) ? l.Clone() : s;
                s.SnapOffSurface = false;
                result.Add(s);
            }
            return result;
        }

        /// <summary>
        /// Moves a light with no fixture geometry 0.3 m off the closest surface within 1.5 m, on the side the
        /// light is on. Wall lamps from base-game props sit on the wall, which would leave the wall unlit.
        /// </summary>
        public static SceneLight SnapOffSurface(SceneLight light, TriangleBvh bvh)
        {
            float best = 1.5f;
            Vector3 bestNormal = Vector3.Zero, bestDir = Vector3.Zero;
            foreach (var d in AxisAndDiagonalDirections)
            {
                float? t = bvh.Closest(light.Position, d, best, out var hn, 0f);
                if (t.HasValue && t.Value < best)
                {
                    best = t.Value;
                    bestNormal = hn;
                    bestDir = d;
                }
            }
            if (bestNormal == Vector3.Zero) return light;
            // the normal must face back towards the light
            if (Vector3.Dot(bestNormal, bestDir) > 0f) bestNormal = -bestNormal;
            var l = light.Clone();
            var hit = light.Position + bestDir * best;
            l.Position = hit + bestNormal * 0.3f;
            return l;
        }

        private static readonly Vector3[] AxisAndDiagonalDirections = BuildAxisDirections();

        private static Vector3[] BuildAxisDirections()
        {
            var list = new List<Vector3>();
            for (int x = -1; x <= 1; x++)
                for (int y = -1; y <= 1; y++)
                    for (int z = -1; z <= 1; z++)
                        if (x != 0 || y != 0 || z != 0) list.Add(Vector3.Normalize(new Vector3(x, y, z)));
            return list.ToArray();
        }

        private static Vector3[] CosineDirections(int count)
        {
            var dirs = new Vector3[count];
            float golden = MathF.PI * (3f - MathF.Sqrt(5f));
            for (int i = 0; i < count; i++)
            {
                // Fibonacci disk, projected up to the hemisphere => cosine-weighted
                float r = MathF.Sqrt((i + 0.5f) / count);
                float phi = i * golden;
                float x = r * MathF.Cos(phi), y = r * MathF.Sin(phi);
                dirs[i] = new Vector3(x, y, MathF.Sqrt(Math.Max(0f, 1f - x * x - y * y)));
            }
            return dirs;
        }

        private static void BuildBasis(Vector3 n, int seed, out Vector3 tx, out Vector3 ty)
        {
            var helper = Math.Abs(n.Z) < 0.9f ? Vector3.UnitZ : Vector3.UnitX;
            var a = Vector3.Normalize(Vector3.Cross(helper, n));
            var b = Vector3.Cross(n, a);
            // deterministic per-sample rotation
            uint h = (uint)seed * 2654435761u;
            float ang = (h >> 8) / 16777216f * MathF.PI * 2f;
            float c = MathF.Cos(ang), s = MathF.Sin(ang);
            tx = a * c + b * s;
            ty = Vector3.Cross(n, tx);
        }

        private static float SmoothStep(float e0, float e1, float x)
        {
            if (e1 <= e0) return x >= e1 ? 1f : 0f;
            float t = Math.Clamp((x - e0) / (e1 - e0), 0f, 1f);
            return t * t * (3f - 2f * t);
        }

        private static RgbaColor ToColor(Vector3 c, byte a) => new RgbaColor(
            (byte)Math.Clamp((int)MathF.Round(c.X), 0, 255),
            (byte)Math.Clamp((int)MathF.Round(c.Y), 0, 255),
            (byte)Math.Clamp((int)MathF.Round(c.Z), 0, 255),
            a);

        public static byte Luma(RgbaColor c) => (byte)Math.Clamp((int)MathF.Round(0.299f * c.R + 0.587f * c.G + 0.114f * c.B), 0, 255);
    }
}
