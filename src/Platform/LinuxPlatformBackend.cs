#if LINUX
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Clippy;

/// <summary>
/// The Linux backend: wires the portal capture, the two pipelines, the replay buffer and the
/// trigger mechanisms into the same run/export shape the Windows ScreenCapture follows. Every
/// cross-platform building block -- RingBuffer, DiskSpooler, TrackAligner, Mp4Writer, the parsers,
/// ClipsQuota -- is used exactly as Windows uses it, so a Linux clip and a Windows clip are the
/// same bytes by construction.
/// </summary>
internal sealed class LinuxPlatformBackend : IPlatformBackend
{
    // On Linux the process always has the terminal it was started from and Wayland owns scaling, so
    // neither of the two Windows startup rituals has a counterpart here.
    public void InitializeConsole(string[] args) { }

    public void InitializeDpi() { }

    public int RunVideo(PlatformRecordingOptions options) => new LinuxRecorder(options).Run();

    /// <summary>
    /// --capture: the portal stream opened and decoded by gst, but no ffmpeg and no rings -- the
    /// diagnostic that separates "the capture works" from "the encode works".
    /// </summary>
    public int RunCaptureOnly(TimeSpan? duration)
    {
        Console.WriteLine("Capture: opening the portal screen stream (no encoder, no files).");
        LinuxPortal.Session session;
        using var portal = LinuxPortal.Create(Path.Combine(AppContext.BaseDirectory, "portal_token.txt"));
        try
        {
            session = portal.StartSession();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Capture: the portal session failed ({ex.Message}).");
            return 1;
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = "gst-launch-1.0",
            UseShellExecute = false,
            RedirectStandardError = true,
        };
        foreach (var argument in new[]
        {
            "-v", "pipewiresrc", $"fd={session.PipeWireFd}", "keepalive-time=1000", "!",
            "video/x-raw", "!", "videoconvert", "!", "video/x-raw,format=BGRx", "!",
            "fakesink", "sync=false",
        })
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var gst = Process.Start(startInfo);
        if (gst is null)
        {
            Console.WriteLine("Capture: gst-launch could not be started.");
            return 1;
        }

        Console.WriteLine("Capture: frames are flowing through gst (stderr shows the negotiated caps). Ctrl+C stops.");
        using var waited = new ManualResetEventSlim();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; waited.Set(); };
        if (duration is { } timeout)
            waited.Wait(timeout);
        else
            waited.Wait();
        Console.WriteLine("Capture: done.");
        return 0;
    }

    /// <summary>
    /// The Windows diagnostics refuse here; the Linux ones -- the IPC client behind --save-short,
    /// --save-long and --stop -- are answered by the running recorder through its socket.
    /// </summary>
    public int RunPlatformCommand(string[] args, out bool handled)
    {
        if (args.FirstOrDefault(a => a is "--save-short" or "--save") is { } shortFlag)
        {
            handled = true;
            var path = LinuxHotkeyService.SendCommand("SHORT");
            if (path is not null)
                Console.WriteLine(path);
            return path is null ? 1 : 0;
        }

        if (args.Contains("--save-long"))
        {
            handled = true;
            var path = LinuxHotkeyService.SendCommand("LONG");
            if (path is not null)
                Console.WriteLine(path);
            return path is null ? 1 : 0;
        }

        if (args.Contains("--stop"))
        {
            handled = true;
            var result = LinuxHotkeyService.SendCommand("STOP");
            Console.WriteLine(result is null ? "Recorder not stopped." : "Recorder stopped.");
            return result is null ? 1 : 0;
        }

        string? flag = args.FirstOrDefault(a => a is "--smoke" or "--test-nvenc-native" or "--audio-probe");
        if (flag is null)
        {
            handled = false;
            return 0;
        }

        Console.WriteLine($"{flag} is a Windows-only diagnostic (NVENC / WASAPI); it cannot run on Linux.");
        handled = true;
        return 1;
    }
}

/// <summary>
/// One recording run on Linux. Owns the replay buffer shared with the Windows implementation,
/// both pipelines, every clip trigger, and the export that turns ring
/// contents into an MP4 -- the same algorithm, step for step, as ScreenCapture.ExportClip.
/// </summary>
internal sealed partial class LinuxRecorder : IDisposable, LinuxTrayIcon.IHost
{
    // Same export checks as ScreenCapture, in either storage mode.
    private const double MaxCaptureStalenessSeconds = 5.0;

    private readonly PlatformRecordingOptions options;
    private readonly ClippyConfig config;
    private readonly string activeStorage;
    private readonly bool separateAudio;
    // Not readonly: "Select Clips Folder..." re-points the recorder at the chosen directory live.
    private string outputDirectory;
    private readonly string logsDirectory;
    private readonly Stopwatch stopwatch = Stopwatch.StartNew();
    private readonly ManualResetEventSlim stopped = new(false);

    private LinuxPortal? portal;
    private volatile LinuxVideoPipeline? video;
    private LinuxAudioPipeline? audio;
    private LinuxAudioPipeline? microphone;
    private LinuxTrayIcon? tray;
    private LinuxNotificationPresenter? presenter;
    private DiskSpooler? videoSpool;
    private DiskSpooler? audioSpool;
    private RingBuffer? videoRing;
    private LinuxVideoHistory? videoHistory;
    private RingBuffer? audioRing;
    private LinuxHotkeyService? hotkeys;
    private Timer? durationTimer;
    private Timer? midExportTimer;
    private Timer? videoRetryTimer;
    private Timer? memoryTrimTimer;

