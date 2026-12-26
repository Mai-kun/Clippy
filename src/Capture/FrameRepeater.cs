namespace Clippy;

/// <summary>
/// Says when the last picture has to be encoded once more, because the screen brings no new one. Times
/// are seconds on the capture clock.
/// </summary>
/// <remarks>
/// NVENC grants bits per picture and not per second, so what a screen does not deliver is budget lost:
/// at a few pictures a second a keyframe got a quarter of its usual size, and the whole image went soft
/// at each of them.
/// <para>
/// A gap is filled from two periods on. Repeats and new pictures together then never exceed one per
/// period, which is the rate NVENC is told, and content of 30 fps and up is left as it is.
/// </para>
/// <para>
/// The native capture on Linux has the same rule, frame_pacing_repeat_at in c_src/frame_pacing.h. A change
/// here belongs there too.
/// </para>
/// </remarks>
internal sealed class FrameRepeater(double periodSeconds)
{
    /// <summary>What is made up for at most, in one go, after nothing ran for a while.</summary>
    private const double LongestCatchUpSeconds = 0.25;

    /// <summary>
    /// The time of the next repeat, or null when none is due. It lies at least one period back, so that a
    /// new picture, which is stamped before it is delivered, still comes after it.
    /// </summary>
    public double? Next(double now, double lastPicture)
    {
        if (now - lastPicture < 2 * periodSeconds)
            return null;
        return Math.Max(lastPicture + periodSeconds, now - LongestCatchUpSeconds);
    }
}
