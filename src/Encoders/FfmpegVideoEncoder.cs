using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Clippy;

/// <summary>
/// Writes captured frames straight into a child ffmpeg process as raw BGRA over stdin.
/// No ring buffer: the caller serialises writes, and a slow encoder simply drops capture pace.
///
/// Audio is NOT handled here: it runs in its own process (FfmpegAudioEncoder). Two live inputs in one
/// ffmpeg deadlocked -- measured 6 audio packets read out of ~450 while video flowed fine.
/// </summary>
internal sealed class FfmpegVideoEncoder : IVideoEncoder
{
    private readonly Process process;
    private readonly Stream stdin;
    private readonly Stopwatch stopwatch;
    private readonly StreamWriter timingLog;
    private readonly StreamWriter debugLog;
    private readonly string debugLogPath;
    private readonly FfmpegStartupGate gate;
    private int frameCount;
    private int startedWrites;
    private bool disposed;

    private FfmpegVideoEncoder(
        Process process,
        Stream stdin,
        Stopwatch stopwatch,
        StreamWriter timingLog,
        StreamWriter debugLog,
        string debugLogPath,
        FfmpegStartupGate gate)
    {
        this.process = process;
        this.stdin = stdin;
        this.stopwatch = stopwatch;
        this.timingLog = timingLog;
        this.debugLog = debugLog;
        this.debugLogPath = debugLogPath;
        // The SAME instance the stderr handler feeds, otherwise WaitForReady would wait on a gate
        // that never receives anything.
        this.gate = gate;
    }

    /// <summary>
    /// Everything between the input and the output: what happens to a picture on its way into the
    /// encoder, and the encoder's own options. Shared with <see cref="EncoderOpens"/>, whose answer is
    /// worth nothing unless it asks about exactly what the recording is going to use.
    /// </summary>
    private static IEnumerable<string> EncodingArguments(string encoder, int bitrateMbps) =>
    [
        // One picture out for every picture in: the capture times wait in a queue and are matched to
        // the encoded pictures in order. vfr resamples onto the frame rate the input claims and drops
        // what does not fit.
        "-an", "-fps_mode", "passthrough",

        // ffmpeg converts RGB with the BT.601 matrix unless told otherwise, and says nothing about it in
        // the stream. Players assume BT.709 for HD, so saturated colours came out wrong. setparams puts
        // the label there: scale only fills in the matrix and the range.
        // The crop makes the size even, which 4:2:0 needs: a desktop can be 1367 pixels wide.
        "-vf",
        "crop=trunc(iw/2)*2:trunc(ih/2)*2,scale=out_color_matrix=bt709:out_range=tv,format=yuv420p," +
        "setparams=range=tv:color_primaries=bt709:color_trc=bt709:colorspace=bt709",

        .. CodecArguments(encoder, bitrateMbps),

        // -g is a FRAME count, and WGC delivers a variable frame rate (measured 11-55 fps), so a
        // keyframe every N frames would land at an unpredictable interval in seconds. Clips are cut in
        // real time, so the I-frame interval is forced in seconds.
        "-force_key_frames", "expr:gte(t,n_forced*1)",
    ];

    /// <summary>
    /// The options of one encoder family. Each has its own names for the same things, and a name from
    /// another family is a hard error that ffmpeg reports only once the first picture has arrived.
    /// </summary>
    private static IEnumerable<string> CodecArguments(string encoder, int bitrateMbps)
    {
        if (IsSoftware(encoder))
        {
            // ultrafast, not a quality setting for its own sake: this is a real-time recorder and a slow
            // preset drops frames on the pipe. crf 20 is visually clean for gameplay. No bitrate here on
            // purpose: a CRF target IS the quality setting, and adding -b:v would only fight it.
            // No B-frames: pictures are timed in the order they leave the encoder.
            //
            // Left alone, x264 keeps a picture per thread and more in hand, 25 on a common CPU. Those
            // are the newest ones, missing from every clip, and on a still screen, which is encoded once
            // a second, no clip could be saved at all. With zerolatency and three threads it is two. The
            // slices zerolatency would cut are turned off: each would count as a picture here.
            return
            [
                "-c:v", encoder, "-preset", "ultrafast", "-tune", "zerolatency",
                "-x264-params", "sliced-threads=0:threads=3", "-crf", "20", "-bf", "0",
            ];
        }

        // Without a forced IDR the hardware encoders ignore -force_key_frames or answer it with an
        // I-frame that later pictures may refer past, and a clip can start on neither.
        string[] options =
            encoder.Contains("amf", StringComparison.OrdinalIgnoreCase) ? ["-quality", "speed", "-forced_idr", "1", "-bf", "0"]
            : encoder.Contains("qsv", StringComparison.OrdinalIgnoreCase) ? ["-preset", "veryfast", "-forced_idr", "1", "-bf", "0"]
            : ["-preset", "p1", "-forced-idr", "1"];

        // maxrate and bufsize scale with the target so the VBR window keeps the same 1.5x/2x ratio it
        // had at the old fixed 8M/12M/16M, instead of staying at constants that mean something quite
        // different at 2 Mbps than at 50.
        return
        [
            "-c:v", encoder, .. options,
            "-b:v", $"{bitrateMbps}M", "-maxrate", $"{bitrateMbps * 1.5:F0}M", "-bufsize", $"{bitrateMbps * 2}M",
        ];
    }

