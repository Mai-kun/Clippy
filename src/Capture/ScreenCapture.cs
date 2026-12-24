using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Clippy;

internal sealed partial class ScreenCapture : IDisposable
{
    private const int FrameSaveInterval = 30;

    // Two to capture into, and one that HoldFrame keeps back for the keep-alive.
    private const int FramePoolBufferCount = 3;

    private readonly object sync = new();

    // Not readonly: a driver reset replaces the device, and a lost display replaces the rest. The
    // capture trio is null while there is nothing to capture.
    private ID3D11Device d3d11Device;
    private ID3D11DeviceContext d3d11Context;
    private IDirect3DDevice direct3DDevice;
    private GraphicsCaptureItem? item;
    private Direct3D11CaptureFramePool? framePool;
    private GraphicsCaptureSession? session;
    private readonly string outputDirectory;

    /// <summary>True when the clips folder comes from the settings and so can change while recording.</summary>
    private bool followsConfigFolder;

    private string ClipsDirectory => followsConfigFolder ? config.ResolveOutputFolder() : outputDirectory;

    /// <summary>Debug artifacts live apart from the clips, and are rotated on startup.</summary>
    private readonly string logsDirectory;
    private readonly ClippyConfig config;

    /// <summary>The settings this recorder was started with, for the tray menu to reuse.</summary>
    public ClippyConfig Config => config;
    private readonly ManualResetEventSlim stopped = new(false);
    private readonly Stopwatch stopwatch = Stopwatch.StartNew();

    // ONE hardware zero for both tracks, taken at construction, before WGC and WASAPI exist.
    //
    // The Stopwatch origin used to be re-derived lazily at first use, long after the D3D and audio
    // devices had been created, so the "zero" sat hundreds of milliseconds away from when the
    // recording actually began, and that entire delay was folded into every timestamp. Both tracks
    // now subtract this single value from their own native clocks -- the video from the compositor's
    // SystemRelativeTime, the audio from WASAPI's qpcPosition -- so they share one physical instant
    // and no C# dispatch delay can leak into either.
    private readonly double masterZeroSeconds =
        System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;

    // Video mode: ffmpeg is started lazily on the first frame, when the true capture size is known.
    // ffmpeg stamps frames on read, so no warm-up buffer and no frame-rate guess are needed.
    private string? videoPath;

    /// <summary>The tray, when one was created, so Capture can wire up the live hotkey rebind.</summary>
    public TrayIcon? tray;
    private string? videoEncoder;
    private string fpsMode = "passthrough";
    private bool withAudio;
    private AudioCapture? audio;
    private IAudioEncoder? audioEncoder;
    private string? videoOnlyPath;
    private string? audioOnlyPath;
    private bool audioCaptureOnly;
    private int discardedAudioBuffers;
    private double videoStartSeconds;
    private readonly object exportGate = new();

    /// <summary>
    /// Retargets the live loopback to another render endpoint, from the tray's Audio Device menu.
    /// The capture is built lazily at the first frame, so a choice made before that simply joins
    /// the config the recorder reads when it opens the device; after that it switches in place.
    /// </summary>
    public void SwitchAudioDevice(string deviceIdOrName) => audio?.SwitchDevice(deviceIdOrName);

    /// <summary>
    /// The --updated announcement: the summary of what changed travels in the marker file the
    /// apply wrote before the restart; a missing one degrades to the generic card.
    /// </summary>
    private static void AnnounceUpdateCompleted() =>
        NotificationCenter.UpdateCompletedFromMarker(UpdateService.CurrentVersion);

