using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Clippy;

/// <summary>
/// User settings, read from a config.json next to the executable.
///
/// Every value has a default, so a missing or partial file is always usable: a field that fails to
/// parse falls back rather than throwing, because a typo in a config file must not stop the recorder
/// from starting. What was wrong is kept in <see cref="Problem"/> for the user to be told.
///
/// The file belongs to the user and is read once, so what is in memory can be older than what is on
/// disk. Writing therefore never puts the whole object back: only the values that were changed here
/// are replaced in the text of the file, and comments, unknown keys and edits made since stay as they
/// are.
/// </summary>
public sealed class ClippyConfig
{
    /// <summary>
    /// Where finished clips are written, relative to the executable. "clips" rather than "output"
    /// because the folder now holds only the product; the logs went to their own.
    /// </summary>
    public string OutputFolder { get; set; } = "clips";

    /// <summary>Where the logs of ffmpeg go. The program's own stay in <see cref="LogPaths.LogsDirectory"/>.</summary>
    public string LogsFolder { get; set; } = "logs";

    /// <summary>Only an explicit "hybrid" enables temporary replay files, including on upgrade.</summary>
    public string BufferStorageMode { get; set; } = "ram_only";

    /// <summary>Combined video and audio packet budget in MiB for Only RAM. Export uses extra memory.</summary>
    public int MaxBufferMemoryMB { get; set; } = 1024;

    public double ShortClipSeconds { get; set; } = 30;
    public double LongClipSeconds { get; set; } = 180;
    public string ShortClipHotkey { get; set; } = "F8";
    public string LongClipHotkey { get; set; } = "F9";
    public bool PlaySoundNotification { get; set; } = true;

    /// <summary>
    /// Own notification sound, a .wav, played instead of the system beep when the file exists.
    /// Relative paths are resolved against the executable's folder. Empty (the default), a blank or
    /// a path with no file behind it all mean the same thing: the standard Windows sound, because a
    /// wrong path must degrade rather than leave the save confirmed by silence.
    /// </summary>
    public string CustomSoundPath { get; set; } = "";

    /// <summary>
    /// How a saved clip is announced visually:
    /// "overlay" (the default) shows a compact Medal / ShadowPlay-style game card in the top-right
    /// corner that never steals focus from a running game;
    /// "windows_toast" shows the plain Windows notification balloon;
    /// "none" shows no visual window at all -- the built-in sound (if <see cref="PlaySoundNotification"/>)
    /// is the only feedback.
    ///
    /// A preference, not a requirement: an unknown value falls back to "overlay", and if the overlay
    /// window cannot be created the code degrades to the toast rather than announcing a clip by silence.
    /// </summary>
    public string NotificationType { get; set; } = "overlay";

    /// <summary>The only notification-style values this class accepts; anything else falls back to the default.</summary>
    public static readonly string[] SupportedNotificationTypes = ["overlay", "windows_toast", "none"];

    /// <summary>True when the config asks for the Medal-style game overlay card.</summary>
    [JsonIgnore]
    public bool UseOverlayNotification => string.Equals(NotificationType, "overlay", StringComparison.OrdinalIgnoreCase);

    /// <summary>True when the config asks for the plain Windows toast balloon.</summary>
    [JsonIgnore]
    public bool UseWindowsToastNotification => string.Equals(NotificationType, "windows_toast", StringComparison.OrdinalIgnoreCase);

    /// <summary>Preferred tray menu theme, read from config.json at startup. "system" follows the desktop.</summary>
    public string TrayTheme { get; set; } = "system";

    /// <summary>Show icons beside native tray actions when supported by the desktop.</summary>
    public bool TrayMenuIcons { get; set; } = true;

#if WINDOWS
    /// <summary>Allow native popup animations instead of requesting TPM_NOANIMATION.</summary>
    public bool TrayMenuAnimations { get; set; }

    /// <summary>Empty follows the primary display. Every other value requires an exact device interface path.</summary>
    public string WindowsMonitor { get; set; } = "";

