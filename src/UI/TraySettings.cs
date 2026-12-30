using System.Globalization;

namespace Clippy;

/// <summary>
/// What the two tray menus have in common: the choices they offer and the words they use. Drawing the
/// menus and acting on a click stays with each platform.
/// </summary>
internal static class TraySettings
{
    /// <summary>
    /// The keys both hotkey menus offer, in menu order: F1-F12, then the numeric keypad. The keypad
    /// is there because it is the one block of keys a game leaves free -- F-keys are usually taken,
    /// and on a laptop the numpad doubles as the arrow cluster, so a binding there is not always
    /// reachable either. That is the user's call, not ours, which is why both are offered.
    /// </summary>
    public static readonly (string Key, string Label)[] Hotkeys =
    [
        ("F1", "F1"), ("F2", "F2"), ("F3", "F3"), ("F4", "F4"),
        ("F5", "F5"), ("F6", "F6"), ("F7", "F7"), ("F8", "F8"),
        ("F9", "F9"), ("F10", "F10"), ("F11", "F11"), ("F12", "F12"),
        ("NumPad0", "NumPad 0"), ("NumPad1", "NumPad 1"), ("NumPad2", "NumPad 2"),
        ("NumPad3", "NumPad 3"), ("NumPad4", "NumPad 4"), ("NumPad5", "NumPad 5"),
        ("NumPad6", "NumPad 6"), ("NumPad7", "NumPad 7"), ("NumPad8", "NumPad 8"),
        ("NumPad9", "NumPad 9"),
    ];

    /// <summary>Where the separator in the hotkey menus goes.</summary>
    public const int FirstKeypadRow = 12;

    /// <summary>
    /// Why a key cannot save this clip, as an answer for the user; null when it can.
    /// </summary>
    /// <remarks>
    /// Not politeness: the hook looks a key up on every press and one key can only mean one clip, so the
    /// other clip would silently be left without a key. The file is asked as well. The other key may have
    /// been edited there since startup, and would clash at the next start, long after anyone remembers
    /// this click.
    /// </remarks>
    public static string? HotkeyClash(ClippyConfig config, string key, bool isShort)
    {
        var other = isShort ? "long" : "short";
        bool Taken(ClippyConfig by) =>
            ClippyConfig.TryParseHotkey(key, out var wanted)
            && ClippyConfig.TryParseHotkey(isShort ? by.LongClipHotkey : by.ShortClipHotkey, out var bound)
            && wanted == bound;

        if (Taken(config))
            return $"{key} already saves the {other} clip. Choose another key.";
        return config.OnDisk() is { } onDisk && Taken(onDisk)
            ? $"{key} is the {other} clip's key in config.json. Choose another key."
            : null;
    }

    public static readonly (int Seconds, string Label)[] ShortClips = [(15, "15 seconds"), (30, "30 seconds"), (60, "60 seconds")];

    public static readonly (int Seconds, string Label)[] LongClips = [(60, "1 minute"), (120, "2 minutes"), (180, "3 minutes"), (300, "5 minutes")];

    public const uint OnlyRam = 1801, Hybrid = 1802;
    public const uint MixedAudio = 1803, SeparateTracks = 1804;

    public static string AudioModeLabel(bool activeSeparate, bool savedSeparate, bool separate)
    {
        if (activeSeparate == savedSeparate)
            return separate ? "Separate Tracks" : "Mixed (Default)";
        return (separate ? "Separate Tracks" : "Mixed") +
            (activeSeparate == separate ? " (active)" : " (after Restart)");
    }

    public static void ChooseAudioMode(ClippyConfig config, bool activeSeparate, uint id)
    {
        var separate = id == SeparateTracks;
        if (config.SeparateAudioTracks == separate)
            return;

        var previous = config.AudioMode;
        var mode = separate ? "separate" : "mixed";
        var notice = config.Update(c => c.AudioMode = mode);
        // A restart-only preference cannot take effect if the file was read-only.
        if (notice is not null && config.OnDisk()?.AudioMode != mode)
        {
            config.AudioMode = previous;
            NotificationCenter.Reply(notice);
            return;
        }

        var message = separate == activeSeparate
            ? "Audio mode change cancelled. Replay history is unchanged."
            : $"Choose Restart to switch to {(separate ? "Separate Tracks" : "Mixed")}. Restart clears replay history.";
        NotificationCenter.Reply(notice is null ? message : $"{notice} {message}", holdMs: 8000);
    }

    private static string StorageName(string mode) => mode == "hybrid" ? "Hybrid (RAM + SSD)" : "Only RAM (Default)";

