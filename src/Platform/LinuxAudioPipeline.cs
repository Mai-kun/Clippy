#if LINUX
using System.Buffers;
using System.Diagnostics;

namespace Clippy;

/// <summary>
/// One AAC stream per pipeline. A sink monitor, optionally mixed with the microphone, or a
/// dedicated source for Separate Tracks. Each instance keeps its own supervisor and sample clock.
///
/// The input is PulseAudio's "-f pulse" demuxer, which under PipeWire is exactly the monitor of
/// whatever sink <c>pactl get-default-sink</c> names -- the same system sound the Windows loopback
/// captures, no per-application plumbing. With <see cref="ClippyConfig.RecordMicrophone"/>, a
/// second "-f pulse" input carries the microphone and amix blends the two. The output is raw ADTS
/// on stdout, the same contract the Windows FfmpegAudioEncoder gives the muxer.
///
/// Timestamps follow the Windows audio timeline rule: frame k sits at anchor + k * 1024/48000
/// seconds, where the anchor is the arrival instant of the first frame. AAC-LC frames are always
/// 1024 samples, so the ordinal is exact regardless of how ffmpeg batches its writes.
/// <see cref="LinuxAudioClock"/> keeps that line on this machine's clock over days and across gaps.
/// </summary>
internal sealed partial class LinuxAudioPipeline : IDisposable
{
    public const int SampleRate = 48000;
    public const int SamplesPerFrame = 1024;

    private Process? ffmpeg;
    private LinuxDebugLog? debugLog;
    private readonly Stopwatch stopwatch;
    private readonly LinuxPipelineSupervisor supervisor;
    private Thread? drainThread;
    private readonly bool microphoneOnly;
    private readonly object packetGate = new();
    private int currentSource;
    private int framesIn;
    private readonly LinuxAudioClock clock = new();

    private IntPtr nativeAudio = IntPtr.Zero;
    private LinuxNativeBridge.AudioAdtsCallback? nativeAudioCallback;

    // The arguments Start() was given, kept so the pipeline can rebuild itself when ffmpeg dies
    // on its own (suspend/resume, a PipeWire restart).
    private string startDevice = "";
    internal string Device => startDevice;
    private string? startMicrophone;
    private string? startLogDirectory;
    private RingBuffer startRing = null!;

    /// <summary>Set while ffmpeg records a default endpoint, which it was given by name.</summary>
    private Timer? defaultDeviceTimer;

    public LinuxAudioPipeline(Stopwatch stopwatch, bool microphoneOnly = false)
    {
        this.stopwatch = stopwatch;
        this.microphoneOnly = microphoneOnly;
        supervisor = new LinuxPipelineSupervisor(microphoneOnly ? "Microphone" : "Audio", StartPipeline, KillFfmpeg);
    }

    /// <summary>
    /// The monitor source for a configured device. Empty means the default output, whichever that is
    /// at the time: naming today's would keep recording it, in silence, after the user has switched to
    /// a headset. An explicit device names a sink, whose source is "&lt;sink&gt;.monitor" -- unless the
    /// user already wrote the full monitor source name. An unresolvable device falls back to the
    /// default output, because a stale config value must not cost the user their audio.
    /// </summary>
    private static string ResolveMonitorSource(string configured)
    {
        if (IsDefault(configured))
            return "";

        if (configured.EndsWith(".monitor", StringComparison.Ordinal))
            return configured;

        var sources = RunPactl("list", "short", "sources") ?? "";
        var candidate = $"{configured}.monitor";
        if (sources.Contains(candidate, StringComparison.Ordinal))
            return candidate;

        Console.WriteLine($"Audio: configured device '{configured}' has no monitor source; using the default output's.");
        return "";
    }

