using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using GTA5toMTA.Core.Mesh;
using GTA5toMTA.Core.RenderWare;

namespace GTA5toMTA.Core.Reporting
{
    public static class AssetValidator
    {
        public static void ValidateOutputs(
            AssetReport report,
            BoundingBox3 expectedSourceBounds,
            string dffPath,
            string txdPath,
            string colPath)
        {
            if (report == null) throw new ArgumentNullException(nameof(report));

            bool passed = true;
            var txdNames = new HashSet<string>(StringComparer.Ordinal);

            if (!string.IsNullOrEmpty(txdPath) && File.Exists(txdPath))
            {
                try
                {
                    var txdSummary = TxdReader.ReadAndValidate(txdPath);
                    foreach (var t in txdSummary.Textures)
                        txdNames.Add(t.Name);
                    report.TextureCount = txdSummary.Textures.Count;
                    report.TxdSizeBytes = new FileInfo(txdPath).Length;
                    report.Logs.Add($"Validated TXD '{Path.GetFileName(txdPath)}': {txdSummary.Textures.Count} D3D9 textures.");
                }
                catch (Exception ex)
                {
                    passed = false;
                    report.Errors.Add($"TXD self-check failed: {ex.Message}");
                }
            }

            if (!string.IsNullOrEmpty(dffPath) && File.Exists(dffPath))
            {
                try
                {
                    var dffSummary = DffReader.ReadAndValidate(dffPath);
                    report.DffSizeBytes = new FileInfo(dffPath).Length;
                    report.GeometryPartCount = dffSummary.GeometryCount;
                    report.VertexCount = dffSummary.TotalVertices;
                    report.PolyCount = dffSummary.TotalTriangles;
                    report.DummyCount = dffSummary.FrameCount;
                    report.Light2dfxCount = dffSummary.TotalLight2dfxCount;
                    report.HasEmbeddedCollision = dffSummary.HasEmbeddedCollision;
                    report.OutputDffBounds = BoundingBoxDto.From(dffSummary.OverallBounds);

                    // Check vertex limits & outward normals
                    bool normalsOk = true;
                    var referencedTextures = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var g in dffSummary.Geometries)
                    {
                        if (g.VertexCount > MeshSplitter.MaxDffVerticesPerGeometry)
                        {
                            passed = false;
                            report.Errors.Add($"DFF geometry vertex count {g.VertexCount} exceeds 65535.");
                        }
                        if (g.BinMeshFlags == 0 && g.BinMeshTotalIndices != g.TriangleCount * 3)
                        {
                            passed = false;
                            report.Errors.Add($"DFF BinMeshPLG index count {g.BinMeshTotalIndices} != {g.TriangleCount * 3}.");
                        }
                        else if (g.BinMeshFlags == 1 && g.BinMeshTotalIndices < g.TriangleCount)
                        {
                            passed = false;
                            report.Errors.Add($"DFF BinMeshPLG strip index count {g.BinMeshTotalIndices} < {g.TriangleCount}.");
                        }
                        if (g.OutwardNormalAgreement < 0.5f && g.TriangleCount > 0)
                        {
                            normalsOk = false;
                            report.Warnings.Add($"DFF geometry outward normal agreement low ({g.OutwardNormalAgreement:P0}).");
                        }
                        foreach (var tex in g.TextureNames)
                            referencedTextures.Add(tex);
                    }
                    report.NormalsOutwardVerified = normalsOk;

                    // Validate texture references against TXD if present
                    if (txdNames.Count > 0)
                    {
                        foreach (var reqTex in referencedTextures)
                        {
                            if (!txdNames.Contains(reqTex))
                            {
                                report.Warnings.Add($"DFF references texture '{reqTex}' which was not found in paired TXD.");
                            }
                        }
                    }

                    // Compare bounding box & size with source
                    if (expectedSourceBounds != null && dffSummary.OverallBounds != null)
                    {
                        float minDiff = Vector3.Distance(expectedSourceBounds.Min, dffSummary.OverallBounds.Min);
                        float maxDiff = Vector3.Distance(expectedSourceBounds.Max, dffSummary.OverallBounds.Max);
                        float tol = Math.Max(0.05f, expectedSourceBounds.Size.Length() * 0.02f);
                        report.BoundsMatched = minDiff <= tol && maxDiff <= tol;
                        if (!report.BoundsMatched)
                        {
                            report.Warnings.Add(
                                $"Bounding box differs from source (minDiff={minDiff:F3}, maxDiff={maxDiff:F3}, tol={tol:F3}).");
                        }
                    }
                    else
                    {
                        report.BoundsMatched = true;
                    }

                    report.Logs.Add($"Validated DFF '{Path.GetFileName(dffPath)}': {dffSummary.GeometryCount} parts, {dffSummary.TotalVertices} verts, {dffSummary.TotalTriangles} polys.");
                }
                catch (Exception ex)
                {
                    passed = false;
                    report.Errors.Add($"DFF self-check failed: {ex.Message}");
                }
            }

            if (!string.IsNullOrEmpty(colPath) && File.Exists(colPath))
            {
                try
                {
                    var colSummary = Col3Reader.ReadAndValidate(colPath);
                    report.ColSizeBytes = new FileInfo(colPath).Length;
                    if (report.OutputDffBounds != null && colSummary.Bounds != null)
                    {
                        var dffMin = new Vector3(report.OutputDffBounds.Min[0], report.OutputDffBounds.Min[1], report.OutputDffBounds.Min[2]);
                        var dffMax = new Vector3(report.OutputDffBounds.Max[0], report.OutputDffBounds.Max[1], report.OutputDffBounds.Max[2]);
                        var dffSize = new Vector3(report.OutputDffBounds.Size[0], report.OutputDffBounds.Size[1], report.OutputDffBounds.Size[2]);
                        float maxCenterDrift = Vector3.Distance((dffMin + dffMax) * 0.5f, colSummary.Bounds.Center);
                        if (maxCenterDrift > Math.Max(1.0f, dffSize.Length() * 0.5f))
                        {
                            report.Warnings.Add($"COL3 bounds center deviates from DFF center by {maxCenterDrift:F2}m.");
                        }
                    }
                    report.Logs.Add(
                        $"Validated COL3 '{Path.GetFileName(colPath)}': {colSummary.SphereCount} spheres, {colSummary.BoxCount} boxes, {colSummary.FaceCount} faces.");
                }
                catch (Exception ex)
                {
                    passed = false;
                    report.Errors.Add($"COL3 self-check failed: {ex.Message}");
                }
            }

            report.SelfCheckPassed = passed;
        }
    }
}
