using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using SharpGen.Runtime;
using Vortice.MediaFoundation;

namespace Clippy;

/// <summary>
/// Encodes system audio in-process with the Windows AAC MFT, pushing ADTS straight into the ring.
///
/// The point of this class is to delete a dependency, not to change behaviour. ffmpeg's audio path cost
/// a second process, a pipe, an ADTS stdout parser and about 245 ms of latency that had to be
/// subtracted out of the timeline. The MFT path removes the process and the pipe; the timestamps are
/// computed the same way as before, so the A/V alignment measured in phase 4 still holds.
///
/// Three things about this encoder are not obvious and all three cost real time:
///
/// 1. Media types must come from GetOutputAvailableType, never be built by hand. A hand-built type
///    with every attribute set correctly is still refused with MF_E_ATTRIBUTENOTFOUND, because the
///    encoder wants attributes nobody thought of.
/// 2. The output sample must be created WITH a pre-allocated buffer. An empty IMFSample makes
///    ProcessOutput fail with E_INVALIDARG, which reads like a codec fault and is not one.
/// 3. The encoder has look-ahead: the first ProcessOutput calls answer MF_E_TRANSFORM_NEED_MORE_INPUT
///    and the input queue holds a single frame, so the loop must drain before it feeds.
///    MF_E_NOTACCEPTING on ProcessInput is that queue, not an error.
///
/// ponytail: WASAPI delivers float32 and the MFT wants integer PCM, so there is a conversion here.
/// A studio-format endpoint (e.g. 24-bit / 48 kHz) delivers 24-bit integer instead of float32 --
/// packed into 3 bytes, or with 24 valid bits padded into a 32-bit container -- and ToInt16 takes
/// the top 16 bits of every sample in either layout. There is no resampler here -- the endpoint's own
/// rate (48 kHz or 44.1 kHz, chosen per device at startup) is what the MFT is configured for, and
/// <see cref="AudioCapture"/> converts a device this class does not accept. Multichannel endpoints
/// (quad/5.1/7.1 on gaming headsets) are downmixed to stereo inside the same conversion, because the
/// input type promises the MFT exactly 2 channels.
/// </summary>
internal sealed class MfAudioEncoder : IAudioEncoder
{
    // The two rates the system CLSID_AACEncoderMFT accepts natively. The endpoint's own rate is used
    // verbatim -- no resampler anywhere -- so a 44.1 kHz device is configured for 44.1 kHz instead of
    // being refused outright (the old behaviour, which showed up as "no sound" on those machines).
    private const int Rate48k = 48000;
    private const int Rate44k = 44100;

    // The MFT side is always stereo 16-bit: multichannel endpoints are downmixed in ToInt16, so the
    // input type's promise and the bytes fed to it can never disagree.
    private const uint Channels = 2;
    private const int SamplesPerFrame = 1024;                              // AAC-LC frame size, fixed.
    private const int FrameBytes = SamplesPerFrame * (int)Channels * 2;    // 16-bit samples.
    private const int OutputBytesPerFrame = (int)Channels * 2;             // stereo s16, one sample frame.

    // Standard ITU/SMPTE downmix attenuation for centre/LFE/surround channels.
    private const float SurroundGain = 0.707f;

    // MFTEnumEx flags. SYNCMFT because this encoder is synchronous; SORTANDFILTER so the built-in
    // encoder sorts ahead of any third-party one. The other bits of the suggested 0x51 (HARDWARE,
    // FIELDOFUSE) would have HIDDEN the software encoder this whole class is built around.
    private const uint EnumFlags = 0x00000008 | 0x00000040;

    // Preferred output bitrates, best first. 192k is what the ffmpeg path asked for, so swapping
    // encoders does not silently change quality; 128k is the fallback when 192k is not offered.
    private static readonly uint[] PreferredBitrates = [192_000, 128_000];

    // MF_MT_AAC_PAYLOAD_TYPE = 1 selects ADTS. Zero is the headerless form, which AdtsFrameParser
    // cannot frame at all, so this one attribute is what the whole audio path stands on.
    private const uint PayloadTypeAdts = 1;

    // Normal conversation with a buffered MFT, not failures. Named so the catch sites read as
    // "needs another frame" instead of as magic hex numbers.
    private const int NotAccepting = unchecked((int)0xC00D36B5);            // MF_E_NOTACCEPTING
    private const int TransformNeedMoreInput = unchecked((int)0xC00D6D72);  // MF_E_TRANSFORM_NEED_MORE_INPUT

