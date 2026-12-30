#if LINUX
namespace Clippy;

internal sealed partial class LinuxVideoPipeline
{
    private sealed class DelayedOutput(byte marker, CountdownEvent waiting, ManualResetEventSlim release)
        : MemoryStream(new byte[] { 0, 0, 1, 0x65, marker, 0, 0, 1, 0x41, 5 })
    {
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (Position == 0)
            {
                waiting.Signal();
                if (!release.Wait(TimeSpan.FromSeconds(10))) return 0;
            }
            return base.Read(buffer, offset, count);
        }
    }

    internal static string? CheckLateDrain()
    {
        using var waiting = new CountdownEvent(2);
        using var release = new ManualResetEventSlim();
        using var first = new DelayedOutput(10, waiting, release);
        using var second = new DelayedOutput(20, waiting, release);
        var ring = new RingBuffer(30, true);
        using var pipeline = new LinuxVideoPipeline(System.Diagnostics.Stopwatch.StartNew())
            { history = new LinuxVideoHistory(ring, null) };
        pipeline.StartDrain(first, "nvh264enc");
        var retired = pipeline.drainThread!;
        pipeline.StartDrain(second, "libx264");
        pipeline.supervisor.NextSource(); // Test EOF must not request a real capture restart.
        var both = waiting.Wait(TimeSpan.FromSeconds(5));
        release.Set();
        if (!retired.Join(5000) || !pipeline.drainThread!.Join(5000) || !both)
            return "the two readers did not finish";
        var packets = ring.Slice(0, double.PositiveInfinity);
        return packets.Count == 1 && packets[0].Span[1] == 20 ? null : "wrong source after fallback";
    }

    // The test picture is already below the 720p bound. Only the cadence changes
    // when applying Performance, so a size-only history check would miss it.
    internal void TestVideoSettings(LinuxVideoHistory replay, ClippyConfig config)
    {
        history = replay;
        ConfigureVideo(config);
        SetSize(ClipBuilderSelfTest.Hevc.Width, ClipBuilderSelfTest.Hevc.Height);
        BeginStream("libx265");
        history.Enter(format);
        (Sps, Pps, Vps) = (ClipBuilderSelfTest.Hevc.Sps, ClipBuilderSelfTest.Hevc.Pps, ClipBuilderSelfTest.Hevc.Vps);
    }

    // Supply a format without opening a capture device or starting a supervisor.
    internal static LinuxVideoPipeline TestStream(System.Diagnostics.Stopwatch clock, StreamFormat format) =>
        new(clock)
        {
            IsHevc = format.Hevc, Vps = format.Vps, Sps = format.Sps, Pps = format.Pps,
            sourceWidth = format.Width, sourceHeight = format.Height,
            outputWidth = format.Width, outputHeight = format.Height,
        };
}

internal sealed partial class LinuxRecorder
{
    private static LinuxRecorder TestRecorder(string directory, string storage, bool separate = false)
    {
        var config = new ClippyConfig
        {
            BufferStorageMode = storage, PlaySoundNotification = false,
            AudioMode = separate ? "separate" : "mixed", RecordMicrophone = separate,
        };
        var recorder = new LinuxRecorder(new PlatformRecordingOptions(null, Path.Combine(directory, "clip.mp4"),
            config.VideoEncoder, true, false, null, null, config, false, false));
        recorder.CreateReplay();
        return recorder;
    }

