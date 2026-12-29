#if WINDOWS
using System.Runtime.InteropServices;

namespace Clippy;

/// <summary>Temporarily opt the native popup into the requested Windows app theme.</summary>
internal sealed unsafe partial class WindowsMenuTheme : IDisposable
{
    internal enum AppMode { Default = 0, AllowDark = 1, ForceDark = 2, ForceLight = 3 }

    // Ordinal 135 had a different signature in 1809. Both exports are undocumented,
    // so leave the native menu alone on unrecognized releases, including future ones.
    internal static AppMode? SelectMode(string theme, Version windows, bool? highContrast)
    {
        if (highContrast != false || windows is not
            { Major: 10, Minor: 0, Build: 18362 or 18363 or (>= 19041 and <= 19045)
                or 22000 or 22621 or 22631 or 26100 or 26200 })
            return null;

        return theme switch
        {
            "dark" => AppMode.ForceDark,
            "light" => AppMode.ForceLight,
            _ => AppMode.AllowDark,
        };
    }

    private nint library;
    private readonly delegate* unmanaged[Stdcall]<AppMode, AppMode> setPreferredAppMode;
    private readonly delegate* unmanaged[Stdcall]<void> flushMenuThemes;
    private readonly AppMode previous;

    internal static WindowsMenuTheme? Apply(string theme)
    {
        if (SelectMode(theme, Environment.OSVersion.Version, HighContrastEnabled()) is not { } mode ||
            !NativeLibrary.TryLoad(Path.Combine(Environment.SystemDirectory, "uxtheme.dll"), out var library))
            return null;

        var set = GetProcAddress(library, 135);
        var flush = GetProcAddress(library, 136);
        if (set == 0 || flush == 0)
        {
            NativeLibrary.Free(library);
            return null;
        }

        return new WindowsMenuTheme(library, set, flush, mode);
    }

    private WindowsMenuTheme(nint library, nint set, nint flush, AppMode mode)
    {
        this.library = library;
        setPreferredAppMode = (delegate* unmanaged[Stdcall]<AppMode, AppMode>)set;
        flushMenuThemes = (delegate* unmanaged[Stdcall]<void>)flush;
        previous = setPreferredAppMode(mode);
        flushMenuThemes();
    }

    public void Dispose()
    {
        if (library == 0)
            return;

        // The preference affects the process. Restore it before dispatching any command.
        setPreferredAppMode(previous);
        flushMenuThemes();
        NativeLibrary.Free(library);
        library = 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HighContrast
    {
        public uint Size;
        public uint Flags;
        public nint DefaultScheme;
    }

    private static bool? HighContrastEnabled()
    {
        const uint SPI_GETHIGHCONTRAST = 0x0042, HCF_HIGHCONTRASTON = 1;
        var info = new HighContrast { Size = (uint)sizeof(HighContrast) };
        if (SystemParametersInfo(SPI_GETHIGHCONTRAST, info.Size, &info, 0) == 0)
            return null;
        if (info.DefaultScheme != 0)
            LocalFree(info.DefaultScheme);
        return (info.Flags & HCF_HIGHCONTRASTON) != 0;
    }

    [LibraryImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
    private static partial int SystemParametersInfo(uint action, uint size, HighContrast* info, uint flags);

    [LibraryImport("kernel32.dll")]
    private static partial nint LocalFree(nint memory);

    [LibraryImport("kernel32.dll")]
    private static partial nint GetProcAddress(nint module, nint ordinal);
}
#endif
