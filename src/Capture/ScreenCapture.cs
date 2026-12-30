using System.Diagnostics;
using System.Runtime.InteropServices;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Clippy;

internal sealed partial class ScreenCapture : IDisposable
{
    private const int FrameSaveInterval = 30;

    // Two to capture into, and one that HoldFrame keeps back for the keep-alive.
    private const int FramePoolBufferCount = 3;

    private readonly object sync = new();

    // A driver reset replaces the device, which is null only before the first attempt to record, and a
    // lost display replaces the rest. The capture trio is null while there is nothing to capture.
    private ID3D11Device? d3d11Device;
    private ID3D11DeviceContext? d3d11Context;
    private IDirect3DDevice? direct3DDevice;
    private GraphicsCaptureItem? item;
    private Direct3D11CaptureFramePool? framePool;
    private GraphicsCaptureSession? session;
    private readonly string outputDirectory;

    /// <summary>True when the clips folder comes from the settings and so can change while recording.</summary>
    private bool followsConfigFolder;

    private string ClipsDirectory => followsConfigFolder ? config.ResolveOutputFolder() : outputDirectory;

    /// <summary>Debug artifacts live apart from the clips, and are rotated on startup.</summary>
    private readonly string logsDirectory;
    private readonly ClippyConfig config;

    /// <summary>The settings this recorder was started with, for the tray menu to reuse.</summary>
    public ClippyConfig Config => config;
    private readonly ManualResetEventSlim stopped = new(false);
    private readonly Stopwatch stopwatch = Stopwatch.StartNew();

    // ONE hardware zero for both tracks, taken at construction, before WGC and WASAPI exist.
    //
    // The Stopwatch origin used to be re-derived lazily at first use, long after the D3D and audio
    // devices had been created, so the "zero" sat hundreds of milliseconds away from when the
    // recording actually began, and that entire delay was folded into every timestamp. Both tracks
    // now subtract this single value from their own native clocks -- the video from the compositor's
    // SystemRelativeTime, the audio from WASAPI's qpcPosition -- so they share one physical instant
    // and no C# dispatch delay can leak into either.
    private readonly double masterZeroSeconds =
        System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;

    /// <summary>
    /// Null for --capture, which encodes nothing. No file is ever written here: the folder is where the
    /// clips go, and the name is what the logs of the ffmpeg encoders are called after.
    /// </summary>
    private string? videoPath;

    /// <summary>The tray, when one was created, so Capture can wire up the live hotkey rebind.</summary>
    public TrayIcon? tray;
    private string? videoEncoder;
    private bool withAudio;

    // Audio startup and teardown are serialized independently of frame delivery.
    private volatile AudioCapture? audio;
    private volatile IAudioEncoder? audioEncoder;
    private volatile IAudioEncoder? microphoneEncoder;
    private readonly bool separateAudio;
    private volatile bool microphoneTrack;
    private string? microphoneProblem;

    /// <summary>
    /// Retargets the live loopback to another render endpoint, from the tray's Audio Device menu.
    /// While there is none, the choice simply joins the config that the recorder reads when it opens
    /// the device.
    /// </summary>
    public void SwitchAudioDevice(string deviceIdOrName) => audio?.SwitchDevice(deviceIdOrName);

    /// <summary>The same for the microphone and for leaving Discord out.</summary>
    public void ApplyAudioSettings()
    {
        if (separateAudio && microphoneTrack != config.RecordMicrophone)
        {
            // A track layout change retires the replay. Stop a disabled microphone immediately.
            if (!config.RecordMicrophone) audio?.ApplySettings(config);
            RestartSource();
            return;
        }
        audio?.ApplySettings(config);
    }

    /// <summary>
    /// The --updated announcement: the summary of what changed travels in the marker file the
    /// apply wrote before the restart; a missing one degrades to the generic card.
    /// </summary>
    private static void AnnounceUpdateCompleted() =>
        NotificationCenter.UpdateCompletedFromMarker(UpdateService.CurrentVersion);

    /// <summary>
    /// Writes the last <paramref name="durationSeconds"/> still held in the rings to an MP4 file.
    /// The caller holds <see cref="UpdateService.ExportSlot"/>. A pause can retire this replay while
    /// it is being sliced. Once validated, the snapshot owns or borrows every byte through publication.
    /// </summary>
    /// <param name="endSeconds">Where the clip ends on the capture clock; now, when it is not given.</param>
    private string? ExportClip(double durationSeconds, double? endSeconds, int requested)
    {
        // One encoder for the whole export. A resolution change or a driver reset replaces the field
        // while this runs, and a clip needs the parameter sets its own packets were encoded with.
        var source = encoder;
        var pictures = videoRing;
        var sound = audioRing;
        var pictureTail = videoSpool;
        var soundTail = audioSpool;
        var levels = audio;
        if (ExportRefusal(requested) is { } refusal)
            return Refuse(refusal);
        var soundIsDown = withAudio && !disposed && audioEncoder is not { Failed: false };
        if (pictures is null || sound is null || source?.Format is not { } format)
        {
            Console.WriteLine("Export: nothing to export yet (recorder not started or no picture encoded).");
            return Refuse(problem ?? NotStarted);
        }

        // Both tracks stay valid through publication while capture continues.
        var to = endSeconds ?? stopwatch.Elapsed.TotalSeconds;
        var from = to - durationSeconds;

        // STALENESS. If the pipeline died -- ffmpeg exited, NVENC reset, the frame pool stalled --
        // the ring simply stops filling and still looks healthy. Without this check F9 happily cuts a
        // clip out of frozen frames and the user gets a video that plays but shows nothing new.
        if (pictures.LatestTimestamp is { } newest)
        {
            var staleFor = to - newest;
            if (staleFor > MaxCaptureStalenessSeconds)
            {
                Console.WriteLine($"Export: capture pipeline FROZEN -- the newest frame is " +
                    $"{staleFor:F1}s old (limit {MaxCaptureStalenessSeconds:F0}s). " +
                    "Refusing to export stale frames; the encoder or the capture source has stopped.");
                return Refuse(problem ?? $"No new picture for {staleFor:F0} seconds");
            }
        }

        var clipsDirectory = ClipsDirectory;
        if (ReplayProfile.Enabled) ExportMark("begin", durationSeconds);
        using var snapshot = ClipBuilder.SliceReplay(pictures, sound, pictureTail, soundTail, from, to);
        var videoPackets = snapshot.Video;
        var audioPackets = snapshot.Audio;
        if (ReplayProfile.Enabled) ExportMark("snapshot", durationSeconds);

        // The format may have changed twice during a disk read, ending up at the
        // original size with a snapshot from the intervening encoder.
        if (ExportRefusal(requested) is { } changed)
            return Refuse(changed);
        if (!ReferenceEquals(source, encoder))
        {
            Console.WriteLine("Export: the video pipeline restarted during the export; its packets do not match.");
            PacketBufferPool.Trim();
            return Refuse("The display changed, try again");
        }

        // An empty audio slice gives a clip without sound, not a refusal: loopback capture sometimes
        // delivers nothing at all, and throwing the video away as well would be the worse failure.
        var clip = ClipBuilder.Build(format, videoPackets, audioPackets, separateAudio ? snapshot.Microphone ?? [] : null);
        UpdateService.LogDiagnostic($"Export: video {videoPackets.Count} pkts, " +
            $"last frame from the screen {Math.Max(0, to - lastFrameTime.TotalSeconds):F1} s before the end, " +
            $"audio {audioPackets.Count} pkts behind {clip?.SilentFrames ?? 0} silent frames; " +
            (levels is null ? "audio capture is OFF" : levels.TakeLevelReport()));
        if (clip is null)
        {
            PacketBufferPool.Trim();
            return Refuse("Nothing has been recorded yet");
        }

        // The folder can be deleted, or changed in the tray, while the recorder runs.
        Directory.CreateDirectory(clipsDirectory);
        var path = PlatformClipPath.ClipPath(clipsDirectory, DateTime.Now);
        if (ReplayProfile.Enabled) ExportMark("mux", durationSeconds);
        clip.Writer.BuildToFile(path);
        snapshot.Dispose();
        if (ReplayProfile.Enabled)
        {
            ExportMark("file", durationSeconds);
            Console.WriteLine($"[snapshot] evictedBytes={snapshot.EvictedBytes}");
        }
        Console.WriteLine($"Export: wrote {path} ({clip.Writer.SampleCount} samples)");

        var clipSeconds = clip.Seconds;

        // Leave live capture pages resident.
        PacketBufferPool.Trim();
        if (ReplayProfile.Enabled) ExportMark("trim", durationSeconds);

        // Only after the bytes are on disk: a beep before this point would tell the player the clip
        // is safe when it is not.
        if (config.PlaySoundNotification)
        {
            ExportNotification.PlayExportSaved(config.CustomSoundPath);
            Console.WriteLine("Export: played the confirmation sound.");
        }

        // The card says what the player actually wants to know -- how long the clip is and what it
        // cost in disk -- not a technical path they would have to go and read off a file manager.
        // The shared pipeline routes it: overlay card, toast, or nothing per the config, and the
        // text is the same on Linux. A notification is never worth failing an export that already
        // wrote its bytes, and ClipSaved already never throws.
        // At the end of a --record run every encoder is closed, which says nothing about the sound.
        NotificationCenter.ClipSaved(clipSeconds, FileMegabytes(path),
            separateAudio ? withAudio && clip.Writer.AudioSampleRate == 0 : soundIsDown, durationSeconds);

        // After the file exists, not before: a quota check that ran first could delete the clip this
        // export is about to write, if the folder were already at the limit and this clip's name
        // happened to sort oldest.
        ClipsQuota.Enforce(clipsDirectory, config.MaxClipsFolderSizeGB);

        return path;
    }

