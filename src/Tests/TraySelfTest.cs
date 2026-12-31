using System.Collections.Concurrent;
#if WINDOWS
using System.Runtime.InteropServices;
#endif
using static Clippy.ConfigSelfTest;

namespace Clippy;

/// <summary>
/// What the tray menus offer, say and store, without a desktop to show them on. Part of --test-config.
/// </summary>
internal static class TraySelfTest
{
    internal static void RunChecks(SelfTestResults results)
    {
        results.Check("Tray: every key and bitrate offered is one the config accepts", Choices);
        results.Check("Tray: only decodable history is offered", RecordingLabels);
        results.Check("Tray: a key that saves the other clip is refused", TakenKeys);
        results.Check("Tray: a storage limit names what it deletes", LimitTexts);
        results.Check("Tray: every setting that is clicked is in force and in the file", ClicksAreSaved);
        results.Check("Tray: replay storage changes on Restart and a pending change can be cancelled", ReplayStorage);
        results.Check("Tray: audio mode is saved for Restart independently of microphone changes", AudioMode);
        results.Check("Tray: only encoders that can run are offered", Encoders);
        results.Check("Tray: a clip can be saved from the menu", SaveRows);
        results.Check("Tray: the last clip is the newest one", LastClip);
        results.Check("Tray: an update is announced once and stays in the menu", UpdateRow);
#if WINDOWS
        results.Check("Tray: native groups and recording actions follow the recorder", WindowsMenu);
        results.Check("Tray: Windows video choices mark pending settings and restore Custom", WindowsQuality);
        results.Check("Tray: monitor commands preserve the selected display across topology changes", MonitorMenu);
#endif
#if LINUX
        results.Check("Tray: grouped desktop settings", LinuxGroups);
        results.Check("Tray: one Linux video update per preset and saved Custom choices", LinuxQuality);
        results.Check("Tray: live recording state", LinuxRecordingMenu);
        results.Check("Tray: a request for the whole menu builds it once", MenuIsBuiltOnce);
        results.Check("Tray: a click that changes nothing is answered", RefusalsAreShown);
        results.Check("Tray: the folder dialog asks for a folder and can be cancelled", FolderDialog);
#endif
    }

    private static void RecordingLabels()
    {
        foreach (var state in new[] { RecordingState.Buffering, RecordingState.Recovering,
                                      RecordingState.Paused, RecordingState.Unavailable })
            Expect(new RecordingStatus(state, 30).CanSave, false, state.ToString());
        Expect(new RecordingStatus(RecordingState.Paused).ToggleLabel, "Resume Recording", "paused action");
        Expect(new RecordingStatus(RecordingState.Recording, 190.99).Label, "Recording — 3:10 available", "floor");
        Expect(new RecordingStatus(RecordingState.Degraded, 1).CanSave, true, "shorter RAM clip");
        Expect(new RecordingStatus(RecordingState.Degraded).CanSave, false, "empty RAM");
        Expect(new RecordingStatus(RecordingState.Recording).Label, "Buffering", "waiting for keyframe");
    }

    /// <summary>
    /// A row the config does not accept is written to the file and replaced on the next load, so the menu
    /// would offer a setting that does not stick. Two names for one key would leave one of them as
    /// decoration, which is why the keypad rows are checked against the parser rather than trusted.
    /// </summary>
    private static void Choices()
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var codes = new HashSet<int>();
        foreach (var (key, _) in TraySettings.Hotkeys)
        {
            Expect(keys.Add(key), true, $"'{key}' is offered once");
            Expect(ClippyConfig.TryParseHotkey(key, out var code), true, $"the config can parse '{key}'");
            Expect(codes.Add(code), true, $"'{key}' has a key code of its own");
        }
        Expect((keys.Count, TraySettings.Hotkeys[TraySettings.FirstKeypadRow].Key), (22, "NumPad0"), "keys and the first one of the keypad");

