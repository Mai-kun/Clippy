#if LINUX
using System.Runtime.InteropServices;

namespace Clippy;

/// <summary>
/// One recorder per user at a time: an exclusive flock on a file in <see cref="LinuxUserFolder"/>, held
/// for the process lifetime. The kernel releases it when the holder dies, so a crashed run leaves
/// nothing to clean up; a second launch fails the non-blocking acquire and exits before it can kill
/// the running recorder's IPC socket or wipe its disk spool.
///
/// A client flag (--save-short and friends) never reaches this class -- it is answered by the
/// RUNNING recorder's IPC socket and exits before Program.cs takes the lock.
/// </summary>
internal static partial class LinuxSingleInstance
{
    /// <summary>The only file that earlier versions know. It is taken as well, so that one of them is noticed and notices this one.</summary>
    private const string FormerLockPath = "/tmp/clippy-instance.lock";

    private static int[] lockFds = [];

    /// <summary>
    /// True when THIS process holds the locks and may run as the recorder. False, and none of them
    /// taken, when another live Clippy owns one. A file that cannot be opened at all does not count: a
    /// read-only folder must not stop the recorder, and the one in /tmp may be another account's.
    /// </summary>
    internal static bool TryAcquire(params string[] paths)
    {
        var taken = new List<int>();
        foreach (var path in paths)
        {
            // O_WRONLY | O_CREAT = 0x41, 0600. O_CLOEXEC = 0x80000: a flock lives as long as any copy of
            // its descriptor, so a file manager opened from the tray would keep it after Clippy.
            var fd = open(path, 0x80041, 0x180);
            if (fd < 0)
            {
                Console.WriteLine($"Instance: could not open {path} (errno {Marshal.GetLastWin32Error()}); going on without it.");
                continue;
            }

            // LOCK_EX (2) | LOCK_NB (4): a held lock fails immediately instead of queueing.
            if (flock(fd, 2 | 4) != 0)
            {
                close(fd);
                Unlock(taken);
                return false;
            }
            taken.Add(fd);
        }

        lockFds = [.. taken]; // never closed: the lock must outlive the run
        return true;
    }

    /// <summary>
    /// Gives the lock up early. The restart and update flows start their replacement while this
    /// process is still alive, and the replacement must not read "already running" from its own
    /// predecessor, while this process keeps running (and recording) for the seconds its shutdown
    /// still takes. Releasing a lock this process never held is a no-op, which is what the fail-open
    /// case lands at.
    /// </summary>
    public static void Release() => Unlock(Interlocked.Exchange(ref lockFds, []));

    private static void Unlock(IEnumerable<int> fds)
    {
        foreach (var fd in fds)
        {
            flock(fd, 8 /* LOCK_UN: closing alone would leave the lock with a copy that a child has */);
            close(fd);
        }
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
        if (CloseInherited(FormerLockPath) && timeout < InheritedLockPatience)
            timeout = InheritedLockPatience;

        var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (true)
        {
            if (TryAcquire(Path.Combine(LinuxUserFolder.Location, "instance.lock"), FormerLockPath))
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
    internal static bool CloseInherited(string path)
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
