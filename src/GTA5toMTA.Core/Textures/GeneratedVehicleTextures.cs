using System;
using System.Collections.Generic;
using GTA5toMTA.Core.Config;
using GTA5toMTA.Core.Vehicles;

namespace GTA5toMTA.Core.Textures
{
    /// <summary>
    /// Part 12: textures GTA V never ships in a dictionary.
    /// - script_rt_* are render targets the game's scripts draw into at runtime (dials, screens). SA has nothing that
    ///   fills them, so they are replaced by a clean static gauge face and the replacement is logged.
    /// - vehicle_generic_doorshut lives in vehshare.ytd (GTA V shared dictionary); when no shared dictionary supplies
    ///   it, the stand-in is the dark door-shut/seal colour rather than the neutral grey.
    /// </summary>
    public static class GeneratedVehicleTextures
    {
        public static bool IsRuntimeRenderTarget(string textureName) =>
            (textureName ?? "").Trim().StartsWith("script_rt_", StringComparison.OrdinalIgnoreCase);

        public static bool IsDoorShut(string textureName) =>
            (textureName ?? "").Trim().StartsWith("vehicle_generic_doorshut", StringComparison.OrdinalIgnoreCase);

        /// <summary>A 256x256 gauge face: near-black dial, light tick ring (major ticks every 30 degrees over a 270 degree
        /// sweep), a needle at rest and a hub. Opaque.</summary>
        public static byte[] GaugeRgba(int size = 256)
        {
            var px = new byte[size * size * 4];
            float c = (size - 1) * 0.5f, rOuter = size * 0.47f;
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    float dx = x - c, dy = c - y, r = MathF.Sqrt(dx * dx + dy * dy);
                    float ang = MathF.Atan2(dx, dy) * 180f / MathF.PI;   // 0 = up, clockwise positive
                    byte v = 14;                                         // dial face
                    if (r > rOuter) v = 30;                              // bezel
                    else
                    {
                        bool inSweep = MathF.Abs(ang) <= 135f;
                        float tickSpace = ((ang + 135f) % 30f + 30f) % 30f;
                        bool major = inSweep && r > rOuter * 0.78f && r < rOuter * 0.95f && (tickSpace < 1.6f || tickSpace > 28.4f);
                        float minorSpace = ((ang + 135f) % 6f + 6f) % 6f;
                        bool minor = inSweep && r > rOuter * 0.86f && r < rOuter * 0.95f && (minorSpace < 0.9f || minorSpace > 5.1f);
                        bool ring = inSweep && r > rOuter * 0.95f && r < rOuter * 0.98f;
                        if (major || ring) v = 225; else if (minor) v = 160;
                        // needle at rest (-135 degrees), from the hub outwards
                        float na = -135f * MathF.PI / 180f;
                        float nx = MathF.Sin(na), ny = MathF.Cos(na);
                        float along = dx * nx + dy * ny, across = MathF.Abs(dx * ny - dy * nx);
                        if (along > 0 && along < rOuter * 0.8f && across < 2.2f) { px[(y * size + x) * 4] = 230; px[(y * size + x) * 4 + 1] = 70; px[(y * size + x) * 4 + 2] = 30; px[(y * size + x) * 4 + 3] = 255; continue; }
                        if (r < size * 0.04f) v = 60;                    // hub
                    }
                    int i = (y * size + x) * 4;
                    px[i] = v; px[i + 1] = v; px[i + 2] = v; px[i + 3] = 255;
                }
            return px;
        }

        public static ConvertedTexture Gauge(string textureName, TextureNameMapper nameMapper, ConversionConfig config, List<string> warnings)
        {
            const int size = 256;
            return TextureProcessor.EncodeFromRgba(GaugeRgba(size), size, size, textureName, nameMapper, config, warnings);
        }

        /// <summary>Door shut / seal stand-in: dark grey, opaque.</summary>
        public static ConvertedTexture DoorShut(string textureName, TextureNameMapper nameMapper, ConversionConfig config, List<string> warnings) =>
            MissingTextures.Solid(textureName, 38, 38, 40, 255, nameMapper, config, warnings);

