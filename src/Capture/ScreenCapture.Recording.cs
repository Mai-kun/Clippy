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
        (current & 1) == 0 && current == generation && !disposed && !stopped.IsSet;

    private string? ExportRefusal(int requested) =>
        (requested & 1) != 0 || Paused ? "Recording is paused" :
        requested != generation ? "Recording changed, try again" : null;

    private readonly string activeStorage;
    private readonly int activeBitrate;
    private readonly bool activeHevc;
    private Timer? repeatTimer, audioTimer;

    private void StartTimers()
    {
        repeatTimer?.Change(RepeatCheckInterval, RepeatCheckInterval);
        audioTimer?.Change(TimeSpan.Zero, AudioCheckInterval);
    }

    private void CreateReplay(TimeSpan? duration) =>
        (videoRing, audioRing, videoSpool, audioSpool) = RingBuffer.CreateReplay(
            config, duration, RamHeadSeconds, NotificationCenter.ReplayLimited, storageMode: activeStorage);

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

    private void SetPaused(bool paused)
    {
        // An encoder may need to drain its pipes. Never do that on the tray message pump.
        var observed = generation;
        // A popup can outlive a transition. Never invert the clicked action.
        if (pausing || ((observed & 1) != 0) == paused) return;
        _ = Task.Run(() =>
        {
            try
            {
                ChangeRecording(observed);
            }
            catch (Exception ex)
            {
                CrashLog.Write($"Recording transition: {ex}");
                NotificationCenter.RecorderNotice("Could not change recording", ex.Message, notRecording: true);
            }
        });
    }

    private void ChangeRecording(int observed)
    {
        lock (lifecycle)
        {
            if (generation != observed || disposed || stopped.IsSet)
                return;

            if (!Paused)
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
                finally
                {
                    encoder = null;
                    audio = null;
                    audioEncoder = null;
                    ClearReplay();
                    PacketBufferPool.Trim();
                    pausing = false;
                    PublishStatus(generation);
                }
            }
            else
            {
                // A timed-out encoder reader can only reach the old rings. Start both tracks
                // empty, on the same hardware clock, with no silence spanning the pause.
                CreateReplay(null);
                recovery = new();
                directRefusals = 0;
                failureShown = historyWarning = monitorChanged = frameFailed = false;
                problem = NotStarted;
                previousOutput = null;
                audioFormat = null;
                audioProblem = null;
                lastFrameTime = TimeSpan.Zero;
                lastFpsLogTime = stopwatch.Elapsed;
                framesSinceFpsLog = 0;
                pendingFps = null;
                limiter = new(1.0 / MaxFps);
                lastEncodeSeconds = lastSourceSeconds = 0;
                lastCaptureSeconds = double.NegativeInfinity;
                generation++;
                PublishStatus(generation);
                StartTimers();
            }
            NotificationCenter.RecordingPaused(Paused);
        }
    }

    private void StopForPause()
    {
        // Audio has its own producers and is protected by lifecycle. Release the microphone
        // and loopback even if a frame callback is stuck writing pixels under sync.
        try
        {
            try { audio?.Dispose(); }
            finally { audioEncoder?.Dispose(); }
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
        ReleaseStagingTexture();
        pixels = [];
        direct3DDevice?.Dispose();
        d3d11Context?.Dispose();
        d3d11Device?.Dispose();
        direct3DDevice = null;
        d3d11Context = null;
        d3d11Device = null;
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
