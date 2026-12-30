namespace Clippy;

/// <summary>
/// The code that writes, deletes or replaces the user's files -- settings, clips, logs, updates -- on
/// both systems, the tray menus that set it off (<see cref="TraySelfTest"/>), and the hotkeys that are
/// set in the config. Works in temporary folders and against a local server, so it needs no hardware, no
/// desktop and no network, and can run next to a recorder.
/// </summary>
internal static class ConfigSelfTest
{
    public static int Run()
    {
        var results = new SelfTestResults();
        WithOwnLogs(() => RunChecks(results));
        return results.Finish("CONFIG");
    }

    /// <summary>
    /// The code under test logs what it does. That is no news for the user's own log, and a release is
    /// packed from the folder this runs in: whatever is written there would be shipped.
    /// </summary>
    internal static void WithOwnLogs(Action action) => InFolder(folder =>
    {
        var logs = LogPaths.LogsDirectory;
        LogPaths.LogsDirectory = folder;
        try { action(); }
        finally { LogPaths.LogsDirectory = logs; }
    });

    internal static void RunChecks(SelfTestResults results)
    {
        results.Check("Self-tests: skip, failure and strict exit accounting", SelfTestReportingTests.Run);
        results.Check("Config: a change leaves the rest of the file alone", ChangeKeepsTheFile);
        results.Check("Config: replay defaults, migration and explicit Hybrid survive reload", ReplaySettings);
        results.Check("Config: video defaults, bounds and frame rates preserve existing profiles", VideoSettings);
        results.Check("Config: presets preserve manual settings and unrelated options across restarts", VideoPresets);
        results.Check("Config: monitor selection survives upgrade and unrelated settings changes", MonitorSettings);
        results.Check("Config: tray theme defaults, normalization and fallback", TrayThemeSettings);
        results.Check("Config: audio mode and menu icons preserve older settings", AudioModeAndMenuIcons);
        results.Check("Config: a broken file is kept and reported", BrokenFile);
        results.Check("Config: a value that had to be corrected is reported", CorrectionsAreReported);
        results.Check("Config: the storage limit never moves to another folder", LimitStaysWithItsFolder);
        results.Check("Quota: trims our own clips, never anyone else's video", QuotaOwnClipsOnly);
        TraySelfTest.RunChecks(results);
        results.Check("Clip naming: ISO stamp sorts chronologically and never collides", ClipNaming);
        results.Check("Logs: no file grows past the size ceiling", LogSizeCap);
        results.Check("Logs: a session log that cannot be written is given up quietly", LogThatCannotBeWritten);
        results.Check("Logs: threads that log at once lose no line", LogTogether);
        results.Check("Logs: a crash is recorded although the disk or the console failed before", CrashLogKeepsTrying);
        results.Check("Logs: rotation removes our own old logs and nothing else", LogRotation);
        results.Check("Update: a check that failed does not claim to be up to date", UpdateCheckFailure);
        results.Check("Update: only a newer release with the file for this copy is offered", ReleaseAnswers);
        results.Check("Update: a file that differs from its checksum is refused", DownloadChecksum);
        results.Check("Update: a stalled download fails, a slow one does not", DownloadStall);
#if WINDOWS
        results.Check("Hotkey: holding the key saves one clip, and a lost key-up is survived", HotkeySelfTest.HeldKeys);
        results.Check("Hotkey: a keypad digit is the same key without Num Lock", HotkeySelfTest.NumPadKeys);
        results.Check("Update: the portable script replaces the program and only the program", PortableApply);
        results.Check("Update: the portable script puts the old version back when a file is in use", PortableRollback);
#endif
#if LINUX
        results.Check("Update: a new version that does not run here is noticed", NewVersionMustStart);
        results.Check("Instance lock: neither kept by a child process nor inherited from the old updater", InstanceLock);
#endif
    }

    internal static void Expect<T>(T actual, T expected, string label)
    {
        if (!EqualityComparer<T>.Default.Equals(actual, expected))
            throw new InvalidOperationException($"{label}: got '{actual}', expected '{expected}'");
    }

    /// <summary>One setting picked by the user, the way both trays end up storing it.</summary>
    private static void PickBitrate(ClippyConfig config, int mbps) => config.Update(c => c.VideoBitrateMbps = mbps);

    /// <summary>
    /// The config is read once and the tray lives for days, so by the time something is clicked the
    /// file may hold edits the process has never seen. Everything but the clicked value has to come
    /// out byte for byte: edits, comments, keys this version does not know.
    /// </summary>
    private static void ChangeKeepsTheFile()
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
            PickBitrate(config, 12);
            edited = edited.Replace("\"VideoBitrateMbps\": 6", "\"VideoBitrateMbps\": 12");
            Expect(File.ReadAllText(path), edited, "file after a click");
            Expect(config.VideoBitrateMbps, 12, "bitrate in memory");