    private static bool IsDefault(string configured) =>
        string.IsNullOrWhiteSpace(configured) ||
        string.Equals(configured, "default", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The monitor of the sink that is the default right now, for ffmpeg, which wants a name and stays
    /// on it. Null when pactl cannot be consulted.
    /// </summary>
    private static string? CurrentDefaultMonitor() =>
        RunPactl("get-default-sink")?.Trim() is { Length: > 0 } sink ? $"{sink}.monitor" : null;

    /// <summary>
    /// The sinks with their real names, for the tray's Audio Device menu: `pactl list sinks`
    /// parsed into (technical Name, human Description) pairs. The short table (`pactl list short
    /// sinks`) is NOT used here on purpose: its third column is the sound server ("PipeWire") for
    /// every sink, which is exactly the "three devices called PipeWire" menu bug. `LC_ALL=C` (and
    /// LANG) pin the "Name:"/"Description:" keys against the user's locale translating them.
    /// The Name is the sink id the audio pipeline feeds to `-f pulse -i &lt;name&gt;.monitor`;
    /// the Description is what the menu shows.
    /// </summary>
    public static List<(string Name, string Description)> ListSinks()
    {
        var output = RunPactl("list", "sinks") ?? "";
        var sinks = new List<(string, string)>();
        string? name = null;
        string? description = null;

        void FlushCurrent()
        {
            if (!string.IsNullOrEmpty(name))
                sinks.Add((name, description ?? ""));
            name = null;
            description = null;
        }

        foreach (var rawLine in output.Split('\n'))
        {
            var line = rawLine.Trim();
            // Each block opens with "Sink #<index>"; a block's Name: always precedes its
            // Description:, and property keys inside the block use "key = value" spacing, so a
            // plain prefix match cannot cross into them.
            if (line.StartsWith("Sink #", StringComparison.Ordinal))
            {
                FlushCurrent();
            }
            else if (name is null && line.StartsWith("Name:", StringComparison.Ordinal))
            {
                name = line["Name:".Length..].Trim();
            }
            else if (description is null && line.StartsWith("Description:", StringComparison.Ordinal))
            {
                description = line["Description:".Length..].Trim();
            }
        }
        FlushCurrent();

        if (sinks.Count == 0)
            Console.WriteLine("Audio: pactl listed no sinks; the Audio Device menu will only offer Default (System).");
        return sinks;
    }

    private static string? RunPactl(params string[] arguments) => LinuxProcess.Probe("pactl", arguments);

    /// <summary>
    /// The microphone source for the mix, for a configured device. Empty means the default
    /// one, whichever that is at the time. An explicit name must exist in <see cref="ListSources"/>;
    /// anything unresolvable returns null, which the pipeline reads as "no microphone" rather
    /// than an error.
    /// </summary>
    private static string? ResolveMicSource(string configured)
    {
        if (IsDefault(configured))
            return CurrentDefaultMic() is null ? null : "";

        var known = ListSources().Any(s => string.Equals(s.Name, configured, StringComparison.OrdinalIgnoreCase));
        if (!known)
        {
            Console.WriteLine($"Audio: the configured microphone '{configured}' does not exist; mic mixing is skipped.");
            return null;
        }
        return configured;
    }

    /// <summary>
    /// The source that is the default right now -- unless that is a monitor, which is an output
    /// loopback and not a microphone.
    /// </summary>
    private static string? CurrentDefaultMic()
    {
        var defaultSource = RunPactl("get-default-source")?.Trim();
        if (string.IsNullOrEmpty(defaultSource))
        {
            Console.WriteLine("Audio: could not read the default source from pactl; the microphone is skipped.");
            return null;
        }
        if (defaultSource.EndsWith(".monitor", StringComparison.Ordinal))
        {
            Console.WriteLine($"Audio: the default source '{defaultSource}' is a monitor loopback, not a microphone; mic mixing is skipped.");
            return null;
        }
        return defaultSource;
    }

    /// <summary>
    /// The real input devices for the tray's Microphone menu: <c>pactl list sources</c> under
    /// LC_ALL=C, parsed like ListSinks, with every *.monitor loopback excluded -- those are the
    /// outputs' echoes, not microphones.
    /// </summary>
    public static List<(string Name, string Description)> ListSources()
    {
        var output = RunPactl("list", "sources") ?? "";
        return ParseSources(output);
    }

    private static List<(string Name, string Description)> ParseSources(string output)
    {
        var sources = new List<(string, string)>();
        string? name = null;
        string? description = null;
        var monitor = false;

        void FlushCurrent()
        {
            if (!monitor && !string.IsNullOrEmpty(name) && !name.EndsWith(".monitor", StringComparison.OrdinalIgnoreCase))
                sources.Add((name, description ?? ""));
            name = null;
            description = null;
            monitor = false;
        }

        foreach (var rawLine in output.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.StartsWith("Source #", StringComparison.Ordinal))
            {
                FlushCurrent();
            }
            else if (line.StartsWith("Monitor of Sink:", StringComparison.Ordinal))
            {
                monitor = line["Monitor of Sink:".Length..].Trim() != "n/a";
            }
            else if (name is null && line.StartsWith("Name:", StringComparison.Ordinal))
            {
                name = line["Name:".Length..].Trim();
            }
            else if (description is null && line.StartsWith("Description:", StringComparison.Ordinal))
            {
                description = line["Description:".Length..].Trim();
            }
        }
        FlushCurrent();

        if (sources.Count == 0)
            Console.WriteLine("Audio: pactl listed no microphone sources; the Microphone menu will only offer Default (System).");
        return sources;
    }

