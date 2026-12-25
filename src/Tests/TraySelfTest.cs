using static Clippy.ConfigSelfTest;

namespace Clippy;

/// <summary>
/// What the tray menus offer, say and store, without a desktop to show them on. Part of --test-config.
/// </summary>
internal static class TraySelfTest
{
    internal static int RunChecks()
    {
        var failures = 0;
        failures += Check("Tray: a storage limit names what it deletes", LimitTexts);
#if LINUX
        failures += Check("Tray: every setting that is clicked is in force and in the file", ClicksAreSaved);
        failures += Check("Tray: a request for the whole menu builds it once", MenuIsBuiltOnce);
        failures += Check("Tray: a click that changes nothing is answered", RefusalsAreShown);
        failures += Check("Tray: the folder dialog asks for a folder and can be cancelled", FolderDialog);
#endif
        return failures;
    }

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
    private sealed class Host(ClippyConfig config, string folder) : LinuxTrayIcon.IHost
    {
        public readonly List<string> Asked = [];
        public (string Name, string Description)[] Sinks = [("sink.a", "Speakers"), ("sink.b", "Headset")];

        public ClippyConfig Config => config;
        public string ClipsFolder => Path.Combine(folder, "clips");
        public string LogsFolder => Path.Combine(folder, "logs");
        public string ConfigPath => Path.Combine(folder, "config.json");
        public string SaveClip(bool shortClip) { Asked.Add(shortClip ? "short" : "long"); return ""; }
        public void SetVideoEncoding(int bitrateMbps, string codec, string encoder) => Asked.Add($"video {bitrateMbps} {codec} {encoder}");
        public int Listed;
        public IReadOnlyList<(string Name, string Description)> ListAudioSinks() { Listed++; return Sinks; }
        public void SetClipsFolder(string path) => Asked.Add($"folder {path}");
        public void SelectScreen() => Asked.Add("screen");
        public void RestartAudio() => Asked.Add($"audio {config.AudioDevice} {config.MicrophoneDevice} {config.RecordMicrophone}");
        public IReadOnlyList<(string Name, string Description)> ListMicrophones() => [("mic.a", "Webcam"), ("mic.b", "Desk")];
        public void RebindHotkeys(string shortKey, string longKey) => Asked.Add($"keys {shortKey} {longKey}");
        public void RestartProcess() => Asked.Add("restart");
        public void RequestExit() => Asked.Add("exit");
    }

    /// <summary>
    /// Clicks every setting in the menu. Afterwards the menu has to mark it, and a config read back from
    /// the file has to build the same marks: a choice that is only in memory is gone after a restart.
    /// </summary>
    private static void ClicksAreSaved() => WithConfigFile("{} // mine", path =>
    {
        var folder = Path.GetDirectoryName(path)!;
        var host = new Host(ClippyConfig.LoadFrom(path), folder);
        using var tray = new LinuxTrayIcon(host);

        List<LinuxTrayIcon.MenuEntry> Entries(LinuxTrayIcon from) => [.. LinuxTrayIcon.FlattenMenu(from.BuildMenu())];
        var entries = Entries(tray);
        Expect(entries.Select(e => e.Id).Distinct().Count(), entries.Count, "different menu ids");

        var clicked = 0;
        var refused = 0;
        foreach (var entry in entries)
        {
            // "Start with System" is a checkmark as well, but it would change this system's autostart.
            if (entry.ToggleType is null || entry.Label == "Start with System")
                continue;

            var cards = Cards.During(() => tray.OnMenuClicked(entry.Id));
            clicked++;
            // A key that already saves the other clip.
            if (cards.Any(c => c.Contains("already saves")))
            {
                refused++;
                continue;
            }

            using var restarted = new LinuxTrayIcon(new Host(ClippyConfig.LoadFrom(path), folder));
            foreach (var (when, menu) in new[] { ("now", Entries(tray)), ("after a restart", Entries(restarted)) })
                Expect(menu.Single(e => e.Id == entry.Id).ToggleState == 1, entry.ToggleType == "radio" || entry.ToggleState == 0,
                    $"'{entry.Label}' ({entry.Id}) is marked {when}");
        }
        Console.WriteLine($"       {clicked} of {entries.Count} rows clicked");
        Expect(refused, 2, "keys refused, one in each hotkey menu");
        Expect(File.ReadAllText(path).EndsWith("// mine"), true, "the comment in the file is still there");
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
        Directory.CreateDirectory(host.ClipsFolder);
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
        File.WriteAllText(config, "{}");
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
            Expect(ClippyConfig.LoadFrom(config).OutputFolder, chosen, "folder in the file");
            Expect(host.Asked.Last(), $"folder {chosen}", "what the recorder was told");
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", path);
        }
    });
#endif
}
