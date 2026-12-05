using System;
using System.Collections.Generic;
using GTA5toMTA.Core.Reporting;

namespace GTA5toMTA.Core.Mesh
{
    /// <summary>Average prelit/night colours of a model and a warning when they are strongly red (or another single hue).</summary>
    public static class ColorAudit
    {
        /// <summary>A channel this many times the other two (and above 40) counts as dominant.</summary>
        public const double DominanceRatio = 1.8;

        public static void Run(string objectName, IEnumerable<MeshData> parts, AssetReport report)
        {
            double dr = 0, dg = 0, db = 0, nr = 0, ng = 0, nb = 0;
            long dn = 0, nn = 0;
            foreach (var m in parts)
            {
                if (m == null) continue;
                foreach (var v in m.Vertices)
                {
                    if (m.HasVertexColors) { dr += v.Color.R; dg += v.Color.G; db += v.Color.B; dn++; }
                    if (m.HasNightVertexColors) { nr += v.NightColor.R; ng += v.NightColor.G; nb += v.NightColor.B; nn++; }
                }
            }
            if (dn > 0) report.AveragePrelit = new[] { (int)Math.Round(dr / dn), (int)Math.Round(dg / dn), (int)Math.Round(db / dn) };
            if (nn > 0) report.AverageNightColor = new[] { (int)Math.Round(nr / nn), (int)Math.Round(ng / nn), (int)Math.Round(nb / nn) };
            Check(objectName, "prelit (day)", report.AveragePrelit, report.Warnings);
            Check(objectName, "night colour", report.AverageNightColor, report.Warnings);
        }

        internal static string Dominant(int[] c)
        {
            if (c == null) return null;
            string[] names = { "red", "green", "blue" };
            for (int k = 0; k < 3; k++)
            {
                int a = c[(k + 1) % 3], b = c[(k + 2) % 3];
                if (c[k] > 40 && c[k] >= DominanceRatio * Math.Max(Math.Max(a, b), 1)) return names[k];
            }
            return null;
        }

        private static void Check(string obj, string what, int[] c, List<string> warnings)
        {
            string d = Dominant(c);
            // a blue night is the normal SA look; red or green prelit is not
            if (d == null || (d == "blue" && what.StartsWith("night"))) return;
            warnings.Add($"Object '{obj}': average {what} {c[0]},{c[1]},{c[2]} is strongly {d}. GTA V vertex colours are shader masks, not colours; " +
                         "check the source mesh (its Colour0 channel) or disable prelit for this object.");
        }
    }
}
