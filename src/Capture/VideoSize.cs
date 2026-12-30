namespace Clippy;

internal static class VideoSize
{
    // Fit inside the landscape or portrait box, rounding once to 4:2:0 pixels.
    // A reduced source stays reduced. Do not pad it back to the preset size.
    public static (int Width, int Height) Fit(int width, int height, string resolution)
    {
        if (width < 2 || height < 2)
            throw new ArgumentOutOfRangeException(nameof(width), "Video needs at least two pixels on each axis.");

        var (wide, high) = resolution switch
        {
            "native" => (int.MaxValue, int.MaxValue),
            "1080p" => (1920, 1080),
            "900p" => (1600, 900),
            "720p" => (1280, 720),
            "480p" => (854, 480),
            _ => throw new ArgumentException("Unknown resolution.", nameof(resolution)),
        };
        if (width < height)
            (wide, high) = (high, wide);
        var scale = Math.Min(1, Math.Min((double)wide / width, (double)high / height));
        int Even(int input) => Math.Clamp((int)Math.Round(input * scale / 2) * 2, 2, input & ~1);
        return (Even(width), Even(height));
    }
}
