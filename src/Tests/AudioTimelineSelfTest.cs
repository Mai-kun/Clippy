namespace Clippy;

/// <summary>
/// The arithmetic that turns the arrival of sound into time stamps, on a made-up clock: a day of drift
/// or a night of silence takes a moment. Each platform runs the class it ships, AudioTimeline on Windows
/// and LinuxAudioClock on Linux.
/// </summary>
internal static class AudioTimelineSelfTest
{
    private const int Rate = 48000;

    public static int Run()
    {
        var failures = 0;
#if WINDOWS
        failures += Check("timeline: gaps of 50 ms to 8 h keep every packet at its capture time", TimelineGaps);
        failures += Check("timeline: losses add up to no shift", TimelineLoss);
        failures += Check("timeline: a day of drift is corrected, jitter and bad stamps do nothing", TimelineClock);
#else
        failures += Check("clock: a day of drift is made up in steps nobody hears", ClockDrift);
        failures += Check("clock: a hole in the sound is stepped over", ClockGap);
        failures += Check("clock: a burst that was held up is not a hole", ClockHeldUpBurst);
        failures += Check("clock: a restart anchors anew and never goes back", ClockRestart);
#endif
        Console.WriteLine(failures == 0 ? "AUDIO TIMELINE SELFTEST: OK" : $"AUDIO TIMELINE SELFTEST: FAILED ({failures})");
        return failures;
    }

    private static int Check(string name, Action test)
    {
        try
        {
            test();
            Console.WriteLine($"[ OK ] {name}");
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[FAIL] {name}: {ex.Message}");
            return 1;
        }
    }

    private static void Require(bool condition, string failure)
    {
        if (!condition)
            throw new InvalidOperationException(failure);
    }

    private static void RequireNear(double actual, double expected, double tolerance, string what) =>
        Require(Math.Abs(actual - expected) <= tolerance,
            $"{what} is at {actual:F4}s, expected {expected:F4}s (off by {(actual - expected) * 1000:F1} ms)");

#if WINDOWS
    private const int PacketFrames = 480;
    private const double PacketSeconds = PacketFrames / (double)Rate;

    /// <summary>The longest clip in the tray menu: no jump in the timeline may fall into it.</summary>
    private static readonly double LongestClipSeconds = TraySettings.LongClips.Max(clip => clip.Seconds);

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

        /// <summary>Samples put in or left out since the start.</summary>
        public long ChangedFrames { get; private set; }

        /// <summary>Longest stretch before the packet without a jump in the timestamps.</summary>
        public double ContinuousSeconds { get; private set; }

        public double Play(double packetSeconds, int frames = PacketFrames, bool afterLoss = false)
        {
            var placement = timeline.Place(packetSeconds, frames, afterLoss);
            SilenceFrames = placement.SilenceFrames;
            ChangedFrames += placement.SilenceFrames + placement.SkipFrames;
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
    }

