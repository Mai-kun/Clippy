// Native bridge to NVIDIA's encoder chip.
//
// nvEncodeAPI.h is the SDK's own header, so no API structure is retyped here. That matters: each
// structure carries a version number that the driver uses to decide its layout, and a hand-transcribed
// copy missing one field does not fail cleanly -- it shifts everything after the gap and the driver
// reads garbage. The earlier attempt to transcribe this interface into C# is what motivated the C shim.
//
// The exported surface is a handful of flat functions, so the C# side is a P/Invoke and nothing more.
// The context is an opaque pointer; the C# side never sees any of these structures.
//
// Written against API 12.2. Since version 8 codecs and presets are GUIDs rather than enums, the encoder
// config carries the H.264 settings inline in a union instead of through a pointer, and EncodePicture
// takes the picture parameters directly.

#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <d3d11.h>
#include <stdint.h>
#include <stdarg.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "nvEncodeAPI.h"

// A newer API version makes the driver refuse to open a session on every GPU whose last driver is
// older than that version: anything above 13.0 locks out the GTX 900 and 10xx cards. A new header
// has to keep 12.2, or raise MIN_DRIVER here and in nvenc_cuda.c on purpose.
#if NVENCAPI_MAJOR_VERSION != 12 || NVENCAPI_MINOR_VERSION != 2
#error "nvEncodeAPI.h must declare NVENC API 12.2, see the comment at NVENCAPI_MAJOR_VERSION"
#endif
#define MIN_DRIVER "551.76" // the first one that speaks 12.2

// Per-session wall time of driver calls, including any waits. Only the single
// encode path updates these counters. No lock or per-frame logging is needed.
#define OVERFLOW_US 16384
typedef struct CallTimes
{
    uint32_t bins[OVERFLOW_US + 1];  // nearest microsecond, final bin is >= 16384
    uint64_t count;
    int64_t totalTicks;
    int64_t maxTicks;
} CallTimes;

// Copied out by value before the caller submits another picture. All times use
// QPC ticks. Lock and unlock durations include all attempts for this picture.
typedef struct FrameProfile
{
    int64_t unregisterTicks, registerTicks, mapTicks, encodeTicks, lockTicks, unlockTicks, unmapTicks;
    int64_t submitAt, readyAt, lockCycles, attempts;
} FrameProfile;

typedef struct NvencProfile
{
    LARGE_INTEGER frequency;
    CallTimes unregistration, registration, map, encode, lock, unlock, unmap;
    int detailed;
    FrameProfile frame;
} NvencProfile;

static int64_t RecordCall(NvencProfile* profile, CallTimes* times, LARGE_INTEGER start, int64_t* frameTicks)
{
    LARGE_INTEGER end;
    QueryPerformanceCounter(&end);
    int64_t elapsed = end.QuadPart - start.QuadPart;
    int64_t hz = profile->frequency.QuadPart;
    int64_t us = (elapsed * 1000000 + hz / 2) / hz;
    times->bins[us < OVERFLOW_US ? us : OVERFLOW_US]++;
    times->count++;
    times->totalTicks += elapsed;
    if (elapsed > times->maxTicks) times->maxTicks = elapsed;
    if (profile->detailed) *frameTicks += elapsed;
    return end.QuadPart;
}

static int Percentile(const CallTimes* times, int percentile)
{
    uint64_t rank = (times->count * percentile + 99) / 100;
    uint64_t seen = 0;
    for (int i = 0; i < OVERFLOW_US; i++)
    {
        seen += times->bins[i];
        if (seen >= rank) return i;
    }
    return OVERFLOW_US;
}

static void ReportCalls(const NvencProfile* profile, const char* stage, const CallTimes* times)
{
    if (!times->count) return;
    double usPerTick = 1000000.0 / profile->frequency.QuadPart;
    fprintf(stderr, "[nvenc-profile] stage=%s calls=%llu mean_us=%.2f p50_us=%d p95_us=%d p99_us=%d max_us=%.2f overflow=%u\n",
        stage, (unsigned long long)times->count, times->totalTicks * usPerTick / times->count,
        Percentile(times, 50), Percentile(times, 95), Percentile(times, 99),
        times->maxTicks * usPerTick, times->bins[OVERFLOW_US]);
}

typedef struct NvencContext
{
    HMODULE dll;
    NV_ENCODE_API_FUNCTION_LIST api;
    void* encoder;
    void* bitstream;            // one is enough: every picture is collected before the next is submitted
    void* registered;
    ID3D11Texture2D* texture;   // the registered one, held by a reference of ours for as long as it is
    int width;
    int height;
    NvencProfile* profile;
} NvencContext;