    internal static string? CheckAudioLayout()
    {
        foreach (var storage in new[] { "ram_only", "hybrid" })
        {
            var folder = Directory.CreateTempSubdirectory("clippy-audio-layout-");
            try
            {
                using var recorder = TestRecorder(folder.FullName, storage, separate: true);
                recorder.config.AudioMode = "mixed"; // Pending Restart must not change this session.
                recorder.SeedHevcReplay();
                var history = recorder.videoHistory!;
                var ring = recorder.audioRing!;
                var voice = ring.Microphone!;
                for (byte i = 0; i <= 40; i++)
                    voice.Push([0xff, 0xf1, 0x4c, 0x80, 0x01, 0x1f, 0xfc, (byte)(100 + i)], i - 40, true);

                var control = recorder.RunExport(180, 0);
                if (!control.StartsWith("OK ")) return $"{storage}: separate export failed: {control}";
                var bytes = File.ReadAllBytes(control[3..]);
                if (bytes.AsSpan().IndexOf("System Audio"u8) < 0 || bytes.AsSpan().IndexOf("Microphone"u8) < 0)
                    return $"{storage}: missing track names";
                var old = history.Generation;
                using var accepted = history.SliceReplay(old, ring, recorder.audioSpool, -180, 0);
                if (accepted?.Microphone?.Count != 41 || accepted.Audio.Count != 41)
                    return $"{storage}: incomplete accepted history";
                recorder.ResetAudioLayout();
                if (old == history.Generation || history.Ring.Count != 0 || ring.Count != 0 || voice.Count != 0)
                    return $"{storage}: a layout change retained old history";
                history.Ring.Push([0x26, 1, 56], 1, true);
                using var current = history.SliceReplay(history.Generation, ring, recorder.audioSpool, -180, 1);
                if (current?.Video.Count != 1 || current.Microphone?.Count != 0 || current.Audio.Count != 0)
                    return $"{storage}: a retired spool leaked into the next generation";
                var saved = ClipBuilder.Build(ClipBuilderSelfTest.Hevc, accepted.Video, accepted.Audio, accepted.Microphone);
                if (saved == null || !saved.Writer.Build().AsSpan().SequenceEqual(bytes))
                    return $"{storage}: the accepted track layout changed";
                if (recorder.ChangeRecording(true, 0) != 1 || recorder.ChangeRecording(false, 1) != 2 ||
                    recorder.audioRing?.Microphone is null)
                    return $"{storage}: Resume applied a pending audio mode";
            }
            finally { folder.Delete(recursive: true); }
        }
        return null;
    }

    internal static string? CheckAudioStart()
    {
        using var recorder = TestRecorder(Path.GetTempPath(), "ram_only");
        const double frame = 1024.0 / 48000;
        // The long request reaches back before Pause. Only this generation's first
        // picture and first AAC arrival count, even for a 122 us last padding packet.
        foreach (var (start, delay, padding) in new[] { (1, 0.8, 38), (31, 0.8, 38), (61, 1.984122, 94), (91, 0.0, 0) })
        {
            if (start != 1)
            {
                var previous = recorder.Generation;
                if (recorder.ChangeRecording(true, previous) != previous + 1 ||
                    recorder.ChangeRecording(false, previous + 1) != previous + 2)
                    return "could not resume";
            }

            var video = recorder.videoRing!;
            var audio = recorder.audioRing!;
            video.Push([0x65, (byte)start], start, true);
            video.Push([0x41, 2], start + 2, false);
            var clock = new LinuxAudioClock();
            // Two ADTS frames delivered in one read. Mark each generation in the payload.
            for (byte i = 0; i < 2; i++)
                audio.Push([0xff, 0xf1, 0x4c, 0x80, 0x01, 0x3f, 0xfc, (byte)start, i], clock.Next(start + delay), true);

            using var saved = ClipBuilder.SliceReplay(video, audio, null, null, start - 180, start + 3);
            var clip = ClipBuilder.Build(ClipBuilderSelfTest.H264, saved.Video, saved.Audio);
            if (clip?.SilentFrames != padding || saved.Video.Count != 2 || saved.Audio.Count != 2)
                return $"at {start}s: wrong padding or packets carried across pause";
            var tracks = ClipBuilderSelfTest.Tracks(clip.Writer.Build());
            if (tracks.Count != 2 || tracks[0][0].Milliseconds != 0 || tracks[1].Count != padding + 2)
                return $"at {start}s: missing samples or wrong video origin";
            var sound = tracks[1];
            for (var i = 0; i < sound.Count; i++)
            {
                var expected = i < padding ? i * frame : delay + (i - padding) * frame;
                ReadOnlySpan<byte> payload = i < padding ? [0x21, 0x10, 4, 0x60, 0x8c, 0x1c] : [(byte)start, (byte)(i - padding)];
                if (Math.Abs(sound[i].Milliseconds - expected * 1000) > 0.00051 ||
                    !sound[i].Bytes.AsSpan().SequenceEqual(payload))
                    return $"at {start}s: wrong payload or PTS for AAC sample {i}";
            }
        }
        return null;
    }

