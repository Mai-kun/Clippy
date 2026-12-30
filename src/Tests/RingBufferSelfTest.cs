namespace Clippy;

/// <summary>
/// Self-check for the ring buffer on synthetic packets: timestamps and keyframe flags are generated,
/// so the trim rules can be exercised exactly at their boundaries. No real capture involved.
///
/// Includes a mutation check: the "never exceeds maxDuration" assertion is re-run with the trim
/// disabled and the test FAILS if that run passes. Without it a broken trim would still report green.
/// </summary>
internal static class RingBufferSelfTest
{
    private const double MaxSeconds = 190.0; // 3 min 10 s
    private const double Fps = 30.0;

    private static string? VideoBounds()
    {
        foreach (var (w, h, setting, x, y) in new[]
        {
            (1920, 1080, "native", 1920, 1080), (1919, 1079, "native", 1918, 1078),
            (3840, 2160, "1080p", 1920, 1080), (1920, 1080, "900p", 1600, 900),
            (1080, 1920, "720p", 720, 1280), (2560, 1080, "720p", 1280, 540),
            (640, 360, "720p", 640, 360), (1920, 1080, "480p", 854, 480),
            (1280, 1024, "720p", 900, 720), (1080, 1920, "480p", 480, 854),
        })
            if (VideoSize.Fit(w, h, setting) != (x, y))
                return $"Wrong {setting} bounds for {w}x{h}.";
        foreach (var (w, h) in new[] { (1, 200), (800, 0), (-1, 9) })
        {
            try { VideoSize.Fit(w, h, "720p"); }
            catch (ArgumentOutOfRangeException) { continue; }
            return "Accepted an invalid source.";
        }
        return null;
    }

    public static int Run()
    {
        var results = new SelfTestResults();
        results.Check("video: buffer never exceeds maxDuration", VideoRespectsMaxDuration);
        results.Check("video: head is always a keyframe after trim", VideoHeadIsKeyframe);
        results.Check("video: boundary packet is deterministic", BoundaryIsDeterministic);
        results.Check("video: mutation check (trim disabled must fail)", TrimMutationIsCaught);
        results.Check("audio: trim leaves no time gap", AudioTrimHasNoGaps);
        results.Check("slice: honours the requested range", SliceRespectsRange);
        results.Check("buffer: padding past Length never leaks", PaddingDoesNotLeak);
        results.Check("buffer: concurrent Push while slicing", ConcurrentPushAndSlice);
        results.Check("replay: RAM and Hybrid supply both clip lengths", ReplayHistory);
        results.Check("replay: separate audio shares limits and survives export and reset", SeparateAudio);
        results.Check("replay: available seconds follow export through loss, recovery and restart", AvailableHistory);
        results.Check("replay: repeated snapshots survive capture resets in both modes", ReplaySnapshotsAcrossResets);
        results.Check("replay: eviction and reset cannot recycle borrowed packets", BorrowDuringEviction);
        results.Check("replay: equal-time packets survive cross-track budget eviction", BorrowDuringBudgetEviction);
        results.Check("replay: rapid snapshots during a video-only restart", ReplayDuringRestart);
        results.Check("replay: one memory budget, VBR spikes and oversized packets", ReplayBudget);
        results.Check("replay: concurrent capture cannot overwrite snapshots", ReplayConcurrency);
        results.Check("spool: cleanup keeps clips and unrelated files", SpoolCleanup);
        results.Check("spool: stalled writes, oversized packets and overflow bound the continuous tail", SpoolQueueLimits);
        results.Check("buffer: oldest and newest time read during pushes", ConcurrentPushAndTimes);
        results.Check("pool: fine-grained buckets minimize slack and reuse buffers", PacketBufferPoolReuseAndSlack);
        results.Check("pool: trim drops cached buffers", PacketBufferPoolTrim);
        results.Check("spool: evicted packets survive on disk and rejoin the head", SpoolRoundTripsEvictedPackets);
        results.Check("spool: segments older than the history limit are deleted", SpoolPrunesOldSegments);
        results.Check("spool: a longer clip setting deepens the history of a running recorder", SpoolHistoryFollowsSettings);
        results.Check("spool: hybrid slice under eviction has no duplicate or gap", SpoolHybridSliceUnderEviction);
        results.Check("spool: distinct NAL units can share a timestamp across tiers", SpoolEqualTimes);
        results.Check("spool: the files are out of reach and go away by themselves", SpoolLeavesNothingBehind);
        results.Check("spool: later writes cannot extend the flush", SpoolDeadlineSelfTest.Watermark);
        results.Check("spool: timeout leaves writer ownership intact", SpoolDeadlineSelfTest.WriteTimeout);
        results.Check("spool: a stalled read returns the RAM snapshot", SpoolDeadlineSelfTest.ReadTimeout);
        results.Check("spool: reset invalidates a stalled read", SpoolDeadlineSelfTest.Reset);
        results.Check("spool: timed-out shutdown retains writer ownership", SpoolShutdownSelfTest.StalledWriter);
        results.Check("spool: unavailable directory respects retry cooldown and restores a continuous tail", SpoolFaultSelfTest.UnavailableDirectory);
        results.Check("spool: a disk that fails costs history, not the clip", SpoolSurvivesDiskFailure);
        results.Check("spool: a clip the head covers does not need the disk", ShortClipNeedsNoDisk);
        results.Check("recovery: the pause grows until pictures have come back to stay", RecoveryPauses);
        results.Check("video: fit landscape, portrait and ultrawide bounds without upscaling", VideoBounds);
        results.Check("limiter: 60 fps from every faster screen, and no burst after a pause", LimiterReachesTheFullRate);
        results.Check("repeater: fill short gaps and ease off during WGC inactivity", StillScreenRepeats);

        return results.Finish("RING");
    }

    private static byte[] Rented(int size = 64) => PacketBufferPool.Rent(size);

    private static string? ReplayHistory()
    {
        foreach (var mode in new[] { "ram_only", "hybrid" })
        {
            var dir = TestSpoolDirectory();
            try
            {
                var config = new ClippyConfig { BufferStorageMode = mode };
                var (video, audio, vs, ads) = RingBuffer.CreateReplay(config, null, 32, directory: dir);
                using var videoSpool = vs;
                using var audioSpool = ads;
                var hybrid = mode == "hybrid";
                if ((vs is not null) != hybrid || (ads is not null) != hybrid ||
                    (video.OnEvicted is not null) != hybrid || (audio.OnEvicted is not null) != hybrid)
                    return $"unexpected disk writers for {mode}";

                for (var i = 0; i <= 200; i++)
                {
                    video.Push(Rented(8192), 8192, i, i % 2 == 0);
                    audio.Push([(byte)i], i, true);
                }
                foreach (var seconds in new[] { 30, 180 })
                {
                    var before = GC.GetAllocatedBytesForCurrentThread();
                    using var snapshot = ClipBuilder.SliceReplay(video, audio, vs, ads, 200 - seconds, 200);
                    var (v, a) = (snapshot.Video, snapshot.Audio);
                    var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                    if (v.Count != seconds + 1 || a.Count != v.Count || !v[0].IsKeyframe ||
                        v[0].CaptureClockSeconds != 200 - seconds || a[0].Span[0] != 200 - seconds)
                        return $"{mode} lost part of the {seconds} second clip";
                    // Even the short payload alone is 248 KiB. Only allocate the two lists.
                    if (!hybrid && allocated > 64 * 1024)
                        return $"{seconds}s clip allocated {allocated} bytes";
                }
                if (!hybrid)
                {
                    if (video.OldestSeconds != 10 || audio.OldestSeconds != 10 || Directory.Exists(dir))
                        return "Only RAM lost history or opened the spool directory";
                    config.LongClipSeconds = 300;
                    video.Push([1], 320, true);
                    if (video.OldestSeconds != 10)
                        return "history did not follow a live change in duration";
                }
                video.Clear();
                audio.Clear();
            }
            finally { TryDelete(dir); }
        }
        var recording = RingBuffer.CreateReplay(new ClippyConfig(), TimeSpan.FromMinutes(10), 32);
        recording.Video.Push([1], 0, true);
        recording.Video.Push([2], 610, true);
        return recording.Video.Count == 2 ? null : "fixed duration recording was trimmed early";
    }