// Nvenc_Close is called from Nvenc_Open's failure paths before it is defined, so the entry points are
// declared up front. Their signatures are fixed: an updated Clippy.exe can meet an older copy of this
// DLL. That is why ts is still here although the driver is never given a time. Clippy.exe takes a DLL
// without Nvenc_BridgeVersion for such an old copy; a new export it cannot do without raises the number.
__declspec(dllexport) int  Nvenc_Open(void* device, int w, int h, int fps, int bitrate, int hevc, NvencContext** out);
__declspec(dllexport) int  Nvenc_EncodeTexture(NvencContext* c, void* texture, int64_t ts, uint8_t* out, int maxOut, int* isKey, int forceIdr);
__declspec(dllexport) void Nvenc_Close(NvencContext* c);
__declspec(dllexport) int  Nvenc_GetSequenceParams(NvencContext* c, uint8_t* out, int maxOut, int* outLen);
__declspec(dllexport) const char* Nvenc_LastError(void);
__declspec(dllexport) unsigned Nvenc_MaxVersion(void);
__declspec(dllexport) int  Nvenc_BridgeVersion(void);
__declspec(dllexport) int  Nvenc_GetFrameProfile(NvencContext* c, FrameProfile* frame, int size);

static char g_error[512];

static void SetError(const char* fmt, ...)
{
    va_list ap;
    va_start(ap, fmt);
    vsnprintf(g_error, sizeof(g_error), fmt, ap);
    va_end(ap);
}

// Records an API failure together with the driver's own description of it.
//
// nvEncGetLastErrorString is a slot in the function list the driver fills in, not an export resolved
// by name. Without this, every failure in this file is a bare number, and a bare number does not say
// which of a dozen parameters the driver objected to.
static void SetApiError(NvencContext* c, const char* call, NVENCSTATUS st)
{
    const char* detail = NULL;
    if (c->encoder && c->api.nvEncGetLastErrorString)
        detail = c->api.nvEncGetLastErrorString(c->encoder);
    SetError("%s: %d (%s)", call, (int)st, detail ? detail : "no detail from driver");
    fprintf(stderr, "[nvenc-c] %s -> %d: %s\n", call, (int)st, detail ? detail : "none");
}
// IsEqualGUID is a C++ macro here; in C it expands to memcmp on plain values, which will not compile.
// Comparing through a helper keeps the intent readable and stays in one place.
static int SameGuid(const GUID* a, const GUID* b)
{
    return memcmp(a, b, sizeof(GUID)) == 0;
}
const char* Nvenc_LastError(void) { return g_error; }
unsigned Nvenc_MaxVersion(void) { return NVENCAPI_VERSION; }
int Nvenc_BridgeVersion(void) { return 2; }

int Nvenc_GetFrameProfile(NvencContext* c, FrameProfile* frame, int size)
{
    if (!c || !c->profile || !c->profile->detailed || !frame || size != (int)sizeof(*frame)) return 0;
    *frame = c->profile->frame;
    return 1;
}
// ---------------------------------------------------------------------------
// Sequence parameters
// ---------------------------------------------------------------------------

// The parameter sets do not arrive in the bitstream. NVENC emits only picture NALs -- type 5 IDR
// slices in the observed H.264 stream, IRAP pictures in HEVC -- and the parameter sets are fetched
// separately with this call. A client that skips it gets a valid-looking elementary stream that no
// muxer will accept, because the avcC / hvcC configuration record has nothing to be built from.
// For HEVC this one block holds all three: VPS, SPS and PPS, in that order.
int Nvenc_GetSequenceParams(NvencContext* c, uint8_t* out, int maxOut, int* outLen)
{
    if (!c || !out || maxOut <= 0 || !outLen) { SetError("null argument"); return -1; }
    *outLen = 0;
    if (!c->encoder) { SetError("no encoder"); return -1; }

    // There is no size-query form: a NULL spsppsBuffer is answered with NV_ENC_ERR_INVALID_PARAM. The
    // driver never needs more than NV_MAX_SEQ_HDR_LEN bytes, and the caller brings several times that.
    uint32_t produced = 0;
    NV_ENC_SEQUENCE_PARAM_PAYLOAD payload;
    memset(&payload, 0, sizeof(payload));
    payload.version = NV_ENC_SEQUENCE_PARAM_PAYLOAD_VER;
    payload.spsppsBuffer = out;
    payload.inBufferSize = (uint32_t)maxOut;
    payload.outSPSPPSPayloadSize = &produced;

    NVENCSTATUS st = c->api.nvEncGetSequenceParams(c->encoder, &payload);
    if (st != NV_ENC_SUCCESS) { SetApiError(c, "nvEncGetSequenceParams", st); return -1; }
    if (produced == 0 || produced > (uint32_t)maxOut)
    {
        SetError("the encoder reported %u bytes of sequence parameters for a buffer of %d", produced, maxOut);
        return -1;
    }

    *outLen = (int)produced;
    return 0;
}
// ---------------------------------------------------------------------------
// Open
// ---------------------------------------------------------------------------

