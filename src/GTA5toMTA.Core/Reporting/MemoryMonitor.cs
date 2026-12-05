using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace GTA5toMTA.Core.Reporting
{
    /// <summary>Converter memory use while one asset (or one merged chunk) was being converted.</summary>
    public sealed class MemoryStats
    {
        /// <summary>Managed bytes allocated by the whole process while this asset ran (GC.GetTotalAllocatedBytes delta).</summary>
        public double AllocatedMB { get; set; }
        /// <summary>Highest process working set sampled while this asset ran.</summary>
        public double PeakWorkingSetMB { get; set; }
        /// <summary>Highest managed heap size sampled while this asset ran.</summary>
        public double PeakManagedHeapMB { get; set; }
        /// <summary>
        /// Most assets that were being converted at the same time as this one (including it). The figures above are
        /// process-wide, so they belong to this asset alone only when this is 1 (e.g. --threads 1).
        /// </summary>
        public int ConcurrentAssets { get; set; }
    }

    /// <summary>
    /// Samples process memory every few milliseconds and attributes the peaks to the conversion scopes that were open.
    /// Process-wide: with parallel jobs a peak is shared by every asset that was running at that moment.
    /// </summary>
    public sealed class MemoryMonitor : IDisposable
    {
        public sealed class Scope : IDisposable
        {
            private readonly MemoryMonitor _owner;
            private readonly long _allocStart;
            internal long PeakWs;
            internal long PeakHeap;
            internal int MaxConcurrent;
            private MemoryStats _result;

            internal Scope(MemoryMonitor owner)
            {
                _owner = owner;
                _allocStart = GC.GetTotalAllocatedBytes(false);
                PeakWs = Environment.WorkingSet;
                PeakHeap = GC.GetTotalMemory(false);
            }

            /// <summary>Closes the scope (idempotent) and returns its figures.</summary>
            public MemoryStats Finish()
            {
                if (_result != null) return _result;
                _owner?.Sample();
                _owner?.Remove(this);
                lock (this)
                {
                    PeakWs = Math.Max(PeakWs, Environment.WorkingSet);
                    PeakHeap = Math.Max(PeakHeap, GC.GetTotalMemory(false));
                    _result = new MemoryStats
                    {
                        AllocatedMB = Mb(GC.GetTotalAllocatedBytes(false) - _allocStart),
                        PeakWorkingSetMB = Mb(PeakWs),
                        PeakManagedHeapMB = Mb(PeakHeap),
                        ConcurrentAssets = Math.Max(1, MaxConcurrent)
                    };
                }
                return _result;
            }

            public void Dispose() => Finish();
        }

        private readonly List<Scope> _open = new List<Scope>();
        private readonly Timer _timer;
        private long _peakWs;
        private long _peakHeap;

        public MemoryMonitor(int sampleMs = 20)
        {
            _timer = new Timer(_ => Sample(), null, 0, Math.Max(5, sampleMs));
        }

        /// <summary>Process-wide peaks seen by this monitor.</summary>
        public double PeakWorkingSetMB => Mb(Interlocked.Read(ref _peakWs));
        public double PeakManagedHeapMB => Mb(Interlocked.Read(ref _peakHeap));

        public Scope BeginScope()
        {
            var s = new Scope(this);
            lock (_open)
            {
                _open.Add(s);
                foreach (var o in _open)
                    lock (o) o.MaxConcurrent = Math.Max(o.MaxConcurrent, _open.Count);
            }
            return s;
        }

        /// <summary>A scope with no sampler: allocation delta and start/end memory only (used when no batch monitor runs).</summary>
        public static Scope BeginUnmonitored() => new Scope(null);

        internal void Sample()
        {
            long ws = Environment.WorkingSet;
            long heap = GC.GetTotalMemory(false);
            Max(ref _peakWs, ws);
            Max(ref _peakHeap, heap);
            lock (_open)
            {
                foreach (var s in _open)
                    lock (s)
                    {
                        if (ws > s.PeakWs) s.PeakWs = ws;
                        if (heap > s.PeakHeap) s.PeakHeap = heap;
                    }
            }
        }

        private void Remove(Scope s)
        {
            lock (_open) _open.Remove(s);
        }

        private static void Max(ref long target, long value)
        {
            long cur;
            while (value > (cur = Interlocked.Read(ref target)))
                if (Interlocked.CompareExchange(ref target, value, cur) == cur) break;
        }

        internal static double Mb(long bytes) => Math.Round(bytes / (1024.0 * 1024.0), 1);

        public void Dispose()
        {
            _timer.Dispose();
            Sample();
        }

        /// <summary>The monitor of the batch running on this async flow, if any (set by BatchConverter).</summary>
        public static readonly AsyncLocal<MemoryMonitor> Current = new AsyncLocal<MemoryMonitor>();

        /// <summary>Opens a scope on the current batch monitor, or an unmonitored one.</summary>
        public static Scope Begin() => Current.Value?.BeginScope() ?? BeginUnmonitored();
    }
}
