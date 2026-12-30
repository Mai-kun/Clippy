using System.Diagnostics;

namespace Clippy;

/// <summary>
/// Time-ordered packet store. Video and audio use separate rings on the same capture clock.
///
/// Trim rules differ by stream, because only video has inter-frame dependencies:
///  - video: drop by time, then advance the head to the first keyframe so a slice never starts inside
///    a GOP. An ADTS audio frame is self-contained, so audio trims purely by time.
/// </summary>
internal sealed class RingBuffer
{
    private readonly List<StoredPacket> packets = [];
    private readonly Func<double> maxSeconds;
    private readonly bool isVideo;
    private readonly MemoryBudget? budget;
    private readonly KeyframeIndex? keyframes;
    private long retainedBytes;
    private long payloadBytes, pushed;
    internal RingBuffer? Microphone { get; private init; }
    internal (long Payload, long Allocated, long Packets) Profile
    {
        get
        {
            var mic = Microphone?.Profile ?? default;
            lock (gate) return (payloadBytes + mic.Payload, retainedBytes + mic.Allocated, pushed + mic.Packets);
        }
    }
    private int head;

    // All encoders lock this same object in Only RAM. Any can evict from any
    // track, with no second lock to acquire and no per-packet accounting objects.
    private sealed class MemoryBudget
    {
        public readonly long Limit;
        public readonly RingBuffer Video;
        public readonly RingBuffer Audio;
        // A single export can borrow a subset of this budget. Only selected
        // arrays that have since been evicted are additional to live history.
        public ReplaySnapshot? Active;
        private Action? onLimited;

        public MemoryBudget(Func<double> history, long limit, Action? onLimited, bool separateAudio)
        {
            Limit = limit;
            Video = new RingBuffer(history, isVideo: true, this);
            Audio = new RingBuffer(history, isVideo: false, this)
            {
                Microphone = separateAudio ? new RingBuffer(history, isVideo: false, this) : null,
            };
            this.onLimited = onLimited;
        }

        public Action? TakeWarning()
        {
            var warning = onLimited;
            onLimited = null;
            return warning;
        }

        public Action? Enforce()
        {
            var mic = Audio.Microphone;
            long Total() => Video.retainedBytes + Audio.retainedBytes + (mic?.retainedBytes ?? 0);
            if (Total() <= Limit)
                return null;

            do
            {
                var oldest = Audio.retainedBytes == 0 || (Video.retainedBytes > 0 &&
                    Video.packets[Video.head].CaptureClockSeconds <= Audio.packets[Audio.head].CaptureClockSeconds)
                    ? Video : Audio;
                if (mic is { retainedBytes: > 0 } && (oldest.retainedBytes == 0 ||
                    mic.packets[mic.head].CaptureClockSeconds < oldest.packets[oldest.head].CaptureClockSeconds))
                    oldest = mic;
                oldest.EvictHead();
                oldest.SkipUndecodableVideo();
            } while (Total() > Limit);

            Video.Compact();
            Audio.Compact();
            mic?.Compact();
            return TakeWarning();
        }
    }

    /// <summary>Set by the self-test to prove the trim assertions can actually fail.</summary>
    internal bool TrimDisabledForTest;

    /// <summary>
    /// Where trimmed packets go instead of back to the ArrayPool. The hybrid buffer wires this to
    /// <see cref="DiskSpooler.Evict"/> so the tail survives past the RAM head.
    ///
    /// Invoked while this ring's own lock is held, which is the point: a packet must be handed to
    /// the sink in the same critical section that removes it from the list, otherwise an export
    /// slicing between the removal and the hand-off would find the packet in neither tier.
    /// While set, ownership of the evicted packet transfers to the sink (it must release it).
    /// </summary>
    public Action<StoredPacket>? OnEvicted;

    public RingBuffer(double maxSeconds, bool isVideo) : this(() => maxSeconds, isVideo) { }

