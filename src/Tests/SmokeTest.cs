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
        var results = new SelfTestResults();
        results.Check("DXGI: adapters + outputs", Dxgi);
        results.Check("D3D11: hardware device", D3D11Device);
        results.Check("WASAPI: endpoints + loopback recorder", Wasapi);
        results.Check("Media Foundation: startup/shutdown", MediaFoundation);
        results.Check("Tray icon: comes back when the taskbar is recreated", TrayIconReturns);
        results.Check("Export notification: winmm takes the embedded sounds", EmbeddedSounds);
        NotificationCardSelfTest.RunChecks(results);
        AudioTimelineSelfTest.RunChecks(results);
        ConfigSelfTest.WithOwnLogs(() => ConfigSelfTest.RunChecks(results));
        RunWindowsChecks(results);
        return results.Finish("SMOKE");
    }

    /// <summary>
    /// The Windows part that needs no graphics card, sound device or taskbar, so that it can run for every
    /// pull request.
    /// </summary>
    public static int RunWithoutDevices()
    {
        var results = new SelfTestResults();
        RunWindowsChecks(results);
        return results.Finish("WINDOWS");
    }

    private static void MonitorSelection()
    {
        var a = new WindowsDisplay(1, "A", "Same", 1920, 1080, 0, true);
        var b = a with { Handle = 2, Id = "B", Primary = false };
        var switched = new[] { b with { Primary = true }, a with { Primary = false } };
        if (WindowsDisplays.Resolve([b, a], "") != a ||
            WindowsDisplays.Resolve(switched, "") != switched[0] ||
            !a.SameSource(WindowsDisplays.Resolve(switched, "a")) ||
            WindowsDisplays.Resolve([b], "A") != null ||
            WindowsDisplays.Resolve([], "") != null ||
            WindowsDisplays.Resolve([a, a], "A") != null ||
            WindowsDisplays.Resolve([a with { Handle = 3 }, b], "A")?.Handle != 3 ||
            a.SameSource(b with { Handle = 1 }) || a.SameSource(a with { Orientation = 2 }) ||
            a.SameSource(a with { Width = 1280 }) || a.SameSource(null))
            throw new InvalidOperationException("Display changes were not isolated by identity and mode.");
    }

    private static void RunWindowsChecks(SelfTestResults results)
    {
        ConfigSelfTest.WithOwnLogs(() =>
        {
            results.Check("Notification: supported styles and fallback", NotificationTypes);
            results.Check("Tray menu: Windows theme selection and native fallback", TrayMenuTheme);
            WindowsMenuLifetime.Run(results);
            results.Check("Monitor: automatic, explicit, unavailable and restored displays", MonitorSelection);
            results.Check("Video: D3D11 scales BGRA frames on WARP and replaces pool inputs", ScaleVideo);
            results.Check("Export notification: custom sound path resolution", CustomSoundPath);
            results.Check("Folder picker: runs on an STA thread", FolderPickerApartment);
            results.Check("Update: waits for the clip being written", UpdateWaitsForExport);
            results.Check("Recovery: detect missing video output even with a live encoder", VideoOutputProgress);
            results.Check("Recovery: failed D3D11 replacement keeps a coherent device set", ScreenCapture.WindowsDeviceSelfTest.Run);
            results.Check("Recording: frame admission and idle repeats follow the startup rate", ScreenCapture.WindowsPauseSelfTest.FrameRates);
            results.Check("Recording: pause releases both encoders and resumes with fresh replay", ScreenCapture.WindowsPauseSelfTest.Run);
            results.Check("Exit: a closed window or session stops the recorder, after the clip being written", CloseMessagesStop);
            results.Check("Audio: Media Foundation AAC generations drain and release", AudioPipelineSelfTest.RunAac);
            results.Check("Audio: independent FFmpeg encoders retire their wake events", AudioPipelineSelfTest.FfmpegPair);
            results.Check("Audio: paired AAC encoders survive independent failure and retirement", PairedAac);
            results.Check("Audio: Discord exclusion survives failed activation and restart", AudioPipelineSelfTest.DiscordIsLeftOut);
            results.Check("Audio: the first filtered packets survive source startup", AudioPipelineSelfTest.DiscordStartupPackets);
            results.Check("Audio: gaps, losses, levels and device changes keep the track in sync", AudioPipelineSelfTest.Run);
        });
    }

    private static void PairedAac()
    {
        if (!File.Exists(Path.Combine(Environment.SystemDirectory, "mfaacenc.dll")))
            throw new SelfTestSkippedException("this Windows has no Media Foundation AAC encoder");

        var stereo = PcmFormat.Float32(48000, 2);
        var mono = PcmFormat.Float32(44100, 1);
        var system = new RingBuffer(2, isVideo: false);
        var microphone = new RingBuffer(2, isVideo: false);
        using var speakers = MfAudioEncoder.Start(stereo, 0);
        using var mic = MfAudioEncoder.Start(mono, 0);
        speakers.StartDrain(system);
        mic.StartDrain(microphone);
        Feed(speakers, stereo, 0);
        Feed(mic, mono, 25);
        mic.Dispose();
        Check(mic, microphone, 44100, 25, 50);

        // A failed format check after MFStartup must leave the other worker usable.
        try
        {
            using var invalid = MfAudioEncoder.Start(PcmFormat.Float32(96000, 1), 0);
            throw new InvalidOperationException("Unsupported rate accepted by AAC encoder");
        }
        catch (NotSupportedException) { }
        Feed(speakers, stereo, 25);
        var replacement = new RingBuffer(2, isVideo: false);
        using var next = MfAudioEncoder.Start(mono, 0);
        next.StartDrain(replacement);
        Feed(next, mono, 50);
        speakers.Dispose();
        Check(speakers, system, 48000, 0, 50);
        Feed(next, mono, 75);
        next.Dispose();
        Check(next, replacement, 44100, 50, 100);

        static void Feed(MfAudioEncoder encoder, PcmFormat format, int first)
        {
            if (encoder.Failed || encoder.NativeResourcesReleased)
                throw new InvalidOperationException("Closing a sibling retired the live transform");
            var packet = new byte[format.SampleRate / 100 * format.BlockAlign];
            for (int i = first; i < first + 25; i++)
                encoder.Write(packet, i * 100_000L);
        }

        static void Check(MfAudioEncoder encoder, RingBuffer ring, int rate, int first, int end)
        {
            var packets = ring.Packets;
            if (!encoder.NativeResourcesReleased || encoder.DroppedPackets != 0 || packets.Count == 0 ||
                Math.Abs(ring.NewestSeconds - end / 100.0) > 4 * AudioTimeline.SamplesPerFrame / (double)rate)
                throw new InvalidOperationException("AAC track failed to drain or release independently");
            for (int i = 0; i < packets.Count; i++)
            {
                var expected = first / 100.0 + i * AudioTimeline.SamplesPerFrame / (double)rate;
                if (Math.Abs(packets[i].CaptureClockSeconds - expected) > 0.001 ||
                    Mp4Writer.AdtsSampleRate(packets[i].Span) != rate)
                    throw new InvalidOperationException("Paired AAC tracks crossed formats or clocks");
            }
        }
    }

    private static void TrayMenuTheme()
    {
        static int Mode(string theme, int build, bool? highContrast = false) =>
            (int?)WindowsMenuTheme.SelectMode(theme, new Version(10, 0, build), () => highContrast) ?? -1;

        Expect(Mode("system", 18362), 1, "follow the Windows app theme");
        Expect(Mode("other", 19045), 1, "unknown preference follows Windows");
        Expect(Mode("dark", 22631), 2, "force dark");
        Expect(Mode("light", 26100), 3, "force light");
        Expect(Mode("dark", 17763), -1, "incompatible ordinal on Windows 10 1809");
        Expect(Mode("light", 99999), -1, "unknown Windows build");
        Expect(Mode("dark", 26200, true), -1, "high contrast takes precedence");
        Expect(Mode("light", 26100, null), -1, "unavailable accessibility state");

        foreach (var theme in new[] { "system", "light", "dark" })
        {
            var mode = WindowsMenuTheme.SelectMode(theme, new Version(10, 0, 26300),
                () => throw new InvalidOperationException("Unsupported build queried accessibility"));
            Expect((int?)mode ?? -1, -1, "26300 must keep the native menu");
            if (Environment.OSVersion.Version.Build != 26300) continue;

            // The second call used to terminate the process inside LocalFree.
            for (int i = 0; i < 50; i++)
            {
                using var scope = WindowsMenuTheme.Apply(theme);
                if (scope is not null) throw new InvalidOperationException("Unexpected theme override");
            }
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
            throw new SelfTestSkippedException("this session has no taskbar to put an icon in");

        if (!tray.HasIconAfterTaskbarCreatedForTest(iconLost: true))
            throw new InvalidOperationException("the icon was not added again after TaskbarCreated");

        // Windows 10 sends the same message on a DPI change, with the icon still in place.
        if (!tray.HasIconAfterTaskbarCreatedForTest(iconLost: false))
            throw new InvalidOperationException("the icon was lost to a TaskbarCreated that did not remove it");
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
        int generation = 0, requested = -1;
        var hotkeys = new HotkeyService((_, observed) =>
        {
            requested = observed;
            begun.Set();
            finish.WaitOne();
        }, new ClippyConfig(), () => Volatile.Read(ref generation));
        hotkeys.StartWorker();

        hotkeys.OnKey(down, f8, 1000);
        hotkeys.OnKey(up, f8, 1001);
        if (!begun.WaitOne(5000))
            throw new InvalidOperationException("the export did not start");
        if (UpdateService.ExportSlot.Wait(50))
            throw new InvalidOperationException("an update could exit while a clip was being written");
        if (UpdateService.ReserveFinalExport(TimeSpan.Zero))
            throw new InvalidOperationException("the final export could start while another clip was being written");

        finish.Set();
        if (!UpdateService.ReserveFinalExport(TimeSpan.FromSeconds(5)))
            throw new InvalidOperationException("the slot was not given back after the export");

        Volatile.Write(ref generation, 1); // pressed while paused, processed after resuming
        hotkeys.OnKey(down, f8, 2000);
        Volatile.Write(ref generation, 2);
        var early = begun.WaitOne(200);
        UpdateService.ExportSlot.Release();
        if (early)
            throw new InvalidOperationException("an export began while an update was about to exit");
        if (!begun.WaitOne(5000))
            throw new InvalidOperationException("the export was lost although the update did not happen");
        finish.Set();
        Expect(requested, 1, "recording generation at the key press");
    }

    private static void VideoOutputProgress()
    {
        var recovery = new RecoveryBackoff();
        recovery.Begin(0);
        recovery.Opened(20, null);
        if (recovery.OutputStalled(24, null) || !recovery.OutputStalled(26, null))
            throw new InvalidOperationException("the first picture has no bounded grace period after a slow open");

        recovery.Begin(26);
        recovery.Opened(27, 15);
        // A still desktop has no new WGC frames. The keep-alive still produces pictures.
        for (var now = 28; now <= 40; now++)
            if (recovery.OutputStalled(now, now - 2))
                throw new InvalidOperationException("the keep-alive was mistaken for a stalled capture");
        if (!recovery.Observe(38) || recovery.Observe(38))
            throw new InvalidOperationException("the healthy stream was not recognized exactly once");
        if (recovery.OutputStalled(45, 38) || !recovery.OutputStalled(46, 38))
            throw new InvalidOperationException("the last packet stopped advancing without an encoder failure");

        recovery.Opened(46, null);
        if (recovery.OutputStalled(47, null) || recovery.OutputStalled(48, 47))
            throw new InvalidOperationException("a resolution change inherited an old stall");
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
    /// The sounds are handed to winmm as memory images, and one it does not take leaves a save without an
    /// answer. A silent copy goes the same way, so the check can run while somebody is playing or
    /// recording. What is in them is checked with the card.
    /// </summary>
    private static void EmbeddedSounds()
    {
        foreach (var wav in new[] { ExportNotification.SavedSound, ExportNotification.NotSavedSound })
        {
            if (wav.Length == 0)
                throw new InvalidOperationException("an embedded sound is missing from this build (check Clippy.csproj)");

            // Pinned like the original: winmm goes on reading after the call has returned.
            var silent = GC.AllocateUninitializedArray<byte>(wav.Length, pinned: true);
            wav.CopyTo(silent, 0);
            silent.AsSpan(NotificationCardSelfTest.Samples(silent)).Clear();
            if (!ExportNotification.PlayFromMemory(silent))
                throw new InvalidOperationException("winmm refused an embedded sound");
            silencedSounds.Add(silent);
            Console.WriteLine($"       {wav.Length} bytes, played from memory with the samples silenced");
        }
    }

    /// <summary>Kept alive for the winmm that may still be reading them.</summary>
    private static readonly List<byte[]> silencedSounds = [];

    private static void Expect(string? actual, string? expected, string label)
    {
        if (actual != expected)
            throw new InvalidOperationException(
                $"{label}: expected {(expected is null ? "null" : $"'{expected}'")}, got {(actual is null ? "null" : $"'{actual}'")}");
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

    private static void ScaleVideo()
    {
        D3D11.D3D11CreateDevice(IntPtr.Zero, DriverType.Warp, DeviceCreationFlags.BgraSupport,
            [FeatureLevel.Level_11_0], out var device, out _, out var context).CheckError();
        using (device)
        using (context)
        using (var scaler = new D3D11Scaler(device, context, 8, 6, 3))
        using (var read = device.CreateTexture2D(new Texture2DDescription(Format.B8G8R8A8_UNorm,
            8, 6, 1, 1, BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read)))
        {
            // Only the test reads pixels back. Mark each quadrant and change the colors
            // across pools to catch stale input, incorrect channel order or flipped UVs.
            uint[] colors = [0xffff0000, 0xff00ff00, 0xff0000ff, 0xffffffff];
            uint[] data = new uint[16 * 12];
            foreach (var bind in new[] { BindFlags.ShaderResource, BindFlags.None })
            {
                for (int i = 0; i < data.Length; ++i)
                    data[i] = colors[(i % 16 / 8) + (i / 96) * 2];
                using var source = device.CreateTexture2D<uint>(data, Format.B8G8R8A8_UNorm, 16, 12, bindFlags: bind);
                scaler.Draw(source);
                scaler.Draw(source);
                context.CopyResource(read, scaler.Output);
                var mapped = context.Map(read, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
                try
                {
                    for (int i = 0; i < 4; ++i)
                    {
                        int offset = (i / 2 * 5 * (int)mapped.RowPitch) + (i % 2 * 7 * 4);
                        if ((uint)System.Runtime.InteropServices.Marshal.ReadInt32(mapped.DataPointer, offset) != colors[i])
                            throw new InvalidOperationException($"Unexpected color in corner {i} ({bind}).");
                    }
                }
                finally { context.Unmap(read, 0); }
                scaler.ReleaseInputs();
                Array.Reverse(colors);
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
