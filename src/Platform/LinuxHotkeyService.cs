#if LINUX
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Clippy;

/// <summary>
/// The clip triggers Linux has instead of a global Windows keyboard hook. Every source funnels
/// into one debounced dispatcher, so an F8 that arrives from two backends at once still saves
/// exactly one clip:
///
/// 1. a Unix-domain IPC socket in the user's own folder, so "clippy --save-short" -- bound to any
///    compositor shortcut on KDE Plasma or Niri -- saves a clip and prints its path;
/// 2. SIGUSR1 / SIGUSR2, for the same job from a shell or a script;
/// 3. the XDG Desktop Portal org.freedesktop.portal.GlobalShortcuts (CreateSession, BindShortcuts
///    with preferred_trigger, the Activated signal): the one capture that is sanctioned on
///    Wayland, and on KDE Plasma it registers the keys in kglobalaccel for the user to see;
/// 4. X11 XGrabKey through libX11.so.6 (XWayland on Plasma, a plain X server elsewhere): works
///    right after "./Clippy" with no installer and no group membership -- the compositor delivers
///    the grabbed key to this process on the root window;
/// 5. raw evdev (/dev/input/event*), when the process can read the input group's devices, as a
///    belt to the above two.
///
/// Wayland deliberately has no global keyboard capture, so there is no single mechanism; these
/// layered ones cover every setup without root, without install.sh and without manual setup.
/// </summary>
internal sealed partial class LinuxHotkeyService : IDisposable
{
    /// <summary>
    /// Where the recorder listens, and the only place that earlier versions know: there it leaves a
    /// link, and a client that has found nobody at the first looks there for such a version.
    /// </summary>
    internal static string[] SocketPaths { get; set; } =
        [Path.Combine(LinuxUserFolder.Location, "ipc.sock"), "/tmp/clippy-ipc.sock"];

    /// <summary>A clip request that arrived while the exporter is busy is answered with ERR busy, never queued.</summary>
    public enum Trigger { Short, Long, Stop }

    /// <summary>
    /// One physical F8 can arrive from several backends within milliseconds (evdev and the X11
    /// grab both see it, the portal fires alongside them). A second dispatch of the same trigger
    /// inside this window is dropped. Auto-repeat starts later than that; the backends that see it
    /// skip it themselves.
    /// </summary>
    private const int DebounceMs = 300;

    private readonly Func<Trigger, long, string> handle; // returns "OK <path>" / "ERR <reason>"
    private readonly Func<long> generation;
    private readonly ClippyConfig config;
    private Socket? listener;
    private Thread? acceptThread;
    private volatile bool stopped;

    // Per trigger: when it was last dispatched, and what came of it.
    private readonly (long Ticks, string Answer, long Generation)[] last = new (long, string, long)[3];
    private readonly object dispatchGate = new();

    public LinuxHotkeyService(Func<Trigger, string> handle, ClippyConfig config)
        : this((trigger, _) => handle(trigger), config, static () => 0) { }

    public LinuxHotkeyService(Func<Trigger, long, string> handle, ClippyConfig config, Func<long> generation)
    {
        this.handle = handle;
        this.config = config;
        this.generation = generation;
    }

    public void Start()
    {
        StartIpc();
        StartSignals();
        StartEvdev();
        WatchX11();
        StartPortal();
    }

    internal void WatchX11()
    {
        LinuxX11.ConnectionLost += OnX11ConnectionLost;
        StartX11();
    }

    /// <summary>
    /// The debounced funnel every capture source goes through. The debounce window is short on
    /// purpose: it eats double delivery, not a deliberate second press. IPC needs the answer.
    /// Input readers must keep draining events during publication so that a key pressed while
    /// paused cannot sit in an OS queue until after the next resume.
    /// </summary>
    internal string Dispatch(Trigger trigger, string source, bool background = false, long? accepted = null)
    {
        var observed = accepted ?? generation();
        if (observed != generation())
            return "ERR Recording changed, try again";
        if (stopped)
            return "ERR Clippy is about to close";
        lock (dispatchGate)
        {
            var now = Environment.TickCount64;
            var since = now - last[(int)trigger].Ticks;
            if (since < DebounceMs && last[(int)trigger].Generation == observed)
            {
                Console.WriteLine($"Hotkeys: {trigger} from {source} dropped -- the same trigger fired {since} ms ago (debounce {DebounceMs} ms).");
                return last[(int)trigger].Answer;
            }
            last[(int)trigger] = (now, "ERR busy: a clip is being written", observed);
        }

        if (!background) return Deliver();
        // The recorder itself refuses overlapping exports. Bound pending work even if
        // a notification backend or file write blocks a worker indefinitely.
        if (Interlocked.Increment(ref deliveries) > 2)
        {
            Interlocked.Decrement(ref deliveries);
            return "ERR busy";
        }
        _ = Task.Run(() =>
        {
            try { if (!stopped) Deliver(); }
            finally { Interlocked.Decrement(ref deliveries); }
        });
        return "OK queued";

        string Deliver()
        {
            var answer = handle(trigger, observed);
            lock (dispatchGate)
                if (observed == generation())
                    last[(int)trigger] = (Environment.TickCount64, answer, observed);
            Console.WriteLine($"Hotkeys: {trigger} ({source}) -> {answer}");
            return answer;
        }
    }

    private int deliveries;

