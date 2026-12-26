using System.Globalization;

namespace Clippy;

/// <summary>
/// Keeps the clips folder under a size ceiling by deleting the oldest clips first.
/// </summary>
/// <remarks>
/// Clips accumulate silently. A user does not notice that folder growing until something unrelated
/// fails on a full disk, and by then it is a surprise rather than a policy. This turns that surprise
/// into something the user chose, with the oldest going first because the newest is the one they are
/// most likely to still want.
/// <para>
/// Only clips this app wrote are counted and deleted, recognised by name (<see cref="IsOwnClip"/>).
/// The folder is the user's choice and may be the one that already holds their other recordings: an
/// .mp4 extension alone does not make a file ours to delete, and deletion here is permanent.
/// </para>
/// <para>
/// A ceiling of 0 disables all of this, which is the default: a quota that deletes files by default
/// would be a dangerous default to ship.
/// </para>
/// </remarks>
internal static class ClipsQuota
{
    /// <summary>
    /// Enforces the ceiling. Returns how many files were deleted, for the log and the toast.
    ///
    /// Called after every save and when a recorder starts. Startup is the half that matters: nobody is
    /// recording yet, so that is the time to work off last week's backlog. Only the process that records
    /// may call it, and on a click only after the user agreed to what <see cref="Excess"/> names.
    /// </summary>
    public static int Enforce(string folder, int maxSizeGB) =>
        maxSizeGB <= 0 ? 0 : TrimTo(folder, (long)maxSizeGB * 1024 * 1024 * 1024);

    /// <summary>
    /// True for the names this app has given its clips, and for nothing else.
    /// </summary>
    /// <remarks>
    /// clip_yyyy-MM-dd_HH-mm-ss[-N].mp4 is what PlatformClipPath writes.
    /// Releases before v1.3.8 wrote clip-HHmmssfff.mp4 for an export and clip-yyyyMMdd-HHmmss.mp4 for
    /// a --record run; those are still counted, or the clips of a long-time user would never be
    /// trimmed. Nine bare digits are also what a downloaded clip's numeric id looks like, so that
    /// form has to agree with the file's own write time as well: it was named just before it was
    /// written. A copy that lost its write time is then left alone, which is the safe way to be wrong.
    /// </remarks>
    internal static bool IsOwnClip(string name, DateTime lastWriteLocal)
    {
        const string extension = ".mp4";
        const string stampFormat = "yyyy-MM-dd_HH-mm-ss";
        if (!name.EndsWith(extension, StringComparison.Ordinal))
            return false;

        var stem = name.AsSpan(0, name.Length - extension.Length);
        if (stem.StartsWith("clip_", StringComparison.Ordinal))
        {
            var rest = stem["clip_".Length..];
            if (rest.Length < stampFormat.Length || !IsStamp(rest[..stampFormat.Length], stampFormat, out _))
                return false;

            // The suffix counts from 2 and is never padded, exactly as ClipPath writes it.
            var suffix = rest[stampFormat.Length..];
            return suffix.IsEmpty
                || (suffix[0] == '-'
                    && int.TryParse(suffix[1..], NumberStyles.None, CultureInfo.InvariantCulture, out var n)
                    && n >= 2 && suffix[1] != '0');
        }

        if (!stem.StartsWith("clip-", StringComparison.Ordinal))
            return false;

        var legacy = stem["clip-".Length..];
        if (IsStamp(legacy, "yyyyMMdd-HHmmss", out _))
            return true;

        if (!IsStamp(legacy, "HHmmssfff", out var named))
            return false;

        // The name has no date, so an export started just before midnight wraps around.
        var written = lastWriteLocal.TimeOfDay - named.TimeOfDay;
        if (written < TimeSpan.Zero)
            written += TimeSpan.FromDays(1);
        return written < TimeSpan.FromMinutes(2);
    }

    private static bool IsStamp(ReadOnlySpan<char> text, string format, out DateTime when) =>
        DateTime.TryParseExact(text, format, CultureInfo.InvariantCulture, DateTimeStyles.None, out when);

    /// <summary>
    /// What <see cref="Enforce"/> would delete right now, so that the user can be asked first. Nothing at
    /// all when the folder cannot be read.
    /// </summary>
    public static (int Count, long Bytes) Excess(string folder, int maxSizeGB) =>
        maxSizeGB <= 0 ? (0, 0) : ExcessOver(folder, (long)maxSizeGB * 1024 * 1024 * 1024);

    internal static (int Count, long Bytes) ExcessOver(string folder, long limit)
    {
        try
        {
            var clips = OwnClips(folder);
            long total = clips.Sum(f => f.Length);
            int count = 0;
            long bytes = 0;
            while (total - bytes > limit)
                bytes += clips[count++].Length;
            return (count, bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"Quota: check failed ({ex.GetType().Name}: {ex.Message}).");
            return (0, 0);
        }
    }

    /// <summary>The clips that count, oldest first, which is the order they are deleted in.</summary>
    private static List<FileInfo> OwnClips(string folder) =>
        !Directory.Exists(folder)
            ? []
            : [.. new DirectoryInfo(folder)
                .GetFiles("*.mp4", SearchOption.TopDirectoryOnly)
                .Where(f => IsOwnClip(f.Name, f.LastWriteTime))
                .OrderBy(f => f.CreationTimeUtc)];

    /// <summary>The same as <see cref="Enforce"/>, with the ceiling in bytes, so a test does not need gigabytes of files.</summary>
    internal static int TrimTo(string folder, long limit)
    {
        try
        {
            var clips = OwnClips(folder);
            long total = clips.Sum(f => f.Length);
            if (total <= limit)
                return 0;

            int deleted = 0;
            foreach (var clip in clips)
            {
                if (total <= limit)
                    break;

                long size = clip.Length;
                try
                {
                    // The usual suspects for a sharing violation are the folder being open in Explorer
                    // or a player holding the file. Skipping and continuing is the right call: the next
                    // save will try again, and refusing to delete anything at all would leave the folder
                    // over quota for good.
                    clip.Delete();
                    total -= size;
                    deleted++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Console.WriteLine($"Quota: could not delete {clip.Name} ({ex.GetType().Name}).");
                }
            }

            if (deleted > 0)
                Console.WriteLine($"Quota: deleted {deleted} old clip(s), now {total / (1024.0 * 1024 * 1024):F1} GB.");
            return deleted;
        }
        catch (Exception ex)
        {
            // A quota that cannot be evaluated must not stop a recording. Log it and carry on.
            Console.WriteLine($"Quota: check failed ({ex.GetType().Name}: {ex.Message}).");
            return 0;
        }
    }
}