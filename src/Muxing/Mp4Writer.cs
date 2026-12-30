using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace Clippy;

/// <summary>
/// Minimal non-fragmented MP4 writer. Every sample is known before the first byte is written, so no
/// fragmentation is needed: ftyp, then mdat with every sample back to back, then moov carrying
/// explicit sample tables built from the capture clock of each packet.
///
/// Explicit tables are the whole point. Wrapping a raw elementary stream in ffmpeg produced streams
/// with no duration and silently dropped the audio (see the -shortest trap), because the input
/// carries no timestamp for ffmpeg to honour. Here stts durations come from the differences between
/// neighbouring CaptureClockSeconds, so a variable frame rate is represented exactly rather than
/// averaged into a nominal fps.
/// </summary>
internal sealed partial class Mp4Writer
{
    private const uint Timescale = 1_000_000; // microseconds: matches the clock resolution directly

    /// <summary>The NAL units of each picture, still where the caller has them.</summary>
    private readonly List<ReadOnlyMemory<byte>[]> samples = [];
    private readonly List<ulong> timesMicroseconds = [];

    /// <summary>1-based numbers of the video samples a decoder can start from, as stss stores them.</summary>
    private readonly List<uint> keyframeNumbers = [];

    private readonly List<byte[]> parameterSets = [];

    /// <summary>True once a VPS has been supplied: HEVC writes hvc1/hvcC, H.264 writes avc1/avcC.</summary>
    private bool hevc;

    private sealed class AudioTrack
    {
        public readonly List<byte[]> Samples = [];
        public readonly List<ulong> Times = [];
        public byte[]? Config;
        public int SampleRate;
        public int Channels;
        public uint FrameDuration => SampleRate == 0 ? 0 : (uint)Math.Round(1024.0 * Timescale / SampleRate);
        public ulong End => Times.Count == 0 ? 0 : Times[^1] + FrameDuration;
    }

    private readonly AudioTrack audio = new();
    private AudioTrack? mic;
    public bool SeparateAudioTracks { get; set; }

    public int Width { get; private set; }

    public int Height { get; private set; }

    public int AudioSampleRate => audio.Samples.Count > 0 ? audio.SampleRate : mic?.SampleRate ?? 0;
    public double AudioEndSeconds => Math.Max(audio.End, mic?.End ?? 0) / (double)Timescale;

    public int SampleCount => samples.Count + audio.Samples.Count + (mic?.Samples.Count ?? 0);

    /// <summary>
    /// Adds one AAC sample from a complete ADTS frame. The 7-byte ADTS header is stripped: mp4a
    /// carries raw AAC plus a single AudioSpecificConfig, and keeping the per-frame header would make
    /// every sample a second, redundant copy of that configuration.
    /// </summary>
    public void AddAudioSample(ReadOnlySpan<byte> adtsFrame, double captureSeconds, bool microphone = false)
    {
        if (adtsFrame.Length < 7)
            throw new ArgumentException("ADTS frame is shorter than its header", nameof(adtsFrame));

        // ISO/IEC 13818-7 ADTS header, byte by byte. Verified against the real fixture header
        // (FF F1 50 40 3B 5F FC) and against `ffprobe` on the same file, which reports
        // 44100 Hz / 1 channel. Byte 2 is 0b0101_0000:
        //   bits 7-6  profile                 -> 01
        //   bits 5-2  sampling_frequency_index-> 0100 = 4 = 44100 Hz
        //   bit  1    private_bit             -> 0   (it comes AFTER the index, not before)
        //   bit  0    channel_configuration MSB-> 0
        // and byte 3 (0x40) bits 7-6 give the remaining channel bits, so channel = 1 (mono).
        // An earlier revision wrongly placed private_bit between profile and the index, shifting the
        // index down one bit: 16000 Hz instead of 44100. The container then declared a rate the data
        // was not encoded for, and the decoder failed with "scalefactor bands 48 exceeds limit 43".
        var profile = (adtsFrame[2] >> 6) & 0x03;
        var frequencyIndex = (adtsFrame[2] >> 2) & 0x0F;
        var channelConfig = ((adtsFrame[2] & 0x01) << 2) | ((adtsFrame[3] & 0xC0) >> 6);

        // ADTS stores the audio object type MINUS ONE in its two profile bits, AudioSpecificConfig
        // stores the type itself: AAC-LC is 1 there and 2 here. Copying the bits across declares
        // AAC Main, which Windows' own decoder refuses.
        if (microphone && !SeparateAudioTracks)
            throw new InvalidOperationException("A mixed clip cannot have a microphone track.");
        var track = microphone ? (mic ??= new AudioTrack()) : audio;
        var rate = SampleRateForIndex(frequencyIndex);
        if (track.Config is null)
        {
            track.Config = AudioSpecificConfig(profile + 1, frequencyIndex, channelConfig);
            track.SampleRate = rate;
            track.Channels = channelConfig;
        }
        else if (track.SampleRate != rate || track.Channels != channelConfig || track.Config[0] >> 3 != profile + 1)
            throw new InvalidDataException("AAC format changed within one track.");

        track.Samples.Add(adtsFrame[7..].ToArray());
        track.Times.Add(Microseconds(captureSeconds));
    }

