using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;

namespace Clippy;

/// <summary>
/// Managed side of the native NVENC bridge, plus the spike that proves it works.
/// </summary>
/// <remarks>
/// Everything crossing this boundary is an opaque pointer or a flat scalar. None of NVIDIA's
/// structures are declared here, which is the whole reason the bridge exists: the API decides a
/// structure's layout from the version number carried inside it, so a C# transcription that drifts from
/// the header does not fail cleanly -- it silently misaligns. The compiler in <c>src/native</c> checks
/// the usage against the SDK's real header instead.
///
/// The C# side still has to own the D3D11 device, because the texture has to be a real device texture
/// for NVENC to read it in place. That is done with Vortice, which is already referenced.
/// </remarks>
internal static unsafe partial class NvencNative
{
    private const string Library = "clippy_nvenc.dll";

    // hevc is an int in the DLL. As nint it fills its whole stack slot, see Open.
    [LibraryImport(Library)]
    private static partial int Nvenc_Open(void* device, int width, int height, int fps, int bitrate,
                                         nint hevc, void** context);

    [LibraryImport(Library)]
    private static partial int Nvenc_EncodeTexture(void* context, void* texture, long timestamp100ns,
                                                   byte* output, int maxOutSize, int* isKeyframe,
                                                   int forceIdr);

    [LibraryImport(Library)]
    private static partial void Nvenc_Close(void* context);

    [LibraryImport(Library)]
    private static partial int Nvenc_GetSequenceParams(void* context, byte* outBuffer, int maxOut, int* outLength);

    [LibraryImport(Library)]
    private static partial byte* Nvenc_LastError();

    [LibraryImport(Library)]
    private static partial uint Nvenc_MaxVersion();

    [LibraryImport(Library)]
    private static partial int Nvenc_BridgeVersion();

    // Keep in sync with FrameProfile in clippy_nvenc.c. Durations and the
    // absolute submission/availability timestamps use Stopwatch's QPC units.
    [StructLayout(LayoutKind.Sequential)]
    internal struct FrameProfile
    {
        internal long Unregister, Register, Map, Encode, Lock, Unlock, Unmap;
        internal long SubmitAt, ReadyAt, LockCycles, Attempts;
    }

    [LibraryImport(Library)]
    private static partial int Nvenc_GetFrameProfile(void* context, FrameProfile* frame, int size);

    // Only call on bridge v2 or later, from the thread that owns the session.
    internal static bool TryGetFrameProfile(void* context, out FrameProfile frame)
    {
        frame = default;
        fixed (FrameProfile* p = &frame)
            return Nvenc_GetFrameProfile(context, p, sizeof(FrameProfile)) != 0;
    }

    private static string LastError()
    {
        var p = Nvenc_LastError();
        return p is null ? "(no message)" : Marshal.PtrToStringAnsi((nint)p) ?? "(no message)";
    }
    internal static uint MaxVersion() => Nvenc_MaxVersion();

    /// <summary>
    /// 0 for a DLL that cannot tell. A portable copy that was updated by v1.7.0 or older got a new
    /// Clippy.exe and kept the DLL it was first unpacked with, which can be as old as v1.1.0.
    /// </summary>
    internal static int BridgeVersion()
    {
        try
        {
            return Nvenc_BridgeVersion();
        }
        catch (EntryPointNotFoundException)
        {
            return 0;
        }
    }

    internal static string ErrorText => LastError();

    internal static int Open(void* device, int width, int height, int fps, int bitrate, bool hevc, void** context)
    {
        // Up to v1.2.0 there was no hevc parameter: the DLL takes a 1 there for the address of the result
        // and the process is gone. A 0 is a null pointer to it, which it refuses. So an old DLL is asked
        // for H.264 first, and only one that knows the parameter gets any further.
        if (hevc && BridgeVersion() == 0)
        {
            var refused = Nvenc_Open(device, 1280, 720, fps, bitrate, 0, context);
            if (refused != 0)
                return refused;
            Nvenc_Close(*context);
        }

        return Nvenc_Open(device, width, height, fps, bitrate, hevc ? 1 : 0, context);
    }

