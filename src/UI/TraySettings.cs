using System.Globalization;

namespace Clippy;

/// <summary>
/// What the two tray menus have in common: the choices they offer and the words they use. Drawing the
/// menus and acting on a click stays with each platform.
/// </summary>
internal static class TraySettings
{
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