    /// <summary>Sample rate an ADTS frame declares in its header.</summary>
    internal static int AdtsSampleRate(ReadOnlySpan<byte> adtsFrame) => SampleRateForIndex((adtsFrame[2] >> 2) & 0x0F);

    /// <summary>5 bits audio object type, 4 bits sampling frequency index, 4 bits channel config.</summary>
    private static byte[] AudioSpecificConfig(int objectType, int frequencyIndex, int channelConfig) =>
    [
        (byte)((objectType << 3) | ((frequencyIndex >> 1) & 0x07)),
        (byte)(((frequencyIndex & 0x01) << 7) | (channelConfig << 3)),
    ];

    private static readonly int[] SampleRates =
    [
        96000, 88200, 64000, 48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000, 7350, 0, 0, 0,
    ];

    private static int SampleRateForIndex(int index) => index < SampleRates.Length ? SampleRates[index] : 0;

    /// <summary>
    /// Adds the NAL units of one picture as one video sample. The bytes are not copied, because the
    /// video of a clip can be gigabytes: they have to stay as they are until the file is built.
    /// In an hvc1 track the parameter sets are in hvcC and nowhere else, so the copies an encoder puts in
    /// front of its keyframes are left out.
    /// </summary>
    public void AddVideoSample(IEnumerable<ReadOnlyMemory<byte>> nalUnits, double captureSeconds, bool isKeyframe)
    {
        samples.Add([.. nalUnits.Where(nal => !hevc || HevcNal.Type(nal.Span) is < HevcNal.Vps or > HevcNal.Pps)]);
        timesMicroseconds.Add(Microseconds(captureSeconds));
        if (isKeyframe)
            keyframeNumbers.Add((uint)samples.Count);
    }

    private static ulong Microseconds(double captureSeconds) => (ulong)Math.Round(captureSeconds * Timescale);

    /// <summary>Records the parameter sets used to build the avcC / hvcC box.</summary>
    /// <param name="sps">SPS, the sequence parameter set.</param>
    /// <param name="pps">PPS, the picture parameter set.</param>
    /// <param name="vps">
    /// HEVC only: the video parameter set that precedes them. Its PRESENCE is what selects HEVC,
    /// because there is no H.264 equivalent -- an HEVC track is described by all three, and a file
    /// whose hvcC lacks the VPS is one many players refuse outright. Pass null for H.264.
    /// </param>
    public void SetParameterSets(byte[] sps, byte[] pps, byte[]? vps = null)
    {
        hevc = vps is not null;
        parameterSets.Clear();
        if (vps is not null)
            parameterSets.Add(vps);
        parameterSets.Add(sps);
        parameterSets.Add(pps);
    }

    /// <summary>
    /// Display size, passed in rather than parsed out of the SPS. The width/height live in
    /// pic_width_in_mbs_minus1 as exp-Golomb values, and a hand-rolled bit extraction silently
    /// produced 16x16 for a 1920x1080 stream. The capture already knows the real frame size.
    /// </summary>
    public void SetDimensions(int width, int height)
    {
        Width = width;
        Height = height;
    }

    /// <summary>
    /// Serialises the file straight to disk: ftyp, then mdat with every video and audio sample back to
    /// back, then moov.
    ///
    /// Tracks of different duration are written as they are and NOT trimmed to a common length. Video
    /// and audio are captured independently and need not end on the same CaptureClockSeconds; players
    /// handle a shorter track by holding its last frame or silence. Truncating would silently throw
    /// away real recorded data, so the difference is preserved deliberately and reported by the caller.
    /// </summary>
    public void BuildToFile(string outputPath) => PlatformClipPath.Publish(outputPath, BuildTo);

    /// <summary>
    /// Serialises into an existing stream. Only the selftests and in-memory comparisons need this.
    /// </summary>
    public byte[] Build()
    {
        using var output = new MemoryStream();
        BuildTo(output);
        return output.ToArray();
    }

