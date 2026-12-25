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
    private readonly FfmpegProcess ffmpeg;
    private readonly int width;
    private readonly int height;
    private readonly AnnexBParser parser = new();

    // Real capture times, in the order the pictures were handed to ffmpeg. The elementary stream carries
    // no timestamps at all, and the moment its bytes are read is far too coarse: one read covers several
    // pictures. So the times wait here, and each picture on the way out takes the next one.
    private readonly Queue<double> captureTimes = new();

    // Reader thread only.
    private byte[]? sps;
    private byte[]? pps;
    private double captureSeconds;

    private volatile StreamFormat? format;
    private RingBuffer? ring;
    private bool disposed;

    /// <param name="clipPath">Only names the log; the encoded stream leaves through stdout.</param>
    private FfmpegVideoEncoder(
        string clipPath, int width, int height, int fps, string encoder, int bitrateMbps, string? logDirectory)
    {
        // What the crop in EncodingArguments leaves of the picture.
        this.width = width & ~1;
        this.height = height & ~1;
        ffmpeg = new FfmpegProcess(
            "Video", Arguments(width, height, fps, encoder, bitrateMbps),
            LogPaths.Resolve(logDirectory, clipPath, ".video-ffmpeg-debug.log"));
    }

    /// <summary>
    /// Everything between the input and the output: what happens to a picture on its way into the
    /// encoder, and the encoder's own options. Shared with <see cref="WhyNot"/>, whose answer is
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
        // real time, so the I-frame interval is forced in seconds. They count from the last keyframe
        // and not from the start: after a night in which the PC slept, every picture would become one
        // until there was one for each second of the night.
        "-force_key_frames", "expr:isnan(prev_forced_t)+gte(t,prev_forced_t+1)",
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

    private static IEnumerable<string> Arguments(int width, int height, int fps, string encoder, int bitrateMbps) =>
    [
        // The stats would be a line twice a second for as long as the recorder runs.
        "-hide_banner", "-loglevel", "info", "-nostats",
        "-f", "rawvideo", "-pix_fmt", "bgra",
        "-s", $"{width}x{height}",
        // Demuxer options, so they precede the -i they apply to. The time a picture arrives is as good a
        // clock as any for -force_key_frames; no time stamp of ffmpeg ever reaches a clip.
        "-use_wallclock_as_timestamps", "1",
        // The rate control plans its bits per picture from this. Raw video claims 25 when nobody
        // says otherwise, and a recording at 60 then runs at twice the bitrate that was asked for.
        "-framerate", $"{fps}",
        "-thread_queue_size", "1024",
        "-i", "-",
        .. EncodingArguments(encoder, bitrateMbps),
        // Raw Annex B on stdout, not a file or an MP4: the history holds single NAL units, and a
        // container would bring time stamps of its own.
        "-f", "h264", "pipe:1",
    ];

    /// <summary>
    /// Starts ffmpeg, falling back to a software encoder if the requested one cannot be used here.
    ///
    /// That has to be known before the recording starts. ffmpeg opens its encoder only when the first
    /// picture arrives, so it accepts any arguments, stays alive, and then dies in the middle of the
    /// recording. libx264 is asked as well: some builds of ffmpeg come without it, and a recorder that
    /// starts one of them again and again looks as if it recorded.
    /// </summary>
    /// <exception cref="InvalidOperationException">There is no ffmpeg, or it can encode with neither.</exception>
    public static FfmpegVideoEncoder StartWithFallback(
        string clipPath,
        int width,
        int height,
        int fps,
        string encoder,
        int bitrateMbps,
        string? logDirectory = null)
    {
        const string software = "libx264";

        var problem = WhyNot(encoder, width, height, fps, bitrateMbps);
        if (problem is not null && encoder != software)
        {
            var report = $"Video: {encoder} cannot encode {width}x{height} here ({problem}). " +
                         $"Falling back to {software}, which runs on the CPU.";
            Console.WriteLine(report);
            UpdateService.LogDiagnostic(report);
            encoder = software;
            problem = WhyNot(encoder, width, height, fps, bitrateMbps);
        }

        if (problem is not null)
            throw new InvalidOperationException($"ffmpeg cannot encode {width}x{height} with {encoder} ({problem}).");

        return new FfmpegVideoEncoder(clipPath, width, height, fps, encoder, bitrateMbps, logDirectory);
    }

    public StreamFormat? Format => format;

    /// <summary>
    /// ffmpeg ends without being asked to when the encoder rejects the stream or the driver resets.
    /// </summary>
    public bool Failed => disposed || ffmpeg.HasExited;

    /// <summary>
    /// True if the NVIDIA driver is importable at all.
    ///
    /// Asking ffmpeg itself ("can you open h264_nvenc?") is the precise answer but costs ~9 seconds on
    /// a machine with no GPU -- measured on an Intel-only laptop, where ffmpeg retries every CUDA DLL
    /// before giving up. That ran on the frame thread and ate an entire 6-second recording. A failed
    /// LoadLibrary is the same answer in microseconds: no driver, no nvenc, no reason to start ffmpeg.
    /// </summary>
    public static bool NvidiaDriverPresent()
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
    /// </summary>
    private static string? WhyNot(string encoder, int width, int height, int fps, int bitrateMbps)
    {
        // Ask the driver, not ffmpeg, for the cheap half of the question. ffmpeg needs ~9 seconds to
        // admit there is no NVIDIA driver at all (it retries every CUDA DLL), which is too long to
        // spend on the frame thread; LoadLibrary answers the same thing in microseconds.
        if (encoder.Contains("nvenc", StringComparison.OrdinalIgnoreCase) && !NvidiaDriverPresent())
            return "it needs an NVIDIA driver, which this machine does not have";

        using var probe = FfmpegProcess.Launch(
        [
            "-hide_banner", "-loglevel", "error", "-nostdin",
            "-f", "lavfi", "-i", $"color=black:s={width}x{height}:r={fps},format=bgra",
            "-frames:v", "1",
            .. EncodingArguments(encoder, bitrateMbps),
            // The real format as well: it is what refuses the encoder of another codec.
            "-f", "h264", "-y", "NUL",
        ], redirectInput: false);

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

    /// <summary>
    /// Splits what ffmpeg writes into NAL units and pushes each into the ring. This is the only place
    /// where they get a time.
    /// </summary>
    public void StartDrain(RingBuffer target)
    {
        ring = target;
        ffmpeg.StartReading(data => parser.Append(data, 0, Push));
    }

    private void Push(ReadOnlySpan<byte> unit, bool isIdr, double _)
    {
        if (format is null)
            ReadParameterSet(unit);

        // Only a picture consumes a capture time. Parameter sets and SEI travel with whatever picture
        // follows them, and share its time.
        lock (captureTimes)
        {
            if (captureTimes.TryPeek(out var next))
                captureSeconds = next;
            if (AnnexBParser.IsPicture(unit, hevc: false))
                captureTimes.TryDequeue(out var _);
        }

        ring!.Push(unit, captureSeconds, isIdr);
    }

    private void ReadParameterSet(ReadOnlySpan<byte> unit)
    {
        var type = unit[0] & 0x1F;
        if (type == 7)
            sps = unit.ToArray();
        else if (type == 8)
            pps = unit.ToArray();
        if (sps is not null && pps is not null)
            format = new StreamFormat(sps, pps, null, width, height);
    }

    /// <summary>One BGRA picture, top-down, without padding between the rows.</summary>
    public void Write(byte[] pixels, double captureClockSeconds)
    {
        // Before the pixels, so that the time is there when the picture comes out.
        lock (captureTimes)
            captureTimes.Enqueue(captureClockSeconds);
        ffmpeg.Input.Write(pixels);
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;

        ffmpeg.Dispose();

        // The parser holds the last unit back until something follows it.
        if (ring is not null)
            parser.Flush(0, Push);
        if (captureTimes.Count > 0)
            Console.WriteLine($"Video: {captureTimes.Count} pictures went into ffmpeg and never came out.");
    }
}
