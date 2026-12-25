#if LINUX
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Clippy;

/// <summary>
/// The Linux backend: wires the portal capture, the two pipelines, the hybrid buffer and the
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
/// One recording run on Linux. Owns the hybrid buffer (the same RAM head and disk tail
/// as Windows), both pipelines, every clip trigger, and the export that turns ring
/// contents into an MP4 -- the same algorithm, step for step, as ScreenCapture.ExportClip.
/// </summary>
internal sealed partial class LinuxRecorder : IDisposable, LinuxTrayIcon.IHost
{
    // Same limits as ScreenCapture, for the same reasons: 32 s of RAM head serves a 30 s short clip
    // with margin; the disk tail stretches the total replay depth past any clip length.
    private const double MaxCaptureStalenessSeconds = 5.0;
    private const long MinFreeSpaceBytes = 300L * 1024 * 1024;

    private readonly PlatformRecordingOptions options;
    private readonly ClippyConfig config;
    // Not readonly: "Select Clips Folder..." re-points the recorder at the chosen directory live.
    private string outputDirectory;
    private readonly string logsDirectory;
    private readonly Stopwatch stopwatch = Stopwatch.StartNew();
    private readonly ManualResetEventSlim stopped = new(false);

    private LinuxPortal? portal;
    private LinuxVideoPipeline? video;
    private LinuxAudioPipeline? audio;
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

    /// <summary>Serialises exports and answers a second trigger with busy instead of a queue.</summary>
    private readonly object exportGate = new();
    private bool exporting;

