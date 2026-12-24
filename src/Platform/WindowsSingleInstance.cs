using System.Security.Cryptography;
using System.Text;

namespace Clippy;

/// <summary>
/// One recorder at a time on Windows: a named mutex held for the process lifetime. Windows gives it
/// up when the holder dies, so a crash leaves nothing to clean up.
///
/// What two recorders cannot share is the disk spool -- each one's startup deletes the folder -- so
/// the mutex is named after that folder. A run whose TEMP points elsewhere has a spool of its own and
/// is not a duplicate, which is also what lets a test build run beside an installed one.
/// </summary>
internal static class WindowsSingleInstance
{
    /// <summary>Never disposed: the lock has to outlive everything else in the process.</summary>
    private static Mutex? held;

    /// <summary>
    /// True when this process may record. Waits up to <paramref name="patience"/> for a predecessor
    /// that is on its way out.
    /// </summary>
    public static bool TryAcquire(TimeSpan patience)
    {
        Mutex mutex;
        try
        {
            mutex = new Mutex(initiallyOwned: false, Name(DiskSpooler.RootDirectory));
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException)
        {
            // Refusing to record over a lock that cannot be opened would be worse than no lock.
            Console.WriteLine($"Instance: could not open the instance lock ({ex.Message}); the single-instance guard is off.");
            return true;
        }

        try
        {
            if (!mutex.WaitOne(patience))
            {
                mutex.Dispose();
                return false;
            }
        }
        catch (AbandonedMutexException)
        {
            // The previous holder ended without releasing it, which is how every run ends. It is ours.
        }

        held = mutex;
        return true;
    }

    internal static string Name(string spoolDirectory)
    {
        var path = Encoding.UTF8.GetBytes(Path.GetFullPath(spoolDirectory).ToUpperInvariant());
        return "Local\\Clippy-" + Convert.ToHexString(SHA256.HashData(path), 0, 8);
    }
}