    /// <summary>
    /// Starts the audio capture: tries the native in-process PipeWire + FDK-AAC pipeline first,
    /// falling back to ffmpeg if the native library or FDK-AAC is unavailable.
    /// </summary>
    /// <param name="device">The output device, or the input device on a microphone-only pipeline.</param>
    /// <param name="microphone">The input device for mixing, or null when not mixing.</param>
    /// <returns>False when there is no sound yet; it is tried again until <see cref="Dispose"/>.</returns>
    public bool Start(string device, string? microphone, string? logDirectory, RingBuffer ring)
    {
        startDevice = device;
        startMicrophone = microphone;
        startLogDirectory = logDirectory;
        startRing = ring;
        return supervisor.Start(keepTrying: true);
    }

    private bool StartPipeline()
    {
        clock.Restart();
        if (microphoneOnly)
        {
            // The native ABI always opens a sink and optionally mixes a microphone into it.
            // Never use it (or the system-only fallback) for a dedicated microphone track.
            var input = IsDefault(startDevice) ? CurrentDefaultMic() : startDevice;
            if (!IsMicrophone(input, ListSources()))
            {
                Console.WriteLine("Microphone: Separate Tracks needs a non-monitor input listed by pactl. Retrying.");
                return false;
            }
            return StartFfmpegPipeline(input!, null);
        }
        // Asked for every build: a sound server that has just started does not know its devices yet.
        var monitorSource = ResolveMonitorSource(startDevice);
        // The pipeline itself rolls back to system-sound-only when the mic will not open.
        var micSource = startMicrophone is null ? null : ResolveMicSource(startMicrophone);

        if (LinuxNativeBridge.IsAvailable)
        {
            if (StartNativeAudio(monitorSource, micSource))
                return true;
        }

        return StartFfmpegPipeline(monitorSource, micSource is "" ? CurrentDefaultMic() : micSource);
    }

    private static bool IsMicrophone(string? input, List<(string Name, string Description)> sources) =>
        !string.IsNullOrWhiteSpace(input) && !IsDefault(input) && !input.StartsWith('@') &&
        !input.EndsWith(".monitor", StringComparison.OrdinalIgnoreCase) && sources.Any(s => s.Name == input);

    private bool StartNativeAudio(string monitorSource, string? micSource)
    {
        try
        {
            var source = NextSource();
            nativeAudioCallback = (_, data, len, _) => OnNativeAudioPacket(source, data, len);
            var recordMic = micSource is not null ? 1 : 0;
            // An unnamed source lets the session manager link the default one and move the stream
            // along when the user picks another.
            var res = LinuxNativeBridge.AudioStart(
                string.IsNullOrEmpty(monitorSource) ? null : monitorSource,
                recordMic,
                micSource,
                nativeAudioCallback,
                IntPtr.Zero,
                out nativeAudio);

            if (res != 0 || nativeAudio == IntPtr.Zero)
            {
                Console.WriteLine($"Audio: native audio failed to start (code {res}). Falling back to ffmpeg.");
                if (nativeAudio != IntPtr.Zero)
                {
                    LinuxNativeBridge.AudioStop(nativeAudio);
                    nativeAudio = IntPtr.Zero;
                }
                return false;
            }

            Console.WriteLine(micSource is not null
                ? $"Audio: capturing the system sound + microphone '{(micSource.Length > 0 ? micSource : "default")}' as AAC [native FDK-AAC]."
                : "Audio: capturing the system sound as AAC [native FDK-AAC].");
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Audio: native audio initialization threw {ex.GetType().Name}: {ex.Message}. Falling back to ffmpeg.");
            if (nativeAudio != IntPtr.Zero)
            {
                try { LinuxNativeBridge.AudioStop(nativeAudio); } catch { }
                nativeAudio = IntPtr.Zero;
            }
            return false;
        }
    }

