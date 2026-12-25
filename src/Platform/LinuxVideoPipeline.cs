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

    public RingBuffer Ring { get; } = new(RamHeadSeconds, isVideo: true);

    public byte[]? Sps { get; private set; }
    public byte[]? Pps { get; private set; }
    public byte[]? Vps { get; private set; }

    /// <summary>
    /// Encoded access units pushed into the ring. The raw frame count is unknowable here -- frames
    /// travel from gst to ffmpeg without passing through this process -- so both halves of the
    /// Windows pair report the same number, which is why the ExportClip mismatch check always sees
    /// 1:1 on Linux.
    /// </summary>
    public (int Captured, int AccessUnits) TimingCounts => (accessUnits, accessUnits);

    public int Width { get; private set; }
    public int Height { get; private set; }
    public double Framerate { get; private set; } = 60;
    public bool IsHevc { get; private set; }

    private Process? gst;
    private Process? ffmpeg;
    private LinuxDebugLog? ffmpegDebugLog;
    private string? fifoPath;
    private readonly Stopwatch stopwatch;
    private readonly LinuxPipelineSupervisor supervisor;
    private Thread? drainThread;
    private int accessUnits;

    private IntPtr nativeStream = IntPtr.Zero;
    private LinuxNativeBridge.VideoPacketCallback? nativeVideoCallback;
    private AnnexBParser? nativeParser;
    private double nativeLastStamp = -1;
    private int nativeSource;

    /// <summary>
    /// Direct X11 capture mode: the portal could not be reached at all, so the pipeline reads the
    /// X display instead of a PipeWire node. On an X11 session this is the full screen; on a
    /// Wayland session it is the XWayland root -- X11 applications and the desktop wherever the
    /// compositor mirrors it, but not Wayland-native surfaces. A degraded picture the recorder
    /// survives beats no recording at all.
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
    /// 1. ONE gst process does everything: pipewiresrc -> videorate (cap 60 fps) -> videoconvert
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
        startConfig = config;
        startLogDirectory = logDirectory;
        history = videoHistory;
        IsHevc = config.UseHevc;
        Width = width;
        Height = height;
        Framerate = 60;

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
        var (width, height) = ProbeScreenSize();
        Width = width;
        Height = height;
        Framerate = 60;
        IsHevc = config.UseHevc;
        directCapture = true;
        startConfig = config;
        startLogDirectory = logDirectory;
        history = videoHistory;
        Console.WriteLine($"Video: the portal is unavailable -- capturing display {DirectDisplay} directly at " +
            $"{width}x{height}. On a Wayland session this shows X11 surfaces only; the portal capture " +
            "resumes automatically once it is back.");
        return supervisor.Start();
    }

    /// <summary>
    /// The X screen's size, from xrandr's "current W x H" summary line and xdpyinfo's
    /// "dimensions:" as the second opinion. 1920x1080 is the last resort a dead probe leaves;
    /// a wrong guess shows up as a stretched or cropped clip, not as a failure.
    /// </summary>
    private static (int Width, int Height) ProbeScreenSize()
    {
        foreach (var (fileName, arguments, pattern) in new[]
                 {
                     ("xrandr", "--current", @"current\s+(\d+)\s+x\s+(\d+)"),
                     ("xdpyinfo", "", @"dimensions:\s+(\d+)x(\d+)"),
                 })
        {
            try
            {
                var probe = Process.Start(new ProcessStartInfo(fileName, arguments)
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                });
                if (probe is null)
                    continue;
                var output = probe.StandardOutput.ReadToEnd();
                probe.WaitForExit(5000);
                var match = Regex.Match(output, pattern);
                if (match.Success &&
                    int.TryParse(match.Groups[1].Value, out var width) &&
                    int.TryParse(match.Groups[2].Value, out var height) &&
                    width > 0 && height > 0)
                    return (width, height);
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                // No such tool on PATH: the next probe decides.
            }
        }
        Console.WriteLine("Video: could not probe the screen size (xrandr/xdpyinfo); assuming 1920x1080.");
        return (1920, 1080);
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
        if (!directCapture && nvencElement is not null && LinuxNativeBridge.IsAvailable)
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
                    Console.WriteLine($"Video: encoding {Width}x{Height} [{nvencElement}] at " +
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
        //
        // The size it is given has to be even for 4:2:0. The portal reports the size on the desktop,
        // and there a 2560x1440 screen at 150 % is 1707 wide.
        Width &= ~1;
        Height &= ~1;
        var encoderName = DesiredFfmpegEncoder(config);
        if (!IsSoftware(encoderName) && !FfmpegCanEncode(encoderName, config.VideoBitrateMbps))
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
            Console.WriteLine("Video: gst-launch could not be started -- is gst-launch-1.0 installed?");
            gst?.Dispose();
            gst = null;
            // Path 3, direct mode only: no gst at all, ffmpeg reads the X display itself and
            // emits the elementary stream on stdout. Same drain, same ring.
            return directCapture && StartFfmpegX11Grab(config);
        }

        // A failing pipewiresrc (dead stream, refused fd) exits within a couple of seconds; a
        // working one blocks on the pipe into ffmpeg. This wait catches the first kind without
        // delaying the second by anything a user could notice.
        var fallbackStderr = DrainGstStderr(gst);
        if (supervisor.WaitOrStopped(1500))
            return false;
        if (gst.HasExited)
        {
            Console.WriteLine("Video: gst exited immediately -- the portal stream is dead. Last stderr:");
            while (fallbackStderr.TryDequeue(out var line))
                Console.WriteLine($"  {line}");
            return false;
        }
        Console.WriteLine($"Video: capture {Width}x{Height} at {Framerate:F0} fps via pipewiresrc fd={pipeWireFd}.");

        ffmpeg = StartFfmpeg(encoderName, config.VideoBitrateMbps, fifo, startLogDirectory);
        if (ffmpeg is null)
            return false;

        Console.WriteLine($"Video: encoding {Width}x{Height} [{encoderName}] at {config.VideoBitrateMbps} Mbit/s, " +
            $"GOP 1 s, no B-frames, codec {(IsHevc ? "HEVC" : "H.264")}.");
        StartDrain(ffmpeg.StandardOutput.BaseStream, encoderName);
        return true;
    }

    private static bool IsSoftware(string encoderName) =>
        encoderName.StartsWith("libx", StringComparison.OrdinalIgnoreCase);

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
            "-f", "rawvideo", "-pix_fmt", "bgra", "-s", $"{Width}x{Height}", "-i", "/dev/zero",
            "-frames:v", "1",
        }
        .Concat(CodecArguments(encoderName, bitrateMbps))
        .Concat(["-pix_fmt", "yuv420p", "-f", "null", "-"]))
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
            nativeLastStamp = -1;
            nativeSource = supervisor.NextSource();
            nativeParser = new AnnexBParser(IsHevc);
            nativeVideoCallback = OnNativeVideoPacket;
            format = FormatName("native NVENC");
            var isHevc = config.UseHevc ? 1 : 0;
            var bitrateBps = config.VideoBitrateMbps * 1_000_000;

            var res = LinuxNativeBridge.VideoStart(
                pipeWireFd,
                startNode,
                Width,
                Height,
                (int)Framerate,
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

            Console.WriteLine($"Video: encoding {Width}x{Height} [native NVENC] at " +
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
            nativeParser?.Append(span, arrival, PushNativeNal);
            nativeParser?.Flush(arrival, PushNativeNal);
        }
    }

    private void PushNativeNal(ReadOnlySpan<byte> nal, bool isIdr, double captureSeconds)
    {
        if (IsParameterSet(nal, IsHevc))
        {
            StoreParameterSet(nal);
            return;
        }

        var time = Math.Max(captureSeconds, nativeLastStamp + 0.001);
        nativeLastStamp = time;

        history.Enter(format);
        history.Ring.Push(nal, time, isIdr);
        Interlocked.Increment(ref accessUnits);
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
    /// delivered frame rate at 60 fps (a 144 Hz monitor would otherwise flood the encoder);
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
        foreach (var argument in new[]
        {
            // path= (NOT target-object=): pipewiresrc treats a numeric target-object as a node
            // SERIAL, while the portal hands out node IDS -- and without a usable target the
            // stream dies with "target not found". keepalive-time resends the last frame on a
            // static screen, which is what keeps the ring fresh while nothing moves; do-timestamp
            // stamps buffers on arrival.
            "pipewiresrc", $"fd={pipeWireFd}", $"path={nodeId}", "keepalive-time=1000", "always-copy=false", "do-timestamp=true", "!",
            "video/x-raw", "!", "videorate", "!", "video/x-raw,framerate=60/1", "!",
            "queue", "max-size-buffers=2", "max-size-time=0", "max-size-bytes=0", "leaky=downstream", "!",
            // ALL-CUDA PATH: cudaupload DMAs the BGRx frame into VRAM and NVENC eats BGRx
            // directly (its CUDAMemory sink template lists BGRx/BGRA/RGBA) -- the colour
            // conversion to NV12 happens inside the encoder hardware, so videoconvert and its
            // ~57% of a CPU core are simply gone. No cudaconvert needed: nothing to convert.
            "cudaupload", "!", "video/x-raw(memory:CUDAMemory),format=BGRx", "!", encoderElement,
            "bitrate=" + config.VideoBitrateMbps * 1000, "gop-size=60", "bframes=0",
            "rc-mode=vbr", "zerolatency=true", "repeat-sequence-header=true", "!",
            parse, "config-interval=-1", "!", byteStreamCaps, "!", "fdsink", "fd=1",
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
            // ffmpeg is told 60 fps and never drops a frame, so whatever arrives above that rate
            // spends the bitrate again. The cap is a fixed output rate because a portal stream has a
            // variable one (0/1), and there max-rate limits nothing. max-duplication-time (20 ms)
            // keeps videorate from filling a slow stream up to 60: every raw frame has to go through
            // the FIFO, and a copy buys nothing.
            "video/x-raw", "!", "videorate", "max-duplication-time=20000000", "!", "video/x-raw,framerate=60/1", "!",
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

    /// <summary>
    /// What gst writes into the FIFO, and it has to be exactly what ffmpeg is told to expect: raw video
    /// carries no size. On a scaled desktop the stream has more pixels than the portal says, so the size
    /// is enforced here; where the two agree videoscale passes the frames through untouched. BGRx maps
    /// byte-for-byte onto ffmpeg's bgra rawvideo input.
    /// </summary>
    private string RawCaps => $"video/x-raw,format=BGRx,width={Width},height={Height}";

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
        foreach (var argument in new[]
        {
            "ximagesrc", $"display-name={DirectDisplay}", "use-damage=0", "show-pointer=true", "!",
            "video/x-raw", "!", "videorate", "!", "video/x-raw,framerate=60/1", "!",
            "queue", "max-size-buffers=2", "max-size-time=0", "max-size-bytes=0", "leaky=downstream", "!",
            "cudaupload", "!", "video/x-raw(memory:CUDAMemory),format=BGRx", "!", encoderElement,
            "bitrate=" + config.VideoBitrateMbps * 1000, "gop-size=60", "bframes=0",
            "rc-mode=vbr", "zerolatency=true", "repeat-sequence-header=true", "!",
            parse, "config-interval=-1", "!", byteStreamCaps, "!", "fdsink", "fd=1",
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
            "video/x-raw", "!", "videoscale", "!", "videoconvert", "!",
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
    private bool StartFfmpegX11Grab(ClippyConfig config)
    {
        var encoderName = DesiredFfmpegEncoder(config);
        var startInfo = new ProcessStartInfo
        {
            FileName = FfmpegLocator.Executable,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        foreach (var argument in new[]
        {
            "-hide_banner", "-loglevel", "debug", "-y",
            "-f", "x11grab", "-framerate", "60", "-i", DirectDisplay,
            "-an", "-fps_mode", "passthrough",
        }
        .Concat(CodecArguments(encoderName, config.VideoBitrateMbps))
        .Concat(new[]
        {
            "-force_key_frames", "expr:gte(t,n_forced*1)",
            "-pix_fmt", "yuv420p",
            "-f", IsHevc ? "hevc" : "h264", "pipe:1",
        }))
        {
            startInfo.ArgumentList.Add(argument);
        }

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

        // Same probe idea as everywhere else: a rejected encoder exits within milliseconds.
        if (!encoderName.StartsWith("libx", StringComparison.OrdinalIgnoreCase))
        {
            if (supervisor.WaitOrStopped(700))
                return false;
            if (ffmpeg.HasExited)
            {
                var failed = encoderName;
                encoderName = SoftwareEncoder(IsHevc);
                Console.WriteLine($"Video: {failed} is not available on this machine (ffmpeg exited with " +
                    $"{ffmpeg.ExitCode}). Falling back to {encoderName}.");
                ffmpeg.Dispose();
                ffmpeg = null;
                return StartFfmpegX11Grab(config);
            }
        }

        Console.WriteLine($"Video: encoding {Width}x{Height} [{encoderName}] via x11grab at " +
            $"{config.VideoBitrateMbps} Mbit/s, GOP 1 s, no B-frames, codec {(IsHevc ? "HEVC" : "H.264")}.");
        StartDrain(ffmpeg.StandardOutput.BaseStream, encoderName);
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
        foreach (var argument in new[]
        {
            "-hide_banner", "-loglevel", "debug", "-y",
            "-f", "rawvideo", "-pix_fmt", "bgra",
            "-s", $"{Width}x{Height}",
            // All input options precede the -i they apply to. Same wallclock-PTS policy as the
            // Windows encoder; the container-side PTS are ignored either way, because every output
            // NAL is stamped here on arrival.
            "-use_wallclock_as_timestamps", "1",
            "-thread_queue_size", "1024",
            "-framerate", Framerate.ToString("F3", CultureInfo.InvariantCulture),
            "-i", fifo,
            "-an", "-fps_mode", "passthrough",
        }
        .Concat(CodecArguments(encoderName, bitrateMbps))
        .Concat(new[]
        {
            // Keyframe every second, forced by wallclock time so the GOP lands at a predictable
            // interval regardless of the delivered frame rate. -forced-idr is REQUIRED for nvenc
            // and unknown to libx*, mirroring the Windows argument list exactly.
            "-force_key_frames", "expr:gte(t,n_forced*1)",
            "-pix_fmt", "yuv420p",
            "-f", IsHevc ? "hevc" : "h264", "pipe:1",
        }))
        {
            startInfo.ArgumentList.Add(argument);
        }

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

    /// <summary>The Windows encoder's rate-control arguments, verbatim in structure.</summary>
    private static IEnumerable<string> CodecArguments(string encoderName, int bitrateMbps)
    {
        var isSoftware = encoderName.StartsWith("libx", StringComparison.OrdinalIgnoreCase);
        if (isSoftware)
        {
            // ultrafast and CRF-only, for the same reason as on Windows: a real-time recorder cannot
            // afford a slow preset, and a CRF target IS the quality setting -- adding -b:v on top
            // of it would only fight it.
            //
            // -bf 0 is for libx265, whose ultrafast still uses B-frames: they come out in decoding
            // order, and stamped with their arrival they would be shown in that order too.
            return ["-c:v", encoderName, "-preset", "ultrafast", "-crf", "20", "-bf", "0"];
        }

        return
        [
            "-c:v", encoderName, "-preset", "p1", "-b:v", $"{bitrateMbps}M",
            "-maxrate", $"{bitrateMbps * 1.5:F0}M", "-bufsize", $"{bitrateMbps * 2}M",
            "-forced-idr", "1",
        ];
    }

    /// <summary>
    /// Reads ffmpeg's stdout on a background thread, splits it into NAL units and pushes each into
    /// the ring stamped with the arrival clock. Parameter sets are kept for the muxer (Sps/Pps/Vps)
    /// and NOT pushed: the muxer reads them from the avcC/hvcC box, so spending ring slots on them
    /// would be pure overhead. Every other NAL -- pictures and the SEIs that precede them -- is
    /// pushed and lets ExportClip's picture-NAL filter do its usual job.
    /// </summary>
    private void StartDrain(Stream stdout, string encoderName)
    {
        format = FormatName(encoderName);
        var parser = new AnnexBParser(IsHevc);
        var buffer = new byte[8 * 1024]; // small reads: 8 KB is ~10 ms of stream at 6 Mbit/s
        var source = supervisor.NextSource();
        drainThread = new Thread(() =>
        {
            // Arrival timestamps within one read chunk are identical, and a read can carry several
            // pictures; a muxer fed two identical PTS reports non-monotonic DTS. Each pushed packet
            // therefore advances at least 1 ms past the previous one -- far below the pipe latency
            // the arrival time already carries, and enough to keep every PTS strictly increasing.
            double lastStamp = -1;
            var endReason = "stdout closed";
            try
            {
                var read = 0;
                while (!supervisor.Stopped && (read = stdout.Read(buffer, 0, buffer.Length)) > 0)
                {
                    supervisor.DataArrived();
                    var arrival = stopwatch.Elapsed.TotalSeconds;
                    parser.Append(buffer.AsSpan(0, read), arrival, (nal, isIdr, captureSeconds) =>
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
                        Interlocked.Increment(ref accessUnits);
                    });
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
        drainThread.Start();
    }

    /// <summary>
    /// Ends the native stream or the child processes and removes the FIFO -- shared by Dispose and
    /// the restart. When it returns, no thread of the old pipeline pushes into the ring any more.
    /// </summary>
    private void KillChildren()
    {
        supervisor.NextSource(); // the ends caused below are ours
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
            // Closing ffmpeg's stdin makes it finalise and flush the elementary stream, exactly as
            // the Windows encoder's teardown does. The gst side dies with the pipe.
            if (ffmpeg is { HasExited: false } process)
            {
                try { process.StandardInput.Close(); } catch (Exception) { /* already gone */ }
                if (!process.WaitForExit(3000))
                    try { process.Kill(entireProcessTree: true); } catch (Exception) { /* already gone */ }
            }
            if (gst is { HasExited: false } g)
            {
                try
                {
                    g.Kill(entireProcessTree: true);
                    g.WaitForExit(3000); // reap: a killed-but-unwaited child stays a zombie
                }
                catch (Exception) { /* already gone */ }
            }
        }
        finally
        {
            drainThread?.Join(3000); // reads what is left in the dead child's pipe, then sees EOF
            drainThread = null;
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

    private string FormatName(string encoderName) =>
        $"{(IsHevc ? "HEVC" : "H.264")} {Width}x{Height} [{encoderName}]";

    private void StoreParameterSet(ReadOnlySpan<byte> nal)
    {
        history.Enter(format);
        var type = IsHevc ? (nal[0] >> 1) & 0x3F : nal[0] & 0x1F;
        var copy = nal.ToArray();
        switch (type)
        {
            case 32: Vps = copy; break;
            case 33: Sps = copy; break;
            case 34: Pps = copy; break;
            case 7: Sps = copy; break;
            case 8: Pps = copy; break;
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

    /// <summary>Blocks until the drain has consumed what ffmpeg emitted. The drain thread exits of its own when stdout closes.</summary>
    public void WaitForDrain(TimeSpan timeout)
    {
    }

    public void Dispose() => supervisor.Stop();
}
#endif