int Nvenc_Open(void* pD3DDevice, int width, int height, int fps, int bitrateBps, int hevc, NvencContext** ppOut)
{
    if (!pD3DDevice || !ppOut) { SetError("null argument"); return -1; }
    *ppOut = NULL;

    // One GUID, chosen once, then used for every codec-scoped query below. Presets are per-codec --
    // a preset GUID valid for H.264 is not accepted for HEVC -- so asking the driver for H.264
    // presets and then initializing an HEVC session is how this would otherwise fail with a bare
    // NV_ENC_ERR_UNSUPPORTED_PARAM that says nothing about the actual mistake.
    const GUID* codecGuid = hevc ? &NV_ENC_CODEC_HEVC_GUID : &NV_ENC_CODEC_H264_GUID;
    fprintf(stderr, "[nvenc-c] codec: %s\n", hevc ? "HEVC (H.265)" : "H.264");

    NvencContext* c = (NvencContext*)calloc(1, sizeof(NvencContext));
    if (!c) { SetError("out of memory"); return -1; }
    c->width = width;
    c->height = height;

    // Loaded by name rather than linked: the DLL only exists when an NVIDIA driver is installed, and a
    // recording tool should start on a machine that has none and say so, rather than fail to load.
    c->dll = LoadLibraryA("nvEncodeAPI64.dll");
    if (!c->dll) { SetError("nvEncodeAPI64.dll not found -- is an NVIDIA driver installed?"); free(c); return -2; }

    typedef NVENCSTATUS (NVENCAPI* CreateFn)(NV_ENCODE_API_FUNCTION_LIST*);
    CreateFn create = (CreateFn)GetProcAddress(c->dll, "NvEncodeAPICreateInstance");
    if (!create) { SetError("NvEncodeAPICreateInstance missing"); Nvenc_Close(c); return -3; }

    c->api.version = NVENCAPI_STRUCT_VERSION(2);
    NVENCSTATUS st = create(&c->api);
    if (st != NV_ENC_SUCCESS) { SetError("NvEncodeAPICreateInstance: %d", (int)st); Nvenc_Close(c); return -4; }

    NV_ENC_OPEN_ENCODE_SESSION_EX_PARAMS sp;
    memset(&sp, 0, sizeof(sp));
    sp.version = NV_ENC_OPEN_ENCODE_SESSION_EX_PARAMS_VER;
    sp.deviceType = NV_ENC_DEVICE_TYPE_DIRECTX;
    sp.device = pD3DDevice;
    sp.apiVersion = NVENCAPI_VERSION;
    st = c->api.nvEncOpenEncodeSessionEx(&sp, &c->encoder);
    if (st != NV_ENC_SUCCESS)
    {
        SetApiError(c, "nvEncOpenEncodeSessionEx", st);
        // What a driver answers to a client that is newer than itself. "15 (no detail from driver)" tells
        // the user nothing, and this is the one failure here that the user can fix.
        if (st == NV_ENC_ERR_INVALID_VERSION)
            SetError("the NVIDIA driver is too old, Clippy needs version " MIN_DRIVER " or newer");
        Nvenc_Close(c);
        return -5;
    }

    // Preset selection is read back from the driver rather than hardcoded. Two reasons, both found
    // the hard way: the preset names in this header are the current P1..P7 set, while an older SDK
    // header names them LOW_LATENCY_HP and friends, so a name that compiles against one header is
    // rejected by the driver as NV_ENC_ERR_UNSUPPORTED_PARAM; and a GPU is free to implement only
    // part of the range. Asking which presets exist costs one call and removes both failure modes.
    // P1 first: the fastest hardware preset (the one ShadowPlay runs), so the chip spends the least
    // time per frame -- that is the whole point of the P-series switch. The rest of the list is the
    // fall-back order for a GPU that advertises only part of the range.
    GUID wanted[3] = { NV_ENC_PRESET_P1_GUID, NV_ENC_PRESET_P4_GUID, NV_ENC_PRESET_P3_GUID };

    uint32_t presetCount = 0;
    st = c->api.nvEncGetEncodePresetCount(c->encoder, *codecGuid, &presetCount);
    if (st != NV_ENC_SUCCESS || presetCount == 0)
    {
        SetApiError(c, "nvEncGetEncodePresetCount", st);
        Nvenc_Close(c);
        return -6;
    }

    GUID* supported = (GUID*)calloc(presetCount, sizeof(GUID));
    if (!supported) { SetError("out of memory"); Nvenc_Close(c); return -6; }
    st = c->api.nvEncGetEncodePresetGUIDs(c->encoder, *codecGuid, supported,
                                          presetCount, &presetCount);
    if (st != NV_ENC_SUCCESS) { SetApiError(c, "nvEncGetEncodePresetGUIDs", st); free(supported); Nvenc_Close(c); return -6; }

    GUID fallback = NV_ENC_PRESET_P1_GUID;  // fastest, and implemented on every encoder
    GUID chosen = fallback;
    // Take the FIRST supported preference. The old loop only broke out when the pick differed from
    // the fallback, so a wanted[0] that EQUALLED the fallback (P1 == P1) never broke and the walk
    // fell through to a later entry -- listing P1 first kept selecting P4.
    int foundWanted = 0;
    for (int w = 0; w < 3 && !foundWanted; w++)
    {
        for (uint32_t i = 0; i < presetCount; i++)
        {
            if (SameGuid(&supported[i], &wanted[w])) { chosen = wanted[w]; foundWanted = 1; break; }
        }
    }

    // The pick is logged because it was previously invisible: a preference list whose first entry
    // equalled the fallback silently selected a later preset for months.
    fprintf(stderr, "[nvenc-c] preset: {%08x-%04x-%04x-%02x%02x-%02x%02x%02x%02x%02x%02x}\n",
            (unsigned)chosen.Data1, (unsigned)chosen.Data2, (unsigned)chosen.Data3,
            chosen.Data4[0], chosen.Data4[1], chosen.Data4[2], chosen.Data4[3],
            chosen.Data4[4], chosen.Data4[5], chosen.Data4[6], chosen.Data4[7]);

    free(supported);
    // The Ex entry point, and it has to be this one. The plain nvEncGetEncodePresetConfig answers
    // NV_ENC_ERR_UNSUPPORTED_PARAM for the P1..P7 presets on this driver, because those presets are
    // defined together with a tuning mode and only the Ex form takes one. Both version fields are
    // set: the outer NV_ENC_PRESET_CONFIG and the NV_ENC_CONFIG nested inside it, and the driver
    // checks the nested one before it looks at the GUID.
    NV_ENC_PRESET_CONFIG preset;
    memset(&preset, 0, sizeof(preset));
    preset.version = NV_ENC_PRESET_CONFIG_VER;
    preset.presetCfg.version = NV_ENC_CONFIG_VER;
    st = c->api.nvEncGetEncodePresetConfigEx(c->encoder, *codecGuid, chosen, NV_ENC_TUNING_INFO_LOW_LATENCY, &preset);
    // Without it there is nothing to put the bitrate, the keyframe period and "no B pictures" into. A
    // session on the driver's own defaults opens, but its clips do not decode in capture order.
    if (st != NV_ENC_SUCCESS) { SetApiError(c, "nvEncGetEncodePresetConfigEx", st); Nvenc_Close(c); return -6; }

    NV_ENC_CONFIG* config = &preset.presetCfg;
    // Only the rate control changes; everything else stays as the driver chose it.
    //
    // averageBitRate and maxBitRate are in BITS PER SECOND, not kilobits. Dividing by 1000 here
    // asked for 6000 bits/sec, which the driver refused as impossible for 1080p -- and that
    // refusal, not something about the presets, is what the long run of UNSUPPORTED_PARAM was.
    //
    // VBR with room for half as much again, and a floor under the QP. Under plain CBR a picture that
    // hardly changes was refined far beyond what anybody can see, and the next keyframe found the budget
    // spent: on a page that is scrolled and stops, keyframes came out 3.5 dB worse than the picture before
    // them on average and 6.7 dB at worst, a visible blink once a second. With the floor the bits wait for
    // the keyframe, and with the headroom it can use them; the drop is gone.
    //
    // The average holds: 6 Mbit/s gave 6.2 on pure noise and 6.5 in a game. It was the same headroom under
    // CBR that wrote 1.6 times the bitrate. A high bitrate on easy content now stays below its setting,
    // because nothing is left to improve. The Linux encoder in nvenc_cuda.c uses the same numbers.
    config->rcParams.rateControlMode = NV_ENC_PARAMS_RC_VBR;
    config->rcParams.averageBitRate = (uint32_t)bitrateBps;
    config->rcParams.maxBitRate = (uint32_t)(bitrateBps * 1.5);
    config->rcParams.enableMinQP = 1;
    config->rcParams.minQP.qpIntra = 18;
    config->rcParams.minQP.qpInterP = 20;
    config->rcParams.minQP.qpInterB = 20;
    // One second of buffer, which is what the encoder expects for this mode, and matching
    // vbvInitialDelay so the first second is not spent filling an empty buffer. The old value
    // was bitrateBps / 2 -- half a second -- which is too tight to smooth a scene change and
    // leaves the controller permanently chasing the ceiling it was allowed but never meant to hit.
    config->rcParams.vbvBufferSize = (uint32_t)bitrateBps;
    config->rcParams.vbvInitialDelay = (uint32_t)bitrateBps;
    config->rcParams.zeroReorderDelay = 1;

    // One IDR per second, and that is not a quality setting: it is what makes an instant replay
    // possible at all. A clip is cut from the last N seconds of ring, and it can only start on an
    // IDR, so without periodic ones the only start point in the whole recording is the very first
    // frame. Left to the driver's own preset these arrive every few seconds -- long enough that
    // F9 loses several seconds of the window the user asked for, which is what was measured here.
    config->gopLength = fps;   // pictures in one GOP
    // No B frames, and that is a correctness requirement rather than a speed one. A B picture is
    // output AFTER the pictures it references have already gone out, so decode order stops
    // matching capture order -- and everything downstream (the capture-time FIFO, the ring, the
    // stts table built from those times) assumes they are the same thing. It showed up only on
    // HEVC, which is the codec the high-quality tuning mode puts B frames into by default:
    // every clip decoded with "Could not find ref with POC 45" while containing every single
    // picture the encoder had produced.
    config->frameIntervalP = 1;   // I P P -- no B pictures
    // One slice per picture, for the same reason: the muxer turns one sample into one picture,
    // so a picture split across slices would be written as several pictures, each claiming to be
    // a first slice, and the decoder would reject every one of them for referencing frames the
    // stream never delivered.
    if (hevc)
    {
        config->encodeCodecConfig.hevcConfig.sliceMode = 0;      // MB based slices
        config->encodeCodecConfig.hevcConfig.sliceModeData = 0;  // whole picture, one slice
    }
    // idrPeriod lives in the per-codec config, not in the shared one: H.264 and HEVC each carry
    // their own copy of the union, and asking for the wrong codec's field compiles nowhere and
    // silently means nothing if it did.
    if (hevc) config->encodeCodecConfig.hevcConfig.idrPeriod = fps;
    else      config->encodeCodecConfig.h264Config.idrPeriod = fps;
    // Tells the player which colours these are, so that it does not have to guess. NVENC converts the
    // RGB picture itself. Unlabelled, an RTX 5080 made it BT.601 at 640x384 and BT.709 from 1024x576
    // up; naming the matrix here made it BT.709 at every size.
    NV_ENC_CONFIG_H264_VUI_PARAMETERS* vui = hevc ? &config->encodeCodecConfig.hevcConfig.hevcVUIParameters
                                                  : &config->encodeCodecConfig.h264Config.h264VUIParameters;
    vui->videoSignalTypePresentFlag = 1;
    vui->videoFormat = NV_ENC_VUI_VIDEO_FORMAT_UNSPECIFIED;
    vui->videoFullRangeFlag = 0;
    vui->colourDescriptionPresentFlag = 1;
    vui->colourPrimaries = NV_ENC_VUI_COLOR_PRIMARIES_BT709;
    vui->transferCharacteristics = NV_ENC_VUI_TRANSFER_CHARACTERISTIC_BT709;
    vui->colourMatrix = NV_ENC_VUI_MATRIX_COEFFS_BT709;

    NV_ENC_INITIALIZE_PARAMS init;
    memset(&init, 0, sizeof(init));
    init.version = NV_ENC_INITIALIZE_PARAMS_VER;
    init.encodeGUID = *codecGuid;
    init.presetGUID = chosen;
    // Not the tuning the preset config above was asked for. LOW_LATENCY here was accepted by
    // nvEncInitializeEncoder and then every nvEncEncodePicture answered NV_ENC_ERR_UNSUPPORTED_PARAM.
    init.tuningInfo = NV_ENC_TUNING_INFO_HIGH_QUALITY;
    init.encodeWidth = width;
    init.encodeHeight = height;
    init.maxEncodeWidth = width;
    init.maxEncodeHeight = height;
    init.darWidth = width;
    init.darHeight = height;
    init.frameRateNum = fps;
    init.frameRateDen = 1;
    // enablePTD hands the I/P decision to the driver. With it at 0 the client is required to classify
    // every picture itself, and a classification the driver disagrees with is answered as
    // NV_ENC_ERR_UNSUPPORTED_PARAM rather than as a picture-type complaint. In this API generation
    // picType is an OUTPUT field, so a client cannot classify at all -- the encoder therefore keeps
    // the decision, and HEVC in particular rejects every frame when it is asked otherwise.
    init.enablePTD = 1;
    init.enableEncodeAsync = 0;   // synchronous: completionEvent stays NULL below
    // The other way a picture ends up in several slices. Left on automatic, the driver shares each 4K
    // HEVC picture between the engines of a GPU that has more than one, a slice for each. H.264 has no
    // such mode.
    if (hevc) init.splitEncodeMode = NV_ENC_SPLIT_DISABLE_MODE;
    init.encodeConfig = config;
    st = c->api.nvEncInitializeEncoder(c->encoder, &init);
    if (st != NV_ENC_SUCCESS) { SetApiError(c, "nvEncInitializeEncoder", st); Nvenc_Close(c); return -7; }

    // Only the version is set. Naming a size or a memory heap here is accepted by
    // nvEncCreateBitstreamBuffer and then makes every nvEncEncodePicture answer
    // NV_ENC_ERR_UNSUPPORTED_PARAM; the driver picks both itself, and this is what makes the
    // difference between a session that encodes and one that never produces a frame.
    NV_ENC_CREATE_BITSTREAM_BUFFER buffer;
    memset(&buffer, 0, sizeof(buffer));
    buffer.version = NV_ENC_CREATE_BITSTREAM_BUFFER_VER;
    st = c->api.nvEncCreateBitstreamBuffer(c->encoder, &buffer);
    if (st != NV_ENC_SUCCESS) { SetApiError(c, "nvEncCreateBitstreamBuffer", st); Nvenc_Close(c); return -8; }
    c->bitstream = buffer.bitstreamBuffer;

    char option[2];
    if (GetEnvironmentVariableA("CLIPPY_PROFILE", option, sizeof(option)) == 1 && option[0] == '1')
    {
        c->profile = (NvencProfile*)calloc(1, sizeof(NvencProfile));
        if (c->profile)
        {
            QueryPerformanceFrequency(&c->profile->frequency);
            c->profile->detailed = GetEnvironmentVariableA("CLIPPY_LATENCY", option, sizeof(option)) == 1 && option[0] == '1';
        }
    }

    *ppOut = c;
    return 0;
}
// ---------------------------------------------------------------------------
// Encode
// ---------------------------------------------------------------------------