    // Cannot match a device interface. A bad selection must never authorize capturing the primary.
    private const string InvalidMonitor = "unavailable";
#endif

    /// <summary>
    /// Which video encoder runs. "nvenc_direct" (the default) is the native bridge: the captured
    /// texture goes into NVENC where it already sits, so nothing is copied out of VRAM and no ffmpeg
    /// process is started at all.
    ///
    /// A preference, never a requirement. Every value degrades rather than fails: "nvenc_direct" needs
    /// an NVIDIA GPU and clippy_nvenc.dll, and falls back to "h264_nvenc" with a line in the log when
    /// either is missing; "h264_nvenc" needs an NVIDIA GPU and falls back to libx264. A recording that
    /// stopped because an encoder was unavailable would be a worse outcome than a slower one.
    /// </summary>
    public string VideoEncoder { get; set; } = "nvenc_direct";

    /// <summary>
    /// The only encoder values this class accepts, always in this spelling afterwards; anything else falls
    /// back to the default. All but the first need ffmpeg.
    /// </summary>
    public static readonly string[] SupportedVideoEncoders = ["nvenc_direct", "h264_nvenc", "h264_qsv", "h264_amf", "libx264"];

    /// <summary>
    /// Which video codec the encoder produces: "hevc" (H.265, the default) or "h264".
    ///
    /// On Windows only the direct NVENC bridge honours it: the ffmpeg-backed encoders keep producing
    /// H.264 whatever this says. On Linux every encoder does. The muxer follows the bytes rather than
    /// this setting: a file is written as hvc1 only when the encoder actually handed over a VPS. So a
    /// fallback to the other codec yields a correct clip, never a broken one.
    ///
    /// HEVC buys roughly twice the detail per bit, so the same picture survives a bitrate about
    /// half the size: at 3 Mbit/s it matches what H.264 needed 6 Mbit/s for.
    /// </summary>
    public string VideoCodec { get; set; } = "hevc";

    /// <summary>The only codec values this class accepts; anything else falls back to the default.</summary>
    public static readonly string[] SupportedVideoCodecs = ["hevc", "h264"];

    /// <summary>True when the config asks for HEVC.</summary>
    [JsonIgnore]
    public bool UseHevc => string.Equals(VideoCodec, "hevc", StringComparison.OrdinalIgnoreCase);

    /// <summary>Recording cadence ceiling in frames per second.</summary>
    public int VideoFrameRate { get; set; } = 60;
    public static readonly int[] SupportedVideoFrameRates = [30, 60];

    /// <summary>Aspect-preserving upper bound on the output size. Native leaves the source size unchanged.</summary>
    public string VideoResolution { get; set; } = "native";
    public static readonly string[] SupportedVideoResolutions = ["native", "1080p", "900p", "720p", "480p"];

    /// <summary>One restore point when switching from manual settings to a preset.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public VideoQuality? LastCustomVideo { get; set; }

    /// <summary>
    /// Video bitrate in Mbps, used by the hardware (NVENC) rate control. The replay holds encoded
    /// video, so this is close to a direct multiplier on the size of the history and each saved clip.
    /// Clamped to 2-50, because below 2 the picture falls apart and above 50 the
    /// files grow without any visible gain.
    /// Ignored by the software fallback, which is CRF-controlled and quality-targeted by design.
    /// </summary>
    public int VideoBitrateMbps { get; set; } = 6;

    /// <summary>
    /// The bitrate range this class accepts. Every value the tray offers lies inside it, or the next
    /// load would silently replace what the menu wrote.
    /// </summary>
    public const int MinVideoBitrateMbps = 2;
    public const int MaxVideoBitrateMbps = 50;

