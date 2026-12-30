#if WINDOWS
namespace Clippy;

internal sealed partial class ScreenCapture
{
    // Audio startup, tray transitions and shutdown obey the same order: lifecycle then sync.
    // No export takes either lock. Even generations record, odd ones are paused.
    private readonly object lifecycle = new();
    private volatile int generation;
    private volatile bool pausing;
    private bool Paused => (generation & 1) != 0;
    private bool IsActive(int current) =>
        (current & 1) == 0 && current == generation && !Interrupted && !disposed && !stopped.IsSet;

    private string? ExportRefusal(int requested) =>
        (requested & 1) != 0 || Paused ? "Recording is paused" :
        Interrupted || requested != generation ? "Recording changed, try again" : null;

    private readonly string activeStorage;
    private readonly int activeBitrate;
    private readonly bool activeHevc;
    private Timer? repeatTimer, audioTimer;

    private void StartTimers()
    {
        repeatTimer?.Change(RepeatCheckInterval, RepeatCheckInterval);
        audioTimer?.Change(TimeSpan.Zero, AudioCheckInterval);
    }

    private void CreateReplay(TimeSpan? duration)
    {
        microphoneTrack = separateAudio && config.RecordMicrophone;
        (videoRing, audioRing, videoSpool, audioSpool) = RingBuffer.CreateReplay(
            config, duration, RamHeadSeconds, NotificationCenter.ReplayLimited, storageMode: activeStorage,
            separateAudio: microphoneTrack);
    }

    private void ClearReplay()
    {
        videoRing?.Clear();
        audioRing?.Clear();
        if (!Paused)
        {
            // Final shutdown gives both writers the usual bounded wait to close their files.
            videoSpool?.Dispose();
            audioSpool?.Dispose();
            return;
        }
        // Wake a Hybrid read even if its writer is stuck in disk I/O. It closes the files
        // itself. Only RAM's Clear keeps a borrowed snapshot alive until the export releases it.
        videoSpool?.Stop(TimeSpan.Zero);
        audioSpool?.Stop(TimeSpan.Zero);
        (videoRing, audioRing, videoSpool, audioSpool) = (null, null, null, null);
    }

    // The window thread records intent before dispatching slow teardown. A rapid resume
    // must still retire the pre-sleep resources even if neither worker has run yet.
    private volatile bool userPaused, suspended;
    private int restartPending;
    private TimeSpan? historyDuration;
    private bool Interrupted => userPaused || suspended || Volatile.Read(ref restartPending) != 0;

    private void SetPaused(bool paused)
    {
        userPaused = paused;
        QueueTransition();
    }

    private void SetSuspended(bool value)
    {
        if (suspended == value) return;
        suspended = value;
        if (value) Interlocked.Exchange(ref restartPending, 1);
        QueueTransition();
    }

    private void QueueTransition()
    {
        _ = Task.Run(() =>
        {
            try
            {
                ApplyRecordingIntent();
            }
            catch (Exception ex)
            {
                CrashLog.Write($"Recording transition: {ex}");
                NotificationCenter.RecorderNotice("Could not change recording", ex.Message, notRecording: true);
            }
        });
    }

    private void ApplyRecordingIntent()
    {
        lock (lifecycle)
        {
            if (disposed || stopped.IsSet) return;
            var restart = Volatile.Read(ref restartPending) != 0;
            if (!Paused && (restart || suspended || userPaused))
            {
                // Block new submissions before waiting for a frame already in the encoder.
                pausing = true;
                generation++;
                PublishStatus(generation);
                repeatTimer?.Change(Timeout.Infinite, Timeout.Infinite);
                audioTimer?.Change(Timeout.Infinite, Timeout.Infinite);

                try
                {
                    try { StopForPause(); }
                    finally
                    {
                        try { CloseCapture(); }
                        finally { ReleaseDevice(); }
                    }
                }
                catch (Exception ex)
                {
                    // All producers have been detached. A failed native release must
                    // not leave an automatic restart parked in the paused generation.
                    CrashLog.Write($"Recording teardown: {ex}");
                }
                finally
                {
                    encoder = null;
                    audio = null;
                    audioEncoder = microphoneEncoder = null;
                    ClearReplay();
                    PacketBufferPool.Trim();
                    pausing = false;
                    PublishStatus(generation);
                }
            }
            if (restart) Interlocked.Exchange(ref restartPending, 0);
            if (Paused && !Interrupted && !stopped.IsSet)
            {
                // A timed-out encoder reader can only reach the old rings. Start both tracks
                // empty, on the same hardware clock, with no silence spanning the pause.
                if (videoPath is not null) CreateReplay(historyDuration);
                recovery = new();
                directRefusals = 0;
                failureShown = historyWarning = frameFailed = false;
                capturedMonitor = null;
                problem = NotStarted;
                previousOutput = null;
                audioFormat = null;
                audioProblem = microphoneProblem = null;
                lastFrameTime = TimeSpan.Zero;
                lastFpsLogTime = stopwatch.Elapsed;
                framesSinceFpsLog = 0;
                pendingFps = null;
                limiter = new(1.0 / activeFrameRate);
                lastEncodeSeconds = lastSourceSeconds = 0;
                lastCaptureSeconds = double.NegativeInfinity;
                generation++;
                PublishStatus(generation);
                StartTimers();
            }
            if (announcedPause != userPaused)
            {
                announcedPause = userPaused;
                NotificationCenter.RecordingPaused(announcedPause);
            }
        }
    }

