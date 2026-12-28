using System.Collections.Concurrent;
using Microsoft.Win32.SafeHandles;

namespace Clippy;

/// <summary>
/// Tier 2 of the hybrid replay buffer -- the disk spool tail.
///
/// The ring (Tier 1) only ever holds the freshest RAM head of the capture; once <see cref="RingBuffer"/>
/// trims a packet it is handed here instead of being returned to the pool. A single background
/// thread appends the evicted packets to segment files under %TEMP%\Clippy\spool (one segment per
/// <see cref="SegmentSeconds"/> of capture time) and drops whole segments once the combined
/// RAM + disk history would exceed <c>maxHistorySeconds</c>.
///
/// Two invariants make the export path correct, and both matter:
///
///  1. Eviction is synchronous with removal. <see cref="Evict"/> is called by the ring while the
///     ring's own lock is held, so by the time a Slice returns, every packet no longer visible in
///     RAM has a sequence number. If admission failed, only packets after that gap can be exported.
///  2. <see cref="Flush"/> waits for the queue to be fully written before a read, so ReadRange
///     never misses a packet at the tail it is about to stitch onto the RAM head.
///
/// A segment is a file this process keeps open and no other one can open, and the system deletes it
/// together with the handle. That holds for a crash, a kill and a logoff too, where no code of ours
/// runs any more, so what the screen showed does not stay on the disk. The file is payload after
/// payload and nothing else; which packet is where is only in memory.
/// </summary>
internal sealed class DiskSpooler : IDisposable
{
    /// <summary>
    /// Nominal length of one on-disk segment. They are dropped whole, so up to this much more than the
    /// history is kept.
    /// </summary>
    public const double SegmentSeconds = 45.0;

    /// <summary>How much of the capture passes before a disk that failed is tried again.</summary>
    private const double RetrySeconds = 30.0;

    /// <summary>Where the tail lives. Deliberately in %TEMP%: it is a cache, not user data.</summary>
#if LINUX
    public static string RootDirectory => Path.Combine(LinuxUserFolder.Location, "spool");
#else
    public static string RootDirectory => Path.Combine(Path.GetTempPath(), "Clippy", "spool");
#endif

    private readonly string directory;
    private readonly string streamName;
    private readonly Func<double> maxHistorySeconds;
    private readonly double segmentSeconds;

    // At 50 Mbps the video allowance covers about 2.7 s of payload. Reserve
    // audio separately so the two writers together retain at most 17 MiB.
    // Also bound the overhead of many small NAL units.
    private const int MaxPendingPackets = 4096;
    private readonly int maxPendingBytes;
    private readonly BlockingCollection<(long Sequence, StoredPacket Packet)> queue = new(MaxPendingPackets);
    private long enqueued, droppedThrough;
    private double lastEvicted = double.NegativeInfinity;

    /// <summary>Guards the segments and the discard boundary.</summary>
    private readonly object gate = new();

    /// <summary><c>pending</c> = packets accepted but not yet written; <see cref="Flush"/> waits on it.</summary>
    private readonly object pendingGate = new();
    private int pending;
    private long queuedBytes, peakQueuedBytes, writtenBytes, writes;
    internal (long Pending, long Peak, long Bytes, long Writes) Profile
    {
        get { lock (pendingGate) return (queuedBytes, peakQueuedBytes, writtenBytes, writes); }
    }

    /// <summary>Oldest first; packets are appended to the last one.</summary>
    private readonly List<Segment> segments = [];
    private double discardUpTo = double.NegativeInfinity;
    private bool writeErrorLogged;
    private bool disposed;

    private readonly Thread writerThread;

    private sealed class Segment(SafeFileHandle file, double start)
    {
        public readonly SafeFileHandle File = file;
        public readonly double Start = start;

        /// <summary>What the file holds, in the order of the payloads in it.</summary>
        public readonly List<(double Time, int Length, bool IsKeyframe, long Sequence)> Packets = [];

        /// <summary>Bytes written so far, which is where the next payload goes.</summary>
        public long Length;

        public double End => Packets.Count > 0 ? Packets[^1].Time : Start;
    }

    /// <summary>
    /// How far back an export can reach, RAM and disk together: the longest clip the settings ask
    /// for, plus a margin for the keyframe the clip has to start on. A fixed depth made the 5-minute
    /// clip in the tray menu come out at a little over three. A recording of fixed length is one clip too,
    /// cut when it is over.
    /// </summary>
    public static double ReplayHistorySeconds(ClippyConfig config, TimeSpan? recording = null) =>
        Math.Max(190, Math.Max(recording?.TotalSeconds ?? 0, Math.Max(config.ShortClipSeconds, config.LongClipSeconds)) + 10);

    public DiskSpooler(
        string streamName,
        double maxHistorySeconds,
        string? directory = null,
        double segmentSeconds = SegmentSeconds)
        : this(streamName, () => maxHistorySeconds, directory, segmentSeconds)
    {
    }

