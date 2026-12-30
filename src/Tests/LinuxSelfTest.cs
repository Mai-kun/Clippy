#if LINUX
using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

namespace Clippy;

internal sealed partial class LinuxVideoPipeline
{
    internal static string? CheckScaling()
    {
        var (ring, _, _, _) = RingBuffer.CreateReplay(new ClippyConfig(), null, 32);
        var history = new LinuxVideoHistory(ring, null);
        using var pipeline = new LinuxVideoPipeline(Stopwatch.StartNew()) { history = history };
        var config = new ClippyConfig();
        pipeline.ConfigureVideo(config);
        pipeline.SetSize(1920, 1080);
        if (pipeline.Resize || pipeline.HardwareScale.Length != 0)
            return "native dimensions introduced an unnecessary scaler";
        pipeline.BeginStream("libx264");
        history.Enter(pipeline.format);
        ring.Push([1], 0, true);

        config.VideoResolution = "720p";
        pipeline.ConfigureVideo(config);
        config.VideoResolution = "native"; // A retry must retain its original bounds.
        pipeline.SetSize(1920, 1080);
        pipeline.BeginStream("libx264");
        history.Enter(pipeline.format);
        if (ring.Count != 0 || (pipeline.Width, pipeline.Height) != (1280, 720) ||
            !pipeline.HardwareScale.Contains(pipeline.RawCaps) ||
            !pipeline.RawCaps.Contains("width=1280,height=720", StringComparison.Ordinal))
            return "scaled hardware and FIFO output must agree and retire incompatible packets";
        var direct = pipeline.FfmpegArgumentsFor([], "libx264", 6, x11Grab: true);
        if (!direct.Any(s => s.StartsWith("scale=w=1280:h=720:out_color_matrix=bt709", StringComparison.Ordinal)) ||
            !pipeline.FfmpegArgumentsFor([], "libx264", 6).Contains(FfmpegArguments.ToYuv))
            return "scale the X11 source once, preserving the BT.709 conversion";
        pipeline.StoreParameterSet([0x44, 1, 2]);
        ring.Push([1], 0, true);
        pipeline.BeginStream("libx264");
        pipeline.StoreParameterSet([0x44, 1, 2]);
        if (ring.Count != 1) return "an identical HEVC PPS retired compatible pictures";
        pipeline.StoreParameterSet([0x44, 1, 3]);
        if (ring.Count != 0) return "a changed HEVC PPS retained incompatible pictures";
        pipeline.SetSize(480, 640);
        return (pipeline.Width, pipeline.Height) == (480, 640) ? null : "upscaled a smaller source";
    }

    internal static string? CheckFrameRate()
    {
        var (ring, audio, _, _) = RingBuffer.CreateReplay(new ClippyConfig(), null, 32);
        var history = new LinuxVideoHistory(ring, null);
        using var pipeline = new LinuxVideoPipeline(Stopwatch.StartNew()) { history = history };
        pipeline.BeginStream("libx264");
        history.Enter(pipeline.format);
        ring.Push([1], 0, true);
        var previous = history.Generation;
        using var accepted = history.SliceReplay(previous, audio, null, 0, 1);
        pipeline.Framerate = 30;
        pipeline.BeginStream("libx264");
        history.Enter(pipeline.format);
        if (pipeline.RateCaps != "video/x-raw,framerate=30/1" || pipeline.GopSize != "gop-size=30")
            return "conversion rate and GOP must both follow the selected FPS";
        return history.Generation != previous && ring.Count == 0 &&
            accepted?.Video.Count == 1 && accepted.Video[0].Span[0] == 1
            ? null : "a cadence change mixed replay generations or invalidated an accepted export";
    }
}

/// <summary>
/// The Linux backend's own rules, as far as they need neither a desktop nor a sound server: what is
/// tried again after a failure, and what is given up.
/// </summary>
internal static partial class LinuxSelfTest
{
    public static int Run()
    {
        var results = new SelfTestResults();
        results.Check("devices: a stalled probe cannot hold a restart lock", () =>
        {
            var clock = Stopwatch.StartNew();
            if (LinuxProcess.Probe("/bin/sleep", ["10"], 100) is not null || clock.Elapsed.TotalSeconds > 5)
                return "Probe ignored its deadline";
            return LinuxProcess.Probe("/bin/echo", ["two words"])?.Trim() == "two words" ? null : "Lost probe output";
        });
        results.Check("supervisor: a first build that fails is tried again", FailedFirstBuildIsRetried);
        results.Check("supervisor: a caller with a fallback gets its answer at once", FailedFirstBuildIsFinal);
        results.Check("dbus: a slow handshake is waited for, a dead one is given up", BusHandshake);
        results.Check("dbus: closing the connection ends a wait on it", BusCloseEndsWait);
        results.Check("portal: the cursor is asked for, and the end of the session is noticed", PortalSession);
        results.Check("portal: the lock screen is recognised", LockScreen);
        results.Check("tray: a panel that reads one property at a time gets its value", TrayProperties);
        results.Check("tray: 1000 menu builds keep optional icons separate from toggle marks", MenuIcons);
        results.Check("ipc: clients of this and of an earlier version reach each other's recorder", CommandSocket);
        results.Check("hotkeys: timed recording only starts key listeners with --hotkeys and always accepts IPC", LinuxRecorder.CheckHotkeyModes);
        results.Check("hotkeys: the portal's shortcuts save clips, and come back with a new portal", PortalKeys);
        results.Check("hotkeys: SIGUSR1 and SIGUSR2 save a clip on an ordinary thread", SignalsSaveClips);
        results.Check("hotkeys: one clip per key press, with Shift too, and after the X server was started again", X11Keys);
        results.Check("overlay: a card is shown, also after the X server was started again", OverlayCard);
        results.Check("sound: only the copy of the built-in one is deleted after playing", SoundFiles);
        results.Check("video: libx264 gives a picture back at once", () => SoftwareEncoderKeepsUp("libx264", false));
        results.Check("video: libx265 gives a picture back at once", () => SoftwareEncoderKeepsUp("libx265", true));
        results.Check("video: a display that cannot be captured is reported, not retried forever", MissingDisplayIsReported);
        results.Check("video: a resolution change during a Hybrid read invalidates the snapshot", SnapshotDuringRecovery);
        results.Check("video: rejected RAM snapshot releases its borrowed range", StaleRamSnapshot);
        results.Check("video: a new portal selection retires same-size pictures", PortalSelectionHistory);
        results.Check("video: FPS changes reset timing and keep accepted snapshots", LinuxVideoPipeline.CheckFrameRate);
        results.Check("video: scaled bounds agree across hardware, FIFO and direct X11", LinuxVideoPipeline.CheckScaling);
        results.Check("video: late bytes from a failed probe cannot enter the replacement stream", LinuxVideoPipeline.CheckLateDrain);
        results.Check("recording: pause retires both tracks without waiting for accepted exports", LinuxRecorder.CheckPause);
        results.Check("audio: independent inputs never mix or accept retired callbacks", LinuxAudioPipeline.CheckSeparateInputs);
        results.Check("audio: a layout change retires history and preserves accepted exports", LinuxRecorder.CheckAudioLayout);
        results.Check("audio: startup and resume pad only to the first captured AAC frame", LinuxRecorder.CheckAudioStart);
        results.Check("export: Pause during a Hybrid read refuses the pending HEVC save", LinuxRecorder.CheckPendingExport);
        results.Check("export: a blocked destination reports the I/O error and allows retry", LinuxRecorder.CheckExportFailure);
        results.Check("export: HEVC snapshots survive Pause and publish the original tracks", LinuxRecorder.CheckAcceptedExport);
        results.Check("hotkeys: debounce answers never cross pause or resume", HotkeyGeneration);
        results.Check("shutdown: no final write while an export is still running", BusyExport);

        return results.Finish("LINUX");
    }

