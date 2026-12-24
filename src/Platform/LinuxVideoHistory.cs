#if LINUX
namespace Clippy;

/// <summary>
/// The replay ring and its disk tail, tied to the one stream format whose packets they hold.
///
/// A clip carries a single set of parameter sets, the newest, so a packet from before a codec,
/// resolution or encoder change cannot be decoded in it. The history therefore starts over with the
/// first data of a stream in another format -- not when the switch is asked for, because a pipeline
/// that then fails to start should not have cost anything. A new bitrate keeps the format: with
/// NVENC it changes no more than the tier and level the parameter sets announce.
/// </summary>
internal sealed class LinuxVideoHistory(RingBuffer ring, DiskSpooler? spool)
{
    public RingBuffer Ring => ring;

    /// <summary>
    /// Held while the history starts over, and by an export while it reads the parameter sets and
    /// slices the packets that belong to them.
    /// </summary>
    public object Gate { get; } = new();

    private string? format;

    /// <summary>Called by the capture thread before it stores anything of a stream in this format.</summary>
    public void Enter(string newFormat)
    {
        if (newFormat == format)
            return;
        lock (Gate)
        {
            if (format is not null && ring.Count > 0)
            {
                Console.WriteLine($"Video: the stream is now {newFormat}, it was {format}; the replay history starts over.");
                // The disk tail first: it also has to refuse what its writer thread has queued.
                spool?.Reset(ring.NewestSeconds);
                ring.Clear();
            }
            format = newFormat;
        }
    }
}
#endif
