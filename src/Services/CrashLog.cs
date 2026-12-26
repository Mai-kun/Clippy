namespace Clippy;

/// <summary>
/// A crash breadcrumb file next to the executable.
///
/// A tray recorder that vanishes leaves nothing behind: the console is hidden by design, so the
/// one diagnostic that would explain the failure is exactly the thing the user cannot see. This
/// writes instead of relying on the console, and it never throws -- a logger that can crash the
/// process it is describing would be worse than no logger at all.
/// </summary>
internal static class CrashLog
{
    public static string Path => System.IO.Path.Combine(LogPaths.LogsDirectory, "clippy-error.log");

    public static void Write(string message)
    {
        try
        {
            // The console first: it is free, covers the case where it is not hidden, and is all that is
            // left when the file cannot be written. A console that fails must not cost the file its entry.
            try
            {
                Console.Error.WriteLine($"[clippy] {message}");
            }
            finally
            {
                Directory.CreateDirectory(LogPaths.LogsDirectory);
                LogPaths.AppendCapped(
                    Path,
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {UpdateService.CurrentVersion} {message}" +
                    Environment.NewLine + Environment.NewLine);
            }
        }
        catch
        {
            // An unwritable log must not turn a recoverable failure into a fatal one. The next message
            // tries again: a full disk does not stay full.
        }
    }
}