            // The menu still says 12 while the file was edited to 20: picking 12 is a change.
            File.WriteAllText(path, edited.Replace("\"VideoBitrateMbps\": 12", "\"VideoBitrateMbps\": 20"));
            PickBitrate(config, 12);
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
            PickBitrate(ClippyConfig.LoadFrom(path), 8);
            Expect(ClippyConfig.LoadFrom(path).VideoBitrateMbps, 8, "bitrate added to an empty object");
        });

        // The example is what users are told to copy, so it is the file this has to work on.
        var example = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "config.example.json"));
        WithConfigFile(example, path =>
        {
            var config = ClippyConfig.LoadFrom(path);
            Expect(config.Problem, null, "problem with config.example.json");
            PickBitrate(config, 25);
            Expect(File.ReadAllText(path), example.Replace("\"VideoBitrateMbps\": 6", "\"VideoBitrateMbps\": 25"),
                "config.example.json after a click");
        });

        WithConfigFile(null, path =>
        {
            ClippyConfig.LoadFrom(path);
            var text = File.ReadAllText(path);
            if (!text.Contains("\"VideoBitrateMbps\": 6") || !text.Contains("\"TrayTheme\": \"system\"") || text.Contains("Problem"))
                throw new InvalidOperationException($"unexpected default file: {text}");
            // A key that looks like a setting has to be one.
            foreach (var key in System.Text.Json.JsonDocument.Parse(text).RootElement.EnumerateObject())
                if (ClippyConfigContext.Default.ClippyConfig.Properties.First(p => p.Name == key.Name).Set is null)
                    throw new InvalidOperationException($"the default file offers {key.Name}, which no load reads");
        });

        // Both were written by versions up to v1.9.0. They mean nothing and stay as they are.
        const string old = "{ \"VideoCodec\": \"hevc\", \"UseHevc\": true, \"StartMinimizedToTray\": true }";
        WithConfigFile(old, path =>
        {
            var config = ClippyConfig.LoadFrom(path);
            Expect(config.Problem, null, "problem with keys of an older version");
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
    private static void BrokenFile()
    {
        const string broken = "{\n  \"OutputFolder\": \"D:\\\\Clips\"\n  \"VideoBitrateMbps\": 20\n}";
        WithConfigFile(broken, path =>
        {
            var config = ClippyConfig.LoadFrom(path);
            if (config.Problem is not { } problem || !problem.Contains("line 3"))
                throw new InvalidOperationException($"the user is not told where the mistake is: '{config.Problem}'");
            Expect(File.ReadAllText(path), broken, "broken file after a load");

            File.WriteAllText(path + ".bad", "an earlier one");
            PickBitrate(config, 12);
            Expect(File.ReadAllText(path + ".bad"), "an earlier one", "earlier copy");
            Expect(File.ReadAllText(path + ".bad2"), broken, "copy of the broken file");
            Expect(ClippyConfig.LoadFrom(path).VideoBitrateMbps, 12, "bitrate in the new file");

            // The same mistake again needs no second copy.
            File.WriteAllText(path, broken);
            PickBitrate(config, 8);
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
            PickBitrate(config, 12);
            Expect(File.ReadAllText(path), wrongType.Replace("20", "12"), "file after a click");
        });
        WithConfigFile("{ \"VideoEncoder\": null, \"ShortClipSeconds\": 45 }", path =>
        {
            var config = ClippyConfig.LoadFrom(path);
            Expect(config.VideoEncoder, "nvenc_direct", "encoder instead of null");
            Expect(config.ShortClipSeconds, 45, "length beside a null");
        });

        // Written by an editor that saves in the local code page: the edit cannot keep those bytes.
        WithConfigFile(null, path =>
        {
            byte[] ansi = [.. "{ \"VideoBitrateMbps\": 6 } // "u8, 0xCA, 0xEB, 0xE8, 0xEF];
            File.WriteAllBytes(path, ansi);
            PickBitrate(ClippyConfig.LoadFrom(path), 12);
            if (!File.ReadAllBytes(path + ".bad").AsSpan().SequenceEqual(ansi))
                throw new InvalidOperationException("the original bytes were not kept");
        });

        Console.WriteLine("       kept as .bad without touching an earlier copy; a wrong value costs only itself");
    }

    private static void ReplaySettings()
    {
        const string old = """{ "LongClipHotkey": "F12", "FutureSetting": true } // mine""";
        foreach (var original in new[] { null, old })
        {
            WithConfigFile(original, path =>
            {
                var config = ClippyConfig.LoadFrom(path);
                Expect((config.BufferStorageMode, config.MaxBufferMemoryMB, config.Problem),
                    ("ram_only", 1024, (string?)null), "new or upgraded profile");
                if (original is not null)
                    Expect(File.ReadAllText(path), old, "untouched older file");
                config.Update(c => (c.BufferStorageMode, c.MaxBufferMemoryMB) = ("hybrid", 512));
                PickBitrate(ClippyConfig.LoadFrom(path), 12);
                var saved = ClippyConfig.LoadFrom(path);
                Expect((saved.BufferStorageMode, saved.MaxBufferMemoryMB), ("hybrid", 512), "explicit settings");
                if (original is not null)
                {
                    Expect(saved.LongClipHotkey, "F12", "old hotkey");
                    Expect(File.ReadAllText(path).Contains("\"FutureSetting\": true"), true, "unknown setting");
                }
            });
        }

        foreach (var fields in new[]
        {
            """ "BufferStorageMode": "disk", "MaxBufferMemoryMB": 0 """,
            """ "BufferStorageMode": null, "MaxBufferMemoryMB": 4097 """,
            """ "BufferStorageMode": 1, "MaxBufferMemoryMB": "bad" """,
        })
            WithConfigFile("{ " + fields + ", \"ShortClipSeconds\": 0, \"LongClipSeconds\": 1801, \"VideoBitrateMbps\": 20 }", path =>
            {
                var c = ClippyConfig.LoadFrom(path);
                Expect((c.BufferStorageMode, c.MaxBufferMemoryMB, c.ShortClipSeconds, c.LongClipSeconds, c.VideoBitrateMbps),
                    ("ram_only", 1024, 30.0, 180.0, 20), "invalid fields");
            });
    }

    private static void VideoSettings()
    {
        WithConfigFile(null, path =>
        {
            var fresh = ClippyConfig.LoadFrom(path);
            Expect((fresh.VideoResolution, fresh.VideoFrameRate, fresh.VideoBitrateMbps), ("native", 60, 6), "fresh video");
        });

        foreach (var storage in new[] { "ram_only", "hybrid" })
        {
            var old = $$"""{ "BufferStorageMode": "{{storage}}", "VideoBitrateMbps": 17, "ShortClipHotkey": "F6" }""";
            WithConfigFile(old, path =>
            {
                var config = ClippyConfig.LoadFrom(path);
                Expect((config.VideoResolution, config.VideoFrameRate, config.VideoBitrateMbps), ("native", 60, 17), "upgrade video");
                Expect(File.ReadAllText(path), old, "untouched profile");
                foreach (var resolution in ClippyConfig.SupportedVideoResolutions)
                foreach (var rate in ClippyConfig.SupportedVideoFrameRates)
                {
                    config.Update(c => (c.VideoResolution, c.VideoFrameRate) = (resolution, rate));
                    var saved = ClippyConfig.LoadFrom(path);
                    Expect((saved.VideoResolution, saved.VideoFrameRate, saved.VideoBitrateMbps, saved.BufferStorageMode,
                        saved.ShortClipHotkey, saved.Problem), (resolution, rate, 17, storage, "F6", (string?)null), "video reload");
                }
            });
        }

        foreach (var (rate, bound, expectedRate, expectedBound) in new[]
        {
            ("120", "\" 720P \"", 60, "720p"), ("30", "\"4k\"", 30, "native"),
            ("\"30\"", "720", 60, "native"), ("null", "null", 60, "native"),
        })
        {
            var json = $$"""{ "VideoFrameRate": {{rate}}, "VideoResolution": {{bound}}, "VideoBitrateMbps": 3 }""";
            WithConfigFile(json, path =>
            {
                var config = ClippyConfig.LoadFrom(path);
                Expect((config.VideoFrameRate, config.VideoResolution, config.VideoBitrateMbps),
                    (expectedRate, expectedBound, 3), "independent corrections");
                Expect(config.Problem?.Contains("VideoFrameRate") == true, rate != "30", "frame rate diagnostic");
                Expect(config.Problem?.Contains("VideoResolution") == true, expectedBound == "native", "resolution diagnostic");
                config.Save();
                Expect(File.ReadAllText(path), json, "corrections leave file alone");
            });
        }
    }

    private static void VideoPresets()
    {
        var defaults = new ClippyConfig();
        Expect(VideoQuality.From(defaults).Preset, 1, "fresh install uses Balanced");
        Expect(VideoQuality.Choose(defaults, VideoQuality.Custom), null, "no saved custom values");
        Expect(TraySettings.Bitrates(17).Count(x => x == 17), 1, "manual bitrate visible");
        Expect(TraySettings.Bitrates(3).Count(x => x == 3), 1, "preset bitrate visible");

        const string old = """
            { "VideoBitrateMbps": 17, "VideoCodec": "h264", "VideoEncoder": "libx264",
              "WindowsMonitor": "saved", "BufferStorageMode": "hybrid", "MaxBufferMemoryMB": 256,
              "ShortClipHotkey": "F6", "RecordMicrophone": true, "LongClipSeconds": 120,
              "OutputFolder": "archive", "IgnoreDiscord": true }
            """;
        WithConfigFile(old, path =>
        {
            var config = ClippyConfig.LoadFrom(path);
            var custom = VideoQuality.From(config);
            Expect(custom.Preset, VideoQuality.Custom, "existing custom bitrate");
            VideoQuality[] expected = [new("720p", 30, 3), new("native", 60, 6), new("native", 60, 12), custom];
            for (var i = 0; i < expected.Length; i++)
            {
                Expect(config.Update(VideoQuality.Choose(config, i)!), null, "one preset save");
                Expect(VideoQuality.From(config), expected[i], "preset applied in memory");
                config = ClippyConfig.LoadFrom(path);
                Expect(VideoQuality.From(config), expected[i], "preset persisted");
                Expect(VideoQuality.From(config).Preset, i, "effective preset");
                Expect((config.VideoCodec, config.VideoEncoder, config.BufferStorageMode, config.MaxBufferMemoryMB,
                        config.ShortClipHotkey, config.RecordMicrophone, config.LongClipSeconds, config.OutputFolder),
                    ("h264", "libx264", "hybrid", 256, "F6", true, 120d, "archive"), "other settings");
                var text = File.ReadAllText(path);
                Expect(text.Contains("\"WindowsMonitor\": \"saved\"") && text.Contains("\"IgnoreDiscord\": true"),
                    true, "platform settings untouched");
            }

            config.Update(VideoQuality.Manual(config, c => c.VideoFrameRate = 30));
            config.Update(VideoQuality.Manual(config, c => c.VideoBitrateMbps = 3));
            Expect(VideoQuality.From(config).Preset, VideoQuality.Custom, "manual change");
            config.Update(VideoQuality.Manual(config, c => c.VideoResolution = "720p"));
            Expect(VideoQuality.From(config).Preset, 0, "matching settings resolve to Performance");
            config = ClippyConfig.LoadFrom(path);
            config.Update(VideoQuality.Choose(config, VideoQuality.Custom)!);
            Expect(VideoQuality.From(config), new("native", 30, 3), "last custom restored");
        });

        WithConfigFile("""{"LastCustomVideo":{"Resolution":"8k","FrameRate":240,"BitrateMbps":1}}""", path =>
        {
            var config = ClippyConfig.LoadFrom(path);
            Expect(config.LastCustomVideo, null, "bad restore point ignored");
            Expect(VideoQuality.From(config).Preset, 1, "invalid restore point does not override active recording");
        });
    }

    private static void MonitorSettings()
    {
#if WINDOWS
        foreach (var storage in new[] { "ram_only", "hybrid" })
        {
            var old = $$"""{ "BufferStorageMode": "{{storage}}", "ShortClipHotkey": "NumPad2", "LongClipHotkey": "F12" }""";
            WithConfigFile(old, path =>
            {
                var config = ClippyConfig.LoadFrom(path);
                Expect(config.WindowsMonitor, "", "upgrade follows primary");
                const string id = @"\\?\DISPLAY#OLD#1&2#{missing}";
                config.Update(c => c.WindowsMonitor = id);
                var saved = ClippyConfig.LoadFrom(path);
                Expect((saved.WindowsMonitor, saved.BufferStorageMode, saved.ShortClipHotkey, saved.LongClipHotkey),
                    (id, storage, "NumPad2", "F12"), "unavailable display and existing settings");
                saved.Update(c => c.WindowsMonitor = "");
                Expect(ClippyConfig.LoadFrom(path).WindowsMonitor, "", "automatic restored");
            });
        }

        foreach (var value in new[] { "null", "3", "false", "{}", "\" \"" })
        {
            var json = $$"""{ "WindowsMonitor": {{value}}, "LongClipHotkey": "F12" }""";
            WithConfigFile(json, path =>
            {
                var config = ClippyConfig.LoadFrom(path);
                Expect(config.WindowsMonitor.Length > 0, true, "invalid selection fell back to primary");
                Expect(config.LongClipHotkey, "F12", "independent setting");
                config.Save();
                Expect(File.ReadAllText(path), json, "invalid selection preserved");
                config.Update(c => c.WindowsMonitor = "");
                Expect(ClippyConfig.LoadFrom(path).WindowsMonitor, "", "repair from tray");
            });
        }
        WithConfigFile("{", path => Expect(ClippyConfig.LoadFrom(path).WindowsMonitor.Length > 0, true,
            "malformed file fell back to primary"));
#else
        const string shared = """{ "WindowsMonitor": "missing", "VideoBitrateMbps": 6 }""";
        WithConfigFile(shared, path =>
        {
            var config = ClippyConfig.LoadFrom(path);
            Expect(config.Problem, null, "Windows display ignored on Linux");
            PickBitrate(config, 12);
            Expect(File.ReadAllText(path), shared.Replace("6", "12"), "preserved Windows selection");
        });
#endif
    }

    private static void AudioModeAndMenuIcons()
    {
        const string legacy = """
            { "RecordMicrophone": true, "IgnoreDiscord": true, "VideoBitrateMbps": 20,
              "TrayTheme": "dark", "BufferStorageMode": "hybrid", "ShortClipHotkey": "F6" }
            """;
        WithConfigFile(legacy, path =>
        {
            var config = ClippyConfig.LoadFrom(path);
            Expect((config.AudioMode, config.SeparateAudioTracks, config.TrayMenuIcons), ("mixed", false, true), "upgrade defaults");
            config.Save();
            Expect(File.ReadAllText(path), legacy, "no implicit migration");
            File.WriteAllText(path, legacy.Replace("}", ", \"TrayMenuIcons\": false }"));
            config.Update(c => c.AudioMode = "separate");
            var saved = ClippyConfig.LoadFrom(path);
            Expect((saved.SeparateAudioTracks, saved.TrayMenuIcons, saved.Problem), (true, false, (string?)null), "mode and icon opt-out");
            Expect((saved.RecordMicrophone, saved.IgnoreDiscord, saved.VideoBitrateMbps, saved.TrayTheme, saved.BufferStorageMode, saved.ShortClipHotkey),
                (true, true, 20, "dark", "hybrid", "F6"), "unrelated settings");
        });

        WithConfigFile("""{ "AudioMode": " SePaRaTe " }""", path =>
        {
            var config = ClippyConfig.LoadFrom(path);
            Expect((config.AudioMode, config.RecordMicrophone), ("separate", false), "mode never enables the microphone");
        });

        foreach (var value in new[] { "\"unknown\"", "null", "true" })
        {
            WithConfigFile($"{{ \"AudioMode\": {value}, \"TrayMenuIcons\": 0, \"IgnoreDiscord\": false }}", path =>
            {
                var config = ClippyConfig.LoadFrom(path);
                Expect((config.AudioMode, config.TrayMenuIcons, config.IgnoreDiscord), ("mixed", true, false), "invalid fields");
                Expect(config.Problem?.Contains("AudioMode") == true && config.Problem.Contains("TrayMenuIcons"), true, "both errors reported");
            });
        }
    }

    private static void TrayThemeSettings()
    {
        WithConfigFile("{}", path =>
        {
            var config = ClippyConfig.LoadFrom(path);
            Expect((config.TrayTheme, config.BufferStorageMode, config.Problem), ("system", "ram_only", (string?)null), "older file");

            // A hand edit should survive a tray click before Restart.
            File.WriteAllText(path, """{ "TrayTheme": " DaRk ", "BufferStorageMode": "hybrid" }""");
            PickBitrate(config, 12);
            var restarted = ClippyConfig.LoadFrom(path);
            Expect((restarted.TrayTheme, restarted.BufferStorageMode, restarted.Problem), ("dark", "hybrid", (string?)null), "after Restart");
        });

        foreach (var (value, theme, invalid) in new[]
        {
            ("\"system\"", "system", false), ("\"LIGHT\"", "light", false),
            ("\"blue\"", "system", true), ("\" \"", "system", true), ("null", "system", true), ("1", "system", true),
        })
        {
            var json = $"{{ \"TrayTheme\": {value}, \"VideoBitrateMbps\": 20 }}";
            WithConfigFile(json, path =>
            {
                var config = ClippyConfig.LoadFrom(path);
                Expect((config.TrayTheme, config.VideoBitrateMbps), (theme, 20), $"theme for {value}");
                Expect(config.Problem?.Contains("TrayTheme") == true, invalid, $"diagnostic for {value}");
                config.Save();
                Expect(File.ReadAllText(path), json, "theme left as written");
            });
        }
    }

    private static void CorrectionsAreReported()
    {
        static ClippyConfig Load(string json)
        {
            ClippyConfig? config = null;
            WithConfigFile(json, path =>
            {
                config = ClippyConfig.LoadFrom(path);
                Expect(File.ReadAllText(path), json, "file after a load");
            });
            return config!;
        }

        static void Named(ClippyConfig config, string what)
        {
            if (config.Problem?.Contains(what) != true)
                throw new InvalidOperationException($"'{what}' is not in the report: '{config.Problem}'");
        }

        var wrong = Load("""
            { "ShortClipHotkey": "5", "VideoCodec": "av1", "NotificationType": "balloon", "MaxClipsFolderSizeGB": 15,
              "LongClipSeconds": -1, "VideoBitrateMbps": 100, "VideoEncoder": "h264_nvnec" }
            """);
        foreach (var name in new[] { "ShortClipHotkey", "VideoCodec", "NotificationType", "MaxClipsFolderSizeGB", "LongClipSeconds", "VideoBitrateMbps", "VideoEncoder" })
            Named(wrong, name);
        Expect((wrong.ShortClipHotkey, wrong.VideoCodec, wrong.NotificationType, wrong.MaxClipsFolderSizeGB, wrong.LongClipSeconds, wrong.VideoEncoder),
            ("F8", "hevc", "overlay", 0, 180.0, "nvenc_direct"), "values in use");
        Named(Load("{ \"VideoEncoder\": null }"), "VideoEncoder");

        Expect(wrong.VideoBitrateMbps, ClippyConfig.MaxVideoBitrateMbps, "bitrate above the range");
        Expect(Load("{ \"VideoBitrateMbps\": 1 }").VideoBitrateMbps, ClippyConfig.MinVideoBitrateMbps, "bitrate below the range");
        Named(Load("{ \"ShortClipHotkey\": \"f9\" }"), "key of both clips");
        Expect(Load("{ \"ShortClipHotkey\": \"NumPad1\", \"VideoCodec\": \"H264\", \"MicrophoneDevice\": \"\" }").Problem, null, "problem with good values");
        foreach (var limit in ClippyConfig.SupportedClipLimitsGB)
            Expect(Load($"{{ \"MaxClipsFolderSizeGB\": {limit} }}").MaxClipsFolderSizeGB, limit, "a limit the tray offers");

        // The last two worked in earlier versions or stood for the same thing: used, and not worth a word.
        foreach (var (written, used) in ClippyConfig.SupportedVideoEncoders.Select(e => (e, e))
            .Concat([("H264_NVENC", "h264_nvenc"), ("libx265", "libx264"), ("media_foundation", "nvenc_direct")]))
        {
            var config = Load($"{{ \"VideoEncoder\": \"{written}\" }}");
            Expect((config.VideoEncoder, config.Problem), (used, null), $"encoder for {written}");
        }
    }

    /// <summary>
    /// The clips folder and its limit belong together. With the folder unusable the default one takes its
    /// place, and what lies there was never meant to be trimmed.
    /// </summary>
    private static void LimitStaysWithItsFolder()
    {
        foreach (var folder in new[] { "42", "\" \"", "null" })
        {
            var json = $"{{ \"OutputFolder\": {folder}, \"MaxClipsFolderSizeGB\": 10 }}";
            WithConfigFile(json, path =>
            {
                var config = ClippyConfig.LoadFrom(path);
                Expect(config.MaxClipsFolderSizeGB, 0, $"limit with OutputFolder {folder}");
                config.Save();
                Expect(File.ReadAllText(path), json, "file after a save that changed nothing");

                config.UpdateOutputFolder(Path.GetTempPath());
                var restarted = ClippyConfig.LoadFrom(path);
                Expect((restarted.OutputFolder, restarted.MaxClipsFolderSizeGB, restarted.Problem), (Path.GetTempPath(), 0, null),
                    $"folder and limit after a restart, chosen in place of {folder}");
            });
        }

        // Any other mistake leaves the limit in force, or a typo would let the folder grow for good.
        WithConfigFile("{ \"VideoCodec\": \"av1\", \"MaxClipsFolderSizeGB\": 10 }", path =>
            Expect(ClippyConfig.LoadFrom(path).MaxClipsFolderSizeGB, 10, "limit beside an unknown codec"));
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
            Expect(ClipsQuota.ExcessOver(folder, ours.Length * 1000), (0, 0L), "clips announced while under the limit");
            Expect(ClipsQuota.TrimTo(folder, ours.Length * 1000), 0, "clips removed while under the limit");
            Expect(ClipsQuota.ExcessOver(folder, 2500), (4, 4000L), "clips announced for 2.5 clips' worth");
            Expect(ClipsQuota.TrimTo(folder, 2500), 4, "clips removed down to 2.5 clips' worth");
            Expect(ClipsQuota.ExcessOver(folder, 2500), (0, 0L), "clips announced once they are gone");
            Expect(ClipsQuota.ExcessOver(folder, 0), (2, 2000L), "clips announced when none may stay");
            Expect(ClipsQuota.Excess(folder, 0), (0, 0L), "clips announced without a limit");
            Expect(ClipsQuota.Excess(Path.Combine(folder, "missing"), 10), (0, 0L), "clips announced for no folder");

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
            if (!ClipsQuota.IsOwnClip(a, DateTime.Now) || !ClipsQuota.IsOwnClip(again, DateTime.Now))
                throw new InvalidOperationException($"the quota does not know '{a}' or '{again}' as one of our clips");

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
    /// Both log shapes, written well past the ceiling: the appended logs (update.log and friends) and
    /// the per-session writers (what ffmpeg says). Either one growing unbounded is how the logs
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
    /// ffmpeg's lines arrive where an exception ends the process, so neither a folder that cannot be
    /// created nor a disk that stops taking data in the middle may cause one.
    /// </summary>
    private static void LogThatCannotBeWritten() => InFolder(folder =>
    {
        // No folder can be created where a file is.
        var file = Path.Combine(folder, "file");
        File.WriteAllText(file, "");
        using (var writer = LogPaths.CreateCapped(LogPaths.Resolve(Path.Combine(file, "logs"), "clip.mp4", ".log")))
            writer.WriteLine("lost");

        var path = OperatingSystem.IsWindows() ? Path.Combine(folder, "session.log") : "/dev/full";
        using (var writer = LogPaths.CreateCapped(path))
        {
            // A lock held through another handle fails the write there, as a full disk would.
            FileStream? reader = null;
            if (OperatingSystem.IsWindows())
            {
                writer.WriteLine("kept");
                reader = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                reader.Lock(0, long.MaxValue);
            }

            writer.WriteLine("lost");
            reader?.Dispose();
            writer.WriteLine("lost as well, so that the log has no hole in it");
        }

        if (OperatingSystem.IsWindows())
            Expect(string.Join('|', File.ReadAllLines(path)), "kept", "lines in the log");
    });

    private static void LogTogether() => InFolder(folder =>
    {
        var path = Path.Combine(folder, "together.log");
        var threads = Enumerable.Range(0, 8).Select(t => new Thread(() =>
        {
            for (var i = 0; i < 100; i++)
            {
                try { LogPaths.AppendCapped(path, $"{t}:{i}{Environment.NewLine}"); }
                catch (IOException) { /* what a lost line looks like; the count below notices */ }
            }
        })).ToList();
        threads.ForEach(t => t.Start());
        threads.ForEach(t => t.Join());
        Expect(File.ReadAllLines(path).Distinct().Count(), 800, "lines written");
    });

    /// <summary>The disk fails, then the console. Neither may cost the other its entry, nor the next one.</summary>
    private static void CrashLogKeepsTrying() => InFolder(folder =>
    {
        var (logs, console) = (LogPaths.LogsDirectory, Console.Error);
        try
        {
            // No folder can be created where a file is.
            LogPaths.LogsDirectory = Path.Combine(folder, "file");
            File.WriteAllText(LogPaths.LogsDirectory, "");
            var shown = new StringWriter();
            Console.SetError(shown);
            CrashLog.Write("first");
            Expect(shown.ToString().Contains("first"), true, "the console shows what the disk refused");

            LogPaths.LogsDirectory = folder;
            shown.Dispose(); // from here on every write to it throws
            CrashLog.Write("second");
            Expect(File.ReadAllText(CrashLog.Path).Contains($"{UpdateService.CurrentVersion} second"), true, "the next crash is in the file");
        }
        finally
        {
            Console.SetError(console);
            LogPaths.LogsDirectory = logs;
        }
    });

    /// <summary>
    /// LogsFolder can be set to a folder that is full of other things. Every foreign file here is older
    /// than every log, so a rotation that goes by age alone takes those first.
    /// </summary>
    private static void LogRotation() => InFolder(folder =>
    {
        var clock = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        string Add(string name)
        {
            File.WriteAllText(Path.Combine(folder, name), "x");
            File.SetLastWriteTimeUtc(Path.Combine(folder, name), clock = clock.AddMinutes(1));
            return name;
        }

        string[] foreign =
        [
            "clippy-error.log", "update.log", "audio.log", "clip_2026-10-10_21-14-33.mp4", "holiday.mp4",
            "notes.txt", "events-2025.csv", "frame-0001.png", "frame-000001.png", "timing.csv", "debug.log",
        ];
        foreach (var name in foreign)
            Add(name);

        const string clip = "clip_2026-10-10_21-14-33";
        string[] ours =
        [
            Add("events-20260101-101112131.csv"), Add("frame-000060-20260101-101112131.png"),
            Add(clip + ".video-timing.csv"), Add(clip + ".audio-timing.csv"),
            Add(clip + ".video-ffmpeg-debug.log"), Add(clip + ".audio-ffmpeg-debug.log"),
            Add(clip + "-2.video-timing.csv"), Add(clip + "-2.audio-timing.csv"),
        ];

        Expect(LogPaths.Rotate(folder, keep: 2), 6, "logs removed");
        Expect(string.Join(' ', Directory.GetFiles(folder).Select(Path.GetFileName).Order(StringComparer.Ordinal)),
            string.Join(' ', foreign.Concat(ours[^2..]).Order(StringComparer.Ordinal)), "files left");
    });

    /// <summary>A refused connection and an error answer; neither is news about the version.</summary>
    private static void UpdateCheckFailure()
    {
        if (CheckForUpdate("403 Forbidden", "", out var url) is not { Available: false, Problem: "GitHub answered 403" })
            throw new InvalidOperationException("an error answer was not reported as a problem");

        // Nobody listens there any more.
        if (UpdateService.CheckForUpdateAsync(url, CancellationToken.None).GetAwaiter().GetResult() is not { Available: false, Problem: not null })
            throw new InvalidOperationException("a refused connection was not reported as a problem");
    }

    /// <summary>Asks a local server that gives one answer.</summary>
    private static UpdateInfo CheckForUpdate(string status, string body, out string url)
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        url = $"http://127.0.0.1:{((System.Net.IPEndPoint)listener.LocalEndpoint).Port}/";

        var check = UpdateService.CheckForUpdateAsync(url, CancellationToken.None);
        using (var client = listener.AcceptTcpClient())
        {
            var stream = client.GetStream();
            _ = stream.Read(new byte[4096]);
            stream.Write(System.Text.Encoding.UTF8.GetBytes(
                $"HTTP/1.1 {status}\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}"));
        }
        return check.GetAwaiter().GetResult();
    }

    private static void ReleaseAnswers()
    {
        static UpdateInfo Release(string tag, params string[] files) => CheckForUpdate("200 OK",
            $$"""
            { "tag_name": "{{tag}}", "assets": [{{string.Join(',', files.Select(f =>
                $$"""{ "name": "{{f}}", "browser_download_url": "https://example.org/{{f}}", "digest": "sha256:AB12" }"""))}}] }
            """, out _);

        string[] all = ["Clippy-Setup.exe", "Clippy-win-x64.zip", "Clippy-linux-x64.tar.gz"];
        var wanted = UpdateService.WantedAsset;
        Expect(all.Contains(wanted), true, $"release ships {wanted}");

        var newer = Release("v999.0.0", all);
        Expect((newer.Available, newer.Tag, newer.DownloadUrl, newer.Problem),
            (true, "v999.0.0", $"https://example.org/{wanted}#sha256=AB12", (string?)null), "newer release");

        // The file of another kind of copy cannot be installed over this one, and "up to date" is not true.
        var incomplete = Release("v999.0.0", all.Where(f => f != wanted).ToArray());
        Expect((incomplete.Available, incomplete.Problem), (false, $"Release v999.0.0 has no {wanted} yet"), "release without our file");

        foreach (var tag in new[] { UpdateService.CurrentVersion, "v1.0.4", "nightly" })
            Expect(Release(tag), UpdateInfo.UpToDate, $"release {tag}");
    }

    private static void DownloadChecksum() => InFolder(folder =>
    {
        var source = Path.Combine(folder, "release.bin");
        File.WriteAllText(source, "abc");
        void Download(string fragment) => UpdateService
            .DownloadReleaseAsync("test", new Uri(source).AbsoluteUri + fragment, Path.Combine(folder, "copy.bin"), "test file")
            .GetAwaiter().GetResult();

        // The published example of the algorithm: the hash of "abc".
        const string hash = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";
        Download("");
        Download("#sha256=" + hash);
        try
        {
            Download("#sha256=" + hash.Replace('b', 'c'));
        }
        catch (IOException refused)
        {
            Console.WriteLine($"       {refused.Message}");
            return;
        }
        throw new InvalidOperationException("a file with another checksum was accepted");
    });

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
            Expect(new FileInfo(target).Length, 10000, "size of the slow download");
            if (took < limit * 2)
                throw new InvalidOperationException($"the slow download took {took.TotalSeconds:F1} s, too little to prove anything");
            Console.WriteLine($"       slow download finished in {took.TotalSeconds:F1} s with a {limit.TotalSeconds:F1} s limit");
        }
        finally
        {
            File.Delete(target);
        }
    }