        Expect(TraySettings.BitratesMbps.Distinct().Count(), TraySettings.BitratesMbps.Length, "different bitrates");
        foreach (var mbps in TraySettings.BitratesMbps)
        {
            Expect(Math.Clamp(mbps, ClippyConfig.MinVideoBitrateMbps, ClippyConfig.MaxVideoBitrateMbps), mbps, "bitrate in the range of the config");
            Expect(TraySettings.BitrateLabel(mbps).StartsWith($"{mbps} Mbps", StringComparison.Ordinal), true, $"the label names {mbps} Mbps");
        }
        Expect((TraySettings.BitrateLabel(6), TraySettings.BitrateLabel(25)),
            ("6 Mbps (~45 MB per minute)", "25 Mbps (~188 MB per minute)"), "labels");
    }

    private static void TakenKeys() => WithConfigFile("{ \"LongClipHotkey\": \"f9\" }", path =>
    {
        var config = ClippyConfig.LoadFrom(path);
        Expect(TraySettings.HotkeyClash(config, "F9", isShort: true), "F9 already saves the long clip. Choose another key.", "the long clip's key");
        Expect(TraySettings.HotkeyClash(config, "F8", isShort: false), "F8 already saves the short clip. Choose another key.", "the short clip's key");
        Expect(TraySettings.HotkeyClash(config, "F8", isShort: true), null, "the clip's own key");

        // Edited since the program read it: F7 would clash at the next start.
        File.WriteAllText(path, "{ \"LongClipHotkey\": \"F7\" }");
        Expect(TraySettings.HotkeyClash(config, "F7", isShort: true), "F7 is the long clip's key in config.json. Choose another key.", "a key only the file has");
        Expect(TraySettings.HotkeyClash(config, "F6", isShort: true), null, "a free key");

        File.Delete(path);
        Expect(TraySettings.HotkeyClash(config, "F7", isShort: true), null, "a free key without a file");
        Expect(File.Exists(path), false, "looking for the file creates it");
    });

    private static void LimitTexts()
    {
        const long megabyte = 1024 * 1024;
        Expect(TraySettings.LimitQuestion(10, 214, 83251 * megabyte),
            "A 10 GB limit permanently deletes the 214 oldest clips (81.3 GB) now. Continue?", "question about a limit");
        Expect(TraySettings.LimitQuestion(20, 1, 109 * megabyte),
            "A 20 GB limit permanently deletes the oldest clip (109 MB) now. Continue?", "question about one clip");
        Expect(TraySettings.FolderQuestion(10, 2, 300 * megabyte),
            "This folder is over your 10 GB limit. The 2 oldest clips in it (300 MB) will be permanently deleted. Use this folder?",
            "question about a folder");
        Expect(TraySettings.LimitWarning(10, 214, 83251 * megabyte),
            "10 GB limit: the next save or start deletes the 214 oldest clips (81.3 GB) for good. Choose Unlimited to keep them.",
            "card about a limit");
        Expect(TraySettings.LimitWarning(10, 1, 1024 * megabyte),
            "10 GB limit: the next save or start deletes the oldest clip (1.0 GB) for good. Choose Unlimited to keep it.",
            "card about one clip");
        Expect((TraySettings.Deleted(0), TraySettings.Deleted(1), TraySettings.Deleted(214)),
            ("", " 1 old clip deleted.", " 214 old clips deleted."), "what was deleted");
        Expect((TraySettings.LimitLabel(0), TraySettings.LimitLabel(50)), ("Unlimited", "50 GB"), "labels");
    }

    /// <summary>
    /// A row of the menu as the user sees it. Setting is false for one that does something at once, and
    /// Toggles is true for one that is switched on and off instead of being one of several.
    /// </summary>
    private sealed record Row(int Id, string Label, bool Checked, bool Enabled, bool Setting, bool Toggles);

    /// <summary>
    /// Clicks every setting in the menu. Afterwards the menu has to mark it, and a config read back from
    /// the file has to build the same marks: a choice that is only in memory is gone after a restart.
    /// </summary>
    private static void ClicksAreSaved() => WithConfigFile("{ \"VideoBitrateMbps\": 6 } // mine", path =>
    {
        using var menu = new Menu(path);
        var rows = menu.Rows();
        Expect(rows.Select(r => r.Id).Distinct().Count(), rows.Count, "different menu ids");

        menu.Click(rows.Single(r => r.Label.StartsWith("12 Mbps", StringComparison.Ordinal)).Id);
        Expect(File.ReadAllText(path), "{ \"VideoBitrateMbps\": 12 } // mine", "file after a click");

        // The codecs come before the encoders that rule one of them out.
        var settings = rows.Where(r => r is { Setting: true, Enabled: true }).OrderByDescending(r => r.Id).ToList();
        var refused = new List<string>();
        foreach (var row in settings)
        {
            var before = Values(menu.Config);
            var wanted = !row.Toggles || !menu.Rows().Single(r => r.Id == row.Id).Checked;
            menu.Click(row.Id);
            var marked = menu.Rows().Single(r => r.Id == row.Id).Checked;
            if (marked != wanted && Values(menu.Config) == before)
            {
                refused.Add(row.Label);
                continue;
            }

            using var restarted = new Menu(path);
            Expect(marked, wanted, $"'{row.Label}' ({row.Id}) is marked");
            Expect(restarted.Rows().Single(r => r.Id == row.Id).Checked, wanted, $"'{row.Label}' ({row.Id}) is marked after a restart");
        }

        // In either hotkey menu the key that saves the other clip, and nothing else.
        Console.WriteLine($"       {settings.Count} settings clicked, refused: {string.Join(", ", refused)}");
        Expect(refused.Count, 2, "clicks that changed nothing");

        static string Values(ClippyConfig config) =>
            System.Text.Json.JsonSerializer.Serialize(config, ClippyConfigContext.Default.ClippyConfig);
    });

    /// <summary>
    /// ffmpeg is not part of the download. Without it an encoder that needs it is greyed and says so, and
    /// the mark is on what is going to run.
    /// </summary>
    private static void Encoders() => InFolder(folder =>
    {
        var name = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
        var programs = Directory.CreateDirectory(Path.Combine(folder, "programs")).FullName;
        var path = $"{Path.Combine(folder, "missing")}{Path.PathSeparator}{Path.PathSeparator}\"{programs}\"";
        Expect(FfmpegLocator.IsIn(folder, path), false, "ffmpeg is found where there is none");
        Expect(FfmpegLocator.IsIn(folder, null), false, "ffmpeg is found without a PATH");
        File.WriteAllText(Path.Combine(programs, name), "");
        Expect(FfmpegLocator.IsIn(folder, path), true, "ffmpeg is found in a folder of PATH");
        Expect(FfmpegLocator.IsIn(programs, null), true, "ffmpeg is found next to the program");

        if (File.Exists(Path.Combine(AppContext.BaseDirectory, name)))
            throw new SelfTestSkippedException($"cannot test the menu without ffmpeg, {name} is next to the program");

        // The encoder and codec rows: * is the mark, - is grey.
        string Menu(string encoder)
        {
            var config = Path.Combine(folder, "config.json");
            File.WriteAllText(config, $"{{ \"VideoEncoder\": \"{encoder}\" }}");
            using var menu = new Menu(config);
            return string.Join(" | ", menu.Rows().Where(r => r.Id is >= 1401 and <= 1405).OrderBy(r => r.Id)
                .Select(r => $"{(r.Checked ? "*" : "")}{(r.Enabled ? "" : "-")}{r.Label}"));
        }

        var before = Environment.GetEnvironmentVariable("PATH");
        try
        {
            Environment.SetEnvironmentVariable("PATH", folder);
#if WINDOWS
            foreach (var encoder in ClippyConfig.SupportedVideoEncoders)
                Expect(Menu(encoder),
                    "-NVIDIA NVENC via ffmpeg (h264_nvenc) - needs ffmpeg.exe | -CPU x264 (libx264) - needs ffmpeg.exe | " +
                    "*Direct NVENC (0-copy VRAM, no ffmpeg) | *HEVC / H.265  (sharper at the same bitrate) | H.264  (wider compatibility)",
                    $"menu for {encoder} without ffmpeg");

            Environment.SetEnvironmentVariable("PATH", programs);
            Expect(Menu("libx264"),
                "NVIDIA NVENC via ffmpeg (h264_nvenc) | *CPU x264 (libx264) | Direct NVENC (0-copy VRAM, no ffmpeg) | " +
                "-HEVC / H.265 (Direct NVENC only) | *H.264  (wider compatibility)",
                "menu for libx264 with ffmpeg");
            var pathToConfig = Path.Combine(folder, "codec.json");
            File.WriteAllText(pathToConfig, "{}");
            using var menu = new Menu(pathToConfig);
            void CheckCodec(int id, bool pending)
            {
                var groups = new Dictionary<string, string>();
                var rows = menu.Rows(groups);
                Expect(rows.Single(r => r.Id is 1404 or 1405 && r.Checked).Id, id, "single checked codec");
                Expect(groups["Video Settings"].Contains("Video Codec (after Restart)"), pending, "effective codec change");
            }
            CheckCodec(1404, false);
            menu.Click(1405);
            CheckCodec(1405, true);
            menu.Click(1404);
            CheckCodec(1404, false);
            menu.Click(1402); // FFmpeg uses H.264 even with an HEVC preference.
            CheckCodec(1405, true);
            Expect(menu.Rows().Single(r => r.Label == "Balanced (Native, 60 FPS)").Checked, true, "CPU preset");
            menu.Click(1403);
            CheckCodec(1404, false);
#else
            const string codecs = " | *HEVC / H.265  (sharper at the same bitrate) | H.264  (wider compatibility)";
            Expect(Menu("h264_nvenc"), "-CPU (x264 or x265, follows Video Codec) - needs ffmpeg | *Hardware (NVIDIA NVENC)" + codecs,
                "menu for h264_nvenc without ffmpeg");
            Environment.SetEnvironmentVariable("PATH", programs);
            Expect(Menu("libx264"), "*CPU (x264 or x265, follows Video Codec) | Hardware (NVIDIA NVENC)" + codecs,
                "menu for libx264 with ffmpeg");
#endif
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", before);
        }
    });

    private static void AudioMode() => WithConfigFile("{}", path =>
    {
        using var menu = new Menu(path);
        static string Checked(Menu m) => m.Rows().Single(row =>
            row.Checked && (row.Id == TraySettings.MixedAudio || row.Id == TraySettings.SeparateTracks)).Label;
        string Choose(uint id) => string.Join(" ", Cards.During(() => menu.Click((int)id)));

        Expect(Checked(menu), "Mixed (Default)", "old configuration");
        Expect(Choose(TraySettings.MixedAudio), "", "already active");
        Expect(File.ReadAllText(path), "{}", "unchanged configuration");
        Expect(Choose(TraySettings.SeparateTracks).Contains("Restart clears replay history"), true, "restart warning");
        Expect(Checked(menu), "Separate Tracks (after Restart)", "pending");
        Expect(menu.Rows().Single(row => row.Id == TraySettings.MixedAudio).Label, "Mixed (active)", "running");
        menu.Click(menu.Rows().Single(row => row.Label == "Record Microphone").Id);
        Expect(Checked(menu), "Separate Tracks (after Restart)", "still pending after microphone toggle");
        using var restarted = new Menu(path);
        Expect(Checked(restarted), "Separate Tracks", "after restart");
        Choose(TraySettings.MixedAudio);
        Expect(Checked(menu), "Mixed (Default)", "change cancelled");
        Expect(ClippyConfig.LoadFrom(path).RecordMicrophone, true, "microphone choice preserved");

        File.Delete(path);
        Directory.CreateDirectory(path);
        Expect(Choose(TraySettings.SeparateTracks).Contains("could not be saved"), true, "write failure reported");
        Expect(Checked(menu), "Mixed (Default)", "no pending change on failed save");
    });

    private static void ReplayStorage() => WithConfigFile("{}", path =>
    {
        using var menu = new Menu(path);
        Row Storage(uint id) => menu.Rows().Single(row => row.Id == id);
        string Choose(uint id) => string.Join(" ", Cards.During(() => menu.Click((int)id)));

        Expect(Storage(TraySettings.OnlyRam).Checked, true, "default mode");
        Expect(Choose(TraySettings.OnlyRam), "", "click on the active mode");
        Expect(File.ReadAllText(path), "{}", "unchanged settings");
        Expect(Choose(TraySettings.Hybrid).Contains("Restart clears replay history"), true, "warning before restart");
        Expect(Storage(TraySettings.OnlyRam).Label, "Only RAM (Default) (active)", "running mode");
        Expect(Storage(TraySettings.Hybrid).Label, "Hybrid (RAM + SSD) (after Restart)", "pending mode");
        Expect(Choose(TraySettings.Hybrid), "", "repeat pending choice");
        using var restarted = new Menu(path);
        Expect(restarted.Rows().Single(row => row.Checked && row.Id == TraySettings.Hybrid).Label,
            "Hybrid (RAM + SSD)", "mode after restart");
        Choose(TraySettings.OnlyRam);
        Expect(ClippyConfig.LoadFrom(path).BufferStorageMode, "ram_only", "cancelled change");
        Expect(Storage(TraySettings.OnlyRam).Label, "Only RAM (Default)", "no pending change");
    });

    private static void SaveRows() => WithConfigFile("{ \"ShortClipSeconds\": 90, \"LongClipHotkey\": \"NumPad1\" }", path =>
    {
        using var menu = new Menu(path);
        List<Row> SaveRows() => [.. menu.Rows().Where(r => r.Label.StartsWith("Save Last", StringComparison.Ordinal)).OrderBy(r => r.Id)];
#if WINDOWS
        Expect(SaveRows().Any(r => r.Enabled), false, "a clip can be saved before there is a recording");
        menu.StartRecording();
#endif
        var rows = SaveRows();
        Expect(string.Join(", ", rows.Select(r => r.Label)), "Save Last 90 Seconds (F8), Save Last 3 Minutes (NumPad1)", "rows");
        foreach (var (row, seconds) in new[] { (rows[0], 90.0), (rows[1], 180.0) })
        {
            Expect(row.Enabled, true, $"'{row.Label}' can be clicked");
            menu.Click(row.Id);
            Expect(menu.Saved.TryTake(out var saved, 5000) ? saved : 0, seconds, $"seconds saved by '{row.Label}'");
        }

        Expect(TraySettings.SaveLabel(60, "F8"), "Save Last 60 Seconds (F8)", "row for one minute");
        Expect(TraySettings.SaveLabel(120, "F9"), "Save Last 2 Minutes (F9)", "row for two minutes");
        Expect(TraySettings.SaveLabel(12.5, "F9"), "Save Last 12.5 Seconds (F9)", "row for a length set by hand");
    });

    /// <summary>
    /// "Open Last Clip" opens the newest file by write time, and every way of getting that wrong is
    /// invisible until a user watches the wrong moment open.
    /// </summary>
    private static void LastClip() => InFolder(folder =>
    {
        string Write(string name, DateTime when)
        {
            var file = Path.Combine(folder, name);
            File.WriteAllText(file, "");
            File.SetLastWriteTimeUtc(file, when);
            return file;
        }

        Expect(PlatformClipPath.Newest(folder), null, "last clip of an empty folder");
        // The newest one is neither the first nor the last by name, and it is created first ON PURPOSE:
        // any other order fails here instead of agreeing by accident.
        var newest = Write("clip-2.mp4", DateTime.UtcNow);
        Write("clip-1.mp4", DateTime.UtcNow.AddHours(-1));
        Write("clip-3.mp4", DateTime.UtcNow.AddHours(-2));
        Write("notes.txt", DateTime.UtcNow.AddMinutes(1));
        Expect(PlatformClipPath.Newest(folder), newest, "last clip");
        Expect(PlatformClipPath.Newest(Path.Combine(folder, "does-not-exist")), null, "last clip of a missing folder");
    });

    private static void UpdateRow() => WithConfigFile("{}", path =>
    {
        using var menu = new Menu(path);
        string Row() => menu.Rows().Single(r => r.Id == 1005).Label;
        string Say(UpdateInfo info, bool asked) => string.Join(" / ", Cards.During(() => UpdateService.Report(info, asked)));
        static UpdateInfo Found(string tag) => new(true, tag, "", "");
        const string card = "Clippy Update: v98.0.0 is available. Choose Update to v98.0.0 in the tray menu.";

        Expect((Say(UpdateInfo.Unknown("no network"), asked: false), Row()), ("", "Check for Updates"), "a failure nobody asked about");
        Expect((Say(Found("v98.0.0"), asked: false), Row()), (card, "Update to v98.0.0"), "a new version");
        Expect(Say(Found("v98.0.0"), asked: false), "", "the same version again");
        Expect((Say(UpdateInfo.Unknown("no network"), asked: true), Row()), ("Update Failed: no network", "Update to v98.0.0"), "a failure after a click");
        Expect((Say(Found("v99.0.0"), asked: true), Row()), ("", "Update to v99.0.0"), "a click, which goes on to install it");
        Expect((Say(UpdateInfo.UpToDate, asked: true), Row()),
            ($"Up to Date: Clippy {UpdateService.Version} is the latest version", "Check for Updates"), "nothing newer after a click");
        Expect(Say(UpdateInfo.UpToDate, asked: false), "", "nothing newer at startup");
    });

