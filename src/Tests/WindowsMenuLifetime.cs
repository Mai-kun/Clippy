#if WINDOWS
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Clippy;

/// <summary>Exercise native menu ownership without starting a tray thread or displaying a popup.</summary>
internal static class WindowsMenuLifetime
{
    internal static void Run(SelfTestResults results)
    {
        results.Check("Tray: power and topology broadcasts reach capture", Broadcasts);
        results.Check("Tray: native menu bitmaps honor DPI, accessibility and disabled rows", Icons);
        results.Check("Tray: destroying menus releases USER and GDI objects", Measure);
    }

    private static void Broadcasts()
    {
        using var tray = new TrayIcon(new ClippyConfig(), () => "", () => { });
        var power = new List<bool>();
        var probes = 0;
        tray.setSuspended = power.Add;
        tray.displayChanged = () => probes++;
        tray.WndProc(0, 0x218, 4, 0);
        tray.WndProc(0, 0x218, 0x12, 0);
        tray.WndProc(0, 0x218, 7, 0); // PBT_APMRESUMESUSPEND after user wake
        tray.WndProc(0, 0x7E, 32, 0);
        tray.WndProc(0, 0x219, 7, 0);
        if (!power.SequenceEqual([true, false]) || probes != 2)
            throw new InvalidOperationException("Power or topology broadcast lost or duplicated.");
    }

    private static unsafe void Icons()
    {
        var config = new ClippyConfig();
        using var tray = new TrayIcon(config, () => "", () => { });
        if (tray.CreateMenuIcons(96, () => true) != null || tray.CreateMenuIcons(96, () => null) != null)
            throw new InvalidOperationException("High contrast or an unknown appearance must omit icons.");

        foreach (var dpi in new uint[] { 96, 120, 144, 192 })
        {
            // Both straight strokes need opaque cores even when they fall between pixels.
            // A translucent grey core fades into the menu on both light and dark backgrounds.
            var size = (int)dpi / 6;
            var pixels = new uint[size * size];
            TrayIcon.MenuIcons.Render(TrayIcon.Glyph.Folder, size, pixels);
            if (pixels[(size / 2) * size + 2 * size / 16] != 0xff7f7f7f ||
                pixels[(13 * size / 16) * size + size / 2] != 0xff7f7f7f)
                throw new InvalidOperationException($"Low-contrast menu strokes at {dpi} DPI.");

            using var icons = tray.CreateMenuIcons(dpi, () => false);
            var menu = tray.BuildMenu([], icons);
            try
            {
                var item = new TrayIcon.MenuIcons.Item { Size = (uint)sizeof(TrayIcon.MenuIcons.Item), Mask = 0x80 };
                if (!GetMenuItemInfoW(menu, 1009, false, ref item) || item.Bitmap != 0)
                    throw new InvalidOperationException("Disabled save should use only native grey text.");
                if (!GetMenuItemInfoW(menu, 1001, false, ref item) || item.Bitmap == 0 ||
                    GetObjectW(item.Bitmap, sizeof(Bitmap), out var bitmap) != sizeof(Bitmap) ||
                    bitmap.Width != dpi / 6 || bitmap.Height != bitmap.Width || bitmap.Depth != 32)
                    throw new InvalidOperationException($"Wrong folder bitmap at {dpi} DPI.");
            }
            finally { DestroyMenu(menu); }
        }

        if (tray.PopupFlags != 0x4102)
            throw new InvalidOperationException("The root popup should request no animation by default.");
        config.TrayMenuAnimations = true;
        if (tray.PopupFlags != 0x0102)
            throw new InvalidOperationException("Native popup animation opt-in changed command tracking.");

        config.TrayMenuIcons = false;
        if (tray.CreateMenuIcons(96, () => throw new InvalidOperationException("Disabled icons checked accessibility.")) != null)
            throw new InvalidOperationException("Icon opt-out ignored.");
    }

    private static void Measure()
    {
        const int warmup = 5, cycles = 1000;
        using var tray = new TrayIcon(new ClippyConfig(), () => "", () => { })
        {
            recordingStatus = () => new RecordingStatus(RecordingState.Recording, 90),
            saveClip = _ => { },
            setPaused = _ => { }
        };
        using var process = Process.GetCurrentProcess();
        var handle = process.Handle;

        // Let the first device enumeration and Win32 initialization finish before taking the baseline.
        BuildAndDestroy(warmup);
        var before = Counts();
        BuildAndDestroy(cycles);
        var after = Counts();
        Console.WriteLine($"       {warmup} warmup, {cycles} measured menus: " +
            $"GDI {before.Gdi} -> {after.Gdi}, USER {before.User} -> {after.User}");
        if (after.Gdi > before.Gdi || after.User > before.User)
            throw new InvalidOperationException("GUI resource counts grew after menu destruction.");

        (int Gdi, int User) Counts() => (Count(handle, 0), Count(handle, 1));

        void BuildAndDestroy(int count)
        {
            for (var i = 1; i <= count; i++)
            {
                using var icons = tray.CreateMenuIcons(96, () => false);
                var menu = tray.BuildMenu(icons: icons);
                if (menu == 0)
                    throw new InvalidOperationException($"BuildMenu failed on menu {i} of {count}.");
                // Exercise lazy device submenus too, as if Audio Settings had opened.
                tray.WndProc(0, 0x0117, GetSubMenu(menu, 11), 0);
                // Windows recursively destroys all submenus owned by the root.
                if (!DestroyMenu(menu))
                    throw new Win32Exception(Marshal.GetLastPInvokeError(), $"DestroyMenu failed on menu {i} of {count}.");
            }
        }
    }

    private static int Count(nint process, int flags)
    {
        var count = GetGuiResources(process, flags);
        // A headless process can legitimately have zero objects of either kind.
        var error = Marshal.GetLastPInvokeError();
        if (count == 0 && error != 0)
            throw new Win32Exception(error);
        return count;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetGuiResources(nint process, int flags);

    [DllImport("user32.dll")]
    private static extern nint GetSubMenu(nint menu, int position);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyMenu(nint menu);

    [StructLayout(LayoutKind.Sequential)]
    private struct Bitmap
    {
        internal int Type, Width, Height, WidthBytes;
        internal ushort Planes, Depth;
        internal nint Bits;
    }

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern int GetObjectW(nint bitmap, int size, out Bitmap data);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool GetMenuItemInfoW(nint menu, uint id, bool byPosition, ref TrayIcon.MenuIcons.Item item);
}
#endif
