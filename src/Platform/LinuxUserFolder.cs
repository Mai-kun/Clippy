#if LINUX
namespace Clippy;

/// <summary>
/// The folder for what a running Clippy keeps for itself: the disk part of the history, the instance
/// lock and the command socket. Each user has one that nobody else can look into. /tmp, where all three
/// used to be, belongs to everybody, and on many distributions it is memory and not a disk.
/// </summary>
internal static class LinuxUserFolder
{
    public static string Location { get; } = Create();

    private static string Create()
    {
        var cache = Environment.GetEnvironmentVariable("XDG_CACHE_HOME");
        if (!Path.IsPathRooted(cache))
            cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache");
        var folder = Path.Combine(cache, "Clippy");
        try
        {
            Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return folder;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"Could not create {folder} ({ex.Message}); using the shared folder for temporary files.");
            return FormerLocation;
        }
    }

    private static string FormerLocation => Path.Combine(Path.GetTempPath(), "Clippy");

    /// <summary>
    /// Removes the history that an earlier version left in /tmp, where every account could read it. An
    /// update replaces the running process, so that version had no chance to do it. For the holder of the
    /// instance lock only.
    /// </summary>
    public static void RemoveFormerSpool()
    {
        try
        {
            if (!Directory.Exists(FormerLocation) || (File.GetAttributes(FormerLocation) & FileAttributes.ReparsePoint) != 0)
                return;
            DiskSpooler.Cleanup(Path.Combine(FormerLocation, "spool"));
            Directory.Delete(FormerLocation);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not there, not empty, or another account's.
        }
    }
}
#endif
