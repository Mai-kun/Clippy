using System.Text.Json.Serialization;

namespace Clippy;

/// <summary>Preset identity follows the effective settings, including edits to config.json.</summary>
public readonly record struct VideoQuality(string Resolution, int FrameRate, int BitrateMbps)
{
    private static readonly VideoQuality[] Named =
    [
        new("720p", 30, 3),
        new("native", 60, 6),
        new("native", 60, 12),
    ];

    public const int Custom = 3;

    internal static VideoQuality NamedPreset(int index) => Named[index];

    [JsonIgnore]
    public int Preset
    {
        get
        {
            var index = Array.IndexOf(Named, this);
            return index < 0 ? Custom : index;
        }
    }

    internal bool IsCustomChoice =>
        ClippyConfig.SupportedVideoResolutions.Contains(Resolution) &&
        ClippyConfig.SupportedVideoFrameRates.Contains(FrameRate) &&
        BitrateMbps is >= ClippyConfig.MinVideoBitrateMbps and <= ClippyConfig.MaxVideoBitrateMbps &&
        Preset == Custom;

    public static VideoQuality From(ClippyConfig config) =>
        new(config.VideoResolution, config.VideoFrameRate, config.VideoBitrateMbps);

    private void Apply(ClippyConfig config) =>
        (config.VideoResolution, config.VideoFrameRate, config.VideoBitrateMbps) = (Resolution, FrameRate, BitrateMbps);

    /// <summary>One Update delegate for all three settings. Custom is unavailable until first used.</summary>
    public static Action<ClippyConfig>? Choose(ClippyConfig config, int index)
    {
        if (index == Custom)
        {
            var current = From(config);
            if (current.Preset == Custom)
                return current.Apply;
            return config.LastCustomVideo is { IsCustomChoice: true } saved ? saved.Apply : null;
        }
        return (uint)index < Named.Length ? Manual(config, Named[index].Apply) : null;
    }

    // Capture the previous tuple before Update runs the change on the live and disk copies.
    // Remember it only when leaving Custom, including a manual edit that matches a preset.
    public static Action<ClippyConfig> Manual(ClippyConfig config, Action<ClippyConfig> change)
    {
        var previous = From(config);
        return c =>
        {
            change(c);
            if (previous.Preset == Custom && From(c).Preset != Custom)
                c.LastCustomVideo = previous;
        };
    }
}