    // The check mark follows the saved choice. While a change is pending, name both states.
    public static string StorageLabel(string active, string saved, string mode)
    {
        var label = StorageName(mode);
        return active == saved ? label : label + (active == mode ? " (active)" : " (after Restart)");
    }

    public static void ChooseStorage(ClippyConfig config, string active, uint id)
    {
        var mode = id == Hybrid ? "hybrid" : "ram_only";
        var previous = config.BufferStorageMode;
        if (previous == mode)
            return;

        var notice = config.Update(c => c.BufferStorageMode = mode);
        // Update also reports successful repairs. Only roll back a choice that didn't stick.
        if (notice is not null && config.OnDisk()?.BufferStorageMode != mode)
        {
            config.BufferStorageMode = previous;
            NotificationCenter.Reply(notice);
            return;
        }

        var message = mode == active
            ? "Buffer storage change cancelled. Replay history is unchanged."
            : $"Choose Restart to switch to {StorageName(mode)}. Restart clears replay history.";
        NotificationCenter.Reply(notice is null ? message : $"{notice} {message}", holdMs: 8000);
    }

    /// <summary>The row that saves a clip, with the key that does the same.</summary>
    public static string SaveLabel(double seconds, string key)
    {
        var (count, unit) = seconds >= 120 && seconds % 60 == 0 ? (seconds / 60, "Minutes") : (seconds, "Seconds");
        return string.Create(CultureInfo.InvariantCulture, $"Save Last {count} {unit} ({key})");
    }

    /// <summary>The row that looks for an update, and that installs the one a check has found.</summary>
    public static string UpdateLabel(string? tag) => tag is null ? "Check for Updates" : $"Update to {tag}";

    public static readonly string[] QualityPresets = ["Performance", "Balanced", "Quality", "Custom"];

    public static string PresetLabel(int index, string encoder)
    {
        var name = QualityPresets[index];
        if (index == VideoQuality.Custom)
            return name;
        var preset = VideoQuality.NamedPreset(index);
        var bitrate = encoder == "libx264" ? "" : $", {preset.BitrateMbps} Mbps";
        return $"{name} ({ResolutionLabel(preset.Resolution)}, {preset.FrameRate} FPS{bitrate})";
    }

    public static string ResolutionLabel(string value) => value == "native" ? "Native" : value;

    public static readonly int[] BitratesMbps = [2, 3, 4, 6, 8, 12, 16, 20, 25, 30, 50];

    // Keep the command IDs of regular choices stable when the config has a hand-edited bitrate.
    public static int[] Bitrates(int current) =>
        BitratesMbps.Contains(current) ? BitratesMbps : [.. BitratesMbps, current];

    /// <summary>With what the choice costs: a megabit per second is 7.5 MB of clip per minute.</summary>
    public static string BitrateLabel(int mbps) =>
        string.Create(CultureInfo.InvariantCulture, $"{mbps} Mbps (~{mbps * 7.5:F0} MB per minute)");

    public static string LimitLabel(int gigabytes) => gigabytes == 0 ? "Unlimited" : $"{gigabytes} GB";

    /// <summary>Asked before a limit that the clips on disk are already over: deleting them is permanent.</summary>
    public static string LimitQuestion(int gigabytes, int count, long bytes) =>
        $"A {gigabytes} GB limit permanently deletes the {OldestClips(count)} ({Size(bytes)}) now. Continue?";

    /// <summary>The same question for a folder that is already over the limit in force.</summary>
    public static string FolderQuestion(int gigabytes, int count, long bytes) =>
        $"This folder is over your {gigabytes} GB limit. The {OldestClips(count)} in it ({Size(bytes)}) will be " +
        "permanently deleted. Use this folder?";

    /// <summary>For a card, which cannot ask: what the next save or start is going to delete.</summary>
    public static string LimitWarning(int gigabytes, int count, long bytes) =>
        $"{gigabytes} GB limit: the next save or start deletes the {OldestClips(count)} ({Size(bytes)}) for good. " +
        $"Choose Unlimited to keep {(count == 1 ? "it" : "them")}.";

    /// <summary>What a question that was answered with yes did, to be put after a sentence; empty for nothing.</summary>
    public static string Deleted(int count) =>
        count == 0 ? "" : $" {count} old {(count == 1 ? "clip" : "clips")} deleted.";

    private static string OldestClips(int count) => count == 1 ? "oldest clip" : $"{count} oldest clips";

    private static string Size(long bytes)
    {
        const double megabyte = 1024 * 1024, gigabyte = 1024 * megabyte;
        return bytes < gigabyte
            ? string.Create(CultureInfo.InvariantCulture, $"{bytes / megabyte:F0} MB")
            : string.Create(CultureInfo.InvariantCulture, $"{bytes / gigabyte:F1} GB");
    }
}