        /// <summary>
        /// Generates a realistic procedural RGBA stand-in matching a missing GTA V / AC material texture role
        /// (tire tread, brushed alloy, carbon weave, honeycomb mesh, license plate, glass) instead of flat grey.
        /// </summary>
        public static ConvertedTexture SmartStandIn(
            string textureName,
            string role,
            TextureNameMapper nameMapper,
            ConversionConfig config,
            List<string> warnings,
            RgbaSetting glassTint = null)
        {
            string s = (textureName ?? string.Empty).ToLowerInvariant();
            if (glassTint != null || s.Contains("glass") || s.Contains("window") || s.Contains("windscreen"))
            {
                byte r = glassTint?.R ?? 62, g = glassTint?.G ?? 72, b = glassTint?.B ?? 82;
                return MissingTextures.Solid(textureName, r, g, b, 255, nameMapper, config, warnings);
            }
            if (s.Contains("carbon") || s.Contains("kevlar"))
                return TextureProcessor.EncodeFromRgba(CarbonWeaveRgba(64), 64, 64, textureName, nameMapper, config, warnings);
            if (s.Contains("tyre") || s.Contains("tire") || s.Contains("rubber") || string.Equals(role, "Tire", StringComparison.OrdinalIgnoreCase))
                return TextureProcessor.EncodeFromRgba(TireTreadRgba(128), 128, 128, textureName, nameMapper, config, warnings);
            if (s.Contains("grill") || s.Contains("mesh") || s.Contains("vent"))
                return TextureProcessor.EncodeFromRgba(GrilleMeshRgba(64), 64, 64, textureName, nameMapper, config, warnings);
            if (s.Contains("alloy") || s.Contains("silver") || s.Contains("rim") || s.Contains("wheel") || string.Equals(role, "Chrome", StringComparison.OrdinalIgnoreCase))
                return TextureProcessor.EncodeFromRgba(BrushedMetalRgba(64, s.Contains("chrome") ? (byte)215 : (byte)190), 64, 64, textureName, nameMapper, config, warnings);
            if (s.Contains("plate") || string.Equals(role, "Plate", StringComparison.OrdinalIgnoreCase))
                return TextureProcessor.EncodeFromRgba(PlateRgba(128, 64), 128, 64, textureName, nameMapper, config, warnings);

            TextureProcessor.GetVehicleFallbackRgba(textureName, out byte fr, out byte fg, out byte fb, out byte fa);
            return MissingTextures.Solid(textureName, fr, fg, fb, fa, nameMapper, config, warnings);
        }

        public static byte[] TireTreadRgba(int size = 128)
        {
            var px = new byte[size * size * 4];
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    int gx = (x * 8) / size;
                    int gy = ((y + ((gx & 1) * 4)) * 12) / size;
                    bool groove = ((x * 8) % size) < (size / 6) || (gy % 2 == 0 && (y % (size / 12)) < 2);
                    int v = groove ? 18 : 30 + ((x ^ y) & 3);
                    int i = (y * size + x) * 4;
                    px[i] = (byte)v; px[i + 1] = (byte)v; px[i + 2] = (byte)(v + 2); px[i + 3] = 255;
                }
            }
            return px;
        }

        public static byte[] CarbonWeaveRgba(int size = 64)
        {
            var px = new byte[size * size * 4];
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    int cell = ((x / 4) + (y / 4)) & 1;
                    int sub = cell == 0 ? (x & 3) : (y & 3);
                    byte v = sub < 2 ? (byte)42 : (byte)22;
                    int i = (y * size + x) * 4;
                    px[i] = v; px[i + 1] = v; px[i + 2] = (byte)(v + 3); px[i + 3] = 255;
                }
            }
            return px;
        }

        public static byte[] GrilleMeshRgba(int size = 64)
        {
            var px = new byte[size * size * 4];
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    int dx = (x % 8) - 4;
                    int dy = ((y + ((x / 8) & 1) * 4) % 8) - 4;
                    bool hole = (dx * dx + dy * dy) < 7;
                    byte v = hole ? (byte)14 : (byte)48;
                    int i = (y * size + x) * 4;
                    px[i] = v; px[i + 1] = v; px[i + 2] = (byte)(v + 2); px[i + 3] = 255;
                }
            }
            return px;
        }

        public static byte[] BrushedMetalRgba(int size = 64, byte baseTone = 190)
        {
            var px = new byte[size * size * 4];
            for (int y = 0; y < size; y++)
            {
                int streak = ((y * 37) & 15) - 7;
                for (int x = 0; x < size; x++)
                {
                    int v = Math.Clamp(baseTone + streak + ((x * 13) & 3) - 1, 0, 255);
                    int i = (y * size + x) * 4;
                    px[i] = (byte)v; px[i + 1] = (byte)v; px[i + 2] = (byte)Math.Min(255, v + 4); px[i + 3] = 255;
                }
            }
            return px;
        }

        public static byte[] PlateRgba(int w = 128, int h = 64)
        {
            var px = new byte[w * h * 4];
            for (int y = 0; y < h; y++)
            {
                bool header = y < h / 4;
                bool border = xEdge(y, h, 3);
                for (int x = 0; x < w; x++)
                {
                    int i = (y * w + x) * 4;
                    if (border || xEdge(x, w, 3))
                    {
                        px[i] = 45; px[i + 1] = 52; px[i + 2] = 64; px[i + 3] = 255;
                    }
                    else if (header)
                    {
                        px[i] = 38; px[i + 1] = 88; px[i + 2] = 175; px[i + 3] = 255;
                    }
                    else
                    {
                        px[i] = 236; px[i + 1] = 236; px[i + 2] = 232; px[i + 3] = 255;
                    }
                }
            }
            return px;
            static bool xEdge(int p, int lim, int t) => p < t || p >= lim - t;
        }
    }
}
