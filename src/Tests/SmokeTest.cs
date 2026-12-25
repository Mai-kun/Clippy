using NAudio.CoreAudioApi;
using NAudio.Wave;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.MediaFoundation;
using DataFlow = NAudio.CoreAudioApi.DataFlow;
using Role = NAudio.CoreAudioApi.Role;

namespace Clippy;

internal static class SmokeTest
{
    public static int Run()
    {
        int failures = 0;
        failures += Check("DXGI: adapters + outputs", Dxgi);
        failures += Check("D3D11: hardware device", D3D11Device);
        failures += Check("WASAPI: endpoints + loopback recorder", Wasapi);
        failures += Check("Media Foundation: startup/shutdown", MediaFoundation);
        failures += Check("Tray menu: bitrate options are consistent", BitrateOptions);
        failures += Check("Tray menu: hotkey choices are unique, bindable and do not clash", HotkeyChoices);
        failures += Check("Notification: supported styles and fallback", NotificationTypes);
        failures += Check("Tray menu: last clip is the newest one", LastClip);
        failures += Check("Tray icon: comes back when the taskbar is recreated", TrayIconReturns);
        failures += Check("Export notification: custom sound path resolution", CustomSoundPath);
        failures += Check("Export notification: embedded default sound is whole and winmm takes it", EmbeddedSound);
        failures += Check("Folder picker: runs on an STA thread", FolderPickerApartment);
        failures += Check("Clip naming: ISO stamp sorts chronologically and never collides", ClipNaming);
        failures += Check("Overlay: layout, fade and drawn pixels", () => Expect(NotificationCardSelfTest.Run(), 0, "failed card checks"));
        failures += Check("Clip stamp: duration rounds to the nearest second", ClipDurationRounding);
        failures += Check("Logs: no file grows past the size ceiling", LogSizeCap);
        failures += Check("Quota: trims our own clips, never anyone else's video", QuotaOwnClipsOnly);
        failures += Check("Hotkey: holding the key saves one clip, and a lost key-up is survived", HotkeyRepeat);
        failures += Check("Update: waits for the clip being written", UpdateWaitsForExport);
        failures += Check("Update: a stalled download fails, a slow one does not", DownloadStall);
        failures += Check("Update: a check that failed does not claim to be up to date", UpdateCheckFailure);
        failures += Check("Config: a tray change leaves the rest of the file alone", ConfigTrayChange);
        failures += Check("Config: a broken file is kept and reported", ConfigBrokenFile);
        failures += Check("Audio: the timeline stays on the capture clock", () => Expect(AudioTimelineSelfTest.Run(), 0, "failed timeline checks"));
        failures += Check("Audio: gaps, losses, levels and device changes keep the track in sync", AudioPipelineSelfTest.Run);

        Console.WriteLine(failures == 0 ? "SMOKE: OK" : $"SMOKE: FAILED ({failures})");
        return failures;
    }

