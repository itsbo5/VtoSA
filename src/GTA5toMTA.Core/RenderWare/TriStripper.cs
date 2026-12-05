using System;
using System.Collections.Generic;

namespace GTA5toMTA.Core.RenderWare
{
    /// <summary>
    /// Greedy triangle-strip builder shared by the DFF writer and the DFF optimizer. Runs are joined with degenerate
    /// triangles; every strip is checked to decode to exactly the input triangles with the same winding.
    /// </summary>
    internal static class TriStripper
    {
        /// <summary>Builds one strip for the triangles (a, b, c) in <paramref name="tris"/> (3 ints per triangle).</summary>
        public static List<int> Build(IReadOnlyList<int> tris)
        {
            int n = tris.Count / 3;
            var strip = new List<int>(n + 32);
            if (n == 0) return strip;

            // long.GetHashCode() is lo ^ hi = u ^ v, which collides for nearby indices (45 s for 200k triangles);
            // EdgeKeyComparer mixes the bits.
            var edgeToTris = new Dictionary<long, List<int>>(n * 3, EdgeKeyComparer.Instance);
            void AddEdge(int u, int v, int triIdx)
            {
                long key = ((long)u << 32) | (uint)v;
                if (!edgeToTris.TryGetValue(key, out var list))
                    edgeToTris[key] = list = new List<int>(2);
                list.Add(triIdx);
            }

            for (int i = 0; i < n; i++)
            {
                AddEdge(tris[i * 3], tris[i * 3 + 1], i);
                AddEdge(tris[i * 3 + 1], tris[i * 3 + 2], i);
                AddEdge(tris[i * 3 + 2], tris[i * 3], i);
            }

            bool TryTakeDirectedEdgeTri(int u, int v, bool[] used, out int nextVert)
            {
                long key = ((long)u << 32) | (uint)v;
                if (edgeToTris.TryGetValue(key, out var candidates))
                {
                    foreach (int ti in candidates)
                    {
                        if (used[ti]) continue;
                        int a = tris[ti * 3], b = tris[ti * 3 + 1], c = tris[ti * 3 + 2];
                        used[ti] = true;
                        if (a == u && b == v) { nextVert = c; return true; }
                        if (b == u && c == v) { nextVert = a; return true; }
                        if (c == u && a == v) { nextVert = b; return true; }
                        used[ti] = false;
                    }
                }
                nextVert = -1;
                return false;
            }

            var usedTri = new bool[n];
            for (int start = 0; start < n; start++)
            {
                if (usedTri[start]) continue;
                usedTri[start] = true;
                int sa = tris[start * 3], sb = tris[start * 3 + 1], sc = tris[start * 3 + 2];

                if (strip.Count > 0)
                {
                    int last = strip[strip.Count - 1];
                    strip.Add(last); // degenerate bridge from previous run
                    strip.Add(sa);   // degenerate bridge into next run
                    if ((strip.Count & 1) == 1)
                        strip.Add(sa); // the run must start at an even position to keep its winding
                }

                strip.Add(sa);
                strip.Add(sb);
                strip.Add(sc);

                while (true)
                {
                    // The next vertex nv forms the triangle (strip[k], strip[k+1], nv) with k = Count - 2;
                    // at an odd k the winding is reversed: (strip[k+1], strip[k], nv).
                    int k = strip.Count - 2;
                    bool kOdd = (k & 1) == 1;
                    int prevPrev = strip[k];
                    int prev = strip[k + 1];
                    int reqU = kOdd ? prev : prevPrev;
                    int reqV = kOdd ? prevPrev : prev;
                    if (TryTakeDirectedEdgeTri(reqU, reqV, usedTri, out int nv))
                        strip.Add(nv);
                    else
                        break;
                }
            }
            return strip;
        }

