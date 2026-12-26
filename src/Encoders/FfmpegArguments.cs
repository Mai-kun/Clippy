namespace Clippy;

/// <summary>
/// The ffmpeg options that both systems record with. There is one copy, because most of them answer a
/// fault that was found on one system and would be there on the other as well.
/// </summary>
internal static class FfmpegArguments
{
    /// <summary>The stats would be a line twice a second for as long as the recorder runs.</summary>
    public static readonly string[] Logging = ["-hide_banner", "-loglevel", "info", "-nostats"];

    /// <summary>
    /// The filter that makes 4:2:0 with the colours of HD video. ffmpeg converts RGB with the BT.601 matrix
    /// unless told otherwise, and says nothing about it in the stream. Players assume BT.709 for HD, so
    /// saturated colours came out wrong. setparams puts the label there: scale only fills in the matrix
    /// and the range.
    /// </summary>
    public const string ToYuv = "scale=out_color_matrix=bt709:out_range=tv,format=yuv420p," +
        "setparams=range=tv:color_primaries=bt709:color_trc=bt709:colorspace=bt709";

    /// <summary>
    /// -g is a FRAME count, and the frame rate varies (measured 11-55 fps), so a keyframe every N frames
    /// would land at an unpredictable interval in seconds. Clips are cut in real time, so the I-frame
    /// interval is forced in seconds. They count from the last keyframe and not from the start: after a
    /// night in which the PC slept, every picture would become one until there was one for each second of
    /// the night.
    /// </summary>
    public static readonly string[] KeyframeEverySecond =
        ["-force_key_frames", "expr:isnan(prev_forced_t)+gte(t,prev_forced_t+1)"];

    public static bool IsSoftware(string encoder) =>
        encoder.StartsWith("libx", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The options of one encoder family. Each has its own names for the same things, and a name from
    /// another family is a hard error that ffmpeg reports only once the first picture has arrived.
    /// </summary>
    public static string[] Codec(string encoder, int bitrateMbps)
    {
        if (IsSoftware(encoder))
        {
            // ultrafast, not a quality setting for its own sake: this is a real-time recorder and a slow
            // preset drops frames on the pipe. crf 20 is visually clean for gameplay. No bitrate here on
            // purpose: a CRF target IS the quality setting, and adding -b:v would only fight it.
            // No B-frames: pictures are timed in the order they leave the encoder.
            //
            // Left alone, x264 keeps a picture per thread and more in hand, 25 on a common CPU, and x265
            // about ten. Those are the newest ones, missing from every clip, and on a still screen, which
            // is encoded once a second, no clip could be saved at all. With zerolatency and this many
            // threads it is two. The number has to be given: ffmpeg overrides the tune with one of its
            // own. The slices zerolatency would cut in x264 are turned off: each would count as a picture
            // here.
            string[] threads = encoder.Equals("libx265", StringComparison.OrdinalIgnoreCase)
                ? ["-x265-params", "frame-threads=2"]
                : ["-x264-params", "sliced-threads=0:threads=3"];
            return ["-c:v", encoder, "-preset", "ultrafast", "-tune", "zerolatency", .. threads, "-crf", "20", "-bf", "0"];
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
}