    private RingBuffer(Func<double> maxSeconds, bool isVideo, MemoryBudget? budget = null)
    {
        this.maxSeconds = maxSeconds;
        this.isVideo = isVideo;
        this.budget = budget;
        // Only RAM always exports from its head. Hybrid may have to skip
        // further ahead when the other track has lost packets.
        if (isVideo && budget is null) keyframes = new();
        gate = budget ?? new object();
    }

    /// <summary>Both platforms use the same history depth, including live clip length changes.</summary>
    public static (RingBuffer Video, RingBuffer Audio, DiskSpooler? VideoSpool, DiskSpooler? AudioSpool)
        CreateReplay(ClippyConfig config, TimeSpan? duration, double ramHeadSeconds,
            Action? onLimited = null, string? directory = null, string? storageMode = null, bool separateAudio = false)
    {
        double History() => DiskSpooler.ReplayHistorySeconds(config, duration);
        if ((storageMode ?? config.BufferStorageMode) != "hybrid")
        {
            var budget = new MemoryBudget(History, config.MaxBufferMemoryMB * 1024L * 1024, onLimited, separateAudio);
            return (budget.Video, budget.Audio, null, null);
        }

        double DiskHistory() => History() - ramHeadSeconds;
        var video = new RingBuffer(ramHeadSeconds, isVideo: true);
        var audio = new RingBuffer(ramHeadSeconds, isVideo: false)
        {
            Microphone = separateAudio ? new RingBuffer(ramHeadSeconds, isVideo: false) : null,
        };
        var videoSpool = new DiskSpooler("video", DiskHistory, directory);
        DiskSpooler? audioSpool = null;
        try
        {
            audioSpool = DiskSpooler.CreateAudio(DiskHistory, directory, separateAudio);
            video.OnEvicted = videoSpool.Evict;
            audio.OnEvicted = audioSpool.Evict;
            if (audio.Microphone is { } mic)
                mic.OnEvicted = audioSpool.Microphone!.Evict;
            return (video, audio, videoSpool, audioSpool);
        }
        catch
        {
            try { audioSpool?.Dispose(); }
            finally { videoSpool.Dispose(); }
            throw;
        }
    }

    /// <summary>
    /// Encoder drain threads push here while an export may be slicing at the same time,
    /// so every access to the list is serialised, the one-line properties included: a trim moves the
    /// list under them.
    /// </summary>
    private readonly object gate;

    internal object Gate => gate;

    // Trace identifies the shared Only RAM gate as 0 and the independent Hybrid
    // gates as 1 (video) and 2 (audio). Record only the outer snapshot acquisition.
    private int GateId => budget is not null ? 0 : isVideo ? 1 : 2;

    internal readonly ref struct SnapshotGate
    {
        private readonly RingBuffer ring;
        private readonly long requested, acquired;

        internal SnapshotGate(RingBuffer ring)
        {
            this.ring = ring;
            bool trace = CaptureTrace.Enabled && !Monitor.IsEntered(ring.gate);
            requested = trace ? Stopwatch.GetTimestamp() : 0;
            Monitor.Enter(ring.gate);
            acquired = trace ? Stopwatch.GetTimestamp() : 0;
        }

        public void Dispose()
        {
            long released = acquired != 0 ? Stopwatch.GetTimestamp() : 0;
            Monitor.Exit(ring.gate);
            if (acquired != 0)
                CaptureTrace.Write(10, requested, released, acquired, ring.GateId);
        }
    }

    internal long RetainedBytes
    {
        get { lock (gate) return retainedBytes; }
    }

    public int Count
    {
        get { lock (gate) return packets.Count - head; }
    }

    public double OldestSeconds
    {
        get { lock (gate) return packets.Count > head ? packets[head].CaptureClockSeconds : 0; }
    }

    public double NewestSeconds => LatestTimestamp ?? 0;

    public double? LatestTimestamp
    {
        get { lock (gate) return packets.Count > head ? packets[^1].CaptureClockSeconds : null; }
    }