    private bool announcedPause;

    private void StopForPause()
    {
        // Audio has its own producers and is protected by lifecycle. Release the microphone
        // and loopback even if a frame callback is stuck writing pixels under sync.
        try
        {
            try { audio?.Dispose(); }
            finally { DisposeAudioEncoders(); }
        }
        finally
        {
            // Give an ordinary frame time to finish. A blocked synchronous pipe write cannot
            // observe cancellation until its reader exits. No pending picture is needed on pause.
            if (!Monitor.TryEnter(sync, TimeSpan.FromMilliseconds(100)))
            {
                (encoder as FfmpegVideoEncoder)?.CancelForPause();
                Monitor.Enter(sync);
            }
            try { captureLost = deviceLost = true; }
            finally { Monitor.Exit(sync); }
            encoder?.Dispose();
        }
    }

    private void ReleaseDevice()
    {
        pixels = [];
        try { ReleaseVideoSurfaces(); }
        finally { ReleaseDeviceSet(ref d3d11Device, ref d3d11Context, ref direct3DDevice); }
    }

    // The health timer samples actual encoded history. Opening the menu never waits for a
    // frame, monitor probe, spool read or encoder. Tip and menu use the same observation.
    private readonly object statusGate = new();
    private RecordingStatus status = new(RecordingState.Buffering);
    private double? previousOutput;

    private RecordingStatus GetRecordingStatus()
    {
        lock (statusGate)
            return status;
    }

    private RecordingStatus ObserveRecording()
    {
        if (pausing) return new(RecordingState.Pausing);
        if (Paused) return new(RecordingState.Paused);
        if (problem == NotStarted) return new(RecordingState.Buffering);
        // Health already checked Failed under sync. Repeating that check here can race the
        // disposal of ffmpeg's Process during a resize or pause.
        if (captureLost || callbacks is { Closed: true } || encoder is not { } source)
            return new(failureShown || recovery.Attempts >= 3 ? RecordingState.Unavailable : RecordingState.Recovering);
        if (videoRing is not { } ring || source.Format is null || ring.LatestTimestamp is not { } latest)
            return new(failureShown ? RecordingState.Unavailable : RecordingState.Buffering);
        var now = stopwatch.Elapsed.TotalSeconds;
        if (latest <= previousOutput || now - latest > MaxCaptureStalenessSeconds)
            return new(RecordingState.Recovering);
        var available = ring.AvailableSeconds(videoSpool, audioSpool);
        var from = now - Math.Max(config.ShortClipSeconds, config.LongClipSeconds);
        return new(NotificationCenter.ReducedHistory(videoSpool, audioSpool, from) ? RecordingState.Degraded :
            available > 0 ? RecordingState.Recording : RecordingState.Buffering, available);
    }

    private void PublishStatus(int current)
    {
        if (tray is null || current != generation) return;
        var observed = ObserveRecording();
        lock (statusGate)
        {
            if (current != generation) return;
            status = observed;
            tray.SetTip(stopped.IsSet ? "Clippy - closing" : $"Clippy - {status.Label}");
        }
        if (!stopped.IsSet && observed.State is RecordingState.Degraded or RecordingState.Recording)
            NotificationCenter.ReportHistory(observed.State == RecordingState.Degraded, ref historyWarning);
    }
}
#endif
