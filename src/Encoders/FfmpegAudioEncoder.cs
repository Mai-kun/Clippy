using System.Collections.Concurrent;

namespace Clippy;

/// <summary>
/// Encodes system audio in its own ffmpeg process, writing raw PCM to its own stdin.
///
/// Why a separate process: one ffmpeg with two live inputs deadlocked. With both open at once it
/// read 6 audio packets out of ~450 while video flowed perfectly, because the demuxer interleaves
/// reads and one side starves the other. Two processes have one input each, so neither blocks the
/// other. Time stamps do not come from ffmpeg at all: <see cref="AudioTimeline"/> derives them from the
/// capture clock the video uses.
///
/// ponytail: WASAPI delivers 10 ms packets, so a bounded queue (~5 s) absorbs bursts without unbounded
/// growth. Overflow is counted, never silent.
/// </summary>
internal sealed class FfmpegAudioEncoder : IAudioEncoder
{
    private const int QueueLimit = 512;

    // WASAPI reports qpcPosition in 100 ns units whatever the performance counter's own frequency is.
    private const double QpcPositionsPerSecond = 10_000_000.0;

    private const int MaxPooledBytes = 256 * 1024;

    // Silence is written in pieces of this one buffer: zero is silence in every PCM format.
    private static readonly byte[] Silence = new byte[32 * 1024];

    private readonly FfmpegProcess ffmpeg;
    private readonly ConcurrentQueue<(byte[] Data, int Length, double Seconds, bool AfterLoss)> queue = new();
    private readonly ConcurrentStack<byte[]> bufferPool = new();
    private readonly AutoResetEvent signal;
    internal bool SignalReleased => signal.SafeWaitHandle.IsClosed;
    private readonly Thread pump;

    // The timeline is anchored to the shared-clock time of the FIRST audio sample. Every ADTS frame then
    // gets an exact time from its ordinal, because AAC-LC frames are always 1024 samples:
    //     time(frame k) = anchor + k * 1024 / sampleRate
    //
    // This replaces reading the clock when the bytes come back out of the pipe, which carried the
    // whole AAC + queue + pipe latency into every timestamp and appeared as a constant ~245 ms
    // audio offset. It also does NOT need a per-packet FIFO: at 48 kHz a 10 ms WASAPI packet is
    // 480 samples, so packets and AAC frames are not 1:1 (~2.13 packets per frame). One Dequeue per
    // frame would be wrong; the sample counter is exact regardless of packet sizes.
    private readonly AudioTimeline timeline;

    /// <summary>The single hardware zero shared with the video track.</summary>
    private readonly double masterZeroSeconds;

    /// <summary>Bytes per PCM sample frame (channels * bytes/sample), taken from the real endpoint format.</summary>
    private readonly int bytesPerSampleFrame;

    private int frameOrdinal;
    private bool lostPacket;
    private int bufferCount;
    private int droppedBuffers;
    private volatile bool disposed;

    /// <param name="clipPath">Only names the log; the encoded stream leaves through stdout.</param>
    public FfmpegAudioEncoder(string clipPath, AudioCapture format, double masterZeroSeconds, string? logDirectory)
    {
        this.masterZeroSeconds = masterZeroSeconds;
        timeline = new AudioTimeline(format.SampleRate);
        bytesPerSampleFrame = format.BlockAlign;
        ffmpeg = new FfmpegProcess("Audio",
        [
            .. FfmpegArguments.Logging,
            .. format.FormatArguments,
            "-i", "-",
            "-vn",
            // Two channels whatever the device has, as from the Media Foundation encoder, which can have
            // made the sound in front of this one.
            "-c:a", "aac", "-b:a", "192k", "-ac", "2",
            // Raw ADTS on stdout, not an m4a container: the history holds single frames, and there are
            // no time stamps in it to disagree with the video about where time starts.
            "-f", "adts", "pipe:1",
        ], LogPaths.Resolve(logDirectory, clipPath, ".audio-ffmpeg-debug.log"));

        try
        {
            signal = new AutoResetEvent(false);
            pump = new Thread(Pump) { IsBackground = true, Name = "clippy-audio-encoder" };
            pump.Start();
        }
        catch
        {
            signal?.Dispose();
            ffmpeg.Dispose();
            throw;
        }
    }

