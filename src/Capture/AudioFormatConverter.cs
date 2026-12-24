#if WINDOWS
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using NAudio.Dsp;

namespace Clippy;

/// <summary>
/// Turns packets of one PCM format into another, for a device that replaces the one the encoder was
/// built for. Converting is what keeps a clip playable across the switch: an AAC track has a single
/// configuration, and the ring still holds frames made with the first one.
///
/// Works on float32 in between. The level may exceed full scale after a downmix, so whatever limits it
/// has to run between <see cref="Convert"/> and <see cref="Encode"/>.
/// </summary>
internal sealed class AudioFormatConverter
{
    // -3 dB for centre, LFE and surrounds, as in the downmix of MfAudioEncoder.
    private const float SurroundGain = 0.707f;

    private readonly PcmFormat source;
    private readonly PcmFormat target;
    private readonly WdlResampler? resampler;

    private float[] decoded = [];
    private float[] mapped = [];
    private float[] resampled = [];
    private byte[] encoded = [];

    public AudioFormatConverter(PcmFormat source, PcmFormat target)
    {
        RequireSupported(source);
        RequireSupported(target);
        this.source = source;
        this.target = target;

        if (source.SampleRate != target.SampleRate)
        {
            resampler = new WdlResampler();
            resampler.SetMode(true, 0, true, 64, 32); // windowed sinc: linear interpolation dulls the treble
            resampler.SetFeedMode(true);              // give it a packet, take what that makes
            resampler.SetRates(source.SampleRate, target.SampleRate);
        }
    }

    /// <summary>Samples of a source packet as float32, still in the source's rate and channels.</summary>
    public Span<float> Decode(ReadOnlySpan<byte> packet)
    {
        var width = source.BitsPerSample / 8;
        var samples = Reserve(ref decoded, packet.Length / width);
        if (source.IsFloat)
        {
            MemoryMarshal.Cast<byte, float>(packet).CopyTo(samples);
            return samples;
        }

        for (var i = 0; i < samples.Length; i++)
        {
            var sample = packet.Slice(i * width, width);
            samples[i] = width switch
            {
                2 => BinaryPrimitives.ReadInt16LittleEndian(sample) / 32768f,
                3 => ((sample[0] << 8) | (sample[1] << 16) | (sample[2] << 24)) / 2147483648f,
                _ => BinaryPrimitives.ReadInt32LittleEndian(sample) / 2147483648f,
            };
        }
        return samples;
    }

    /// <summary>The target's channels and rate. The number of frames varies by one from packet to packet.</summary>
    public Span<float> Convert(Span<float> samples)
    {
        if (source.Channels != target.Channels)
            samples = MapChannels(samples);
        if (resampler is null)
            return samples;

        var channels = target.Channels;
        var frames = samples.Length / channels;
        var wanted = resampler.ResamplePrepare(frames, channels, out var input);
        samples[..(Math.Min(wanted, frames) * channels)].CopyTo(input);

        var room = (int)((long)frames * target.SampleRate / source.SampleRate) + 16;
        var output = Reserve(ref resampled, room * channels);
        return output[..(resampler.ResampleOut(output, frames, room, channels) * channels)];
    }

    /// <summary>Samples in the target's encoding. They must be within full scale.</summary>
    public ReadOnlySpan<byte> Encode(ReadOnlySpan<float> samples)
    {
        if (target.IsFloat)
            return MemoryMarshal.AsBytes(samples);

        var width = target.BitsPerSample / 8;
        var bytes = Reserve(ref encoded, samples.Length * width);
        for (var i = 0; i < samples.Length; i++)
        {
            // Aligned to the top of 32 bits, so a narrower container takes the most significant bytes.
            var value = (int)Math.Clamp(Math.Round(samples[i] * 2147483648.0), int.MinValue, int.MaxValue);
            var sample = bytes.Slice(i * width, width);
            switch (width)
            {
                case 2:
                    BinaryPrimitives.WriteInt16LittleEndian(sample, (short)(value >> 16));
                    break;
                case 3:
                    sample[0] = (byte)(value >> 8);
                    sample[1] = (byte)(value >> 16);
                    sample[2] = (byte)(value >> 24);
                    break;
                default:
                    BinaryPrimitives.WriteInt32LittleEndian(sample, value);
                    break;
            }
        }
        return bytes;
    }

    /// <summary>
    /// Channels in WAVEFORMATEXTENSIBLE order: FL, FR, C, LFE, then left and right alternating. A channel
    /// the target has is copied, one it lacks is folded into the front pair, one the source lacks stays
    /// silent. Mono plays on both sides at its own level.
    /// </summary>
    private Span<float> MapChannels(ReadOnlySpan<float> samples)
    {
        var frames = samples.Length / source.Channels;
        var output = Reserve(ref mapped, frames * target.Channels);
        output.Clear();
        for (var i = 0; i < frames; i++)
        {
            var from = samples.Slice(i * source.Channels, source.Channels);
            var to = output.Slice(i * target.Channels, target.Channels);
            if (target.Channels == 1)
            {
                foreach (var sample in from)
                    to[0] += sample / source.Channels;
            }
            else if (source.Channels == 1)
            {
                to[0] = to[1] = from[0];
            }
            else
            {
                for (var channel = 0; channel < from.Length; channel++)
                {
                    var sample = from[channel];
                    if (channel < to.Length)
                        to[channel] += sample;
                    else if (channel is 2 or 3)
                    {
                        to[0] += SurroundGain * sample;
                        to[1] += SurroundGain * sample;
                    }
                    else
                        to[channel & 1] += SurroundGain * sample;
                }
            }
        }
        return output;
    }

    /// <summary>Called when a device is opened, so an exotic one is refused there and not on its first packet.</summary>
    public static void RequireSupported(PcmFormat format)
    {
        if (format.IsFloat ? format.BitsPerSample != 32 : format.BitsPerSample is not (16 or 24 or 32))
            throw new NotSupportedException($"cannot convert audio to or from {format}.");
    }

    private static Span<T> Reserve<T>(ref T[] buffer, int length)
    {
        if (buffer.Length < length)
            buffer = new T[Math.Max(length, buffer.Length * 2)];
        return buffer.AsSpan(0, length);
    }
}
#endif