        /// <summary>
        /// Better strips (used by dffopt; the converter keeps <see cref="Build"/> so its output does not change): each run
        /// starts at the unused triangle with the fewest unused neighbours, and all three rotations of the start triangle
        /// are tried, keeping the longest run.
        /// </summary>
        public static List<int> BuildLong(IReadOnlyList<int> tris)
        {
            int n = tris.Count / 3;
            var strip = new List<int>(n * 2 + 16);
            if (n == 0) return strip;
            var directed = new Dictionary<long, List<int>>(n * 3, EdgeKeyComparer.Instance);
            var undirected = new Dictionary<long, List<int>>(n * 3, EdgeKeyComparer.Instance);
            long Key(int u, int v) => ((long)u << 32) | (uint)v;
            void Add(Dictionary<long, List<int>> d, long k, int t)
            {
                if (!d.TryGetValue(k, out var l)) d[k] = l = new List<int>(2);
                l.Add(t);
            }
            for (int i = 0; i < n; i++)
                for (int e = 0; e < 3; e++)
                {
                    int u = tris[i * 3 + e], v = tris[i * 3 + (e + 1) % 3];
                    Add(directed, Key(u, v), i);
                    Add(undirected, Key(Math.Min(u, v), Math.Max(u, v)), i);
                }
            var neighbours = new List<int>[n];
            var degree = new int[n];
            for (int i = 0; i < n; i++)
            {
                var set = new List<int>(3);
                for (int e = 0; e < 3; e++)
                {
                    int u = tris[i * 3 + e], v = tris[i * 3 + (e + 1) % 3];
                    foreach (int t in undirected[Key(Math.Min(u, v), Math.Max(u, v))]) if (t != i && !set.Contains(t)) set.Add(t);
                }
                neighbours[i] = set;
                degree[i] = set.Count;
            }
            var used = new bool[n];
            var buckets = new List<Stack<int>>();
            void Push(int t) { while (buckets.Count <= degree[t]) buckets.Add(new Stack<int>()); buckets[degree[t]].Push(t); }
            for (int i = n - 1; i >= 0; i--) Push(i);
            void MarkUsed(int t)
            {
                used[t] = true;
                foreach (int nb in neighbours[t]) if (!used[nb]) { degree[nb]--; Push(nb); }
            }
            int NextStart()
            {
                for (int d = 0; d < buckets.Count; d++)
                    while (buckets[d].Count > 0)
                    {
                        int t = buckets[d].Pop();
                        if (!used[t] && degree[t] == d) return t;
                    }
                return -1;
            }
            bool TryNext(int u, int v, List<int> run, HashSet<int> tentative, out int tri, out int nv)
            {
                tri = -1; nv = -1;
                if (!directed.TryGetValue(Key(u, v), out var cands)) return false;
                int bestDeg = int.MaxValue;
                foreach (int t in cands)
                {
                    if (used[t] || tentative.Contains(t)) continue;
                    int a = tris[t * 3], b = tris[t * 3 + 1], c = tris[t * 3 + 2];
                    int w = a == u && b == v ? c : b == u && c == v ? a : c == u && a == v ? b : -1;
                    if (w < 0) continue;
                    if (degree[t] < bestDeg) { bestDeg = degree[t]; tri = t; nv = w; }
                }
                return tri >= 0;
            }
            // Simulates a run from triangle `start` rotated by `rot`; positions are relative to an even start.
            List<int> Walk(int start, int rot, out List<int> trisInRun)
            {
                var run = new List<int> { tris[start * 3 + rot], tris[start * 3 + (rot + 1) % 3], tris[start * 3 + (rot + 2) % 3] };
                trisInRun = new List<int> { start };
                var tentative = new HashSet<int> { start };
                while (true)
                {
                    int k = run.Count - 2;
                    bool odd = (k & 1) == 1;
                    int u = odd ? run[k + 1] : run[k], v = odd ? run[k] : run[k + 1];
                    if (!TryNext(u, v, run, tentative, out int t, out int nv)) break;
                    run.Add(nv);
                    tentative.Add(t);
                    trisInRun.Add(t);
                }
                return run;
            }
            while (true)
            {
                int start = NextStart();
                if (start < 0) break;
                List<int> best = null, bestTris = null;
                for (int rot = 0; rot < 3; rot++)
                {
                    var r = Walk(start, rot, out var rt);
                    if (best == null || r.Count > best.Count) { best = r; bestTris = rt; }
                }
                foreach (int t in bestTris) MarkUsed(t);
                if (strip.Count > 0)
                {
                    strip.Add(strip[strip.Count - 1]);
                    strip.Add(best[0]);
                    if ((strip.Count & 1) == 1) strip.Add(best[0]);
                }
                strip.AddRange(best);
            }
            return strip;
        }

        /// <summary>True when the strip decodes (skipping degenerates) to exactly the given triangles, winding included.</summary>
        public static bool Verify(List<int> strip, IReadOnlyList<int> tris)
        {
            int n = tris.Count / 3;
            if (strip.Count < 3) return n == 0;
            var counts = new Dictionary<(int, int, int), int>(n);
            for (int i = 0; i < n; i++)
            {
                var key = Canonical(tris[i * 3], tris[i * 3 + 1], tris[i * 3 + 2]);
                counts[key] = counts.TryGetValue(key, out int cnt) ? cnt + 1 : 1;
            }

            int decoded = 0;
            for (int k = 0; k <= strip.Count - 3; k++)
            {
                int a = strip[k], b = strip[k + 1], c = strip[k + 2];
                if (a == b || b == c || a == c) continue;
                var tri = (k & 1) == 1 ? Canonical(b, a, c) : Canonical(a, b, c);
                if (!counts.TryGetValue(tri, out int rem) || rem <= 0)
                    return false;
                counts[tri] = rem - 1;
                decoded++;
            }
            return decoded == n;
        }

        private static (int, int, int) Canonical(int a, int b, int c)
        {
            if (b < a && b < c) return (b, c, a);
            if (c < a && c < b) return (c, a, b);
            return (a, b, c);
        }

        private sealed class EdgeKeyComparer : IEqualityComparer<long>
        {
            public static readonly EdgeKeyComparer Instance = new EdgeKeyComparer();
            public bool Equals(long x, long y) => x == y;
            public int GetHashCode(long k)
            {
                ulong z = (ulong)k + 0x9E3779B97F4A7C15UL;
                z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
                z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
                return (int)(z ^ (z >> 31));
            }
        }
    }
}
