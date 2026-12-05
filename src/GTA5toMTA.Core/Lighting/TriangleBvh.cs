using System;
using System.Collections.Generic;
using System.Numerics;

namespace GTA5toMTA.Core.Lighting
{
    /// <summary>
    /// Bounding volume hierarchy over triangles for occlusion rays (median split, leaf size 4).
    /// Read-only after construction, so queries are thread-safe.
    /// </summary>
    public sealed class TriangleBvh
    {
        private struct Node
        {
            public Vector3 Min;
            public Vector3 Max;
            public int Start;   // leaf: first index into _order; inner: left child index
            public int Count;   // leaf: triangle count; inner: 0 (right child = Start + 1 ... stored in Right)
            public int Right;
        }

        private readonly Vector3[] _v0;
        private readonly Vector3[] _e1;
        private readonly Vector3[] _e2;
        private readonly int[] _order;
        private readonly List<Node> _nodes = new List<Node>();

        public int TriangleCount => _v0.Length;

        public TriangleBvh(IReadOnlyList<(Vector3 A, Vector3 B, Vector3 C)> triangles)
        {
            int n = triangles.Count;
            _v0 = new Vector3[n];
            _e1 = new Vector3[n];
            _e2 = new Vector3[n];
            _order = new int[n];
            var centroids = new Vector3[n];
            var tmin = new Vector3[n];
            var tmax = new Vector3[n];
            for (int i = 0; i < n; i++)
            {
                var (a, b, c) = triangles[i];
                _v0[i] = a;
                _e1[i] = b - a;
                _e2[i] = c - a;
                _order[i] = i;
                centroids[i] = (a + b + c) / 3f;
                tmin[i] = Vector3.Min(a, Vector3.Min(b, c));
                tmax[i] = Vector3.Max(a, Vector3.Max(b, c));
            }
            if (n > 0) Build(0, n, centroids, tmin, tmax);
        }

        private int Build(int start, int count, Vector3[] centroids, Vector3[] tmin, Vector3[] tmax)
        {
            var bmin = new Vector3(float.MaxValue);
            var bmax = new Vector3(float.MinValue);
            var cmin = new Vector3(float.MaxValue);
            var cmax = new Vector3(float.MinValue);
            for (int i = start; i < start + count; i++)
            {
                int t = _order[i];
                bmin = Vector3.Min(bmin, tmin[t]);
                bmax = Vector3.Max(bmax, tmax[t]);
                cmin = Vector3.Min(cmin, centroids[t]);
                cmax = Vector3.Max(cmax, centroids[t]);
            }

            int nodeIdx = _nodes.Count;
            _nodes.Add(new Node { Min = bmin, Max = bmax, Start = start, Count = count });
            var ext = cmax - cmin;
            if (count <= 4 || Math.Max(ext.X, Math.Max(ext.Y, ext.Z)) < 1e-6f)
                return nodeIdx;

            int axis = ext.X >= ext.Y && ext.X >= ext.Z ? 0 : (ext.Y >= ext.Z ? 1 : 2);
            int mid = start + count / 2;
            // nth_element by centroid on the split axis
            Array.Sort(_order, start, count, Comparer<int>.Create((x, y) =>
                Axis(centroids[x], axis).CompareTo(Axis(centroids[y], axis))));

            int left = Build(start, mid - start, centroids, tmin, tmax);
            int right = Build(mid, start + count - mid, centroids, tmin, tmax);
            var node = _nodes[nodeIdx];
            node.Count = 0;
            node.Start = left;
            node.Right = right;
            _nodes[nodeIdx] = node;
            return nodeIdx;
        }

        private static float Axis(Vector3 v, int axis) => axis == 0 ? v.X : axis == 1 ? v.Y : v.Z;

        /// <summary>True if the ray hits any triangle with tMin &lt; t &lt; tMax. Direction must be normalized.</summary>
        public bool Occluded(Vector3 origin, Vector3 dir, float tMax, float tMin = 1e-3f)
        {
            if (_nodes.Count == 0) return false;
            var inv = new Vector3(
                Math.Abs(dir.X) > 1e-12f ? 1f / dir.X : 1e12f,
                Math.Abs(dir.Y) > 1e-12f ? 1f / dir.Y : 1e12f,
                Math.Abs(dir.Z) > 1e-12f ? 1f / dir.Z : 1e12f);

            Span<int> stack = stackalloc int[96];
            int sp = 0;
            stack[sp++] = 0;
            while (sp > 0)
            {
                var node = _nodes[stack[--sp]];
                if (!RayBox(origin, inv, node.Min, node.Max, tMax)) continue;
                if (node.Count > 0)
                {
                    for (int i = node.Start; i < node.Start + node.Count; i++)
                    {
                        int t = _order[i];
                        if (RayTri(origin, dir, _v0[t], _e1[t], _e2[t], tMin, tMax)) return true;
                    }
                }
                else if (sp + 2 <= stack.Length)
                {
                    stack[sp++] = node.Right;
                    stack[sp++] = node.Start;
                }
            }
            return false;
        }