    private void SeedHevcReplay(bool withSettings = false)
    {
        // Freeze the export end at zero. Both tracks cross the 32 s Hybrid RAM head.
        stopwatch.Reset();
        video = LinuxVideoPipeline.TestStream(stopwatch, ClipBuilderSelfTest.Hevc);
        if (withSettings)
            video.TestVideoSettings(videoHistory!, config);
        else
            videoHistory!.Enter("HEVC");
        for (byte i = 0; i <= 40; i++)
        {
            var marker = (byte)(Generation * 50 + i);
            videoRing!.Push([0x26, 1, marker], i - 40, true);
            audioRing!.Push([0xff, 0xf1, 0x4c, 0x80, 0x01, 0x1f, 0xfc, marker], i - 40, true);
        }
    }

    private sealed class ExportNotice : INotificationPresenter
    {
        public NotificationPayload? Refusal { get; private set; }
        public void ShowOrUpdate(NotificationPayload payload)
        {
            if (payload.Title == "Clip Not Saved") Refusal = payload;
        }
        public void Dispose() => NotificationCenter.SetPresenter(null);
    }

    internal static string? CheckPendingExport()
    {
        var folder = Directory.CreateTempSubdirectory("clippy-pending-");
        try
        {
            foreach (var stage in new[] { "video", "audio", "format" })
            {
                using var recorder = TestRecorder(folder.FullName, "hybrid");
                recorder.SeedHevcReplay();
                using var notice = new ExportNotice();
                NotificationCenter.SetPresenter(notice);
                var reader = stage == "audio" ? recorder.audioSpool! : recorder.videoSpool!;
                using var reading = new ManualResetEventSlim();
                using var resumeRead = new ManualResetEventSlim();
                reader.BeforeReadForTest = () =>
                {
                    reading.Set();
                    resumeRead.Wait(TimeSpan.FromSeconds(15));
                };
                var pending = Task.Run(() => recorder.RunExport(180, 0));
                try
                {
                    if (!reading.Wait(TimeSpan.FromSeconds(5)))
                        return $"{stage}: export never reached the disk tail";
                    if (!recorder.RunExport(180, 0).StartsWith("ERR busy"))
                        return $"{stage}: another save entered the export slot";
                    if (stage == "format")
                    {
                        recorder.videoHistory!.Enter("H.264");
                        recorder.videoHistory.Enter("HEVC");
                    }
                    else if (recorder.ChangeRecording(true, 0) != 1)
                        return $"{stage}: pause failed";

                    // The retired spool must wake the exporter before the disk worker returns.
                    var reason = stage == "format" ? "The screen capture is restarting" : "Recording changed, try again";
                    if (!pending.Wait(TimeSpan.FromSeconds(3)) || !pending.Result.StartsWith("ERR") ||
                        notice.Refusal is not { ForceVisual: true } refusal || refusal.Subtitle != reason ||
                        folder.EnumerateFiles().Any() || UpdateService.ExportSlot.CurrentCount != 1)
                        return $"{stage}: expected a prompt refusal ({reason}) with no file and a free slot";
                }
                finally
                {
                    resumeRead.Set();
                    reader.Stop(TimeSpan.FromSeconds(5));
                    pending.GetAwaiter().GetResult();
                }
            }
            return null;
        }
        finally { folder.Delete(recursive: true); }
    }