    // A small margin for allocation granularity and directory metadata. The
    // file size itself is exact, including the sample tables and every NAL length.
    internal const long SpaceReserve = 1024 * 1024;
    internal long? FreeBytesForTest { get; set; }

    private static long? FreeBytes(string folder)
    {
        try
        {
            // A mounted directory or a junction can be on another volume than its root.
            if (OperatingSystem.IsWindows())
            {
                if (GetDiskFreeSpaceExW(Path.EndsInDirectorySeparator(folder) ? folder : folder + Path.DirectorySeparatorChar,
                    out var available, out _, out _) == 0)
                    throw new IOException(Marshal.GetLastPInvokeErrorMessage());
                return (long)Math.Min(available, long.MaxValue);
            }
            return new DriveInfo(folder).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Some shares allow writes but cannot report their free space.
            Console.WriteLine($"Export: free-space check skipped ({ex.Message}).");
            return null;
        }
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial int GetDiskFreeSpaceExW(string directory, out ulong available, out ulong total, out ulong free);

    private void BuildTo(Stream output)
    {
        if (SampleCount == 0)
            throw new InvalidOperationException("Cannot build an MP4 with no samples.");

        // avc1 and hvc1 put the length of each NAL unit in front of it, in four bytes.
        var videoSizes = samples.ConvertAll(nals => nals.Sum(nal => checked(4 + nal.Length)));
        var audioSizes = audio.Samples.ConvertAll(frame => frame.Length);
        var micSizes = mic?.Samples.ConvertAll(frame => frame.Length);

        var ftyp = BuildFtyp();
        var videoOffset = checked(ftyp.Length + 8L); // behind the header of mdat
        var end = checked(videoOffset + videoSizes.Sum(size => (long)size) +
            audioSizes.Sum(size => (long)size) + (micSizes?.Sum(size => (long)size) ?? 0));
        var duration = Math.Max(VideoDuration,
            SeparateAudioTracks ? Math.Max(audio.End, mic?.End ?? 0) : DurationOf(audio.Times));

        // Offsets and durations have 32 bits in the boxes written here, which is 4 GB and 71 minutes.
        // Beyond that they would wrap, and the file would be broken without anyone being told.
        if (end > uint.MaxValue || duration > uint.MaxValue)
            throw new InvalidOperationException("The clip is larger than 4 GB or longer than 70 minutes. Choose a shorter one or a lower bitrate.");

        var chunks = PlanChunks((uint)videoOffset, videoSizes, audioSizes, micSizes);
        var moov = BuildMoov(videoSizes, audioSizes, micSizes, chunks, (uint)duration);
        if (output is FileStream file)
        {
            var required = checked(end + moov.LongLength + SpaceReserve);
            var available = FreeBytesForTest ?? FreeBytes(Path.GetDirectoryName(file.Name)!);
            if (available is long free && free < required)
                throw new IOException($"Not enough space for the clip. Need {(required + 1048575) / 1048576} MiB, " +
                    $"{free / 1048576} MiB free.");
        }

        output.Write(ftyp);
        WriteMdat(output, (uint)(end - ftyp.Length), chunks);
        output.Write(moov);
    }

    /// <summary>
    /// Writes a full box (version + flags) and returns its complete bytes, header included.
    /// The fixed boxes must go through here: emitting their payload alone, without the 8-byte
    /// size+type header, produced a moov whose first child read back as size 0.
    /// </summary>
    private static byte[] FullBox(string type, byte version, int flags, Action<MemoryStream> body)
    {
        using var ms = new MemoryStream();
        WriteFullBox(ms, version, flags);
        body(ms);
        using var wrapper = new MemoryStream();
        WriteBox(wrapper, type, payload => payload.Write(ms.GetBuffer(), 0, (int)ms.Length));
        return wrapper.ToArray();
    }

    private static void W32(Stream s, uint v)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, v);
        s.Write(b);
    }

    private static void W16(Stream s, ushort v)
    {
        Span<byte> b = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(b, v);
        s.Write(b);
    }

    private static void WI16(Stream s, short v)
    {
        Span<byte> b = stackalloc byte[2];
        BinaryPrimitives.WriteInt16BigEndian(b, v);
        s.Write(b);
    }

    private byte[] BuildFtyp()
    {
        using var ms = new MemoryStream();
        WriteBox(ms, "ftyp", body =>
        {
            body.Write("isom"u8);
            W32(body, 0x200);
            // The brand list has to name the sample entry the file actually uses: a player that
            // finds "avc1" here and an hvc1 track inside decides the header is lying about the file.
            var brands = hevc
                ? new[] { "isom", "iso2", "hvc1", "mp41" }
                : new[] { "isom", "iso2", "avc1", "mp41" };
            foreach (var brand in brands)
                body.Write(System.Text.Encoding.ASCII.GetBytes(brand));
        });
        return ms.ToArray();
    }

    private readonly record struct Chunk(AudioTrack? Audio, int First, int Count, uint Offset);

    // Keep the original one-chunk-per-track layout for mixed clips. For separate AAC streams
    // interleave one second at a time, using the very same plan for mdat, stco and stsc.
    private List<Chunk> PlanChunks(uint offset, List<int> videoSizes, List<int> audioSizes, List<int>? micSizes)
    {
        var chunks = new List<Chunk>();
        int v = 0, a = 0, m = 0;
        while (v < samples.Count || a < audioSizes.Count || m < (micSizes?.Count ?? 0))
        {
            var first = Math.Min(Next(timesMicroseconds, v), Math.Min(Next(audio.Times, a), Next(mic?.Times, m)));
            var second = SeparateAudioTracks ? first / Timescale : ulong.MaxValue;
            Append(null, timesMicroseconds, videoSizes, ref v, second);
            Append(audio, audio.Times, audioSizes, ref a, second);
            if (mic is not null)
                Append(mic, mic.Times, micSizes!, ref m, second);
        }
        return chunks;

        static ulong Next(List<ulong>? times, int i) => times != null && i < times.Count ? times[i] : ulong.MaxValue;

        void Append(AudioTrack? track, List<ulong> times, List<int> sizes, ref int index, ulong second)
        {
            var start = index;
            var position = offset;
            while (index < sizes.Count && times[index] / Timescale <= second)
                offset += (uint)sizes[index++];
            if (index > start)
                chunks.Add(new Chunk(track, start, index - start, position));
        }
    }

    private void WriteMdat(Stream output, uint boxSize, List<Chunk> chunks)
    {
        W32(output, boxSize);
        output.Write("mdat"u8);
        foreach (var chunk in chunks)
        {
            for (int i = chunk.First; i < chunk.First + chunk.Count; i++)
            {
                if (chunk.Audio is { } track)
                    output.Write(track.Samples[i]);
                else
                    foreach (var nal in samples[i])
                    {
                        W32(output, (uint)nal.Length);
                        output.Write(nal.Span);
                    }
            }
        }
    }

    private static readonly uint[] Matrix =
    [
        0x00010000, 0, 0, 0, 0x00010000, 0, 0, 0, 0x40000000,
    ];

    private byte[] BuildMoov(List<int> videoSizes, List<int> audioSizes, List<int>? micSizes,
        List<Chunk> chunks, uint duration)
    {
        var hasAudio = audioSizes.Count > 0;
        var hasMic = micSizes is { Count: > 0 };

        var mvhd = FullBox("mvhd", 0, 0, mvhd =>
        {
            W32(mvhd, 0);            // creation time
            W32(mvhd, 0);            // modification time
            W32(mvhd, Timescale);
            W32(mvhd, duration);
            W32(mvhd, 0x00010000);    // rate 1.0
            W16(mvhd, 0x0100);        // volume
            mvhd.Write(new byte[10]);                                   // reserved
            foreach (var m in Matrix)
                W32(mvhd, m);
            mvhd.Write(new byte[24]);                                   // pre_defined
            W32(mvhd, 2u + (hasAudio ? 1u : 0u) + (hasMic ? 1u : 0u));
        });

        using var moov = new MemoryStream();
        WriteBox(moov, "moov", body =>
        {
            body.Write(mvhd);
            if (samples.Count > 0)
            {
                body.Write(BuildTrak(1u, VideoDuration, "VideoHandler",
                    BuildStbl(videoSizes, timesMicroseconds, chunks.FindAll(c => c.Audio is null), BuildStsd, keyframeNumbers)));
            }

            if (hasAudio)
                body.Write(AudioTrak(2, audio, audioSizes, SeparateAudioTracks ? "System Audio" : "SoundHandler"));
            if (hasMic)
                body.Write(AudioTrak(hasAudio ? 3u : 2u, mic!, micSizes!, "Microphone"));
        });
        return moov.ToArray();

        byte[] AudioTrak(uint id, AudioTrack track, List<int> sizes, string name) =>
            BuildTrak(id, SeparateAudioTracks ? track.End : DurationOf(track.Times), name,
                BuildStbl(sizes, track.Times, chunks.FindAll(c => c.Audio == track),
                    () => BuildAudioStsd(track), frameDuration: SeparateAudioTracks ? track.FrameDuration : null));
    }

    private static ulong DurationOf(List<ulong> times) =>
        times.Count < 2 ? 0 : times[^1] - times[0];

    // Separate clips include each final sample in the movie and track durations, matching stts.
    // Preserve the established mixed timeline.
    private ulong VideoDuration => DurationOf(timesMicroseconds) +
        (SeparateAudioTracks && timesMicroseconds.Count != 0 ? LastDelta(timesMicroseconds) : 0u);

    private byte[] BuildTrak(uint trackId, ulong duration, string handler, byte[] stbl)
    {
        var isVideo = trackId == 1;
        // The first present sound track is the default. Keep the second selectable in the same alternate group.
        var tkhd = FullBox("tkhd", 0, trackId == 3 ? 6 : 7, tkhd =>
        {
            W32(tkhd, 0);
            W32(tkhd, 0);
            W32(tkhd, trackId);
            W32(tkhd, 0);
            W32(tkhd, (uint)duration);
            tkhd.Write(new byte[8]);                                     // reserved
            W16(tkhd, 0);              // layer
            W16(tkhd, !isVideo && SeparateAudioTracks ? (ushort)1 : (ushort)0);
            W16(tkhd, isVideo ? (ushort)0 : (ushort)0x0100);
            W16(tkhd, 0);              // reserved
            foreach (var m in Matrix)
                W32(tkhd, m);
            W32(tkhd, isVideo ? (uint)(Width << 16) : 0);
            W32(tkhd, isVideo ? (uint)(Height << 16) : 0);
        });

        var mdhd = FullBox("mdhd", 0, 0, mdhd =>
        {
            W32(mdhd, 0);
            W32(mdhd, 0);
            W32(mdhd, Timescale);
            W32(mdhd, (uint)duration);
            W16(mdhd, 0x55C4);          // language 'und'
            W16(mdhd, 0);                   // pre_defined
        });

        var hdlr = FullBox("hdlr", 0, 0, hdlr =>
        {
            W32(hdlr, 0);
            hdlr.Write(isVideo ? "vide"u8 : "soun"u8);
            hdlr.Write(new byte[12]);
            hdlr.Write(System.Text.Encoding.ASCII.GetBytes(handler));
            hdlr.WriteByte(0);
        });

        // dref is a full box: version/flags, entry count, then the entry boxes themselves. The 'url '
        // entry with flag 1 means the media data is in this same file, so no URL string follows.
        using var url = new MemoryStream();
        WriteBox(url, "url ", u => W32(u, 1));
        var dref = FullBox("dref", 0, 0, dref =>
        {
            W32(dref, 1);
            dref.Write(url.GetBuffer(), 0, (int)url.Length);
        });

        using var dinf = new MemoryStream();
        WriteBox(dinf, "dinf", body => body.Write(dref));

        // A media header box is mandatory: vmhd for video, smhd for audio.
        var header = isVideo
            ? FullBox("vmhd", 0, 1, h =>
            {
                W16(h, 0);
                W16(h, 0);
                W16(h, 0);
                W16(h, 0);
            })
            : FullBox("smhd", 0, 0, h =>
            {
                W16(h, 0); // balance
                W16(h, 0); // reserved
            });

        using var minf = new MemoryStream();
        WriteBox(minf, "minf", body =>
        {
            body.Write(header);
            body.Write(dinf.ToArray());
            body.Write(stbl);
        });

        using var mdia = new MemoryStream();
        WriteBox(mdia, "mdia", body =>
        {
            body.Write(mdhd);
            body.Write(hdlr);
            body.Write(minf.ToArray());
        });

        using var trak = new MemoryStream();
        WriteBox(trak, "trak", body =>
        {
            body.Write(tkhd);
            body.Write(mdia.ToArray());
        });
        return trak.ToArray();
    }

    private byte[] BuildStbl(List<int> sampleSizes, List<ulong> trackTimes, List<Chunk> chunks, Func<byte[]> stsd,
        List<uint>? syncSamples = null, uint? frameDuration = null)
    {
        // stts: durations come from the deltas between neighbouring capture times, so a variable
        // frame rate is stored exactly. Run-length encoded, as the format requires.
        var durations = new List<(uint Count, uint Delta)>();
        for (var i = 0; i < sampleSizes.Count; i++)
        {
            var next = i + 1 < trackTimes.Count ? trackTimes[i + 1] : trackTimes[i] + (frameDuration ?? LastDelta(trackTimes));
            var delta = (uint)Math.Max(1, next - trackTimes[i]);
            if (durations.Count > 0 && durations[^1].Delta == delta)
                durations[^1] = (durations[^1].Count + 1, delta);
            else
                durations.Add((1, delta));
        }

        var stts = FullBox("stts", 0, 0, stts =>
        {
            W32(stts, (uint)durations.Count);
            foreach (var (count, delta) in durations)
            {
                W32(stts, count);
                W32(stts, delta);
            }
        });

        var stsz = FullBox("stsz", 0, 0, stsz =>
        {
            W32(stsz, 0);            // sample_size 0: per-sample table
            W32(stsz, (uint)sampleSizes.Count);
            foreach (var size in sampleSizes)
                W32(stsz, (uint)size);
        });

        // stsc indexes this track's own chunks, even when other tracks are interleaved in mdat.
        var stsc = FullBox("stsc", 0, 0, stsc =>
        {
            W32(stsc, (uint)chunks.Count);
            for (int i = 0; i < chunks.Count; i++)
            {
                W32(stsc, (uint)i + 1);
                W32(stsc, (uint)chunks[i].Count);
                W32(stsc, 1);
            }
        });

        var stco = FullBox("stco", 0, 0, stco =>
        {
            W32(stco, (uint)chunks.Count);
            foreach (var chunk in chunks)
                W32(stco, chunk.Offset);
        });

        using var stbl = new MemoryStream();
        WriteBox(stbl, "stbl", body =>
        {
            body.Write(stsd());
            body.Write(stts);
            body.Write(stsc);
            body.Write(stsz);
            body.Write(stco);
            if (syncSamples is not null)
                body.Write(BuildStss(syncSamples));
        });
        return stbl.ToArray();
    }

    /// <summary>
    /// The table of keyframes. A track WITHOUT it declares that every sample is one, so a player may
    /// seek onto a P frame, or an editor cut at it, and show garbage until the next real keyframe.
    /// Audio carries no table for the same reason: there every sample really does stand alone.
    /// </summary>
    private static byte[] BuildStss(List<uint> sampleNumbers) => FullBox("stss", 0, 0, stss =>
    {
        W32(stss, (uint)sampleNumbers.Count);
        foreach (var number in sampleNumbers)
            W32(stss, number);
    });

    private static uint LastDelta(List<ulong> times)
    {
        if (times.Count < 2)
            return 33333; // ~30 fps fallback for a single-sample track
        return (uint)Math.Max(1, times[^1] - times[^2]);
    }

    private byte[] BuildStsd()
    {
        using var config = new MemoryStream();
        if (hevc)
            WriteHvcC(config);
        else
            WriteAvcC(config);

        // VisualSampleEntry carries the same 78 bytes of fixed fields for avc1 and for hvc1 --
        // reserved, data_reference_index, pre_defined/reserved, width, height, dpi, frame_count,
        // compressorname, depth, pre_defined. Only the entry name and the configuration box nested
        // inside it differ, so they are written once here and named by the codec.
        using var entry = new MemoryStream();
        entry.Write(new byte[6]);                            // reserved[6]
        W16(entry, 1);                                       // data_reference_index
        entry.Write(new byte[16]);                           // pre_defined / reserved
        W16(entry, (ushort)Width);
        W16(entry, (ushort)Height);
        W32(entry, 0x00480000);                              // 72 dpi horizontal
        W32(entry, 0x00480000);                              // 72 dpi vertical
        W32(entry, 0);                                       // reserved
        W16(entry, 1);                                       // frame_count
        entry.Write(new byte[32]);                           // compressorname
        W16(entry, 0x0018);                                  // depth
        WI16(entry, -1);                                     // pre_defined

        // avc1/hvc1 is a plain box wrapping the visual sample entry, and the configuration record
        // rides inside it. Writing the entry fields straight into the stream, with no box header, is
        // what left ffmpeg reporting "invalid size 0 in stsd".
        using var entryBox = new MemoryStream();
        WriteBox(entryBox, hevc ? "hvc1" : "avc1", body =>
        {
            body.Write(entry.GetBuffer(), 0, (int)entry.Length);
            WriteBox(body, hevc ? "hvcC" : "avcC", inner => inner.Write(config.ToArray()));
        });

        // stsd is a full box: version/flags, entry count, then the sample entries.
        return FullBox("stsd", 0, 0, stsd =>
        {
            W32(stsd, 1);     // entry count
            stsd.Write(entryBox.GetBuffer(), 0, (int)entryBox.Length);
        });
    }

    private void WriteAvcC(Stream avcC)
    {
        avcC.WriteByte(1);                                  // configurationVersion
        avcC.WriteByte(parameterSets[0][1]);                // AVCProfileIndication (from SPS)
        avcC.WriteByte(parameterSets[0][2]);                // profile_compatibility
        avcC.WriteByte(parameterSets[0][3]);                // AVCLevelIndication
        avcC.WriteByte(0xFF);                               // 6 bits reserved + lengthSizeMinusOne = 3
        avcC.WriteByte(0xE1);                               // 3 bits reserved + numOfSPS = 1
        var sps = parameterSets[0];
        avcC.WriteByte((byte)(sps.Length >> 8));
        avcC.WriteByte((byte)(sps.Length & 0xFF));
        avcC.Write(sps);
        var pps = parameterSets[1];
        avcC.WriteByte(1);                                  // numOfPPS
        avcC.WriteByte((byte)(pps.Length >> 8));
        avcC.WriteByte((byte)(pps.Length & 0xFF));
        avcC.Write(pps);
        if (sps[1] == 100)
            avcC.Write([0xFD, 0xF8, 0xF8, 0]);              // High profile: 4:2:0, 8 bits twice, no SPS extension
    }

    /// <summary>
    /// HEVCDecoderConfigurationRecord, ISO/IEC 14496-15 §8.3.3.1: 23 fixed bytes, then one array per
    /// parameter set, each tagged with its own nal_unit_type.
    ///
    /// Profile and level are twelve bytes of the SPS as they are: behind the two bytes of NAL header and
    /// one with the ids come profile_space/tier/profile_idc, four bytes of compatibility flags, six of
    /// constraint flags and the level. Most of them are zeros, so an SPS always has emulation prevention
    /// in there, and the offsets only hold once that is taken out.
    /// </summary>
    private void WriteHvcC(Stream hvcC)
    {
        var vps = parameterSets[0];
        var sps = parameterSets[1];
        var pps = parameterSets[2];

        hvcC.WriteByte(1);          // configurationVersion
        hvcC.Write(WithoutEmulationPrevention(sps), 3, 12);
        hvcC.WriteByte(0xF0);       // reserved '1111' + min_spatial_segmentation_idc (high 4 bits)
        hvcC.WriteByte(0x00);       // min_spatial_segmentation_idc (low 8 bits)
        hvcC.WriteByte(0xFC);       // 6 bits reserved + parallelismType
        hvcC.WriteByte(0xFD);       // 6 bits reserved + chromaFormat 1 (4:2:0)
        hvcC.WriteByte(0xF8);       // 5 bits reserved + bitDepthLumaMinus8 = 0
        hvcC.WriteByte(0xF8);       // 5 bits reserved + bitDepthChromaMinus8 = 0
        W16(hvcC, 0);              // avgFrameRate: unspecified
        // constantFrameRate 0 | numTemporalLayers 1 | temporalIdNested 1 | lengthSizeMinusOne 3
        hvcC.WriteByte(0x0F);
        hvcC.WriteByte(3);         // numOfArrays: VPS, SPS, PPS

        foreach (var (type, nal) in new[] { (HevcNal.Vps, vps), (HevcNal.Sps, sps), (HevcNal.Pps, pps) })
        {
            hvcC.WriteByte((byte)(0x80 | type)); // array_completeness = 1, reserved = 0, NAL_unit_type
            // numNalus is 16 bits, NOT one byte. Writing it as a single 0x01 makes a reader take the
            // first length byte as its high half, read 0x0100 = 256 NAL units, run off the record and
            // give up with "Invalid NAL unit size in extradata" -- which is precisely what ffprobe
            // said about the first version of this code.
            hvcC.WriteByte(0);
            hvcC.WriteByte(1);
            W16(hvcC, (ushort)nal.Length);
            hvcC.Write(nal);               // start code stripped, emulation prevention kept
        }
    }

    /// <summary>
    /// A NAL unit without the 03 that follows every two zeros in it, there so that its content cannot
    /// look like a start code.
    /// </summary>
    private static byte[] WithoutEmulationPrevention(byte[] nal)
    {
        var plain = new List<byte>(nal.Length);
        var zeros = 0;
        foreach (var value in nal)
        {
            if (zeros == 2 && value == 3)
            {
                zeros = 0;
                continue;
            }

            plain.Add(value);
            zeros = value == 0 ? zeros + 1 : 0;
        }

        return [.. plain];
    }

    /// <summary>
    /// Builds the esds box. Its payload is a tree of MPEG-4 descriptors, NOT nested ISO boxes: each
    /// descriptor is a 1-byte tag followed by a length whose bytes carry a continuation bit (7 payload
    /// bits per byte, high bit set on all but the last). That is a different length encoding from the
    /// 4-byte size+type used everywhere else, which is why Mp4BoxWalker needs its own branch for esds.
    /// </summary>
    private static byte[] BuildEsds(AudioTrack track)
    {
        var config = track.Config ?? throw new InvalidOperationException("No audio sample was added.");

        var decoderSpecific = Descriptor(0x05, d => d.Write(config));
        var decoderConfig = Descriptor(0x04, d =>
        {
            d.WriteByte(0x40);                    // objectTypeIndication: MPEG-4 audio
            d.WriteByte(0x15);                    // streamType=5 (audio), upStream=0, reserved=1
            d.WriteByte(0);
            d.WriteByte(0);
            d.WriteByte(0);                      // bufferSizeDB
            W32(d, 0);                           // maxBitrate
            W32(d, 0);                           // avgBitrate
            d.Write(decoderSpecific);
        });
        var slConfig = Descriptor(0x06, d => d.WriteByte(0x02));
        var esDescriptor = Descriptor(0x03, d =>
        {
            W16(d, 0);                           // ES_ID
            d.WriteByte(0);                       // flags
            d.Write(decoderConfig);
            d.Write(slConfig);
        });

        return FullBox("esds", 0, 0, esds => esds.Write(esDescriptor));
    }

    /// <summary>Wraps a payload in a descriptor tag plus the 7-bits-per-byte variable length encoding.</summary>
    private static byte[] Descriptor(byte tag, Action<MemoryStream> body)
    {
        using var payload = new MemoryStream();
        body(payload);
        var bytes = payload.ToArray();

        var length = bytes.Length;
        var encoded = new List<byte>();
        do
        {
            encoded.Insert(0, (byte)(length & 0x7F));
            length >>= 7;
        }
        while (length > 0);

        using var result = new MemoryStream();
        result.WriteByte(tag);
        for (var i = 0; i < encoded.Count; i++)
            result.WriteByte((byte)(encoded[i] | (i == encoded.Count - 1 ? 0 : 0x80)));
        result.Write(bytes);
        return result.ToArray();
    }

    private static byte[] BuildAudioStsd(AudioTrack track)
    {
        // AudioSampleEntry, matched field by field against a real ffmpeg-produced m4a:
        //   6 reserved | 2 data_reference_index | 8 reserved | 2 channelcount (+24) | 2 samplesize
        //   | 2 pre_defined | 2 reserved | 4 samplerate 16.16 (+32)   = 28 bytes of fields.
        // The reserved block after the index is 8 bytes (2x uint32), not 4: writing 4 put
        // channelcount at +20 and ffmpeg reported "0 channels, 1000000 Hz".
        using var mp4a = new MemoryStream();
        mp4a.Write(new byte[6]);                            // reserved[6]
        W16(mp4a, 1);                                      // data_reference_index
        mp4a.Write(new byte[8]);                            // reserved[2] as two uint32
        W16(mp4a, (ushort)track.Channels);                  // channelcount, box offset 24
        W16(mp4a, 16);                                     // samplesize, 26
        W16(mp4a, 0);                                      // pre_defined, 28
        W16(mp4a, 0);                                      // reserved, 30
        W32(mp4a, (uint)(track.SampleRate << 16));          // samplerate 16.16, 32
        // Already a complete box. Wrapping it in a second esds hid the descriptors from every reader,
        // which then had to guess the AAC configuration.
        mp4a.Write(BuildEsds(track));

        using var entry = new MemoryStream();
        WriteBox(entry, "mp4a", body => body.Write(mp4a.ToArray()));

        return FullBox("stsd", 0, 0, s =>
        {
            W32(s, 1);                                      // entry count
            s.Write(entry.GetBuffer(), 0, (int)entry.Length);
        });
    }

    private static void WriteBox(Stream stream, string type, Action<MemoryStream> body)
    {
        using var payload = new MemoryStream();
        body(payload);
        var bytes = payload.ToArray();
        Span<byte> header = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(header, (uint)(bytes.Length + 8));
        System.Text.Encoding.ASCII.GetBytes(type).CopyTo(header[4..]);
        stream.Write(header);
        stream.Write(bytes);
    }

    private static void WriteFullBox(Stream stream, byte version, int flags)
    {
        stream.WriteByte(version);
        stream.WriteByte((byte)((flags >> 16) & 0xFF));
        stream.WriteByte((byte)((flags >> 8) & 0xFF));
        stream.WriteByte((byte)(flags & 0xFF));
    }
}