    /// <summary>
    /// A ceiling on how much disk the clips folder may use, in gigabytes. 0 means no ceiling.
    /// </summary>
    /// <remarks>
    /// Clips accumulate silently, which is exactly the kind of thing a user does not notice until the
    /// disk is full and something unrelated fails. When this is above zero, the oldest clips are deleted
    /// after every save and again at startup, oldest first, until they fit. Only the clips this app
    /// wrote are counted and deleted, recognised by their names: the folder may hold other files,
    /// videos included, and silently removing those to satisfy a quota would be unforgivable.
    ///
    /// The permitted values are <see cref="SupportedClipLimitsGB"/>. Anything else is replaced by 0, so a
    /// typo means "no limit" rather than "one gigabyte", which would delete clips without the user having
    /// asked for a limit at all.
    /// </remarks>
    public int MaxClipsFolderSizeGB { get; set; }

    /// <summary>The only limits this class accepts, in the order the tray offers them.</summary>
    public static readonly int[] SupportedClipLimitsGB = [0, 10, 20, 30, 50];

    /// <summary>
    /// The clips folder as an absolute path.
    /// </summary>
    /// <remarks>
    /// One definition, because the quota, the tray's "open folder" and the exporter all have to be
    /// looking at the same directory or the quota will police a folder nobody writes to.
    /// <para>
    /// A rooted <see cref="OutputFolder"/> wins over the base directory, which is what makes the
    /// tray's folder picker work: it stores an absolute path and this returns it unchanged.
    /// </para>
    /// </remarks>
    public string ResolveOutputFolder()
    {
        // Fully qualified on purpose. This class has a `Path` member of its own -- the location of the
        // config file -- and inside the class body that name wins over System.IO.Path, so an unqualified
        // Path.Combine here does not compile.
        var folder = OutputFolder;
        return System.IO.Path.GetFullPath(
            System.IO.Path.IsPathRooted(folder)
                ? folder
                : System.IO.Path.Combine(AppContext.BaseDirectory, folder)
        );
    }

    /// <summary>
    /// Which audio encoder runs. "media_foundation" (default) uses the Windows AAC MFT in-process and
    /// needs no ffmpeg at all; "ffmpeg" forces the old two-process path.
    ///
    /// A preference, not a requirement, for the same reason VideoEncoder is: if the MFT cannot be
    /// configured the recorder falls back to ffmpeg automatically and says so, because an instant
    /// replay that captures no sound is worse than one that spends a process on it.
    /// </summary>
    public string AudioEncoder { get; set; } = "media_foundation";

    /// <summary>"mixed" keeps a single track. "separate" stores enabled sources independently.</summary>
    public string AudioMode { get; set; } = "mixed";