    // ~5 s of audio at 10 ms packets. Overflow is counted, never silent: a dropped buffer is a hole
    // in the recording and pretending otherwise hides it in the sample accounting.
    private const int QueueLimit = 512;
    private const int MaxPooledBytes = 256 * 1024;

    // WASAPI reports qpcPosition in 100 ns units whatever the performance counter's own frequency is.
    private const double QpcPositionsPerSecond = 10_000_000.0;

    // Silence is encoded in pieces of this one buffer: zero is silence in every PCM format.
    private static readonly byte[] Silence = new byte[32 * 1024];

    private readonly IMFActivate activation;
    private readonly IMFTransform transform;
    private readonly int sourceRate;
    private readonly int sourceChannels;

    // The peaks were limited before they got here, but a sum of channels can exceed full scale again.
    private readonly AudioLimiter? downmixLimiter;
    private readonly bool sourceIsFloat;
    // Layout of one source sample, fixed once from the endpoint's real format. Loopback is float32 on
    // most machines, but a studio-format endpoint delivers 24-bit integer -- packed in 3 bytes, or 24
    // valid bits padded into a 32-bit container. Reading either as 16-bit integer shifts every sample
    // and the encoder rejects the garbage: that was the "no sound" report on those machines.
    private readonly int sourceValidBits;      // 16 or 24 for integer sources; 0 for float32.
    private readonly int sourceBytesPerSample; // 2 (int16), 3 (packed 24), 4 (float32 or 24-in-32).
    private readonly double masterZeroSeconds;

    // Derived from the endpoint's real rate, not a constant: 1024 samples last 213333.3.. hundred-ns
    // at 48 kHz and 232199.5.. at 44.1 kHz, and the MFT's own timeline must agree with whichever the
    // device delivers.
    private readonly long frameDuration100ns;

    private readonly BlockingCollection<(byte[] Pcm, int Length, double Seconds, bool AfterLoss)> queue =
        new(new ConcurrentQueue<(byte[], int, double, bool)>());
    private readonly ConcurrentStack<byte[]> bufferPool = new();
    private readonly object gate = new();
    private Thread? worker;
    private volatile bool disposed;

    private RingBuffer? ring;

    // Worker thread only.
    private readonly byte[] carry = new byte[FrameBytes];
    private int carryLength;
    private byte[] conversionBuffer = new byte[65536];
    private volatile bool broken;

    // Identical in method to FfmpegAudioEncoder: anchored to the shared-clock time of the first sample,
    // after which every frame's time comes from its ordinal. Never from when bytes came back out of an
    // encoder, which is what put a constant offset into every timestamp before.
    private readonly AudioTimeline timeline;
    private long framesFed;
    private int frameOrdinal;
    private bool anchorLogged;
    private bool lostPacket;

    private long queuedSamples;
    private long fedSamples;
    private long droppedSamples;
    private long silentSamples;
    private int buffersWritten;

    private MfAudioEncoder(
        IMFActivate activation,
        IMFTransform transform,
        int sourceRate,
        int sourceChannels,
        bool sourceIsFloat,
        int sourceValidBits,
        int sourceBytesPerSample,
        double masterZeroSeconds)
    {
        this.activation = activation;
        this.transform = transform;
        this.sourceRate = sourceRate;
        this.sourceChannels = sourceChannels;
        downmixLimiter = sourceChannels > Channels ? new AudioLimiter(sourceRate, (int)Channels) : null;
        this.sourceIsFloat = sourceIsFloat;
        this.sourceValidBits = sourceValidBits;
        this.sourceBytesPerSample = sourceBytesPerSample;
        this.masterZeroSeconds = masterZeroSeconds;
        frameDuration100ns = SamplesPerFrame * 10_000_000L / sourceRate;
        timeline = new AudioTimeline(sourceRate);
    }

    /// <summary>Packets refused because the queue was full, and packets waiting in it; for the self-test.</summary>
    internal int DroppedPackets { get; private set; }
    internal int QueuedPackets => queue.Count;
    internal bool NativeResourcesReleased => activation.NativePointer == 0 && transform.NativePointer == 0;

    /// <summary>
    /// Bytes per source sample: 4 for float32, 2 for 16-bit integer, 3 for packed 24-bit, 4 for
    /// 24 valid bits padded into a 32-bit container.
    /// </summary>
    private int SourceBytesPerSample => sourceBytesPerSample;

