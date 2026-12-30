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
///  2. A read enters the FIFO at that sequence under the same ring lock. Its deadline
///     covers both the writes ahead of it and the disk read itself.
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
    // 1 MiB for all audio writers together, keeping the total at 17 MiB.
    // Also bound the overhead of many small NAL units.
    private readonly int maxPendingBytes, maxPendingPackets;
    private readonly BlockingCollection<(long Sequence, StoredPacket? Packet, Request? Read)> queue;
    internal DiskSpooler? Microphone { get; private init; }
    private long enqueued, droppedThrough;
    private double lastEvicted = double.NegativeInfinity;

    // Admission and completion only. Never held across disk access.
    private readonly object pendingGate = new();
    private readonly KeyframeIndex? keyframes;
    private int pending;
    private long queuedBytes, peakQueuedBytes, writtenBytes, writes;
    internal (long Pending, long Peak, long Bytes, long Writes) Profile
    {
        get
        {
            var mic = Microphone?.Profile ?? default;
            // The sum of separate peaks is an upper bound on the simultaneous peak.
            lock (pendingGate) return (queuedBytes + mic.Pending, peakQueuedBytes + mic.Peak,
                writtenBytes + mic.Bytes, writes + mic.Writes);
        }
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

    // Both use the same GUID-based audio file naming and cleanup policy.
    internal static DiskSpooler CreateAudio(Func<double> history, string? directory, bool separate)
    {
        if (!separate) return new DiskSpooler("audio", history, directory);
        var mic = new DiskSpooler("audio", history, directory, splitAudio: true);
        try
        {
            return new DiskSpooler("audio", history, directory, splitAudio: true) { Microphone = mic };
        }
        catch
        {
            mic.Dispose();
            throw;
        }
    }

    /// <param name="maxHistorySeconds">
    /// Read again at every prune, because the clip length can change in the tray while recording.
    /// </param>
    public DiskSpooler(
        string streamName,
        Func<double> maxHistorySeconds,
        string? directory = null,
        double segmentSeconds = SegmentSeconds,
        bool splitAudio = false)
    {
        this.streamName = streamName;
        if (streamName != "audio") keyframes = new();
        maxPendingBytes = (streamName == "audio" ? 1 : 16) * 1024 * 1024 / (splitAudio ? 2 : 1);
        maxPendingPackets = splitAudio ? 2048 : 4096;
        queue = new(maxPendingPackets + 1);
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

    internal enum FlushResult { Complete, Failed, TimedOut }

    // One FIFO fence is also the read request. Only the writer touches the
    // segments, including Open, Read and Close. A stalled syscall can outlive
    // the caller, but cannot tie up a ring lock or spawn a second worker.
    private sealed class Request(long generation, double from, double to, long deadline)
    {
        public readonly long Generation = generation;
        public readonly double From = from, To = to;
        public readonly long Deadline = deadline;
        public FlushResult? Status;
        public List<StoredPacket>? Packets;
    }

    internal const int ExportWaitMs = 5000;
    private long generation;
    private Request? active;
    private bool degraded;
    private double lostUntil = double.NegativeInfinity;
    internal bool Degraded { get { lock (pendingGate) return degraded || Microphone?.Degraded == true; } }
    internal double LostUntil
    {
        get { lock (pendingGate) return Microphone is { } mic ? Math.Max(lostUntil, mic.LostUntil) : lostUntil; }
    }

    // Include accepted packets awaiting the writer. An export's FIFO marker
    // follows them. Invalidate retires the entire index in the same generation.
    internal (bool RamOnly, double LostUntil, double FirstKeyframe) History(double otherLoss)
    {
        var voice = Microphone?.History(otherLoss);
        lock (pendingGate)
        {
            double lost = Math.Max(voice?.LostUntil ?? otherLoss, lostUntil);
            return (disposed || degraded || voice?.RamOnly == true, lost, keyframes?.FirstAfter(lost) ?? double.PositiveInfinity);
        }
    }

    public void Evict(StoredPacket packet)
    {
        lock (pendingGate)
        {
            long sequence = ++enqueued;
            lastEvicted = packet.CaptureClockSeconds;
            int bytes = packet.Data.Length;
            if (!disposed && lastEvicted > discardUpTo && pending < maxPendingPackets &&
                bytes <= maxPendingBytes - queuedBytes && queue.TryAdd((sequence, packet, null)))
            {
                pending++;
                if (packet.IsKeyframe) keyframes?.Add(lastEvicted);
                queuedBytes += bytes;
                peakQueuedBytes = Math.Max(peakQueuedBytes, queuedBytes);
                return;
            }

            if (!disposed)
                Invalidate(degraded || lastEvicted > discardUpTo);
        }
        packet.Release();
    }

    // Under pendingGate. Only the suffix after the last lost packet can be
    // joined to RAM. An in-flight write cannot undo a newer reset.
    private void Invalidate(bool failure)
    {
        droppedThrough = enqueued;
        generation++;
        keyframes?.Clear();
        if (failure)
        {
            degraded = true;
            lostUntil = Math.Max(lostUntil, lastEvicted);
        }
        // A cancelled marker may still be in the bounded FIFO or inside
        // a native read. It must not reject a request for the new history.
        if (active != null)
        {
            active = null;
            Monitor.PulseAll(pendingGate);
        }
    }

    public void Reset(double discardBeforeTimestamp)
    {
        lock (pendingGate)
        {
            discardUpTo = Math.Max(discardUpTo, discardBeforeTimestamp);
            Invalidate(false);
        }
        Microphone?.Reset(discardBeforeTimestamp);
    }

    // The marker follows precisely 'enqueued'. Packets after it belong to
    // the RAM snapshot and never extend the wait. Reserve one queue slot
    // for this marker even if the packet budget is exhausted.
    private Request? BeginRead(double from, double to, long deadline)
    {
        if (disposed || active != null) return null;
        var request = new Request(generation, from, to, deadline);
        if (!queue.TryAdd((enqueued, null, request))) return null;
        return active = request;
    }

    private FlushResult Wait(Request? request)
    {
        if (request == null) return FlushResult.Failed;
        lock (pendingGate)
        {
            while (active == request && !disposed && generation == request.Generation)
            {
                long left = request.Deadline - Environment.TickCount64;
                if (left <= 0)
                {
                    degraded = true;
                    return FlushResult.TimedOut;
                }
                Monitor.Wait(pendingGate, (int)Math.Min(int.MaxValue, left));
            }
            return disposed || request.Generation != generation ? FlushResult.Failed : request.Status ?? FlushResult.Failed;
        }
    }

    internal FlushResult Flush(int timeoutMs = ExportWaitMs)
    {
        Request? request;
        lock (pendingGate)
            request = BeginRead(double.PositiveInfinity, double.NegativeInfinity, Environment.TickCount64 + timeoutMs);
        return Wait(request);
    }

    internal List<StoredPacket> ReadRange(double from, double to)
    {
        Request? request;
        lock (pendingGate)
            request = BeginRead(from, to, Environment.TickCount64 + ExportWaitMs);
        return Wait(request) == FlushResult.Complete ? request!.Packets! : [];
    }

    public static List<StoredPacket> SliceHybrid(RingBuffer ring, DiskSpooler? spool, double from, double to) =>
        SliceHybrid(ring, spool, from, to, Environment.TickCount64 + ExportWaitMs, out _);

    internal static List<StoredPacket> SliceHybrid(RingBuffer ring, DiskSpooler? spool, double from, double to,
        long deadline, out FlushResult status)
    {
        status = FlushResult.Complete;
        if (spool is null) return ring.Slice(from, to);

        Request? request;
        List<StoredPacket> head;
        using (new RingBuffer.SnapshotGate(ring))
        {
            head = ring.Slice(from, to);
            lock (spool.pendingGate)
            {
                if (spool.lastEvicted < from) return head;
                if (spool.enqueued <= spool.droppedThrough)
                {
                    status = FlushResult.Failed;
                    return head;
                }
                request = spool.BeginRead(from, to, deadline);
            }
        }

        status = spool.Wait(request);
        if (status != FlushResult.Complete) return head;
        var tail = request!.Packets!;
        tail.AddRange(head);
        return tail;
    }

    private void WriteLoop()
    {
        try
        {
            long discarded = 0;
            foreach (var (sequence, packet, request) in queue.GetConsumingEnumerable())
            {
                try
                {
                    long after;
                    lock (pendingGate)
                    {
                        if (disposed) continue;
                        after = droppedThrough;
                    }
                    if (discarded != after)
                    {
                        DropSegments();
                        discarded = after;
                    }
                    if (request != null)
                    {
                        Serve(request, sequence, after);
                    }
                    else if (sequence > after)
                    {
                        Write(sequence, packet!);
                        lock (pendingGate)
                        {
                            if (sequence > droppedThrough)
                            {
                                keyframes?.TrimBefore(segments[0].Start);
                                degraded = writeErrorLogged = false;
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    lock (pendingGate)
                    {
                        if (!disposed && sequence > droppedThrough)
                        {
                            discardUpTo = Math.Max(discardUpTo, (packet?.CaptureClockSeconds ?? lastEvicted) + RetrySeconds);
                            Invalidate(true);
                        }
                    }
                    DropSegments();
                    if (!writeErrorLogged)
                    {
                        writeErrorLogged = true;
                        UpdateService.LogDiagnostic($"Spool [{streamName}]: disk I/O failed ({ex.GetType().Name}: {ex.Message}). " +
                            "Clips may be shorter until the disk takes data again.");
                    }
                }
                finally
                {
                    packet?.Release();
                    lock (pendingGate)
                    {
                        if (packet != null)
                        {
                            pending--;
                            queuedBytes -= packet.Data.Length;
                        }
                        else
                        {
                            request!.Status ??= FlushResult.Failed;
                            if (active == request) active = null;
                            Monitor.PulseAll(pendingGate);
                        }
                    }
                }
            }
        }
        finally
        {
            DropSegments();
            lock (pendingGate) queue.Dispose();
        }
    }

    internal Action? BeforeReadForTest { get; set; }

    private void Serve(Request request, long through, long after)
    {
        if (through != 0 && through <= after) return;
        lock (pendingGate)
            if (request.Generation != generation) return;

        List<StoredPacket> result = [];
        if (request.From <= request.To)
        {
            foreach (var segment in segments)
            {
                if (segment.End < request.From || segment.Start > request.To) continue;
                if (Environment.TickCount64 >= request.Deadline) break;
                BeforeReadForTest?.Invoke();
                Read(segment, request, through, result);
            }
        }

        lock (pendingGate)
        {
            if (disposed || request.Generation != generation) return;
            if (Environment.TickCount64 >= request.Deadline)
            {
                degraded = true;
                request.Status = FlushResult.TimedOut;
                return;
            }
            request.Packets = result;
            request.Status = FlushResult.Complete;
        }
    }

    private void DropSegments()
    {
        foreach (var segment in segments)
            segment.File.Dispose();
        segments.Clear();
    }

    private void Write(long sequence, StoredPacket packet)
    {
        var t = packet.CaptureClockSeconds;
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

    private SafeFileHandle OpenFile()
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"{streamName}-{Guid.NewGuid():N}.tmp");
        var file = File.OpenHandle(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, FileOptions.DeleteOnClose);

        // Only Windows deletes with the handle whatever happens; elsewhere .NET does it itself, and only
        // on Dispose. But there a file can lose its name while it is open.
        try
        {
            if (!OperatingSystem.IsWindows())
                File.Delete(path);
            return file;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    private static void Read(Segment segment, Request request, long through, List<StoredPacket> result)
    {
        var offset = 0L;
        foreach (var (time, length, isKeyframe, sequence) in segment.Packets)
        {
            if (sequence > through || Environment.TickCount64 >= request.Deadline)
                break;
            if (time >= request.From && time <= request.To)
            {
                var payload = new byte[length];
                if (RandomAccess.Read(segment.File, payload, offset) < length)
                    throw new EndOfStreamException($"a segment of {segment.Length} bytes ends early");
                result.Add(new StoredPacket(payload, length, time, isKeyframe));
            }

            offset += length;
        }
    }

    internal bool Stop(TimeSpan timeout)
    {
        if (Microphone is not { } mic) return StopWriter(timeout);
        // Share the original shutdown deadline. Always stop both, even if one stalls.
        var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        var stopped = StopWriter(timeout);
        return mic.StopWriter(TimeSpan.FromMilliseconds(Math.Max(0, deadline - Environment.TickCount64))) && stopped;
    }

    private bool StopWriter(TimeSpan timeout)
    {
        lock (pendingGate)
        {
            if (!disposed)
            {
                disposed = true;
                queue.CompleteAdding();
                Monitor.PulseAll(pendingGate);
            }
        }
        // A timeout cannot cancel synchronous I/O. The background writer
        // still owns its packet, queue and handles until its finally runs.
        if (writerThread.Join(timeout)) return true;

        // A permanently stalled writer may never drain the backlog. Take
        // only work it has not acquired. The writer disposes the queue
        // under this lock, so it cannot disappear between TryTake calls.
        lock (pendingGate)
        {
            while (pending > 0 && queue.TryTake(out var item))
            {
                if (item.Packet is not { } packet) continue;
                packet.Release();
                pending--;
                queuedBytes -= packet.Data.Length;
            }
        }
        return false;
    }

    public void Dispose()
    {
        lock (pendingGate)
            if (disposed) return;
        Stop(TimeSpan.FromSeconds(1));
    }
}
