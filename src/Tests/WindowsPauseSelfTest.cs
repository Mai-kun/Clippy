#if WINDOWS
using System.Diagnostics;

namespace Clippy;

internal sealed partial class ScreenCapture
{
    // Exercise the real transition and status code without opening a monitor, endpoint or tray.
    internal static class WindowsPauseSelfTest
    {
        private sealed class TestEncoder(ManualResetEventSlim? closed = null) : IVideoEncoder, IAudioEncoder
        {
            public bool ThrowOnClose;
            public StreamFormat? Format { get; } = new([1], [2], null, 16, 16);
            public bool Failed { get; private set; }
            public void StartDrain(RingBuffer target) { }
            public void Write(ReadOnlySpan<byte> samples, long qpcPosition) { }
            public void Dispose()
            {
                Failed = true;
                closed?.Set();
                if (ThrowOnClose) throw new InvalidOperationException("Injected encoder close failure");
            }
        }

        public static void FrameRates()
        {
            foreach (var fps in new[] { 30, 60 })
            {
                var config = new ClippyConfig { VideoFrameRate = fps };
                using var capture = new ScreenCapture(Path.GetTempPath(), config);
                config.VideoFrameRate = fps == 30 ? 60 : 30;
                for (var generation = 0; generation < 2; generation++)
                {
                    var admitted = 0;
                    for (var i = 0; i < 1440; i++)
                        if (capture.limiter.Admit(i / 144.0)) admitted++;
                    if (Math.Abs(admitted - 10 * fps) > 1 || capture.activeFrameRate != fps ||
                        capture.RepeatCheckInterval.TotalMilliseconds != 1000 / fps ||
                        capture.repeater.Next(2 + 3.0 / fps, 2, 0) != null ||
                        capture.repeater.Next(2 + 4.1 / fps, 2, 0) != 2 + 2.0 / fps)
                        throw new InvalidOperationException($"Unexpected pacing for {fps} fps.");
                    Change(capture, true);
                    Change(capture, false);
                }
            }
        }

        public static void Run()
        {
            foreach (var storage in new[] { "ram_only", "hybrid" })
            {
                SeparateTracks(storage);
                var config = new ClippyConfig { BufferStorageMode = storage, PlaySoundNotification = false };
                using var capture = new ScreenCapture(Path.GetTempPath(), config) { videoPath = "synthetic" };
                capture.stopwatch.Reset(); // Synthetic timestamps must not go stale on a busy runner.
                capture.CreateReplay(null);
                try
                {
                    Check(capture, storage);
                }
                finally
                {
                    capture.ClearReplay();
                }
            }
        }

        private static void SeparateTracks(string storage)
        {
            var config = new ClippyConfig { BufferStorageMode = storage, AudioMode = "separate", RecordMicrophone = true };
            using var capture = new ScreenCapture(Path.GetTempPath(), config) { videoPath = "synthetic" };
            capture.CreateReplay(null);
            var system = new TestEncoder();
            var mic = new TestEncoder();
            capture.audioEncoder = system;
            capture.microphoneEncoder = mic;
            var video = capture.videoRing!;
            var audio = capture.audioRing!;
            video.Push([1], 0, true);
            audio.Push([2], 0, true);
            audio.Microphone!.Push([3], 0, true);
            using var saved = ClipBuilder.SliceReplay(video, audio, capture.videoSpool, capture.audioSpool, 0, 1);
            config.AudioMode = "mixed"; // Pending until Restart.
            config.RecordMicrophone = false;
            capture.ApplyAudioSettings();
            capture.ApplyRecordingIntent();
            if (!mic.Failed || !system.Failed || !capture.separateAudio || capture.microphoneTrack ||
                capture.audioRing?.Microphone != null || ReferenceEquals(capture.videoRing, video) ||
                saved.Microphone is not { Count: 1 } || saved.Microphone[0].Span[0] != 3 ||
                saved.Audio[0].Span[0] != 2 || saved.Video[0].Span[0] != 1)
                throw new InvalidOperationException("Microphone retirement lost an accepted snapshot or kept an encoder.");
            Change(capture, true);
        }

