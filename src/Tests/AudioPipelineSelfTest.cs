#if WINDOWS
namespace Clippy;

/// <summary>
/// The audio path from a WASAPI packet to a timestamped AAC frame, with a made-up device in place of
/// WASAPI. Every failure checked here is one that a short recording on a healthy machine never shows:
/// it takes a night of sleep, an unplugged headset or a full queue.
/// </summary>
internal static class AudioPipelineSelfTest
{
    private const int Rate = 48000;
    private const int PacketFrames = 480;
    private const double PacketSeconds = PacketFrames / (double)Rate;
    private const double FrameSeconds = AudioTimeline.SamplesPerFrame / (double)Rate;

    /// <summary>A 5-minute clip, the longest in the tray menu: no jump in the timeline may fall into it.</summary>
    private const double LongestClipSeconds = 300;

    private static readonly PcmFormat Stereo = PcmFormat.Float32(Rate, 2);

    public static void Run()
    {
        TimelineGaps();
        TimelineLoss();
        TimelineClock();
        EncoderGaps();
        EncoderOverflow();
    }

    // ---- Timeline ---------------------------------------------------------------------------------

    /// <summary>
    /// Stands in for the encoder: counts samples the way it does and reports the clip time at which each
    /// packet's first sample ends up.
    /// </summary>
    private sealed class TimelineProbe(int rate)
    {
        private readonly AudioTimeline timeline = new(rate);
        private long samples;
        private long nextFrame;
        private double newest = double.NegativeInfinity;

        public long SilenceFrames { get; private set; }

        /// <summary>Longest stretch before the packet without a jump in the timestamps.</summary>
        public double ContinuousSeconds { get; private set; }

        public double Play(double packetSeconds, int frames = PacketFrames, bool afterLoss = false)
        {
            var placement = timeline.Place(packetSeconds, frames, afterLoss);
            SilenceFrames = placement.SilenceFrames;
            var first = samples + placement.SilenceFrames;
            var placed = 0.0;
            samples = first + frames - placement.SkipFrames;
            while (nextFrame <= samples / AudioTimeline.SamplesPerFrame)
            {
                var time = timeline.FrameTime(nextFrame);
                Require(time > newest, $"AAC frame {nextFrame} at {time:F4}s is not after {newest:F4}s");
                ContinuousSeconds = time - newest > 1.5 * AudioTimeline.SamplesPerFrame / rate
                    ? 0
                    : ContinuousSeconds + (time - newest);
                newest = time;
                if (nextFrame <= first / AudioTimeline.SamplesPerFrame)
                    placed = time + ((first - (nextFrame * AudioTimeline.SamplesPerFrame)) / (double)rate);
                lastFrameTime = time;
                nextFrame++;
            }

            // A short packet inside the frame the previous one opened.
            if (placed == 0.0)
                placed = lastFrameTime + ((first - ((nextFrame - 1) * AudioTimeline.SamplesPerFrame)) / (double)rate);
            return placed - (placement.SkipFrames / (double)rate);
        }

        private double lastFrameTime;
    }

    private static void TimelineGaps()
    {
        foreach (var rate in new[] { 48000, 44100 })
        {
            foreach (var gap in new[]
                     {
                         0.05, 1.0, 300.0, AudioTimeline.MaxSilenceSeconds - 0.01, AudioTimeline.MaxSilenceSeconds,
                         AudioTimeline.MaxSilenceSeconds + 0.03, 8 * 3600.0,
                     })
            {
                var frames = rate / 100;
                var probe = new TimelineProbe(rate);
                var clock = 12.345;
                for (var i = 0; i < 150; i++, clock += 0.01)
                    RequireNear(probe.Play(clock, frames), clock, 1e-4, $"packet before a {gap}s gap");

                clock += gap;
                RequireNear(probe.Play(clock, frames), clock, 1e-4, $"first packet after a {gap}s gap at {rate} Hz");
                Require(probe.SilenceFrames <= (AudioTimeline.MaxSilenceSeconds * rate) + AudioTimeline.SamplesPerFrame,
                    $"a {gap}s gap asked for {probe.SilenceFrames} frames of silence");
                Require(probe.ContinuousSeconds >= Math.Min(gap, LongestClipSeconds),
                    $"only {probe.ContinuousSeconds:F1}s in front of the packet are covered after a {gap}s gap");

                for (var i = 0; i < 150; i++)
                {
                    clock += 0.01;
                    RequireNear(probe.Play(clock, frames), clock, 1e-4, $"packet after a {gap}s gap");
                }
            }
        }

        Console.WriteLine("       timeline: gaps of 50 ms to 8 h keep every packet at its capture time");
    }

