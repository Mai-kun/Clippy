#if WINDOWS
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Clippy;

/// <summary>
/// The endpoints Windows reports, behind the interface the supervisor works with: the outputs, which are
/// recorded by loopback, or the microphones.
/// </summary>
internal sealed class WasapiEndpoints(DataFlow flow = DataFlow.Render) : ILoopbackEndpoints
{
    /// <summary>
    /// The endpoint behind the user's choice. "default" (or nothing) is the system default
    /// endpoint; anything else is matched, case-insensitively, against the ID first (stable across
    /// reboots and Windows language changes) and then the friendly name (what a hand-edited config
    /// may hold). No match falls back to the default with a warning: a stale value in the config
    /// must cost at most one device, not the whole soundtrack.
    /// </summary>
    public (string Id, EndpointMatch Match) Resolve(string? target)
    {
        using var enumerator = new MMDeviceEnumerator();
        var wantsDefault = LoopbackSupervisor.IsDefault(target);

        if (!wantsDefault)
        {
            using var devices = enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active);
            foreach (var device in devices)
            {
                using (device)
                {
                    if (string.Equals(device.ID, target, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(device.FriendlyName, target, StringComparison.OrdinalIgnoreCase))
                    {
                        return (device.ID, EndpointMatch.Chosen);
                    }
                }
            }

            Console.WriteLine(
                $"[wasapi] audio device '{target}' is not among the active {flow} endpoints; falling back to the system default.");
        }

        using var fallback = enumerator.GetDefaultAudioEndpoint(flow, Role.Multimedia);
        return (fallback.ID, wantsDefault ? EndpointMatch.Chosen : EndpointMatch.StandIn);
    }

    public ILoopbackRecorder Open(string deviceId, string reason) =>
        flow == DataFlow.Render ? new WasapiLoopback(deviceId, reason) : new WasapiMicrophone(deviceId, reason);

    public IDisposable Watch(Action defaultChanged, Action deviceArrived) => new Watcher(flow, defaultChanged, deviceArrived);

    /// <summary>
    /// IMMNotificationClient through NAudio, whose callback object is source-generated COM and so needs
    /// nothing at run time that Native AOT does not have.
    /// </summary>
    private sealed class Watcher : IDisposable
    {
        private readonly MMDeviceEnumerator enumerator = new();
        private readonly MMDeviceNotificationClient client;

        public Watcher(DataFlow flow, Action defaultChanged, Action deviceArrived)
        {
            // No synchronization context: the handlers only leave a request, which is quick enough for the
            // thread Windows calls them on.
            client = enumerator.CreateNotificationClient(false);

            // Windows reports the change once per role; Multimedia is the one Resolve asks for.
            client.DefaultDeviceChanged += (_, e) =>
            {
                if (e.Flow == flow && e.Role == Role.Multimedia)
                    defaultChanged();
            };
            client.DeviceAdded += (_, _) => deviceArrived();
            client.DeviceStateChanged += (_, e) =>
            {
                if (e.NewState == DeviceState.Active)
                    deviceArrived();
            };
        }

        public void Dispose()
        {
            client.Dispose();
            enumerator.Dispose();
        }
    }
}

/// <summary>A NAudio loopback recorder together with the endpoint it reads and that endpoint's volume.</summary>
internal sealed class WasapiLoopback : ILoopbackRecorder
{
    private static readonly Guid PcmSubtype = new("00000001-0000-0010-8000-00aa00389b71");
    private static readonly Guid IeeeFloatSubtype = new("00000003-0000-0010-8000-00aa00389b71");

    // WAVEFORMATEX is 18 bytes; wValidBitsPerSample is the first field of the extensible tail that
    // follows it in memory (WaveFormatExtensible is sequential, Pack=2).
    private const int ValidBitsOffset = 18;

    private readonly MMDevice device;
    private readonly WasapiRecorder recorder;