static void Unregister(NvencContext* c)
{
    if (!c->registered) return;
    LARGE_INTEGER start;
    if (c->profile) QueryPerformanceCounter(&start);
    c->api.nvEncUnregisterResource(c->encoder, c->registered);
    if (c->profile) RecordCall(c->profile, &c->profile->unregistration, start, &c->profile->frame.unregisterTicks);
    c->texture->lpVtbl->Release(c->texture);
    c->registered = NULL;
    c->texture = NULL;
}

// Registers the texture unless it is the one of the previous picture. The frame pool rotates through
// its textures, so in motion this runs on nearly every picture. That costs about 0.03 ms, less than a
// cache of registrations is worth, and it is safe because no picture is in flight any more:
// Nvenc_EncodeTexture collects each one before it returns.
//
// The driver takes no reference to a registered texture. Without ours the capture can free it, and the
// next texture can get the same address: that one would pass for the registered one, and the driver
// then fails on it or never returns.
static int EnsureRegistered(NvencContext* c, void* pD3DTexture)
{
    if (c->registered && c->texture == pD3DTexture) return 0;
    Unregister(c);

    ID3D11Texture2D* tex = (ID3D11Texture2D*)pD3DTexture;

    // The dimensions come from the session rather than from ID3D11Texture2D_GetDesc. That helper is
    // declared as an inline function in d3d11.h and only exists under C++, so in a C translation unit
    // there is nothing to call and it does not link. The session dimensions are also the correct ones:
    // the encoder was initialised for exactly this size, and the caller allocates the texture to match.
    NV_ENC_REGISTER_RESOURCE rp;
    memset(&rp, 0, sizeof(rp));
    rp.version = NV_ENC_REGISTER_RESOURCE_VER;
    rp.resourceType = NV_ENC_INPUT_RESOURCE_TYPE_DIRECTX;
    rp.width = c->width;
    rp.height = c->height;
    rp.pitch = 0;   // NV_ENC_REGISTER_RESOURCE::pitch is documented as 0 for DIRECTX resources. A real
                     // pitch here is accepted by nvEncRegisterResource but leaves the encoder
                     // state inconsistent, and the next nvEncEncodePicture answers
                     // NV_ENC_ERR_UNSUPPORTED_PARAM with nothing pointing back here.
    rp.bufferUsage = NV_ENC_INPUT_IMAGE;
    rp.subResourceIndex = 0;
    // ARGB is word-ordered A8R8G8B8, which is the memory layout of a D3D11 BGRA8 texture. NVENC does
    // the colour conversion in silicon, so this path needs neither NV12 nor a video processor.
    rp.bufferFormat = NV_ENC_BUFFER_FORMAT_ARGB;
    rp.resourceToRegister = tex;

    LARGE_INTEGER start;
    if (c->profile) QueryPerformanceCounter(&start);
    NVENCSTATUS st = c->api.nvEncRegisterResource(c->encoder, &rp);
    if (c->profile) RecordCall(c->profile, &c->profile->registration, start, &c->profile->frame.registerTicks);
    if (st != NV_ENC_SUCCESS) { SetApiError(c, "nvEncRegisterResource", st); return -20; }

    c->registered = rp.registeredResource;
    c->texture = tex;
    tex->lpVtbl->AddRef(tex);
    return 0;
}

