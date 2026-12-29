#if WINDOWS
using System.ComponentModel;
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

    // A failed snapshot is not evidence that Discord exited. No recorder matches this value.
    private const string Unknown = "";
    private readonly object scan = new();
    private volatile string? required;
    private volatile bool warned;

    private readonly ILoopbackEndpoints endpoints;
    private readonly Func<uint?> find;
    private readonly Func<uint, string, ILoopbackRecorder> open;
    private readonly Action<string> log;
    private readonly Timer timer;
    private volatile bool enabled;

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
        Enabled = enabled;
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
            lock (scan)
            {
                required = value ? Unknown : null;
                enabled = value;
                warned = false;
            }
        }
    }

    private void Check()
    {
        lock (scan)
        {
            if (!enabled)
                return;
            var before = required;
            try { Detect(); }
            catch (Win32Exception) { } // Resolve reports the failure and the supervisor retries.
            if (before == required)
                return;
        }
        Changed?.Invoke();
    }

    // Serialize the timer and the worker so an older snapshot cannot undo a new selection.
    private string? Detect()
    {
        try
        {
            return required = enabled && find() is { } pid ? StreamId + pid : null;
        }
        catch (Win32Exception)
        {
            required = Unknown;
            throw;
        }
    }

    // Checked on delivery too. Activation can block across a restart or a tray change.
    internal bool Allows(string deviceId, EndpointMatch match) =>
        required is { } id ? match == EndpointMatch.NoDevice && id == deviceId : match != EndpointMatch.NoDevice;

    internal void Unavailable()
    {
        if (required is null || warned)
            return;
        warned = true;
        log("Audio: Discord exclusion unavailable. System audio suspended while retrying.");
        NotificationCenter.RecorderNotice("System audio suspended", "Retrying Discord exclusion.", false);
    }

    internal void Delivered()
    {
        if (warned)
            warned = false;
    }

    public (string Id, EndpointMatch Match) Resolve(string? target)
    {
        lock (scan)
        {
            if (Detect() is { } id)
                return (id, EndpointMatch.NoDevice);
        }
        return endpoints.Resolve(target);
    }

    public ILoopbackRecorder Open(string deviceId, string reason)
    {
        if (!deviceId.StartsWith(StreamId, StringComparison.Ordinal))
            return endpoints.Open(deviceId, reason);

        if (!warned)
            log($"Audio ({reason}): opening {deviceId} (Discord), on all output devices.");
        return open(uint.Parse(deviceId.AsSpan(StreamId.Length)), deviceId);
    }

    public IDisposable Watch(Action defaultChanged, Action deviceArrived) => endpoints.Watch(defaultChanged, deviceArrived);

    public void Dispose() => timer.Dispose();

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
            throw new Win32Exception(Marshal.GetLastPInvokeError());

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
            const int ErrorNoMoreFiles = 18;
            var error = Marshal.GetLastPInvokeError();
            if (error != ErrorNoMoreFiles)
                throw new Win32Exception(error);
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

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint CreateToolhelp32Snapshot(uint flags, uint processId);

    [LibraryImport("kernel32.dll", SetLastError = true, EntryPoint = "Process32FirstW")]
    private static unsafe partial int Process32First(nint snapshot, ProcessEntry32* entry);

    [LibraryImport("kernel32.dll", SetLastError = true, EntryPoint = "Process32NextW")]
    private static unsafe partial int Process32Next(nint snapshot, ProcessEntry32* entry);

    [LibraryImport("kernel32.dll")]
    private static partial int CloseHandle(nint handle);
}
#endif