    public bool Failed => disposed || broken;

    /// <summary>The ring is where encoded frames go; nothing is encoded before this is set.</summary>
    public void StartDrain(RingBuffer target)
    {
        lock (gate)
        {
            ring = target;
        }
    }

    /// <summary>Queues one buffer. Never blocks: the WASAPI callback must not stall on a codec.</summary>
    public void Write(ReadOnlySpan<byte> samples, long qpcPosition)
    {
        if (disposed)
            return;

        // On the SAME shared clock the video uses. Both tracks subtract the same hardware zero, taken
        // before any capture existed; deriving the zero here instead put it hundreds of milliseconds
        // late and that delay landed in every audio timestamp.
        var seconds = (qpcPosition / QpcPositionsPerSecond) - masterZeroSeconds;
        if (!anchorLogged)
        {
            anchorLogged = true;
            Console.WriteLine($"[sync] MFT audio anchored at {seconds:F3}s from the first packet's " +
                              $"qpcPosition minus masterZero={masterZeroSeconds:F3}, {sourceRate} Hz");
        }

        // The loss travels with the next packet that does get through, so the timeline can put silence
        // where the lost one was instead of moving everything after it.
        if (queue.Count >= QueueLimit)
        {
            droppedSamples += samples.Length / (sourceChannels * SourceBytesPerSample);
            DroppedPackets++;
            lostPacket = true;
            return;
        }

        queuedSamples += samples.Length / (sourceChannels * SourceBytesPerSample);

        if (!bufferPool.TryPop(out var buf) || buf.Length < samples.Length)
            buf = new byte[Math.Max(samples.Length, 16384)];

        samples.CopyTo(buf);

        bool accepted;
        try { accepted = queue.TryAdd((buf, samples.Length, seconds, lostPacket)); }
        catch (InvalidOperationException) when (disposed)
        {
            // A final callback raced CompleteAdding during a pause.
            Recycle(buf);
            return;
        }
        if (!accepted)
        {
            droppedSamples += samples.Length / (sourceChannels * SourceBytesPerSample);
            lostPacket = true;
            Recycle(buf);
            return;
        }

        lostPacket = false;
        buffersWritten++;
    }

    /// <summary>
    /// Back to the pool, unless the buffer is far beyond packet size: the pool never shrinks, so one
    /// oversized packet would stay allocated for as long as the recorder runs.
    /// </summary>
    private void Recycle(byte[] buffer)
    {
        if (bufferPool.Count < 32 && buffer.Length <= MaxPooledBytes)
            bufferPool.Push(buffer);
    }

    /// <summary>
    /// Whether this encoder can be fed the format as it is. The rate has to be one the system encoder
    /// takes, because it would shift the pitch of any other without a word, and the sample layout one
    /// that ToInt16 reads. The number of channels is no reason to refuse: ToInt16 mixes everything above
    /// stereo down and plays mono on both sides.
    /// </summary>
    public static bool Accepts(PcmFormat format) =>
        format.SampleRate is Rate48k or Rate44k
        && (format.IsFloat
            ? format.BitsPerSample == 32
            : format.BitsPerSample is 16 or 24 || format is { BitsPerSample: 32, ValidBits: 24 });