    private void OnNativeAudioPacket(int source, IntPtr adtsData, uint len)
    {
        if (adtsData == IntPtr.Zero || len == 0)
        {
            supervisor.Ended(source, "native audio stream disconnected");
            return;
        }

        unsafe
        {
            Publish(source, new ReadOnlySpan<byte>((void*)adtsData, (int)len), stopwatch.Elapsed.TotalSeconds);
        }
    }

    // Retire both callback kinds before the bounded drain join. An old reader waking later
    // must not advance the replacement's clock or write into its replay.
    private int NextSource()
    {
        lock (packetGate) return currentSource = supervisor.NextSource();
    }

    private void Publish(int source, ReadOnlySpan<byte> frame, double arrival)
    {
        lock (packetGate)
        {
            if (source != currentSource || supervisor.Stopped) return;
            supervisor.DataArrived();
            Interlocked.Increment(ref framesIn);
            startRing.Push(frame, clock.Next(arrival), isKeyframe: true);
        }
    }

    /// <summary>Builds the ffmpeg process (and its drain) against the remembered start arguments.</summary>
    private bool StartFfmpegPipeline(string device, string? micSource)
    {
        if (microphoneOnly && (device.Length == 0 || micSource != null))
            throw new InvalidOperationException("A microphone track requires exactly one named input.");
        // @DEFAULT_MONITOR@ is PulseAudio's magic name for the default output's monitor -- the right
        // fallback without pactl, and never the microphone.
        var input = device.Length > 0 ? device : CurrentDefaultMonitor() ?? "@DEFAULT_MONITOR@";
        var startInfo = FfmpegInput(input, micSource);

        try
        {
            ffmpeg = Process.Start(startInfo);
            if (ffmpeg is null)
                return false;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Console.WriteLine($"Audio: could not start ffmpeg ({ex.GetType().Name}: {ex.Message}).");
            return false;
        }

        var name = microphoneOnly ? "clippy-microphone" : "clippy-audio";
        debugLog = LinuxDebugLog.Attach(ffmpeg, LogPaths.Resolve(startLogDirectory, name, ".ffmpeg-debug.log"));

        if (micSource is not null)
        {
            // A rejected mix input may roll back to system sound only in Mixed mode.
            if (supervisor.WaitOrStopped(700))
                return false;
            if (ffmpeg.HasExited)
            {
                Console.WriteLine($"Audio: the microphone mix failed to start (ffmpeg exited with {ffmpeg.ExitCode}); " +
                    "falling back to the system sound only.");
                KillFfmpeg();
                return StartFfmpegPipeline(device, micSource: null);
            }
        }

        Console.WriteLine(microphoneOnly ? "Microphone: capturing a separate AAC track via ffmpeg." :
            micSource is not null ? $"Audio: capturing the system sound + microphone '{micSource}' as AAC."
            : "Audio: capturing the system sound as AAC.");
        var source = StartDrain(ffmpeg);
        if (microphoneOnly ? IsDefault(startDevice) : device.Length == 0)
            FollowDefaultDevice(input, source);
        return true;
    }

    private static ProcessStartInfo FfmpegInput(string input, string? micSource)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = FfmpegLocator.Executable,
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        // Input options precede the -i they apply to; with two inputs each carries its own
        // queue size.
        foreach (var argument in (string[])
        [
            .. FfmpegArguments.Logging, "-y",
            "-f", "pulse",
            "-thread_queue_size", "1024",
            "-i", input,
        ])
        {
            startInfo.ArgumentList.Add(argument);
        }