    private static void TimelineClock()
    {
        // A day of drift, both ways, in packets of the size WASAPI delivers: the audio stays with the
        // clock, and not a sample is lost or made up for it. The last one has a driver that stamps all
        // the packets of its 100 ms buffer with the time of the first.
        foreach (var (ppm, burst) in new[] { (50, 1), (-50, 1), (200, 1), (50, 10) })
        {
            var probe = new TimelineProbe(Rate);
            var worst = 0.0;
            for (var i = 0; i < 24 * 3600 * 100; i++)
            {
                var clock = i * PacketSeconds * (1 - (ppm * 1e-6));
                var placed = probe.Play(clock - (i % burst * PacketSeconds));
                worst = Math.Max(worst, Math.Abs(placed - clock));
            }

            Require(worst < 0.010, $"{ppm} ppm of drift moved the audio by {worst * 1000:F1} ms in a day");
            Require(probe.ChangedFrames == 0, $"{ppm} ppm of drift cost {probe.ChangedFrames} samples in a day");
            Console.WriteLine($"       {ppm} ppm, {burst} packets a stamp: at most {worst * 1000:F1} ms off in a day");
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
    }
#else
    private const double FrameSeconds = LinuxAudioPipeline.SamplesPerFrame / (double)Rate;

    /// <summary>
    /// A sound card with a clock of its own whose frames reach us four at a time, the first of each four
    /// the latest. A time stamp may be off from the moment of the sound, but always by the same amount.
    /// </summary>
    private sealed class ClockProbe(double ppm = 0)
    {
        private const double Latency = 0.05;

        private readonly LinuxAudioClock clock = new();
        private readonly double period = FrameSeconds * (1 + (ppm * 1e-6));
        private long frame;
        private double captured = 100;
        private double offset = double.NaN;
        private double previous = double.NegativeInfinity;

        /// <summary>How far the last stamp is from where the first one says it belongs.</summary>
        public double Error { get; private set; }

        public double WorstError { get; private set; }

        /// <summary>Largest difference between the distance of two stamps and the length of a frame.</summary>
        public double WorstStep { get; private set; }

        public void Skip(double seconds) => captured += seconds;

        public void Play(double seconds, double notBefore = 0)
        {
            WorstError = 0;
            WorstStep = 0;
            for (var left = (int)(seconds / FrameSeconds); left > 0; left--, frame++, captured += period)
            {
                var stamp = clock.Next(Math.Max(captured + Latency + ((3 - (frame % 4)) * period), notBefore));
                Require(stamp > previous, $"stamp {stamp:F4}s of frame {frame} is not after {previous:F4}s");
                if (double.IsNaN(offset))
                    offset = stamp - captured;
                else
                    WorstStep = Math.Max(WorstStep, Math.Abs(stamp - previous - FrameSeconds));
                previous = stamp;
                Error = stamp - captured - offset;
                WorstError = Math.Max(WorstError, Math.Abs(Error));
            }
        }

        /// <summary>When the next frame sounds.</summary>
        public double Now => captured;

        public double Newest => previous;

        /// <summary>A new pipeline. Its delays are its own, so its first stamp sets the offset again.</summary>
        public void Restart()
        {
            clock.Restart();
            frame = 0;
            offset = double.NaN;
        }
    }

    private static void ClockDrift()
    {
        foreach (var ppm in new[] { 50, -50 })
        {
            var probe = new ClockProbe(ppm);
            probe.Play(24 * 3600);
            Require(probe.WorstError < 0.002, $"{ppm} ppm of drift moved the sound by {probe.WorstError * 1000:F1} ms in a day");
            Require(probe.WorstStep < 0.00011, $"a correction moved one frame by {probe.WorstStep * 1000:F2} ms");
        }
    }

    private static void ClockGap()
    {
        foreach (var gap in new[] { 0.5, 5.0, 8 * 3600.0 })
        {
            // The step is as exact as the arrival of the frame that confirmed it, so up to three frames
            // off; what is left is worked off like drift.
            var probe = new ClockProbe();
            probe.Play(60);
            probe.Skip(gap);
            probe.Play(1);
            RequireNear(probe.Error, 0, (3 * FrameSeconds) + 0.001, $"the sound one second after a {gap}s gap");
            probe.Play(60);
            RequireNear(probe.Error, 0, 0.001, $"the sound a minute after a {gap}s gap");
        }
    }

    private static void ClockHeldUpBurst()
    {
        var probe = new ClockProbe();
        probe.Play(60);
        probe.Play(60, notBefore: probe.Now + 2);
        Require(probe.WorstError < 0.001, $"two seconds of late frames moved the sound by {probe.WorstError * 1000:F1} ms");
    }

    private static void ClockRestart()
    {
        // The new pipeline is there at once: its first frame arrives before the time the old one had reached.
        var probe = new ClockProbe();
        probe.Play(10);
        probe.Restart();
        probe.Skip(-0.5);
        probe.Play(10);

        // It took its time: the line starts again at the arrival, not where the old one stopped.
        probe.Restart();
        probe.Skip(30);
        var resumed = probe.Now;
        probe.Play(1);
        Require(probe.WorstError < 0.001, $"the sound is off by {probe.WorstError * 1000:F1} ms after a restart");
        RequireNear(probe.Newest, resumed + 1, 0.2, "the sound a second after a slow restart");
    }
#endif
}
