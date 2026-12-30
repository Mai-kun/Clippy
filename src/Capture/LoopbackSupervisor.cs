#if WINDOWS
namespace Clippy;

internal delegate void LoopbackPacketHandler(ReadOnlySpan<byte> packet, long qpcPosition);

internal delegate void SupervisedPacketHandler(ILoopbackRecorder source, ReadOnlySpan<byte> packet, long qpcPosition);

/// <summary>One capture stream, of what an endpoint plays or of a microphone. It cannot be restarted once it has ended.</summary>
/// <remarks>
/// <see cref="IDisposable.Dispose"/> waits for the thread that delivers packets, so it must not be
/// called from a callback, nor while holding a lock a callback takes.
/// </remarks>
internal interface ILoopbackRecorder : IDisposable
{
    string DeviceId { get; }

    PcmFormat Format { get; }

    /// <summary>
    /// The gain that undoes a volume applied before loopback, 1 when there is none. Null when it cannot
    /// be told right now, and the last one still applies.
    /// </summary>
    float? ReadGain();

    /// <param name="onPacket">Called on the recorder's own thread.</param>
    /// <param name="onEnded">Called on the recorder's own thread, as the last thing it does.</param>
    void Start(LoopbackPacketHandler onPacket, Action<Exception?> onEnded);
}

/// <summary>How the stream to open relates to the device the user chose.</summary>
internal enum EndpointMatch
{
    /// <summary>It is that device, or the default one if that is the choice.</summary>
    Chosen,

    /// <summary>The device is not there, and the default one is standing in for it.</summary>
    StandIn,

    /// <summary>It is a stream of another kind that belongs to no device; see <see cref="DiscordFilter"/>.</summary>
    NoDevice,
}

/// <summary>The machine's outputs, or its microphones. Everything here may block and may throw.</summary>
internal interface ILoopbackEndpoints
{
    /// <summary>What a config value stands for right now.</summary>
    (string Id, EndpointMatch Match) Resolve(string? target);

    ILoopbackRecorder Open(string deviceId, string reason);

    /// <summary>
    /// Reports changes until disposed. The callbacks run on a Windows audio thread that holds a lock of
    /// its own: they must return at once and not call back into the audio API.
    /// </summary>
    IDisposable Watch(Action defaultChanged, Action deviceArrived);
}

/// <summary>How long the supervisor waits; the self-test shortens it.</summary>
/// <param name="Retries">Pauses before consecutive attempts; the last one repeats for as long as it takes.</param>
/// <param name="StableAfter">A stream that lived this long starts the next recovery from the first pause.</param>
/// <param name="Settle">How long the devices must stay unchanged before a change is acted on.</param>
internal sealed record LoopbackTimings(TimeSpan[] Retries, TimeSpan StableAfter, TimeSpan Settle)
{
    // A USB headset comes back several seconds after wake, and a machine may have no output at all for
    // hours: start fast, slow down, never give up.
    public static readonly LoopbackTimings Default = new(
        [.. new[] { 0.1, 0.25, 0.5, 1, 2, 5, 10 }.Select(s => TimeSpan.FromSeconds(s))],
        TimeSpan.FromSeconds(10),
        TimeSpan.FromSeconds(0.5));
}

/// <summary>
/// Keeps one loopback stream running on the chosen endpoint for as long as the recorder lives.
///
/// All of it happens on one thread of its own, because of how a recorder has to be released: Dispose
/// joins the recorder's capture thread. The end of a stream is reported on that very thread, so
/// releasing the recorder there waits for itself, and releasing it while holding a lock its callbacks
/// take waits for them. Callbacks and callers therefore only leave a request here.
/// </summary>
internal sealed class LoopbackSupervisor : IDisposable
{
    private sealed class Session(ILoopbackRecorder recorder, string? target, EndpointMatch match)
    {
        public readonly ILoopbackRecorder Recorder = recorder;
        public string? Target = target;
        public EndpointMatch Match = match;
        public volatile bool Ended;
        public bool Received;
        public long StartedAt;
    }

    private readonly ILoopbackEndpoints endpoints;
    private readonly DiscordFilter? discord;
    private readonly SupervisedPacketHandler onPacket;
    private readonly Action<string> log;
    private readonly LoopbackTimings timings;
    private readonly string subject;

