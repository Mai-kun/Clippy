#if LINUX
namespace Clippy;

/// <summary>
/// The replay ring and its optional Hybrid disk tail, tied to one stream format.
///
/// A clip carries a single set of parameter sets, the newest, so a packet from before a codec,
/// resolution or encoder change cannot be decoded in it. The history therefore starts over with the
/// first data of a stream in another format -- not when the switch is asked for, because a pipeline
/// that then fails to start should not have cost anything. A bitrate edit can keep history
/// when the replacement encoder produces the same stream description.
/// </summary>
internal sealed class LinuxVideoHistory(RingBuffer ring, DiskSpooler? spool)
{
    public RingBuffer Ring => ring;

    /// <summary>
    /// Protects the stream description and its generation. Never held while reading the disk tail.
    /// </summary>
    public object Gate { get; } = new();
    public long Generation { get; private set; }

    private volatile string? format;
    private (int Width, int Height)? pictureSize;
    private readonly Dictionary<int, byte[]> headers = [];

    // Called under Gate, with the same immutable bytes the pipeline exposes to exports.
    // An encoder can change its parameter sets without changing its name or dimensions.
    public void EnterHeader(string newFormat, (int Width, int Height)? size, int type, byte[] bytes)
    {
        Enter(newFormat, size);
        if (headers.TryGetValue(type, out var previous) && !previous.AsSpan().SequenceEqual(bytes))
        {
            ClearPictures();
            Generation++;
        }
        headers[type] = bytes;
    }

    public void ResetSource()
    {
        lock (Gate)
        {
            ClearPictures();
            pictureSize = null;
            format = null;
            Generation++;
        }
    }

    private void ClearPictures()
    {
        headers.Clear();
        // The disk tail first: it also has to refuse what its writer thread has queued.
        spool?.Reset(ring.NewestSeconds);
        ring.Clear();
    }

    /// <summary>Called by the capture thread before it stores anything of a stream in this format.</summary>
    public void Enter(string newFormat, (int Width, int Height)? size = null)
    {
        if (size is null && newFormat == format)
            return;
        lock (Gate)
        {
            // A replacement encoder can announce a new pixel size in its SPS even when
            // the portal still reports the same logical desktop dimensions.
            if (newFormat == format && (size is null || pictureSize is null || size == pictureSize))
            {
                pictureSize ??= size;
                return;
            }
            if (format is not null)
                ClearPictures();
            Generation++;
            pictureSize = size;
            format = newFormat;
        }
    }

    public RingBuffer.ReplaySnapshot? SliceReplay(
        long generation, RingBuffer audio, DiskSpooler? audioSpool, double from, double to)
    {
        var saved = ClipBuilder.SliceReplay(ring, audio, spool, audioSpool, from, to);
        // A -> B -> A is still a change. The snapshot may have come from B.
        lock (Gate)
            if (generation == Generation) return saved;
        saved.Dispose();
        return null;
    }
}
#endif
