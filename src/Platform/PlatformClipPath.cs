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
}
