#if LINUX
using System.Runtime.InteropServices;

namespace Clippy;

/// <summary>
/// One recorder at a time: an exclusive flock on /tmp/clippy-instance.lock, held for the process
/// lifetime. The kernel releases it when the holder dies, so a crashed run leaves nothing to
/// clean up; a second launch fails the non-blocking acquire and exits before it can kill the
/// running recorder's IPC socket or wipe its disk spool.
///
/// The file lives in /tmp on purpose: it is per-boot, which is exactly the scope a recorder has.
/// A client flag (--save-short and friends) never reaches this class -- it is answered by the
/// RUNNING recorder's IPC socket and exits before Program.cs takes the lock.
/// </summary>
internal static partial class LinuxSingleInstance
{
    private const string LockPath = "/tmp/clippy-instance.lock";

    private static int lockFd = -1;

    /// <summary>
    /// True when THIS process holds the lock and may run as the recorder. False when another live
    /// Clippy owns it (or, fail-open, when the lock file cannot be opened at all -- a read-only
    /// /tmp must not stop the recorder; the worst case is the pre-lock behaviour).
    /// </summary>
    internal static bool TryAcquire(string path = LockPath)
    {
        // O_WRONLY | O_CREAT | O_TRUNC = 0x241, 0600. O_CLOEXEC = 0x80000: a flock lives as long as any
        // copy of its descriptor, so a file manager opened from the tray would keep it after Clippy.
        var fd = open(path, 0x80241, 0x180);
        if (fd < 0)
        {
            Console.WriteLine($"Instance: could not open {path} (errno {Marshal.GetLastWin32Error()}); the single-instance guard is off.");
            return true;
        }

        // LOCK_EX (2) | LOCK_NB (4): a held lock fails immediately instead of queueing.
        if (flock(fd, 2 | 4) != 0)
        {
            close(fd);
            return false;
        }

        lockFd = fd; // never closed: the lock must outlive the run
        return true;
    }

    /// <summary>
    /// Gives the lock up early. The restart and update flows start their replacement while this
    /// process is still alive, and the replacement must not read "already running" from its own
    /// predecessor: the fd is closed, so the kernel drops the flock immediately, while this
    /// process keeps running (and recording) for the seconds its shutdown still takes. Releasing
    /// a lock this process never held is a no-op, which is what the fail-open case lands at.
    /// </summary>
    public static void Release()
    {
        var fd = Interlocked.Exchange(ref lockFd, -1);
        if (fd >= 0)
            close(fd);
    }

    /// <summary>
    /// TryAcquire with patience, for handoffs. A restart or an update hands recording from one
    /// process to the next: the replacement is started while the old one still holds the lock
    /// and is walking its own shutdown. Waiting up to <paramref name="timeout"/> here turns that
    /// handover from a mutual kill (the replacement exits "already running", the old process
    /// exits, nothing is left) into a pause. A genuine second launch simply waits the same short
    /// window and then reports the running recorder exactly as before; TimeSpan.Zero is a single
    /// non-blocking attempt.
    /// </summary>
    public static bool TryAcquireWithTimeout(TimeSpan timeout)
    {
        // The updater up to v1.7.0 starts its replacement as a child without either handoff flag, and
        // the child inherits the lock it is waiting for.
        if (CloseInherited() && timeout < InheritedLockPatience)
            timeout = InheritedLockPatience;

        var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (true)
        {
            if (TryAcquire())
                return true;
            if (Environment.TickCount64 >= deadline)
                return false;
            Thread.Sleep(100);
        }
    }

    private static readonly TimeSpan InheritedLockPatience = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Closes this process's copies of the lock's descriptor. Before the first acquire they can only
    /// come from the process that started this one. True when there was one.
    /// </summary>
    internal static bool CloseInherited(string path = LockPath)
    {
        var found = false;
        try
        {
            foreach (var entry in new DirectoryInfo("/proc/self/fd").GetFileSystemInfos())
            {
                if (entry.LinkTarget == path && int.TryParse(entry.Name, out var fd))
                    found |= close(fd) == 0;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"Instance: could not look for an inherited lock ({ex.Message}).");
        }

        return found;
    }

    [LibraryImport("libc", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int open(string path, int flags, uint mode);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int flock(int fd, int operation);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int close(int fd);
}
#endif
