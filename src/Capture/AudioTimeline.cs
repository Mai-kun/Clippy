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
///
/// The clock of a sound card is a few tens of ppm off, seconds per day. That moves the time stamps and
/// never a sample: a jump of at most 5 ms between two AAC frames, minutes apart.
/// </summary>
internal sealed class AudioTimeline
{
    /// <summary>AAC-LC frame size, fixed.</summary>
    public const int SamplesPerFrame = 1024;

    // Packets are ~10 ms and their stamps jitter. Below this nothing is missing; filling it would put
    // silence between packets that belong together.
    public const double GapThresholdSeconds = 0.04;

    // More samples than time has passed, for instance after a device was switched. Longer than the
    // 100 ms capture buffer, so packets of one buffer stamped with the same time never trigger it.
    public const double OverlapThresholdSeconds = 0.12;

    // Between the two thresholds the distance is jitter and drift. Jitter has the same average in every
    // thousand packets, five or ten seconds of sound, whatever the driver stamps them with, so when the
    // average moves that is drift.
    private const int DriftPackets = 1000;
    private const double DriftStepSeconds = 0.005;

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
    private double gapSum;
    private int gapCount;
    private double? usualGap;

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
                StartRun(0, packetSeconds);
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
                StartRun(samples, packetSeconds - (silence / (double)sampleRate));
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
            else
            {
                FollowDrift(gap);
            }

            if (silence + skip > 0)
                (gapSum, gapCount, usualGap) = (0, 0, null);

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

    private void FollowDrift(double gap)
    {
        gapSum += gap;
        if (++gapCount < DriftPackets)
            return;

        usualGap ??= gapSum / gapCount;
        var drift = (gapSum / gapCount) - usualGap.Value;
        (gapSum, gapCount) = (0, 0);
        if (Math.Abs(drift) <= DriftStepSeconds)
            return;

        var nextFrame = (samples + SamplesPerFrame - 1) / SamplesPerFrame * SamplesPerFrame;
        StartRun(nextFrame, ExpectedSeconds + ((nextFrame - samples) / (double)sampleRate)
            + Math.Clamp(drift, -DriftStepSeconds, DriftStepSeconds));
    }

    /// <summary>From this sample on, which is the first of an AAC frame, time counts from here.</summary>
    private void StartRun(long firstSample, double seconds)
    {
        inputRunStart = firstSample;
        inputRunSeconds = seconds;
        pendingRuns.Enqueue((firstSample / SamplesPerFrame, seconds));
    }
}
