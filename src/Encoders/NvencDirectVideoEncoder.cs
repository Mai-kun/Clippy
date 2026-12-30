using Vortice.Direct3D11;

namespace Clippy;

/// <summary>
/// The live video path: a Windows.Graphics.Capture texture goes straight into NVENC, and the H.264
/// comes back out of the silicon without an ffmpeg process and without the pixels ever reaching
/// system memory.
/// </summary>
/// <remarks>
/// This exists because the two obvious ways of encoding video both fail on this machine. ffmpeg spawns
/// a process and needs a CPU copy per frame, and the Media Foundation path produced no video at all
/// once a capture session was live. The native bridge in <c>src/native</c> takes a D3D11 texture
/// directly, which is only possible because the capture and the encoder are given the *same*
/// D3D11 device -- <c>ScreenCapture</c> builds one device and hands it to both.
/// <para>
/// Threading: once the capture runs, every method here is called under the lock of <c>ScreenCapture</c>,
/// by the frame callback or by the timer that watches it. The Annex B parser keeps state between calls
/// and is not thread-safe, so that lock is a requirement rather than an accident.
/// </para>
/// </remarks>
internal sealed unsafe class NvencDirectVideoEncoder : IVideoEncoder
{
    private void* context;
    private readonly StreamFormat format;
    private readonly AnnexBParser parser;

    private RingBuffer? ring;
    private double lastIdrSeconds = double.NegativeInfinity;
    private int failedPictures;
    private static bool oldBridgeReported;

    // Set before the profiling run. Read the session's last measurement under
    // the same capture lock as Encode, before another picture can replace it.
    internal static Action<NvencNative.FrameProfile>? FrameMeasured { get; set; }
    private readonly bool measureFrames = FrameMeasured != null && NvencNative.BridgeVersion() >= 2;

    /// <summary>One bad picture is noise; a second of them in a row is a dead encoder session.</summary>
    private const int MaxFailedPictures = 60;

    /// <summary>
    /// The longest stretch of capture time without a keyframe.
    /// </summary>
    /// <remarks>
    /// The native session places an IDR every 60 pictures, which is one a second in a 60 fps game but
    /// one in minutes on a still screen, where Windows.Graphics.Capture delivers almost nothing. An
    /// export can only start on an IDR, so without this it would lose the head of the clip, or find no
    /// keyframe in the window at all and refuse to write.
    /// <para>
    /// Two seconds rather than one: from 30 fps on the native period always comes first, and
    /// <see cref="FrameRepeater"/> fills up whatever is slower. An IDR on top of that eats into a budget
    /// that is granted per picture, and visibly softens the image.
    /// </para>
    /// </remarks>
    private const double MaxIdrIntervalSeconds = 2.0;

    // Dynamically sized according to frame resolution, avoiding a static 16 MB allocation.
    // Reused across frames to eliminate per-frame GC pauses.
    private byte[] frameBytes;

    private NvencDirectVideoEncoder(void* ctx, StreamFormat format)
    {
        context = ctx;
        this.format = format;
        frameBytes = new byte[Math.Clamp(format.Width * format.Height, 2 * 1024 * 1024, 16 * 1024 * 1024)];
        // The parser needs the codec up front: H.264 and HEVC frame the stream identically and
        // differ only in the NAL header, so one flag here decides how every later byte is read.
        parser = new AnnexBParser(format.Hevc);
    }

    public StreamFormat Format => format;

    public bool Failed => context is null || failedPictures >= MaxFailedPictures;

