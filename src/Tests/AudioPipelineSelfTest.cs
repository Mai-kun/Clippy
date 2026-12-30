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

    private static readonly PcmFormat Stereo = PcmFormat.Float32(Rate, 2);

    /// <summary>
    /// Media Foundation is an optional part of Windows Server and of the N editions, and its AAC encoder
    /// comes and goes with it.
    /// </summary>
    private static readonly bool HasAacEncoder = File.Exists(Path.Combine(Environment.SystemDirectory, "mfaacenc.dll"));

    public static void RunAac()
    {
        if (!HasAacEncoder)
            throw new SelfTestSkippedException("this Windows has no Media Foundation AAC encoder");
        EncoderGaps();
        EncoderOverflow();
        RetireEncoder();
        ReplacedPair();
    }

    public static void Run()
    {
        PacketPeaks();
        LimiterLevels();
        GainChanges();
        FormatConversion();
        FormatChangeInCapture();
        UnusualDevices();
        MixesOnTheClock();
        MixesTwoClocks();
        MicrophoneInCapture();
        SeparateMicrophoneInCapture();
        RecoversFromLostDevice();
        RetriesUntilDeviceReturns();
        SwitchesDevices();
        SupersededStartup();
        FollowsDefaultDevice();
        StopsWhileBusy();
    }

    public static void FfmpegPair()
    {
        if (!FfmpegLocator.Present)
            throw new SelfTestSkippedException("FFmpeg is required for the fallback encoder test");
        var folder = Directory.CreateTempSubdirectory("clippy-aac-");
        try
        {
            using var source = new AudioCapture(System.Diagnostics.Stopwatch.StartNew(), null,
                new FakeEndpoints(), new FakeEndpoints(), Fast, Stereo);
            var first = new RingBuffer(2, false);
            var second = new RingBuffer(2, false);
            using var system = new FfmpegAudioEncoder("system.mp4", source, 0, folder.FullName);
            using var mic = new FfmpegAudioEncoder("mic.mp4", source, 0, folder.FullName);
            system.StartDrain(first);
            mic.StartDrain(second);
            var samples = TonePacket();
            for (int i = 0; i < 50; i++)
            {
                system.Write(samples, i * 100000L);
                mic.Write(samples, i * 100000L);
            }
            system.Dispose();
            Require(system.SignalReleased && !mic.SignalReleased, "the wrong wake event was released");
            for (int i = 50; i < 100; i++) mic.Write(samples, i * 100000L);
            mic.Dispose();
            Console.WriteLine($"       FFmpeg AAC frames: {first.Count}/{second.Count}, event released: {mic.SignalReleased}");
            if (first.Count <= 10 || second.Count <= first.Count)
                foreach (var file in folder.GetFiles())
                    Console.WriteLine(string.Join(Environment.NewLine, File.ReadLines(file.FullName).TakeLast(8)));
            Require(mic.SignalReleased && first.Count > 10 && second.Count > first.Count,
                "paired FFmpeg fallback did not drain and release both streams");

            var pictures = new RingBuffer(2, true);
            using var video = FfmpegVideoEncoder.StartWithFallback("video.mp4", 64, 64, 30, "libx264", 3, folder.FullName);
            video.StartDrain(pictures);
            var pixels = new byte[64 * 64 * 4];
            for (int i = 0; i < 10; i++) video.Write(pixels, i / 30d);
            video.Dispose();
            Require(video.Format is not null && pictures.Count >= 10, "raw video fallback failed to drain");
        }
        finally { folder.Delete(true); }
    }

    private static void PacketPeaks()
    {
        var lanes = System.Numerics.Vector<float>.Count;
        var packet = new float[3 * lanes + 1];
        for (var length = 0; length <= packet.Length; length++)
        {
            var samples = packet.AsSpan(0, length);
            samples.Clear();
            Require(AudioCapture.Peak(samples) == 0, "nonzero peak in silence");
            for (var i = 0; i < length; i++)
            {
                samples[i] = -1.25f;
                Require(AudioCapture.Peak(samples) == 1.25f, "lost a negative peak or clipped it");
                samples[i] = 0.5f;
            }
        }
        packet[0] = float.PositiveInfinity;
        Require(float.IsPositiveInfinity(AudioCapture.Peak(packet)), "lost infinite peak");
        packet[0] = float.NaN;
        Require(float.IsNaN(AudioCapture.Peak(packet)), "peak must propagate NaN like Math.Max");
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

    private static void RetireEncoder()
    {
        var tone = TonePacket();
        for (int i = 0; i < 30; i++)
        {
            double start = 5 + i * 10;
            using var encoder = MfAudioEncoder.Start(Stereo, 0);
            var ring = new RingBuffer(2, isVideo: false);
            encoder.StartDrain(ring);
            for (int packet = 0; packet < 25; packet++)
                encoder.Write(tone, Position(start + packet * PacketSeconds));
            encoder.Dispose();
            Require(encoder.NativeResourcesReleased, "retired AAC generation kept its activation or transform");
            var packets = ring.Packets;
            Require(packets.Count >= 8, "retired AAC generation did not drain its tone");
            RequireNear(packets.First(p => !IsSilent(p)).CaptureClockSeconds, start, 3 * FrameSeconds,
                $"tone onset in AAC generation {i}");
            for (int j = 0; j < packets.Count; j++)
                RequireNear(packets[j].CaptureClockSeconds, start + j * FrameSeconds, 0.001,
                    $"AAC generation {i} frame {j}");
            ring.Clear();
            encoder.Write(tone, Position(start + 1));
            Require(encoder.QueuedPackets == 0 && ring.Count == 0, "retired AAC encoder accepted a late packet");
        }
        Console.WriteLine("       encoder: 30 AAC generations drained, released and restarted with continuous tone timestamps");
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
        var capture = new AudioCapture(System.Diagnostics.Stopwatch.StartNew(), "speakers", endpoints, new FakeEndpoints(), Fast);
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

    private static void UnusualDevices()
    {
        PcmFormat[] taken = [Stereo, PcmFormat.Float32(44100, 8), new(48000, 2, 16, 16, false), new(44100, 2, 24, 24, false), new(48000, 2, 32, 24, false)];
        PcmFormat[] converted = [PcmFormat.Float32(96000, 2), PcmFormat.Float32(192000, 8), new(32000, 1, 16, 16, false), new(48000, 2, 32, 32, false)];
        foreach (var device in taken.Concat(converted))
        {
            var endpoints = new FakeEndpoints { Devices = { ["speakers"] = device } };
            using var capture = new AudioCapture(System.Diagnostics.Stopwatch.StartNew(), null, endpoints, new FakeEndpoints(), Fast);
            var expected = taken.Contains(device) ? device : Stereo;
            Require(capture.OutputFormat == expected, $"{device} is recorded as {capture.OutputFormat} instead of {expected}");

            // The encoder has to agree, and the bytes it gets have to be in that format.
            if (HasAacEncoder)
                using (MfAudioEncoder.Start(capture.OutputFormat, 0)) { }
            long bytes = 0;
            var packets = 0;
            capture.Sink = (buffer, _) =>
            {
                Interlocked.Add(ref bytes, buffer.Length);
                Interlocked.Increment(ref packets);
            };
            capture.Start();
            Require(SpinWait.SpinUntil(() => Volatile.Read(ref packets) > 200, 3000), $"no sound from {device}");
            Within(3000, capture.Dispose, "stopping the capture");
            RequireNear(bytes / (double)packets / expected.BlockAlign, expected.SampleRate / 100.0, 5, $"frames per 10 ms packet of {device}");
        }

        Console.WriteLine("       format: devices at 96 kHz, 192 kHz, 32 kHz and in 32-bit integers are recorded in 48 kHz stereo");
    }

    /// <summary>
    /// After an encoder failed, it and the capture are replaced. By then the device can be another one, but
    /// the sound goes on in the same history, and one track holds only one sample rate.
    /// </summary>
    private static void ReplacedPair()
    {
        var before = PcmFormat.Float32(44100, 2);
        var endpoints = new FakeEndpoints { Devices = { ["speakers"] = PcmFormat.Float32(96000, 8) } };
        using var capture = new AudioCapture(System.Diagnostics.Stopwatch.StartNew(), null, endpoints, new FakeEndpoints(), Fast, before);
        Require(capture.OutputFormat == before, $"the second capture delivers {capture.OutputFormat} after {before}");
        long bytes = 0;
        var packets = 0;
        capture.Sink = (buffer, _) =>
        {
            Interlocked.Add(ref bytes, buffer.Length);
            Interlocked.Increment(ref packets);
        };
        capture.Start();
        Require(SpinWait.SpinUntil(() => Volatile.Read(ref packets) > 200, 3000), "no sound from the second capture");
        Within(3000, capture.Dispose, "stopping the capture");
        RequireNear(bytes / (double)packets / before.BlockAlign, before.SampleRate / 100.0, 5, "frames per 10 ms packet");

        var tone = TonePacket();
        var ring = new RingBuffer(double.MaxValue, isVideo: false);
        var clock = 5.0;
        for (var part = 0; part < 2; part++, clock += 20)
        {
            IAudioEncoder encoder = MfAudioEncoder.Start(Stereo, 0);
            encoder.StartDrain(ring);
            if (part > 0)
                encoder.Write([], Position(ring.NewestSeconds + FrameSeconds));
            for (var i = 0; i < 100; i++, clock += PacketSeconds)
                encoder.Write(tone, Position(clock));
            Require(!encoder.Failed, "a working encoder says that it failed");
            encoder.Dispose();
            Require(encoder.Failed, "an encoder that is gone says that it works");
            RequireNear(ring.NewestSeconds, clock, 6 * FrameSeconds, $"newest AAC frame of encoder {part + 1}");
        }

        var times = ring.Packets.Select(p => p.CaptureClockSeconds).ToList();
        foreach (var (time, next) in times.Zip(times.Skip(1)))
            RequireNear(next - time, FrameSeconds, 0.001, "from one AAC frame to the next");
        Console.WriteLine("       encoder: a second one goes on where the first ended, in the same format on another device");
    }

    // ---- Microphone and Discord --------------------------------------------------------------------

    /// <summary>A mixer, and everything it handed out on one time axis that starts at 0 s.</summary>
    private sealed class MixRig
    {
        private static readonly long Start = Position(1000);
        public readonly AudioMixer Mixer;
        public readonly List<(double Seconds, int Frames)> Pieces = [];
        public readonly float[] Heard = new float[Rate * 700];

        public MixRig() => Mixer = new AudioMixer(Rate, 1, Start, (samples, position) =>
        {
            var at = (int)Math.Round((position - Start) / 1e7 * Rate);
            Pieces.Add((at / (double)Rate, samples.Length));
            samples.CopyTo(Heard.AsSpan(at));
        });

        public void Add(int input, float level, double seconds, int frames = PacketFrames) =>
            Mixer.Add(input, Enumerable.Repeat(level, frames).ToArray(), Start + Position(seconds));

        public float At(double seconds) => Heard[(int)(seconds * Rate)];

        public double End => Pieces.Count == 0 ? 0 : Pieces[^1].Seconds + (Pieces[^1].Frames / (double)Rate);

        public void RequireInOrder()
        {
            foreach (var (piece, next) in Pieces.Zip(Pieces.Skip(1)))
                Require(next.Seconds >= piece.Seconds + (piece.Frames / (double)Rate) - 1e-9, $"what was mixed for {next.Seconds:F3} s overlaps what came before");
        }
    }

    private static void MixesOnTheClock()
    {
        var rig = new MixRig();
        // Both inputs, stamped with some jitter and the microphone 20 ms behind.
        for (var i = 0; i < 200; i++)
        {
            rig.Add(AudioMixer.System, 0.25f, (i * PacketSeconds) + (i % 3 * 0.001));
            if (i >= 2)
                rig.Add(AudioMixer.Microphone, 0.5f, ((i - 2) * PacketSeconds) + (i % 2 * 0.002));
        }
        Require(rig.Heard.AsSpan(0, (int)(1.9 * Rate)).IndexOfAnyExcept(0.75f) < 0, $"the sum has a hole or a seam");
        RequireNear(rig.End, 1.98, 0.001, "end of the mix while both inputs run");

        // The system falls silent: the voice goes on, a fixed time behind.
        for (var i = 198; i < 400; i++)
            rig.Add(AudioMixer.Microphone, 0.5f, i * PacketSeconds);
        Require((rig.At(1.99), rig.At(2.5), rig.At(3.7)) == (0.75f, 0.5f, 0.5f), "the voice is wrong once the system is silent");
        RequireNear(rig.End, 4 - AudioMixer.MaxWaitSeconds, 0.001, "end of the mix with the voice alone");

        // It plays again, and its packets are placed by their time although earlier ones are missing.
        for (var i = 390; i < 600; i++)
        {
            rig.Add(AudioMixer.System, 0.25f, i * PacketSeconds);
            if (i >= 400)
                rig.Add(AudioMixer.Microphone, 0.5f, i * PacketSeconds);
        }
        Require((rig.At(3.89), rig.At(3.91), rig.At(5.9)) == (0.5f, 0.75f, 0.75f), "the system sound came back at the wrong time");

        // Then nothing at all for five minutes: a pause, not five minutes of zeros.
        var pieces = rig.Pieces.Count;
        rig.Add(AudioMixer.Microphone, 0.5f, 300);
        rig.Add(AudioMixer.System, 0.25f, 300);
        rig.Mixer.Flush();
        Require(rig.Pieces.Skip(pieces).Sum(p => p.Frames) <= PacketFrames, "a long pause was filled with silence");
        Require(rig.At(300.005) == 0.75f, "the sound after a long pause is at the wrong time");
        rig.RequireInOrder();

        // Sound from before the mixer took over has been recorded already.
        rig = new MixRig();
        rig.Add(AudioMixer.Microphone, 0.5f, -0.015);
        rig.Add(AudioMixer.Microphone, 0.5f, -0.005);
        rig.Mixer.Flush();
        Require(rig.Pieces is [{ Seconds: 0, Frames: PacketFrames / 2 }], "sound was recorded a second time when the mixer took over");

        Console.WriteLine("       mixer: both inputs in place through jitter, pauses and a late start");
    }

    /// <summary>
    /// Ten minutes with a microphone whose clock is 100 ppm slow. Without a correction it ends 60 ms late,
    /// or with a hole every few minutes.
    /// </summary>
    private static void MixesTwoClocks()
    {
        foreach (var ppm in new[] { -100, 100 })
        {
            var rig = new MixRig();
            for (var i = 0; i < 60_000; i++)
            {
                rig.Add(AudioMixer.System, 0, i * PacketSeconds);
                // A step in the middle of every tenth second marks the time in the voice.
                var seconds = i * PacketSeconds * (1 + (ppm * 1e-6));
                rig.Add(AudioMixer.Microphone, seconds % 10 < 5 ? 0.25f : 0.5f, seconds);
            }
            for (var mark = 5; mark < 595; mark += 10)
            {
                var from = (int)((mark - 0.05) * Rate);
                var at = from + rig.Heard.AsSpan(from, Rate / 10).IndexOfAnyExceptInRange(0.2f, 0.3f);
                RequireNear(at / (double)Rate, mark, 0.015, $"a mark at {mark} s with a clock {ppm} ppm off");
            }
            Require(rig.Heard.AsSpan(0, 590 * Rate).IndexOf(0f) < 0, $"a clock {ppm} ppm off tears holes into the voice");
            rig.RequireInOrder();
        }
        Console.WriteLine("       mixer: a clock 100 ppm off stays in place for ten minutes, without a hole");
    }

    private static byte[] Level(PcmFormat format, float level) =>
        MemoryMarshal.AsBytes(Enumerable.Repeat(level, format.SampleRate / 100 * format.Channels).ToArray().AsSpan()).ToArray();

    private static void MicrophoneInCapture()
    {
        var outputs = new FakeEndpoints { Devices = { ["speakers"] = Stereo }, Paced = true, MakePacket = f => Level(f, 0.25f) };
        var microphones = new FakeEndpoints
        {
            Devices = { ["speakers"] = PcmFormat.Float32(Rate, 1), ["headset"] = PcmFormat.Float32(16000, 1) },
            Paced = true,
            MakePacket = f => Level(f, 0.5f),
        };
        using var capture = new AudioCapture(System.Diagnostics.Stopwatch.StartNew(), null, outputs, microphones, Fast);
        var level = 0f;
        var until = 0L;
        var overlap = 0L;
        capture.Sink = (buffer, position) =>
        {
            var samples = MemoryMarshal.Cast<byte, float>(buffer);
            if (samples.IsEmpty)
                return;
            // Stamps of the straight path jitter by a little; the timeline of the encoder is made for that.
            overlap = Math.Max(overlap, until - position);
            until = position + (samples.Length / 2 * 10_000_000L / Rate);
            Volatile.Write(ref level, samples[^1]);
        };
        void Expect(float wanted, string when) => Require(
            SpinWait.SpinUntil(() => Math.Abs(Volatile.Read(ref level) - wanted) < 0.01f, 3000), $"the level is {level} instead of {wanted} {when}");

        var config = new ClippyConfig();
        capture.Start();
        capture.ApplySettings(config);
        Expect(0.25f, "without a microphone");
        Require(microphones.Attempts == 0, "the microphone was opened although it is off");

        for (var i = 0; i < 3; i++)
        {
            config.RecordMicrophone = true;
            capture.ApplySettings(config);
            Expect(0.75f, "with a microphone");
            config.RecordMicrophone = false;
            Within(3000, () => capture.ApplySettings(config), "switching the microphone off");
            Expect(0.25f, "after the microphone was switched off");
            Require(microphones.Opened.All(m => m.Disposed), "the microphone is still open after it was switched off");
        }

        config.RecordMicrophone = true;
        capture.ApplySettings(config);
        config.MicrophoneDevice = "headset";
        capture.ApplySettings(config);
        Require(SpinWait.SpinUntil(() => microphones.Last.DeviceId == "headset", 3000), "the other microphone was not opened");
        Expect(0.75f, "with a 16 kHz microphone");

        microphones.Devices.Clear();
        microphones.Last.Fail(new COMException("gone", unchecked((int)0x88890004)));
        Expect(0.25f, "after the microphone was unplugged");
        microphones.Devices["headset"] = PcmFormat.Float32(16000, 1);
        Expect(0.75f, "after it was plugged in again");

        // Loopback says nothing while nothing plays, and the voice is recorded all the same.
        outputs.Devices.Clear();
        outputs.Last.Fail(null);
        Expect(0.5f, "without system sound");

        Within(3000, capture.Dispose, "stopping the capture");
        Require(overlap < 200_000, $"the sound handed to the encoder overlaps by {overlap / 10_000.0:F1} ms");
        Require(microphones.Opened.All(m => m.Disposed), "the microphone outlived the capture");
        Console.WriteLine("       microphone: switched, changed, unplugged and alone, always at the right level");
    }

    private static void SeparateMicrophoneInCapture()
    {
        LoopbackPacketHandler? system = null, voice = null;
        var mono = PcmFormat.Float32(16000, 1);
        var outputs = new FakeEndpoints
        {
            Devices = { ["speakers"] = Stereo },
            OnStart = send => Volatile.Write(ref system, send),
        };
        var microphones = new FakeEndpoints
        {
            Devices = { ["speakers"] = mono },
            OnStart = send => Volatile.Write(ref voice, send),
        };
        var heard = new List<(long Time, float Peak)>();
        var spoken = new List<(long Time, float Peak)>();
        static float Peak(ReadOnlySpan<byte> packet) => AudioCapture.Peak(MemoryMarshal.Cast<byte, float>(packet));
        using var capture = new AudioCapture(System.Diagnostics.Stopwatch.StartNew(), null, outputs, microphones, Fast)
        {
            SeparateAudioTracks = true,
            Sink = (packet, time) => heard.Add((time, Peak(packet))),
            MicrophoneSink = (packet, time) => spoken.Add((time, Peak(packet))),
        };
        // A pending change back to Mixed must not take effect when the tray changes the microphone.
        var config = new ClippyConfig { RecordMicrophone = true, AudioMode = "mixed" };
        capture.Start();
        capture.ApplySettings(config);
        Require(SpinWait.SpinUntil(() => Volatile.Read(ref system) != null && Volatile.Read(ref voice) != null, 3000),
            "independent audio sources did not start");
        var start = Position(System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency - 1);
        var later = start + Position(0.25);
        voice!(Level(mono, 2f), later);
        system!(Level(Stereo, 0.25f), start);
        Require(spoken.Count == 1 && spoken[0].Time == later && spoken[0].Peak is > 0.99f and <= 1f,
            "resampled microphone lost its timestamp or limiter");
        Require(heard.Count == 1 && heard[0] == (start, 0.25f), "microphone changed the loopback samples or clock");

        var savedSink = capture.Sink;
        capture.Sink = null;
        voice(Level(mono, 0.5f), later + Position(PacketSeconds));
        Require(spoken.Count == 2, "microphone depended on the system encoder");
        capture.MicrophoneSink = null;
        capture.Sink = savedSink;
        voice(Level(mono, 0.5f), later + Position(2 * PacketSeconds));
        system(Level(Stereo, 0f), later);
        Require(heard.Count == 2 && heard[1] == (later, 0f) && spoken.Count == 2,
            "microphone reached loopback or a retired encoder");
        config.RecordMicrophone = false;
        capture.ApplySettings(config);
        Require(microphones.Last.Disposed && !outputs.Last.Disposed, "switching off the microphone affected system capture");
    }

    // Audio may arrive on the capture thread before Start returns. Force that ordering, with
    // contiguous timestamps, so any gap here is the recorder's rather than the device's.
    internal static void DiscordStartupPackets()
    {
        var surround = PcmFormat.Float32(Rate, 8);
        var start = Position(System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency - 1);
        long At(int i) => start + Position(i * PacketSeconds);
        LoopbackPacketHandler? send = null;
        var outputs = new FakeEndpoints
        {
            Devices = { ["speakers"] = surround },
            OnStart = callback => Volatile.Write(ref send, callback),
        };
        var tone = TonePacket();
        using var filter = new DiscordFilter(outputs, false, () => 20, (_, id) => new FakeRecorder(id, Stereo)
        {
            OnStart = callback =>
            {
                for (int i = 1; i <= 5; i++)
                    callback(tone, At(i));
                Volatile.Write(ref send, callback);
            },
        }, _ => { }, Timeout.InfiniteTimeSpan);
        using var capture = new AudioCapture(System.Diagnostics.Stopwatch.StartNew(), null, filter, new FakeEndpoints(), Fast);
        var heard = new List<(long Time, byte[] Data)>();
        capture.Sink = (packet, time) => heard.Add((time, packet.ToArray()));
        capture.Start();

        void SendWhenReady(byte[] packet, long time)
        {
            Require(SpinWait.SpinUntil(() => Volatile.Read(ref send) is not null, 3000), "source never started");
            var before = heard.Count;
            Require(SpinWait.SpinUntil(() =>
            {
                send!(packet, time);
                return heard.Count > before;
            }, 3000), "source did not deliver after Start");
        }

        SendWhenReady(Level(surround, 0.25f), At(0));
        Volatile.Write(ref send, null);
        capture.ApplySettings(new ClippyConfig { IgnoreDiscord = true });
        SendWhenReady(tone, At(6));
        var timeline = new AudioTimeline(Rate);
        var padding = heard.Sum(p => timeline.Place((p.Time - start) / 1e7, PacketFrames).SilenceFrames);
        Console.WriteLine($"       discord: {heard.Count - 2}/5 startup packets delivered, {padding} frames padded ({padding * 1000.0 / Rate:F1} ms)");
        Require(heard.Count == 7 && padding == 0, "source switch lost or duplicated startup audio");
        var widened = new AudioFormatConverter(Stereo, surround);
        var expected = widened.Encode(widened.Convert(widened.Decode(tone))).ToArray();
        for (int i = 1; i <= 6; i++)
            Require(heard[i].Time == At(i) && heard[i].Data.AsSpan().SequenceEqual(expected), $"filtered packet {i} changed");
    }

    // Hold the worker inside Open. A callback from the previous source can still arrive there,
    // and Discord can restart again before the first activation returns.
    private static void DiscordDuringActivation()
    {
        using var opening = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        LoopbackPacketHandler? endpoint = null, filtered = null;
        var outputs = new FakeEndpoints
        {
            Devices = { ["speakers"] = Stereo },
            OnStart = send => Volatile.Write(ref endpoint, send),
        };
        var pid = 0;
        var accepted = 0;
        var tone = TonePacket();
        FakeRecorder? stale = null;
        using var filter = new DiscordFilter(outputs, true, () => Volatile.Read(ref pid) switch
        {
            0 => null,
            -1 => throw new System.ComponentModel.Win32Exception(5),
            var id => (uint)id,
        }, (id, name) =>
        {
            if (id == 20)
            {
                opening.Set();
                if (!resume.Wait(5000)) throw new TimeoutException();
                return stale = new FakeRecorder(name, Stereo) { OnStart = send => send(tone, 1) };
            }
            return new FakeRecorder(name, Stereo) { OnStart = send => Volatile.Write(ref filtered, send) };
        }, _ => { }, Timeout.InfiniteTimeSpan);
        using var supervisor = new LoopbackSupervisor(filter, null, (_, _, _) => Interlocked.Increment(ref accepted), _ => { }, Fast);
        supervisor.Start();
        Require(SpinWait.SpinUntil(() =>
        {
            Volatile.Read(ref endpoint)?.Invoke(tone, 1);
            return Volatile.Read(ref accepted) == 1;
        }, 3000), "no initial endpoint packet");
        Volatile.Write(ref pid, 20);
        supervisor.Refresh("Discord started");
        try
        {
            Require(opening.Wait(3000), "activation never began");
            endpoint!(tone, 2);
            Require(accepted == 1, "unfiltered packet during activation");
            Volatile.Write(ref pid, 90);
            filter.Resolve(null); // The next process snapshot precedes completion of the previous Open.
            supervisor.Refresh("Discord restarted");
        }
        finally { resume.Set(); }
        Require(SpinWait.SpinUntil(() => Volatile.Read(ref filtered) is not null && stale is { Disposed: true }, 3000),
            "superseded activation was not retired");
        Require(accepted == 1, "previous process tree supplied audio");
        Require(SpinWait.SpinUntil(() =>
        {
            filtered!(tone, 3);
            return Volatile.Read(ref accepted) == 2;
        }, 3000), "replacement never delivered");
        Volatile.Write(ref pid, -1);
        try { filter.Resolve(null); }
        catch (System.ComponentModel.Win32Exception) { }
        filtered!(tone, 4);
        Require(accepted == 2, "a failed process scan allowed stale audio");
    }

    private static void DiscordAfterPrepare()
    {
        var outputs = new FakeEndpoints { Devices = { ["speakers"] = Stereo } };
        int attempts = 0, warnings = 0;
        var active = false;
        using var filter = new DiscordFilter(outputs, true, () => Volatile.Read(ref active) ? 20u : null,
            (_, _) =>
            {
                Interlocked.Increment(ref attempts);
                throw new COMException("activation refused");
            }, message =>
            {
                if (message.Contains("suspended")) Interlocked.Increment(ref warnings);
            }, Timeout.InfiniteTimeSpan);
        using var supervisor = new LoopbackSupervisor(filter, null, (_, _, _) => { }, _ => { }, Fast);
        Require(supervisor.Prepare() is not null, "failed to prepare endpoint");
        Volatile.Write(ref active, true);
        supervisor.Start();
        Require(SpinWait.SpinUntil(() => Volatile.Read(ref attempts) >= 3, 3000), "failed open was not retried");
        Require(outputs.Opened.Count == 1 && outputs.Last.Disposed, "unused endpoint survived failed activation");
        Require(Volatile.Read(ref warnings) == 1, "expected one warning for an exclusion outage");
    }

    private static void DiscordEndsBeforeAudio()
    {
        var warnings = 0;
        var opened = new ConcurrentQueue<FakeRecorder>();
        using var filter = new DiscordFilter(new FakeEndpoints(), true, () => 20, (_, id) =>
        {
            var stream = new FakeRecorder(id, Stereo) { OnStart = _ => { } };
            opened.Enqueue(stream);
            return stream;
        }, message =>
        {
            if (message.Contains("suspended")) Interlocked.Increment(ref warnings);
        }, Timeout.InfiniteTimeSpan);
        using var supervisor = new LoopbackSupervisor(filter, null, (_, _, _) => { }, _ => { }, Fast);
        supervisor.Start();
        for (int i = 0; i < 2; i++)
        {
            Require(SpinWait.SpinUntil(() => opened.LastOrDefault()?.EndWithoutAudio is not null, 3000),
                "filtered source did not start");
            var ended = opened.Last();
            ended.EndWithoutAudio!(new COMException("device lost"));
            Require(SpinWait.SpinUntil(() => ended.Disposed && opened.Last() != ended, 3000), "failed stream was not replaced");
        }
        Require(Volatile.Read(ref warnings) == 1, "asynchronous failures must report one outage");
    }

    // Keep callbacks after retirement, as an endpoint can still have packets in flight.
    // An unavailable exclusion stream must silence only the system track.
    private static void SeparateDiscordRecovery()
    {
        LoopbackPacketHandler? ordinary = null, filtered = null, voice = null;
        var outputs = new FakeEndpoints
        {
            Devices = { ["speakers"] = Stereo },
            OnStart = send => Volatile.Write(ref ordinary, send),
        };
        var microphones = new FakeEndpoints
        {
            Devices = { ["speakers"] = Stereo },
            OnStart = send => Volatile.Write(ref voice, send),
        };
        var attempts = new ConcurrentQueue<FakeRecorder>();
        var refuse = true;
        using var filter = new DiscordFilter(outputs, false, () => 20, (_, id) =>
        {
            var stream = new FakeRecorder(id, Stereo)
            {
                StartFails = Volatile.Read(ref refuse),
                OnStart = send => Volatile.Write(ref filtered, send),
            };
            attempts.Enqueue(stream);
            return stream;
        }, _ => { }, Timeout.InfiniteTimeSpan);
        var system = new List<float>();
        var mic = new List<float>();
        using var capture = new AudioCapture(System.Diagnostics.Stopwatch.StartNew(), null, filter, microphones, Fast)
        {
            SeparateAudioTracks = true,
            Sink = (packet, _) => system.Add(AudioCapture.Peak(MemoryMarshal.Cast<byte, float>(packet))),
            MicrophoneSink = (packet, _) => mic.Add(AudioCapture.Peak(MemoryMarshal.Cast<byte, float>(packet))),
        };
        var config = new ClippyConfig { RecordMicrophone = true, IgnoreDiscord = false };
        capture.Start();
        capture.ApplySettings(config);
        Require(SpinWait.SpinUntil(() => Volatile.Read(ref ordinary) != null && Volatile.Read(ref voice) != null, 3000),
            "independent sources did not start before exclusion");
        var start = Position(System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency - 1);
        var previous = ordinary!;
        previous(Level(Stereo, 0.125f), start);
        config.IgnoreDiscord = true;
        capture.ApplySettings(config);
        previous(Level(Stereo, 0.75f), start + Position(PacketSeconds));
        Require(SpinWait.SpinUntil(() => attempts.Count(r => r.StartFails && r.Disposed) >= 2, 3000),
            "system exclusion failed to retry");
        previous(Level(Stereo, 0.75f), start + Position(2 * PacketSeconds));
        voice!(Level(Stereo, 0.5f), start + Position(2 * PacketSeconds));
        Require(system is [0.125f] && mic is [0.5f] && outputs.Last.Disposed,
            "an exclusion failure leaked loopback or silenced the microphone");

        Volatile.Write(ref refuse, false);
        Require(SpinWait.SpinUntil(() => Volatile.Read(ref filtered) != null, 3000), "system exclusion did not recover");
        previous(Level(Stereo, 0.75f), start + Position(3 * PacketSeconds));
        filtered!(Level(Stereo, 0.25f), start + Position(3 * PacketSeconds));
        voice(Level(Stereo, 0.5f), start + Position(3 * PacketSeconds));
        capture.Dispose();
        filtered(Level(Stereo, 0.75f), start + Position(4 * PacketSeconds));
        voice(Level(Stereo, 0.75f), start + Position(4 * PacketSeconds));
        Require(system is [0.125f, 0.25f] && mic is [0.5f, 0.5f] &&
            microphones.Opened.Count == 1 && microphones.Last.Disposed && attempts.All(r => r.Disposed),
            "exclusion recovery changed the microphone, accepted stale audio or leaked a stream");
    }

    internal static void DiscordIsLeftOut()
    {
        // The format probe prepared an ordinary endpoint before the user enabled
        // exclusion. Reconciliation must retire it before synchronous startup.
        var unfiltered = false;
        var prepared = new FakeEndpoints { Devices = { ["speakers"] = Stereo }, OnStart = _ => unfiltered = true };
        using (var started = new ManualResetEventSlim())
        using (var filterAtStart = new DiscordFilter(prepared, false, () => 20,
            (_, id) => new FakeRecorder(id, Stereo) { OnStart = _ => started.Set() },
            _ => { }, Timeout.InfiniteTimeSpan))
        using (var first = new AudioCapture(System.Diagnostics.Stopwatch.StartNew(), null,
            filterAtStart, new FakeEndpoints(), Fast))
        {
            first.ApplySettings(new ClippyConfig { IgnoreDiscord = true });
            first.Start();
            Require(started.Wait(3000) && !unfiltered, "unfiltered startup after enabling exclusion");
        }
        DiscordDuringActivation();
        DiscordAfterPrepare();
        DiscordEndsBeforeAudio();
        SeparateDiscordRecovery();
        DiscordFilter.ProcessEntry[] processes =
        [
            new(30, 20, "Discord.exe"), new(20, 7, "Discord.exe"), new(40, 20, "discord.exe"),
            new(5, 1, "DiscordPTB.exe"), new(3, 1, "DiscordSystemHelper.exe"),
        ];
        Require(DiscordFilter.FindRoot(processes) == 20, "the first process of Discord was not found");
        Require(DiscordFilter.FindRoot(processes[3..]) == 5, "Discord PTB was not found");
        Require(DiscordFilter.FindRoot(processes[4..]) is null, "a helper was taken for Discord");

        var running = 0;
        var opened = new ConcurrentQueue<FakeRecorder>();
        var fails = false;
        var outputs = new FakeEndpoints { Devices = { ["speakers"] = Stereo, ["headset"] = Stereo } };
        using var filter = new DiscordFilter(outputs, true, () => Volatile.Read(ref running) switch { 0 => null, var pid => (uint)pid }, (process, id) =>
        {
            var recorder = new FakeRecorder(id, Stereo) { StartFails = Volatile.Read(ref fails) };
            opened.Enqueue(recorder);
            return recorder;
        }, _ => { }, TimeSpan.FromMilliseconds(5));
        using var capture = new AudioCapture(System.Diagnostics.Stopwatch.StartNew(), "headset", filter, new FakeEndpoints(), Fast);
        var config = new ClippyConfig { IgnoreDiscord = true };
        capture.Start();
        capture.ApplySettings(config);

        // Whatever is recorded now: the newest stream that has not been released, of either kind.
        void Expect(string id, string when) => Require(
            SpinWait.SpinUntil(() => outputs.Opened.Concat(opened).Where(r => !r.Disposed).Select(r => r.DeviceId).ToList() is [var only] && only == id, 3000),
            $"'{id}' is not what is recorded {when}");

        Expect("headset", "without Discord");
        Volatile.Write(ref running, 20);
        Expect("everything but process 20", "once Discord runs");
        Volatile.Write(ref running, 90);
        Expect("everything but process 90", "after Discord was restarted");
        outputs.DefaultChanged!();
        Thread.Sleep(150);
        Expect("everything but process 90", "after the default device changed");

        config.IgnoreDiscord = false;
        capture.ApplySettings(config);
        Expect("headset", "after the switch was turned off");
        config.IgnoreDiscord = true;
        capture.ApplySettings(config);
        Expect("everything but process 90", "after it was turned on again");
        Volatile.Write(ref running, 0);
        Expect("headset", "after Discord was closed");

        // A chosen device that is gone must not keep the stream without Discord alive.
        Volatile.Write(ref running, 91);
        Expect("everything but process 91", "with Discord again");
        outputs.Devices.TryRemove("headset", out _);
        config.IgnoreDiscord = false;
        capture.ApplySettings(config);
        Expect("speakers", "in place of the missing device");

        // Even repeated refusals must not bring back unfiltered system audio.
        Volatile.Write(ref fails, true);
        config.IgnoreDiscord = true;
        capture.ApplySettings(config);
        var retried = SpinWait.SpinUntil(() => opened.Count(r => r.StartFails && r.Disposed) >= 6, 3000);
        Console.WriteLine($"       discord: {opened.Count(r => r.StartFails)} failed starts, {outputs.Opened.Count(r => !r.Disposed)} unfiltered endpoints active");
        Require(retried, "Discord exclusion stopped retrying after repeated failures");
        Require(outputs.Opened.All(r => r.Disposed), "an unfiltered source remained active during exclusion failure");
        Volatile.Write(ref fails, false);
        Require(SpinWait.SpinUntil(() => opened.Any(r => !r.StartFails && !r.Disposed), 3000), "filter did not recover");
        Expect("everything but process 91", "after automatic recovery");
        Within(3000, capture.Dispose, "stopping the capture");
        Require(opened.All(r => r.Disposed), "a stream without Discord was not released");
        Console.WriteLine("       discord: left out while it runs, found again after a restart, the device is used otherwise");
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

        /// <summary>A packet every 10 ms like a device, for a test in which time matters.</summary>
        public bool Paced { get; init; }
        public Action<LoopbackPacketHandler>? OnStart { get; init; }

        private Thread? thread;
        private volatile bool stop;
        private volatile bool end;
        private Exception? failure;

        public string DeviceId => deviceId;
        public PcmFormat Format => format;
        public float? ReadGain() => 1f;
        public bool StartFails { get; init; }
        public bool Stopping => stop;
        public volatile bool Disposed;
        public volatile Action<Exception?>? EndWithoutAudio;

        public void Start(LoopbackPacketHandler onPacket, Action<Exception?> onEnded)
        {
            if (StartFails)
                throw new COMException("device in use", unchecked((int)0x8889000A));
            if (OnStart is not null)
            {
                OnStart(onPacket);
                EndWithoutAudio = onEnded;
                return;
            }
            thread = new Thread(() =>
            {
                var next = System.Diagnostics.Stopwatch.GetTimestamp();
                while (!stop && !end)
                {
                    if (!Paced)
                    {
                        onPacket(Packet, System.Diagnostics.Stopwatch.GetTimestamp());
                        Thread.Yield();
                    }
                    else if (System.Diagnostics.Stopwatch.GetTimestamp() < next)
                    {
                        Thread.Sleep(1);
                    }
                    else
                    {
                        onPacket(Packet, next - (System.Diagnostics.Stopwatch.Frequency / 100));
                        next += System.Diagnostics.Stopwatch.Frequency / 100;
                    }
                }

                // What was already in the device buffer still comes out after a stop.
                for (var i = 0; stop && !Paced && i < 20; i++)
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
        public bool Paced;
        public Action<LoopbackPacketHandler>? OnStart;
        public int Attempts;
        public Func<PcmFormat, byte[]> MakePacket = format => new byte[format.SampleRate / 100 * format.BlockAlign];

        public FakeRecorder Last => Opened.Last();

        public (string Id, EndpointMatch Match) Resolve(string? target)
        {
            Interlocked.Increment(ref Attempts);
            if (target is not null && Devices.ContainsKey(target))
                return (target, EndpointMatch.Chosen);
            return Devices.ContainsKey(Default)
                ? (Default, LoopbackSupervisor.IsDefault(target) ? EndpointMatch.Chosen : EndpointMatch.StandIn)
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
            var recorder = new FakeRecorder(deviceId, format) { StartFails = StartFails, Paced = Paced, Packet = MakePacket(format), OnStart = OnStart };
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

    private static void SupersededStartup()
    {
        var endpoints = new FakeEndpoints { Devices = { ["speakers"] = Stereo, ["headset"] = Stereo } };
        var accepted = new ConcurrentQueue<string>();
        using var supervisor = new LoopbackSupervisor(endpoints, "speakers",
            (source, _, _) => accepted.Enqueue(source.DeviceId), _ => { }, Fast);
        endpoints.OnStart = send =>
        {
            // Change the target while the first stream is still opening. Both
            // streams deliver a packet synchronously before Start returns.
            endpoints.OnStart = replacement => replacement([1], 2);
            supervisor.SwitchTo("headset");
            send([0], 1);
        };
        supervisor.Prepare();
        supervisor.Start();
        Require(SpinWait.SpinUntil(() => accepted.Contains("headset"), 3000), "the latest choice did not start");
        Require(accepted.Count == 1 && endpoints.Opened.First().Disposed,
            "a superseded stream delivered audio or remained open");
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
