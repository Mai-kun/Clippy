namespace Clippy;

/// <summary>
/// A video encoder, whatever is under it.
/// </summary>
/// <remarks>
/// The point of this is narrow and deliberate: everything downstream of the encoder -- the ring
/// buffer, the capture-clock timestamps, TrackAligner, Mp4Writer -- must not be able to tell which
/// encoder produced the bytes. The A/V alignment in this project was measured and tuned to the
/// millisecond, and that alignment is entirely downstream of this interface. Swapping what is above
/// it is therefore safe; changing anything below it is not.
///
/// How a picture gets in is not part of it, because no two encoders take the same thing: one wants the
/// texture where it is, the other the pixels in system memory.
///
/// Dispose moves the pictures the encoder still holds into the ring and reports what went wrong. It
/// does not throw: it also runs where a broken encoder is replaced, and an exception there would take
/// the replacement with it.
/// </remarks>
internal interface IVideoEncoder : IDisposable
{
    /// <summary>
    /// What a player needs for the pictures of this encoder. Null until the encoder has told, and still
    /// there after Dispose, because the pictures are.
    /// </summary>
    StreamFormat? Format { get; }

    /// <summary>True when no more pictures will come out: it broke, ended by itself, or was disposed.</summary>
    bool Failed { get; }

    /// <summary>Where the encoded pictures go. To be called before the first picture goes in.</summary>
    void StartDrain(RingBuffer target);
}

/// <summary>
/// An audio encoder, whatever is under it. <see cref="IDisposable.Dispose"/> does the same as that of
/// a video encoder: the rest goes into the ring, and nothing is thrown.
/// </summary>
/// <remarks>
/// The unit is ADTS, not raw AAC, and that is a load-bearing detail rather than an accident:
/// <see cref="AdtsFrameParser"/> reads ADTS headers to find frame boundaries and measure duration,
/// and <see cref="AudioTimeline"/> derives audio time from the frame count. An encoder that emits raw AAC
/// access units has to add the ADTS headers itself before handing anything here.
/// </remarks>
internal interface IAudioEncoder : IDisposable
{
    /// <summary>True when no more sound will come out: it broke, ended by itself, or was disposed.</summary>
    bool Failed { get; }

    /// <summary>PCM samples for the moment identified by <paramref name="qpcPosition"/>. Never blocks.</summary>
    void Write(ReadOnlySpan<byte> samples, long qpcPosition);

    void StartDrain(RingBuffer target);
}
