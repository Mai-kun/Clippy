using System.Diagnostics;

namespace Clippy;

internal static class ReplayProfile
{
    // Set once before capture. The production paths have no sampler or per-frame clock reads.
    internal static bool Enabled { get; set; }
    internal static long Encoded { get; set; }
}

#if WINDOWS
internal sealed partial class ScreenCapture
{
    private long received, admitted, skipped, repeated, repeatChecks, repeatBusy;
    private long lastProfileSecond;
    private long exportStart;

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
        Console.WriteLine(FormattableString.Invariant(
            $"[sample] {DateTime.UtcNow:O},{elapsed:F4},{received},{admitted},{skipped},{ReplayProfile.Encoded},{repeated},{repeatChecks},{repeatBusy},{video.Packets},{sound.Packets},{audio?.BufferCount ?? 0},{video.Payload + sound.Payload},{video.Allocated + sound.Allocated},{PacketBufferPool.CachedBytes},{v.Pending + a.Pending},{v.Peak},{a.Peak},{v.Bytes + a.Bytes},{v.Writes + a.Writes},{GC.GetTotalAllocatedBytes()},{GC.GetTotalMemory(false)},{GC.CollectionCount(0)},{GC.CollectionCount(1)},{GC.CollectionCount(2)},{GC.GetTotalPauseDuration().TotalMilliseconds:F3},{Monitor.LockContentionCount},{videoRing.NewestSeconds - videoRing.OldestSeconds:F3}"));
    }

    private void ExportMark(string stage, double seconds)
    {
        if (stage == "begin")
            exportStart = Stopwatch.GetTimestamp();
        var elapsed = Stopwatch.GetElapsedTime(exportStart).TotalMilliseconds;
        using var process = Process.GetCurrentProcess();
        Console.WriteLine(FormattableString.Invariant(
            $"[export] {DateTime.UtcNow:O},{seconds},{stage},{elapsed:F3},{process.WorkingSet64},{process.PrivateMemorySize64},{process.PeakWorkingSet64},{GC.GetTotalAllocatedBytes()},{GC.GetTotalMemory(false)},{GC.GetTotalPauseDuration().TotalMilliseconds:F3}"));
    }
}
#endif
