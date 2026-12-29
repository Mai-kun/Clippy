using System.Runtime.InteropServices;

namespace Clippy;

/// <summary>
/// Global hotkeys for saving a clip while recording (phase 6). F8 saves 30 s, F9 saves 3 min.
///
/// A low-level keyboard hook (WH_KEYBOARD_LL) calls back on the thread that installed it, and the
/// OS gives that callback roughly a second before it silently unhooks us. So the callback does the
/// least possible work -- map the key, write a field, signal an event -- and a DEDICATED worker
/// thread performs the export. Not a pool thread: an export takes seconds, and the pool is shared
/// with everything else in the process.
///
/// Two things are on purpose. The key always goes on to the program in front: taking F9 away from all
/// of them would be worse than a clip nobody asked for. And Shift, Ctrl or Alt make no difference,
/// because in a game one of them is often held at the very moment that is worth a clip.
///
/// While a program that runs as administrator is in front, Windows keeps the keyboard from every hook of
/// a process without those rights. The README says what to do then.
/// </summary>
public sealed class HotkeyService : IDisposable
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_KEYUP = 0x0101;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_SYSKEYUP = 0x0105;
    private const int WM_TIMER = 0x0113;

    private const uint HookRenewalMs = 60_000;

    /// <summary>
    /// How long a key may go without a repeat and still count as held. Windows waits at most a second
    /// before the first repeat, and two with the accessibility filter keys on.
    /// </summary>
    private const long HeldKeyMs = 2500;

    // Key codes and clip lengths come from config.json, not from constants, so the F8/F9 bindings
    // and the 30 s / 3 min lengths can be changed without rebuilding. A key the user did not map
    // is simply absent from the map and is ignored.
    // Replaced wholesale, never mutated in place, so the hotkey callback can read it with a single
    // volatile load on every keypress while a settings change swaps in a new map. Mutating a live
    // Dictionary from the tray thread while the hook iterates it is a data race waiting to happen.
    private Dictionary<int, double> bindings;

    private readonly Action<double, int> export;
    private readonly Func<int> generation;
    private readonly Action? pausedReply;
    private int replying;
    private readonly AutoResetEvent work = new(false);

    // The worker may still be saving the last clip when recording is paused and resumed.
    // Exchange both values together so a delayed key can never save from a different run.
    private sealed record ClipRequest(double Seconds, int Generation);
    private ClipRequest? pending;
    private Thread? worker;
    private Thread? pump;

    // When each key was last reported down, by virtual key; 0 once it is up. Touched only by the hook
    // callback, so it needs no lock. A time rather than a flag because a key-up can get lost: the hook
    // is not called on the lock screen or a UAC prompt, and a flag stuck on would leave the hotkey dead
    // for good. This way a key with no recent repeat counts as released.
    // Every key is tracked, bound or not, so Rebind cannot leave the state of a key behind.
    private readonly long[] lastDownMs = new long[256];
    private readonly ManualResetEvent hookReady = new(false);
    // The hook procedure MUST be held in a field, and this is not a style preference.
    //
    // Passing `HookProc` as a method group creates a delegate object that nothing references once
    // SetWindowsHookEx returns. The GC is then free to collect it, and Native AOT frees the native
    // thunk with it. The OS does not care: it kept the raw function pointer and calls it on the next
    // key press, so the process dies with STATUS_ACCESS_VIOLATION (0xc0000005) at a fixed offset,
    // with no managed exception, no message, and no crash log -- the handler never runs because
    // there is nothing to catch. That is exactly "pressing F9 closes the program": the key does not
    // crash anything, it merely is the first thing to reach a hook that has become a dangling
    // pointer. A JIT build hides it because the collector is less eager; only the AOT binary that
    // users download crashes.
    private HookProcDelegate? hookProc;
    private IntPtr hook = IntPtr.Zero;
    private volatile bool disposed;

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public System.Drawing.Point location;
    }

    [DllImport("user32.dll")]
    private static extern int GetMessage(out Msg msg, IntPtr hWnd, uint min, uint max);

    [DllImport("user32.dll")]
    private static extern IntPtr SetTimer(IntPtr hWnd, IntPtr id, uint elapseMs, IntPtr callback);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref Msg msg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage(ref Msg msg);

    public HotkeyService(Action<double> export, ClippyConfig config)
        : this((seconds, _) => export(seconds), config, static () => 0) { }

    internal HotkeyService(Action<double, int> export, ClippyConfig config, Func<int> generation, Action? pausedReply = null)
    {
        this.export = export;
        this.generation = generation;
        this.pausedReply = pausedReply;
        bindings = BuildBindings(config);

        Console.WriteLine("Hotkeys: " + string.Join(", ", bindings.Select(b => $"{KeyName(b.Key)} = {b.Value:F0}s")));
    }

    private static string KeyName(int vk) => vk is >= 0x60 and <= 0x69 ? $"NumPad{vk - 0x60}" : $"F{vk - 0x70 + 1}";

    /// <summary>
    /// Re-reads the hotkey bindings from the config and swaps them in.
    ///
    /// Live rather than next-session because the hook consults this map on every keypress: there is
    /// nothing to re-register, so a new binding works on the very next key and the old one stops
    /// immediately. That is the one setting that can change without a restart.
    /// </summary>
    public void Rebind(ClippyConfig config)
    {
        Volatile.Write(ref bindings, BuildBindings(config));
        Console.WriteLine("Hotkeys: " + string.Join(", ",
            Volatile.Read(ref bindings).Select(b => $"{KeyName(b.Key)} = {b.Value:F0}s")));
    }

    private static Dictionary<int, double> BuildBindings(ClippyConfig config)
    {
        var map = new Dictionary<int, double>();
        if (ClippyConfig.TryParseHotkey(config.ShortClipHotkey, out var shortVk))
            map[shortVk] = config.ShortClipSeconds;

        // One key cannot mean two lengths, so the second binding is dropped with a warning.
        if (ClippyConfig.TryParseHotkey(config.LongClipHotkey, out var longVk) && !map.TryAdd(longVk, config.LongClipSeconds))
        {
            Console.WriteLine($"Hotkeys: {config.ShortClipHotkey} is bound to both clip lengths; " +
                "only the short clip will be saved.");
        }

        return map;
    }

    /// <summary>The export thread on its own, without the system-wide hook; a test drives the keys itself.</summary>
    internal void StartWorker()
    {
        worker = new Thread(WorkerLoop)
        {
            IsBackground = true,
            Name = "clippy-export",
        };
        worker.Start();
    }

    public void Start()
    {
        StartWorker();

        // The hook MUST be installed on a thread that pumps messages. A low-level hook procedure is
        // invoked by posting a message to the installing thread; the capture thread is parked in
        // stopped.Wait() and pumps nothing, so the hook silently receives nothing and every key
        // looks dead. That is exactly what we saw: SendInput of F9 produced no export at all.
        pump = new Thread(HookThread)
        {
            IsBackground = true,
            Name = "clippy-hotkey",
        };
        pump.Start();
        hookReady.WaitOne(TimeSpan.FromSeconds(5));
    }

    private void HookThread()
    {
        hookReady.Reset();
        // Stored in the field so it stays alive for as long as the OS holds the pointer.
        hookProc = HookProc;
        var error = InstallHook(hookProc);
        hookReady.Set();

        if (error != 0)
        {
            UpdateService.LogDiagnostic($"Hotkeys: Windows refused the keyboard hook (error {error}). Trying again every minute.");
            NotificationCenter.HotkeysOff();
        }

        // Windows drops a hook that answered too slowly, on a machine out of breath for a moment, and
        // tells nobody: the keys would be dead until the next start. There is no way to ask, so the hook
        // is simply set again.
        SetTimer(IntPtr.Zero, 0, HookRenewalMs, IntPtr.Zero);

        // Standard message pump. Without it the hook callback is never invoked.
        while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0 && !disposed)
        {
            if (msg.message == WM_TIMER)
                InstallHook(hookProc);

            TranslateMessage(ref msg);
            DispatchMessage(ref msg);
        }
    }

    /// <summary>
    /// Sets the hook, in place of the one there may be. The new one comes first, so that no key falls in
    /// between; a key that both of them see is a repeat to <see cref="OnKey"/>. Returns the Windows error, or 0.
    /// </summary>
    private int InstallHook(HookProcDelegate procedure)
    {
        var installed = SetWindowsHookEx(WH_KEYBOARD_LL, procedure, GetModuleHandle(null), 0);
        if (installed == IntPtr.Zero)
            return Marshal.GetLastWin32Error();

        if (hook != IntPtr.Zero)
            UnhookWindowsHookEx(hook);
        hook = installed;
        return 0;
    }

    private void WorkerLoop()
    {
        while (true)
        {
            work.WaitOne();

            // Read the pending value ONCE and clear it, so a second press during an export is not
            // lost -- it simply overwrites and runs as soon as this one finishes.
            var request = Interlocked.Exchange(ref pending, null);
            if (request is null)
                continue;

            // Only the failure is logged: a failure here used to end the process with nothing on
            // screen. A normal export already leaves its "Export:" line in update.log.
            UpdateService.ExportSlot.Wait();
            try
            {
                export(request.Seconds, request.Generation);
            }
            catch (Exception ex)
            {
                CrashLog.Write($"hotkey: export threw {ex.GetType().FullName}: {ex.Message}\n{ex.StackTrace}");
            }
            finally
            {
                UpdateService.ExportSlot.Release();
            }
        }
    }

    /// <summary>
    /// One keyboard event. Holding a key makes Windows send key-down about thirty times a second, and
    /// only the first of them is a press. This is the hook callback, so it stays trivial.
    /// </summary>
    internal void OnKey(int message, int vk, long nowMs)
    {
        if ((uint)vk >= (uint)lastDownMs.Length)
            return;

        if (message is WM_KEYUP or WM_SYSKEYUP)
        {
            lastDownMs[vk] = 0;
            return;
        }

        if (message is not (WM_KEYDOWN or WM_SYSKEYDOWN))
            return;

        var last = lastDownMs[vk];
        lastDownMs[vk] = nowMs;
        if (last != 0 && nowMs - last < HeldKeyMs)
            return;

        // One load, then a read: the map reference is swapped by Rebind, never mutated.
        if (Volatile.Read(ref bindings).TryGetValue(vk, out var seconds))
            Request(seconds);
    }

    /// <summary>Has a clip of this length saved on the export thread, as a key press does. Returns at once.</summary>
    public void Request(double seconds)
    {
        var observed = generation();
        if ((observed & 1) != 0 && pausedReply is not null)
        {
            // A stalled export must not delay feedback. Never block the keyboard hook.
            if (Interlocked.Exchange(ref replying, 1) == 0)
                _ = Task.Run(() =>
                {
                    try { if (generation() == observed) pausedReply(); }
                    finally { Volatile.Write(ref replying, 0); }
                });
            return;
        }
        Interlocked.Exchange(ref pending, new ClipRequest(seconds, observed));
        work.Set();
    }

    /// <summary>
    /// The virtual key of a key event, with the digits of the keypad always as NumPad0 to NumPad9. With
    /// Num Lock off, or Shift held, Windows calls them Insert, End, Left and so on. Their scan codes do not
    /// change, and the real Insert and arrow keys have the same ones but with the extended flag.
    /// </summary>
    internal static int KeyOf(int vk, int scanCode, int flags)
    {
        // Text that a program types comes as VK_PACKET with the character in place of the scan code, and a
        // capital L would be NumPad5.
        const int extended = 1, packet = 0xE7;
        if ((flags & extended) != 0 || vk == packet)
            return vk;

        return scanCode switch
        {
            >= 0x47 and <= 0x49 => 0x67 + (scanCode - 0x47), // 7 8 9
            >= 0x4B and <= 0x4D => 0x64 + (scanCode - 0x4B), // 4 5 6
            >= 0x4F and <= 0x51 => 0x61 + (scanCode - 0x4F), // 1 2 3
            0x52 => 0x60,                                    // 0
            _ => vk,
        };
    }

    private IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            // KBDLLHOOKSTRUCT starts with the virtual key, the scan code and the flags.
            if (code >= 0)
            {
                var vk = KeyOf(Marshal.ReadInt32(lParam), Marshal.ReadInt32(lParam, 4), Marshal.ReadInt32(lParam, 8));
                OnKey(wParam.ToInt32(), vk, Environment.TickCount64);
            }
        }
        catch (Exception ex)
        {
            // This runs inside a native callback: anything thrown here unwinds straight through the
            // OS message pump and takes the process with it, so it is caught and logged instead.
            CrashLog.Write($"hotkey hook threw {ex.GetType().FullName}: {ex.Message}");
        }

        return CallNextHookEx(hook, code, wParam, lParam);
    }

    public void Dispose()
    {
        disposed = true;
        if (hook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(hook);
            hook = IntPtr.Zero;
        }

        work.Dispose();
    }

    private delegate IntPtr HookProcDelegate(int code, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, HookProcDelegate lpfn, IntPtr hMod, uint threadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);
}
