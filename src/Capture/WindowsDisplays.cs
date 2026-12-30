#if WINDOWS
using System.Runtime.InteropServices;

namespace Clippy;

internal readonly record struct WindowsDisplay(
    nint Handle, string Id, string Name, int Width, int Height, int Orientation, bool Primary)
{
    internal bool SameSource(WindowsDisplay? other) =>
        other is { } next && Handle == next.Handle && Width == next.Width && Height == next.Height &&
        Orientation == next.Orientation && string.Equals(Id, next.Id, StringComparison.OrdinalIgnoreCase);
}

internal static unsafe partial class WindowsDisplays
{
    // The device interface path identifies a monitor installation. Windows can change it
    // after a port or driver change. A GDI name or HMONITOR can be reassigned to another
    // screen, so neither is a fallback for an explicit choice.
    internal static WindowsDisplay? Resolve(WindowsDisplay[] displays, string id)
    {
        WindowsDisplay? match = null;
        foreach (var display in displays)
        {
            if (id == "" ? !display.Primary : !string.Equals(display.Id, id, StringComparison.OrdinalIgnoreCase))
                continue;
            if (match.HasValue || display.Handle == 0) return null;
            match = display;
        }
        return match;
    }

    internal static WindowsDisplay[] Enumerate()
    {
        // Keep driver queries outside the synchronous native enumeration callback.
        MonitorList monitors = default;
        if (EnumDisplayMonitors(0, 0, &Collect, (nint)(&monitors)) == 0)
            return [];

        var displays = new List<WindowsDisplay>(monitors.Count);
        for (var i = 0; i < monitors.Count; i++)
        {
            var handle = (nint)monitors.Handles[i];
            var info = new MonitorInfo { Size = sizeof(MonitorInfo) };
            if (GetMonitorInfoW(handle, &info) == 0) continue;

            var mode = new DeviceMode { Size = (ushort)sizeof(DeviceMode) };
            if (EnumDisplaySettingsW(info.Device, -1, &mode) == 0)
            {
                mode.Width = info.Right - info.Left;
                mode.Height = info.Bottom - info.Top;
            }

            var name = new string(info.Device);
            if (name.StartsWith(@"\\.\", StringComparison.Ordinal)) name = name[4..];
            var id = "";
            const int getInterfaceName = 1, active = 1;
            var device = new DisplayDevice { Size = sizeof(DisplayDevice) };
            for (var index = 0; EnumDisplayDevicesW(info.Device, index, &device, getInterfaceName) != 0; index++)
            {
                if ((device.Flags & active) == 0) continue;
                // Multiple active targets on one cloned desktop have no independent WGC source.
                if (id != "" || device.Path[127] != '\0' ||
                    !new ReadOnlySpan<char>(device.Path, 128).StartsWith(@"\\?\"))
                {
                    id = "";
                    break;
                }
                id = new string(device.Path);
                name += $" — {new string(device.Description)}";
            }
            displays.Add(new(handle, id, name, mode.Width, mode.Height, mode.Orientation, (info.Flags & 1) != 0));
        }
        return displays.ToArray();
    }

    private struct MonitorList
    {
        public int Count;
        public fixed long Handles[256];
    }

    [UnmanagedCallersOnly]
    private static int Collect(nint handle, nint dc, nint rect, nint data)
    {
        var list = (MonitorList*)data;
        if (list->Count >= 256) return 0;
        list->Handles[list->Count++] = handle;
        return 1;
    }

    // Only the fields used from MONITORINFOEXW, DISPLAY_DEVICEW and DEVMODEW.
    [StructLayout(LayoutKind.Explicit, Size = 104)]
    private struct MonitorInfo
    {
        [FieldOffset(0)] public int Size;
        [FieldOffset(4)] public int Left;
        [FieldOffset(8)] public int Top;
        [FieldOffset(12)] public int Right;
        [FieldOffset(16)] public int Bottom;
        [FieldOffset(36)] public int Flags;
        [FieldOffset(40)] public fixed char Device[32];
    }

    [StructLayout(LayoutKind.Explicit, Size = 840)]
    private struct DisplayDevice
    {
        [FieldOffset(0)] public int Size;
        [FieldOffset(68)] public fixed char Description[128];
        [FieldOffset(324)] public int Flags;
        [FieldOffset(328)] public fixed char Path[128];
    }

    [StructLayout(LayoutKind.Explicit, Size = 220)]
    private struct DeviceMode
    {
        [FieldOffset(68)] public ushort Size;
        [FieldOffset(84)] public int Orientation;
        [FieldOffset(172)] public int Width;
        [FieldOffset(176)] public int Height;
    }

    [LibraryImport("user32.dll")]
    private static partial int EnumDisplayMonitors(nint dc, nint clip,
        delegate* unmanaged<nint, nint, nint, nint, int> callback, nint data);

    [LibraryImport("user32.dll")]
    private static partial int GetMonitorInfoW(nint monitor, MonitorInfo* info);

    [LibraryImport("user32.dll")]
    private static partial int EnumDisplayDevicesW(char* adapter, int index, DisplayDevice* device, int flags);

    [LibraryImport("user32.dll")]
    private static partial int EnumDisplaySettingsW(char* adapter, int mode, DeviceMode* settings);
}
#endif