    /// <summary>
    /// Rebinds both hotkeys live: every backend picks the new keys up without a restart. The
    /// evdev loops read the code fields each event, the X11 thread regenerates its grabs on its
    /// next idle pass, the portal thread re-issues BindShortcuts with the new preferred triggers.
    /// Callers may keep passing the config around; the fields here are kept in step so the next
    /// Save writes exactly what is in force.
    /// </summary>
    public void Rebind(string shortKey, string longKey)
    {
        config.ShortClipHotkey = shortKey;
        config.LongClipHotkey = longKey;
        Console.WriteLine($"Hotkeys: rebinding short clip to {shortKey}, long clip to {longKey}.");
        RecomputeEvdevCodes();
        RequestX11Regrab();
        RequestPortalRebind();
    }

    /// <summary>
    /// The IPC listener. A stale socket file from a crashed instance is removed at startup -- bind
    /// would otherwise refuse the address -- and one accept thread serves one command per
    /// connection, the way a CLI flag needs it.
    /// </summary>
    internal void StartIpc()
    {
        var path = SocketPaths[0];
        try
        {
            File.Delete(path);
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            socket.Bind(new UnixDomainSocketEndPoint(path));
            listener = socket;
            // Only the owner may talk to the recorder, wherever the folder had to be.
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            listener.Listen(2);

            acceptThread = new Thread(AcceptLoop) { IsBackground = true, Name = "clippy-ipc" };
            acceptThread.Start();
            Console.WriteLine($"Hotkeys: IPC listening on {path} (--save-short / --save-long / --stop).");
        }
        catch (Exception ex) when (ex is SocketException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            // An ArgumentException is a path that is too long for a socket.
            Console.WriteLine($"Hotkeys: could not listen on {path} ({ex.Message}); " +
                "use the hotkeys or SIGUSR1/SIGUSR2 instead.");
            return;
        }

        try
        {
            File.Delete(SocketPaths[1]);
            File.CreateSymbolicLink(SocketPaths[1], path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Another account's. Only a client of an earlier version misses it.
        }
    }

    private int clients;

    private void AcceptLoop()
    {
        while (!stopped)
        {
            Socket connection;
            try
            {
                connection = listener!.Accept();
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or ThreadInterruptedException)
            {
                if (!stopped)
                    Thread.Sleep(200);
                continue;
            }

            // A long publication must not leave a paused request in listen's backlog
            // until recording resumes. Bound the number of open clients as well.
            if (Interlocked.Increment(ref clients) > 8)
            {
                connection.Dispose();
                Interlocked.Decrement(ref clients);
                continue;
            }
            var observed = generation();
            _ = Task.Run(() =>
            {
                using var client = connection;
                try
                {
                    connection.ReceiveTimeout = 3000;
                    connection.SendTimeout = 3000;
                    var command = ReadLine(connection);
                    var answer = command switch
                    {
                        "SHORT" => Dispatch(Trigger.Short, "command", accepted: observed),
                        "LONG" => Dispatch(Trigger.Long, "command", accepted: observed),
                        "STOP" => handle(Trigger.Stop, generation()),
                        _ => "ERR unknown command",
                    };
                    var response = System.Text.Encoding.UTF8.GetBytes(answer + "\n");
                    var sent = 0;
                    while (sent < response.Length)
                        sent += connection.Send(response, sent, response.Length - sent, SocketFlags.None);
                }
                catch (Exception ex) when (ex is SocketException or IOException or ObjectDisposedException)
                {
                    // The client hung up mid-command; nothing on the recorder's side to roll back.
                }
                finally { Interlocked.Decrement(ref clients); }
            });
        }
    }

    private static string ReadLine(Socket connection)
    {
        var buffer = new byte[1];
        var bytes = new List<byte>(8);
        while (bytes.Count < 32)
        {
            var received = connection.Receive(buffer);
            if (received == 0)
                break;
            if (buffer[0] == (byte)'\n')
                break;
            bytes.Add(buffer[0]);
        }
        return System.Text.Encoding.UTF8.GetString(bytes.ToArray()).Trim();
    }

    /// <summary>The client half, used by the --save-short / --save-long / --stop flags.</summary>
    public static string? SendCommand(string command)
    {
        using var client = ConnectToRecorder();
        if (client is null)
        {
            Console.WriteLine($"IPC: no recorder is listening on {SocketPaths[0]}. Start Clippy first (it prints this socket path on startup).");
            return null;
        }

        try
        {
            client.ReceiveTimeout = 60_000; // an export can take seconds; the reply is worth waiting for
            client.SendTimeout = 5000;
            var request = System.Text.Encoding.UTF8.GetBytes(command + "\n");
            var sent = 0;
            while (sent < request.Length)
                sent += client.Send(request, sent, request.Length - sent, SocketFlags.None);

            var response = new List<byte>(128);
            var buffer = new byte[256];
            while (response.Count < 4096)
            {
                var received = client.Receive(buffer);
                if (received == 0)
                    break;
                response.AddRange(buffer.Take(received));
                if (response[^1] == (byte)'\n')
                    break;
            }

            var answer = System.Text.Encoding.UTF8.GetString(response.ToArray()).Trim();
            if (answer.StartsWith("OK ", StringComparison.Ordinal))
                return answer[3..];
            Console.WriteLine($"IPC: {answer}");
            return null;
        }
        catch (Exception ex) when (ex is SocketException or IOException)
        {
            Console.WriteLine($"IPC: the recorder did not answer ({ex.Message}).");
            return null;
        }
    }

    private static Socket? ConnectToRecorder()
    {
        foreach (var path in SocketPaths)
        {
            var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                client.Connect(new UnixDomainSocketEndPoint(path));
                return client;
            }
            catch (Exception ex) when (ex is SocketException or IOException or ArgumentException)
            {
                client.Dispose(); // nobody there, or another account's
            }
        }
        return null;
    }