    /// <summary>
    /// Duration of the longest decodable suffix, without taking an export snapshot.
    /// As in ClipBuilder.SliceReplay, late or absent sound is allowed. A known loss
    /// on either track requires a new keyframe, and a degraded pair uses RAM only.
    /// </summary>
    internal double AvailableSeconds(DiskSpooler? videoSpool, DiskSpooler? audioSpool)
    {
        lock (gate)
        {
            if (head == packets.Count) return 0;
            var first = packets[head].IsKeyframe ? packets[head].CaptureClockSeconds : double.PositiveInfinity;
            if (videoSpool != null || audioSpool != null)
            {
                var sound = audioSpool?.History(double.NegativeInfinity);
                var video = videoSpool?.History(sound?.LostUntil ?? double.NegativeInfinity);
                var lost = video?.LostUntil ?? sound?.LostUntil ?? double.NegativeInfinity;
                if (first <= lost)
                    first = keyframes?.FirstAfter(lost) ?? double.PositiveInfinity;
                if (sound?.RamOnly != true && video is { RamOnly: false } disk)
                    first = Math.Min(first, disk.FirstKeyframe);
            }
            return Math.Max(0, packets[^1].CaptureClockSeconds - first);
        }
    }

    public IReadOnlyList<StoredPacket> Packets
    {
        get { lock (gate) return packets.GetRange(head, Count); }
    }

    /// <summary>Copies data directly from a span into a pooled packet buffer.</summary>
    public void Push(ReadOnlySpan<byte> data, double captureClockSeconds, bool isKeyframe)
    {
        if (budget is not null && data.Length > budget.Limit)
        {
            DropOversized(budget);
            return;
        }
        var rented = PacketBufferPool.Rent(data.Length);
        data.CopyTo(rented);
        Push(rented, data.Length, captureClockSeconds, isKeyframe);
    }

    /// <summary>Takes ownership of a rented buffer.</summary>
    public void Push(byte[] rented, int length, double captureClockSeconds, bool isKeyframe)
    {
        if (rented.Length == 0)
            return;
        if (budget is not null && rented.LongLength > budget.Limit)
        {
            PacketBufferPool.Return(rented);
            DropOversized(budget);
            return;
        }

        Action? warning;
        bool trace = CaptureTrace.Enabled;
        long requested = trace ? Stopwatch.GetTimestamp() : 0;
        long acquired, released;
        lock (gate)
        {
            acquired = trace ? Stopwatch.GetTimestamp() : 0;
            packets.Add(new StoredPacket(rented, length, captureClockSeconds, isKeyframe));
            if (isKeyframe) keyframes?.Add(captureClockSeconds);
            retainedBytes += rented.LongLength;
            if (ReplayProfile.Enabled)
            {
                payloadBytes += length;
                pushed++;
            }
            if (!TrimDisabledForTest)
            {
                TrimLocked();
            }
            warning = budget?.Enforce();
            released = trace ? Stopwatch.GetTimestamp() : 0;
        }
        if (trace)
            CaptureTrace.Write(isVideo ? 8 : 9, requested, released, acquired, GateId);
        warning?.Invoke();
    }

    private void DropOversized(MemoryBudget shared)
    {
        // Never join pictures across a missing reference or splice AAC across a gap.
        // The next decodable packet starts this track again.
        Action? warning;
        lock (gate)
        {
            ClearLocked();
            warning = shared.TakeWarning();
        }
        warning?.Invoke();
    }

    public void Trim()
    {
        lock (gate)
            TrimLocked();
    }

    private void TrimLocked()
    {
        var seconds = maxSeconds();
        while (packets.Count - head > 1)
        {
            var span = packets[^1].CaptureClockSeconds - packets[head].CaptureClockSeconds;
            if (span <= seconds)
                break;
            EvictHead();
        }

        SkipUndecodableVideo();
        if (head < packets.Count) keyframes?.TrimBefore(packets[head].CaptureClockSeconds);
        Compact();
    }

