#if LINUX
using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Clippy;

/// <summary>
/// The Linux video half: portal → PipeWire → gst → ffmpeg → ring buffer, with the screen's pixels
/// never entering managed memory.
///
/// Two external processes in one pipe. gst-launch-1.0 reads the portal's stream ("pipewiresrc
/// fd=N" -- N is the descriptor inherited from this process, without close-on-exec, because the
/// stream exists only inside the portal's PipeWire instance) and converts to raw BGRx frames.
/// ffmpeg consumes those as rawvideo and encodes with the same arguments, the same GOP policy and
/// the same Annex-B-to-stdout contract as the Windows FfmpegVideoEncoder. Both processes are
/// kernel-pipe neighbours, so the C# side only ever sees the encoded bytes.
///
/// Timestamps are established HERE, on arrival at the Annex B parser, exactly as on Windows: the
/// elementary stream carries no times, so nothing inside either process can influence the timeline.
/// The 8 KB read size bounds the collapse a single read can cause: at 6 Mbit/s it is ~10 ms of
/// stream, far below the pipe latency that already sits on top.
/// </summary>
internal sealed partial class LinuxVideoPipeline : IDisposable
{
    public const double RamHeadSeconds = 32;

    public byte[]? Sps { get; private set; }
    public byte[]? Pps { get; private set; }
    public byte[]? Vps { get; private set; }

    /// <summary>
    /// The size of the recorded pictures. Prefer the actual SPS to the configured output size.
    /// </summary>
    public int Width => pictureSize?.Width ?? outputWidth;
    public int Height => pictureSize?.Height ?? outputHeight;
    private (int Width, int Height)? pictureSize;
    private int sourceWidth, sourceHeight;
    private int outputWidth, outputHeight;
    private bool Resize => sourceWidth != outputWidth || sourceHeight != outputHeight;

    // The supervisor retries independently of the tray. Retain the complete settings of
    // this pipeline even if a preset is being saved as a child process exits.
    private void ConfigureVideo(ClippyConfig config)
    {
        startConfig = new ClippyConfig
        {
            VideoCodec = config.VideoCodec, VideoEncoder = config.VideoEncoder,
            VideoBitrateMbps = config.VideoBitrateMbps, VideoFrameRate = config.VideoFrameRate,
            VideoResolution = config.VideoResolution,
        };
        IsHevc = startConfig.UseHevc;
        Framerate = startConfig.VideoFrameRate;
    }

    private void SetSize(int width, int height)
    {
        (outputWidth, outputHeight) = VideoSize.Fit(width, height, startConfig.VideoResolution);
        (sourceWidth, sourceHeight) = (width, height);
    }

    public int Framerate { get; private set; } = 60;
    private string RateCaps => $"video/x-raw,framerate={Framerate}/1";
    private string GopSize => $"gop-size={Framerate}";
    public bool IsHevc { get; private set; }

    private Process? gst;
    private Process? ffmpeg;
    private LinuxDebugLog? ffmpegDebugLog;
    private string? fifoPath;
    private readonly Stopwatch stopwatch;
    private readonly LinuxPipelineSupervisor supervisor;
    public bool Restarting => supervisor.Attempts > 0;
    private readonly object drainGate = new();
    private Thread? drainThread;

    private IntPtr nativeStream = IntPtr.Zero;
    private LinuxNativeBridge.VideoPacketCallback? nativeVideoCallback;
    private AnnexBParser? nativeParser;
    private double lastStamp = -1;
    private int nativeSource;

    /// <summary>
    /// Direct X11 capture mode: the portal could not be reached at all, so the pipeline reads the
    /// X display instead of a PipeWire node. Only for an X11 session: on Wayland that is the
    /// XWayland root, which holds nothing of the screen but the windows of X11 programs.
    /// </summary>
    private bool directCapture;
    private static string DirectDisplay =>
        string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ? ":0" : Environment.GetEnvironmentVariable("DISPLAY")!;

    // The arguments Start() was given, kept so the pipeline can rebuild itself after the child
    // processes die on their own (suspend/resume, a PipeWire restart, a monitor mode change).
    private int startFd;
    private uint startNode;
    private ClippyConfig startConfig = null!;
    private string? startLogDirectory;
    private LinuxVideoHistory history = null!;

    /// <summary>What the running source delivers, as <see cref="LinuxVideoHistory"/> tells streams apart.</summary>
    private string format = "";

    /// <summary>
    /// The portal session behind this pipeline is dead, and rebuilding against it cannot help: after
    /// PipeWire itself was restarted the descriptor leads nowhere. Raised once, on a pipeline
    /// thread, so the handler must not wait for this pipeline to stop.
    /// </summary>
    public Action? SessionLost;
    private bool sessionLostRaised;

    public LinuxVideoPipeline(Stopwatch stopwatch)
    {
        this.stopwatch = stopwatch;
        supervisor = new LinuxPipelineSupervisor("Video", StartPipeline, KillChildren);
    }

    /// <summary>
    /// Which gst encoder element the single-process path wants: the NVENC one matching the
    /// configured codec. Null when the config explicitly asks for a software encoder ("libx...").
    /// "nvenc_direct" (the Windows default) means "hardware if possible" here too.
    /// </summary>
    private static string? DesiredNvencElement(ClippyConfig config) =>
        config.VideoEncoder.StartsWith("libx", StringComparison.OrdinalIgnoreCase)
            ? null
            : (config.UseHevc ? "nvh265enc" : "nvh264enc");

