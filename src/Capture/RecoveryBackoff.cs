namespace Clippy;

/// <summary>
/// When the recorder may try again to get its pictures back. Times are seconds on the capture clock.
/// </summary>
/// <remarks>
/// An attempt that goes through proves nothing. An ffmpeg can start and die on its first picture, and a
/// display can come up only to change its mode again. So the pause is set before the attempt, whatever
/// comes of it, and only pictures end the count.
/// </remarks>
internal sealed class RecoveryBackoff
{
    private const double LongestPause = 10;

    /// <summary>
    /// To find out that nothing here can encode takes seconds of a busy machine, and what would change it
    /// is a new driver or a program that somebody installs.
    /// </summary>
    private const double LongestPauseWithoutEncoder = 60;

    /// <summary>The pictures have to go on for this long after an attempt.</summary>
    private const double ProofSeconds = 10;

    private double startedAt;
    private double dueAt;
    private double lastProgress;
    private double? lastPicture;

    /// <summary>A slow display search or encoder probe does not consume the new pipeline's grace period.</summary>
    public void Opened(double now, double? newestPicture)
    {
        startedAt = lastProgress = now;
        lastPicture = newestPicture;
    }

    public const double MaxStalenessSeconds = 5;

    // Measure progress at the output, not WGC arrivals or encoder submissions. Even a
    // buffered encoder can advance consistently with timestamps behind the capture clock.
    public bool OutputStalled(double now, double? newestPicture)
    {
        if (newestPicture is { } picture && (lastPicture is null || picture > lastPicture))
        {
            lastPicture = picture;
            lastProgress = now;
        }
        return now - lastProgress > MaxStalenessSeconds;
    }

    /// <summary>Attempts since the pictures stopped. Zero while all is well.</summary>
    public int Attempts { get; private set; }

    public bool Due(double now) => now >= dueAt;

    /// <summary>To be called before the attempt.</summary>
    public void Begin(double now)
    {
        Attempts++;
        startedAt = now;
        dueAt = now + Pause(LongestPause);
    }

    /// <summary>There was nothing to encode with.</summary>
    public void NoEncoder(double now) => dueAt = now + Pause(LongestPauseWithoutEncoder);

    /// <summary>True once per run of attempts: when the pictures have come back to stay.</summary>
    public bool Observe(double newestPicture)
    {
        if (Attempts == 0 || newestPicture < startedAt + ProofSeconds)
            return false;
        Attempts = 0;
        dueAt = 0;
        return true;
    }

    private double Pause(double longest) => Math.Min(longest, Math.Pow(2, Attempts - 1));
}