    public LinuxRecorder(PlatformRecordingOptions options)
    {
        this.options = options;
        config = options.Config;
        outputDirectory = Path.GetDirectoryName(options.OutputPath) ?? config.ResolveOutputFolder();
        // The clips folder is only implied by the clip's path; nothing else creates it, and an
        // export that fails on a missing directory would be a miserable way to lose a clip.
        try { Directory.CreateDirectory(outputDirectory); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"Recording: could not create the clips folder {outputDirectory} ({ex.Message}).");
        }
        var logsFolder = config.LogsFolder;
        logsDirectory = System.IO.Path.IsPathRooted(logsFolder)
            ? logsFolder
            : Path.Combine(AppContext.BaseDirectory, logsFolder);
    }

    public int Run()
    {
        // The .desktop entry is what makes the portal picker say "Clippy" instead of "an
        // unidentifiable application"; it is only written when missing or moved.
        LinuxDesktopIntegration.EnsureDesktopFile();

        // Launched with --updated by the update flow's restart: confirm the new version visibly,
        // even for a Sound Only user -- this is the one notification the update itself owes them.
        // The summary of what changed travels in the marker file the apply wrote before the
        // restart; a missing one degrades to the generic card.
        if (options.Updated)
        {
            NotificationCenter.UpdateCompletedFromMarker(UpdateService.Version);
        }

        // Not written into the config instead: the next change in the tray would save it for good.
        if (options.EncoderName != config.VideoEncoder)
            Console.WriteLine("--encoder has no effect on Linux; set VideoEncoder in config.json.");

        Console.WriteLine($"Recording [{config.VideoEncoder}] into a hybrid ring: " +
            $"{LinuxVideoPipeline.RamHeadSeconds:F0}s RAM head + disk spool to {DiskSpooler.ReplayHistorySeconds(config, options.Duration):F0}s total.");
        Console.WriteLine("Nothing is written until an export happens (--save-short saves " +
            $"{config.ShortClipSeconds:F0} s, --save-long saves {config.LongClipSeconds:F0} s).");

        Console.CancelKeyPress += OnCancel;

        // Tier 2 first: the rings need their eviction sink at construction time, because the very
        // first trim can happen on the very first push. Identical wiring to ScreenCapture.
        Func<double> diskHistory = () => DiskSpooler.ReplayHistorySeconds(config, options.Duration) - LinuxVideoPipeline.RamHeadSeconds;
        videoSpool = new DiskSpooler("video", diskHistory);
        audioSpool = new DiskSpooler("audio", diskHistory);
        videoRing = new RingBuffer(LinuxVideoPipeline.RamHeadSeconds, isVideo: true) { OnEvicted = videoSpool.Evict };
        audioRing = new RingBuffer(LinuxVideoPipeline.RamHeadSeconds, isVideo: false) { OnEvicted = audioSpool.Evict };
        videoHistory = new LinuxVideoHistory(videoRing, videoSpool);
        var exitCode = 0;

        try
        {
            // The shared notification pipeline, installed before anything can fire an export or an
            // update flow: one presenter for the whole run, one overlay card for everything it
            // announces. Unset (and its window torn down) in Dispose.
            presenter = new LinuxNotificationPresenter(() => config);
            NotificationCenter.SetPresenter(presenter);
            if (config.Problem is { } problem)
                NotificationCenter.Info("Clippy settings", problem);

            // The tray FIRST: the icon is the one promise the process must always keep, portal or
            // no portal. Exports against a not-yet-started video pipeline answer "nothing to
            // export yet" until the capture wakes up.
            hotkeys = new LinuxHotkeyService(HandleTrigger, config);
            hotkeys.Start();

            if (options.Tray)
            {
                tray = new LinuxTrayIcon(this);
                tray.Start();
            }

            StartVideo();

            if (options.WithAudio)
            {
                lock (audioRestartGate)
                {
                    // The tray is up by now, and a click there may have been faster.
                    if (audio is null)
                        StartAudio();
                }
            }

            if (options.Duration is { } timeout)
            {
                durationTimer = new Timer(_ => Stop($"--record {timeout.TotalSeconds:F0}s elapsed"),
                    null, timeout, Timeout.InfiniteTimeSpan);
            }

            // --export-at exports while the recording is still running, same as on Windows.
            if (options.ExportAt is { } at)
            {
                midExportTimer = new Timer(_ => HandleTrigger((options.ExportDuration ?? 10) <= config.ShortClipSeconds
                        ? LinuxHotkeyService.Trigger.Short
                        : LinuxHotkeyService.Trigger.Long),
                    null, TimeSpan.FromSeconds(at), Timeout.InfiniteTimeSpan);
            }

            memoryTrimTimer = new Timer(_ => BackgroundMemoryTrim(),
                null, TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(2));

            stopped.Wait();
            Console.WriteLine("Recording stopped.");

            audio?.PrintSampleAccounting();

            // With an explicit --record N the file IS the point of the run; the infinite mode exits
            // without saving, exactly like the Windows tray path, because every save there was an
            // explicit trigger.
            if (options.Duration is not null)
            {
                // From the first picture on: it is older than the timer above, and a clip that missed it
                // would only start at the next keyframe.
                if (ExportClip(stopwatch.Elapsed.TotalSeconds) is null)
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
    private void StartVideo(bool pickAgain = false)
    {
        // Enough for a silent handshake already under way. A picker holds the gate much longer, and
        // queueing up behind it would only show the user a second one.
        if (!Monitor.TryEnter(portalGate, TimeSpan.FromSeconds(5)))
        {
            Console.WriteLine("Video: the monitor picker is already open.");
            return;
        }
        try
        {
            // A picker that was closed while this one waited has settled the matter.
            if (pickAgain || videoRetry == VideoRetry.Portal)
                OpenPortalVideo(pickAgain);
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
    private void OpenPortalVideo(bool pickAgain)
    {
        LinuxPortal? opened = null;
        LinuxPortal.Session session;
        try
        {
            opened = LinuxPortal.Create(PortalTokenPath);
            session = opened.StartSession(pickAgain);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Video: the portal session failed ({ex.Message}).");
            opened?.Dispose();
            lock (videoRestartGate)
            {
                if (disposed || sessionFd is not null)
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
            if (disposed)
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
        video?.Dispose();
        video = null;
        portal?.Dispose();
        portal = null;
        if (sessionFd is { } fd)
            LinuxDbus.close(fd);
        sessionFd = null;
    }

    /// <summary>
    /// One attempt after a pause of 3, 6, 12 ... 60 s, if there is anything left to try. The next one
    /// is only scheduled when this one has ended, so a slow portal cannot collect waiting callbacks.
    /// The pause starts over once the capture has held for five minutes. Under videoRestartGate.
    /// </summary>
    private void ScheduleVideoRetry()
    {
        if (disposed)
            return;
        videoRetryTimer?.Dispose();
        videoRetryTimer = null;

        if (videoRetry == VideoRetry.Nothing || (videoRetry == VideoRetry.DisplayOnly && (video is not null || OnWayland)))
        {
            if (video is null)
            {
                Console.WriteLine("Video: recording continues without video until 'Select Screen' or a restart.");
                noVideoReason = "Choose a screen in the tray: Select Screen";
                NotificationCenter.NotRecording(noVideoReason);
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
            if (videoRetries == 3)
                NotificationCenter.NotRecording("The screen capture does not start, still trying");
        }
        var delay = TimeSpan.FromSeconds(Math.Min(60, 3 << Math.Min(videoRetries++, 5)));
        videoRetryTimer = new Timer(_ => RetryVideo(), null, delay, Timeout.InfiniteTimeSpan);
    }

    private void RetryVideo()
    {
        try
        {
            // The desktop refuses to be recorded behind its lock screen. Asked every few seconds without
            // a longer and longer pause, the recording is back right after the unlock.
            var locked = LinuxPortal.IsScreenLocked();
            lock (videoRestartGate)
            {
                if (disposed || stopped.IsSet)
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
            StartVideo();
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
                if (!disposed && video == lost)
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
                if (disposed || portal != watched)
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
                if (disposed || portal != watched)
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
        if (OnWayland)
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
        if (stopped.IsSet)
            return; // the tray's thread, while the recorder is leaving
        audio = new LinuxAudioPipeline(stopwatch);
        // The microphone rides on the same track, and only when the config asks for it.
        if (!audio.Start(config.AudioDevice, config.RecordMicrophone ? config.MicrophoneDevice : null, logsDirectory, audioRing!))
            Console.WriteLine("Audio: recording goes on without sound until the capture starts.");
    }

    private void OnCancel(object? sender, ConsoleCancelEventArgs eventArgs)
    {
        eventArgs.Cancel = true;
        Stop("Ctrl+C received");
    }

    private void Stop(string reason)
    {
        Console.WriteLine($"Stopping: {reason}.");
        stopped.Set();
    }

    /// <summary>
    /// The single entry point every trigger funnels into. The IPC path needs the saved file's path
    /// back (the CLI prints it), so the export runs on the caller's thread under the export gate;
    /// evdev and signal threads get the same treatment and simply drop the return value. A request
    /// that arrives from somewhere else while an export is running is refused, never queued: a queue
    /// would silently turn ten key presses into ten delayed exports of the same window.
    /// </summary>
    private string HandleTrigger(LinuxHotkeyService.Trigger trigger)
    {
        if (trigger == LinuxHotkeyService.Trigger.Stop)
        {
            Stop("the IPC socket asked for it");
            return "OK stopping";
        }

        return RunExport(trigger == LinuxHotkeyService.Trigger.Short ? config.ShortClipSeconds : config.LongClipSeconds);
    }

    /// <summary>
    /// One export under the export gate, answered as "OK path" or "ERR reason". Nothing may escape
    /// it: the X11, evdev, portal and timer triggers run on plain threads, where a full disk or a
    /// vanished clips folder would otherwise end the recorder along with the replay it holds.
    /// </summary>
    private string RunExport(double seconds)
    {
        lock (exportGate)
        {
            if (exporting)
            {
                NotSaved("Another clip is being saved");
                return "ERR busy: an export is already running";
            }
            exporting = true;
        }

        // An update that is about to replace this process waits for the slot and then keeps it.
        UpdateService.ExportSlot.Wait();
        try
        {
            var path = ExportClip(seconds);
            return path is null ? "ERR export failed, see the console" : $"OK {path}";
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Export failed: {ex.GetType().Name}: {ex.Message}");
            ReleaseExportMemory();
            NotificationCenter.ClipNotSaved(ex.Message);
            return $"ERR export failed: {ex.Message.ReplaceLineEndings(" ")}";
        }
        finally
        {
            UpdateService.ExportSlot.Release();
            lock (exportGate)
                exporting = false;
        }
    }

    /// <summary>A refusal the player gets to see: a hotkey that does nothing looks like a saved clip.</summary>
    private static string? NotSaved(string reason)
    {
        NotificationCenter.ClipNotSaved(reason);
        return null;
    }

    /// <summary>
    /// Writes the last <paramref name="durationSeconds"/> still held in the rings to an MP4 file.
    /// Step-for-step the ScreenCapture.ExportClip algorithm: staleness, free space, hybrid slices,
    /// keyframe snap, one shared zero, silence padding, Mp4Writer, notifications, quota.
    /// </summary>
    public string? ExportClip(double durationSeconds)
    {
        if (video is not { Sps: not null, Pps: not null } || videoRing is null || videoHistory is null)
        {
            Console.WriteLine("Export: nothing to export yet (recorder not started or no SPS/PPS seen).");
            return NotSaved(video is null ? noVideoReason : "Recording has not started yet");
        }

        // Snapshot the clock first, then both slices. Slice copies, so the packets stay valid even
        // though the drain threads keep pushing while this runs.
        var to = stopwatch.Elapsed.TotalSeconds;
        var from = to - durationSeconds;

        // A capture that has not produced a frame for this long is broken; exporting its ring would
        // hand the user a plausible-looking but stale clip.
        if (videoRing is { Count: > 0 })
        {
            var staleFor = to - videoRing.NewestSeconds;
            if (staleFor > MaxCaptureStalenessSeconds)
            {
                Console.WriteLine($"Export: capture pipeline FROZEN -- the newest frame is " +
                    $"{staleFor:F1}s old (limit {MaxCaptureStalenessSeconds:F0}s). " +
                    "Refusing to export stale frames; the encoder or the capture source has stopped.");
                return NotSaved("The screen capture has stopped");
            }
        }

        // The folder made at startup may have been deleted or unmounted since.
        Directory.CreateDirectory(outputDirectory);

        // A 3-minute clip is a few hundred MB, and a half-written mp4 is worse than no clip.
        try
        {
            // Asked about the folder itself: the root says nothing about a home or a media mount.
            var free = new DriveInfo(Path.GetFullPath(outputDirectory)).AvailableFreeSpace;
            if (free < MinFreeSpaceBytes)
            {
                Console.WriteLine($"Export: not enough free space for {outputDirectory} -- " +
                    $"{free / 1048576:F0} MB available, " +
                    $"{MinFreeSpaceBytes / 1048576:F0} MB required. Clip not written.");
                return NotSaved($"Only {free / 1048576:F0} MB free for the clips folder");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // If the free-space check itself cannot run, do not block a working export over it.
            Console.WriteLine($"Export: free-space check skipped ({ex.GetType().Name}: {ex.Message}).");
        }

        // The packets and the pipeline whose parameter sets describe them are taken together: a codec
        // switch in between would leave a clip whose header belongs to a different stream.
        List<StoredPacket> videoPackets;
        LinuxVideoPipeline pipeline;
        byte[] sps, pps;
        byte[]? vps;
        lock (videoHistory.Gate)
        {
            if (video is not { Sps: { } currentSps, Pps: { } currentPps } current)
            {
                Console.WriteLine("Export: the capture is being restarted, nothing to export yet.");
                return NotSaved("The screen capture is restarting");
            }
            (pipeline, sps, pps, vps) = (current, currentSps, currentPps, current.Vps);
            videoPackets = DiskSpooler.SliceHybrid(videoRing!, videoSpool, from, to);
        }
        var audioPackets = DiskSpooler.SliceHybrid(audioRing!, audioSpool, from, to);

        // An empty audio slice produces a VIDEO-ONLY mp4, not a refusal, exactly as on Windows.
        if (videoPackets.Count == 0)
        {
            Console.WriteLine("Export: video slice is empty, nothing to write.");
            ReleaseExportMemory();
            return NotSaved("Nothing has been recorded yet");
        }

        var audioMissing = audioPackets.Count == 0;
        Console.WriteLine($"Export: video slice {videoPackets.Count} pkts, " +
            $"clock [{videoPackets[0].CaptureClockSeconds:F3} .. {videoPackets[^1].CaptureClockSeconds:F3}] s, " +
            $"first is keyframe: {(videoPackets[0].IsKeyframe ? "True" : "False")}");
        if (audioMissing)
            Console.WriteLine("Export: no audio in range; writing a VIDEO-ONLY clip on purpose.");
        else
            Console.WriteLine($"Export: audio slice {audioPackets.Count} pkts, " +
                $"clock [{audioPackets[0].CaptureClockSeconds:F3} .. {audioPackets[^1].CaptureClockSeconds:F3}] s");

        // KNOWN AND EXPECTED: the clip advances to the first keyframe at or after the requested
        // start, because a slice beginning on a P/B frame decodes as garbage until the next I-frame.
        var start = videoPackets.FindIndex(p => p.IsKeyframe);
        if (start < 0)
        {
            Console.WriteLine("Export: no keyframe in the requested window, refusing to write.");
            ReleaseExportMemory();
            return NotSaved("Nothing has been recorded yet");
        }

        var writer = new Mp4Writer();
        writer.SetParameterSets(sps, pps, vps);
        writer.SetDimensions(pipeline.Width, pipeline.Height);

        // The encoder tells us which NAL classification applies: a VPS exists exactly when HEVC.
        var hevc = vps is not null;

        var videoTimes = new List<double>();
        foreach (var packet in videoPackets.Skip(start))
        {
            if (!IsPictureNal(packet.Span, hevc))
                continue;
            videoTimes.Add(packet.CaptureClockSeconds);
        }

        var alignment = TrackAligner.Align(videoTimes, audioPackets.Select(p => p.CaptureClockSeconds).ToList());
        Console.WriteLine($"[align] t0 (shared zero) = {alignment.Zero:F3} s, video {alignment.VideoTimes.Count} pictures, " +
            $"audio {alignment.AudioTimes.Count} frames, lead-in {alignment.AudioLeadIn * 1000:F0} ms");

        // One MP4 sample per access unit: the non-VCL NALs that PRECEDE a VCL belong to it.
        var pending = new List<ReadOnlyMemory<byte>>();
        var timeIndex = 0;
        foreach (var packet in videoPackets.Skip(start))
        {
            var isVcl = IsPictureNal(packet.Span, hevc);
            pending.Add(packet.Data.AsMemory(0, packet.Length));

            if (isVcl && timeIndex < alignment.VideoTimes.Count)
            {
                writer.AddVideoSample(pending, alignment.VideoTimes[timeIndex++], packet.IsKeyframe);
                pending.Clear();
            }
            else if (isVcl)
            {
                pending.Clear();
            }
        }

        // The clip's zero is ALWAYS the video keyframe: audio recorded before it is DROPPED, and
        // silence is inserted only when the first surviving audio packet is still after it.
        var t0 = alignment.Zero;
        var finalAudio = new List<byte[]>();
        var finalAudioTimes = new List<double>();
        var droppedAudioPackets = 0;
        foreach (var packet in audioPackets)
        {
            var relative = packet.CaptureClockSeconds - t0;
            if (relative < 0)
            {
                droppedAudioPackets++;
                continue;
            }

            finalAudio.Add(packet.Span.ToArray());
            finalAudioTimes.Add(relative);
        }

        var leadIn = finalAudioTimes.Count > 0 ? finalAudioTimes[0] : 0.0;
        Console.WriteLine($"Export: t0 = video keyframe at {t0:F3}s; dropped {droppedAudioPackets} " +
            $"audio packets recorded before it; first surviving audio at {leadIn * 1000:F1} ms");

        if (leadIn > 0.0005 && finalAudio.Count > 0)
        {
            // The canonical silent stereo AAC-LC raw block; a zeroed payload would be invalid AAC.
            const int headerLength = 7;
            byte[] silentPayload = [0x21, 0x10, 0x04, 0x60, 0x8C, 0x1C];
            var silentFrame = new byte[headerLength + silentPayload.Length];
            finalAudio[0].AsSpan(0, headerLength).CopyTo(silentFrame);
            silentPayload.CopyTo(silentFrame, headerLength);
            var secondsPerFrame = 1024.0 / 48000.0;
            var frames = (int)Math.Ceiling(leadIn / secondsPerFrame);
            Console.WriteLine($"Export: padding audio head with {leadIn * 1000:F0} ms of silence " +
                $"({frames} AAC frames) so both tracks start at the same instant");

            for (var k = 0; k < frames; k++)
                writer.AddAudioSample(silentFrame, k * secondsPerFrame);
        }

        for (var i = 0; i < finalAudio.Count; i++)
            writer.AddAudioSample(finalAudio[i], finalAudioTimes[i]);

        var path = PlatformClipPath.ClipPath(outputDirectory, DateTime.Now);
        try
        {
            writer.BuildToFile(path);
        }
        catch
        {
            // ClipPath only hands out free names, so whatever is there now is the half this export
            // managed to write: unplayable, and counted against the clips quota if it stayed.
            try { File.Delete(path); } catch (Exception) { /* the error that matters is on its way */ }
            throw;
        }
        Console.WriteLine($"Export: wrote {path} ({writer.SampleCount} samples)");

        var clipSeconds = ActualClipSeconds(alignment);

        // The heap keeps a whole clip's worth of buffers until the next collection otherwise; the
        // Windows path pays the same once-per-export pause, and malloc_trim is glibc's half of the
        // working-set trim EmptyWorkingSet does there.
        ReleaseExportMemory();

        try
        {
            // Only after the bytes are on disk: a sound before this point would promise a clip that
            // does not exist yet.
            if (config.PlaySoundNotification)
                LinuxNotifications.PlayExportSaved(config.CustomSoundPath, Path.GetTempPath());

            // The card says what the player actually wants to know -- length and disk cost -- through
            // the shared pipeline: the same words and the same card as on Windows.
            NotificationCenter.ClipSaved(clipSeconds, FileMegabytes(path));

            // After the file exists, not before: a quota check that ran first could delete the clip
            // this export is about to write.
            ClipsQuota.Enforce(outputDirectory, config.MaxClipsFolderSizeGB);
        }
        catch (Exception ex)
        {
            // The clip is saved whatever happens here, so the trigger is still answered with its path.
            Console.WriteLine($"Export: the clip is saved, but a step after it failed ({ex.GetType().Name}: {ex.Message}).");
        }

        return path;
    }

    /// <summary>Same NAL classification as ScreenCapture: pictures end an access unit, everything else rides along.</summary>
    private static bool IsPictureNal(ReadOnlySpan<byte> nal, bool hevc)
    {
        if (nal.Length < 2)
            return false;
        return hevc ? HevcNal.IsVcl(HevcNal.Type(nal)) : (nal[0] & 0x1F) is >= 1 and <= 5;
    }

    /// <summary>The clip's real length: last sample time plus one frame interval, video track winning.</summary>
    private static double ActualClipSeconds(TrackAlignment alignment)
    {
        var videoEnd = 0.0;
        if (alignment.VideoTimes.Count > 0)
        {
            var last = alignment.VideoTimes[^1];
            var frame = alignment.VideoTimes.Count > 1
                ? (alignment.VideoTimes[^1] - alignment.VideoTimes[0]) / (alignment.VideoTimes.Count - 1)
                : 1.0 / 25.0;
            videoEnd = last + (frame > 0 ? frame : 1.0 / 25.0);
        }

        var audioEnd = alignment.AudioTimes.Count > 0
            ? alignment.AudioTimes[^1] + 1024.0 / 48000.0
            : 0.0;

        return Math.Max(videoEnd, audioEnd);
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
    /// Hands back everything an export allocated, on every path out of it. GC.Collect is the same
    /// call the Windows path makes; malloc_trim returns the freed pages to the OS, which is the
    /// half EmptyWorkingSet does on Windows.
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
        if (!Monitor.TryEnter(exportGate))
            return;
        try
        {
            if (exporting)
                return;
            PacketBufferPool.Trim();
            GC.Collect(1, GCCollectionMode.Optimized, blocking: false);
            malloc_trim(0);
        }
        catch
        {
        }
        finally
        {
            Monitor.Exit(exportGate);
        }
    }

    [LibraryImport("libc", SetLastError = true)]
    private static partial int malloc_trim(nuint pad);

    // --- LinuxTrayIcon.IHost ---

    ClippyConfig LinuxTrayIcon.IHost.Config => config;

    string LinuxTrayIcon.IHost.ClipsFolder => outputDirectory;

    string LinuxTrayIcon.IHost.LogsFolder => logsDirectory;

    string LinuxTrayIcon.IHost.ConfigPath => ClippyConfig.Path;

    string LinuxTrayIcon.IHost.SaveClip(bool shortClip)
    {
        var answer = RunExport(shortClip ? config.ShortClipSeconds : config.LongClipSeconds);
        return answer.StartsWith("OK ", StringComparison.Ordinal) ? answer[3..] : "";
    }

    /// <summary>
    /// Hot-swaps the captured audio device. The pipeline restarts in place against the same ring,
    /// so the audio timeline continues on the shared clock and clips cut across the switch stay
    /// in sync; the old pipeline's final frames are flushed by its Dispose.
    /// </summary>
    void LinuxTrayIcon.IHost.SetAudioDevice(string device)
    {
        Console.WriteLine($"Audio: switching to '{device}'.");
        lock (audioRestartGate)
        {
            audio?.Dispose();
            audio = null;
            config.AudioDevice = device;
            StartAudio();
        }
    }

    /// <summary>The audio restart gate, shared by the device switch and the microphone toggle.</summary>
    private readonly object audioRestartGate = new();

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
                return;
            }
            Console.WriteLine($"Video: restarted [{(config.UseHevc ? "HEVC" : "H.264")}] at {bitrateMbps} Mbit/s " +
                $"[{config.VideoEncoder}].");
        }
    }

    private (int BitrateMbps, bool Hevc, string Encoder) CurrentEncoding =>
        (config.VideoBitrateMbps, config.UseHevc, config.VideoEncoder.ToLowerInvariant());

    /// <summary>The settings the current pipeline was started with.</summary>
    private (int BitrateMbps, bool Hevc, string Encoder) runningEncoding;

    /// <summary>One portal handshake at a time. Taken before videoRestartGate, never while holding it.</summary>
    private readonly object portalGate = new();

    /// <summary>Guards the capture and everything below. Never held while the portal waits for the user.</summary>
    private readonly object videoRestartGate = new();
    private bool disposed;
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

        var sinks = LinuxAudioPipeline.ListSinks();
        if (sinks.Count == 0)
            return sinks; // a failed probe is not cached: the next menu open retries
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
    void LinuxTrayIcon.IHost.SelectScreen()
    {
        try
        {
            lock (videoRestartGate)
            {
                // An explicit wish is worth a fresh start.
                sessionsWithoutPipeline = 0;
                videoRetries = 0;
                videoRetry = VideoRetry.Portal;
            }
            StartVideo(pickAgain: true);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Video: selecting a screen failed ({ex.Message}).");
        }
    }

    /// <summary>
    /// Rebuilds the audio pipeline in place against the CURRENT config (RecordMicrophone,
    /// MicrophoneDevice, AudioDevice): the ring and the shared clock survive the swap, so a clip
    /// cut across the switch stays in sync -- the same hot-swap the audio device menu uses.
    /// </summary>
    void LinuxTrayIcon.IHost.RestartAudio()
    {
        lock (audioRestartGate)
        {
            audio?.Dispose();
            audio = null;
            StartAudio();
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
        if (mics.Count == 0)
            return mics; // a failed probe is not cached: the next menu open retries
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
        if (hotkeys is null)
        {
            Console.WriteLine("Settings: no hotkey service to rebind; takes effect next session.");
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
            audio?.Dispose();
            audio = null;
        }
        video?.Dispose(); // outside the gate: this is what cuts short a start that is holding it
        lock (videoRestartGate)
        {
            disposed = true;
            videoRetryTimer?.Dispose();
            videoRetryTimer = null;
            CloseSession();
        }
        durationTimer?.Dispose();
        midExportTimer?.Dispose();
        memoryTrimTimer?.Dispose();
        memoryTrimTimer = null;
        videoSpool?.Dispose();
        videoSpool = null;
        audioSpool?.Dispose();
        audioSpool = null;
        stopped.Dispose();
    }
}
#endif
