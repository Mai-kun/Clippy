#if LINUX
namespace Clippy;

/// <summary>
/// Capture times for AAC frames that arrive in bursts, late, and on a clock that is not ours.
///
/// Frame k would sit at anchor + k * 1024/48000 if the sound card counted seconds the way this
/// machine does. It does not: 50 ppm is four seconds a day, and a recorder runs for days. The
/// arrival times are too ragged to stamp frames with, but their lateness has a floor -- the frame
/// that was delayed the least -- and when that floor moves, the clocks have drifted apart. The
/// distance is made up over the following frames, at most 0.1 ms on each 21.3 ms frame. Only the
/// time stamps move, never a sample.
///
/// A hole in the sound (a sink that went away, a sleeping sound server) is not drift. Once frames
/// have been late by more than <see cref="GapSeconds"/> for half a second, the time line steps over
/// it. A burst that was merely held up is caught up by then and does not count.
///
/// Times always increase, also across <see cref="Restart"/>. Not thread-safe: one pipeline pushes at
/// a time.
/// </summary>
internal sealed class LinuxAudioClock
{
    private const double FrameSeconds = LinuxAudioPipeline.SamplesPerFrame / (double)LinuxAudioPipeline.SampleRate;
    private const int WindowFrames = 470; // about 10 s
    private const double MaxStepSeconds = 0.0001;
    private const double GapSeconds = 0.3;
    private const double GapConfirmSeconds = 0.5;

    private double next = double.NegativeInfinity;
    private double last = double.NegativeInfinity;
    private bool anchored;

    /// <summary>The lateness floor this run started with. It is kept: only its movement is drift.</summary>
    private double? floor;
    private double windowFloor;
    private int windowCount;
    private double correction;
    private double lateSince;

    /// <summary>The next frame starts a new time line at its arrival: a new pipeline has new delays.</summary>
    public void Restart() => anchored = false;

    public double Next(double arrivalSeconds)
    {
        if (!anchored)
        {
            anchored = true;
            next = Math.Max(arrivalSeconds, last + FrameSeconds);
            floor = null;
            correction = 0;
            StartWindow();
            lateSince = double.PositiveInfinity;
        }

        var late = arrivalSeconds - next;
        var expected = floor ?? Math.Min(windowFloor, late);
        if (late - expected <= GapSeconds)
        {
            lateSince = double.PositiveInfinity;
        }
        else
        {
            lateSince = Math.Min(lateSince, arrivalSeconds);
            if (arrivalSeconds - lateSince >= GapConfirmSeconds)
            {
                next = arrivalSeconds - expected;
                late = expected;
                correction = 0;
                StartWindow();
                lateSince = double.PositiveInfinity;
            }
        }

        windowFloor = Math.Min(windowFloor, late);
        if (++windowCount == WindowFrames)
        {
            floor ??= windowFloor;
            correction = windowFloor - floor.Value;
            StartWindow();
        }

        // Lateness is measured against the time line, so moving the line moves the floor with it.
        var step = Math.Clamp(correction, -MaxStepSeconds, MaxStepSeconds);
        correction -= step;
        windowFloor -= step;

        last = next;
        next += FrameSeconds + step;
        return last;
    }

    private void StartWindow()
    {
        windowFloor = double.PositiveInfinity;
        windowCount = 0;
    }
}
#endif