    /// <summary>
    /// Which encoder ffmpeg is asked for in the fallback path: the NVENC one matching the
    /// configured codec, or the software one.
    /// </summary>
    private static string DesiredFfmpegEncoder(ClippyConfig config) =>
        config.VideoEncoder.StartsWith("libx", StringComparison.OrdinalIgnoreCase)
            ? SoftwareEncoder(config.UseHevc)
            : (config.UseHevc ? "hevc_nvenc" : "h264_nvenc");

    /// <summary>
    /// True once gst-inspect confirms the element exists. Probed once per element per run and
    /// cached: spawning gst-inspect is cheap, spawning it per frame would not be.
    /// </summary>
    private static bool GstHasElement(string element)
    {
        if (elementProbes.TryGetValue(element, out var known))
            return known;
        try
        {
            // --exists prints NOTHING and exits 0/1: a plain gst-inspect would dump the full
            // element description into a pipe nobody drains and hang until the timeout.
            var probe = Process.Start(new ProcessStartInfo("gst-inspect-1.0", "--exists " + element)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            if (probe is null)
                return elementProbes[element] = false;
            probe.WaitForExit(10_000);
            return elementProbes[element] = probe.ExitCode == 0;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return elementProbes[element] = false;
        }
    }

    private static readonly Dictionary<string, bool> elementProbes = [];

    private static string SoftwareEncoder(bool hevc) => hevc ? "libx265" : "libx264";

    /// <summary>
    /// Starts the pipeline for an already-negotiated portal session. Two paths, best first:
    ///
    /// 1. ONE gst process does everything: pipewiresrc -> videorate (configured cap) -> videoconvert
    ///    -> nvh265enc/nvh264enc -> parse -> byte-stream on stdout. The encoded stream is
    ///    ~0.75 MB/s at 6 Mbit/s, so relaying it through this process costs nothing, and the raw
    ///    pixels never leave the encoder's address space. Geometry comes from the portal's own
    ///    stream properties (gst's -v dump goes to stdout and would corrupt this stream).
    /// 2. Fallback: gst captures to raw BGRx through a FIFO and ffmpeg encodes -- the stage-2
    ///    pipeline, kept for machines without the nvcodec plugin.
    /// </summary>
    /// <returns>false when no pipeline could be started at all.</returns>
    public bool Start(int pipeWireFd, uint nodeId, int width, int height, ClippyConfig config, string? logDirectory, LinuxVideoHistory videoHistory)
    {
        startFd = pipeWireFd;
        startNode = nodeId;
        ConfigureVideo(config);
        startLogDirectory = logDirectory;
        history = videoHistory;
        if (width < 2 || height < 2)
        {
            Console.WriteLine($"Video: invalid portal source size {width}x{height}.");
            return false;
        }
        SetSize(width, height);

        // The inherited descriptor must not be closed on exec, or the gst child would inherit a
        // number pointing at nothing. Received without MSG_CMSG_CLOEXEC it is already clear; this
        // is the belt to that brace.
        ClearCloseOnExec(pipeWireFd);

        return supervisor.Start();
    }

    /// <summary>
    /// Starts the pipeline in DIRECT mode: no portal session exists (the ScreenCast interface is
    /// gone even after the backend re-election), so the X display is captured straight away. The
    /// screen size comes from xrandr/xdpyinfo, the framerate cap and both encoder paths are the
    /// portal ones with the source element swapped -- pipewiresrc out, ximagesrc in.
    /// </summary>
    public bool StartDirect(ClippyConfig config, string? logDirectory, LinuxVideoHistory videoHistory)
    {
        ConfigureVideo(config);
        directCapture = true;
        startLogDirectory = logDirectory;
        history = videoHistory;
        return supervisor.Start();
    }

    /// <summary>
    /// The X screen's size, from xrandr's "current W x H" summary line and xdpyinfo's
    /// "dimensions:" as the second opinion.
    /// </summary>
    private static (int Width, int Height) ProbeScreenSize()
    {
        foreach (var (fileName, arguments, pattern) in new[]
                 {
                     ("xrandr", "--current", @"current\s+(\d+)\s+x\s+(\d+)"),
                     ("xdpyinfo", "", @"dimensions:\s+(\d+)x(\d+)"),
                 })
        {
            var output = LinuxProcess.Probe(fileName, arguments.Length == 0 ? [] : [arguments]);
            if (output is null) continue;
            var match = Regex.Match(output, pattern);
            if (match.Success &&
                int.TryParse(match.Groups[1].Value, out var width) &&
                int.TryParse(match.Groups[2].Value, out var height) &&
                width > 0 && height > 0)
                return (width, height);
        }
        return default;
    }

    /// <summary>
    /// Builds the pipeline against the remembered start arguments.
    /// Tries the in-process native bridge (PipeWire + CUDA NVENC) first; falls back to gst-launch
    /// single-process hardware encoding, then to the two-process FIFO + ffmpeg pipeline.
    /// </summary>
    private bool StartPipeline()
    {
        var pipeWireFd = startFd;
        var config = startConfig;
        if (directCapture)
        {
            // A mode change may have killed the last pipeline. Recompute the bounds on retry.
            var (width, height) = ProbeScreenSize();
            if (width < 2 || height < 2)
            {
                if (config.VideoResolution != "native")
                {
                    Console.WriteLine($"Video: cannot fit {config.VideoResolution} without an X11 size from xrandr or xdpyinfo.");
                    return false;
                }
                Console.WriteLine("Video: could not probe the screen size (xrandr/xdpyinfo); assuming 1920x1080.");
                (width, height) = (1920, 1080);
            }
            SetSize(width, height);
            Console.WriteLine($"Video: capturing display {DirectDisplay} directly at {width}x{height}.");
        }

        // The third restart without a picture counts as well: the connection can be alive while the
        // stream behind it is gone, which is how a restarted compositor looks from here.
        if (!directCapture && !sessionLostRaised && supervisor.Attempts > 0 &&
            (supervisor.Attempts >= 3 || RemoteIsGone(pipeWireFd)))
        {
            sessionLostRaised = true;
            Console.WriteLine("Video: the portal's stream is gone for good; a new session is needed.");
            SessionLost?.Invoke();
            return false;
        }

        // Path 0: native in-process capture + CUDA NVENC encoding via libclippy_linux.so.
        var nvencElement = DesiredNvencElement(config);
        // The native bridge requires a 1:1 mapping. Reduce pixels in the existing gst
        // pipelines instead, before cudaupload or the FIFO, never in the managed drain.
        if (Resize)
            Console.WriteLine($"Video: scaling {sourceWidth}x{sourceHeight} to {outputWidth}x{outputHeight} with GStreamer videoscale or direct X11 FFmpeg.");
        if (!directCapture && !Resize && nvencElement is not null && LinuxNativeBridge.IsAvailable)
        {
            if (StartNativePipeline(pipeWireFd, config))
                return true;
        }

        // Path 1: single-process hardware encoding via GStreamer. A config that explicitly asks for a software
        // encoder ("libx...") skips straight to the ffmpeg fallback.
        if (nvencElement is not null && GstHasElement(nvencElement))
        {
            gst = directCapture
                ? StartGstDirectEncoder(nvencElement, config)
                : StartGstEncoder(pipeWireFd, startNode, nvencElement, config);
            if (gst is not null)
            {
                StartDrain(gst.StandardOutput.BaseStream, nvencElement);
                // A pipeline that failed to negotiate (bad GPU state, rejected encoder) exits
                // within a couple of seconds; a live one blocks on stdout. Same probe window the
                // Windows StartWithFallback uses.
                var stderrLines = DrainGstStderr(gst);
                if (supervisor.WaitOrStopped(1500))
                    return false;
                if (!gst.HasExited)
                {
                    Console.WriteLine($"Video: encoding {outputWidth}x{outputHeight} [{nvencElement}] at " +
                        $"{config.VideoBitrateMbps} Mbit/s in a single gst process, GOP 1 s, no B-frames, " +
                        $"codec {(IsHevc ? "HEVC" : "H.264")}.");
                    return true;
                }

                Console.WriteLine("Video: the single-process gst pipeline exited immediately. Last stderr:");
                while (stderrLines.TryDequeue(out var line))
                    Console.WriteLine($"  {line}");
                Console.WriteLine("Video: falling back to the gst capture + ffmpeg encode pipeline.");
                gst.Dispose();
                gst = null;
            }
        }

        // Path 2: capture and encode in two processes, pixels through a FIFO.
        //
        // The encoder is settled before gst starts. An ffmpeg that opens the FIFO and then gives up
        // on its encoder takes gst down with a broken pipe, and the next ffmpeg would wait forever
        // for somebody to open the other end.
        var encoderName = DesiredFfmpegEncoder(config);
        if (!FfmpegArguments.IsSoftware(encoderName) && !FfmpegCanEncode(encoderName, config.VideoBitrateMbps))
        {
            var failed = encoderName;
            encoderName = SoftwareEncoder(IsHevc);
            Console.WriteLine($"Video: {failed} is not available on this machine. Falling back to {encoderName}.");
        }

        MakeVideoFifo();
        var fifo = fifoPath!;
        gst = directCapture
            ? StartGstDirectCapture(fifo)
            : StartGstCapture(pipeWireFd, startNode, fifo);
        if (gst is null || gst.HasExited)
        {
            Console.WriteLine(Resize
                ? $"Video: could not start scaling to {outputWidth}x{outputHeight}. Check gst-launch-1.0 and videoscale."
                : "Video: gst-launch could not be started -- is gst-launch-1.0 installed?");
            gst?.Dispose();
            gst = null;
            // Path 3, direct mode only: no gst at all, ffmpeg reads the X display itself and
            // emits the elementary stream on stdout. Same drain, same ring.
            return directCapture && StartFfmpegX11Grab(encoderName, config);
        }

        // A failing pipewiresrc (dead stream, refused fd) exits within a couple of seconds; a
        // working one blocks on the pipe into ffmpeg. This wait catches the first kind without
        // delaying the second by anything a user could notice.
        var fallbackStderr = DrainGstStderr(gst);
        if (supervisor.WaitOrStopped(1500))
            return false;
        if (gst.HasExited)
        {
            Console.WriteLine("Video: gst exited immediately. Last stderr:");
            while (fallbackStderr.TryDequeue(out var line))
                Console.WriteLine($"  {line}");
            gst.Dispose();
            gst = null;
            return directCapture && StartFfmpegX11Grab(encoderName, config);
        }
        Console.WriteLine($"Video: capture {sourceWidth}x{sourceHeight} at {Framerate:F0} fps via pipewiresrc fd={pipeWireFd}.");

        ffmpeg = StartFfmpeg(encoderName, config.VideoBitrateMbps, fifo, startLogDirectory);
        if (ffmpeg is null)
            return false;

        Console.WriteLine($"Video: encoding {outputWidth}x{outputHeight} [{encoderName}] at {config.VideoBitrateMbps} Mbit/s, " +
            $"GOP 1 s, no B-frames, codec {(IsHevc ? "HEVC" : "H.264")}.");
        StartDrain(ffmpeg.StandardOutput.BaseStream, encoderName);
        return true;
    }

    /// <summary>
    /// Encodes one black picture of the real size with the real arguments and throws it away. That
    /// ffmpeg was built with NVENC says nothing about this machine having an NVIDIA GPU. Asked on
    /// every start rather than remembered: right after a resume the answer can be a passing no.
    /// </summary>
    private bool FfmpegCanEncode(string encoderName, int bitrateMbps)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = FfmpegLocator.Executable,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in new[]
        {
            "-hide_banner", "-loglevel", "error", "-nostdin",
            "-f", "rawvideo", "-pix_fmt", "bgra", "-s", $"{outputWidth}x{outputHeight}",
            "-framerate", Framerate.ToString(CultureInfo.InvariantCulture), "-i", "/dev/zero",
            "-frames:v", "1",
        }
        .Concat(FfmpegArguments.Codec(encoderName, bitrateMbps))
        .Concat(["-vf", FfmpegArguments.ToYuv, "-f", "null", "-"]))
        {
            startInfo.ArgumentList.Add(argument);
        }

