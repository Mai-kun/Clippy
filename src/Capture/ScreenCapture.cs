using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;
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

    // Replaced together, by StartAudio, and only under sync.
    private AudioCapture? audio;
    private IAudioEncoder? audioEncoder;

    /// <summary>
    /// Retargets the live loopback to another render endpoint, from the tray's Audio Device menu.
    /// While there is none, the choice simply joins the config that the recorder reads when it opens
    /// the device.
    /// </summary>
    public void SwitchAudioDevice(string deviceIdOrName) => audio?.SwitchDevice(deviceIdOrName);

    /// <summary>
    /// The --updated announcement: the summary of what changed travels in the marker file the
    /// apply wrote before the restart; a missing one degrades to the generic card.
    /// </summary>
    private static void AnnounceUpdateCompleted() =>
        NotificationCenter.UpdateCompletedFromMarker(UpdateService.CurrentVersion);

    /// <summary>
    /// Writes the last <paramref name="durationSeconds"/> still held in the rings to an MP4 file.
    /// The caller holds <see cref="UpdateService.ExportSlot"/>: one export at a time, and nothing it
    /// reads is taken down under it. The encoders keep pushing meanwhile.
    /// </summary>
    /// <param name="endSeconds">Where the clip ends on the capture clock; now, when it is not given.</param>
    public string? ExportClip(double durationSeconds, double? endSeconds = null)
    {
        // One encoder for the whole export. A resolution change or a driver reset replaces the field
        // while this runs, and a clip needs the parameter sets its own packets were encoded with.
        var source = encoder;
        if (videoRing is null || audioRing is null || source?.Format is not { } format)
        {
            Console.WriteLine("Export: nothing to export yet (recorder not started or no picture encoded).");
            return Refuse(problem ?? NotStarted);
        }

        // Snapshot the clock first, then both slices. Slice copies, so the packets stay valid even
        // though the drain threads keep pushing while this runs.
        var to = endSeconds ?? stopwatch.Elapsed.TotalSeconds;
        var from = to - durationSeconds;

        // STALENESS. If the pipeline died -- ffmpeg exited, NVENC reset, the frame pool stalled --
        // the ring simply stops filling and still looks healthy. Without this check F9 happily cuts a
        // clip out of frozen frames and the user gets a video that plays but shows nothing new.
        if (videoRing is { Count: > 0 })
        {
            var staleFor = to - videoRing.NewestSeconds;
            if (staleFor > MaxCaptureStalenessSeconds)
            {
                Console.WriteLine($"Export: capture pipeline FROZEN -- the newest frame is " +
                    $"{staleFor:F1}s old (limit {MaxCaptureStalenessSeconds:F0}s). " +
                    "Refusing to export stale frames; the encoder or the capture source has stopped.");
                return Refuse(problem ?? $"No new picture for {staleFor:F0} seconds");
            }
        }

        // FREE SPACE. A 3-minute clip is a few hundred MB, and a half-written mp4 is worse than
        // no clip, so check before building anything.
        var clipsDirectory = ClipsDirectory;
        try
        {
            var target = Path.GetFullPath(clipsDirectory);
            var root = Path.GetPathRoot(target);
            if (root is not null)
            {
                var free = new DriveInfo(root).AvailableFreeSpace;
                if (free < MinFreeSpaceBytes)
                {
                    Console.WriteLine($"Export: not enough free space on {root} -- " +
                        $"{free / 1048576:F0} MB available, " +
                        $"{MinFreeSpaceBytes / 1048576:F0} MB required. Clip not written.");
                    return Refuse($"Only {free / 1048576:F0} MB free on {root}");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // If the free-space check itself cannot run, do not block a working export over it.
            Console.WriteLine($"Export: free-space check skipped ({ex.GetType().Name}: {ex.Message}).");
        }

        // Both tiers: the RAM head first, then (for a clip longer than RamHeadSeconds) the disk
        // tail spliced on. See DiskSpooler.SliceHybrid for why this order cannot lose or duplicate
        // a packet that was evicted mid-export. The sound goes back as far as the video does.
        var videoPackets = ClipBuilder.SliceFromKeyframe(videoRing, videoSpool, from, to);
        var start = videoPackets.Count > 0 ? videoPackets[0].CaptureClockSeconds : from;
        var audioPackets = DiskSpooler.SliceHybrid(audioRing, audioSpool, start, to);

        // A replacement that writes the same kind of stream went on in the same history.
        var current = encoder;
        if (!ReferenceEquals(source, current) && current?.Format?.SameAs(format) != true)
        {
            Console.WriteLine("Export: the video pipeline restarted during the export; its packets do not match.");
            ReleaseExportMemory();
            return Refuse("The display changed, try again");
        }

        // An empty audio slice gives a clip without sound, not a refusal: loopback capture sometimes
        // delivers nothing at all, and throwing the video away as well would be the worse failure.
        var clip = ClipBuilder.Build(format, videoPackets, audioPackets);
        UpdateService.LogDiagnostic($"Export: video {videoPackets.Count} pkts, " +
            $"last frame from the screen {Math.Max(0, to - lastFrameTime.TotalSeconds):F1} s before the end, " +
            $"audio {audioPackets.Count} pkts behind {clip?.SilentFrames ?? 0} silent frames; " +
            (audio is null ? "audio capture is OFF" : audio.TakeLevelReport()));
        if (clip is null)
        {
            ReleaseExportMemory();
            return Refuse("Nothing has been recorded yet");
        }

        // The folder can be deleted, or changed in the tray, while the recorder runs.
        Directory.CreateDirectory(clipsDirectory);
        var path = PlatformClipPath.ClipPath(clipsDirectory, DateTime.Now);
        clip.Writer.BuildToFile(path);
        Console.WriteLine($"Export: wrote {path} ({clip.Writer.SampleCount} samples)");

        // The clip bytes are on disk and nothing points at them any more, but the GC does not hand the
        // pages back to Windows on its own: the heap stays reserved and the task manager keeps showing
        // every earlier export still resident. Collecting and trimming here is what stops the working
        // set from climbing one clip's worth at a time. It costs a short pause once per export, which
        // is the right place to pay it.
        ReleaseExportMemory();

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
        NotificationCenter.ClipSaved(clip.Seconds, FileMegabytes(path),
            soundIsDown: withAudio && !disposed && audioEncoder is not { Failed: false });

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
    private void TimedExport()
    {
        UpdateService.ExportSlot.Wait();
        try
        {
            GuardedExport(exportDurationSeconds ?? 10);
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
    private string? GuardedExport(double seconds, double? endSeconds = null)
    {
        try
        {
            return ExportClip(seconds, endSeconds);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Export failed: {ex.GetType().Name}: {ex.Message}");
            CrashLog.Write($"EXPORT: {ex}");

            // A throw can happen with a whole clip's worth of slices still referenced by the frames
            // that are unwinding right now. Without this the recorder keeps those buffers until the
            // next export, so a failed F9 is exactly when the memory spike is least welcome.
            ReleaseExportMemory();
            return Refuse(ex.Message);
        }
    }

    /// <summary>
    /// Tells the player that there is no clip. With a sound, as a saved one has: over a game that has the
    /// screen to itself no card is seen.
    /// </summary>
    private string? Refuse(string reason)
    {
        NotificationCenter.ClipNotSaved(reason);
        if (config.PlaySoundNotification)
            ExportNotification.PlayNotSaved();
        return null;
    }

    /// <summary>
    /// The video encoder, behind its interface. Everything downstream -- rings, timestamps, the
    /// aligner, the muxer -- depends on this abstraction and not on ffmpeg, which is what makes
    /// swapping the encoder a change that cannot reach the A/V alignment.
    /// </summary>
    private IVideoEncoder? encoder;

    // Phase 4: the encoders feed these in-memory rings instead of writing files, and a clip is
    // produced by slicing them. The only thing the two share is the capture clock on each packet.
    // Since the hybrid-storage stage the rings are only the RAM HEAD: they hold the freshest
    // RamHeadSeconds, and everything they trim is handed to the DiskSpooler instead of being lost,
    // so the exportable history still spans ReplayHistorySeconds in total (RAM + disk).
    private RingBuffer? videoRing;
    private RingBuffer? audioRing;

    /// <summary>Tier 2 for each stream; created together with its ring and disposed with the run.</summary>
    private DiskSpooler? videoSpool;
    private DiskSpooler? audioSpool;
    private int videoWidth;
    private int videoHeight;

    // How much stays in RAM. 32 s is the shortest window that still serves a 30 s F8 clip with margin,
    // and every second of it is paid for twice -- once in memory and once in disk writes. At 6 Mbit/s
    // the head holds ~25 MB instead of the ~35 MB a 45 s window cost, which is most of the idle-RAM
    // difference between the two settings. The old 190 s ring was what cost 250+ MB; this is a trim,
    // not a redesign.
    private const double RamHeadSeconds = 32;

    // Phase 7 safety limits. A capture that has not produced a frame for this long is broken, and
    // exporting its ring would hand the user a plausible-looking but stale clip.
    private const double MaxCaptureStalenessSeconds = 5.0;

    // A 3-minute clip runs to a few hundred MB, and a half-written mp4 is worse than no clip.
    private const long MinFreeSpaceBytes = 300L * 1024 * 1024;

    /// <summary>
    /// Hands back everything an export allocated, on EVERY path out of it.
    ///
    /// A 3-minute export is the largest allocation the recorder makes outside the ring itself: the
    /// disk tail and the RAM head arrive as fresh arrays, the muxer holds them until mdat is written,
    /// and only then does the work become garbage. Collecting on the success path alone left the two
    /// refusal paths -- an empty slice and "no keyframe in the requested window" -- sitting on a whole
    /// clip's worth of buffers until the next export happened to run, which is exactly the kind of
    /// memory that only shows up when someone opens the task manager right after a failed F9.
    /// </summary>
    private static void ReleaseExportMemory()
    {
        PacketBufferPool.Trim();
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        TrimWorkingSet();
    }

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


    /// <summary>
    /// Asks Windows to drop this process's resident pages, so the task manager stops showing memory
    /// the process is not currently using.
    /// </summary>
    /// <remarks>
    /// EmptyWorkingSet decommits the pages rather than freeing them: they are faulted back in on the
    /// next access. That makes it a reporting fix as much as a real one -- the heap is still reserved,
    /// and the pages cost a fault each time they come back. It is called once per export, after the
    /// bytes are already on disk and while the ring is refilling anyway, so there is nothing hot to
    /// fault back in. Failure is ignored on purpose: it is an optimisation, and a recorder that
    /// refuses to save a clip because the trim failed would be a worse outcome than a larger task
    /// manager number.
    /// </remarks>
    private static void TrimWorkingSet()
    {
        try
        {
            using var self = System.Diagnostics.Process.GetCurrentProcess();
            EmptyWorkingSet(self.Handle);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Export: could not trim the working set ({ex.GetType().Name}); the clip is saved regardless.");
        }
    }

    [System.Runtime.InteropServices.LibraryImport("psapi.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static partial bool EmptyWorkingSet(nint hProcess);

    private TimeSpan lastFrameTime;
    private TimeSpan lastFpsLogTime;
    private int framesSinceFpsLog;
    private int frameCount;
    private bool disposed;

    // A high-refresh display delivers more than a replay clip needs. What is over MaxFps goes no further
    // than OnFrameArrivedCore: no GPU copy, no encode.
    private readonly FrameLimiter limiter = new(1.0 / MaxFps);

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
    /// Content slower than this comes out under the requested bitrate, with the same bits per frame.
    /// </remarks>
    private const int MaxFps = 60;

    /// <summary>
    /// Opens nothing, so that it cannot fail or take long: the tray icon, which is how Clippy says what is
    /// wrong and how it is closed, only comes after this.
    /// </summary>
    private ScreenCapture(string outputDirectory, ClippyConfig? config = null)
    {
        this.config = config ?? ClippyConfig.Load();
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

        framePool.FrameArrived += OnFrameArrived;
        item.Closed += OnItemClosed;
    }

    private void CloseCapture()
    {
        heldFrame?.Dispose();
        heldFrame = null;
        if (item is not null)
            item.Closed -= OnItemClosed;
        if (framePool is not null)
            framePool.FrameArrived -= OnFrameArrived;
        session?.Dispose();
        framePool?.Dispose();
        session = null;
        framePool = null;
        item = null;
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
            hotkeysEnabled = options.Hotkeys,
            exportAtSeconds = options.ExportAt,
            exportDurationSeconds = options.ExportDuration,
            followsConfigFolder = untilExit,
        };

        // The tray owns the process lifetime: "Exit" has to run the same teardown as Ctrl+C, or
        // stopping from the menu would leave the ffmpeg pipes and the ring buffer unwritten.
        using var trayIcon = options.Tray ? new TrayIcon(capture.Config, () => capture.ClipsDirectory, capture.RequestStop) : null;
        trayIcon?.Start();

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

            if (options.Updated)
            {
                AnnounceUpdateCompleted();
            }

            // Fire and forget, deliberately. This is a network call on the way to recording, and a
            // user whose network hangs must still get their recorder running now, not in ten seconds.
            if (options.Config.CheckForUpdates)
                _ = Task.Run(UpdateService.CheckInBackgroundAsync);
        }

        return capture.Capture(options.Duration);
    }

    private int Capture(TimeSpan? duration)
    {
        Console.WriteLine($"Capture output: {outputDirectory}");
        Console.WriteLine("Waiting for frames from Windows.Graphics.Capture.");

        ConsoleCancelEventHandler cancelHandler = (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            Stop("Ctrl+C received");
        };
        Console.CancelKeyPress += cancelHandler;

        double History() => DiskSpooler.ReplayHistorySeconds(config, duration);
        if (videoPath is not null)
        {
            Console.WriteLine($"Recording [{videoEncoder}] into a hybrid ring: {RamHeadSeconds:F0}s RAM head + " +
                              $"disk spool up to {History():F0}s total.");
            Console.WriteLine("Nothing is written until an export happens (F8 saves 30 s, F9 saves 3 min).");

            // Tier 2 first: the ring needs its eviction sink at construction time, because the very
            // first trim can happen on the first Push after the head fills.
            //
            // The spool's limit is a DISK SPAN, not the total history: its cutoff runs on evicted
            // packet time, which already sits RamHeadSeconds behind the wall clock (the RAM head
            // holds everything newer). 145 s of disk + 45 s of RAM = the same 190 s total replay
            // depth the old all-RAM ring had, give or take one 45 s segment of granularity.
            videoSpool = new DiskSpooler("video", () => History() - RamHeadSeconds);
            audioSpool = new DiskSpooler("audio", () => History() - RamHeadSeconds);
            videoRing = new RingBuffer(RamHeadSeconds, isVideo: true) { OnEvicted = videoSpool.Evict };
            audioRing = new RingBuffer(RamHeadSeconds, isVideo: false) { OnEvicted = audioSpool.Evict };
        }
        PrepareFolders();

        // Declared outside the try so the teardown in the finally can still change the answer: a
        // shutdown that failed must not report success to whatever started this run.
        var exitCode = 0;

        try
        {
            // Phase 6: the low-level keyboard hook only records the key and signals an event; a
            // dedicated worker thread performs the export. Not a pool thread -- an export takes
            // seconds, and the pool is shared with everything else in the process.
            // Before the recording, which can take its time to start: a key pressed until then is
            // answered with the reason.
            HotkeyService? hotkeys = null;
            if (hotkeysEnabled)
            {
                hotkeys = new HotkeyService(seconds => GuardedExport(seconds), config);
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
                Recover();

            using var healthTimer = new Timer(_ => CheckCaptureHealth(), null, HealthCheckInterval, HealthCheckInterval);
            using var audioTimer = withAudio ? new Timer(_ => StartAudio(), null, TimeSpan.Zero, AudioCheckInterval) : null;
            using var timer = duration is { } timeout
                ? new Timer(_ => Stop($"capture duration {timeout.TotalSeconds:F0}s elapsed"), null, timeout, Timeout.InfiniteTimeSpan)
                : null;

            // The timer callback is a thread-pool thread: an exception thrown out of one of these is
            // unhandled and ends the process, exactly as it would in the frame callback. Guarded
            // here rather than inside ExportClip, which returns null for its own expected refusals
            // and should not have to know who called it.
            using var midExport = exportAtSeconds is { } at
                ? new Timer(_ => TimedExport(), null, TimeSpan.FromSeconds(at), Timeout.InfiniteTimeSpan)
                : null;
            using var memoryTrimTimer = new Timer(_ => BackgroundMemoryTrim(), null, TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(2));

            stopped.Wait();
            var stoppedAt = stopwatch.Elapsed.TotalSeconds;
            Console.WriteLine($"Capture stopped after {frameCount} frames.");

            // A clip that is being written gets finished, and no other one begins: what an export reads
            // is about to be taken down. Never given back.
            if (tray is not null)
                tray.saveClip = null;
            UpdateService.ExportSlot.Wait(UpdateService.ExportWait);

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
            if (duration is null)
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

                // The final export (in the try above) has already read both tiers; now the disk tail
                // can close its files, as nothing pushes into it any more.
                videoSpool?.Dispose();
                audioSpool?.Dispose();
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
        // Under the lock that every picture is encoded under, so that none is on its way into the encoder.
        lock (sync)
        {
            disposed = true;
            encoder?.Dispose();
        }

        // The capture first, because it feeds the encoder.
        audio?.Dispose();
        audioEncoder?.Dispose();
    }

    private void OnFrameArrived(Direct3D11CaptureFramePool _, object __)
    {
        // This runs on a WinRT-dispatched thread the CLR does not own, and an unhandled exception
        // there takes the WHOLE process down with no message and no exit code worth reading. That is
        // what "it recorded for a while and then simply vanished" looked like: one COM failure inside
        // TryGetNextFrame -- routine when a monitor is reconfigured or a session is locked -- and
        // the process was gone before any of the orderly teardown in Capture could run.
        try
        {
            OnFrameArrivedCore();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[wgc] frame callback threw ({ex.GetType().Name}: {ex.Message}). " +
                "Skipping this frame; recording continues.");

            // One line for a whole run of them: there can be 60 a second.
            if (!frameFailed)
                UpdateService.LogDiagnostic($"Capture: a frame was skipped ({ex.GetType().Name}: {ex.Message}).");
            frameFailed = true;
        }
    }

    private void OnFrameArrivedCore()
    {
        lock (sync)
        {
            // Not the sender: that one can have been closed while this waited for the lock.
            if (disposed || framePool is not { } pool)
                return;

            var frame = pool.TryGetNextFrame();
            if (frame is null)
                return;

            // From here on the frame belongs to heldFrame, on every way out of this method. That covers
            // the ones the limiter skips: the last of a burst is what stays on the screen.
            HoldFrame(frame);

            // An encoder that ended is replaced by CheckCaptureHealth.
            if (videoPath is not null && encoder is not { Failed: false })
                return;

            if (frame.ContentSize.Width != videoWidth || frame.ContentSize.Height != videoHeight)
            {
                var size = frame.ContentSize;
                HoldFrame(null);
                // Before the textures go: the direct encoder has one of them registered.
                encoder?.Dispose();
                pool.Recreate(
                    direct3DDevice,
                    DirectXPixelFormat.B8G8R8A8UIntNormalized,
                    FramePoolBufferCount,
                    size);

                RestartVideoPipeline(size.Width, size.Height);
                Console.WriteLine($"[wgc] Resolution changed to {size.Width}x{size.Height}, encoder restarted.");
                return;
            }

            var currentFrame = ++frameCount;
            LogFrameTiming();

            if (videoPath is not null)
            {
                // The time is the frame's OWN SystemRelativeTime -- the QPC at which the compositor
                // rendered it -- not the moment OnFrameArrived runs. Taking the arrival time stamps
                // every frame later than it really appeared, by however long the event dispatch and
                // the GPU copy took, and that lands directly on the A/V offset. Like the audio's
                // qpcPosition it is that clock in real time (100 ns units), not in counter ticks, so
                // the stopwatch origin is subtracted once and both tracks share one hardware clock.
                var captureSeconds = frame.SystemRelativeTime.TotalSeconds - masterZeroSeconds;
                if (!limiter.Admit(captureSeconds))
                    return;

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
    /// The capture item died. WGC raises this when the captured display goes away, and it says nothing
    /// about whether recording should end. CheckCaptureHealth opens a new one.
    ///
    /// It used to call Stop, which unwound Capture, exported, and exited the process. For a tray
    /// recorder whose whole job is to sit in the background, an unrelated monitor hiccup silently
    /// ending the session -- with no window left to report it in -- is the wrong answer, and it is
    /// indistinguishable to the user from a crash. The user still quits from the tray, deliberately.
    /// </summary>
    private void OnItemClosed(GraphicsCaptureItem _, object __)
    {
        Console.WriteLine("[wgc] the capture item was closed (display reconfigured or unplugged). " +
            "Recording state is kept; capture restarts as soon as there is a display.");
        captureLost = true;
    }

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

    private bool directWorked;
    private int directRefusals;

    private const string NotStarted = "Recording has not started yet";

    /// <summary>
    /// Why there is no recording right now, in words for the player, or null. Only ever a text: whether a
    /// clip can be saved depends on the history alone.
    /// </summary>
    private volatile string? problem = NotStarted;

    /// <summary>
    /// True until there is a capture, and again when it is lost. Set by WGC's own thread without the lock,
    /// hence volatile.
    /// </summary>
    private volatile bool captureLost = true;
    private bool deviceLost = true;
    private readonly RecoveryBackoff recovery = new();
    private bool failureShown;

    /// <summary>The monitor that is captured, and whether the last check found another one in its place.</summary>
    private nint capturedMonitor;
    private bool monitorChanged;
    private int healthCheckRunning;
    private bool frameFailed;

    /// <summary>The newest picture of the screen, kept so that a still one can be encoded again.</summary>
    private Direct3D11CaptureFrame? heldFrame;
    private double lastEncodeSeconds;
    private double lastCaptureSeconds = double.NegativeInfinity;

    private void HoldFrame(Direct3D11CaptureFrame? frame)
    {
        heldFrame?.Dispose();
        heldFrame = frame;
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
        using var texture = CaptureInterop.GetTexture(frame.Surface);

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
        if (Interlocked.Exchange(ref healthCheckRunning, 1) != 0)
            return; // the previous check is still waiting for a display

        try
        {
            lock (sync)
            {
                if (disposed || stopped.IsSet)
                    return;

                if (recovery.Observe(videoRing?.NewestSeconds ?? lastFrameTime.TotalSeconds))
                {
                    failureShown = false;
                    UpdateService.LogDiagnostic($"Capture: recording at {videoWidth}x{videoHeight}.");
                }

                // A dead encoder takes the same way as a lost device, which is often what killed it.
                var encoderDown = videoPath is not null && encoder is not { Failed: false };
                if (!deviceLost && (encoderDown || d3d11Device!.DeviceRemovedReason.Failure))
                {
                    // Up to the second time: an attempt that went well may only just be behind us.
                    if (recovery.Attempts <= 1)
                        UpdateService.LogDiagnostic($"Capture: the {(encoderDown ? "video encoder is down" : "graphics device is lost")} " +
                            $"(device status 0x{d3d11Device!.DeviceRemovedReason.Code:X8}); rebuilding.");
                    deviceLost = true;
                    captureLost = true;
                }

                if (!captureLost && PrimaryMonitorChanged())
                {
                    UpdateService.LogDiagnostic("Capture: another monitor is the primary one now; recording that one.");
                    captureLost = true;
                }

                if (!captureLost)
                {
                    KeepAlive();
                    return;
                }

                problem ??= "The screen capture is restarting";
                if (!recovery.Due(stopwatch.Elapsed.TotalSeconds))
                    return;
            }

            Recover();
        }
        catch (Exception ex)
        {
            captureLost = true;
            if (ex is NoEncoderException)
                recovery.NoEncoder(stopwatch.Elapsed.TotalSeconds);

            // A laptop can sit without a display for days; one line says it as well as thousands.
            var reason = (ex as NoEncoderException)?.Reason ?? "The screen cannot be captured right now";
            if (recovery.Attempts <= 1 || reason != problem)
                UpdateService.LogDiagnostic($"Capture: not running ({ex.GetType().Name}: {ex.Message}); trying again until it is.");
            Console.WriteLine($"[wgc] recovery attempt {recovery.Attempts} failed ({ex.Message}).");
            problem = reason;

            // Not at once, as most of what fails is there a second later. Without a display there is
            // nobody to read it, and nothing wrong.
            if (recovery.Attempts >= 3 && !failureShown && CaptureInterop.PrimaryMonitor() != 0)
            {
                failureShown = true;
                Tell("Not Recording", reason, notRecording: true);
            }
        }
        finally
        {
            // Every way out passes here while a clip is still being finished, which can take a while.
            tray?.SetTip(stopped.IsSet ? "Clippy - closing"
                : problem is { } reason ? $"Clippy - not recording: {reason}"
                : "Clippy - recording");
            Volatile.Write(ref healthCheckRunning, 0);
        }
    }

    /// <summary>
    /// One attempt to record: at the start, and whenever some part of the capture was lost. Throws when it
    /// does not succeed.
    /// </summary>
    private void Recover()
    {
        lock (sync)
        {
            recovery.Begin(stopwatch.Elapsed.TotalSeconds);

            // Before the textures and the device go: the direct encoder has one of them registered.
            if (deviceLost)
                encoder?.Dispose();
            CloseCapture();
        }

        if (!GraphicsCaptureSession.IsSupported())
            throw new PlatformNotSupportedException("Windows.Graphics.Capture is unavailable on this system.");

        // Outside the lock: this sleeps between its own tries while the display settles.
        var target = CaptureInterop.CreateItemForPrimaryMonitor(out var monitor);
        lock (sync)
        {
            if (disposed || stopped.IsSet)
                return;

            // From here on the new item can be lost as well.
            captureLost = false;
            RestoreCapture(target);
            capturedMonitor = monitor;
            problem = null;
        }
    }

    /// <summary>
    /// After a sleep the monitors come back one by one, and the capture starts on the first of them. Nothing
    /// ends that capture when the real primary monitor follows, nor when the player chooses another one.
    /// Twice in a row, because in between Windows can name a monitor that is gone a moment later.
    /// </summary>
    private bool PrimaryMonitorChanged()
    {
        var primary = CaptureInterop.PrimaryMonitor();
        var changedBefore = monitorChanged;
        monitorChanged = primary != 0 && primary != capturedMonitor;
        return monitorChanged && changedBefore;
    }

    private void KeepAlive()
    {
        if (encoder is not { } target || heldFrame is not { } frame)
            return;
        if (stopwatch.Elapsed.TotalSeconds - lastEncodeSeconds < KeepAliveSeconds)
            return;

        var now = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
        EncodeFrame(target, frame, now - masterZeroSeconds);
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
            var newDevice = CreateD3D11Device(target.Size.Width, target.Size.Height, out var newContext);
            var (oldDevice, oldContext, oldDirect3D) = (d3d11Device, d3d11Context, direct3DDevice);
            ReleaseStagingTexture();
            d3d11Device = newDevice;
            d3d11Context = newContext;
            direct3DDevice = CaptureInterop.CreateDirect3DDevice(newDevice);
            oldDirect3D?.Dispose();
            oldContext?.Dispose();
            oldDevice?.Dispose();

            RestartVideoPipeline(target.Size.Width, target.Size.Height);
        }

        OpenCapture(target);
        session!.StartCapture();
        deviceLost = false;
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
                Console.WriteLine($"Capture FPS: {framesSinceFpsLog / elapsedSinceLog.TotalSeconds:F1}; last interval: {interval.TotalMilliseconds:F1} ms.");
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
    private void RestartVideoPipeline(int newWidth, int newHeight)
    {
        if (videoPath is not null && videoRing is { } ring)
        {
            // Its last pictures go into the ring, and must not end up behind those of the new one.
            encoder?.Dispose();
            var replacement = StartVideoEncoder(videoPath, newWidth, newHeight);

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
            encoder = replacement;
            Console.WriteLine($"Encoding {newWidth}x{newHeight} into the ring.");
        }

        videoWidth = newWidth;
        videoHeight = newHeight;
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
            if (TryCreateNvencDirect(width, height, config.UseHevc, out refusal) is { } direct)
                return direct;

            // The same GPU often encodes one codec and not the other: H.264 on NVENC ends at 4096 pixels,
            // which a wide desktop exceeds, and the first generations have no HEVC. The other codec is
            // still far better than ffmpeg, which could only offer the refused H.264 or the CPU.
            if (TryCreateNvencDirect(width, height, !config.UseHevc, out var otherRefusal) is { } other)
            {
                var (refused, used) = config.UseHevc ? ("HEVC", "H.264") : ("H.264", "HEVC");
                UpdateService.LogDiagnostic(
                    $"Video: the graphics card does not encode {refused} at {width}x{height} ({refusal}); recording in {used}.");

                // Only this way round does the player have to know: H.264 plays everywhere, HEVC does not.
                if (!config.UseHevc && !codecSwapShown)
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
                clipPath, width, height, MaxFps, wanted, config.VideoBitrateMbps, logsDirectory);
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
    private static void Tell(string title, string reason, bool notRecording = false) =>
        Task.Run(() => NotificationCenter.RecorderNotice(title, reason, notRecording));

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
            d3d11Device!, width, height, MaxFps, config.VideoBitrateMbps * 1_000_000, hevc, out refusal);
        if (opened is not null)
            (directWorked, directRefusals) = (true, 0);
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
    private void ReleaseStagingTexture()
    {
        stagingTexture?.Dispose();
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
        ReleaseStagingTexture();
        direct3DDevice?.Dispose();
        d3d11Context?.Dispose();
        d3d11Device?.Dispose();
        stopped.Dispose();
    }

    private const uint NvidiaVendorId = 0x10DE;

    /// <summary>
    /// Opens the default graphics adapter: it drives the display, so the pictures are there already.
    /// </summary>
    /// <remarks>
    /// On a laptop with two the default one is the integrated one, and NVENC is on the other. That one is
    /// taken if NVENC opens there, because not every NVIDIA chip has it. Windows then copies the pictures
    /// across.
    /// </remarks>
    private ID3D11Device CreateD3D11Device(int width, int height, out ID3D11DeviceContext context)
    {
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

                    if (OpenAdapter(adapter, out var nvidia, out context).Failure)
                        continue;
                    if (HasNvenc(nvidia, width, height))
                    {
                        UpdateService.LogDiagnostic($"Capture: using {description.Description}, which is not the default adapter, for its NVENC.");
                        return nvidia;
                    }

                    context.Dispose();
                    nvidia.Dispose();
                }
            }
        }

        var result = OpenAdapter(null, out var device, out context);
        if (result.Failure)
            throw new InvalidOperationException($"D3D11CreateDevice failed: {result.Description}");

        return device;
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

    /// <summary>Opens a session and closes it again. Either codec will do, as for the recording itself.</summary>
    private bool HasNvenc(ID3D11Device device, int width, int height)
    {
        foreach (var hevc in new[] { config.UseHevc, !config.UseHevc })
        {
            using var session = NvencDirectVideoEncoder.TryCreate(
                device, width, height, MaxFps, config.VideoBitrateMbps * 1_000_000, hevc, out _);
            if (session is not null)
                return true;
        }

        return false;
    }

    /// <summary>How often the sound is checked, and so how long it is missing after its encoder failed.</summary>
    private static readonly TimeSpan AudioCheckInterval = TimeSpan.FromSeconds(30);

    private int audioStarting;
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
        if (audioEncoder is { Failed: false } || Interlocked.Exchange(ref audioStarting, 1) != 0)
            return;

        AudioCapture? capture = null;
        IAudioEncoder? opened = null;
        try
        {
            // First, so that the last sound of the old encoder is in the history before any of the new one.
            audio?.Dispose();
            audioEncoder?.Dispose();

            capture = new AudioCapture(stopwatch, config.AudioDevice, audioFormat);
            opened = StartAudioEncoder(capture);
            opened.StartDrain(audioRing!);

            // Behind an old encoder the new one starts where that one ended, and so fills the time between
            // with silence like any other pause. A player does not show a hole in a sound track: it plays
            // on, and everything behind the hole comes too early.
            if (audioRing!.Count > 0)
            {
                var end = audioRing.NewestSeconds + (AudioTimeline.SamplesPerFrame / (double)capture.SampleRate);
                opened.Write([], (long)((masterZeroSeconds + end) * 10_000_000));
            }

            capture.Sink = opened.Write;
            lock (sync)
            {
                if (disposed)
                    return;
                (audio, audioEncoder) = (capture, opened);
            }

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
            capture?.Dispose();
            opened?.Dispose();
            Volatile.Write(ref audioStarting, 0);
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
    private IAudioEncoder StartAudioEncoder(AudioCapture source)
    {
        IAudioEncoder Ffmpeg() => new FfmpegAudioEncoder(videoPath!, source, masterZeroSeconds, logsDirectory);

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

internal static partial class CaptureInterop
{
    private const uint MonitorDefaultToPrimary = 1;

    private static readonly Guid GraphicsCaptureItemIid = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    private static readonly Guid Texture2DIid = new("6F15AAF2-D208-4E89-9AB4-489535D34F9C");

    /// <summary>
    /// Waits between CreateForMonitor tries, in milliseconds. One extra try follows the last delay,
    /// so the loop runs four times over about two and a half seconds.
    /// </summary>
    /// <remarks>
    /// A healthy machine pays nothing: the first try returns and no sleep ever happens. The delays
    /// only run on a machine whose display topology is mid-churn, and a couple of seconds is what
    /// a monitor waking up or an HDR flip needs to settle.
    /// </remarks>
    private static readonly int[] MonitorCreateRetryDelaysMs = [250, 750, 1500];

    /// <summary>The primary monitor, or 0 when Windows has none right now.</summary>
    public static nint PrimaryMonitor()
    {
        var monitor = MonitorFromPoint(new Point { X = 0, Y = 0 }, MonitorDefaultToPrimary);
        return IsMonitorEnumerated(monitor) ? monitor : 0;
    }

    public static GraphicsCaptureItem CreateItemForPrimaryMonitor(out nint monitor)
    {
        // WGC re-validates the HMONITOR against its own view of the display topology, and that view
        // can disagree with user32's for a while: right after the monitor sleeps, after an HDR or
        // resolution change, and on some Windows 11 24H2 builds where Microsoft confirmed
        // CreateForMonitor returning E_INVALIDARG for handles EnumDisplayMonitors still reports --
        // a Windows bug, not a caller error. The field report fixed itself by restarting the app:
        // the fresh process re-read the topology. Retrying here is that same restart, minus asking
        // the user to do anything -- each attempt re-fetches the handle and re-checks it against
        // the current enumeration, so once the display settles the next try goes through.
        var lastProblem = "the primary monitor was never fetched.";
        for (var attempt = 0; ; attempt++)
        {
            monitor = PrimaryMonitor();
            if (monitor == 0)
            {
                lastProblem = "there is no primary HMONITOR in the live display enumeration (the topology may be changing).";
            }
            else
            {
                using var factory = ActivationFactory.Get("Windows.Graphics.Capture.GraphicsCaptureItem");
                var interop = factory.AsInterface<IGraphicsCaptureItemInterop>();

                var hresult = interop.CreateForMonitor(monitor, GraphicsCaptureItemIid, out var item);
                if (hresult >= 0)
                {
                    try
                    {
                        return MarshalInspectable<GraphicsCaptureItem>.FromAbi(item)!;
                    }
                    finally
                    {
                        MarshalInspectable<GraphicsCaptureItem>.DisposeAbi(item);
                    }
                }

                // "Value does not fall within the expected range" is the .NET rendering of
                // E_INVALIDARG; keeping it verbatim means a clippy-error.log from a user greps
                // against the crash reports this retry loop is for.
                lastProblem = $"CreateForMonitor failed with 0x{hresult:X8} " +
                              $"({Marshal.GetExceptionForHR(hresult)?.Message}).";
            }

            if (attempt >= MonitorCreateRetryDelaysMs.Length)
                throw new InvalidOperationException(
                    $"Windows.Graphics.Capture refused the primary monitor after " +
                    $"{MonitorCreateRetryDelaysMs.Length + 1} tries: {lastProblem} " +
                    "E_INVALIDARG on a valid monitor is the known Windows bug (confirmed by Microsoft on some " +
                    "Windows 11 24H2 builds; it also happens right after the display wakes or the topology " +
                    "changes). Updating the display driver, or replugging the display, usually clears it.");

            Console.WriteLine($"Capture: monitor item attempt {attempt + 1} failed: {lastProblem} Retrying.");
            Thread.Sleep(MonitorCreateRetryDelaysMs[attempt]);
        }
    }

    /// <summary>
    /// Checks the handle against the enumeration user32 has right now, the way Chromium checks
    /// before its own CreateForMonitor call: a handle user32 no longer lists would be wasted on
    /// WGC, and the check separates "stale handle, refetch it" from "valid handle, Windows just
    /// refuses it".
    /// </summary>
    private static unsafe bool IsMonitorEnumerated(nint monitor)
    {
        // Two slots in unmanaged memory: [0] the handle being looked for, [1] set to 1 when the
        // callback sees it. An UnmanagedCallersOnly callback cannot reach managed state, so the
        // outcome travels through the LPARAM.
        var state = stackalloc nint[2];
        state[0] = monitor;
        state[1] = 0;
        EnumDisplayMonitors(nint.Zero, nint.Zero, &MonitorEnumCallback, (nint)state);
        return state[1] != 0;
    }

    [UnmanagedCallersOnly]
    private static unsafe int MonitorEnumCallback(nint monitor, nint hdc, nint rect, nint state)
    {
        var slots = (nint*)state;
        if (monitor == slots[0])
            slots[1] = 1;
        return 1; // keep enumerating
    }

    public static IDirect3DDevice CreateDirect3DDevice(ID3D11Device d3d11Device)
    {
        using var dxgiDevice = d3d11Device.QueryInterface<IDXGIDevice>();
        ThrowIfFailed(CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice.NativePointer, out var device));
        try
        {
            return MarshalInspectable<IDirect3DDevice>.FromAbi(device)!;
        }
        finally
        {
            MarshalInspectable<IDirect3DDevice>.DisposeAbi(device);
        }
    }

    public static ID3D11Texture2D GetTexture(IDirect3DSurface surface)
    {
        var access = surface.As<IDirect3DDxgiInterfaceAccess>();
        ThrowIfFailed(access.GetInterface(Texture2DIid, out var texture));
        return new ID3D11Texture2D(texture);
    }

    private static void ThrowIfFailed(int hresult)
    {
        if (hresult < 0)
            Marshal.ThrowExceptionForHR(hresult);
    }

    [LibraryImport("user32.dll")]
    private static partial nint MonitorFromPoint(Point point, uint flags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool EnumDisplayMonitors(nint hdc, nint clipRect,
        delegate* unmanaged<nint, nint, nint, nint, int> callback, nint data);

    [LibraryImport("d3d11.dll", EntryPoint = "CreateDirect3D11DeviceFromDXGIDevice")]
    private static partial int CreateDirect3D11DeviceFromDXGIDevice(nint dxgiDevice, out nint direct3DDevice);

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [GeneratedComInterface]
    [Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal partial interface IGraphicsCaptureItemInterop
    {
        [PreserveSig]
        int CreateForWindow(nint window, in Guid iid, out nint result);

        [PreserveSig]
        int CreateForMonitor(nint monitor, in Guid iid, out nint result);
    }

    [GeneratedComInterface]
    [Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal partial interface IDirect3DDxgiInterfaceAccess
    {
        [PreserveSig]
        int GetInterface(in Guid iid, out nint result);
    }
}

internal static class PngWriter
{
    private static readonly byte[] Signature = [137, 80, 78, 71, 13, 10, 26, 10];

    public static void Write(string path, int width, int height, byte[] bgraPixels)
    {
        var scanlineLength = checked(width * 4 + 1);
        var scanlines = new byte[checked(scanlineLength * height)];

        for (var y = 0; y < height; y++)
        {
            var sourceOffset = y * width * 4;
            var destinationOffset = y * scanlineLength + 1;
            for (var x = 0; x < width; x++)
            {
                var source = sourceOffset + x * 4;
                var destination = destinationOffset + x * 4;
                scanlines[destination] = bgraPixels[source + 2];
                scanlines[destination + 1] = bgraPixels[source + 1];
                scanlines[destination + 2] = bgraPixels[source];
                scanlines[destination + 3] = bgraPixels[source + 3];
            }
        }

        using var output = File.Create(path);
        output.Write(Signature);
        WriteChunk(output, "IHDR", CreateHeader(width, height));

        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
            zlib.Write(scanlines);

        WriteChunk(output, "IDAT", compressed.ToArray());
        WriteChunk(output, "IEND", []);
    }

    private static byte[] CreateHeader(int width, int height)
    {
        var header = new byte[13];
        WriteUInt32BigEndian(header.AsSpan(0, 4), (uint)width);
        WriteUInt32BigEndian(header.AsSpan(4, 4), (uint)height);
        header[8] = 8;
        header[9] = 6;
        return header;
    }

    private static void WriteChunk(Stream output, string type, byte[] data)
    {
        var typeBytes = System.Text.Encoding.ASCII.GetBytes(type);
        WriteUInt32BigEndian(output, (uint)data.Length);
        output.Write(typeBytes);
        output.Write(data);

        var crc = CalculateCrc(typeBytes, data);
        WriteUInt32BigEndian(output, crc);
    }

    private static uint CalculateCrc(byte[] type, byte[] data)
    {
        uint crc = 0xffffffff;
        foreach (var value in type)
            crc = UpdateCrc(crc, value);
        foreach (var value in data)
            crc = UpdateCrc(crc, value);
        return ~crc;
    }

    private static uint UpdateCrc(uint crc, byte value)
    {
        crc ^= value;
        for (var bit = 0; bit < 8; bit++)
            crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0u : 0xedb88320u);
        return crc;
    }

    private static void WriteUInt32BigEndian(Stream output, uint value)
    {
        Span<byte> buffer = stackalloc byte[4];
        WriteUInt32BigEndian(buffer, value);
        output.Write(buffer);
    }

    private static void WriteUInt32BigEndian(Span<byte> buffer, uint value)
    {
        buffer[0] = (byte)(value >> 24);
        buffer[1] = (byte)(value >> 16);
        buffer[2] = (byte)(value >> 8);
        buffer[3] = (byte)value;
    }
}
