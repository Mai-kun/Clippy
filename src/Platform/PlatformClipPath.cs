using System.Globalization;
using System.Runtime.InteropServices;

namespace Clippy;

/// <summary>
/// The name of a clip on both platforms: clip_yyyy-MM-dd_HH-mm-ss.mp4. The stamp is zero-padded and
/// widest-field-first, so a plain lexicographic sort (Explorer's default, and any script's) IS
/// chronological order. <see cref="ClipsQuota"/> recognises our own clips by this shape.
/// </summary>
internal static partial class PlatformClipPath
{
    private const string PartPrefix = ".clippy-export-";
    private static string? cleanedFolder;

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

    /// <summary>
    /// A player or the quota scanner must only see a complete MP4, including its trailing moov.
    /// Closing before the same-directory rename provides atomic visibility, not power-loss durability.
    /// </summary>
    internal static void Publish(string outputPath, Action<Stream> write)
    {
        var target = Path.GetFullPath(outputPath);
        var folder = Path.GetDirectoryName(target)!;
        if (Interlocked.Exchange(ref cleanedFolder, folder) != folder)
            CleanupParts(folder);

        var part = Path.Combine(folder, $"{PartPrefix}{Guid.NewGuid():N}.part");
        // Only a successful CreateNew gives us a file to clean up on failure.
        var file = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024);
        try
        {
            using (file)
                write(file);

            // A second exporter can take the name after ClipPath selected it. Never overwrite it.
            if (OperatingSystem.IsLinux())
            {
                // File.Move can fall back to copying on file systems without hard links, exposing
                // partial bytes. Fail the export if the file system lacks a no-replace rename.
                const int atFdcwd = -100, renameNoReplace = 1;
                if (renameat2(atFdcwd, part, atFdcwd, target, renameNoReplace) != 0)
                    throw new IOException($"Could not publish {target} ({Marshal.GetLastPInvokeErrorMessage()}).");
            }
            else
                File.Move(part, target, overwrite: false);
        }
        catch
        {
            try { File.Delete(part); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Console.WriteLine($"Export: could not delete the unfinished {part} ({ex.Message}).");
            }
            throw;
        }
    }

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int renameat2(int oldDir, string oldPath, int newDir, string newPath, int flags);

    private static void CleanupParts(string folder)
    {
        try
        {
            if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0)
                return;
            var cutoff = DateTime.UtcNow.AddDays(-1);
            foreach (var file in new DirectoryInfo(folder).EnumerateFiles($"{PartPrefix}*.part"))
            {
                var name = file.Name;
                if (name.Length != PartPrefix.Length + 32 + ".part".Length
                    || !name.StartsWith(PartPrefix, StringComparison.Ordinal)
                    || !name.EndsWith(".part", StringComparison.Ordinal)
                    || !Guid.TryParseExact(name.AsSpan(PartPrefix.Length, 32), "N", out var id)
                    || name != $"{PartPrefix}{id:N}.part" || id.Version != 4
                    || (file.Attributes & FileAttributes.ReparsePoint) != 0 || file.LastWriteTimeUtc >= cutoff)
                    continue;

                try
                {
                    // Skip even a day-old part if another writer still holds it.
                    File.OpenHandle(file.FullName, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose();
                    file.Delete();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"Export: could not check for abandoned clips in {folder} ({ex.Message}).");
        }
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