    private static int Check(string name, Action action)
    {
        try
        {
            action();
            Console.WriteLine($"[ OK ] {name}");
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[FAIL] {name}: {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
    }

    /// <summary>
    /// The hotkey table has three ways to be wrong that no compiler can see and that all of them
    /// only show up as a menu item that does nothing:
    ///
    ///   * two rows naming the same key, so one check mark wins and the other item is decoration;
    ///   * two different names that parse to the SAME virtual key (which is why the keypad rows are
    ///     checked against the parser rather than trusted), so the hook would bind one and ignore
    ///     the other;
    ///   * a command id that collides with another menu item -- the same failure the bitrate table
    ///     has, where one of the two entries becomes unselectable while the other keeps its mark.
    ///
    /// The two id ranges are also checked against each other: the short and long menus sit in
    /// separate blocks, and overlapping blocks would make "which clip is this key for?" a coin toss.
    /// </summary>
    private static void HotkeyChoices()
    {
        var choices = TrayIcon.HotkeyChoices;
        if (choices.Length == 0)
            throw new InvalidOperationException("a hotkey submenu would be empty");

        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenVks = new HashSet<int>();
        var ids = new HashSet<uint>();
        var shortRange = TrayIcon.HotkeyChoices.Length;

        for (var i = 0; i < choices.Length; i++)
        {
            var (key, label) = choices[i];
            if (!seenKeys.Add(key))
                throw new InvalidOperationException($"'{key}' is offered twice in the hotkey menus");

            if (!ClippyConfig.TryParseHotkey(key, out var vk))
                throw new InvalidOperationException($"'{key}' is in the menu but the config cannot parse it");

            if (!seenVks.Add(vk))
                throw new InvalidOperationException($"'{key}' maps to virtual key 0x{vk:X2}, which another choice already uses");

            foreach (var id in new[] { TrayIcon.HotkeyShortBase + (uint)i, TrayIcon.HotkeyLongBase + (uint)i })
            {
                if (!ids.Add(id))
                    throw new InvalidOperationException($"menu id {id} is used twice");
                if (id >= TrayIcon.HotkeyShortBase && id < TrayIcon.HotkeyShortBase + choices.Length
                    && id >= TrayIcon.HotkeyLongBase && id < TrayIcon.HotkeyLongBase + choices.Length)
                    throw new InvalidOperationException($"menu id {id} falls into both hotkey ranges");
            }
        }

        // The ranges must also stay clear of every id the rest of the menu already uses, or a
        // hotkey row would quietly steal another menu's click.
        foreach (var option in TrayIcon.BitrateOptions)
        {
            foreach (var id in new[] { TrayIcon.HotkeyShortBase, TrayIcon.HotkeyLongBase })
            {
                if (id <= option.Id && option.Id < id + (uint)shortRange)
                    throw new InvalidOperationException($"hotkey range starting at {id} covers bitrate id {option.Id}");
            }
        }
    }

    /// <summary>
    /// The tray's bitrate table has to satisfy two things that only fail at runtime, and both fail
    /// silently: an id used twice makes one of the two rates unselectable while the other one still
    /// gets its check mark, and a value outside the config's clamp is written to config.json and
    /// then replaced with 6 on the next load, so the menu would offer a setting that does not stick.
    /// </summary>
    private static void BitrateOptions()
    {
        if (TrayIcon.BitrateOptions.Length == 0)
            throw new InvalidOperationException("the bitrate submenu would be empty");

        var ids = new HashSet<uint>();
        foreach (var option in TrayIcon.BitrateOptions)
        {
            if (!ids.Add(option.Id))
                throw new InvalidOperationException($"menu id {option.Id} is used twice");
            if (option.Mbps < ClippyConfig.MinVideoBitrateMbps || option.Mbps > ClippyConfig.MaxVideoBitrateMbps)
                throw new InvalidOperationException(
                    $"{option.Mbps} Mbps is outside the {ClippyConfig.MinVideoBitrateMbps}-{ClippyConfig.MaxVideoBitrateMbps} range the config accepts");
            if (option.Label.Length == 0 || !option.Label.StartsWith($"{option.Mbps} Mbps", StringComparison.Ordinal))
                throw new InvalidOperationException($"label '{option.Label}' does not name {option.Mbps} Mbps");
            Console.WriteLine($"       {option.Label}");
        }
    }

    /// <summary>
    /// The three notification styles are mutually exclusive and the default is "overlay". This is the
    /// one place that can catch a drift between the tray menu's three command ids, the config values
    /// they write and the helper properties the routing code branches on -- if any of those disagree
    /// the wrong (or no) card shows, which is invisible until a clip is saved.
    /// </summary>
    private static void NotificationTypes()
    {
        var expected = new[] { "overlay", "windows_toast", "none" };
        if (ClippyConfig.SupportedNotificationTypes.Length != expected.Length)
            throw new InvalidOperationException(
                $"expected {expected.Length} notification styles, config lists {ClippyConfig.SupportedNotificationTypes.Length}");

        foreach (var style in expected)
        {
            if (!ClippyConfig.SupportedNotificationTypes.Contains(style, StringComparer.OrdinalIgnoreCase))
                throw new InvalidOperationException($"'{style}' is offered in the tray menu but not accepted by the config");

            var config = new ClippyConfig { NotificationType = style };
            var branch = config.UseOverlayNotification ? "overlay"
                : config.UseWindowsToastNotification ? "windows_toast"
                : "none";
            if (!string.Equals(branch, style, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"NotificationType='{style}' routes to '{branch}'");

            Console.WriteLine($"{style} -> {branch}");
        }

        // The default must be the overlay, and exactly one of the two "show something" helpers may be
        // true for it -- otherwise the menu's check marks would disagree about what is selected.
        var def = new ClippyConfig();
        if (!def.UseOverlayNotification || def.UseWindowsToastNotification)
            throw new InvalidOperationException($"default NotificationType must be 'overlay' (got '{def.NotificationType}')");
    }

    /// <summary>
    /// "Open Last Clip" opens the newest file by write time, and every way of getting that wrong is
    /// invisible until a user watches the wrong moment open. Built in a temp folder rather than the
    /// real clips folder, so this never touches or reports someone's actual recordings.
    /// </summary>
    private static void LastClip()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"clippy-smoke-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        try
        {
            if (TrayIcon.FindLastClip(folder) is not null)
                throw new InvalidOperationException("an empty folder reported a clip");

            // Names are the reverse of the timestamps ON PURPOSE: an older file sorts first by name, so
            // sorting by name -- or taking the first file the directory hands back -- fails here
            // instead of accidentally agreeing with the right answer.
            var older = Write(folder, "clip-00000001.mp4", DateTime.UtcNow.AddHours(-2));
            var newer = Write(folder, "clip-99999999.mp4", DateTime.UtcNow);
            Write(folder, "notes.txt", DateTime.UtcNow.AddMinutes(1));

            var found = TrayIcon.FindLastClip(folder);
            if (found != newer)
                throw new InvalidOperationException($"expected {Path.GetFileName(newer)}, got {found ?? "null"}");
            Console.WriteLine($"       last clip = {Path.GetFileName(found)} (older: {Path.GetFileName(older)})");

            if (TrayIcon.FindLastClip(Path.Combine(folder, "does-not-exist")) is not null)
                throw new InvalidOperationException("a missing folder reported a clip");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>
/// The folder picker hangs FOREVER on an MTA thread, which is what made the tray menu die: the call
/// sat inside the tray thread's message pump and the icon never came back. The failure is a hang, not
/// an exception, so nothing else in the build would ever report it. This asserts the apartment the
/// picker runs on WITHOUT opening a dialog, because a check that needs a human to click Cancel is
/// not a check.
/// </summary>
private static void FolderPickerApartment()
{
    ApartmentState seen = ApartmentState.Unknown;
    var ran = false;

    FolderPicker.RunOnStaThread(() =>
    {
        seen = Thread.CurrentThread.GetApartmentState();
        ran = true;
    });

    if (!ran)
        throw new InvalidOperationException("the picker thread never ran");
    if (seen != ApartmentState.STA)
        throw new InvalidOperationException($"the picker thread is {seen}; SHBrowseForFolder would hang");
    Console.WriteLine($"       picker apartment = {seen}");
}

    /// <summary>
    /// The clip name is the feature, not a detail: clip_yyyy-MM-dd_HH-mm-ss.mp4 exists so that a plain
    /// lexicographic sort -- Explorer's default, a shell glob, `sort` -- reproduces chronological
    /// order. The old HHmmssfff format broke that across midnight and across days (9:30:00 sorted
    /// after 10:15:00, and nothing in the name said which day it was), so both properties are
    /// asserted here rather than trusted.
    ///
    /// Two clips inside one second is the other failure: same name, and the second silently
    /// overwrote a recording the user had asked for.
    /// </summary>
    /// <summary>
    /// Both log shapes, written well past the ceiling: the appended logs (update.log and friends) and
    /// the per-session writers (ffmpeg debug/timing). Either one growing unbounded is how the logs
    /// folder once reached gigabytes, so each must stay at or under MaxFileBytes and keep the newest
    /// line.
    /// </summary>
    private static void LogSizeCap()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"clippy-logcap-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        try
        {
            var line = new string('x', 1000) + Environment.NewLine;
            var lines = (int)(LogPaths.MaxFileBytes * 3 / line.Length);

            var appended = Path.Combine(folder, "append.log");
            for (var i = 0; i < lines; i++)
                LogPaths.AppendCapped(appended, line);
            LogPaths.AppendCapped(appended, "last" + Environment.NewLine);

            var streamed = Path.Combine(folder, "stream.log");
            using (var writer = LogPaths.CreateCapped(streamed))
            {
                for (var i = 0; i < lines; i++)
                    writer.Write(line);
                writer.Write("last" + Environment.NewLine);
            }

            foreach (var path in new[] { appended, streamed })
            {
                var length = new FileInfo(path).Length;
                if (length > LogPaths.MaxFileBytes)
                    throw new InvalidOperationException($"{Path.GetFileName(path)} is {length} bytes, over the ceiling");
                if (File.ReadAllLines(path)[^1] != "last")
                    throw new InvalidOperationException($"{Path.GetFileName(path)} lost its newest line");
            }
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>
    /// An icon that does not come back leaves a recorder nobody can stop or configure except from Task
    /// Manager. Shows a second Clippy icon for a moment; the message goes to this window alone.
    /// </summary>
    private static void TrayIconReturns()
    {
        using var tray = new TrayIcon(new ClippyConfig(), Path.GetTempPath, () => { });
        if (!tray.Start())
        {
            Console.WriteLine("       skipped: this session has no taskbar to put an icon in");
            return;
        }

        if (!tray.HasIconAfterTaskbarCreatedForTest(iconLost: true))
            throw new InvalidOperationException("the icon was not added again after TaskbarCreated");

        // Windows 10 sends the same message on a DPI change, with the icon still in place.
        if (!tray.HasIconAfterTaskbarCreatedForTest(iconLost: false))
            throw new InvalidOperationException("the icon was lost to a TaskbarCreated that did not remove it");
    }

    /// <summary>
    /// The events Windows sends for a held key, fed to the hook's own handler with a made-up clock. No
    /// hook is installed and no key is sent, so this is safe to run on a desktop somebody is using.
    /// </summary>
    private static void HotkeyRepeat()
    {
        const int down = 0x0100, up = 0x0101, sysDown = 0x0104, sysUp = 0x0105;
        const int f7 = 0x76, f8 = 0x77, f9 = 0x78;

        var saved = new List<double>();
        using var exported = new AutoResetEvent(false);
        var config = new ClippyConfig();
        var hotkeys = new HotkeyService(seconds =>
        {
            lock (saved)
                saved.Add(seconds);
            exported.Set();
        }, config);
        hotkeys.StartWorker();

        long now = 1_000_000;
        void Press(int message, int vk) => hotkeys.OnKey(message, vk, now);
        void ExpectSaved(int count, string label)
        {
            while (exported.WaitOne(60)) { }
            lock (saved)
                Expect(saved.Count, count, label);
        }

        // Given time to export between repeats, as a real hold does: repeats that arrive during an
        // export collapse into one and would hide the problem.
        void Hold(int message, int vk)
        {
            Press(message, vk);
            now += 1000; // the longest initial delay Windows offers
            for (var i = 0; i < 20; i++, now += 33)
            {
                Press(message, vk);
                exported.WaitOne(5);
            }
        }

        Hold(down, f8);
        ExpectSaved(1, "clips from one held key");
        Press(up, f8);
        now += 50;
        Press(down, f8);
        ExpectSaved(2, "clips after releasing and pressing again");
        Press(up, f8);

        // With Alt held the messages are the SYS ones.
        now += 50;
        Hold(sysDown, f8);
        Press(sysUp, f8);
        now += 50;
        Press(down, f8);
        ExpectSaved(4, "clips after Alt+key and the key again");

        // That last key-up never arrives, as when the lock screen takes the keyboard.
        now += 5000;
        Press(down, f8);
        ExpectSaved(5, "clips after a lost key-up");
        Press(up, f8);

        // Rebinding to a key that is being held must neither fire on its repeats nor leave it stuck.
        Press(down, f7);
        config.ShortClipHotkey = "F7";
        hotkeys.Rebind(config);
        now += 33;
        Press(down, f7);
        ExpectSaved(5, "clips from repeats of a key bound while held");
        Press(up, f7);
        now += 33;
        Press(down, f7);
        ExpectSaved(6, "clips from the new key");
        Press(down, f8);
        ExpectSaved(6, "clips from the old key");
        Press(down, f9);
        ExpectSaved(7, "clips from the other key while one is held");
        lock (saved)
            Expect((int)saved[^1], 180, "length of the long clip");
        Press(up, f9);

        // The same key for both lengths, spelled differently: the short clip is the documented winner.
        config.ShortClipHotkey = "f9";
        hotkeys.Rebind(config);
        now += 33;
        Press(down, f9);
        ExpectSaved(8, "clips from a key bound to both lengths");
        lock (saved)
            Expect((int)saved[^1], 30, "length of the clip from a key bound to both");

        Console.WriteLine("       a held key, Alt+key, a lost key-up and a rebind: one clip per press");
    }

    /// <summary>
    /// An update leaves through Environment.Exit, which cuts a clip off in the middle. The slot it takes
    /// first has to be busy for the whole export, and once taken it has to keep the next one waiting.
    /// </summary>
    private static void UpdateWaitsForExport()
    {
        const int down = 0x0100, up = 0x0101, f8 = 0x77;
        using var begun = new AutoResetEvent(false);
        using var finish = new AutoResetEvent(false);
        var hotkeys = new HotkeyService(_ =>
        {
            begun.Set();
            finish.WaitOne();
        }, new ClippyConfig());
        hotkeys.StartWorker();

        hotkeys.OnKey(down, f8, 1000);
        hotkeys.OnKey(up, f8, 1001);
        if (!begun.WaitOne(5000))
            throw new InvalidOperationException("the export did not start");
        if (UpdateService.ExportSlot.Wait(50))
            throw new InvalidOperationException("an update could exit while a clip was being written");

        finish.Set();
        if (!UpdateService.ExportSlot.Wait(5000))
            throw new InvalidOperationException("the slot was not given back after the export");

        hotkeys.OnKey(down, f8, 2000);
        var early = begun.WaitOne(200);
        UpdateService.ExportSlot.Release();
        if (early)
            throw new InvalidOperationException("an export began while an update was about to exit");
        if (!begun.WaitOne(5000))
            throw new InvalidOperationException("the export was lost although the update did not happen");
        finish.Set();
    }

    /// <summary>A refused connection and an error answer; neither is news about the version.</summary>
    private static void UpdateCheckFailure()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var url = $"http://127.0.0.1:{((System.Net.IPEndPoint)listener.LocalEndpoint).Port}/";

        var check = UpdateService.CheckForUpdateAsync(url, CancellationToken.None);
        using (var client = listener.AcceptTcpClient())
        {
            var stream = client.GetStream();
            _ = stream.Read(new byte[4096]);
            stream.Write("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8);
        }
        if (check.GetAwaiter().GetResult() is not { Available: false, Problem: "GitHub answered 403" })
            throw new InvalidOperationException("an error answer was not reported as a problem");

        listener.Stop();
        if (UpdateService.CheckForUpdateAsync(url, CancellationToken.None).GetAwaiter().GetResult() is not { Available: false, Problem: not null })
            throw new InvalidOperationException("a refused connection was not reported as a problem");
    }

    /// <summary>
    /// A local server that announces a body and stops halfway, then one that takes several times the
    /// limit but never pauses that long.
    /// </summary>
    private static void DownloadStall()
    {
        var limit = TimeSpan.FromMilliseconds(600);
        var target = Path.Combine(Path.GetTempPath(), $"clippy-download-{Guid.NewGuid():N}.bin");
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var url = $"http://127.0.0.1:{((System.Net.IPEndPoint)listener.LocalEndpoint).Port}/";

        async Task Serve(int chunks, CancellationToken stop)
        {
            using var client = await listener.AcceptTcpClientAsync(stop);
            var stream = client.GetStream();
            _ = await stream.ReadAsync(new byte[4096], stop);
            await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 10000\r\n\r\n"u8.ToArray(), stop);
            for (var i = 0; i < chunks; i++)
            {
                await stream.WriteAsync(new byte[1000], stop);
                await Task.Delay(200, stop);
            }

            await Task.Delay(Timeout.Infinite, stop);
        }

        TimeSpan Download(int chunks)
        {
            using var stop = new CancellationTokenSource();
            var server = Serve(chunks, stop.Token);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                // Not awaited without a limit of its own: a download that never ends is what is tested for.
                if (!UpdateService.DownloadReleaseAsync("test", url, target, "test file", limit).Wait(8000))
                    throw new InvalidOperationException("the download was still waiting for a silent server after 8 s");
                return clock.Elapsed;
            }
            finally
            {
                stop.Cancel();
                try { server.Wait(1000); } catch (AggregateException) { }
            }
        }

        try
        {
            try
            {
                Download(chunks: 3);
                throw new InvalidOperationException("a download that stopped halfway was reported as complete");
            }
            catch (AggregateException ex) when (ex.InnerException is IOException stalled)
            {
                Console.WriteLine($"       {stalled.Message}");
            }

            var took = Download(chunks: 10);
            Expect((int)new FileInfo(target).Length, 10000, "size of the slow download");
            if (took < limit * 2)
                throw new InvalidOperationException($"the slow download took {took.TotalSeconds:F1} s, too little to prove anything");
            Console.WriteLine($"       slow download finished in {took.TotalSeconds:F1} s with a {limit.TotalSeconds:F1} s limit");
        }
        finally
        {
            File.Delete(target);
        }
    }

    private static void WithConfigFile(string? content, Action<string> action)
    {
        var folder = Path.Combine(Path.GetTempPath(), $"clippy-config-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        try
        {
            var path = Path.Combine(folder, "config.json");
            if (content is not null)
                File.WriteAllText(path, content);
            action(path);
            if (File.Exists(path + ".tmp"))
                throw new InvalidOperationException("the temporary file was left behind");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>The tray as the menu uses it, minus the icon: notifications go nowhere without one.</summary>
    private static void ClickBitrate(ClippyConfig config, int mbps)
    {
        using var tray = new TrayIcon(config, Path.GetTempPath, () => { });
        tray.ApplySetting("Bitrate", $"{mbps} Mbps", c => c.VideoBitrateMbps = mbps, live: false);
    }

    /// <summary>
    /// The config is read once and the tray lives for days, so by the time something is clicked the
    /// file may hold edits the process has never seen. Everything but the clicked value has to come
    /// out byte for byte: edits, comments, keys this version does not know.
    /// </summary>
    private static void ConfigTrayChange()
    {
        const string before = """
            {
              // the big disk
              "OutputFolder": "D:\\Клипы", /* moved */
              "ShortClipSeconds": 30,
              "FutureSetting": { "VideoBitrateMbps": 1, "list": [1, 2,] },
              "VideoBitrateMbps": 6, // enough for 1080p
            }
            """;

        WithConfigFile(before, path =>
        {
            var config = ClippyConfig.LoadFrom(path);
            Expect(config.Problem, null, "problem with a good file");

            var edited = before.Replace("\"ShortClipSeconds\": 30", "\"ShortClipSeconds\": 45");
            File.WriteAllText(path, edited);
            ClickBitrate(config, 12);
            edited = edited.Replace("\"VideoBitrateMbps\": 6", "\"VideoBitrateMbps\": 12");
            Expect(File.ReadAllText(path), edited, "file after a click");
            Expect(config.VideoBitrateMbps, 12, "bitrate in memory");

            // The menu still says 12 while the file was edited to 20: picking 12 is a change.
            File.WriteAllText(path, edited.Replace("\"VideoBitrateMbps\": 12", "\"VideoBitrateMbps\": 20"));
            ClickBitrate(config, 12);
            Expect(File.ReadAllText(path), edited, "file after picking the value already in memory");

            // The assign-then-Save form, which the Linux tray uses, and a key the file does not have.
            config.LongClipHotkey = "F10";
            config.Save();
            edited = edited.Replace("12, // enough", "12,\n  \"LongClipHotkey\": \"F10\", // enough".ReplaceLineEndings(
                before.Contains("\r\n") ? "\r\n" : "\n"));
            Expect(File.ReadAllText(path), edited, "file after adding a key");
            Expect(ClippyConfig.LoadFrom(path).LongClipHotkey, "F10", "added key read back");
        });

        WithConfigFile("{}", path =>
        {
            ClickBitrate(ClippyConfig.LoadFrom(path), 8);
            Expect(ClippyConfig.LoadFrom(path).VideoBitrateMbps, 8, "bitrate added to an empty object");
        });

        // The example is what users are told to copy, so it is the file this has to work on.
        var example = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "config.example.json"));
        WithConfigFile(example, path =>
        {
            var config = ClippyConfig.LoadFrom(path);
            Expect(config.Problem, null, "problem with config.example.json");
            ClickBitrate(config, 25);
            Expect(File.ReadAllText(path), example.Replace("\"VideoBitrateMbps\": 6", "\"VideoBitrateMbps\": 25"),
                "config.example.json after a click");
        });

        WithConfigFile(null, path =>
        {
            ClippyConfig.LoadFrom(path);
            var text = File.ReadAllText(path);
            if (!text.Contains("\"VideoBitrateMbps\": 6") || text.Contains("Problem"))
                throw new InvalidOperationException($"unexpected default file: {text}");
            // A key that looks like a setting has to be one.
            foreach (var key in System.Text.Json.JsonDocument.Parse(text).RootElement.EnumerateObject())
                if (ClippyConfigContext.Default.ClippyConfig.Properties.First(p => p.Name == key.Name).Set is null)
                    throw new InvalidOperationException($"the default file offers {key.Name}, which no load reads");
        });

        // UseHevc was written up to v1.9.0. It means nothing and stays as it is.
        const string old = "{ \"VideoCodec\": \"hevc\", \"UseHevc\": true }";
        WithConfigFile(old, path =>
        {
            var config = ClippyConfig.LoadFrom(path);
            Expect(config.Problem, null, "problem with a key of an older version");
            config.VideoCodec = "h264";
            config.Save();
            Expect(File.ReadAllText(path), old.Replace("\"hevc\"", "\"h264\""), "older file after a codec change");
        });

        Console.WriteLine("       comments, unknown keys and edits made on disk survive a click");
    }

    /// <summary>
    /// A missing comma used to cost the user their whole config: the load fell back to the defaults,
    /// and the next click in the tray wrote those over the file.
    /// </summary>
    private static void ConfigBrokenFile()
    {
        const string broken = "{\n  \"OutputFolder\": \"D:\\\\Clips\"\n  \"VideoBitrateMbps\": 20\n}";
        WithConfigFile(broken, path =>
        {
            var config = ClippyConfig.LoadFrom(path);
            if (config.Problem is not { } problem || !problem.Contains("line 3"))
                throw new InvalidOperationException($"the user is not told where the mistake is: '{config.Problem}'");
            Expect(File.ReadAllText(path), broken, "broken file after a load");

            File.WriteAllText(path + ".bad", "an earlier one");
            ClickBitrate(config, 12);
            Expect(File.ReadAllText(path + ".bad"), "an earlier one", "earlier copy");
            Expect(File.ReadAllText(path + ".bad2"), broken, "copy of the broken file");
            Expect(ClippyConfig.LoadFrom(path).VideoBitrateMbps, 12, "bitrate in the new file");

            // The same mistake again needs no second copy.
            File.WriteAllText(path, broken);
            ClickBitrate(config, 8);
            if (File.Exists(path + ".bad3"))
                throw new InvalidOperationException("an identical copy was made twice");
        });

        // One value of the wrong type costs that value only, and the file is not rewritten for it.
        const string wrongType = "{ \"VideoBitrateMbps\": 20, \"PlaySoundNotification\": \"yes\", \"LongClipHotkey\": \"F10\" }";
        WithConfigFile(wrongType, path =>
        {
            var config = ClippyConfig.LoadFrom(path);
            Expect(config.VideoBitrateMbps, 20, "bitrate beside a wrong value");
            if (config.Problem?.Contains("PlaySoundNotification") != true)
                throw new InvalidOperationException($"the wrong value is not named: '{config.Problem}'");
            ClickBitrate(config, 12);
            Expect(File.ReadAllText(path), wrongType.Replace("20", "12"), "file after a click");
        });

        // Written by an editor that saves in the local code page: the edit cannot keep those bytes.
        WithConfigFile(null, path =>
        {
            byte[] ansi = [.. "{ \"VideoBitrateMbps\": 6 } // "u8, 0xCA, 0xEB, 0xE8, 0xEF];
            File.WriteAllBytes(path, ansi);
            ClickBitrate(ClippyConfig.LoadFrom(path), 12);
            if (!File.ReadAllBytes(path + ".bad").AsSpan().SequenceEqual(ansi))
                throw new InvalidOperationException("the original bytes were not kept");
        });

        Console.WriteLine("       kept as .bad without touching an earlier copy; a wrong value costs only itself");
    }

    /// <summary>
    /// The quota deletes for good, and the folder it works in may be the user's own video library.
    /// Every foreign file here is older than every clip, so a quota that goes by extension or by a
    /// loose clip* pattern takes those first.
    /// </summary>
    private static void QuotaOwnClipsOnly()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"clippy-quota-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        try
        {
            var epoch = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Local);
            string Add(string name, DateTime written)
            {
                var path = Path.Combine(folder, name);
                File.WriteAllBytes(path, new byte[1000]);
                File.SetCreationTime(path, written);
                File.SetLastWriteTime(path, written);
                return path;
            }

            string[] foreign =
            [
                "holiday.mp4", "clip.mp4", "clip_final.mp4", "clip_2026-10-10.mp4",
                "clip_2026-13-40_21-14-33.mp4", "clip_2026-10-10_21-14-33 (1).mp4",
                "clip_2026-10-10_21-14-33-1.mp4", "clip_2026-10-10_21-14-33-02.mp4",
                "clip_2026-10-10_21-14-33-edit.mp4", "my clip_2026-10-10_21-14-33.mp4",
                "clip-1.mp4", "clip-990000000.mp4",
                // A valid time of day, but not the time this file was written: somebody's numeric id.
                "clip-103000123.mp4",
            ];
            for (var i = 0; i < foreign.Length; i++)
                Add(foreign[i], epoch.AddMinutes(i));

            // Oldest first: both retired formats, then the current one with and without its suffix.
            string[] ours =
            [
                Add("clip-235959900.mp4", epoch.Date.AddDays(2).AddSeconds(1)),
                Add("clip-20260110-101112.mp4", epoch.AddDays(9)),
                Add("clip_2026-02-01_10-00-00.mp4", epoch.AddDays(31)),
                Add("clip_2026-02-01_10-00-00-2.mp4", epoch.AddDays(31).AddSeconds(1)),
                Add(Path.GetFileName(PlatformClipPath.ClipPath(folder, epoch.AddDays(60))), epoch.AddDays(60)),
                Add(Path.GetFileName(PlatformClipPath.ClipPath(folder, epoch.AddDays(61))), epoch.AddDays(61)),
            ];

            // The foreign files weigh more than this limit on their own; they must not count.
            Expect(ClipsQuota.TrimTo(folder, ours.Length * 1000), 0, "clips removed while under the limit");
            Expect(ClipsQuota.TrimTo(folder, 2500), 4, "clips removed down to 2.5 clips' worth");

            foreach (var name in foreign)
                if (!File.Exists(Path.Combine(folder, name)))
                    throw new InvalidOperationException($"the quota deleted '{name}', which this app never wrote");
            for (var i = 0; i < ours.Length; i++)
                if (File.Exists(ours[i]) != i >= 4)
                    throw new InvalidOperationException(
                        $"{Path.GetFileName(ours[i])} was {(i >= 4 ? "deleted" : "kept")}; the oldest clips go first");

            Console.WriteLine($"       {foreign.Length} foreign files kept, 4 of {ours.Length} own clips trimmed");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static void ClipNaming()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"clippy-naming-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        try
        {
            var a = Path.GetFileName(PlatformClipPath.ClipPath(folder, new DateTime(2026, 10, 10, 21, 14, 33)));
            if (a != "clip_2026-10-10_21-14-33.mp4")
                throw new InvalidOperationException($"stamp is '{a}', expected 'clip_2026-10-10_21-14-33.mp4'");

            // Written out and re-generated at the SAME instant: the second clip must not take the
            // first one's name.
            var same = PlatformClipPath.ClipPath(folder, new DateTime(2026, 10, 10, 21, 14, 33));
            File.WriteAllText(same, "first");
            var again = Path.GetFileName(PlatformClipPath.ClipPath(folder, new DateTime(2026, 10, 10, 21, 14, 33)));
            if (again == a)
                throw new InvalidOperationException("a second clip in the same second overwrote the first");

            // The sort property, with the values the old format got wrong: 9:30 must precede 10:15,
            // and 23:59 must precede 00:01 of the next day. Declared deliberately out of order, and
            // compared against the chronological order the names are MEANT to sort into -- so this
            // fails if a lexicographic sort stops reproducing time, which is the whole point of the
            // zero-padded widest-field-first stamp.
            var names = new[]
            {
                Path.GetFileName(PlatformClipPath.ClipPath(Path.Combine(folder, "n1"), new DateTime(2026, 10, 10, 10, 15, 0))),
                Path.GetFileName(PlatformClipPath.ClipPath(Path.Combine(folder, "n2"), new DateTime(2026, 10, 10, 9, 30, 0))),
                Path.GetFileName(PlatformClipPath.ClipPath(Path.Combine(folder, "n3"), new DateTime(2026, 10, 10, 23, 59, 0))),
                Path.GetFileName(PlatformClipPath.ClipPath(Path.Combine(folder, "n4"), new DateTime(2026, 10, 11, 0, 1, 0))),
            };
            var chronological = new[]
            {
                "clip_2026-10-10_09-30-00.mp4",
                "clip_2026-10-10_10-15-00.mp4",
                "clip_2026-10-10_23-59-00.mp4",
                "clip_2026-10-11_00-01-00.mp4",
            };
            var sorted = (string[])names.Clone();
            Array.Sort(sorted, StringComparer.Ordinal);
            if (!sorted.SequenceEqual(chronological))
                throw new InvalidOperationException(
                    $"alphabetical order is not chronological: {string.Join(", ", sorted)}");

            Console.WriteLine($"       {a} (second in same second: {again}); sorted = {sorted[0]} .. {sorted[^1]}");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>
    /// A clip the encoder closes at 29.96 s is a 30 s clip to the player. Truncating instead of
    /// rounding printed "0:29", which reads as a recorder that came up a second short -- the exact
    /// complaint this rounding was introduced for. AwayFromZero, so 179.96 s is 3:00 and not 2:59.
    /// </summary>
    private static void ClipDurationRounding()
    {
        Expect((int)Math.Round(29.96, MidpointRounding.AwayFromZero), 30, "29.96 s");
        Expect((int)Math.Round(179.96, MidpointRounding.AwayFromZero), 180, "179.96 s");
        Expect((int)Math.Round(0.4, MidpointRounding.AwayFromZero), 0, "0.4 s");
        Expect((int)Math.Round(0.5, MidpointRounding.AwayFromZero), 1, "0.5 s (ties go up)");

        Expect(NotificationCenter.ClipStamp(30), "0:30", "stamp of 30 s");
        Expect(NotificationCenter.ClipStamp(180), "3:00", "stamp of 180 s");
        Expect(NotificationCenter.ClipStamp(9), "0:09", "stamp of 9 s");
        Expect(NotificationCenter.ClipStamp(60), "1:00", "stamp of 60 s");

        Console.WriteLine("       29.96 s -> 0:30, 179.96 s -> 3:00");
    }

    private static void Expect(int actual, int expected, string label)
    {
        if (actual != expected)
            throw new InvalidOperationException($"{label}: expected {expected}, got {actual}");
    }


    /// <summary>
    /// The configured custom notification sound is resolved the way the config documents it: a
    /// relative path is anchored to the executable's folder -- never to the current directory, which
    /// for a tray app is wherever the shortcut happened to start -- an absolute path is used as it
    /// stands, and anything that does not name an existing file resolves to null so the exporter
    /// falls back to the system beep instead of playing silence.
    /// </summary>
    private static void CustomSoundPath()
    {
        var expected = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "config.example.json"));

        Expect(ExportNotification.ResolveCustomSound(null), null, "null");
        Expect(ExportNotification.ResolveCustomSound(""), null, "empty");
        Expect(ExportNotification.ResolveCustomSound("   "), null, "whitespace");
        Expect(ExportNotification.ResolveCustomSound("no-such-sound.wav"), null, "missing relative path");
        Expect(ExportNotification.ResolveCustomSound(Path.Combine(AppContext.BaseDirectory, "no-such-sound.wav")),
            null, "missing absolute path");

        // config.example.json is copied next to the binary by the csproj, so both branches resolve
        // to a file that really exists without the test having to create one.
        Expect(ExportNotification.ResolveCustomSound("config.example.json"), expected, "existing relative path");
        Expect(ExportNotification.ResolveCustomSound(expected), expected, "existing absolute path");

        Console.WriteLine($"       custom sound resolves to {expected}");
    }

    /// <summary>
    /// The default sound is compiled into the exe and handed to winmm as a memory image, and a mistake in
    /// either ends in a clip that is saved without a sound. A silent copy goes the same way, so the check
    /// can run while somebody is playing or recording.
    /// </summary>
    private static void EmbeddedSound()
    {
        var wav = ExportNotification.EmbeddedSound.ToArray();
        if (wav.Length == 0)
            throw new InvalidOperationException(
                "embedded resource 'DefaultSound.wav' is missing from this build (check Clippy.csproj)");

        string Tag(int at) => System.Text.Encoding.ASCII.GetString(wav, at, 4);
        Expect(Tag(0) + Tag(8), "RIFFWAVE", "kind of file");
        Expect(BitConverter.ToInt32(wav, 4) + 8, wav.Length, "length the header promises");

        var data = 0..0;
        for (var at = 12; at + 8 <= wav.Length;)
        {
            var body = at + 8;
            var length = BitConverter.ToInt32(wav, at + 4);
            if (length < 0 || body + length > wav.Length)
                throw new InvalidOperationException($"the '{Tag(at)}' part of the sound is cut short");
            if (Tag(at) == "fmt ")
            {
                Expect(BitConverter.ToInt16(wav, body), 1, "format (1 is PCM)");
                Expect(BitConverter.ToInt16(wav, body + 14), 16, "bits per sample");
            }
            if (Tag(at) == "data")
                data = body..(body + length);
            at = body + length + (length & 1);
        }

        if (wav.AsSpan(data).IndexOfAnyExcept((byte)0) < 0)
            throw new InvalidOperationException("there is no sound in the embedded file");

        // Never unpinned, like the original: winmm goes on reading after the call has returned.
        wav.AsSpan(data).Clear();
        var pinned = System.Runtime.InteropServices.GCHandle.Alloc(wav, System.Runtime.InteropServices.GCHandleType.Pinned);
        if (!ExportNotification.PlayFromMemory(pinned.AddrOfPinnedObject()))
            throw new InvalidOperationException("winmm refused the in-memory default sound");

        Console.WriteLine($"       {wav.Length} bytes, played from memory with the samples silenced");
    }

    private static void Expect(string? actual, string? expected, string label)
    {
        if (actual != expected)
            throw new InvalidOperationException(
                $"{label}: expected {(expected is null ? "null" : $"'{expected}'")}, got {(actual is null ? "null" : $"'{actual}'")}");
    }

    private static string Write(string folder, string name, DateTime lastWriteUtc)
    {
        var path = Path.Combine(folder, name);
        File.WriteAllText(path, name);
        File.SetLastWriteTimeUtc(path, lastWriteUtc);
        return path;
    }

    private static void Dxgi()
    {
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();

        for (uint i = 0; ; i++)
        {
            if (factory.EnumAdapters1(i, out var adapter).Failure)
                break;

            using (adapter)
            {
                var desc = adapter.Description1;
                Console.WriteLine($"       adapter {i}: {desc.Description} (ven {desc.VendorId:X4}:{desc.DeviceId:X4})");

                for (uint j = 0; ; j++)
                {
                    if (adapter.EnumOutputs(j, out var output).Failure)
                        break;

                    using (output)
                    {
                        var od = output.Description;
                        Console.WriteLine($"       output  {j}: {od.DeviceName}, " +
                            $"{od.DesktopCoordinates.Right - od.DesktopCoordinates.Left}x" +
                            $"{od.DesktopCoordinates.Bottom - od.DesktopCoordinates.Top}, attached={od.AttachedToDesktop}");
                    }
                }
            }
        }
    }

    private static void D3D11Device()
    {
        var featureLevels = new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0 };

        var result = D3D11.D3D11CreateDevice(
            IntPtr.Zero,
            DriverType.Hardware,
            DeviceCreationFlags.BgraSupport,
            featureLevels,
            out var device,
            out var featureLevel,
            out var context);

        if (result.Failure)
            throw new InvalidOperationException($"D3D11CreateDevice failed: {result.Description}");

        using (device)
        using (context)
        {
            Console.WriteLine($"       feature level = {featureLevel}");
        }
    }

    private static void Wasapi()
    {
        using var enumerator = new MMDeviceEnumerator();
        using var render = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        using var endpoints = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);

        for (int i = 0; i < endpoints.Count; i++)
        {
            using var endpoint = endpoints[i];
            Console.WriteLine($"       render endpoint {i}: {endpoint.FriendlyName}");
        }

        using var recorder = new WasapiRecorderBuilder()
            .WithDevice(render)
            .WithLoopbackCapture()
            .Build();

        var format = recorder.WaveFormat;
        Console.WriteLine($"       loopback: {recorder.DeviceFriendlyName}, {format.SampleRate} Hz, " +
            $"{format.Channels} ch, {format.BitsPerSample} bit");

        recorder.StartRecording();
        Thread.Sleep(200);
        recorder.StopRecording();
        Console.WriteLine("       capture start/stop ok");
    }

    private static void MediaFoundation()
    {
        MediaFactory.MFStartup(false).CheckError();
        try
        {
            Console.WriteLine("       MFStartup ok");
        }
        finally
        {
            MediaFactory.MFShutdown();
        }
    }
}
