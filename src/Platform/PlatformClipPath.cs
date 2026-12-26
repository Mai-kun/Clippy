using System.Globalization;

namespace Clippy;

/// <summary>
/// The name of a clip on both platforms: clip_yyyy-MM-dd_HH-mm-ss.mp4. The stamp is zero-padded and
/// widest-field-first, so a plain lexicographic sort (Explorer's default, and any script's) IS
/// chronological order. <see cref="ClipsQuota"/> recognises our own clips by this shape.
/// </summary>
internal static class PlatformClipPath
{
    internal static string ClipPath(string directory, DateTime when)
    {
        var stamp = when.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture);
        var path = Path.Combine(directory, $"clip_{stamp}.mp4");

        // Two clips inside the same second must not overwrite each other: a suffix is added when that
        // exact second is already taken.
        for (var n = 2; File.Exists(path); n++)
            path = Path.Combine(directory, $"clip_{stamp}-{n}.mp4");

        return path;
    }

    /// <summary>The newest clip in the folder, or null when there is none.</summary>
    /// <remarks>
    /// By write time, not creation time: a copy is created anew but keeps the time its clip was written,
    /// and would otherwise come before the one the user just saved. Every .mp4 counts, whatever its
    /// name, because a clip the user has renamed is still the last clip.
    /// </remarks>
    internal static string? Newest(string folder)
    {
        try
        {
            if (!Directory.Exists(folder))
                return null;

            return new DirectoryInfo(folder)
                .GetFiles("*.mp4", SearchOption.TopDirectoryOnly)
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Select(f => f.FullName)
                .FirstOrDefault();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A folder we cannot list is a folder whose clips we cannot name. Log it and report
            // "no clips": this is called from the click of a menu, where nobody catches an exception.
            Console.WriteLine($"Last clip: could not list {folder} ({ex.Message}).");
            return null;
        }
    }
}
