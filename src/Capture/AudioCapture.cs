using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;

namespace Clippy;

/// <summary>
/// System audio via WASAPI loopback, on the same capture clock as the video.
///
/// ponytail: raw PCM goes to the encoder, so there is no WAV header and nothing to patch. The
/// endpoint's own mix format is passed through verbatim rather than resampled: typical endpoints are
/// float32 48 kHz stereo, and 44.1 kHz or multichannel devices are handled by the MFT path (rate
/// chosen per device, downmix to stereo) instead of a resampler here. The -f/-ar/-ac arguments stay
/// derived from the format for the ffmpeg fallback.
///
/// Opening, losing, reopening and switching the device is <see cref="LoopbackSupervisor"/>'s job; this
/// class only sees the packets of whichever recorder is current.
/// </summary>
internal sealed class AudioCapture : IDisposable
{
    private readonly Stopwatch stopwatch;
    private readonly LoopbackSupervisor supervisor;
    // Wallclock reading (same Stopwatch as the video) of the first video frame written. Audio that
    // starts later must be shifted back onto the video's origin, otherwise the muxer rebases each
    // stream to its own zero and the real A/V offset is lost. Measured per run, never hardcoded.
    private readonly double videoStartSeconds;

    public delegate void AudioDataHandler(ReadOnlySpan<byte> buffer, long qpcPosition);

    /// <summary>
    /// Set after construction, read on the WASAPI callback thread. volatile because the assignment
    /// happens on the recording thread while the callback may already be running.
    /// </summary>
    private AudioDataHandler? sink;
    public AudioDataHandler? Sink
    {
        get => sink;
        set => sink = value;
    }

    private byte[] processBuffer = new byte[65536];

    // Written on the WASAPI callback thread, read on the recording thread in Dispose, so these need
    // atomic or volatile access. They were plain fields, which is a data race. Note volatile cannot
    // apply to double, so the first-value latch uses Interlocked instead.
    private int bufferCount;
    private long totalBytes;
    private long firstBufferHundredNanos;

    /// <summary>Layout of the bytes the sink receives; what the encoder has to be configured for.</summary>
    public PcmFormat OutputFormat { get; }

    /// <summary>Bytes per PCM sample frame.</summary>
    public int BlockAlign => OutputFormat.BlockAlign;

    /// <summary>Used to place each AAC frame on the audio timeline.</summary>
    public int SampleRate => OutputFormat.SampleRate;

    private int packetsSeen;
    private bool disposed;

    /// <summary>Set when the endpoint's volume is software-only; see WasapiLoopback.</summary>
    private volatile AudioEndpointVolume? softwareVolume;

    // Levels since the last export, for the per-export log line. ponytail: plain floats written on the
    // callback thread and read on export, a torn read only skews one diagnostic line.
    private float rawPeak;
    private float outPeak;
    private float lastGainDb;

    // ponytail: 40 dB cap so a near-zero slider does not turn the noise floor into a roar.
    private const float MaxVolumeCompensationDb = 40f;

    /// <param name="targetDeviceIdOrName">
    /// The raw config/tray value: null, empty or "default" is the system default output; anything else
    /// is matched against the active endpoints' ID or friendly name.
    /// </param>
    public AudioCapture(Stopwatch stopwatch, double videoStartSeconds, string? targetDeviceIdOrName = null)
        : this(stopwatch, videoStartSeconds, targetDeviceIdOrName, new WasapiEndpoints())
    {
    }

    /// <summary>For the self-test, which has no device to plug in and out.</summary>
    internal AudioCapture(
        Stopwatch stopwatch,
        double videoStartSeconds,
        string? targetDeviceIdOrName,
        ILoopbackEndpoints endpoints,
        LoopbackTimings? timings = null)
    {
        this.stopwatch = stopwatch;
        this.videoStartSeconds = videoStartSeconds;
        supervisor = new LoopbackSupervisor(endpoints, targetDeviceIdOrName, OnDataAvailable, Report, timings);

        // The encoder is configured once, before the first packet, so the format has to be known here.
        // With no output device to ask, the common one: the clip gets its sound when a device appears.
        OutputFormat = supervisor.Prepare()?.Format ?? PcmFormat.Float32(48000, 2);
    }

    /// <summary>The console is hidden once the recorder lives in the tray, so the log gets it too.</summary>
    private static void Report(string message)
    {
        Console.WriteLine(message);
        UpdateService.LogDiagnostic(message);
    }

