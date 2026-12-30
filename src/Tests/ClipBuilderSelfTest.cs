using System.Buffers.Binary;
using System.Text;

namespace Clippy;

/// <summary>
/// Made-up packets through <see cref="ClipBuilder"/>, and the samples and times read back from the file
/// it makes of them. A video unit is written here as its bytes in hex: H.264 has 65 for a keyframe, 41
/// for another picture and 06 for a unit that is no picture; HEVC has 2601, 0201 and 4E01.
/// </summary>
internal static class ClipBuilderSelfTest
{
    private const string Stereo48 = "FFF14C80011FFC";
    private const string Stereo44 = "FFF15080011FFC";
    private const string Silence = "211004608C1C";

    internal static readonly StreamFormat H264 = new([0x67, 66, 0, 40, 1], [0x68, 1], null, 320, 240);

    internal static readonly StreamFormat Hevc = new(
        Convert.FromHexString("420101016000000300900000030000030078A0"), [0x44, 1, 1], [0x40, 1, 1], 320, 240);

    internal static void Run(SelfTestResults results)
    {
        results.Check("clip: never shorter than asked for while the history holds more", NeverTooShort);
        results.Check("clip: starts with a keyframe, and loses nothing behind it", StartsWithKeyframe);
        results.Check("clip: Only RAM preserves equal-time NAL order and audio alignment", ReplaySnapshot);
        results.Check("clip: failed audio reads shorten both tracks through recovery", HybridReadFailure);
        results.Check("clip: HEVC pictures are told from the other units", HevcPictures);
        results.Check("clip: sound from before the first picture is dropped", EarlySound);
        results.Check("clip: a late start of the sound is filled with silence", LateSound);
        results.Check("clip: independent AAC tracks start on the video clock", SeparateSound);
        results.Check("clip: no sound gives a clip without a sound track", NoSound);
        results.Check("clip: nothing that can be decoded gives no clip", NoKeyframe);
        results.Check("clip: only streams of the same kind can share one", SameFormat);
        results.Check("clip: a write that fails leaves no file behind", FailedWrite);
        results.Check("clip: publication cannot replace a file created after name selection", PublishCollision);
        results.Check("clip: interrupted saves stay outside the quota and leave user files alone", InterruptedSave);
    }

