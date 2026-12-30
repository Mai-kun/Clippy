namespace Clippy;

/// <summary>What a player has to know before the first picture. A VPS exists exactly when the stream is HEVC.</summary>
internal sealed record StreamFormat(byte[] Sps, byte[] Pps, byte[]? Vps, int Width, int Height)
{
    public bool Hevc => Vps is not null;

    /// <summary>Whether one clip can hold pictures of both: it says all of this only once.</summary>
    public bool SameAs(StreamFormat other) =>
        Width == other.Width && Height == other.Height && Sps.AsSpan().SequenceEqual(other.Sps) &&
        Pps.AsSpan().SequenceEqual(other.Pps) && Vps.AsSpan().SequenceEqual(other.Vps);
}

/// <param name="Seconds">Real length, up to the end of the last picture or sound, for the notification.</param>
/// <param name="SilentFrames">AAC frames of silence in front of the sound, for the log.</param>
internal sealed record BuiltClip(Mp4Writer Writer, double Seconds, int SilentFrames);

/// <summary>Turns the packets of a slice of the history into the tracks of one clip.</summary>
internal static class ClipBuilder
{
    /// <summary>Take all tracks from the same point in history, starting at the first saved picture.</summary>
    public static RingBuffer.ReplaySnapshot SliceReplay(
        RingBuffer video, RingBuffer audio, DiskSpooler? videoSpool, DiskSpooler? audioSpool, double from, double to)
    {
        if (videoSpool is null && audioSpool is null)
        {
            if (video.TryBorrowReplay(audio, from, to) is { } saved)
                return saved;
            // Independent rings or a second reader need their own copies.
            using (new RingBuffer.SnapshotGate(video))
                return Ram();
        }

        // A failed read on any track invalidates the set. In particular,
        // never pad a long video with minutes of silence when only AAC failed.
        if (videoSpool?.Degraded == true || audioSpool?.Degraded == true)
            return Ram();
        long deadline = Environment.TickCount64 + DiskSpooler.ExportWaitMs;
        var pictures = SliceFromKeyframe(video, videoSpool, from, to, deadline);
        if (pictures is null) return Ram();
        if (pictures.Count == 0) return Empty();
        var pictureStart = pictures[0].CaptureClockSeconds;
        var sound = DiskSpooler.SliceHybrid(audio, audioSpool, pictureStart, to, deadline, out var status);
        if (status != DiskSpooler.FlushResult.Complete) return Ram();
        var voice = audio.Microphone is { } mic
            ? DiskSpooler.SliceHybrid(mic, audioSpool?.Microphone, pictureStart, to, deadline, out status)
            : null;
        return status == DiskSpooler.FlushResult.Complete ? Align(pictures, sound, voice) : Ram();

        RingBuffer.ReplaySnapshot Empty() => new([], [], microphone: audio.Microphone is null ? null : []);

        RingBuffer.ReplaySnapshot Ram()
        {
            var head = video.SliceFromKeyframe(from, to, allowShorter: true);
            if (head.Count == 0) return Empty();
            var first = head[0].CaptureClockSeconds;
            return Align(head, audio.Slice(first, to), audio.Microphone?.Slice(first, to));
        }

        RingBuffer.ReplaySnapshot Align(List<StoredPacket> v, List<StoredPacket> a, List<StoredPacket>? m)
        {
            // After recovery the writers may be healthy but have different
            // histories. Keep only a decodable suffix beyond the latest gap.
            var lost = Math.Max(videoSpool?.LostUntil ?? double.NegativeInfinity,
                                audioSpool?.LostUntil ?? double.NegativeInfinity);
            if (v[0].CaptureClockSeconds <= lost)
            {
                var start = v.FindIndex(p => p.IsKeyframe && p.CaptureClockSeconds > lost);
                if (start < 0) return Empty();
                v.RemoveRange(0, start);
                a.RemoveAll(p => p.CaptureClockSeconds < v[0].CaptureClockSeconds);
                m?.RemoveAll(p => p.CaptureClockSeconds < v[0].CaptureClockSeconds);
            }
            return new(v, a, microphone: m);
        }
    }

    /// <summary>
    /// The video of a clip that is wanted from <paramref name="from"/> on. It begins with the last
    /// keyframe up to then, as nothing behind one can be decoded without it. A clip is that much longer
    /// than asked for, and only shorter when the history is.
    /// </summary>
    private static List<StoredPacket>? SliceFromKeyframe(RingBuffer ring, DiskSpooler? spool, double from, double to, long deadline)
    {
        var head = ring.SliceFromKeyframe(from, to, allowShorter: spool is null);
        if (spool is null || head.Count > 0)
            return head;

        // Keyframes are 1 to 3 seconds apart, but an encoder that counts pictures makes them much rarer
        // on a still screen.
        for (var reach = 2.0; ; reach *= 5)
        {
            if (Environment.TickCount64 >= deadline) return null;
            var packets = DiskSpooler.SliceHybrid(ring, spool, from - reach, to, deadline, out var status);
            if (status != DiskSpooler.FlushResult.Complete) return null;
            var start = packets.FindLastIndex(p => p.IsKeyframe && p.CaptureClockSeconds <= from);
            if (start < 0)
            {
                if (packets.Count > 0 && packets[0].CaptureClockSeconds <= from && reach <= from)
                    continue;
                start = packets.FindIndex(p => p.IsKeyframe);
                if (start < 0) return [];
            }
            if (start > 0) packets.RemoveRange(0, start);
            return packets;
        }
    }

