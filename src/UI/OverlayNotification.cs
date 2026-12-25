using System.Runtime.InteropServices;

namespace Clippy;

/// <summary>
/// A Medal / ShadowPlay-style game overlay notification: a compact dark card that slides into the
/// top-right corner, fades in, holds, and fades out -- without ever stealing focus from the running
/// game.
///
/// ponytail: this is raw Win32 for the same reason <see cref="TrayIcon"/> is. A WPF/WinForms toast
/// would drag a UI stack into a NativeAOT console app that has none, and a layered window is a few
/// hundred bytes of interop. The window lives on its own thread with its own message pump because
/// the fade animation needs a timer and the capture thread pumps nothing.
///
/// The card is drawn into a 32-bit ARGB DIB in a memory DC and pushed to the screen with
/// UpdateLayeredWindow. Per-pixel alpha (set by a final managed pass, so it is correct no matter
/// what GDI leaves in the alpha byte) gives the rounded corners; the global fade is done by varying
/// the blend's SourceConstantAlpha, which multiplies the per-pixel alpha -- so corners stay
/// transparent while the whole card fades.
///
/// WS_EX_NOACTIVATE (0x08000000) keeps the window from taking foreground activation and
/// WS_EX_TRANSPARENT makes clicks pass straight through it: neither may disturb a full-screen game.
/// </summary>
internal sealed partial class OverlayNotification : IDisposable
{
    private const int TimerIntervalMs = 15;

    private const int TimerId = 1;

    // Window messages.
    private const int WM_MOUSEACTIVATE = 0x0021;
    private const int WM_DPICHANGED = 0x02E0;
    private const int WM_TIMER = 0x0113;
    private const int WM_DESTROY = 0x0002;
    private const int WM_APP = 0x8000;
    private const int WM_SHOW = WM_APP + 1;
    private const int WM_STOP = WM_APP + 2;

    // Extended / normal window styles.
    private const int WS_EX_LAYERED = 0x00080000;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOPMOST = 0x00000008;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_POPUP = unchecked((int)0x80000000);

    private const int SW_HIDE = 0;
    private const int SW_SHOWNOACTIVATE = 4;

    // SetWindowPos flags: never activate, never reorder z, and the two "I am only changing this" ones.
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;

    // WM_MOUSEACTIVATE answer: "do not activate, do not discard the mouse message".
    private const int MA_NOACTIVATE = 3;

    // MONITOR_DEFAULTTONEAREST: a null rectangle gets the closest monitor instead of nothing, so a
    // minimized or destroyed foreground window still resolves to a real screen.
    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const uint MDT_EFFECTIVE_DPI = 0;   // the DPI the shell draws at, not the raw one

    private const uint ULW_ALPHA = 0x00000002;
    private const byte AC_SRC_OVER = 0x00;
    private const byte AC_SRC_ALPHA = 0x01;
    private const int TRANSPARENT_BK = 1;
    private const uint TA_BASELINE = 24;
    private const int SYSTEM_FONT = 13;
    private const int DEFAULT_CHARSET = 1;
    private const int FW_BOLD = 700;
    private const uint SPI_GETWORKAREA = 0x0030;
    private const int SM_CXSCREEN = 0;
    private const int SM_CYSCREEN = 1;

    // COLORREF values are 0x00BBGGRR.
    private const uint BgColor = 0x001E1E1E;      // #1E1E1E dark card
    private const uint BorderColor = 0x003D3D3D;  // #3D3D3D neutral dark grey hairline
    private const uint TitleColor = 0x00F0F0F0;   // near-white bold title
    private const uint MessageColor = 0x00AAAAAA; // grey message
    private const uint TrackColor = 0x003D3D3D;   // #3D3D3D the progress bar's groove
    private const uint AccentColor = 0x005EC522;  // #22C55E the moving fill (0x00BBGGRR of the shared accent)

    private readonly ManualResetEventSlim ready = new(false);
    private Thread? thread;
    private volatile bool disposed;

    // Written on whatever thread calls ShowOrUpdate before PostMessage, read on the overlay thread
    // in WM_SHOW. A reference write is atomic, and the payload record is immutable once built, so
    // no lock is needed: the overlay thread either sees the old payload or the new one, both valid.
    private volatile NotificationPayload pendingPayload = new() { Title = "", Subtitle = "" };