    /// <summary>
    /// Finds, configures and returns a ready encoder. Throws with a specific reason when this machine
    /// cannot do it, because the caller's response is to fall back to ffmpeg and a vague failure makes
    /// that fallback look like a bug rather than a decision.
    /// </summary>
    public static MfAudioEncoder Start(PcmFormat format, double masterZeroSeconds)
    {
        // MFStartup's only argument is "use the light-weight version of the platform", NOT an MF
        // version number: MF_VERSION is chosen by the library, and passing one here does not compile.
        MediaFactory.MFStartup(useLightVersion: false).CheckError();

        try
        {
            if (!Accepts(format))
                throw new NotSupportedException(
                    $"it takes {Rate48k} or {Rate44k} Hz in 32-bit float, 16-bit or 24-bit samples, not {format} " +
                    $"with {format.ValidBits} valid bits.");

            // The Vortice 3.8.3 collection overload loses the array's base address.
            // The caller owns both the array and one COM reference per candidate.
            MediaFactory.MFTEnumEx(
                TransformCategoryGuids.AudioEncoder,
                EnumFlags,
                new RegisterTypeInfo { GuidMajorType = MediaTypeGuids.Audio, GuidSubtype = AudioFormatGuids.Pcm },
                new RegisterTypeInfo { GuidMajorType = MediaTypeGuids.Audio, GuidSubtype = AudioFormatGuids.Aac },
                out var candidates, out var count);

            var next = 0;
            try
            {
                if (count == 0)
                    throw new InvalidOperationException("no registered AAC encoder accepts PCM on this machine.");

                Exception? lastProblem = null;
                while (next < count)
                {
                    var activation = new IMFActivate(Marshal.ReadIntPtr(candidates, next * IntPtr.Size));
                    next++;
                    IMFTransform? transform = null;
                    try
                    {
                        transform = activation.ActivateObject<IMFTransform>();
                        return Configure(activation, transform, format, masterZeroSeconds);
                    }
                    catch (Exception ex)
                    {
                        ReleaseCandidate(activation, transform);
                        lastProblem = ex;
                    }
                }

                throw new InvalidOperationException(
                    $"every AAC encoder candidate failed; the last said: {lastProblem?.Message}", lastProblem);
            }
            finally
            {
                // Only unvisited candidates still belong to the enumeration.
                for (; next < count; next++)
                    Marshal.Release(Marshal.ReadIntPtr(candidates, next * IntPtr.Size));
                Marshal.FreeCoTaskMem(candidates);
            }
        }
        catch
        {
            // MFStartup succeeded but nothing was built, so the process-wide lock has to go back.
            MediaFactory.MFShutdown();
            throw;
        }
    }

    private static MfAudioEncoder Configure(
        IMFActivate activate,
        IMFTransform transform,
        PcmFormat format,
        double masterZeroSeconds)
    {
        // The built-in encoder has no friendly name at all, so the CLSID is the only identifier
        // Windows reliably provides here.
        var clsid = activate.GetGUID(TransformAttributeKeys.MftTransformClsidAttribute);
        uint bitrate;
        using (var output = FindOutput(transform, format.SampleRate) ?? throw new InvalidOperationException(
            $"no {format.SampleRate} Hz / {Channels} ch ADTS output type offered."))
        using (var input = FindInput(transform, format.SampleRate) ?? throw new InvalidOperationException(
            $"no {format.SampleRate} Hz / {Channels} ch 16-bit PCM input type offered."))
        {
            transform.SetInputType(0, input, 0);
            transform.SetOutputType(0, output, 0);
            transform.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, 0);
            bitrate = Read(output, MediaTypeAttributeKeys.AvgBitrate) ?? 0;
        }

        var downmix = format.Channels > Channels ? $", downmixed from {format.Channels} ch" : "";
        Console.WriteLine($"[mft] audio encoder {clsid}: {format.SampleRate} Hz, {Channels} ch{downmix}, " +
                          $"{bitrate / 1000} kbps AAC-LC, payload type {PayloadTypeAdts} (ADTS)");

        // Layout of the source stream, per the check in Start: float32, 16-bit int, packed 24-bit, or
        // 24 valid bits in a 32-bit container. The bytes-per-sample figure is the container width, so
        // a packed 24-bit endpoint steps 3 bytes per sample (6 per stereo frame) through ToInt16.
        var isFloat = format.IsFloat;
        var encoder = new MfAudioEncoder(
            activate,
            transform,
            format.SampleRate,
            format.Channels,
            isFloat,
            sourceValidBits: isFloat ? 0 : Math.Min(format.ValidBits, 24),
            sourceBytesPerSample: format.BitsPerSample / 8,
            masterZeroSeconds);

