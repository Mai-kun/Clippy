#if LINUX
using System.Runtime.InteropServices;

namespace Clippy;

/// <summary>
/// Opening the X11 display in a session that may not have finished setting one up yet.
///
/// XOpenDisplay(null) reads DISPLAY from THIS process's environment, and a recorder started by
/// systemd --user at boot loses that race twice: the X server (XWayland) may not be listening
/// yet, and even once it is, DISPLAY reaches the process only through an environment import the
/// session manager may never have delivered to a service that started earlier. Both failures
/// used to be permanent verdicts for the X11 grab path and the overlay card.
///
/// The probe order below answers both: DISPLAY first (the common case, and the only one a
/// multi-display user really wants), then the well-known X11 sockets that actually exist --
/// /tmp/.X11-unix/XN and $XDG_RUNTIME_DIR/.X11-unix/XN, which Xlib itself connects to for a
/// display named ":N".
///
/// Every connection of the program is opened here, because what Xlib does about errors is one setting
/// for the whole process, and its default for both kinds is to end the process.
/// </summary>
internal static partial class LinuxX11
{
    private static int errorCount;

    /// <summary>
    /// How often the X server was found gone so far, and for each display the count at its opening. All
    /// of them are on one server: when one has lost it, the others only have not noticed yet.
    /// </summary>
    private static int losses;
    private static readonly Dictionary<nint, int> openedAfter = [];

    /// <summary>
    /// The X server is gone, or was started again. Raised on each thread that finds out by itself,
    /// which never runs on after this: Xlib would end the process.
    /// </summary>
    public static event Action? ConnectionLost;

    /// <summary>True for a display that must not be used any more, not even to close it.</summary>
    public static bool IsLost(nint display)
    {
        lock (openedAfter)
            return openedAfter.GetValueOrDefault(display) != losses;
    }

    /// <summary>
    /// How many requests a server has refused since the last call, such as a key grab for a key that
    /// another program has. Refusals arrive with a delay: XSync first.
    /// </summary>
    public static int TakeErrorCount() => Interlocked.Exchange(ref errorCount, 0);

    [UnmanagedCallersOnly]
    private static int OnError(nint display, nint errorEvent)
    {
        Interlocked.Increment(ref errorCount);
        return 0;
    }

    [UnmanagedCallersOnly]
    private static int OnConnectionLost(nint display)
    {
        try
        {
            lock (openedAfter)
            {
                if (openedAfter.GetValueOrDefault(display) == losses)
                {
                    losses++;
                    Console.WriteLine("X11: the connection to the display is gone.");
                }
            }
            ConnectionLost?.Invoke();
        }
        catch (Exception)
        {
            // Nothing may go up into Xlib.
        }
        Thread.Sleep(Timeout.Infinite);
        return 0;
    }

    /// <summary>
    /// Tries DISPLAY, then every display socket that exists. Zero when none answers, or when
    /// libX11 is missing entirely (the caller distinguishes by catching DllNotFoundException,
    /// which propagates out of here).
    /// </summary>
    public static unsafe nint TryOpenDisplay()
    {
        XSetErrorHandler(&OnError);
        XSetIOErrorHandler(&OnConnectionLost);

        var display = Open(null);
        if (display != 0)
            return display;

        foreach (var directory in X11SocketDirectories())
        {
            string[] sockets;
            try
            {
                sockets = Directory.GetFiles(directory, "X?");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                or System.ComponentModel.Win32Exception)
            {
                continue; // a missing or unreadable socket directory is just no display there
            }

            foreach (var socket in sockets)
            {
                // "X0" through "X9" by the glob; the trailing digit is the display number.
                var number = Path.GetFileName(socket)["X".Length..];
                if (number.Length != 1 || number[0] is < '0' or > '9')
                    continue;
                display = Open($":{number}");
                if (display != 0)
                    return display;
            }
        }

        return 0;
    }

    private static nint Open(string? name)
    {
        var display = XOpenDisplay(name);
        lock (openedAfter)
            openedAfter[display] = losses;
        return display;
    }

    private static IEnumerable<string> X11SocketDirectories()
    {
        yield return "/tmp/.X11-unix";
        var runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        if (!string.IsNullOrEmpty(runtime))
            yield return Path.Combine(runtime, ".X11-unix");
    }

    [LibraryImport("libX11.so.6", SetLastError = false, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint XOpenDisplay(string? name);

    [LibraryImport("libX11.so.6")]
    private static unsafe partial nint XSetErrorHandler(delegate* unmanaged<nint, nint, int> handler);

    [LibraryImport("libX11.so.6")]
    private static unsafe partial nint XSetIOErrorHandler(delegate* unmanaged<nint, int> handler);
}
#endif
