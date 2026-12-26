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
///     RAM is already in this spooler's queue. A packet can therefore never be in neither tier.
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

    /// <summary>Evicted packets awaiting disk. Ownership travels with the packet.</summary>
    private readonly BlockingCollection<StoredPacket> queue = new();

    /// <summary>Guards the segments and the discard boundary.</summary>
    private readonly object gate = new();

    /// <summary><c>pending</c> = packets accepted but not yet written; <see cref="Flush"/> waits on it.</summary>
    private readonly object pendingGate = new();
    private int pending;

    /// <summary>Oldest first; packets are appended to the last one.</summary>
    private readonly List<Segment> segments = [];
    private double discardUpTo = double.NegativeInfinity;
    private bool writeErrorLogged;
    private volatile bool disposed;

    private readonly Thread writerThread;

    private sealed class Segment(SafeFileHandle file, double start)
    {
        public readonly SafeFileHandle File = file;
        public readonly double Start = start;

        /// <summary>What the file holds, in the order of the payloads in it.</summary>
        public readonly List<(double Time, int Length, bool IsKeyframe)> Packets = [];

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
    /// Deletes the spool folder at startup: a power loss, or a version whose segments did not go away
    /// by themselves, can have left something in it. Never throws: a locked file costs some temp disk
    /// space until the next start, and that is no reason not to record.
    /// Only the holder of the instance lock may call this, because two recorders share the folder.
    /// </summary>
    public static void Cleanup()
    {
        try
        {
            if (Directory.Exists(RootDirectory))
                Directory.Delete(RootDirectory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            Console.WriteLine($"Spool: could not clean {RootDirectory} ({ex.Message}); retried at the next start.");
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
        if (disposed)
        {
            packet.Release();
            return;
        }

        lock (pendingGate)
        {
            pending++;
        }

        try
        {
            queue.Add(packet);
        }
        catch (InvalidOperationException)
        {
            // CompleteAdding won the race: the recorder is shutting down and the tail is no longer
            // needed. Return the buffer rather than leaking it.
            packet.Release();
            lock (pendingGate)
            {
                pending--;
                Monitor.PulseAll(pendingGate);
            }
        }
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
    public List<StoredPacket> ReadRange(double from, double to)
    {
        lock (gate)
        {
            var result = new List<StoredPacket>(capacity: segments.Sum(s => s.Packets.Count));
            foreach (var segment in segments)
            {
                if (segment.End < from || segment.Start > to)
                    continue;

                try
                {
                    Read(segment, from, to, result);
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
                stale.Release();
                lock (pendingGate)
                {
                    pending--;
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
    /// The export's unified view across both tiers: the RAM head first, then, for a clip that goes back
    /// further, everything the disk still holds for the window, merged into one time-ordered list.
    ///
    /// Order of operations is what makes this gap-free: Slice snapshots the ring, then Flush drains
    /// every packet the ring may have evicted since (eviction enqueues under the ring's own lock, so
    /// anything missing from the head is already queued by the time Slice returns), then ReadRange
    /// reads a disk that is complete for the window. The only possible overlap is a packet evicted
    /// between Slice and Flush that is also in the head snapshot; it is dropped by signature so no
    /// access unit is written into the clip twice.
    /// </summary>
    public static List<StoredPacket> SliceHybrid(RingBuffer ring, DiskSpooler? spool, double from, double to)
    {
        var head = ring.Slice(from, to);
        // A clip that the head covers does not wait for the disk, which may be busy or stuck.
        if (spool is null || ring.OldestSeconds <= from)
            return head;

        spool.Flush();
        var tail = spool.ReadRange(from, to);
        if (tail.Count == 0)
            return head;
        if (head.Count == 0)
            return tail;

        // ONE list, built in one pass. The earlier version built the merged list and then ran
        // RemoveAll over the disk half with a HashSet of head signatures -- a second full pass and a
        // second index of the same ~9000 packets, which is the sort of duplication a 3-minute export
        // does not need: the payload arrays are shared either way, only the index is duplicated.
        //
        // Overlap is possible but rare -- only packets evicted between the Slice above and the Flush
        // below can be in both -- and it shows up as EQUAL capture times, because the same packet
        // carries the same time. So a two-pointer merge by time handles it inline: on a tie the disk
        // copy is emitted first (it was evicted first) and the RAM copy only when the two are
        // genuinely different packets, which keeps a duplicate access unit out of the clip without a
        // set lookup and without a second list.
        var merged = new List<StoredPacket>(tail.Count + head.Count);
        var i = 0;
        var j = 0;
        while (i < tail.Count && j < head.Count)
        {
            var diskTime = tail[i].CaptureClockSeconds;
            var ramTime = head[j].CaptureClockSeconds;

            if (diskTime < ramTime)
            {
                merged.Add(tail[i++]);
            }
            else if (diskTime > ramTime)
            {
                merged.Add(head[j++]);
            }
            else
            {
                var samePacket = tail[i].Length == head[j].Length && tail[i].IsKeyframe == head[j].IsKeyframe;
                merged.Add(tail[i++]);
                if (!samePacket)
                    merged.Add(head[j]);
                j++;
            }
        }

        while (i < tail.Count)
            merged.Add(tail[i++]);
        while (j < head.Count)
            merged.Add(head[j++]);

        Console.WriteLine($"Spool: hybrid slice merged {tail.Count} packets from disk with {head.Count} from RAM.");
        return merged;
    }


    private void WriteLoop()
    {
        foreach (var packet in queue.GetConsumingEnumerable())
        {
            try
            {
                Write(packet);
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
                    Monitor.PulseAll(pendingGate);
                }
            }
        }
    }

    private void Write(StoredPacket packet)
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
            segment.Packets.Add((t, packet.Length, packet.IsKeyframe));
            segment.Length += packet.Length;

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

    private static void Read(Segment segment, double from, double to, List<StoredPacket> result)
    {
        var offset = 0L;
        foreach (var (time, length, isKeyframe) in segment.Packets)
        {
            if (time >= from && time <= to)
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
        if (disposed)
            return;

        disposed = true;
        queue.CompleteAdding();
        writerThread.Join(TimeSpan.FromSeconds(10));

        lock (gate)
        {
            DropSegments();
        }

        queue.Dispose();
    }
}