static void Unmap(NvencContext* c, NV_ENC_INPUT_PTR input)
{
    LARGE_INTEGER start;
    if (c->profile) QueryPerformanceCounter(&start);
    c->api.nvEncUnmapInputResource(c->encoder, input);
    if (c->profile) RecordCall(c->profile, &c->profile->unmap, start, &c->profile->frame.unmapTicks);
}

int Nvenc_EncodeTexture(NvencContext* c, void* pD3DTexture, int64_t ts,
                        uint8_t* pOut, int maxOutSize, int* pIsKeyframe, int forceIdr)
{
    if (!c || !pD3DTexture || !pOut || maxOutSize <= 0) { SetError("null argument"); return -1; }
    if (pIsKeyframe) *pIsKeyframe = 0;

    NvencProfile* profile = c->profile;
    FrameProfile* frame = profile && profile->detailed ? &profile->frame : NULL;
    if (frame) memset(frame, 0, sizeof(*frame));

    int rc = EnsureRegistered(c, pD3DTexture);
    if (rc != 0) return rc;

    int isIdr = 0;
    void* out = c->bitstream;

    NV_ENC_MAP_INPUT_RESOURCE map;
    memset(&map, 0, sizeof(map));
    map.version = NV_ENC_MAP_INPUT_RESOURCE_VER;
    map.registeredResource = c->registered;
    LARGE_INTEGER start;
    if (profile) QueryPerformanceCounter(&start);
    NVENCSTATUS st = c->api.nvEncMapInputResource(c->encoder, &map);
    if (profile) RecordCall(profile, &profile->map, start, &profile->frame.mapTicks);
    if (st != NV_ENC_SUCCESS) { SetApiError(c, "nvEncMapInputResource", st); return -21; }

    NV_ENC_PIC_PARAMS pic;
    memset(&pic, 0, sizeof(pic));
    pic.version = NV_ENC_PIC_PARAMS_VER;
    pic.inputBuffer = map.mappedResource;
    pic.outputBitstream = out;
    pic.bufferFmt = NV_ENC_BUFFER_FORMAT_ARGB;
    // inputWidth / inputHeight deliberately NOT set: zeroing them is the only variant that has
    // ever got nvEncEncodePicture to return NV_ENC_SUCCESS on this driver, for all 30 frames.
    // Setting them to the frame size, which the header describes as the normal thing to do,
    // is answered with NV_ENC_ERR_UNSUPPORTED_PARAM.
    pic.pictureStruct = NV_ENC_PIC_STRUCT_FRAME;   // 1 = progressive
    pic.completionEvent = NULL;                     // synchronous mode
    // The caller asks for this once enough CAPTURE time has gone by since the last IDR. idrPeriod
    // counts pictures, and on a still screen sixty pictures can take minutes to arrive.
    if (forceIdr) pic.encodePicFlags = NV_ENC_PIC_FLAG_FORCEIDR;

    if (profile) QueryPerformanceCounter(&start);
    st = c->api.nvEncEncodePicture(c->encoder, &pic);
    if (profile) RecordCall(profile, &profile->encode, start, &profile->frame.encodeTicks);
    if (frame) frame->submitAt = start.QuadPart;
    if (st != NV_ENC_SUCCESS)
    {
        Unmap(c, map.mappedResource);
        SetApiError(c, "nvEncEncodePicture", st);
        return -22;
    }

    // Encoding is asynchronous: EncodePicture returns once the work is queued. The input resource
    // stays mapped until the bytes have actually been collected, because NVENC still holds a
    // reference to it for the whole encode; unmapping here is a use-after-free that happens to
    // survive on some drivers. doNotWait is false so the lock waits for the hardware rather than
    // returning empty and leaving the caller with a frame it can never recover.
    int copied = 0;
    int tooLarge = 0;
    for (int attempt = 0; attempt < 500 && copied == 0 && !tooLarge; attempt++)
    {
        NV_ENC_LOCK_BITSTREAM lock;
        memset(&lock, 0, sizeof(lock));
        lock.version = NV_ENC_LOCK_BITSTREAM_VER;
        lock.outputBitstream = out;   // [in]: the buffer belonging to the frame just submitted
        lock.doNotWait = 0;

        // Cycles show how much work ran on this thread during the wait. They
        // cannot separate a driver sleep from a runnable, descheduled thread.
        ULONG64 before = 0, after;
        if (frame && !QueryThreadCycleTime(GetCurrentThread(), &before)) frame->lockCycles = -1;
        if (profile) QueryPerformanceCounter(&start);
        st = c->api.nvEncLockBitstream(c->encoder, &lock);
        if (profile)
        {
            int64_t end = RecordCall(profile, &profile->lock, start, &profile->frame.lockTicks);
            if (frame)
            {
                frame->attempts++;
                if (st == NV_ENC_SUCCESS && lock.bitstreamSizeInBytes > 0) frame->readyAt = end;
                if (frame->lockCycles >= 0 && QueryThreadCycleTime(GetCurrentThread(), &after) && after >= before)
                    frame->lockCycles += (int64_t)(after - before);
                else frame->lockCycles = -1;
            }
        }
        if (st == NV_ENC_SUCCESS)
        {
            if (lock.bitstreamSizeInBytes > 0 && (int)lock.bitstreamSizeInBytes <= maxOutSize)
            {
                memcpy(pOut, lock.bitstreamBufferPtr, lock.bitstreamSizeInBytes);
                copied = (int)lock.bitstreamSizeInBytes;
                // Read back rather than assumed: with enablePTD the driver places IDRs of its own.
                isIdr = (lock.pictureType == NV_ENC_PIC_TYPE_IDR);
            }
            else if (lock.bitstreamSizeInBytes > 0)
            {
                SetError("bitstream is %u bytes, does not fit in %d", lock.bitstreamSizeInBytes, maxOutSize);
                // Asking again cannot shrink it, and the caller matches on this message to grow its buffer.
                tooLarge = 1;
            }
            if (profile) QueryPerformanceCounter(&start);
            c->api.nvEncUnlockBitstream(c->encoder, out);
            if (profile) RecordCall(profile, &profile->unlock, start, &profile->frame.unlockTicks);
        }
        else if (st != NV_ENC_ERR_NEED_MORE_INPUT)
        {
            SetApiError(c, "nvEncLockBitstream", st);
            break;
        }
    }

    Unmap(c, map.mappedResource);

    if (copied == 0 && !tooLarge && (st == NV_ENC_SUCCESS || st == NV_ENC_ERR_NEED_MORE_INPUT))
        SetError("no bitstream after 500 attempts");
    if (pIsKeyframe) *pIsKeyframe = isIdr;
    return copied;
}

// ---------------------------------------------------------------------------
// Close
// ---------------------------------------------------------------------------

void Nvenc_Close(NvencContext* c)
{
    if (!c) return;
    Unregister(c);
    if (c->bitstream) c->api.nvEncDestroyBitstreamBuffer(c->encoder, c->bitstream);
    if (c->encoder) c->api.nvEncDestroyEncoder(c->encoder);
    if (c->dll) FreeLibrary(c->dll);
    if (c->profile)
    {
        ReportCalls(c->profile, "unregister", &c->profile->unregistration);
        ReportCalls(c->profile, "register", &c->profile->registration);
        ReportCalls(c->profile, "map", &c->profile->map);
        ReportCalls(c->profile, "encode", &c->profile->encode);
        ReportCalls(c->profile, "lock", &c->profile->lock);
        ReportCalls(c->profile, "unlock", &c->profile->unlock);
        ReportCalls(c->profile, "unmap", &c->profile->unmap);
        free(c->profile);
    }
    free(c);
}