    // Guards the state below. Held for a few instructions at a time, never across a call into a recorder
    // or an endpoint.
    private readonly object gate = new();
    private volatile string? target;
    private Session? prepared;
    private Session? current;
    private Thread? worker;
    private bool stopping;
    private int attempt;
    private long? dueAt;
    private string dueReason = "";
    private long? settlingSince;
    private string? lastFailure;

    // Held while a packet is handled, so that once a stream has been replaced here none of its packets
    // is still on its way. Taken inside gate, never the other way round.
    private readonly object packetGate = new();
    private Session? starting;
    private bool accepting = true;

    public LoopbackSupervisor(
        ILoopbackEndpoints endpoints,
        string? target,
        SupervisedPacketHandler onPacket,
        Action<string> log,
        LoopbackTimings? timings = null,
        string subject = "Audio")
    {
        this.subject = subject;
        this.endpoints = endpoints;
        discord = endpoints as DiscordFilter;
        this.target = target;
        this.onPacket = onPacket;
        this.log = log;
        this.timings = timings ?? LoopbackTimings.Default;
    }

    /// <summary>
    /// Opens the device without starting it, so its format is known before the encoder is built. Null
    /// when there is nothing to open; <see cref="Start"/> then keeps looking.
    /// </summary>
    public ILoopbackRecorder? Prepare()
    {
        try
        {
            var (id, match) = endpoints.Resolve(target);
            prepared = new Session(endpoints.Open(id, "capture start"), target, match);
            return prepared.Recorder;
        }
        catch (Exception ex)
        {
            log($"{subject}: no output device can be recorded yet ({ex.GetType().Name}: {ex.Message}); waiting for one.");
            return null;
        }
    }

    public void Start()
    {
        lock (gate)
        {
            if (stopping || worker is not null)
                return;
            Request(TimeSpan.Zero, "capture start");
            worker = new Thread(Run) { IsBackground = true, Name = "clippy-audio-device" };
            worker.Start();
        }
    }

    /// <summary>
    /// Moves to another endpoint. Returns at once; the running stream keeps recording until the new one
    /// has started, and carries on if it cannot be started.
    /// </summary>
    public void SwitchTo(string? newTarget)
    {
        lock (gate)
        {
            target = newTarget;
            Refresh("device switch");
        }
    }

    /// <summary>The same for a target that stays, when the endpoints may now have another answer to it.</summary>
    public void Refresh(string reason)
    {
        lock (gate)
        {
            if (stopping)
                return;
            attempt = 0;
            dueAt = null;
            Request(TimeSpan.Zero, reason);
        }
    }

