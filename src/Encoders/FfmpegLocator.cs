namespace Clippy;

/// <summary>
/// Where the ffmpeg executable lives.
///
/// A portable install is the point: dropping ffmpeg.exe next to Clippy.exe has to win over anything
/// on PATH, so the whole folder can be copied to another PC and work there. Falling back to the bare
/// name keeps the developer's installed ffmpeg working with no extra setup.
/// </summary>
internal static class FfmpegLocator
{
    private static readonly string FileName = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";

    /// <summary>
    /// What to hand to ProcessStartInfo: the full path of the copy next to the binary when there is one,
    /// else the bare "ffmpeg" for the system PATH. Looked up every time: somebody who is told that ffmpeg
    /// is missing puts it there while the program runs.
    /// </summary>
    public static string Executable =>
        Path.Combine(AppContext.BaseDirectory, FileName) is var bundled && File.Exists(bundled) ? bundled : "ffmpeg";

    /// <summary>Whether there is an ffmpeg to start. Only looks for the file, so a menu can ask.</summary>
    public static bool Present => IsIn(AppContext.BaseDirectory, Environment.GetEnvironmentVariable("PATH"));

    internal static bool IsIn(string programFolder, string? path) =>
        (path ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Prepend(programFolder)
            .Any(folder => File.Exists(Path.Combine(folder.Trim('"'), FileName)));

    /// <summary>
    /// The full path of a bundled ffprobe.exe, or null when there is none next to the binary.
    /// </summary>
    public static string? BundledProbePath => Path.Combine(AppContext.BaseDirectory, "ffprobe.exe");

    /// <summary>
    /// The ffprobe to shell out to: the bundled copy when present, else the bare name for PATH.
    /// Same precedence rule as ffmpeg, so a portable folder carries both or neither.
    /// </summary>
    public static string ProbeExecutable
    {
        get
        {
            var bundled = BundledProbePath;
            return File.Exists(bundled) ? bundled : "ffprobe";
        }
    }

    /// <summary>
    /// Whether ffprobe can actually be launched, checked once.
    ///
    /// "Is the file there" and "does it run" are different questions: a bare "ffprobe" that PATH
    /// cannot resolve throws Win32Exception from Process.Start rather than returning null, and that
    /// exception was taking the whole selftest down with it. A Windows CI agent has neither ffmpeg
    /// nor ffprobe installed, so the self-test has to be able to say "skipped" instead.
    /// </summary>
    public static bool ProbeAvailable
    {
        get
        {
            if (probeAvailable is not null)
                return probeAvailable.Value;

            try
            {
                var probe = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = ProbeExecutable,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                };
                probe.ArgumentList.Add("-version");

                using var process = System.Diagnostics.Process.Start(probe);
                if (process is null)
                {
                    probeAvailable = false;
                }
                else
                {
                    process.WaitForExit(10_000);
                    probeAvailable = true;
                }
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                Console.WriteLine($"ffprobe: not runnable ({ex.GetType().Name}: {ex.Message})");
                probeAvailable = false;
            }

            return probeAvailable.Value;
        }
    }

    private static bool? probeAvailable;
}