    internal static int Encode(void* context, void* texture, long timestamp100ns,
                               byte* output, int maxOutSize, int* isKeyframe, bool forceIdr)
        => Nvenc_EncodeTexture(context, texture, timestamp100ns, output, maxOutSize, isKeyframe,
                               forceIdr ? 1 : 0);

    internal static void Close(void* context) => Nvenc_Close(context);

    /// <summary>
    /// The parameter sets, in Annex B, as the driver holds them: SPS and PPS for H.264, VPS+SPS+PPS
    /// for HEVC, which arrives as one block in both cases.
    /// </summary>
    /// <remarks>
    /// Returned separately because NVENC does not put them in the bitstream: the observed stream
    /// contains picture NALs only, and an elementary stream with no parameter sets cannot be muxed.
    /// Null when the driver declined to produce them.
    /// </remarks>
    internal static byte[]? GetSequenceParams(void* context)
    {
        var buffer = new byte[4096];
        int length = 0;
        fixed (byte* p = buffer)
        {
            if (Nvenc_GetSequenceParams(context, p, buffer.Length, &length) != 0 || length <= 0)
                return null;
        }
        return buffer.AsSpan(0, length).ToArray();
    }
}
/// <summary>The <c>--test-nvenc-native</c> spike.</summary>
internal static unsafe class NvencNativeSpike
{
    private const int Fps = 30;
    private const int Frames = 30;
    private const int Bitrate = 8_000_000;

    /// <summary>Halfway through the 30-picture GOP, where the driver would never place an IDR itself.</summary>
    private const int ForcedIdrFrame = 15;

    public static int Run()
    {
        var api = NvencNative.MaxVersion();
        Console.WriteLine($"clippy_nvenc.dll, version {NvencNative.BridgeVersion()}, built against NVENC API {api & 0xFFFFFF}.{api >> 24}");
        Console.WriteLine($"target {Fps}fps, {Bitrate / 1_000_000} Mbit/s, {Frames} frames");
        Console.WriteLine();

        D3D11.D3D11CreateDevice(
            IntPtr.Zero, DriverType.Hardware, DeviceCreationFlags.BgraSupport,
            new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0 },
            out ID3D11Device device, out _, out ID3D11DeviceContext context).CheckError();
        Console.WriteLine("[ok] D3D11 device created");