    /// <summary>
    /// The first keyframe becomes the start of the clip, for both tracks. Null when there is none, so
    /// that nothing in the slice could be decoded. A slice without sound gives a clip without sound.
    /// </summary>
    public static BuiltClip? Build(StreamFormat format, List<StoredPacket> video, List<StoredPacket> audio,
        List<StoredPacket>? microphone = null)
    {
        var start = video.FindIndex(p => p.IsKeyframe);
        if (start < 0)
        {
            Console.WriteLine($"Export: no keyframe in {video.Count} video packets, nothing to write.");
            return null;
        }

        var stream = start == 0 ? video : video.GetRange(start, video.Count - start);
        var pictures = stream.Where(p => AnnexBParser.IsPicture(p.Span, format.Hevc));
        var times = TrackAligner.Align(Times(pictures), Times(audio));
        Console.WriteLine($"[align] video slice {Range(video)}, first keyframe at {times.Zero:F3} s, audio slice {Range(audio)}");

        var writer = new Mp4Writer { SeparateAudioTracks = microphone is not null };
        writer.SetParameterSets(format.Sps, format.Pps, format.Vps);
        writer.SetDimensions(format.Width, format.Height);

        // One sample per picture. The units that are no pictures belong to the picture behind them.
        var unit = new List<ReadOnlyMemory<byte>>();
        var picture = 0;
        foreach (var packet in stream)
        {
            unit.Add(packet.Data.AsMemory(0, packet.Length));
            if (!AnnexBParser.IsPicture(packet.Span, format.Hevc))
                continue;
            writer.AddVideoSample(unit, times.VideoTimes[picture++], packet.IsKeyframe);
            unit.Clear();
        }

        // A null microphone means Mixed. Each separate source keeps its own onset on
        // the video clock, including when the other source never produced a packet.
        var silentFrames = AddSound(audio, false);
        if (microphone is not null)
            silentFrames += AddSound(microphone, true);
        var seconds = microphone is null ? Seconds(times, writer.AudioSampleRate)
            : Math.Max(Seconds(times, 0), writer.AudioEndSeconds);
        return new BuiltClip(writer, seconds, silentFrames);

        int AddSound(List<StoredPacket> packets, bool mic)
        {
            var first = packets.FindIndex(p => p.CaptureClockSeconds >= times.Zero);
            if (first < 0) return 0;
            var padding = AddSilence(writer, packets[first].Span, packets[first].CaptureClockSeconds - times.Zero, mic);
            for (var i = first; i < packets.Count; i++)
                writer.AddAudioSample(packets[i].Span, packets[i].CaptureClockSeconds - times.Zero, mic);
            return padding;
        }
    }

    /// <summary>
    /// Fills the track up to its first sound. A player starts both tracks at zero whatever their first
    /// timestamps say, so a gap that is not filled would move the sound to the front.
    /// </summary>
    private static int AddSilence(Mp4Writer writer, ReadOnlySpan<byte> firstFrame, double until, bool microphone)
    {
        if (until <= 0.0005)
            return 0;

        // A zeroed payload is not silence but invalid AAC, and strict players mute the whole track over
        // it. This is the stereo AAC-LC block an encoder makes of digital silence; the header, with the
        // sample rate and the channels in it, comes from the first real frame.
        byte[] silentFrame = [.. firstFrame[..7], 0x21, 0x10, 0x04, 0x60, 0x8C, 0x1C];
        var secondsPerFrame = 1024.0 / Mp4Writer.AdtsSampleRate(firstFrame);
        var frames = (int)Math.Ceiling(until / secondsPerFrame);
        for (var i = 0; i < frames; i++)
            writer.AddAudioSample(silentFrame, i * secondsPerFrame, microphone);
        return frames;
    }

    /// <summary>
    /// A track lasts until the END of its last sample. For video that is one average picture later, for
    /// audio one AAC frame.
    /// </summary>
    private static double Seconds(TrackAlignment times, int audioSampleRate)
    {
        var video = times.VideoTimes;
        var videoEnd = video[^1] + (video[^1] > 0 ? video[^1] / (video.Count - 1) : 1.0 / 25.0);
        var audioEnd = audioSampleRate > 0 ? times.AudioTimes[^1] + 1024.0 / audioSampleRate : 0;
        return Math.Max(videoEnd, audioEnd);
    }

    private static List<double> Times(IEnumerable<StoredPacket> packets) => packets.Select(p => p.CaptureClockSeconds).ToList();

    private static string Range(List<StoredPacket> packets) => packets.Count == 0
        ? "empty"
        : $"[{packets[0].CaptureClockSeconds:F3} .. {packets[^1].CaptureClockSeconds:F3}] s";
}