    /// <summary>Megabytes actually on disk, so the toast reports a real size and not a bitrate guess.</summary>
    private static double FileMegabytes(string path)
    {
        try
        {
            return new FileInfo(path).Length / (1024.0 * 1024.0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The bytes are already written at this point, so a stat failure is cosmetic: report 0
            // rather than losing the notification over it.
            Console.WriteLine($"Export: could not read the clip size ({ex.GetType().Name}).");
            return 0;
        }
    }

    /// <summary>The --export-at timer. The hotkey thread takes the slot for its own exports.</summary>
    private void TimedExport(double? seconds = null)
    {
        var requested = generation;
        UpdateService.ExportSlot.Wait();
        try
        {
            GuardedExport(seconds ?? exportDurationSeconds ?? 10, requested: requested);
        }
        finally
        {
            UpdateService.ExportSlot.Release();
        }
    }

    /// <summary>
    /// Runs an export where an escaping exception would kill the process, or be logged where the player
    /// who pressed the key never looks. Null when there is no clip, as from <see cref="ExportClip"/>.
    /// </summary>
    private string? GuardedExport(double seconds, double? endSeconds = null, int? requested = null)
    {
        try
        {
            return ExportClip(seconds, endSeconds, requested ?? generation);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Export failed: {ex.GetType().Name}: {ex.Message}");
            CrashLog.Write($"EXPORT: {ex}");

            PacketBufferPool.Trim();
            return Refuse(ex.Message);
        }
    }

    /// <summary>
    /// Tells the player that there is no clip. With a sound, as a saved one has: over a game that has the
    /// screen to itself no card is seen. It comes first, because the first card can take seconds.
    /// </summary>
    private string? Refuse(string reason)
    {
        if (config.PlaySoundNotification)
            ExportNotification.PlayNotSaved();
        NotificationCenter.ClipNotSaved(reason);
        return null;
    }

    /// <summary>
    /// The video encoder, behind its interface. Everything downstream -- rings, timestamps, the
    /// aligner, the muxer -- depends on this abstraction and not on ffmpeg, which is what makes
    /// swapping the encoder a change that cannot reach the A/V alignment.
    /// </summary>
    private volatile IVideoEncoder? encoder;

    // Both streams share the replay budget in Only RAM. Hybrid gives each a disk tail.
    private RingBuffer? videoRing;
    private RingBuffer? audioRing;

    private DiskSpooler? videoSpool;
    private DiskSpooler? audioSpool;
    private int videoWidth;
    private int videoHeight;

    // Hybrid keeps the usual F8 clip and a keyframe margin in memory.
    private const double RamHeadSeconds = 32;

    // Phase 7 safety limits. A capture that has not produced a frame for this long is broken, and
    // exporting its ring would hand the user a plausible-looking but stale clip.
    private const double MaxCaptureStalenessSeconds = RecoveryBackoff.MaxStalenessSeconds;

    private void BackgroundMemoryTrim()
    {
        // An export cleans up after itself, and in the middle of one there is nothing to win.
        if (UpdateService.ExportSlot.CurrentCount == 0)
            return;
        PacketBufferPool.Trim();
        GC.Collect(1, GCCollectionMode.Optimized, blocking: false);
    }


    // Phase 6 hotkeys and the optional timed mid-recording export (the same call, different trigger).
    private bool hotkeysEnabled;
    private double? exportAtSeconds;
    private double? exportDurationSeconds;


    private TimeSpan lastFrameTime;
    private TimeSpan lastFpsLogTime;
    private int framesSinceFpsLog;
    // One slot under sync. A slow diagnostic reader can miss reports without
    // blocking frame delivery or building up a queue of messages.
    private (double Fps, double IntervalMs)? pendingFps;
    private int frameCount;
    private volatile bool disposed;

    // A high-refresh display delivers more than a replay clip needs. What is over activeFrameRate goes no further
    // than OnFrameArrivedCore: no GPU copy, no encode.
    private FrameLimiter limiter;
    private readonly FrameRepeater repeater;

    /// <summary>
    /// The most frames per second the encoder is ever given, and the rate NVENC is told.
    /// </summary>
    /// <remarks>
    /// NVENC grants every picture bitrate / fps bits, whatever the clock says: it has no VFR rate
    /// control. A declared rate below the delivered one therefore multiplies the bitrate by
    /// delivered/declared, so the only safe number to declare is the ceiling the limiter enforces.
    /// <para>
    /// It used to be measured over the first frames after startup. Windows.Graphics.Capture delivers
    /// a frame only when the screen changes, so a start at logon, on a still desktop, measured 1 fps
    /// and kept it for the whole session: a 6 Mbit/s setting then wrote 300 Mbit/s in a 60 fps game.
    /// </para>
    /// A screen slower than this would come out under the requested bitrate, with keyframes too small to be
    /// sharp. That is what <see cref="RepeatStillPicture"/> is for.
    /// </remarks>
    private readonly int activeFrameRate;
    private readonly string activeResolution;
    private D3D11Scaler? scaler;
    private bool scaledHeldFrame;

    /// <summary>
    /// Opens nothing, so that it cannot fail or take long: the tray icon, which is how Clippy says what is
    /// wrong and how it is closed, only comes after this.
    /// </summary>
    private ScreenCapture(string outputDirectory, ClippyConfig? config = null)
    {
        this.config = config ?? ClippyConfig.Load();
        activeStorage = this.config.BufferStorageMode;
        separateAudio = this.config.SeparateAudioTracks;
        activeBitrate = this.config.VideoBitrateMbps;
        activeHevc = this.config.UseHevc;
        // A pending tray choice must not affect a replacement encoder before Restart.
        activeFrameRate = this.config.VideoFrameRate;
        activeResolution = this.config.VideoResolution;
        limiter = new(1.0 / activeFrameRate);
        repeater = new(1.0 / activeFrameRate);
        this.outputDirectory = outputDirectory;
        logsDirectory = LogPaths.ResolveDirectory(this.config);
    }

    /// <summary>
    /// The logs go beside the clips, not inside them, and are rotated before anything writes: a user who
    /// leaves Clippy running for months should not have to know what a debug log is.
    /// </summary>
    private void PrepareFolders()
    {
        // Neither folder is worth not recording for. A drive that is missing now may be back when a clip
        // is saved, and the save creates the folder again, or says that it cannot.
        foreach (var directory in new[] { outputDirectory, logsDirectory })
        {
            try
            {
                Directory.CreateDirectory(directory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Report($"Recording: could not create the folder {directory} ({ex.Message}).");
            }
        }
        LogPaths.Rotate(logsDirectory);
    }

    /// <summary>Builds the frame pool and the session for a monitor. The caller starts the session.</summary>
    private void OpenCapture(GraphicsCaptureItem target)
    {
        item = target;
        framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
            direct3DDevice,
            DirectXPixelFormat.B8G8R8A8UIntNormalized,
            FramePoolBufferCount,
            item.Size);
        session = framePool.CreateCaptureSession(item);

        // Windows draws a yellow-green border around the captured item by default, which is exactly
        // the thing a screen recorder must not add to the user's desktop. IsBorderRequired lives on
        // IGraphicsCaptureSession3, which only Windows 11 has: on Windows 10 the CsWinRT projection
        // fails with InvalidCastException rather than a COMException, so that is in the filter too --
        // without it the whole recorder dies at startup on a perfectly supported Windows 10 machine.
        //
        // The border on Windows 10 is the system's own capture indicator: it is drawn over the
        // display by DWM and is NOT part of the captured frame (verified by dumping one), so
        // recordings are clean. There is no API to disable it below Windows 11 -- the only way out
        // is capturing through DXGI Desktop Duplication instead of WGC, which costs the composited
        // cursor and brings its own failure modes, so it is not worth it for an on-screen hint.
        try
        {
            session.IsBorderRequired = false;
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or InvalidOperationException or NotSupportedException)
        {
            if (Environment.OSVersion.Version.Build < 22000)
                Console.WriteLine("Capture: Windows 10 keeps its yellow capture indicator around the screen. " +
                    "It is not in the recording -- there is no API to hide it before Windows 11.");
            else
                Console.WriteLine($"Capture: could not remove the capture border " +
                    $"({ex.GetType().Name}: {ex.Message}). A highlighted edge will show around the screen.");
        }

        // Newer versions of Windows 11 leave at least 16 ms between two pictures unless told otherwise. That
        // is three refreshes of a 144 Hz screen, so 48 fps. Which pictures to take is up to the limiter.
        // Older versions have neither the property nor the wait.
        try
        {
            session.MinUpdateInterval = TimeSpan.FromMilliseconds(1);
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or InvalidOperationException or NotSupportedException)
        {
        }

        callbacks = new CaptureCallbacks(this);
        framePool.FrameArrived += callbacks.FrameArrived;
        item.Closed += callbacks.ItemClosed;
    }

    private void CloseCapture()
    {
        var events = callbacks;
        callbacks = null;
        using var pool = framePool;
        using var opened = session;
        using var frame = heldFrame;
        var target = item;
        (framePool, session, heldFrame, item) = (null, null, null, null);
        scaledHeldFrame = false;
        scaler?.ReleaseInputs();
        if (events is null) return;
        try
        {
            if (target is not null)
                target.Closed -= events.ItemClosed;
        }
        finally
        {
            if (pool is not null)
                pool.FrameArrived -= events.FrameArrived;
        }
    }

    public static int Run(TimeSpan? duration)
    {
        var outputDirectory = Path.Combine(Environment.CurrentDirectory, "clips");
        using var capture = new ScreenCapture(outputDirectory);
        return capture.Capture(duration);
    }

    /// <summary>Records into the replay rings; a clip is cut from them on request.</summary>
    public static int RunVideo(PlatformRecordingOptions options)
    {
        // Runs until it is quit from the tray, as opposed to --record.
        var untilExit = options.Tray && options.Duration is null;
        using var capture = new ScreenCapture(Path.GetDirectoryName(options.OutputPath)!, options.Config)
        {
            videoPath = options.OutputPath,
            videoEncoder = options.EncoderName,
            withAudio = options.WithAudio,
            hotkeysEnabled = !ReplayProfile.Isolated && options.Hotkeys,
            exportAtSeconds = options.ExportAt,
            exportDurationSeconds = options.ExportDuration,
            followsConfigFolder = untilExit,
        };

        // The tray owns the process lifetime: "Exit" has to run the same teardown as Ctrl+C, or
        // stopping from the menu would leave the ffmpeg pipes and the ring buffer unwritten.
        using var trayIcon = options.Tray && !ReplayProfile.Isolated ? new TrayIcon(capture.Config, () => capture.ClipsDirectory, capture.RequestStop) : null;

        // The shared notification pipeline takes over the "where does a payload land" question:
        // the presenter owns one overlay card (or falls back to the tray balloon) for everything
        // the run announces -- saved clips, update checks, download progress -- so there is one
        // card in one place instead of a notification stack. The confirmation SOUND stays at the
        // export site, where the config is at hand.
        using var presenter = new WindowsNotificationPresenter(
            () => capture.Config,
            (title, message) => trayIcon?.ShowNotification(title, message));
        NotificationCenter.SetPresenter(presenter);

        if (trayIcon is not null)
        {
            capture.tray = trayIcon;

            // The Audio Device menu has to reach the live loopback, not just the config file.
            trayIcon.switchAudioDevice = capture.SwitchAudioDevice;
            trayIcon.applyAudioSettings = capture.ApplyAudioSettings;
            trayIcon.monitorSelected = capture.RestartSource;
            trayIcon.displayChanged = () => Interlocked.Increment(ref capture.topologyVersion);
            trayIcon.setSuspended = capture.SetSuspended;
            trayIcon.recordingStatus = capture.GetRecordingStatus;
            if (untilExit)
                trayIcon.setPaused = capture.SetPaused;
        }

        return capture.Capture(options.Duration, options.Updated);
    }

    private int Capture(TimeSpan? duration, bool updated = false)
    {
        Console.WriteLine($"Capture output: {outputDirectory}");
        Console.WriteLine("Waiting for frames from Windows.Graphics.Capture.");

        ConsoleCancelEventHandler cancelHandler = (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            Stop("Ctrl+C received");
        };
        Console.CancelKeyPress += cancelHandler;

        // Declared outside the try so the teardown in the finally can still change the answer: a
        // shutdown that failed must not report success to whatever started this run.
        var exitCode = 0;

        try
        {
            // Choose the mode before the tray can change the setting for the next run.
            if (videoPath is not null)
            {
                // A bounded profiling run models instant replay, not one clip as long as the test.
                historyDuration = ReplayProfile.Isolated ? null : duration;
                CreateReplay(historyDuration);
                var storage = videoSpool is null
                    ? $"Only RAM ({config.MaxBufferMemoryMB} MiB limit)"
                    : $"Hybrid ({RamHeadSeconds:F0}s in RAM plus disk)";
                Console.WriteLine($"Recording [{videoEncoder}] into {storage}, up to " +
                                  $"{DiskSpooler.ReplayHistorySeconds(config, historyDuration):F0}s of history.");
            }

            if (tray is not null)
            {
                tray.Start();
                if (updated)
                    AnnounceUpdateCompleted();
                if (config.CheckForUpdates)
                    _ = Task.Run(UpdateService.CheckInBackgroundAsync);
            }
            PrepareFolders();

            // Phase 6: the low-level keyboard hook only records the key and signals an event; a
            // dedicated worker thread performs the export. Not a pool thread -- an export takes
            // seconds, and the pool is shared with everything else in the process.
            // Before the recording, which can take its time to start: a key pressed until then is
            // answered with the reason.
            HotkeyService? hotkeys = null;
            if (hotkeysEnabled)
            {
                hotkeys = new HotkeyService((seconds, requested) => GuardedExport(seconds, requested: requested),
                    config, () => generation, () => Refuse("Recording is paused"));
                hotkeys.Start();
                Console.WriteLine($"Hotkeys: {config.ShortClipHotkey} saves {config.ShortClipSeconds:F0} s, " +
                                    $"{config.LongClipHotkey} saves {config.LongClipSeconds:F0} s.");

                // Lets the tray menu rebind without a restart, and save a clip without a key.
                if (tray is not null)
                {
                    tray.rebindHotkeys = hotkeys.Rebind;
                    tray.saveClip = hotkeys.Request;
                }
            }

            // The first start is the first recovery. In the tray it may fail as every later one may: the
            // display can still be asleep at logon, and a driver or an ffmpeg.exe can come while the icon
            // is there. A run of limited length is watched by somebody who wants to hear it now.
            if (tray is not null && duration is null)
                CheckCaptureHealth();
            else
                Recover(generation);

            using var healthTimer = new Timer(_ => CheckCaptureHealth(), null, HealthCheckInterval, HealthCheckInterval);
            lock (lifecycle)
            {
                repeatTimer = new Timer(_ => RepeatStillPicture());
                if (withAudio)
                    audioTimer = new Timer(_ => StartAudio());
                if (!Paused)
                    StartTimers();
            }
            using var timer = duration is { } timeout
                ? new Timer(_ => Stop($"capture duration {timeout.TotalSeconds:F0}s elapsed"), null, timeout, Timeout.InfiniteTimeSpan)
                : null;

            // The timer callback is a thread-pool thread: an exception thrown out of one of these is
            // unhandled and ends the process, exactly as it would in the frame callback. Guarded
            // here rather than inside ExportClip, which returns null for its own expected refusals
            // and should not have to know who called it.
            var exportPeriod = ReplayProfile.Isolated && Environment.GetCommandLineArgs().Contains("--stress-exports")
                ? TimeSpan.FromSeconds(duration?.TotalSeconds >= 1200 ? 300 : 50)
                : Timeout.InfiniteTimeSpan;
            using var midExport = exportAtSeconds is { } at
                ? new Timer(_ => TimedExport(), null, TimeSpan.FromSeconds(at), exportPeriod)
                : null;
            using var longExport = ReplayProfile.Isolated && exportAtSeconds is { } first
                ? new Timer(_ => TimedExport(config.LongClipSeconds), null, TimeSpan.FromSeconds(first + 20), exportPeriod)
                : null;
            using var memoryTrimTimer = new Timer(_ => BackgroundMemoryTrim(), null, TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(2));

            stopped.Wait();
            if (ReplayProfile.Isolated && !ReplayProfile.Enabled) AllocationMark();
            var stoppedAt = stopwatch.Elapsed.TotalSeconds;
            Console.WriteLine($"Capture stopped after {frameCount} frames.");

            // A clip that is being written gets finished, and no other one begins: what an export reads
            // is about to be taken down. Never given back.
            if (tray is not null)
            {
                tray.saveClip = null;
                tray.setPaused = null;
            }
            if (!UpdateService.ReserveFinalExport(UpdateService.ExportWait))
                return 1;

            // The file is cut from the rings, so what the encoders still hold has to be in there first.
            StopEncoders();

            // No automatic export on the way out. In tray mode `duration` is null, and that path used
            // to slice ten seconds out of the ring every time the process ended -- quitting from the
            // tray, closing the window or cancelling Ctrl+C all produced a file nobody asked for,
            // silently overwriting nothing and quietly filling the disk.
            //
            // With an explicit --record N the file IS the point of the run, so that mode still writes, and
            // from the first picture on: that one is older than the timer that ends the run, and the next
            // keyframe can be seconds away.
            // Everything else is a hotkey or an --export-at, both of which are deliberate.
            if (duration is null || ReplayProfile.Isolated)
                Console.WriteLine("Exiting without saving a clip. Press your hotkey to save one.");
            else if (videoPath is not null && GuardedExport(stoppedAt, stoppedAt) is null)
                exitCode = 1;
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;

            // A shutdown must never throw. This block runs from a finally, so an exception escaping it
            // took the whole process down with a stack trace instead of saying what went wrong.
            try
            {
                StopEncoders();

                // The final export has finished and neither encoder can push more packets.
                ClearReplay();
                CloseCapture();
            }
            catch (Exception ex)
            {
                exitCode = 1;
                Console.WriteLine($"Shutdown: {ex.GetType().Name}: {ex.Message}");
                Console.WriteLine("Shutdown: anything recorded before this point is still in the clips folder.");
                CrashLog.Write($"SHUTDOWN: {ex}");
            }
        }

        return exitCode;
    }

    /// <summary>
    /// Ends the recording for good. What the encoders still held is in the rings when this returns, and
    /// the video encoder stays in its field, as an export needs the format of its pictures.
    /// </summary>
    private void StopEncoders()
    {
        lock (lifecycle)
        {
            if (disposed)
                return;
            repeatTimer?.Dispose();
            audioTimer?.Dispose();
            // Wait for the last picture to leave the encoder before closing it.
            using (new CaptureSync(sync, SyncOperation.Shutdown))
                disposed = true;

            DrainEncoders();
        }
    }

    private void DrainEncoders()
    {
        // Stop the live microphone and loopback before waiting on any ffmpeg pipes.
        try { audio?.Dispose(); }
        finally
        {
            try { encoder?.Dispose(); }
            finally { DisposeAudioEncoders(); }
        }
    }

    private void OnFrameArrived(CaptureCallbacks sender)
    {
        // This runs on a WinRT-dispatched thread the CLR does not own, and an unhandled exception
        // there takes the WHOLE process down with no message and no exit code worth reading. That is
        // what "it recorded for a while and then simply vanished" looked like: one COM failure inside
        // TryGetNextFrame -- routine when a monitor is reconfigured or a session is locked -- and
        // the process was gone before any of the orderly teardown in Capture could run.
        try
        {
            OnFrameArrivedCore(sender);
        }
        catch (Exception ex)
        {
            if (Paused || callbacks != sender)
                return; // Closing the child encoder can break a pending pipe write.
            Console.WriteLine($"[wgc] frame callback threw ({ex.GetType().Name}: {ex.Message}). " +
                "Skipping this frame; recording continues.");

            // One line for a whole run of them: there can be 60 a second.
            if (!frameFailed)
                UpdateService.LogDiagnostic($"Capture: a frame was skipped ({ex.GetType().Name}: {ex.Message}).");
            frameFailed = true;
        }
    }

    private void OnFrameArrivedCore(CaptureCallbacks sender)
    {
        using (new CaptureSync(sync, SyncOperation.Wgc))
        {
            if (!IsActive(generation) || captureLost || sender.Closed || callbacks != sender || framePool is not { } pool)
                return;

            long fetch = CaptureTrace.Enabled ? Stopwatch.GetTimestamp() : 0;
            var frame = pool.TryGetNextFrame();
            if (frame is null)
                return;

            if (TopologyPending)
            {
                // Keep the pool draining until the notification has been validated.
                frame.Dispose();
                return;
            }

            // From here on the frame belongs to heldFrame, on every way out of this method. That covers
            // the ones the limiter skips: the last of a burst is what stays on the screen.
            HoldFrame(frame);
            if (fetch != 0) CaptureTrace.Write(12, fetch, Stopwatch.GetTimestamp(), frame.SystemRelativeTime.Ticks);
            if (ReplayProfile.Enabled) received++;

            // An encoder that ended is replaced by CheckCaptureHealth.
            if (videoPath is not null && encoder is not { Failed: false })
                return;

            if (frame.ContentSize.Width != videoWidth || frame.ContentSize.Height != videoHeight)
            {
                // Do not wait on lifecycle from a frame callback holding sync. Retire
                // both tracks before the first picture of a different size is accepted.
                HoldFrame(null);
                RestartSource();
                return;
            }

            var currentFrame = ++frameCount;
            long log = CaptureTrace.Enabled ? Stopwatch.GetTimestamp() : 0;
            LogFrameTiming();
            if (log != 0) CaptureTrace.Write(16, log, Stopwatch.GetTimestamp());

            if (videoPath is not null)
            {
                // The time is the frame's OWN SystemRelativeTime -- the QPC at which the compositor
                // rendered it -- not the moment OnFrameArrived runs. Taking the arrival time stamps
                // every frame later than it really appeared, by however long the event dispatch and
                // the GPU copy took, and that lands directly on the A/V offset. Like the audio's
                // qpcPosition it is that clock in real time (100 ns units), not in counter ticks, so
                // the stopwatch origin is subtracted once and both tracks share one hardware clock.
                var captureSeconds = frame.SystemRelativeTime.TotalSeconds - masterZeroSeconds;
                // Even a frame skipped by the limiter ends a period of WGC inactivity.
                lastSourceSeconds = captureSeconds;
                bool accepted = limiter.Admit(captureSeconds);
                if (CaptureTrace.Enabled)
                {
                    long decision = Stopwatch.GetTimestamp();
                    CaptureTrace.Write(13, decision, decision, accepted ? 1 : 0);
                }
                if (!accepted)
                {
                    if (ReplayProfile.Enabled) skipped++;
                    return;
                }
                if (ReplayProfile.Enabled) admitted++;

                // Startup cross-check: the compositor's own QPC for the first video frame, against
                // the first audio packet's QPC. Their difference is the whole A/V offset, measured
                // directly on the hardware clock, with no alignment or muxer in the way.
                if (currentFrame == 1)
                {
                    Console.WriteLine($"[start] first VIDEO frame: sysRelTicks={frame.SystemRelativeTime.Ticks} " +
                        $"qpc={(frame.SystemRelativeTime.Ticks / 1e7):F6} " +
                        $"arrivalStopwatch={stopwatch.Elapsed.TotalSeconds:F3} " +
                        $"arrivalQpc={(System.Diagnostics.Stopwatch.GetTimestamp() / 1e7):F6}");
                }

                EncodeFrame(encoder!, frame, captureSeconds);
                frameFailed = false;
                return;
            }

            if (currentFrame % FrameSaveInterval != 0)
                return;

            using var texture = CaptureInterop.GetTexture(frame.Surface);
            var fileName = Path.Combine(logsDirectory, $"frame-{currentFrame:D6}-{DateTime.Now:yyyyMMdd-HHmmssfff}.png");
            SavePng(texture, fileName);
            Console.WriteLine($"Saved {Path.GetFileName(fileName)}.");
        }
    }

    /// <summary>
    /// One identity per pool. WinRT may still dispatch an event after unsubscription. An old
    /// frame cannot drain the replacement pool and a late Closed only marks its own item lost.
    /// </summary>
    private sealed class CaptureCallbacks(ScreenCapture owner)
    {
        internal volatile bool Closed;
        internal void FrameArrived(Direct3D11CaptureFramePool _, object __) => owner.OnFrameArrived(this);
        internal void ItemClosed(GraphicsCaptureItem _, object __) => Closed = true;
    }

    private volatile CaptureCallbacks? callbacks;

    private static readonly TimeSpan HealthCheckInterval = TimeSpan.FromSeconds(0.5);

    /// <summary>
    /// How long the screen may stay still before its last picture is encoded again. Just under a
    /// second, so that every second health check does it.
    /// </summary>
    private const double KeepAliveSeconds = 0.9;

    /// <summary>
    /// How many refusals of a direct encoder that used to work are waited out before ffmpeg is taken
    /// instead. A driver that is still installing itself refuses NVENC for a while, and the fallback would
    /// then last until the next restart.
    /// </summary>
    private const int DirectEncoderPatience = 6;

    /// <summary>About one picture. Windows rounds it, and the repeater makes up for a check that came late.</summary>
    private TimeSpan RepeatCheckInterval => TimeSpan.FromMilliseconds(1000 / activeFrameRate);

    private bool directWorked;
    private int directRefusals;

    private const string NotStarted = "Recording has not started yet";

    /// <summary>
    /// Why there is no recording right now, in words for the player, or null. Only ever a text: whether a
    /// clip can be saved depends on the history alone.
    /// </summary>
    private volatile string? problem = NotStarted;

    /// <summary>
    /// True until there is a capture, and again when it is lost.
    /// </summary>
    private volatile bool captureLost = true;
    private bool deviceLost = true;
    private RecoveryBackoff recovery = new();
    private bool failureShown;
    private bool historyWarning;

    /// <summary>Reject frames while a topology broadcast awaits validation by the health timer.</summary>
    private WindowsDisplay? capturedMonitor;
    private int topologyVersion, verifiedTopology;
    private bool TopologyPending => Volatile.Read(ref topologyVersion) != Volatile.Read(ref verifiedTopology);

    private bool ValidateTopology(WindowsDisplay previous, WindowsDisplay[] displays, int revision)
    {
        if (!previous.SameSource(WindowsDisplays.Resolve(displays, config.WindowsMonitor)))
        {
            RestartSource();
            return false;
        }
        Volatile.Write(ref verifiedTopology, revision);
        return !TopologyPending;
    }

    private void RestartSource()
    {
        if (Interlocked.Exchange(ref restartPending, 1) == 0)
            QueueTransition();
    }
    private int healthCheckRunning;
    private bool frameFailed;

    /// <summary>The newest picture of the screen, kept so that a still one can be encoded again.</summary>
    private Direct3D11CaptureFrame? heldFrame;
    private double lastSourceSeconds;
    private double lastEncodeSeconds;
    private double lastCaptureSeconds = double.NegativeInfinity;

    private void HoldFrame(Direct3D11CaptureFrame? frame)
    {
        heldFrame?.Dispose();
        heldFrame = frame;
        scaledHeldFrame = false;
    }

    /// <summary>Gives one picture to the encoder, in the form that encoder takes. The caller holds sync.</summary>
    private void EncodeFrame(IVideoEncoder target, Direct3D11CaptureFrame frame, double captureSeconds)
    {
        // The compositor stamps a frame before it is delivered, so one that was on its way while the
        // keep-alive ran is older than the keep-alive. Sample times in a clip may only go forward.
        captureSeconds = Math.Max(captureSeconds, lastCaptureSeconds + 0.001);
        lastCaptureSeconds = captureSeconds;
        lastEncodeSeconds = stopwatch.Elapsed.TotalSeconds;

        // The texture is opened here and released immediately after: the encoder reads it where it
        // lives, and heldFrame is what keeps the surface from being recycled.
        long prepare = CaptureTrace.Enabled ? Stopwatch.GetTimestamp() : 0;
        using var source = scaledHeldFrame ? null : CaptureInterop.GetTexture(frame.Surface);
        if (scaler is not null && !scaledHeldFrame)
        {
            try
            {
                scaler.Draw(source!);
                scaledHeldFrame = true;
            }
            catch (Exception ex)
            {
                deviceLost = captureLost = true;
                problem = $"GPU scaling to {activeResolution} failed. Choose Native and Restart.";
                if (!failureShown)
                {
                    failureShown = true;
                    Tell("Not Recording", problem, notRecording: true);
                }
                throw new InvalidOperationException($"{problem} {ex.Message}", ex);
            }
        }
        var texture = scaler?.Output ?? source!;
        if (prepare != 0) CaptureTrace.Write(14, prepare, Stopwatch.GetTimestamp());

        // The capture and the direct encoder work on the same D3D11 device, so that one takes the texture
        // where it is. ffmpeg takes pixels in system memory.
        switch (target)
        {
            case NvencDirectVideoEncoder direct:
                direct.PushTexture(texture, captureSeconds);
                break;
            case FfmpegVideoEncoder ffmpeg:
                ffmpeg.Write(CopyTextureToCpu(texture, out _, out _), captureSeconds);
                break;
        }
    }

    /// <summary>
    /// At the start and then twice a second: encodes the held picture again when the screen is still, and
    /// builds what is not there yet, or what a lost display or a driver reset took away.
    /// </summary>
    /// <remarks>
    /// Windows.Graphics.Capture delivers nothing while nothing changes on the screen. Without the
    /// repeated picture a still screen looks exactly like a dead pipeline, and a hotkey pressed on one
    /// was refused as FROZEN.
    /// </remarks>
    private void CheckCaptureHealth()
    {
        var current = generation;
        if (Paused || Interlocked.Exchange(ref healthCheckRunning, 1) != 0)
            return; // the previous check is still waiting for a display

        (double Fps, double IntervalMs)? fps = null;
        try
        {
            using (new CaptureSync(sync, SyncOperation.Health))
            {
                if (!IsActive(current))
                    return;
                if (capturedMonitor is { } previous &&
                    (TopologyPending || (config.WindowsMonitor == "" && CaptureInterop.PrimaryMonitor() != previous.Handle)))
                {
                    var revision = Volatile.Read(ref topologyVersion);
                    if (!ValidateTopology(previous, WindowsDisplays.Enumerate(), revision))
                        return;
                }

                if (callbacks is { Closed: true })
                    captureLost = true;
                fps = pendingFps;
                pendingFps = null;

                var latest = videoRing is null ? lastFrameTime.TotalSeconds : videoRing.LatestTimestamp;
                // A dead encoder takes the same way as a lost device, which is often what killed it.
                var stalled = !captureLost && videoRing is not null &&
                    recovery.OutputStalled(stopwatch.Elapsed.TotalSeconds, latest);
                var encoderDown = stalled || (videoPath is not null && encoder is not { Failed: false });
                if (!deviceLost && (encoderDown || d3d11Device!.DeviceRemovedReason.Failure))
                {
                    // Up to the second time: an attempt that went well may only just be behind us.
                    if (recovery.Attempts <= 1)
                        UpdateService.LogDiagnostic($"Capture: the {(stalled ? "video output stalled" : encoderDown ? "video encoder is down" : "graphics device is lost")} " +
                            $"(device status 0x{d3d11Device!.DeviceRemovedReason.Code:X8}); rebuilding.");
                    deviceLost = true;
                    captureLost = true;
                }

                if (!captureLost)
                {
                    if (latest is { } picture && recovery.Observe(picture))
                    {
                        if (failureShown)
                            Tell("Recording Resumed", "Screen capture is working again.");
                        failureShown = false;
                        var output = VideoSize.Fit(videoWidth, videoHeight, activeResolution);
                        UpdateService.LogDiagnostic($"Capture: recording at {output.Width}x{output.Height}.");
                    }
                    if (IsActive(current) && !TopologyPending) KeepAlive();
                    return;
                }

                // A restart can succeed repeatedly without producing a picture.
                if (stalled && recovery.Attempts >= 3 && !failureShown && CaptureInterop.PrimaryMonitor() != 0)
                {
                    failureShown = true;
                    Tell("Not Recording", "No new video. Retrying capture.", notRecording: true);
                }
                problem ??= "The screen capture is restarting";
                if (!recovery.Due(stopwatch.Elapsed.TotalSeconds))
                    return;
            }

            PublishStatus(current);
            Recover(current);
        }
        catch (Exception ex)
        {
            using (new CaptureSync(sync, SyncOperation.Health))
            {
                // The monitor probe sleeps outside sync. It may now belong to an old recording.
                if (!IsActive(current))
                    return;
                captureLost = true;
                if (ex is NoEncoderException)
                    recovery.NoEncoder(stopwatch.Elapsed.TotalSeconds);

                var reason = ex is MonitorUnavailableException ? ex.Message :
                    (ex as NoEncoderException)?.Reason ?? "The display or its driver is not ready";
                if (recovery.Attempts <= 1 || reason != problem)
                    UpdateService.LogDiagnostic($"Capture: not running ({ex.GetType().Name}: {ex.Message}); trying again until it is.");
                Console.WriteLine($"[wgc] recovery attempt {recovery.Attempts} failed ({ex.Message}).");
                problem = reason;
                if (!failureShown && (ex is MonitorUnavailableException || (recovery.Attempts >= 3 && CaptureInterop.PrimaryMonitor() != 0)))
                {
                    failureShown = true;
                    Tell("Not Recording", reason, notRecording: true);
                }
            }
        }
        finally
        {
            PublishStatus(current);
            long sample = CaptureTrace.Enabled ? Stopwatch.GetTimestamp() : 0;
            try
            {
                if (fps is { } report)
                    Console.WriteLine($"Capture FPS: {report.Fps:F1}; last interval: {report.IntervalMs:F1} ms.");
                if (ReplayProfile.Enabled) SampleReplay();
                else if (ReplayProfile.Isolated && lastProfileSecond == 0 && stopwatch.Elapsed.TotalSeconds >= 200)
                {
                    lastProfileSecond = 200;
                    AllocationMark();
                }
            }
            catch (IOException) { } // A closed diagnostic pipe must not kill a timer callback.
            if (sample != 0)
            {
                CaptureTrace.Write(17, sample, Stopwatch.GetTimestamp());
                CaptureTrace.Drain();
            }
            Volatile.Write(ref healthCheckRunning, 0);
        }
    }

    /// <summary>
    /// One attempt to record: at the start, and whenever some part of the capture was lost. Throws when it
    /// does not succeed.
    /// </summary>
    private void Recover(int current)
    {
        using (new CaptureSync(sync, SyncOperation.RecoverClose))
        {
            // The teardown closes the capture as well, and it does not take the lock for that.
            if (!IsActive(current))
                return;
            recovery.Begin(stopwatch.Elapsed.TotalSeconds);

            // Before the textures and the device go: the direct encoder has one of them registered.
            if (deviceLost)
                encoder?.Dispose();
            CloseCapture();
        }

        if (!GraphicsCaptureSession.IsSupported())
            throw new PlatformNotSupportedException("Windows.Graphics.Capture is unavailable on this system.");

        // Outside the lock: this sleeps between its own tries while the display settles.
        var revision = Volatile.Read(ref topologyVersion);
        var target = CaptureInterop.CreateItemForMonitor(config.WindowsMonitor, out var monitor);
        using (new CaptureSync(sync, SyncOperation.RecoverOpen))
        {
            if (!IsActive(current))
                return;

            // From here on the new item can be lost as well.
            if (capturedMonitor is { } previous && !previous.SameSource(monitor))
            {
                RestartSource();
                return;
            }
            Volatile.Write(ref verifiedTopology, revision);
            try
            {
                RestoreCapture(target);
            }
            catch
            {
                CloseCapture();
                throw;
            }
            captureLost = false;
            if (!IsActive(current))
                return;
            previousOutput = videoRing?.LatestTimestamp;
            recovery.Opened(stopwatch.Elapsed.TotalSeconds, previousOutput);
            capturedMonitor = monitor;
            problem = null;
        }
    }

    private void RepeatStillPicture()
    {
        // Whoever has the lock is encoding a new picture or rebuilding the capture. The next check is near.
        if (ReplayProfile.Enabled) Interlocked.Increment(ref repeatChecks);
        using var scope = new CaptureSync(sync, SyncOperation.Repeat);
        if (!scope.Entered)
        {
            if (ReplayProfile.Enabled) Interlocked.Increment(ref repeatBusy);
            return;
        }

        try
        {
            if (!IsActive(generation) || captureLost || TopologyPending || callbacks is { Closed: true } || heldFrame is not { } frame
                || encoder is not NvencDirectVideoEncoder { Failed: false } target)
                return;

            var now = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency - masterZeroSeconds;
            while (!target.Failed && repeater.Next(now, lastCaptureSeconds, lastSourceSeconds) is { } at)
            {
                EncodeFrame(target, frame, at);
                if (ReplayProfile.Enabled) repeated++;
            }
        }
        catch (Exception ex)
        {
            // An exception out of a timer ends the process. A device that is gone is found by the health check.
            Console.WriteLine($"[wgc] the still picture was not repeated ({ex.GetType().Name}: {ex.Message}).");
        }
    }

    private void KeepAlive()
    {
        if (encoder is not { } target || heldFrame is not { } frame)
            return;
        if (stopwatch.Elapsed.TotalSeconds - lastEncodeSeconds < KeepAliveSeconds)
            return;

        var now = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
        EncodeFrame(target, frame, now - masterZeroSeconds);
        if (ReplayProfile.Enabled) repeated++;
    }

    /// <summary>
    /// Points the recorder at a fresh capture item, on a fresh device and with a fresh encoder when one
    /// of the old ones is gone. The caller holds sync, and has closed what is replaced here. The audio
    /// keeps running and keeps its history through all of this.
    /// </summary>
    private void RestoreCapture(GraphicsCaptureItem target)
    {
        if (deviceLost)
        {
            var size = target.Size;
            var output = VideoSize.Fit(size.Width, size.Height, activeResolution);
            void Open(out ID3D11Device device, out ID3D11DeviceContext context) =>
                CreateD3D11Device(output.Width, output.Height, out device, out context);

            ReplaceDevice(ref d3d11Device, ref d3d11Context, ref direct3DDevice,
                Open, CaptureInterop.CreateDirect3DDevice, ReleaseVideoSurfaces);
            RestartVideoPipeline(size.Width, size.Height, output);
        }

        if (Paused || Interrupted || stopped.IsSet)
            return;
        OpenCapture(target);
        if (Paused || Interrupted || stopped.IsSet)
            return;
        session!.StartCapture();
        deviceLost = false;
    }

    private delegate void OpenDevice<TDevice, TContext>(out TDevice device, out TContext context);

    // Recover has detached the old callbacks and holds sync. A failed preparation leaves
    // the lost set owned for retry or shutdown, never for capture. The out parameters let
    // us release even a partial result if adapter selection or the NVENC probe throws.
    private static void ReplaceDevice<TDevice, TContext, TWrapper>(
        ref TDevice? device, ref TContext? context, ref TWrapper? wrapper,
        OpenDevice<TDevice, TContext> open, Func<TDevice, TWrapper> wrap, Action releaseStaging)
        where TDevice : class, IDisposable
        where TContext : class, IDisposable
        where TWrapper : class, IDisposable
    {
        TDevice? nextDevice = null;
        TContext? nextContext = null;
        TWrapper? nextWrapper = null;
        try
        {
            open(out nextDevice, out nextContext);
            if (nextDevice is null || nextContext is null)
                throw new InvalidOperationException("D3D11 returned an incomplete device or context.");
            nextWrapper = wrap(nextDevice) ?? throw new InvalidOperationException("Missing WinRT graphics device.");
            releaseStaging();

            // Only non-throwing assignments here. After the swap the locals own the old set.
            (device, nextDevice) = (nextDevice, device);
            (context, nextContext) = (nextContext, context);
            (wrapper, nextWrapper) = (nextWrapper, wrapper);
        }
        finally
        {
            ReleaseDeviceSet(ref nextDevice, ref nextContext, ref nextWrapper);
        }
    }

    private static void ReleaseDeviceSet<TDevice, TContext, TWrapper>(
        ref TDevice? device, ref TContext? context, ref TWrapper? wrapper)
        where TDevice : class, IDisposable
        where TContext : class, IDisposable
        where TWrapper : class, IDisposable
    {
        using var oldDevice = device;
        using var oldContext = context;
        using var oldWrapper = wrapper;
        device = null;
        context = null;
        wrapper = null;
    }

    private void LogFrameTiming()
    {
        var now = stopwatch.Elapsed;
        if (lastFrameTime != TimeSpan.Zero)
        {
            var interval = now - lastFrameTime;
            framesSinceFpsLog++;

            var elapsedSinceLog = now - lastFpsLogTime;
            if (elapsedSinceLog >= TimeSpan.FromSeconds(1))
            {
                pendingFps = (framesSinceFpsLog / elapsedSinceLog.TotalSeconds, interval.TotalMilliseconds);
                framesSinceFpsLog = 0;
                lastFpsLogTime = now;
            }
        }

        lastFrameTime = now;
    }

    /// <summary>
    /// Asks the capture to finish and tear down. Public because the tray's Exit item calls it from
    /// its own message-pump thread, and it must go through the same path as Ctrl+C so the ffmpeg
    /// pipes are drained and the ring's contents are not thrown away.
    /// </summary>
    public void RequestStop() => Stop("exit requested from the tray menu");

    private void Stop(string reason)
    {
        if (stopped.IsSet)
            return;

        Console.WriteLine($"Stopping capture: {reason}.");
        stopped.Set();
    }

    /// <summary>
    /// Opens the video encoder, or replaces it: the display has another resolution, or the encoder is dead.
    /// When none can be opened, the old one stays in its field. It is disposed, and so CheckCaptureHealth
    /// goes on trying.
    ///
    /// Only the video pipeline is rebuilt. The audio capture and its ring are untouched, because
    /// audio is resolution-independent -- tearing those down would drop sound that is still valid.
    ///
    /// Called with the capture lock already held, like the rest of OnFrameArrived.
    /// </summary>
    private void RestartVideoPipeline(int newWidth, int newHeight, (int Width, int Height) output)
    {
        long start = CaptureTrace.Enabled ? Stopwatch.GetTimestamp() : 0;
        if (videoPath is not null && videoRing is { } ring)
        {
            // Its last pictures go into the ring, and must not end up behind those of the new one.
            encoder?.Dispose();
            if (Paused || Interrupted || stopped.IsSet)
                return;
            D3D11Scaler? next = null;
            if (output != (newWidth, newHeight))
            {
                try
                {
                    next = new D3D11Scaler(d3d11Device!, d3d11Context!, output.Width, output.Height, FramePoolBufferCount);
                }
                catch (Exception ex)
                {
                    throw new NoEncoderException($"GPU scaling to {activeResolution} unavailable. Choose Native and Restart.",
                        $"D3D11 scaling failed ({ex.GetType().Name}: {ex.Message}).");
                }
            }
            IVideoEncoder? replacement = null;
            try
            {
                replacement = StartVideoEncoder(videoPath, output.Width, output.Height);
                if (Paused || Interrupted || stopped.IsSet)
                    return;

                // A track has one size and one set of parameters for its whole life, so the history goes unless
                // the new pictures are of the same kind. That is certain only for the direct encoder: ffmpeg
                // does not tell before its first picture.
                if (encoder?.Format is not { } old || replacement.Format is not { } format || !format.SameAs(old))
                {
                    // An export that is reading the history right now sees by the empty field that it changed.
                    encoder = null;
                    videoSpool?.Reset(ring.NewestSeconds);
                    ring.Clear();
                }

                replacement.StartDrain(ring);
                scaler = next;
                encoder = replacement;
            }
            finally
            {
                if (!ReferenceEquals(scaler, next))
                    next?.Dispose();
                if (!ReferenceEquals(encoder, replacement))
                    replacement?.Dispose();
            }
            Console.WriteLine($"Encoding {newWidth}x{newHeight} at {output.Width}x{output.Height} into the ring.");
        }

        videoWidth = newWidth;
        videoHeight = newHeight;
        if (start != 0) CaptureTrace.Write(19, start, Stopwatch.GetTimestamp());
    }

    /// <summary>
    /// Starts whichever video encoder was asked for, falling back to ffmpeg if it cannot run.
    ///
    /// The fallback is not a nicety. Direct NVENC needs an NVIDIA GPU and its driver, and a machine
    /// without them -- an older laptop, a VM, a driver that has not been installed yet -- is a normal
    /// thing to run Clippy on. Refusing to record there would be a worse failure than recording through
    /// the slower path, so the choice degrades and says so: "media_foundation" silently producing an
    /// ffmpeg-encoded clip is exactly the kind of surprise that costs an afternoon.
    ///
    /// It goes the other way too: an encoder of ffmpeg that was chosen while there was one gives way to
    /// direct NVENC when there is none.
    /// </summary>
    /// <exception cref="NoEncoderException">Nothing here can encode.</exception>
    private IVideoEncoder StartVideoEncoder(string clipPath, int width, int height)
    {
        var wanted = WantedEncoder;
        var refusal = "";
        if (WantsDirect || !FfmpegLocator.Present)
        {
            if (!WantsDirect)
                ReportFallback($"Video: {wanted} needs an ffmpeg.exe, and there is none; trying NVENC directly.");
            if (TryCreateNvencDirect(width, height, activeHevc, out refusal) is { } direct)
                return direct;

            // The same GPU often encodes one codec and not the other: H.264 on NVENC ends at 4096 pixels,
            // which a wide desktop exceeds, and the first generations have no HEVC. The other codec is
            // still far better than ffmpeg, which could only offer the refused H.264 or the CPU.
            if (TryCreateNvencDirect(width, height, !activeHevc, out var otherRefusal) is { } other)
            {
                var (refused, used) = activeHevc ? ("HEVC", "H.264") : ("H.264", "HEVC");
                UpdateService.LogDiagnostic(
                    $"Video: the graphics card does not encode {refused} at {width}x{height} ({refusal}); recording in {used}.");

                // Only this way round does the player have to know: H.264 plays everywhere, HEVC does not.
                if (!activeHevc && !codecSwapShown)
                {
                    codecSwapShown = true;
                    Tell("Recording in HEVC", $"H.264 is not possible at {width}x{height}");
                }

                return other;
            }

            if (directWorked && ++directRefusals <= DirectEncoderPatience)
                throw new InvalidOperationException($"NVENC is not available yet: {refusal}");

            // The fallback name has to be replaced here rather than left to fall through. "nvenc_direct"
            // is a Clippy-level preference and not an ffmpeg encoder, so handing it to ffmpeg below
            // would produce a confusing "unknown encoder" further down instead of this one clear line.
            // Recording continues either way: an instant replay that captures nothing is worse than one
            // that spends a process on it.
            //
            // Both preferences are rewritten. "media_foundation" asked for no ffmpeg process as well, and
            // without NVENC nothing in-process is left that encodes video.
            wanted = "h264_nvenc";
            if (otherRefusal != refusal)
                refusal += $"; {otherRefusal}";
        }

        IVideoEncoder fallback;
        try
        {
            fallback = FfmpegVideoEncoder.StartWithFallback(
                clipPath, width, height, activeFrameRate, wanted, activeBitrate, logsDirectory);
        }
        catch (InvalidOperationException ex)
        {
            if (refusal.Length == 0)
                throw new NoEncoderException("The chosen encoder needs a working ffmpeg.exe next to Clippy.exe", ex.Message);

            // Few have ffmpeg, and to the others the reason that counts is the one NVENC gave.
            throw new NoEncoderException(
                FfmpegVideoEncoder.NvidiaDriverPresent() ? refusal : "It takes an NVIDIA card, or a working ffmpeg.exe next to Clippy.exe",
                $"NVENC cannot be used ({refusal}), and {ex.Message}");
        }

        // A reason such as an outdated driver is one the player can do something about. The lack of an
        // NVIDIA card is not.
        if (refusal.Length > 0 &&
            ReportFallback($"Video: NVENC cannot be used directly ({refusal}); recording through ffmpeg, which costs more.") &&
            FfmpegVideoEncoder.NvidiaDriverPresent())
            Tell("Recording Without NVENC", refusal);

        return fallback;
    }

    private string WantedEncoder => videoEncoder ?? config.VideoEncoder;

    /// <summary>
    /// The direct NVENC path, and the one that removes the ffmpeg process entirely. It is the default, and
    /// it is also what the media-foundation preference now resolves to, since both mean "no ffmpeg process".
    /// </summary>
    private bool WantsDirect =>
        string.Equals(WantedEncoder, "nvenc_direct", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(WantedEncoder, "media_foundation", StringComparison.OrdinalIgnoreCase);

    /// <summary>Nothing here can encode, which takes longer to change than a display that is asleep.</summary>
    private sealed class NoEncoderException(string reason, string message) : InvalidOperationException(message)
    {
        /// <summary>What the player can do about it.</summary>
        public string Reason => reason;
    }

    /// <summary>Says once that another encoder is used than the settings ask for. True when it did.</summary>
    private bool ReportFallback(string message)
    {
        if (message == reportedFallback)
            return false;
        reportedFallback = message;
        Report(message);
        return true;
    }

    /// <summary>
    /// Shows a card from another thread. The caller can hold sync, which every picture waits for, and the
    /// first card, or an Explorer that does not answer, takes seconds.
    /// </summary>
    private void Tell(string title, string reason, bool notRecording = false)
    {
        var current = generation;
        _ = Task.Run(() =>
        {
            if (IsActive(current))
                NotificationCenter.RecorderNotice(title, reason, notRecording);
        });
    }

    /// <summary>
    /// Opens the direct NVENC session on the capture's own D3D11 device, or returns null.
    /// </summary>
    /// <remarks>
    /// The device is not interchangeable: Windows.Graphics.Capture and the encoder are given the same
    /// <see cref="d3d11Device"/>, so a texture from the frame pool can go to NVENC where it already
    /// lives. D3D11 cannot copy between two devices, so a session opened on any other one would
    /// quietly put every frame back through system memory and undo the point of the class.
    /// </remarks>
    private IVideoEncoder? TryCreateNvencDirect(int width, int height, bool hevc, out string refusal)
    {
        var opened = NvencDirectVideoEncoder.TryCreate(
            d3d11Device!, width, height, activeFrameRate, activeBitrate * 1_000_000, hevc, out refusal);
        if (opened is not null)
            (directWorked, directRefusals) = (true, 0);
        else
            refusal = nvidiaRefusal ?? refusal;
        return opened;
    }

    private bool codecSwapShown;
    private string reportedFallback = "";

    // What CopyTextureToCpu copies through and into.
    private ID3D11Texture2D? stagingTexture;
    private byte[] pixels = [];

    /// <summary>
    /// Stages a GPU texture into system RAM as tightly packed BGRA rows. The caller holds sync, and the
    /// result is good until the next call: a new array for each picture would be 2 GB of garbage a second
    /// at 4K.
    /// </summary>
    private byte[] CopyTextureToCpu(ID3D11Texture2D texture, out int width, out int height)
    {
        var description = texture.Description;
        width = checked((int)description.Width);
        height = checked((int)description.Height);
        var rowLength = checked(width * 4);
        if (stagingTexture is null || stagingTexture.Description.Width != description.Width ||
            stagingTexture.Description.Height != description.Height)
        {
            var stagingDescription = description;
            stagingDescription.Usage = ResourceUsage.Staging;
            stagingDescription.BindFlags = BindFlags.None;
            stagingDescription.CPUAccessFlags = CpuAccessFlags.Read;
            stagingDescription.MiscFlags = ResourceOptionFlags.None;
            ReleaseStagingTexture();
            stagingTexture = d3d11Device!.CreateTexture2D(stagingDescription);
            pixels = new byte[checked(rowLength * height)];
        }

        d3d11Context!.CopyResource(stagingTexture, texture);

        var mapped = d3d11Context.Map(stagingTexture, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            for (var row = 0; row < height; row++)
            {
                Marshal.Copy(
                    IntPtr.Add(mapped.DataPointer, checked(row * (int)mapped.RowPitch)),
                    pixels,
                    row * rowLength,
                    rowLength);
            }

            return pixels;
        }
        finally
        {
            d3d11Context.Unmap(stagingTexture, 0);
        }
    }

    /// <summary>Has to come before the device it was created on goes.</summary>
    private void ReleaseVideoSurfaces()
    {
        using var previous = scaler;
        scaler = null;
        scaledHeldFrame = false;
        ReleaseStagingTexture();
    }

    private void ReleaseStagingTexture()
    {
        using var texture = stagingTexture;
        stagingTexture = null;
    }

    private void SavePng(ID3D11Texture2D texture, string path)
    {
        var picture = CopyTextureToCpu(texture, out var width, out var height);
        PngWriter.Write(path, width, height, picture);
    }

    public void Dispose()
    {
        StopEncoders();
        CloseCapture();
        ReleaseDevice();
        stopped.Dispose();
    }

    private const uint NvidiaVendorId = 0x10DE;

    /// <summary>
    /// Why NVENC does not open on the NVIDIA adapter, when there is one and another adapter is used for
    /// that reason. An outdated driver is something the player can change, and what NVENC says about the
    /// adapter of another maker is of no use to anybody.
    /// </summary>
    private string? nvidiaRefusal;

    /// <summary>
    /// Opens the default graphics adapter: it drives the display, so the pictures are there already.
    /// </summary>
    /// <remarks>
    /// On a laptop with two the default one is the integrated one, and NVENC is on the other. That one is
    /// taken if NVENC opens there, because not every NVIDIA chip has it. Windows then copies the pictures
    /// across.
    /// </remarks>
    private void CreateD3D11Device(int width, int height, out ID3D11Device device, out ID3D11DeviceContext context)
    {
        nvidiaRefusal = null;
        if (WantsDirect || !FfmpegLocator.Present)
        {
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            for (uint i = 0; factory.EnumAdapters1(i, out var adapter).Success; i++)
            {
                using (adapter)
                {
                    var description = adapter.Description1;
                    if (description.VendorId != NvidiaVendorId)
                        continue;

                    // The first adapter is the default one.
                    if (i == 0)
                        break;

                    if (OpenAdapter(adapter, out device, out context).Success)
                    {
                        nvidiaRefusal = WhyNoNvenc(device, width, height);
                        if (nvidiaRefusal is null)
                        {
                            UpdateService.LogDiagnostic($"Capture: using {description.Description}, which is not the default adapter, for its NVENC.");
                            return;
                        }
                    }

                    // This adapter was rejected. Drop ownership before trying another.
                    using var rejectedDevice = device;
                    using var rejectedContext = context;
                    device = null!;
                    context = null!;
                }
            }
        }

        var result = OpenAdapter(null, out device, out context);
        if (result.Failure)
            throw new InvalidOperationException($"D3D11CreateDevice failed: {result.Description}");
    }

    private static SharpGen.Runtime.Result OpenAdapter(IDXGIAdapter1? adapter, out ID3D11Device device, out ID3D11DeviceContext context) =>
        D3D11.D3D11CreateDevice(
            adapter,
            adapter is null ? DriverType.Hardware : DriverType.Unknown,
            DeviceCreationFlags.BgraSupport,
            new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0 },
            out device,
            out _,
            out context);

    /// <summary>
    /// Opens a session and closes it again. Null when that works, with either codec, as for the recording
    /// itself.
    /// </summary>
    private string? WhyNoNvenc(ID3D11Device device, int width, int height)
    {
        string? reason = null;
        foreach (var hevc in new[] { activeHevc, !activeHevc })
        {
            using var session = NvencDirectVideoEncoder.TryCreate(
                device, width, height, activeFrameRate, activeBitrate * 1_000_000, hevc, out var refusal);
            if (session is not null)
                return null;
            reason ??= refusal;
        }

        return reason;
    }

    /// <summary>How often the sound is checked, and so how long it is missing after its encoder failed.</summary>
    private static readonly TimeSpan AudioCheckInterval = TimeSpan.FromSeconds(30);

    private PcmFormat? audioFormat;
    private string? audioProblem;

    /// <summary>
    /// Opens the loopback and its encoder, at the start and again whenever the encoder is down. Lost and
    /// changed devices are not its business: <see cref="LoopbackSupervisor"/> sees to those.
    /// </summary>
    /// <remarks>
    /// The video does not wait for any of this. Every packet carries its capture time, so sound may begin
    /// before the first picture or a minute after it.
    /// </remarks>
    private void StartAudio()
    {
        var current = generation;
        lock (lifecycle)
        {
            if (!IsActive(current)) return;
            if (separateAudio)
                StartSeparateAudio(current);
            else if (audioEncoder is not { Failed: false })
                OpenAudio();
        }
    }

    private void DisposeAudioEncoders()
    {
        try { audioEncoder?.Dispose(); }
        finally { microphoneEncoder?.Dispose(); }
    }

    // One capture supervisor per endpoint. Replace only the failed encoder, leaving the other
    // timeline running. Sink setters wait for an in-flight write before the old encoder closes.
    private void StartSeparateAudio(int current)
    {
        var device = config.AudioDevice;
        var capture = audio;
        var starting = capture is null;
        try
        {
            capture ??= new AudioCapture(stopwatch, device, audioFormat, config.IgnoreDiscord)
                { SeparateAudioTracks = true };
            EnsureTrack(capture, audioRing!, false, ref audioProblem);
            if (microphoneTrack && IsActive(current))
                EnsureTrack(capture, audioRing!.Microphone!, true, ref microphoneProblem);
            if (!starting) return;
            if (!IsActive(current) || microphoneTrack != config.RecordMicrophone) return;
            audio = capture;
            if (device != config.AudioDevice) capture.SwitchDevice(config.AudioDevice);
            capture.ApplySettings(config);
            capture.Start();
            audioFormat = capture.OutputFormat;
            starting = false;
        }
        catch (Exception ex)
        {
            if (audioProblem != ex.Message) Report($"Audio capture unavailable: {ex.Message}. Retrying.");
            audioProblem = ex.Message;
        }
        finally
        {
            if (starting)
            {
                audio = null;
                try { capture?.Dispose(); }
                finally
                {
                    DisposeAudioEncoders();
                    audioEncoder = microphoneEncoder = null;
                }
            }
        }
    }

    private void EnsureTrack(AudioCapture capture, RingBuffer ring, bool microphone, ref string? error)
    {
        var previous = microphone ? microphoneEncoder : audioEncoder;
        if (previous is { Failed: false }) return;
        IAudioEncoder? next = null;
        try
        {
            if (microphone)
            {
                capture.MicrophoneSink = null;
                microphoneEncoder = null;
            }
            else
            {
                capture.Sink = null;
                audioEncoder = null;
            }
            previous?.Dispose();
            next = StartAudioEncoder(capture, microphone);
            next.StartDrain(ring);
            SeedTimeline(next, capture.SampleRate, ring);
            if (microphone)
            {
                capture.MicrophoneSink = next.Write;
                microphoneEncoder = next;
            }
            else
            {
                capture.Sink = next.Write;
                audioEncoder = next;
            }
            next = null;
            error = null;
        }
        catch (Exception ex)
        {
            if (ex.Message != error)
                Report($"{(microphone ? "Microphone" : "System audio")} encoder unavailable: {ex.Message}. Retrying.");
            error = ex.Message;
        }
        finally { next?.Dispose(); }
    }

    private void SeedTimeline(IAudioEncoder opened, int rate, RingBuffer ring)
    {
        if (ring.LatestTimestamp is { } latest)
        {
            var end = latest + (AudioTimeline.SamplesPerFrame / (double)rate);
            opened.Write([], (long)((masterZeroSeconds + end) * 10_000_000));
        }
    }

    private void OpenAudio()
    {
        AudioCapture? capture = null;
        IAudioEncoder? opened = null;
        try
        {
            // First, so that the last sound of the old encoder is in the history before any of the new one.
            try { audio?.Dispose(); }
            finally { DisposeAudioEncoders(); }
            audio = null;
            audioEncoder = null;

            var device = config.AudioDevice;
            capture = new AudioCapture(stopwatch, device, audioFormat, config.IgnoreDiscord);
            opened = StartAudioEncoder(capture);
            opened.StartDrain(audioRing!);

            // Behind an old encoder the new one starts where that one ended, and so fills the time between
            // with silence like any other pause. A player does not show a hole in a sound track: it plays
            // on, and everything behind the hole comes too early.
            SeedTimeline(opened, capture.SampleRate, audioRing!);

            capture.Sink = opened.Write;
            // lifecycle serializes startup with pause and shutdown. Taking the video lock here
            // would also keep pause out of lifecycle for the duration of a blocked pipe write.
            if (!IsActive(generation))
                return;
            // The tray may have enabled exclusion while AAC was opening. Publish
            // for subsequent edits, then reconcile before the first loopback packet.
            (audio, audioEncoder) = (capture, opened);
            if (device != config.AudioDevice)
                capture.SwitchDevice(config.AudioDevice);
            capture.ApplySettings(config);
            capture.Start();
            Report($"Audio: system loopback [{capture.Format}]");
            (audioFormat, audioProblem) = (capture.OutputFormat, null);
            (capture, opened) = (null, null);
        }
        catch (Exception ex)
        {
            // Twice a minute for as long as it lasts: one line says it as well as thousands.
            if (audioProblem != ex.Message)
                Report($"Audio: no sound is recorded ({ex.GetType().Name}: {ex.Message}); trying again until it is.");
            audioProblem = ex.Message;
        }
        finally
        {
            if (capture is not null)
            {
                audio = null;
                audioEncoder = null;
                try { capture.Dispose(); }
                finally { opened?.Dispose(); }
            }
        }
    }

    /// <summary>
    /// Builds the audio encoder the config asked for, falling back to ffmpeg if the MFT path cannot be
    /// set up here.
    ///
    /// The fallback is automatic and loud on purpose. A machine without a usable AAC MFT still has to
    /// record audio, and a recorder that silently captured nothing would be discovered much later --
    /// when a clip had no sound. Saying "fell back" is the whole difference.
    /// </summary>
    private IAudioEncoder StartAudioEncoder(AudioCapture source, bool microphone = false)
    {
        IAudioEncoder Ffmpeg() => new FfmpegAudioEncoder(microphone ? videoPath! + ".mic.mp4" : videoPath!, source, masterZeroSeconds, logsDirectory);

        if (string.Equals(config.AudioEncoder, "ffmpeg", StringComparison.OrdinalIgnoreCase))
            return Ffmpeg();

        try
        {
            return MfAudioEncoder.Start(source.OutputFormat, masterZeroSeconds);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            var refusal = $"Media Foundation cannot encode it ({ex.GetType().Name}: {ex.Message})";
            try
            {
                var fallback = Ffmpeg();
                Report($"Audio: {refusal}; the sound goes through ffmpeg instead.");
                return fallback;
            }
            catch (InvalidOperationException problem)
            {
                throw new InvalidOperationException($"{refusal}, and {problem.Message}", problem);
            }
        }
    }

    /// <summary>The console alone is not evidence: the tray hides it.</summary>
    private static void Report(string message)
    {
        Console.WriteLine(message);
        UpdateService.LogDiagnostic(message);
    }
}