        encoder.worker = new Thread(encoder.RunWorker) { IsBackground = true, Name = "clippy-mft-audio" };
        encoder.worker.Start();
        return encoder;
    }

    /// <summary>
    /// The whole encoder loop: pull queued PCM, convert to 16-bit, feed whole 1024-sample frames, and
    /// push whatever ADTS comes back into the ring stamped from the frame ordinal.
    ///
    /// The leftover carries between packets because WASAPI packets do not divide 1024 (480 samples per
    /// packet at 48 kHz, so 2.13 packets per frame). Feeding only whole frames is what keeps the
    /// ordinal arithmetic exact -- and therefore the A/V alignment exact.
    /// </summary>
    private void Pump()
    {
        // CompleteAdding ends the loop, and only once the queue is empty: whatever is left in it is real
        // audio that arrived before shutdown, and stopping early would cut the tail of every recording.
        foreach (var item in queue.GetConsumingEnumerable())
        {
            try
            {
                if (!broken && !EncodePacket(item.Pcm.AsSpan(0, item.Length), item.Seconds, item.AfterLoss))
                    StopAccepting("it stopped accepting input");
            }
            catch (SharpGenException ex)
            {
                // Unhandled on this thread it would take the whole recorder down, video included.
                StopAccepting(ex.Message);
            }
            Recycle(item.Pcm);
        }

        if (broken)
            return;

        // Drain the encoder's own look-ahead so its last frames are not stranded inside it.
        for (var i = 0; i < 8 && DrainOutput(); i++)
        {
        }
    }

    private void StopAccepting(string reason)
    {
        broken = true;
        UpdateService.LogDiagnostic($"Audio: the AAC encoder failed ({reason}).");
    }

    /// <summary>Encodes one packet, preceded by the silence that belongs between it and the last one.</summary>
    private bool EncodePacket(ReadOnlySpan<byte> packet, double seconds, bool afterLoss)
    {
        var blockAlign = sourceChannels * SourceBytesPerSample;
        var placement = timeline.Place(seconds, packet.Length / blockAlign, afterLoss);

        if (placement.SilenceFrames > 0)
        {
            silentSamples += placement.SilenceFrames;
            Console.WriteLine($"[gap] {placement.SilenceFrames * 1000.0 / sourceRate:F0} ms of silence " +
                              $"inserted before the packet at {seconds:F3}s");
        }

        for (var left = placement.SilenceFrames; left > 0;)
        {
            var frames = Math.Min(left, Silence.Length / blockAlign);
            if (!EncodePcm(Silence.AsSpan(0, frames * blockAlign)))
                return false;
            left -= frames;
        }

        return EncodePcm(packet[(placement.SkipFrames * blockAlign)..]);
    }

    private bool EncodePcm(ReadOnlySpan<byte> source)
    {
        var pcm = ToInt16(source, carry, ref carryLength, ref conversionBuffer, out var frames);
        for (var f = 0; f < frames; f++)
        {
            if (!Feed(pcm.Slice(f * FrameBytes, FrameBytes)))
                return false;
            DrainOutput();
        }
        return true;
    }

    /// <summary>
    /// Converts one WASAPI buffer to 2-channel 16-bit PCM, returning only whole 1024-sample frames.
    ///
    /// Multichannel devices (quad, 5.1, 7.1 on gaming headsets) are downmixed to stereo here, so the
    /// MFT always sees the exact 2-channel stream its input type was configured with. Feeding the
    /// device's raw channel count would not encode "surround" -- it would encode garbage against a
    /// stereo input contract, which is exactly the silence those machines used to record.
    ///
    /// Stereo integer sources need no mix: 16-bit is copied bit-exact, and 24-bit sources (packed in
    /// 3 bytes, or 24 valid bits in a 32-bit container) keep the top 16 bits of every sample. The
    /// step is one whole source sample, so both channels of a frame land in the right place.
    ///
    /// The leftover carries between packets because WASAPI packets do not divide 1024 (480 samples per
    /// packet at 48 kHz, so 2.13 packets per frame). Feeding only whole frames is what keeps the
    /// ordinal arithmetic exact -- and therefore the A/V alignment exact.
    /// </summary>
    private ReadOnlySpan<byte> ToInt16(ReadOnlySpan<byte> source, byte[] carry, ref int carryLength, ref byte[] targetBuffer, out int frames)
    {
        // float32 is 4 bytes per sample, 16-bit integer is 2, packed 24-bit is 3 and 24-in-32 is 4.
        var bytesPerSample = SourceBytesPerSample;
        var inputFrames = source.Length / (bytesPerSample * sourceChannels);
        var needed = carryLength + inputFrames * OutputBytesPerFrame;
        if (targetBuffer.Length < needed)
            Array.Resize(ref targetBuffer, Math.Max(targetBuffer.Length * 2, needed));

        Buffer.BlockCopy(carry, 0, targetBuffer, 0, carryLength);

        if (!sourceIsFloat && sourceChannels == Channels)
        {
            if (sourceValidBits == 16)
            {
                // Stereo 16-bit integer already IS the target format; copying it bit-exact beats a
                // round-trip through float, which would shave an LSB off positive full-scale samples.
                source.Slice(0, inputFrames * OutputBytesPerFrame).CopyTo(targetBuffer.AsSpan(carryLength));
            }
            else
            {
                // Stereo 24-bit (packed or padded into 32 bits): take the top 16 bits of every sample.
                for (var f = 0; f < inputFrames; f++)
                {
                    var src = f * bytesPerSample * sourceChannels;
                    var dst = carryLength + f * OutputBytesPerFrame;
                    WriteS16(targetBuffer, dst, ReadTop16(source, src));
                    WriteS16(targetBuffer, dst + 2, ReadTop16(source, src + bytesPerSample));
                }
            }
        }
        else
        {
            Span<float> pair = stackalloc float[(int)Channels];
            for (var f = 0; f < inputFrames; f++)
            {
                MixFrameToStereo(source, f * bytesPerSample * sourceChannels, bytesPerSample,
                    out pair[0], out pair[1]);
                downmixLimiter?.Process(pair);
                var offset = carryLength + f * OutputBytesPerFrame;
                WriteS16(targetBuffer, offset, pair[0]);
                WriteS16(targetBuffer, offset + 2, pair[1]);
            }
        }

        // The tail that does not make a whole frame stays for the next call.
        frames = needed / FrameBytes;
        carryLength = needed - (frames * FrameBytes);
        if (carryLength > 0)
            Buffer.BlockCopy(targetBuffer, frames * FrameBytes, carry, 0, carryLength);

        return targetBuffer.AsSpan(0, needed);
    }

    /// <summary>
    /// One source sample frame -> one stereo pair, downmixed in WAVEFORMATEXTENSIBLE channel order
    /// (FL, FR, C, LFE, BL, BR, SL, SR, ...). Front left/right pass through at unity; centre and LFE
    /// go to both sides and the surrounds to their own side, all at the standard 0.707 (-3 dB)
    /// ITU/SMPTE downmix attenuation; the caller limits what still exceeds full scale. Mono is duplicated
    /// rather than attenuated: a single channel is meant to be heard on both sides at its own level.
    /// </summary>
    private void MixFrameToStereo(ReadOnlySpan<byte> source, int offset, int bytesPerSample,
        out float left, out float right)
    {
        if (sourceChannels == 1)
        {
            var mono = ReadNormalized(source, offset);
            left = mono;
            right = mono;
            return;
        }

        left = 0f;
        right = 0f;
        for (var ch = 0; ch < sourceChannels; ch++)
        {
            var value = ReadNormalized(source, offset + ch * bytesPerSample);

            switch (ch)
            {
                case 0:  // front left
                    left += value;
                    break;
                case 1:  // front right
                    right += value;
                    break;
                case 2:  // centre
                case 3:  // LFE
                    left += SurroundGain * value;
                    right += SurroundGain * value;
                    break;
                default: // BL/SL (even index) -> left, BR/SR (odd index) -> right
                    if ((ch & 1) == 0)
                        left += SurroundGain * value;
                    else
                        right += SurroundGain * value;
                    break;
            }
        }
    }

    /// <summary>
    /// One source sample's top 16 bits as a signed short. 16-bit is a straight read; packed 24-bit is
    /// bytes 1 (low) and 2 (high, holding the sign bit); 24 valid bits in a 32-bit container live in
    /// bytes 2 and 3, because WAVEFORMATEXTENSIBLE aligns the valid bits to the most significant end.
    /// </summary>
    private short ReadTop16(ReadOnlySpan<byte> source, int offset)
    {
        if (sourceValidBits == 16)
            return BinaryPrimitives.ReadInt16LittleEndian(source.Slice(offset));
        if (sourceBytesPerSample == 3)
            return (short)(source[offset + 1] | (source[offset + 2] << 8));
        return (short)(source[offset + 2] | (source[offset + 3] << 8));
    }

    /// <summary>One source sample as [-1, 1), for the downmix sum.</summary>
    private float ReadNormalized(ReadOnlySpan<byte> source, int offset)
    {
        if (sourceIsFloat)
            return BinaryPrimitives.ReadSingleLittleEndian(source.Slice(offset));
        if (sourceValidBits == 16)
            return BinaryPrimitives.ReadInt16LittleEndian(source.Slice(offset)) / 32768f;

        int value;
        if (sourceBytesPerSample == 3)
        {
            value = source[offset] | (source[offset + 1] << 8) | (source[offset + 2] << 16);
            if ((value & 0x00800000) != 0) // sign-extend bit 23 into the int32
                value |= unchecked((int)0xFF000000);
        }
        else
        {
            // 24 valid bits, MSB-aligned in the 32-bit container: bytes 1..3, sign bit already at 31.
            // Shifting down 8 puts them on the same 2^23 scale as the packed branch -- without it the
            // value is 256x too large and a full-scale sample would come out as -256.0f.
            value = ((source[offset + 1] << 8) | (source[offset + 2] << 16) | (source[offset + 3] << 24)) >> 8;
        }
        return value / 8388608f;
    }

    /// <summary>
    /// Clamped, then scaled, never a bare cast: (short)3.5f is undefined, and loopback data does
    /// overshoot 1.0 often enough that the wrap would be audible as a click.
    /// </summary>
    private static short ToS16(float value) =>
        (short)Math.Round(Math.Clamp(value, -1f, 1f) * (value < 0 ? 32768f : 32767f));

    private static void WriteS16(byte[] target, int offset, float value)
    {
        var s16 = ToS16(value);
        target[offset] = (byte)(s16 & 0xFF);
        target[offset + 1] = (byte)((s16 >> 8) & 0xFF);
    }

    /// <summary>Little-endian store of an already-16-bit sample (the 24-bit conversion's output path).</summary>
    private static void WriteS16(byte[] target, int offset, short value)
    {
        target[offset] = (byte)(value & 0xFF);
        target[offset + 1] = (byte)((value >> 8) & 0xFF);
    }

    /// <summary>Hands one 1024-sample frame to the encoder. False means the pipeline has stopped.</summary>
    private bool Feed(ReadOnlySpan<byte> pcm)
    {
        // Both wrappers are disposed: AddBuffer takes the sample's OWN reference, so ours must still
        // be released. Leaving the buffer undisposed leaked ~12 KB of native memory per AAC frame
        // (with the output buffer below) -- ~2 GB of commit per hour, never touched again.
        using var sample = MediaFactory.MFCreateSample();
        using var buffer = MediaFactory.MFCreateMemoryBuffer(pcm.Length);
        buffer.Lock(out var dst, out _, out _);
        unsafe
        {
            pcm.CopyTo(new Span<byte>((void*)dst, pcm.Length));
        }
        buffer.Unlock();
        buffer.CurrentLength = pcm.Length;
        sample.AddBuffer(buffer);

        // The MFT is fed on its own timeline, unrelated to the capture clock. The capture-clock time
        // is attached to the OUTPUT frame, where the ordinal arithmetic is exact; stamping the input
        // instead would put the residual packet fraction into every timestamp.
        var ordinal = framesFed * frameDuration100ns;
        framesFed++;
        sample.SampleTime = ordinal;
        sample.SampleDuration = frameDuration100ns;
        fedSamples += SamplesPerFrame;

        while (true)
        {
            try
            {
                transform.ProcessInput(0, sample, 0);
                return true;
            }
            catch (SharpGenException ex) when (ex.HResult == NotAccepting)
            {
                // Input queue full: drain it and offer the SAME frame again. Output times come from the
                // frame ordinal, so a frame lost here would move everything after it.
                if (!DrainOutput())
                    return false;
            }
        }
    }

    /// <summary>Takes whatever the encoder has ready. False when it is still short of input.</summary>
    private bool DrainOutput()
    {
        using var sample = MediaFactory.MFCreateSample();
        // The pre-allocated buffer is not optional: without it this encoder answers E_INVALIDARG.
        using var outputBuffer = MediaFactory.MFCreateMemoryBuffer(8192);
        sample.AddBuffer(outputBuffer);
        var data = new OutputDataBuffer { StreamID = 0, Sample = sample };

        try
        {
            transform.ProcessOutput(ProcessOutputFlags.None, 1, ref data, out _).CheckError();
        }
        catch (SharpGenException ex) when (ex.HResult == TransformNeedMoreInput)
        {
            return false;
        }

        using var contiguous = sample.ConvertToContiguousBuffer();
        contiguous.Lock(out var src, out _, out var length);
        try
        {
            var target = ring;
            if (target is not null)
            {
                unsafe
                {
                    var adtsSpan = new ReadOnlySpan<byte>((void*)src, length);
                    target.Push(adtsSpan, timeline.FrameTime(frameOrdinal++), isKeyframe: true);
                }
            }
        }
        finally
        {
            contiguous.Unlock();
        }

        return true;
    }

    /// <summary>
    /// Picks an output type the encoder itself enumerated. Hand-built types look equivalent and are
    /// still refused with MF_E_ATTRIBUTENOTFOUND, so asking what it accepts cannot get that wrong.
    /// The rate must match the endpoint exactly: the type that is configured is the type the ADTS
    /// frames will declare, and a mismatch is a file that plays at the wrong pitch.
    /// </summary>
    private static IMFMediaType? FindOutput(IMFTransform transform, int sampleRate)
    {
        foreach (var bitrate in PreferredBitrates)
        {
            for (var i = 0; i < 128; i++)
            {
                IMFMediaType type;
                try
                {
                    type = transform.GetOutputAvailableType(0, i);
                }
                catch (SharpGenException)
                {
                    break; // enumeration ended
                }

                if (Read(type, MediaTypeAttributeKeys.AudioSamplesPerSecond) == (uint)sampleRate &&
                    Read(type, MediaTypeAttributeKeys.AudioNumChannels) == Channels &&
                    Read(type, MediaTypeAttributeKeys.AvgBitrate) == bitrate &&
                    Read(type, MediaTypeAttributeKeys.AacPayloadType) == PayloadTypeAdts)
                {
                    return type;
                }
                type.Dispose();
            }
        }
        return null;
    }

    /// <summary>
    /// The 16-bit PCM input type at the endpoint's own rate, stereo because everything above is
    /// downmixed before it gets here. The bits check reads "absent or 16": a type that does not state
    /// a width is the same one this encoder has always accepted, while one that states 24 or 32 is
    /// not what the conversion emits -- sources of any width are reduced to 16-bit before feeding.
    /// </summary>
    private static IMFMediaType? FindInput(IMFTransform transform, int sampleRate)
    {
        for (var i = 0; i < 128; i++)
        {
            IMFMediaType type;
            try
            {
                type = transform.GetInputAvailableType(0, i);
            }
            catch (SharpGenException)
            {
                return null;
            }

            var bits = Read(type, MediaTypeAttributeKeys.AudioBitsPerSample);
            if (Read(type, MediaTypeAttributeKeys.AudioSamplesPerSecond) == (uint)sampleRate &&
                Read(type, MediaTypeAttributeKeys.AudioNumChannels) == Channels &&
                bits is null or 16)
            {
                return type;
            }
            type.Dispose();
        }
        return null;
    }

    // GetUInt32 throws when an attribute is absent, and absence is a legitimate answer: input types
    // carry no bitrate. Read it as a question, not a claim.
    private static uint? Read(IMFMediaType type, Guid key)
    {
        try
        {
            return type.GetUInt32(key);
        }
        catch (SharpGenException)
        {
            return null;
        }
    }

    private void PrintSampleAccounting()
    {
        var expectedFrames = (double)fedSamples / SamplesPerFrame;
        Console.WriteLine($"[audioacct] buffers={buffersWritten} queued={queuedSamples} fed={fedSamples} " +
                          $"silence={silentSamples} dropped={droppedSamples} adtsFramesOut={frameOrdinal} " +
                          $"fed/1024={expectedFrames:F2} " +
                          $"diff={frameOrdinal - expectedFrames:F2} " +
                          $"(one AAC frame is {SamplesPerFrame} samples)");
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;

        queue.CompleteAdding();
        if (worker?.Join(TimeSpan.FromSeconds(10)) == false)
            UpdateService.LogDiagnostic("Audio: the AAC worker is still draining its retired stream.");
    }

    // A timeout in Dispose is not permission to release an MFT still in ProcessOutput.
    // The worker is the sole owner after Start, even across a pause and immediate resume.
    private void RunWorker()
    {
        try
        {
            Pump();
            PrintSampleAccounting();
        }
        catch (Exception ex)
        {
            StopAccepting(ex.Message);
        }
        finally
        {
            ReleaseTransform();
        }
    }

    private void ReleaseTransform()
    {
        // The worker has already drained the look-ahead; this is the documented shutdown handshake.
        // MFShutdown while an MFT is still live is undefined, so the order here is not negotiable.
        try
        {
            transform.ProcessMessage(TMessageType.MessageCommandDrain, 0);
        }
        catch (SharpGenException)
        {
            // Already torn down by the OS; nothing left to release.
        }

        try { ReleaseCandidate(activation, transform); }
        finally { MediaFactory.MFShutdown(); }
    }

    // ActivateObject keeps its own reference until shutdown. Only the worker may
    // drop that reference after a successful start, even if Dispose timed out.
    private static void ReleaseCandidate(IMFActivate activation, IMFTransform? transform)
    {
        using (activation)
        using (transform)
        {
            if (transform is not null)
                activation.ShutdownObject();
        }
    }
}


