namespace Clippy;

/// <summary>What the encoder has to do before it encodes one packet; see <see cref="AudioTimeline"/>.</summary>
/// <param name="SilenceFrames">Sample frames of silence to encode first.</param>
/// <param name="SkipFrames">Sample frames to leave out at the start of the packet.</param>
internal readonly record struct AudioPlacement(int SilenceFrames, int SkipFrames);

/// <summary>
/// Keeps an encoder's sample count on the capture clock: turns the time between packets into silence,
/// and turns the ordinal of an encoded AAC frame back into a time.
///
/// It sits in the encoder, behind the queue, and that is the point. Loopback delivers nothing at all
/// while the system is silent, so the gap has to be filled somewhere; filled in front of the queue it
/// was a PCM buffer as large as the silence was long, and a packet lost at the queue had already been
/// counted as recorded. Here a lost packet is just one more gap, and silence is only a number.
///
/// A gap longer than <see cref="MaxSilenceSeconds"/> is not filled completely. The replay history does
/// not normally reach back that far, so the silence in front of it would be encoded only to be thrown
/// away: the timeline jumps over it instead, on an AAC frame boundary, and timestamps stay exact on both
/// sides. A clip long enough to contain the jump shows it as one long audio sample, still in sync.
/// </summary>
internal sealed class AudioTimeline
{
    /// <summary>AAC-LC frame size, fixed.</summary>
    public const int SamplesPerFrame = 1024;

    // Packets are ~10 ms and the device clock drifts by tens of ppm, so anything below the threshold is
    // left alone on purpose: correcting it would nudge every packet and turn a measured drift into
    // injected error.
    public const double GapThresholdSeconds = 0.04;

    // The same drift in the other direction: a device clock running fast delivers more samples than
    // time has passed, seconds per day of it, and there is no gap to notice that by. Longer than the
    // 100 ms capture buffer, so packets of one buffer stamped with the same time never trigger it.
    public const double OverlapThresholdSeconds = 0.12;

    // Enough for the longest clip the tray offers, 5 minutes, plus the slack of the replay history and
    // the 45 s segment it is trimmed by. About a second of encoding, well within what the queue holds.
    public const double MaxSilenceSeconds = 360;

    private readonly int sampleRate;
    private readonly object gate = new();

    // Runs of consecutive frames: a frame's time is its run's start plus its distance from it. The next
    // run waits here until the encoder, which holds a few frames back, has emitted the last one.
    private readonly Queue<(long FirstFrame, double Seconds)> pendingRuns = new();
    private (long FirstFrame, double Seconds) outputRun;

    private bool anchored;
    private long samples;
    private long inputRunStart;
    private double inputRunSeconds;

    public AudioTimeline(int sampleRate) => this.sampleRate = sampleRate;

    /// <summary>
    /// The packet's own capture time when it can be true, the time it arrived when it cannot. WASAPI
    /// passes on whatever the driver stamped, and a zero or a time in the future taken at its word would
    /// put hours of silence into the timeline. All three are in 100 ns units.
    /// </summary>
    public static long PlausiblePosition(long qpcPosition, long arrival, long duration)
    {
        const long second = 10_000_000;
        return qpcPosition > arrival - (10 * second) && qpcPosition < arrival + second
            ? qpcPosition
            : arrival - duration;
    }

    /// <summary>Where the next sample would land if nothing were missing.</summary>
    private double ExpectedSeconds => inputRunSeconds + ((samples - inputRunStart) / (double)sampleRate);

    /// <summary>
    /// Accounts for one packet captured at <paramref name="packetSeconds"/>. With
    /// <paramref name="afterLoss"/> the packet before it is known to be missing, so even a gap that
    /// would pass for drift is filled.
    /// </summary>
    public AudioPlacement Place(double packetSeconds, int frames, bool afterLoss = false)
    {
        lock (gate)
        {
            if (!anchored)
            {
                anchored = true;
                StartRun(packetSeconds);
                outputRun = pendingRuns.Dequeue();
            }

            var gap = packetSeconds - ExpectedSeconds;
            var silence = 0;
            var skip = 0;
            if (gap > MaxSilenceSeconds + (SamplesPerFrame / (double)sampleRate))
            {
                // Completes the AAC frame in progress, then starts over close enough to the packet.
                var padding = (int)((SamplesPerFrame - (samples % SamplesPerFrame)) % SamplesPerFrame);
                samples += padding;
                silence = (int)(MaxSilenceSeconds * sampleRate);
                StartRun(packetSeconds - (silence / (double)sampleRate));
                samples += silence;
                silence += padding;
            }
            else if (gap > (afterLoss ? 0 : GapThresholdSeconds))
            {
                silence = (int)Math.Round(gap * sampleRate);
                samples += silence;
            }
            else if (gap < -OverlapThresholdSeconds)
            {
                skip = (int)Math.Min(frames, Math.Round(-gap * sampleRate));
            }

            samples += frames - skip;
            return new AudioPlacement(silence, skip);
        }
    }

    /// <summary>
    /// Capture-clock time of the AAC frame with this ordinal. Ordinals must not decrease. Never the time
    /// the bytes appeared, which would carry the encoder and queue latency into every timestamp.
    /// </summary>
    public double FrameTime(long ordinal)
    {
        lock (gate)
        {
            while (pendingRuns.TryPeek(out var next) && ordinal >= next.FirstFrame)
                outputRun = pendingRuns.Dequeue();
            return outputRun.Seconds + ((ordinal - outputRun.FirstFrame) * (double)SamplesPerFrame / sampleRate);
        }
    }

    private void StartRun(double seconds)
    {
        inputRunStart = samples;
        inputRunSeconds = seconds;
        pendingRuns.Enqueue((samples / SamplesPerFrame, seconds));
    }
}