        try
        {
            using var probe = Process.Start(startInfo);
            if (probe is null)
                return false;
            var errors = DrainGstStderr(probe);
            if (!probe.WaitForExit(10_000))
            {
                probe.Kill(entireProcessTree: true);
                probe.WaitForExit(3000);
                return false;
            }
            if (probe.ExitCode == 0)
                return true;
            while (errors.TryDequeue(out var line))
                Console.WriteLine($"  {line}");
            return false;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Console.WriteLine($"Video: could not start ffmpeg ({ex.GetType().Name}: {ex.Message}).");
            return false;
        }
    }

    private bool StartNativePipeline(int pipeWireFd, ClippyConfig config)
    {
        try
        {
            lastStamp = -1;
            nativeSource = supervisor.NextSource();
            nativeParser = new AnnexBParser(IsHevc);
            nativeVideoCallback = OnNativeVideoPacket;
            BeginStream("native NVENC");
            var isHevc = config.UseHevc ? 1 : 0;
            var bitrateBps = config.VideoBitrateMbps * 1_000_000;

            var res = LinuxNativeBridge.VideoStart(
                pipeWireFd,
                startNode,
                sourceWidth,
                sourceHeight,
                Framerate,
                bitrateBps,
                isHevc,
                nativeVideoCallback,
                IntPtr.Zero,
                out nativeStream);

            if (res != 0 || nativeStream == IntPtr.Zero)
            {
                Console.WriteLine($"Video: native NVENC failed to start (code {res}). Falling back to gst-launch/ffmpeg pipeline.");
                if (nativeStream != IntPtr.Zero)
                {
                    LinuxNativeBridge.VideoStop(nativeStream);
                    nativeStream = IntPtr.Zero;
                }
                return false;
            }

            // Retrieve initial sequence params
            if (LinuxNativeBridge.VideoGetSequenceParams(nativeStream, out var seqPtr, out var seqSize) == 0 && seqSize > 0)
            {
                unsafe
                {
                    // Its own parser: the loop thread may already be feeding pictures to nativeParser.
                    void Store(ReadOnlySpan<byte> nal, bool isIdr, double time)
                    {
                        if (IsParameterSet(nal, IsHevc))
                            StoreParameterSet(nal);
                    }
                    var seqSpan = new ReadOnlySpan<byte>((void*)seqPtr, (int)seqSize);
                    var sequenceParser = new AnnexBParser(IsHevc);
                    sequenceParser.Append(seqSpan, 0, Store);
                    sequenceParser.Flush(0, Store);
                }
            }

            Console.WriteLine($"Video: encoding {sourceWidth}x{sourceHeight} [native NVENC] at " +
                $"{config.VideoBitrateMbps} Mbit/s in-process, GOP 1 s, no B-frames, " +
                $"codec {(IsHevc ? "HEVC" : "H.264")}.");
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Video: native NVENC initialization threw {ex.GetType().Name}: {ex.Message}. Falling back to gst-launch/ffmpeg pipeline.");
            if (nativeStream != IntPtr.Zero)
            {
                try { LinuxNativeBridge.VideoStop(nativeStream); } catch { }
                nativeStream = IntPtr.Zero;
            }
            return false;
        }
    }

    private void OnNativeVideoPacket(IntPtr userData, IntPtr data, uint len, int isKeyframe, double clockSec)
    {
        if (data == IntPtr.Zero || len == 0)
        {
            supervisor.Ended(nativeSource, "native video stream disconnected");
            return;
        }

        supervisor.DataArrived();
        var arrival = stopwatch.Elapsed.TotalSeconds;

        unsafe
        {
            // Every packet is a whole access unit, so its last NAL ends with the packet. Without the
            // flush the picture would wait for the next packet's start code and take that packet's
            // time -- on a still screen, a second late.
            var span = new ReadOnlySpan<byte>((void*)data, (int)len);
            nativeParser?.Append(span, arrival, PushNal);
            nativeParser?.Flush(arrival, PushNal);
        }
    }

    /// <summary>
    /// Parameter sets are kept for the muxer (Sps/Pps/Vps) and NOT pushed: the muxer reads them from the
    /// avcC/hvcC box, so spending ring slots on them would be pure overhead. Every other NAL -- pictures
    /// and the SEIs that precede them -- is pushed and lets ExportClip's picture-NAL filter do its job.
    ///
    /// One read can carry several pictures with one arrival time, and a muxer fed two identical PTS
    /// reports non-monotonic DTS. Each pushed packet therefore advances at least 1 ms past the previous
    /// one -- far below the latency the arrival time already carries.
    /// </summary>
    private void PushNal(ReadOnlySpan<byte> nal, bool isIdr, double captureSeconds)
    {
        if (IsParameterSet(nal, IsHevc))
        {
            StoreParameterSet(nal);
            return;
        }

        var time = Math.Max(captureSeconds, lastStamp + 0.001);
        lastStamp = time;

        history.Enter(format);
        history.Ring.Push(nal, time, isIdr);
    }

    /// <summary>
    /// The raw BGRx pixels travel gst -> ffmpeg through a named pipe, never through this process:
    /// 1920x1080 at 60 fps is ~500 MB/s, and a managed relay would burn the CPU the encoder is
    /// meant to save. ffmpeg reads the FIFO directly, so the two processes are kernel-pipe
    /// neighbours exactly as they would be behind a shell's |.
    /// </summary>
    private void MakeVideoFifo()
    {
        // Non-null from here on: Start() fails loudly if creation fails, and Dispose cleans it up.
        fifoPath = Path.Combine(Path.GetTempPath(), $"clippy-video-{Environment.ProcessId}.fifo");
        try { File.Delete(fifoPath); } catch (Exception) { /* did not exist */ }
        if (mkfifo(fifoPath, 0x180 /* 0600 */) != 0)
            throw new IOException($"Video: mkfifo {fifoPath} failed (errno {Marshal.GetLastWin32Error()}).");
    }

    /// <summary>
    /// Path 1: the whole capture+encode in ONE gst process, Annex B on stdout. videorate caps the
    /// delivered frame rate before conversion (a 144 Hz monitor would otherwise flood the encoder);
    /// repeat-sequence-header + h265parse config-interval=-1 put VPS/SPS/PPS before every IDR, so
    /// a mid-stream clip always starts decodable and the parser sees parameter sets immediately.
    /// </summary>
    private Process? StartGstEncoder(int pipeWireFd, uint nodeId, string encoderElement, ClippyConfig config)
    {
        var parse = IsHevc ? "h265parse" : "h264parse";
        var byteStreamCaps = IsHevc
            ? "video/x-h265,stream-format=byte-stream,alignment=au"
            : "video/x-h264,stream-format=byte-stream,alignment=au";
        var startInfo = new ProcessStartInfo
        {
            FileName = "gst-launch-1.0",
            UseShellExecute = false,
            // stdout IS the encoded Annex B stream; stderr carries diagnostics.
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in (string[])
        [
            // path= (NOT target-object=): pipewiresrc treats a numeric target-object as a node
            // SERIAL, while the portal hands out node IDS -- and without a usable target the
            // stream dies with "target not found". keepalive-time resends the last frame on a
            // static screen, which is what keeps the ring fresh while nothing moves; do-timestamp
            // stamps buffers on arrival.
            "pipewiresrc", $"fd={pipeWireFd}", $"path={nodeId}", "keepalive-time=1000", "always-copy=false", "do-timestamp=true", "!",
            InputCaps, "!", "videorate", "!", RateCaps, "!",
            "queue", "max-size-buffers=2", "max-size-time=0", "max-size-bytes=0", "leaky=downstream", "!",
            .. HardwareScale,
            // cudaupload DMAs the BGRx frame into VRAM and NVENC eats BGRx
            // directly (its CUDAMemory sink template lists BGRx/BGRA/RGBA) -- the colour
            // conversion to NV12 happens inside the encoder hardware, so videoconvert and its
            // ~57% of a CPU core are simply gone. No cudaconvert needed: nothing to convert.
            "cudaupload", "!", "video/x-raw(memory:CUDAMemory),format=BGRx", "!", encoderElement,
            "bitrate=" + config.VideoBitrateMbps * 1000, GopSize, "bframes=0",
            "rc-mode=vbr", "zerolatency=true", "repeat-sequence-header=true", "!",
            parse, "config-interval=-1", "!", byteStreamCaps, "!", "fdsink", "fd=1",
        ])
        {
            startInfo.ArgumentList.Add(argument);
        }

        try
        {
            return Process.Start(startInfo);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Console.WriteLine($"Video: could not start gst-launch-1.0 ({ex.GetType().Name}: {ex.Message}).");
            return null;
        }
    }

    private Process? StartGstCapture(int pipeWireFd, uint nodeId, string fifo)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "gst-launch-1.0",
            UseShellExecute = false,
            RedirectStandardOutput = true, // the state chatter; discarded, never the pixel path
            RedirectStandardError = true,
        };
        foreach (var argument in new[]
        {
            // NO -v, deliberately: its caps dump goes to stdout -- and even discarded here, it is
            // noise. The geometry comes from the portal's own stream properties.
            //
            // path= (NOT target-object=): pipewiresrc treats a numeric target-object as a node
            // SERIAL, while the portal hands out node IDS -- and without a usable target the
            // stream dies with "target not found". keepalive-time resends the last frame on a
            // static screen, which is what keeps the ring fresh while nothing moves; do-timestamp
            // stamps buffers on arrival, and videorate discards any that carry no time.
            "pipewiresrc", $"fd={pipeWireFd}", $"path={nodeId}", "keepalive-time=1000", "always-copy=false", "do-timestamp=true", "!",
            // ffmpeg is told the configured rate and never drops a frame, so anything above it
            // spends the bitrate again. The cap is a fixed output rate because a portal stream has a
            // variable one (0/1), and there max-rate limits nothing. max-duplication-time (20 ms)
            // keeps videorate from filling a slow stream up to the cap: each raw frame goes through
            // the FIFO, and a copy buys nothing.
            InputCaps, "!", "videorate", "max-duplication-time=20000000", "!", RateCaps, "!",
            "videoscale", "!", "videoconvert", "!",
            RawCaps, "!", "filesink", $"location={fifo}",
        })
        {
            startInfo.ArgumentList.Add(argument);
        }

        try
        {
            return Process.Start(startInfo);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Console.WriteLine($"Video: could not start gst-launch-1.0 ({ex.GetType().Name}: {ex.Message}).");
            return null;
        }
    }

    // Refuse to upscale a smaller source after a mode change. Renegotiation failure
    // triggers a fresh X11 probe or portal session through the supervisor.
    private string InputCaps => startConfig.VideoResolution == "native" ? "video/x-raw"
        : directCapture ? $"video/x-raw,width={sourceWidth},height={sourceHeight}"
        : $"video/x-raw,width=(int)[{outputWidth},{int.MaxValue}],height=(int)[{outputHeight},{int.MaxValue}]";

    /// <summary>
    /// What gst writes into the FIFO, and it has to be exactly what ffmpeg is told to expect: raw video
    /// carries no size. On a scaled desktop the stream has more pixels than the portal says, so the size
    /// is enforced here; where the two agree videoscale passes the frames through untouched. BGRx maps
    /// byte-for-byte onto ffmpeg's bgra rawvideo input.
    /// </summary>
    private string RawCaps => $"video/x-raw,format=BGRx,width={outputWidth},height={outputHeight},pixel-aspect-ratio=1/1";

    // Keep the 1:1 CUDA path untouched. For bounded portal captures the actual stream
    // can be larger than its logical desktop size, so enforce the output caps even
    // when the reported size already fits. videoscale passes matching frames through.
    private string[] HardwareScale => Resize || (!directCapture && startConfig.VideoResolution != "native")
        ? ["videoscale", "!", RawCaps, "!"]
        : [];

    /// <summary>
    /// Direct mode, path 1: the whole capture+encode in ONE gst process, with ximagesrc reading
    /// the X display instead of a PipeWire node. use-damage=0 is what makes a static screen keep
    /// flowing -- X damage events dry up when nothing moves, and a recorder living off a ring
    /// buffer starves without a steady frame supply.
    /// </summary>
    private Process? StartGstDirectEncoder(string encoderElement, ClippyConfig config)
    {
        var parse = IsHevc ? "h265parse" : "h264parse";
        var byteStreamCaps = IsHevc
            ? "video/x-h265,stream-format=byte-stream,alignment=au"
            : "video/x-h264,stream-format=byte-stream,alignment=au";
        var startInfo = new ProcessStartInfo
        {
            FileName = "gst-launch-1.0",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in (string[])
        [
            "ximagesrc", $"display-name={DirectDisplay}", "use-damage=0", "show-pointer=true", "!",
            InputCaps, "!", "videorate", "!", RateCaps, "!",
            "queue", "max-size-buffers=2", "max-size-time=0", "max-size-bytes=0", "leaky=downstream", "!",
            .. HardwareScale,
            "cudaupload", "!", "video/x-raw(memory:CUDAMemory),format=BGRx", "!", encoderElement,
            "bitrate=" + config.VideoBitrateMbps * 1000, GopSize, "bframes=0",
            "rc-mode=vbr", "zerolatency=true", "repeat-sequence-header=true", "!",
            parse, "config-interval=-1", "!", byteStreamCaps, "!", "fdsink", "fd=1",
        ])
        {
            startInfo.ArgumentList.Add(argument);
        }

        try
        {
            return Process.Start(startInfo);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Console.WriteLine($"Video: could not start gst-launch-1.0 ({ex.GetType().Name}: {ex.Message}).");
            return null;
        }
    }

    /// <summary>Direct mode, path 2: ximagesrc to raw BGRx through the FIFO, ffmpeg encoding.</summary>
    private Process? StartGstDirectCapture(string fifo)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "gst-launch-1.0",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in new[]
        {
            "ximagesrc", $"display-name={DirectDisplay}", "use-damage=0", "show-pointer=true", "!",
            // Keep the original negotiated X11 rate at the default. In 30 fps mode
            // constrain ximagesrc itself, before conversion and the raw FIFO.
            Framerate == 30 ? InputCaps + ",framerate=30/1" : InputCaps, "!", "videoscale", "!", "videoconvert", "!",
            RawCaps, "!", "filesink", $"location={fifo}",
        })
        {
            startInfo.ArgumentList.Add(argument);
        }

        try
        {
            return Process.Start(startInfo);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Console.WriteLine($"Video: could not start gst-launch-1.0 ({ex.GetType().Name}: {ex.Message}).");
            return null;
        }
    }

    /// <summary>
    /// Direct mode, path 3: even gst-launch is unusable, so ffmpeg grabs the X display itself
    /// (x11grab) and emits the elementary stream on stdout. The drain, the ring and the parameter
    /// sets are exactly the two-process path's -- only the capture moved inside ffmpeg.
    /// </summary>
    private bool StartFfmpegX11Grab(string encoderName, ClippyConfig config)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = FfmpegLocator.Executable,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        string[] input = ["-f", "x11grab", "-framerate", Framerate.ToString(CultureInfo.InvariantCulture), "-i", DirectDisplay];
        foreach (var argument in FfmpegArgumentsFor(input, encoderName, config.VideoBitrateMbps, x11Grab: true))
            startInfo.ArgumentList.Add(argument);

        try
        {
            ffmpeg = Process.Start(startInfo);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Console.WriteLine($"Video: could not start ffmpeg ({ex.GetType().Name}: {ex.Message}).");
            return false;
        }
        if (ffmpeg is null)
            return false;

        ffmpegDebugLog?.Dispose();
        ffmpegDebugLog = LinuxDebugLog.Attach(ffmpeg, LogPaths.Resolve(startLogDirectory, $"clippy-video-{encoderName}", ".ffmpeg-debug.log"));

        // Timestamp packets as they arrive, including during the startup probe.
        // Waiting here with stdout undrained collapses the first 700 ms into a burst.
        StartDrain(ffmpeg.StandardOutput.BaseStream, encoderName);
        if (supervisor.WaitOrStopped(700))
            return false;
        if (ffmpeg.HasExited)
        {
            Console.WriteLine($"Video: ffmpeg could not capture display {DirectDisplay} (exit code {ffmpeg.ExitCode}).");
            return false;
        }

        Console.WriteLine($"Video: encoding {outputWidth}x{outputHeight} [{encoderName}] via x11grab at " +
            $"{config.VideoBitrateMbps} Mbit/s, GOP 1 s, no B-frames, codec {(IsHevc ? "HEVC" : "H.264")}.");
        return true;
    }

    /// <summary>
    /// Drains gst's stderr on a background thread, so error text is available for the failure
    /// report and the pipe can never back up. Diagnostic only.
    /// </summary>
    private static ConcurrentQueue<string> DrainGstStderr(Process process)
    {
        var lines = new ConcurrentQueue<string>();
        var readerThread = new Thread(() =>
        {
            try
            {
                var stderr = process.StandardError;
                string? line;
                while ((line = stderr.ReadLine()) is not null)
                    lines.Enqueue(line);
            }
            catch (Exception)
            {
                // The process is gone.
            }
        })
        { IsBackground = true, Name = "clippy-gst-stderr" };
        readerThread.Start();
        return lines;
    }

    private Process? StartFfmpeg(string encoderName, int bitrateMbps, string fifo, string? logDirectory)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = FfmpegLocator.Executable,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        string[] input =
        [
            "-f", "rawvideo", "-pix_fmt", "bgra",
            "-s", $"{outputWidth}x{outputHeight}",
            // All input options precede the -i they apply to. Same wallclock-PTS policy as the
            // Windows encoder; the container-side PTS are ignored either way, because every output
            // NAL is stamped here on arrival.
            "-use_wallclock_as_timestamps", "1",
            "-thread_queue_size", "1024",
            "-framerate", Framerate.ToString("F3", CultureInfo.InvariantCulture),
            "-i", fifo,
        ];
        foreach (var argument in FfmpegArgumentsFor(input, encoderName, bitrateMbps))
            startInfo.ArgumentList.Add(argument);

        try
        {
            var process = Process.Start(startInfo);
            if (process is null)
                return null;

            ffmpegDebugLog?.Dispose();
            ffmpegDebugLog = LinuxDebugLog.Attach(process, LogPaths.Resolve(logDirectory, $"clippy-video-{encoderName}", ".ffmpeg-debug.log"));
            return process;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Console.WriteLine($"Video: could not start ffmpeg ({ex.GetType().Name}: {ex.Message}).");
            return null;
        }
    }

    // The FIFO is already scaled. For direct X11 fold resizing into the existing
    // RGB-to-YUV filter and preserve its BT.709 matrix and limited range.
    private string[] FfmpegArgumentsFor(string[] input, string encoderName, int bitrateMbps, bool x11Grab = false) =>
    [
        .. FfmpegArguments.Logging, "-y",
        .. input,
        "-an", "-fps_mode", "passthrough",
        .. FfmpegArguments.Codec(encoderName, bitrateMbps),
        .. FfmpegArguments.KeyframeEverySecond,
        "-vf", x11Grab && Resize
            ? FfmpegArguments.ToYuv.Replace("scale=", $"scale=w={outputWidth}:h={outputHeight}:") + ",setsar=1"
            : FfmpegArguments.ToYuv,
        "-f", IsHevc ? "hevc" : "h264", "pipe:1",
    ];

    /// <summary>
    /// Reads the stdout of ffmpeg or gst on a background thread, splits it into NAL units and pushes each
    /// into the ring stamped with the arrival clock.
    /// </summary>
    private void StartDrain(Stream stdout, string encoderName)
    {
        var parser = new AnnexBParser(IsHevc);
        var buffer = new byte[8 * 1024]; // small reads: 8 KB is ~10 ms of stream at 6 Mbit/s
        var source = supervisor.NextSource();
        var thread = new Thread(() =>
        {
            var endReason = "stdout closed";
            try
            {
                var read = 0;
                while (!supervisor.Stopped && (read = stdout.Read(buffer, 0, buffer.Length)) > 0)
                {
                    var arrival = stopwatch.Elapsed.TotalSeconds;
                    // A failed gst probe can still have buffered output when the
                    // fallback starts. Never parse those bytes as the new stream.
                    lock (drainGate)
                    {
                        if (Thread.CurrentThread != drainThread) return;
                        supervisor.DataArrived();
                        parser.Append(buffer.AsSpan(0, read), arrival, PushNal);
                    }
                }
                if (read == 0)
                    endReason = "stdout reached EOF";
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                endReason = $"{ex.GetType().Name}: {ex.Message}";
                // ffmpeg closed stdout on shutdown; what was pushed stays in the ring.
            }

            // An EOF we did NOT cause means the children died underneath us -- suspend, a PipeWire
            // restart, a mode change. Rebuild the pipeline instead of silently recording nothing
            // while the tray still shows life; the supervisor knows the ends that were ours.
            supervisor.Ended(source, endReason);
        })
        { IsBackground = true, Name = "clippy-video-drain" };
        lock (drainGate)
        {
            BeginStream(encoderName);
            lastStamp = -1;
            drainThread = thread;
        }
        thread.Start();
    }

    /// <summary>
    /// Ends the native stream or the child processes and removes the FIFO -- shared by Dispose and
    /// the restart. When it returns, no thread of the old pipeline pushes into the ring any more.
    /// </summary>
    private void KillChildren()
    {
        supervisor.NextSource(); // the ends caused below are ours
        Thread? retired;
        lock (drainGate)
        {
            retired = drainThread;
            drainThread = null;
        }
        if (nativeStream != IntPtr.Zero)
        {
            try
            {
                LinuxNativeBridge.VideoStop(nativeStream);
            }
            catch (Exception) { /* already gone */ }
            nativeStream = IntPtr.Zero;
        }
        nativeVideoCallback = null;
        nativeParser = null;

        try
        {
            // Nothing is lost by it: a raw elementary stream has no end to write.
            foreach (var child in new[] { ffmpeg, gst })
            {
                if (child is not { HasExited: false })
                    continue;
                try
                {
                    child.Kill(entireProcessTree: true);
                    child.WaitForExit(3000); // reap: a killed-but-unwaited child stays a zombie
                }
                catch (Exception) { /* already gone */ }
            }
        }
        finally
        {
            retired?.Join(3000); // A later read can no longer publish packets.
            ffmpeg?.Dispose();
            gst?.Dispose();
            ffmpeg = null;
            gst = null;
            ffmpegDebugLog?.Dispose();
            ffmpegDebugLog = null;
            if (fifoPath is not null)
            {
                try { File.Delete(fifoPath); } catch (Exception) { /* never created */ }
                fifoPath = null;
            }
        }
    }

    /// <summary>
    /// Parameter-set detection by NAL type. The header layout is the codec's, not a guess:
    /// H.264 has a one-byte header with the type in the low 5 bits (SPS 7, PPS 8); HEVC has a
    /// two-byte header with the type in bits 1-6 (VPS 32, SPS 33, PPS 34).
    /// </summary>
    private static bool IsParameterSet(ReadOnlySpan<byte> nal, bool hevc)
    {
        if (nal.Length == 0)
            return false;
        var type = hevc ? (nal[0] >> 1) & 0x3F : nal[0] & 0x1F;
        return type is 7 or 8 or 32 or 33 or 34;
    }

    private void BeginStream(string encoderName)
    {
        lock (history.Gate)
        {
            // A supervisor restart can reuse this pipeline. Do not mix the
            // first SPS of the replacement with the previous encoder's PPS.
            Sps = Pps = Vps = null;
            pictureSize = null;
            format = $"{(IsHevc ? "HEVC" : "H.264")} {sourceWidth}x{sourceHeight} to {outputWidth}x{outputHeight} {Framerate} fps [{encoderName}]";
        }
    }

    private void StoreParameterSet(ReadOnlySpan<byte> nal)
    {
        var type = IsHevc ? (nal[0] >> 1) & 0x3F : nal[0] & 0x1F;
        var copy = nal.ToArray();
        lock (history.Gate)
        {
            switch (type)
            {
                case 32: Vps = copy; break;
                case 33 or 7:
                    Sps = copy;
                    pictureSize = PictureSize.Read(nal, IsHevc);
                    break;
                case 34 or 8: Pps = copy; break;
            }
            history.EnterHeader(format, pictureSize, type, copy);
        }
    }

    /// <summary>
    /// Clears FD_CLOEXEC on the portal descriptor. Received without MSG_CMSG_CLOEXEC it should
    /// already be clear; fcntl is the verification that the gst child really inherits it.
    /// </summary>
    private static void ClearCloseOnExec(int fd)
    {
        const int fGetfd = 1;
        const int fSetfd = 2;
        var flags = fcntl(fd, fGetfd);
        if (flags >= 0 && (flags & 1) != 0)
            fcntl(fd, fSetfd, flags & ~1);
    }

    /// <summary>True once PipeWire has closed its end of the portal's connection.</summary>
    private static bool RemoteIsGone(int fd)
    {
        const short pollErr = 0x8, pollHup = 0x10, pollNval = 0x20;
        var request = new PollFd { Fd = fd };
        return poll(ref request, 1, 0) > 0 && (request.Returned & (pollErr | pollHup | pollNval)) != 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd
    {
        public int Fd;
        public short Events;
        public short Returned;
    }

    [LibraryImport("libc", SetLastError = true)]
    private static partial int poll(ref PollFd fds, nuint count, int timeoutMs);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int fcntl(int fd, int command, int arguments = 0);

    [LibraryImport("libc", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int mkfifo(string path, uint mode);

    public void Dispose() => supervisor.Stop();
}
#endif