#if WINDOWS
    private static void WindowsMenu() => WithConfigFile("{}", path =>
    {
        using var menu = new Menu(path);
        var status = new RecordingStatus(RecordingState.Recording, 190);
        menu.Tray.recordingStatus = () => status;
        menu.Tray.setPaused = paused => status = new(paused ? RecordingState.Paused : RecordingState.Buffering);
        menu.Tray.saveClip = menu.Saved.Add;

        var groups = new Dictionary<string, string>();
        var rows = menu.Rows(groups);
        Expect(groups[""], "Recording — 3:10 available | - | Save Last 30 Seconds (F8) | Save Last 3 Minutes (F9) | " +
            "Pause Recording | - | Open Clips Folder | Open Last Clip | - | Replay Settings | Video Settings | " +
            "Audio Settings | Hotkeys | Notifications | Advanced | - | " +
            TraySettings.UpdateLabel(UpdateService.AvailableTag) + " | Restart | Exit", "root");
        Expect(groups["Replay Settings"], "Short Clip Duration | Long Clip Duration | Buffer Storage | Clips Storage Limit", "replay");
        Expect(groups["Video Settings"], "Monitor | Quality Preset | Resolution | Frame Rate | Video Bitrate | Video Codec | Video Encoder", "video");
        Expect(rows.Single(r => r.Label == "Custom").Enabled, false, "no custom settings yet");
        Expect(groups["Audio Settings"], "Audio Mode | Audio Device | Microphone (now off) | Ignore Discord Sound", "audio");
        Expect(groups["Hotkeys"], "Short Clip Hotkey (now F8) | Long Clip Hotkey (now F9)", "keys");
        Expect(groups["Advanced"], "Open Config | Select Clips Folder... | Open Logs Folder | Copy Diagnostics", "advanced");
        var sensitive = new ClippyConfig
        {
            OutputFolder = @"C:\Users\private", LogsFolder = "private", AudioDevice = "private",
            MicrophoneDevice = "private", VideoCodec = "private", VideoEncoder = "private",
            BufferStorageMode = "private",
        };
        using var sample = new TrayIcon(sensitive, () => throw new InvalidOperationException(), () => { });
        var report = sample.Diagnostics();
        Expect(report.Contains("private", StringComparison.OrdinalIgnoreCase), false, "diagnostics omit personal strings");
        Expect(menu.Tray.Diagnostics().Contains("Recording — 3:10 available"), true, "diagnostics use live status");
        Expect(rows[0].Enabled, false, "status is informational");

        var pauseId = rows.Single(r => r.Enabled && r.Label == "Pause Recording").Id;
        menu.Click(pauseId);
        menu.Click(pauseId);
        rows = menu.Rows();
        Expect(rows[0].Label, "Paused", "after pause");
        Expect(rows.Any(r => r.Id is 1009 or 1010 && r.Enabled), false, "save while paused");
        var resumeId = rows.Single(r => r.Enabled && r.Label == "Resume Recording").Id;
        menu.Click(resumeId);
        menu.Click(resumeId);
        rows = menu.Rows();
        Expect(rows[0].Label, "Buffering", "after resume");
        Expect(rows.Any(r => r.Id is 1009 or 1010 && r.Enabled), false, "save before new history");

        status = new(RecordingState.Degraded, 5);
        rows = menu.Rows();
        Expect(rows.Count(r => r.Id is 1009 or 1010 && r.Enabled), 2, "shorter RAM saves");
        status = new(RecordingState.Recovering);
        menu.Click(1009);
        menu.Click(1010);
        Expect(menu.Saved.Count, 0, "stale save clicks after capture loss");

        menu.Click(rows.Single(r => r.Label.StartsWith("12 Mbps", StringComparison.Ordinal)).Id);
        menu.Rows(groups);
        Expect(groups["Video Settings"], "Monitor | Quality Preset (after Restart) | Resolution | Frame Rate | Video Bitrate (after Restart) | Video Codec | Video Encoder", "pending bitrate");
    });

    private static void WindowsQuality() => WithConfigFile("{ \"VideoBitrateMbps\": 7 }", path =>
    {
        using var menu = new Menu(path);
        var groups = new Dictionary<string, string>();
        var rows = menu.Rows(groups);
        Row Choice(string label) => rows.Single(r => r.Label == label);
        Expect(Choice("Custom").Checked && Choice(TraySettings.BitrateLabel(7)).Checked, true, "legacy bitrate");
        const string performance = "Performance (720p, 30 FPS, 3 Mbps)";
        menu.Click(Choice(performance).Id);
        rows = menu.Rows(groups);
        Expect(groups["Video Settings"], "Monitor | Quality Preset (after Restart) | Resolution (after Restart) | Frame Rate (after Restart) | Video Bitrate (after Restart) | Video Codec | Video Encoder", "pending preset");
        Expect(Choice(performance).Checked && Choice("720p").Checked && Choice("30 FPS").Checked &&
            Choice(TraySettings.BitrateLabel(3)).Checked, true, "all preset marks");
        Expect(VideoQuality.From(ClippyConfig.LoadFrom(path)), new VideoQuality("720p", 30, 3), "saved preset");
        menu.Click(Choice("Custom").Id);
        rows = menu.Rows(groups);
        Expect(groups["Video Settings"].Contains("after Restart"), false, "pending changes cancelled");
        Expect(Choice(TraySettings.BitrateLabel(7)).Checked, true, "custom value restored");
        menu.Click(Choice("Quality (Native, 60 FPS, 12 Mbps)").Id);
        menu.Click(Choice("900p").Id);
        rows = menu.Rows(groups);
        Expect(Choice("Custom").Checked && Choice("900p").Checked && Choice("60 FPS").Checked, true, "manual edit");
    });

    private static void MonitorMenu() => WithConfigFile("{}", path =>
    {
        using var menu = new Menu(path);
        var changes = 0;
        menu.Tray.monitorSelected = () => changes++;
        var first = new WindowsDisplay(1, "id-a", "Office", 1920, 1080, 0, true);
        var second = new WindowsDisplay(2, "id-b", "Studio", 2560, 1440, 0, false);
        WindowsDisplay[] snapshot = [first, second];
        var groups = new Dictionary<string, string>();
        var rows = menu.Rows(groups, snapshot);
        const string automatic = "Primary Monitor (Automatic)";
        const string studio = "Studio (2560×1440)";
        Expect(groups["Monitor"], $"{automatic} | Office (1920×1080) | {studio}", "monitor names");
        Expect(rows.Single(r => r.Label == automatic).Checked, true, "automatic default");
        snapshot[1] = first;
        var choice = rows.Single(r => r.Label == studio).Id;
        menu.Click(choice);
        menu.Click(choice);
        Expect((ClippyConfig.LoadFrom(path).WindowsMonitor, changes), ("id-b", 1), "stable menu identity");

        rows = menu.Rows(groups, [first, first with { Id = "" }]);
        Expect(groups["Monitor"], $"{automatic} | Office (1920×1080) | Saved monitor (unavailable)", "missing display");
        var missing = rows.Single(r => r.Label == "Saved monitor (unavailable)");
        Expect((missing.Checked, missing.Enabled), (true, false), "unavailable choice");
        menu.Click(missing.Id);
        rows = menu.Rows(groups, [second with { Handle = 3 }, first]);
        Expect(rows.Single(r => r.Label == studio).Checked, true, "display returns at a new index");
        menu.Click(rows.Single(r => r.Label == automatic).Id);
        Expect((ClippyConfig.LoadFrom(path).WindowsMonitor, changes), ("", 2), "restore automatic");
    });

    /// <summary>The Windows menu, built but never shown, and read back from Windows.</summary>
    private sealed class Menu(string configPath) : IDisposable
    {
        public readonly ClippyConfig Config = ClippyConfig.LoadFrom(configPath);
        private TrayIcon? tray;
        public TrayIcon Tray => tray ??= new TrayIcon(Config, () => Path.Combine(Path.GetDirectoryName(configPath)!, "clips"), () => { });

        public List<Row> Rows(Dictionary<string, string>? groups = null, WindowsDisplay[]? displays = null)
        {
            var rows = new List<Row>();
            var menu = Tray.BuildMenu(displays);
            try { Read(menu, ""); }
            finally { DestroyMenu(menu); }
            return rows;

            void Read(nint from, string parent)
            {
                const uint MF_BYPOSITION = 0x400, MF_GRAYED = 0x1, MF_CHECKED = 0x8, MF_SEPARATOR = 0x800;
                var labels = groups is null ? null : new List<string>();
                for (var i = 0; i < GetMenuItemCount(from); i++)
                {
                    // A popup stores its child count in the high byte, overlapping MF_SEPARATOR.
                    var sub = GetSubMenu(from, i);
                    var item = new TrayIcon.MenuIcons.Item
                    {
                        Size = (uint)Marshal.SizeOf<TrayIcon.MenuIcons.Item>(), Mask = 0x100 // MIIM_FTYPE
                    };
                    if (!GetMenuItemInfoW(from, (uint)i, true, ref item) ||
                        ((item.Type & 0x2000) != 0) != (sub != 0))
                        throw new InvalidOperationException($"Unexpected cascade direction in {parent} at row {i}, type {item.Type:X}.");
                    var state = GetMenuState(from, (uint)i, MF_BYPOSITION);
                    if (sub == 0 && (state & MF_SEPARATOR) != 0)
                    {
                        labels?.Add("-");
                        continue;
                    }

                    var text = new char[256];
                    var length = GetMenuStringW(from, (uint)i, text, text.Length, MF_BYPOSITION);
                    var label = new string(text, 0, length);
                    labels?.Add(label);
                    if (sub != 0)
                    {
                        Read(sub, label);
                        continue;
                    }

                    // Advanced contains actions, including a real folder picker. Never click these as settings.
                    var id = (int)GetMenuItemID(from, i);
                    rows.Add(new Row(id, label, (state & MF_CHECKED) != 0, (state & MF_GRAYED) == 0,
                        Setting: parent is not ("" or "Advanced"),
                        Toggles: label is "Play Sound" or "Record Microphone" or "Ignore Discord Sound"));
                }
                if (groups is not null)
                    groups[parent] = string.Join(" | ", labels!);
            }
        }

        public void Click(int id) => Tray.OnMenuClicked((uint)id);

        public readonly BlockingCollection<double> Saved = [];

        /// <summary>The thread that saves clips, without the keyboard hook that also feeds it.</summary>
        public void StartRecording()
        {
            var hotkeys = new HotkeyService(Saved.Add, Config);
            hotkeys.StartWorker();
            Tray.recordingStatus = () => new RecordingStatus(RecordingState.Recording, 180);
            Tray.saveClip = hotkeys.Request;
        }

        public void Dispose() => tray?.Dispose();

        [DllImport("user32.dll")] private static extern int GetMenuItemCount(nint menu);
        [DllImport("user32.dll")] private static extern uint GetMenuItemID(nint menu, int position);
        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern bool GetMenuItemInfoW(nint menu, uint index, bool byPosition, ref TrayIcon.MenuIcons.Item item);
        [DllImport("user32.dll")] private static extern nint GetSubMenu(nint menu, int position);
        [DllImport("user32.dll")] private static extern uint GetMenuState(nint menu, uint item, uint flags);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetMenuStringW(nint menu, uint item, [Out] char[] text, int capacity, uint flags);
        [DllImport("user32.dll")] private static extern bool DestroyMenu(nint menu);
    }