    [JsonIgnore]
    public bool SeparateAudioTracks => string.Equals(AudioMode, "separate", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The audio render device whose loopback gets recorded. "default" (the default) follows the
    /// system's default output; any other value is the endpoint's ID or exact friendly name, as
    /// offered by the tray's Audio Device menu. An unknown value falls back to the default with a
    /// warning, because a stale id in the config must not cost the user their audio. The full
    /// endpoint list with IDs is logged to logs/audio.log at startup and on every switch.
    /// </summary>
    public string AudioDevice { get; set; } = "default";

    /// <summary>
    /// Leave Discord out of the recorded sound. Windows only. While Discord runs, the rest is recorded from
    /// all output devices, whatever <see cref="AudioDevice"/> says: Windows can leave a process out only of
    /// everything it plays. On by default: the people in a call did not ask to be in the clip.
    /// </summary>
    public bool IgnoreDiscord { get; set; } = true;

    /// <summary>
    /// Record the microphone only when explicitly enabled. AudioMode controls whether it is mixed
    /// with the system sound or recorded as a separate track.
    /// </summary>
    public bool RecordMicrophone { get; set; } = false;

    /// <summary>
    /// Which microphone records when <see cref="RecordMicrophone"/> is on. "default" (the default)
    /// follows the system's default input. Any other value is what the tray's Microphone menu stores: on
    /// Windows the endpoint's ID, or its name, and an unknown one means the default; on Linux the source's
    /// technical name (real inputs only -- *.monitor loopbacks are never listed), and an unknown one
    /// degrades to no-mic rather than killing the audio track.
    /// </summary>
    public string MicrophoneDevice { get; set; } = "default";

    /// <summary>
    /// Ask GitHub on startup whether a newer release exists. On by default: the check is one small
    /// request that fails silently, and a recorder that only tells you about updates when you go
    /// looking for them is a recorder most people never update at all.
    /// </summary>
    public bool CheckForUpdates { get; set; } = true;

    /// <summary>Where config.json is looked up: beside the binary, not the current directory.</summary>
    public static string Path => System.IO.Path.Combine(AppContext.BaseDirectory, "config.json");

    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>One writer at a time: on Linux the menu and the folder picker save from different threads.</summary>
    private static readonly Lock WriteGate = new();

    /// <summary>The file this config was read from and is written to; only a test points it elsewhere.</summary>
    private string file = Path;

    /// <summary>
    /// The values the file is known to hold as far as this object goes, as JSON text by key. Whatever
    /// differs from it is what was changed here and has to be written.
    /// </summary>
    private Dictionary<string, string> synced = [];

    /// <summary>What was wrong with the file when it was read, as a sentence for the user; null when nothing was.</summary>
    internal string? Problem { get; private set; }

    /// <summary>
    /// Loads the config, or returns the defaults when the file is absent. Never throws, and changes
    /// nothing: processes that only show a notification read the config too.
    /// </summary>
    public static ClippyConfig Load()
    {
        var config = LoadFrom(Path);
        // The console is hidden by default, so the log is where this can be found later.
        if (config.Problem is { } problem)
            UpdateService.LogDiagnostic($"Config: {problem}");
        return config;
    }

    /// <summary>Reads the config from <paramref name="path"/> with no other effect than creating it when absent.</summary>
    internal static ClippyConfig LoadFrom(string path)
    {
        if (!File.Exists(path))
        {
            var fresh = new ClippyConfig { file = path };
            fresh.Save();
            Console.WriteLine(
                $"Config: no {path}, wrote defaults "
                    + $"({fresh.ShortClipHotkey} {fresh.ShortClipSeconds:F0}s / "
                    + $"{fresh.LongClipHotkey} {fresh.LongClipSeconds:F0}s)"
            );
            return fresh;
        }

        ClippyConfig? config = null;
        string? problem;
        try
        {
            config = Parse(File.ReadAllText(path), out problem);
            problem = config is null
                ? $"config.json {problem}, so the default settings are in use. The file was not changed."
                : config.Normalize(problem);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            problem = $"config.json could not be read, so the default settings are in use ({ex.Message}).";
        }

#if WINDOWS
        if (config is null)
        {
            config = new ClippyConfig { WindowsMonitor = InvalidMonitor };
            problem += " Choose a monitor before recording.";
        }
#endif
        if (problem is not null)
            Console.WriteLine($"Config: {problem}");

        config ??= new ClippyConfig();
        config.file = path;
        config.Problem = problem;
        // After the corrections: a value corrected in memory is not something the user changed, and
        // writing it back would be an edit nobody asked for.
        config.synced = Values(config);
        return config;
    }

    /// <summary>What the file holds by now, which may have been edited since; null when there is none.</summary>
    internal ClippyConfig? OnDisk() => File.Exists(file) ? LoadFrom(file) : null;

    /// <summary>
    /// Reads the values out of the text. Null when it is not JSON at all, with <paramref name="problem"/>
    /// saying where it breaks. A single value of the wrong type costs only itself: it keeps its default
    /// and <paramref name="problem"/> names it.
    /// </summary>
    private static ClippyConfig? Parse(string text, out string? problem)
    {
        problem = null;
        try
        {
            using var document = JsonDocument.Parse(text, DocumentOptions);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                problem = "is not a list of settings in { }";
                return null;
            }

            try
            {
                return JsonSerializer.Deserialize(text, ClippyConfigContext.Default.ClippyConfig);
            }
            catch (JsonException)
            {
                // Some value has the wrong type; which one is worked out below.
            }

            var known = ClippyConfigContext.Default.ClippyConfig.Properties.Select(p => p.Name).ToHashSet();
            var good = new List<string>();
            var bad = new List<string>();
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (!known.Contains(property.Name))
                    continue;

                var entry = $"\"{property.Name}\":{property.Value.GetRawText()}";
                try
                {
                    JsonSerializer.Deserialize($"{{{entry}}}", ClippyConfigContext.Default.ClippyConfig);
                    good.Add(entry);
                }
                catch (JsonException)
                {
                    bad.Add(property.Name);
                }
            }

            problem = string.Join(", ", bad);
            return JsonSerializer.Deserialize(
                $"{{{string.Join(',', good)}}}", ClippyConfigContext.Default.ClippyConfig);
        }
        catch (JsonException ex)
        {
            problem = ex.LineNumber is { } line ? $"has a mistake near line {line + 1}" : "is not valid JSON";
            return null;
        }
    }

    /// <summary>
    /// Replaces values that parse but cannot work. Returns a report for the user, or null when there is
    /// nothing to tell; it includes <paramref name="wrongType"/>, the names of the values that did not
    /// even parse.
    /// </summary>
    private string? Normalize(string? wrongType)
    {
        List<string> unusable = wrongType is null ? [] : [.. wrongType.Split(", ")];
        var report = "";
#if WINDOWS
        if (unusable.Remove(nameof(WindowsMonitor)))
        {
            WindowsMonitor = InvalidMonitor;
            report += " Invalid WindowsMonitor. Choose a monitor before recording.";
        }
#endif

        void Check(string name, bool usable, Action useDefault)
        {
            if (usable)
                return;
            useDefault();
            unusable.Add(name);
        }

        BufferStorageMode = BufferStorageMode.ToLowerInvariant();
        Check(nameof(BufferStorageMode), BufferStorageMode is "ram_only" or "hybrid", () => BufferStorageMode = "ram_only");
        Check(nameof(MaxBufferMemoryMB), MaxBufferMemoryMB is >= 1 and <= 4096, () => MaxBufferMemoryMB = 1024);
        // As with --record, a single clip can request at most half an hour of history.
        Check(nameof(ShortClipSeconds), ShortClipSeconds is > 0 and <= 1800, () => ShortClipSeconds = 30);
        Check(nameof(LongClipSeconds), LongClipSeconds is > 0 and <= 1800, () => LongClipSeconds = 180);
        Check(nameof(ShortClipHotkey), TryParseHotkey(ShortClipHotkey, out _), () => ShortClipHotkey = "F8");
        Check(nameof(LongClipHotkey), TryParseHotkey(LongClipHotkey, out _), () => LongClipHotkey = "F9");
        Check(nameof(MaxClipsFolderSizeGB), SupportedClipLimitsGB.Contains(MaxClipsFolderSizeGB), () => MaxClipsFolderSizeGB = 0);
        Check(nameof(OutputFolder), !string.IsNullOrWhiteSpace(OutputFolder), () => OutputFolder = "clips");
        Check(nameof(LogsFolder), !string.IsNullOrWhiteSpace(LogsFolder), () => LogsFolder = "logs");
        // Two names that still mean something and are not worth a message: any "libx..." is a wish for the
        // CPU, whose codec is decided elsewhere, and media_foundation is an encoder that no longer exists.
        VideoEncoder = VideoEncoder.StartsWith("libx", StringComparison.OrdinalIgnoreCase) ? "libx264"
            : VideoEncoder.Equals("media_foundation", StringComparison.OrdinalIgnoreCase) ? "nvenc_direct"
            : SupportedVideoEncoders.FirstOrDefault(e => e.Equals(VideoEncoder, StringComparison.OrdinalIgnoreCase)) ?? VideoEncoder;
        Check(nameof(VideoEncoder), SupportedVideoEncoders.Contains(VideoEncoder), () => VideoEncoder = "nvenc_direct");
        // A codec this build cannot produce falls back to the default rather than reaching the
        // encoder: a typo in a config file must not stop the recorder, same as everywhere else.
        Check(nameof(VideoCodec), SupportedVideoCodecs.Contains(VideoCodec, StringComparer.OrdinalIgnoreCase),
            () => VideoCodec = "hevc");
        Check(nameof(VideoFrameRate), SupportedVideoFrameRates.Contains(VideoFrameRate), () => VideoFrameRate = 60);
        VideoResolution = VideoResolution.Trim().ToLowerInvariant();
        Check(nameof(VideoResolution), SupportedVideoResolutions.Contains(VideoResolution), () => VideoResolution = "native");
        Check(nameof(LastCustomVideo), LastCustomVideo is null or { IsCustomChoice: true }, () => LastCustomVideo = null);
        Check(nameof(NotificationType), SupportedNotificationTypes.Contains(NotificationType, StringComparer.OrdinalIgnoreCase),
            () => NotificationType = "overlay");
        TrayTheme = TrayTheme.Trim().ToLowerInvariant();
        Check(nameof(TrayTheme), TrayTheme is "system" or "light" or "dark", () => TrayTheme = "system");
        AudioMode = AudioMode.Trim().ToLowerInvariant();
        Check(nameof(AudioMode), AudioMode is "mixed" or "separate", () => AudioMode = "mixed");
        if (string.IsNullOrWhiteSpace(MicrophoneDevice))
            MicrophoneDevice = "default";

        if (unusable.Count > 0)
            report += $" No usable value for {string.Join(", ", unusable)}, so the default is in use.";

        // The limit was set for another folder than the one in use now, and the quota deletes for good.
        if (unusable.Contains(nameof(OutputFolder)) && MaxClipsFolderSizeGB > 0)
        {
            MaxClipsFolderSizeGB = 0;
            report += " The clips storage limit is off until you choose a folder and a limit.";
        }

        var bitrate = Math.Clamp(VideoBitrateMbps, MinVideoBitrateMbps, MaxVideoBitrateMbps);
        if (bitrate != VideoBitrateMbps)
        {
            VideoBitrateMbps = bitrate;
            report += $" VideoBitrateMbps goes from {MinVideoBitrateMbps} to {MaxVideoBitrateMbps}, so {bitrate} is in use.";
        }

        if (TryParseHotkey(ShortClipHotkey, out var shortKey) && TryParseHotkey(LongClipHotkey, out var longKey) && shortKey == longKey)
            report += $" {ShortClipHotkey} is the key of both clips, so it saves the short one and the long one has none.";

        return report.Length == 0 ? null : $"config.json:{report}";
    }

    /// <summary>
    /// Writes what was changed on this object since it was loaded or last saved, and nothing else.
    /// Creates the file with every value in it when there is none, so it can be edited by hand.
    /// </summary>
    public void Save()
    {
        if (Write(Changes(synced, Values(this))) is { } notice)
            UpdateService.LogDiagnostic($"Config: {notice}");
    }

    /// <summary>
    /// Applies one choice of the user's, here and in the file. Returns null, or a sentence for the user
    /// when the file could not simply be updated.
    /// </summary>
    /// <remarks>
    /// The change is also tried on what the file holds right now. Picking the value that is already in
    /// force here is still a change when the file says something else by now, and comparing this object
    /// with itself would miss it.
    /// <para>
    /// So <paramref name="change"/> runs twice. A toggle has to work out the new value beforehand, or it
    /// may write the opposite of what it left in memory.
    /// </para>
    /// </remarks>
    public string? Update(Action<ClippyConfig> change)
    {
        // From the first read to the write: a change made in between would be undone by this one.
        lock (WriteGate)
        {
            change(this);
            var changes = Changes(synced, Values(this));
            try
            {
                if (File.Exists(file) && Parse(File.ReadAllText(file), out _) is { } onDisk)
                {
                    var before = Values(onDisk);
                    change(onDisk);
                    foreach (var (key, value) in Changes(before, Values(onDisk)))
                        changes[key] = value;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Write runs into the same problem and reports it.
            }

            return Write(changes);
        }
    }

    /// <summary>
    /// Stores the clips folder that was chosen, together with the limit in force here. That is the one the
    /// clips in the folder were checked against, and the user was asked about. The file can hold another
    /// one, set for the folder before, and the next start would delete clips by it without a question.
    /// </summary>
    public string? UpdateOutputFolder(string folder)
    {
        var limit = MaxClipsFolderSizeGB;
        return Update(c => (c.OutputFolder, c.MaxClipsFolderSizeGB) = (folder, limit));
    }

    // Everything below goes through the source-generated context. JsonSerializer.Serialize(this, options)
    // is annotated RequiresUnreferencedCode/RequiresDynamicCode and is a real IL2026/IL3050 AOT warning;
    // the JsonTypeInfo overload is the AOT-safe one.
    private static Dictionary<string, string> Values(ClippyConfig config) =>
        JsonSerializer.SerializeToElement(config, ClippyConfigContext.Default.ClippyConfig)
            .EnumerateObject()
            .ToDictionary(p => p.Name, p => p.Value.GetRawText());

    private static Dictionary<string, string> Changes(
        Dictionary<string, string> before, Dictionary<string, string> after) =>
        after.Where(p => !before.TryGetValue(p.Key, out var old) || old != p.Value).ToDictionary();

    /// <summary>Puts the changed values into the file. Returns null, or what the user should know.</summary>
    private string? Write(Dictionary<string, string> changes)
    {
        lock (WriteGate)
        {
            try
            {
                string? notice = null;
                string content;
                Encoding encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
                if (!File.Exists(file))
                {
                    content = JsonSerializer.Serialize(this, ClippyConfigContext.Default.ClippyConfig);
                }
                else
                {
                    string text;
                    using (var reader = new StreamReader(file, encoding, detectEncodingFromByteOrderMarks: true))
                    {
                        text = reader.ReadToEnd();
                        encoding = reader.CurrentEncoding;
                    }

                    if (Parse(text, out _) is null)
                    {
                        // There is nothing to put a value into, so the file has to be written anew --
                        // but what is in it is the user's work, one missing comma away from being right.
                        var copy = KeepCopy();
                        notice = $"config.json could not be read. It was kept as {copy} and a new one was written.";
                        content = JsonSerializer.Serialize(this, ClippyConfigContext.Default.ClippyConfig);
                    }
                    else
                    {
                        content = changes.Aggregate(text, (current, change) => SetValue(current, change.Key, change.Value));
                        // Not UTF-8: the bytes behind these characters are already lost in the text.
                        if (content != text && text.Contains('\uFFFD'))
                            notice = $"config.json was not saved as UTF-8. The original was kept as {KeepCopy()}.";
                    }

                    if (content == text)
                    {
                        synced = Values(this);
                        return null;
                    }
                }

                ReplaceFile(content, encoding);
                synced = Values(this);
                if (notice is not null)
                    Console.WriteLine($"Config: {notice}");
                return notice;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Running from a read-only location is normal; recording proceeds with what is in memory.
                Console.WriteLine($"Config: could not write {file} ({ex.Message}).");
                return $"The change could not be saved to config.json ({ex.Message}).";
            }
        }
    }

    /// <summary>
    /// Copies the file beside itself as config.json.bad, or .bad2 and so on when an earlier copy with
    /// other content is already there. Returns the name of the copy.
    /// </summary>
    private string KeepCopy()
    {
        for (var n = 1; ; n++)
        {
            var copy = n == 1 ? $"{file}.bad" : $"{file}.bad{n}";
            if (!File.Exists(copy))
                File.Copy(file, copy);
            else if (!File.ReadAllBytes(copy).AsSpan().SequenceEqual(File.ReadAllBytes(file)))
                continue;

            return System.IO.Path.GetFileName(copy);
        }
    }

    /// <summary>
    /// Writes a temporary file and renames it over the real one, so a crash or a full disk in the
    /// middle leaves the old settings rather than half of the new ones.
    /// </summary>
    private void ReplaceFile(string content, Encoding encoding)
    {
        // A config.json that is a link into someone's dotfiles stays a link; its target is replaced.
        var target = File.Exists(file)
            ? new FileInfo(file).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? file
            : file;
        var temporary = target + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(encoding.GetPreamble());
                stream.Write(encoding.GetBytes(content));
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporary, target, overwrite: true);
        }
        catch
        {
            File.Delete(temporary);
            throw;
        }
    }

    /// <summary>
    /// Replaces one top-level value in the text of a config file, or adds it after the last one. Works
    /// on the text rather than on a parsed tree because the tree has no comments, and the file people
    /// start from is mostly comments.
    /// </summary>
    private static string SetValue(string text, string key, string value)
    {
        var utf8 = Encoding.UTF8.GetBytes(text);
        var reader = new Utf8JsonReader(utf8, new JsonReaderOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        });

        reader.Read(); // the opening brace
        var lastEnd = (int)reader.BytesConsumed;
        var empty = true;
        Range? found = null;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var matches = reader.ValueTextEquals(key);
            reader.Read();
            var start = (int)reader.TokenStartIndex;
            reader.Skip();
            lastEnd = (int)reader.BytesConsumed;
            empty = false;
            // No early exit: of two entries with one name, the last is the one a load uses.
            if (matches)
                found = start..lastEnd;
        }

        if (found is { } range)
            return Encoding.UTF8.GetString(utf8[..range.Start]) + value + Encoding.UTF8.GetString(utf8[range.End..]);

        var newline = text.Contains("\r\n") ? "\r\n" : "\n";
        return Encoding.UTF8.GetString(utf8[..lastEnd])
            + $"{(empty ? "" : ",")}{newline}  \"{key}\": {value}{(empty ? newline : "")}"
            + Encoding.UTF8.GetString(utf8[lastEnd..]);
    }

    /// <summary>
    /// "F9" -> 0x78, "NumPad5" -> 0x65. Function keys and the numeric keypad, because those are the
    /// blocks a game tends to leave alone -- the digit ROW is not offered on purpose, since a digit
    /// pressed during a match is far more likely to be aimed at something else.
    /// </summary>
    public static bool TryParseHotkey(string? name, out int vk)
    {
        vk = 0;
        if (string.IsNullOrWhiteSpace(name))
            return false;

        var key = name.Trim().ToUpperInvariant();

        // The keypad is VK_NUMPAD0..9 (0x60..0x69) -- a different block from the top-row digits
        // (0x30..0x39), and the reason a binding named "NumPad5" must never be confused with "5".
        if (key.StartsWith("NUMPAD", StringComparison.Ordinal)
            && key.Length == "NUMPAD0".Length
            && key[^1] is >= '0' and <= '9')
        {
            vk = 0x60 + (key[^1] - '0');
            return true;
        }

        if (!key.StartsWith('F') || key.Length < 2 || !int.TryParse(key[1..], out var number))
            return false;

        // F1..F24, which is the full range of function keys Windows defines.
        if (number is < 1 or > 24)
            return false;

        vk = 0x70 + number - 1;
        return true;
    }
}

/// <summary>
/// Source-generated JSON metadata. NativeAOT compiles reflection-based serialization out, and the
/// default resolver then throws at runtime, so this context is what makes the config file work.
/// </summary>
[JsonSourceGenerationOptions(
    WriteIndented = true,
    // config.example.json ships commented, because a config file you cannot explain is a config file
    // nobody edits. Deserialize takes its options from this attribute alone, so a separate
    // JsonSerializerOptions would look right and do nothing.
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true,
    // A null is a value of the wrong type like any other: reported, and its default used instead.
    RespectNullableAnnotations = true
)]
[JsonSerializable(typeof(ClippyConfig))]
public sealed partial class ClippyConfigContext : JsonSerializerContext;
