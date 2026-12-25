using System.IO.Enumeration;

namespace Clippy;

/// <summary>
/// Where the debug artifacts go, and how many of them to keep.
///
/// Clips are the product; everything else is evidence. Keeping them in one folder meant every export
/// left behind a pile of timing tables and ffmpeg logs next to the user's videos,
/// so the logs get their own directory and the videos get a clean one.
/// </summary>
internal static class LogPaths
{
    /// <summary>How many session logs to keep. Enough to compare a good run against a bad one.</summary>
    public const int KeepFiles = 10;

    /// <summary>
    /// Size ceiling for any single log file. A tray recorder runs for days, and a log with no ceiling
    /// is how the logs folder once reached gigabytes.
    /// </summary>
    public const long MaxFileBytes = 10 * 1024 * 1024;

    /// <summary>
    /// The files a session leaves behind, named after the moment or the clip they belong to, so each run
    /// adds new ones. The last kind comes from versions before 1.4.7. The long-lived logs are not here:
    /// they have a ceiling of their own.
    /// </summary>
    private static readonly string[] SessionLogs =
    [
        "*.video-timing.csv", "*.audio-timing.csv", "*.video-ffmpeg-debug.log", "*.audio-ffmpeg-debug.log",
        "frame-??????*-????????-?????????.png",
        "events-????????-?????????.csv",
    ];

    private static readonly Lock AppendGate = new();

    /// <summary>
    /// Appends to a long-lived log (update.log, audio.log, clippy-error.log), starting the file over
    /// once it has reached <see cref="MaxFileBytes"/>. Audio, capture and update threads log at the same
    /// moments, and a second writer is refused the file, which would lose its line.
    /// ponytail: start-over, not roll-to-.old -- the oldest history is dropped at the ceiling. Keep
    /// one previous file if a report ever needs what came just before the reset.
    /// </summary>
    public static void AppendCapped(string path, string text)
    {
        lock (AppendGate)
        {
            if (new FileInfo(path) is { Exists: true, Length: >= MaxFileBytes })
                File.Delete(path);
            File.AppendAllText(path, text);
        }
    }

    /// <summary>
    /// A per-session log writer (the ffmpeg debug and timing logs) that starts over at
    /// <see cref="MaxFileBytes"/> instead of growing for as long as the recorder runs.
    ///
    /// It never fails. Most of its lines arrive on a thread pool thread, where an exception ends the
    /// process, and a recorder must not lose its replay to a folder it may not write to or a full disk.
    /// A log that cannot be written is given up with one line on the console.
    /// </summary>
    public static StreamWriter CreateCapped(string path)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            return new StreamWriter(new CappedFileStream(path)) { AutoFlush = true };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"Logs: no {Path.GetFileName(path)} this time ({ex.Message}).");
            return new StreamWriter(Stream.Null);
        }
    }

    /// <summary>Unbuffered, so that no byte is left over for Flush or Dispose to fail on.</summary>
    private sealed class CappedFileStream(string path)
        : FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read, bufferSize: 0)
    {
        private bool failed;

        /// <summary>The overload for spans arrives here too: FileStream sees to that in a derived class.</summary>
        public override void Write(byte[] buffer, int offset, int count)
        {
            if (failed)
                return;
            try
            {
                if (Position + count > MaxFileBytes)
                    SetLength(0); // also moves Position back to 0
                base.Write(buffer, offset, count);
            }
            catch (IOException ex)
            {
                failed = true;
                Console.WriteLine($"Logs: {Path.GetFileName(Name)} ends here ({ex.Message}).");
            }
        }
    }

    /// <summary>A log read back to quote from it. Empty when it cannot be, which must not hide the error it belongs to.</summary>
    public static string[] ReadBack(string path)
    {
        try
        {
            return File.ReadAllLines(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>
    /// The absolute log directory for a config: beside the exe, never the working directory.
    ///
    /// One definition, used by both the recorder and the tray's "Open Logs Folder": two separate
    /// computations of "where are the logs" would eventually disagree and open an empty folder.
    /// Only a test points it elsewhere.
    /// </summary>
    public static string LogsDirectory { get; set; } =
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "logs"));

    public static string ResolveDirectory(ClippyConfig config) =>
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, config.LogsFolder));

    /// <summary>
    /// Places a session's log file, named after the media it belongs to so a video and its log still
    /// look like a pair. logDirectory null means "beside the media", which is what the one-shot
    /// diagnostic modes use.
    /// </summary>
    public static string Resolve(string? logDirectory, string mediaPath, string suffix)
    {
        var directory = logDirectory ?? Path.GetDirectoryName(mediaPath)!;
        return Path.Combine(directory, Path.GetFileNameWithoutExtension(mediaPath) + suffix);
    }

    /// <summary>
    /// Deletes all but the newest <see cref="KeepFiles"/> session logs in the log directory. LogsFolder
    /// may name any folder, the one with the clips included, so every other file is left alone.
    ///
    /// Sorted by write time rather than name: the names start with whatever the media was called, and a
    /// rotation that keeps the wrong ten files is worse than none.
    /// </summary>
    public static int Rotate(string logDirectory, int keep = KeepFiles)
    {
        if (!Directory.Exists(logDirectory))
            return 0;

        try
        {
            var files = new DirectoryInfo(logDirectory).GetFiles()
                .Where(f => SessionLogs.Any(pattern => FileSystemName.MatchesSimpleExpression(pattern, f.Name)))
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Skip(keep)
                .ToList();

            foreach (var file in files)
            {
                try
                {
                    file.Delete();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Still open by a process that has not exited yet. Next startup will get it.
                    Console.WriteLine($"Logs: could not delete {file.Name} ({ex.GetType().Name}).");
                }
            }

            if (files.Count > 0)
                Console.WriteLine($"Logs: rotated {logDirectory}, kept the newest {keep} of " +
                                  $"{files.Count + keep} files.");

            return files.Count;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"Logs: rotation skipped ({ex.GetType().Name}: {ex.Message}).");
            return 0;
        }
    }
}