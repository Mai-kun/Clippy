using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Clippy;

// Only the isolated Windows replay profiler creates a trace. Record fields are
// little-endian <ii6q, timestamps in QPC ticks. See tools/capture-latency.py.
internal static partial class CaptureTrace
{
#if WINDOWS
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Entry(int Kind, int Tid, long Start, long End, long A, long B, long C, long D);

    private sealed class Buffer
    {
        internal Entry[] Pending = new Entry[8192], Draining = new Entry[8192];
        internal int Count;
        internal long Lost;
        internal readonly FileStream Stream = new("capture.bin", FileMode.CreateNew, FileAccess.Write);
    }

    private static volatile Buffer? buffer;
    internal static bool Enabled => buffer != null;

    [LibraryImport("kernel32")]
    private static partial int GetCurrentThreadId();

    internal static void Write(int kind, long start, long end, long a = 0, long b = 0, long c = 0, long d = 0)
    {
        var target = buffer;
        if (target is null) return;
        var entry = new Entry(kind, GetCurrentThreadId(), start, end, a, b, c, d);
        lock (target)
        {
            if (target.Count == target.Pending.Length)
                target.Lost++;
            else
                target.Pending[target.Count++] = entry;
        }
    }

    internal static void Start()
    {
        buffer = new Buffer();
        long start = Stopwatch.GetTimestamp();
        Write(0, start, start, Stopwatch.Frequency, DateTime.UtcNow.Ticks, 1);
        NvencDirectVideoEncoder.FrameMeasured = f =>
        {
            long end = Stopwatch.GetTimestamp();
            Write(20, f.SubmitAt, end, f.ReadyAt, f.Encode, f.Lock, f.LockCycles);
            Write(21, f.SubmitAt, end, f.Register, f.Map, f.Unlock, f.Unmap);
            Write(22, f.SubmitAt, end, f.Unregister, f.Attempts);
        };
    }

    // Only the health timer and teardown drain. Producers never take the
    // stream lock or wait for formatting, pipe readers or disk writes.
    internal static void Drain(bool finish = false)
    {
        var target = buffer;
        if (target is null) return;
        lock (target.Stream)
        {
            if (target != buffer) return;
            int count;
            lock (target)
            {
                if (finish) buffer = null;
                (target.Pending, target.Draining) = (target.Draining, target.Pending);
                count = target.Count;
                target.Count = 0;
            }
            long start = Stopwatch.GetTimestamp();
            try
            {
                target.Stream.Write(MemoryMarshal.AsBytes(target.Draining.AsSpan(0, count)));
                if (finish)
                {
                    var footer = new Entry(-1, GetCurrentThreadId(), start, Stopwatch.GetTimestamp(), target.Lost, 0, 0, 0);
                    target.Stream.Write(MemoryMarshal.AsBytes(new ReadOnlySpan<Entry>(in footer)));
                    target.Stream.Dispose();
                }
                else Write(23, start, Stopwatch.GetTimestamp(), count);
            }
            catch (IOException)
            {
                // Incomplete traces have no footer. A failed observer must not
                // take down a ThreadPool callback or keep allocating events.
                buffer = null;
                try { target.Stream.Dispose(); } catch (IOException) { }
            }
        }
    }
#else
    internal static bool Enabled => false;
    internal static void Write(int kind, long start, long end, long a = 0, long b = 0, long c = 0, long d = 0) { }
#endif
}
