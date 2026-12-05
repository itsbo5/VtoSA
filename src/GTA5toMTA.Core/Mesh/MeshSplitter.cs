using System;
using System.Collections.Generic;
using System.Linq;

namespace GTA5toMTA.Core.Mesh
{
    public static class MeshSplitter
    {
        public const int MaxDffVerticesPerGeometry = 65535;
        public const int MaxDffTrianglesPerGeometry = 65535;

        public static List<MeshData> SplitByVertexLimit(
            MeshData mesh,
            int maxVertices = MaxDffVerticesPerGeometry,
            int maxTriangles = MaxDffTrianglesPerGeometry)
        {
            if (mesh == null) throw new ArgumentNullException(nameof(mesh));
            if (maxVertices < 3 || maxVertices > MaxDffVerticesPerGeometry)
                throw new ArgumentOutOfRangeException(nameof(maxVertices));
            if (maxTriangles < 1 || maxTriangles > MaxDffTrianglesPerGeometry)
                throw new ArgumentOutOfRangeException(nameof(maxTriangles));

            if (mesh.Vertices.Count <= maxVertices && mesh.Triangles.Count <= maxTriangles)
                return new List<MeshData> { mesh };

            var parts = new List<MeshData>();

            // Group triangles by material first so material splits stay coherent
            var byMaterial = mesh.Triangles.GroupBy(t => t.MaterialIndex).OrderBy(g => g.Key);

            var currentVerts = new List<MeshVertex>();
            var currentTris = new List<MeshTriangle>();
            var currentMats = new List<MeshMaterial>();
            var globalToLocalVert = new Dictionary<int, int>();
            var globalToLocalMat = new Dictionary<int, int>();

            void FlushPart()
            {
                if (currentTris.Count == 0) return;
                int partIndex = parts.Count;
                parts.Add(new MeshData
                {
                    Name = partIndex == 0 ? mesh.Name : $"{mesh.Name}_part{partIndex}",
                    Vertices = currentVerts,
                    Triangles = currentTris,
                    Materials = currentMats,
                    SourceBounds = BoundingBox3.FromVertices(currentVerts),
                    HasVertexColors = mesh.HasVertexColors,
                    HasNightVertexColors = mesh.HasNightVertexColors,
                    HasNormals = mesh.HasNormals,
                    HasTexCoords = mesh.HasTexCoords,
                    WindingFlipped = mesh.WindingFlipped,
                    WasDecimated = mesh.WasDecimated,
                    OriginalTriangleCount = currentTris.Count
                });
                currentVerts = new List<MeshVertex>();
                currentTris = new List<MeshTriangle>();
                currentMats = new List<MeshMaterial>();
                globalToLocalVert = new Dictionary<int, int>();
                globalToLocalMat = new Dictionary<int, int>();
            }

            foreach (var group in byMaterial)
            {
                // Estimate unique vertices for this material group
                var groupTris = group.ToList();
                var neededNewVerts = new HashSet<int>();
                foreach (var t in groupTris)
                {
                    if (!globalToLocalVert.ContainsKey(t.A)) neededNewVerts.Add(t.A);
                    if (!globalToLocalVert.ContainsKey(t.B)) neededNewVerts.Add(t.B);
                    if (!globalToLocalVert.ContainsKey(t.C)) neededNewVerts.Add(t.C);
                }

                // If adding this material group overflows maxVertices or maxTriangles, flush current part first
                if (currentTris.Count > 0 &&
                    (currentVerts.Count + neededNewVerts.Count > maxVertices ||
                     currentTris.Count + groupTris.Count > maxTriangles))
                {
                    FlushPart();
                }

                foreach (var t in groupTris)
                {
                    int newNeeded = 0;
                    if (!globalToLocalVert.ContainsKey(t.A)) newNeeded++;
                    if (!globalToLocalVert.ContainsKey(t.B) && t.B != t.A) newNeeded++;
                    if (!globalToLocalVert.ContainsKey(t.C) && t.C != t.A && t.C != t.B) newNeeded++;

                    if (currentVerts.Count + newNeeded > maxVertices || currentTris.Count + 1 > maxTriangles)
                    {
                        FlushPart();
                    }

                    int la = GetOrAddLocalVertex(t.A, mesh.Vertices, currentVerts, globalToLocalVert);
                    int lb = GetOrAddLocalVertex(t.B, mesh.Vertices, currentVerts, globalToLocalVert);
                    int lc = GetOrAddLocalVertex(t.C, mesh.Vertices, currentVerts, globalToLocalVert);
                    int lm = GetOrAddLocalMaterial(t.MaterialIndex, mesh.Materials, currentMats, globalToLocalMat);

                    currentTris.Add(new MeshTriangle(la, lb, lc, lm));
                }
            }

            FlushPart();
            return parts;
        }

        private static int GetOrAddLocalVertex(
            int globalIdx,
            List<MeshVertex> sourceVerts,
            List<MeshVertex> localVerts,
            Dictionary<int, int> map)
        {
            if (map.TryGetValue(globalIdx, out int localIdx))
                return localIdx;
            localIdx = localVerts.Count;
            localVerts.Add(sourceVerts[globalIdx]);
            map[globalIdx] = localIdx;
            return localIdx;
        }

        private static int GetOrAddLocalMaterial(
            int globalMatIdx,
            List<MeshMaterial> sourceMats,
            List<MeshMaterial> localMats,
            Dictionary<int, int> map)
        {
            if (map.TryGetValue(globalMatIdx, out int localIdx))
                return localIdx;
            localIdx = localMats.Count;
            var mat = (globalMatIdx >= 0 && globalMatIdx < sourceMats.Count)
                ? sourceMats[globalMatIdx]
                : new MeshMaterial { Name = "default" };
            localMats.Add(mat);
            map[globalMatIdx] = localIdx;
            return localIdx;
        }
    }
}