    private void SkipUndecodableVideo()
    {
        // Hybrid keeps its last packet in memory until its successor arrives.
        var keep = budget is null ? 1 : 0;
        while (isVideo && packets.Count - head > keep && !packets[head].IsKeyframe)
            EvictHead();
    }

    /// <summary>
    /// Removes the oldest packet. With <see cref="OnEvicted"/> wired it is handed over (still under
    /// the ring's lock). Only RAM returns the array to the pool unless an in-progress
    /// snapshot may still be reading it. In that case the GC reclaims it.
    /// </summary>
    private void EvictHead()
    {
        var packet = packets[head];
        retainedBytes -= packet.Data.LongLength;
        if (ReplayProfile.Enabled)
            payloadBytes -= packet.Length;
        packets[head++] = null!; // Release the reference immediately, even before Compact runs.
        if (OnEvicted is { } sink)
            sink(packet);
        else
            ReturnUnlessBorrowed(packet);
    }

    /// <summary>
    /// Packets whose capture time falls in [from, to], COPIED into fresh buffers.
    ///
    /// Independent copies let the encoders keep pushing and reusing evicted
    /// buffers while the muxer writes the file.
    /// </summary>
    public List<StoredPacket> Slice(double from, double to)
    {
        lock (gate)
        {
            var end = EndIndex(to);
            return CopyRange(FirstIndex(from, end), end);
        }
    }

    private int FirstIndex(double from, int end)
    {
        var first = end;
        while (first > head && packets[first - 1].CaptureClockSeconds >= from)
            first--;
        return first;
    }

    /// <summary>Several NAL units can share a timestamp. Select by index.</summary>
    internal List<StoredPacket> SliceFromKeyframe(double from, double to, bool allowShorter)
    {
        using (new SnapshotGate(this))
        {
            var end = EndIndex(to);
            return CopyRange(FirstPicture(from, end, allowShorter), end);
        }
    }

    private int FirstPicture(double from, int end, bool allowShorter)
    {
        var first = end;
        for (var i = end - 1; i >= head; i--)
        {
            if (!packets[i].IsKeyframe)
                continue;
            if (packets[i].CaptureClockSeconds <= from)
                return i;
            first = i;
        }
        return allowShorter ? first : end;
    }

    // Eviction and Clear consume each ring in FIFO order. Count from the live
    // head so compaction, equal timestamps and a new stream cannot move the range.
    private int beforeSnapshot, inSnapshot;

    private void ReturnUnlessBorrowed(StoredPacket packet)
    {
        if (inSnapshot > 0)
        {
            if (beforeSnapshot == 0)
            {
                inSnapshot--;
                budget!.Active!.EvictedBytes += packet.Data.LongLength;
                return; // The snapshot keeps this array alive. GC reclaims it after export.
            }
            beforeSnapshot--;
        }
        packet.Release();
    }

    /// <summary>Keep alive through the last MP4 write. Hybrid owns independent copies.</summary>
    internal sealed class ReplaySnapshot(List<StoredPacket> video, List<StoredPacket> audio,
        RingBuffer? owner = null, List<StoredPacket>? microphone = null) : IDisposable
    {
        public List<StoredPacket> Video { get; } = video;
        public List<StoredPacket> Audio { get; } = audio;
        // null means Mixed. An empty list means Separate Tracks without microphone packets.
        public List<StoredPacket>? Microphone { get; } = microphone;
        internal long EvictedBytes { get; set; }

        public void Dispose()
        {
            if (owner?.budget is { } shared)
            {
                lock (shared)
                {
                    if (shared.Active != this) return;
                    shared.Video.inSnapshot = shared.Audio.inSnapshot = 0;
                    if (shared.Audio.Microphone is { } mic) mic.inSnapshot = 0;
                    shared.Active = null;
                }
            }
            // Drop references before post-export cleanup, outside the capture gate.
            Video.Clear();
            Audio.Clear();
            Microphone?.Clear();
        }
    }