        if (micSource is not null)
        {
            foreach (var argument in new[]
            {
                "-f", "pulse",
                "-thread_queue_size", "1024",
                "-i", micSource,
                // Mix the mic over the system sound at full volume both ways: normalize=0 keeps
                // the levels the user set in their desktop, duration=first ends with the system
                // sound, dropout_transition=0 stops amix from swelling the gain when a stream
                // drops. The mix is encoded here.
                "-filter_complex", "[0:a][1:a]amix=inputs=2:duration=first:dropout_transition=0:normalize=0[a]",
                "-map", "[a]",
            })
            {
                startInfo.ArgumentList.Add(argument);
            }
        }

        foreach (var argument in new[]
        {
            "-c:a", "aac", "-b:a", "192k", "-ar", "48000", "-ac", "2",
            // Raw ADTS elementary stream on stdout, like the Windows audio path: the ring slices
            // these frames in memory.
            "-f", "adts", "pipe:1",
        })
        {
            startInfo.ArgumentList.Add(argument);
        }

        return startInfo;
    }

    /// <summary>
    /// ffmpeg stays on the output it was given, so clips would go silent once the user switches to a
    /// headset. The new default gets a new ffmpeg.
    /// </summary>
    private void FollowDefaultDevice(string input, int source)
    {
        var timer = new Timer(self =>
        {
            var current = microphoneOnly ? CurrentDefaultMic() : CurrentDefaultMonitor();
            if (current != input && (current != null || microphoneOnly))
            {
                supervisor.Ended(source, "the default audio device changed");
                return;
            }
            try { ((Timer)self!).Change(10_000, Timeout.Infinite); }
            catch (ObjectDisposedException) { /* torn down meanwhile */ }
        });
        defaultDeviceTimer = timer;
        timer.Change(10_000, Timeout.Infinite);
    }

    /// <summary>Ends the native stream or ffmpeg. When it returns, nothing of it pushes into the ring any more.</summary>
    private void KillFfmpeg()
    {
        NextSource(); // the ends caused below are ours
        defaultDeviceTimer?.Dispose();
        defaultDeviceTimer = null;
        if (nativeAudio != IntPtr.Zero)
        {
            try
            {
                LinuxNativeBridge.AudioStop(nativeAudio);
            }
            catch (Exception) { /* already gone */ }
            nativeAudio = IntPtr.Zero;
        }
        nativeAudioCallback = null;

        if (ffmpeg is { HasExited: false } process)
        {
            try { process.Kill(entireProcessTree: true); process.WaitForExit(3000); }
            catch (Exception) { /* already gone */ }
        }
        drainThread?.Join(3000); // reads what is left in the dead child's pipe, then sees EOF
        drainThread = null;
        ffmpeg?.Dispose();
        ffmpeg = null;
        debugLog?.Dispose();
        debugLog = null;
    }

    private int StartDrain(Process ffmpegProcess)
    {
        var stdout = ffmpegProcess.StandardOutput.BaseStream;
        var parser = new AdtsFrameParser();
        var buffer = new byte[32 * 1024];
        var source = NextSource();
        drainThread = new Thread(() =>
        {
            var endReason = "stdout closed";
            try
            {
                var read = 0;
                while (!supervisor.Stopped && (read = stdout.Read(buffer, 0, buffer.Length)) > 0)
                {
                    var arrival = stopwatch.Elapsed.TotalSeconds;
                    parser.Append(buffer.AsSpan(0, read), arrival, (frame, time) => Publish(source, frame, time));
                }
                if (read == 0)
                    endReason = "stdout reached EOF";
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                endReason = $"{ex.GetType().Name}: {ex.Message}";
                // ffmpeg closed stdout on shutdown; packets already pushed stay in the ring.
            }

            // An EOF we did NOT cause means ffmpeg died underneath us. Rebuild instead of silently
            // recording no sound at all; the supervisor knows the ends that were ours.
            supervisor.Ended(source, endReason);
        })
        { IsBackground = true, Name = "clippy-audio-drain" };
        drainThread.Start();
        return source;
    }

    /// <summary>The Windows encoder's reconciliation print, fed from the same counters.</summary>
    public void PrintSampleAccounting() =>
        Console.WriteLine($"[audioacct] adtsFramesOut={framesIn}.");

    /// <summary>Waits for ffmpeg's exit: without that a killed child would sit as a zombie until we exit.</summary>
    public void Dispose() => supervisor.Stop();
}
#endif