        // HEVC is the default codec. At 4K a GPU with several encoder engines would share one picture
        // between them unless it is told not to.
        var passed = NvencNative.BridgeVersion() > 0;
        foreach (var (width, height, hevc) in new[] { (1280, 720, false), (1280, 720, true), (3840, 2160, true) })
            passed &= Encode(device, context, width, height, hevc);
        return passed ? 0 : 1;
    }

    private static bool Encode(ID3D11Device device, ID3D11DeviceContext context, int width, int height, bool hevc)
    {
        var codec = $"{(hevc ? "HEVC" : "H.264")} {width}x{height}";
        Console.WriteLine();

        // CPU_ACCESS_WRITE so the pattern can be pushed straight into the texture. NVENC reads the
        // texture where it already sits, so nothing is uploaded twice and there is no staging copy --
        // that was the point of dropping the media-foundation path.
        var desc = new Texture2DDescription
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Vortice.DXGI.Format.B8G8R8A8_UNorm,
            SampleDescription = new Vortice.DXGI.SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            BindFlags = BindFlags.None,
            CPUAccessFlags = CpuAccessFlags.Write,
        };
        using ID3D11Texture2D texture = device.CreateTexture2D(desc);
        using ID3D11Texture2D other = device.CreateTexture2D(desc);
        var unused = References(texture);

        void* ctx = null;
        int rc = NvencNative.Open((void*)device.NativePointer, width, height, Fps, Bitrate, hevc, &ctx);
        if (rc != 0)
        {
            Console.WriteLine($"[FAIL] {codec}: Nvenc_Open returned {rc}: {NvencNative.ErrorText}");
            return false;
        }
        Console.WriteLine($"[ok] NVENC session open ({codec}, preset P1, VBR, 1 IDR per second)");

        var outBuf = new byte[8 * 1024 * 1024];
        int totalBytes = 0, framesOut = 0, keyframes = 0, emptyFrames = 0;
        bool forcedIdrHonoured = false;
        bool checkTiming = NvencNative.BridgeVersion() >= 2 &&
            Environment.GetEnvironmentVariable("CLIPPY_PROFILE") == "1" &&
            Environment.GetEnvironmentVariable("CLIPPY_LATENCY") == "1";
        long previousReady = 0;

        // Reused across frames: a per-frame allocation here would put GC pauses in the middle of the
        // timing the encoder is being measured on.
        var parser = new AnnexBParser(hevc);
        int nalCount = 0, pictureNalCount = 0;
        void Count(ReadOnlySpan<byte> nal, bool isIdr, double time)
        {
            nalCount++;
            if (hevc ? HevcNal.IsVcl(HevcNal.Type(nal)) : (nal[0] & 0x1F) is >= 1 and <= 5) pictureNalCount++;
        }

        for (int i = 0; i < Frames; i++)
        {
            DrawFrame(context, texture, width, height, i);

            int isKey = 0;
            int written;
            fixed (byte* dst = outBuf)
            {
                long ts = (long)i * 10_000_000L / Fps;    // 100ns units
                written = NvencNative.Encode(ctx, (void*)texture.NativePointer, ts, dst, outBuf.Length, &isKey,
                                             forceIdr: i == ForcedIdrFrame);
            }

            if (written < 0)
            {
                Console.WriteLine($"[FAIL] frame {i}: Nvenc_EncodeTexture returned {written}: {NvencNative.ErrorText}");
                NvencNative.Close(ctx);
                return false;
            }
            if (written == 0) { emptyFrames++; continue; }

            if (checkTiming)
            {
                if (!NvencNative.TryGetFrameProfile(ctx, out var frame) ||
                    frame.SubmitAt < previousReady || frame.ReadyAt < frame.SubmitAt || frame.Attempts < 1 ||
                    frame.Encode + frame.Lock > frame.ReadyAt - frame.SubmitAt ||
                    (i > 0 && (frame.Register != 0 || frame.Unregister != 0)))
                {
                    Console.WriteLine($"[FAIL] frame {i}: invalid native timing or repeated texture registration");
                    NvencNative.Close(ctx);
                    return false;
                }
                previousReady = frame.ReadyAt;
            }

            framesOut++;
            totalBytes += written;
            if (isKey != 0) keyframes++;
            if (i == ForcedIdrFrame) forcedIdrHonoured = isKey != 0;

            if (i == 0)
            {
                Console.WriteLine($"[ok] frame 0: {written:N0} bytes, first four = {outBuf[0]:X2} {outBuf[1]:X2} {outBuf[2]:X2} {outBuf[3]:X2}");
                bool annexB = outBuf[0] == 0 && outBuf[1] == 0 && outBuf[2] == 0 && outBuf[3] == 1;
                if (!annexB)
                {
                    Console.WriteLine("[FAIL] stream does not begin with a 4-byte Annex B start code");
                    NvencNative.Close(ctx);
                    return false;
                }
            }

            // The real check. Bytes that merely look like video are not the question; bytes the
            // project's own parser turns back into NAL units are.
            parser.Append(outBuf.AsSpan(0, written), i / (double)Fps, Count);
        }

        parser.Flush((double)Frames / Fps, Count);

        // A texture that is freed while it is registered leaves its address to the next one, which the
        // bridge would take for the registered one. So that one is held, and no other.
        bool held = References(texture) == unused + 1;

        // A picture larger than the buffer has to say so, because that text is what makes the live
        // encoder grow its buffer. It used to be overwritten with "no bitstream after 500 attempts".
        int tooSmall;
        string tooSmallError;
        fixed (byte* dst = outBuf)
        {
            int ignored = 0;
            DrawFrame(context, other, width, height, Frames);
            tooSmall = NvencNative.Encode(ctx, (void*)other.NativePointer, 0, dst, 64, &ignored, forceIdr: true);
            tooSmallError = NvencNative.ErrorText;
        }
        held &= References(texture) == unused && References(other) == unused + 1;
        bool tooSmallReported = tooSmall == 0 && tooSmallError.Contains("does not fit");
        bool coloursLabelled = SaysBt709(NvencNative.GetSequenceParams(ctx));

        NvencNative.Close(ctx);
        held &= References(other) == unused;
        Console.WriteLine("[ok] session closed");
        Console.WriteLine();
        Console.WriteLine($"frames in       {Frames}");
        Console.WriteLine($"frames out      {framesOut}   (empty: {emptyFrames})");
        Console.WriteLine($"keyframes       {keyframes}   (forced at frame {ForcedIdrFrame}: {(forcedIdrHonoured ? "yes" : "NO")})");
        Console.WriteLine($"bytes encoded   {totalBytes:N0}   (mean {totalBytes / Math.Max(1, framesOut):N0} per frame)");
        Console.WriteLine($"bitrate actual  {totalBytes * 8.0 * Fps / Frames:N0} bit/s");
        Console.WriteLine($"NAL units       {nalCount}   (pictures: {pictureNalCount})");
        Console.WriteLine($"colours         {(coloursLabelled ? "labelled BT.709" : "NOT labelled")}");
        Console.WriteLine($"small buffer    {(tooSmallReported ? "reported" : "NOT reported")}: {tooSmallError}");
        Console.WriteLine($"texture         {(held ? "held while it is registered" : "NOT held while it is registered, or not given back")}");

        Console.WriteLine();
        // Exactly two: the opening IDR and the forced one, which also restarts the driver's own period.
        // One picture NAL per frame: the export writes every one of them as a picture of its own.
        bool pass = framesOut == Frames && pictureNalCount == Frames && keyframes == 2 && forcedIdrHonoured
                    && tooSmallReported && coloursLabelled && held;
        Console.WriteLine(pass
            ? $"[PASS] {codec}: {framesOut}/{Frames} frames encoded, {nalCount} NAL units parsed by AnnexBParser"
            : $"[FAIL] {codec}: see the counts above");
        return pass;
    }

    private static uint References(ID3D11Texture2D texture)
    {
        texture.AddRef();
        return texture.Release();
    }

    /// <summary>
    /// Looks for BT.709 in limited range, the way an SPS spells it: signal type present, format 5, range 0,
    /// description present, then primaries, transfer and matrix as one byte each. It can start at any bit.
    /// </summary>
    private static bool SaysBt709(ReadOnlySpan<byte> parameterSets)
    {
        const uint label = 0b1_101_0_1_00000001_00000001_00000001;
        uint window = 0;
        foreach (var value in parameterSets)
        {
            for (int bit = 7; bit >= 0; bit--)
            {
                window = (window << 1 | (uint)(value >> bit & 1)) & 0x3FFFFFFF;
                if (window == label) return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Writes a moving pattern into the texture.
    /// </summary>
    /// <remarks>
    /// A flat colour would compress to almost nothing, which would leave the encode path untested --
    /// the interesting behaviour is what happens when there is real work for the encoder, and a
    /// near-empty frame also hides ordering bugs because every frame looks identical.
    /// </remarks>
    private static void DrawFrame(ID3D11DeviceContext context, ID3D11Texture2D texture, int width, int height, int frame)
    {
        // MapMode.Write, not WriteDiscard: WriteDiscard is only legal on a dynamic texture, and this
        // one has to be staging. A dynamic texture would live in system memory, which NVENC cannot
        // read as a D3D texture -- the whole point of this path is that the pixels never leave VRAM.
        var mapping = context.Map(texture, 0, MapMode.Write, MapFlags.None);
        int shift = frame * 4;
        for (int y = 0; y < height; y++)
        {
            var row = (uint*)(mapping.DataPointer + (nint)y * mapping.RowPitch);
            for (int x = 0; x < width; x++)
            {
                // B, G, R, A -- BGRA byte order.
                byte b = (byte)((x + shift) & 0xFF);
                byte g = (byte)((y * 2) & 0xFF);
                byte r = (byte)(((x ^ y) + shift) & 0xFF);
                row[x] = (uint)(b | (g << 8) | (r << 16) | (0xFFu << 24));
            }
        }
        context.Unmap(texture, 0);
    }
}