        private static void Check(ScreenCapture capture, string storage)
        {
            var video = capture.videoRing!;
            var audio = capture.audioRing!;
            using var audioStopped = new ManualResetEventSlim();
            var pictures = new TestEncoder();
            var sound = new TestEncoder(audioStopped);
            capture.encoder = pictures;
            capture.audioEncoder = sound;
            capture.captureLost = false;
            capture.problem = null;
            if (capture.ObserveRecording().State != RecordingState.Buffering)
                throw new InvalidOperationException("An empty replay showed recording.");
            video.Push([1], 0, true);
            audio.Push([2], 0, true);
            video.Push([3], 1, false);
            if (capture.ObserveRecording() != new RecordingStatus(RecordingState.Recording, 1))
                throw new InvalidOperationException("The tray did not count the encoded interval.");
            capture.captureLost = true;
            if (capture.ObserveRecording().State != RecordingState.Recovering)
                throw new InvalidOperationException("Retained pictures hid a lost capture.");

            var before = capture.generation;
            using var snapshot = ClipBuilder.SliceReplay(video, audio, capture.videoSpool, capture.audioSpool, 0, 1);
            var borrowed = storage == "ram_only" ? video.RetainedBytes + audio.RetainedBytes : 0;
            if (!UpdateService.ExportSlot.Wait(TimeSpan.FromSeconds(5)))
                throw new InvalidOperationException("The export slot was unavailable.");
            try
            {
                Task pause;
                lock (capture.sync) // Model a frame blocked in a synchronous ffmpeg pipe write.
                {
                    pause = Task.Run(() => Change(capture, true));
                    if (!audioStopped.Wait(TimeSpan.FromSeconds(5)))
                        throw new InvalidOperationException("A stalled frame kept the audio encoder alive.");
                    if (capture.ObserveRecording().State != RecordingState.Pausing ||
                        capture.ExportRefusal(before) is null || pictures.Failed)
                        throw new InvalidOperationException("Pause was advertised as complete before video stopped.");
                }
                if (!pause.Wait(TimeSpan.FromSeconds(5)))
                    throw new InvalidOperationException("Pause waited for a clip to finish writing.");
            }
            finally
            {
                UpdateService.ExportSlot.Release();
            }
            if (!pictures.Failed || !sound.Failed || video.Count != 0 || audio.Count != 0 ||
                snapshot.EvictedBytes != borrowed)
                throw new InvalidOperationException("Pause failed to release producers or protect borrowed packets.");

            // A storage selection is pending until Restart, even across a pause.
            capture.config.BufferStorageMode = storage == "hybrid" ? "ram_only" : "hybrid";
            capture.config.VideoBitrateMbps = 12;
            capture.config.VideoCodec = "h264";
            Resume(capture, storage, before);
            // A late drain must only reach the retired rings.
            video.Push([4], 2, true);
            audio.Push([5], 2, true);
            CheckFreshHistory(capture, 10);
            video.Clear();
            audio.Clear();

            var resumed = capture.generation;
            capture.captureLost = true;
            capture.encoder!.Dispose();
            capture.encoder = null;
            capture.problem = "No encoder available";
            foreach (var now in new[] { 11, 12, 14 })
            {
                capture.recovery.Begin(now);
                capture.recovery.NoEncoder(now);
            }
            if (capture.ObserveRecording() != new RecordingStatus(RecordingState.Unavailable))
                throw new InvalidOperationException("Old pictures hid repeated encoder failures.");
            capture.failureShown = true;
            Change(capture, true);
            Resume(capture, storage, resumed);
            CheckFreshHistory(capture, 20);
            CheckRecovery(capture, storage);
            if (capture.ExportRefusal(before) is null || snapshot.Video[0].Data[0] != 1 ||
                snapshot.Video[1].Data[0] != 3 || snapshot.Audio[0].Data[0] != 2)
                throw new InvalidOperationException("Recovery revived an old request or damaged an in-progress export.");
        }

