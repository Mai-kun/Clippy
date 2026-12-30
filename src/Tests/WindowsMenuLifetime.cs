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

    private static void Measure()
    {
        const int warmup = 5, cycles = 500;
        using var tray = new TrayIcon(new ClippyConfig(), () => "", () => { });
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
                var menu = tray.BuildMenu();
                if (menu == 0)
                    throw new InvalidOperationException($"BuildMenu failed on menu {i} of {count}.");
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

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyMenu(nint menu);
}
#endif