    public bool Failed => disposed || ffmpeg.HasExited;

    /// <summary>
    /// Splits what ffmpeg writes into ADTS frames and pushes each into the ring. A frame's time comes from
    /// its ordinal on the audio timeline, never from when its bytes happened to be read.
    /// </summary>
    public void StartDrain(RingBuffer target)
    {
        var parser = new AdtsFrameParser();
        ffmpeg.StartReading(data => parser.Append(data, 0, (frame, _) =>
            target.Push(frame, timeline.FrameTime(frameOrdinal++), isKeyframe: true)));
    }

    /// <summary>Queues one buffer. Never blocks: a dedicated thread owns ffmpeg's stdin.</summary>
    public void Write(ReadOnlySpan<byte> samples, long qpcPosition)
    {
        if (disposed)
            return;

        // The loss travels with the next packet that does get through, so the timeline can put silence
        // where the lost one was instead of moving everything after it.
        if (queue.Count >= QueueLimit)
        {
            droppedBuffers++;
            lostPacket = true;
            return;
        }

        if (!bufferPool.TryPop(out var buf) || buf.Length < samples.Length)
            buf = new byte[Math.Max(samples.Length, 16384)];
        samples.CopyTo(buf);

        // Both tracks subtract the SAME hardware zero, taken once before WGC and WASAPI existed. Deriving
        // the zero here instead -- from Stopwatch.GetTimestamp() minus elapsed -- put "zero" hundreds of
        // milliseconds late, after the audio device had been created, and that entire delay landed in
        // every audio timestamp.
        var seconds = (qpcPosition / QpcPositionsPerSecond) - masterZeroSeconds;
        queue.Enqueue((buf, samples.Length, seconds, lostPacket));
        lostPacket = false;
        bufferCount++;
        try { signal.Set(); }
        catch (ObjectDisposedException) when (disposed) { }
    }

    // The writer and the shutdown path both use the wake event. A bounded join
    // can time out, so the last of the two to finish releases it.
    private int signalUsers = 2;
    private void ReleaseSignal()
    {
        if (Interlocked.Decrement(ref signalUsers) == 0) signal.Dispose();
    }

    private void Pump()
    {
        try { WritePackets(); }
        finally { ReleaseSignal(); }
    }

    private void WritePackets()
    {
        while (!disposed || !queue.IsEmpty)
        {
            signal.WaitOne(200);
            while (queue.TryDequeue(out var item))
            {
                try
                {
                    // No Flush: ~100 tiny pipe writes per second was measurably worse for ffmpeg
                    // than letting the pipe coalesce them. The stream is byte-oriented, so both the
                    // content and the order are unchanged.
                    var placement = timeline.Place(item.Seconds, item.Length / bytesPerSampleFrame, item.AfterLoss);
                    for (var left = placement.SilenceFrames; left > 0;)
                    {
                        var frames = Math.Min(left, Silence.Length / bytesPerSampleFrame);
                        ffmpeg.Input.Write(Silence.AsSpan(0, frames * bytesPerSampleFrame));
                        left -= frames;
                    }

                    var skipped = placement.SkipFrames * bytesPerSampleFrame;
                    ffmpeg.Input.Write(item.Data.AsSpan(skipped, item.Length - skipped));
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException)
                {
                    // ffmpeg is gone, or did not take the rest in time; stop rather than spin on a broken pipe.
                    return;
                }
                finally
                {
                    // The pool never shrinks, so an oversized buffer would stay for good.
                    if (bufferPool.Count < 32 && item.Data.Length <= MaxPooledBytes)
                        bufferPool.Push(item.Data);
                }
            }
        }
    }

    public void Dispose()
    {
        if (disposed)
            return;

        // What is queued goes in first: those buffers are real audio, and closing the input early would
        // silently cut the tail of the recording.
        disposed = true;
        signal.Set();
        ReleaseSignal();
        pump.Join(TimeSpan.FromSeconds(10));
        ffmpeg.Dispose();

        Console.WriteLine(droppedBuffers > 0
            ? $"Audio: {bufferCount} buffers, {droppedBuffers} dropped (encoder could not keep up)."
            : $"Audio: {bufferCount} buffers encoded, none dropped.");
    }
}
