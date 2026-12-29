#if LINUX
namespace Clippy;

internal sealed partial class LinuxRecorder
{
    private static LinuxRecorder TestRecorder(string directory, string storage)
    {
        var config = new ClippyConfig { BufferStorageMode = storage, PlaySoundNotification = false };
        var recorder = new LinuxRecorder(new PlatformRecordingOptions(null, Path.Combine(directory, "clip.mp4"),
            config.VideoEncoder, true, false, null, null, config, false, false));
        recorder.CreateReplay();
        return recorder;
    }

    internal static string? CheckAudioStart()
    {
        using var recorder = TestRecorder(Path.GetTempPath(), "ram_only");
        const double frame = 1024.0 / 48000;
        // The long request reaches back before Pause. Only this generation's first
        // picture and first AAC arrival count, even for a 122 us last padding packet.
        foreach (var (start, delay, padding) in new[] { (1, 0.8, 38), (31, 0.8, 38), (61, 1.984122, 94), (91, 0.0, 0) })
        {
            if (start != 1)
            {
                var previous = recorder.Generation;
                if (recorder.ChangeRecording(true, previous) != previous + 1 ||
                    recorder.ChangeRecording(false, previous + 1) != previous + 2)
                    return "could not resume";
            }

            var video = recorder.videoRing!;
            var audio = recorder.audioRing!;
            video.Push([0x65, (byte)start], start, true);
            video.Push([0x41, 2], start + 2, false);
            var clock = new LinuxAudioClock();
            // Two ADTS frames delivered in one read. Mark each generation in the payload.
            for (byte i = 0; i < 2; i++)
                audio.Push([0xff, 0xf1, 0x4c, 0x80, 0x01, 0x3f, 0xfc, (byte)start, i], clock.Next(start + delay), true);

            using var saved = ClipBuilder.SliceReplay(video, audio, null, null, start - 180, start + 3);
            var clip = ClipBuilder.Build(ClipBuilderSelfTest.H264, saved.Video, saved.Audio);
            if (clip?.SilentFrames != padding || saved.Video.Count != 2 || saved.Audio.Count != 2)
                return $"at {start}s: wrong padding or packets carried across pause";
            var tracks = ClipBuilderSelfTest.Tracks(clip.Writer.Build());
            if (tracks.Count != 2 || tracks[0][0].Milliseconds != 0 || tracks[1].Count != padding + 2)
                return $"at {start}s: missing samples or wrong video origin";
            var sound = tracks[1];
            for (var i = 0; i < sound.Count; i++)
            {
                var expected = i < padding ? i * frame : delay + (i - padding) * frame;
                ReadOnlySpan<byte> payload = i < padding ? [0x21, 0x10, 4, 0x60, 0x8c, 0x1c] : [(byte)start, (byte)(i - padding)];
                if (Math.Abs(sound[i].Milliseconds - expected * 1000) > 0.00051 ||
                    !sound[i].Bytes.AsSpan().SequenceEqual(payload))
                    return $"at {start}s: wrong payload or PTS for AAC sample {i}";
            }
        }
        return null;
    }
}
#endif
