using System.Threading;

namespace Ryujinx.Memory
{
    public readonly record struct ReusableMemoryReclamationUsage(
        long MarkRequests,
        long MarkSuccesses,
        long MarkRequestedBytes,
        long MarkAcceptedBytes,
        long ReuseRequests,
        long ReuseSuccesses,
        long ReuseRequestedBytes,
        long ReuseAcceptedBytes);

    /// <summary>
    /// Process-wide cumulative counters for the iOS reusable-memory lifecycle.
    /// These are syscall accounting counters, not a measurement of currently resident or reusable pages.
    /// </summary>
    public static class ReusableMemoryReclamationDiagnostics
    {
        private static long _markRequests;
        private static long _markSuccesses;
        private static long _markRequestedBytes;
        private static long _markAcceptedBytes;
        private static long _reuseRequests;
        private static long _reuseSuccesses;
        private static long _reuseRequestedBytes;
        private static long _reuseAcceptedBytes;

        internal static void RecordMark(ulong size, bool accepted)
        {
            Interlocked.Increment(ref _markRequests);
            Interlocked.Add(ref _markRequestedBytes, checked((long)size));

            if (accepted)
            {
                Interlocked.Increment(ref _markSuccesses);
                Interlocked.Add(ref _markAcceptedBytes, checked((long)size));
            }
        }

        internal static void RecordReuse(ulong size, bool accepted)
        {
            Interlocked.Increment(ref _reuseRequests);
            Interlocked.Add(ref _reuseRequestedBytes, checked((long)size));

            if (accepted)
            {
                Interlocked.Increment(ref _reuseSuccesses);
                Interlocked.Add(ref _reuseAcceptedBytes, checked((long)size));
            }
        }

        public static ReusableMemoryReclamationUsage GetUsage()
        {
            return new ReusableMemoryReclamationUsage(
                Interlocked.Read(ref _markRequests),
                Interlocked.Read(ref _markSuccesses),
                Interlocked.Read(ref _markRequestedBytes),
                Interlocked.Read(ref _markAcceptedBytes),
                Interlocked.Read(ref _reuseRequests),
                Interlocked.Read(ref _reuseSuccesses),
                Interlocked.Read(ref _reuseRequestedBytes),
                Interlocked.Read(ref _reuseAcceptedBytes));
        }
    }
}
