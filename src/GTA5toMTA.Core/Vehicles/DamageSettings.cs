using System;
using System.Collections.Generic;

namespace GTA5toMTA.Core.Vehicles
{
    /// <summary>
    /// Crash-damage settings of a vehicle profile (key "Damage"). Everything here is native SA damage: _ok/_dam frames,
    /// collision pieces and handling, plus thresholds for the generated MTA scripts. No shaders.
    /// </summary>
    public sealed class DamageSettings
    {
        /// <summary>Part keys accepted in <see cref="Intensity"/>.</summary>
        public static readonly IReadOnlySet<string> PartKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "bonnet", "boot", "door", "bump_front", "bump_rear", "wing", "windscreen"
        };

        /// <summary>Generate a deformed _dam mesh per panel (otherwise _dam is a copy of _ok).</summary>
        public bool GenerateDamagedMeshes { get; set; } = true;

        /// <summary>
        /// When the source has no bone for the bonnet, boot or a bumper, move the matching separate mesh pieces out of
        /// the body into their own SA part (found by position, size and orientation).
        /// </summary>
        public bool SplitPanelsFromBody { get; set; } = true;

        /// <summary>Add a dark panel under a split bonnet so a missing bonnet does not leave a see-through hole.</summary>
        public bool FillEngineBay { get; set; } = true;

        /// <summary>Depth of the engine-bay panel below the bonnet (metres).</summary>
        public float EngineBayDepth { get; set; } = 0.12f;

        /// <summary>Deepest dent at intensity 1 (metres).</summary>
        public float MaxDentDepth { get; set; } = 0.06f;

        /// <summary>Damage strength per part, 0 (copy) .. 1. Keys: bonnet, boot, door, bump_front, bump_rear, wing, windscreen.</summary>
        public Dictionary<string, float> Intensity { get; set; } = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase)
        {
            ["bonnet"] = 0.7f,
            ["boot"] = 0.5f,
            ["door"] = 0.5f,
            ["bump_front"] = 0.8f,
            ["bump_rear"] = 0.8f,
            ["wing"] = 0.6f,
            ["windscreen"] = 0f
        };

        /// <summary>
        /// Part 10: the _dam copy is subdivided until no edge is longer than this (metres) before it is deformed, so
        /// dents bend smoothly instead of folding large triangles. 0 = no subdivision.
        /// </summary>
        public float DamageSubdivideEdge { get; set; } = 0.10f;
        /// <summary>Part 12: edge length outside the dents (only the gentle bend and wave act there). 0 = no split outside.</summary>
        public float DamageSubdivideEdgeOutside { get; set; } = 0.30f;
        /// <summary>Part 12: largest surface error (m) when the undented copy is simplified to fit the _dam allowance.</summary>
        public float DamageSimplifyMaxError { get; set; } = 0.032f;

        /// <summary>Upper limit on the triangles of one subdivided _dam part.</summary>
        public int DamageMaxTriangles { get; set; } = 120000;

        /// <summary>Seed for the dent pattern (same seed = same output).</summary>
        public int Seed { get; set; } = 1;

        /// <summary>collisionDamageMultiplier written into the handling suggestion and server.lua (stock Huntley: 0.35).</summary>
        public float CollisionDamageMultiplier { get; set; } = 0.35f;

        /// <summary>
        /// MTA script: collision impulse (damageImpulseMag of onClientVehicleCollision) above which the hit zone's parts
        /// are knocked off (SA spawns the falling part itself). 0 = leave detaching to SA alone.
        /// </summary>
        public float DetachForce { get; set; } = 900f;

        /// <summary>MTA script: impulse above which the hit zone's parts are set to "damaged" (shows the _dam mesh).</summary>
        public float DamageForce { get; set; } = 250f;

        public float GetIntensity(string saPartName)
        {
            if (Intensity == null || string.IsNullOrEmpty(saPartName)) return 0f;
            string key = PartKey(saPartName);
            return key != null && Intensity.TryGetValue(key, out float v) ? v : 0f;
        }

        /// <summary>"door_lf_ok" -> "door", "bump_front_ok" -> "bump_front", "wing_rf_ok" -> "wing".</summary>
        public static string PartKey(string saPartName)
        {
            string n = saPartName.ToLowerInvariant();
            if (n.EndsWith("_ok")) n = n.Substring(0, n.Length - 3);
            else if (n.EndsWith("_dam")) n = n.Substring(0, n.Length - 4);
            if (n.StartsWith("door_")) return "door";
            if (n.StartsWith("wing_")) return "wing";
            return PartKeys.Contains(n) ? n : null;
        }
    }
}
