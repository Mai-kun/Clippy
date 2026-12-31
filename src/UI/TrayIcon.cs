using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Clippy;

/// <summary>
/// A system-tray icon with a right-click menu, built on raw Win32.
///
/// ponytail: Windows Forms would have given all of this in twenty lines, but it drags the whole
/// WinForms stack into a NativeAOT build that currently has none. Shell_NotifyIcon and a hidden
/// window are a few hundred bytes of interop and keep the binary AOT-clean, which is the point of
/// doing it this way.
///
/// The window is top-level but never shown (see <see cref="Pump"/> for why it is not message-only).
/// It lives on its own thread with its own message pump, because the capture thread is parked in a
/// wait and pumps nothing.
/// </summary>
public sealed partial class TrayIcon : IDisposable
{
    private const int WM_DESTROY = 0x0002;
    private const int WM_NULL = 0x0000;
    private const int WM_CLOSE = 0x0010;
    private const int WM_ENDSESSION = 0x0016;
    private const int WM_DISPLAYCHANGE = 0x007E;
    private const int WM_POWERBROADCAST = 0x0218;
    private const int WM_DEVICECHANGE = 0x0219;
    private const int DBT_DEVNODES_CHANGED = 7;
    private const int PBT_APMSUSPEND = 4;
    private const int PBT_APMRESUMEAUTOMATIC = 0x12;
    private const int WM_TRAY = 0x8000 + 1;
    private const int WM_TIP = 0x8000 + 2;
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_CONTEXTMENU = 0x007B;

    private const int NIM_ADD = 0x00000000;
    private const int NIM_DELETE = 0x00000002;
    private const int NIM_MODIFY = 0x00000001;
    private const int NIF_MESSAGE = 0x00000001;
    private const int NIF_ICON = 0x00000002;
    private const int NIF_TIP = 0x00000004;
    private const int NIF_INFO = 0x00000010;
    private const int NIIF_INFO = 0x00000001;

    /// <summary>
    /// Suppresses the toast's default "ding". Without this, Windows plays its own notification sound
    /// layered on top of Clippy's clip-saved sound, so the user hears two tones at once. We always
    /// want only our own (or the custom) sound, so this flag is OR'd into every info balloon.
    /// </summary>
    private const int NIIF_NOSOUND = 0x00000010;

    /// <summary>Identifies our one icon. Shell_NotifyIcon matches on (hWnd, uID), so a NIM_MODIFY
    /// aimed at a notification has to repeat the same pair NIM_ADD used or it silently no-ops.</summary>
    private const uint IconId = 1;

    private const uint MF_STRING = 0x00000000;
    private const uint MF_SEPARATOR = 0x00000800;
    private const uint MF_POPUP = 0x00000010;
    private const uint MF_CHECKED = 0x00000008;
    private const uint MF_GRAYED = 0x00000001;
    private const uint TPM_RIGHTBUTTON = 0x0002;
    private const uint TPM_NOANIMATION = 0x4000;
    private const uint TPM_RETURNCMD = 0x0100;

    private const uint IDC_OPEN_FOLDER = 1001;
    private const uint IDC_OPEN_CONFIG = 1002;
    private const uint IDC_OPEN_LOGS = 1003;
    private const uint IDC_CHECK_UPDATES = 1005;
    private const uint IDC_EXIT = 1004;
    private const uint IDC_RESTART = 1006;
    private const uint IDC_OPEN_LAST_CLIP = 1007;
    private const uint IDC_SAVE_SHORT = 1009;
    private const uint IDC_SAVE_LONG = 1010;
    private const uint IDC_STATUS = 1011;
    private const uint IDC_PAUSE = 1012;
    private const uint IDC_RESUME = 1014;
    private const uint IDC_DIAGNOSTICS = 1013;

    // One id per selectable value across the settings submenus. They are grouped by hundreds so a
    // mis-numbered id lands in an obvious neighbourhood rather than silently colliding with an
    // unrelated action.
    /// <summary>Plus the index in <see cref="TraySettings.ShortClips"/>.</summary>
    private const uint ShortClipIdBase = 1101;
    /// <summary>Plus the index in <see cref="TraySettings.LongClips"/>.</summary>
    private const uint LongClipIdBase = 1201;
    /// <summary>Plus the index in <see cref="TraySettings.BitratesMbps"/>.</summary>
    private const uint BitrateIdBase = 1300;
    private const uint PresetIdBase = 2000;
    private const uint ResolutionIdBase = 2100;
    private const uint FrameRateIdBase = 2200;
    private const uint IDC_ENCODER_DIRECT = 1403;
    private const uint IDC_PICK_FOLDER = 1601;
    /// <summary>Plus the index in <see cref="ClippyConfig.SupportedClipLimitsGB"/>.</summary>
    private const uint LimitIdBase = 1610;

    // The audio-device submenu gets its own id block, far from every setting above: 5000 is
    // "Default (System)" and each enumerated render endpoint takes the next id. A machine with more
    // than 99 output devices keeps the first 99, which no real system has.
    private const uint IDC_AUDIO_DEFAULT = 5000;
    private const uint AudioDeviceIdBase = 5001;
    private const int MaxAudioDevices = 99;

    // The microphones, with the ids they have in the Linux menu.
    private const uint IDC_MIC_ENABLED = 1701;
    private const uint IDC_MIC_DEFAULT = 1702;
    private const uint IDC_IGNORE_DISCORD = 1703;
    private const uint MicDeviceIdBase = 5101;
    private const uint IDC_PRIMARY_MONITOR = 6000;
    private const uint MonitorIdBase = 6001;
    private const uint IDC_MISSING_MONITOR = 6300;
    private const uint IDC_ENCODER_NVENC = 1401;
    private const uint IDC_ENCODER_X264 = 1402;
    private const uint IDC_CODEC_HEVC = 1404;
    private const uint IDC_CODEC_H264 = 1405;
    // The three notification styles, one id each. 15xx so they group with the other single-choice
    // settings (1600s is the folder/quota block right below).
    private const uint IDC_NOTIFY_OVERLAY = 1501;
    private const uint IDC_NOTIFY_TOAST = 1502;
    private const uint IDC_NOTIFY_NONE = 1503;
    private const uint IDC_NOTIFY_SOUND = 1504;
    // Two contiguous command-id ranges, one per clip, over the one table of keys: the id is the range's
    // base plus the index in TraySettings.Hotkeys. Adding a key is then a new table row and nothing else,
    // and the menu and the handler cannot disagree about what a command means.
    private const uint HotkeyShortBase = 3000;
    private const uint HotkeyLongBase = 4000;

    private const int IDI_APPLICATION = 32512;