    // Overlay-thread state.
    // The card on screen and where its parts go. Always set together, so an animation tick never
    // combines one card's text with the next one's size.
    private NotificationPayload shown = new();
    private CardLayout layout = CardLayout.Compute(new NotificationPayload(), 1f, _ => 0, _ => 0);
    private nint hwnd;
    private nint memDc;
    private nint dib;
    private nint oldBitmap;
    private nint bitsPtr;
    // The size the DIB was made at: a card of another size needs another DIB.
    private int bitmapWidth;
    private int bitmapHeight;
    private nint borderBrush;
    private nint bgBrush;
    private nint trackBrush;
    private nint accentBrush;
    private nint titleFont;
    private nint messageFont;
    // The DPI the fonts were made for. The game can sit on a 100% screen one clip and on a 200% one
    // the next, and fonts cannot be resized, only remade.
    private uint fontDpi;
    private int posX;
    private int posY;
    private readonly CardFade fade = new();
    // What Paint pushed last; a tick that would push the same again is skipped.
    private int paintedAlpha;

    // Kept alive for the life of the window: if the GC collected the delegate while the window still
    // existed, Windows would call into freed memory.
    private readonly WndProcDelegate wndProc;

    public OverlayNotification() => wndProc = WndProc;

    /// <summary>
    /// Creates the overlay window on its own thread and waits until it exists (or fails). Safe to
    /// call before any <see cref="Show"/>.
    /// </summary>
    public void Start()
    {
        if (disposed)
            return;

        thread = new Thread(Pump)
        {
            IsBackground = true,
            Name = "clippy-overlay",
        };
        thread.Start();
        ready.Wait(TimeSpan.FromSeconds(5));
    }

    /// <summary>
    /// True once the overlay window exists and can be shown. Checked after <see cref="Start"/> so the
    /// caller can fall back to the Windows toast when the layered window could not be created (a rare
    /// headless / restricted-session case) rather than announcing a clip by silence.
    /// </summary>
    public bool IsReady => hwnd != 0;

    /// <summary>
    /// Queues a payload to show. Thread-safe: called from any thread, delivered on the overlay
    /// thread. A card already on screen is updated IN PLACE -- same window, new content, no fade
    /// restart -- and the payload decides whether the close timer runs (sticky cards live until a
    /// non-sticky payload replaces them).
    /// </summary>
    public void ShowOrUpdate(NotificationPayload payload)
    {
        if (disposed || hwnd == 0)
            return;

        pendingPayload = payload;
        PostMessage(hwnd, WM_SHOW, 0, 0);
    }

    /// <summary>The plain two-line card: a payload without a bar, for simple callers.</summary>
    public void Show(string title, string message) =>
        ShowOrUpdate(new NotificationPayload { Title = title, Subtitle = message });

    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
        if (hwnd != 0)
            PostMessage(hwnd, WM_STOP, 0, 0);

