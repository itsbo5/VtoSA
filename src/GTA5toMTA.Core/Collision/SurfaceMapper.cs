using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace GTA5toMTA.Core.Collision
{
    /// <summary>
    /// GTA V physics material (YBN BoundMaterial type index) to GTA SA surface ID (surfinfo.dat, 0..178; list on the
    /// MTA wiki "Material IDs"). The type index is a row number of the game's materials.dat, which is not shipped
    /// here: give its path (GtaMaterialsDatPath) to map by material name. Without it every surface is 0 (Default)
    /// and the report lists the type indices that were used. SurfaceOverrides (key = GTA V name or type index,
    /// value = SA ID) win over both.
    /// </summary>
    public sealed class SurfaceMapper
    {
        public const byte SaDefault = 0;

        private readonly List<string> _names;
        private readonly Dictionary<string, int> _overrides;
        private readonly Dictionary<byte, int> _used = new Dictionary<byte, int>();
        private readonly object _lock = new object();

        public bool HasNames => _names != null && _names.Count > 0;

        public SurfaceMapper(IEnumerable<string> materialNames = null, IDictionary<string, int> overrides = null)
        {
            _names = materialNames?.ToList();
            _overrides = overrides != null
                ? new Dictionary<string, int>(overrides, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        }

        public static SurfaceMapper FromConfig(Config.ConversionConfig config, List<string> warnings = null)
        {
            List<string> names = null;
            if (!string.IsNullOrWhiteSpace(config?.GtaMaterialsDatPath))
            {
                try { names = ParseMaterialsDat(File.ReadAllText(config.GtaMaterialsDatPath)); }
                catch (Exception ex) { warnings?.Add($"materials.dat '{config.GtaMaterialsDatPath}' could not be read ({ex.Message}); collision surfaces stay 0 (Default)."); }
            }
            return new SurfaceMapper(names, config?.SurfaceOverrides);
        }

        /// <summary>Material names in row order (same rules as CodeWalker's BoundsMaterialTypes: first line and '#' lines skipped).</summary>
        public static List<string> ParseMaterialsDat(string text)
        {
            var list = new List<string>();
            if (text == null) return list;
            var lines = text.Split('\n');
            for (int i = 1; i < lines.Length; i++)
            {
                var line = lines[i];
                if (line.Length < 20 || line[0] == '#') continue;
                var parts = line.Split(new[] { '\t', ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 10) continue;
                list.Add(parts[0].Trim());
            }
            return list;
        }

        public string NameOf(byte gtaType) => HasNames && gtaType < _names.Count ? _names[gtaType] : null;

        public byte Map(byte gtaType)
        {
            lock (_lock) _used[gtaType] = _used.TryGetValue(gtaType, out int n) ? n + 1 : 1;
            if (gtaType == ColPrim.UnknownType) return SaDefault;
            if (_overrides.TryGetValue(gtaType.ToString(), out int ov)) return Clamp(ov);
            string name = NameOf(gtaType);
            if (name == null) return SaDefault;
            if (_overrides.TryGetValue(name, out ov)) return Clamp(ov);
            return MapName(name);
        }

        private static byte Clamp(int id) => (byte)Math.Clamp(id, 0, 178);

        /// <summary>SA surface for a GTA V material name. Rule table; unknown names give 0 (Default).</summary>
        public static byte MapName(string name)
        {
            string n = (name ?? "").ToUpperInvariant();
            bool Has(string s) => n.Contains(s);
            if (Has("BULLETPROOF") && Has("GLASS")) return 175;              // Unbreakable Glass
            if (Has("GLASS") || Has("PERSPEX")) return 45;                    // Glass
            if (Has("CHAINLINK")) return 55;                                  // Metal Chain fence
            if (Has("GARAGE_DOOR")) return 50;                                // Garage Door
            if (Has("METAL_GRILLE") || Has("METAL_RAILING")) return 54;       // Metal Gate
            if (Has("METAL_HOLLOW") || Has("CORRUGATED") || Has("METAL_DUCT")) return 167; // Thin Metal Sheet
            if (Has("METAL") || Has("CAR_")) return 51;                       // Thick Metal Plate
            if (Has("CARPET")) return 71;                                     // Carpet
            if (Has("WOOD") && (Has("FLOOR") || Has("POLISHED"))) return 72;  // Floorboard
            if (Has("WOOD_HOLLOW") || Has("CHIPBOARD") || Has("LATTICE")) return 44; // Wood (thin)
            if (Has("WOOD") || Has("TREE_BARK")) return 43;                   // Wood (solid)
            if (Has("LINOLEUM") || Has("LAMINATE") || Has("CERAMIC") || Has("TILE")) return 103; // Kitchen Floor
            if (Has("TARMAC") || Has("RUMBLE")) return 1;                     // Tarmac
            if (Has("PAVING") || Has("PAVEMENT")) return 4;                   // Pavement
            if (Has("CONCRETE") || Has("BREEZE") || Has("PLASTER") || Has("BRICK") || Has("MARBLE") || Has("STONE") || Has("COBBLE")) return 89; // Concrete
            if (Has("ROCK")) return 35;                                       // Rock (dry)
            if (Has("GRAVEL")) return 6;                                      // Gravel
            if (Has("SAND")) return 29;                                       // Sand (medium)
            if (Has("MUD") || Has("MARSH")) return 24;                        // Mud (wet)
            if (Has("DIRT") || Has("SOIL") || Has("CLAY")) return 26;         // Dirt
            if (Has("GRASS") || Has("HAY")) return 9;                         // Grass (short lush)
            if (Has("BUSH") || Has("LEAVES") || Has("TWIGS")) return 23;      // Vegetation
            if (Has("WATER")) return 39;                                      // Water (shallow)
            if (Has("RUBBER")) return 67;                                     // Rubber
            if (Has("PLASTIC") || Has("FIBREGLASS")) return 68;               // Plastic
            if (Has("CARDBOARD")) return 61;                                  // Cardboard Box
            return SaDefault;
        }

        /// <summary>One line for the report: which GTA V types were seen and what they became.</summary>
        public string Summary(IDictionary<byte, int> histogram = null)
        {
            Dictionary<byte, int> used;
            if (histogram != null) used = new Dictionary<byte, int>(histogram);
            else lock (_lock) used = new Dictionary<byte, int>(_used);
            if (used.Count == 0) return null;
            var parts = used.OrderByDescending(k => k.Value).Select(k =>
            {
                if (k.Key == ColPrim.UnknownType) return $"no material x{k.Value} -> 0";
                string nm = NameOf(k.Key);
                byte sa = nm != null || _overrides.ContainsKey(k.Key.ToString()) ? MapPeek(k.Key) : SaDefault;
                return $"type {k.Key}{(nm != null ? " " + nm : "")} x{k.Value} -> {sa}";
            });
            string s = "Collision surfaces (GTA V material -> SA surface ID): " + string.Join(", ", parts) + ".";
            if (!HasNames)
                s += " GTA V material names are unknown without materials.dat (GtaMaterialsDatPath), so unmapped types use 0 (Default).";
            return s;
        }

        private byte MapPeek(byte gtaType)
        {
            if (_overrides.TryGetValue(gtaType.ToString(), out int ov)) return Clamp(ov);
            string name = NameOf(gtaType);
            if (name == null) return SaDefault;
            if (_overrides.TryGetValue(name, out ov)) return Clamp(ov);
            return MapName(name);
        }
    }
}
