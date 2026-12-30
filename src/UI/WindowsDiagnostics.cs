#if WINDOWS
using System.Runtime.InteropServices;

namespace Clippy;

public sealed partial class TrayIcon
{
    // Allowlist only. Even preference strings may have come from a hand-edited file.
    internal string Diagnostics()
    {
        var encoder = startupVideo.Encoder switch
        {
            "nvenc_direct" => "Direct NVENC",
            "h264_nvenc" => "FFmpeg NVENC",
            "libx264" => "FFmpeg x264",
            _ => "other",
        };
        var storage = activeStorage == "hybrid" ? "Hybrid" : "Only RAM";
        var codec = startupVideo.Codec == "hevc" ? "HEVC" : "H.264";
        return $"Clippy {UpdateService.CurrentVersion}\r\nWindows {Environment.OSVersion.Version}\r\n" +
            $"Capture: Windows.Graphics.Capture\r\nStatus: {(recordingStatus?.Invoke() ?? default).Label}\r\n" +
            $"Storage: {storage}\r\nStartup preferences: {encoder}, {codec}, {startupVideo.Quality.BitrateMbps} Mbps, " +
            $"{TraySettings.ResolutionLabel(startupVideo.Quality.Resolution)}, {startupVideo.Quality.FrameRate} FPS";
    }

    private unsafe bool CopyDiagnostics()
    {
        if (window == 0) return false;
        string text = Diagnostics();
        var memory = GlobalAlloc(2 /* GMEM_MOVEABLE */, (nuint)((text.Length + 1) * sizeof(char)));
        if (memory == 0) return false;
        try
        {
            char* data = (char*)GlobalLock(memory);
            if (data == null) return false;
            text.AsSpan().CopyTo(new Span<char>(data, text.Length));
            data[text.Length] = '\0';
            GlobalUnlock(memory);

            if (OpenClipboard(window) == 0) return false;
            try
            {
                if (EmptyClipboard() == 0 || SetClipboardData(13 /* CF_UNICODETEXT */, memory) == 0)
                    return false;
                memory = 0; // Ownership passed to Windows.
                return true;
            }
            finally { CloseClipboard(); }
        }
        finally { if (memory != 0) GlobalFree(memory); }
    }

    [LibraryImport("kernel32.dll")] private static partial nint GlobalAlloc(uint flags, nuint bytes);
    [LibraryImport("kernel32.dll")] private static partial nint GlobalLock(nint memory);
    [LibraryImport("kernel32.dll")] private static partial int GlobalUnlock(nint memory);
    [LibraryImport("kernel32.dll")] private static partial nint GlobalFree(nint memory);
    [LibraryImport("user32.dll")] private static partial int OpenClipboard(nint owner);
    [LibraryImport("user32.dll")] private static partial int EmptyClipboard();
    [LibraryImport("user32.dll")] private static partial nint SetClipboardData(uint format, nint memory);
    [LibraryImport("user32.dll")] private static partial int CloseClipboard();
}
#endif