    private static string? SnapshotDuringRecovery()
    {
        var dir = Directory.CreateTempSubdirectory("clippy-linux-history-");
        var ring = new RingBuffer(1, isVideo: true);
        var audio = new RingBuffer(1, isVideo: false);
        try
        {
            using var spool = new DiskSpooler("video", 190, dir.FullName);
            ring.OnEvicted = spool.Evict;
            var history = new LinuxVideoHistory(ring, spool);
            history.Enter("H.264", (1920, 1080));
            ring.Push([1], 0, true);
            ring.Push([2], 2, true);
            var generation = history.Generation;
            history.Enter("H.264", (1920, 1080));
            using var saved = history.SliceReplay(generation, audio, null, 0, 2);
            if (saved?.Video.Count != 2)
                return "a repeated SPS lost the earlier pictures";

            spool.BeforeReadForTest = () =>
            {
                if (!Monitor.TryEnter(history.Gate, 1000)) return;
                try
                {
                    history.Enter("H.264", (1280, 720));
                    history.Enter("H.264", (1920, 1080));
                }
                finally { Monitor.Exit(history.Gate); }
            };
            using var stale = history.SliceReplay(generation, audio, null, 0, 2);
            if (stale is not null || ring.Count != 0)
                return "the format change was blocked or the old snapshot was accepted";
            ring.Push([3], 3, true);
            using var fresh = history.SliceReplay(history.Generation, audio, null, 3, 3);
            return fresh?.Video.Count == 1 && fresh.Video[0].Span[0] == 3
                ? null : "the replacement stream could not be saved";
        }
        finally
        {
            ring.Clear();
            dir.Delete();
        }
    }

    private static string? PortalSelectionHistory()
    {
        var (video, audio, _, _) = RingBuffer.CreateReplay(new ClippyConfig(), null, 32);
        var history = new LinuxVideoHistory(video, null);
        history.Enter("H.264", (1920, 1080));
        video.Push([1], 1, true);
        var old = history.Generation;
        using var accepted = history.SliceReplay(old, audio, null, 0, 1);
        history.ResetSource();
        history.Enter("H.264", (1920, 1080));
        video.Push([2], 2, true);
        using var fresh = history.SliceReplay(history.Generation, audio, null, 0, 2);
        video.Clear();
        return old != history.Generation && accepted?.Video.Count == 1 && accepted.Video[0].Span[0] == 1 &&
            fresh?.Video.Count == 1 && fresh.Video[0].Span[0] == 2 ? null : "a monitor switch mixed or lost pictures";
    }

    private static string? StaleRamSnapshot()
    {
        var (video, audio, _, _) = RingBuffer.CreateReplay(new ClippyConfig(), null, 32);
        var history = new LinuxVideoHistory(video, null);
        history.Enter("A");
        var old = history.Generation;
        history.Enter("B");
        history.Enter("A");
        video.Push([1], 1, true);
        using var stale = history.SliceReplay(old, audio, null, 0, 1);
        using var next = video.TryBorrowReplay(audio, 0, 1);
        return stale is null && next?.Video.Count == 1 ? null : "stale snapshot accepted or still held";
    }

    private static string? HotkeyGeneration()
    {
        long generation = 0;
        using var hotkeys = new LinuxHotkeyService((_, observed) =>
            observed == 1 ? "ERR paused" : $"OK {observed}", new ClippyConfig(), () => generation);
        foreach (var answer in new[] { "OK 0", "ERR paused", "OK 2" })
        {
            if (hotkeys.Dispatch(LinuxHotkeyService.Trigger.Short, "test") != answer)
                return "the previous recording supplied the response";
            generation++;
        }
        return null;
    }

    private static string? BusyExport()
    {
        if (!UpdateService.ExportSlot.Wait(0)) return "the test slot was unavailable";
        try
        {
            if (UpdateService.ReserveFinalExport(TimeSpan.Zero))
                return "two exports acquired the same slot";
        }
        finally { UpdateService.ExportSlot.Release(); }
        if (!UpdateService.ReserveFinalExport(TimeSpan.Zero)) return "the slot stayed busy";
        UpdateService.ExportSlot.Release();
        return null;
    }

    private static string? FailedFirstBuildIsRetried()
    {
        var builds = 0;
        var teardowns = 0;
        using var running = new ManualResetEventSlim();
        var supervisor = new LinuxPipelineSupervisor("Test", () =>
        {
            if (++builds == 1)
                return false;
            running.Set();
            return true;
        }, () => teardowns++);

        if (supervisor.Start(keepTrying: true))
            return "the failed build was reported as running";
        if (!running.Wait(10_000))
            return "it was never built again";
        bool restarting = supervisor.Attempts > 0;
        supervisor.DataArrived();
        supervisor.Stop();
        if (!restarting) return "a restart was marked healthy before receiving data";
        if (supervisor.Attempts != 0) return "the retry state survived new output";
        return builds == 2 && teardowns == 2 ? null : $"{builds} builds and {teardowns} teardowns instead of 2 and 2";
    }