    private static bool IsSoftware(string encoder) =>
        encoder.StartsWith("libx", StringComparison.OrdinalIgnoreCase);

    /// <summary>A bare Win32Exception names neither ffmpeg nor what to do about it.</summary>
    private static Process Launch(ProcessStartInfo startInfo)
    {
        try
        {
            return Process.Start(startInfo) ?? throw new InvalidOperationException("ffmpeg did not start.");
        }
        catch (Win32Exception ex)
        {
            throw new InvalidOperationException(
                $"ffmpeg could not be started ({ex.Message}). Put ffmpeg.exe next to Clippy.exe or on PATH.", ex);
        }
    }

    /// <param name="clipPath">Only names the logs; the encoded stream leaves through stdout.</param>
    private static FfmpegVideoEncoder Start(
        string clipPath,
        int width,
        int height,
        int fps,
        string encoder,
        int bitrateMbps,
        Stopwatch stopwatch,
        string? logDirectory = null)
    {
        // Per-frame ground truth for PTS verification: swCaptureMs is the Stopwatch reading when the
        // frame arrived, swWriteDoneMs is when the last byte hit ffmpeg's stdin, systemTimeMs is the
        // WGC SystemRelativeTime (Windows' own capture clock), so pipeline delay is measurable.
        var timingLog = LogPaths.CreateCapped(LogPaths.Resolve(logDirectory, clipPath, ".video-timing.csv"));
        timingLog.WriteLine("frame,swCaptureMs,swWriteDoneMs,systemTimeMs,payloadBytes");

        var startInfo = new ProcessStartInfo
        {
            FileName = FfmpegLocator.Executable,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
        };

        foreach (var argument in new[]
        {
            // debug level is the only level that prints per-packet timing ("*** dropping frame N at ts M"),
            // which is how the frame loss of vfr was diagnosed. It is written to <clip>.video-ffmpeg-debug.log.
            "-hide_banner", "-loglevel", "debug", "-y",
            "-f", "rawvideo", "-pix_fmt", "bgra",
            "-s", $"{width}x{height}",
            // Confirmed over three 40-60 s runs: 0 dropped frames, PTS drift -0.71 us/frame, and a
            // constant ~9 ms pipeline delay (GPU copy + 8 MB write) against the capture instant.
            // That offset is constant, so it shifts the whole timeline without accumulating.
            // They are demuxer options, so they must precede the -i they apply to.
            // Per-frame wallclock PTS, unchanged from parts A-C: confirmed 0 dropped frames, no PTS
            // drift (-0.71 us/frame) and a constant ~9 ms pipeline delay. Phase 4.2 briefly removed it
            // to test whether absolute timestamps broke -force_key_frames; it did not, so it stays.
            "-use_wallclock_as_timestamps", "1",
            // The rate control plans its bits per picture from this. Raw video claims 25 when nobody
            // says otherwise, and a recording at 60 then runs at twice the bitrate that was asked for.
            "-framerate", $"{fps}",
            "-thread_queue_size", "1024",
            "-i", "-",
        }
        .Concat(EncodingArguments(encoder, bitrateMbps))
        .Concat(new[]
        {
            // Raw Annex B elementary stream, not an MP4 container. Phase 4: an elementary stream has
            // no container timestamps at all, which is exactly the problem mp4 caused in B/C (it
            // rebased start_time to 0 while m4a kept epoch, destroying the A/V relationship).
            // Raw Annex B to STDOUT, not to a file: the ring buffer slices these NAL units in memory.
            // An elementary stream carries no timestamps at all, which is exactly why every packet
            // gets its CaptureClockSeconds stamped here, on arrival, outside ffmpeg.
            "-f", "h264", "pipe:1",
        }))
        {
            startInfo.ArgumentList.Add(argument);
        }

        var process = Launch(startInfo);

        // ffmpeg's debug log is the evidence for where frames go; it goes to the log directory under
        // the name this run was given, and Dispose reads it back to say why ffmpeg stopped.
        // The handler must be attached before BeginErrorReadLine, and the async reader owns stderr
        // from then on, so Dispose must not call ReadToEnd.
        var debugLogPath = LogPaths.Resolve(logDirectory, clipPath, ".video-ffmpeg-debug.log");
        var debugLog = LogPaths.CreateCapped(debugLogPath);
        var gate = new FfmpegStartupGate();
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null)
                return;
            gate.OnLine(e.Data);
            lock (debugLog)
                debugLog.WriteLine(e.Data);
        };
        process.BeginErrorReadLine();

        var stdin = process.StandardInput.BaseStream;
        return new FfmpegVideoEncoder(process, stdin, stopwatch, timingLog, debugLog, debugLogPath, gate);
    }

    /// <summary>
    /// Starts ffmpeg, falling back to a software encoder if the requested one cannot be used here.
    ///
    /// That has to be known before the recording starts. ffmpeg opens its encoder only when the first
    /// picture arrives, so it accepts any arguments, stays alive, and then dies in the middle of the
    /// recording. So the question is asked twice before any picture is captured: no NVIDIA driver at all
    /// means the answer in microseconds, and one throwaway picture through the real arguments says the
    /// rest. Either way the recorder lands on libx264 instead of vanishing, which is the difference
    /// between "records at 30 fps in software" and "crashes".
    /// </summary>
    public static FfmpegVideoEncoder StartWithFallback(
        string clipPath,
        int width,
        int height,
        int fps,
        string encoder,
        int bitrateMbps,
        Stopwatch stopwatch,
        string? logDirectory = null)
    {
        const string software = "libx264";

        if (!IsSoftware(encoder))
        {
            // Ask the driver, not ffmpeg, for the cheap half of the question. ffmpeg needs ~9 seconds to
            // admit there is no NVIDIA driver at all (it retries every CUDA DLL), which is too long to
            // spend on the frame thread; LoadLibrary answers the same thing in microseconds.
            var problem = encoder.Contains("nvenc", StringComparison.OrdinalIgnoreCase) && !NvidiaDriverPresent()
                ? "it needs an NVIDIA driver, which this machine does not have"
                : EncoderOpens(encoder, width, height, fps, bitrateMbps);
            if (problem is not null)
            {
                var report = $"Video: {encoder} cannot encode {width}x{height} here ({problem}). " +
                             $"Falling back to {software} -- recording works, just on the CPU.";
                Console.WriteLine(report);
                UpdateService.LogDiagnostic(report);
                encoder = software;
            }
        }

        return Start(clipPath, width, height, fps, encoder, bitrateMbps, stopwatch, logDirectory);
    }

    /// <summary>
    /// True once ffmpeg has exited without being asked to: the encoder rejected the stream, the disk
    /// filled up, the driver reset. The recorder polls this and stops, instead of writing into a dead
    /// pipe frame after frame and only finding out during teardown.
    /// </summary>
    public bool Failed
    {
        get
        {
            if (disposed)
                return false;
            try
            {
                return process.HasExited;
            }
            catch (InvalidOperationException)
            {
                return true;
            }
        }
    }

    /// <summary>
    /// True if the NVIDIA driver is importable at all.
    ///
    /// Asking ffmpeg itself ("can you open h264_nvenc?") is the precise answer but costs ~9 seconds on
    /// a machine with no GPU -- measured on an Intel-only laptop, where ffmpeg retries every CUDA DLL
    /// before giving up. That ran on the frame thread and ate an entire 6-second recording. A failed
    /// LoadLibrary is the same answer in microseconds: no driver, no nvenc, no reason to start ffmpeg.
    /// </summary>
    private static bool NvidiaDriverPresent()
    {
        foreach (var library in new[] { "nvEncodeAPI64.dll", "nvcuda.dll" })
        {
            if (NativeLibrary.TryLoad(library, out var handle))
            {
                NativeLibrary.Free(handle);
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Encodes one throwaway picture of the real size with the real arguments. Null when that works,
    /// otherwise what ffmpeg said. The size matters as much as the options: H.264 on NVENC ends at 4096
    /// pixels, and an encoder that opens for a small picture says nothing about a wide desktop.
    /// Only worth its cost once the NVIDIA driver question is answered, because "no driver" is the answer
    /// ffmpeg takes ~9 seconds to reach.
    /// </summary>
    private static string? EncoderOpens(string encoder, int width, int height, int fps, int bitrateMbps)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = FfmpegLocator.Executable,
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
        };

        foreach (var argument in new[]
        {
            "-hide_banner", "-loglevel", "error", "-nostdin",
            "-f", "lavfi", "-i", $"color=black:s={width}x{height}:r={fps},format=bgra",
            "-frames:v", "1",
        }
        .Concat(EncodingArguments(encoder, bitrateMbps))
        .Concat(["-f", "null", "-"]))
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var probe = Launch(startInfo);

        // Reading starts before the wait: a probe that fills the pipe buffer would otherwise block
        // forever against a caller that is not reading yet.
        var stderr = probe.StandardError.ReadToEndAsync();
        if (!probe.WaitForExit(15_000))
        {
            try
            {
                probe.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // It exited between the timeout and the kill, which is still far too late.
            }

            return "no answer within 15 s";
        }

        if (probe.ExitCode == 0)
            return null;

        var reason = stderr.GetAwaiter().GetResult().Trim();
        return reason.Length == 0 ? "no reason given" : reason.Split('\n')[0].Trim();
    }

    private Thread? drain;
    private byte[]? sps;
    private byte[]? pps;
    private RingBuffer? ring;

    // Real capture times, taken in OnFrameArrived before any processing, in the order the frames were
    // handed to ffmpeg. The elementary stream on stdout carries no timestamps at all, and timestamping
    // at Read() time is far too coarse: one 64K read covers several frames, so they all collapse onto
    // the same clock value and the muxer sees duplicate DTS. So the time is carried across here, in
    // order, and each VCL NAL on the way out consumes the next one.
    private readonly Queue<double> captureTimes = new();
    private int captureTimeCount;
    private int accessUnitCount;

    /// <summary>
    /// Records the capture time of a frame that is about to be written to ffmpeg. Must be called
    /// immediately before <see cref="Write"/> so the queue order matches the byte order.
    /// </summary>
    public void EnqueueCaptureTime(double captureClockSeconds)
    {
        lock (captureTimes)
        {
            var n = captureTimeCount++;
            if (n < 10)
            {
                Console.WriteLine($"[vq] in  #{n} ts={captureClockSeconds:F4} depth={captureTimes.Count}");
            }

            captureTimes.Enqueue(captureClockSeconds);
        }
    }

    /// <summary>Frames written in, versus access units seen out. Equal means no drops or reordering.</summary>
    public (int Captured, int AccessUnits) TimingCounts => (captureTimeCount, accessUnitCount);

    /// <summary>
    /// Reads ffmpeg's stdout on a background thread, splits it into NAL units and pushes each into the
    /// ring buffer stamped with the capture clock at the moment the bytes ARRIVED. The elementary stream
    /// carries no timestamps at all, so this is the only place the timeline is established.
    /// </summary>
    public void StartDrain(RingBuffer target)
    {
        ring = target;
        var stdout = process.StandardOutput.BaseStream;
        var parser = new AnnexBParser();
        var buffer = new byte[64 * 1024];
        var clock = stopwatch;

        drain = new Thread(() =>
        {
            try
            {
                int read;
                while ((read = stdout.Read(buffer, 0, buffer.Length)) > 0)
                {
                    parser.Append(buffer.AsSpan(0, read), clock.Elapsed.TotalSeconds, Push);
                }

                parser.Flush(clock.Elapsed.TotalSeconds, Push);
            }
            catch (IOException)
            {
                // ffmpeg closed stdout on shutdown; packets already pushed stay in the ring.
            }
        })
        { IsBackground = true, Name = "clippy-h264-drain" };
        drain.Start();
        Console.WriteLine($"[sync] video drain thread start at {clock.Elapsed.TotalSeconds:F3}s");
    }

    private void Push(ReadOnlySpan<byte> data, bool isIdr, double readClockSeconds)
    {
        var type = data[0] & 0x1F;
        if (type == 7)
        {
            if (sps is null)
            {
                sps = data.ToArray();
                Console.WriteLine($"[params] first SPS seen at {readClockSeconds:R} ({data.Length} bytes)");
            }
        }
        else if (type == 8)
        {
            if (pps is null)
            {
                pps = data.ToArray();
                Console.WriteLine($"[params] first PPS seen at {readClockSeconds:R} ({data.Length} bytes)");
            }
        }

        // Only a VCL NAL is a picture, so only a VCL NAL consumes a capture time. Non-VCL NALs travel
        // with whatever picture follows them and must not shift the timeline.
        var isVcl = type is >= 1 and <= 5;
        var captureSeconds = readClockSeconds;
        if (isVcl)
        {
            lock (captureTimes)
            {
                if (captureTimes.Count > 0)
                {
                    captureSeconds = captureTimes.Dequeue();
                }

                var m = accessUnitCount++;
                if (m < 10)
                {
                    // remaining AFTER this dequeue: how many timestamps were still waiting when the
                    // encoder produced this access unit. A large value means the encoder is lagging
                    // behind the capture; a small one means they are in step.
                    Console.WriteLine($"[vq] out #{m} ts={captureSeconds:F4} remaining={captureTimes.Count}");
                }
            }
        }

        ring!.Push(data, captureSeconds, isIdr);
    }

    /// <summary>Parameter sets captured from the live stream, needed for the muxer avcC box.</summary>
    public byte[]? Sps => sps;

    public byte[]? Pps => pps;

    /// <summary>Blocks until the stdout drain thread has finished, or the timeout expires.</summary>
    public void WaitForDrain(TimeSpan timeout) => drain?.Join(timeout);



    /// <summary>
    /// Blocks until ffmpeg opened its input. MUST be called only after the first Write: a rawvideo
    /// input is probed by actually reading a frame, so ffmpeg cannot reach the ready marker until
    /// data arrives. Waiting before writing would deadlock against the write that unblocks it.
    /// </summary>
    public bool WaitForReady(TimeSpan timeout)
    {
        var ready = gate.WaitForReady(timeout);
        if (!ready)
            Console.WriteLine("Video: ffmpeg did not report input-ready within the timeout; continuing anyway.");
        return ready;
    }

    public void Write(byte[] bgraPixels, double systemTimeMs)
    {
        if (disposed)
            throw new ObjectDisposedException(nameof(FfmpegVideoEncoder));

        var index = ++startedWrites;
        var captureMs = stopwatch.Elapsed.TotalMilliseconds;

        // Log BEFORE the pipe write: the row is proof the write was attempted. A row with no
        // matching DONE is a write that is still blocked inside stdin.Write.
        timingLog!.WriteLine(string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"{index},{captureMs:F3},0,{systemTimeMs:F3},{bgraPixels.Length}"));

        stdin.Write(bgraPixels);

        frameCount++;
        timingLog.WriteLine(string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"{index},{captureMs:F3},{stopwatch.Elapsed.TotalMilliseconds:F3},{systemTimeMs:F3},{bgraPixels.Length}"));
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;

        // Closing stdin is ffmpeg's end-of-stream signal; it then hands over the last pictures and exits.
        try
        {
            stdin.Close();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // ffmpeg died first; the exit code below reports it.
        }

        if (!process.WaitForExit(30_000))
        {
            process.Kill(entireProcessTree: true);
            throw new InvalidOperationException("ffmpeg did not exit within 30s and was killed.");
        }

        // stderr is consumed by the async reader above; wait for it to drain so the log is complete.
        process.WaitForExit();

        // Release the file handles before reading: a live StreamWriter locks its file exclusively.
        // The stderr reader thread writes debugLog under lock(debugLog); Dispose must take the same
        // lock or it can dispose the writer mid-write.
        lock (debugLog)
        {
            timingLog.Dispose();
            debugLog.Dispose();
        }
        // Reading it back must not be able to fail the teardown: a missing or unreadable log is a
        // nuisance, whereas throwing here would mask the exit code that actually explains why ffmpeg
        // stopped. The message below then simply has nothing to quote.
        string stderr = "";
        try
        {
            stderr = File.Exists(debugLogPath)
                ? string.Join(Environment.NewLine, File.ReadAllLines(debugLogPath))
                : "";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"ffmpeg log {debugLogPath} could not be read: {ex.GetType().Name}.");
        }

        if (process.ExitCode != 0)
            throw new InvalidOperationException($"ffmpeg exited with {process.ExitCode}: {stderr}");

        if (stderr.Length > 0)
            Console.WriteLine($"ffmpeg log: {debugLogPath}");

        process.Dispose();
    }
}