    /// <summary>
    /// NOTIFYICONDATAW, blittable.
    ///
    /// The string fields MUST be fixed char buffers, not [MarshalAs(ByValTStr)] string. In managed
    /// memory a ByValTStr field is an 8-byte OBJECT REFERENCE, so handing Windows a raw pointer to
    /// such a struct makes it read managed references where it expects inline UTF-16, and
    /// Shell_NotifyIcon fails with an opaque E_FAIL. These fixed buffers make the struct genuinely
    /// blittable, so it can live on the stack with no GC involvement at all.
    /// </summary>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private unsafe struct NotifyIconData
    {
        public uint cbSize;
        public nint hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public nint hIcon;
        public fixed char szTip[128];
        public uint dwState;
        public uint dwStateMask;
        public fixed char szInfo[256];
        public uint uTimeoutOrVersion;
        public fixed char szInfoTitle[64];
        public uint dwInfoFlags;
        public Guid guidItem;
        public nint hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Point
    {
        public int x;
        public int y;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WindowClassEx
    {
        public int cbSize;
        public int style;
        public nint lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public nint hInstance;
        public nint hIcon;
        public nint hCursor;
        public nint hbrBackground;
        // LPCWSTR, i.e. a pointer -- NOT an inline buffer. Declaring these as ByValTStr makes the
        // struct 400 bytes instead of 80, and RegisterClassEx then fails with ERROR_INVALID_PARAMETER.
        public nint lpszMenuName;
        public nint lpszClassName;
        public nint hIconSm;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Msg
    {
        public nint hwnd;
        public int message;
        public nint wParam;
        public nint lParam;
        public uint time;
        public Point pt;
    }

    // The struct arguments go across as raw pointers, not as `ref`. The source generator cannot
    // marshal a ByValTStr struct by reference (SYSLIB1051), but these structs are blittable
    // (fixed-size string buffers, no references), so a pointer to the pinned local is correct and
    // is what the marshalled signature would have produced anyway.
    [LibraryImport("shell32.dll", EntryPoint = "Shell_NotifyIconW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static unsafe partial int Shell_NotifyIcon(int message, void* data);

    [LibraryImport("user32.dll", EntryPoint = "RegisterClassExW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static unsafe partial ushort RegisterClassEx(void* windowClass);

    [LibraryImport("user32.dll", EntryPoint = "CreateWindowExW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial nint CreateWindowEx(
        int extendedStyle, string className, string windowName, int style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);

    [LibraryImport("user32.dll", EntryPoint = "RegisterWindowMessageW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegisterWindowMessage(string name);

    [LibraryImport("user32.dll", EntryPoint = "ChangeWindowMessageFilterEx")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ChangeWindowMessageFilterEx(nint hWnd, uint message, uint action, nint filterStatus);

    [LibraryImport("user32.dll", EntryPoint = "FindWindowW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint FindWindow(string className, string? windowName);

    [LibraryImport("user32.dll", EntryPoint = "DefWindowProcW")]
    private static partial nint DefWindowProc(nint hWnd, int message, nint wParam, nint lParam);

    [LibraryImport("user32.dll", EntryPoint = "DestroyWindow")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyWindow(nint hWnd);

    [LibraryImport("user32.dll", EntryPoint = "PostMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostMessage(nint hWnd, int message, nint wParam, nint lParam);

    [LibraryImport("user32.dll", EntryPoint = "GetMessageW")]
    private static partial int GetMessage(out Msg message, nint hWnd, uint min, uint max);

    [LibraryImport("user32.dll", EntryPoint = "TranslateMessage")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TranslateMessage(ref Msg message);

    [LibraryImport("user32.dll", EntryPoint = "DispatchMessageW")]
    private static partial nint DispatchMessage(ref Msg message);

    [LibraryImport("user32.dll", EntryPoint = "PostQuitMessage")]
    private static partial void PostQuitMessage(int code);

    // The name is a resource id passed as a pointer, not a string: system icons are MAKEINTRESOURCE.
    [LibraryImport("user32.dll", EntryPoint = "LoadIconW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint LoadIcon(nint instance, nint name);

    // Extracts the icon embedded in an executable, by path, handing back the 32x32 and the 16x16
    // in one call. This is how the tray picks up whatever ApplicationIcon put in the csproj, so the
    // taskbar, the Alt-Tab entry, the Explorer icon and the tray all show the same artwork instead
    // of drifting apart.
    //
    // ExtractIconEx rather than ExtractIconW because this icon is a size set, not a single image.
    // ExtractIconW can only ever return the largest one, and the tray draws about 16 logical pixels,
    // so the shell would scale 128x128 down on every single repaint and it looks soft.
    [LibraryImport("shell32.dll", EntryPoint = "ExtractIconExW", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ExtractIconEx(string exePath, int iconIndex, out nint large, out nint small, uint count);

    // Only used to pick between the 16x16 and the 32x32 image, never for layout. GetDpiForSystem
    // arrived in Windows 10 1607, well below the 1803 floor that Windows Graphics Capture and the
    // NVENC bridge already impose, so there is no older machine to fall back on.
    [LibraryImport("user32.dll", EntryPoint = "GetDpiForSystem")]
    private static partial uint GetDpiForSystem();

    /// <summary>
    /// Fills the icon handle of the notification data, or falls back to the system icon.
    /// </summary>
    /// <remarks>
    /// NOTIFYICONDATA has one hIcon slot and no small-icon field -- hIconSm belongs to WNDCLASSEX,
    /// not here -- so the size has to be chosen before handing it over rather than left to the shell.
    /// The tray is roughly 16 logical pixels tall, which makes the 16x16 image the right one at
    /// 100% and 150%; only from 200% up does the tray have pixels for the 32x32 to earn.
    /// <para>
    /// The handle is deliberately never destroyed. The shell does not own icons returned by
    /// ExtractIconEx and never frees them, and it has to stay valid for as long as the tray icon
    /// exists; leaking two handles in a process that may run for days is cheaper than handing the
    /// shell a freed icon.
    /// </para>
    /// </remarks>
    private static void LoadApplicationIcons(ref NotifyIconData nid)
    {
        var path = Environment.ProcessPath;
        if (!string.IsNullOrEmpty(path) &&
            ExtractIconEx(path, 0, out var large, out var small, 1) && large != 0)
        {
            // 100% and 150% -> the 16x16, drawn verbatim. 200% and up -> the 32x32, which is the
            // only one of the two with enough pixels for the tray to draw at that size.
            nid.hIcon = small != 0 && GetDpiForSystem() <= 144 ? small : large;
            return;
        }

        Console.WriteLine($"Tray: no embedded icon found in {path ?? "(unknown path)"}, using the system one.");
        nid.hIcon = LoadIcon(0, new nint(IDI_APPLICATION));
    }

    [LibraryImport("user32.dll", EntryPoint = "CreatePopupMenu")]
    private static partial nint CreatePopupMenu();

    [LibraryImport("user32.dll", EntryPoint = "AppendMenuW", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AppendMenu(nint menu, uint flags, nuint item, string text);

    // TrackPopupMenuEx is used instead of TrackPopupMenu so the "Ex" dismissal rules apply: with a
    // top-level owner window the menu closes on the next click anywhere, instead of hanging on screen.
    [LibraryImport("user32.dll", EntryPoint = "TrackPopupMenuEx", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int TrackPopupMenuEx(
        nint menu, uint flags, int x, int y, nint hWnd, nint rect);

    [LibraryImport("user32.dll", EntryPoint = "DestroyMenu")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyMenu(nint menu);

    [LibraryImport("user32.dll", EntryPoint = "SetForegroundWindow")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(nint hWnd);

    [LibraryImport("user32.dll", EntryPoint = "MessageBoxW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int MessageBox(nint owner, string text, string caption, uint type);

    [LibraryImport("user32.dll", EntryPoint = "GetCursorPos")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetCursorPos(out Point point);

    [LibraryImport("kernel32.dll", EntryPoint = "GetModuleHandleW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint GetModuleHandle(string? name);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate nint WndProcDelegate(nint hWnd, int message, nint wParam, nint lParam);

    // Kept in a static field for the lifetime of the process: if the GC collected the delegate while
    // the window still exists, the shell's clicks would land in freed memory.
    private static WndProcDelegate? wndProc;

    private readonly ClippyConfig config;

    internal Func<RecordingStatus>? recordingStatus;
    internal Action<bool>? setPaused;
    internal Action<bool>? setSuspended;
    internal Action? displayChanged;
    internal Action? monitorSelected;
    private WindowsDisplay[] monitors = [];
    private bool menuOpen;

    /// <summary>Set by ScreenCapture.RunVideo so a pick from the Audio Device menu retargets the
    /// live loopback, not just the config file. Invoked with the endpoint's ID.</summary>
    public Action<string>? switchAudioDevice;

    /// <summary>Set beside it: puts IgnoreDiscord and the microphone settings of the config into force.</summary>
    public Action? applyAudioSettings;

    /// <summary>The render endpoints drawn in the Audio Device submenu, rebuilt on every menu open.
    /// The returned menu ids index into this same list, so a device unplugged after the menu was
    /// drawn still resolves to the row the user actually saw.</summary>
    private List<(string Id, string Name)> audioDevices = [];

    /// <summary>The same for the Microphone submenu.</summary>
    private List<(string Id, string Name)> microphones = [];
    private readonly Action onExit;
    private readonly string activeStorage;
    private readonly bool activeSeparate;
    private readonly (VideoQuality Quality, string Codec, string Encoder) startupVideo;
    private readonly Func<string> outputFolder;
    private Thread? thread;
    private nint window;
    private volatile bool disposed;

    /// <summary>The tooltip. A new Explorer is told the current one together with the icon.</summary>
    private volatile string tip = "Clippy - starting";

    /// <summary>True while <see cref="Ask"/> waits; only the tray thread looks at it.</summary>
    private bool asking;

    /// <summary>
    /// The message Explorer broadcasts once its taskbar exists. A new Explorer knows nothing of the
    /// icons the old one showed, so every owner has to add its icon again when this arrives.
    /// </summary>
    private int taskbarCreated;

    /// <summary>True only once Shell_NotifyIcon(NIM_ADD) succeeded, so notifications are only
    /// sent when there is an icon to deliver them through.</summary>
    public volatile bool iconAdded;

    // Start() returns as soon as the thread begins, but the icon only exists once NIM_ADD has
    // returned. Without this gate callers would read iconAdded before the tray thread set it.
    private readonly ManualResetEventSlim iconSettled = new(false);

    public TrayIcon(ClippyConfig config, Func<string> outputFolder, Action onExit)
    {
        this.config = config;
        activeStorage = config.BufferStorageMode;
        activeSeparate = config.SeparateAudioTracks;
        startupVideo = (VideoQuality.From(config), config.VideoCodec, config.VideoEncoder);
        this.outputFolder = outputFolder;
        this.onExit = onExit;
    }

    /// <summary>
    /// Creates the icon on its own thread and waits until the shell has accepted it (or refused).
    /// The wait is what makes iconAdded meaningful to the caller.
    /// </summary>
    public bool Start()
    {
        thread = new Thread(Pump)
        {
            IsBackground = true,
            Name = "clippy-tray",
        };
        thread.Start();
        iconSettled.Wait(TimeSpan.FromSeconds(5));

        // The config is read before there is anything on screen to complain with; this is the first
        // moment a mistake in it can be shown rather than only logged.
        if (config.Problem is { } problem)
            ShowNotification("Clippy settings", problem);

        return iconAdded;
    }

    /// <summary>
    /// Shows a native Windows notification balloon through the existing tray icon.
    ///
    /// This is the same mechanism the shell draws its own toasts with, so it costs nothing while the
    /// process is idle: one Shell_NotifyIcon call, no extra window, no message loop of our own.
    /// It targets the (hWnd, uID) pair that NIM_ADD established -- a notification aimed at any other
    /// pair is accepted and then silently dropped, which looks exactly like the feature being broken.
    ///
    /// Callers must tolerate this failing (it will, if there is no tray in this session), so it only
    /// ever logs.
    /// </summary>
    public unsafe void ShowNotification(string title, string message)
    {
        if (!iconAdded || window == 0)
            return;

        // Only NIF_INFO: with the other flags set, NIM_MODIFY rewrites the tip and the icon as well,
        // which is not what this call is for.
        var nid = IconData(NIF_INFO);
        // NIIF_INFO shows the info balloon; NIIF_NOSOUND silences Windows' own notification chime so
        // it does not play on top of Clippy's clip-saved sound (see NIIF_NOSOUND).
        nid.dwInfoFlags = NIIF_INFO | NIIF_NOSOUND;

        // CopyTo stops at the NUL but throws if the text is longer than the fixed buffer, so the
        // length is clamped first. Windows truncates a balloon silently otherwise, and a notification
        // that silently loses its filename is worse than one that admits it was cut.
        var titleSpan = AsSpan(title, 64);
        var messageSpan = AsSpan(message, 256);
        titleSpan.CopyTo(MemoryMarshal.CreateSpan(ref nid.szInfoTitle[0], 64));
        messageSpan.CopyTo(MemoryMarshal.CreateSpan(ref nid.szInfo[0], 256));

        if (Shell_NotifyIcon(NIM_MODIFY, &nid) == 0)
        {
            Console.WriteLine($"Tray: notification failed (error {Marshal.GetLastWin32Error()}). " +
                "Windows may be suppressing notifications for this app.");
        }
    }

    /// <summary>
    /// Changes what the icon says when the mouse rests on it. Returns at once, whatever the state of
    /// Explorer: the tray thread is the one that talks to it.
    /// </summary>
    public void SetTip(string text)
    {
        if (text == tip)
            return;
        tip = text;
        PostMessage(window, WM_TIP, 0, 0);
    }

    /// <summary>What Windows needs to know to find the icon, and the tooltip if the flags ask for it.</summary>
    private unsafe NotifyIconData IconData(int flags)
    {
        NotifyIconData nid = default;
        nid.cbSize = (uint)sizeof(NotifyIconData);
        nid.hWnd = window;
        nid.uID = IconId;
        nid.uFlags = (uint)flags;
        if ((flags & NIF_TIP) != 0)
            AsSpan(tip, 128).CopyTo(MemoryMarshal.CreateSpan(ref nid.szTip[0], 128));
        return nid;
    }

    /// <summary>Clamps to the fixed buffer's capacity, reserving room for the terminating NUL.</summary>
    private static ReadOnlySpan<char> AsSpan(string text, int capacity) =>
        text.AsSpan(0, Math.Min(text.Length, capacity - 1));

    private unsafe void Pump()
    {
        wndProc = WndProc;
        // A local is pinned for the duration of the call, so the pointer handed to Windows stays
        // valid until RegisterClassEx returns.
        var className = "ClippyTrayWindow";
        var windowClass = new WindowClassEx
        {
            cbSize = Marshal.SizeOf<WindowClassEx>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(wndProc),
            hInstance = GetModuleHandle(null),
            lpszClassName = Marshal.StringToHGlobalUni(className),
        };

        var registered = RegisterClassEx(Unsafe.AsPointer(ref windowClass));
        Marshal.FreeHGlobal(windowClass.lpszClassName);
        if (registered == 0)
        {
            Console.WriteLine($"Tray: RegisterClassEx failed (error {Marshal.GetLastWin32Error()}), " +
                "continuing without a tray icon.");
            iconSettled.Set();
            return;
        }

        // A plain TOP-LEVEL window, deliberately not HWND_MESSAGE. A message-only window cannot own a
        // tray icon properly: SetForegroundWindow does nothing for it, so TrackPopupMenuEx cannot
        // dismiss the menu and it sticks on screen until something else is clicked. It also gets no
        // broadcasts, TaskbarCreated among them. hWndParent is therefore IntPtr.Zero.
        //
        // WS_EX_TOOLWINDOW keeps it out of Alt+Tab, and dwStyle stays 0 (no WS_VISIBLE), so the
        // window is never drawn anywhere -- it exists only to own the icon and pump messages.
        const int WS_EX_TOOLWINDOW = 0x00000080;
        window = CreateWindowEx(
            WS_EX_TOOLWINDOW, className, "ClippyTrayWindow", 0,
            0, 0, 0, 0, 0, 0, windowClass.hInstance, 0);
        if (window == 0)
        {
            Console.WriteLine($"Tray: could not create the tray window (error " +
                $"{Marshal.GetLastWin32Error()}), continuing without an icon.");
            iconSettled.Set();
            return;
        }

        taskbarCreated = RegisterWindowMessage("TaskbarCreated");
        // Explorer runs unelevated. When Clippy does not, Windows drops the message on the way unless
        // it is let through explicitly.
        const uint MSGFLT_ALLOW = 1;
        ChangeWindowMessageFilterEx(window, (uint)taskbarCreated, MSGFLT_ALLOW, 0);

        iconAdded = AddIcon();
        if (iconAdded)
            Console.WriteLine("Tray: icon added. Right-click for the menu, double-click to open the clips folder.");

        // Only now is the outcome known, so release the caller.
        iconSettled.Set();

        // Pumped even without an icon: started at logon, this can be here before the taskbar is, and
        // the message that announces it needs somebody to receive it.
        while (GetMessage(out var message, 0, 0, 0) > 0)
        {
            TranslateMessage(ref message);
            DispatchMessage(ref message);
        }
    }

    /// <summary>Puts the icon into the taskbar. False, with the reason logged, when there is nowhere to put it.</summary>
    private unsafe bool AddIcon()
    {
        // The struct lives on the STACK. It is blittable, so there is no GC reference in it and
        // nothing to pin -- &nid is a real address that stays put for the duration of the call.
        var nid = IconData(NIF_MESSAGE | NIF_ICON | NIF_TIP);
        nid.uCallbackMessage = WM_TRAY;

        // The icon embedded in this executable. Replaces IDI_APPLICATION, which put the generic window
        // glyph in the tray no matter what the exe carried. The size is picked here rather than left
        // to the shell, because a single hIcon scaled down from 128x128 to the tray's 16 pixels is
        // what makes a tray icon look soft.
        LoadApplicationIcons(ref nid);

        // If the taskbar itself is missing, this process is on a window station with no shell and no
        // icon can ever appear. Saying so is far more useful than "E_FAIL".
        var taskbar = FindWindow("Shell_TrayWnd", null);
        if (taskbar == 0)
        {
            Console.WriteLine("Tray: no 'Shell_TrayWnd' found -- this session has no taskbar, so no " +
                "tray icon can be created. The icon works when launched in a normal desktop session.");
            return false;
        }

        // Adding fails when the icon is already there, which is an ordinary case: Windows 10 sends
        // TaskbarCreated on a DPI change of the primary display too, with every icon still in place.
        // Updating it then is exactly right, since the new DPI may call for the other icon size.
        if (Shell_NotifyIcon(NIM_ADD, &nid) != 0 || Shell_NotifyIcon(NIM_MODIFY, &nid) != 0)
            return true;

        Console.WriteLine($"Tray: Shell_NotifyIcon(NIM_ADD) failed (error {Marshal.GetLastWin32Error()}, " +
            $"hIcon={nid.hIcon}, sizeof={sizeof(NotifyIconData)}), continuing without an icon.");
        return false;
    }

    /// <summary>
    /// Delivers the message a new Explorer broadcasts, to this window only, and reports whether there
    /// is an icon afterwards. With <paramref name="iconLost"/> the icon is first taken away behind this
    /// object's back, as a dying Explorer does. Explorer itself is not involved.
    /// </summary>
    internal unsafe bool HasIconAfterTaskbarCreatedForTest(bool iconLost)
    {
        var nid = IconData(0);

        if (iconLost)
        {
            Shell_NotifyIcon(NIM_DELETE, &nid);
            // With no flags set this changes nothing, and it fails when there is no such icon.
            if (Shell_NotifyIcon(NIM_MODIFY, &nid) != 0)
                throw new InvalidOperationException("the icon could not be removed, so its return proves nothing");
        }

        PostMessage(window, RegisterWindowMessage("TaskbarCreated"), 0, 0);
        Thread.Sleep(500);
        return iconAdded && Shell_NotifyIcon(NIM_MODIFY, &nid) != 0;
    }

    internal unsafe nint WndProc(nint hWnd, int message, nint wParam, nint lParam)
    {
        if (message == taskbarCreated && taskbarCreated != 0)
        {
            if (!disposed)
            {
                iconAdded = AddIcon();
                Console.WriteLine($"Tray: the taskbar was recreated; icon {(iconAdded ? "added again" : "not added")}.");
            }

            return 0;
        }

        // A user wake can send a second resume notification after the automatic one.
        if (message == WM_POWERBROADCAST && wParam is PBT_APMSUSPEND or PBT_APMRESUMEAUTOMATIC)
        {
            if (!disposed)
                setSuspended?.Invoke(wParam == PBT_APMSUSPEND);
            return 1;
        }

        // Device changes can be unrelated to displays. Ask the recorder to recheck topology.
        if (message == WM_DISPLAYCHANGE || (message == WM_DEVICECHANGE && wParam == DBT_DEVNODES_CHANGED))
        {
            if (!disposed)
                displayChanged?.Invoke();
            return message == WM_DEVICECHANGE ? 1 : 0;
        }

        if (message == WM_TRAY)
        {
            // A message box pumps messages. A second menu would open a second question over the first.
            if (asking || menuOpen)
                return 0;

            var mouseMessage = (int)(lParam & 0xFFFF);
            if (mouseMessage is WM_RBUTTONUP or WM_CONTEXTMENU)
                ShowContextMenu();
            else if (mouseMessage == WM_LBUTTONDBLCLK)
                OpenFolder(outputFolder());

            return 0;
        }

        if (message == WM_TIP)
        {
            if (iconAdded && !disposed)
            {
                var nid = IconData(NIF_TIP);
                Shell_NotifyIcon(NIM_MODIFY, &nid);
            }

            return 0;
        }

        // Installers and taskkill ask with this. Destroying the window, which is the default, would
        // only take the icon away from a recorder that runs on.
        if (message == WM_CLOSE)
        {
            onExit();
            return 0;
        }

        // The session is over, and Windows ends the process soon after this returns, or after 5 s if it
        // does not. A clip that is being written gets that time.
        if (message == WM_ENDSESSION && wParam != 0)
        {
            if (UpdateService.ExportSlot.Wait(4000))
                UpdateService.ExportSlot.Release();
            onExit();
            return 0;
        }

        if (message == WM_DESTROY)
        {
            PostQuitMessage(0);
            return 0;
        }

        return DefWindowProc(hWnd, message, wParam, lParam);
    }

    internal uint PopupFlags => TPM_RIGHTBUTTON | TPM_RETURNCMD | (config.TrayMenuAnimations ? 0u : TPM_NOANIMATION);

    private void ShowContextMenu()
    {
        using var icons = CreateMenuIcons();
        var menu = BuildMenu(icons: icons);
        if (menu == 0)
            return;

        // TrackPopupMenuEx pumps messages. A nested menu would replace the device snapshots.
        menuOpen = true;
        try
        {
            // The mandatory dismissal sequence. GetCursorPos, then SetForegroundWindow, then
            // TrackPopupMenuEx, then a WM_NULL post: without that last message the menu keeps
            // foreground ownership and refuses to close on the next click anywhere else.
            GetCursorPos(out var point);
            SetForegroundWindow(window);
            uint id;
            using (WindowsMenuTheme.Apply(config.TrayTheme))
                id = (uint)TrackPopupMenuEx(menu, PopupFlags, point.x, point.y, window, 0);
            PostMessage(window, WM_NULL, 0, 0);

            OnMenuClicked(id);
        }
        finally
        {
            menuOpen = false;
            DestroyMenu(menu);
        }
    }

    /// <summary>The whole menu, for the caller to show and destroy; 0 when Windows has no menu to give.</summary>
    internal nint BuildMenu(WindowsDisplay[]? displays = null, MenuIcons? icons = null)
    {
        var menu = CreatePopupMenu();
        if (menu == 0)
            return 0;

        var status = recordingStatus?.Invoke() ?? new RecordingStatus(RecordingState.Buffering);
        AppendMenu(menu, MF_STRING | MF_GRAYED, IDC_STATUS, status.Label);
        AppendMenu(menu, MF_SEPARATOR, 0, "");
        var whenRecording = MF_STRING | (saveClip is null || !status.CanSave ? MF_GRAYED : 0);
        Add(IDC_SAVE_SHORT, TraySettings.SaveLabel(config.ShortClipSeconds, config.ShortClipHotkey), Glyph.Short, whenRecording);
        Add(IDC_SAVE_LONG, TraySettings.SaveLabel(config.LongClipSeconds, config.LongClipHotkey), Glyph.Long, whenRecording);
        Add(status.IsPaused ? IDC_RESUME : IDC_PAUSE, status.ToggleLabel, status.IsPaused ? Glyph.Play : Glyph.Pause,
            setPaused is null || status.State == RecordingState.Pausing ? MF_GRAYED : MF_STRING);
        AppendMenu(menu, MF_SEPARATOR, 0, "");
        Add(IDC_OPEN_FOLDER, "Open Clips Folder", Glyph.Folder);
        Add(IDC_OPEN_LAST_CLIP, "Open Last Clip", Glyph.Clip);
        AppendMenu(menu, MF_SEPARATOR, 0, "");
        AppendSettingsMenus(menu, displays ?? WindowsDisplays.Enumerate(), icons);
        Submenu(menu, "Advanced",
            new(IDC_OPEN_CONFIG, "Open Config", false),
            new(IDC_PICK_FOLDER, "Select Clips Folder...", false),
            new(IDC_OPEN_LOGS, "Open Logs Folder", false),
            new(IDC_DIAGNOSTICS, "Copy Diagnostics", false));
        icons?.AddLast(menu, Glyph.Advanced);
        AppendMenu(menu, MF_SEPARATOR, 0, "");
        Add(IDC_CHECK_UPDATES, TraySettings.UpdateLabel(UpdateService.AvailableTag), Glyph.Update);
        Add(IDC_RESTART, "Restart", Glyph.Restart);
        Add(IDC_EXIT, "Exit", Glyph.Exit);
        PreferLeftCascade(menu);
        return menu;

        void Add(uint id, string label, Glyph glyph, uint flags = MF_STRING)
        {
            if (AppendMenu(menu, flags, id, label) && flags != MF_GRAYED)
                icons?.AddLast(menu, glyph);
        }
    }

    [LibraryImport("user32.dll")] private static partial nint GetSubMenu(nint menu, int position);
    [LibraryImport("user32.dll")] private static partial int GetMenuItemCount(nint menu);
    [LibraryImport("user32.dll")] private static unsafe partial int SetMenuItemInfoW(nint menu, uint index, int byPosition, MenuIcons.Item* item);

    // Apply after construction so newly appended commands cannot inherit ordering
    // flags. All submenu headers are plain strings. USER32 still handles edge fallback.
    private static unsafe void PreferLeftCascade(nint menu)
    {
        const uint MIIM_FTYPE = 0x100, MFT_RIGHTORDER = 0x2000;
        var item = new MenuIcons.Item { Size = (uint)sizeof(MenuIcons.Item), Mask = MIIM_FTYPE, Type = MFT_RIGHTORDER };
        int count = GetMenuItemCount(menu);
        for (int i = 0; i < count; i++)
        {
            var child = GetSubMenu(menu, i);
            if (child == 0) continue;
            SetMenuItemInfoW(menu, (uint)i, 1, &item);
            PreferLeftCascade(child);
        }
    }

    internal void OnMenuClicked(uint id)
    {
        // Rows that come from a table are ranges of ids rather than cases: the base plus the row's index.
        if (id >= ShortClipIdBase && id - ShortClipIdBase < TraySettings.ShortClips.Length)
        {
            var (seconds, label) = TraySettings.ShortClips[id - ShortClipIdBase];
            ApplySetting($"Short clip: {label}.", c => c.ShortClipSeconds = seconds);
            return;
        }

        if (id >= LongClipIdBase && id - LongClipIdBase < TraySettings.LongClips.Length)
        {
            var (seconds, label) = TraySettings.LongClips[id - LongClipIdBase];
            ApplySetting($"Long clip: {label}.", c => c.LongClipSeconds = seconds);
            return;
        }

        if (id >= PresetIdBase && id - PresetIdBase < TraySettings.QualityPresets.Length)
        {
            if (VideoQuality.Choose(config, (int)(id - PresetIdBase)) is { } choose)
                ApplyQuality(choose);
            return;
        }

        if (id >= ResolutionIdBase && id - ResolutionIdBase < ClippyConfig.SupportedVideoResolutions.Length)
        {
            var resolution = ClippyConfig.SupportedVideoResolutions[id - ResolutionIdBase];
            ApplyQuality(VideoQuality.Manual(config, c => c.VideoResolution = resolution));
            return;
        }

        if (id >= FrameRateIdBase && id - FrameRateIdBase < ClippyConfig.SupportedVideoFrameRates.Length)
        {
            var fps = ClippyConfig.SupportedVideoFrameRates[id - FrameRateIdBase];
            ApplyQuality(VideoQuality.Manual(config, c => c.VideoFrameRate = fps));
            return;
        }

        if (id >= BitrateIdBase && id - BitrateIdBase < TraySettings.BitratesMbps.Length)
        {
            var mbps = TraySettings.BitratesMbps[id - BitrateIdBase];
            ApplyQuality(VideoQuality.Manual(config, c => c.VideoBitrateMbps = mbps));
            return;
        }

        if (id >= HotkeyShortBase && id - HotkeyShortBase < TraySettings.Hotkeys.Length)
        {
            ApplyHotkeyChoice((int)(id - HotkeyShortBase), isShort: true);
            return;
        }

        if (id >= HotkeyLongBase && id - HotkeyLongBase < TraySettings.Hotkeys.Length)
        {
            ApplyHotkeyChoice((int)(id - HotkeyLongBase), isShort: false);
            return;
        }

        if (id >= LimitIdBase && id - LimitIdBase < ClippyConfig.SupportedClipLimitsGB.Length)
        {
            ApplyLimit(ClippyConfig.SupportedClipLimitsGB[id - LimitIdBase]);
            return;
        }

        if (id == IDC_PRIMARY_MONITOR || (id >= MonitorIdBase && id - MonitorIdBase < monitors.Length))
        {
            // Never resolve the row by its position in a new enumeration after the click.
            var selected = id == IDC_PRIMARY_MONITOR ? "" : monitors[id - MonitorIdBase].Id;
            if (!string.Equals(selected, config.WindowsMonitor, StringComparison.OrdinalIgnoreCase))
            {
                var notice = config.Update(c =>
                {
                    c.WindowsMonitor = selected;
                    // Stop submissions before file I/O. Update also edits a separate disk copy.
                    if (ReferenceEquals(c, config)) monitorSelected?.Invoke();
                });
                if (notice is not null) ShowNotification("Clippy", notice);
            }
            return;
        }

        // The audio devices index into audioDevices exactly as drawn when the menu opened, so a device
        // unplugged since then still resolves to the row the user saw.
        if (id == IDC_AUDIO_DEFAULT)
        {
            ApplyAudioDeviceChoice("default", "Default (System)");
            return;
        }

        if (id >= AudioDeviceIdBase && id - AudioDeviceIdBase < (uint)Math.Min(audioDevices.Count, MaxAudioDevices))
        {
            var (deviceId, deviceName) = audioDevices[(int)(id - AudioDeviceIdBase)];
            ApplyAudioDeviceChoice(deviceId, deviceName);
            return;
        }

        if (id >= MicDeviceIdBase && id - MicDeviceIdBase < (uint)Math.Min(microphones.Count, MaxAudioDevices))
        {
            var (deviceId, deviceName) = microphones[(int)(id - MicDeviceIdBase)];
            ApplyAudioSetting($"Microphone: {deviceName}.", c => c.MicrophoneDevice = deviceId);
            return;
        }

        switch (id)
        {
            case IDC_SAVE_SHORT:
            case IDC_SAVE_LONG:
                // Recovery can start while TrackPopupMenuEx waits for the user's click.
                if (recordingStatus?.Invoke().CanSave == true)
                    saveClip?.Invoke(id == IDC_SAVE_SHORT ? config.ShortClipSeconds : config.LongClipSeconds);
                break;
            case IDC_PAUSE:
            case IDC_RESUME:
                setPaused?.Invoke(id == IDC_PAUSE);
                break;
            case IDC_OPEN_FOLDER:
                OpenFolder(outputFolder());
                break;
            case IDC_OPEN_LAST_CLIP:
                OpenLastClip();
                break;
            case IDC_OPEN_CONFIG:
                OpenConfig();
                break;
            case IDC_OPEN_LOGS:
                OpenFolder(LogPaths.LogsDirectory);
                break;
            case IDC_DIAGNOSTICS:
                NotificationCenter.Reply(CopyDiagnostics() ? "Diagnostics copied." : "Could not copy diagnostics. Try again.");
                break;
            case IDC_CHECK_UPDATES:
                _ = Task.Run(() => UpdateService.CheckAndReportAsync(userInitiated: true));
                break;
            case TraySettings.OnlyRam:
            case TraySettings.Hybrid:
                TraySettings.ChooseStorage(config, activeStorage, id);
                break;
            case TraySettings.MixedAudio:
            case TraySettings.SeparateTracks:
                TraySettings.ChooseAudioMode(config, activeSeparate, id);
                break;
            case IDC_ENCODER_DIRECT:
                ApplySetting("Encoder: Direct NVENC.", c => c.VideoEncoder = "nvenc_direct", needsRestart: true);
                break;
            case IDC_ENCODER_NVENC:
                ApplySetting("Encoder: NVIDIA NVENC via ffmpeg.", c => c.VideoEncoder = "h264_nvenc", needsRestart: true);
                break;
            case IDC_ENCODER_X264:
                ApplySetting("Encoder: CPU x264.", c => c.VideoEncoder = "libx264", needsRestart: true);
                break;
            case IDC_CODEC_HEVC:
                // The codec reaches NVENC through the native bridge, which is opened once per
                // session, so this takes effect on the next start for the same reason the encoder
                // choice does.
                ApplySetting("Codec: HEVC / H.265.", c => c.VideoCodec = "hevc", needsRestart: true);
                break;
            case IDC_CODEC_H264:
                ApplySetting("Codec: H.264.", c => c.VideoCodec = "h264", needsRestart: true);
                break;
            case IDC_NOTIFY_OVERLAY:
                // Live: the presenter asks the config for every card it is given.
                ApplySetting("Notification: Game Overlay.", c => c.NotificationType = "overlay");
                break;
            case IDC_NOTIFY_TOAST:
                ApplySetting("Notification: Windows Toast.", c => c.NotificationType = "windows_toast");
                break;
            case IDC_NOTIFY_NONE:
                ApplySetting("Notification: Sound Only.", c => c.NotificationType = "none");
                break;
            case IDC_NOTIFY_SOUND:
                var on = !config.PlaySoundNotification;
                ApplySetting($"Sound: {(on ? "on" : "off")}.", c => c.PlaySoundNotification = on);
                // What a saved clip will sound like, custom file included.
                if (on)
                    ExportNotification.PlayExportSaved(config.CustomSoundPath);
                break;
            case IDC_MIC_ENABLED:
                var record = !config.RecordMicrophone;
                ApplyAudioSetting($"Microphone recording: {(record ? "on" : "off")}.", c => c.RecordMicrophone = record);
                break;
            case IDC_MIC_DEFAULT:
                ApplyAudioSetting("Microphone: Default (System).", c => c.MicrophoneDevice = "default");
                break;
            case IDC_IGNORE_DISCORD:
                var ignore = !config.IgnoreDiscord;
                ApplyAudioSetting(
                    ignore
                        ? "Discord exclusion enabled. System audio pauses if exclusion is unavailable."
                        : "Discord exclusion disabled.",
                    c => c.IgnoreDiscord = ignore);
                break;
            case IDC_PICK_FOLDER:
                PickClipsFolder();
                break;
            case IDC_RESTART:
                Restart();
                break;
            case IDC_EXIT:
                onExit();
                break;
        }
    }

    /// <summary>
    /// The settings submenus, each with a check mark on the value the config currently holds.
    ///
    /// Built fresh on every right-click, which is what makes them live: change the config and the
    /// next menu shows the new state with no cache to invalidate. MF_POPUP takes a real HMENU as its
    /// "string", which is why each submenu is created, filled and then handed over; DestroyMenu on
    /// the parent takes the children with it, so nothing leaks.
    /// </summary>
    private void AppendSettingsMenus(nint menu, WindowsDisplay[] displays, MenuIcons? icons)
    {
        var replay = Submenu(menu, "Replay Settings");
        icons?.AddLast(menu, Glyph.Replay);
        Submenu(replay, "Short Clip Duration", [.. TraySettings.ShortClips
            .Select((clip, i) => new Row(ShortClipIdBase + (uint)i, clip.Label, config.ShortClipSeconds == clip.Seconds))]);

        Submenu(replay, "Long Clip Duration", [.. TraySettings.LongClips
            .Select((clip, i) => new Row(LongClipIdBase + (uint)i, clip.Label, config.LongClipSeconds == clip.Seconds))]);

        var saved = config.BufferStorageMode;
        Submenu(replay, "Buffer Storage",
            new(TraySettings.OnlyRam, TraySettings.StorageLabel(activeStorage, saved, "ram_only"), saved == "ram_only"),
            new(TraySettings.Hybrid, TraySettings.StorageLabel(activeStorage, saved, "hybrid"), saved == "hybrid"));

        Submenu(replay, "Clips Storage Limit", [.. ClippyConfig.SupportedClipLimitsGB
            .Select((gb, i) => new Row(LimitIdBase + (uint)i, TraySettings.LimitLabel(gb), config.MaxClipsFolderSizeGB == gb))]);

        var video = Submenu(menu, "Video Settings");
        icons?.AddLast(menu, Glyph.Video);
        AppendMonitorSubmenu(video, displays);
        static string Title(string label, bool pending) => pending ? $"{label} (after Restart)" : label;
        var savedQuality = VideoQuality.From(config);
        var active = startupVideo.Quality;
        Submenu(video, Title("Quality Preset", active != savedQuality), [.. TraySettings.QualityPresets
            .Select((_, i) => new Row(PresetIdBase + (uint)i, TraySettings.PresetLabel(i, config.VideoEncoder), savedQuality.Preset == i,
                i != VideoQuality.Custom || VideoQuality.Choose(config, i) != null))]);
        Submenu(video, Title("Resolution", active.Resolution != savedQuality.Resolution), [.. ClippyConfig.SupportedVideoResolutions
            .Select((size, i) => new Row(ResolutionIdBase + (uint)i, TraySettings.ResolutionLabel(size), savedQuality.Resolution == size))]);
        Submenu(video, Title("Frame Rate", active.FrameRate != savedQuality.FrameRate), [.. ClippyConfig.SupportedVideoFrameRates
            .Select((fps, i) => new Row(FrameRateIdBase + (uint)i, $"{fps} FPS", savedQuality.FrameRate == fps))]);
        var bitrate = config.VideoEncoder == "libx264" ? "Video Bitrate (hardware only)" : "Video Bitrate";
        Submenu(video, Title(bitrate, active.BitrateMbps != savedQuality.BitrateMbps), [.. TraySettings.Bitrates(config.VideoBitrateMbps)
            .Select((mbps, i) => new Row(BitrateIdBase + (uint)i, TraySettings.BitrateLabel(mbps), config.VideoBitrateMbps == mbps))]);

        // The program does not come with ffmpeg. Without it these two rows could only stop the recording,
        // so they say what they need, and what is marked is the one encoder that is left.
        var ffmpeg = FfmpegLocator.Present;
        var needs = ffmpeg ? "" : " - needs ffmpeg.exe";
        var direct = config.VideoEncoder == "nvenc_direct" || !ffmpeg;

        // The codec is a separate question from the encoder: NVENC speaks both, and only the direct
        // bridge can be told which one to open. HEVC carries about twice the detail per bit, so the
        // same picture survives roughly half the bitrate -- which is what halves the RAM head and the
        // clip size. Through ffmpeg the clips are H.264 whatever the config says.
        var startupHevc = (startupVideo.Encoder == "nvenc_direct" || !ffmpeg) &&
            string.Equals(startupVideo.Codec, "hevc", StringComparison.OrdinalIgnoreCase);
        var savedHevc = direct && config.UseHevc;
        Submenu(video, Title("Video Codec", startupHevc != savedHevc),
            new(IDC_CODEC_HEVC, direct ? "HEVC / H.265  (sharper at the same bitrate)" : "HEVC / H.265 (Direct NVENC only)",
                savedHevc, direct),
            new(IDC_CODEC_H264, "H.264  (wider compatibility)", !savedHevc));
        Submenu(video, Title("Video Encoder", startupVideo.Encoder != config.VideoEncoder),
            new(IDC_ENCODER_DIRECT, "Direct NVENC (0-copy VRAM, no ffmpeg)", direct),
            new(IDC_ENCODER_NVENC, $"NVIDIA NVENC via ffmpeg (h264_nvenc){needs}", !direct && config.VideoEncoder == "h264_nvenc", ffmpeg),
            new(IDC_ENCODER_X264, $"CPU x264 (libx264){needs}", !direct && config.VideoEncoder == "libx264", ffmpeg));

        var audio = Submenu(menu, "Audio Settings");
        icons?.AddLast(menu, Glyph.Audio);
        var separate = config.SeparateAudioTracks;
        Submenu(audio, "Audio Mode",
            new(TraySettings.MixedAudio, TraySettings.AudioModeLabel(activeSeparate, separate, false), !separate),
            new(TraySettings.SeparateTracks, TraySettings.AudioModeLabel(activeSeparate, separate, true), separate));
        AppendAudioSubmenu(audio);
        AppendMicrophoneSubmenu(audio);
        AppendMenu(audio, MF_STRING | (config.IgnoreDiscord ? MF_CHECKED : 0), IDC_IGNORE_DISCORD, "Ignore Discord Sound");

        var hotkeys = Submenu(menu, "Hotkeys");
        icons?.AddLast(menu, Glyph.Hotkeys);
        AppendHotkeySubmenu(hotkeys, "Short Clip Hotkey", isShort: true);
        AppendHotkeySubmenu(hotkeys, "Long Clip Hotkey", isShort: false);

        // How a saved clip is announced. The overlay is the Medal / ShadowPlay-style game card;
        // the toast is the plain (now silent) Windows balloon; Sound Only shows nothing and lets the
        // built-in sound be the whole feedback.
        var notifications = Submenu(menu, "Notifications",
            new(IDC_NOTIFY_OVERLAY, "Game Overlay (Medal style)", config.UseOverlayNotification),
            new(IDC_NOTIFY_TOAST, "Windows Toast", config.UseWindowsToastNotification),
            new(IDC_NOTIFY_NONE, "Sound Only", !config.UseOverlayNotification && !config.UseWindowsToastNotification));
        icons?.AddLast(menu, Glyph.Bell);
        AppendMenu(notifications, MF_SEPARATOR, 0, "");
        AppendMenu(notifications, MF_STRING | (config.PlaySoundNotification ? MF_CHECKED : 0), IDC_NOTIFY_SOUND, "Play Sound");
    }

    private void ApplyQuality(Action<ClippyConfig> change)
    {
        var previous = VideoQuality.From(config);
        var custom = config.LastCustomVideo;
        var notice = config.Update(change);
        var saved = VideoQuality.From(config);
        if (notice is not null && (config.OnDisk() is not { } disk || VideoQuality.From(disk) != saved))
        {
            config.VideoFrameRate = previous.FrameRate;
            config.VideoResolution = previous.Resolution;
            config.VideoBitrateMbps = previous.BitrateMbps;
            config.LastCustomVideo = custom;
            ShowNotification("Clippy", notice);
            return;
        }
        ShowNotification("Clippy", notice ?? (saved == startupVideo.Quality
            ? "Video quality matches the current settings."
            : "Video quality saved. Choose Restart to apply it."));
    }

    private void AppendMonitorSubmenu(nint video, WindowsDisplay[] displays)
    {
        monitors = [.. displays.Where(d => d.Id != "" && WindowsDisplays.Resolve(displays, d.Id) is not null)];
        var selected = config.WindowsMonitor;
        var rows = new List<Row> { new(IDC_PRIMARY_MONITOR, "Primary Monitor (Automatic)", selected == "") };
        for (var i = 0; i < monitors.Length; i++)
        {
            var display = monitors[i];
            var label = $"{display.Name.Replace("&", "&&")} ({display.Width}×{display.Height})";
            rows.Add(new(MonitorIdBase + (uint)i, label, string.Equals(display.Id, selected, StringComparison.OrdinalIgnoreCase)));
        }
        if (!rows.Any(row => row.Checked))
            rows.Add(new(IDC_MISSING_MONITOR, "Saved monitor (unavailable)", true, false));
        Submenu(video, "Monitor", [.. rows]);
    }

    /// <summary>
    /// One hotkey submenu: every key in <see cref="TraySettings.Hotkeys"/>, a separator before the keypad,
    /// and a check mark on the key currently bound. The title names that key too.
    ///
    /// Built here rather than through <see cref="Submenu"/> because that helper takes a flat list of
    /// items and cannot express the separator, and because the id of every row is derived from its
    /// index -- see <see cref="HotkeyShortBase"/>.
    /// </summary>
    private void AppendHotkeySubmenu(nint parent, string title, bool isShort)
    {
        var current = isShort ? config.ShortClipHotkey : config.LongClipHotkey;
        var idBase = isShort ? HotkeyShortBase : HotkeyLongBase;

        var sub = CreatePopupMenu();
        for (var i = 0; i < TraySettings.Hotkeys.Length; i++)
        {
            if (i == TraySettings.FirstKeypadRow)
                AppendMenu(sub, MF_SEPARATOR, 0, "");

            var (key, label) = TraySettings.Hotkeys[i];
            var isCurrent = string.Equals(key, current, StringComparison.OrdinalIgnoreCase);
            AppendMenu(sub, MF_STRING | (isCurrent ? MF_CHECKED : 0), idBase + (uint)i, label);
        }

        AppendMenu(parent, MF_POPUP, (nuint)sub, $"{title} (now {current})");
    }

    /// <summary>
    /// The audio-device submenu: "Default (System)", a separator, then every active render endpoint.
    /// The list is rebuilt on every open so a USB headset plugged in since the last time shows up
    /// without a restart, and the same list is kept for the menu-return ids, which index into it.
    /// </summary>
    private void AppendAudioSubmenu(nint parent)
    {
        var sub = CreatePopupMenu();
        audioDevices = AppendDevices(sub, config.AudioDevice, IDC_AUDIO_DEFAULT, AudioDeviceIdBase, AudioCapture.GetActivePlaybackDevices);
        AppendMenu(parent, MF_POPUP, (nuint)sub, "Audio Device");
    }

    /// <summary>
    /// Whether the user's voice gets into the clips, then the same choice of device. The title says whether
    /// it does, because that is worth knowing without opening anything.
    /// </summary>
    private void AppendMicrophoneSubmenu(nint parent)
    {
        var on = config.RecordMicrophone;
        var sub = CreatePopupMenu();
        AppendMenu(sub, MF_STRING | (on ? MF_CHECKED : 0), IDC_MIC_ENABLED, "Record Microphone");
        AppendMenu(sub, MF_SEPARATOR, 0, "");
        microphones = AppendDevices(sub, config.MicrophoneDevice, IDC_MIC_DEFAULT, MicDeviceIdBase, AudioCapture.GetActiveMicrophones);
        AppendMenu(parent, MF_POPUP, (nuint)sub, $"Microphone (now {(on ? "on" : "off")})");
    }

    /// <summary>"Default (System)", a separator and a row for every device, which are returned.</summary>
    private static List<(string Id, string Name)> AppendDevices(
        nint sub, string current, uint defaultId, uint idBase, Func<List<(string Id, string Name)>> list)
    {
        var isDefault = LoopbackSupervisor.IsDefault(current);
        AppendMenu(sub, MF_STRING | (isDefault ? MF_CHECKED : 0), defaultId, "Default (System)");
        AppendMenu(sub, MF_SEPARATOR, 0, "");

        List<(string Id, string Name)> devices;
        try
        {
            devices = list();
        }
        catch (Exception ex)
        {
            // A menu that kills the process because COM hiccuped would be worse than a short menu;
            // the Default row alone still lets the user get back to a working configuration.
            devices = [];
            Console.WriteLine($"Settings: could not list audio devices ({ex.GetType().Name}); showing Default only.");
        }

        var count = Math.Min(devices.Count, MaxAudioDevices);
        for (var i = 0; i < count; i++)
        {
            var (id, name) = devices[i];
            // Matched against both forms on purpose: the config now stores the ID, but a hand-edited
            // file or an older selection may hold the friendly name, and a check mark that silently
            // goes missing is how a setting starts looking broken.
            var isCurrent = !isDefault
                && (string.Equals(current, id, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(current, name, StringComparison.OrdinalIgnoreCase));
            AppendMenu(sub, MF_STRING | (isCurrent ? MF_CHECKED : 0), idBase + (uint)i, name);
        }
        return devices;
    }

    /// <summary>
    /// Applies one key chosen from either hotkey menu: reject a clash with the other binding, then
    /// save, rebind live and say so.
    /// </summary>
    private void ApplyHotkeyChoice(int index, bool isShort)
    {
        var (key, label) = TraySettings.Hotkeys[index];
        if (TraySettings.HotkeyClash(config, key, isShort) is { } clash)
        {
            Console.WriteLine($"Settings: {clash}");
            ShowNotification("Clippy", clash);
            return;
        }

        ApplySetting($"{(isShort ? "Short" : "Long")} clip hotkey: {label}.", c =>
        {
            if (isShort)
                c.ShortClipHotkey = key;
            else
                c.LongClipHotkey = key;
        });
    }

    /// <summary>
    /// Applies a device chosen from the Audio Device menu: persist it, retarget the live capture,
    /// say so. The ID goes into the config rather than the display name -- friendly names are not
    /// unique across vendors and translate with the language of Windows, while the ID survives
    /// reboots and renames. "default" is the one exception, by design.
    /// </summary>
    private void ApplyAudioDeviceChoice(string deviceId, string deviceName)
    {
        var notice = config.Update(c => c.AudioDevice = deviceId);
        Console.WriteLine($"Settings: audio device set to '{deviceName}' ({deviceId}).");
        switchAudioDevice?.Invoke(deviceId);
        ShowNotification("Clippy", notice ?? $"Audio device set to: {deviceName}");
    }

    private void ApplyAudioSetting(string text, Action<ClippyConfig> change)
    {
        ApplySetting(text, change);
        applyAudioSettings?.Invoke();
    }

    /// <summary>A row of a submenu. One that is not enabled is shown grey and cannot be clicked.</summary>
    private readonly record struct Row(uint Id, string Text, bool Checked, bool Enabled = true);

    private nint Submenu(nint parent, string title, params Row[] rows)
    {
        var sub = CreatePopupMenu();
        foreach (var row in rows)
            AppendMenu(sub, MF_STRING | (row.Checked ? MF_CHECKED : 0) | (row.Enabled ? 0 : MF_GRAYED), row.Id, row.Text);

        AppendMenu(parent, MF_POPUP, (nuint)sub, title);
        return sub;
    }

    /// <summary>
    /// Opens the most recent clip in whatever the user has associated with .mp4.
    ///
    /// The alternative would be picking a player, and there is no right answer: the user may well
    /// have set VLC or DaVinci as the default, and overriding that to launch whichever one Clippy
    /// happened to find is exactly the sort of surprise software should not spring. Handing the
    /// shell the file and letting it resolve the association is one line, and always agrees with
    /// double-clicking the same clip in Explorer.
    /// </summary>
    private void OpenLastClip()
    {
        var clip = PlatformClipPath.Newest(outputFolder());
        if (clip is null)
        {
            Console.WriteLine("Last clip: no *.mp4 in the clips folder yet.");
            ShowNotification("Clippy", $"No clips yet. Press {config.ShortClipHotkey} to save one.");
            return;
        }

        OpenPath(clip);
    }

    /// <summary>
    /// Asks for a clips folder and stores the answer.
    /// </summary>
    /// <remarks>
    /// The chosen path is absolute, which is what makes it survive a different working directory:
    /// ResolveOutputFolder returns a rooted folder unchanged, and a relative one would follow whatever
    /// the process happened to start in.
    /// <para>
    /// The limit is applied to the new folder at once, not at the next save, and the user is asked first
    /// when it costs clips: this is the one moment they are definitely paying attention.
    /// </para>
    /// </remarks>
    private void PickClipsFolder()
    {
        string? picked;
        try
        {
            picked = FolderPicker.Pick("Choose where Clippy should save clips");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Folder picker failed ({ex.GetType().Name}: {ex.Message}).");
            ShowNotification("Clippy", "Could not open the folder picker.");
            return;
        }

        // A cancelled dialog is the most ordinary outcome there is and is not worth a notification.
        if (picked is null)
        {
            Console.WriteLine("Folder picker: cancelled.");
            return;
        }

        var limit = config.MaxClipsFolderSizeGB;
        var (count, bytes) = ClipsQuota.Excess(picked, limit);
        if (count > 0 && !Ask(TraySettings.FolderQuestion(limit, count, bytes)))
        {
            Console.WriteLine($"Settings: {picked} was not taken, it is over the limit.");
            return;
        }

        var notice = config.UpdateOutputFolder(picked);
        Console.WriteLine($"Settings: OutputFolder = {picked}");
        // Only what was agreed to: a folder that could not be counted is left to the next save.
        var deleted = count > 0 ? ClipsQuota.Enforce(picked, limit) : 0;
        ShowNotification("Clippy", notice ?? $"Clips folder: {picked}.{TraySettings.Deleted(deleted)}");
    }

    /// <summary>
    /// Stores a new storage limit and applies it to the current folder at once, after asking when that
    /// costs clips.
    /// </summary>
    private void ApplyLimit(int gigabytes)
    {
        var folder = outputFolder();
        var (count, bytes) = ClipsQuota.Excess(folder, gigabytes);
        if (count > 0 && !Ask(TraySettings.LimitQuestion(gigabytes, count, bytes)))
            return;

        var notice = config.Update(c => c.MaxClipsFolderSizeGB = gigabytes);
        Console.WriteLine($"Settings: MaxClipsFolderSizeGB = {gigabytes}");
        var deleted = count > 0 ? ClipsQuota.Enforce(folder, gigabytes) : 0;
        ShowNotification("Clippy",
            notice ?? $"Clips storage limit: {TraySettings.LimitLabel(gigabytes)}.{TraySettings.Deleted(deleted)}");
    }

    /// <summary>
    /// A yes or no question with No preselected, for what cannot be undone. The box stays on top: its owner
    /// is the tray's invisible window, so there is no taskbar button to bring it back with.
    /// </summary>
    private bool Ask(string question)
    {
        const uint MB_YESNO = 0x4, MB_ICONWARNING = 0x30, MB_DEFBUTTON2 = 0x100, MB_SETFOREGROUND = 0x10000, MB_TOPMOST = 0x40000;
        const int IDYES = 6;

        asking = true;
        try
        {
            return MessageBox(window, question, "Clippy",
                MB_YESNO | MB_ICONWARNING | MB_DEFBUTTON2 | MB_SETFOREGROUND | MB_TOPMOST) == IDYES;
        }
        finally
        {
            asking = false;
        }
    }

    /// <summary>
    /// Applies a settings choice: write that one value to the config file, keep the in-memory copy in
    /// step so the check mark moves on the next right-click, and say what happened in one message.
    ///
    /// Hotkeys are rebound live because the hook reads its map on every keypress. Encoder, codec and
    /// bitrate cannot be: the running encoder was opened with them. The check mark moves all the same,
    /// so the message has to say that a restart is missing.
    /// </summary>
    private void ApplySetting(string text, Action<ClippyConfig> change, bool needsRestart = false)
    {
        var notice = config.Update(change);
        if (needsRestart)
            text += " Choose Restart in this menu to apply it.";
        else
            RebindHotkeys();

        Console.WriteLine($"Settings: {text}");
        ShowNotification("Clippy", notice ?? text);
    }

    /// <summary>
    /// Set by RunVideo so a hotkey chosen in this menu can take effect without a restart. The tray
    /// has no business knowing how the hook is implemented, and ScreenCapture owns its lifetime.
    /// </summary>
    public Action<ClippyConfig>? rebindHotkeys;

    /// <summary>
    /// Set beside <see cref="rebindHotkeys"/>: has a clip of so many seconds saved, without waiting for it.
    /// Null before the recorder takes requests and once it is closing. The two rows are grey then.
    /// </summary>
    public Action<double>? saveClip;

    private void RebindHotkeys()
    {
        if (rebindHotkeys is null)
        {
            Console.WriteLine("Settings: no hotkey service to rebind; takes effect next session.");
            return;
        }

        rebindHotkeys(config);
    }

    private void OpenFolder(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Opening it fails as well then, and that is what the user is told.
            Console.WriteLine($"Tray: could not create {folder} ({ex.Message}).");
        }

        OpenPath(Path.GetFullPath(folder));
    }

    /// <summary>Hands a file or folder to the program Windows opens it with.</summary>
    private void OpenPath(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is Win32Exception or IOException)
        {
            Console.WriteLine($"Tray: could not open {path} ({ex.Message}).");
            ShowNotification("Clippy", $"Could not open {path}.");
        }
    }

    private void OpenConfig()
    {
        // Write the defaults out first, so notepad never opens an empty tab.
        if (!File.Exists(ClippyConfig.Path))
            config.Save();
        OpenPath(ClippyConfig.Path);
    }

    /// <summary>
    /// Starts a fresh copy of this executable with the same arguments, then quits this one.
    ///
    /// This is what a new bitrate, codec or encoder needs: the tray can write it, but the encoder that is
    /// running keeps what it was opened with.
    ///
    /// The new process is started BEFORE this one stops, because the alternative -- exit first,
    /// launch second -- leaves a window where nothing is recording, and a crash between the two
    /// would leave nothing running at all. The new one waits for this one's instance lock before it
    /// touches the disk spool or the screen.
    ///
    /// The user's own arguments are replayed verbatim, so `--record --tray` restarts as a --record
    /// run and a bare launch restarts as a bare launch.
    /// </summary>
    private void Restart()
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe))
        {
            Console.WriteLine("Tray: restart needs a real executable path, which this run does not have.");
            ShowNotification("Clippy", "Could not restart: the running program path is unknown.");
            return;
        }

        try
        {
            var startInfo = new ProcessStartInfo(exe) { UseShellExecute = false };

            // Element 0 is the executable path itself; ProcessStartInfo.FileName is that. The rest
            // are the user's own arguments, replayed through ArgumentList so a path with spaces
            // needs no quoting here.
            foreach (var argument in Environment.GetCommandLineArgs().Skip(1))
            {
                // An earlier restart or update left its own flag here. Replaying --updated would
                // announce that update again.
                if (!argument.Equals("--updated", StringComparison.OrdinalIgnoreCase) &&
                    !argument.Equals("--restart-handoff", StringComparison.OrdinalIgnoreCase))
                    startInfo.ArgumentList.Add(argument);
            }

            // Tells the new instance to wait for this one instead of exiting as a duplicate.
            startInfo.ArgumentList.Add("--restart-handoff");

            Process.Start(startInfo);
            Console.WriteLine("Tray: a new instance was started; this one is shutting down.");
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
        {
            // Staying alive is the right answer here: quitting after a failed launch would take the
            // recorder away over a menu item that did not work.
            Console.WriteLine($"Tray: could not start a new instance ({ex.Message}); still running.");
            ShowNotification("Clippy", $"Could not restart: {ex.Message}");
            return;
        }

        onExit();
    }

    public unsafe void Dispose()
    {
        if (disposed)
            return;
        disposed = true;

        if (window != 0)
        {
            // NIM_DELETE first: destroying the window while the icon still points at it leaves an
            // orphan icon in the tray that only a hover would clear.
            if (iconAdded)
            {
                var nid = IconData(0);
                Shell_NotifyIcon(NIM_DELETE, &nid);
            }

            PostMessage(window, WM_DESTROY, 0, 0);
            DestroyWindow(window);
            window = 0;
        }
    }
}