        private static void CheckRecovery(ScreenCapture capture, string storage)
        {
            // These are process observations, including runtime workers and asynchronous
            // Hybrid shutdown. Only deterministic producer and packet counts are assertions.
            using var process = Process.GetCurrentProcess();
            void Sample(int cycle)
            {
                process.Refresh();
                var producers = (capture.encoder is { Failed: false } ? 1 : 0) +
                                (capture.audioEncoder is { Failed: false } ? 1 : 0);
                var packets = (capture.videoRing?.Count ?? 0, capture.audioRing?.Count ?? 0);
                Console.WriteLine($"       synthetic {storage} cycle={cycle} private={process.PrivateMemorySize64} " +
                    $"workingSet={process.WorkingSet64} handles={process.HandleCount} threads={process.Threads.Count} " +
                    $"producers={producers} video={packets.Item1} audio={packets.Item2}");
                if (capture.Paused ? producers != 0 || packets != (0, 0) : producers != 2 || packets != (2, 1))
                    throw new InvalidOperationException("Unexpected producer or replay packet count after recovery.");
            }

            // Hold queued workers back and run their exact reconciliation step synchronously.
            lock (capture.lifecycle)
            {
                using var accepted = ClipBuilder.SliceReplay(capture.videoRing!, capture.audioRing!,
                    capture.videoSpool, capture.audioSpool, 20, 20.5);
                Sample(0);
                for (var i = 0; i < 4; i++)
                {
                    var current = capture.generation;
                    var video = capture.encoder!;
                    var audio = capture.audioEncoder!;
                    if (i == 0)
                    {
                        capture.SetSuspended(true);
                        capture.ApplyRecordingIntent();
                        if (!capture.Paused || !video.Failed || !audio.Failed || capture.videoRing is not null)
                            throw new InvalidOperationException("Suspend left capture producers or replay active.");
                        capture.SetSuspended(false);
                        capture.SetSuspended(false);
                    }
                    else if (i == 1)
                    {
                        capture.SetSuspended(true);
                        capture.SetSuspended(false); // Both notifications arrived before teardown.
                    }
                    else
                    {
                        var first = new WindowsDisplay(1, "A", "Same", 1920, 1080, 0, true);
                        var second = first with { Id = "B", Handle = 2 };
                        capture.config.WindowsMonitor = i == 2 ? "A" : "";
                        ((TestEncoder)video).ThrowOnClose = i == 3;
                        var revision = ++capture.topologyVersion;
                        if (!capture.ValidateTopology(first, [first], revision) || capture.TopologyPending ||
                            capture.ValidateTopology(first, [second], ++capture.topologyVersion))
                            throw new InvalidOperationException("A missing or changed monitor was retained.");
                    }

                    if (capture.IsActive(current) || capture.ExportRefusal(current) is null)
                        throw new InvalidOperationException("A queued restart accepted a stale request.");
                    capture.ApplyRecordingIntent();
                    capture.ApplyRecordingIntent();
                    if (capture.generation != current + 2 || !video.Failed || !audio.Failed ||
                        capture.videoRing?.Count != 0 || capture.audioRing?.Count != 0 ||
                        accepted.Video[1].Data[0] != 8 || accepted.Audio[0].Data[0] != 7)
                        throw new InvalidOperationException("Recovery reused history, restarted twice or lost an export.");
                    CheckFreshHistory(capture, 30 + i);
                    Sample(i + 1);
                }

                capture.SetSuspended(true);
                capture.SetSuspended(false);
                capture.SetPaused(true);
                capture.ApplyRecordingIntent();
                var paused = capture.generation;
                capture.SetSuspended(true);
                capture.ApplyRecordingIntent();
                capture.SetSuspended(false);
                capture.ApplyRecordingIntent();
                if (!capture.Paused || capture.generation != paused || capture.videoRing is not null)
                    throw new InvalidOperationException("Automatic recovery overrode intentional Pause.");

                capture.SetPaused(false);
                capture.stopped.Set();
                capture.ApplyRecordingIntent();
                capture.StopEncoders();
                capture.ApplyRecordingIntent();
                if (!capture.Paused || capture.generation != paused || capture.audioRing is not null)
                    throw new InvalidOperationException("A queued resume reopened a closed recorder.");
                Sample(5);
            }
        }

        private static void Change(ScreenCapture capture, bool paused)
        {
            capture.userPaused = paused;
            capture.ApplyRecordingIntent();
        }

        private static void Resume(ScreenCapture capture, string storage, int before)
        {
            var paused = capture.generation;
            var attempts = capture.recovery.Attempts;
            capture.ApplyRecordingIntent(); // Duplicate pause from the old menu.
            if (!capture.Paused || capture.ObserveRecording() != new RecordingStatus(RecordingState.Paused) ||
                capture.ExportRefusal(paused) is null || capture.ExportRefusal(before) is null)
                throw new InvalidOperationException("A stale action or export was allowed during pause.");
            capture.CheckCaptureHealth();
            if (!capture.Paused || capture.recovery.Attempts != attempts)
                throw new InvalidOperationException("The health check retried capture during pause.");
            capture.StartAudio();
            if (capture.generation != paused || capture.encoder is not null || capture.audioEncoder is not null)
                throw new InvalidOperationException("A retry restarted a paused recorder.");

            Change(capture, false);
            if (capture.ObserveRecording() != new RecordingStatus(RecordingState.Buffering) ||
                capture.videoRing?.Count != 0 || capture.audioRing?.Count != 0 ||
                (capture.videoSpool is not null) != (storage == "hybrid") ||
                (capture.audioSpool is not null) != (storage == "hybrid") ||
                capture.activeBitrate != 6 || !capture.activeHevc ||
                capture.recovery.Attempts != 0 || !capture.recovery.Due(0) || capture.failureShown ||
                capture.ExportRefusal(before) is null || capture.ExportRefusal(paused) is null ||
                capture.ExportRefusal(capture.generation) is not null)
                throw new InvalidOperationException("Resume inherited history, retries, requests or pending settings.");
        }

        private static void CheckFreshHistory(ScreenCapture capture, double start)
        {
            var video = capture.videoRing!;
            var audio = capture.audioRing!;
            capture.encoder = new TestEncoder();
            capture.audioEncoder = new TestEncoder();
            capture.captureLost = false;
            capture.problem = null;
            video.Push([6], start, true);
            audio.Push([7], start, true);
            if (capture.ObserveRecording() != new RecordingStatus(RecordingState.Buffering))
                throw new InvalidOperationException("One fresh picture counted time spent paused.");
            video.Push([8], start + 0.5, false);
            var status = capture.ObserveRecording();
            using var clip = ClipBuilder.SliceReplay(video, audio, capture.videoSpool, capture.audioSpool, 0, start + 0.5);
            if (status != new RecordingStatus(RecordingState.Recording, 0.5) || !status.CanSave ||
                clip.Video.Count != 2 || clip.Audio.Count != 1 ||
                clip.Video[0].CaptureClockSeconds != start || clip.Audio[0].CaptureClockSeconds != start)
                throw new InvalidOperationException("A long request did not return just the fresh half-second.");
        }
    }
}
#endif
