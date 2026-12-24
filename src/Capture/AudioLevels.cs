namespace Clippy;

/// <summary>Applies a gain that may change with every packet, without a step between packets.</summary>
internal sealed class GainRamp
{
    private float current = float.NaN;

    /// <summary>Reaches <paramref name="gain"/> at the end of these samples, from wherever the last ones ended.</summary>
    public void Apply(Span<float> samples, int channels, float gain)
    {
        var from = float.IsNaN(current) ? gain : current;
        current = gain;

        if (from == gain)
        {
            if (gain != 1f)
            {
                for (var i = 0; i < samples.Length; i++)
                    samples[i] *= gain;
            }
            return;
        }

        var frames = samples.Length / channels;
        for (var frame = 0; frame < frames; frame++)
        {
            var now = from + ((gain - from) * (frame + 1) / frames);
            for (var channel = 0; channel < channels; channel++)
                samples[(frame * channels) + channel] *= now;
        }
    }
}

/// <summary>
/// Keeps samples within full scale. Undoing the volume slider multiplies by up to 40 dB, and the engine's
/// float mix may exceed 1.0 on its own; the encoder takes integers and would cut the peaks off flat.
///
/// Gain drops at once for the sample that needs it, for all channels together so the stereo image stays
/// put, and comes back smoothly. The state carries over from packet to packet, so where a packet ends
/// cannot be heard. Until something exceeds full scale the samples are not touched at all.
/// </summary>
internal sealed class AudioLimiter
{
    private const double ReleaseSeconds = 0.15;

    private readonly int channels;
    private readonly double release;

    // double: the last steps of the release are smaller than a float can add to a number close to 1, and
    // the gain would stay just under it for good.
    private double gain = 1;

    public AudioLimiter(int sampleRate, int channels)
    {
        this.channels = channels;
        release = 1 - Math.Exp(-1 / (ReleaseSeconds * sampleRate));
    }

    /// <summary>Lowest gain since it was last reset, for the log.</summary>
    public double LowestGain { get; private set; } = 1;

    public void ResetLowestGain() => LowestGain = 1;

    public void Process(Span<float> samples)
    {
        for (var start = 0; start + channels <= samples.Length; start += channels)
        {
            var frame = samples.Slice(start, channels);
            var peak = 0f;
            foreach (var sample in frame)
                peak = Math.Max(peak, Math.Abs(sample));

            if (gain < 1)
            {
                gain += (1 - gain) * release;
                if (gain > 0.99999)
                    gain = 1;
            }
            if (peak * gain > 1)
            {
                gain = 1 / peak;
                LowestGain = Math.Min(LowestGain, gain);
            }

            if (gain < 1)
            {
                foreach (ref var sample in frame)
                    sample = Math.Clamp((float)(sample * gain), -1f, 1f);
            }
        }
    }
}