    /// <summary>All active sound-output endpoints, as (ID, friendly name) -- for the tray menu and the log.</summary>
    public static List<(string Id, string Name)> GetActivePlaybackDevices()
    {
        var result = new List<(string, string)>();
        using var enumerator = new MMDeviceEnumerator();
        using var devices = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
        foreach (var dev in devices)
        {
            using (dev)
                result.Add((dev.ID, dev.FriendlyName));
        }
        return result;
    }

    /// <summary>ffmpeg input arguments for the PCM layout, e.g. "-f f32le -ar 48000 -ac 2".</summary>
    public IEnumerable<string> FormatArguments
    {
        get
        {
            var sampleFormat = OutputFormat switch
            {
                { IsFloat: true } => "f32le",
                { BitsPerSample: 24 } => "s24le", // packed 3-byte samples, exactly as the endpoint delivers them
                { BitsPerSample: > 16 } => "s32le",
                _ => "s16le",
            };
            return ["-f", sampleFormat, "-ar", $"{OutputFormat.SampleRate}", "-ac", $"{OutputFormat.Channels}"];
        }
    }

    public string Format => OutputFormat.ToString();

    /// <summary>Isolates the loopback from ffmpeg: proves whether WASAPI delivers buffers at all.</summary>
    public static int RunAudioProbe()
    {
        var stopwatch = Stopwatch.StartNew();
        long bytes = 0;
        var buffers = 0;
        var firstMs = -1.0;
        using var capture = new AudioCapture(stopwatch, 0)
        {
            Sink = (buffer, qpc) =>
            {
                if (firstMs < 0)
                    firstMs = stopwatch.Elapsed.TotalMilliseconds;
                Interlocked.Add(ref bytes, buffer.Length);
                Interlocked.Increment(ref buffers);
            },
        };
        Console.WriteLine($"format: {capture.Format}");
        Console.WriteLine($"ffmpeg input: {string.Join(' ', capture.FormatArguments)}");
        capture.Start();
        Thread.Sleep(3000);
        capture.Dispose();
        Console.WriteLine($"buffers={buffers} bytes={bytes} firstBufferAt={firstMs:F1} ms");
        return buffers > 0 ? 0 : 1;
    }

    /// <summary>
    /// Returns at once: the device is started, and replaced whenever that is needed, on the supervisor's
    /// own thread.
    /// </summary>
    public void Start() => supervisor.Start();

    /// <summary>
    /// Divides the Windows slider back out of a software-volume endpoint's float samples, so the clip
    /// records what the application played rather than what the user chose to hear. Read per packet
    /// because the slider can move during a recording. Integer mix formats are left alone: shared-mode
    /// loopback is float32 on every endpoint seen so far.
    /// </summary>
    private void UndoSoftwareVolume(Span<byte> samples)
    {
        if (!OutputFormat.IsFloat)
            return;
        var floats = MemoryMarshal.Cast<byte, float>(samples);
        var peak = 0f;
        foreach (var f in floats)
            peak = Math.Max(peak, Math.Abs(f));
        rawPeak = Math.Max(rawPeak, peak);
        lastGainDb = 0f;

        var volume = softwareVolume;
        if (volume is null)
        {
            outPeak = Math.Max(outPeak, peak);
            return;
        }

        float levelDb;
        try
        {
            if (volume.Mute)
            {
                outPeak = Math.Max(outPeak, peak);
                return;
            }
            levelDb = volume.MasterVolumeLevel;
        }
        catch (COMException)
        {
            return; // device going away; the reconnect path rebuilds everything
        }

        if (levelDb >= -0.01f)
        {
            outPeak = Math.Max(outPeak, peak);
            return;
        }

        lastGainDb = Math.Min(-levelDb, MaxVolumeCompensationDb);
        var gain = MathF.Pow(10f, lastGainDb / 20f);
        for (var i = 0; i < floats.Length; i++)
            floats[i] *= gain;
        outPeak = Math.Max(outPeak, peak * gain);
    }

    /// <summary>One log line: buffers, raw and compensated peaks since the last call, then resets the peaks.</summary>
    public string TakeLevelReport()
    {
        static string Db(float v) => v > 0 ? $"{20 * Math.Log10(v):F1} dBFS" : "silence";
        var report = $"WASAPI buffers={bufferCount}, peak raw {Db(rawPeak)} -> recorded {Db(outPeak)}, " +
            $"last gain +{lastGainDb:F1} dB, compensation {(softwareVolume is null ? "OFF" : "ON")}";
        rawPeak = 0f;
        outPeak = 0f;
        return report;
    }

