#if LINUX
using System.Diagnostics;

namespace Clippy;

/// <summary>
/// The Linux backend's own rules, as far as they need neither a desktop nor a sound server: what is
/// tried again after a failure, and what is given up.
/// </summary>
internal static class LinuxSelfTest
{
    public static int Run()
    {
        var failures = 0;
        failures += Check("video: a display that cannot be captured is reported, not retried forever", MissingDisplayIsReported);

        Console.WriteLine(failures == 0 ? "LINUX SELFTEST: OK" : $"LINUX SELFTEST: FAILED ({failures})");
        return failures;
    }

    private static int Check(string name, Func<string?> test)
    {
        try
        {
            var error = test();
            Console.WriteLine(error is null ? $"[ OK ] {name}" : $"[FAIL] {name}: {error}");
            return error is null ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[FAIL] {name}: {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
    }

    /// <summary>
    /// Runs the real fallbacks against a display that does not exist, with whatever this machine has of
    /// gst and ffmpeg: every one of them has to end in a plain no.
    /// </summary>
    private static string? MissingDisplayIsReported()
    {
        var folder = Directory.CreateTempSubdirectory("clippy-linux-test-").FullName;
        var display = Environment.GetEnvironmentVariable("DISPLAY");
        Environment.SetEnvironmentVariable("DISPLAY", ":4711");
        try
        {
            var ring = new RingBuffer(LinuxVideoPipeline.RamHeadSeconds, isVideo: true);
            var pipeline = new LinuxVideoPipeline(Stopwatch.StartNew());
            var started = true;
            var start = new Thread(() => started = pipeline.StartDirect(new ClippyConfig(), folder, new LinuxVideoHistory(ring, null)))
            {
                IsBackground = true,
            };
            start.Start();
            var ended = start.Join(30_000);
            pipeline.Dispose();
            start.Join();
            return !ended ? "still trying after 30 s" : started ? "reported as running" : null;
        }
        finally
        {
            Environment.SetEnvironmentVariable("DISPLAY", display);
            Directory.Delete(folder, recursive: true);
        }
    }
}
#endif