    internal ReplaySnapshot? TryBorrowReplay(RingBuffer audio, double from, double to)
    {
        if (budget is null || budget.Video != this || budget.Audio != audio)
            return null;

        using (new SnapshotGate(this))
        {
            var mic = audio.Microphone;
            if (budget.Active != null || OnEvicted != null || audio.OnEvicted != null || mic?.OnEvicted != null)
                return null;
            int end = EndIndex(to);
            int first = FirstPicture(from, end, allowShorter: true);
            if (first == end) return new ReplaySnapshot([], [], microphone: mic is null ? null : []);
            var pictures = packets.GetRange(first, end - first);
            int audioEnd = audio.EndIndex(to);
            int audioFirst = audio.FirstIndex(pictures[0].CaptureClockSeconds, audioEnd);
            var sound = audio.packets.GetRange(audioFirst, audioEnd - audioFirst);
            int micEnd = mic?.EndIndex(to) ?? 0;
            int micFirst = mic?.FirstIndex(pictures[0].CaptureClockSeconds, micEnd) ?? 0;
            var voice = mic?.packets.GetRange(micFirst, micEnd - micFirst);

            // Finish allocating all lists before protecting any range.
            var snapshot = new ReplaySnapshot(pictures, sound, this, voice);
            beforeSnapshot = first - head;
            inSnapshot = pictures.Count;
            audio.beforeSnapshot = audioFirst - audio.head;
            audio.inSnapshot = sound.Count;
            if (mic is not null)
            {
                mic.beforeSnapshot = micFirst - mic.head;
                mic.inSnapshot = micEnd - micFirst;
            }
            budget.Active = snapshot;
            return snapshot;
        }
    }

    private int EndIndex(double to)
    {
        var end = packets.Count;
        while (end > head && packets[end - 1].CaptureClockSeconds > to)
            end--;
        return end;
    }

    private List<StoredPacket> CopyRange(int first, int end)
    {
        long start = CaptureTrace.Enabled ? Stopwatch.GetTimestamp() : 0;
        var result = new List<StoredPacket>(end - first);
        for (var i = first; i < end; i++)
        {
            var src = packets[i];
            result.Add(new StoredPacket(src.Span.ToArray(), src.Length, src.CaptureClockSeconds, src.IsKeyframe));
        }
        if (start != 0)
            CaptureTrace.Write(11, start, Stopwatch.GetTimestamp(), result.Count, isVideo ? 1 : 2);
        return result;
    }

    public void Clear()
    {
        lock (gate)
        {
            ClearLocked();
            Microphone?.Clear();
        }
    }

    private void ClearLocked()
    {
        for (var i = head; i < packets.Count; i++)
            ReturnUnlessBorrowed(packets[i]);
        packets.Clear();
        keyframes?.Clear();
        head = 0;
        retainedBytes = payloadBytes = 0;
    }

    /// <summary>Drops consumed prefixes so the backing list cannot grow without bound.</summary>
    private void Compact()
    {
        if (head == 0)
            return;
        if (head >= 1024 || head * 2 >= packets.Count)
        {
            packets.RemoveRange(0, head);
            head = 0;
        }
    }
}

/// <summary>Sorted timestamps only. The owning ring or spool supplies the lock.</summary>
internal sealed class KeyframeIndex
{
    private readonly List<double> times = [];
    private int head;

    public void Add(double time) => times.Add(time);

    public void Clear()
    {
        times.Clear();
        head = 0;
    }

    public void TrimBefore(double oldest)
    {
        while (head < times.Count && times[head] < oldest) head++;
        if (head > 0 && head * 2 >= times.Count)
        {
            times.RemoveRange(0, head);
            head = 0;
        }
    }

    public double FirstAfter(double lost)
    {
        if (head == times.Count) return double.PositiveInfinity;
        if (times[head] > lost) return times[head];
        int lo = head, hi = times.Count;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (times[mid] <= lost) lo = mid + 1;
            else hi = mid;
        }
        return lo < times.Count ? times[lo] : double.PositiveInfinity;
    }
}
