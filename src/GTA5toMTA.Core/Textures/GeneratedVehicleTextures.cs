using System;
using System.Collections.Generic;
using GTA5toMTA.Core.Config;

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
    }
}
