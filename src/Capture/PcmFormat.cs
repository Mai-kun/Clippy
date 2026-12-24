namespace Clippy;

/// <summary>Layout of interleaved PCM, stripped of everything WASAPI-specific.</summary>
/// <param name="BitsPerSample">Container width: 24 for a packed studio format, 32 for float32 or 24-in-32.</param>
/// <param name="ValidBits">Bits of real precision, aligned to the most significant end of the container.</param>
internal readonly record struct PcmFormat(int SampleRate, int Channels, int BitsPerSample, int ValidBits, bool IsFloat)
{
    /// <summary>Bytes per sample frame.</summary>
    public int BlockAlign => Channels * (BitsPerSample / 8);

    public static PcmFormat Float32(int sampleRate, int channels) => new(sampleRate, channels, 32, 32, true);

    public override string ToString() =>
        $"{SampleRate} Hz, {Channels} ch, {BitsPerSample} bit {(IsFloat ? "float" : "int")}";
}
