using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Clippy;

internal sealed class MonitorUnavailableException()
    : InvalidOperationException("The selected monitor is unavailable.") { }

internal static partial class CaptureInterop
{
    private const uint MonitorDefaultToPrimary = 1;

    private static readonly Guid GraphicsCaptureItemIid = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    private static readonly Guid Texture2DIid = new("6F15AAF2-D208-4E89-9AB4-489535D34F9C");

    /// <summary>
    /// Waits between CreateForMonitor tries, in milliseconds. One extra try follows the last delay,
    /// so the loop runs four times over about two and a half seconds.
    /// </summary>
    /// <remarks>
    /// A healthy machine pays nothing: the first try returns and no sleep ever happens. The delays
    /// only run on a machine whose display topology is mid-churn, and a couple of seconds is what
    /// a monitor waking up or an HDR flip needs to settle.
    /// </remarks>
    private static readonly int[] MonitorCreateRetryDelaysMs = [250, 750, 1500];

    /// <summary>The primary monitor, or 0 when Windows has none right now.</summary>
    public static nint PrimaryMonitor()
    {
        var monitor = MonitorFromPoint(new Point { X = 0, Y = 0 }, MonitorDefaultToPrimary);
        return IsMonitorEnumerated(monitor) ? monitor : 0;
    }

    public static GraphicsCaptureItem CreateItemForMonitor(string id, out WindowsDisplay display)
    {
        WindowsDisplay? Resolve()
        {
            var selected = WindowsDisplays.Resolve(WindowsDisplays.Enumerate(), id);
            if (selected is null && id != "")
                throw new MonitorUnavailableException();
            return selected;
        }

        // WGC re-validates the HMONITOR against its own view of the display topology, and that view
        // can disagree with user32's for a while: right after the monitor sleeps, after an HDR or
        // resolution change, and on some Windows 11 24H2 builds where Microsoft confirmed
        // CreateForMonitor returning E_INVALIDARG for handles EnumDisplayMonitors still reports --
        // a Windows bug, not a caller error. The field report fixed itself by restarting the app:
        // the fresh process re-read the topology. Retrying here is that same restart, minus asking
        // the user to do anything -- each attempt re-fetches the handle and re-checks it against
        // the current enumeration, so once the display settles the next try goes through.
        string lastProblem;
        for (var attempt = 0; ; attempt++)
        {
            if (Resolve() is not { } selected)
            {
                lastProblem = "there is no primary HMONITOR in the live display enumeration (the topology may be changing).";
            }
            else
            {
                using var factory = ActivationFactory.Get("Windows.Graphics.Capture.GraphicsCaptureItem");
                var interop = factory.AsInterface<IGraphicsCaptureItemInterop>();

                var hresult = interop.CreateForMonitor(selected.Handle, GraphicsCaptureItemIid, out var item);
                if (hresult >= 0)
                {
                    try
                    {
                        // Windows can reuse HMONITOR during a topology change. Never start a
                        // session on an item whose mapping changed while WGC opened it.
                        if (Resolve() == selected)
                        {
                            display = selected;
                            return MarshalInspectable<GraphicsCaptureItem>.FromAbi(item)!;
                        }
                        lastProblem = "the monitor changed during capture initialization.";
                    }
                    finally
                    {
                        MarshalInspectable<GraphicsCaptureItem>.DisposeAbi(item);
                    }
                }

                else
                {
                    lastProblem = $"CreateForMonitor failed with 0x{hresult:X8} " +
                                  $"({Marshal.GetExceptionForHR(hresult)?.Message}).";
                }
            }

            if (attempt >= MonitorCreateRetryDelaysMs.Length)
                throw new InvalidOperationException(
                    $"Windows.Graphics.Capture refused the selected monitor after " +
                    $"{MonitorCreateRetryDelaysMs.Length + 1} tries: {lastProblem} " +
                    "E_INVALIDARG on a valid monitor is the known Windows bug (confirmed by Microsoft on some " +
                    "Windows 11 24H2 builds; it also happens right after the display wakes or the topology " +
                    "changes). Updating the display driver, or replugging the display, usually clears it.");

            Console.WriteLine($"Capture: monitor item attempt {attempt + 1} failed: {lastProblem} Retrying.");
            Thread.Sleep(MonitorCreateRetryDelaysMs[attempt]);
        }
    }

    /// <summary>
    /// Checks the handle against the enumeration user32 has right now, the way Chromium checks
    /// before its own CreateForMonitor call: a handle user32 no longer lists would be wasted on
    /// WGC, and the check separates "stale handle, refetch it" from "valid handle, Windows just
    /// refuses it".
    /// </summary>
    private static unsafe bool IsMonitorEnumerated(nint monitor)
    {
        // Two slots in unmanaged memory: [0] the handle being looked for, [1] set to 1 when the
        // callback sees it. An UnmanagedCallersOnly callback cannot reach managed state, so the
        // outcome travels through the LPARAM.
        var state = stackalloc nint[2];
        state[0] = monitor;
        state[1] = 0;
        EnumDisplayMonitors(nint.Zero, nint.Zero, &MonitorEnumCallback, (nint)state);
        return state[1] != 0;
    }

    [UnmanagedCallersOnly]
    private static unsafe int MonitorEnumCallback(nint monitor, nint hdc, nint rect, nint state)
    {
        var slots = (nint*)state;
        if (monitor == slots[0])
            slots[1] = 1;
        return 1; // keep enumerating
    }

    public static IDirect3DDevice CreateDirect3DDevice(ID3D11Device d3d11Device)
    {
        using var dxgiDevice = d3d11Device.QueryInterface<IDXGIDevice>();
        ThrowIfFailed(CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice.NativePointer, out var device));
        try
        {
            return MarshalInspectable<IDirect3DDevice>.FromAbi(device)!;
        }
        finally
        {
            MarshalInspectable<IDirect3DDevice>.DisposeAbi(device);
        }
    }

    public static ID3D11Texture2D GetTexture(IDirect3DSurface surface)
    {
        var access = surface.As<IDirect3DDxgiInterfaceAccess>();
        ThrowIfFailed(access.GetInterface(Texture2DIid, out var texture));
        return new ID3D11Texture2D(texture);
    }

    private static void ThrowIfFailed(int hresult)
    {
        if (hresult < 0)
            Marshal.ThrowExceptionForHR(hresult);
    }

    [LibraryImport("user32.dll")]
    private static partial nint MonitorFromPoint(Point point, uint flags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool EnumDisplayMonitors(nint hdc, nint clipRect,
        delegate* unmanaged<nint, nint, nint, nint, int> callback, nint data);

    [LibraryImport("d3d11.dll", EntryPoint = "CreateDirect3D11DeviceFromDXGIDevice")]
    private static partial int CreateDirect3D11DeviceFromDXGIDevice(nint dxgiDevice, out nint direct3DDevice);

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [GeneratedComInterface]
    [Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal partial interface IGraphicsCaptureItemInterop
    {
        [PreserveSig]
        int CreateForWindow(nint window, in Guid iid, out nint result);

        [PreserveSig]
        int CreateForMonitor(nint monitor, in Guid iid, out nint result);
    }

    [GeneratedComInterface]
    [Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal partial interface IDirect3DDxgiInterfaceAccess
    {
        [PreserveSig]
        int GetInterface(in Guid iid, out nint result);
    }
}