    /// <summary>The config value for "whatever Windows plays to", which nothing at all also means.</summary>
    public static bool IsDefault(string? target) =>
        string.IsNullOrWhiteSpace(target) || string.Equals(target, "default", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Windows plays to another device now, and loopback of the old one goes silent without an error. A
    /// device the user chose by name is not left for that.
    /// </summary>
    private void OnDefaultChanged()
    {
        lock (gate)
        {
            if (IsDefault(target) || current is not { Ended: false, Match: EndpointMatch.Chosen })
                Settle("default device changed");
        }
    }

    /// <summary>Worth a look only while the device we want is not the one we have.</summary>
    private void OnDeviceArrived()
    {
        lock (gate)
        {
            if (current is not { Ended: false, Match: EndpointMatch.Chosen })
                Settle("device appeared");
        }
    }

    /// <summary>
    /// Asks for an attempt once changes stop coming: plugging in a headset reports several within a few
    /// hundred milliseconds, and the devices in between are gone before they could be opened. Bounded, so
    /// a device that keeps flapping cannot postpone it for good. The caller holds gate.
    /// </summary>
    private void Settle(string reason)
    {
        var now = Environment.TickCount64;
        var settle = (long)timings.Settle.TotalMilliseconds;
        if (dueAt is { } pending && settlingSince is null && pending <= now + settle)
            return;

        settlingSince ??= now;
        attempt = 0;
        dueAt = Math.Min(now + settle, settlingSince.Value + (4 * settle));
        dueReason = reason;
        Monitor.PulseAll(gate);
    }

    private void Run()
    {
        IDisposable? watch = null;
        try
        {
            watch = endpoints.Watch(OnDefaultChanged, OnDeviceArrived);
        }
        catch (Exception ex)
        {
            log($"{subject}: Windows does not report device changes ({ex.GetType().Name}: {ex.Message}); " +
                "a new default device is only followed after the old one is gone.");
        }

        while (WaitForRequest(out var reason))
            Reopen(reason);

        try
        {
            watch?.Dispose();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[wasapi] unsubscribing: {ex.GetType().Name}: {ex.Message}");
        }
        Release(prepared);
        Release(current);
    }

    private bool WaitForRequest(out string reason)
    {
        lock (gate)
        {
            while (!stopping)
            {
                if (dueAt is not { } due)
                {
                    Monitor.Wait(gate);
                    continue;
                }

                var pause = due - Environment.TickCount64;
                if (pause <= 0)
                {
                    dueAt = null;
                    settlingSince = null;
                    reason = dueReason;
                    return true;
                }
                Monitor.Wait(gate, TimeSpan.FromMilliseconds(pause));
            }

            reason = "";
            return false;
        }
    }

    /// <summary>One attempt to have a running stream on the endpoint the target stands for.</summary>
    private void Reopen(string reason)
    {
        string? wanted;
        Session? running;
        Session? dead = null;
        lock (gate)
        {
            wanted = target;
            if (current is { Ended: true })
            {
                dead = current;
                lock (packetGate)
                    current = null;
            }
            running = current;
        }
        Release(dead);
        // Start can succeed and the capture thread still fail before its first packet.
        // Report that failure on the worker, never on a WASAPI callback.
        if (dead is { Match: EndpointMatch.NoDevice, Received: false })
            discord?.Unavailable();

        var early = prepared;
        prepared = null;
        Session? next = null;
        try
        {
            var (id, match) = endpoints.Resolve(wanted);
            if (running is not null)
            {
                if (string.Equals(running.Recorder.DeviceId, id, StringComparison.OrdinalIgnoreCase))
                {
                    lock (gate)
                    {
                        running.Target = wanted;
                        running.Match = match;
                    }
                    return;
                }

                // The chosen device vanished from the list but its stream has not ended: that decides.
                if (match == EndpointMatch.StandIn && running.Match == EndpointMatch.Chosen && running.Target == wanted)
                    return;
            }

            if (early is not null && string.Equals(early.Recorder.DeviceId, id, StringComparison.OrdinalIgnoreCase))
            {
                // The choice can change between format probing and startup, even
                // when both resolve to the same endpoint (chosen vs stand-in).
                early.Target = wanted;
                early.Match = match;
                next = early;
                early = null;
            }
            else
            {
                next = new Session(endpoints.Open(id, reason), wanted, match);
            }

            // The PID or the exclusion setting may have changed during Open.
            var session = next;
            lock (gate)
            {
                if (stopping || wanted != target || !Allowed(session))
                    return;
                // Start can deliver before it returns. If there is no compatible producer,
                // let this one feed the sink immediately. A normal device switch with a
                // working source still waits for a successful Start.
                lock (packetGate)
                {
                    if (current is null || !Allowed(current))
                        starting = session;
                }
            }
            session.StartedAt = Environment.TickCount64;
            session.Recorder.Start(
                (packet, qpcPosition) => Deliver(session, packet, qpcPosition),
                failure => OnEnded(session, failure));

            lock (gate)
            {
                if (stopping || wanted != target || !Allowed(session))
                    return;
                if (session.Ended)
                    throw new InvalidOperationException("Audio stream ended during startup.");

                // Only a successful handoff transfers ownership. The worker retires the
                // previous stream outside both locks, after its last callback has left.
                lock (packetGate)
                {
                    starting = null;
                    (current, next) = (session, current);
                }
                lastFailure = null;
            }
        }
        catch (Exception ex)
        {
            var failure = $"{ex.GetType().Name}: {ex.Message}";
            bool repeated;
            lock (gate)
            {
                lock (packetGate)
                    starting = null;
                if (stopping)
                    return;
                repeated = failure == lastFailure;
                lastFailure = failure;
                Retry();
            }
            discord?.Unavailable();
            if (!repeated)
                log($"{subject}: {reason} failed ({failure}); " +
                    (running is null || !Allowed(running) ? "retrying." : "still recording the previous device, retrying."));
        }
        finally
        {
            // A failed device switch normally keeps the working source. A source that
            // could include the excluded process cannot serve as that fallback.
            Session? unsafeSource = null;
            lock (gate)
            lock (packetGate)
            {
                starting = null;
                if (current is { } active && !Allowed(active))
                {
                    current = null;
                    unsafeSource = active;
                }
            }
            Release(unsafeSource);
            Release(next);
            Release(early);
        }
    }

    private bool Allowed(Session session) =>
        discord is null || discord.Allows(session.Recorder.DeviceId, session.Match);

    private void Deliver(Session session, ReadOnlySpan<byte> packet, long qpcPosition)
    {
        lock (packetGate)
        {
            // A superseded Start may still be delivering synchronously. An already
            // committed producer remains usable until a successful handoff.
            if (accepting && !session.Ended && ReferenceEquals(session, starting ?? current) &&
                (starting is null || session.Target == target) && Allowed(session))
            {
                if (!session.Received)
                {
                    session.Received = true;
                    discord?.Delivered();
                }
                onPacket(session.Recorder, packet, qpcPosition);
            }
        }
    }

    /// <summary>
    /// The stream is over. Whatever ended it, nobody here asked for that, so it is always replaced: an
    /// error the code has never seen is no reason to record silence for the rest of the week.
    /// </summary>
    private void OnEnded(Session session, Exception? failure)
    {
        lock (gate)
        {
            session.Ended = true;
            if (stopping || !ReferenceEquals(session, current))
                return;
            if (Environment.TickCount64 - session.StartedAt >= timings.StableAfter.TotalMilliseconds)
                attempt = 0;
            Retry();
        }

        log($"{subject}: capture ended ({Describe(failure)}); reconnecting.");
    }

    /// <summary>Asks for another attempt after the next pause. The caller holds gate.</summary>
    private void Retry()
    {
        var pause = timings.Retries[Math.Min(attempt, timings.Retries.Length - 1)];
        attempt++;
        Request(pause, "reconnect after device loss");
    }

    /// <summary>Asks for an attempt, unless an earlier one is already due. The caller holds gate.</summary>
    private void Request(TimeSpan pause, string reason)
    {
        var due = Environment.TickCount64 + (long)pause.TotalMilliseconds;
        if (dueAt is { } earlier && earlier <= due)
            return;
        dueAt = due;
        settlingSince = null;
        dueReason = reason;
        Monitor.PulseAll(gate);
    }

    private static string Describe(Exception? failure) => failure is null
        ? "no error reported"
        : (uint)failure.HResult switch
        {
            0x88890004 => "AUDCLNT_E_DEVICE_INVALIDATED: the device is gone or was reconfigured",
            0x88890026 => "AUDCLNT_E_RESOURCES_INVALIDATED: the device was reset, usually by sleep",
            0x88890010 => "AUDCLNT_E_SERVICE_NOT_RUNNING: the Windows audio service stopped",
            _ => $"{failure.GetType().Name} 0x{failure.HResult:X8}: {failure.Message}",
        };

    /// <summary>Waits for the recorder's capture thread, so it is called with no lock held.</summary>
    private static void Release(Session? session)
    {
        try
        {
            session?.Recorder.Dispose();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[wasapi] releasing the old stream: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>No packet is delivered after this returns.</summary>
    public void Dispose()
    {
        Thread? running;
        lock (gate)
        {
            if (stopping)
                return;
            stopping = true;
            lock (packetGate)
                accepting = false;
            running = worker;
            Monitor.PulseAll(gate);
        }

        if (running is null)
            Release(prepared);
        else if (!running.Join(TimeSpan.FromSeconds(5)))
            // A driver that never returns from a call. The thread is a background one, so it cannot keep
            // the process alive, and waiting longer would only make the tray's Exit hang with it.
            log($"{subject}: the device did not answer within 5 s; exiting without it.");
    }
}
#endif