    private static string? FailedFirstBuildIsFinal()
    {
        var builds = 0;
        var supervisor = new LinuxPipelineSupervisor("Test", () => { builds++; return false; }, () => { });
        var started = supervisor.Start();
        Thread.Sleep(2500); // the first retry would come after 2 s
        supervisor.Stop();
        return !started && builds == 1 ? null : $"started: {started}, builds: {builds}";
    }

    private static string? SoundFiles()
    {
        var folder = Directory.CreateTempSubdirectory("clippy-linux-test-").FullName;
        try
        {
            var custom = Path.Combine(folder, "ding.wav");
            File.WriteAllText(custom, "");
            if (LinuxNotifications.ResolveSoundFile(custom, folder) != (custom, false))
                return "a sound of the user's in the folder for temporary files counts as ours";
            var first = LinuxNotifications.ResolveSoundFile("", folder);
            var second = LinuxNotifications.ResolveSoundFile("", folder);
            if (!first.IsTemporary || !File.Exists(first.Path) || !File.Exists(second.Path))
                return "no copy of the built-in sound";
            return first.Path == second.Path ? "two clips share one copy" : null;
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>
    /// A clip is cut from the pictures that have left the encoder, and a still screen has one picture a
    /// second: an encoder that keeps ten in hand is ten seconds behind.
    /// </summary>
    private static string? SoftwareEncoderKeepsUp(string encoder, bool hevc)
    {
        const int width = 640, height = 360, pictures = 30;
        // Two in the encoder, and the newest one in the parser, which cannot tell yet that it is whole.
        const int expected = pictures - 3;
        Process ffmpeg;
        try
        {
            ffmpeg = Process.Start(new ProcessStartInfo(FfmpegLocator.Executable,
            [
                "-hide_banner", "-loglevel", "error",
                "-f", "rawvideo", "-pix_fmt", "bgra", "-s", $"{width}x{height}", "-framerate", "60", "-i", "pipe:0",
                .. FfmpegArguments.Codec(encoder, 6), .. FfmpegArguments.KeyframeEverySecond, "-vf", FfmpegArguments.ToYuv,
                "-f", hevc ? "hevc" : "h264", "pipe:1",
            ])
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            })!;
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new SelfTestSkippedException($"ffmpeg could not be started ({ex.Message})");
        }

        using (ffmpeg)
        {
            var errors = ffmpeg.StandardError.ReadToEndAsync();
            var got = 0;
            var reader = Task.Run(() =>
            {
                var parser = new AnnexBParser(hevc);
                var buffer = new byte[8 * 1024];
                while (ffmpeg.StandardOutput.BaseStream.Read(buffer) is > 0 and var read)
                {
                    parser.Append(buffer.AsSpan(0, read), 0, (nal, _, _) =>
                    {
                        if (AnnexBParser.IsPicture(nal, hevc))
                            Interlocked.Increment(ref got);
                    });
                }
            });
            try
            {
                var picture = new byte[width * height * 4];
                for (var i = 0; i < pictures; i++)
                {
                    Array.Fill(picture, (byte)(i * 8));
                    ffmpeg.StandardInput.BaseStream.Write(picture);
                }
                ffmpeg.StandardInput.BaseStream.Flush();
            }
            catch (IOException)
            {
                // It has ended, and its own words say more than this exception.
            }
            SpinWait.SpinUntil(() => Volatile.Read(ref got) >= expected || ffmpeg.HasExited, 10_000);
            var ended = ffmpeg.HasExited;
            ffmpeg.Kill();
            reader.Wait();
            if (ended && errors.Result.Contains("Unknown encoder"))
                throw new SelfTestSkippedException($"this ffmpeg has no {encoder}");
            else if (ended)
                return $"{encoder} ended: {errors.Result.Trim()}";
            else if (got < expected)
                return $"{encoder} gave back {got} of {pictures} pictures";
        }
        return null;
    }

    /// <summary>
    /// Runs the real fallbacks against a display that does not exist, with whatever this machine has of
    /// gst and ffmpeg: every one of them has to end in a plain no.
    /// </summary>
    private static string? MissingDisplayIsReported()
    {
        var folder = Directory.CreateTempSubdirectory("clippy-linux-test-").FullName;
        var display = Environment.GetEnvironmentVariable("DISPLAY");
        Environment.SetEnvironmentVariable("DISPLAY", ":4711");
        try
        {
            var ring = new RingBuffer(LinuxVideoPipeline.RamHeadSeconds, isVideo: true);
            var pipeline = new LinuxVideoPipeline(Stopwatch.StartNew());
            var started = true;
            var start = new Thread(() => started = pipeline.StartDirect(new ClippyConfig(), folder, new LinuxVideoHistory(ring, null)))
            {
                IsBackground = true,
            };
            start.Start();
            var ended = start.Join(30_000);
            pipeline.Dispose();
            start.Join();
            return !ended ? "still trying after 30 s" : started ? "reported as running" : null;
        }
        finally
        {
            Environment.SetEnvironmentVariable("DISPLAY", display);
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>The bus side of the handshake, with a pause before every line.</summary>
    private static void AnswerHandshake(Socket listener, int pauseMs)
    {
        using var client = listener.Accept();
        using var stream = new NetworkStream(client);
        using var reader = new StreamReader(stream, Encoding.ASCII);
        foreach (var answer in new[] { "OK 0123456789abcdef\r\n", "AGREE_UNIX_FD\r\n" })
        {
            reader.ReadLine();
            Thread.Sleep(pauseMs);
            stream.Write(Encoding.ASCII.GetBytes(answer));
        }
        while (reader.Read() >= 0) { } // until the other side hangs up
    }

    private static string? WithFakeBus(int pauseMs, Func<string?> test)
    {
        var folder = Directory.CreateTempSubdirectory("clippy-linux-test-").FullName;
        var address = Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS");
        try
        {
            using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            listener.Bind(new UnixDomainSocketEndPoint(Path.Combine(folder, "bus")));
            listener.Listen();
            Environment.SetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS", $"unix:path={folder}/bus,guid=0123");
            _ = Task.Run(() => AnswerHandshake(listener, pauseMs));
            return test();
        }
        finally
        {
            Environment.SetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS", address);
            Directory.Delete(folder, recursive: true);
        }
    }

    private static string? BusHandshake()
    {
        var slow = WithFakeBus(pauseMs: 600, () =>
        {
            LinuxDbus.Connect().Dispose();
            return null;
        });
        if (slow is not null)
            return slow;
        return WithFakeBus(pauseMs: 60_000, () =>
        {
            try
            {
                LinuxDbus.Connect().Dispose();
                return "a silent bus passed for a connected one";
            }
            catch (TimeoutException)
            {
                return null;
            }
        });
    }

    private static string? BusCloseEndsWait() => WithFakeBus(pauseMs: 0, () =>
    {
        var bus = LinuxDbus.Connect();
        var wait = Task.Run(() =>
        {
            try { bus.WaitForSignal("some.Interface", "/", int.MaxValue); return "a signal out of nowhere"; }
            catch (IOException) { return null; }
        });
        if (wait.Wait(300))
            return $"the wait ended by itself ({wait.Result})";
        bus.Dispose();
        bus.Dispose(); // a second time does nothing
        return wait.Wait(2000) ? wait.Result : "still waiting";
    });

    /// <summary>A real message bus of this test's own.</summary>
    private sealed class PrivateBus : IDisposable
    {
        private readonly string? address = Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS");
        private readonly Process daemon;

        public string Folder { get; }

        private PrivateBus(string folder, Process daemon)
        {
            (Folder, this.daemon) = (folder, daemon);
            Environment.SetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS", $"unix:path={folder}/bus");
        }

        public static PrivateBus Start()
        {
            var folder = Directory.CreateTempSubdirectory("clippy-linux-test-").FullName;
            try
            {
                var daemon = Process.Start("dbus-daemon", ["--session", "--nofork", $"--address=unix:path={folder}/bus"]);
                for (var i = 0; i < 100 && !File.Exists($"{folder}/bus"); i++)
                    Thread.Sleep(50);
                return new PrivateBus(folder, daemon);
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                Directory.Delete(folder);
                throw new SelfTestSkippedException($"dbus-daemon could not be started ({ex.Message})");
            }
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS", address);
            daemon.Kill();
            daemon.WaitForExit(5000);
            daemon.Dispose();
            Directory.Delete(Folder, recursive: true);
        }
    }

    [LibraryImport("libc")]
    private static partial int kill(int process, int signal);

    private static string? SignalsSaveClips()
    {
        var saved = new List<LinuxHotkeyService.Trigger>();
        using var service = new LinuxHotkeyService(trigger =>
        {
            lock (saved)
                saved.Add(trigger);
            return "OK";
        }, new ClippyConfig());
        service.StartSignals();
        kill(Environment.ProcessId, 10);
        Thread.Sleep(500);
        kill(Environment.ProcessId, 12);
        Thread.Sleep(500);
        lock (saved)
            return string.Join(", ", saved) is var got and not "Short, Long" ? $"saved: {got}" : null;
    }

    // The runtime keeps an environment of its own, and Xlib reads the one of the C library.
    [LibraryImport("libc", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int setenv(string name, string value, int overwrite);

    [LibraryImport("libc", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int unsetenv(string name);

    [LibraryImport("libX11.so.6")]
    private static partial byte XKeysymToKeycode(nint display, nuint keysym);

    [LibraryImport("libX11.so.6")]
    private static partial int XSync(nint display, int discard);

    [LibraryImport("libXtst.so.6")]
    private static partial int XTestFakeKeyEvent(nint display, uint keycode, int isPress, nuint delay);

    /// <summary>
    /// An X server without a screen, reached over the loopback address, because the folder for the
    /// socket files belongs to the desktop.
    /// </summary>
    private sealed class PrivateDisplay : IDisposable
    {
        private readonly string? previous = Environment.GetEnvironmentVariable("DISPLAY");
        private readonly Process server;

        private PrivateDisplay(Process server)
        {
            this.server = server;
            server.ErrorDataReceived += (_, _) => { };
            server.BeginErrorReadLine();
            setenv("DISPLAY", $"127.0.0.1:{server.StandardOutput.ReadLine()}", 1);
        }

        public static PrivateDisplay Start()
        {
            try
            {
                return new PrivateDisplay(Process.Start(
                    new ProcessStartInfo("Xvfb", ["-displayfd", "1", "-nolisten", "unix", "-listen", "tcp"])
                    {
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                    })!);
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                throw new SelfTestSkippedException($"Xvfb could not be started ({ex.Message})");
            }
        }

        /// <summary>Makes the server hang up on everybody and begin anew.</summary>
        public void Restart()
        {
            kill(server.Id, 1);
            Thread.Sleep(2000);
        }

        public void Dispose()
        {
            if (previous is null)
                unsetenv("DISPLAY");
            else
                setenv("DISPLAY", previous, 1);
            server.Kill();
            server.WaitForExit(5000);
            server.Dispose();
        }
    }

    private static string? X11Keys()
    {
        if (!NativeLibrary.TryLoad("libXtst.so.6", out _))
            throw new SelfTestSkippedException("there is no libXtst here to press keys with");
        using var display = PrivateDisplay.Start();

        const nuint f8 = 0xFFC5, f9 = 0xFFC6, leftShift = 0xFFE1;
        var saved = 0;
        using var service = new LinuxHotkeyService(_ => $"clip {Interlocked.Increment(ref saved)}", new ClippyConfig());
        service.WatchX11();
        Thread.Sleep(1000); // for the grabs

        var keyboard = LinuxX11.TryOpenDisplay();
        void Key(nuint key, bool down)
        {
            XTestFakeKeyEvent(keyboard, XKeysymToKeycode(keyboard, key), down ? 1 : 0, 0);
            XSync(keyboard, 0);
        }
        string? PressAndCount(string how, int holdMs, bool shift, int expected)
        {
            if (shift)
                Key(leftShift, true);
            Key(f8, true);
            Thread.Sleep(holdMs);
            Key(f8, false);
            if (shift)
                Key(leftShift, false);
            Thread.Sleep(500);
            return saved == expected ? null : $"{saved} clips instead of {expected} after {how}";
        }

        var error = PressAndCount("one press", 50, false, 1)
            ?? PressAndCount("a key held for two seconds", 2000, false, 2)
            ?? PressAndCount("a press with Shift", 50, true, 3);
        if (error is not null)
            return error;

        // F9 comes down before F8 is up again, and its release goes to whatever program has the focus.
        Key(f8, true);
        Key(f9, true);
        Key(f8, false);
        Key(f9, false);
        Thread.Sleep(3000);
        Key(f9, true);
        Key(f9, false);
        Thread.Sleep(500);
        if (saved != 6)
            return $"{saved} clips instead of 6 after F9 was pressed during F8 and once more";

        display.Restart();
        keyboard = LinuxX11.TryOpenDisplay();
        return PressAndCount("a press on the new server", 50, false, 7);
    }

    private static bool IsOverlayThread(string task)
    {
        // A sender can leave /proc after the task list was read, even after Join.
        try { return File.ReadAllText(Path.Combine(task, "comm")).Trim() == "clippy-overlay"; }
        catch (DirectoryNotFoundException) { return false; }
        catch (FileNotFoundException) { return false; }
    }

    private static string? OverlayCard()
    {
        // TID 0 cannot belong to this process. Exercise a stale entry even without X11.
        if (IsOverlayThread("/proc/self/task/0"))
            return "a missing task counted as a card";

        using var display = PrivateDisplay.Start();

        using (var card = new LinuxOverlayNotification())
        {
            card.Start();
            if (!card.IsReady)
                throw new SelfTestSkippedException("the card cannot be drawn here, see above");
        }

        // The hotkeys, the capture and the updater each report from a thread of their own.
        using (var shared = new LinuxNotificationPresenter(() => new ClippyConfig { NotificationType = "overlay" }))
        {
            var senders = Enumerable.Range(0, 4).Select(_ => new Thread(() =>
                shared.ShowOrUpdate(new NotificationPayload { Title = "Test", Subtitle = "card", HoldMs = 500 }))).ToList();
            senders.ForEach(sender => sender.Start());
            senders.ForEach(sender => sender.Join());
            var cards = Directory.GetDirectories("/proc/self/task").Count(IsOverlayThread);
            if (cards != 1)
                return $"{cards} cards instead of 1 for four threads";
        }

        const int isViewable = 2;
        // Its connection is the one that notices the end of the server; a card between two shows is idle.
        using var service = new LinuxHotkeyService(_ => "", new ClippyConfig());
        service.WatchX11();
        using var presenter = new LinuxNotificationPresenter(() => new ClippyConfig { NotificationType = "overlay" });
        int ShowCard()
        {
            presenter.ShowOrUpdate(new NotificationPayload { Title = "Test", Subtitle = "card", HoldMs = 500 });
            Thread.Sleep(700);
            return LinuxOverlayProbe.GetMapState();
        }

        if (ShowCard() != isViewable)
            return "no card";
        Thread.Sleep(3000);
        if (LinuxOverlayProbe.GetMapState() != LinuxOverlayProbe.IsUnmapped)
            return "the card did not go away";
        display.Restart();
        return ShowCard() == isViewable ? null : "no card on the new server";
    }

    private static byte[] Body(Action<DbusWriter> write)
    {
        var writer = new DbusWriter();
        write(writer);
        return writer.ToBytes();
    }

    private static void Own(LinuxDbus bus, string name) =>
        bus.Call("org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "RequestName", "su",
            w => { w.WriteString(name); w.UInt32(0); }, 5000);

    private static string? CommandSocket()
    {
        var folder = Directory.CreateTempSubdirectory("clippy-linux-test-").FullName;
        var paths = LinuxHotkeyService.SocketPaths;
        var own = Path.Combine(folder, "own", "ipc.sock");
        var former = Path.Combine(folder, "former.sock");
        Directory.CreateDirectory(Path.Combine(folder, "own"));
        try
        {
            LinuxHotkeyService.SocketPaths = [own, former];
            var clips = 0;
            var service = new LinuxHotkeyService(trigger => $"OK {trigger} {++clips}", new ClippyConfig());
            service.StartIpc();
            LinuxHotkeyService.SocketPaths = [own, "/nowhere"];
            if (LinuxHotkeyService.SendCommand("SHORT") != "Short 1")
                return "no answer to a client of this version";
            LinuxHotkeyService.SocketPaths = [former, "/nowhere"];
            if (LinuxHotkeyService.SendCommand("LONG") != "Long 2")
                return "no answer to a client of an earlier version";
            // The compositor's shortcut and a key seen by Clippy itself can be the same press.
            if (LinuxHotkeyService.SendCommand("LONG") != "Long 2")
                return "a command that repeats another one saved a second clip";
            LinuxHotkeyService.SocketPaths = [own, former];
            service.Dispose();
            if (Directory.GetFileSystemEntries(folder, "*.sock", SearchOption.AllDirectories) is [var left, ..])
                return $"{left} was left behind";

            long generation = 0;
            using var started = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            using (var blocked = new LinuxHotkeyService((trigger, observed) =>
            {
                if (trigger == LinuxHotkeyService.Trigger.Long)
                {
                    started.Set();
                    release.Wait(TimeSpan.FromSeconds(10));
                }
                return $"OK generation {observed}";
            }, new ClippyConfig(), () => Volatile.Read(ref generation)))
            {
                blocked.StartIpc();
                var writing = Task.Run(() => LinuxHotkeyService.SendCommand("LONG"));
                try
                {
                    if (!started.Wait(5000)) return "the first client did not reach the recorder";
                    Volatile.Write(ref generation, 1);
                    var second = Task.Run(() => LinuxHotkeyService.SendCommand("SHORT"));
                    if (!second.Wait(5000) || second.Result != "generation 1")
                        return "a paused command waited behind a different client's export";
                    Volatile.Write(ref generation, 2);
                }
                finally { release.Set(); }
                if (writing.Result != "generation 0") return "the accepted export changed generations";
            }

            LinuxHotkeyService.SocketPaths = [former, "/nowhere"];
            using var earlier = new LinuxHotkeyService(trigger => $"OK {trigger}", new ClippyConfig());
            earlier.StartIpc();
            LinuxHotkeyService.SocketPaths = [own, former];
            return LinuxHotkeyService.SendCommand("SHORT") == "Short" ? null : "no answer from a recorder of an earlier version";
        }
        finally
        {
            LinuxHotkeyService.SocketPaths = paths;
            Directory.Delete(folder, recursive: true);
        }
    }

    private static readonly Dictionary<string, (string, Action<DbusWriter>)> nothing = [];

    /// <summary>
    /// Serves a portal's CreateSession on the bus. The bus numbers its connections, and the client is
    /// expected to be the next one after this.
    /// </summary>
    private static Func<Dictionary<string, DbusValue>, Action<DbusWriter>, byte[]> ServeSessions(
        LinuxDbus desktop, string interfaceName, string sessionPath)
    {
        var client = $"1_{int.Parse(desktop.Hello().Split('.')[1]) + 1}";
        byte[] Answer(Dictionary<string, DbusValue> options, Action<DbusWriter> writeResults)
        {
            var request = $"/org/freedesktop/portal/desktop/request/{client}/{options["handle_token"].String}";
            desktop.SendSignal(request, "org.freedesktop.portal.Request", "Response", "ua{sv}",
                w => { w.UInt32(0); writeResults(w); });
            return Body(w => w.ObjectPath(request));
        }
        desktop.AddMethodHandler("/org/freedesktop/portal/desktop", interfaceName, "CreateSession",
            body => Answer(body.ReadStringVariantDict(), w =>
                w.WriteOptionsDict(new Dictionary<string, (string, Action<DbusWriter>)>
                {
                    ["session_handle"] = ("s", v => v.WriteString(sessionPath)),
                })), "o");
        return Answer;
    }

    private static string? PortalKeys()
    {
        using var bus = PrivateBus.Start();

        const string shortcuts = "org.freedesktop.portal.GlobalShortcuts";
        const string sessionPath = "/org/freedesktop/portal/desktop/session/keys";
        var saved = 0;
        using var service = new LinuxHotkeyService(_ => $"clip {Interlocked.Increment(ref saved)}", new ClippyConfig());

        string? PressOn(LinuxDbus desktop, Action join, int expected)
        {
            using var bound = new ManualResetEventSlim();
            var id = "";
            var answer = ServeSessions(desktop, shortcuts, sessionPath);
            desktop.AddMethodHandler("/org/freedesktop/portal/desktop", shortcuts, "BindShortcuts", body =>
            {
                body.ReadObjectPath();
                id = body.ReadShortcutList()[0].Id;
                body.ReadString();
                bound.Set();
                return answer(body.ReadStringVariantDict(), w => w.WriteOptionsDict(nothing));
            }, "o");
            Own(desktop, "org.freedesktop.portal.Desktop");
            desktop.StartDispatch();
            join();
            if (!bound.Wait(10_000))
                return "nobody asked for the shortcuts";
            Thread.Sleep(500);
            foreach (var member in new[] { "Activated", "Deactivated" })
            {
                desktop.SendSignal("/org/freedesktop/portal/desktop", shortcuts, member, "os",
                    w => { w.ObjectPath(sessionPath); w.WriteString(id); });
                Thread.Sleep(500);
            }
            return saved == expected ? null : $"{saved} clips instead of {expected}";
        }

        using (var first = LinuxDbus.Connect())
        {
            if (PressOn(first, service.StartPortal, 1) is { } error)
                return error;
        }
        using var second = LinuxDbus.Connect();
        return PressOn(second, () => { }, 2) is { } later ? $"after a restart: {later}" : null;
    }

    /// <summary>
    /// The desktop's side of a screen share, on a private bus: the picker's answers, the cursor and the
    /// end of the session. The descriptor for PipeWire is the one thing it cannot hand out, so the
    /// handshake ends right there.
    /// </summary>
    private static string? PortalSession()
    {
        using var bus = PrivateBus.Start();

        const string screenCast = "org.freedesktop.portal.ScreenCast";
        const string sessionPath = "/org/freedesktop/portal/desktop/session/test";
        using var desktop = LinuxDbus.Connect();
        var answer = ServeSessions(desktop, screenCast, sessionPath);
        Dictionary<string, DbusValue>? sources = null;

        void Serve(string interfaceName, string member, string signature, Func<DbusReader, byte[]> handler) =>
            desktop.AddMethodHandler("/org/freedesktop/portal/desktop", interfaceName, member, handler, signature);

        Serve("org.freedesktop.DBus.Properties", "Get", "v", _ => Body(w => w.Variant("u", v => v.UInt32(3))));
        Serve(screenCast, "SelectSources", "o", body =>
        {
            body.ReadObjectPath();
            sources = body.ReadStringVariantDict();
            return answer(sources, w => w.WriteOptionsDict(nothing));
        });
        Serve(screenCast, "Start", "o", body =>
        {
            body.ReadObjectPath();
            body.ReadString();
            return answer(body.ReadStringVariantDict(), w =>
                w.WriteOptionsDict(new Dictionary<string, (string, Action<DbusWriter>)>
                {
                    ["streams"] = ("a(ua{sv})", v =>
                    {
                        var streams = v.BeginArray(8);
                        v.UInt32(42);
                        v.WriteOptionsDict(nothing);
                        v.EndArray(streams.LengthPosition, streams.ContentStart);
                    }),
                }));
        });
        Serve(screenCast, "OpenPipeWireRemote", "u", _ => Body(w => w.UInt32(0)));
        Own(desktop, "org.freedesktop.portal.Desktop");
        desktop.StartDispatch();

        using var portal = LinuxPortal.Create(Path.Combine(bus.Folder, "token"));
        try
        {
            portal.StartSession();
            return "the handshake ended without a descriptor";
        }
        catch (IOException ex) when (ex.Message.Contains("no descriptor"))
        {
        }
        if (sources is null || !sources.TryGetValue("cursor_mode", out var cursor) || cursor.UInt32 != 2)
            return "the mouse cursor was not asked for";

        if (LinuxPortal.IsScreenLocked())
            return "locked, on a desktop that has no lock screen";
        var closed = Task.Run(portal.WaitClosed);
        if (closed.Wait(300))
            return "the session ended by itself";
        desktop.SendSignal(sessionPath, "org.freedesktop.portal.Session", "Closed", "a{sv}", w => w.WriteOptionsDict(nothing));
        if (!closed.Wait(5000) || !closed.Result)
            return "the end of the session went unnoticed";
        return null;
    }

    private static string? MenuIcons()
    {
        var host = new TraySelfTest.Host(new ClippyConfig(), Path.GetTempPath());
        using var tray = new LinuxTrayIcon(host);
        byte[] Request(params int[] ids) => Body(w =>
        {
            var (length, start) = w.BeginArray(4);
            foreach (var id in ids) w.Int32(id);
            w.EndArray(length, start);
            w.WriteStringArray([]);
        });

        var settings = LinuxTrayIcon.FlattenMenu(tray.BuildMenu()).Where(e => e.ToggleType != null);
        using var query = new DbusReader(Request(settings.Select(e => e.Id).ToArray()));
        var toggles = tray.ServeGetGroupProperties(query);
        if (toggles.AsSpan().IndexOf("toggle-state"u8) < 0 || toggles.AsSpan().IndexOf("icon-name"u8) >= 0)
            return "a toggle lost its native mark or gained an icon";

        var pause = Request(1012);
        var resume = Request(1013);
        for (var i = 0; i < 1000; i++)
        {
            var paused = i % 2 == 1;
            host.Status = paused ? new(RecordingState.Paused) : new(RecordingState.Recording, 90);
            host.Config.TrayMenuIcons = i % 4 < 2;
            using var request = new DbusReader(paused ? resume : pause);
            using var reply = new DbusReader(tray.ServeGetGroupProperties(request));
            reply.ReadUInt64(); // array length and alignment before the first (ia{sv})
            if (reply.ReadInt32() != (paused ? 1013 : 1012)) return "wrong recording action";
            var props = reply.ReadStringVariantDict();
            var expected = paused ? "media-playback-start" : "media-playback-pause";
            if (props.GetValueOrDefault("icon-name")?.String != (host.Config.TrayMenuIcons ? expected : null))
                return $"unexpected icon-name on build {i}";
        }
        return null;
    }

    private static string? TrayProperties()
    {
        using var bus = PrivateBus.Start();

        const string watcher = "org.kde.StatusNotifierWatcher";
        using var panel = LinuxDbus.Connect();
        // The bus numbers its connections, and the icon is the next one.
        var item = $":1.{int.Parse(panel.Hello().Split('.')[1]) + 1}";
        using var registered = new ManualResetEventSlim();
        panel.AddMethodHandler("/StatusNotifierWatcher", watcher, "RegisterStatusNotifierItem", _ => { registered.Set(); return []; });
        Own(panel, watcher);
        panel.StartDispatch();
        var host = new TraySelfTest.Host(new ClippyConfig(), bus.Folder);
        using var icon = new LinuxTrayIcon(host);
        icon.Start();
        if (!registered.Wait(10_000))
            return "the icon did not register";

        using var reader = LinuxDbus.Connect();
        reader.Hello();
        foreach (var (path, property, type) in new[]
        {
            ("/StatusNotifierItem", "Id", "s"), ("/StatusNotifierItem", "Status", "s"), ("/StatusNotifierItem", "IconPixmap", "a(iiay)"),
            ("/StatusNotifierItem", "Menu", "o"), ("/StatusNotifierItem", "ToolTip", "(sa(iiay)ss)"),
            ("/MenuBar", "Version", "u"), ("/MenuBar", "Status", "s"),
        })
        {
            var reply = reader.Call(item, path, "org.freedesktop.DBus.Properties", "Get", "ss",
                w => { w.WriteString("any"); w.WriteString(property); }, 5000);
            if (new DbusReader(reply.Body).ReadSignature() is var got && got != type)
                return $"{property} has the type '{got}' instead of '{type}'";
        }
        host.Status = new(RecordingState.Paused);
        icon.RefreshStatus();
        using var tip = reader.Call(item, "/StatusNotifierItem", "org.freedesktop.DBus.Properties", "Get", "ss",
            w => { w.WriteString("org.kde.StatusNotifierItem"); w.WriteString("ToolTip"); }, 5000);
        if (!Encoding.UTF8.GetString(tip.Body).Contains("Paused"))
            return "the panel still sees the previous tooltip";
        return null;
    }

    private static string? LockScreen()
    {
        using var bus = PrivateBus.Start();

        using var desktop = LinuxDbus.Connect();
        desktop.Hello();
        desktop.AddMethodHandler("/ScreenSaver", "org.freedesktop.ScreenSaver", "GetActive", _ => Body(w => w.Bool(true)), "b");
        Own(desktop, "org.freedesktop.ScreenSaver");
        desktop.StartDispatch();
        return LinuxPortal.IsScreenLocked() ? null : "the lock screen went unnoticed";
    }
}

internal sealed partial class LinuxAudioPipeline
{
    internal static string? CheckSeparateInputs()
    {
        var sources = ParseSources("Source #1\nName: sink.monitor\nSource #2\nName: loopback\nMonitor of Sink: sink\n" +
            "Source #3\nName: mic\nMonitor of Sink: n/a\nSource #4\nName: @DEFAULT_MONITOR@");
        foreach (var invalid in new[] { null, "", "default", "missing", "sink.monitor", "loopback", "@DEFAULT_MONITOR@" })
            if (IsMicrophone(invalid, sources)) return "a missing or loopback microphone was accepted";
        if (!IsMicrophone("mic", sources)) return "valid microphone missing";
        var micArgs = FfmpegInput("mic", null).ArgumentList;
        if (micArgs.Count(a => a == "-i") != 1 || micArgs[micArgs.IndexOf("-i") + 1] != "mic" ||
            micArgs.Contains("-filter_complex") || micArgs.Contains("@DEFAULT_MONITOR@"))
            return "the microphone command includes a second source";
        var mixed = FfmpegInput("sink.monitor", "mic").ArgumentList;
        if (micArgs.Contains("-thread_queue_size") || mixed.Contains("-thread_queue_size"))
            return "a muxer-only argument was applied to a PulseAudio input";
        if (mixed.Count(a => a == "-i") != 2 || !mixed.Any(a => a.Contains("amix=inputs=2")))
            return "mixed mode lost its mixer";

        var stopwatch = Stopwatch.StartNew();
        using var system = new LinuxAudioPipeline(stopwatch) { startRing = new RingBuffer(32, false) };
        using var mic = new LinuxAudioPipeline(stopwatch, microphoneOnly: true) { startRing = new RingBuffer(32, false) };
        var speaker = system.NextSource();
        var retired = mic.NextSource();
        system.Publish(speaker, [1], 0);
        mic.Publish(retired, [2], 0.125);
        var live = mic.NextSource();
        mic.clock.Restart();
        mic.Publish(retired, [3], 90);
        mic.Publish(live, [4], 1.5);
        system.Publish(speaker, [5], 0.025);
        var sound = system.startRing.Packets;
        var voice = mic.startRing.Packets;
        return sound.Count == 2 && voice.Count == 2 && sound[0].Span[0] == 1 && sound[1].Span[0] == 5 &&
            sound[1].CaptureClockSeconds == 1024.0 / 48000 && voice[0].CaptureClockSeconds == 0.125 &&
            voice[1].CaptureClockSeconds == 1.5 && voice[1].Span[0] == 4
            ? null : "an audio pipeline received the other source's time or stale packets";
    }
}

internal sealed partial class LinuxRecorder
{
    // Exercise the real startup decision and IPC without grabbing keys or contacting a desktop.
    internal static string? CheckHotkeyModes()
    {
        var folder = Directory.CreateTempSubdirectory("clippy-keys-");
        var paths = LinuxHotkeyService.SocketPaths;
        try
        {
            LinuxHotkeyService.SocketPaths = [Path.Combine(folder.FullName, "ipc"), Path.Combine(folder.FullName, "old")];
            var config = new ClippyConfig();
            var timed = new PlatformRecordingOptions(TimeSpan.FromSeconds(10), Path.Combine(folder.FullName, "clip.mp4"),
                config.VideoEncoder, false, false, null, null, config, false, false);
            foreach (var mode in new[]
            {
                timed, timed with { Tray = true },
                timed with { Hotkeys = true }, timed with { Tray = true, Hotkeys = true },
                timed with { Duration = null, Tray = true, Hotkeys = true }
            })
            {
                using var recorder = new LinuxRecorder(mode);
                var starts = 0;
                recorder.StartTriggers(() => starts++);
                if (starts != (mode.Hotkeys ? 1 : 0))
                    return $"started key listeners {starts} times with Hotkeys={mode.Hotkeys}, Tray={mode.Tray}";
                if (LinuxHotkeyService.SendCommand("STOP") != "stopping" || !recorder.stopped.IsSet)
                    return "the recorder stopped accepting --stop";
            }
            return null;
        }
        finally
        {
            LinuxHotkeyService.SocketPaths = paths;
            folder.Delete(recursive: true);
        }
    }

    // Exercise both halves of the real transition without opening a display, microphone or portal.
    internal static string? CheckPause()
    {
        foreach (var storage in new[] { "ram_only", "hybrid" })
        {
            var config = new ClippyConfig { BufferStorageMode = storage, PlaySoundNotification = false };
            using var recorder = new LinuxRecorder(new PlatformRecordingOptions(null,
                Path.Combine(Path.GetTempPath(), "clip.mp4"), config.VideoEncoder, true, false, null, null, config, false, false));
            recorder.CreateReplay();
            var video = recorder.videoRing!;
            var audio = recorder.audioRing!;
            video.Push([1], 0, true);
            audio.Push([2], 0, true);
            video.Push([3], 1, false);
            using var saved = ClipBuilder.SliceReplay(video, audio, recorder.videoSpool, recorder.audioSpool, 0, 1);
            if (!UpdateService.ExportSlot.Wait(0)) return "the export slot is busy";
            try
            {
                if (!Task.Run(() => recorder.ChangeRecording(true, 0)).Wait(TimeSpan.FromSeconds(5)))
                    return "pause waited for a writer";
            }
            finally { UpdateService.ExportSlot.Release(); }

            LinuxTrayIcon.IHost host = recorder;
            if (!host.Status.IsPaused || video.Count != 0 || audio.Count != 0 ||
                recorder.videoSpool != null || recorder.audioSpool != null ||
                !recorder.RunExport(10, host.Generation).StartsWith("ERR"))
                return "pause left replay or export enabled";
            host.SetVideoEncoding(12, "h264", "libx264");
            host.RestartAudio();
            recorder.RetryVideo(0);
            if (recorder.video != null || recorder.audio != null || recorder.videoRetryTimer != null)
                return "a settings change or retry restarted capture while paused";

            config.BufferStorageMode = storage == "hybrid" ? "ram_only" : "hybrid";
            recorder.ChangeRecording(false, 1);
            recorder.ChangeRecording(true, 0);
            video.Push([4], 2, true);
            audio.Push([5], 2, true);
            if (host.Status.State != RecordingState.Buffering || host.Generation != 2 ||
                recorder.videoRing?.Count != 0 || recorder.audioRing?.Count != 0 ||
                (recorder.videoSpool != null) != (storage == "hybrid") ||
                recorder.Active(0) || recorder.Active(1) || !recorder.Active(2))
                return "resume inherited packets, stale actions or pending storage settings";
            if (saved.Video[0].Span[0] != 1 || saved.Audio[0].Span[0] != 2)
                return "an accepted export lost data";

            var failure = new IOException("injected audio stop failure");
            try
            {
                recorder.ChangeRecording(true, 2, () => throw failure);
                return "a producer failure was swallowed";
            }
            catch (InvalidOperationException ex) when (ex.InnerException == failure) { }
            if (!host.Status.IsPaused || recorder.videoRing != null || recorder.audioRing != null ||
                recorder.videoSpool != null || recorder.audioSpool != null)
                return "a producer failure blocked cleanup or left the tray stuck on pausing";
            if (recorder.ChangeRecording(false, 3) != 4 || host.Status.State != RecordingState.Buffering)
                return "resume after a producer failure did not start a fresh generation";
        }
        return null;
    }
}
#endif