    // In a field, because a registration that is collected ends.
    private readonly List<PosixSignalRegistration> signals = [];

    /// <summary>
    /// SIGUSR1 = short clip, SIGUSR2 = long clip. The runtime takes raw signal numbers next to its own
    /// names, and calls back on an ordinary thread, where an export may run.
    /// </summary>
    internal void StartSignals()
    {
        foreach (var (number, trigger) in new[] { (10, Trigger.Short), (12, Trigger.Long) })
        {
            signals.Add(PosixSignalRegistration.Create((PosixSignal)number, context =>
            {
                context.Cancel = true; // the default for both is to end the process
                Dispatch(trigger, "signal");
            }));
        }
        Console.WriteLine("Hotkeys: SIGUSR1 saves the short clip, SIGUSR2 the long one.");
    }

    /// <summary>
    /// Raw evdev listening, one thread per readable device so a silent device's blocking read never
    /// starves the others. F-keys come from the config, mapped to their Linux keycodes (KEY_F1=59
    /// ..KEY_F10=68, KEY_F11=87, KEY_F12=88, KEY_F13..=183..), the keypad from its own block
    /// (KEY_KP7..KP0 = 71..73, 75..77, 79..82). Only keyboards emit those codes, so no device-type
    /// filtering is needed. Nothing readable => the compositor-shortcut hint.
    /// </summary>
    private void StartEvdev()
    {
        RecomputeEvdevCodes();
        var opened = OpenNewKeyboards();
        // A keyboard that was asleep, unplugged or behind a switch comes back as a new device.
        evdevTimer = new Timer(_ => OpenNewKeyboards(), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
        if (evdevShortCode == 0 && evdevLongCode == 0)
            return;

        if (opened == 0)
        {
            Console.WriteLine("Hotkeys: /dev/input is not readable; falling back to the portal and X11 captures " +
                "(they work without any group membership). A compositor shortcut bound to 'clippy --save-short' " +
                "or SIGUSR1/SIGUSR2 also always works.");
        }
        else
        {
            Console.WriteLine($"Hotkeys: evdev listening on {opened} device(s); " +
                $"{config.ShortClipHotkey} saves {config.ShortClipSeconds:F0} s, {config.LongClipHotkey} saves {config.LongClipSeconds:F0} s.");
        }
    }

    private Timer? evdevTimer;

    /// <summary>
    /// Per /dev/input/eventN: when the node was made that has been looked at, so that each device is
    /// opened once and one that takes over the number of another is noticed. Guarded by itself.
    /// </summary>
    private readonly DateTime[] evdevSeen = new DateTime[32];
    private readonly Thread?[] evdevReaders = new Thread?[32];

    /// <summary>Starts a reader for every keyboard that has appeared since the last time.</summary>
    private int OpenNewKeyboards()
    {
        var opened = 0;
        if (evdevShortCode == 0 && evdevLongCode == 0)
            return opened; // until a rebind picks keys that evdev knows
        lock (evdevSeen)
        {
            for (var i = 0; i < evdevSeen.Length && !stopped; i++)
            {
                if (evdevReaders[i] is { IsAlive: true })
                    continue; // udev renews the time of a node that stays, too
                var path = $"/dev/input/event{i}";
                if (!File.Exists(path))
                    continue; // the numbers have holes once something was unplugged
                var node = File.GetLastWriteTimeUtc(path);
                if (evdevSeen[i] == node)
                    continue;
                var fd = open(path, OReadOnly | OCloExec);
                if (fd < 0)
                    continue; // not in the input group, or the group does not have the new node yet
                evdevSeen[i] = node;
                if (!IsKeyboard(fd))
                {
                    close(fd);
                    continue; // mice, audio jacks, power buttons, sensors: not our business
                }
                opened++;
                var thread = new Thread(() => EvdevLoop(fd))
                {
                    IsBackground = true,
                    Name = $"clippy-evdev-{i}",
                };
                thread.Start();
                evdevReaders[i] = thread;
            }
        }
        return opened;
    }

    /// <summary>
    /// True when the event device is a real keyboard: EVIOCGBIT(0) must list EV_KEY, and the
    /// EVIOCGBIT(EV_KEY) bitmap must contain ordinary typing keys (A / 1 / space). Without this
    /// filter the service opens one thread per every /dev/input/event* node -- on a typical box
    /// that is 25 threads for mice, audio jacks, power buttons and lid sensors.
    /// </summary>
    private static bool IsKeyboard(int fd)
    {
        // EVIOCGBIT(ev, len) = _IOC(_IOC_READ=2, 'E', 0x20 + ev, len)
        //   = (2 << 30) | (len << 16) | ('E' << 8) | (0x20 + ev)
        const uint eviocgbitType = 0x80084520u;   // event types, 8 bytes
        const uint eviocgbitKey = 0x80064521u;    // key bitmap, 96 bytes (KEY_MAX/8 + 1)

        Span<byte> types = stackalloc byte[8];
        if (ioctl(fd, eviocgbitType, types) < 0)
        {
            Console.WriteLine($"Evdev: EVIOCGBIT(0) failed on a device (errno {Marshal.GetLastWin32Error()}).");
            return false;
        }
        if ((types[0] & (1 << 1)) == 0) // EV_KEY
            return false;

        Span<byte> keys = stackalloc byte[96];
        if (ioctl(fd, eviocgbitKey, keys) < 0)
            return false;
        // KEY_A (30), KEY_1 (2) or KEY_SPACE (57): ordinary typing keys a mouse never sends.
        return (keys[30 >> 3] & (1 << (30 & 7))) != 0
            || (keys[2 >> 3] & (1 << (2 & 7))) != 0
            || (keys[57 >> 3] & (1 << (57 & 7))) != 0;
    }

    [LibraryImport("libc", SetLastError = true)]
    private static unsafe partial int ioctl(int fd, uint request, nint argument);

    [LibraryImport("libc", SetLastError = true)]
    private static unsafe partial int ioctl(int fd, uint request, nuint argument);

    private static unsafe int ioctl(int fd, uint request, Span<byte> buffer)
    {
        fixed (byte* p = buffer)
            return ioctl(fd, request, (nint)p);
    }

    /// <summary>
    /// The evdev key codes now in force, volatile so a Rebind from the tray thread is visible to
    /// every device loop on its very next event without any lock.
    /// </summary>
    private volatile ushort evdevShortCode;
    private volatile ushort evdevLongCode;

    private void RecomputeEvdevCodes()
    {
        evdevShortCode = HotkeyCode(config.ShortClipHotkey);
        evdevLongCode = HotkeyCode(config.LongClipHotkey);
    }

    private void EvdevLoop(int fd)
    {
        ReadKeys(fd);
        close(fd); // only here: closed by somebody else, its number could be another file's by the next read
    }

    private void ReadKeys(int fd)
    {
        // input_event on linux-x64: struct timeval (2 x i64 = 16 bytes), u16 type, u16 code,
        // i32 value, 4 pad = 24 bytes. The type/code/value offsets MUST be counted from after
        // the 64-bit timeval -- reading them at the 32-bit-timeval offsets (8/10/12) parses the
        // timestamp bytes instead, and every real event is silently dropped.
        var record = new byte[24];
        while (!stopped)
        {
            // Blocking read, one thread per device, so a silent keyboard never starves the others.
            var bytes = evdev_read(fd, record, (nuint)record.Length);
            if (bytes < 24)
            {
                if (bytes == 0 || (bytes < 0 && Marshal.GetLastWin32Error() != ErrnoAgain))
                    return; // the device went away; the other triggers still work
                continue;
            }

            var type = BitConverter.ToUInt16(record, 16);
            var code = BitConverter.ToUInt16(record, 18);
            var value = BitConverter.ToInt32(record, 20);
            if (type != 1 /* EV_KEY */ || value != 1 /* key down, not autorepeat */)
                continue;

            // The codes are read per event, so a tray rebind is live on the next keypress.
            var shortCode = evdevShortCode;
            var longCode = evdevLongCode;
            if (code == shortCode && shortCode != 0)
                Dispatch(Trigger.Short, "evdev", background: true);
            else if (code == longCode && longCode != 0)
                Dispatch(Trigger.Long, "evdev", background: true);
        }
    }

    /// <summary>"F8" -> 66, "NumPad5" -> 76. Returns 0 for names that are not bindable keys.</summary>
    internal static ushort HotkeyCode(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return 0;
        var key = name.Trim().ToUpperInvariant();

        // The keypad has its own evdev block, laid out as it sits on the keyboard:
        // KP7-KP9 = 71-73, KP4-KP6 = 75-77, KP1-KP3 = 79-81, KP0 = 82.
        if (key.StartsWith("NUMPAD", StringComparison.Ordinal)
            && key.Length == "NUMPAD0".Length
            && key[^1] is >= '0' and <= '9')
        {
            return key[^1] switch
            {
                '0' => 82,
                '1' => 79,
                '2' => 80,
                '3' => 81,
                '4' => 75,
                '5' => 76,
                '6' => 77,
                '7' => 71,
                '8' => 72,
                _ => 73,
            };
        }

        if (!key.StartsWith('F') || !int.TryParse(key[1..], out var number))
            return 0;
        return number switch
        {
            >= 1 and <= 10 => (ushort)(58 + number), // KEY_F1 = 59
            11 => 87,
            12 => 88,
            >= 13 and <= 24 => (ushort)(170 + number), // KEY_F13 = 183
            _ => 0,
        };
    }

    // --- X11 global grabs (libX11.so.6): XGrabKey on the root window ---

    /// <summary>
    /// On a plain X11 session XGrabKey IS the global-shortcut mechanism; through XWayland on KDE
    /// Plasma, KWin honours grabs from XWayland clients (it implements
    /// zwp_xwayland_keyboard_grab_v1), so the same code works there. Either way it needs no
    /// privileges: any process with a DISPLAY connection can grab a free key, which is what makes
    /// the hotkeys work right after "./Clippy" with no install script and no group membership.
    ///
    /// Every Xlib call happens on the ONE X11 thread -- no XInitThreads dance: the event loop
    /// waits in poll() with a timeout, so a regrab flag set by Rebind is picked up within ~200 ms.
    /// </summary>
    private nint xDisplay;
    private Thread? x11Thread;
    private volatile bool x11RegrabPending;
    private int xShortKeycode, xLongKeycode;     // written only by the X11 thread

    // Modifier combos to grab alongside the bare key, because a grab wants the exact set: LockMask =
    // Caps Lock, Mod2Mask = Num Lock (a numpad binding needs it), Mod5Mask = Scroll Lock, in all
    // combinations, and each of them with Shift, which a player holds to run. Not with Ctrl or Alt:
    // KDE and Xfce use those with F8 and F9 themselves.
    private static readonly uint[] GrabModifierCombos =
    [
        .. from shift in new[] { 0u, ShiftMask }
           from caps in new[] { 0u, LockMask }
           from num in new[] { 0u, Mod2Mask }
           from scroll in new[] { 0u, Mod5Mask }
           select shift | caps | num | scroll,
    ];

    private const uint ShiftMask = 0x01;
    private const uint LockMask = 0x02;
    private const uint Mod2Mask = 0x10;
    private const uint Mod5Mask = 0x80;
    private const int KeyPressType = 2;
    private const int KeyReleaseType = 3;
    private const int GrabModeAsync = 1; // 0 is GrabModeSync: every key and the mouse stay frozen after the first press
    private const int PollIn = 0x001;

    /// <summary>
    /// How long a key may go without a repeat and still count as held, as on Windows. A release can be
    /// missed: while one of the keys is down the server reports the other as well, but only until the
    /// first one is up.
    /// </summary>
    private const ulong HeldKeyMs = 2500;

    // When the server last reported the key as down, 0 once it is up.
    private ulong shortKeyDownMs, longKeyDownMs;

    private void StartX11()
    {
        // X11 is the capture that comes up LAST in a boot race: XWayland (or the whole X server)
        // may not be listening yet, and DISPLAY may not have been imported into this process's
        // environment at all. A one-shot XOpenDisplay turned that race into a session-long loss
        // of the X11 grab path, so the connection attempt retries in the background until a
        // display answers; the portal and evdev captures run meanwhile, exactly as before.
        x11Thread = new Thread(X11ConnectLoop) { IsBackground = true, Name = "clippy-x11-keys" };
        x11Thread.Start();
    }

    /// <summary>
    /// Called on the thread that has found its X server gone, and that will not run on. A compositor
    /// that restarts XWayland has a new one soon.
    /// </summary>
    private void OnX11ConnectionLost()
    {
        if (Thread.CurrentThread != x11Thread || stopped)
            return;
        xDisplay = 0;
        StartX11();
    }

    /// <summary>
    /// Retries XOpenDisplay until a display answers, then runs the grab loop on this thread.
    /// libX11 being entirely absent stays the permanent verdict it always was -- no amount of
    /// retrying loads a library that is not installed -- while a missing display is retried
    /// every couple of seconds for the whole run.
    /// </summary>
    private void X11ConnectLoop()
    {
        var announced = false;
        while (!stopped)
        {
            try
            {
                xDisplay = LinuxX11.TryOpenDisplay();
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                Console.WriteLine("Hotkeys: libX11 is not available; the X11 grab capture is off (the portal and evdev still work).");
                return;
            }
            if (xDisplay != 0)
                break;

            if (!announced)
            {
                announced = true;
                Console.WriteLine("Hotkeys: no X display yet; the X11 grab capture will start when one appears (the portal and evdev still work).");
            }
            Thread.Sleep(2000);
        }

        if (stopped)
            return;
        X11Loop();
    }

    private unsafe void X11Loop()
    {
        var disp = xDisplay;
        var root = XDefaultRootWindow(disp);
        // Without this a held key looks like one that is released and pressed again and again.
        XkbSetDetectableAutoRepeat(disp, 1, out _);

        InstallGrabs(disp, root);
        Console.WriteLine($"Hotkeys: X11 grabs active on the root window ({config.ShortClipHotkey}, {config.LongClipHotkey}).");

        var fd = XConnectionNumber(disp);
        var ev = new XEvent();
        while (!stopped)
        {
            if (x11RegrabPending)
            {
                x11RegrabPending = false;
                RemoveGrabs(disp, root);
                InstallGrabs(disp, root);
                Console.WriteLine("Hotkeys: X11 grabs updated for the new key bindings.");
            }

            // The grabs above may have read a key along with their answers; the descriptor is silent then.
            if (XPending(disp) == 0)
                WaitReadable(fd, 200);

            while (!stopped && XPending(disp) > 0)
            {
                XNextEvent(disp, ref ev);
                if (ev.Type is not (KeyPressType or KeyReleaseType))
                    continue;

                // Keycode comparison, not keysym lookup: the keycode is what the grab was made
                // for, and a numpad key keeps its keycode whether or not Num Lock is on.
                if (xShortKeycode != 0 && ev.KeyCode == xShortKeycode)
                {
                    if (IsNewPress(ev, ref shortKeyDownMs))
                        Dispatch(Trigger.Short, "X11", background: true);
                }
                else if (xLongKeycode != 0 && ev.KeyCode == xLongKeycode)
                {
                    if (IsNewPress(ev, ref longKeyDownMs))
                        Dispatch(Trigger.Long, "X11", background: true);
                }
            }
        }

        XCloseDisplay(disp);
        xDisplay = 0;
    }

    /// <summary>False for a release, and for the auto-repeat of a key that is held.</summary>
    private static bool IsNewPress(in XEvent ev, ref ulong downMs)
    {
        var before = downMs;
        downMs = ev.Type == KeyPressType ? ev.TimeMs : 0;
        return downMs != 0 && (before == 0 || downMs - before > HeldKeyMs);
    }

    /// <summary>Ungrabs whatever is in force, then grabs the configured keys in all modifier combos.</summary>
    private unsafe void InstallGrabs(nint disp, nint root)
    {
        RemoveGrabs(disp, root);
        // The release of a key that is down right now goes with its grab.
        shortKeyDownMs = longKeyDownMs = 0;
        LinuxX11.TakeErrorCount();

        xShortKeycode = GrabKey(disp, root, config.ShortClipHotkey);
        xLongKeycode = GrabKey(disp, root, config.LongClipHotkey);
        XSync(disp, 0); // the refusals are answers, and have to arrive first

        var errors = LinuxX11.TakeErrorCount();
        if (errors > 0)
            Console.WriteLine($"Hotkeys: {errors} X11 grab(s) were refused -- those keys are already taken by another client; " +
                "the portal and evdev captures still cover them.");
    }

    private unsafe int GrabKey(nint disp, nint root, string keyName)
    {
        var keysym = XStringToKeysym(XKeysymName(keyName));
        if (keysym == 0)
        {
            Console.WriteLine($"Hotkeys: '{keyName}' has no X11 keysym; it is not grabbed there.");
            return 0;
        }
        var keycode = XKeysymToKeycode(disp, keysym);
        if (keycode == 0)
        {
            Console.WriteLine($"Hotkeys: '{keyName}' has no key on this keyboard; it is not grabbed there.");
            return 0;
        }

        foreach (var modifiers in GrabModifierCombos)
            XGrabKey(disp, keycode, modifiers, root, 0 /* owner events: false */, GrabModeAsync, GrabModeAsync);
        return keycode;
    }

    private unsafe void RemoveGrabs(nint disp, nint root)
    {
        foreach (var keycode in new[] { xShortKeycode, xLongKeycode })
        {
            if (keycode == 0)
                continue;
            foreach (var modifiers in GrabModifierCombos)
                XUngrabKey(disp, keycode, modifiers, root);
        }
        XFlush(disp);
    }

    /// <summary>"F8" and "NumPad5" as they are called in the config, in X11 keysym naming.</summary>
    private static string XKeysymName(string name)
    {
        var key = name.Trim();
        return key.StartsWith("NumPad", StringComparison.OrdinalIgnoreCase) && key.Length == 7 && char.IsAsciiDigit(key[6])
            ? $"KP_{key[6]}"
            : key.ToUpperInvariant();
    }

    private void RequestX11Regrab()
    {
        if (xDisplay != 0)
            x11RegrabPending = true;
    }

    private static unsafe void WaitReadable(int fd, int timeoutMs)
    {
        var pfd = new PollFd { fd = fd, events = PollIn };
        poll(&pfd, 1, timeoutMs);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd
    {
        public int fd;
        public short events;
        public short revents;
    }

    /// <summary>The XEvent union is 192 bytes; in an XKeyEvent the time sits at offset 56, the keycode at 84.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct XEvent
    {
        public fixed byte Raw[192];

        public readonly int Type
        {
            get
            {
                fixed (byte* p = Raw)
                    return *(int*)p;
            }
        }

        public readonly ulong TimeMs
        {
            get
            {
                fixed (byte* p = Raw)
                    return *(ulong*)(p + 56);
            }
        }

        public readonly int KeyCode
        {
            get
            {
                fixed (byte* p = Raw)
                    return *(int*)(p + 84);
            }
        }
    }

    [LibraryImport("libX11.so.6")]
    private static partial nint XDefaultRootWindow(nint display);

    [LibraryImport("libX11.so.6", StringMarshalling = StringMarshalling.Utf8)]
    private static partial ulong XStringToKeysym(string keysymName);

    [LibraryImport("libX11.so.6")]
    private static partial int XKeysymToKeycode(nint display, ulong keysym);

    [LibraryImport("libX11.so.6")]
    private static unsafe partial void XGrabKey(nint display, int keycode, uint modifiers, nint window,
        int ownerEvents, int pointerMode, int keyboardMode);

    [LibraryImport("libX11.so.6")]
    private static unsafe partial void XUngrabKey(nint display, int keycode, uint modifiers, nint window);

    [LibraryImport("libX11.so.6")]
    private static partial void XNextEvent(nint display, ref XEvent eventReturn);

    [LibraryImport("libX11.so.6")]
    private static partial int XPending(nint display);

    [LibraryImport("libX11.so.6")]
    private static partial void XFlush(nint display);

    [LibraryImport("libX11.so.6")]
    private static partial int XSync(nint display, int discard);

    [LibraryImport("libX11.so.6")]
    private static partial int XkbSetDetectableAutoRepeat(nint display, int detectable, out int supported);

    [LibraryImport("libX11.so.6")]
    private static partial int XConnectionNumber(nint display);

    [LibraryImport("libX11.so.6")]
    private static partial int XCloseDisplay(nint display);

    [LibraryImport("libc", SetLastError = true)]
    private static unsafe partial int poll(PollFd* fds, nuint count, int timeout);

    // --- XDG Desktop Portal org.freedesktop.portal.GlobalShortcuts: the sanctioned Wayland capture ---

    private const string PortalDestination = "org.freedesktop.portal.Desktop";
    private const string PortalPath = "/org/freedesktop/portal/desktop";
    private const string GlobalShortcutsInterface = "org.freedesktop.portal.GlobalShortcuts";
    private const string RequestInterface = "org.freedesktop.portal.Request";

    /// <summary>The shortcut ids this app binds; the Activated signal echoes them back.</summary>
    private const string PortalShortId = "clippy_save_short";
    private const string PortalLongId = "clippy_save_long";

    private LinuxDbus? portalBus;
    private string portalSender = "";
    private string portalSessionPath = "";
    private volatile bool portalRebindPending;
    private Thread? portalThread;

    internal void StartPortal()
    {
        portalThread = new Thread(PortalLoop) { IsBackground = true, Name = "clippy-portal-keys" };
        portalThread.Start();
    }

    private enum PortalAnswer
    {
        /// <summary>The bus or the portal was not there, or has no global shortcuts.</summary>
        Unavailable,
        /// <summary>The user has dismissed the dialog or left it alone. Asked again it would come up over a game.</summary>
        Declined,
        Bound,
    }

    /// <summary>
    /// Gets the shortcuts from the portal, and again after the portal was restarted, which ends them. A
    /// portal that is still waking up after a login is tried a few times. One that never has them is
    /// only tried again when it is a new one.
    /// </summary>
    private void PortalLoop()
    {
        var failures = 0;
        while (!stopped)
        {
            try
            {
                using var bus = LinuxDbus.Connect();
                portalBus = bus;
                portalSender = bus.Hello();
                portalSessionPath = "";
                portalRebindPending = false;

                var created = TryCreateSession(bus);
                // Not before: the call may just have started the portal, which is no restart.
                bus.AddMatch("type='signal',sender='org.freedesktop.DBus',interface='org.freedesktop.DBus'," +
                             $"member='NameOwnerChanged',arg0='{PortalDestination}'");
                var answer = created ? TryBindShortcuts(bus, "bind") : PortalAnswer.Unavailable;
                if (answer == PortalAnswer.Declined)
                    return; // X11 and evdev remain active

                if (answer == PortalAnswer.Bound)
                {
                    Console.WriteLine($"Hotkeys: GlobalShortcuts portal session bound ({config.ShortClipHotkey}, {config.LongClipHotkey}). " +
                        "Plasma will show these keys under the app's Global Shortcuts.");
                }
                if (answer == PortalAnswer.Bound || failures >= 5)
                {
                    ServePortal(bus);
                    failures = 0;
                }
            }
            catch (Exception ex) when (ex is IOException or TimeoutException)
            {
                if (!stopped && failures == 0)
                    Console.WriteLine($"Hotkeys: no session bus for the GlobalShortcuts portal ({ex.Message}); X11 and evdev still work.");
            }
            finally
            {
                portalBus = null;
            }
            if (!stopped)
                Thread.Sleep(Math.Min(60_000, 3000 << Math.Min(failures++, 5)));
        }
    }

    /// <summary>Saves clips for the portal's signals until another portal process takes over.</summary>
    private void ServePortal(LinuxDbus bus)
    {
        while (!stopped)
        {
            // A rebind re-issues BindShortcuts on the SAME session: on KDE the triggers are
            // registered in kglobalaccel, so changed keys get a fresh (one-click) approval.
            if (portalRebindPending && portalSessionPath.Length > 0)
            {
                portalRebindPending = false;
                TryBindShortcuts(bus, "rebind");
            }

            try
            {
                var (member, _, body) = bus.NextSignal(500);
                var reader = new DbusReader(body);
                // Activated comes from the portal's own object and names the session in its first
                // argument. Deactivated has the same shape and the portal addresses it to us whether
                // or not we asked for it, so the member has to be checked: a key release is not a save.
                if (member == GlobalShortcutsInterface + ".Activated" && reader.ReadObjectPath() == portalSessionPath)
                {
                    var shortcutId = reader.ReadString();
                    if (shortcutId is PortalShortId or PortalLongId)
                        Dispatch(shortcutId == PortalShortId ? Trigger.Short : Trigger.Long, "portal", background: true);
                }
                else if (member == "org.freedesktop.DBus.NameOwnerChanged" && reader.ReadString() == PortalDestination)
                {
                    reader.ReadString(); // who had the name until now
                    if (reader.ReadString().Length > 0)
                    {
                        Console.WriteLine("Hotkeys: the desktop portal was started again; asking it for the shortcuts once more.");
                        return;
                    }
                }
            }
            catch (TimeoutException)
            {
                // Nothing pressed; look at the flags again.
            }
        }
    }

    private bool TryCreateSession(LinuxDbus bus)
    {
        var token = NewPortalToken();
        var requestPath = RequestPathFor(token);
        try
        {
            // The Response can beat the method reply out of the daemon; the match rule has to be
            // in place BEFORE the call, exactly as the ScreenCast portal flow does it.
            bus.AddMatch($"type='signal',sender='{PortalDestination}',path='{requestPath}'," +
                         $"interface='{RequestInterface}',member='Response'");

            var reply = bus.Call(PortalDestination, PortalPath, GlobalShortcutsInterface, "CreateSession", "a{sv}",
                w => w.WriteOptionsDict(PortalOptions(token, withSessionToken: true)), 10_000);
            var replyPath = new DbusReader(reply.Body).ReadObjectPath();

            // The reply names the REQUEST handle; the session itself is announced by the Response
            // signal's results, under "session_handle" -- the same two-step the ScreenCast portal
            // needs, for the same reason. A portal that answers CreateSession directly never
            // sends that Response, in which case the reply path IS the session handle.
            try
            {
                var (code, body) = bus.WaitForSignal(RequestInterface, requestPath, 15_000);
                var results = new DbusReader(body).ReadResponseResults();
                if (code != 0)
                {
                    Console.WriteLine($"Hotkeys: the portal CreateSession answered with response code {code}.");
                    return false;
                }
                portalSessionPath = results.TryGetValue("session_handle", out var handle) ? handle.String : replyPath;
            }
            catch (TimeoutException)
            {
                portalSessionPath = replyPath;
            }

            bus.AddMatch($"type='signal',sender='{PortalDestination}',path='{PortalPath}'," +
                         $"interface='{GlobalShortcutsInterface}',member='Activated'");
        }
        catch (Exception ex) when (ex is IOException or TimeoutException)
        {
            Console.WriteLine("Hotkeys: the GlobalShortcuts portal refused a session (" + ex.Message + "). " +
                "A portal needs to identify the running app; launching through the .desktop entry (autostart, app menu) " +
                "gives it an identity, while a bare terminal launch may not. The X11 grab and evdev captures are active.");
            return false;
        }
        return true;
    }

    /// <summary>
    /// BindShortcuts with the configured triggers. The portal may answer only after the user
    /// works through the approval dialog (KDE shows one for keys it has not seen before), so the
    /// response timeout is generous and a timeout is logged, not fatal.
    /// </summary>
    private PortalAnswer TryBindShortcuts(LinuxDbus bus, string what)
    {
        var token = NewPortalToken();
        var requestPath = RequestPathFor(token);
        try
        {
            // The Response can beat the method reply out of the daemon; the match rule has to be
            // in place BEFORE the call, exactly as the ScreenCast portal flow does it.
            bus.AddMatch($"type='signal',sender='{PortalDestination}',path='{requestPath}'," +
                         $"interface='{RequestInterface}',member='Response'");

            bus.Call(PortalDestination, PortalPath, GlobalShortcutsInterface, "BindShortcuts", "oa(sa{sv})sa{sv}",
                w =>
                {
                    w.ObjectPath(portalSessionPath);
                    WritePortalShortcuts(w);
                    w.String(""); // parent window: none
                    w.WriteOptionsDict(PortalOptions(token, withSessionToken: false));
                }, 15_000);

            var (code, body) = bus.WaitForSignal(RequestInterface, requestPath, 120_000);
            var results = new DbusReader(body).ReadResponseResults();
            if (code == 1)
            {
                Console.WriteLine($"Hotkeys: the portal shortcut {what} dialog was dismissed; the X11 and evdev captures stay active.");
                return PortalAnswer.Declined;
            }
            if (code != 0)
            {
                Console.WriteLine($"Hotkeys: the portal shortcut {what} failed with response code {code}.");
                return PortalAnswer.Declined;
            }

            // The response names the triggers actually in force (the dialog may have changed them).
            if (results.TryGetValue("shortcuts", out var value) && value.Shortcuts.Count > 0)
                foreach (var (id, props) in value.Shortcuts)
                    Console.WriteLine($"Hotkeys: portal shortcut '{id}' is bound to '{props.GetValueOrDefault("trigger")?.String ?? "?"}'.");
            return PortalAnswer.Bound;
        }
        catch (TimeoutException)
        {
            Console.WriteLine($"Hotkeys: nobody answered the portal shortcut {what} dialog; the X11 and evdev captures stay active.");
            return PortalAnswer.Declined;
        }
        catch (IOException ex)
        {
            Console.WriteLine($"Hotkeys: the portal shortcut {what} failed ({ex.Message}).");
            return PortalAnswer.Unavailable;
        }
    }

    /// <summary>The two shortcuts, with the current config as the preferred trigger.</summary>
    private void WritePortalShortcuts(DbusWriter w)
    {
        var (lengthPosition, contentStart) = w.BeginArray(8);
        void Shortcut(string id, string description, string trigger)
        {
            w.Align(8); // the (sa{sv}) struct
            w.String(id);
            w.WriteOptionsDict(new Dictionary<string, (string, Action<DbusWriter>)>
            {
                ["description"] = ("s", x => x.WriteString(description)),
                ["preferred_trigger"] = ("s", x => x.WriteString(XKeysymName(trigger))),
            });
        }
        Shortcut(PortalShortId, "Save the short clip from the instant replay", config.ShortClipHotkey);
        Shortcut(PortalLongId, "Save the long clip from the instant replay", config.LongClipHotkey);
        w.EndArray(lengthPosition, contentStart);
    }

    private static Dictionary<string, (string, Action<DbusWriter>)> PortalOptions(string token, bool withSessionToken) =>
        withSessionToken
            ? new()
            {
                ["handle_token"] = ("s", w => w.WriteString(token)),
                ["session_handle_token"] = ("s", w => w.WriteString(token)),
            }
            : new() { ["handle_token"] = ("s", w => w.WriteString(token)) };

    private string RequestPathFor(string token)
    {
        var senderEscaped = portalSender.TrimStart(':').Replace('.', '_');
        return $"/org/freedesktop/portal/desktop/request/{senderEscaped}/{token}";
    }

    private void RequestPortalRebind()
    {
        if (portalBus is not null)
            portalRebindPending = true;
    }

    /// <summary>The token names the request handle, so it must be unique per request.</summary>
    private static string NewPortalToken() =>
        $"clippy_{DateTime.UtcNow:yyyyMMddHHmmssfff}_{Environment.ProcessId}";

    private const int OReadOnly = 0;      // O_RDONLY, blocking: one thread per device waits politely
    private const int OCloExec = 0x80000;
    private const int ErrnoAgain = 11;

    [LibraryImport("libc", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int open(string path, int flags);

    [LibraryImport("libc", EntryPoint = "read", SetLastError = true)]
    private static partial nint evdev_read(int fd, byte[] buffer, nuint count);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int close(int fd);

    public void Dispose()
    {
        stopped = true;
        if (listener is not null)
        {
            try { listener.Close(); } catch (Exception) { /* already closed */ }
            foreach (var path in SocketPaths)
                try { File.Delete(path); } catch (Exception) { /* another account's */ }
        }
        foreach (var signal in signals)
            signal.Dispose();
        signals.Clear();
        evdevTimer?.Dispose();
        LinuxX11.ConnectionLost -= OnX11ConnectionLost;

        // The X11 thread owns its display end to end: it polls the stopped flag every 200 ms,
        // exits the loop and closes the display itself -- closing it here would race the thread
        // into a double close. The keyboard readers own their descriptors in the same way. The portal
        // thread's blocking wait throws the moment its bus is closed below. All of them are background
        // threads, so even a straggler cannot hold the process.
        try { portalBus?.Dispose(); } catch (Exception) { /* already gone */ }
        portalBus = null;
    }
}
#endif
