#if LINUX
using System.Diagnostics;

namespace Clippy;

/// <summary>
/// ffmpeg's stderr, written to a capped file. The lines arrive on a thread pool thread, where an
/// exception ends the process, so a log that cannot be written -- a full disk, above all -- is given
/// up instead of taking the recorder and its replay with it. The pipe is read either way, or ffmpeg
/// would block on it.
/// </summary>
internal sealed class LinuxDebugLog : IDisposable
{
    private readonly object gate = new();
    private StreamWriter? writer;

    private LinuxDebugLog() { }

    public static LinuxDebugLog Attach(Process process, string path)
    {
        var log = new LinuxDebugLog();
        try
        {
            log.writer = LogPaths.CreateCapped(path);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"ffmpeg: no debug log this time ({ex.Message}).");
        }
        process.ErrorDataReceived += (_, e) => log.Write(e.Data);
        process.BeginErrorReadLine();
        return log;
    }

    private void Write(string? line)
    {
        lock (gate)
        {
            if (line is null || writer is null)
                return;
            try
            {
                writer.WriteLine(line);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"ffmpeg: the debug log ends here ({ex.Message}).");
                Close();
            }
        }
    }

    public void Dispose()
    {
        lock (gate)
            Close();
    }

    private void Close()
    {
        try { writer?.Dispose(); }
        catch (Exception) { /* its last lines did not fit either */ }
        writer = null;
    }
}
#endif
