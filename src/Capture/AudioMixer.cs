#if WINDOWS
namespace Clippy;

/// <param name="samples">Interleaved, and may exceed full scale. The receiver may change them.</param>
/// <param name="position">Capture time of the first one, in 100 ns units.</param>
internal delegate void MixedHandler(Span<float> samples, long position);

/// <summary>
/// Adds the microphone to the system sound. Both come in packets with a capture time, from clocks of their
/// own, and either may pause: loopback delivers nothing while the system is silent, and a microphone can be
/// unplugged. What comes out is one stream without overlaps, placed by those times.
///
/// Nothing here has a timer. Every packet releases what both inputs have reached, and an input that is
/// more than <see cref="MaxWaitSeconds"/> behind the other is taken to be silent.
/// </summary>
/// <remarks>Not thread safe: the caller lets in one packet at a time.</remarks>
internal sealed class AudioMixer
{
    public const int System = 0;
    public const int Microphone = 1;

    /// <summary>
    /// Longer than the 100 ms capture buffer. It is also how much of the voice is missing at the end of a
    /// clip that is saved while nothing else is playing.
    /// </summary>
    public const double MaxWaitSeconds = 0.2;

    // Packet stamps jitter, so a packet normally goes right behind the previous one. Their average is
    // followed instead: two sound cards are a few tens of ppm apart, which is a tenth of a second in an hour.
    private const double AveragedPackets = 100;
    private const double DriftSeconds = 0.002;

    private struct Input
    {
        public bool Started;
        public long Next;     // the frame behind its last one
        public double Drift;  // how much later its packets are stamped than they are placed, in frames
    }

    private readonly int sampleRate;
    private readonly int channels;
    private readonly MixedHandler output;
    private readonly Input[] inputs = new Input[2];

    // Frames are counted from here.
    private readonly long origin;

    // The sum so far, from the frame `released` on; zero behind the end of the longer input.
    private float[] pending = [];
    private float[] stretched = [];
    private long released;

    /// <param name="start">Everything before this time has been recorded already and is left out.</param>
    public AudioMixer(int sampleRate, int channels, long start, MixedHandler output)
    {
        this.sampleRate = sampleRate;
        this.channels = channels;
        this.output = output;
        origin = start;
    }

    private long MaxWait => (long)(MaxWaitSeconds * sampleRate);

    private long End => Math.Max(released, Math.Max(inputs[System].Next, inputs[Microphone].Next));

    /// <summary>Adds a packet and hands out whatever is complete with it.</summary>
    public void Add(int input, ReadOnlySpan<float> samples, long position)
    {
        if (samples.IsEmpty)
            return;

        ref var state = ref inputs[input];
        var at = (long)Math.Round((position - origin) * (double)sampleRate / 10_000_000);
        if (state.Started)
        {
            var distance = at - state.Next;
            if (distance > AudioTimeline.GapThresholdSeconds * sampleRate)
            {
                state.Drift = 0;
            }
            else if (distance < -AudioTimeline.OverlapThresholdSeconds * sampleRate)
            {
                // More sound than time has passed, after a switch to another device for instance.
                state.Drift = 0;
                if (-distance >= samples.Length / channels)
                    return;
                samples = samples[(int)(-distance * channels)..];
                at = state.Next;
            }
            else
            {
                at = state.Next;
                state.Drift += (distance - state.Drift) / AveragedPackets;
                if (Math.Abs(state.Drift) > DriftSeconds * sampleRate)
                {
                    var step = Math.Sign(state.Drift);
                    state.Drift -= step;
                    samples = Stretch(samples, step);
                }
            }
        }

        var frames = samples.Length / channels;
        var end = End;
        if (at > end + MaxWait)
        {
            // Both were away. The pause stays a pause, which the encoder's timeline knows how to fill.
            Release(end);
            released = at;
        }

        state.Started = true;
        state.Next = at + frames;

        var late = (int)Math.Clamp(released - at, 0, frames);
        if (late < frames)
        {
            var offset = (int)(at + late - released) * channels;
            samples = samples[(late * channels)..];
            if (pending.Length < offset + samples.Length)
                Array.Resize(ref pending, Math.Max(offset + samples.Length, pending.Length * 2));
            for (var i = 0; i < samples.Length; i++)
                pending[offset + i] += samples[i];
        }

        end = End;
        Release(Math.Min(Reached(System, end), Reached(Microphone, end)));
    }

    /// <summary>
    /// Hands out the rest, for a caller that goes on without the mixer. While the system sound is running
    /// that is up to its last packet, so the next one joins without an overlap.
    /// </summary>
    public void Flush()
    {
        var end = End;
        Release(IsBehind(System, end) ? end : inputs[System].Next);
    }

    private bool IsBehind(int input, long end) => !inputs[input].Started || inputs[input].Next < end - MaxWait;

    private long Reached(int input, long end) => IsBehind(input, end) ? end - MaxWait : inputs[input].Next;

    private void Release(long until)
    {
        if (until <= released)
            return;

        var count = (int)(until - released) * channels;
        if (pending.Length < count)
            Array.Resize(ref pending, count);
        output(pending.AsSpan(0, count), origin + (long)Math.Round(released * 10_000_000.0 / sampleRate));
        released = until;

        pending.AsSpan(count).CopyTo(pending);
        pending.AsSpan(pending.Length - count).Clear();
    }

    /// <summary>One frame more or less. Interpolated, because a frame that is repeated or missing clicks.</summary>
    private ReadOnlySpan<float> Stretch(ReadOnlySpan<float> samples, int step)
    {
        var frames = samples.Length / channels;
        var wanted = frames + step;
        if (frames < 2 || wanted < 2)
            return samples;

        if (stretched.Length < wanted * channels)
            stretched = new float[wanted * channels];
        for (var frame = 0; frame < wanted; frame++)
        {
            var from = frame * (double)(frames - 1) / (wanted - 1);
            var left = Math.Min((int)from, frames - 2);
            var share = (float)(from - left);
            for (var channel = 0; channel < channels; channel++)
            {
                var a = samples[(left * channels) + channel];
                var b = samples[((left + 1) * channels) + channel];
                stretched[(frame * channels) + channel] = a + ((b - a) * share);
            }
        }
        return stretched.AsSpan(0, wanted * channels);
    }
}
#endif
