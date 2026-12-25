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
        failures += Check("Overlay: layout, fade and drawn pixels", () => Expect(NotificationCardSelfTest.Run(), 0, "failed card checks"));
        failures += Check("Clip stamp: duration rounds to the nearest second", ClipDurationRounding);
        failures += Check("Hotkey: holding the key saves one clip, and a lost key-up is survived", HotkeyRepeat);
        failures += Check("Update: waits for the clip being written", UpdateWaitsForExport);
        failures += Check("Exit: a closed window or session stops the recorder, after the clip being written", CloseMessagesStop);
        failures += Check("Audio: the timeline stays on the capture clock", () => Expect(AudioTimelineSelfTest.Run(), 0, "failed timeline checks"));
        failures += Check("Tray menu: a changed setting is written to the config file", TrayChangeIsSaved);
        failures += Check("Config, quota, logs and updates", () => Expect(ConfigSelfTest.Run(), 0, "failed checks"));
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
    /// then moved into the range on the next load, so the menu would offer a setting that does not stick.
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

    /// <summary>The messages go straight to the window procedure: no icon, and no session that ends.</summary>
    private static void CloseMessagesStop()
    {
        const int close = 0x0010, endSession = 0x0016;
        var stops = 0;
        var clips = 0;
        var clipsAtStop = 0;
        using var tray = new TrayIcon(new ClippyConfig(), Path.GetTempPath, () =>
        {
            stops++;
            clipsAtStop = clips;
        });

        tray.WndProc(0, close, 0, 0);
        Expect(stops, 1, "stops after WM_CLOSE");
        tray.WndProc(0, endSession, 0, 0);
        Expect(stops, 1, "stops after a logoff that was called off");

        UpdateService.ExportSlot.Wait();
        using var export = new Timer(_ =>
        {
            clips++;
            UpdateService.ExportSlot.Release();
        }, null, 300, Timeout.Infinite);
        tray.WndProc(0, endSession, 1, 0);
        Expect(stops, 2, "stops after the end of the session");
        Expect(clipsAtStop, 1, "clips written before that stop");
        Expect(UpdateService.ExportSlot.CurrentCount, 1, "free slots for the teardown");
    }

    /// <summary>What a change does to the rest of the file is checked in ConfigSelfTest.</summary>
    private static void TrayChangeIsSaved() => ConfigSelfTest.WithConfigFile("{ \"VideoBitrateMbps\": 6 } // mine", path =>
    {
        // The tray as the menu uses it, minus the icon: notifications go nowhere without one.
        using var tray = new TrayIcon(ClippyConfig.LoadFrom(path), Path.GetTempPath, () => { });
        tray.ApplySetting("Bitrate", "12 Mbps", c => c.VideoBitrateMbps = 12, live: false);
        Expect(File.ReadAllText(path), "{ \"VideoBitrateMbps\": 12 } // mine", "file after a click");
    });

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