    internal static string? CheckExportFailure()
    {
        var folder = Directory.CreateTempSubdirectory("clippy-write-");
        try
        {
            using var recorder = TestRecorder(folder.FullName, "hybrid");
            recorder.SeedHevcReplay();
            using var notice = new ExportNotice();
            NotificationCenter.SetPresenter(notice);
            // A regular file where the destination directory should be. The IPC error alone
            // also occurs on a recording change, so check the reason sent to the presenter.
            var blocked = Path.Combine(folder.FullName, "blocked");
            File.WriteAllText(blocked, "keep");
            recorder.outputDirectory = blocked;
            if (!recorder.RunExport(180, 0).StartsWith("ERR") ||
                notice.Refusal is not { ForceVisual: true } refusal || !refusal.Subtitle.Contains(blocked) ||
                File.ReadAllText(blocked) != "keep" || folder.EnumerateFiles().Count() != 1)
                return "the destination error was lost or a file was changed";

            recorder.outputDirectory = folder.FullName;
            var retry = recorder.RunExport(180, 0);
            return retry.StartsWith("OK ") && File.Exists(retry[3..]) && folder.EnumerateFiles().Count() == 2
                ? null : $"could not save the same replay after the failure: {retry}";
        }
        finally { folder.Delete(recursive: true); }
    }

    internal static string? CheckAcceptedExport()
    {
        foreach (var storage in new[] { "hybrid", "ram_only" })
        foreach (var presetChange in new[] { false, true })
        {
            var folder = Directory.CreateTempSubdirectory("clippy-accepted-");
            try
            {
                using var recorder = TestRecorder(folder.FullName, storage);
                recorder.SeedHevcReplay(presetChange);
                var control = recorder.RunExport(180, 0);
                if (!control.StartsWith("OK ")) return $"{storage}: control failed: {control}";
                var expected = File.ReadAllBytes(control[3..]);
                if (Mp4BoxWalker.Check(expected) is { } broken) return broken;
                var tracks = ClipBuilderSelfTest.Tracks(expected);
                if (tracks.Count != 2 || tracks.Any(t => t.Count != 41))
                    return $"{storage}: control lost history";

                var history = recorder.videoHistory!;
                var accepted = history.Generation;
                using var saved = history.SliceReplay(accepted, recorder.audioRing!, recorder.audioSpool, -180, 0);
                if (saved is null) return $"{storage}: failed to retain a snapshot";
                if (presetChange)
                {
                    VideoQuality.Choose(recorder.config, 0)!.Invoke(recorder.config);
                    recorder.video!.TestVideoSettings(history, recorder.config);
                    if (history.Generation == accepted || history.Ring.Count != 0)
                        return $"{storage}: old pictures survived an FPS change";
                    history.Ring.Push([0x26, 1, 200], 1, true);
                    using var fresh = history.SliceReplay(history.Generation, recorder.audioRing!, recorder.audioSpool, -180, 1);
                    if (fresh?.Video.Count != 1 || fresh.Video[0].Span[2] != 200)
                        return $"{storage}: the new replay mixed packets across a preset change";
                }
                else
                {
                    if (recorder.ChangeRecording(true, 0) != 1 || recorder.ChangeRecording(false, 1) != 2)
                        return $"{storage}: failed to retain a snapshot across Pause and Resume";
                    recorder.SeedHevcReplay();
                    if (recorder.RunExport(180, 0) != "ERR Recording changed, try again")
                        return $"{storage}: stale request reached the new recording";
                }
                if ((saved.EvictedBytes > 0) != (storage == "ram_only"))
                    return $"{storage}: wrong ownership of retired packets";
                var clip = ClipBuilder.Build(ClipBuilderSelfTest.Hevc, saved.Video, saved.Audio);
                if (clip is null) return $"{storage}: lost the retained keyframe";
                var path = Path.Combine(folder.FullName, "retired.mp4");
                clip.Writer.BuildToFile(path);
                saved.Dispose();
                if (!File.ReadAllBytes(path).AsSpan().SequenceEqual(expected) || folder.EnumerateFiles().Count() != 2 ||
                    saved.Video.Count != 0 || saved.Audio.Count != 0 || UpdateService.ExportSlot.CurrentCount != 1)
                    return $"{storage}: retirement changed the saved file or left an export unfinished";
            }
            finally { folder.Delete(recursive: true); }
        }
        return null;
    }
}
#endif
