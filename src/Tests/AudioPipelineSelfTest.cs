#if WINDOWS
using System.Collections.Concurrent;
using System.Runtime.InteropServices;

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
        LimiterLevels();
        GainChanges();
        FormatConversion();
        FormatChangeInCapture();
        RecoversFromLostDevice();
        RetriesUntilDeviceReturns();
        SwitchesDevices();
        FollowsDefaultDevice();
        StopsWhileBusy();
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
        return MemoryMarshal.AsBytes(samples.AsSpan()).ToArray();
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

    // ---- Levels -----------------------------------------------------------------------------------

    private static float[] Sine(int frames, double amplitude, double hertz = 440, int channels = 2, int rate = Rate)
    {
        var samples = new float[frames * channels];
        for (var i = 0; i < samples.Length; i++)
            samples[i] = (float)(amplitude * Math.Sin(2 * Math.PI * hertz * (i / channels) / rate));
        return samples;
    }

    private static void LimiterLevels()
    {
        // Up to full scale, and at it: not a bit may change.
        var quiet = Sine(Rate, 1.0);
        var processed = quiet.ToArray();
        new AudioLimiter(Rate, 2).Process(processed);
        Require(processed.AsSpan().SequenceEqual(quiet), "the limiter changed samples within full scale");

        // 20 dB over, in packets of odd sizes: never above full scale, and no trace of where packets end.
        var loud = Sine(Rate, 10.0);
        var whole = loud.ToArray();
        new AudioLimiter(Rate, 2).Process(whole);
        Require(whole.All(s => Math.Abs(s) <= 1f), "a sample left the limiter above full scale");
        Require(whole.Max() > 0.99f, "the limiter turned a loud signal down too far");
        var pieces = loud.ToArray();
        var limiter = new AudioLimiter(Rate, 2);
        for (var start = 0; start < pieces.Length;)
        {
            var length = Math.Min(pieces.Length - start, 2 * (441 + (start % 97)));
            limiter.Process(pieces.AsSpan(start, length));
            start += length;
        }
        Require(pieces.AsSpan().SequenceEqual(whole), "splitting into packets changed the limited signal");

        // Once the peak is over the gain comes back in small steps, all the way, and stays there.
        limiter = new AudioLimiter(Rate, 1);
        limiter.Process([2f]);
        var tail = Enumerable.Repeat(0.4f, 5 * Rate).ToArray();
        limiter.Process(tail);
        Require(tail[0] < 0.21f, $"release began with a jump to {tail[0]}");
        for (var i = 1; i < tail.Length; i++)
            Require(tail[i] >= tail[i - 1] && tail[i] - tail[i - 1] < 0.001f, $"release steps from {tail[i - 1]} to {tail[i]}");
        Require(tail[^1] == 0.4f, $"release ended at {tail[^1]} instead of 0.4");

        Console.WriteLine("       limiter: bit-exact up to full scale, never above it, seamless across packets");
    }

    private static void GainChanges()
    {
        // A constant input shows the gain itself. The slider goes from -20 dB to 0 dB and back.
        var ramp = new GainRamp();
        var last = float.NaN;
        foreach (var gain in new[] { 10f, 10f, 1f, 1f, 10f })
        {
            var packet = Enumerable.Repeat(0.1f, PacketFrames * 2).ToArray();
            ramp.Apply(packet, 2, gain);
            foreach (var sample in packet)
            {
                Require(float.IsNaN(last) || Math.Abs(sample - last) < 0.9f / PacketFrames * 1.01f, $"gain stepped from {last} to {sample}");
                last = sample;
            }
            RequireNear(last, 0.1 * gain, 1e-6, "gain at the end of the packet");
        }

        var untouched = Sine(PacketFrames, 0.5);
        var unity = untouched.ToArray();
        new GainRamp().Apply(unity, 2, 1f);
        Require(unity.AsSpan().SequenceEqual(untouched), "a gain of 1 changed the samples");

        Console.WriteLine("       gain: slider changes are ramped, a gain of 1 is bit-exact");
    }

    // ---- Format ------------------------------------------------------------------------------------

    /// <summary>The samples a converter makes of a sine in one format, read back from the other.</summary>
    private static float[] ConvertSine(PcmFormat from, PcmFormat to, double amplitude, double hertz)
    {
        var input = Sine(from.SampleRate, amplitude, hertz, from.Channels, from.SampleRate);
        var bytes = new AudioFormatConverter(PcmFormat.Float32(from.SampleRate, from.Channels), from).Encode(input).ToArray();
        var converter = new AudioFormatConverter(from, to);
        var reader = new AudioFormatConverter(to, to);
        var output = new List<float>();
        var packet = from.SampleRate / 100 * from.BlockAlign;
        for (var start = 0; start < bytes.Length; start += packet)
            output.AddRange(reader.Decode(converter.Encode(converter.Convert(converter.Decode(bytes.AsSpan(start, packet))))));
        return [.. output];
    }

    private static void FormatConversion()
    {
        PcmFormat[] formats =
        [
            PcmFormat.Float32(48000, 2), PcmFormat.Float32(44100, 2), PcmFormat.Float32(96000, 2),
            new(48000, 2, 16, 16, false), new(44100, 2, 24, 24, false), new(48000, 2, 32, 24, false),
        ];
        foreach (var from in formats)
        {
            foreach (var to in formats)
            {
                var output = ConvertSine(from, to, 0.5, 1000);
                RequireNear(output.Length / 2, to.SampleRate, to.SampleRate * 0.001, $"frames of one second from {from} to {to}");

                // Against the same sine made at the target's rate: level, pitch and phase in one number.
                // The edges are left out, where a resampler has only half of its input.
                var expected = Sine(to.SampleRate, 0.5, 1000, 2, to.SampleRate);
                var worst = 0.0;
                for (var i = 2000; i < output.Length - 2000; i++)
                    worst = Math.Max(worst, Math.Abs(output[i] - expected[i]));
                Require(worst < 0.005, $"{from} to {to} is off by {worst:F4}");
            }
        }

        // Channels: one at a time at full scale, so each has to turn up where it belongs.
        var surround = new AudioFormatConverter(PcmFormat.Float32(48000, 8), Stereo);
        (float Left, float Right)[] expectedSides = [(1, 0), (0, 1), (.707f, .707f), (.707f, .707f), (.707f, 0), (0, .707f), (.707f, 0), (0, .707f)];
        for (var channel = 0; channel < 8; channel++)
        {
            var frame = new float[8];
            frame[channel] = 1;
            var sides = surround.Convert(frame);
            Require(sides.Length == 2 && sides[0] == expectedSides[channel].Left && sides[1] == expectedSides[channel].Right,
                $"channel {channel} of 7.1 went to {sides[0]}/{sides[1]}");
        }
        var widened = new AudioFormatConverter(Stereo, PcmFormat.Float32(48000, 6)).Convert(new[] { 0.25f, 0.5f });
        Require(widened.SequenceEqual([0.25f, 0.5f, 0, 0, 0, 0]), "stereo was not kept in the front pair of 5.1");
        var mono = new AudioFormatConverter(PcmFormat.Float32(48000, 1), Stereo).Convert(new[] { 0.25f });
        Require(mono.SequenceEqual([0.25f, 0.25f]), "mono does not play on both sides");

        Console.WriteLine("       format: 36 rate and sample layout pairs, 7.1, 5.1 and mono come out right");
    }

    private static void FormatChangeInCapture()
    {
        // The recording starts on 48 kHz stereo; the headset is 44.1 kHz with 8 channels, all of them at
        // full scale, which is far more than two channels can hold.
        var endpoints = new FakeEndpoints
        {
            Devices = { ["speakers"] = Stereo, ["headset"] = PcmFormat.Float32(44100, 8) },
            MakePacket = format => MemoryMarshal.AsBytes(Enumerable.Repeat(0.9f, format.SampleRate / 100 * format.Channels).ToArray().AsSpan()).ToArray(),
        };
        var capture = new AudioCapture(System.Diagnostics.Stopwatch.StartNew(), 0, "speakers", endpoints, Fast);
        Require(capture.OutputFormat == Stereo, $"the encoder would be built for {capture.OutputFormat}");

        var frames = 0;
        var packets = 0;
        var peak = 0f;
        capture.Sink = (buffer, _) =>
        {
            foreach (var sample in MemoryMarshal.Cast<byte, float>(buffer))
                peak = Math.Max(peak, Math.Abs(sample));
            Interlocked.Add(ref frames, buffer.Length / Stereo.BlockAlign);
            Interlocked.Increment(ref packets);
        };
        capture.Start();
        Require(SpinWait.SpinUntil(() => Volatile.Read(ref packets) > 10, 3000), "no sound before the switch");
        capture.SwitchDevice("headset");
        Require(SpinWait.SpinUntil(() => endpoints.Last.DeviceId == "headset" && endpoints.Opened.First().Disposed, 3000), "the switch did not happen");

        // From here on every packet is the headset's: 441 frames at 44.1 kHz have to come out as 480.
        Volatile.Write(ref frames, 0);
        Volatile.Write(ref packets, 0);
        Require(SpinWait.SpinUntil(() => Volatile.Read(ref packets) > 200, 3000), "no sound after the switch");
        Within(3000, capture.Dispose, "stopping the capture");
        RequireNear(frames / (double)packets, 480, 5, "frames per 10 ms packet of the new device");
        Require(capture.OutputFormat == Stereo, "the output format followed the device");
        Require(peak is > 0.9f and <= 1f, $"the downmix left the capture at {peak}");

        Console.WriteLine("       format: a 44.1 kHz 7.1 device in a 48 kHz stereo recording is converted and limited");
    }

    // ---- Device recovery ---------------------------------------------------------------------------

    private static readonly LoopbackTimings Fast = new(
        [TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(20)],
        TimeSpan.FromMilliseconds(200),
        TimeSpan.FromMilliseconds(100));

    /// <summary>
    /// Behaves like NAudio's WasapiRecorder where it matters: packets and the end of the stream arrive on
    /// its own thread, the end is reported even when it was asked for, and Dispose joins that thread.
    /// </summary>
    private sealed class FakeRecorder(string deviceId, PcmFormat format) : ILoopbackRecorder
    {
        /// <summary>10 ms of silence, unless the test has something to say.</summary>
        public byte[] Packet { get; init; } = new byte[format.SampleRate / 100 * format.BlockAlign];

        private Thread? thread;
        private volatile bool stop;
        private volatile bool end;
        private Exception? failure;

        public string DeviceId => deviceId;
        public PcmFormat Format => format;
        public float? ReadGain() => 1f;
        public bool StartFails { get; init; }
        public bool Stopping => stop;
        public bool Disposed { get; private set; }

        public void Start(LoopbackPacketHandler onPacket, Action<Exception?> onEnded)
        {
            if (StartFails)
                throw new COMException("device in use", unchecked((int)0x8889000A));
            thread = new Thread(() =>
            {
                while (!stop && !end)
                {
                    onPacket(Packet, System.Diagnostics.Stopwatch.GetTimestamp());
                    Thread.Yield();
                }

                // What was already in the device buffer still comes out after a stop.
                for (var i = 0; stop && i < 20; i++)
                    onPacket(Packet, System.Diagnostics.Stopwatch.GetTimestamp());
                onEnded(stop ? null : failure);
            }) { IsBackground = true };
            thread.Start();
        }

        /// <summary>Ends the stream the way a device does: nobody asked.</summary>
        public void Fail(Exception? reason)
        {
            failure = reason;
            end = true;
        }

        public void Dispose()
        {
            stop = true;
            thread?.Join();
            Disposed = true;
        }
    }

    private sealed class FakeEndpoints : ILoopbackEndpoints
    {
        public readonly ConcurrentDictionary<string, PcmFormat> Devices = new();
        public readonly ConcurrentQueue<FakeRecorder> Opened = new();
        public volatile string Default = "speakers";
        public volatile bool StartFails;
        public int Attempts;
        public Func<PcmFormat, byte[]> MakePacket = format => new byte[format.SampleRate / 100 * format.BlockAlign];

        public FakeRecorder Last => Opened.Last();

        public (string Id, bool IsFallback) Resolve(string? target)
        {
            Interlocked.Increment(ref Attempts);
            if (target is not null && Devices.ContainsKey(target))
                return (target, false);
            return Devices.ContainsKey(Default)
                ? (Default, !LoopbackSupervisor.IsDefault(target))
                : throw new COMException("Element not found.", unchecked((int)0x80070490));
        }

        public Action? DefaultChanged;
        public Action? DeviceArrived;

        public IDisposable Watch(Action defaultChanged, Action deviceArrived)
        {
            DefaultChanged = defaultChanged;
            DeviceArrived = deviceArrived;
            return new MemoryStream();
        }

        public ILoopbackRecorder Open(string deviceId, string reason)
        {
            var format = Devices[deviceId];
            var recorder = new FakeRecorder(deviceId, format) { StartFails = StartFails, Packet = MakePacket(format) };
            Opened.Enqueue(recorder);
            return recorder;
        }
    }

    /// <summary>A supervisor over fake devices, and which device the last packet came from.</summary>
    private sealed class Rig : IDisposable
    {
        public readonly FakeEndpoints Endpoints = new();
        public readonly LoopbackSupervisor Supervisor;
        private int packets;
        private volatile bool latePacket;
        private volatile ILoopbackRecorder? source;

        public Rig(string? target = null, params string[] devices)
        {
            foreach (var device in devices)
                Endpoints.Devices[device] = Stereo;
            Supervisor = new LoopbackSupervisor(Endpoints, target, OnPacket, _ => { }, Fast);
            Supervisor.Prepare();
            Supervisor.Start();
        }

        public int Packets => Volatile.Read(ref packets);

        private void OnPacket(ILoopbackRecorder from, ReadOnlySpan<byte> packet, long qpcPosition)
        {
            if (((FakeRecorder)from).Stopping)
                latePacket = true;
            source = from;
            Interlocked.Increment(ref packets);
        }

        /// <summary>Waits for a packet that was delivered after this call, from the given device.</summary>
        public void ExpectSoundFrom(string device, string when)
        {
            source = null;
            Require(SpinWait.SpinUntil(() => source is { } s && s.DeviceId == device, 3000),
                $"no sound from '{device}' {when}; the last packet came from '{source?.DeviceId ?? "nowhere"}'");
        }

        public void Dispose()
        {
            Within(3000, Supervisor.Dispose, "stopping the capture");
            Require(!latePacket, "a packet of a stream that had been replaced got through");
        }
    }

    private static void RecoversFromLostDevice()
    {
        using var rig = new Rig(null, "speakers");
        rig.ExpectSoundFrom("speakers", "at the start");

        // Named errors, an unknown one, and an end with no error at all.
        foreach (var code in new uint[] { 0x88890004, 0x88890026, 0x88890010, 0x80004005, 0 })
        {
            var old = rig.Endpoints.Last;
            old.Fail(code == 0 ? null : new COMException("ended", unchecked((int)code)));
            Require(SpinWait.SpinUntil(() => rig.Endpoints.Last != old, 3000), $"nothing was reopened after 0x{code:X8}");
            rig.ExpectSoundFrom("speakers", $"after 0x{code:X8}");
            Require(SpinWait.SpinUntil(() => old.Disposed, 3000), $"the stream that ended with 0x{code:X8} was not released");
        }

        Console.WriteLine("       device: every way a stream can end is recovered from, without a deadlock");
    }

    private static void RetriesUntilDeviceReturns()
    {
        // No output device at all when the recorder starts.
        using var rig = new Rig();
        Require(SpinWait.SpinUntil(() => rig.Endpoints.Attempts >= 6, 3000), "opening was not retried without a device");
        rig.Endpoints.Devices["speakers"] = Stereo;
        rig.ExpectSoundFrom("speakers", "once a device appeared");

        // A headset that goes away, is listed again before it can be started, and then works.
        rig.Endpoints.Devices.Clear();
        rig.Endpoints.Last.Fail(new COMException("gone", unchecked((int)0x88890004)));
        var before = rig.Endpoints.Attempts;
        Require(SpinWait.SpinUntil(() => rig.Endpoints.Attempts >= before + 6, 3000), "a lost device was not retried");
        rig.Endpoints.StartFails = true;
        rig.Endpoints.Devices["speakers"] = Stereo;
        before = rig.Endpoints.Opened.Count;
        Require(SpinWait.SpinUntil(() => rig.Endpoints.Opened.Count >= before + 4, 3000), "a device that does not start was not retried");
        rig.Endpoints.StartFails = false;
        rig.ExpectSoundFrom("speakers", "once the device worked again");
        Require(rig.Endpoints.Opened.Count(r => !r.Disposed) == 1, "streams that did not start were not released");

        Console.WriteLine("       device: retried until it answers, at the start and after a loss");
    }

    private static void SwitchesDevices()
    {
        using var rig = new Rig("speakers", "speakers", "headset");
        for (var i = 0; i < 25; i++)
        {
            rig.Supervisor.SwitchTo("headset");
            rig.ExpectSoundFrom("headset", "after switching to it");
            rig.Supervisor.SwitchTo("speakers");
            rig.ExpectSoundFrom("speakers", "after switching back");
        }

        // A device that cannot be started must not take the running one down.
        rig.Endpoints.StartFails = true;
        rig.Supervisor.SwitchTo("headset");
        Require(SpinWait.SpinUntil(() => rig.Endpoints.Last.StartFails, 3000), "the switch was not attempted");
        rig.ExpectSoundFrom("speakers", "while the headset does not start");
        rig.Endpoints.StartFails = false;
        rig.ExpectSoundFrom("headset", "once it starts");

        Console.WriteLine("       device: 50 switches under load, a failed one keeps the old device");
    }

    private static void FollowsDefaultDevice()
    {
        using (var rig = new Rig("default", "speakers", "headset", "monitor"))
        {
            rig.ExpectSoundFrom("speakers", "at the start");

            // As Windows reports a headset being plugged in: the default hops over the monitor.
            var opened = rig.Endpoints.Opened.Count;
            foreach (var device in new[] { "monitor", "speakers", "monitor", "headset", "headset" })
            {
                rig.Endpoints.Default = device;
                var started = System.Diagnostics.Stopwatch.GetTimestamp();
                rig.Endpoints.DefaultChanged!();
                Require(System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds < 50, "the notification callback blocked");
                Thread.Sleep(5);
            }
            rig.ExpectSoundFrom("headset", "after it became the default");
            Require(rig.Endpoints.Opened.Count == opened + 1, $"{rig.Endpoints.Opened.Count - opened} devices were opened for one change");

            // Reported, but still the same device.
            rig.Endpoints.DefaultChanged!();
            Thread.Sleep(250);
            Require(rig.Endpoints.Opened.Count == opened + 1, "the same device was reopened");

            // A device that keeps flapping cannot postpone the switch for good.
            rig.Endpoints.Default = "monitor";
            Require(SpinWait.SpinUntil(() =>
            {
                rig.Endpoints.DefaultChanged!();
                Thread.Sleep(10);
                return rig.Endpoints.Last.DeviceId == "monitor";
            }, 3000), "constant notifications kept the switch from happening");
        }

        // Chosen by name: the default is none of its business until the chosen device is gone.
        using (var rig = new Rig("headset", "speakers", "headset", "monitor"))
        {
            rig.ExpectSoundFrom("headset", "at the start");
            rig.Endpoints.Default = "monitor";
            rig.Endpoints.DefaultChanged!();
            rig.Endpoints.DeviceArrived!();
            Thread.Sleep(250);
            Require(rig.Endpoints.Opened.Count == 1, "a chosen device was left because the default changed");

            rig.Endpoints.Devices.TryRemove("headset", out _);
            rig.Endpoints.Last.Fail(new COMException("gone", unchecked((int)0x88890004)));
            rig.ExpectSoundFrom("monitor", "standing in for the unplugged headset");
            rig.Endpoints.Devices["headset"] = Stereo;
            rig.Endpoints.DeviceArrived!();
            rig.ExpectSoundFrom("headset", "after it was plugged in again");
        }

        Console.WriteLine("       device: the default is followed once it settles, a chosen device is kept and returned to");
    }

    private static void StopsWhileBusy()
    {
        var rig = new Rig(null, "speakers");
        rig.ExpectSoundFrom("speakers", "at the start");
        rig.Dispose();
        var packets = rig.Packets;
        Thread.Sleep(20);
        Require(rig.Packets == packets, "packets arrived after Dispose");
        Require(SpinWait.SpinUntil(() => rig.Endpoints.Opened.All(r => r.Disposed), 3000), "a stream outlived Dispose");

        // In the middle of retrying.
        rig = new Rig();
        Require(SpinWait.SpinUntil(() => rig.Endpoints.Attempts >= 3, 3000), "not retrying");
        rig.Dispose();
        var attempts = rig.Endpoints.Attempts;
        Thread.Sleep(60);
        Require(rig.Endpoints.Attempts == attempts, "devices are still being opened after Dispose");

        // Never started: the encoder could not be built.
        var endpoints = new FakeEndpoints { Devices = { ["speakers"] = Stereo } };
        var unused = new LoopbackSupervisor(endpoints, null, (_, _, _) => { }, _ => { }, Fast);
        unused.Prepare();
        Within(3000, unused.Dispose, "stopping a capture that never started");
        Require(endpoints.Last.Disposed, "a prepared stream was not released");

        Console.WriteLine("       device: stops at once while recording, while retrying and before starting");
    }

    // ---- Helpers ----------------------------------------------------------------------------------

    private static void Require(bool condition, string failure)
    {
        if (!condition)
            throw new InvalidOperationException(failure);
    }

    /// <summary>A deadlock must fail the test, not hang it.</summary>
    private static void Within(int milliseconds, Action action, string what)
    {
        var thread = new Thread(() => action()) { IsBackground = true };
        thread.Start();
        Require(thread.Join(milliseconds), $"{what} did not finish within {milliseconds} ms");
    }

    private static void RequireNear(double actual, double expected, double tolerance, string what) =>
        Require(Math.Abs(actual - expected) <= tolerance,
            $"{what} is at {actual:F4}s, expected {expected:F4}s (off by {(actual - expected) * 1000:F1} ms)");
}
#endif