    /// <summary>
    /// Opens an NVENC session on the given device, or returns null if there is no usable one.
    /// </summary>
    /// <remarks>
    /// Null rather than an exception, because "this machine has no NVIDIA encoder" is a normal
    /// condition to fall back from and not a fault. The native side already covers the ordinary
    /// reasons with specific messages -- no driver, no DLL, driver too old, GPU cannot do H.264 --
    /// and the caller passes them on and starts ffmpeg instead.
    /// <para>
    /// The device must be the same one the capture frames come from. Two different D3D11 devices
    /// cannot copy between each other, so a session opened on some other device would force the
    /// pixels back through system memory and give up the entire point of this class.
    /// </para>
    /// </remarks>
    /// <param name="hevc">True to encode H.265 instead of H.264.</param>
    /// <param name="refusal">Why there is no session, in words for the log and the user.</param>
    public static NvencDirectVideoEncoder? TryCreate(
        ID3D11Device device, int width, int height, int fps, int bitrateBps, bool hevc, out string refusal)
    {
        refusal = "";
        if (width <= 0 || height <= 0 || fps <= 0 || bitrateBps <= 0)
        {
            refusal = $"there is nothing to encode at {width}x{height}, {fps} fps and {bitrateBps} bit/s";
            return null;
        }

        void* ctx = null;
        int rc;
        try
        {
            if (NvencNative.BridgeVersion() == 0 && !oldBridgeReported)
            {
                oldBridgeReported = true;
                UpdateService.LogDiagnostic("Video: clippy_nvenc.dll is older than Clippy.exe. Unpack the whole zip over this folder once.");
                NotificationCenter.UpdateIncomplete();
            }

            rc = NvencNative.Open((void*)device.NativePointer, width, height, fps, bitrateBps, hevc, &ctx);
        }
        catch (DllNotFoundException)
        {
            refusal = "clippy_nvenc.dll is not next to Clippy.exe";
            return null;
        }
        catch (EntryPointNotFoundException ex)
        {
            refusal = $"clippy_nvenc.dll does not belong to this Clippy.exe: {ex.Message}";
            return null;
        }

        if (rc != 0 || ctx is null)
        {
            refusal = NvencNative.ErrorText;
            return null;
        }

        var encoder = Adopt((nint)ctx, Initialize, static handle => NvencNative.Close((void*)handle));
        if (encoder is null)
            refusal = $"the driver gives no parameter sets: {NvencNative.ErrorText}";
        return encoder;

        NvencDirectVideoEncoder? Initialize(nint handle)
        {
            if (ReadFormat((void*)handle, hevc, width, height) is not { } format)
                return null;

            var result = new NvencDirectVideoEncoder((void*)handle, format);
            Console.WriteLine($"[nvenc-direct] NVENC session open at {width}x{height} @ {fps}fps, " +
                              $"{bitrateBps / 1_000_000} Mbit/s, codec {(hevc ? "HEVC (H.265)" : "H.264")}. " +
                              "No ffmpeg process will be started.");
            return result;
        }
    }

    // The native session owns a device reference even if reading the headers or
    // allocating the managed encoder fails. Transfer ownership only on success.
    internal static NvencDirectVideoEncoder? Adopt(nint handle,
        Func<nint, NvencDirectVideoEncoder?> initialize, Action<nint> close)
    {
        NvencDirectVideoEncoder? owner = null;
        try { return owner = initialize(handle); }
        finally
        {
            if (owner is null)
                close(handle);
        }
    }

    /// <summary>
    /// Fetches the parameter sets and splits them for the muxer. NVENC does not put them in the bitstream,
    /// which carries picture NALs only. Null when one is missing: H.264 needs SPS and PPS, HEVC also a VPS.
    /// </summary>
    private static StreamFormat? ReadFormat(void* context, bool hevc, int width, int height)
    {
        byte[]? vps = null, sps = null, pps = null;
        void Take(ReadOnlySpan<byte> nal, bool isKeyframe, double seconds)
        {
            var type = hevc ? HevcNal.Type(nal) : nal[0] & 0x1F;
            if (hevc && type == HevcNal.Vps)
                vps ??= nal.ToArray();
            else if (type == (hevc ? HevcNal.Sps : 7))
                sps ??= nal.ToArray();
            else if (type == (hevc ? HevcNal.Pps : 8))
                pps ??= nal.ToArray();
        }

        // Flush, not just Append: the parser holds the last NAL back until something follows it.
        var parser = new AnnexBParser(hevc);
        parser.Append(NvencNative.GetSequenceParams(context), 0, Take);
        parser.Flush(0, Take);
        return sps is null || pps is null || (hevc && vps is null) ? null : new StreamFormat(sps, pps, vps, width, height);
    }