    public WasapiLoopback(string deviceId, string reason)
    {
        using (var enumerator = new MMDeviceEnumerator())
            device = enumerator.GetDevice(deviceId);

        try
        {
            // WasapiRecorderBuilder is the supported path in NAudio 3.1; the older
            // WasapiLoopbackCapture type delivered zero buffers when its WaveFormat was overridden.
            recorder = new WasapiRecorderBuilder()
                .WithDevice(device)
                .WithLoopbackCapture()
                // NOTE: NAudio's WasapiRecorderBuilder exposes no way to change the buffer size (no
                // BufferMilliseconds, and WithLoopbackCapture takes none), so the 100 ms default stays.
                // It is not needed: the encoders anchor on qpcPosition rather than on arrival, which
                // removes the buffer age from the timeline instead of trying to shrink it.
                .Build();
        }
        catch
        {
            device.Dispose();
            throw;
        }

        try
        {
            DeviceId = device.ID;
            Format = ToPcmFormat(recorder.WaveFormat);
            AudioFormatConverter.RequireSupported(Format);

            // An endpoint with no hardware volume (common on USB headsets) applies the Windows slider in
            // software BEFORE loopback, so the clip inherited the listening volume: 23% on the slider was
            // -21 dB in every clip. Kept only for those endpoints; hardware-volume ones already loop back
            // at full level and must not be boosted.
            var endpoint = device.AudioEndpointVolume;
            softwareVolume = !endpoint.HardwareSupport.HasFlag(EEndpointHardwareSupport.Volume) && Format.IsFloat
                ? endpoint
                : null;

            // Every "clip is silent/quiet" report needs these three facts, so they go to the persistent log.
            try
            {
                UpdateService.LogDiagnostic(
                    $"Audio volume ({reason}): '{device.FriendlyName}' hardware volume={endpoint.HardwareSupport}, " +
                    $"slider {endpoint.MasterVolumeLevel:F1} dB ({endpoint.MasterVolumeLevelScalar:P0}), mute={endpoint.Mute}, " +
                    $"compensation {(softwareVolume is null ? "OFF" : "ON")}");
            }
            catch (COMException)
            {
            }

            // The one line that answers "what exactly is being captured". Every audio bug report starts
            // with a device whose rate or channel count nobody logged, and a 44.1 kHz or 5.1 endpoint
            // looks identical to a 48 kHz stereo one from the outside. That line, plus the full endpoint
            // list, goes to disk in logs/audio.log -- see LogDeviceDiagnostic.
            LogDeviceDiagnostic(reason, device, Format);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public string DeviceId { get; } = "";

    public PcmFormat Format { get; }

    /// <summary>Set when the endpoint's volume is software-only, which loopback then records.</summary>
    private readonly AudioEndpointVolume? softwareVolume;

    // ponytail: 40 dB cap so a near-zero slider does not turn the noise floor into a roar.
    private const float MaxVolumeCompensationDb = 40f;

    /// <summary>
    /// Divides the Windows slider back out of a software-volume endpoint's samples, so the clip records
    /// what the application played rather than what the user chose to hear. Read per packet because the
    /// slider can move during a recording. Integer mix formats are left alone: shared-mode loopback is
    /// float32 on every endpoint seen so far.
    /// </summary>
    public float? ReadGain()
    {
        if (softwareVolume is null)
            return 1f;
        try
        {
            return softwareVolume.Mute
                ? null
                : MathF.Pow(10f, Math.Clamp(-softwareVolume.MasterVolumeLevel, 0f, MaxVolumeCompensationDb) / 20f);
        }
        catch (COMException)
        {
            return null; // device going away; the supervisor replaces the whole recorder
        }
    }

    public void Start(LoopbackPacketHandler onPacket, Action<Exception?> onEnded)
    {
        // The span is only valid for this callback; whoever keeps it copies it.
        recorder.DataAvailable += (buffer, flags, devicePosition, qpcPosition) => onPacket(buffer, qpcPosition);
        recorder.RecordingStopped += (_, e) => onEnded(e.Exception);
        recorder.StartRecording();
    }

    public void Dispose()
    {
        // In this order: the capture thread, which this waits for, still reads the volume.
        try
        {
            recorder.Dispose();
        }
        finally
        {
            device.Dispose();
        }
    }

    /// <summary>
    /// The audio diagnostic trail, written at capture start and at every device switch: which
    /// endpoint was chosen (name and ID), the stream format it delivers, and every OTHER active
    /// render endpoint. On a machine where the browser plays into the headphones while the default
    /// endpoint is a monitor or a virtual cable, this file is the whole bug report -- and the
    /// console is hidden once the recorder lives in the tray, so it is also mirrored through
    /// UpdateService.LogDiagnostic (update.log + event log + crash log).
    /// </summary>
    private static void LogDeviceDiagnostic(string reason, MMDevice device, PcmFormat format)
    {
        // The line every "no sound" bug report needs: rate, channels, container width and whether the
        // samples are float. Valid bits appear when they differ from the container, because a 24-bit
        // studio format padded into a 32-bit container would otherwise read as a plain 32-bit one.
        var validNote = format.ValidBits != format.BitsPerSample ? $", valid={format.ValidBits}" : "";
        Console.WriteLine($"[audio] {reason}: '{device.FriendlyName}' ({device.ID}), {format}{validNote}");

        var lines = new List<string>
        {
            $"=== {reason} ===",
            $"Selected device: '{device.FriendlyName}' ({device.ID})",
            $"Stream format: {format}{validNote}",
            "Other active render endpoints:",
        };

        var others = 0;
        foreach (var (id, name) in AudioCapture.GetActivePlaybackDevices())
        {
            if (string.Equals(id, device.ID, StringComparison.OrdinalIgnoreCase))
                continue;

            lines.Add($"  - '{name}' ({id})");
            others++;
        }
        if (others == 0)
            lines.Add("  (none)");

        try
        {
            var logDir = LogPaths.LogsDirectory;
            Directory.CreateDirectory(logDir);
            LogPaths.AppendCapped(
                Path.Combine(logDir, "audio.log"),
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {string.Join(Environment.NewLine, lines)}{Environment.NewLine}{Environment.NewLine}");
        }
        catch
        {
            // A diagnostic that cannot be written must never take the capture down with it.
        }

        UpdateService.LogDiagnostic(
            $"Audio ({reason}): '{device.FriendlyName}' ({device.ID}), {format}, {others} other render endpoints");
    }

    /// <summary>
    /// Loopback endpoints usually report WAVE_FORMAT_EXTENSIBLE with a 32-bit float sub-format, so the
    /// sub-format GUID decides. Fails loudly rather than guessing: a wrong layout silently plays noise.
    /// </summary>
    internal static PcmFormat ToPcmFormat(WaveFormat format)
    {
        var isFloat = format switch
        {
            // KSDATAFORMAT_SUBTYPE_PCM and _IEEE_FLOAT. Written out rather than taken from a NAudio
            // helper: the GUIDs are fixed by the Windows SDK and must match or ffmpeg reads noise.
            WaveFormatExtensible extensible when format.Encoding == WaveFormatEncoding.Extensible =>
                extensible.SubFormat == IeeeFloatSubtype
                || (extensible.SubFormat == PcmSubtype
                    ? false
                    : throw new NotSupportedException($"Unsupported extensible sub-format {extensible.SubFormat}.")),
            { Encoding: WaveFormatEncoding.IeeeFloat } => true,
            { Encoding: WaveFormatEncoding.Pcm } => false,
            _ => throw new NotSupportedException($"Unsupported WASAPI sample encoding {format.Encoding}."),
        };

        return new PcmFormat(format.SampleRate, format.Channels, format.BitsPerSample, ReadValidBits(format), isFloat);
    }

    /// <summary>
    /// wValidBitsPerSample, or BitsPerSample for formats that state no separate precision. NAudio
    /// keeps the field private, so it is read from the marshalled layout: WaveFormatExtensible is
    /// sequential (Pack=2) and wValidBitsPerSample sits right after WAVEFORMATEX's 18 bytes.
    /// </summary>
    private static int ReadValidBits(WaveFormat format)
    {
        if (format is not WaveFormatExtensible extensible)
            return format.BitsPerSample;

        var handle = GCHandle.Alloc(extensible, GCHandleType.Pinned);
        try
        {
            var validBits = Marshal.ReadInt16(handle.AddrOfPinnedObject(), ValidBitsOffset);
            // 0 appears on drivers that leave the field blank; the container width is the honest answer.
            return validBits > 0 ? validBits : format.BitsPerSample;
        }
        finally
        {
            handle.Free();
        }
    }
}

/// <summary>
/// A microphone, at the level its own slider in Windows sets. That one is meant to be recorded: it is how
/// loud the user wants to be.
/// </summary>
internal sealed class WasapiMicrophone : ILoopbackRecorder
{
    private readonly MMDevice device;
    private readonly WasapiRecorder recorder;

    public WasapiMicrophone(string deviceId, string reason)
    {
        using (var enumerator = new MMDeviceEnumerator())
            device = enumerator.GetDevice(deviceId);

        try
        {
            recorder = new WasapiRecorderBuilder().WithDevice(device).Build();
        }
        catch
        {
            device.Dispose();
            throw;
        }

        try
        {
            DeviceId = device.ID;
            Format = WasapiLoopback.ToPcmFormat(recorder.WaveFormat);
            AudioFormatConverter.RequireSupported(Format);
            UpdateService.LogDiagnostic($"Microphone ({reason}): '{device.FriendlyName}' ({DeviceId}), {Format}");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public string DeviceId { get; } = "";

    public PcmFormat Format { get; }

    public float? ReadGain() => 1f;

    public void Start(LoopbackPacketHandler onPacket, Action<Exception?> onEnded)
    {
        recorder.DataAvailable += (buffer, flags, devicePosition, qpcPosition) => onPacket(buffer, qpcPosition);
        recorder.RecordingStopped += (_, e) => onEnded(e.Exception);
        recorder.StartRecording();
    }

    public void Dispose()
    {
        try
        {
            recorder.Dispose();
        }
        finally
        {
            device.Dispose();
        }
    }
}

/// <summary>
/// What Windows plays on all devices, without one process and its children. Taken before the volume sliders,
/// so there is none to undo, and delivered in silence too.
/// </summary>
internal sealed class ProcessLoopback : ILoopbackRecorder
{
    private readonly WasapiRecorder recorder;

    // Windows stamps these packets with a clock of the stream's own, not with the time the sound left for
    // the device as loopback of an endpoint does. Measured against that on two sound cards: 8 to 38 ms late.
    // It is different for every program that plays, shrinks as the card's clock falls behind, and grows again
    // by one engine period when the queue runs dry. This is about the middle.
    private const long StampedLate = 20 * 10_000;

    /// <param name="processId">The process to leave out.</param>
    public ProcessLoopback(uint processId, string deviceId)
    {
        DeviceId = deviceId;
        // There is no device whose format could be asked for; the engine converts to this one.
        recorder = new WasapiRecorderBuilder()
            .WithProcessLoopback(processId, ProcessLoopbackMode.ExcludeTargetProcessTree)
            .WithFormat(WaveFormat.CreateIeeeFloatWaveFormat(Format.SampleRate, Format.Channels))
            .BuildAsync().GetAwaiter().GetResult();
    }

    public string DeviceId { get; }

    public PcmFormat Format { get; } = PcmFormat.Float32(48000, 2);

    public float? ReadGain() => 1f;

    public void Start(LoopbackPacketHandler onPacket, Action<Exception?> onEnded)
    {
        recorder.DataAvailable += (buffer, flags, devicePosition, qpcPosition) => onPacket(buffer, qpcPosition - StampedLate);
        recorder.RecordingStopped += (_, e) => onEnded(e.Exception);
        recorder.StartRecording();
    }

    public void Dispose() => recorder.Dispose();
}
#endif
