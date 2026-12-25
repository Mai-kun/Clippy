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
        failures += Check("supervisor: a first build that fails is tried again", FailedFirstBuildIsRetried);
        failures += Check("supervisor: a caller with a fallback gets its answer at once", FailedFirstBuildIsFinal);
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

    private static string? FailedFirstBuildIsRetried()
    {
        var builds = 0;
        var teardowns = 0;
        using var running = new ManualResetEventSlim();
        var supervisor = new LinuxPipelineSupervisor("Test", () =>
        {
            if (++builds == 1)
                return false;
            running.Set();
            return true;
        }, () => teardowns++);

        if (supervisor.Start(keepTrying: true))
            return "the failed build was reported as running";
        if (!running.Wait(10_000))
            return "it was never built again";
        supervisor.Stop();
        return builds == 2 && teardowns == 2 ? null : $"{builds} builds and {teardowns} teardowns instead of 2 and 2";
    }

    private static string? FailedFirstBuildIsFinal()
    {
        var builds = 0;
        var supervisor = new LinuxPipelineSupervisor("Test", () => { builds++; return false; }, () => { });
        var started = supervisor.Start();
        Thread.Sleep(2500); // the first retry would come after 2 s
        supervisor.Stop();
        return !started && builds == 1 ? null : $"started: {started}, builds: {builds}";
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
