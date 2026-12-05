using System;
using System.Collections.Generic;

namespace GTA5toMTA.Core.DffOpt
{
    public sealed class DffOptStepReport
    {
        /// <summary>Step number from the brief: 1 cleanup, 2 index/strips, 3 trimming, 4 hidden faces, 5 simplification.</summary>
        public int Step { get; set; }
        public string Name { get; set; }
        public bool Applied { get; set; }
        public string Detail { get; set; }
        /// <summary>File size after this step (steps run in the order listed).</summary>
        public long SizeAfter { get; set; }
    }

    public sealed class DffOptCheck
    {
        public string Name { get; set; }
        public bool Passed { get; set; }
        public string Detail { get; set; }
    }

    public sealed class DffOptTextureHint
    {
        public string Texture { get; set; }
        public string Issue { get; set; }
    }

    public sealed class DffOptFileReport
    {
        public string File { get; set; }
        public string Output { get; set; }
        /// <summary>Optimized, Unchanged (nothing to gain: no file written), Failed, DryRun.</summary>
        public string Status { get; set; }
        public string Reason { get; set; }
        public string Kind { get; set; }
        public string Profile { get; set; }
        public long SizeBefore { get; set; }
        public long SizeAfter { get; set; }
        public double SavedPercent => SizeBefore > 0 ? Math.Round(100.0 * (SizeBefore - SizeAfter) / SizeBefore, 2) : 0;
        public int GeometriesBefore { get; set; }
        public int GeometriesAfter { get; set; }
        public int TrianglesBefore { get; set; }
        public int TrianglesAfter { get; set; }
        public int VerticesBefore { get; set; }
        public int VerticesAfter { get; set; }
        public int MaterialsBefore { get; set; }
        public int MaterialsAfter { get; set; }
        public float MaxDeviation { get; set; }
        public float MaxDeviationRatio { get; set; }
        public List<DffOptStepReport> Steps { get; } = new List<DffOptStepReport>();
        public List<string> Warnings { get; } = new List<string>();
        public bool ValidationPassed { get; set; }
        public List<DffOptCheck> Validation { get; } = new List<DffOptCheck>();
        public List<DffOptTextureHint> TextureHints { get; } = new List<DffOptTextureHint>();
        public string Txd { get; set; }
        public double ElapsedMs { get; set; }
    }

    public sealed class DffOptBatchReport
    {
        public string Input { get; set; }
        public string OutputFolder { get; set; }
        public bool DryRun { get; set; }
        public string Preset { get; set; }
        public int Files { get; set; }
        public int Optimized { get; set; }
        public int Unchanged { get; set; }
        public int Failed { get; set; }
        public bool Cancelled { get; set; }
        public long TotalBefore { get; set; }
        public long TotalAfter { get; set; }
        public double SavedPercent => TotalBefore > 0 ? Math.Round(100.0 * (TotalBefore - TotalAfter) / TotalBefore, 2) : 0;
        public double ElapsedMs { get; set; }
        public List<DffOptFileReport> Results { get; } = new List<DffOptFileReport>();
    }
}