    private static void TimelineLoss()
    {
        // Three packets, 30 ms: less than what is written off as drift, so only the flag tells.
        var probe = new TimelineProbe(Rate);
        var clock = 0.0;
        for (var round = 0; round < 50; round++)
        {
            probe.Play(clock);
            clock += 4 * PacketSeconds;
            RequireNear(probe.Play(clock, afterLoss: true), clock, 1e-4, $"packet after loss {round}");
            clock += PacketSeconds;
        }

        Console.WriteLine("       timeline: 50 losses of 30 ms add up to no shift");
    }

    private static void TimelineClock()
    {
        // 50 ppm for a day, both ways: the timeline must stay near the clock, by rare corrections.
        foreach (var ppm in new[] { 50, -50 })
        {
            var probe = new TimelineProbe(Rate);
            var worst = 0.0;
            for (var i = 0; i < 24 * 3600; i++)
            {
                var clock = i * (1 + (ppm * 1e-6));
                worst = Math.Max(worst, Math.Abs(probe.Play(clock, Rate) - clock));
            }

            Require(worst < AudioTimeline.OverlapThresholdSeconds + 0.001, $"{ppm} ppm of drift moved the audio by {worst:F3}s in a day");
        }

        // Below the thresholds nothing is touched.
        var jitter = new TimelineProbe(Rate);
        for (var i = 0; i < 100; i++)
        {
            jitter.Play((i * PacketSeconds) + (i % 2 * 0.03));
            Require(jitter.SilenceFrames == 0, "30 ms of jitter was filled with silence");
        }

        const long now = 1_000_000_000_000;
        const long packet = 100_000;
        Require(AudioTimeline.PlausiblePosition(now - 500_000, now, packet) == now - 500_000, "a normal stamp was replaced");
        Require(AudioTimeline.PlausiblePosition(0, now, packet) == now - packet, "a zero stamp was believed");
        Require(AudioTimeline.PlausiblePosition(now * 2, now, packet) == now - packet, "a stamp in the future was believed");
        Console.WriteLine("       timeline: a day of 50 ppm drift stays within 0.12 s, jitter and bad stamps do nothing");
    }

    // ---- Encoder ----------------------------------------------------------------------------------

    /// <summary>One packet of a loud tone.</summary>
    private static byte[] TonePacket()
    {
        var samples = new float[PacketFrames * 2];
        for (var i = 0; i < PacketFrames; i++)
        {
            // Several partials with a whole number of periods per packet, so packets join seamlessly.
            var t = i / (double)PacketFrames * 2 * Math.PI;
            samples[2 * i] = samples[(2 * i) + 1] =
                (float)(0.2 * (Math.Sin(4 * t) + Math.Sin(13 * t) + Math.Sin(37 * t) + Math.Sin(71 * t)));
        }
        return System.Runtime.InteropServices.MemoryMarshal.AsBytes(samples.AsSpan()).ToArray();
    }

    /// <summary>Constant bitrate pads a silent AAC frame with zeros, so its size says nothing; its bytes do.</summary>
    private static bool IsSilent(StoredPacket frame)
    {
        var seen = new HashSet<byte>();
        foreach (var value in frame.Span)
            seen.Add(value);
        return seen.Count < 64;
    }

