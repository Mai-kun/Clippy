namespace Clippy;

/// <summary>
/// Lets through as many pictures as arrive, but on average no more than one per period. Times are
/// seconds on the capture clock.
/// </summary>
/// <remarks>
/// Measured from the last admitted picture instead, a 144 Hz screen comes out at 48 fps, because every
/// wait is rounded up to a whole number of its refreshes. A picture that comes late leaves the next one
/// up to one period of credit and never more, so a pause is not followed by a burst.
/// <para>
/// The native capture on Linux has the same rule, frame_pacing_admit in c_src/frame_pacing.h. A change
/// here belongs there too.
/// </para>
/// </remarks>
internal sealed class FrameLimiter(double periodSeconds)
{
    /// <summary>
    /// At 120 or 240 Hz a refresh falls exactly on the due time, and a jitter of microseconds would take
    /// now that one and now the next.
    /// </summary>
    private const double SlackSeconds = 0.002;

    private double nextDue = double.NegativeInfinity;

    public bool Admit(double now)
    {
        if (now < nextDue - SlackSeconds)
            return false;
        nextDue = Math.Max(nextDue + periodSeconds, now);
        return true;
    }
}