    private static string? SeparateAudio()
    {
        const int mib = 1024 * 1024;
        foreach (var mode in new[] { "ram_only", "hybrid" })
        {
            var dir = TestSpoolDirectory();
            try
            {
                var config = new ClippyConfig { BufferStorageMode = mode, MaxBufferMemoryMB = 1 };
                var (video, audio, vs, ads) = RingBuffer.CreateReplay(config, null, 3,
                    directory: dir, separateAudio: true);
                using var videoSpool = vs;
                using var audioSpool = ads;
                if (audio.Microphone is not { } mic) return "missing microphone ring";
                video.Push([1], 0, true);
                using (var silent = ClipBuilder.SliceReplay(video, audio, vs, ads, 0, 0))
                    if (silent.Microphone is not { Count: 0 }) return "missing separate layout before first sound";
                for (int i = 1; i <= 10; i++)
                {
                    video.Push([(byte)i], i, true);
                    audio.Push([(byte)(i + 10)], i, true);
                    if (i > 1) mic.Push([(byte)(i + 20)], i + 0.25, true);
                }

                using var saved = ClipBuilder.SliceReplay(video, audio, vs, ads, 1, 10);
                using var other = ClipBuilder.SliceReplay(video, audio, vs, ads, 1, 10);
                if (saved.Microphone is not { Count: 8 } voice || other.Microphone is not { Count: 8 } copy ||
                    voice[0].Data == copy[0].Data || saved.Video.Count != 10 || saved.Audio.Count != 10)
                    return $"{mode}: wrong packet range or shared second reader";

                if (mode == "ram_only")
                {
                    if (voice[0] != mic.Packets[0]) return "microphone packets were not borrowed";
                    mic.Push(Rented(mib), 1, 11, true);
                    if (video.Count != 0 || audio.Count != 0 || mic.RetainedBytes != mib ||
                        saved.EvictedBytes != 28 * 512)
                        return "microphone did not share the RAM budget and lease";
                }
                else
                {
                    if (ads?.Microphone is not { } spool) return "missing microphone spool";
                    spool.Evict(new StoredPacket(Rented(mib / 2 + 1), 1, 7.5, true));
                    using var reduced = ClipBuilder.SliceReplay(video, audio, vs, ads, 1, 10);
                    if (!ads.Degraded || ads.LostUntil != 7.5 || video.AvailableSeconds(vs, ads) != 2 ||
                        reduced.Video[0].CaptureClockSeconds != 8 || reduced.Audio[0].CaptureClockSeconds != 8 ||
                        reduced.Microphone?[0].CaptureClockSeconds != 8.25)
                        return "microphone overflow did not align all tracks to the surviving RAM history";
                }
                video.Clear();
                audio.Clear();
                vs?.Reset(11);
                ads?.Reset(11);
                if (mic.Count != 0 || DiskSpooler.SliceHybrid(mic, ads?.Microphone, 0, 10).Count != 0)
                    return "microphone history survived reset";
                for (int i = 0; i < 32; i++) mic.Push([255], 12 + i, true);
                if (voice[0].Span[0] != 22 || copy[^1].Span[0] != 29 || saved.Audio[0].Span[0] != 11)
                    return $"{mode}: active export lost its original audio packets";
                audio.Clear();
            }
            finally { TryDelete(dir); }
        }
        return null;
    }