        thread?.Join(TimeSpan.FromSeconds(2));
        ready.Dispose();
    }

    private void Pump()
    {
        const string className = "ClippyOverlayWindow";

        var windowClass = new WindowClassEx
        {
            cbSize = Marshal.SizeOf<WindowClassEx>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(wndProc),
            hInstance = GetModuleHandle(null),
            lpszClassName = Marshal.StringToHGlobalUni(className),
        };

        var registered = RegisterClassEx(ref windowClass);
        Marshal.FreeHGlobal(windowClass.lpszClassName);
        if (registered == 0)
        {
            Console.WriteLine($"Overlay: RegisterClassEx failed (error {Marshal.GetLastWin32Error()}); notifications disabled.");
            ready.Set();
            return;
        }

        // WS_POPUP (no frame), WS_EX_NOACTIVATE (never foreground), WS_EX_TRANSPARENT (clicks pass
        // through), WS_EX_TOOLWINDOW (out of Alt+Tab), WS_EX_TOPMOST (over the game), WS_EX_LAYERED
        // (per-pixel alpha). Created hidden and without a size: PlaceCard gives it both per card.
        hwnd = CreateWindowEx(
            WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
            className, "ClippyOverlay", WS_POPUP,
            0, 0, 1, 1, 0, 0, windowClass.hInstance, 0);
        if (hwnd == 0)
        {
            Console.WriteLine($"Overlay: CreateWindowEx failed (error {Marshal.GetLastWin32Error()}); notifications disabled.");
            ready.Set();
            return;
        }

        CreateGraphicsResources();
        ready.Set();

        while (GetMessage(out var message, 0, 0, 0) > 0)
        {
            TranslateMessage(ref message);
            DispatchMessage(ref message);
        }

        // GDI objects are thread-affine (a DC may only be deleted by the thread that made it), so
        // they are freed here on the overlay thread rather than in Dispose.
        FreeGraphicsResources();
    }

    /// <summary>What every card shares. The fonts follow the DPI and the DIB the card's size, see Prepare.</summary>
    private void CreateGraphicsResources()
    {
        var screenDc = GetDC(0);
        memDc = CreateCompatibleDC(screenDc);
        if (screenDc != 0)
            ReleaseDC(0, screenDc);

        borderBrush = CreateSolidBrush(BorderColor);
        bgBrush = CreateSolidBrush(BgColor);
        trackBrush = CreateSolidBrush(TrackColor);
        accentBrush = CreateSolidBrush(AccentColor);
    }

    /// <summary>
    /// Makes this payload the current card: fonts for the monitor's DPI, the layout measured with them,
    /// and a bitmap of exactly the layout's size. A smaller card drawn into a bigger bitmap would have
    /// its rows cut at the wrong length and most of them left transparent.
    /// </summary>
    private void Prepare(NotificationPayload payload, uint dpi)
    {
        if (memDc == 0)
            return;

        var scale = dpi / 96f;
        if (dpi != fontDpi)
        {
            FreeFonts();
            titleFont = CreateCardFont(CardLayout.TitleFontPx * scale, FW_BOLD);
            messageFont = CreateCardFont(CardLayout.MessageFontPx * scale, 0);
            fontDpi = dpi;
        }

        shown = payload;
        layout = CardLayout.Compute(payload, scale, text => TextWidth(titleFont, text), text => TextWidth(messageFont, text));
        if (bitmapWidth != layout.Width || bitmapHeight != layout.Height)
            ResizeBitmap(layout.Width, layout.Height);
    }

    /// <summary>A negative height is the size of the letters; a positive one would include the line spacing.</summary>
    private static nint CreateCardFont(float pixels, int weight) =>
        CreateFont(-(int)MathF.Round(pixels), 0, 0, 0, weight, 0, 0, 0, DEFAULT_CHARSET, 0, 0, 0, 0, "Segoe UI");

    private int TextWidth(nint font, string text)
    {
        SelectObject(memDc, font);
        GetTextExtentPoint32(memDc, text, text.Length, out var size);
        return size.cx;
    }

    private unsafe void ResizeBitmap(int width, int height)
    {
        FreeBitmap();

        var header = new BitmapInfoHeader
        {
            biSize = (uint)sizeof(BitmapInfoHeader),
            biWidth = width,
            biHeight = -height, // negative => top-down rows, which is what UpdateLayeredWindow wants
            biPlanes = 1,
            biBitCount = 32,
            biCompression = 0, // BI_RGB
        };

        dib = CreateDIBSection(memDc, &header, 0, out bitsPtr, 0, 0);
        if (dib != 0 && bitsPtr != 0)
        {
            oldBitmap = SelectObject(memDc, dib);
            bitmapWidth = width;
            bitmapHeight = height;
        }
    }

    private void FreeBitmap()
    {
        if (dib == 0)
            return;

        if (oldBitmap != 0)
            SelectObject(memDc, oldBitmap);
        DeleteObject(dib);
        dib = oldBitmap = bitsPtr = 0;
        bitmapWidth = bitmapHeight = 0;
    }

    private void FreeFonts()
    {
        // An object still selected into a DC is not deleted.
        if (memDc != 0)
            SelectObject(memDc, GetStockObject(SYSTEM_FONT));
        if (titleFont != 0) { DeleteObject(titleFont); titleFont = 0; }
        if (messageFont != 0) { DeleteObject(messageFont); messageFont = 0; }
        fontDpi = 0;
    }

    private void FreeGraphicsResources()
    {
        FreeBitmap();
        FreeFonts();
        if (memDc != 0) { DeleteDC(memDc); memDc = 0; }
        if (borderBrush != 0) { DeleteObject(borderBrush); borderBrush = 0; }
        if (bgBrush != 0) { DeleteObject(bgBrush); bgBrush = 0; }
        if (trackBrush != 0) { DeleteObject(trackBrush); trackBrush = 0; }
        if (accentBrush != 0) { DeleteObject(accentBrush); accentBrush = 0; }
    }

    /// <summary>
    /// Where the card's top-left corner goes: inside the top-right corner of the work area it was
    /// given, by its own width plus the margin. The one line that decides whether the card lands on the
    /// game's monitor or somewhere else, and therefore worth testing against a second monitor's
    /// rectangle.
    /// </summary>
    internal static (int x, int y) CornerInWorkArea(int workRight, int workTop, int width, int margin) =>
        (workRight - margin - width, workTop + margin);

    /// <summary>
    /// The effective DPI of a monitor, or 96 when it cannot be determined -- which is the right
    /// default because 96 is the scale every measurement above is expressed in, so "unknown" means
    /// "as designed" rather than "wrong".
    /// </summary>
    private uint MonitorDpi(nint monitor)
    {
        if (monitor != 0 &&
            GetDpiForMonitor(monitor, MDT_EFFECTIVE_DPI, out var x, out _) == 0 /* S_OK */ && x > 0)
            return x;

        // shcore is Win8.1+ and refuses to answer before the window exists; the window's own DPI is
        // the same number on a per-monitor-aware process.
        if (hwnd != 0 && GetDpiForWindow(hwnd) is var fromWindow and > 0)
            return fromWindow;

        return GetDpiForSystem() is var fromSystem and > 0 ? fromSystem : 96;
    }

    private nint WndProc(nint hWnd, int message, nint wParam, nint lParam)
    {
        switch (message)
        {
            case WM_SHOW:
                BeginShow();
                return 0;
            case WM_TIMER when wParam == TimerId:
                StepAnimation();
                return 0;
            case WM_STOP:
                DestroyWindow(hWnd);
                return 0;
            case WM_DESTROY:
                PostQuitMessage(0);
                return 0;

            // Anything that would activate this window is refused here rather than prevented by
            // style alone: WS_EX_NOACTIVATE covers the ShowWindow calls, and MA_NOACTIVATE covers the
            // one path styles do not -- a click. Even though the window is WS_EX_TRANSPARENT, a click
            // on the very edge or during the fade still asks for activation, and taking focus off a
            // running game (which in fullscreen means a mode switch or a stutter) is exactly what a
            // notification must never do. Returning 3 instead of calling DefWindowProc is what makes
            // the window unfocusable by mouse.
            case WM_MOUSEACTIVATE:
                return MA_NOACTIVATE;

            // The scaling of the monitor under the card was changed. A hidden card needs nothing: the
            // next one is laid out for its monitor anyway. The rectangle Windows suggests is ignored on
            // purpose: it is meant for a resizable window, and this one's size follows from its text.
            case WM_DPICHANGED:
                if (!fade.IsOver(Environment.TickCount64))
                    PlaceCard(shown, MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST), (uint)(wParam.ToInt64() & 0xFFFF));
                return 0;

            default:
                return DefWindowProc(hWnd, message, wParam, lParam);
        }
    }

    /// <summary>Lays the card out for a monitor, moves the window into its top-right corner and draws it.</summary>
    private void PlaceCard(NotificationPayload payload, nint monitor, uint dpi)
    {
        Prepare(payload, dpi);

        // The work area, not the whole monitor: the taskbar is part of the screen and the card must not
        // sit under it. This monitor's one: SPI_GETWORKAREA only knows the primary screen.
        var work = WorkAreaOf(monitor);
        var margin = (int)MathF.Round(CardLayout.DesignMargin * dpi / 96f);
        (posX, posY) = CornerInWorkArea(work.right, work.top, layout.Width, margin);

        // SWP_NOZORDER keeps TOPMOST without re-asserting it, SWP_NOACTIVATE keeps the game focused:
        // this is a reposition, not an activation.
        SetWindowPos(hwnd, 0, posX, posY, layout.Width, layout.Height, SWP_NOZORDER | SWP_NOACTIVATE);
        RenderCard();
    }

    private void BeginShow()
    {
        // The monitor the player is looking at: the one with the foreground window (the game), not the
        // primary one. Asked per card, because the game may have moved since the last one. NEAREST
        // rather than NULL: that window can be gone by now, and any real screen beats none.
        var payload = pendingPayload;
        var monitor = MonitorFromWindow(GetForegroundWindow(), MONITOR_DEFAULTTONEAREST);
        PlaceCard(payload, monitor, MonitorDpi(monitor));

        var now = Environment.TickCount64;
        fade.Show(payload, now);
        ShowWindow(hwnd, SW_SHOWNOACTIVATE);
        SetTimer(hwnd, TimerId, TimerIntervalMs, 0);
        Paint(fade.Alpha(now));
    }

    private Rect WorkAreaOf(nint monitor)
    {
        var work = new Rect();
        if (!GetMonitorInfo(monitor, ref work) &&
            !SystemParametersInfo(SPI_GETWORKAREA, 0, ref work, 0))
        {
            work = new Rect
            {
                right = GetSystemMetrics(SM_CXSCREEN),
                bottom = GetSystemMetrics(SM_CYSCREEN),
            };
        }
        return work;
    }

    private void StepAnimation()
    {
        var now = Environment.TickCount64;
        if (fade.IsOver(now))
        {
            KillTimer(hwnd, TimerId);
            ShowWindow(hwnd, SW_HIDE);
            return;
        }

        // The indeterminate sweep moves with every tick; any other card only changes while it fades.
        var alpha = fade.Alpha(now);
        if (shown.Indeterminate)
            RenderCard();
        else if (alpha == paintedAlpha)
            return;

        Paint(alpha);
    }

    /// <summary>Pushes the current bitmap to the layered window at this opacity.</summary>
    private unsafe void Paint(int alpha)
    {
        if (memDc == 0 || bitsPtr == 0)
            return;

        var dst = new Point { x = posX, y = posY };
        var src = new Point { x = 0, y = 0 };
        var size = new Size { cx = layout.Width, cy = layout.Height };
        var blend = new BlendFunction
        {
            BlendOp = AC_SRC_OVER,
            BlendFlags = 0,
            SourceConstantAlpha = (byte)alpha,
            AlphaFormat = AC_SRC_ALPHA,
        };

        UpdateLayeredWindow(hwnd, 0, &dst, &size, memDc, &src, 0, &blend, ULW_ALPHA);
        paintedAlpha = alpha;
    }

    /// <summary>
    /// Draws the current card into the DIB. The shape, the text and the progress bar are drawn by GDI,
    /// which leaves the alpha byte at zero; a final managed pass then sets alpha to 255 inside the
    /// rounded rectangle and 0 in the corners, so the result is correct regardless of what GDI left
    /// behind.
    /// </summary>
    private unsafe void RenderCard()
    {
        if (memDc == 0 || bitsPtr == 0)
            return;

        var width = layout.Width;
        var height = layout.Height;
        var border = layout.Border;
        var diameter = layout.CornerRadius * 2;
        new Span<byte>((void*)bitsPtr, width * height * 4).Clear();

        // GDI's round-rect region is exclusive of its right and bottom edges: CreateRoundRectRgn(0, 0,
        // W, H) covers x in [0, W-1] but y only up to H-2, so the last row and column of the card
        // were never painted -- the bottom border came out transparent black against a dark game.
        // The +1 makes the region reach the final pixel; the interior is inset the same way, so the
        // hairline keeps its 1 px thickness on all four sides.
        var outer = CreateRoundRectRgn(0, 0, width + 1, height + 1, diameter, diameter);
        var inner = CreateRoundRectRgn(border, border, width - border + 1, height - border + 1,
            diameter - border * 2, diameter - border * 2);

        FillRgn(memDc, outer, borderBrush); // hairline border ring
        FillRgn(memDc, inner, bgBrush);     // dark interior
        DeleteObject(outer);
        DeleteObject(inner);

        SetBkMode(memDc, TRANSPARENT_BK);
        SetTextAlign(memDc, TA_BASELINE);
        DrawLine(layout.Title, titleFont, TitleColor);
        foreach (var line in layout.Message)
            DrawLine(line, messageFont, MessageColor);
        if (layout.Bar is { } bar)
            DrawProgress(bar);

        // GDI collects drawing calls and may run them later. Without this the ones still waiting would
        // land after the pass below and take the alpha it sets away again.
        GdiFlush();

        // Per-pixel alpha: opaque inside the rounded rectangle, transparent in the corners.
        var pixels = (byte*)bitsPtr;
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
                pixels[(y * width + x) * 4 + 3] = InsideRoundedRect(x, y) ? (byte)255 : (byte)0;
        }
    }

    private void DrawLine(CardLine line, nint font, uint color)
    {
        SelectObject(memDc, font);
        SetTextColor(memDc, color);
        TextOut(memDc, layout.TextX, line.Baseline, line.Text, line.Text.Length);
    }

    /// <summary>The progress strip: a rounded track, and the fill (or the sweep pill) drawn over it.</summary>
    private void DrawProgress(CardBar bar)
    {
        var length = bar.Right - bar.Left;
        var thickness = bar.Bottom - bar.Top;
        FillPill(bar.Left, bar.Top, bar.Right, bar.Bottom, trackBrush);

        if (shown.Indeterminate)
        {
            // A quarter-width pill gliding back and forth: honest motion for an unknown total.
            var pillWidth = Math.Max(thickness, length / 4);
            var period = 1600;
            var t = (Environment.TickCount64 % period) / (double)(period / 2);
            if (t > 1)
                t = 2 - t; // ping-pong
            var left = bar.Left + (int)((length - pillWidth) * t);
            FillPill(left, bar.Top, left + pillWidth, bar.Bottom, accentBrush);
        }
        else if (shown.Progress is { } progress)
        {
            var fillWidth = (int)(length * Math.Clamp(progress, 0, 1));
            if (fillWidth > 0)
                FillPill(bar.Left, bar.Top, bar.Left + Math.Max(fillWidth, thickness), bar.Bottom, accentBrush);
        }
    }

    /// <summary>One rounded pill; the +1s extend the region to the final pixel, like the card's own ring.</summary>
    private void FillPill(int x0, int y0, int x1, int y1, nint brush)
    {
        var diameter = y1 - y0 + 1;
        var region = CreateRoundRectRgn(x0, y0, x1 + 1, y1 + 1, diameter, diameter);
        FillRgn(memDc, region, brush);
        DeleteObject(region);
    }

    /// <summary>
    /// Draws the payloads one after another, the way the screen would get them, and returns the last
    /// card's layout and BGRA pixels, so a test can assert on what was drawn and not only on the numbers
    /// the layout computed. The pixels are read with the row length the bitmap really has, which is what
    /// UpdateLayeredWindow does.
    ///
    /// No window is created, and the DC, the DIB and the fonts are made and freed on the calling thread,
    /// because a GDI DC may only be deleted by the thread that created it.
    /// </summary>
    internal unsafe (CardLayout Layout, byte[] Pixels) RenderForTest(uint dpi, params ReadOnlySpan<NotificationPayload> payloads)
    {
        CreateGraphicsResources();
        try
        {
            foreach (var payload in payloads)
            {
                Prepare(payload, dpi);
                RenderCard();
            }

            if (bitsPtr == 0 || bitmapWidth < layout.Width || bitmapHeight < layout.Height)
                throw new InvalidOperationException(
                    $"a {layout.Width}x{layout.Height} card was left with a {bitmapWidth}x{bitmapHeight} bitmap");

            var row = layout.Width * 4;
            var pixels = new byte[row * layout.Height];
            for (var y = 0; y < layout.Height; y++)
                new ReadOnlySpan<byte>((byte*)bitsPtr + y * bitmapWidth * 4, row).CopyTo(pixels.AsSpan(y * row));
            return (layout, pixels);
        }
        finally
        {
            FreeGraphicsResources();
        }
    }

    /// <summary>Whether (x, y), a pixel of the card, lies inside its rounded rectangle.</summary>
    private bool InsideRoundedRect(int x, int y)
    {
        var (width, height, r) = (layout.Width, layout.Height, layout.CornerRadius);
        var cx = x < r ? r : (x >= width - r ? width - 1 - r : -1);
        var cy = y < r ? r : (y >= height - r ? height - 1 - r : -1);
        if (cx >= 0 && cy >= 0)
        {
            var dx = x - cx;
            var dy = y - cy;
            return dx * dx + dy * dy <= r * r;
        }

        return true;
    }


    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int x; public int y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Size { public int cx; public int cy; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int left; public int top; public int right; public int bottom; }

    /// <summary>MONITORINFO: rcWork is the work area, i.e. the screen minus the taskbar.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int cbSize;
        public Rect rcMonitor;
        public Rect rcWork;
        public uint dwFlags;
    }

    /// <summary>
    /// The work area of a monitor, i.e. the screen minus taskbars and docked appbars. This is what
    /// positions the card: SPI_GETWORKAREA only ever reports the primary display, which is the very
    /// limitation being removed here.
    /// </summary>
    private static bool GetMonitorInfo(nint monitor, ref Rect work)
    {
        var info = new MonitorInfo { cbSize = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfoW(monitor, ref info))
            return false;

        work = info.rcWork;
        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BlendFunction
    {
        public byte BlendOp;
        public byte BlendFlags;
        public byte SourceConstantAlpha;
        public byte AlphaFormat;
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

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate nint WndProcDelegate(nint hWnd, int message, nint wParam, nint lParam);


    [LibraryImport("user32.dll", EntryPoint = "RegisterClassExW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial ushort RegisterClassEx(ref WindowClassEx windowClass);

    [LibraryImport("user32.dll", EntryPoint = "CreateWindowExW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial nint CreateWindowEx(
        int exStyle, string className, string windowName, int style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);

    [LibraryImport("user32.dll", EntryPoint = "DefWindowProcW")]
    private static partial nint DefWindowProc(nint hWnd, int message, nint wParam, nint lParam);

    [LibraryImport("user32.dll", EntryPoint = "SetWindowPos", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowPos(
        nint hWnd, nint insertAfter, int x, int y, int cx, int cy, uint flags);

    [LibraryImport("user32.dll", EntryPoint = "GetForegroundWindow")]
    private static partial nint GetForegroundWindow();

    [LibraryImport("user32.dll", EntryPoint = "MonitorFromWindow")]
    private static partial nint MonitorFromWindow(nint hWnd, uint flags);

    [LibraryImport("user32.dll", EntryPoint = "GetMonitorInfoW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);

    [LibraryImport("shcore.dll", EntryPoint = "GetDpiForMonitor")]
    private static partial int GetDpiForMonitor(nint monitor, uint dpiType, out uint dpiX, out uint dpiY);

    [LibraryImport("user32.dll", EntryPoint = "GetDpiForWindow")]
    private static partial uint GetDpiForWindow(nint hWnd);

    [LibraryImport("user32.dll", EntryPoint = "GetDpiForSystem")]
    private static partial uint GetDpiForSystem();

    [LibraryImport("user32.dll", EntryPoint = "GetMessageW")]
    private static partial int GetMessage(out Msg message, nint hWnd, uint min, uint max);

    [LibraryImport("user32.dll", EntryPoint = "TranslateMessage")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TranslateMessage(ref Msg message);

    [LibraryImport("user32.dll", EntryPoint = "DispatchMessageW")]
    private static partial nint DispatchMessage(ref Msg message);

    [LibraryImport("user32.dll", EntryPoint = "PostQuitMessage")]
    private static partial void PostQuitMessage(int code);

    [LibraryImport("user32.dll", EntryPoint = "DestroyWindow")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyWindow(nint hWnd);

    [LibraryImport("user32.dll", EntryPoint = "PostMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostMessage(nint hWnd, int message, nint wParam, nint lParam);

    [LibraryImport("user32.dll", EntryPoint = "SetTimer")]
    private static partial nint SetTimer(nint hWnd, nint idEvent, uint elapse, nint timerProc);

    [LibraryImport("user32.dll", EntryPoint = "KillTimer")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool KillTimer(nint hWnd, nint idEvent);

    [LibraryImport("user32.dll", EntryPoint = "ShowWindow")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShowWindow(nint hWnd, int command);

    [LibraryImport("user32.dll", EntryPoint = "UpdateLayeredWindow", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool UpdateLayeredWindow(
        nint hwnd, nint hdcDst, Point* pptDst, Size* psize,
        nint hdcSrc, Point* pptSrc, uint crKey, BlendFunction* pblend, uint dwFlags);

    [LibraryImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SystemParametersInfo(uint action, uint param, ref Rect rect, uint winini);

    [LibraryImport("user32.dll", EntryPoint = "GetSystemMetrics")]
    private static partial int GetSystemMetrics(int index);

    [LibraryImport("gdi32.dll", EntryPoint = "GetTextExtentPoint32W", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetTextExtentPoint32(nint hdc, string text, int length, out Size size);


    [LibraryImport("user32.dll", EntryPoint = "GetDC")]
    private static partial nint GetDC(nint hWnd);

    [LibraryImport("user32.dll", EntryPoint = "ReleaseDC")]
    private static partial int ReleaseDC(nint hWnd, nint hdc);

    [LibraryImport("gdi32.dll", EntryPoint = "CreateCompatibleDC")]
    private static partial nint CreateCompatibleDC(nint hdc);

    [LibraryImport("gdi32.dll", EntryPoint = "CreateDIBSection", SetLastError = true)]
    private static unsafe partial nint CreateDIBSection(
        nint hdc, BitmapInfoHeader* pbmi, uint usage, out nint bits, nint section, uint offset);

    [LibraryImport("gdi32.dll", EntryPoint = "SelectObject")]
    private static partial nint SelectObject(nint hdc, nint h);

    [LibraryImport("gdi32.dll", EntryPoint = "DeleteObject")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteObject(nint h);

    [LibraryImport("gdi32.dll", EntryPoint = "DeleteDC")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteDC(nint hdc);

    [LibraryImport("gdi32.dll", EntryPoint = "CreateSolidBrush")]
    private static partial nint CreateSolidBrush(uint color);

    [LibraryImport("gdi32.dll", EntryPoint = "CreateRoundRectRgn")]
    private static partial nint CreateRoundRectRgn(int x1, int y1, int x2, int y2, int w, int h);

    [LibraryImport("gdi32.dll", EntryPoint = "FillRgn")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FillRgn(nint hdc, nint hrgn, nint hbr);

    [LibraryImport("gdi32.dll", EntryPoint = "SetBkMode")]
    private static partial int SetBkMode(nint hdc, int mode);

    [LibraryImport("gdi32.dll", EntryPoint = "SetTextAlign")]
    private static partial uint SetTextAlign(nint hdc, uint align);

    [LibraryImport("gdi32.dll", EntryPoint = "GetStockObject")]
    private static partial nint GetStockObject(int index);

    [LibraryImport("gdi32.dll", EntryPoint = "GdiFlush")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GdiFlush();

    [LibraryImport("gdi32.dll", EntryPoint = "SetTextColor")]
    private static partial uint SetTextColor(nint hdc, uint color);

    [LibraryImport("gdi32.dll", EntryPoint = "CreateFontW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateFont(
        int height, int width, int escapement, int orientation, int weight,
        uint italic, uint underline, uint strikeOut, uint charSet,
        uint outPrecision, uint clipPrecision, uint quality, uint pitchAndFamily, string face);

    [LibraryImport("gdi32.dll", EntryPoint = "TextOutW", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TextOut(nint hdc, int x, int y, string text, int count);

    [LibraryImport("kernel32.dll", EntryPoint = "GetModuleHandleW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint GetModuleHandle(string? name);
}