    /// <summary>
    /// Encodes one capture texture and pushes the resulting access unit into the ring.
    /// </summary>
    /// <remarks>
    /// The texture is handed to NVENC where it already lives. There is no staging copy and no read
    /// back: that is the whole reason this class exists, and the reason the device passed to
    /// <see cref="TryCreate"/> has to be the capture's own device.
    /// <para>
    /// The native call is synchronous -- it queues the frame and then waits for the bitstream before
    /// returning -- so the bytes are in hand here and no drain thread is needed.
    /// </para>
    /// </remarks>
    /// <param name="captureSeconds">When the picture was on the screen; its place in the history.</param>
    public void PushTexture(ID3D11Texture2D texture, double captureSeconds)
    {
        long start = CaptureTrace.Enabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        var forceIdr = captureSeconds - lastIdrSeconds >= MaxIdrIntervalSeconds;

        int isKey = 0;
        int written;
        while (true)
        {
            fixed (byte* dst = frameBytes)
            {
                long ts = (long)(captureSeconds * 10_000_000.0);
                written = NvencNative.Encode(context, (void*)texture.NativePointer, ts,
                                             dst, frameBytes.Length, &isKey, forceIdr);
            }
            if (measureFrames && NvencNative.TryGetFrameProfile(context, out var frame))
                FrameMeasured?.Invoke(frame);

            if (written == 0 && NvencNative.ErrorText.Contains("does not fit") && frameBytes.Length < 16 * 1024 * 1024)
            {
                var newSize = Math.Min(frameBytes.Length * 2, 16 * 1024 * 1024);
                Console.WriteLine($"[nvenc-direct] reallocating frameBytes from {frameBytes.Length} to {newSize} bytes");
                frameBytes = new byte[newSize];
                // The encoder already holds the picture that did not fit as a reference. Nobody will
                // ever see that one, so the retry must not be predicted from it.
                forceIdr = true;
                continue;
            }
            break;
        }

        if (written <= 0)
        {
            Console.WriteLine($"[nvenc-direct] a picture was not encoded: {NvencNative.ErrorText}");
            // The next one has to stand on its own.
            lastIdrSeconds = double.NegativeInfinity;
            if (++failedPictures == MaxFailedPictures)
                UpdateService.LogDiagnostic($"Video: NVENC encoded none of the last {MaxFailedPictures} pictures ({NvencNative.ErrorText}).");
            return;
        }

        if (ReplayProfile.Enabled) ReplayProfile.FrameEncoded();
        failedPictures = 0;
        if (isKey != 0)
            lastIdrSeconds = captureSeconds;

        // The same parser the ffmpeg path uses, on the same callback signature. Reusing it rather
        // than splitting NAL units here is what keeps one definition of "what a VCL NAL is" in the
        // project, and that definition is what the A/V timeline is built on.
        parser.Append(frameBytes.AsSpan(0, written), captureSeconds, Push);
        // NVENC hands over whole access units, so there is nothing to wait for. Without the flush the
        // parser holds the last NAL back until the next picture, a full second away on a still screen.
        parser.Flush(captureSeconds, Push);
        if (start != 0)
            CaptureTrace.Write(15, start, System.Diagnostics.Stopwatch.GetTimestamp(),
                GC.GetTotalPauseDuration().Ticks, GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2));
    }

    private void Push(ReadOnlySpan<byte> data, bool isIdr, double captureSeconds) =>
        ring!.Push(data, captureSeconds, isIdr);

    public void StartDrain(RingBuffer target) => ring = target;

    public void Dispose()
    {
        if (context is not null)
            NvencNative.Close(context);
        context = null;
    }
}
