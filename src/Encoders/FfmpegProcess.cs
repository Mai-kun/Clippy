using System.ComponentModel;
using System.Diagnostics;

namespace Clippy;

internal delegate void FfmpegOutputHandler(ReadOnlySpan<byte> data);

/// <summary>
/// One running ffmpeg: raw data goes in through <see cref="Input"/>, the encoded stream is handed over
/// on a thread of its own, and what ffmpeg says is kept in a log file.
/// </summary>
internal sealed class FfmpegProcess : IDisposable
{
    /// <summary>The pictures it still holds take ffmpeg milliseconds. One that needs longer hangs.</summary>
    private static readonly TimeSpan ExitWait = TimeSpan.FromSeconds(5);

    /// <summary>An error is spread over several lines, with the cause in the first ones.</summary>
    private const int LinesToQuote = 10;

    private readonly string name;
    private readonly Process process;
    private readonly StreamWriter log;
    private readonly Queue<string> lastLines = new();
    private Thread? reader;
    private volatile bool cancelled;

    /// <param name="name">What it encodes, for the log.</param>
    public FfmpegProcess(string name, IEnumerable<string> arguments, string logPath)
    {
        this.name = name;
        process = Launch(arguments, redirectInput: true);
        log = LogPaths.CreateCapped(logPath);
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not { } line)
                return;
            lock (log)
            {
                log.WriteLine(line);
                lastLines.Enqueue(line);
                if (lastLines.Count > LinesToQuote)
                    lastLines.Dequeue();
            }
        };
        process.BeginErrorReadLine();
    }

    public Stream Input => process.StandardInput.BaseStream;

    public bool HasExited => process.HasExited;

    // A pause discards pending frames. Terminate only this encoder child, never the
    // caller's other processes. The normal owner still closes and joins the pipes.
    internal void CancelForPause()
    {
        try
        {
            cancelled = true;
            process.Kill();
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            // A concurrent resize can already have retired this encoder.
        }
    }

    /// <summary>Starts an ffmpeg. A bare Win32Exception names neither ffmpeg nor what to do about it.</summary>
    public static Process Launch(IEnumerable<string> arguments, bool redirectInput)
    {
        var startInfo = new ProcessStartInfo(FfmpegLocator.Executable, arguments)
        {
            UseShellExecute = false,
            RedirectStandardInput = redirectInput,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
        };
        try
        {
            return Process.Start(startInfo) ?? throw new InvalidOperationException("ffmpeg did not start.");
        }
        catch (Win32Exception ex)
        {
            throw new InvalidOperationException(
                $"ffmpeg could not be started ({ex.Message}). Put ffmpeg.exe next to Clippy.exe or on PATH.", ex);
        }
    }

    /// <summary>Hands the encoded stream over as it comes, until ffmpeg ends.</summary>
    public void StartReading(FfmpegOutputHandler onData)
    {
        var output = process.StandardOutput.BaseStream;
        reader = new Thread(() =>
        {
            var buffer = new byte[64 * 1024];
            try
            {
                int read;
                while ((read = output.Read(buffer, 0, buffer.Length)) > 0)
                    onData(buffer.AsSpan(0, read));
            }
            catch (IOException)
            {
                // The pipe broke. What came through it is in the ring, and Dispose reports why.
            }
        })
        { IsBackground = true, Name = $"clippy-ffmpeg-{name.ToLowerInvariant()}" };
        reader.Start();
    }

    /// <summary>
    /// Ends the input, which makes ffmpeg hand over what it still holds and leave. All of that has been
    /// passed on when this returns.
    /// </summary>
    public void Dispose()
    {
        try
        {
            Input.Close();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // ffmpeg went first; its exit code is reported below.
        }

        var ended = process.WaitForExit(ExitWait);
        if (!ended)
        {
            try
            {
                process.Kill();
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
                // It ended in this very moment.
            }
        }

        // A process that hangs in a driver survives even that. It is left behind, as is its reader.
        if (ended || process.WaitForExit(ExitWait))
        {
            process.WaitForExit(); // without a limit it also waits for the last line ffmpeg said
            reader?.Join();
            log.Dispose();
        }

        if (!ended || (!cancelled && process.ExitCode != 0))
        {
            lock (log)
                UpdateService.LogDiagnostic($"{name}: ffmpeg {(ended ? $"ended with code {process.ExitCode}" : "hung and was stopped")}. " +
                    $"It said: {string.Join(" | ", lastLines)}");
        }

        process.Dispose();
    }
}
