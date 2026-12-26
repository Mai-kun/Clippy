using System.Diagnostics;

namespace Clippy;

internal static class ReplayProfile
{
    // Set once before capture. The production paths have no sampler or per-frame clock reads.
    // Keep isolation, export schedule and history identical in the control run.
    internal static bool Isolated { get; set; }
    internal static bool Enabled { get; set; }
    internal static long Encoded { get; private set; }

    // Lazy so a regular recording pays no histogram allocation or clock reads.
    private static class Timing
    {
        internal static readonly int[] Gaps = new int[1001];
        internal static readonly int[] Snapshot = new int[1001];
        internal static long Last;
        internal static double Max;
    }

    internal static void FrameEncoded()
    {
        long now = Stopwatch.GetTimestamp();
        if (CaptureTrace.Enabled) CaptureTrace.Write(24, now, now);
        lock (Timing.Gaps)
        {
            if (Timing.Last != 0)
            {
                double gap = Stopwatch.GetElapsedTime(Timing.Last, now).TotalMilliseconds;
                Timing.Max = Math.Max(Timing.Max, gap);
                Timing.Gaps[(int)Math.Min(Math.Round(gap), 1000)]++;
            }
            Timing.Last = now;
            Encoded++;
        }
    }

    // Single reader on the health timer. PauseDurations describes only the last GC.
    internal static void SampleMemory(double elapsed)
    {
        double max;
        lock (Timing.Gaps)
        {
            Timing.Gaps.CopyTo(Timing.Snapshot, 0);
            Array.Clear(Timing.Gaps);
            max = Timing.Max;
            Timing.Max = 0;
        }
        var counts = new System.Text.StringBuilder();
        for (int i = 0; i < Timing.Snapshot.Length; i++)
            if (Timing.Snapshot[i] != 0)
                counts.Append(i).Append(':').Append(Timing.Snapshot[i]).Append(' ');
        var p = PacketBufferPool.Profile;
        var gc = GC.GetGCMemoryInfo();
        var pauses = gc.PauseDurations;
        double first = pauses.Length > 0 ? pauses[0].TotalMilliseconds : 0;
        double second = pauses.Length > 1 ? pauses[1].TotalMilliseconds : 0;
        Console.WriteLine(FormattableString.Invariant(
            $"[memory] {DateTime.UtcNow:O},{elapsed:F4},{gc.Index},{gc.Generation},{gc.Concurrent},{gc.Compacted},{first:F4},{second:F4},{p.Rents},{p.Hits},{p.AllocatedBytes},{p.Small},{p.Medium},{p.BigRents},{p.Large},{p.VeryLarge},{p.Returns},{p.CachedReturns},{max:F3},{counts}"));
    }
}

#if WINDOWS
internal sealed partial class ScreenCapture
{
    private long received, admitted, skipped, repeated, repeatChecks, repeatBusy;
    private long lastProfileSecond;
    private long exportStart;

    private void AllocationMark()
    {
        Console.WriteLine(FormattableString.Invariant(
            $"[allocation] {stopwatch.Elapsed.TotalSeconds:F4},{GC.GetTotalAllocatedBytes()}"));
    }

    // Once a second on the existing health timer. Values are cumulative or instantaneous.
    // Read each ring separately, without taking sync or keeping locks during I/O.
    private void SampleReplay()
    {
        var elapsed = stopwatch.Elapsed.TotalSeconds;
        if ((long)elapsed == lastProfileSecond || videoRing is null || audioRing is null)
            return;
        lastProfileSecond = (long)elapsed;
        var video = videoRing.Profile;
        var sound = audioRing.Profile;
        var v = videoSpool?.Profile ?? default;
        var a = audioSpool?.Profile ?? default;
        elapsed = stopwatch.Elapsed.TotalSeconds;
        ReplayProfile.SampleMemory(elapsed);
        Console.WriteLine(FormattableString.Invariant(
            $"[sample] {DateTime.UtcNow:O},{elapsed:F4},{received},{admitted},{skipped},{ReplayProfile.Encoded},{repeated},{repeatChecks},{repeatBusy},{video.Packets},{sound.Packets},{audio?.BufferCount ?? 0},{video.Payload + sound.Payload},{video.Allocated + sound.Allocated},{PacketBufferPool.CachedBytes},{v.Pending + a.Pending},{v.Peak},{a.Peak},{v.Bytes + a.Bytes},{v.Writes + a.Writes},{GC.GetTotalAllocatedBytes()},{GC.GetTotalMemory(false)},{GC.CollectionCount(0)},{GC.CollectionCount(1)},{GC.CollectionCount(2)},{GC.GetTotalPauseDuration().TotalMilliseconds:F3},{Monitor.LockContentionCount},{videoRing.NewestSeconds - videoRing.OldestSeconds:F3}"));
    }

    private void ExportMark(string stage, double seconds)
    {
        long start = CaptureTrace.Enabled ? Stopwatch.GetTimestamp() : 0;
        if (stage == "begin")
            exportStart = Stopwatch.GetTimestamp();
        var elapsed = Stopwatch.GetElapsedTime(exportStart).TotalMilliseconds;
        using var process = Process.GetCurrentProcess();
        Console.WriteLine(FormattableString.Invariant(
            $"[export] {DateTime.UtcNow:O},{seconds},{stage},{elapsed:F3},{process.WorkingSet64},{process.PrivateMemorySize64},{process.PeakWorkingSet64},{GC.GetTotalAllocatedBytes()},{GC.GetTotalMemory(false)},{GC.GetTotalPauseDuration().TotalMilliseconds:F3}"));
        if (start != 0)
            CaptureTrace.Write(18, start, Stopwatch.GetTimestamp(), stage switch
            {
                "begin" => 0, "snapshot" => 1, "mux" => 2, "file" => 3, "trim" => 4, _ => -1
            }, (long)seconds);
    }
}
#endif
