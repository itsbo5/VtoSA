using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace GTA5toMTA.Core.DffOpt
{
    /// <summary>Closest-point queries against a triangle set (BVH with box-distance pruning).</summary>
    internal sealed class ClosestPointBvh
    {
        private struct Node { public Vector3 Min, Max; public int Left, Right, Start, Count; }

        private readonly Vector3[] _a, _b, _c;
        private readonly int[] _order;
        private readonly List<Node> _nodes = new List<Node>();

        public ClosestPointBvh(IReadOnlyList<(Vector3 A, Vector3 B, Vector3 C)> tris)
        {
            int n = tris.Count;
            _a = new Vector3[n]; _b = new Vector3[n]; _c = new Vector3[n];
            _order = new int[n];
            var cent = new Vector3[n];
            for (int i = 0; i < n; i++)
            {
                _a[i] = tris[i].A; _b[i] = tris[i].B; _c[i] = tris[i].C;
                cent[i] = (tris[i].A + tris[i].B + tris[i].C) / 3f;
                _order[i] = i;
            }
            if (n > 0) Build(0, n, cent);
        }

        public bool IsEmpty => _a.Length == 0;

        private int Build(int start, int count, Vector3[] cent)
        {
            var min = new Vector3(float.MaxValue); var max = new Vector3(float.MinValue);
            var cmin = new Vector3(float.MaxValue); var cmax = new Vector3(float.MinValue);
            for (int i = start; i < start + count; i++)
            {
                int t = _order[i];
                min = Vector3.Min(min, Vector3.Min(_a[t], Vector3.Min(_b[t], _c[t])));
                max = Vector3.Max(max, Vector3.Max(_a[t], Vector3.Max(_b[t], _c[t])));
                cmin = Vector3.Min(cmin, cent[t]); cmax = Vector3.Max(cmax, cent[t]);
            }
            int idx = _nodes.Count;
            _nodes.Add(new Node { Min = min, Max = max, Left = -1, Right = -1, Start = start, Count = count });
            if (count <= 8) return idx;
            var ext = cmax - cmin;
            int axis = ext.X >= ext.Y && ext.X >= ext.Z ? 0 : ext.Y >= ext.Z ? 1 : 2;
            float Key(int t) => axis == 0 ? cent[t].X : axis == 1 ? cent[t].Y : cent[t].Z;
            Array.Sort(_order, start, count, Comparer<int>.Create((x, y) => Key(x).CompareTo(Key(y))));
            int half = count / 2;
            int l = Build(start, half, cent);
            int r = Build(start + half, count - half, cent);
            var node = _nodes[idx];
            node.Left = l; node.Right = r; node.Count = 0;
            _nodes[idx] = node;
            return idx;
        }

        /// <summary>Distance from p to the nearest triangle (float.MaxValue when empty).</summary>
        // AggressiveOptimization (here and on OneSided) compiles these once, fully optimized, without tiered PGO. On
        // .NET 8.0.34 the PGO-recompiled OneSided returned wrong distances (8.75 m instead of 0.16 m for the same
        // triangles) once enough files had run in parallel; with this attribute the result no longer depends on that.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public float Distance(Vector3 p)
        {
            if (IsEmpty) return float.MaxValue;
            float best2 = float.MaxValue;
            var stack = new Stack<int>();
            stack.Push(0);
            while (stack.Count > 0)
            {
                var node = _nodes[stack.Pop()];
                if (BoxDist2(p, node.Min, node.Max) >= best2) continue;
                if (node.Count > 0)
                {
                    for (int i = node.Start; i < node.Start + node.Count; i++)
                    {
                        int t = _order[i];
                        float d2 = (ClosestOnTriangle(p, _a[t], _b[t], _c[t]) - p).LengthSquared();
                        if (d2 < best2) best2 = d2;
                    }
                }
                else
                {
                    float dl = BoxDist2(p, _nodes[node.Left].Min, _nodes[node.Left].Max);
                    float dr = BoxDist2(p, _nodes[node.Right].Min, _nodes[node.Right].Max);
                    if (dl < dr) { stack.Push(node.Right); stack.Push(node.Left); }
                    else { stack.Push(node.Left); stack.Push(node.Right); }
                }
            }
            return (float)Math.Sqrt(best2);
        }

        private static float BoxDist2(Vector3 p, Vector3 min, Vector3 max)
        {
            var d = Vector3.Max(Vector3.Zero, Vector3.Max(min - p, p - max));
            return d.LengthSquared();
        }

        /// <summary>Closest point on a triangle (Ericson, Real-Time Collision Detection 5.1.5).</summary>
        internal static Vector3 ClosestOnTriangle(Vector3 p, Vector3 a, Vector3 b, Vector3 c)
        {
            var ab = b - a; var ac = c - a; var ap = p - a;
            float d1 = Vector3.Dot(ab, ap), d2 = Vector3.Dot(ac, ap);
            if (d1 <= 0 && d2 <= 0) return a;
            var bp = p - b;
            float d3 = Vector3.Dot(ab, bp), d4 = Vector3.Dot(ac, bp);
            if (d3 >= 0 && d4 <= d3) return b;
            float vc = d1 * d4 - d3 * d2;
            if (vc <= 0 && d1 >= 0 && d3 <= 0) return a + ab * (d1 / (d1 - d3));
            var cp = p - c;
            float d5 = Vector3.Dot(ab, cp), d6 = Vector3.Dot(ac, cp);
            if (d6 >= 0 && d5 <= d6) return c;
            float vb = d5 * d2 - d1 * d6;
            if (vb <= 0 && d2 >= 0 && d6 <= 0) return a + ac * (d2 / (d2 - d6));
            float va = d3 * d6 - d5 * d4;
            if (va <= 0 && (d4 - d3) >= 0 && (d5 - d6) >= 0) return b + (c - b) * ((d4 - d3) / ((d4 - d3) + (d5 - d6)));
            float denom = 1f / (va + vb + vc);
            return a + ab * (vb * denom) + ac * (vc * denom);
        }
    }

    internal static class SurfaceDistance
    {
        public static List<(Vector3, Vector3, Vector3)> Triangles(Vector3[] pos, IEnumerable<OptTriangle> tris)
        {
            var l = new List<(Vector3, Vector3, Vector3)>();
            foreach (var t in tris) l.Add((pos[t.A], pos[t.B], pos[t.C]));
            return l;
        }

        /// <summary>
        /// Largest distance from points on <paramref name="from"/> (its vertices, triangle centres and area-weighted
        /// samples) to the surface <paramref name="to"/>: a one-sided Hausdorff estimate. Deterministic.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public static float OneSided(List<(Vector3 A, Vector3 B, Vector3 C)> from, ClosestPointBvh to, int maxSamples = 20000)
        {
            if (from.Count == 0) return 0f;
            if (to.IsEmpty) return float.MaxValue;
            double totalArea = 0;
            foreach (var t in from) totalArea += Vector3.Cross(t.B - t.A, t.C - t.A).Length() * 0.5;
            float worst = 0;
            var rng = new Random(12345);
            int budget = Math.Max(0, maxSamples - from.Count * 2);
            foreach (var t in from)
            {
                worst = Math.Max(worst, to.Distance(t.A));
                worst = Math.Max(worst, to.Distance((t.A + t.B + t.C) / 3f));
                if (totalArea <= 0 || budget == 0) continue;
                double area = Vector3.Cross(t.B - t.A, t.C - t.A).Length() * 0.5;
                int k = (int)Math.Floor(area / totalArea * budget + rng.NextDouble());
                for (int s = 0; s < k; s++)
                {
                    float u = (float)rng.NextDouble(), v = (float)rng.NextDouble();
                    if (u + v > 1) { u = 1 - u; v = 1 - v; }
                    worst = Math.Max(worst, to.Distance(t.A + (t.B - t.A) * u + (t.C - t.A) * v));
                }
            }
            return worst;
        }

        public static float Diagonal(Vector3[] pos)
        {
            if (pos == null || pos.Length == 0) return 0;
            var min = pos[0]; var max = pos[0];
            foreach (var p in pos) { min = Vector3.Min(min, p); max = Vector3.Max(max, p); }
            return (max - min).Length();
        }
    }
}