        /// <summary>Nearest hit distance along the ray, or <paramref name="tMax"/> when nothing is hit.</summary>
        public float NearestHit(Vector3 origin, Vector3 dir, float tMax, float tMin = 1e-3f)
        {
            if (_nodes.Count == 0) return tMax;
            var inv = new Vector3(
                Math.Abs(dir.X) > 1e-12f ? 1f / dir.X : 1e12f,
                Math.Abs(dir.Y) > 1e-12f ? 1f / dir.Y : 1e12f,
                Math.Abs(dir.Z) > 1e-12f ? 1f / dir.Z : 1e12f);
            float best = tMax;
            Span<int> stack = stackalloc int[96];
            int sp = 0;
            stack[sp++] = 0;
            while (sp > 0)
            {
                var node = _nodes[stack[--sp]];
                if (!RayBox(origin, inv, node.Min, node.Max, best)) continue;
                if (node.Count > 0)
                {
                    for (int i = node.Start; i < node.Start + node.Count; i++)
                    {
                        int t = _order[i];
                        float? d = RayTriT(origin, dir, _v0[t], _e1[t], _e2[t], tMin, best);
                        if (d.HasValue) best = d.Value;
                    }
                }
                else if (sp + 2 <= stack.Length)
                {
                    stack[sp++] = node.Right;
                    stack[sp++] = node.Start;
                }
            }
            return best;
        }

        /// <summary>Nearest hit distance along the ray, or null. Returns the hit triangle's geometric normal.</summary>
        public float? Closest(Vector3 origin, Vector3 dir, float tMax, out Vector3 hitNormal, float tMin = 1e-3f)
        {
            hitNormal = Vector3.Zero;
            if (_nodes.Count == 0) return null;
            var inv = new Vector3(
                Math.Abs(dir.X) > 1e-12f ? 1f / dir.X : 1e12f,
                Math.Abs(dir.Y) > 1e-12f ? 1f / dir.Y : 1e12f,
                Math.Abs(dir.Z) > 1e-12f ? 1f / dir.Z : 1e12f);
            float best = tMax;
            int bestTri = -1;
            var stack = new Stack<int>();
            stack.Push(0);
            while (stack.Count > 0)
            {
                var node = _nodes[stack.Pop()];
                if (!RayBox(origin, inv, node.Min, node.Max, best)) continue;
                if (node.Count > 0)
                {
                    for (int i = node.Start; i < node.Start + node.Count; i++)
                    {
                        int t = _order[i];
                        float? d = RayTriT(origin, dir, _v0[t], _e1[t], _e2[t], tMin, best);
                        if (d.HasValue) { best = d.Value; bestTri = t; }
                    }
                }
                else
                {
                    stack.Push(node.Right);
                    stack.Push(node.Start);
                }
            }
            if (bestTri < 0) return null;
            var nrm = Vector3.Cross(_e1[bestTri], _e2[bestTri]);
            hitNormal = nrm.LengthSquared() > 1e-20f ? Vector3.Normalize(nrm) : Vector3.UnitZ;
            return best;
        }

        private static bool RayBox(Vector3 o, Vector3 inv, Vector3 min, Vector3 max, float tMax)
        {
            float tx1 = (min.X - o.X) * inv.X, tx2 = (max.X - o.X) * inv.X;
            float t0 = Math.Min(tx1, tx2), t1 = Math.Max(tx1, tx2);
            float ty1 = (min.Y - o.Y) * inv.Y, ty2 = (max.Y - o.Y) * inv.Y;
            t0 = Math.Max(t0, Math.Min(ty1, ty2)); t1 = Math.Min(t1, Math.Max(ty1, ty2));
            float tz1 = (min.Z - o.Z) * inv.Z, tz2 = (max.Z - o.Z) * inv.Z;
            t0 = Math.Max(t0, Math.Min(tz1, tz2)); t1 = Math.Min(t1, Math.Max(tz1, tz2));
            return t1 >= Math.Max(t0, 0f) && t0 <= tMax;
        }

        private static bool RayTri(Vector3 o, Vector3 d, Vector3 v0, Vector3 e1, Vector3 e2, float tMin, float tMax)
            => RayTriT(o, d, v0, e1, e2, tMin, tMax).HasValue;

        // Möller–Trumbore, double-sided
        private static float? RayTriT(Vector3 o, Vector3 d, Vector3 v0, Vector3 e1, Vector3 e2, float tMin, float tMax)
        {
            var p = Vector3.Cross(d, e2);
            float det = Vector3.Dot(e1, p);
            if (Math.Abs(det) < 1e-12f) return null;
            float invDet = 1f / det;
            var s = o - v0;
            float u = Vector3.Dot(s, p) * invDet;
            if (u < 0f || u > 1f) return null;
            var q = Vector3.Cross(s, e1);
            float v = Vector3.Dot(d, q) * invDet;
            if (v < 0f || u + v > 1f) return null;
            float t = Vector3.Dot(e2, q) * invDet;
            return t > tMin && t < tMax ? t : (float?)null;
        }
    }
}