    private static long Position(double seconds) => (long)Math.Round(seconds * 10_000_000);

    private static void EncoderGaps()
    {
        var tone = TonePacket();
        foreach (var gap in new[] { 1.0, 300.0, 8 * 3600.0 })
        {
            // Longer than any gap, so nothing is trimmed and every frame can be looked at.
            var ring = new RingBuffer(double.MaxValue, isVideo: false);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var clock = 5.0;
            long allocated;
            double resumed;
            using (var encoder = MfAudioEncoder.Start(Stereo, 0))
            {
                encoder.StartDrain(ring);
                for (var i = 0; i < 100; i++, clock += PacketSeconds)
                    encoder.Write(tone, Position(clock));

                resumed = clock += gap;
                GC.Collect();
                var before = GC.GetTotalAllocatedBytes(precise: true);
                for (var i = 0; i < 100; i++, clock += PacketSeconds)
                    encoder.Write(tone, Position(clock));
                encoder.Dispose();
                allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
            }

            var packets = ring.Packets;
            for (var i = 1; i < packets.Count; i++)
                Require(packets[i].CaptureClockSeconds > packets[i - 1].CaptureClockSeconds, "ring timestamps went backwards");
            RequireNear(ring.NewestSeconds, clock, 6 * FrameSeconds, $"newest AAC frame after a {gap}s gap");

            // Where the tone comes back in the encoded stream, against where it came back on the clock.
            var firstLoud = packets.First(p => p.CaptureClockSeconds > resumed - (gap / 2) && !IsSilent(p)).CaptureClockSeconds;
            RequireNear(firstLoud, resumed, 3 * FrameSeconds, $"sound after a {gap}s gap");

            // Everything allocated on the way, the packets left in the ring included: an upper bound for
            // the peak. The gap alone was 115 MB of PCM for 5 minutes.
            Require(allocated < 32 * 1024 * 1024, $"a {gap}s gap allocated {allocated / 1048576.0:F1} MB");
            Console.WriteLine($"       encoder: {gap,6:F0} s gap, sound back at {firstLoud:F3}s for {resumed:F3}s, " +
                              $"{packets.Count} frames, {allocated / 1048576.0:F1} MB allocated, {watch.ElapsedMilliseconds} ms");
        }
    }

    private static void EncoderOverflow()
    {
        var tone = TonePacket();
        var ring = new RingBuffer(double.MaxValue, isVideo: false);
        using var encoder = MfAudioEncoder.Start(Stereo, 0);
        encoder.StartDrain(ring);

        // The gap keeps the encoder busy while the packets behind it overrun the queue.
        encoder.Write(tone, Position(0));
        var clock = 200.0;
        for (var i = 0; i < 700; i++, clock += PacketSeconds)
            encoder.Write(tone, Position(clock));
        var lost = encoder.DroppedPackets;
        Require(lost > 0, "the queue was meant to overflow");

        SpinWait.SpinUntil(() => ring.NewestSeconds > 200 && encoder.QueuedPackets == 0, 20_000);
        for (var i = 0; i < 50; i++, clock += PacketSeconds)
            encoder.Write(tone, Position(clock));
        encoder.Dispose();

        RequireNear(ring.NewestSeconds, clock, 6 * FrameSeconds, $"newest AAC frame after losing {lost} packets");
        Console.WriteLine($"       encoder: {lost} packets lost at the queue, later audio still at its capture time " +
                          $"({(ring.NewestSeconds - clock) * 1000:F0} ms of look-ahead)");
    }

    // ---- Helpers ----------------------------------------------------------------------------------

    private static void Require(bool condition, string failure)
    {
        if (!condition)
            throw new InvalidOperationException(failure);
    }

    private static void RequireNear(double actual, double expected, double tolerance, string what) =>
        Require(Math.Abs(actual - expected) <= tolerance,
            $"{what} is at {actual:F4}s, expected {expected:F4}s (off by {(actual - expected) * 1000:F1} ms)");
}
#endif
