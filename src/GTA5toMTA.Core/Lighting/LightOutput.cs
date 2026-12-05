using System;
using System.Numerics;
using GTA5toMTA.Core.Mesh;
using GTA5toMTA.Core.RenderWare;

namespace GTA5toMTA.Core.Lighting
{
    public static class LightOutput
    {
        /// <summary>SA 2DFX light flags1: 1 = check obstacles, 32 = on at day, 64 = on at night.</summary>
        public static byte Flags1For(SceneLight l) =>
            (byte)(0x01 | (l.OnAtDay ? 0x20 : 0) | (l.OnAtNight || !l.OnAtDay ? 0x40 : 0));

        public static RgbaColor ToRgba(Vector3 c) => new RgbaColor(
            (byte)Math.Clamp((int)MathF.Round(c.X * 255f), 0, 255),
            (byte)Math.Clamp((int)MathF.Round(c.Y * 255f), 0, 255),
            (byte)Math.Clamp((int)MathF.Round(c.Z * 255f), 0, 255),
            255);

        /// <summary>
        /// SA 2DFX light entry (corona + SA point light) for a scene light. Corona size from GTA V CoronaSize
        /// when set, else from range; GTA V spot direction has no SA 2DFX equivalent and is dropped.
        /// </summary>
        public static DffLight2dfx To2dfx(SceneLight l)
        {
            float corona = l.CoronaSize > 0.01f ? l.CoronaSize : Math.Clamp(l.Range * 0.06f, 0.25f, 1.2f);
            return new DffLight2dfx
            {
                Position = l.Position,
                Color = ToRgba(l.Color),
                CoronaFarClip = Math.Clamp(l.Range * 12f, 60f, 300f),
                PointLightRange = Math.Clamp(l.Range, 1f, 40f),
                CoronaSize = Math.Clamp(corona, 0.1f, 4f),
                ShadowSize = Math.Clamp(l.Range * 0.35f, 0.5f, 6f),
                Flags1 = Flags1For(l)
            };
        }
    }
}
