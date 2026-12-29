#if WINDOWS
namespace Clippy;

internal sealed partial class ScreenCapture
{
    // Exercise the real transition and status code without opening a monitor, endpoint or tray.
    internal static class WindowsPauseSelfTest
    {
        private sealed class TestEncoder(ManualResetEventSlim? closed = null) : IVideoEncoder, IAudioEncoder
        {
            public StreamFormat? Format { get; } = new([1], [2], null, 16, 16);
            public bool Failed { get; private set; }
            public void StartDrain(RingBuffer target) { }
            public void Write(ReadOnlySpan<byte> samples, long qpcPosition) { }
            public void Dispose()
            {
                Failed = true;
                closed?.Set();
            }
        }

        public static void Run()
        {
            foreach (var storage in new[] { "ram_only", "hybrid" })
            {
                var config = new ClippyConfig { BufferStorageMode = storage, PlaySoundNotification = false };
                using var capture = new ScreenCapture(Path.GetTempPath(), config);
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
                    pause = Task.Run(() => capture.ChangeRecording(before));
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
            capture.ChangeRecording(resumed);
            Resume(capture, storage, resumed);
            CheckFreshHistory(capture, 20);
            if (capture.ExportRefusal(before) is null || snapshot.Video[0].Data[0] != 1 ||
                snapshot.Video[1].Data[0] != 3 || snapshot.Audio[0].Data[0] != 2)
                throw new InvalidOperationException("A second resume revived an old request or damaged an in-progress export.");
            capture.ChangeRecording(capture.generation);
            capture.StopEncoders();
            capture.ChangeRecording(capture.generation);
            if (!capture.Paused)
                throw new InvalidOperationException("A queued resume reopened a closed recorder.");
        }

        private static void Resume(ScreenCapture capture, string storage, int before)
        {
            var paused = capture.generation;
            var attempts = capture.recovery.Attempts;
            capture.ChangeRecording(before); // Duplicate click from the old menu.
            if (!capture.Paused || capture.ObserveRecording() != new RecordingStatus(RecordingState.Paused) ||
                capture.ExportRefusal(paused) is null || capture.ExportRefusal(before) is null)
                throw new InvalidOperationException("A stale action or export was allowed during pause.");
            capture.CheckCaptureHealth();
            if (!capture.Paused || capture.recovery.Attempts != attempts)
                throw new InvalidOperationException("The health check retried capture during pause.");
            capture.StartAudio();
            if (capture.generation != paused || capture.encoder is not null || capture.audioEncoder is not null)
                throw new InvalidOperationException("A retry restarted a paused recorder.");

            capture.ChangeRecording(paused);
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