    /// <summary>
    /// Writes the last <paramref name="durationSeconds"/> still held in the rings to an MP4 file.
    /// Called from the phase 6 hotkey worker thread, so it must not assume it owns the rings.
    /// </summary>
    public string? ExportClip(double durationSeconds)
    {
        lock (exportGate)
        {
            // One encoder for the whole export. A resolution change or a driver reset replaces the field
            // while this runs, and a clip needs the parameter sets its own packets were encoded with.
            var source = encoder;
            var (width, height) = (videoWidth, videoHeight);
            if (videoRing is null || audioRing is null || source?.Sps is null || source.Pps is null)
            {
                Console.WriteLine("Export: nothing to export yet (recorder not started or no SPS/PPS seen).");
                NotificationCenter.ClipNotSaved(captureLost ? "The screen capture is restarting" : "Recording has not started yet");
                return null;
            }

        // Snapshot the clock first, then both slices. Slice copies, so the packets stay valid even
        // though the drain threads keep pushing while this runs.
        var to = stopwatch.Elapsed.TotalSeconds;
        var from = to - durationSeconds;

        // STALENESS. If the pipeline died -- ffmpeg exited, NVENC reset, the frame pool stalled --
        // the ring simply stops filling and still looks healthy. Without this check F9 happily cuts a
        // clip out of frozen frames and the user gets a video that plays but shows nothing new.
        if (videoRing is { Count: > 0 })
        {
            var staleFor = to - videoRing.NewestSeconds;
            if (staleFor > MaxCaptureStalenessSeconds)
            {
                Console.WriteLine($"Export: capture pipeline FROZEN -- the newest frame is " +
                    $"{staleFor:F1}s old (limit {MaxCaptureStalenessSeconds:F0}s). " +
                    "Refusing to export stale frames; the encoder or the capture source has stopped.");
                NotificationCenter.ClipNotSaved(captureLost
                    ? "The screen capture is restarting"
                    : $"No new picture for {staleFor:F0} seconds");
                return null;
            }
        }

        // FREE SPACE. A 3-minute clip is a few hundred MB, and a half-written mp4 is worse than
        // no clip, so check before building anything.
        var clipsDirectory = ClipsDirectory;
        try
        {
            var target = Path.GetFullPath(clipsDirectory);
            var root = Path.GetPathRoot(target);
            if (root is not null)
            {
                var free = new DriveInfo(root).AvailableFreeSpace;
                if (free < MinFreeSpaceBytes)
                {
                    Console.WriteLine($"Export: not enough free space on {root} -- " +
                        $"{free / 1048576:F0} MB available, " +
                        $"{MinFreeSpaceBytes / 1048576:F0} MB required. Clip not written.");
                    NotificationCenter.ClipNotSaved($"Only {free / 1048576:F0} MB free on {root}");
                    return null;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // If the free-space check itself cannot run, do not block a working export over it.
            Console.WriteLine($"Export: free-space check skipped ({ex.GetType().Name}: {ex.Message}).");
        }

        // Both tiers: the RAM head first, then (for a clip longer than RamHeadSeconds) the disk
        // tail spliced on. See DiskSpooler.SliceHybrid for why this order cannot lose or duplicate
        // a packet that was evicted mid-export.
        var videoPackets = DiskSpooler.SliceHybrid(videoRing, videoSpool, from, to);
        var audioPackets = DiskSpooler.SliceHybrid(audioRing, audioSpool, from, to);

        if (!ReferenceEquals(source, encoder))
        {
            Console.WriteLine("Export: the video pipeline restarted during the export; its packets do not match.");
            ReleaseExportMemory();
            NotificationCenter.ClipNotSaved("The display changed, try again");
            return null;
        }

        // Raw ring data first, so a bad slice is visible here and not as an ffprobe error later.
        var (captured, accessUnits) = source.TimingCounts;

        // A few frames still in flight is normal: the drain thread reads stdout in chunks and a
        // couple of access units are always behind when the export happens mid-recording. Only a
        // larger gap means the encoder actually lost or reordered frames, which would break the
        // FIFO pairing and invalidate every timestamp in the clip.
        const int inFlightTolerance = 5;
        var unpaired = captured - accessUnits;
        Console.WriteLine(unpaired > inFlightTolerance
            ? $"Export: frames in {captured}, access units out {accessUnits} -- MISMATCH of {unpaired}, " +
              "the encoder lost or reordered frames and these timestamps cannot be trusted"
            : $"Export: frames in {captured}, access units out {accessUnits} (1:1 within tolerance)");

        // DELIBERATE CHOICE: an empty audio slice produces a VIDEO-ONLY mp4, not a refusal. Loopback
        // capture intermittently delivers zero buffers, and a user who asked to save a clip wants the
        // clip; discarding the video because audio was missing is the worse failure. An empty video
        // slice is still fatal -- there is nothing to save at all.
        if (videoPackets.Count == 0)
        {
            Console.WriteLine("Export: video slice is empty, nothing to write.");
            ReleaseExportMemory();
            NotificationCenter.ClipNotSaved("Nothing has been recorded yet");
            return null;
        }

        var audioMissing = audioPackets.Count == 0;
        UpdateService.LogDiagnostic($"Export: video {videoPackets.Count} pkts, audio {audioPackets.Count} pkts; " +
            (audio is null ? "audio capture is OFF" : audio.TakeLevelReport()));
        Console.WriteLine($"Export: video slice {videoPackets.Count} pkts, " +
            $"clock [{videoPackets[0].CaptureClockSeconds:F3} .. {videoPackets[^1].CaptureClockSeconds:F3}] s, " +
            $"first is keyframe: {(videoPackets[0].IsKeyframe ? "True" : "False")}");

        if (audioMissing)
        {
            Console.WriteLine("Export: no audio in range; writing a VIDEO-ONLY clip on purpose.");
        }
        else
        {
            Console.WriteLine($"Export: audio slice {audioPackets.Count} pkts, " +
                $"clock [{audioPackets[0].CaptureClockSeconds:F3} .. {audioPackets[^1].CaptureClockSeconds:F3}] s");
        }

        // KNOWN AND EXPECTED: the clip is advanced to the first keyframe at or after the requested
        // start, because a slice beginning on a P/B frame decodes as garbage until the next I-frame.
        // With a ~1 s GOP this costs about a second of video at the head of every export, which is
        // why an export's video duration runs shorter than its audio. This is NOT A/V drift: do not
        // "fix" it, and do not read it as desynchronisation.
        var start = videoPackets.FindIndex(p => p.IsKeyframe);
        if (start < 0)
        {
            Console.WriteLine("Export: no keyframe in the requested window, refusing to write.");
            ReleaseExportMemory();
            NotificationCenter.ClipNotSaved("Nothing has been recorded yet");
            return null;
        }

        var writer = new Mp4Writer();
        writer.SetParameterSets(source.Sps, source.Pps, source.Vps);
        writer.SetDimensions(width, height);

        // ONE shared zero for both tracks, not a per-track origin. See TrackAligner for why, and for
        // why neither track is privileged: whichever starts later defines t=0 and the other is cut.
        // NAL classification, and it has to follow the CODEC. H.264 puts the type in the low 5 bits of
        // a one-byte header and numbers its picture NALs 1..5; HEVC uses a two-byte header, numbers them
        // 0..31, and marks its key pictures 19/20. Reading HEVC as H.264 makes an IDR (19) look like a
        // non-picture, so it is buffered as "pending" and then glued onto the next P picture -- one
        // sample carrying two pictures, and every clip full of "Could not find ref with POC 0".
        // The encoder tells us which rule applies: it has a VPS exactly when it is producing HEVC.
        var hevc = source.Vps is not null;

        var videoTimes = new List<double>();
        foreach (var packet in videoPackets.Skip(start))
        {
            if (!IsPictureNal(packet, hevc))
                continue;
            videoTimes.Add(packet.CaptureClockSeconds);
        }

        var alignment = TrackAligner.Align(videoTimes, audioPackets.Select(p => p.CaptureClockSeconds).ToList());

        // Full provenance of the alignment, so a shift can be attributed to a specific stage instead
        // of guessed at. Everything here is an absolute capture time on the shared clock.
        var rawVideoStart = videoPackets[0].CaptureClockSeconds;
        var rawVideoEnd = videoPackets[^1].CaptureClockSeconds;
        var rawAudioStart = audioPackets.Count > 0 ? audioPackets[0].CaptureClockSeconds : double.NaN;
        var rawAudioEnd = audioPackets.Count > 0 ? audioPackets[^1].CaptureClockSeconds : double.NaN;
        var videoSnappedStart = videoTimes.Count > 0 ? videoTimes[0] : double.NaN;

        Console.WriteLine($"[align] video slice raw  [{rawVideoStart:F3} .. {rawVideoEnd:F3}] s");
        Console.WriteLine($"[align] video after keyframe snap: {videoSnappedStart:F3} s " +
            $"(advanced {(videoSnappedStart - rawVideoStart) * 1000:F0} ms from the slice start)");
        Console.WriteLine($"[align] audio slice raw  [{rawAudioStart:F3} .. {rawAudioEnd:F3}] s");
        Console.WriteLine($"[align] t0 (shared zero) = {alignment.Zero:F3} s, " +
            $"dropped video {alignment.DroppedVideo * 1000:F0} ms, audio {alignment.DroppedAudio * 1000:F0} ms");
        Console.WriteLine($"[align] first sample to Mp4Writer: video {FirstOrNaN(alignment.VideoTimes):F3} s, " +
            $"audio {FirstOrNaN(alignment.AudioTimes):F3} s");

        Console.WriteLine($"Export: zero at {alignment.Zero:F3}s, " +
            $"dropped {alignment.DroppedVideo * 1000:F0} ms of video, {alignment.DroppedAudio * 1000:F0} ms of audio");

        // One MP4 sample per access unit. A VCL NAL is one picture; the non-VCL NALs that PRECEDE it
        // belong to it, so they buffer until the VCL arrives. Emitting on the VCL is what keeps the
        // boundaries honest: a non-VCL NAL after a VCL already starts the NEXT access unit.
        var pending = new List<ReadOnlyMemory<byte>>();
        var timeIndex = 0;
        foreach (var packet in videoPackets.Skip(start))
        {
            var isVcl = IsPictureNal(packet, hevc);
            pending.Add(packet.Data.AsMemory(0, packet.Length));

            if (isVcl && timeIndex < alignment.VideoTimes.Count)
            {
                writer.AddVideoSample(pending, alignment.VideoTimes[timeIndex++], packet.IsKeyframe);
                pending.Clear();
            }
            else if (isVcl)
            {
                pending.Clear();
            }
        }

        // Build the audio track's packets and their timestamps in ONE pass over one source of truth.
        // These used to be two independent lists (all audioPackets paired with all AudioTimes), so
        // filtering one without the other silently discarded or mislabelled samples -- a change to
        // the drop rule had no effect on the bytes actually written.
        //
        // The clip's zero is ALWAYS the video keyframe: H.264 cannot be decoded from anything
        // earlier, so no clip can begin before it, and the audio track has to be made to agree.
        // Audio recorded before the keyframe is DROPPED; silence is inserted only when the first
        // surviving audio packet is still after the keyframe, which is a real gap.
        var t0 = alignment.Zero;
        var finalAudio = new List<byte[]>();
        var finalAudioTimes = new List<double>();
        var droppedAudioPackets = 0;
        foreach (var packet in audioPackets)
        {
            var relative = packet.CaptureClockSeconds - t0;
            if (relative < 0)
            {
                droppedAudioPackets++;
                continue;
            }

            finalAudio.Add(packet.Span.ToArray());
            finalAudioTimes.Add(relative);
        }

        var leadIn = finalAudioTimes.Count > 0 ? finalAudioTimes[0] : 0.0;
        Console.WriteLine($"Export: t0 = video keyframe at {t0:F3}s; dropped {droppedAudioPackets} " +
            $"audio packets recorded before it; first surviving audio at {leadIn * 1000:F1} ms");

        if (leadIn > 0.0005 && finalAudio.Count > 0)
        {
            // A zeroed payload is NOT silence: it is invalid AAC ("Invalid data found when processing
            // input"), and strict players mute the whole track over it. This is the canonical silent
            // stereo AAC-LC raw block (what ffmpeg's encoder emits for digital silence); the first
            // frame's header still supplies the sample rate and channel count.
            const int headerLength = 7;
            byte[] silentPayload = [0x21, 0x10, 0x04, 0x60, 0x8C, 0x1C];
            var silentFrame = new byte[headerLength + silentPayload.Length];
            finalAudio[0].AsSpan(0, headerLength).CopyTo(silentFrame);
            silentPayload.CopyTo(silentFrame, headerLength);
            var secondsPerFrame = 1024.0 / Mp4Writer.AdtsSampleRate(finalAudio[0]);
            var frames = (int)Math.Ceiling(leadIn / secondsPerFrame);
            UpdateService.LogDiagnostic($"Export: padded audio head with {frames} valid silent AAC frames " +
                $"({leadIn * 1000:F0} ms, payload {Convert.ToHexString(silentPayload)}).");
            Console.WriteLine($"Export: padding audio head with {leadIn * 1000:F0} ms of silence " +
                $"({frames} AAC frames) so both tracks start at the same instant");

            for (var k = 0; k < frames; k++)
            {
                writer.AddAudioSample(silentFrame, k * secondsPerFrame);
            }
        }

        if (finalAudio.Count != finalAudioTimes.Count)
        {
            throw new InvalidOperationException(
                $"audio packet/timestamp desync: {finalAudio.Count} vs {finalAudioTimes.Count}");
        }

        for (var i = 0; i < finalAudio.Count; i++)
        {
            writer.AddAudioSample(finalAudio[i], finalAudioTimes[i]);
        }

        // The folder can be deleted, or changed in the tray, while the recorder runs.
        Directory.CreateDirectory(clipsDirectory);
        var path = ClipPath(clipsDirectory, DateTime.Now);
        try
        {
            writer.BuildToFile(path);
        }
        catch
        {
            // Without its moov, which is written last, no player opens the file.
            TryDelete(path);
            throw;
        }
        Console.WriteLine($"Export: wrote {path} ({writer.SampleCount} samples)");

        // Reported NOW, while the slice is still in scope: after this line the packets are gone and
        // there is nothing left to measure.
        var clipSeconds = ActualClipSeconds(alignment);

        // The clip bytes are on disk and nothing points at them any more, but the GC does not hand the
        // pages back to Windows on its own: the heap stays reserved and the task manager keeps showing
        // every earlier export still resident. Collecting and trimming here is what stops the working
        // set from climbing one clip's worth at a time. It costs a short pause once per export, which
        // is the right place to pay it.
        ReleaseExportMemory();

        // Only after the bytes are on disk: a beep before this point would tell the player the clip
        // is safe when it is not.
        if (config.PlaySoundNotification)
        {
            ExportNotification.PlayExportSaved(config.CustomSoundPath);
            Console.WriteLine("Export: played the confirmation sound.");
        }

        // The card says what the player actually wants to know -- how long the clip is and what it
        // cost in disk -- not a technical path they would have to go and read off a file manager.
        // The shared pipeline routes it: overlay card, toast, or nothing per the config, and the
        // text is the same on Linux. A notification is never worth failing an export that already
        // wrote its bytes, and ClipSaved already never throws.
        NotificationCenter.ClipSaved(clipSeconds, FileMegabytes(path));

        // After the file exists, not before: a quota check that ran first could delete the clip this
        // export is about to write, if the folder were already at the limit and this clip's name
        // happened to sort oldest.
        ClipsQuota.Enforce(clipsDirectory, config.MaxClipsFolderSizeGB);

        return path;
    }
}

    /// <summary>
    /// clip_yyyy-MM-dd_HH-mm-ss.mp4: an ISO-shaped stamp instead of the old HHmmssfff. The point is
    /// not readability alone -- zero-padded, widest-field-first fields mean a plain lexicographic sort
    /// (Explorer's default, and any script's sort) IS chronological order, while "93000" sorted after
    /// "101500" and a name told you nothing about which day it was.
    /// </summary>
    internal static string ClipPath(string directory, DateTime when)
    {
        var stamp = when.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture);
        var path = Path.Combine(directory, $"clip_{stamp}.mp4");

        // Two clips inside the same second used to collide and the second silently overwrote the
        // first, losing a recording the user asked for. Keep the documented name for the common case
        // and only add a suffix when that exact second is already taken.
        for (var n = 2; File.Exists(path); n++)
            path = Path.Combine(directory, $"clip_{stamp}-{n}.mp4");

        return path;
    }

    /// <summary>
    /// m:ss for the overlay card, from a whole-second count that has already been rounded to the
    /// nearest second. Minutes are NOT padded and seconds always are, so the line grows only when
    /// it has to: "0:30" reads as half a minute, "03:00" would just be wider.
    /// </summary>
    internal static string ClipStamp(int totalSeconds) =>
        $"{totalSeconds / 60}:{totalSeconds % 60:D2}";

    /// <summary>Megabytes actually on disk, so the toast reports a real size and not a bitrate guess.</summary>
    private static double FileMegabytes(string path)
    {
        try
        {
            return new FileInfo(path).Length / (1024.0 * 1024.0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The bytes are already written at this point, so a stat failure is cosmetic: report 0
            // rather than losing the notification over it.
            Console.WriteLine($"Export: could not read the clip size ({ex.GetType().Name}).");
            return 0;
        }
    }

    /// <summary>
    /// The clip's real length, as opposed to the length the caller asked for. They differ by up to a
    /// GOP: the export advances to the first keyframe at or after the requested start (see the note
    /// above), so a requested 30 s clip can be 29 s of video. The toast quoting the requested number
    /// would then disagree with the file the player is about to open, which reads as a bug in the
    /// recorder rather than as the encoder's GOP.
    ///
    /// Last sample time plus one frame interval -- a file's duration is the END of its last frame,
    /// not its start. The video track wins when it is the longer one, because audio is padded with
    /// silence to match it and never the other way round.
    /// </summary>
    private static double ActualClipSeconds(TrackAlignment alignment)
    {
        // frames / span is the measured frame rate, so a variable-frame capture reports honestly
        // instead of assuming 25 fps.
        var videoEnd = 0.0;
        if (alignment.VideoTimes.Count > 0)
        {
            var last = alignment.VideoTimes[^1];
            var frame = alignment.VideoTimes.Count > 1
                ? (alignment.VideoTimes[^1] - alignment.VideoTimes[0]) / (alignment.VideoTimes.Count - 1)
                : 1.0 / 25.0;
            videoEnd = last + (frame > 0 ? frame : 1.0 / 25.0);
        }

        // 1024/48000 is one AAC frame, the unit the audio track is written in.
        var audioEnd = alignment.AudioTimes.Count > 0
            ? alignment.AudioTimes[^1] + 1024.0 / 48000.0
            : 0.0;

        return Math.Max(videoEnd, audioEnd);
    }

    /// <summary>
    /// Runs an export from a timer or the hotkey thread, where an escaping exception would kill the
    /// process, or be logged where the player who pressed the key never looks.
    /// </summary>
    private void GuardedExport(double seconds)
    {
        try
        {
            ExportClip(seconds);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Export failed: {ex.GetType().Name}: {ex.Message}");
            CrashLog.Write($"EXPORT: {ex}");
            NotificationCenter.ClipNotSaved(ex.Message);

            // A throw can happen with a whole clip's worth of slices still referenced by the frames
            // that are unwinding right now. Without this the recorder keeps those buffers until the
            // next export, so a failed F9 is exactly when the memory spike is least welcome.
            ReleaseExportMemory();
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"Export: could not delete the unfinished {path} ({ex.Message}).");
        }
    }

    /// <summary>
    /// The video encoder, behind its interface. Everything downstream -- rings, timestamps, the
    /// aligner, the muxer -- depends on this abstraction and not on ffmpeg, which is what makes
    /// swapping the encoder a change that cannot reach the A/V alignment.
    /// </summary>
    private IVideoEncoder? encoder;
    /// <summary>True once the audio side has been wired on the first frame.</summary>
    private bool audioInitialised;
    /// <summary>True once the first frame has reached the encoder.</summary>
    private bool firstFrameEncoded;

    // Phase 4: the encoders feed these in-memory rings instead of writing files, and a clip is
    // produced by slicing them. The only thing the two share is the capture clock on each packet.
    // Since the hybrid-storage stage the rings are only the RAM HEAD: they hold the freshest
    // RamHeadSeconds, and everything they trim is handed to the DiskSpooler instead of being lost,
    // so the exportable history still spans ReplayHistorySeconds in total (RAM + disk).
    private RingBuffer? videoRing;
    private RingBuffer? audioRing;

    /// <summary>Tier 2 for each stream; created together with its ring and disposed with the run.</summary>
    private DiskSpooler? videoSpool;
    private DiskSpooler? audioSpool;
    private int videoWidth;
    private int videoHeight;

    // How much stays in RAM. 32 s is the shortest window that still serves a 30 s F8 clip with margin,
    // and every second of it is paid for twice -- once in memory and once in disk writes. At 6 Mbit/s
    // the head holds ~25 MB instead of the ~35 MB a 45 s window cost, which is most of the idle-RAM
    // difference between the two settings. The old 190 s ring was what cost 250+ MB; this is a trim,
    // not a redesign.
    private const double RamHeadSeconds = 32;

    // Phase 7 safety limits. A capture that has not produced a frame for this long is broken, and
    // exporting its ring would hand the user a plausible-looking but stale clip.
    private const double MaxCaptureStalenessSeconds = 5.0;

    // A 3-minute clip runs to a few hundred MB, and a half-written mp4 is worse than no clip.
    private const long MinFreeSpaceBytes = 300L * 1024 * 1024;

    /// <summary>
    /// The Stopwatch origin expressed in the QPC scale (100 ns units since boot). Video frames carry
    /// the compositor's SystemRelativeTime and audio packets carry WASAPI's qpcPosition, both on that
    /// scale, so subtracting this once puts every timestamp onto the shared Stopwatch.
    /// </summary>
    private double? stopwatchZeroQpcSeconds;

    /// <summary>
    /// True when this NAL unit is a picture -- the only kind that ends an access unit and consumes a
    /// capture time. Codec-dependent, and both branches live here so the timeline, the sample writer
    /// and the encoder cannot drift apart: they all mean "one picture", and for HEVC that is every
    /// type up to 31 (IRAP included), not the H.264 range 1-5.
    /// </summary>
    private static bool IsPictureNal(StoredPacket packet, bool hevc)
    {
        var nal = packet.Span;
        if (nal.Length < 2)
            return false; // too short to carry any NAL header

        return hevc ? HevcNal.IsVcl(HevcNal.Type(nal)) : (nal[0] & 0x1F) is >= 1 and <= 5;
    }

    /// <summary>
    /// Hands back everything an export allocated, on EVERY path out of it.
    ///
    /// A 3-minute export is the largest allocation the recorder makes outside the ring itself: the
    /// disk tail and the RAM head arrive as fresh arrays, the muxer holds them until mdat is written,
    /// and only then does the work become garbage. Collecting on the success path alone left the two
    /// refusal paths -- an empty slice and "no keyframe in the requested window" -- sitting on a whole
    /// clip's worth of buffers until the next export happened to run, which is exactly the kind of
    /// memory that only shows up when someone opens the task manager right after a failed F9.
    /// </summary>
    private static void ReleaseExportMemory()
    {
        PacketBufferPool.Trim();
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        TrimWorkingSet();
    }

    private void BackgroundMemoryTrim()
    {
        if (!Monitor.TryEnter(exportGate))
            return;
        try
        {
            PacketBufferPool.Trim();
            GC.Collect(1, GCCollectionMode.Optimized, blocking: false);
        }
        catch
        {
        }
        finally
        {
            Monitor.Exit(exportGate);
        }
    }

    private static double FirstOrNaN(IReadOnlyList<double> values) => values.Count > 0 ? values[0] : double.NaN;

    private double StopwatchZeroQpcSeconds =>
        stopwatchZeroQpcSeconds ??= (System.Diagnostics.Stopwatch.GetTimestamp() -
            (long)(stopwatch.Elapsed.TotalSeconds * System.Diagnostics.Stopwatch.Frequency)) / 10_000_000.0;

    // Phase 6 hotkeys and the optional timed mid-recording export (the same call, different trigger).
    private bool hotkeysEnabled;
    private double? exportAtSeconds;
    private double? exportDurationSeconds;


    /// <summary>
    /// Asks Windows to drop this process's resident pages, so the task manager stops showing memory
    /// the process is not currently using.
    /// </summary>
    /// <remarks>
    /// EmptyWorkingSet decommits the pages rather than freeing them: they are faulted back in on the
    /// next access. That makes it a reporting fix as much as a real one -- the heap is still reserved,
    /// and the pages cost a fault each time they come back. It is called once per export, after the
    /// bytes are already on disk and while the ring is refilling anyway, so there is nothing hot to
    /// fault back in. Failure is ignored on purpose: it is an optimisation, and a recorder that
    /// refuses to save a clip because the trim failed would be a worse outcome than a larger task
    /// manager number.
    /// </remarks>
    private static void TrimWorkingSet()
    {
        try
        {
            using var self = System.Diagnostics.Process.GetCurrentProcess();
            EmptyWorkingSet(self.Handle);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Export: could not trim the working set ({ex.GetType().Name}); the clip is saved regardless.");
        }
    }

    [System.Runtime.InteropServices.LibraryImport("psapi.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static partial bool EmptyWorkingSet(nint hProcess);

    private TimeSpan lastFrameTime;
    private TimeSpan lastFpsLogTime;
    private int framesSinceFpsLog;
    private int frameCount;
    private bool disposed;

    // ---- Frame limiter: at most MaxFps frames per second reach the encoder ----
    // Passthrough used to compress every delivered frame, so on a high-refresh display the NVENC
    // chip worked at the display's rate even though replay clips never need more than 60. A frame
    // arriving closer than MinFrameIntervalMs to the last ADMITTED one is dropped in
    // OnFrameArrivedCore before any GPU copy.
    private TimeSpan? lastEncodedFrameTime;

    /// <summary>
    /// The most frames per second the encoder is ever given, and the rate NVENC is told.
    /// </summary>
    /// <remarks>
    /// NVENC grants every picture bitrate / fps bits, whatever the clock says: it has no VFR rate
    /// control. A declared rate below the delivered one therefore multiplies the bitrate by
    /// delivered/declared, so the only safe number to declare is the ceiling the limiter enforces.
    /// <para>
    /// It used to be measured over the first frames after startup. Windows.Graphics.Capture delivers
    /// a frame only when the screen changes, so a start at logon, on a still desktop, measured 1 fps
    /// and kept it for the whole session: a 6 Mbit/s setting then wrote 300 Mbit/s in a 60 fps game.
    /// </para>
    /// Content slower than this comes out under the requested bitrate, with the same bits per frame.
    /// </remarks>
    private const int MaxFps = 60;

    // 4% under the nominal period (16.0 ms at 60 fps), so that jitter on a 60 Hz display does not
    // push every other frame below the limit.
    private const double MinFrameIntervalMs = 960.0 / MaxFps;

    private ScreenCapture(string outputDirectory, ClippyConfig? config = null, bool waitForDisplay = false)
    {
        this.config = config ?? ClippyConfig.Load();
        this.outputDirectory = outputDirectory;
        Directory.CreateDirectory(outputDirectory);

        // Beside the clips, not inside them, and rotated before anything writes: a user who leaves
        // Clippy running for months should not have to know what a .timing.csv is.
        logsDirectory = LogPaths.ResolveDirectory(this.config);
        Directory.CreateDirectory(logsDirectory);
        LogPaths.Rotate(logsDirectory);

        if (!GraphicsCaptureSession.IsSupported())
            throw new PlatformNotSupportedException("Windows.Graphics.Capture is unavailable on this system.");

        d3d11Device = CreateD3D11Device(out d3d11Context);
        direct3DDevice = CaptureInterop.CreateDirect3DDevice(d3d11Device);
        OpenCapture(waitForDisplay ? WaitForPrimaryMonitor() : CaptureInterop.CreateItemForPrimaryMonitor());

        // Seeded from the monitor so the very first frame is not mistaken for a resolution change
        // and does not trigger a pointless encoder restart before recording has begun.
        videoWidth = item!.Size.Width;
        videoHeight = item.Size.Height;
    }

    /// <summary>
    /// For the recorder that lives in the tray and is started at logon, when the display may still be
    /// asleep or changing for longer than one round of tries: giving up there means that nothing is
    /// recorded until somebody notices.
    /// </summary>
    private static GraphicsCaptureItem WaitForPrimaryMonitor()
    {
        for (var round = 1; ; round++)
        {
            try
            {
                var monitor = CaptureInterop.CreateItemForPrimaryMonitor();
                if (round > 1)
                    UpdateService.LogDiagnostic($"Capture: the display is there after {round} rounds of tries; recording starts.");
                return monitor;
            }
            catch (Exception ex) when (ex is InvalidOperationException or COMException)
            {
                if (round == 1)
                    UpdateService.LogDiagnostic($"Capture: no display to record yet ({ex.Message}); waiting for one.");
                Thread.Sleep(2000);
            }
        }
    }

    /// <summary>Builds the frame pool and the session for a monitor. The caller starts the session.</summary>
    private void OpenCapture(GraphicsCaptureItem target)
    {
        item = target;
        framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
            direct3DDevice,
            DirectXPixelFormat.B8G8R8A8UIntNormalized,
            FramePoolBufferCount,
            item.Size);
        session = framePool.CreateCaptureSession(item);

        // Windows draws a yellow-green border around the captured item by default, which is exactly
        // the thing a screen recorder must not add to the user's desktop. IsBorderRequired lives on
        // IGraphicsCaptureSession3, which only Windows 11 has: on Windows 10 the CsWinRT projection
        // fails with InvalidCastException rather than a COMException, so that is in the filter too --
        // without it the whole recorder dies at startup on a perfectly supported Windows 10 machine.
        //
        // The border on Windows 10 is the system's own capture indicator: it is drawn over the
        // display by DWM and is NOT part of the captured frame (verified by dumping one), so
        // recordings are clean. There is no API to disable it below Windows 11 -- the only way out
        // is capturing through DXGI Desktop Duplication instead of WGC, which costs the composited
        // cursor and brings its own failure modes, so it is not worth it for an on-screen hint.
        try
        {
            session.IsBorderRequired = false;
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or InvalidOperationException or NotSupportedException)
        {
            if (Environment.OSVersion.Version.Build < 22000)
                Console.WriteLine("Capture: Windows 10 keeps its yellow capture indicator around the screen. " +
                    "It is not in the recording -- there is no API to hide it before Windows 11.");
            else
                Console.WriteLine($"Capture: could not remove the capture border " +
                    $"({ex.GetType().Name}: {ex.Message}). A highlighted edge will show around the screen.");
        }

        framePool.FrameArrived += OnFrameArrived;
        item.Closed += OnItemClosed;
    }

    private void CloseCapture()
    {
        heldFrame?.Dispose();
        heldFrame = null;
        if (item is not null)
            item.Closed -= OnItemClosed;
        if (framePool is not null)
            framePool.FrameArrived -= OnFrameArrived;
        session?.Dispose();
        framePool?.Dispose();
        session = null;
        framePool = null;
        item = null;
    }

    public static int Run(TimeSpan? duration)
    {
        var outputDirectory = Path.Combine(Environment.CurrentDirectory, "clips");
        using var capture = new ScreenCapture(outputDirectory);
        return capture.Capture(duration);
    }

    /// <summary>Records a raw video stream: every captured frame is piped to ffmpeg.</summary>
    public static int RunVideo(TimeSpan? duration, string outputPath, string encoderName, string fpsMode = "passthrough", bool withAudio = false, bool audioCaptureOnly = false, bool hotkeys = false, double? exportAt = null, double? exportDuration = null, ClippyConfig? config = null, bool tray = false, bool updated = false)
    {
        // Without audio there is no mux, so the encoder writes a raw Annex B stream. Naming that file
        // .mp4 would be actively misleading: the bytes are correct but the extension lies.
        var videoPath = withAudio
            ? outputPath
            : Path.ChangeExtension(outputPath, ".h264");

        using var capture = new ScreenCapture(Path.GetDirectoryName(videoPath)!, config, waitForDisplay: tray && duration is null)
        {
            videoPath = videoPath,
            videoEncoder = encoderName,
            fpsMode = fpsMode,
            withAudio = withAudio,
            audioCaptureOnly = audioCaptureOnly,
            hotkeysEnabled = hotkeys,
            exportAtSeconds = exportAt,
            exportDurationSeconds = exportDuration,
            followsConfigFolder = tray && duration is null,
        };

        // The tray owns the process lifetime: "Exit" has to run the same teardown as Ctrl+C, or
        // stopping from the menu would leave the ffmpeg pipes and the ring buffer unwritten.
        using var trayIcon = tray ? new TrayIcon(capture.Config, () => capture.ClipsDirectory, capture.RequestStop) : null;
        trayIcon?.Start();

        // The shared notification pipeline takes over the "where does a payload land" question:
        // the presenter owns one overlay card (or falls back to the tray balloon) for everything
        // the run announces -- saved clips, update checks, download progress -- so there is one
        // card in one place instead of a notification stack. The confirmation SOUND stays at the
        // export site, where the config is at hand.
        using var presenter = new WindowsNotificationPresenter(
            () => capture.Config,
            (title, message) => trayIcon?.ShowNotification(title, message));
        NotificationCenter.SetPresenter(presenter);

        if (trayIcon is not null)
        {
            capture.tray = trayIcon;

            // The Audio Device menu has to reach the live loopback, not just the config file.
            trayIcon.switchAudioDevice = capture.SwitchAudioDevice;

            if (updated)
            {
                AnnounceUpdateCompleted();
            }

            // Fire and forget, deliberately. This is a network call on the way to recording, and a
            // user whose network hangs must still get their recorder running now, not in ten seconds.
            if (config?.CheckForUpdates == true)
                _ = Task.Run(() => trayIcon.RunUpdateCheck(userInitiated: false));
        }

        return capture.Capture(duration);
    }

    private int Capture(TimeSpan? duration)
    {
        Console.WriteLine($"Capture output: {outputDirectory}");
        Console.WriteLine("Waiting for frames from Windows.Graphics.Capture.");

        ConsoleCancelEventHandler cancelHandler = (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            Stop("Ctrl+C received");
        };
        Console.CancelKeyPress += cancelHandler;

        if (videoPath is not null)
        {
            Console.WriteLine($"Recording [{videoEncoder}] into a hybrid ring: {RamHeadSeconds:F0}s RAM head + " +
                              $"disk spool up to {DiskSpooler.ReplayHistorySeconds(config):F0}s total.");
            Console.WriteLine("Nothing is written until an export happens (F8 saves 30 s, F9 saves 3 min).");
        }

        // Declared outside the try so the teardown in the finally can still change the answer: a
        // shutdown that failed must not report success to whatever started this run.
        var exitCode = 0;

        try
        {
        // The video encoder is built HERE, before the capture session starts, and the ordering is the
        // point rather than a detail. Built from inside the first frame callback it answered
        // MF_E_UNSUPPORTED_D3D_TYPE to every ProcessInput, while the identical code succeeds when a
        // capture session is already live -- which points at what starting the session does to the
        // process before the encoder exists. The resolution is known from item.Size, so nothing here is
        // a guess and nothing has to wait for a frame.
        if (videoPath is not null && encoder is null)
        {
            // Tier 2 first: the ring needs its eviction sink at construction time, because the very
            // first trim can happen on the first Push after the head fills.
            //
            // The spool's limit is a DISK SPAN, not the total history: its cutoff runs on evicted
            // packet time, which already sits RamHeadSeconds behind the wall clock (the RAM head
            // holds everything newer). 145 s of disk + 45 s of RAM = the same 190 s total replay
            // depth the old all-RAM ring had, give or take one 45 s segment of granularity.
            videoSpool = new DiskSpooler("video", () => DiskSpooler.ReplayHistorySeconds(config) - RamHeadSeconds);
            audioSpool = new DiskSpooler("audio", () => DiskSpooler.ReplayHistorySeconds(config) - RamHeadSeconds);
            videoRing = new RingBuffer(RamHeadSeconds, isVideo: true) { OnEvicted = videoSpool.Evict };
            audioRing = new RingBuffer(RamHeadSeconds, isVideo: false) { OnEvicted = audioSpool.Evict };

            encoder = StartVideoEncoder(
                withAudio ? Path.ChangeExtension(videoPath, ".video.h264") : videoPath,
                videoWidth,
                videoHeight,
                videoEncoder ?? config.VideoEncoder,
                stopwatch,
                fpsMode,
                logsDirectory);
            encoder.StartDrain(videoRing);

            Console.WriteLine($"Encoding {videoWidth}x{videoHeight} into ring, " +
                (withAudio ? "with audio" : "no audio") + $" (RAM {RamHeadSeconds:F0}s, disk to {DiskSpooler.ReplayHistorySeconds(config):F0}s), " +
                $"codec {(config.UseHevc ? "HEVC" : "H.264")}");
        }

            session!.StartCapture();
            using var healthTimer = new Timer(_ => CheckCaptureHealth(), null, HealthCheckInterval, HealthCheckInterval);
            using var timer = duration is { } timeout
                ? new Timer(_ => Stop($"capture duration {timeout.TotalSeconds:F0}s elapsed"), null, timeout, Timeout.InfiniteTimeSpan)
                : null;

            // The timer callback is a thread-pool thread: an exception thrown out of one of these is
            // unhandled and ends the process, exactly as it would in the frame callback. Guarded
            // here rather than inside ExportClip, which returns null for its own expected refusals
            // and should not have to know who called it.
            using var midExport = exportAtSeconds is { } at
                ? new Timer(_ => GuardedExport(exportDurationSeconds ?? 10), null, TimeSpan.FromSeconds(at), Timeout.InfiniteTimeSpan)
                : null;
            using var memoryTrimTimer = new Timer(_ => BackgroundMemoryTrim(), null, TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(2));

            // Phase 6: the low-level keyboard hook only records the key and signals an event; a
            // dedicated worker thread performs the export. Not a pool thread -- an export takes
            // seconds, and the pool is shared with everything else in the process.
            HotkeyService? hotkeys = null;
            if (hotkeysEnabled)
            {
                hotkeys = new HotkeyService(GuardedExport, config);
                hotkeys.Start();
                Console.WriteLine($"Hotkeys: {config.ShortClipHotkey} saves {config.ShortClipSeconds:F0} s, " +
                                    $"{config.LongClipHotkey} saves {config.LongClipSeconds:F0} s.");

                // Lets the tray menu rebind without a restart, the one setting that can.
                if (tray is not null)
                    tray.rebindHotkeys = hotkeys.Rebind;
            }

            stopped.Wait();
            Console.WriteLine($"Capture stopped after {frameCount} frames.");

            // Phase 4: the file is produced by slicing the rings, not by the encoders. Let the drains
            // hand over what ffmpeg already emitted, then export whatever the rings still hold.
            encoder?.WaitForDrain(TimeSpan.FromSeconds(3));
            audioEncoder?.WaitForDrain(TimeSpan.FromSeconds(3));
            audioEncoder?.PrintSampleAccounting();

            // No automatic export on the way out. In tray mode `duration` is null, and that path used
            // to slice ten seconds out of the ring every time the process ended -- quitting from the
            // tray, closing the window or cancelling Ctrl+C all produced a file nobody asked for,
            // silently overwriting nothing and quietly filling the disk.
            //
            // With an explicit --record N the file IS the point of the run, so that mode still writes.
            // Everything else is a hotkey or an --export-at, both of which are deliberate.
            if (duration is { } requested)
            {
                ExportClip(requested.TotalSeconds);
            }
            else
            {
                Console.WriteLine("Exiting without saving a clip. Press your hotkey to save one.");
            }

            exitCode = 0;
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;

            // A shutdown must never throw. This block runs from a finally, so an exception escaping it
            // took the whole process down with a stack trace -- ffmpeg exiting because the encoder
            // refused the stream, the disk filling up, a driver reset, all of which end here in
            // encoder.Dispose() -- instead of saying what went wrong.
            try
            {
                // Stop the callback first: once the session is disposed no new frame can be delivered,
                // so taking the lock afterwards is bounded instead of racing an in-flight Write.
                if (framePool is { } pool)
                    pool.FrameArrived -= OnFrameArrived;

                // Tear down INSIDE the same lock OnFrameArrived uses. Doing it outside let Dispose race a
                // concurrent Write -- closing stdin while another thread writes to it -- which is exactly
                // the kind of timing-dependent fault that makes a run pass or hang at random.
                lock (sync)
                {
                    disposed = true;

                    // Audio first: it feeds the audio ffmpeg's stdin, which must close before it exits.
                    audio?.Dispose();
                    audio = null;
                    audioEncoder?.Dispose();
                    audioEncoder = null;

                    // Close ffmpeg's stdin after the last frame so it finalises the mp4 container.
                    encoder?.Dispose();
                    encoder = null;
                }

                // The final export (in the try above) has already read both tiers; now the disk tail
                // can close its files. Spoolers go last on purpose: an export still in flight on the
                // hotkey thread must find them usable for as long as the encoders could still push.
                videoSpool?.Dispose();
                videoSpool = null;
                audioSpool?.Dispose();
                audioSpool = null;

                if (withAudio && videoOnlyPath is not null && audioOnlyPath is not null)
                    MuxVideoAndAudio(videoOnlyPath, audioOnlyPath, videoPath!);
                else if (audioCaptureOnly)
                    Console.WriteLine($"Bisection run: {discardedAudioBuffers} WASAPI buffers received and discarded; no mux.");
            }
            catch (Exception ex)
            {
                exitCode = 1;
                Console.WriteLine($"Shutdown: {ex.GetType().Name}: {ex.Message}");
                Console.WriteLine("Shutdown: anything recorded before this point is still in the clips folder.");
                CrashLog.Write($"SHUTDOWN: {ex}");
            }
        }

        return exitCode;
    }

    /// <summary>
    /// Combines the two recordings into the final file.
    ///
    /// No -itsoffset: both ffmpeg processes stamped their packets with the same system clock
    /// (-use_wallclock_as_timestamps) starting at the same instant, so both files already share one
    /// zero. An offset here would paper over a real misalignment instead of measuring it, so the
    /// start_time of each input is compared instead and reported.
    ///
    /// Since phase 4 the clip is built by slicing the rings, and neither encoder writes a file, so this
    /// whole path is normally reached with nothing to mux. It still has to be SAFE when that happens:
    /// the first version threw an unhandled InvalidOperationException out of ffmpeg's "No such file",
    /// which crashed the recorder during shutdown -- after the recording was already complete. A
    /// missing input is a normal outcome here, not an error worth taking the process down for.
    /// </summary>
    private void MuxVideoAndAudio(string videoInput, string audioInput, string output)
    {
        if (!File.Exists(videoInput) || !File.Exists(audioInput))
        {
            var missing = !File.Exists(videoInput)
                ? Path.GetFileName(videoInput)
                : Path.GetFileName(audioInput);
            Console.WriteLine($"Mux skipped: {missing} was not produced; the clip is written from the rings.");
            return;
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = "ffmpeg",
            UseShellExecute = false,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var argument in new[]
        {
            "-hide_banner", "-loglevel", "error", "-y",
            "-i", videoInput,
            "-i", audioInput,
            // -c copy: both streams are already encoded, and re-encoding here would add delay.
            // -shortest: without it a long silent tail would pad the file.
            "-map", "0:v:0", "-map", "1:a:0",
            "-c", "copy", "-shortest",
            "-movflags", "+faststart",
            output,
        })
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start ffmpeg for muxing.");
        var stderr = process.StandardError.ReadToEnd();
        if (!process.WaitForExit(120_000))
        {
            process.Kill(entireProcessTree: true);
            throw new InvalidOperationException("Mux ffmpeg did not exit within 120s and was killed.");
        }

        if (process.ExitCode != 0)
            throw new InvalidOperationException($"Mux ffmpeg exited with {process.ExitCode}: {stderr.Trim()}");

        // Report the two start times so A/V alignment is a measured number, not an assumption.
        var starts = new[] { videoInput, audioInput }
            .Select(path => $"{(Path.GetFileNameWithoutExtension(path))}={ReadStartSeconds(path):F4}s")
            .ToArray();
        Console.WriteLine($"Muxed -> {output} (stream start times: {string.Join(", ", starts)})");
    }

    private static double ReadStartSeconds(string path)
    {
        var probe = new ProcessStartInfo
        {
            FileName = "ffprobe",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var argument in new[]
        {
            "-v", "error",
            "-show_entries", "format=start_time",
            "-of", "csv=p=0",
            path,
        })
        {
            probe.ArgumentList.Add(argument);
        }

        using var process = Process.Start(probe)!;
        var text = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return double.TryParse(text.Trim(), System.Globalization.CultureInfo.InvariantCulture, out var value)
            ? value
            : double.NaN;
    }

    private void OnFrameArrived(Direct3D11CaptureFramePool sender, object _)
    {
        // This runs on a WinRT-dispatched thread the CLR does not own, and an unhandled exception
        // there takes the WHOLE process down with no message and no exit code worth reading. That is
        // what "it recorded for a while and then simply vanished" looked like: one COM failure inside
        // TryGetNextFrame -- routine when a monitor is reconfigured or a session is locked -- and
        // the process was gone before any of the orderly teardown in Capture could run.
        try
        {
            OnFrameArrivedCore(sender);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[wgc] frame callback threw ({ex.GetType().Name}: {ex.Message}). " +
                "Skipping this frame; recording continues.");
        }
    }

    private void OnFrameArrivedCore(Direct3D11CaptureFramePool sender)
    {
        lock (sync)
        {
            if (disposed)
                return;

            var frame = sender.TryGetNextFrame();
            if (frame is null)
                return;

            // From here on the frame belongs to heldFrame, on every way out of this method. That covers
            // the ones the limiter skips: the last of a burst is what stays on the screen.
            HoldFrame(frame);

            if (frame.ContentSize.Width != videoWidth || frame.ContentSize.Height != videoHeight)
            {
                var size = frame.ContentSize;
                HoldFrame(null);
                sender.Recreate(
                    direct3DDevice,
                    DirectXPixelFormat.B8G8R8A8UIntNormalized,
                    FramePoolBufferCount,
                    size);

                // An avc1 track has one resolution for its whole life, so frames of two different
                // sizes can never share one MP4. The old ring is dropped rather than trimmed, and
                // the encoder is restarted with the new -video_size, or ffmpeg would keep writing
                // the old geometry and every frame after this one would be mis-scaled.
                RestartVideoPipeline(size.Width, size.Height);
                Console.WriteLine($"[wgc] Resolution changed to {size.Width}x" +
                    $"{size.Height}. Video ring reset, encoder restarted.");
                return;
            }

            var currentFrame = ++frameCount;
            LogFrameTiming();

            // Frame limiter: nothing closer than MinFrameIntervalMs (16.0 ms ~ 60 fps) to the last
            // admitted frame goes any further -- no GPU copy, no encode.
            if (videoPath is not null)
            {
                var now = stopwatch.Elapsed;
                if (lastEncodedFrameTime is { } last && (now - last).TotalMilliseconds < MinFrameIntervalMs)
                    return;
                lastEncodedFrameTime = now;
            }

            // A dead encoder stops the recorder. Without this the only symptom was one
            // "[wgc] frame callback threw" line per frame -- hundreds of them a second -- while the
            // process kept "recording" into a pipe nobody was reading, and the real reason surfaced
            // much later as an unhandled exception out of Dispose.
            if (encoder is FfmpegVideoEncoder { Failed: true })
            {
                Stop("the video encoder stopped");
                return;
            }

            if (videoPath is not null)
            {
                // The video origin on the shared Stopwatch, taken before anything else in this frame.
                // AudioCapture needs it at construction to prepend the right amount of silence, and the
                // GPU copy below costs milliseconds that would otherwise land in the measured gap.
                // A flag, NOT currentFrame == 1: any early return above that drops frame 1 would keep
                // audio.Start() below from ever being called -- silent clips.
                var isFirstFrame = !firstFrameEncoded;
                firstFrameEncoded = true;
                if (isFirstFrame)
                    videoStartSeconds = stopwatch.Elapsed.TotalSeconds;

                // Hand the frame over the way this encoder can take it.
                //
                // This used to read every frame back to system memory unconditionally, on the comment
                // that Windows.Graphics.Capture and the hardware encoder "cannot share a device". That
                // does not hold here: this class creates one D3D11 device and hands the very same one
                // to both the capture and the encoder, so a frame-pool texture is already on the
                // encoder's device and no copy between devices is involved. The direct NVENC path
                // therefore hands the texture to the encoder as it is, in EncodeFrame. Every other
                // encoder still gets BGRA, because the ffmpeg and media-foundation encoders take CPU
                // pixels and that has not changed.
                if (!audioInitialised)
                {
                    // The video encoder is already running: it was built before StartCapture, which is
                    // the whole point of the move. Only the audio side is left, and it still waits for
                    // the first frame because videoStartSeconds is stamped there and AudioCapture needs it.
                    audioInitialised = true;

                    if (withAudio)
                    {
                        videoOnlyPath = Path.ChangeExtension(videoPath, ".video.h264");
                        if (audioCaptureOnly)
                        {
                            audio = new AudioCapture(stopwatch, videoStartSeconds, config.AudioDevice);
                            audio.Sink = (buffer, qpc) => Interlocked.Increment(ref discardedAudioBuffers);
                            audioEncoder = null;
                            audioOnlyPath = null;
                            Console.WriteLine($"Audio: capture-only [{audio.Format}], buffers will be discarded");
                        }
                        else
                        {
                            audioOnlyPath = Path.ChangeExtension(videoPath, ".audio.aac");
                            audio = new AudioCapture(stopwatch, videoStartSeconds, config.AudioDevice);
                            ArgumentNullException.ThrowIfNull(audioRing);
                            audioEncoder = StartAudioEncoder(config, audio, audioOnlyPath, stopwatch, audioRing, masterZeroSeconds, logsDirectory);
                            audio.Sink = (buffer, qpc) => audioEncoder!.Write(buffer, qpc);
                            audioEncoder.WaitForReady(TimeSpan.FromSeconds(15));
                            audioEncoder.StartDrain(audioRing);
                            Console.WriteLine($"Audio: system loopback [{audio.Format}]");
                        }
                    }
                }

                // SystemRelativeTime is Windows' own capture timestamp: the same clock ffmpeg reads
                // -use_wallclock_as_timestamps against, so it is the reference for PTS verification.

                // Startup cross-check: the compositor's own QPC for the first video frame, against
                // the first audio packet's QPC. Their difference is the whole A/V offset, measured
                // directly on the hardware clock, with no alignment or muxer in the way.
                if (isFirstFrame)
                {
                    Console.WriteLine($"[start] first VIDEO frame: sysRelTicks={frame.SystemRelativeTime.Ticks} " +
                        $"qpc={(frame.SystemRelativeTime.Ticks / 1e7):F6} " +
                        $"arrivalStopwatch={stopwatch.Elapsed.TotalSeconds:F3} " +
                        $"arrivalQpc={(System.Diagnostics.Stopwatch.GetTimestamp() / 1e7):F6} " +
                        $"stopwatchZeroQpc={StopwatchZeroQpcSeconds:F6}");
                }

                // Enqueue before Write so the queue order is exactly the byte order into ffmpeg.
                //
                // The time is the frame's OWN SystemRelativeTime -- the QPC at which the compositor
                // rendered it -- not the moment OnFrameArrived runs. Taking the arrival time stamps
                // every frame later than it really appeared, by however long the event dispatch and
                // the GPU copy took, and that lands directly on the A/V offset. SystemRelativeTime is
                // 100 ns units from boot, the same 10 MHz scale as the audio's qpcPosition, so the
                // stopwatch origin is subtracted once and both tracks share one hardware clock.
                if (encoder is null)
                    return;

                var frameQpcSeconds = frame.SystemRelativeTime.Ticks / (double)System.Diagnostics.Stopwatch.Frequency;
                EncodeFrame(encoder, frame, frameQpcSeconds - masterZeroSeconds, frame.SystemRelativeTime.TotalMilliseconds);

                // The first write is what lets ffmpeg finish probing and open its input; only then is
                // it meaningful to wait for readiness. Both processes are confirmed up before any
                // further frames go in, so neither can miss early data.
                if (isFirstFrame)
                {
                    encoder.WaitForReady(TimeSpan.FromSeconds(15));
                    if (audio is not null)
                    {
                        audio.Start();
                        Console.WriteLine("Both encoders are reading; recording.");
                        UpdateService.LogDiagnostic(
                            $"Audio: WASAPI started on the first encoded frame (capture frame #{currentFrame}).");
                    }
                }

                return;
            }

            if (currentFrame % FrameSaveInterval != 0)
                return;

            using var texture = CaptureInterop.GetTexture(frame.Surface);
            var fileName = Path.Combine(logsDirectory, $"frame-{currentFrame:D6}-{DateTime.Now:yyyyMMdd-HHmmssfff}.png");
            SavePng(texture, fileName);
            Console.WriteLine($"Saved {Path.GetFileName(fileName)}.");
        }
    }

    /// <summary>
    /// The capture item died. WGC raises this when the captured display goes away, and it says nothing
    /// about whether recording should end. CheckCaptureHealth opens a new one.
    ///
    /// It used to call Stop, which unwound Capture, exported, and exited the process. For a tray
    /// recorder whose whole job is to sit in the background, an unrelated monitor hiccup silently
    /// ending the session -- with no window left to report it in -- is the wrong answer, and it is
    /// indistinguishable to the user from a crash. The user still quits from the tray, deliberately.
    /// </summary>
    private void OnItemClosed(GraphicsCaptureItem _, object __)
    {
        Console.WriteLine("[wgc] the capture item was closed (display reconfigured or unplugged). " +
            "Recording state is kept; capture restarts as soon as there is a display.");
        captureLost = true;
    }

    private static readonly TimeSpan HealthCheckInterval = TimeSpan.FromSeconds(0.5);

    /// <summary>
    /// How long the screen may stay still before its last picture is encoded again. Just under a
    /// second, so that every second health check does it.
    /// </summary>
    private const double KeepAliveSeconds = 0.9;

    /// <summary>One bad picture is noise; a second of them in a row is a dead encoder session.</summary>
    private const int MaxEncodeFailures = 60;

    private const double MaxRecoveryDelaySeconds = 10;

    /// <summary>
    /// How often recovery insists on the direct encoder before it takes the ffmpeg fallback. A driver
    /// that is still installing itself refuses NVENC for a while, and the fallback would then last
    /// until the next restart.
    /// </summary>
    private const int DirectEncoderAttempts = 6;

    /// <summary>Set by WGC's own thread without the lock, hence volatile.</summary>
    private volatile bool captureLost;
    private bool deviceLost;
    private int encodeFailures;
    private int recoveryAttempts;
    private double nextRecoverySeconds;
    private int healthCheckRunning;

    /// <summary>The newest picture of the screen, kept so that a still one can be encoded again.</summary>
    private Direct3D11CaptureFrame? heldFrame;
    private double lastEncodeSeconds;
    private double lastCaptureSeconds = double.NegativeInfinity;

    private void HoldFrame(Direct3D11CaptureFrame? frame)
    {
        heldFrame?.Dispose();
        heldFrame = frame;
    }

    /// <summary>Gives one picture to the encoder, in the form that encoder takes. The caller holds sync.</summary>
    private void EncodeFrame(IVideoEncoder target, Direct3D11CaptureFrame frame, double captureSeconds, double systemTimeMs)
    {
        // The compositor stamps a frame before it is delivered, so one that was on its way while the
        // keep-alive ran is older than the keep-alive. Sample times in a clip may only go forward.
        captureSeconds = Math.Max(captureSeconds, lastCaptureSeconds + 0.001);
        lastCaptureSeconds = captureSeconds;
        lastEncodeSeconds = stopwatch.Elapsed.TotalSeconds;

        // The texture is opened here and released immediately after: the encoder reads it where it
        // lives, and heldFrame is what keeps the surface from being recycled.
        using var texture = CaptureInterop.GetTexture(frame.Surface);
        if (target is NvencDirectVideoEncoder direct)
        {
            target.EnqueueCaptureTime(captureSeconds);
            encodeFailures = direct.PushTexture(texture) ? 0 : encodeFailures + 1;
            return;
        }

        var pixels = CopyTextureToCpu(texture, out var width, out var height);
        videoWidth = width;
        videoHeight = height;
        target.EnqueueCaptureTime(captureSeconds);
        target.Write(pixels, systemTimeMs);
    }

    /// <summary>
    /// Twice a second: encodes the held picture again when the screen is still, and rebuilds what a
    /// lost display or a driver reset took away.
    /// </summary>
    /// <remarks>
    /// Windows.Graphics.Capture delivers nothing while nothing changes on the screen. Without the
    /// repeated picture a still screen looks exactly like a dead pipeline, and a hotkey pressed on one
    /// was refused as FROZEN.
    /// </remarks>
    private void CheckCaptureHealth()
    {
        if (Interlocked.Exchange(ref healthCheckRunning, 1) != 0)
            return; // the previous check is still waiting for a display

        try
        {
            lock (sync)
            {
                if (disposed || stopped.IsSet)
                    return;

                if (!deviceLost && (encodeFailures >= MaxEncodeFailures || d3d11Device.DeviceRemovedReason.Failure))
                {
                    UpdateService.LogDiagnostic("Capture: the graphics device or the encoder session is lost " +
                        $"(reason 0x{d3d11Device.DeviceRemovedReason.Code:X8}, {encodeFailures} failed pictures in a row); rebuilding.");
                    deviceLost = true;
                    captureLost = true;
                }

                if (!captureLost)
                {
                    KeepAlive();
                    return;
                }

                if (stopwatch.Elapsed.TotalSeconds < nextRecoverySeconds)
                    return;
                CloseCapture();
            }

            // Outside the lock: this sleeps between its own tries while the display settles.
            var target = CaptureInterop.CreateItemForPrimaryMonitor();
            lock (sync)
            {
                if (disposed || stopped.IsSet)
                    return;
                RestoreCapture(target);
            }
        }
        catch (Exception ex)
        {
            recoveryAttempts++;
            var delay = Math.Min(MaxRecoveryDelaySeconds, Math.Pow(2, recoveryAttempts - 1));
            nextRecoverySeconds = stopwatch.Elapsed.TotalSeconds + delay;

            // A laptop can sit without a display for days; one line says it as well as thousands.
            if (recoveryAttempts == 1)
                UpdateService.LogDiagnostic($"Capture: not running ({ex.GetType().Name}: {ex.Message}); trying again until it is.");
            Console.WriteLine($"[wgc] recovery attempt {recoveryAttempts} failed ({ex.Message}); next in {delay:F0} s.");
        }
        finally
        {
            Volatile.Write(ref healthCheckRunning, 0);
        }
    }

    private void KeepAlive()
    {
        if (encoder is not { } target || heldFrame is not { } frame || !firstFrameEncoded)
            return;
        if (stopwatch.Elapsed.TotalSeconds - lastEncodeSeconds < KeepAliveSeconds)
            return;

        // The same rule as in the frame callback: a recorder whose ffmpeg is gone stops and says so.
        if (target is FfmpegVideoEncoder { Failed: true })
        {
            Stop("the video encoder stopped");
            return;
        }

        var now = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
        EncodeFrame(target, frame, now - masterZeroSeconds, now * 1000);
    }

    /// <summary>
    /// Points the recorder at a fresh capture item, on a fresh device when the old one is gone. The
    /// caller holds sync. The audio keeps running and keeps its history through all of this.
    /// </summary>
    private void RestoreCapture(GraphicsCaptureItem target)
    {
        if (deviceLost)
        {
            var newDevice = CreateD3D11Device(out var newContext);
            var (oldDevice, oldContext, oldDirect3D) = (d3d11Device, d3d11Context, direct3DDevice);
            d3d11Device = newDevice;
            d3d11Context = newContext;
            direct3DDevice = CaptureInterop.CreateDirect3DDevice(newDevice);
            oldDirect3D.Dispose();
            oldContext.Dispose();
            oldDevice.Dispose();

            if (encoder is NvencDirectVideoEncoder && recoveryAttempts < DirectEncoderAttempts)
            {
                using var probe = TryCreateNvencDirect(target.Size.Width, target.Size.Height);
                if (probe is null)
                    throw new InvalidOperationException("NVENC is not available yet");
            }

            // Drops the history with it: the packets belong to the parameter sets of the old session.
            RestartVideoPipeline(target.Size.Width, target.Size.Height);
        }

        OpenCapture(target);
        session!.StartCapture();
        captureLost = false;
        deviceLost = false;
        encodeFailures = 0;
        recoveryAttempts = 0;
        nextRecoverySeconds = 0;
        UpdateService.LogDiagnostic($"Capture: running again at {target.Size.Width}x{target.Size.Height}.");
    }

    private void LogFrameTiming()
    {
        var now = stopwatch.Elapsed;
        if (lastFrameTime != TimeSpan.Zero)
        {
            var interval = now - lastFrameTime;
            framesSinceFpsLog++;

            var elapsedSinceLog = now - lastFpsLogTime;
            if (elapsedSinceLog >= TimeSpan.FromSeconds(1))
            {
                Console.WriteLine($"Capture FPS: {framesSinceFpsLog / elapsedSinceLog.TotalSeconds:F1}; last interval: {interval.TotalMilliseconds:F1} ms.");
                framesSinceFpsLog = 0;
                lastFpsLogTime = now;
            }
        }

        lastFrameTime = now;
    }

    /// <summary>
    /// Asks the capture to finish and tear down. Public because the tray's Exit item calls it from
    /// its own message-pump thread, and it must go through the same path as Ctrl+C so the ffmpeg
    /// pipes are drained and the ring's contents are not thrown away.
    /// </summary>
    public void RequestStop() => Stop("exit requested from the tray menu");

    private void Stop(string reason)
    {
        if (stopped.IsSet)
            return;

        Console.WriteLine($"Stopping capture: {reason}.");
        stopped.Set();
    }

    /// <summary>
    /// Phase 7 scenario A: the display changed resolution, so the video track has to start over.
    ///
    /// Only the video pipeline is rebuilt. The audio capture and its ring are untouched, because
    /// audio is resolution-independent -- tearing those down would drop sound that is still valid
    /// and would re-run the WASAPI start-up, which is exactly where the A/V offset comes from.
    ///
    /// Called with the capture lock already held, like the rest of OnFrameArrived.
    /// </summary>
    private void RestartVideoPipeline(int newWidth, int newHeight)
    {
        var ring = videoRing;

        if (ring is not null)
        {
            // The old encoder is stopped and its process reaped BEFORE the ring is cleared: the
            // drain thread reads from that ring, so clearing it under a live reader would race.
            encoder?.Dispose();
            encoder = null;

            // The disk tail holds the same old-resolution packets the ring does, and it survives
            // ring.Clear() -- so it has to be dropped explicitly, for the same reason: a clip muxed
            // with the new SPS/PPS cannot contain frames encoded at the old size.
            videoSpool?.Reset(ring.NewestSeconds);
            ring.Clear();
        }

        videoWidth = newWidth;
        videoHeight = newHeight;

        // No check for a previous encoder: when the last restart threw there is none, and giving up
        // here would leave the recorder running without video for good.
        if (videoPath is null || ring is null)
            return;

        encoder = StartVideoEncoder(
            videoOnlyPath ?? videoPath,
            newWidth,
            newHeight,
            videoEncoder ?? config.VideoEncoder,
            stopwatch,
            fpsMode,
            logsDirectory);
        encoder.StartDrain(ring);
    }

    /// <summary>
    /// Starts whichever video encoder was asked for, falling back to ffmpeg if it cannot run.
    ///
    /// The fallback is not a nicety. Direct NVENC needs an NVIDIA GPU and its driver, and a machine
    /// without them -- an older laptop, a VM, a driver that has not been installed yet -- is a normal
    /// thing to run Clippy on. Refusing to record there would be a worse failure than recording through
    /// the slower path, so the choice degrades and says so: "media_foundation" silently producing an
    /// ffmpeg-encoded clip is exactly the kind of surprise that costs an afternoon.
    /// </summary>
    private IVideoEncoder StartVideoEncoder(
        string path, int width, int height, string? preferred,
        Stopwatch clock, string fpsMode, string? logs)
    {
        var wanted = preferred ?? config.VideoEncoder;

        // The direct NVENC path, and the one that removes the ffmpeg process entirely. It is the
        // default, and it is also what the media-foundation preference now resolves to, since both
        // mean "no ffmpeg process".
        var wantDirect = string.Equals(wanted, "nvenc_direct", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(wanted, "media_foundation", StringComparison.OrdinalIgnoreCase);

        if (wantDirect)
        {
            var direct = TryCreateNvencDirect(width, height);
            if (direct is not null)
                return direct;

            // The fallback name has to be replaced here rather than left to fall through. "nvenc_direct"
            // is a Clippy-level preference and not an ffmpeg encoder, so handing it to ffmpeg below
            // would produce a confusing "unknown encoder" further down instead of this one clear line.
            // Recording continues either way: an instant replay that captures nothing is worse than one
            // that spends a process on it.
            Console.WriteLine("Video encoder: direct NVENC is unavailable on this machine " +
                              "(needs an NVIDIA GPU and clippy_nvenc.dll).");

            // Both preferences are rewritten. "media_foundation" asked for no ffmpeg process as well, and
            // without NVENC nothing in-process is left that encodes video.
            Console.WriteLine("Video encoder: using ffmpeg with h264_nvenc instead -- recording will " +
                              "work, but frames pass through system memory and a helper process starts.");
            wanted = "h264_nvenc";
        }

        return FfmpegVideoEncoder.StartWithFallback(
            path, width, height, wanted, config.VideoBitrateMbps, clock, fpsMode, logs);
    }

    /// <summary>
    /// Opens the direct NVENC session on the capture's own D3D11 device, or returns null.
    /// </summary>
    /// <remarks>
    /// The device is not interchangeable: Windows.Graphics.Capture and the encoder are given the same
    /// <see cref="d3d11Device"/>, so a texture from the frame pool can go to NVENC where it already
    /// lives. D3D11 cannot copy between two devices, so a session opened on any other one would
    /// quietly put every frame back through system memory and undo the point of the class.
    /// </remarks>
    private IVideoEncoder? TryCreateNvencDirect(int width, int height) =>
        NvencDirectVideoEncoder.TryCreate(
            d3d11Device, width, height, MaxFps, config.VideoBitrateMbps * 1_000_000, config.UseHevc);

    /// <summary>Stages a GPU texture into system RAM as tightly packed BGRA rows.</summary>
    private byte[] CopyTextureToCpu(ID3D11Texture2D texture, out int width, out int height)
    {
        var description = texture.Description;
        var stagingDescription = description;
        stagingDescription.Usage = ResourceUsage.Staging;
        stagingDescription.BindFlags = BindFlags.None;
        stagingDescription.CPUAccessFlags = CpuAccessFlags.Read;
        stagingDescription.MiscFlags = ResourceOptionFlags.None;

        using var stagingTexture = d3d11Device.CreateTexture2D(stagingDescription);
        d3d11Context.CopyResource(stagingTexture, texture);

        var mapped = d3d11Context.Map(stagingTexture, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            width = checked((int)description.Width);
            height = checked((int)description.Height);
            var rowLength = checked(width * 4);
            var pixels = new byte[checked(rowLength * height)];
            for (var row = 0; row < height; row++)
            {
                Marshal.Copy(
                    IntPtr.Add(mapped.DataPointer, checked(row * (int)mapped.RowPitch)),
                    pixels,
                    row * rowLength,
                    rowLength);
            }

            return pixels;
        }
        finally
        {
            d3d11Context.Unmap(stagingTexture, 0);
        }
    }

    private void SavePng(ID3D11Texture2D texture, string path)
    {
        var pixels = CopyTextureToCpu(texture, out var width, out var height);
        PngWriter.Write(path, width, height, pixels);
    }

    public void Dispose()
    {
        lock (sync)
        {
            if (disposed)
                return;

            disposed = true;
            encoder?.Dispose();
            encoder = null;
            CloseCapture();
            direct3DDevice.Dispose();
            d3d11Context.Dispose();
            d3d11Device.Dispose();
            stopped.Dispose();
        }
    }

    private static ID3D11Device CreateD3D11Device(out ID3D11DeviceContext context)
    {
        var result = D3D11.D3D11CreateDevice(
            IntPtr.Zero,
            DriverType.Hardware,
            DeviceCreationFlags.BgraSupport,
            new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0 },
            out var device,
            out _,
            out context);

        if (result.Failure)
            throw new InvalidOperationException($"D3D11CreateDevice failed: {result.Description}");

        return device;
    }

    /// <summary>
    /// Builds the audio encoder the config asked for, falling back to ffmpeg if the MFT path cannot be
    /// set up here.
    ///
    /// The fallback is automatic and loud on purpose. A machine without a usable AAC MFT still has to
    /// record audio, and a recorder that silently captured nothing would be discovered much later --
    /// when a clip had no sound. Saying "fell back" once at startup is the whole difference.
    /// </summary>
    private static IAudioEncoder StartAudioEncoder(
        ClippyConfig config,
        AudioCapture audio,
        string audioPath,
        Stopwatch stopwatch,
        RingBuffer ring,
        double masterZeroSeconds,
        string? logsDirectory)
    {
        var wantMf = !string.Equals(config.AudioEncoder, "ffmpeg", StringComparison.OrdinalIgnoreCase);

        if (wantMf)
        {
            try
            {
                return MfAudioEncoder.Start(audio.OutputFormat, masterZeroSeconds);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
            {
                // The console alone is not evidence: the tray hides it. update.log + clippy-error.log
                // are where a "my clips have no sound" report gets its first real clue, so the exact
                // reason is written there before the fallback takes over.
                var reason = $"[audio] Media Foundation encoder unavailable ({ex.GetType().Name}: {ex.Message}); " +
                             "falling back to ffmpeg for audio -- the recording still works, it just needs " +
                             "the ffmpeg process again.";
                Console.WriteLine(reason);
                UpdateService.LogDiagnostic(reason);
            }
        }

        return FfmpegAudioEncoder.Start(audioPath, audio, stopwatch, ring, masterZeroSeconds, logDirectory: logsDirectory);
    }
}

internal static partial class CaptureInterop
{
    private const uint MonitorDefaultToPrimary = 1;

    private static readonly Guid GraphicsCaptureItemIid = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    private static readonly Guid Texture2DIid = new("6F15AAF2-D208-4E89-9AB4-489535D34F9C");

    /// <summary>
    /// Waits between CreateForMonitor tries, in milliseconds. One extra try follows the last delay,
    /// so the loop runs four times over about two and a half seconds.
    /// </summary>
    /// <remarks>
    /// A healthy machine pays nothing: the first try returns and no sleep ever happens. The delays
    /// only run on a machine whose display topology is mid-churn, and a couple of seconds is what
    /// a monitor waking up or an HDR flip needs to settle.
    /// </remarks>
    private static readonly int[] MonitorCreateRetryDelaysMs = [250, 750, 1500];

    public static GraphicsCaptureItem CreateItemForPrimaryMonitor()
    {
        // WGC re-validates the HMONITOR against its own view of the display topology, and that view
        // can disagree with user32's for a while: right after the monitor sleeps, after an HDR or
        // resolution change, and on some Windows 11 24H2 builds where Microsoft confirmed
        // CreateForMonitor returning E_INVALIDARG for handles EnumDisplayMonitors still reports --
        // a Windows bug, not a caller error. The field report fixed itself by restarting the app:
        // the fresh process re-read the topology. Retrying here is that same restart, minus asking
        // the user to do anything -- each attempt re-fetches the handle and re-checks it against
        // the current enumeration, so once the display settles the next try goes through.
        var lastProblem = "the primary monitor was never fetched.";
        for (var attempt = 0; ; attempt++)
        {
            var monitor = MonitorFromPoint(new Point { X = 0, Y = 0 }, MonitorDefaultToPrimary);
            if (monitor == 0)
            {
                lastProblem = "user32 returned no primary HMONITOR.";
            }
            else if (!IsMonitorEnumerated(monitor))
            {
                lastProblem = $"HMONITOR {monitor} is not in the live display enumeration (topology is changing).";
            }
            else
            {
                using var factory = ActivationFactory.Get("Windows.Graphics.Capture.GraphicsCaptureItem");
                var interop = factory.AsInterface<IGraphicsCaptureItemInterop>();

                var hresult = interop.CreateForMonitor(monitor, GraphicsCaptureItemIid, out var item);
                if (hresult >= 0)
                {
                    try
                    {
                        return MarshalInspectable<GraphicsCaptureItem>.FromAbi(item)!;
                    }
                    finally
                    {
                        MarshalInspectable<GraphicsCaptureItem>.DisposeAbi(item);
                    }
                }

                // "Value does not fall within the expected range" is the .NET rendering of
                // E_INVALIDARG; keeping it verbatim means a clippy-error.log from a user greps
                // against the crash reports this retry loop is for.
                lastProblem = $"CreateForMonitor failed with 0x{hresult:X8} " +
                              $"({Marshal.GetExceptionForHR(hresult)?.Message}).";
            }

            if (attempt >= MonitorCreateRetryDelaysMs.Length)
                throw new InvalidOperationException(
                    $"Windows.Graphics.Capture refused the primary monitor after " +
                    $"{MonitorCreateRetryDelaysMs.Length + 1} tries: {lastProblem} " +
                    "E_INVALIDARG on a valid monitor is the known Windows bug (confirmed by Microsoft on some " +
                    "Windows 11 24H2 builds; it also happens right after the display wakes or the topology " +
                    "changes). Updating the display driver, or replugging the display, usually clears it.");

            Console.WriteLine($"Capture: monitor item attempt {attempt + 1} failed: {lastProblem} Retrying.");
            Thread.Sleep(MonitorCreateRetryDelaysMs[attempt]);
        }
    }

    /// <summary>
    /// Checks the handle against the enumeration user32 has right now, the way Chromium checks
    /// before its own CreateForMonitor call: a handle user32 no longer lists would be wasted on
    /// WGC, and the check separates "stale handle, refetch it" from "valid handle, Windows just
    /// refuses it".
    /// </summary>
    private static unsafe bool IsMonitorEnumerated(nint monitor)
    {
        // Two slots in unmanaged memory: [0] the handle being looked for, [1] set to 1 when the
        // callback sees it. An UnmanagedCallersOnly callback cannot reach managed state, so the
        // outcome travels through the LPARAM.
        var state = stackalloc nint[2];
        state[0] = monitor;
        state[1] = 0;
        EnumDisplayMonitors(nint.Zero, nint.Zero, &MonitorEnumCallback, (nint)state);
        return state[1] != 0;
    }

    [UnmanagedCallersOnly]
    private static unsafe int MonitorEnumCallback(nint monitor, nint hdc, nint rect, nint state)
    {
        var slots = (nint*)state;
        if (monitor == slots[0])
            slots[1] = 1;
        return 1; // keep enumerating
    }

    public static IDirect3DDevice CreateDirect3DDevice(ID3D11Device d3d11Device)
    {
        using var dxgiDevice = d3d11Device.QueryInterface<IDXGIDevice>();
        ThrowIfFailed(CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice.NativePointer, out var device));
        try
        {
            return MarshalInspectable<IDirect3DDevice>.FromAbi(device)!;
        }
        finally
        {
            MarshalInspectable<IDirect3DDevice>.DisposeAbi(device);
        }
    }

    public static ID3D11Texture2D GetTexture(IDirect3DSurface surface)
    {
        var access = surface.As<IDirect3DDxgiInterfaceAccess>();
        ThrowIfFailed(access.GetInterface(Texture2DIid, out var texture));
        return new ID3D11Texture2D(texture);
    }

    private static void ThrowIfFailed(int hresult)
    {
        if (hresult < 0)
            Marshal.ThrowExceptionForHR(hresult);
    }

    [LibraryImport("user32.dll")]
    private static partial nint MonitorFromPoint(Point point, uint flags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool EnumDisplayMonitors(nint hdc, nint clipRect,
        delegate* unmanaged<nint, nint, nint, nint, int> callback, nint data);

    [LibraryImport("d3d11.dll", EntryPoint = "CreateDirect3D11DeviceFromDXGIDevice")]
    private static partial int CreateDirect3D11DeviceFromDXGIDevice(nint dxgiDevice, out nint direct3DDevice);

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [GeneratedComInterface]
    [Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal partial interface IGraphicsCaptureItemInterop
    {
        [PreserveSig]
        int CreateForWindow(nint window, in Guid iid, out nint result);

        [PreserveSig]
        int CreateForMonitor(nint monitor, in Guid iid, out nint result);
    }

    [GeneratedComInterface]
    [Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal partial interface IDirect3DDxgiInterfaceAccess
    {
        [PreserveSig]
        int GetInterface(in Guid iid, out nint result);
    }
}

internal static class PngWriter
{
    private static readonly byte[] Signature = [137, 80, 78, 71, 13, 10, 26, 10];

    public static void Write(string path, int width, int height, byte[] bgraPixels)
    {
        var scanlineLength = checked(width * 4 + 1);
        var scanlines = new byte[checked(scanlineLength * height)];

        for (var y = 0; y < height; y++)
        {
            var sourceOffset = y * width * 4;
            var destinationOffset = y * scanlineLength + 1;
            for (var x = 0; x < width; x++)
            {
                var source = sourceOffset + x * 4;
                var destination = destinationOffset + x * 4;
                scanlines[destination] = bgraPixels[source + 2];
                scanlines[destination + 1] = bgraPixels[source + 1];
                scanlines[destination + 2] = bgraPixels[source];
                scanlines[destination + 3] = bgraPixels[source + 3];
            }
        }

        using var output = File.Create(path);
        output.Write(Signature);
        WriteChunk(output, "IHDR", CreateHeader(width, height));

        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
            zlib.Write(scanlines);

        WriteChunk(output, "IDAT", compressed.ToArray());
        WriteChunk(output, "IEND", []);
    }

    private static byte[] CreateHeader(int width, int height)
    {
        var header = new byte[13];
        WriteUInt32BigEndian(header.AsSpan(0, 4), (uint)width);
        WriteUInt32BigEndian(header.AsSpan(4, 4), (uint)height);
        header[8] = 8;
        header[9] = 6;
        return header;
    }

    private static void WriteChunk(Stream output, string type, byte[] data)
    {
        var typeBytes = System.Text.Encoding.ASCII.GetBytes(type);
        WriteUInt32BigEndian(output, (uint)data.Length);
        output.Write(typeBytes);
        output.Write(data);

        var crc = CalculateCrc(typeBytes, data);
        WriteUInt32BigEndian(output, crc);
    }

    private static uint CalculateCrc(byte[] type, byte[] data)
    {
        uint crc = 0xffffffff;
        foreach (var value in type)
            crc = UpdateCrc(crc, value);
        foreach (var value in data)
            crc = UpdateCrc(crc, value);
        return ~crc;
    }

    private static uint UpdateCrc(uint crc, byte value)
    {
        crc ^= value;
        for (var bit = 0; bit < 8; bit++)
            crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0u : 0xedb88320u);
        return crc;
    }

    private static void WriteUInt32BigEndian(Stream output, uint value)
    {
        Span<byte> buffer = stackalloc byte[4];
        WriteUInt32BigEndian(buffer, value);
        output.Write(buffer);
    }

    private static void WriteUInt32BigEndian(Span<byte> buffer, uint value)
    {
        buffer[0] = (byte)(value >> 24);
        buffer[1] = (byte)(value >> 16);
        buffer[2] = (byte)(value >> 8);
        buffer[3] = (byte)value;
    }
}