#endif

    /// <summary>Collects what the user would be shown while the action runs.</summary>
    private sealed class Cards : INotificationPresenter
    {
        private readonly List<string> shown = [];

        public static List<string> During(Action action)
        {
            var cards = new Cards();
            NotificationCenter.SetPresenter(cards);
            try { action(); }
            finally { NotificationCenter.SetPresenter(null); }
            return cards.shown;
        }

        public void ShowOrUpdate(NotificationPayload payload) => shown.Add($"{payload.Title}: {payload.Subtitle}");

        public void Dispose() { }
    }

#if LINUX
    /// <summary>A recorder that only remembers what the menu asked of it.</summary>
    internal sealed class Host(ClippyConfig config, string folder) : LinuxTrayIcon.IHost
    {
        public readonly List<string> Asked = [];
        public (string Name, string Description)[] Sinks = [("sink.a", "Speakers"), ("sink.b", "Headset")];

        public ClippyConfig Config => config;
        public string ClipsFolder => Path.Combine(folder, "clips");
        public string ConfigPath => Path.Combine(folder, "config.json");
        public readonly BlockingCollection<double> Saved = [];
        public RecordingStatus Status { get; set; } = new(RecordingState.Recording, 90);
        public long Generation { get; private set; }
        public bool CanPause { get; set; } = true;
        public readonly BlockingCollection<bool> Pauses = [];
        public void SetPaused(bool paused, long observed)
        {
            if (Generation != observed) return;
            Status = new(paused ? RecordingState.Paused : RecordingState.Buffering);
            Generation++;
            Pauses.Add(paused);
        }
        public string SaveClip(bool shortClip, long observed)
        {
            if (Generation == observed)
                Saved.Add(shortClip ? config.ShortClipSeconds : config.LongClipSeconds);
            return "";
        }
        public void SetVideoEncoding(int bitrateMbps, string codec, string encoder) => Asked.Add($"video {bitrateMbps} {codec} {encoder}");
        public int Listed;
        public IReadOnlyList<(string Name, string Description)> ListAudioSinks() { Listed++; return Sinks; }
        public void SetClipsFolder(string path) => Asked.Add($"folder {path}");
        public void SelectScreen(long observed) => Asked.Add("screen");
        public void RestartAudio() => Asked.Add($"audio {config.AudioDevice} {config.MicrophoneDevice} {config.RecordMicrophone}");
        public IReadOnlyList<(string Name, string Description)> ListMicrophones() => [("mic.a", "Webcam"), ("mic.b", "Desk")];
        public void RebindHotkeys(string shortKey, string longKey) => Asked.Add($"keys {shortKey} {longKey}");
        public void RestartProcess() => Asked.Add("restart");
        public void RequestExit() => Asked.Add("exit");
    }

    /// <summary>The Linux menu, as a panel would ask for it.</summary>
    private sealed class Menu : IDisposable
    {
        public readonly ClippyConfig Config;
        public readonly BlockingCollection<double> Saved;
        private readonly LinuxTrayIcon tray;

        public Menu(string configPath)
        {
            Config = ClippyConfig.LoadFrom(configPath);
            var host = new Host(Config, Path.GetDirectoryName(configPath)!);
            Saved = host.Saved;
            tray = new LinuxTrayIcon(host);
        }

        // "Start with System" is marked like a setting, but a click would change this system's autostart.
        public List<Row> Rows() =>
        [
            .. LinuxTrayIcon.FlattenMenu(tray.BuildMenu()).Select(e =>
                new Row(e.Id, e.Label, e.ToggleState == 1, e.Enabled,
                    Setting: e.ToggleType is not null && e.Label != "Start with System", Toggles: e.ToggleType == "checkmark")),
        ];

        public void Click(int id) => tray.OnMenuClicked(id);

        public void Dispose() => tray.Dispose();
    }

    private static void LinuxGroups() => InFolder(folder =>
    {
        var host = new Host(new ClippyConfig(), folder);
        using var tray = new LinuxTrayIcon(host);
        var rows = tray.BuildMenu().Children;
        string Group(string name) => string.Join("|", rows.Single(r => r.Label == name).Children.Select(r => r.Label));
        Expect(Group("Replay Settings"), "Short Clip Duration|Long Clip Duration|Buffer Storage|Clips Storage Limit", "replay");
        Expect(Group("Video Settings"), "Select Screen / Monitor...|Quality Preset|Resolution|Frame Rate|Video Bitrate|Video Codec|Video Encoder", "video");
        Expect(Group("Audio Settings"), "Audio Mode|Audio Device|Microphone", "audio");
        Expect(Group("Advanced"), "Open Config|Select Clips Folder...|Open Logs Folder|Start with System", "advanced");
    });

    private static void LinuxQuality() => WithConfigFile("{}", path =>
    {
        var host = new Host(ClippyConfig.LoadFrom(path), Path.GetDirectoryName(path)!);
        using var tray = new LinuxTrayIcon(host);
        LinuxTrayIcon.MenuEntry Row(string label) =>
            LinuxTrayIcon.FlattenMenu(tray.BuildMenu()).Single(e => e.Label == label);
        void Choose(string label) => tray.OnMenuClicked(Row(label).Id);

        const string performance = "Performance (720p, 30 FPS, 3 Mbps)";
        Expect(Row("Balanced (Native, 60 FPS, 6 Mbps)").ToggleState, 1, "fresh defaults");
        Expect(Row("Custom").Enabled, false, "no saved custom choice");
        Choose("Custom");
        Expect(host.Asked.Count, 0, "disabled Custom ignored");
        Choose(performance);
        Expect(host.Asked.Count, 1, "one request for all three settings");
        foreach (var label in new[] { performance, "720p", "30 FPS", TraySettings.BitrateLabel(3) })
            Expect(Row(label).ToggleState, 1, label);
        Expect(VideoQuality.From(ClippyConfig.LoadFrom(path)), new VideoQuality("720p", 30, 3), "saved preset");
        Choose("900p");
        Expect(Row("Custom").ToggleState, 1, "manual choice");
        Choose("Quality (Native, 60 FPS, 12 Mbps)");
        Expect(Row("Custom").Enabled, true, "custom retained");
        Choose("Custom");
        Expect(VideoQuality.From(ClippyConfig.LoadFrom(path)), new VideoQuality("900p", 30, 3), "restored choice");
        host.Config.VideoBitrateMbps = 7;
        Expect(Row(TraySettings.BitrateLabel(7)).ToggleState, 1, "custom bitrate");
        host.Config.VideoEncoder = "libx264";
        Expect(Row("Video Bitrate (hardware only)").Children.Count > 0, true, "CPU bitrate limitation");
        // A read-only installation supports session-only changes.
        var calls = host.Asked.Count;
        var previous = VideoQuality.From(host.Config);
        File.Delete(path);
        Directory.CreateDirectory(path);
        Choose("Performance (720p, 30 FPS)");
        Expect(host.Asked.Count, calls + 1, "one session-only restart");
        Expect(VideoQuality.From(host.Config), new VideoQuality("720p", 30, 3), "entire session-only preset");
        Expect(host.Config.LastCustomVideo == previous, true, "session-only Custom choice retained");
    });

    private static void LinuxRecordingMenu() => InFolder(folder =>
    {
        var host = new Host(new ClippyConfig(), folder);
        using var tray = new LinuxTrayIcon(host);
        var rows = tray.BuildMenu().Children;
        Expect(string.Join("|", rows.Select(r => r.Separator ? "-" : r.Label)),
            "Recording — 1:30 available|-|Save Last 30 Seconds (F8)|Save Last 3 Minutes (F9)|Pause Recording|-|" +
            "Open Clips Folder|Open Last Clip|-|Replay Settings|Video Settings|Audio Settings|Hotkeys|Notifications|Advanced|-|" +
            TraySettings.UpdateLabel(UpdateService.AvailableTag) + "|Restart|Exit", "top level");
        Expect(rows[0].Enabled, false, "read-only status");
        foreach (var pause in new[] { true, false })
        {
            var oldAction = rows[4].Id;
            tray.OnMenuClicked(oldAction);
            Expect(host.Pauses.TryTake(out var actual, 5000) && actual == pause, true, "toggle reached recorder");
            tray.OnMenuClicked(oldAction);
            Expect(host.Pauses.TryTake(out _, 100), false, "delayed duplicate action ignored");
            rows = tray.BuildMenu().Children;
            Expect(rows[0].Label, pause ? "Paused" : "Buffering", "current status");
            Expect(rows[4].Label, pause ? "Resume Recording" : "Pause Recording", "toggle label");
            Expect(rows[2].Enabled || rows[3].Enabled, false, "save disabled");
            tray.OnMenuClicked(rows[2].Id);
            tray.OnMenuClicked(rows[3].Id);
            Expect(host.Saved.TryTake(out _, 100), false, "forged clicks ignored");
        }
        host.Status = new(RecordingState.Degraded, 6);
        rows = tray.BuildMenu().Children;
        Expect(rows[2].Enabled && rows[3].Enabled, true, "shorter replay still usable");
        host.CanPause = false;
        Expect(tray.BuildMenu().Children[4].Enabled, false, "timed recording cannot discard history");
    });

    private static void MenuIsBuiltOnce() => InFolder(folder =>
    {
        var host = new Host(new ClippyConfig(), folder);
        using var tray = new LinuxTrayIcon(host);
        int[] ids = [0, .. LinuxTrayIcon.FlattenMenu(tray.BuildMenu()).Select(e => e.Id), 9999];
        var request = new DbusWriter();
        var (length, start) = request.BeginArray(4);
        foreach (var id in ids)
            request.Int32(id);
        request.EndArray(length, start);
        request.WriteStringArray([]);

        host.Listed = 0;
        var answer = tray.ServeGetGroupProperties(new DbusReader(request.ToBytes()));
        Expect(host.Listed, 1, $"menus built for {ids.Length} ids");
        var text = System.Text.Encoding.UTF8.GetString(answer);
        foreach (var label in new[] { "Open Clips Folder", "NumPad 9", "Headset", "Exit" })
            Expect(text.Contains(label), true, $"'{label}' is in the answer");
    });

    private static void RefusalsAreShown() => InFolder(folder =>
    {
        var path = Path.Combine(folder, "config.json");
        File.WriteAllText(path, "{ \"ShortClipHotkey\": \"F2\" }");
        var host = new Host(ClippyConfig.LoadFrom(path), folder);
        using var tray = new LinuxTrayIcon(host);
        int Row(string label) => LinuxTrayIcon.FlattenMenu(tray.BuildMenu()).First(e => e.Label == label).Id;
        string Click(int id) => string.Join(" / ", Cards.During(() => tray.OnMenuClicked(id)));

        Expect(Click(3000 + 8), "Clippy: F9 already saves the long clip. Choose another key.", "answer to a taken key");
        Expect(Click(4000 + 1), "Clippy: F2 already saves the short clip. Choose another key.", "answer to the other taken key");
        Expect(Click(Row("Open Last Clip")), "Clippy: No clips yet. Press F2 to save one.", "answer without a clip");

        // The index of a click belongs to the menu the user saw, whatever is plugged in since.
        var headset = Row("Headset");
        host.Sinks = [("sink.b", "Headset")];
        Click(headset);
        Expect(ClippyConfig.LoadFrom(path).AudioDevice, "sink.b", "device picked from the menu that was open");

        // A file that cannot be replaced: the choice is in force, and the user learns that it will not last.
        File.Delete(path);
        Directory.CreateDirectory(path);
        Expect(Click(Row("15 seconds")).StartsWith("Clippy: The change could not be saved to config.json"), true, "answer when saving fails");
        Expect(host.Config.ShortClipSeconds, 15.0, "clip length in force");
    });

    /// <summary>
    /// With stand-ins for the two dialogs on PATH. The first may be missing, may fail to open or may be
    /// cancelled, and only the last of these ends the question.
    /// </summary>
    private static void FolderDialog() => InFolder(folder =>
    {
        Expect(string.Join(" | ", LinuxTrayIcon.FolderDialogs("/home/a b/clips").Select(d => $"{d.Program} {string.Join(" ", d.Arguments)}")),
            "zenity --file-selection --directory --filename=/home/a b/clips/ | kdialog --getexistingdirectory /home/a b/clips",
            "the two dialogs");

        var programs = Directory.CreateDirectory(Path.Combine(folder, "bin")).FullName;
        var chosen = Directory.CreateDirectory(Path.Combine(folder, "my clips")).FullName;
        void Program(string name, string body)
        {
            var file = Path.Combine(programs, name);
            File.WriteAllText(file, $"#!/bin/sh\n{body}\n");
            if (OperatingSystem.IsLinux())
                File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var config = Path.Combine(folder, "config.json");
        File.WriteAllText(config, "{ \"OutputFolder\": \"\", \"MaxClipsFolderSizeGB\": 10 }");
        var host = new Host(ClippyConfig.LoadFrom(config), folder);
        using var tray = new LinuxTrayIcon(host);
        var path = Environment.GetEnvironmentVariable("PATH");
        Environment.SetEnvironmentVariable("PATH", programs);
        try
        {
            string Pick() => string.Join(" / ", Cards.During(tray.PickClipsFolder));
            Expect(Pick(), "Clippy: Install zenity or kdialog to choose a folder, or set OutputFolder in config.json.", "answer without a dialog");

            Program("kdialog", $"echo '{chosen}'");
            Program("zenity", "exit 1");
            Expect(Pick(), "", "answer to a cancelled dialog");
            Expect(host.Config.OutputFolder, "clips", "folder after a cancelled dialog");

            Program("zenity", "exit 255");
            Expect(Pick(), $"Clippy: Clips folder: {chosen}", "answer to a folder from the second dialog");
            var restarted = ClippyConfig.LoadFrom(config);
            Expect((restarted.OutputFolder, restarted.MaxClipsFolderSizeGB), (chosen, 0), "folder and limit in the file");
            Expect(host.Asked.Last(), $"folder {chosen}", "what the recorder was told");
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", path);
        }
    });
#endif
}
