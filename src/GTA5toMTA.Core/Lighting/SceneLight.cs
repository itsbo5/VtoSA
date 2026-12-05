using System;
using System.Numerics;
using CodeWalker.GameFiles;

namespace GTA5toMTA.Core.Lighting
{
    public enum SceneLightType
    {
        Point,
        Spot,
        Capsule
    }

    /// <summary>
    /// A light used for baking night vertex colours and for the 2DFX / lights.json / MTA outputs.
    /// Positions are in the coordinate space of the mesh being processed (chunk-local for merged YMAP chunks).
    /// </summary>
    public sealed class SceneLight
    {
        /// <summary>Short label for reports (archetype name or hash).</summary>
        public string Name { get; set; } = "light";
        /// <summary>Where the light came from: "drawable", "preset", "heuristic".</summary>
        public string Origin { get; set; } = "drawable";
        public SceneLightType Type { get; set; } = SceneLightType.Point;
        public Vector3 Position { get; set; }
        /// <summary>Unit aim direction for spot lights; ignored for point lights.</summary>
        public Vector3 Direction { get; set; } = -Vector3.UnitZ;
        /// <summary>Linear colour, 0..1 per channel.</summary>
        public Vector3 Color { get; set; } = Vector3.One;
        /// <summary>GTA V intensity (roughly 0.5..30 in game files).</summary>
        public float Intensity { get; set; } = 1f;
        /// <summary>Range in metres (GTA V "Falloff").</summary>
        public float Range { get; set; } = 6f;
        public float FalloffExponent { get; set; } = 8f;
        public float ConeInnerDeg { get; set; } = 30f;
        public float ConeOuterDeg { get; set; } = 45f;
        public float CoronaSize { get; set; }
        public float CoronaIntensity { get; set; } = 1f;
        public bool OnAtNight { get; set; } = true;
        public bool OnAtDay { get; set; }
        /// <summary>
        /// The light has no source geometry (a base-game prop that is not in the input). The baker moves it
        /// slightly off the nearest surface so it does not sit inside a wall.
        /// </summary>
        public bool SnapOffSurface { get; set; }

        public SceneLight Clone() => (SceneLight)MemberwiseClone();

        /// <summary>Transforms position/direction/range by an entity placement (scale, rotation, translation).</summary>
        public SceneLight Transformed(Matrix4x4 world, Quaternion rotation, float uniformScale)
        {
            var l = Clone();
            l.Position = Vector3.Transform(Position, world);
            var d = Vector3.Transform(Direction, rotation);
            l.Direction = d.LengthSquared() > 1e-8f ? Vector3.Normalize(d) : -Vector3.UnitZ;
            float s = Math.Abs(uniformScale);
            if (s > 1e-4f)
            {
                l.Range = Range * s;
                l.CoronaSize = CoronaSize * s;
            }
            return l;
        }

        /// <summary>
        /// GTA V light TimeFlags: bit h (0..23) = on during hour h. 0 is treated as always on.
        /// Night = any of 20:00-05:59, day = any of 09:00-16:59.
        /// </summary>
        public static (bool Day, bool Night) DecodeTimeFlags(uint timeFlags)
        {
            uint hours = timeFlags & 0xFFFFFFu;
            if (hours == 0) return (true, true);
            bool night = false, day = false;
            for (int h = 0; h < 24; h++)
            {
                if ((hours & (1u << h)) == 0) continue;
                if (h >= 20 || h <= 5) night = true;
                if (h >= 9 && h <= 16) day = true;
            }
            return (day, night);
        }

        public static SceneLight FromGtaV(LightAttributes a, string name)
        {
            var (day, night) = DecodeTimeFlags(a.TimeFlags);
            var dir = new Vector3(a.Direction.X, a.Direction.Y, a.Direction.Z);
            float inner = a.ConeInnerAngle, outer = a.ConeOuterAngle;
            if (!(outer > 0.5f) || float.IsNaN(outer)) outer = 45f;
            if (!(inner >= 0f) || inner > outer || float.IsNaN(inner)) inner = outer * 0.7f;
            return new SceneLight
            {
                Name = name,
                Origin = "drawable",
                Type = a.Type == LightType.Spot ? SceneLightType.Spot : a.Type == LightType.Capsule ? SceneLightType.Capsule : SceneLightType.Point,
                Position = new Vector3(a.Position.X, a.Position.Y, a.Position.Z),
                Direction = dir.LengthSquared() > 1e-8f ? Vector3.Normalize(dir) : -Vector3.UnitZ,
                Color = new Vector3(a.ColorR / 255f, a.ColorG / 255f, a.ColorB / 255f),
                Intensity = float.IsNaN(a.Intensity) ? 1f : Math.Max(0f, a.Intensity),
                Range = float.IsNaN(a.Falloff) || a.Falloff <= 0.05f ? 4f : a.Falloff,
                FalloffExponent = float.IsNaN(a.FalloffExponent) || a.FalloffExponent <= 0f ? 8f : a.FalloffExponent,
                ConeInnerDeg = inner,
                ConeOuterDeg = outer,
                CoronaSize = float.IsNaN(a.CoronaSize) ? 0f : Math.Max(0f, a.CoronaSize),
                CoronaIntensity = float.IsNaN(a.CoronaIntensity) ? 1f : Math.Max(0f, a.CoronaIntensity),
                OnAtDay = day,
                OnAtNight = night
            };
        }
    }
}
