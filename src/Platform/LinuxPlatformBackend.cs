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
            $"{LinuxVideoPipeline.RamHeadSeconds:F0}s RAM head + disk spool to {DiskSpooler.ReplayHistorySeconds(config):F0}s total.");
        Console.WriteLine("Nothing is written until an export happens (--save-short saves " +
            $"{config.ShortClipSeconds:F0} s, --save-long saves {config.LongClipSeconds:F0} s).");

        Console.CancelKeyPress += OnCancel;

        // Tier 2 first: the rings need their eviction sink at construction time, because the very
        // first trim can happen on the very first push. Identical wiring to ScreenCapture.
        Func<double> diskHistory = () => DiskSpooler.ReplayHistorySeconds(config) - LinuxVideoPipeline.RamHeadSeconds;
        videoSpool = new DiskSpooler("video", diskHistory);
        audioSpool = new DiskSpooler("audio", diskHistory);
        videoRing = new RingBuffer(LinuxVideoPipeline.RamHeadSeconds, isVideo: true) { OnEvicted = videoSpool.Evict };
        audioRing = new RingBuffer(LinuxVideoPipeline.RamHeadSeconds, isVideo: false) { OnEvicted = audioSpool.Evict };
        videoHistory = new LinuxVideoHistory(videoRing, videoSpool);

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

            if (options.WithAudio && !StartAudio())
                Console.WriteLine("Audio: recording continues without sound.");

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

            // Let the drains hand over what ffmpeg already emitted before any final export slices.
            video?.WaitForDrain(TimeSpan.FromSeconds(3));
            audio?.WaitForDrain(TimeSpan.FromSeconds(3));
            audio?.PrintSampleAccounting();

            // With an explicit --record N the file IS the point of the run; the infinite mode exits
            // without saving, exactly like the Windows tray path, because every save there was an
            // explicit trigger.
            if (options.Duration is { } requested)
            {
                ExportClip(requested.TotalSeconds);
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
        return 0;
    }

    private enum VideoStart
    {
        Started,
        /// <summary>The answer was no, and it stands until "Select Screen" or a restart.</summary>
        Cancelled,
        /// <summary>Worth another attempt later.</summary>
        Failed,
    }

    private static string PortalTokenPath => Path.Combine(AppContext.BaseDirectory, "portal_token.txt");

    /// <summary>
    /// Opens the portal capture, with a retry in the background when that fails. A failure on the
    /// first second after boot -- before the portal has finished waking -- is the normal case for an
    /// autostarted recorder, not an error to die on: the X display is captured directly meanwhile,
    /// and the portal takes over when it answers. Only the USER ends the retrying, by dismissing the
    /// monitor picker.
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
        VideoStart result;
        try
        {
            result = OpenPortalVideo(pickAgain);
        }
        finally
        {
            Monitor.Exit(portalGate);
        }

        lock (videoRestartGate)
        {
            if (result == VideoStart.Failed && sessionFd is null)
                ScheduleVideoRetry();
        }
    }

    /// <summary>
    /// The handshake, which can wait on the user for a minute, runs beside whatever is recording
    /// now. That is replaced only once the new session is there, so a dismissed picker or a portal
    /// that is still down costs nothing.
    /// </summary>
    private VideoStart OpenPortalVideo(bool pickAgain)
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
                if (disposed)
                    return VideoStart.Cancelled;
                if (sessionDead)
                    CloseSession();

                var closed = ex as LinuxPortal.PickerClosedException;
                if (video is null)
                {
                    // Dismissing the picker means "do not record my screen", so nothing else is
                    // captured in its place. An unanswered one means nobody was there.
                    if (closed is { Dismissed: true })
                        Console.WriteLine("Video: recording continues without video until 'Select Screen' or a restart.");
                    else
                        StartDirectVideo();
                }
                return closed is null ? VideoStart.Failed : VideoStart.Cancelled;
            }
        }

        lock (videoRestartGate)
        {
            if (disposed)
            {
                opened.Dispose();
                LinuxDbus.close(session.PipeWireFd);
                return VideoStart.Cancelled;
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
                return VideoStart.Started;
            }

            CloseSession();
            StartDirectVideo();
            // Every further attempt interrupts the direct capture, so a machine that cannot encode
            // the portal's stream at all is left alone after a few.
            if (++sessionsWithoutPipeline < 3)
                return VideoStart.Failed;
            Console.WriteLine("Video: the portal's stream cannot be recorded here; staying with the X display.");
            return VideoStart.Cancelled;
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
        sessionDead = false;
    }

    /// <summary>
    /// One attempt after a pause of 3, 6, 12 ... 60 s. The next one is only scheduled when this one
    /// has ended, so a slow portal cannot collect waiting callbacks. The pause starts over once the
    /// capture has held for five minutes. Under videoRestartGate.
    /// </summary>
    private void ScheduleVideoRetry()
    {
        if (disposed)
            return;
        if (Environment.TickCount64 - lastVideoStart > 5 * 60_000 && lastVideoStart != 0)
        {
            videoRetries = 0;
            lastVideoStart = 0;
        }
        var delay = TimeSpan.FromSeconds(Math.Min(60, 3 << Math.Min(videoRetries++, 5)));
        videoRetryTimer?.Dispose();
        videoRetryTimer = new Timer(_ => RetryVideo(), null, delay, Timeout.InfiniteTimeSpan);
    }

    private void RetryVideo()
    {
        try
        {
            lock (videoRestartGate)
            {
                if (disposed || stopped.IsSet || (sessionFd is not null && !sessionDead))
                    return;
            }
            StartVideo();
            lock (videoRestartGate)
            {
                if (sessionFd is not null && !sessionDead)
                    Console.WriteLine("Video: the portal answered; its screen capture is running.");
            }
        }
        catch (Exception ex)
        {
            // Nothing may escape a timer callback: it would end the process.
            Console.WriteLine($"Video: the capture retry failed ({ex.Message}).");
        }
    }

    /// <summary>
    /// PipeWire or the compositor was restarted under the capture. With a restore token the portal
    /// opens a new session without asking. Without one it would show the picker out of nowhere, over
    /// whatever the user is doing, so that is left to them. Runs on a pipeline thread, which
    /// videoRestartGate must not wait for, hence the hand-over.
    /// </summary>
    private void OnSessionLost(LinuxVideoPipeline lost) => ThreadPool.QueueUserWorkItem(_ =>
    {
        try
        {
            lock (videoRestartGate)
            {
                if (disposed || video != lost)
                    return;
                if (LinuxPortal.HasRestoreToken(PortalTokenPath))
                {
                    sessionDead = true;
                    ScheduleVideoRetry();
                    return;
                }
                CloseSession();
                Console.WriteLine("Video: the portal would have to ask for the monitor again; use 'Select Screen' to record it.");
                StartDirectVideo();
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Video: could not replace the lost portal session ({ex.Message}).");
        }
    });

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
    /// pipeline (ximagesrc, then ffmpeg x11grab). False only when even that refused.
    /// </summary>
    private bool StartDirectVideo()
    {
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

    private bool StartAudio()
    {
        audio = new LinuxAudioPipeline(stopwatch);
        var monitor = LinuxAudioPipeline.ResolveMonitorSource(config.AudioDevice);
        // The microphone rides on the same track only when the config asks for it, and the
        // pipeline itself rolls back to system-sound-only when the mic will not open.
        var mic = config.RecordMicrophone
            ? LinuxAudioPipeline.ResolveMicSource(config.MicrophoneDevice)
            : null;
        if (config.RecordMicrophone && mic is null)
            Console.WriteLine("Audio: RecordMicrophone is on, but no usable microphone was found; recording the system sound only.");
        if (!audio.Start(monitor, mic, logsDirectory, audioRing!))
        {
            audio.Dispose();
            audio = null;
            return false;
        }
        return true;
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
    /// that arrives while an export is running is refused, never queued -- the Windows hotkey
    /// worker behaves the same way, and a queue would silently turn ten key presses into ten
    /// delayed exports of the same window.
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
                return "ERR busy: an export is already running";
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
            return NotSaved("Recording has not started yet");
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

        var (captured, accessUnits) = pipeline.TimingCounts;
        Console.WriteLine($"Export: access units in {captured}, pushed {accessUnits} (1:1 on Linux by construction).");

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

            var direct = sessionFd is null && video is not null;
            video?.Dispose();
            video = null;

            if (!direct && sessionFd is null)
            {
                Console.WriteLine("Video: settings saved; they apply when the capture starts.");
                return;
            }

            if (direct ? !StartDirectVideo() : !StartSessionVideo())
            {
                Console.WriteLine("Video: the restarted pipeline failed; recording continues without video.");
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
    private bool sessionDead; // the session is still open here, but its stream will not come back
    private int videoRetries;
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
            sessionsWithoutPipeline = 0; // an explicit wish is worth a fresh start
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
        audio?.Dispose();
        audio = null;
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