    public LinuxRecorder(PlatformRecordingOptions options)
    {
        this.options = options;
        config = options.Config;
        activeStorage = config.BufferStorageMode;
        separateAudio = config.SeparateAudioTracks;
        outputDirectory = Path.GetDirectoryName(options.OutputPath) ?? config.ResolveOutputFolder();
        // The clips folder is only implied by the clip's path; nothing else creates it, and an
        // export that fails on a missing directory would be a miserable way to lose a clip.
        try { Directory.CreateDirectory(outputDirectory); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"Recording: could not create the clips folder {outputDirectory} ({ex.Message}).");
        }
        logsDirectory = LogPaths.ResolveDirectory(config);
    }

    private void StartTriggers(Action? startKeys = null)
    {
        hotkeys = new LinuxHotkeyService(HandleTrigger, config, () => Generation);
        // --record can still be controlled by CLI and signals without grabbing the user's keys.
        hotkeys.StartIpc();
        hotkeys.StartSignals();
        if (options.Hotkeys)
            (startKeys ?? hotkeys.StartKeyListeners)();
    }

    public int Run()
    {
        // The .desktop entry is what makes the portal picker say "Clippy" instead of "an
        // unidentifiable application"; it is only written when missing or moved.
        LinuxDesktopIntegration.EnsureDesktopFile();

        // Not written into the config instead: the next change in the tray would save it for good.
        if (options.EncoderName != config.VideoEncoder)
            Console.WriteLine("--encoder has no effect on Linux; set VideoEncoder in config.json.");

        var exitCode = 0;
        Console.CancelKeyPress += OnCancel;
        try
        {
            CreateReplay();
            var history = DiskSpooler.ReplayHistorySeconds(config, options.Duration);
            var storage = videoSpool is null
                ? $"Only RAM ({config.MaxBufferMemoryMB} MiB limit)"
                : $"Hybrid ({LinuxVideoPipeline.RamHeadSeconds:F0}s RAM head + disk spool)";
            Console.WriteLine($"Recording [{config.VideoEncoder}] with {storage}, up to {history:F0}s of history.");
            Console.WriteLine($"--save-short saves {config.ShortClipSeconds:F0} s, --save-long saves {config.LongClipSeconds:F0} s.");

            // The shared notification pipeline, installed before anything can fire an export or an
            // update flow: one presenter for the whole run, one overlay card for everything it
            // announces. Unset (and its window torn down) in Dispose.
            presenter = new LinuxNotificationPresenter(() => config);
            NotificationCenter.SetPresenter(presenter);

            // Launched with --updated by the update flow's restart: confirm the new version visibly,
            // even for a Sound Only user -- this is the one notification the update itself owes them.
            // The summary of what changed travels in the marker file the apply wrote before the
            // restart; a missing one degrades to the generic card.
            if (options.Updated)
                NotificationCenter.UpdateCompletedFromMarker(UpdateService.Version);

            // Forced: with the mistake in the file, "none" may not even be what the user asked for.
            if (config.Problem is { } problem)
                NotificationCenter.Reply(problem, holdMs: 8000);

            // The tray FIRST: the icon is the one promise the process must always keep, portal or
            // no portal. Exports against a not-yet-started video pipeline answer "nothing to
            // export yet" until the capture wakes up.
            StartTriggers();

            if (options.Tray)
            {
                tray = new LinuxTrayIcon(this);
                tray.Start();
                if (config.CheckForUpdates)
                    _ = Task.Run(UpdateService.CheckInBackgroundAsync);
            }

            StartCapture(0);

            if (options.Duration is { } timeout)
            {
                durationTimer = new Timer(_ => Stop($"--record {timeout.TotalSeconds:F0}s elapsed"),
                    null, timeout, Timeout.InfiniteTimeSpan);
            }

            // --export-at exports while the recording is still running, same as on Windows.
            if (options.ExportAt is { } at)
            {
                midExportTimer = new Timer(_ => RunExport(options.ExportDuration ?? 10, 0),
                    null, TimeSpan.FromSeconds(at), Timeout.InfiniteTimeSpan);
            }

            memoryTrimTimer = new Timer(_ => BackgroundMemoryTrim(),
                null, TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(2));

            // What ends the session, the service or the terminal ends the recorder the way its own menu
            // does. Only from here on, so that a start that hangs can still be killed.
            using var terminated = PosixSignalRegistration.Create(PosixSignal.SIGTERM, OnSignal);
            using var hungUp = PosixSignalRegistration.Create(PosixSignal.SIGHUP, OnSignal);

            // Reuse the main wait. No extra thread and no polling in headless mode.
            bool historyWarning = false;
            while (!stopped.Wait(tray is null ? Timeout.Infinite : 1000))
            {
                var status = ObserveRecording(reportRecovery: true);
                if (status.IsPaused) historyWarning = false;
                else if (status.State is RecordingState.Degraded or RecordingState.Recording)
                    NotificationCenter.ReportHistory(status.State == RecordingState.Degraded, ref historyWarning);
                tray!.RefreshStatus();
            }
            Console.WriteLine("Recording stopped.");

            // A clip that is being written gets finished, and no other one begins: what an export reads
            // is about to be taken down. Never given back.
            if (!UpdateService.ReserveFinalExport(UpdateService.ExportWait))
                return 1;

            audio?.PrintSampleAccounting();
            microphone?.PrintSampleAccounting();

            // With an explicit --record N the file IS the point of the run; the infinite mode exits
            // without saving, exactly like the Windows tray path, because every save there was an
            // explicit trigger.
            if (options.Duration is not null)
            {
                // From the first picture on: it is older than the timer above, and a clip that missed it
                // would only start at the next keyframe.
                if (ExportClip(stopwatch.Elapsed.TotalSeconds, Generation) is null)
                    exitCode = 1;
            }
            else
            {
                Console.WriteLine("Exiting without saving a clip. Use --save-short / --save-long to save one.");
            }
        }
        finally
        {
            Console.CancelKeyPress -= OnCancel;
            Dispose();
        }

        if (restartExecutable is not null)
            RestartNow(restartExecutable);
        return exitCode;
    }

    // Even generations capture, odd generations are paused. Queueing a save, a screen picker or a
    // retry pins it to the current run. Pausing never waits for the export slot or the MP4 writer.
    private long generation;
    private long Generation => Volatile.Read(ref generation);
    private bool Paused => (Generation & 1) != 0;
    private volatile bool pausing;
    private bool Active(long observed) => (observed & 1) == 0 && Generation == observed && !disposed && !stopped.IsSet;
    private readonly object pauseGate = new();
    private LinuxPortal? openingPortal;
    private bool pickOnResume;

    private void CreateReplay()
    {
        (videoRing, audioRing, videoSpool, audioSpool) = RingBuffer.CreateReplay(
            config, options.Duration, LinuxVideoPipeline.RamHeadSeconds, NotificationCenter.ReplayLimited,
            storageMode: activeStorage, separateAudio: separateAudio && options.WithAudio);
        videoHistory = new LinuxVideoHistory(videoRing, videoSpool);
    }

    // Called with pauseGate held and the old generation retired. Always finish
    // detaching the other producers before reporting the first teardown failure.
    private void RetireRecording(Action stopAudio)
    {
        Exception? error = null;
        void Attempt(Action stop)
        {
            try { stop(); }
            catch (Exception ex) { error ??= ex; }
        }

        lock (audioRestartGate)
        {
            Attempt(() => microphone?.Dispose());
            microphone = null;
            Attempt(stopAudio);
            audio = null;
        }
        // Interrupt a slow pipeline build before waiting for its restart gate.
        Attempt(() => video?.Dispose());
        lock (videoRestartGate)
        {
            Attempt(() => openingPortal?.Dispose());
            openingPortal = null;
            Attempt(() => videoRetryTimer?.Dispose());
            videoRetryTimer = null;
            Attempt(CloseSession);
            failureAt = null;
            videoRetries = sessionsWithoutPipeline = 0;
            lastVideoStart = 0;
            videoRetry = VideoRetry.Portal;
            noVideoReason = "Recording has not started yet";
        }
        // Wake pending Hybrid readers. The background writers close their files even if I/O
        // outlives this call. Clear preserves packets already borrowed by an accepted RAM export.
        Attempt(() => videoRing?.Clear());
        Attempt(() => audioRing?.Clear());
        Attempt(() => videoSpool?.Stop(TimeSpan.Zero));
        Attempt(() => audioSpool?.Stop(TimeSpan.Zero));
        videoRing = audioRing = null;
        videoSpool = audioSpool = null;
        videoHistory = null;
        PacketBufferPool.Trim();
        if (error is not null)
            throw new InvalidOperationException($"Capture cleanup failed: {error.Message}", error);
    }

    private void StartCapture(long observed)
    {
        bool pick;
        lock (videoRestartGate)
        {
            if (!Active(observed)) return;
            pick = pickOnResume;
            pickOnResume = false;
        }
        StartVideo(observed, pick);
        lock (audioRestartGate)
            if (options.WithAudio && Active(observed) && audio is null)
                StartAudio();
    }

    void LinuxTrayIcon.IHost.SetPaused(bool paused, long observed)
    {
        // Never hold pauseGate across the screen picker. A subsequent pause cancels its result.
        try
        {
            if (ChangeRecording(paused, observed) is { } next && !paused)
                StartCapture(next);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Recording: could not change recording state ({ex.Message}).");
            NotificationCenter.RecorderNotice("Could not change recording", ex.Message, notRecording: true);
        }
    }

    private long? ChangeRecording(bool paused, long observed, Action? stopAudio = null)
    {
        lock (pauseGate)
        {
            if (options.Duration is not null || Generation != observed || paused == Paused || disposed || stopped.IsSet) return null;
            // A late packet from a pipeline that missed its bounded join can only reach its old rings.
            if (!paused) CreateReplay();
            pausing = paused;
            var next = Interlocked.Increment(ref generation);
            if (paused)
            {
                try { RetireRecording(stopAudio ?? (() => audio?.Dispose())); }
                finally { pausing = false; }
            }
            NotificationCenter.RecordingPaused(paused);
            return next;
        }
    }

    long LinuxTrayIcon.IHost.Generation => Generation;
    bool LinuxTrayIcon.IHost.CanPause => options.Duration is null;
    RecordingStatus LinuxTrayIcon.IHost.Status => ObserveRecording();

    private RecordingStatus ObserveRecording(bool reportRecovery = false)
    {
        if (pausing) return new(RecordingState.Pausing);
        if (Paused) return new(RecordingState.Paused);
        if (!Monitor.TryEnter(videoRestartGate)) return new(RecordingState.Recovering);
        bool resumed = false;
        try
        {
            if (Paused) return new(RecordingState.Paused);
            if (video is null)
                return new(failureAt.HasValue ? RecordingState.Unavailable :
                    videoRetryTimer is not null ? RecordingState.Recovering : RecordingState.Buffering);
            var now = stopwatch.Elapsed.TotalSeconds;
            var latest = videoRing!.LatestTimestamp;
            if (video.Restarting || (failureAt is { } failed && !(latest > failed)))
                return new(RecordingState.Recovering);
            if (latest is { } timestamp && now - timestamp > MaxCaptureStalenessSeconds)
                return new(RecordingState.Unavailable);
            if (video.Sps is null || video.Pps is null || video.IsHevc && video.Vps is null)
                return new(RecordingState.Buffering);
            if (reportRecovery && failureAt.HasValue)
            {
                failureAt = null;
                resumed = true;
            }
            var available = videoRing.AvailableSeconds(videoSpool, audioSpool);
            var from = now - Math.Max(config.ShortClipSeconds, config.LongClipSeconds);
            return new(NotificationCenter.ReducedHistory(videoSpool, audioSpool, from) ? RecordingState.Degraded :
                available > 0 ? RecordingState.Recording : RecordingState.Buffering, available);
        }
        finally
        {
            Monitor.Exit(videoRestartGate);
            if (resumed && !Paused)
                NotificationCenter.RecorderNotice("Recording Resumed", "Screen capture is working again.", false);
        }
    }

    /// <summary>What another attempt may use while there is no picture.</summary>
    private enum VideoRetry
    {
        /// <summary>The portal, with the X display in the meantime.</summary>
        Portal,
        /// <summary>The X display only: the portal would show its monitor picker again, out of nowhere.</summary>
        DisplayOnly,
        /// <summary>Nothing. The user has said no, and that stands until "Select Screen" or a restart.</summary>
        Nothing,
    }

    private static string PortalTokenPath => Path.Combine(AppContext.BaseDirectory, "portal_token.txt");

    /// <summary>
    /// There the X display shows the windows of X programs on a black screen, and mostly just the black
    /// screen. Such a recording passes every check and is worthless, so there is none.
    /// </summary>
    private static readonly bool OnWayland =
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")) ||
        Environment.GetEnvironmentVariable("XDG_SESSION_TYPE") == "wayland";

    /// <summary>
    /// Opens the portal capture, with a retry in the background when that fails. A failure on the
    /// first second after boot -- before the portal has finished waking -- is the normal case for an
    /// autostarted recorder, not an error to die on: on X11 the display is captured directly
    /// meanwhile, and the portal takes over when it answers. Only the USER ends the retrying, by
    /// dismissing the monitor picker.
    /// </summary>
    private void StartVideo(long observed, bool pickAgain = false)
    {
        // Enough for a silent handshake already under way. A picker holds the gate much longer, and
        // queueing up behind it would only show the user a second one.
        if (!Monitor.TryEnter(portalGate, TimeSpan.FromSeconds(5)))
        {
            Console.WriteLine("Video: the monitor picker is already open.");
            if (pickAgain && Active(observed))
                NotificationCenter.Reply("The screen picker is already open.");
            lock (videoRestartGate)
                if (Active(observed) && video is null && openingPortal is null)
                    ScheduleVideoRetry();
            return;
        }
        try
        {
            // A picker that was closed while this one waited has settled the matter.
            lock (videoRestartGate)
                if (!Active(observed) || (!pickAgain && videoRetry != VideoRetry.Portal)) return;
            OpenPortalVideo(observed, pickAgain);
        }
        finally
        {
            Monitor.Exit(portalGate);
        }
    }

    /// <summary>
    /// The handshake, which can wait on the user for a minute, runs beside whatever is recording
    /// now. That is replaced only once the new session is there, so a dismissed picker or a portal
    /// that is still down costs nothing.
    /// </summary>
    private void OpenPortalVideo(long observed, bool pickAgain)
    {
        LinuxPortal? opened = null;
        LinuxPortal.Session session;
        try
        {
            opened = LinuxPortal.Create(PortalTokenPath);
            lock (videoRestartGate)
            {
                if (!Active(observed))
                {
                    opened.Dispose();
                    return;
                }
                openingPortal = opened;
            }
            session = opened.StartSession(pickAgain);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Video: the portal session failed ({ex.Message}).");
            opened?.Dispose();
            lock (videoRestartGate)
            {
                openingPortal = null;
                if (!Active(observed) || sessionFd is not null)
                    return; // the session from before goes on

                // Dismissing the picker means "do not record my screen", so nothing else is captured in
                // its place. An unanswered one means nobody was there.
                if (ex is LinuxPortal.PickerClosedException closed)
                    videoRetry = closed.Dismissed && video is null ? VideoRetry.Nothing : VideoRetry.DisplayOnly;
                if (video is null && videoRetry != VideoRetry.Nothing)
                    StartDirectVideo();
                ScheduleVideoRetry();
            }
            return;
        }

        lock (videoRestartGate)
        {
            openingPortal = null;
            if (!Active(observed))
            {
                opened.Dispose();
                LinuxDbus.close(session.PipeWireFd);
                return;
            }

            CloseSession();
            // Held for the whole run: disposing it closes the D-Bus connection and the portal
            // kills the capture session with it.
            portal = opened;
            sessionFd = session.PipeWireFd;
            sessionId = session.NodeId;
            sessionWidth = session.Width;
            sessionHeight = session.Height;
            // A successful explicit pick can switch between two identical displays.
            // A cancelled picker returns above and leaves the running replay intact.
            if (pickAgain)
                videoHistory!.ResetSource();
            if (StartSessionVideo())
            {
                lastVideoStart = Environment.TickCount64;
                videoRetry = VideoRetry.Portal;
                sessionsWithoutPipeline = 0;
                new Thread(() => WatchSession(opened)) { IsBackground = true, Name = "clippy-portal-session" }.Start();
                return;
            }

            CloseSession();
            StartDirectVideo();
            // Every further attempt interrupts the direct capture, so a machine that cannot encode the
            // portal's stream at all is left alone after a few. Without that capture there is nothing to
            // interrupt, but the portal must be able to answer without the picker.
            if (++sessionsWithoutPipeline >= 3 && (video is not null || !LinuxPortal.HasRestoreToken(PortalTokenPath)))
            {
                Console.WriteLine("Video: the portal's stream cannot be recorded here; it is not asked again.");
                videoRetry = VideoRetry.DisplayOnly;
            }
            ScheduleVideoRetry();
        }
    }

    /// <summary>Stops the capture and closes the portal session it may belong to. Under videoRestartGate.</summary>
    private void CloseSession()
    {
        var oldVideo = video;
        var oldPortal = portal;
        video = null;
        portal = null;
        try { oldVideo?.Dispose(); }
        finally
        {
            try { oldPortal?.Dispose(); }
            finally
            {
                if (sessionFd is { } fd)
                    LinuxDbus.close(fd);
                sessionFd = null;
            }
        }
    }

    /// <summary>
    /// One attempt after a pause of 3, 6, 12 ... 60 s, if there is anything left to try. The next one
    /// is only scheduled when this one has ended, so a slow portal cannot collect waiting callbacks.
    /// The pause starts over once the capture has held for five minutes. Under videoRestartGate.
    /// </summary>
    private void ScheduleVideoRetry()
    {
        var observed = Generation;
        if (!Active(observed))
            return;
        videoRetryTimer?.Dispose();
        videoRetryTimer = null;

        if (videoRetry == VideoRetry.Nothing || (videoRetry == VideoRetry.DisplayOnly && (video is not null || OnWayland)))
        {
            if (video is null)
            {
                Console.WriteLine("Video: recording continues without video until 'Select Screen' or a restart.");
                noVideoReason = "Choose a screen in the tray: Select Screen";
                WarnNoVideo(noVideoReason);
            }
            return;
        }

        if (Environment.TickCount64 - lastVideoStart > 5 * 60_000 && lastVideoStart != 0)
        {
            videoRetries = 0;
            lastVideoStart = 0;
        }
        if (video is null)
        {
            noVideoReason = "The screen capture is restarting";
            // Not at once: during a login the first attempts usually fail.
            if (videoRetries >= 3)
                WarnNoVideo("The screen capture does not start, still trying");
        }
        var delay = TimeSpan.FromSeconds(Math.Min(60, 3 << Math.Min(videoRetries++, 5)));
        videoRetryTimer = new Timer(_ => RetryVideo(observed), null, delay, Timeout.InfiniteTimeSpan);
    }

    private double? failureAt;

    private void WarnNoVideo(string reason)
    {
        if (failureAt.HasValue) return;
        failureAt = stopwatch.Elapsed.TotalSeconds;
        NotificationCenter.RecorderNotice("Not Recording", reason, notRecording: true);
    }

    private void RetryVideo(long observed)
    {
        try
        {
            // The desktop refuses to be recorded behind its lock screen. Asked every few seconds without
            // a longer and longer pause, the recording is back right after the unlock.
            if (!Active(observed)) return;
            var locked = LinuxPortal.IsScreenLocked();
            lock (videoRestartGate)
            {
                if (!Active(observed))
                    return;
                if (locked)
                {
                    videoRetries = 0;
                    ScheduleVideoRetry();
                    return;
                }
                if (sessionFd is not null || videoRetry == VideoRetry.DisplayOnly)
                {
                    if (video is null && RestartVideo())
                        Console.WriteLine("Video: the capture is running again.");
                    return;
                }
            }
            StartVideo(observed);
            lock (videoRestartGate)
            {
                if (sessionFd is not null)
                    Console.WriteLine("Video: the portal answered; its screen capture is running.");
            }
        }
        catch (Exception ex)
        {
            // Nothing may escape a timer callback: it would end the process.
            Console.WriteLine($"Video: the capture retry failed ({ex.Message}).");
        }
    }

    /// <summary>Builds the capture again from the source it had. Under videoRestartGate.</summary>
    private bool RestartVideo()
    {
        if (sessionFd is not null ? StartSessionVideo() : StartDirectVideo())
            return true;
        // The connection to PipeWire may be what is broken, and with a token a new one costs nothing.
        if (sessionFd is not null && LinuxPortal.HasRestoreToken(PortalTokenPath))
            CloseSession();
        ScheduleVideoRetry();
        return false;
    }

    /// <summary>
    /// The session has ended without the user's doing. With a restore token the portal opens a new one
    /// without asking. Without one it would show the picker out of nowhere, over whatever the user is
    /// doing, so that is left to them. Under videoRestartGate.
    /// </summary>
    private void ReplaceSession()
    {
        CloseSession();
        if (!LinuxPortal.HasRestoreToken(PortalTokenPath))
        {
            Console.WriteLine("Video: the portal would have to ask for the monitor again.");
            videoRetry = VideoRetry.DisplayOnly;
            StartDirectVideo();
        }
        ScheduleVideoRetry();
    }

    /// <summary>
    /// PipeWire or the compositor was restarted under the capture. Runs on a pipeline thread, which
    /// videoRestartGate must not wait for, hence the hand-over.
    /// </summary>
    private void OnSessionLost(LinuxVideoPipeline lost) => ThreadPool.QueueUserWorkItem(_ =>
    {
        try
        {
            lock (videoRestartGate)
            {
                if (Active(Generation) && video == lost)
                    ReplaceSession();
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Video: could not replace the lost portal session ({ex.Message}).");
        }
    });

    /// <summary>
    /// Waits for the desktop to end the session. It does that when the screen is locked, and then the
    /// capture has to come back by itself; and when the user stops the sharing in the desktop's own
    /// panel, and then it must not.
    /// </summary>
    private void WatchSession(LinuxPortal watched)
    {
        try
        {
            var userStopped = watched.WaitClosed();
            lock (videoRestartGate)
            {
                if (!Active(Generation) || portal != watched)
                    return; // closed from here
            }
            if (userStopped)
            {
                // The lock screen ends the session a moment before it says that it is up.
                Thread.Sleep(1000);
                userStopped = !LinuxPortal.IsScreenLocked();
            }
            lock (videoRestartGate)
            {
                if (!Active(Generation) || portal != watched)
                    return;
                if (!userStopped)
                {
                    Console.WriteLine("Video: the lock screen or the end of the portal has closed the screen share.");
                    ReplaceSession();
                    return;
                }
                Console.WriteLine("Video: the screen share was stopped in the desktop.");
                CloseSession();
                videoRetry = VideoRetry.Nothing;
                ScheduleVideoRetry();
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Video: could not react to the end of the portal session ({ex.Message}).");
        }
    }

    /// <summary>Starts the capture of the portal session that is already open.</summary>
    private bool StartSessionVideo()
    {
        if (!Active(Generation)) return false;
        runningEncoding = CurrentEncoding;
        var pipeline = new LinuxVideoPipeline(stopwatch);
        pipeline.SessionLost = () => OnSessionLost(pipeline);
        video = pipeline;
        if (video.Start(sessionFd!.Value, sessionId, sessionWidth, sessionHeight, config, logsDirectory, videoHistory!))
            return true;

        Console.WriteLine("Video: the capture pipeline could not be started.");
        video.Dispose();
        video = null;
        return false;
    }

    /// <summary>
    /// The portal-free last resort: the X display captured straight into the same two-path
    /// pipeline (ximagesrc, then ffmpeg x11grab). False on Wayland, or when even that refused.
    /// </summary>
    private bool StartDirectVideo()
    {
        if (OnWayland || !Active(Generation))
            return false;
        runningEncoding = CurrentEncoding;
        video = new LinuxVideoPipeline(stopwatch);
        if (!video.StartDirect(config, logsDirectory, videoHistory!))
        {
            Console.WriteLine("Video: the X display cannot be captured either; recording continues without video for now.");
            video.Dispose();
            video = null;
            return false;
        }
        return true;
    }

    /// <summary>Under audioRestartGate.</summary>
    private void StartAudio()
    {
        if (!Active(Generation) || !options.WithAudio)
            return; // the tray's thread, while the recorder is leaving
        if (audio is null)
        {
            audio = new LinuxAudioPipeline(stopwatch);
            var mix = !separateAudio && config.RecordMicrophone ? config.MicrophoneDevice : null;
            if (!audio.Start(config.AudioDevice, mix, logsDirectory, audioRing!))
                Console.WriteLine("Audio: the system track is unavailable. Retrying while video continues.");
        }
        if (separateAudio && config.RecordMicrophone && microphone is null && Active(Generation))
        {
            microphone = new LinuxAudioPipeline(stopwatch, microphoneOnly: true);
            if (!microphone.Start(config.MicrophoneDevice, null, logsDirectory, audioRing!.Microphone!))
                NotificationCenter.Reply("Microphone unavailable. Separate Tracks requires a microphone, pactl and FFmpeg with PulseAudio. Retrying.");
        }
    }

    private void OnCancel(object? sender, ConsoleCancelEventArgs eventArgs)
    {
        eventArgs.Cancel = true;
        Stop("Ctrl+C received");
    }

    private void OnSignal(PosixSignalContext context)
    {
        context.Cancel = true;
        Stop($"{context.Signal} received");
    }

    private void Stop(string reason)
    {
        Console.WriteLine($"Stopping: {reason}.");
        stopped.Set();
    }

    /// <summary>
    /// The single entry point every trigger funnels into. The IPC path needs the saved file's path
    /// back (the CLI prints it), so the export runs on the caller's thread while it holds the slot;
    /// evdev and signal threads get the same treatment and simply drop the return value. A request
    /// that arrives from somewhere else while an export is running is refused, never queued: a queue
    /// would silently turn ten key presses into ten delayed exports of the same window.
    /// </summary>
    private string HandleTrigger(LinuxHotkeyService.Trigger trigger, long observed)
    {
        if (trigger == LinuxHotkeyService.Trigger.Stop)
        {
            Stop("the IPC socket asked for it");
            return "OK stopping";
        }

        return RunExport(trigger == LinuxHotkeyService.Trigger.Short ? config.ShortClipSeconds : config.LongClipSeconds, observed);
    }

    /// <summary>
    /// One export in the export slot, answered as "OK path" or "ERR reason". Nothing may escape
    /// it: the X11, evdev, portal and timer triggers run on plain threads, where a full disk or a
    /// vanished clips folder would otherwise end the recorder along with the replay it holds.
    /// </summary>
    private string RunExport(double seconds, long observed)
    {
        if (!Active(observed))
        {
            if (disposed || stopped.IsSet) return "ERR Recording stopped";
            var reason = Paused ? "Recording is paused" : "Recording changed, try again";
            NotSaved(reason);
            return $"ERR {reason}";
        }
        if (!UpdateService.ExportSlot.Wait(0))
        {
            NotSaved("Another clip is being saved");
            return "ERR busy: a clip is being written, or Clippy is about to close";
        }
        try
        {
            var path = ExportClip(seconds, observed);
            return path is null ? "ERR export failed, see the console" : $"OK {path}";
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Export failed: {ex.GetType().Name}: {ex.Message}");
            ReleaseExportMemory();
            NotSaved(ex.Message);
            return $"ERR export failed: {ex.Message.ReplaceLineEndings(" ")}";
        }
        finally
        {
            UpdateService.ExportSlot.Release();
        }
    }

    /// <summary>
    /// A refusal the player gets to see and to hear: a hotkey that does nothing looks like a saved clip,
    /// and a card is not always visible over a game.
    /// </summary>
    private string? NotSaved(string reason)
    {
        if (config.PlaySoundNotification)
            LinuxNotifications.PlayNotSaved(Path.GetTempPath());
        NotificationCenter.ClipNotSaved(reason);
        return null;
    }

    /// <summary>
    /// Writes the last <paramref name="durationSeconds"/> still held in the rings to an MP4 file.
    /// Step-for-step the ScreenCapture.ExportClip algorithm: staleness, replay snapshot,
    /// ClipBuilder, free space, publication, notifications, quota.
    /// </summary>
    private string? ExportClip(double durationSeconds, long observed)
    {
        var history = videoHistory;
        var sound = audioRing;
        var soundSpool = audioSpool;
        if (Generation != observed || Paused) return NotSaved("Recording changed, try again");
        if (video is not { } current || sound is null || history is null)
        {
            Console.WriteLine("Export: nothing to export yet (recorder not started or no SPS/PPS seen).");
            return NotSaved(video is null ? noVideoReason : "Recording has not started yet");
        }

        // Both tracks stay valid through publication while capture continues.
        var to = stopwatch.Elapsed.TotalSeconds;
        var from = to - durationSeconds;

        // A capture that has not produced a frame for this long is broken; exporting its ring would
        // hand the user a plausible-looking but stale clip.
        if (history.Ring.LatestTimestamp is { } newest)
        {
            var staleFor = to - newest;
            if (staleFor > MaxCaptureStalenessSeconds)
            {
                Console.WriteLine($"Export: capture pipeline FROZEN -- the newest frame is " +
                    $"{staleFor:F1}s old (limit {MaxCaptureStalenessSeconds:F0}s). " +
                    "Refusing to export stale frames; the encoder or the capture source has stopped.");
                return NotSaved("The screen capture has stopped");
            }
        }

        // A slow disk must not hold up the capture thread changing formats.
        // Recheck the history generation and source after selecting both tracks.
        StreamFormat? format;
        long generation;
        lock (history.Gate)
        {
            generation = history.Generation;
            format = current is { Sps: { } sps, Pps: { } pps } && (!current.IsHevc || current.Vps != null)
                ? new StreamFormat(sps, pps, current.Vps, current.Width, current.Height)
                : null;
        }
        if (format is null)
            return NotSaved("Recording has not started yet");
        using var saved = history.SliceReplay(generation, sound, soundSpool, from, to);
        if (Generation != observed) return NotSaved("Recording changed, try again");
        if (saved is null || !ReferenceEquals(current, video))
            return NotSaved("The screen capture is restarting");

        // An empty audio slice gives a clip without sound, not a refusal, exactly as on Windows.
        var clip = ClipBuilder.Build(format, saved.Video, saved.Audio, separateAudio ? saved.Microphone ?? [] : null);
        if (clip is null)
        {
            saved.Dispose();
            ReleaseExportMemory();
            return NotSaved("Nothing has been recorded yet");
        }

        // The final --record save also reaches this path without RunExport's guard.
        var folder = outputDirectory;
        string path;
        try
        {
            Directory.CreateDirectory(folder);
            path = PlatformClipPath.ClipPath(folder, DateTime.Now);
            clip.Writer.BuildToFile(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"Export failed: {ex.Message}");
            saved.Dispose();
            ReleaseExportMemory();
            return NotSaved(ex.Message);
        }
        Console.WriteLine($"Export: wrote {path} ({clip.Writer.SampleCount} samples)");

        // Read before the collection below: a clip that is still used after it stays in memory whole.
        var clipSeconds = clip.Seconds;
        // A quiet desktop is recorded as silence, so a clip without a single frame means a dead capture.
        var soundIsDown = options.WithAudio && clip.Writer.AudioSampleRate == 0;

        saved.Dispose();
        // Linux also asks glibc to return unused native heap pages after the export.
        ReleaseExportMemory();

        try
        {
            // Only after the bytes are on disk: a sound before this point would promise a clip that
            // does not exist yet.
            if (config.PlaySoundNotification)
                LinuxNotifications.PlayExportSaved(config.CustomSoundPath, Path.GetTempPath());

            // The card says what the player actually wants to know -- length and disk cost -- through
            // the shared pipeline: the same words and the same card as on Windows.
            NotificationCenter.ClipSaved(clipSeconds, FileMegabytes(path), soundIsDown, durationSeconds);

            // After the file exists, not before: a quota check that ran first could delete the clip
            // this export is about to write.
            ClipsQuota.Enforce(folder, config.MaxClipsFolderSizeGB);
        }
        catch (Exception ex)
        {
            // The clip is saved whatever happens here, so the trigger is still answered with its path.
            Console.WriteLine($"Export: the clip is saved, but a step after it failed ({ex.GetType().Name}: {ex.Message}).");
        }

        return path;
    }

    private static double FileMegabytes(string path)
    {
        try
        {
            return new FileInfo(path).Length / (1024.0 * 1024.0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    /// <summary>
    /// Request managed collection and a glibc heap trim after a Linux export.
    /// </summary>
    private static void ReleaseExportMemory()
    {
        PacketBufferPool.Trim();
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        malloc_trim(0);
    }

    private void BackgroundMemoryTrim()
    {
        // An export cleans up after itself, and in the middle of one there is nothing to win.
        if (UpdateService.ExportSlot.CurrentCount == 0)
            return;
        PacketBufferPool.Trim();
        GC.Collect(1, GCCollectionMode.Optimized, blocking: false);
        malloc_trim(0);
    }

    [LibraryImport("libc", SetLastError = true)]
    private static partial int malloc_trim(nuint pad);

    // --- LinuxTrayIcon.IHost ---

    ClippyConfig LinuxTrayIcon.IHost.Config => config;
    object LinuxTrayIcon.IHost.VideoGate => videoRestartGate;

    string LinuxTrayIcon.IHost.ClipsFolder => outputDirectory;

    string LinuxTrayIcon.IHost.ConfigPath => ClippyConfig.Path;

    string LinuxTrayIcon.IHost.SaveClip(bool shortClip, long observed)
    {
        var answer = RunExport(shortClip ? config.ShortClipSeconds : config.LongClipSeconds, observed);
        return answer.StartsWith("OK ", StringComparison.Ordinal) ? answer[3..] : "";
    }

    /// <summary>
    /// Applies bitrate/codec/encoder changes by restarting the video pipeline in place: the old
    /// gst dies completely (Dispose waits for its exit, so the NVENC session and its VRAM are
    /// released) before the new one starts. The ring and the shared clock are reused, so the replay
    /// history survives a new bitrate; a new codec or encoder starts it over (LinuxVideoHistory).
    /// The encoder name is read back from the config by the pipeline's own Start, so copying all
    /// three into the config before restarting is what makes a live encoder switch possible at all.
    /// </summary>
    void LinuxTrayIcon.IHost.SetVideoEncoding(int bitrateMbps, string codec, string encoder)
    {
        lock (videoRestartGate)
        {
            config.VideoBitrateMbps = bitrateMbps;
            config.VideoCodec = codec;
            config.VideoEncoder = encoder;
            if (!Active(Generation)) return;

            // Compared with what the running pipeline was started with. The tray has written the new
            // values into the config by now, so comparing with that would always find no change.
            if (video is not null && runningEncoding == CurrentEncoding)
                return;

            if (video is null && sessionFd is null)
            {
                Console.WriteLine("Video: settings saved; they apply when the capture starts.");
                return;
            }

            video?.Dispose();
            video = null;
            if (!RestartVideo())
            {
                Console.WriteLine("Video: the restarted pipeline failed; recording continues without video for now.");
                NotificationCenter.Reply("The video could not be restarted. Choose another encoder or Restart.");
                return;
            }
            Console.WriteLine($"Video: restarted [{(config.UseHevc ? "HEVC" : "H.264")}] at {bitrateMbps} Mbit/s " +
                $"[{config.VideoEncoder}].");
        }
    }

    private (int BitrateMbps, bool Hevc, string Encoder, int Fps, string Resolution) CurrentEncoding =>
        (config.VideoBitrateMbps, config.UseHevc, config.VideoEncoder.ToLowerInvariant(),
            config.VideoFrameRate, config.VideoResolution);

    /// <summary>The settings the current pipeline was started with.</summary>
    private (int BitrateMbps, bool Hevc, string Encoder, int Fps, string Resolution) runningEncoding;

    /// <summary>One portal handshake at a time. Taken before videoRestartGate, never while holding it.</summary>
    private readonly object portalGate = new();

    /// <summary>Guards the capture and everything below. Never held while the portal waits for the user.</summary>
    private readonly object videoRestartGate = new();
    private volatile bool disposed;
    private VideoRetry videoRetry;
    private int videoRetries;
    private string noVideoReason = "Recording has not started yet"; // for a trigger while video is null
    private long lastVideoStart;
    private int sessionsWithoutPipeline;
    private int? sessionFd;
    private uint sessionId;
    private int sessionWidth, sessionHeight;

    // The sink list feeds every menu rebuild, and Plasma re-queries the menu on a timer: without
    // a cache that is one pactl process per poll. Fifteen seconds is fresh enough for hotplugs.
    private List<(string Name, string Description)>? sinkCache;
    private DateTime sinkCacheTime = DateTime.MinValue;
    private static readonly TimeSpan SinkCacheTtl = TimeSpan.FromSeconds(15);

    IReadOnlyList<(string Name, string Description)> LinuxTrayIcon.IHost.ListAudioSinks() =>
        ListAudioSinksCached();

    /// <summary>
    /// The sink list feeds every menu rebuild, and Plasma re-queries the menu on a timer: without
    /// a cache that is one pactl process per poll. Fifteen seconds is fresh enough for hotplugs.
    /// The pairs come from `pactl list sinks` (LinuxAudioPipeline.ListSinks): the technical Name
    /// for the config and the `-f pulse` monitor source, the Description for the menu label --
    /// never the short table, whose third column is "PipeWire" for every device.
    /// </summary>
    private IReadOnlyList<(string Name, string Description)> ListAudioSinksCached()
    {
        if (sinkCache is not null && DateTime.UtcNow - sinkCacheTime < SinkCacheTtl)
            return sinkCache;

        // An empty list as well: a PC without a device would start a pactl for every query.
        var sinks = LinuxAudioPipeline.ListSinks();
        sinkCache = sinks;
        sinkCacheTime = DateTime.UtcNow;
        return sinks;
    }

    void LinuxTrayIcon.IHost.RequestExit() => Stop("the tray asked for it");

    /// <summary>
    /// The tray's "Select Screen / Monitor...": asks the portal without the saved restore token, so
    /// its monitor picker appears again and the new choice is remembered. The current capture goes
    /// on until a choice is made, and dismissing the picker keeps it, together with the saved
    /// selection. Runs on its own thread -- the Start handshake can sit on the picker for up to a
    /// minute, and the tray's dispatch thread must keep serving the menu meanwhile.
    /// </summary>
    void LinuxTrayIcon.IHost.SelectScreen(long observed)
    {
        try
        {
            lock (videoRestartGate)
            {
                if (Generation != observed || disposed || stopped.IsSet) return;
                if (Paused)
                {
                    pickOnResume = true;
                    NotificationCenter.Reply("Choose a screen when recording resumes.");
                    return;
                }
                // An explicit wish is worth a fresh start.
                sessionsWithoutPipeline = 0;
                videoRetries = 0;
                videoRetry = VideoRetry.Portal;
            }
            StartVideo(observed, pickAgain: true);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Video: selecting a screen failed ({ex.Message}).");
        }
    }

    private readonly object audioRestartGate = new();

    /// <summary>
    /// Keep a healthy independent track running when changing the other endpoint. A microphone
    /// toggle changes the separate track layout, so retire history without reopening the portal.
    /// </summary>
    void LinuxTrayIcon.IHost.RestartAudio()
    {
        lock (audioRestartGate)
        {
            if (!Active(Generation) || !options.WithAudio) return;
            var layoutChanged = separateAudio && (microphone is not null) != config.RecordMicrophone;
            if (microphone is not null && (layoutChanged || microphone.Device != config.MicrophoneDevice))
            {
                microphone.Dispose();
                microphone = null;
            }
            if (layoutChanged)
                ResetAudioLayout();
            if (!separateAudio || audio?.Device != config.AudioDevice)
            {
                audio?.Dispose();
                audio = null;
            }
            StartAudio();
        }
    }

    private void ResetAudioLayout()
    {
        lock (videoHistory!.Gate)
        {
            audioSpool?.Reset(Math.Max(audioRing!.NewestSeconds, audioRing.Microphone!.NewestSeconds));
            audioRing!.Clear();
            videoHistory.ResetSource();
        }
    }

    // The microphone list feeds every menu rebuild next to the sink cache: same 15 s TTL, so
    // Plasma's menu polling does not spawn a pactl per poll.
    private List<(string Name, string Description)>? micCache;
    private DateTime micCacheTime = DateTime.MinValue;

    IReadOnlyList<(string Name, string Description)> LinuxTrayIcon.IHost.ListMicrophones() =>
        ListMicrophonesCached();

    private IReadOnlyList<(string Name, string Description)> ListMicrophonesCached()
    {
        if (micCache is not null && DateTime.UtcNow - micCacheTime < SinkCacheTtl)
            return micCache;

        var mics = LinuxAudioPipeline.ListSources();
        micCache = mics;
        micCacheTime = DateTime.UtcNow;
        return mics;
    }

    /// <summary>
    /// Points the recorder at the folder the user just picked. Exports write to it from the next
    /// save on; the spoolers and rings keep running unchanged, so nothing about the replay depth
    /// or the shared clock moves.
    /// </summary>
    void LinuxTrayIcon.IHost.SetClipsFolder(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"Recording: could not create the clips folder {folder} ({ex.Message}).");
        }
        outputDirectory = folder;
        Console.WriteLine($"Recording: clips now go to {outputDirectory}.");
    }

    /// <summary>The tray picked a new hotkey pair: push it into every live capture backend at once.</summary>
    void LinuxTrayIcon.IHost.RebindHotkeys(string shortKey, string longKey)
    {
        if (!options.Hotkeys || hotkeys is null)
        {
            Console.WriteLine("Settings: no active key listeners to rebind; takes effect next session.");
            return;
        }
        hotkeys.Rebind(shortKey, longKey);
    }

    /// <summary>The binary to restart into once Run has wound everything down; null for a plain exit.</summary>
    private volatile string? restartExecutable;

    /// <summary>
    /// The tray's Restart: this run ends the way Exit ends it, and Run() then puts a new image in
    /// its place (<see cref="RestartNow"/>). Winding down first is what makes the exec clean -- the
    /// capture children are gone, the tray item is off the bus and the portal session is closed.
    /// </summary>
    void LinuxTrayIcon.IHost.RestartProcess()
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
        {
            // Staying alive is the right answer here: quitting without anything to come back as
            // would take the recorder away over a menu item that did not work.
            Console.WriteLine("Tray: restart needs a real executable path, which this run does not have; still running.");
            NotificationCenter.Reply("Could not restart: the running program path is unknown.");
            return;
        }

        restartExecutable = exe;
        Stop("Restart was chosen in the tray");
    }

    /// <summary>
    /// Replaces this process with a fresh copy of the executable, replaying the user's own
    /// arguments. exec rather than a child: under the systemd unit a child lives in this process's
    /// cgroup and is killed with it, and since this exit is a clean one, Restart=on-failure would
    /// not bring anything back -- Restart used to mean Exit there.
    ///
    /// The instance lock is let go first and the replacement gets --restart-handoff, so it waits
    /// for the lock instead of taking a predecessor that is still leaving for a second recorder.
    /// Starting a child stays as the fallback for an exec that fails.
    /// </summary>
    private static void RestartNow(string exe)
    {
        // The flags of the previous handoff go: --updated would announce the same update again, and
        // a second --restart-handoff would pile up with every restart.
        var arguments = Environment.GetCommandLineArgs().Skip(1)
            .Where(a => !a.Equals("--updated", StringComparison.OrdinalIgnoreCase) &&
                        !a.Equals("--restart-handoff", StringComparison.OrdinalIgnoreCase))
            .Append("--restart-handoff")
            .ToArray();

        LinuxSingleInstance.Release();
        Console.WriteLine($"Tray: restarting into {exe}.");
        if (!LinuxProcess.TryExecSelf(exe, arguments))
            return;

        try
        {
            var startInfo = new ProcessStartInfo(exe) { UseShellExecute = false };
            foreach (var argument in arguments)
                startInfo.ArgumentList.Add(argument);
            Process.Start(startInfo);
            Console.WriteLine("Tray: a new instance was started; this one is shutting down.");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            Console.WriteLine($"Tray: could not start a new instance ({ex.Message}).");
        }
    }

    public void Dispose()
    {
        lock (pauseGate)
            disposed = true;
        // Audio first, then video, then the spools: the same teardown order as ScreenCapture, so an
        // export still in flight finds the spoolers usable for as long as the encoders could push.
        hotkeys?.Dispose();
        tray?.Dispose();
        presenter?.Dispose();
        presenter = null;
        NotificationCenter.SetPresenter(null);
        tray = null;
        lock (audioRestartGate)
        {
            try { microphone?.Dispose(); }
            finally { audio?.Dispose(); }
            microphone = audio = null;
        }
        video?.Dispose(); // outside the gate: this is what cuts short a start that is holding it
        lock (videoRestartGate)
        {
            openingPortal?.Dispose();
            videoRetryTimer?.Dispose();
            videoRetryTimer = null;
            CloseSession();
        }
        durationTimer?.Dispose();
        midExportTimer?.Dispose();
        memoryTrimTimer?.Dispose();
        memoryTrimTimer = null;
        videoRing?.Clear();
        audioRing?.Clear();
        videoSpool?.Dispose();
        videoSpool = null;
        audioSpool?.Dispose();
        audioSpool = null;
        stopped.Dispose();
    }
}
#endif