    private static string? AvailableHistory()
    {
        var dir = TestSpoolDirectory();
        try
        {
            // A pending settings change must not change the active storage mode on resume.
            var config = new ClippyConfig { BufferStorageMode = "hybrid" };
            var replay = RingBuffer.CreateReplay(config, null, 5, directory: dir, storageMode: "ram_only");
            using var unexpectedVideo = replay.VideoSpool;
            using var unexpectedAudio = replay.AudioSpool;
            if (unexpectedVideo != null || unexpectedAudio != null || config.BufferStorageMode != "hybrid")
                return "resume applied a pending storage change or overwrote the preference";

            using var vs = new DiskSpooler("video", 12, dir, segmentSeconds: 3);
            using var ads = new DiskSpooler("audio", 12, dir, segmentSeconds: 3);
            var video = new RingBuffer(5, true) { OnEvicted = vs.Evict };
            var audio = new RingBuffer(1, false) { OnEvicted = ads.Evict };

            bool Matches(double expected)
            {
                var span = video.AvailableSeconds(vs, ads);
                using var saved = ClipBuilder.SliceReplay(video, audio, vs, ads, 0, video.NewestSeconds);
                var actual = saved.Video.Count == 0 ? 0 :
                    saved.Video[^1].CaptureClockSeconds - saved.Video[0].CaptureClockSeconds;
                return span == expected && span == actual;
            }

            if (!Matches(0)) return "empty replay had a duration";
            for (int i = 0; i <= 13; i++) video.Push([1], i, i % 2 == 0);
            if (!Matches(13)) return "missing audio shortened a silent clip";
            // Lose the AAC packet at 10 s. The RAM head starts at 8 s, but the
            // first usable keyframe is strictly after the loss, at 12 s.
            for (int i = 0; i <= 12; i++)
                audio.Push(Rented(i == 10 ? 1024 * 1024 + 1 : 64), 1, i, true);
            if (!ads.Degraded || !Matches(1)) return "degraded audio crossed a gap in RAM";
            for (int i = 13; i <= 19; i++)
            {
                if (i > 13) video.Push([1], i, i % 2 == 0);
                audio.Push([1], i, true);
            }
            if (ads.Flush() != DiskSpooler.FlushResult.Complete || ads.Degraded || !Matches(7))
                return "recovered audio crossed a gap on disk";
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 1000; i++)
                if (video.AvailableSeconds(vs, ads) != 7) return "a history read changed the duration";
            if (GC.GetAllocatedBytesForCurrentThread() != before) return "history reads allocated memory";

            vs.Reset(video.NewestSeconds);
            video.Clear();
            video.Push([1], 20, false);
            video.Push([1], 21, false);
            if (!Matches(0)) return "video restart reused a keyframe from the previous generation";
            video.Push([1], 22, true);
            video.Push([1], 23.5, false);
            if (!Matches(1.5)) return "restarted video lost a fractional second";
            for (int i = 24; i <= 60; i++) video.Push([1], i, i % 2 == 0);
            if (vs.Flush() != DiskSpooler.FlushResult.Complete) return "video did not drain";
            var retained = video.AvailableSeconds(vs, ads);
            if (retained is < 16 or > 20 || !Matches(retained))
                return $"segment pruning left {retained} seconds available";
            video.Clear();
            audio.Clear();
            return null;
        }
        finally { TryDelete(dir); }
    }

    private static string? ReplaySnapshotsAcrossResets()
    {
        foreach (var mode in new[] { "ram_only", "hybrid" })
        {
            var dir = TestSpoolDirectory();
            try
            {
                var config = new ClippyConfig { BufferStorageMode = mode };
                var (video, audio, vs, ads) = RingBuffer.CreateReplay(config, null, 32, directory: dir);
                using var videoSpool = vs;
                using var audioSpool = ads;
                for (var start = 0; start < 800; start += 200)
                {
                    for (var i = 0; i < 200; i++)
                    {
                        video.Push([(byte)i], start + i, i % 2 == 0);
                        audio.Push([(byte)(255 - i)], start + i, true);
                    }

                    // The last picture is between keyframes. Both tracks must include the extra second.
                    var end = start + 199;
                    using var shortClip = ClipBuilder.SliceReplay(video, audio, vs, ads, end - 30, end);
                    using var longClip = ClipBuilder.SliceReplay(video, audio, vs, ads, end - 180, end);
                    video.Clear();
                    audio.Clear();
                    vs?.Reset(end);
                    ads?.Reset(end);
                    if (video.RetainedBytes + audio.RetainedBytes != 0 ||
                        DiskSpooler.SliceHybrid(video, vs, start, end).Count != 0 ||
                        DiskSpooler.SliceHybrid(audio, ads, start, end).Count != 0)
                        return $"{mode} retained old history after reset at {end}";

                    // Exercise reuse of returned buffers while previous exports still read their snapshots.
                    video.Push([255], end + 0.5, true);
                    audio.Push([255], end + 0.5, true);
                    foreach (var (clip, first) in new[] { (shortClip, 168), (longClip, 18) })
                    {
                        if (clip.Video.Count != 200 - first || clip.Audio.Count != clip.Video.Count || !clip.Video[0].IsKeyframe)
                            return $"{mode} incomplete snapshot from {start + first}";
                        for (var i = first; i < 200; i++)
                        {
                            var v = clip.Video[i - first];
                            var a = clip.Audio[i - first];
                            if (v.CaptureClockSeconds != start + i || a.CaptureClockSeconds != start + i ||
                                v.Span[0] != i || a.Span[0] != 255 - i)
                                return $"{mode} snapshot changed at {start + i}";
                        }
                    }
                    video.Clear();
                    audio.Clear();
                }
            }
            finally { TryDelete(dir); }
        }
        return null;
    }

    private static string? BorrowDuringEviction()
    {
        var (video, audio, _, _) = RingBuffer.CreateReplay(new ClippyConfig { MaxBufferMemoryMB = 1 }, null, 32);
        void Fill(int i)
        {
            video.Push(BitConverter.GetBytes(i), i, true);
            audio.Push(BitConverter.GetBytes(~i), i, true);
        }
        Fill(10);
        Fill(11);
        using var saved = ClipBuilder.SliceReplay(video, audio, null, null, 10, 11);
        if (Monitor.IsEntered(video.Gate) || saved.Video[0] != video.Packets[0] || saved.Audio[0] != audio.Packets[0])
            return "the snapshot copied packets or held the gate";
        using (var nested = ClipBuilder.SliceReplay(video, audio, null, null, 10, 11))
            if (nested.Video[0].Data == saved.Video[0].Data || nested.Audio[0].Data == saved.Audio[0].Data)
                return "a second reader shared the first lease";

        PacketBufferPool.Trim();
        video.Push(BitConverter.GetBytes(400), 400, true);
        audio.Clear();
        if (PacketBufferPool.CachedBytes != 0 || saved.EvictedBytes != 4 * 512)
            return "eviction exposed borrowed arrays";
        // Model a stalled file write through repeated compaction and pool reuse.
        for (int i = 401; i <= 4500; i++) Fill(i);
        if (saved.EvictedBytes != 4 * 512 || PacketBufferPool.CachedBytes == 0)
            return "a stalled export retained unrelated evictions";
        for (int i = 0; i < 2; i++)
            if (BitConverter.ToInt32(saved.Video[i].Span) != 10 + i ||
                BitConverter.ToInt32(saved.Audio[i].Span) != ~(10 + i))
                return "payload was reused while the snapshot was in progress";
        saved.Dispose();
        try
        {
            using var next = video.TryBorrowReplay(audio, 4499, 4500);
            if (next is null) return "could not start a second export";
            saved.Dispose();
            if (video.TryBorrowReplay(audio, 4499, 4500) != null)
                return "repeated disposal released a later snapshot";
            throw new OperationCanceledException();
        }
        catch (OperationCanceledException) { }
        PacketBufferPool.Trim();
        video.Clear();
        audio.Clear();
        using var after = video.TryBorrowReplay(audio, 0, 4500);
        return after is null || PacketBufferPool.CachedBytes == 0 ? "failed export left a lease" : null;
    }

    private static string? BorrowDuringBudgetEviction()
    {
        const int mib = 1024 * 1024;
        var (video, audio, _, _) = RingBuffer.CreateReplay(new ClippyConfig { MaxBufferMemoryMB = 1 }, null, 32);
        video.Push([1], 0, true);
        video.Push([2], 1, false); // Same timestamp, but before the selected keyframe.
        video.Push([3], 1, true);
        video.Push([4], 1, false);
        video.Push([5], 2, false);
        audio.Push([6], 0.5, true);
        audio.Push([7], 1, true);
        audio.Push([8], 1, true);
        audio.Push([9], 2, true);

        using var saved = ClipBuilder.SliceReplay(video, audio, null, null, 1, 1);
        PacketBufferPool.Trim();
        audio.Push(Rented(mib), 1, 3, true);
        if (video.Count != 0 || video.RetainedBytes != 0 || audio.Count != 1 || audio.RetainedBytes != mib)
            return "the active snapshot prevented budget eviction";
        if (saved.EvictedBytes != 4 * 512 || PacketBufferPool.CachedBytes != 5 * 512)
            return "wrong range protected across budget eviction";
        audio.Clear();
        if (PacketBufferPool.CachedBytes != mib + 5 * 512)
            return "the surviving audio buffer was not returned exactly once";
        if (saved.Video.Count != 2 || saved.Audio.Count != 2 || !saved.Video[0].IsKeyframe)
            return "incorrect selection at the shared timestamp";
        for (int i = 0; i < 2; i++)
            if (saved.Video[i].Span.Length != 1 || saved.Audio[i].Span.Length != 1 ||
                saved.Video[i].Span[0] != 3 + i || saved.Audio[i].Span[0] != 7 + i)
                return "snapshot included padding or lost packet order";
        return null;
    }

    private static string? ReplayDuringRestart()
    {
        foreach (var mode in new[] { "ram_only", "hybrid" })
        {
            var dir = TestSpoolDirectory();
            var saved = new List<RingBuffer.ReplaySnapshot>();
            try
            {
                var config = new ClippyConfig { BufferStorageMode = mode };
                var (video, audio, vs, ads) = RingBuffer.CreateReplay(config, null, 32, directory: dir);
                using var videoSpool = vs;
                using var audioSpool = ads;

                void Capture(int from, int to)
                {
                    for (int i = from; i <= to; i++)
                    {
                        video.Push(BitConverter.GetBytes(i), i, i % 2 == 0);
                        audio.Push(BitConverter.GetBytes(~i), i, true);
                    }
                }

                Capture(0, 199);
                saved.Add(ClipBuilder.SliceReplay(video, audio, vs, ads, 19, 199));
                // Match RestartVideoPipeline: reset only video, spool before ring.
                // Keep the old audio window available until all readers have returned.
                using var start = new Barrier(2);
                void Ready()
                {
                    if (!start.SignalAndWait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
                }
                Parallel.Invoke(
                    () =>
                    {
                        Ready();
                        vs?.Reset(video.NewestSeconds);
                        video.Clear();
                        Capture(200, 203);
                    },
                    () =>
                    {
                        Ready();
                        for (var i = 0; i < 32; i++)
                            saved.Add(ClipBuilder.SliceReplay(video, audio, vs, ads, i % 2 == 0 ? 169 : 19, 199));
                    });

                // Reuse returned arrays before inspecting any snapshot. A racing
                // request can miss video altogether, or lose just the Hybrid tail.
                Capture(204, 399);
                saved.Add(ClipBuilder.SliceReplay(video, audio, vs, ads, 219, 399));
                video.Clear();
                audio.Clear();
                for (var i = 0; i < saved.Count; i++)
                {
                    var (v, a) = (saved[i].Video, saved[i].Audio);
                    var end = i == saved.Count - 1 ? 399 : 199;
                    var racing = i > 0 && i < saved.Count - 1;
                    var expected = racing && i % 2 == 1 ? 32 : 182;
                    var interrupted = racing && (v.Count == 0 || (vs is not null && v.Count == 32));
                    if (v.Count != a.Count || (v.Count != expected && !interrupted))
                        return $"{mode} request {i} returned {v.Count} pictures and {a.Count} audio packets";
                    for (var j = 0; j < v.Count; j++)
                    {
                        var time = end + 1 - v.Count + j;
                        if (v[j].CaptureClockSeconds != time || a[j].CaptureClockSeconds != time ||
                            v[j].IsKeyframe != (time % 2 == 0) || BitConverter.ToInt32(v[j].Span) != time ||
                            BitConverter.ToInt32(a[j].Span) != ~time)
                            return $"{mode} request {i} has a missing or overwritten packet at {time}";
                    }
                }
            }
            finally
            {
                foreach (var snapshot in saved) snapshot.Dispose();
                TryDelete(dir);
            }
        }
        return null;
    }

    private static string? ReplayBudget()
    {
        const int mib = 1024 * 1024;
        var warnings = 0;
        var (video, audio, _, _) = RingBuffer.CreateReplay(new ClippyConfig { MaxBufferMemoryMB = 1 },
            null, 32, () => warnings++);
        // A single byte of payload in each quarter MiB array. Audio pushes the video past the limit.
        for (var i = 0; i < 4; i++)
            video.Push(Rented(mib / 4), 1, i, i % 2 == 0);
        if (video.RetainedBytes != mib || warnings != 0)
            return "the exact byte limit was not respected";
        audio.Push([1], 4, true);
        if (video.OldestSeconds != 2 || video.RetainedBytes != mib / 2 || audio.RetainedBytes != 512)
            return "audio did not evict the oldest GOP";
        if (video.AvailableSeconds(null, null) != 1) return "available history included an evicted GOP";
        video.Push(new byte[mib + 1], 5, false);
        video.Push([1], 6, false);
        if (video.Count != 0 || video.RetainedBytes != 0 || video.AvailableSeconds(null, null) != 0)
            return "video depends on an oversized packet";
        video.Push([2], 7, true);
        audio.Push(Rented(mib + 1), 1, 8, true);
        if (video.Count != 1 || audio.Count != 0 || warnings != 1)
            return "oversized audio broke recovery or caused repeated warnings";
        for (var i = 0; i < 512; i++)
        {
            var size = i % 13 == 0 ? 400_000 : 4097;
            video.Push(Rented(size), size, 10 + i / Fps, i % 5 == 0);
            audio.Push([1], 10 + i / Fps, true);
            if (video.RetainedBytes + audio.RetainedBytes > mib || (video.Count > 0 && !video.Packets[0].IsKeyframe))
                return $"invalid history after VBR packet {i}";
        }
        video.Clear();
        audio.Clear();
        if (video.RetainedBytes + audio.RetainedBytes != 0 || video.Count + audio.Count != 0 || warnings != 1)
            return "clear left packets charged or repeated the warning";

        PacketBufferPool.Trim();
        PacketBufferPool.Return(new byte[PacketBufferPool.MaxCachedBytes]);
        PacketBufferPool.Return(new byte[512]);
        var cached = PacketBufferPool.CachedBytes;
        PacketBufferPool.Trim();
        return cached == PacketBufferPool.MaxCachedBytes && PacketBufferPool.CachedBytes == 0
            ? null : $"pool retained {cached} bytes before trim and {PacketBufferPool.CachedBytes} after";
    }

    private static string? ReplayConcurrency()
    {
        var (video, audio, _, _) = RingBuffer.CreateReplay(new ClippyConfig { MaxBufferMemoryMB = 1 }, null, 32);
        static void Push(RingBuffer ring, int i, bool key)
        {
            var data = Rented(8192);
            BitConverter.TryWriteBytes(data, i);
            ring.Push(data, sizeof(int), i, key);
        }
        Push(video, 0, true);
        Push(audio, 0, true);
        using var first = ClipBuilder.SliceReplay(video, audio, null, null, 0, 0);
        Parallel.Invoke(
            () => { for (var i = 1; i <= 4096; i++) Push(video, i, i % 4 == 0); },
            () => { for (var i = 1; i <= 4096; i++) Push(audio, i, true); },
            () =>
            {
                for (var i = 0; i < 128; i++)
                {
                    if (i == 64)
                    {
                        if (BitConverter.ToInt32(first.Video.Single().Span) != 0 ||
                            BitConverter.ToInt32(first.Audio.Single().Span) != 0)
                            throw new InvalidOperationException("snapshot changed after buffer reuse");
                        first.Dispose(); // Switch from concurrent reader copies to rotating borrowed ranges.
                    }
                    var end = video.NewestSeconds;
                    using var snapshot = ClipBuilder.SliceReplay(video, audio, null, null, end - 30, end);
                    var (v, a) = (snapshot.Video, snapshot.Audio);
                    if ((v.Count > 0 && !v[0].IsKeyframe) || v.Concat(a).Any(p => BitConverter.ToInt32(p.Span) != p.CaptureClockSeconds))
                        throw new InvalidOperationException("packet overwritten during export");
                }
            });
        if (video.RetainedBytes + audio.RetainedBytes > 1024 * 1024)
            return "shared budget exceeded";
        video.Clear();
        audio.Clear();
        using var last = video.TryBorrowReplay(audio, 0, 4096);
        return last is null ? "snapshot was not released" : null;
    }

    private static string? SpoolCleanup()
    {
        var dir = TestSpoolDirectory();
        try
        {
            Directory.CreateDirectory(dir);
            string[] stale = [$"video-{Guid.NewGuid():N}.tmp", $"audio-{Guid.NewGuid():N}.tmp",
                "spool_video_01.tmp", "spool_audio_42.tmp"];
            string[] keep = ["clip.mp4", "audio-mine.tmp", "spool_video_personal.tmp"];
            foreach (var name in stale.Concat(keep))
                File.WriteAllText(Path.Combine(dir, name), "data");
            DiskSpooler.Cleanup(dir);
            return stale.Any(name => File.Exists(Path.Combine(dir, name))) ||
                   keep.Any(name => !File.Exists(Path.Combine(dir, name)))
                ? "cleanup removed unrelated files or left old segments" : null;
        }
        finally { TryDelete(dir); }
    }

    private static string? LimiterReachesTheFullRate()
    {
        const int Seconds = 60;
        foreach (var hz in new[] { 30.0, 59.94, 60, 75, 100, 120, 144, 165, 240, 360 })
        foreach (var jitterMs in new[] { 0.0, 0.5, 1.5 })
        {
            var random = new Random(7);
            var limiter = new FrameLimiter(1.0 / 60);
            var admitted = new List<double>();
            for (var i = 0; i < hz * Seconds; i++)
            {
                var at = 100 + i / hz + random.NextDouble() * jitterMs / 1000;
                if (limiter.Admit(at))
                    admitted.Add(at);
            }

            var fps = admitted.Count / (double)Seconds;
            if (Math.Abs(fps - Math.Min(hz, 60)) > 0.5)
                return $"{fps:F1} fps from a {hz} Hz screen with {jitterMs} ms of jitter";

            // A minute's average can hide drift followed by a burst. Allow one picture
            // of startup credit and the limiter's 2 ms slack throughout the run.
            for (var i = 1; i < admitted.Count; i++)
            {
                var drift = admitted[i] - admitted[0] - i / Math.Min(hz, 60);
                if (Math.Abs(drift) > 1.0 / 60 + 0.002)
                    return $"{drift * 1000:F2} ms drift at picture {i} from {hz} Hz with {jitterMs} ms jitter";
            }

            var longest = admitted.Zip(admitted.Skip(1), (a, b) => b - a).Max() * 1000;
            // At non-integral ratios the next refresh can be almost a refresh period away.
            var allowance = hz is 120 or 240 ? 2 : 1000.0 / hz + jitterMs;
            if (longest > 1000.0 / 60 + allowance)
                return $"{longest:F1} ms between two pictures from a {hz} Hz screen with {jitterMs} ms of jitter";
        }

        // After each idle period a single change must get through immediately.
        // Even a burst of 1000 pictures a second may only spend one picture of credit.
        var paused = new FrameLimiter(1.0 / 60);
        paused.Admit(100);
        foreach (var start in new[] { 110, 141, 322 })
        {
            if (!paused.Admit(start))
                return $"first picture after idle rejected at {start} s";
            var after = 1 + Enumerable.Range(1, 999).Count(ms => paused.Admit(start + ms / 1000.0));
            if (after is < 60 or > 62)
                return $"{after} pictures in the second after a pause";
        }
        return null;
    }

    private static string? StillScreenRepeats()
    {
        const int Seconds = 20;
        const double Period = 1.0 / 60;

        // Screens of all speeds, watched every 16 ms or, as Windows also does it, every 31.
        foreach (var hz in new[] { 0.5, 3, 15, 24, 29, 31, 45, 60 })
        {
            foreach (var check in new[] { 0.016, 0.031 })
            {
                var repeater = new FrameRepeater(Period);
                double last = 100;
                int fresh = 0, total = 1, checks = 1;
                while (true)
                {
                    // A picture is stamped 5 ms before it is delivered.
                    var stamp = 100 + (fresh + 1) / hz;
                    var checkAt = 100 + checks * check;
                    if (Math.Min(stamp + 0.005, checkAt) > 100 + Seconds)
                        break;

                    if (stamp + 0.005 < checkAt)
                    {
                        if (stamp <= last)
                            return $"a new picture of a {hz} fps screen comes before a repeat";
                        (last, fresh, total) = (stamp, fresh + 1, total + 1);
                        continue;
                    }

                    checks++;
                    while (repeater.Next(checkAt, last, 100 + fresh / hz) is { } at)
                    {
                        if (at <= last || at > checkAt)
                            return $"a repeat at {at:F3} after a picture at {last:F3}";
                        (last, total) = (at, total + 1);
                    }
                }

                var fps = total / (double)Seconds;
                if (fps is < 29 or > 60.5)
                    return $"NVENC gets {fps:F1} pictures a second from a {hz} fps screen";
                if (hz == 3 && fps < 55)
                    return $"a screen of {hz} fps is filled up to {fps:F1} only";
            }
        }

        // A lone change after a long pause resumes the usual cadence immediately.
        var idle = new FrameRepeater(Period);
        double latest = 0;
        int repeats = 0;
        for (int tick = 1; tick <= 180000; tick += 16)
            while (idle.Next(tick / 1000.0, latest, 0) is { } next)
            {
                if (next <= latest || next - latest > 2 * Period + 1e-9)
                    return $"unexpected repeat {latest} -> {next}";
                latest = next;
                repeats++;
            }
        if (repeats is < 5425 or > 5430 || latest >= 180 || 180 - latest > 0.1)
            return $"{repeats} repeats through {latest} s after three minutes idle";
        if (idle.Next(180.04, 180, 180) != 180 + Period)
            return "a fresh picture did not restore full-rate repeats";

        // A computer that slept for an hour does not encode that hour.
        var after = 0;
        double newest = 100;
        while (new FrameRepeater(Period).Next(3700, newest, 100) is { } at)
            (newest, after) = (at, after + 1);
        return after is >= 1 and <= 16 ? null : $"{after} pictures to make up for an hour";
    }

    private static string? RecoveryPauses()
    {
        // Attempts as soon as they are allowed, looked at ten times a second as the health check would.
        static string Pauses(RecoveryBackoff backoff, ref double now, int attempts, bool withEncoder)
        {
            var pauses = new List<double>();
            for (var i = 0; i < attempts; i++)
            {
                backoff.Begin(now);
                if (!withEncoder)
                    backoff.NoEncoder(now);
                var started = now;
                while (!backoff.Due(now))
                    now += 0.1;
                pauses.Add(Math.Round(now - started));
            }

            return string.Join(' ', pauses);
        }

        var backoff = new RecoveryBackoff();
        var now = 100.0;
        if (!backoff.Due(now) || backoff.Observe(now))
            return "a healthy recorder has to wait, or hears that it is healthy again";

        if (Pauses(backoff, ref now, 6, withEncoder: true) is var first && first != "1 2 4 8 10 10")
            return $"pauses are {first}";

        // Six attempts so far. An encoder that dies early, or pictures from before the attempt, change nothing.
        backoff.Begin(now);
        if (backoff.Observe(now - 1) || backoff.Observe(now + 9.9) || backoff.Attempts != 7 || backoff.Due(now + 9.9))
            return "10 s without a dead encoder were not waited for";
        if (!backoff.Observe(now + 10.1) || backoff.Attempts != 0 || !backoff.Due(now + 10.1))
            return "the attempts still count after 10 s of pictures";
        if (backoff.Observe(now + 11))
            return "the end of the outage is reported twice";

        now += 20;
        var second = Pauses(backoff, ref now, 8, withEncoder: false);
        return second == "1 2 4 8 16 32 60 60" ? null : $"pauses without any encoder are {second}";
    }

    /// <summary>
    /// Called by a pushing thread: holds it until the slicing one has finished one more slice, so that
    /// the two overlap however they are scheduled. The slicing thread has to be started first.
    /// </summary>
    private static void AwaitNextSlice(ref int slices, Thread slicer)
    {
        var before = Volatile.Read(ref slices);
        while (Volatile.Read(ref slices) == before && slicer.IsAlive)
            Thread.Yield();
    }

    /// <summary>
    /// The export log and the memory trim read these while the drain thread pushes. The trim keeps
    /// moving the list, and a read that lands in the middle of it is past the end of the list, or
    /// returns a time the ring never held.
    /// </summary>
    private static string? ConcurrentPushAndTimes()
    {
        const int Packets = 400_000;
        var ring = new RingBuffer(1.0, isVideo: true);
        ring.Push(Rented(), 64, 1, true);
        var pusher = new Thread(() =>
        {
            for (var i = 1; i < Packets; i++)
                ring.Push(Rented(), 64, 1 + (i / Fps), i % 5 == 0);
        });
        pusher.Start();

        string? error = null;
        var reads = 0;
        try
        {
            for (; pusher.IsAlive && error is null; reads++)
            {
                var oldest = ring.OldestSeconds;
                var newest = ring.NewestSeconds;
                var count = ring.Count;
                if (oldest < 1 || newest < oldest || count is < 1 or > 32)
                    error = $"{count} packets from {oldest} to {newest}";
            }
        }
        catch (Exception ex)
        {
            error = $"a read failed with {ex.GetType().Name}";
        }
        pusher.Join();
        return error ?? (reads < 1000 ? $"only {reads} reads overlapped, the test proves nothing" : null);
    }

    /// <summary>
    /// One thread pushes continuously while another slices, which is what the live recorder does.
    /// Slice returns the ring's own StoredPacket objects, so a torn read here would show up as an
    /// out-of-range list access or a packet whose length does not match its buffer. Before the ring
    /// was made thread-safe this test reproduced both.
    /// </summary>
    private static string? ConcurrentPushAndSlice()
    {
        var ring = new RingBuffer(MaxSeconds, isVideo: true);
        var error = (string?)null;
        Exception? thrown = null;
        var slices = 0;
        var pushed = false;

        var slicer = new Thread(() =>
        {
            try
            {
                var seen = 0;
                while (!Volatile.Read(ref pushed))
                {
                    var slice = ring.Slice(0, double.MaxValue);
                    Interlocked.Increment(ref slices);
                    seen += slice.Count;

                    // Every returned packet must be readable and self-consistent. The ring owns these
                    // buffers, so Length must fit inside Data; a torn read would break that.
                    foreach (var packet in slice)
                    {
                        if (packet.Data is null || packet.Length < 0 || packet.Length > packet.Data.Length)
                        {
                            error = $"torn packet: Length={packet.Length}, Data.Length={packet.Data?.Length}";
                            return;
                        }

                        if (packet.Span.Length != packet.Length)
                        {
                            error = "Span length disagrees with Length";
                            return;
                        }
                    }
                }

                // A green result is worthless if the two threads never actually overlapped.
                if (slices < 3 || seen < 1000)
                {
                    error = $"slicer got {slices} slices / {seen} packets: no real overlap, test proves nothing";
                }
            }
            catch (Exception ex)
            {
                thrown = ex;
            }
        });

        var pusher = new Thread(() =>
        {
            try
            {
                for (var i = 0; i < 20000; i++)
                {
                    ring.Push(Rented(), 64, i / Fps, i % 30 == 0);

                    if (i % 8 == 0)
                        Thread.Yield();
                    if (i % 2000 == 1999)
                        AwaitNextSlice(ref slices, slicer);
                }
            }
            catch (Exception ex)
            {
                thrown = ex;
            }
            finally
            {
                Volatile.Write(ref pushed, true);
            }
        });

        slicer.Start();
        pusher.Start();
        pusher.Join();
        slicer.Join();

        if (thrown is not null)
        {
            return $"{thrown.GetType().Name}: {thrown.Message}";
        }

        return error;
    }

    private static string? PacketBufferPoolReuseAndSlack()
    {
        var size = 135 * 1024;
        var buf1 = PacketBufferPool.Rent(size);
        if (buf1.Length < size)
            return $"rented buffer length {buf1.Length} is smaller than requested {size}";
        if (buf1.Length > size + 16384)
            return $"slack is too high: rented {buf1.Length} for requested {size} (slack {buf1.Length - size})";

        PacketBufferPool.Return(buf1);
        var buf2 = PacketBufferPool.Rent(size);
        if (!ReferenceEquals(buf1, buf2))
            return "pool did not reuse returned buffer of matching bucket";
        PacketBufferPool.Return(buf2);
        return null;
    }

    private static string? PacketBufferPoolTrim()
    {
        var buf = PacketBufferPool.Rent(1024);
        PacketBufferPool.Return(buf);
        PacketBufferPool.Trim();
        var buf2 = PacketBufferPool.Rent(1024);
        if (ReferenceEquals(buf, buf2))
            return "buffer was returned from pool after Trim()";
        PacketBufferPool.Return(buf2);
        return null;
    }

    /// <summary>Pushes `seconds` of 30 fps video, an I-frame every second, tracking the widest span.</summary>
    private static (RingBuffer Ring, double WorstSpan) PushVideo(double seconds)
    {
        var ring = new RingBuffer(MaxSeconds, isVideo: true);
        var worst = 0.0;
        for (var i = 0; i < (int)(seconds * Fps); i++)
        {
            ring.Push(Rented(), 64, i / Fps, i % 30 == 0);
            if (ring.Count > 1)
                worst = Math.Max(worst, ring.NewestSeconds - ring.OldestSeconds);
        }
        return (ring, worst);
    }

    private static string? VideoRespectsMaxDuration()
    {
        var (ring, worst) = PushVideo(seconds: 240);
        if (worst > MaxSeconds + 1e-9)
        {
            ring.Clear();
            return $"buffer span reached {worst:F3} s, over the {MaxSeconds} s limit";
        }

        // 4 minutes of pushing must still hold roughly a full window.
        if (ring.Count < Fps * 100)
        {
            var c = ring.Count;
            ring.Clear();
            return $"only {c} packets retained, expected about {Fps * MaxSeconds:F0}";
        }

        ring.Clear();
        return null;
    }

    private static string? VideoHeadIsKeyframe()
    {
        var (ring, _) = PushVideo(seconds: 240);
        var first = ring.Packets[0];
        if (!first.IsKeyframe)
        {
            ring.Clear();
            return "oldest packet is not a keyframe";
        }

        ring.Clear();
        return null;
    }

    private static string? BoundaryIsDeterministic()
    {
        // A packet landing exactly on the limit must behave the same on every run: it survives while
        // newest-oldest <= max, and is dropped the moment the span exceeds max. No tolerance, no race.
        var keep = new RingBuffer(10.0, isVideo: false);
        keep.Push(Rented(), 8, 0.0, true);
        keep.Push(Rented(), 8, 10.0, true); // span == limit exactly
        var keptExactly = keep.Count;

        var drop = new RingBuffer(10.0, isVideo: false);
        drop.Push(Rented(), 8, 0.0, true);
        drop.Push(Rented(), 8, 10.0000001, true); // span a hair over the limit
        var keptJustOver = drop.Count;

        keep.Clear();
        drop.Clear();

        if (keptExactly != 2)
            return $"packet exactly on the boundary was dropped: kept {keptExactly}";

        if (keptJustOver != 1)
            return $"packet just over the boundary was kept: kept {keptJustOver}";

        return null;
    }

    private static string? TrimMutationIsCaught()
    {
        // Give the assertion above teeth: with the trim disabled the same pattern must blow past the
        // limit. If this ever passes, the maxDuration test is vacuous.
        var ring = new RingBuffer(MaxSeconds, isVideo: true) { TrimDisabledForTest = true };
        var worst = 0.0;
        for (var i = 0; i < (int)(240 * Fps); i++)
        {
            ring.Push(Rented(), 64, i / Fps, i % 30 == 0);
            if (ring.Count > 1)
                worst = Math.Max(worst, ring.NewestSeconds - ring.OldestSeconds);
        }

        ring.Clear();
        return worst > MaxSeconds
            ? null
            : $"mutation not detected: with trim disabled the span stayed at {worst:F3} s";
    }


    private static string? AudioTrimHasNoGaps()
    {
        var ring = new RingBuffer(MaxSeconds, isVideo: false);
        for (var i = 0; i < (int)(240 * Fps); i++)
            ring.Push(Rented(), 32, i / Fps, true);

        var view = ring.Packets;
        for (var i = 1; i < view.Count; i++)
        {
            var gap = view[i].CaptureClockSeconds - view[i - 1].CaptureClockSeconds;
            // Every retained audio packet is one frame apart; a hole would show as a bigger gap.
            if (Math.Abs(gap - 1.0 / Fps) > 1e-6)
            {
                ring.Clear();
                return $"time gap of {gap:F6} s between packets {i - 1} and {i} (expected {1.0 / Fps:F6})";
            }
        }

        ring.Clear();
        return null;
    }

    private static string? SliceRespectsRange()
    {
        var ring = new RingBuffer(MaxSeconds, isVideo: true);
        for (var i = 0; i < 1000; i++)
            ring.Push(Rented(), 16, i / Fps, i % 30 == 0);

        var slice = ring.Slice(from: 10.0, to: 20.0);
        ring.Clear();

        if (slice.Count == 0)
            return "slice returned nothing";

        foreach (var packet in slice)
        {
            if (packet.CaptureClockSeconds < 10.0 || packet.CaptureClockSeconds > 20.0)
                return $"packet at {packet.CaptureClockSeconds:F3} s is outside the requested range";
        }

        return null;
    }

    private static string? PaddingDoesNotLeak()
    {
        // A rented array is longer than the logical length, so slicing must use 0..Length. Otherwise
        // pool padding bleeds into the exported elementary stream.
        var ring = new RingBuffer(MaxSeconds, isVideo: true);
        var rented = Rented(64);
        rented[10] = 0xAB; // inside the logical payload
        rented[40] = 0xCD; // past Length
        ring.Push(rented, 16, 1.0, true);

        var slice = ring.Slice(0.0, 2.0);
        var copy = slice[0].ToArrayAndRelease();
        ring.Clear();

        if (copy.Length != 16)
            return $"slice length {copy.Length}, expected 16";

        if (copy[10] != 0xAB)
            return $"payload byte lost: {copy[10]:X2}";

        for (var i = 11; i < copy.Length; i++)
        {
            if (copy[i] == 0xCD)
                return "pool padding leaked past Length into the slice";
        }

        return null;
    }

    private static string? SpoolQueueLimits()
    {
        const int mib = 1024 * 1024;
        foreach (var (track, count, size) in new[] { ("audio", 2, mib / 2), ("video", 2, 8 * mib), ("video", 4096, 512) })
        {
            var dir = TestSpoolDirectory();
            using var entered = new ManualResetEventSlim();
            using var resume = new ManualResetEventSlim();
            PacketBufferPool.Trim();
            try
            {
                using var spool = new DiskSpooler(track, () =>
                {
                    entered.Set();
                    resume.Wait(TimeSpan.FromSeconds(5));
                    return 190;
                }, dir);
                try
                {
                    if (track == "audio")
                    {
                        var oversized = Rented(mib + 1);
                        spool.Evict(new StoredPacket(oversized, 1, 0, true));
                        if (spool.Profile.Peak != 0 || !ReferenceEquals(oversized, Rented(mib + 1)))
                            return "oversized packet queued or leaked";
                    }

                    // A single payload byte in each array. The first array is in flight.
                    spool.Evict(new StoredPacket(Rented(size), 1, 1, true));
                    if (!entered.Wait(TimeSpan.FromSeconds(5))) return "writer did not start";
                    for (int i = 1; i < count; i++)
                        spool.Evict(new StoredPacket(Rented(size), 1, 1, true));
                    var rejected = Rented(64);
                    spool.Evict(new StoredPacket(rejected, 1, 1, true));
                    var profile = spool.Profile;
                    if (profile.Pending != count * size || profile.Peak != profile.Pending)
                        return $"{track}: pending {profile.Pending}, peak {profile.Peak}, expected {count * size}";
                    if (!ReferenceEquals(rejected, Rented(64)) || ReferenceEquals(rejected, Rented(64)))
                        return $"{track}: rejected packet was not returned exactly once";
                }
                finally { resume.Set(); }

                spool.Flush();
                if (spool.Profile.Pending != 0 || spool.ReadRange(0, 100).Count != 0)
                    return $"{track}: stale history or queued bytes after overflow";
                spool.Evict(new StoredPacket(Rented(64), 1, 1, true));
                spool.Flush();
                if (spool.ReadRange(0, 100).Count != 1)
                    return $"{track}: expected only the packet after the gap, despite identical timestamps";
            }
            finally
            {
                TryDelete(dir);
                PacketBufferPool.Trim();
            }
        }
        return null;
    }

    private static string? SpoolEqualTimes()
    {
        var dir = TestSpoolDirectory();
        try
        {
            using var spool = new DiskSpooler("video", 190, dir);
            var ring = new RingBuffer(1, isVideo: true) { OnEvicted = spool.Evict };
            ring.Push([0x65, 1], 0, true);
            ring.Push([0x06, 2], 2, false);
            ring.Push([0x06, 3], 2, false);
            // Trim advanced past the previous GOP. One unit is already on disk, the other in RAM.
            var slice = DiskSpooler.SliceHybrid(ring, spool, 0, 2);
            var tied = DiskSpooler.SliceHybrid(ring, spool, 2, 2);
            ring.Clear();
            return slice.Select(p => p.Span[1]).SequenceEqual(new byte[] { 1, 2, 3 }) &&
                   tied.Select(p => p.Span[1]).SequenceEqual(new byte[] { 2, 3 })
                ? null : "equal-time packets were reordered or dropped";
        }
        finally { TryDelete(dir); }
    }

    private static string TestSpoolDirectory() =>
        Path.Combine(Path.GetTempPath(), "Clippy", "spool-test-" + Guid.NewGuid().ToString("N"));

    private static void TryDelete(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A leftover test folder is not worth failing a green test run over.
        }
    }

    /// <summary>
    /// Tier 1 (RAM head) + Tier 2 (disk spool) round trip: 10 s of packets pushed through a 3 s RAM
    /// head must all come back from the hybrid slice exactly once, in order, payload intact. The
    /// evicted packets are precisely the ones the old Trim threw away, so a lost or duplicated
    /// packet here means a gap or a repeated access unit in an exported clip.
    /// </summary>
    private static string? SpoolRoundTripsEvictedPackets()
    {
        var dir = TestSpoolDirectory();
        try
        {
            using var spool = new DiskSpooler("roundtrip", maxHistorySeconds: 190, directory: dir);
            var ring = new RingBuffer(maxSeconds: 3, isVideo: true) { OnEvicted = spool.Evict };
            const int total = (int)(10 * Fps);

            for (var i = 0; i < total; i++)
            {
                var data = Rented(32);
                data[0] = (byte)(i % 251);
                ring.Push(data, 32, i / Fps, i % 30 == 0);
            }

            var merged = DiskSpooler.SliceHybrid(ring, spool, 0, 1000);
            ring.Clear();

            if (merged.Count != total)
                return $"merged {merged.Count} packets, expected {total} (gap or duplicate at the RAM/disk boundary)";

            for (var i = 0; i < merged.Count; i++)
            {
                var expected = i / Fps;
                if (Math.Abs(merged[i].CaptureClockSeconds - expected) > 1e-9)
                    return $"packet {i} sits at {merged[i].CaptureClockSeconds:F4}s, expected {expected:F4}s";
                if (merged[i].Span[0] != (byte)(i % 251))
                    return $"payload corrupted at packet {i}: {merged[i].Span[0]} instead of {i % 251}";
            }

            return null;
        }
        finally
        {
            TryDelete(dir);
        }
    }

    /// <summary>
    /// A hybrid slice taken WHILE packets are being evicted is the only case where the same packet can
    /// appear in both tiers: Slice reads the RAM head, the ring trims in between, and the flush that
    /// follows puts the trimmed packet on disk. The merge has to drop one of the two, and the symptom
    /// of getting that wrong is a duplicated access unit in the clip -- which decodes as a stutter
    /// rather than as an error, so nothing else would ever notice.
    ///
    /// The check is the distance between neighbours, exactly one frame: a duplicated packet, a lost one
    /// and a merge that emits the RAM copy before an older disk copy all fail it.
    /// </summary>
    private static string? SpoolHybridSliceUnderEviction()
    {
        var dir = TestSpoolDirectory();
        try
        {
            using var spool = new DiskSpooler("concurrent", maxHistorySeconds: 190, directory: dir);
            var ring = new RingBuffer(maxSeconds: 2, isVideo: true) { OnEvicted = spool.Evict };

            // Most of this window lives on disk while the head is still moving.
            const double from = 10.0;
            const double to = 90.0;
            const int whole = (int)((to - from) * 60) + 1;

            string? error = null;
            var rounds = 0;
            var partial = 0;
            var pushed = false;

            string? Verify(List<StoredPacket> merged)
            {
                for (var i = 1; i < merged.Count; i++)
                {
                    var previous = merged[i - 1].CaptureClockSeconds;
                    var current = merged[i].CaptureClockSeconds;
                    if (Math.Abs(current - previous - (1 / 60.0)) > 1e-9)
                        return $"round {rounds}: packet {i} at {current:F4} s does not follow " +
                               $"{previous:F4} s (duplicate, gap or out-of-order merge)";
                }

                return merged.Count > 0 && merged[0].CaptureClockSeconds != from
                    ? $"round {rounds}: the slice starts at {merged[0].CaptureClockSeconds:F4} s instead of {from:F0} s"
                    : null;
            }

            var slicer = new Thread(() =>
            {
                while (!Volatile.Read(ref pushed) && error is null)
                {
                    var merged = DiskSpooler.SliceHybrid(ring, spool, from, to);
                    if (merged.Count is > 0 and < whole)
                        partial++;
                    error = Verify(merged);
                    Interlocked.Increment(ref rounds);
                }
            });

            var pusher = new Thread(() =>
            {
                for (var i = 0; i < 6000; i++)
                {
                    ring.Push(Rented(64), 64, i / 60.0, isKeyframe: i % 60 == 0);
                    if (i % 8 == 0)
                        Thread.Yield();
                    if (i % 500 == 499)
                        AwaitNextSlice(ref rounds, slicer);
                }

                Volatile.Write(ref pushed, true);
            });

            slicer.Start();
            pusher.Start();
            pusher.Join();
            slicer.Join();
            if (error is not null)
                return error;
            if (partial == 0)
                return $"none of {rounds} slices was taken while the window filled up: test proves nothing";

            var complete = DiskSpooler.SliceHybrid(ring, spool, from, to);
            ring.Clear();
            return complete.Count != whole
                ? $"{complete.Count} packets between {from:F0} and {to:F0} s, expected {whole}"
                : Verify(complete);
        }
        finally
        {
            TryDelete(dir);
        }
    }

    private static string? SpoolHistoryFollowsSettings()
    {
        var config = new ClippyConfig { ShortClipSeconds = 30, LongClipSeconds = 180 };
        if (DiskSpooler.ReplayHistorySeconds(config) != 190)
            return $"the default history is {DiskSpooler.ReplayHistorySeconds(config)} s, expected 190";
        if (DiskSpooler.ReplayHistorySeconds(config, TimeSpan.FromMinutes(10)) != 610)
            return "a recording of ten minutes does not keep ten minutes";

        var dir = TestSpoolDirectory();
        try
        {
            using var spool = new DiskSpooler("depth", () => DiskSpooler.ReplayHistorySeconds(config), dir, segmentSeconds: 10);
            var ring = new RingBuffer(maxSeconds: 1, isVideo: false) { OnEvicted = spool.Evict };

            // The setting changes in the middle, as it does from the tray menu.
            for (var second = 0; second <= 600; second++)
            {
                if (second == 200)
                    config.LongClipSeconds = 300;
                ring.Push(Rented(16), 16, second, isKeyframe: true);
            }

            spool.Flush();
            var reach = 600 - spool.ReadRange(0, 1000)[0].CaptureClockSeconds;
            ring.Clear();
            return reach is >= 310 and <= 335 ? null : $"the disk reaches back {reach:F0} s, expected 310 plus at most a segment";
        }
        finally
        {
            TryDelete(dir);
        }
    }

    /// <summary>
    /// The disk is full for 20 s in the middle. Every clip before, during and after must run without a
    /// hole up to the newest packet, and the history must grow again once there is space.
    /// </summary>
    private static string? SpoolSurvivesDiskFailure()
    {
        var dir = TestSpoolDirectory();
        var logs = LogPaths.LogsDirectory;
        LogPaths.LogsDirectory = Path.Combine(dir, "logs");
        try
        {
            // The history limit is asked for in the middle of every write, which makes it the place to
            // fail from.
            var full = false;
            using var spool = new DiskSpooler(
                "failing", () => Volatile.Read(ref full) ? throw new IOException("disk full") : 190, dir, segmentSeconds: 10);
            var ring = new RingBuffer(maxSeconds: 3, isVideo: true) { OnEvicted = spool.Evict };

            for (var i = 0; i <= 120 * (int)Fps; i++)
            {
                var second = i / Fps;
                if (second is 40 or 60)
                {
                    spool.Flush();
                    Volatile.Write(ref full, second == 40);
                }

                var data = Rented(32);
                data[0] = (byte)(i % 251);
                ring.Push(data, 32, second, i % 30 == 0);
                if (second is not (39 or 50 or 61 or 120))
                    continue;

                var clip = DiskSpooler.SliceHybrid(ring, spool, 0, 1000);
                for (var k = 0; k < clip.Count; k++)
                {
                    var expected = i - (clip.Count - 1 - k);
                    if (Math.Abs(clip[k].CaptureClockSeconds - (expected / Fps)) > 1e-9 || clip[k].Span[0] != (byte)(expected % 251))
                        return $"the clip saved at {second} s is not whole: packet {k} of {clip.Count} is from {clip[k].CaptureClockSeconds:F3} s";
                }

                var length = clip[^1].CaptureClockSeconds - clip[0].CaptureClockSeconds;
                var (least, most) = second switch { 39 => (39, 39), 120 => (45, 60), _ => (2, 3) };
                if (length < least || length > most)
                    return $"the clip saved at {second} s is {length:F1} s long, expected {least} to {most}";
            }

            ring.Clear();
            var lines = File.ReadAllLines(Path.Combine(LogPaths.LogsDirectory, "update.log"));
            return lines.Length == 1 ? null : $"{lines.Length} lines in the log for one full disk";
        }
        finally
        {
            LogPaths.LogsDirectory = logs;
            TryDelete(dir);
        }
    }

    /// <summary>
    /// A still screen at its worst: a picture every 0.9 s and a keyframe only every 4.5 s, so the head
    /// often holds less than the clip is long. The disk is stuck in its first write for the first half,
    /// where a slice that asked for it would never return. Whatever the head lacks has to come from the
    /// disk, so a slice always holds every picture of its window.
    /// </summary>
    private static string? ShortClipNeedsNoDisk()
    {
        var dir = TestSpoolDirectory();
        using var stuck = new ManualResetEventSlim();
        try
        {
            using var spool = new DiskSpooler("stuck", () => { stuck.Wait(); return 190; }, dir);
            var ring = new RingBuffer(maxSeconds: 32, isVideo: true) { OnEvicted = spool.Evict };
            string? error = null;
            var covered = 0;
            var shorter = 0;
            var export = new Thread(() =>
            {
                for (var i = 0; i < 600 && error is null; i++)
                {
                    if (i == 300)
                        stuck.Set();
                    ring.Push(Rented(16), 16, i * 0.9, isKeyframe: i % 5 == 0);
                    if (i == 100 && ring.AvailableSeconds(spool, null) != 90)
                        error = "history omitted queued packets while the writer was stalled";
                    var from = (i * 0.9) - 30;
                    if (from < 0 || (i < 300 && ring.OldestSeconds > from))
                        continue;

                    // 30 s hold 34 pictures, 0.9 s apart.
                    var expected = Enumerable.Range(i - 33, 34).Select(n => n * 0.9).ToList();
                    if (i < 300)
                        covered++;
                    else if (ring.OldestSeconds > expected[0])
                        shorter++;
                    var slice = DiskSpooler.SliceHybrid(ring, spool, from, i * 0.9);
                    if (!slice.Select(p => p.CaptureClockSeconds).SequenceEqual(expected))
                        error = $"at {i * 0.9:F1} s the slice has {slice.Count} pictures from " +
                                $"{slice.FirstOrDefault()?.CaptureClockSeconds:F1} s, expected 34 from {expected[0]:F1} s";
                }
            })
            { IsBackground = true };
            export.Start();
            var finished = export.Join(TimeSpan.FromSeconds(20));
            stuck.Set();
            ring.Clear();
            if (!finished)
                return "the clip waited for the disk";
            return error ?? (covered > 0 && shorter > 0 ? null
                : $"the head covered {covered} clips and was too short for {shorter}: test proves nothing");
        }
        finally
        {
            stuck.Set();
            TryDelete(dir);
        }
    }

    /// <summary>
    /// The disk tail is a recording of the screen, so it must not outlive the recorder, however that
    /// ends. The system deletes the files with their handles; closing them here is what it also does to
    /// a process that is killed.
    /// </summary>
    private static string? SpoolLeavesNothingBehind()
    {
        var dir = TestSpoolDirectory();
        try
        {
            using (var spool = new DiskSpooler("leftovers", maxHistorySeconds: 190, directory: dir, segmentSeconds: 1))
            {
                for (var i = 0; i < 5; i++)
                    spool.Evict(new StoredPacket(Rented(16), 16, i, isKeyframe: true));
                spool.Flush();
                if (spool.ReadRange(0, 1000).Count != 5)
                    return "the segments cannot be read back";

                var files = Directory.GetFiles(dir);
                if (files.Length != (OperatingSystem.IsWindows() ? 5 : 0))
                    return $"{files.Length} files are visible while recording";
                foreach (var file in files)
                {
                    try
                    {
                        File.Open(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete).Dispose();
                        return "another program can open a segment";
                    }
                    catch (IOException)
                    {
                    }
                }
            }

            var left = Directory.GetFiles(dir).Length;
            return left == 0 ? null : $"{left} files are left behind";
        }
        finally
        {
            TryDelete(dir);
        }
    }

    /// <summary>
    /// With 1 s segments and a 3 s history, 20 s of pushes must leave only the last few seconds on
    /// disk: too wide a window means the spool grows without bound, too narrow a window means an
    /// F9 export would silently lose its oldest seconds.
    /// </summary>
    private static string? SpoolPrunesOldSegments()
    {
        var dir = TestSpoolDirectory();
        try
        {
            using var spool = new DiskSpooler("prune", maxHistorySeconds: 3, directory: dir, segmentSeconds: 1);
            var ring = new RingBuffer(maxSeconds: 1, isVideo: false) { OnEvicted = spool.Evict };
            const int total = (int)(20 * Fps);

            for (var i = 0; i < total; i++)
                ring.Push(Rented(16), 16, i / Fps, isKeyframe: true);

            spool.Flush();
            var tail = spool.ReadRange(0, 1000);
            ring.Clear();

            if (tail.Count == 0)
                return "spool is empty after 20 s of pushes";

            var newest = tail[^1].CaptureClockSeconds;
            var oldestKept = tail[0].CaptureClockSeconds;

            // 3 s of history plus at most one segment of granularity: reaching back 6 s or more
            // means the old segments were never deleted.
            if (oldestKept <= newest - 6)
                return $"old segments not deleted: the disk tail still reaches back to {oldestKept:F1}s (newest {newest:F1}s)";

            // The tail must still hold the last few seconds, not almost nothing.
            if (oldestKept >= newest - 2)
                return $"only {newest - oldestKept:F1}s left on disk; the tail was pruned too aggressively";

            return null;
        }
        finally
        {
            TryDelete(dir);
        }
    }
}