    /// <summary>
    /// Ten pictures a second for 150 s, of which the memory keeps 32: the clip has to begin with the
    /// last keyframe up to the wanted start, wherever that one is, and to run on to the end.
    /// </summary>
    private static string? NeverTooShort()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"clippy-clip-selftest-{Guid.NewGuid():N}");
        try
        {
            foreach (var keyframeEvery in (int[])[1, 20, 21, 600])
            {
                using var spool = new DiskSpooler("clip", maxHistorySeconds: 190, directory: directory);
                var ring = new RingBuffer(maxSeconds: 32, isVideo: true) { OnEvicted = spool.Evict };
                var audio = new RingBuffer(maxSeconds: 32, isVideo: false);
                for (var i = 0; i < 1500; i++)
                    ring.Push([(byte)(i % keyframeEvery == 0 ? 0x65 : 0x41), (byte)i], 100 + (i / 10.0), i % keyframeEvery == 0);

                foreach (var seconds in (int[])[5, 30, 31, 60, 120, 149, 200])
                {
                    using var snapshot = ClipBuilder.SliceReplay(ring, audio, spool, null, 249.95 - seconds, 250);
                    var clip = snapshot.Video;
                    var first = Math.Max(0, 1499 - (10 * seconds)) / keyframeEvery * keyframeEvery;
                    if (clip.Count != 1500 - first || !clip[0].IsKeyframe || Math.Abs(clip[0].CaptureClockSeconds - 100 - (first / 10.0)) > 1e-9)
                        return $"{seconds} s with a keyframe every {keyframeEvery} pictures: {clip.Count} pictures from " +
                               $"{clip.FirstOrDefault()?.CaptureClockSeconds - 100:F1} s on, expected {1500 - first} from {first / 10.0:F1} s on";
                }

                ring.Clear();
            }

            var empty = new RingBuffer(maxSeconds: 32, isVideo: true);
            using var missing = ClipBuilder.SliceReplay(empty, new RingBuffer(32, false), null, null, 100, 130);
            return missing.Video.Count == 0
                ? null : "packets out of nowhere";
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    private static string? HybridReadFailure()
    {
        var folder = Directory.CreateTempSubdirectory("clippy-hybrid-");
        var logs = LogPaths.LogsDirectory;
        try
        {
            LogPaths.LogsDirectory = folder.FullName;
            var config = new ClippyConfig { BufferStorageMode = "hybrid" };
            var (video, audio, vs, ads) = RingBuffer.CreateReplay(config, null, 3, directory: folder.FullName);
            using var videoSpool = vs!;
            using var audioSpool = ads!;

            void Capture(int first, int last, bool keys = true)
            {
                for (int i = first; i <= last; i++)
                {
                    video.Push([(byte)i], i, keys && i % 2 == 0);
                    audio.Push([(byte)i], i, true);
                }
            }

            bool Aligned(int first, int last)
            {
                using var snapshot = ClipBuilder.SliceReplay(video, audio, vs, ads, 0, last);
                var (v, a) = (snapshot.Video, snapshot.Audio);
                var expected = Enumerable.Range(first, last - first + 1);
                return v.Count > 0 && v[0].IsKeyframe && v.Select(p => (int)p.Span[0]).SequenceEqual(expected)
                    && a.Select(p => (int)p.Span[0]).SequenceEqual(expected);
            }

            Capture(0, 12);
            audioSpool.BeforeReadForTest = () => throw new UnauthorizedAccessException("injected read failure");
            if (!Aligned(10, 12) || !audioSpool.Degraded || videoSpool.Degraded)
                return "video history from disk was mixed with the audio RAM head";

            audioSpool.BeforeReadForTest = null;
            Capture(13, 16, keys: false);
            using var unavailable = ClipBuilder.SliceReplay(video, audio, vs, ads, 0, 16);
            if (unavailable.Video.Count != 0 || unavailable.Audio.Count != 0)
                return "a degraded clip without a keyframe was accepted";

            // At 12 s the newest evicted AAC packet was at 8 s. The retry
            // starts after 38 s and the first usable keyframe is at 40 s.
            Capture(17, 45);
            if (!SpinWait.SpinUntil(() => !audioSpool.Degraded, 5000) || !Aligned(40, 45))
                return "recovery did not retain the common continuous suffix";
            video.Clear();
            audio.Clear();
            return null;
        }
        finally
        {
            LogPaths.LogsDirectory = logs;
            folder.Delete(recursive: true);
        }
    }

    private static string? ReplaySnapshot()
    {
        var (video, audio, _, _) = RingBuffer.CreateReplay(new ClippyConfig(), null, 32);
        video.Push([0x65, 1], 9, true);
        video.Push([0x06, 2], 10, false);
        video.Push([0x65, 3], 10, true);
        video.Push([0x06, 4], 10.1, false);
        video.Push([0x06, 5], 10.1, false);
        video.Push([0x41, 6], 10.1, false);
        video.Push([0x41, 7], 10.2, false);
        audio.Push(Unit(9.9, Stereo48 + "A1").Span, 9.9, true);
        audio.Push(Unit(10, Stereo48 + "A2").Span, 10, true);
        audio.Push(Unit(10.1, Stereo48 + "A3").Span, 10.1, true);

        using var snapshot = ClipBuilder.SliceReplay(video, audio, null, null, 10.05, 10.1);
        var (pictures, sound) = (snapshot.Video, snapshot.Audio);
        video.Clear();
        audio.Clear();
        if (pictures.Count != 4 || !pictures[0].IsKeyframe || sound.Count != 2)
            return "the snapshot did not start at the selected keyframe";
        return Compare(ClipBuilder.Build(H264, pictures, sound),
            "0:6503, 100:0604+0605+4106", "0:A2, 100:A3", seconds: 0.2);
    }

    private static string? StartsWithKeyframe()
    {
        var clip = ClipBuilder.Build(H264,
            [Unit(10.0, "4101"), Unit(10.1, "0602"), Unit(10.1, "4102"),
             Unit(10.2, "6503"), Unit(10.25, "0604"), Unit(10.26, "0704"), Unit(10.3, "4104"), Unit(10.5, "6505"), Unit(10.6, "0606")],
            []);
        return Compare(clip, "0:6503, 100:0604+0704+4104, 300:6505", "", seconds: 0.45);
    }

    private static string? HevcPictures()
    {
        var clip = ClipBuilder.Build(Hevc,
            [Unit(10.0, "020101"), Unit(10.1, "260102"), Unit(10.1, "4E0103"), Unit(10.2, "020103")], []);
        return Compare(clip, "0:260102, 100:4E0103+020103", "", seconds: 0.2);
    }

    private static string? EarlySound()
    {
        var clip = ClipBuilder.Build(H264, [Unit(10.0, "6501"), Unit(10.1, "4102")],
            [Unit(9.9, Stereo48 + "A1"), Unit(9.99, Stereo48 + "A2"), Unit(10.0, Stereo48 + "A3"), Unit(10.19, Stereo48 + "A4")]);
        return Compare(clip, "0:6501, 100:4102", "0:A3, 190:A4", seconds: 0.19 + (1024.0 / 48000));
    }

    private static string? LateSound()
    {
        // 45 ms are three frames at 48 kHz, but only two at 44.1 kHz.
        List<StoredPacket> video = [Unit(10.0, "6501"), Unit(10.1, "4102")];
        return Compare(ClipBuilder.Build(H264, video, [Unit(10.045, Stereo48 + "A1")]),
                "0:6501, 100:4102", $"0:{Silence}, 21:{Silence}, 43:{Silence}, 45:A1", seconds: 0.2, silentFrames: 3)
            ?? Compare(ClipBuilder.Build(H264, video, [Unit(10.045, Stereo44 + "A1")]),
                "0:6501, 100:4102", $"0:{Silence}, 23:{Silence}, 45:A1", seconds: 0.2, silentFrames: 2);
    }

    private static string? SeparateSound()
    {
        List<StoredPacket> video = [Unit(10, "6501"), Unit(10.04, "4102")];
        List<StoredPacket> mic = [Unit(9, Stereo44 + "A0"), Unit(10.1, Stereo44 + "A1")];
        var both = ClipBuilder.Build(H264, video, [Unit(10, Stereo48 + "A2")], mic)!;
        var voice = ClipBuilder.Build(H264, video, [], mic)!;
        if (both.SilentFrames != 5 || both.Writer.SampleCount != 9 || voice.Writer.SampleCount != 8 ||
            voice.Writer.AudioSampleRate != 44100 || Math.Abs(voice.Seconds - (0.1 + 1024d / 44100)) > .00001 ||
            voice.Seconds != both.Seconds)
            return "a late microphone was shifted, dropped or coupled to the system source";
        return null;
    }

    private static string? NoSound() =>
        Compare(ClipBuilder.Build(H264, [Unit(10.0, "6501")], []), "0:6501", "", seconds: 0.04)
        ?? Compare(ClipBuilder.Build(H264, [Unit(10.0, "6501")], [Unit(9.0, Stereo48 + "A1")]), "0:6501", "", seconds: 0.04);

    private static string? SameFormat()
    {
        static StreamFormat Copy(StreamFormat format) => new([.. format.Sps], [.. format.Pps], format.Vps?.ToArray(), format.Width, format.Height);
        foreach (var format in new[] { H264, Hevc })
        {
            if (!format.SameAs(Copy(format)))
                return "a second encoder with the same settings counts as another kind";
            StreamFormat[] others =
            [
                format with { Width = format.Width + 2 }, format with { Height = format.Height + 2 },
                format with { Sps = [.. format.Sps, 1] }, format with { Pps = [.. format.Pps, 1] },
                format with { Vps = format.Hevc ? null : [1] },
            ];
            if (Array.FindIndex(others, other => other.SameAs(format) || format.SameAs(other)) is var same and >= 0)
                return $"difference {same} went unnoticed";
        }

        return null;
    }

    private static string? NoKeyframe()
    {
        List<StoredPacket> sound = [Unit(10.0, Stereo48 + "A1")];
        if (ClipBuilder.Build(H264, [Unit(10.0, "4101"), Unit(10.1, "0602")], sound) is not null)
            return "a slice without a keyframe became a clip";
        return ClipBuilder.Build(H264, [], sound) is null ? null : "a slice without video became a clip";
    }

    private static string? FailedWrite()
    {
        var folder = Directory.CreateTempSubdirectory("clippy-failed-write-");
        var path = PlatformClipPath.ClipPath(folder.FullName, DateTime.Now);
        try
        {
            new Mp4Writer().BuildToFile(path);
            return "a clip without samples was written";
        }
        catch (InvalidOperationException)
        {
            return folder.EnumerateFiles().Any() ? "half a clip was left behind" : null;
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    private static string? InterruptedSave()
    {
        var folder = Directory.CreateTempSubdirectory("clippy-interrupted-");
        try
        {
            string Part() => Path.Combine(folder.FullName, $".clippy-export-{Guid.NewGuid():N}.part");
            var stale = Part();
            var active = Part();
            var fresh = Part();
            var user = Path.Combine(folder.FullName, "holiday.mp4.part");
            var similar = Path.Combine(folder.FullName, ".clippy-export-draft.part");
            var renamed = Path.Combine(folder.FullName, "holiday.mp4");
            foreach (var name in new[] { stale, active, fresh, user, similar, renamed })
            {
                File.WriteAllText(name, "keep");
                if (name != fresh)
                    File.SetLastWriteTimeUtc(name, DateTime.UtcNow.AddDays(-2));
            }

            var path = PlatformClipPath.ClipPath(folder.FullName, DateTime.Now);
            var failure = new IOException("injected partial write");
            try
            {
                using var held = File.Open(active, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                PlatformClipPath.Publish(path, stream =>
                {
                    stream.Write("incomplete"u8);
                    stream.Flush();
                    if (File.Exists(path) || ClipsQuota.ExcessOver(folder.FullName, 0).Count != 0
                        || PlatformClipPath.Newest(folder.FullName) != renamed)
                        throw new InvalidOperationException("the in-progress clip is already visible");
                    throw failure;
                });
                return "a partial write reported success";
            }
            catch (IOException ex) when (ex == failure) { }

            if (File.Exists(path) || File.Exists(stale) || folder.EnumerateFiles().Count() != 5)
                return "an unfinished clip was published or left behind";
            return new[] { active, fresh, user, similar, renamed }.All(name => File.ReadAllText(name) == "keep")
                ? null : "an active, recent or user-owned file changed";
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    private static string? PublishCollision()
    {
        var folder = Directory.CreateTempSubdirectory("clippy-publish-");
        try
        {
            var now = DateTime.Now;
            var path = PlatformClipPath.ClipPath(folder.FullName, now);
            var (video, audio, _, _) = RingBuffer.CreateReplay(new ClippyConfig(), null, 32);
            video.Push([0x65, 1], 10, true);
            File.WriteAllText(path, "existing");
            try
            {
                using var first = ClipBuilder.SliceReplay(video, audio, null, null, 10, 10);
                ClipBuilder.Build(H264, first.Video, first.Audio)!.Writer.BuildToFile(path);
                return "an occupied name was accepted";
            }
            catch (IOException)
            {
                if (File.ReadAllText(path) != "existing" || folder.EnumerateFiles().Count() != 1)
                    return "the existing clip changed or an unfinished clip remained";
            }

            var next = PlatformClipPath.ClipPath(folder.FullName, now);
            using var retry = video.TryBorrowReplay(audio, 10, 10);
            if (retry?.Video.Count != 1) return "failed publication lost replay or left it borrowed";
            var writer = ClipBuilder.Build(H264, retry.Video, retry.Audio)!.Writer;
            video.Clear();
            writer.BuildToFile(next);
            return File.ReadAllBytes(next).SequenceEqual(writer.Build()) && folder.EnumerateFiles().Count() == 2
                ? null : "a second save did not publish exactly one complete clip";
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    private static StoredPacket Unit(double time, string hex)
    {
        var data = Convert.FromHexString(hex);
        // Buffers come from a pool, so there is always something behind the packet.
        return new StoredPacket([.. data, 0xEE, 0xEE], data.Length, time, hex.StartsWith("65") || hex.StartsWith("2601"));
    }

    private static string? Compare(BuiltClip? clip, string video, string audio, double seconds, int silentFrames = 0)
    {
        if (clip is null)
            return "no clip was built";

        var file = clip.Writer.Build();
        if (Mp4BoxWalker.Check(file) is { } broken)
            return broken;
        var tracks = Tracks(file);
        var videoTrack = string.Join(", ", tracks[0].Select(s => $"{s.Milliseconds:F0}:{Units(s.Bytes)}"));
        if (videoTrack != video)
            return $"video is [{videoTrack}], expected [{video}]";
        var audioTrack = tracks.Count < 2
            ? ""
            : string.Join(", ", tracks[1].Select(s => $"{s.Milliseconds:F0}:{Convert.ToHexString(s.Bytes)}"));
        if (audioTrack != audio)
            return $"audio is [{audioTrack}], expected [{audio}]";
        if (Math.Abs(clip.Seconds - seconds) > 1e-9)
            return $"the clip says it is {clip.Seconds} s long, expected {seconds}";
        return clip.SilentFrames == silentFrames ? null : $"{clip.SilentFrames} silent frames, expected {silentFrames}";
    }

    /// <summary>The samples of each track, found through the tables a player would use.</summary>
    internal static List<List<(double Milliseconds, byte[] Bytes)>> Tracks(byte[] file)
    {
        var tracks = new List<List<(double, byte[])>>();
        var from = 0;
        while (Table(file, "stts", from) is { } durations)
        {
            var sizes = Table(file, "stsz", from)!.Value;
            var chunk = Table(file, "stco", from)!.Value;
            var offset = (int)Number(file, chunk + 4);
            var samples = new List<(double, byte[])>();
            var time = 0.0;
            for (var entry = 0; entry < Number(file, durations); entry++)
            {
                for (var i = 0; i < Number(file, durations + 4 + (8 * entry)); i++)
                {
                    var size = (int)Number(file, sizes + 8 + (4 * samples.Count));
                    samples.Add((time / 1000, file[offset..(offset + size)]));
                    offset += size;
                    time += Number(file, durations + 8 + (8 * entry));
                }
            }

            tracks.Add(samples);
            from = chunk;
        }

        return tracks;
    }

    /// <summary>Where the content of the next table of this kind starts, behind its version and flags.</summary>
    private static int? Table(byte[] file, string type, int from)
    {
        var at = file.AsSpan(from).IndexOf(Encoding.ASCII.GetBytes(type));
        return at < 0 ? null : from + at + 8;
    }

    private static uint Number(byte[] file, int offset) => BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(offset));

    /// <summary>The units of one video sample, without the length in front of each.</summary>
    private static string Units(byte[] sample)
    {
        var units = new List<string>();
        for (var offset = 0; offset < sample.Length;)
        {
            var length = (int)Number(sample, offset);
            units.Add(Convert.ToHexString(sample, offset + 4, length));
            offset += 4 + length;
        }

        return string.Join('+', units);
    }
}