    // The span is only valid for this callback, and read-only: the volume is undone in a copy.
    private void OnDataAvailable(ILoopbackRecorder source, ReadOnlySpan<byte> buffer, long qpcPosition)
    {
        softwareVolume = (source as WasapiLoopback)?.SoftwareVolume;
        if (processBuffer.Length < buffer.Length)
            Array.Resize(ref processBuffer, Math.Max(processBuffer.Length * 2, buffer.Length));
        buffer.CopyTo(processBuffer);
        var span = processBuffer.AsSpan(0, buffer.Length);
        UndoSoftwareVolume(span);
        Interlocked.Increment(ref bufferCount);
        Interlocked.Add(ref totalBytes, span.Length);
        if (firstBufferHundredNanos == 0)
            Interlocked.CompareExchange(ref firstBufferHundredNanos, qpcPosition, 0);

        // First packet: the measured gap is REPORTED, but no silence is prepended.
        //
        // The silence used to be necessary: in phase 3 audio went straight into ffmpeg, which had no
        // per-packet timestamps, so the only way to move the audio origin onto the video origin was
        // to physically insert silence. Phase 4 changed that -- every audio packet now carries a
        // CaptureClockSeconds taken from the SAME shared Stopwatch as the video, and the ring slices
        // and the muxer align on those timestamps. The gap is therefore already expressed in the
        // timestamps, and prepending silence on top of it double-compensates: measured as a ~0.43 s
        // constant offset between the video flash and the audio beep on the ring-buffer export.
        if (Interlocked.Increment(ref packetsSeen) == 1)
        {
            var gapSeconds = stopwatch.Elapsed.TotalSeconds - videoStartSeconds;
            UpdateService.LogDiagnostic($"Audio: first WASAPI packet received ({buffer.Length} bytes), capture is running.");
            Console.WriteLine($"[sync] first WASAPI callback at {stopwatch.Elapsed.TotalSeconds:F3}s " +
                $"(video origin {videoStartSeconds:F3}s, gap {gapSeconds:F3}s; not prepended)");
            Console.WriteLine($"[start] first AUDIO packet: qpcPosition={qpcPosition} " +
                $"qpc={(qpcPosition / 1e7):F6} " +
                $"arrivalStopwatch={stopwatch.Elapsed.TotalSeconds:F3} " +
                $"arrivalQpc={(System.Diagnostics.Stopwatch.GetTimestamp() / 1e7):F6} " +
                $"bufferBytes={buffer.Length} " +
                $"lagBehindArrivalMs={((System.Diagnostics.Stopwatch.GetTimestamp() - qpcPosition) / 10_000.0):F1}");
        }

        // Loopback delivers NO packets at all while the system is silent. The hole that leaves is not
        // filled here: the packet's qpcPosition is its real render time, on the same clock as
        // Stopwatch.GetTimestamp(), and the encoder's AudioTimeline turns the distance between two
        // packets into silence.
        var now = (long)(Stopwatch.GetTimestamp() * (10_000_000.0 / Stopwatch.Frequency));
        var duration = span.Length / BlockAlign * 10_000_000L / SampleRate;
        sink?.Invoke(span, AudioTimeline.PlausiblePosition(qpcPosition, now, duration));
    }

    /// <summary>
    /// Retargets the loopback onto another render endpoint while the recording keeps running --
    /// the tray's Audio Device menu calls this after the config has been updated. Returns at once.
    ///
    /// The encoder's timeline is not told, and does not need to be: qpcPosition is one global hardware
    /// clock shared by every endpoint, so packets from the new device land on the same timeline and the
    /// switch looks like a stream that had paused.
    /// </summary>
    public void SwitchDevice(string targetDeviceIdOrName) => supervisor.SwitchTo(targetDeviceIdOrName);

    /// <summary>The sink is not called again after this returns.</summary>
    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        supervisor.Dispose();

        Console.WriteLine(
            $"Audio: {bufferCount} buffers, {totalBytes} bytes, started at {Interlocked.Read(ref firstBufferHundredNanos) / 10_000.0:F3}s on the capture clock.");
    }
}