    /// <param name="maxHistorySeconds">
    /// Read again at every prune, because the clip length can change in the tray while recording.
    /// </param>
    public DiskSpooler(
        string streamName,
        Func<double> maxHistorySeconds,
        string? directory = null,
        double segmentSeconds = SegmentSeconds)
    {
        this.streamName = streamName;
        maxPendingBytes = (streamName == "audio" ? 1 : 16) * 1024 * 1024;
        this.maxHistorySeconds = maxHistorySeconds;
        this.segmentSeconds = segmentSeconds;
        this.directory = directory ?? RootDirectory;

        writerThread = new Thread(WriteLoop)
        {
            IsBackground = true,
            Name = $"clippy-spool-{streamName}",
        };
        writerThread.Start();
    }

    /// <summary>
    /// Remove abandoned segments after acquiring the instance lock, even on a switch to Only RAM.
    /// A user can point the clips folder here, so never remove a directory recursively.
    /// </summary>
    public static void Cleanup() => Cleanup(RootDirectory);

    internal static void Cleanup(string directory)
    {
        try
        {
            if (!Directory.Exists(directory) || (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                return;

            foreach (var path in Directory.EnumerateFiles(directory, "*.tmp"))
            {
                var name = Path.GetFileNameWithoutExtension(path);
                var current = (name.StartsWith("video-", StringComparison.Ordinal) || name.StartsWith("audio-", StringComparison.Ordinal))
                    && name.Length == 38 && Guid.TryParseExact(name.AsSpan(6), "N", out _);
                var legacy = (name.StartsWith("spool_video_", StringComparison.Ordinal) || name.StartsWith("spool_audio_", StringComparison.Ordinal))
                    && name.Length > 12 && !name.AsSpan(12).ContainsAnyExceptInRange('0', '9');
                if (!current && !legacy)
                    continue;

                try { File.Delete(path); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Console.WriteLine($"Spool: could not delete {path} ({ex.Message}).");
                }
            }
            if (!Directory.EnumerateFileSystemEntries(directory).Any())
                Directory.Delete(directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"Spool: could not clean {directory} ({ex.Message}); retried at the next start.");
        }
    }

    /// <summary>
    /// Receives a packet the RAM head just trimmed. Called by <see cref="RingBuffer"/> under the
    /// ring's lock, so it must stay cheap and must not do I/O: bump the pending counter, enqueue,
    /// and let the writer thread own the disk. If this spooler is shutting down the packet is
    /// released here instead, so no rented buffer leaks.
    /// </summary>
    public void Evict(StoredPacket packet)
    {
        lock (pendingGate)
        {
            lastEvicted = packet.CaptureClockSeconds;
            long sequence = ++enqueued;
            int bytes = packet.Data.Length;
            if (!disposed && pending < MaxPendingPackets && bytes <= maxPendingBytes - queuedBytes &&
                queue.TryAdd((sequence, packet)))
            {
                pending++;
                queuedBytes += bytes;
                peakQueuedBytes = Math.Max(peakQueuedBytes, queuedBytes);
                return;
            }

            droppedThrough = sequence;
        }
        packet.Release();
    }

    /// <summary>Blocks until every queued packet is in its segment. Export reads only after this.</summary>
    public void Flush()
    {
        lock (pendingGate)
        {
            while (pending > 0)
                Monitor.Wait(pendingGate);
        }
    }

    /// <summary>
    /// Packets with capture time in [from, to], read back from the segments in time order.
    /// Returns plain GC-owned arrays -- the same contract as <see cref="RingBuffer.Slice"/>: callers
    /// must not release them, and nothing here returns buffers to the pool.
    /// </summary>
    public List<StoredPacket> ReadRange(double from, double to, long through = long.MaxValue)
    {
        lock (gate)
        {
            long after;
            lock (pendingGate) after = droppedThrough;
            var result = new List<StoredPacket>(capacity: segments.Sum(s => s.Packets.Count));
            foreach (var segment in segments)
            {
                if (segment.End < from || segment.Start > to)
                    continue;

                try
                {
                    Read(segment, from, to, after, through, result);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // A clip has to run on without a hole up to now, so what lies before the one that
                    // just appeared is of no use either.
                    Console.WriteLine($"Spool [{streamName}]: disk read failed ({ex.GetType().Name}: {ex.Message}).");
                    result.Clear();
                }
            }

            return result;
        }
    }

    /// <summary>
    /// Drops the entire tail. Used when the video pipeline restarts after a resolution change:
    /// packets encoded at the old size cannot be muxed into a clip written with the new SPS/PPS,
    /// exactly why the ring itself is cleared there. Packets up to
    /// <paramref name="discardBeforeTimestamp"/> are discarded even if they arrive only later.
    /// </summary>
    public void Reset(double discardBeforeTimestamp)
    {
        lock (gate)
        {
            discardUpTo = Math.Max(discardUpTo, discardBeforeTimestamp);

            while (queue.TryTake(out var stale))
            {
                stale.Packet.Release();
                lock (pendingGate)
                {
                    pending--;
                    queuedBytes -= stale.Packet.Data.Length;
                    Monitor.PulseAll(pendingGate);
                }
            }

            DropSegments();
        }
    }

    private void DropSegments()
    {
        foreach (var segment in segments)
            segment.File.Dispose();
        segments.Clear();
    }

    /// <summary>
    /// Capture the last eviction number under the same lock as the RAM snapshot. Packets
    /// evicted afterwards are already in that copy, even if the writer beats us to the disk.
    /// Different NAL units can have identical timestamps, lengths and keyframe flags.
    /// </summary>
    public static List<StoredPacket> SliceHybrid(RingBuffer ring, DiskSpooler? spool, double from, double to)
    {
        if (spool is null)
            return ring.Slice(from, to);

        List<StoredPacket> head;
        long through;
        using (new RingBuffer.SnapshotGate(ring))
        {
            head = ring.Slice(from, to);
            lock (spool.pendingGate)
            {
                if (spool.lastEvicted < from)
                    return head;
                through = spool.enqueued;
            }
        }

        spool.Flush();
        var tail = spool.ReadRange(from, to, through);
        tail.AddRange(head);
        return tail;
    }

    private void WriteLoop()
    {
        foreach (var (sequence, packet) in queue.GetConsumingEnumerable())
        {
            try
            {
                Write(sequence, packet);
            }
            catch (Exception ex)
            {
                // Mostly a full disk. A packet is missing now, and a clip across the hole would show
                // one frozen picture for as long as it is. So the tail starts over: clips are shorter
                // for a while, but whole, and a full disk gets its space back.
                Reset(packet.CaptureClockSeconds + RetrySeconds);
                if (!writeErrorLogged)
                {
                    writeErrorLogged = true;
                    UpdateService.LogDiagnostic(
                        $"Spool [{streamName}]: disk write failed ({ex.GetType().Name}: {ex.Message}); " +
                        "clips reach back only as far as the memory does until the disk takes data again.");
                }
            }
            finally
            {
                packet.Release();
                lock (pendingGate)
                {
                    pending--;
                    queuedBytes -= packet.Data.Length;
                    Monitor.PulseAll(pendingGate);
                }
            }
        }
    }

    private void Write(long sequence, StoredPacket packet)
    {
        lock (gate)
        {
            var t = packet.CaptureClockSeconds;
            if (t <= discardUpTo)
                return; // a pipeline that no longer exists, or a disk that just failed

            if (segments.Count == 0 || t - segments[^1].Start >= segmentSeconds)
                segments.Add(new Segment(OpenFile(), t));

            var segment = segments[^1];
            RandomAccess.Write(segment.File, packet.Span, segment.Length);
            segment.Packets.Add((t, packet.Length, packet.IsKeyframe, sequence));
            segment.Length += packet.Length;
            if (ReplayProfile.Enabled)
            {
                Interlocked.Add(ref writtenBytes, packet.Length);
                Interlocked.Increment(ref writes);
            }

            // Whole segments that fell out of the combined RAM + disk history go, except the one being
            // written. Keeping a little extra only costs temp space; cutting a segment would mean
            // rewriting it.
            var cutoff = t - maxHistorySeconds();
            while (segments.Count > 1 && segments[0].End < cutoff)
            {
                segments[0].File.Dispose();
                segments.RemoveAt(0);
            }
        }
    }

    private SafeFileHandle OpenFile()
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"{streamName}-{Guid.NewGuid():N}.tmp");
        var file = File.OpenHandle(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, FileOptions.DeleteOnClose);

        // Only Windows deletes with the handle whatever happens; elsewhere .NET does it itself, and only
        // on Dispose. But there a file can lose its name while it is open.
        if (!OperatingSystem.IsWindows())
            File.Delete(path);
        return file;
    }

    private static void Read(Segment segment, double from, double to, long after, long through, List<StoredPacket> result)
    {
        var offset = 0L;
        foreach (var (time, length, isKeyframe, sequence) in segment.Packets)
        {
            if (sequence > through)
                break;
            if (sequence > after && time >= from && time <= to)
            {
                var payload = new byte[length];
                if (RandomAccess.Read(segment.File, payload, offset) < length)
                    throw new EndOfStreamException($"a segment of {segment.Length} bytes ends early");
                result.Add(new StoredPacket(payload, length, time, isKeyframe));
            }

            offset += length;
        }
    }

    public void Dispose()
    {
        lock (pendingGate)
        {
            if (disposed)
                return;
            disposed = true;
            queue.CompleteAdding();
        }
        writerThread.Join(TimeSpan.FromSeconds(10));

        lock (gate)
        {
            DropSegments();
        }

        queue.Dispose();
    }
}

