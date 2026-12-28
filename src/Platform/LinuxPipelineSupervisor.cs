#if LINUX
namespace Clippy;

/// <summary>
/// Brings a capture pipeline back after it ended on its own: a suspend, a PipeWire restart, a
/// monitor mode change. On request also one that did not start in the first place.
///
/// The end is noticed on a thread that belongs to the pipeline -- a drain thread, or PipeWire's own
/// loop thread, which the rebuild has to stop and join. So <see cref="Ended"/> only takes a note and
/// returns, and the waiting, the teardown and the rebuild happen on a thread of their own, one at a
/// time, until a build succeeds or <see cref="Stop"/> is called.
///
/// Every source of packets gets a number from <see cref="NextSource"/>. An end reported under an
/// older number is a dead pipeline's last word: a hardware path that failed its probe must not take
/// down the fallback that has replaced it.
/// </summary>
/// <param name="name">"Video" or "Audio", for the log.</param>
/// <param name="build">Starts the pipeline. False when nothing could be started.</param>
/// <param name="tearDown">Stops whatever build started, and returns once its threads are gone.</param>
internal sealed class LinuxPipelineSupervisor(string name, Func<bool> build, Action tearDown)
{
    /// <summary>Held through every build and teardown. Never taken by a pipeline's own threads.</summary>
    private readonly object lifecycle = new();

    /// <summary>Guards the fields below. Never held across anything slow: capture threads take it.</summary>
    private readonly object gate = new();
    private int source;
    private int endedSource = -1;
    private string endReason = "";
    private bool busy; // a build or a restart loop is running, and it will see a new end by itself

    private readonly ManualResetEventSlim stop = new(false);

    // Restarts in a row that brought no data. The wait grows 2, 4, 8 and then stays at 10 s: a
    // pipeline that dies the moment the machine wakes is retried politely, not hammered. After three
    // minutes something is missing for good, such as ffmpeg, and once a minute is enough.
    private int attempts;

    /// <summary>Restarts since the last data, the running one included. 0 during the first build.</summary>
    public int Attempts => Volatile.Read(ref attempts);

    public bool Stopped => stop.IsSet;

    /// <summary>Data flows: whatever ended the previous pipeline, this one lives.</summary>
    public void DataArrived() => Interlocked.Exchange(ref attempts, 0);

    /// <summary>The number the next producer of packets reports its end under. Retires the previous one.</summary>
    public int NextSource()
    {
        lock (gate)
            return ++source;
    }

    /// <summary>A wait inside a build that a Stop cuts short. True when it did.</summary>
    public bool WaitOrStopped(int milliseconds) => stop.Wait(milliseconds);

    /// <param name="keepTrying">
    /// Treat a first build that fails like a pipeline that ended: right after login the sound server
    /// may not be there yet. Without it the caller has something else to put in its place.
    /// </param>
    /// <returns>Whether the first build worked.</returns>
    public bool Start(bool keepTrying = false)
    {
        lock (gate)
            busy = true;
        bool started;
        lock (lifecycle)
            started = !Stopped && Build();

        lock (gate)
        {
            if (!started && keepTrying)
            {
                endedSource = source;
                endReason = "it did not start";
            }
            // One that started may have ended already.
            if ((started || keepTrying) && !Stopped && endedSource == source)
                RunRestarts();
            else
                busy = false;
        }
        return started;
    }

    /// <summary>Called by a pipeline that ended without being asked to. Returns at once.</summary>
    public void Ended(int endedSource, string reason)
    {
        lock (gate)
        {
            if (Stopped || endedSource != source)
                return;
            this.endedSource = endedSource;
            endReason = reason;
            if (busy)
                return;
            busy = true;
            RunRestarts();
        }
    }

    /// <summary>Ends the pipeline and every attempt to bring it back. Returns once it is torn down.</summary>
    public void Stop()
    {
        stop.Set();
        lock (lifecycle)
            tearDown();
    }

    private void RunRestarts() =>
        new Thread(RestartUntilAlive) { IsBackground = true, Name = $"clippy-{name.ToLowerInvariant()}-restart" }.Start();

    private void RestartUntilAlive()
    {
        while (true)
        {
            string reason;
            lock (gate)
            {
                if (Stopped || endedSource != source)
                {
                    busy = false;
                    return;
                }
                reason = endReason;
            }

            var attempt = Interlocked.Increment(ref attempts);
            var delayMs = attempt > 20 ? 60_000 : Math.Min(10_000, 2000 << Math.Min(attempt - 1, 3));
            Console.WriteLine($"{name}: the capture pipeline is not running ({reason}); " +
                $"starting it again in {delayMs / 1000.0:F0} s (attempt {attempt}).");
            if (stop.Wait(delayMs))
                continue;

            lock (lifecycle)
            {
                if (Stopped)
                    continue;
                tearDown();
                if (Build())
                {
                    Console.WriteLine($"{name}: the capture pipeline is back; the replay ring kept its history.");
                    continue;
                }
            }

            lock (gate)
            {
                endedSource = source;
                endReason = "the restart failed";
            }
        }
    }

    private bool Build()
    {
        try
        {
            return build();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"{name}: the capture pipeline could not be built ({ex.GetType().Name}: {ex.Message}).");
            return false;
        }
    }
}
#endif
