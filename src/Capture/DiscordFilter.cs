#if WINDOWS
using System.Runtime.InteropServices;

namespace Clippy;

/// <summary>
/// Leaves Discord out of the recorded sound, for as long as it runs. In front of the real endpoints it
/// answers with a stream of everything Windows plays except for one process and its children; without a
/// Discord to leave out, or when switched off, the endpoints are used as they are.
///
/// That stream belongs to no device: it carries what all of them play, so the choice of an output device
/// has no effect meanwhile. Windows offers no way to have both.
/// </summary>
internal sealed partial class DiscordFilter : ILoopbackEndpoints, IDisposable
{
    private const string StreamId = "everything but process ";

    // A few seconds of retrying. After that the friend's voice in the clip is better than no sound at all.
    private const int MaxFailures = 5;

    private readonly ILoopbackEndpoints endpoints;
    private readonly Func<uint?> find;
    private readonly Func<uint, string, ILoopbackRecorder> open;
    private readonly Action<string> log;
    private readonly Timer timer;
    private volatile bool enabled;
    private int failures;
    private long lastSeen;

    /// <param name="open">Opens the stream without the given process; the string becomes its DeviceId.</param>
    public DiscordFilter(
        ILoopbackEndpoints endpoints,
        bool enabled,
        Func<uint?> find,
        Func<uint, string, ILoopbackRecorder> open,
        Action<string> log,
        TimeSpan? checkInterval = null)
    {
        this.endpoints = endpoints;
        this.enabled = enabled;
        this.find = find;
        this.open = open;
        this.log = log;
        var interval = checkInterval ?? TimeSpan.FromSeconds(2);
        timer = new Timer(_ => Check(), null, interval, interval);
    }

    /// <summary>Called when <see cref="Resolve"/> may answer differently now: Discord was started or closed.</summary>
    public Action? Changed { get; set; }

    public bool Enabled
    {
        get => enabled;
        set
        {
            Volatile.Write(ref failures, 0);
            enabled = value;
        }
    }

    private void Check()
    {
        if (!enabled || (find() ?? 0) == Volatile.Read(ref lastSeen))
            return;
        Volatile.Write(ref failures, 0);
        Changed?.Invoke();
    }

    public (string Id, EndpointMatch Match) Resolve(string? target)
    {
        if (enabled)
        {
            var process = find();
            Volatile.Write(ref lastSeen, process ?? 0);
            if (process is { } id && Volatile.Read(ref failures) < MaxFailures)
                return (StreamId + id, EndpointMatch.NoDevice);
        }
        return endpoints.Resolve(target);
    }

    public ILoopbackRecorder Open(string deviceId, string reason)
    {
        if (!deviceId.StartsWith(StreamId, StringComparison.Ordinal))
            return endpoints.Open(deviceId, reason);

        if (Interlocked.Increment(ref failures) == MaxFailures)
            log("Audio: Windows does not deliver the sound without Discord; recording the output device, Discord included, if this attempt fails too.");
        var recorder = new Counted(open(uint.Parse(deviceId.AsSpan(StreamId.Length)), deviceId), this);
        log($"Audio ({reason}): recording {deviceId} (Discord), on all output devices.");
        return recorder;
    }

    public IDisposable Watch(Action defaultChanged, Action deviceArrived) => endpoints.Watch(defaultChanged, deviceArrived);

    public void Dispose() => timer.Dispose();

    /// <summary>An attempt has worked once there is a packet, which this stream has even in silence.</summary>
    private sealed class Counted(ILoopbackRecorder recorder, DiscordFilter filter) : ILoopbackRecorder
    {
        public string DeviceId => recorder.DeviceId;
        public PcmFormat Format => recorder.Format;
        public float? ReadGain() => recorder.ReadGain();
        public void Dispose() => recorder.Dispose();

        public void Start(LoopbackPacketHandler onPacket, Action<Exception?> onEnded) => recorder.Start(
            (packet, qpcPosition) =>
            {
                Volatile.Write(ref filter.failures, 0);
                onPacket(packet, qpcPosition);
            },
            onEnded);
    }

    // ---- Finding the process ------------------------------------------------------------------------

    /// <summary>One entry of a process list: enough to tell a program from its helper processes.</summary>
    internal readonly record struct ProcessEntry(uint Id, uint Parent, string Name);

    private static readonly string[] Names = ["Discord.exe", "DiscordPTB.exe", "DiscordCanary.exe"];

    /// <summary>
    /// The process all others of Discord descend from; the voices are played by one of its children. Only
    /// one tree can be left out, so with two editions running the first in <see cref="Names"/> it is.
    /// </summary>
    internal static uint? FindRoot(IReadOnlyCollection<ProcessEntry> processes)
    {
        foreach (var name in Names)
        {
            var own = processes.Where(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
            foreach (var process in own.OrderBy(p => p.Id))
            {
                if (own.All(p => p.Id != process.Parent))
                    return process.Id;
            }
        }
        return null;
    }

    public static uint? FindDiscord() => FindRoot(ListProcesses());

    /// <summary>A snapshot, because it is the one cheap way to get at the parents.</summary>
    private static unsafe List<ProcessEntry> ListProcesses()
    {
        const uint TH32CS_SNAPPROCESS = 2;
        var found = new List<ProcessEntry>();
        var snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snapshot == -1)
            return found;

        try
        {
            ProcessEntry32 entry = default;
            entry.Size = (uint)sizeof(ProcessEntry32);
            for (var more = Process32First(snapshot, &entry); more != 0; more = Process32Next(snapshot, &entry))
            {
                var name = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(entry.ExeFile);
                if (name.StartsWith("Discord", StringComparison.OrdinalIgnoreCase))
                    found.Add(new ProcessEntry(entry.ProcessId, entry.ParentProcessId, name.ToString()));
            }
        }
        finally
        {
            CloseHandle(snapshot);
        }
        return found;
    }

    /// <summary>PROCESSENTRY32W.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct ProcessEntry32
    {
        public uint Size;
        public uint Usage;
        public uint ProcessId;
        public nuint DefaultHeapId;
        public uint ModuleId;
        public uint Threads;
        public uint ParentProcessId;
        public int PriorityClassBase;
        public uint Flags;
        public fixed char ExeFile[260];
    }

    [LibraryImport("kernel32.dll")]
    private static partial nint CreateToolhelp32Snapshot(uint flags, uint processId);

    [LibraryImport("kernel32.dll", EntryPoint = "Process32FirstW")]
    private static unsafe partial int Process32First(nint snapshot, ProcessEntry32* entry);

    [LibraryImport("kernel32.dll", EntryPoint = "Process32NextW")]
    private static unsafe partial int Process32Next(nint snapshot, ProcessEntry32* entry);

    [LibraryImport("kernel32.dll")]
    private static partial int CloseHandle(nint handle);
}
#endif
