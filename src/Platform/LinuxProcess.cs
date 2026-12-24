#if LINUX
using System.Runtime.InteropServices;

namespace Clippy;

/// <summary>
/// exec, for restarts. Replacing the process image in place -- instead of starting a child and
/// exiting -- is what keeps a restart honest under systemd: the unit's main PID never exits, so
/// the unit stays active, journald attribution continues, and the default KillMode=control-group
/// never gets a reason to sweep a freshly started replacement out of the cgroup (a start-then-
/// exit restart under a Type=simple unit deactivates the service the instant the old main PID
/// exits, and SIGTERMs everything left inside it -- including the successor that was born there
/// a moment earlier).
///
/// The flip side is that no graceful shutdown runs: the recording pipelines die with the image,
/// exactly as they would in any restart, and the next startup clears the disk spool that was
/// left behind. The single-instance lock should still be released before the call; the descriptors
/// that would otherwise outlive this image are closed by the exec itself (see
/// <see cref="CloseDescriptorsOnExec"/>).
/// </summary>
internal static partial class LinuxProcess
{
    /// <summary>
    /// Replaces this process with <paramref name="path"/> run with <paramref name="arguments"/>
    /// (argv[0] is the path itself) and the current environment. Returns true only when exec
    /// FAILED and this image is still running; on success the call never returns.
    ///
    /// A failed call leaves every descriptor marked close-on-exec, so the caller has to be on its
    /// way out: a capture child started after it would not inherit the portal's stream.
    /// </summary>
    public static unsafe bool TryExecSelf(string path, string[] arguments)
    {
        // execve wants two NULL-TERMINATED arrays of UTF-8 pointers, and the interop marshaller
        // does not add the terminating null to a marshalled array (the kernel then reads past
        // the end and answers EFAULT -- measured, not guessed). The pointer arrays are built by
        // hand instead, with the nulls in place, and released if exec fails and this image lives
        // on to clean up after itself.
        var allocations = new List<nint>();
        var argv = BuildPointerArray(arguments, path, allocations);
        var envp = BuildPointerArray(
            Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
                .Select(e => $"{e.Key}={e.Value}")
                .ToArray(),
            null,
            allocations);

        CloseDescriptorsOnExec();
        var result = execve(path, argv, envp);
        var errno = Marshal.GetLastWin32Error();

        // The two pointer arrays are in the list as well: freeing them a second time here aborted
        // the process, which is to say the start-then-exit fallback never ran.
        foreach (var allocation in allocations)
            Marshal.FreeHGlobal(allocation);

        if (result != 0)
            Console.WriteLine($"Restart: exec({path}) failed (errno {errno}); falling back to start-then-exit.");
        return result != 0;
    }

    /// <summary>
    /// The D-Bus sockets, the portal's PipeWire descriptor and the instance lock are opened without
    /// close-on-exec, and an exec carries such descriptors along. A D-Bus connection that stays open
    /// keeps its owner alive on the bus: the old tray icon would remain as a dead twin of the new
    /// one, and the old capture session would never end. Only stdin, stdout and stderr go across.
    /// </summary>
    private static void CloseDescriptorsOnExec()
    {
        const int fGetfd = 1;
        const int fSetfd = 2;
        const int fdCloexec = 1;
        try
        {
            foreach (var entry in Directory.GetFileSystemEntries("/proc/self/fd"))
            {
                if (!int.TryParse(Path.GetFileName(entry), out var fd) || fd <= 2)
                    continue;
                var flags = fcntl(fd, fGetfd, 0);
                if (flags >= 0 && (flags & fdCloexec) == 0)
                    fcntl(fd, fSetfd, flags | fdCloexec);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"Restart: could not list the open descriptors ({ex.Message}); they stay open in the new image.");
        }
    }

    [LibraryImport("libc", SetLastError = true)]
    private static partial int fcntl(int fd, int command, int argument);

    /// <summary>
    /// One NULL-terminated array of UTF-8 string pointers; <paramref name="first"/> prepends
    /// argv[0] (the executable path) and a null <paramref name="first"/> builds envp. Every
    /// allocation (the strings and the array itself) lands in <paramref name="allocations"/>,
    /// because on the failure path this image keeps running and frees them.
    /// </summary>
    private static unsafe nint* BuildPointerArray(string[] strings, string? first, List<nint> allocations)
    {
        var total = strings.Length + (first is null ? 0 : 1) + 1; // + the terminating null
        var pointers = (nint*)Marshal.AllocHGlobal(sizeof(nint) * total);
        allocations.Add((nint)pointers);
        var index = 0;
        if (first is not null)
            allocations.Add(pointers[index++] = Marshal.StringToCoTaskMemUTF8(first));
        foreach (var text in strings)
            allocations.Add(pointers[index++] = Marshal.StringToCoTaskMemUTF8(text));
        pointers[index] = 0;
        return pointers;
    }

    // A failed exec returns -1 and leaves this process standing; a successful one never returns
    // at all. The array parameters pass pointers to pointers: the null-terminated shape is the
    // caller's job (see BuildPointerArray), which is also why neither carries StringMarshalling.
    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static unsafe partial int execve(string path, nint* argv, nint* envp);
}
#endif