#if WINDOWS
    private static void PortableApply() => WithPortableCopy((app, run) =>
    {
        run();
        Expect(File.ReadAllText(Path.Combine(app, "Clippy.exe")), "new program", "Clippy.exe");
        Expect(File.ReadAllText(Path.Combine(app, "clippy_nvenc.dll")), "new library", "clippy_nvenc.dll");
        Expect(File.ReadAllText(Path.Combine(app, "Assets", "sound.wav")), "new sound", "a file in a subfolder");
        Expect(File.ReadAllText(Path.Combine(app, "started.txt")).Trim(), "--updated", "restarted with");
        Expect(File.Exists(Path.Combine(app, "marker.txt")), true, "the summary for the restarted copy is there");
    });

    private static void PortableRollback() => WithPortableCopy((app, run) =>
    {
        var library = Path.Combine(app, "clippy_nvenc.dll");
        // What a recorder that does not exit does to its own files: they can be read, not replaced.
        using (File.Open(library, FileMode.Open, FileAccess.Read, FileShare.Read))
            run();
        Expect(File.ReadAllText(Path.Combine(app, "Clippy.exe")), "old", "Clippy.exe");
        Expect(File.ReadAllText(library), "old", "clippy_nvenc.dll");
        Expect(File.ReadAllText(Path.Combine(app, "started.txt")).Trim(), "--restart-handoff", "restarted with");
        Expect(File.Exists(Path.Combine(app, "marker.txt")), false, "the summary of a failed update is left");
        Expect(File.ReadAllText(Path.Combine(app, "update.log")).Contains("could not be replaced"), true, "the reason is logged");
    });

    /// <summary>
    /// An old copy and an unpacked release in folders whose names have broken the script before. The
    /// script that runs is the real one, except that it writes down what it would start, keeps its log
    /// and marker in the test folder and gives up after two attempts instead of twenty.
    /// </summary>
    private static void WithPortableCopy(Action<string, Action> check) => InFolder(folder =>
    {
        var app = Path.Combine(folder, "Клиппи 100% & co!", "app");
        var release = Path.Combine(folder, "Клиппи 100% & co!", "release");
        var package = Path.Combine(folder, "release.zip");
        void Add(string root, string name, string content)
        {
            var path = Path.Combine(root, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }

        string[] own = ["config.json", "clips\\clip.mp4", "logs\\update.log"];
        foreach (var name in own)
        {
            Add(app, name, "mine");
            Add(release, name, "from the archive");
        }
        Add(app, "Clippy.exe", "old");
        Add(app, "clippy_nvenc.dll", "old");
        Add(app, "marker.txt", "summary");
        Add(release, "Clippy.exe", "new program");
        Add(release, "clippy_nvenc.dll", "new library");
        Add(release, "Assets\\sound.wav", "new sound");
        Add(folder, "release.zip", "archive");

        var script = UpdateService.ApplyScript;
        foreach (var (real, test) in new[]
        {
            ("start \"\" \"%CLIPPY_EXE%\"", ">>\"%CLIPPY_APP%\\started.txt\" echo"),
            ("%CLIPPY_LOG%", "%CLIPPY_APP%\\update.log"),
            ("%CLIPPY_MARKER%", "%CLIPPY_APP%\\marker.txt"),
            ("lss 20 ", "lss 2 "),
        })
        {
            Expect(script.Contains(real), true, $"the script still says {real}");
            script = script.Replace(real, test);
        }

        check(app, () =>
        {
            using var process = UpdateService.StartPortableApply(release, app, package, script);
            Expect(process.WaitForExit(60_000), true, "the script ends");
        });

        foreach (var name in own)
            Expect(File.ReadAllText(Path.Combine(app, name)), "mine", name);
        Expect(File.Exists(package), false, "the downloaded archive is left");
        Expect(string.Join(' ', Directory.GetDirectories(Path.GetDirectoryName(app)!).Select(Path.GetFileName)), "app", "folders left");
    });
#endif

#if LINUX
    private static void NewVersionMustStart() => InFolder(folder =>
    {
        UpdateService.VerifyStarts(Environment.ProcessPath!);

        var broken = Path.Combine(folder, "Clippy");
        File.WriteAllText(broken, "#!/bin/sh\necho 'version GLIBC_9.9 not found' >&2\nexit 1\n");
        if (OperatingSystem.IsLinux())
            File.SetUnixFileMode(broken, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            UpdateService.VerifyStarts(broken);
        }
        catch (InvalidOperationException refused) when (refused.Message.Contains("GLIBC_9.9"))
        {
            Console.WriteLine($"       {refused.Message}");
            return;
        }
        throw new InvalidOperationException("a program that failed to start was accepted");
    });

    /// <summary>With a lock file of its own; the one of a running recorder is not touched.</summary>
    private static void InstanceLock() => InFolder(folder =>
    {
        var path = Path.Combine(folder, "instance.lock");
        Expect(LinuxSingleInstance.TryAcquire(path), true, "a free lock is taken");
        Expect(LinuxSingleInstance.TryAcquire(path), false, "a held lock is taken");

        // Stands in for the file manager that "Open Clips Folder" starts.
        using var child = System.Diagnostics.Process.Start("sleep", "30");
        try
        {
            LinuxSingleInstance.Release();
            Expect(LinuxSingleInstance.TryAcquire(path), true, "the lock is free while a child of its last holder lives");
        }
        finally
        {
            child.Kill();
        }

        // An open descriptor of the lock is what a process started by v1.7.0 finds in itself.
        Expect(LinuxSingleInstance.CloseInherited(path), true, "the inherited descriptor is found");
        Expect(LinuxSingleInstance.CloseInherited(path), false, "there is a second one");
        Expect(LinuxSingleInstance.TryAcquire(path), true, "the lock is free once it is closed");

        // The second path stands for the file of an earlier version that is still recording.
        var own = Path.Combine(folder, "own.lock");
        Expect(LinuxSingleInstance.TryAcquire(own, path), false, "a recorder of an earlier version is overlooked");
        Expect(LinuxSingleInstance.TryAcquire(own), true, "the first of two locks is kept although the second is taken");
        LinuxSingleInstance.Release();
    });
#endif

    internal static void WithConfigFile(string? content, Action<string> action) => InFolder(folder =>
    {
        var path = Path.Combine(folder, "config.json");
        if (content is not null)
            File.WriteAllText(path, content);
        action(path);
        if (File.Exists(path + ".tmp"))
            throw new InvalidOperationException("the temporary file was left behind");
    });

    internal static void InFolder(Action<string> action)
    {
        var folder = Directory.CreateTempSubdirectory("clippy-test-").FullName;
        try
        {
            action(folder);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
