#define _GNU_SOURCE
#include "pipewire_video.h"
#include "nvenc_cuda.h"
#include "frame_pacing.h"
#include <pipewire/pipewire.h>
#include <spa/param/video/format-utils.h>
#include <spa/param/video/raw-utils.h>
#include <spa/buffer/buffer.h>
#include <sys/mman.h>
#include <time.h>
#include <unistd.h>
#include <stdlib.h>
#include <string.h>
#include <stdio.h>

// Pictures in a row that may fail to encode, a second of them in motion. After that the session is lost,
// to a suspend for example, and only a new one helps.
#define MAX_ENCODE_FAILURES 60

// How long the start waits for a first picture. Only a stream that neither works nor fails takes it all.
#define START_WAIT_SEC 3

typedef struct {
    struct pw_thread_loop* loop;
    struct pw_context* context;
    struct pw_core* core;
    struct pw_stream* stream;
    struct spa_hook stream_listener;
    struct spa_source* repeat_timer;

    void* nvenc;
    int width;
    int height;
    int fps;
    FramePacing pacing;

    clippy_video_packet_cb callback;
    void* user_data;

    int encode_failures; // in a row
    int starting;        // clippy_pipewire_video_start is waiting to see how the stream turns out
    int active;
} PipeWireVideoStream;

static double monotonic_seconds(void) {
    struct timespec now;
    clock_gettime(CLOCK_MONOTONIC, &now);
    return (double)now.tv_sec + (double)now.tv_nsec * 1e-9;
}

// This stream will deliver nothing more. During the start that is the answer the start is waiting for.
// Later it is reported to the managed side, by the callback with no data. That runs on the loop thread,
// so the managed side must only take a note: stopping the stream joins this very thread. Clearing active
// makes it a one-time report and ends the repeats of the last picture, which would otherwise pass for a
// live screen.
static void stream_ended(PipeWireVideoStream* s) {
    s->active = 0;
    if (s->starting) pw_thread_loop_signal(s->loop, false);
    else if (s->callback) s->callback(s->user_data, NULL, 0, 0, 0.0);
}

// Where the first picture fails there is no reason to expect anything of the second.
static void picture_failed(PipeWireVideoStream* s, const char* what, int code) {
    if (s->encode_failures++ == 0) {
        fprintf(stderr, "[libclippy_linux] %s (code %d, driver status %d)\n", what, code, nvenc_cuda_last_status(s->nvenc));
    }
    if (s->pacing.last_picture == 0.0 || s->encode_failures >= MAX_ENCODE_FAILURES) stream_ended(s);
}

// Encodes one picture and hands it over. pixels NULL repeats the previous one.
static void encode_picture(PipeWireVideoStream* s, const uint8_t* pixels, uint32_t stride, double cur_time) {
    const uint8_t* bitstream = NULL;
    uint32_t bitstream_len = 0;
    int is_keyframe = 0;

    int res = nvenc_cuda_encode(s->nvenc, pixels, stride, frame_pacing_idr_due(&s->pacing, cur_time),
                               &bitstream, &bitstream_len, &is_keyframe);
    if (res != 0) {
        picture_failed(s, "a picture could not be encoded", res);
        return;
    }

    s->encode_failures = 0;
    if (bitstream_len > 0) {
        frame_pacing_encoded(&s->pacing, cur_time, is_keyframe);
        if (s->callback) s->callback(s->user_data, bitstream, bitstream_len, is_keyframe, cur_time);
        if (s->starting) pw_thread_loop_signal(s->loop, false);
    }
    nvenc_cuda_unlock_bitstream(s->nvenc);
}

// Runs on the loop thread, like on_video_process, so the two never encode at the same time and the
// clock they read only goes forward. The throttle does not count these repeats: the first change after
// a pause must not be dropped for following one.
//
// Only a stream that is running may repeat. When the desktop takes the screen away, at a lock screen for
// one, the stream pauses, and its last picture would go on as if somebody were looking at it.
static void on_repeat_timer(void* data, uint64_t expirations) {
    (void)expirations;
    PipeWireVideoStream* s = (PipeWireVideoStream*)data;
    if (!s->active || pw_stream_get_state(s->stream, NULL) != PW_STREAM_STATE_STREAMING) return;

    // More than one when the timer came late. A picture that failed leaves last_picture where it was, and
    // the next try is up to the next expiration.
    double now = monotonic_seconds();
    double at;
    while (s->active && (at = frame_pacing_repeat_at(&s->pacing, now, 1.0 / s->fps)) > 0.0) {
        encode_picture(s, NULL, 0, at);
        if (s->pacing.last_picture != at) break;
    }
}

static void on_video_process(void* data) {
    PipeWireVideoStream* s = (PipeWireVideoStream*)data;
    if (!s || !s->active || !s->stream) return;

    struct pw_buffer* b = pw_stream_dequeue_buffer(s->stream);
    if (!b) return;

    struct spa_buffer* buf = b->buffer;
    if (!buf || buf->n_datas == 0) {
        pw_stream_queue_buffer(s->stream, b);
        return;
    }

    double cur_time = monotonic_seconds();

    if (!frame_pacing_admit(&s->pacing, cur_time, 1.0 / s->fps)) {
        pw_stream_queue_buffer(s->stream, b);
        return;
    }

    uint8_t* data_ptr = (uint8_t*)buf->datas[0].data;
    int mapped = 0;
    size_t map_size = 0;

    if (!data_ptr && buf->datas[0].fd >= 0) {
        map_size = buf->datas[0].maxsize > 0 ? buf->datas[0].maxsize : (size_t)s->width * s->height * 4;
        data_ptr = (uint8_t*)mmap(NULL, map_size, PROT_READ, MAP_SHARED, buf->datas[0].fd, buf->datas[0].mapoffset);
        if (data_ptr != MAP_FAILED) {
            mapped = 1;
        } else {
            data_ptr = NULL;
        }
    }

    if (data_ptr) {
        uint32_t stride = buf->datas[0].chunk->stride;
        if (stride == 0) stride = s->width * 4;
        uint32_t offset = buf->datas[0].chunk->offset;

        encode_picture(s, data_ptr + offset, stride, cur_time);

        if (mapped) {
            munmap(data_ptr, map_size);
        }
    } else {
        picture_failed(s, "a picture came without readable pixels", 0);
    }

    pw_stream_queue_buffer(s->stream, b);
}

// A stream that is being stopped has active cleared already: destroying it ends in UNCONNECTED too, and
// nobody needs to hear about that.
static void on_video_state_changed(void* data, enum pw_stream_state old, enum pw_stream_state state, const char* error) {
    (void)old;
    PipeWireVideoStream* s = (PipeWireVideoStream*)data;
    if (!s) return;
    if (state == PW_STREAM_STATE_STREAMING) {
        fprintf(stderr, "[libclippy_linux] Video Stream state: STREAMING\n");
    } else if (s->active && (state == PW_STREAM_STATE_ERROR || state == PW_STREAM_STATE_UNCONNECTED)) {
        fprintf(stderr, "[libclippy_linux] Video Stream %s: %s\n",
                state == PW_STREAM_STATE_ERROR ? "ERROR" : "UNCONNECTED", error ? error : "no reason given");
        stream_ended(s);
    }
}

static const struct pw_stream_events video_stream_events = {
    PW_VERSION_STREAM_EVENTS,
    .process = on_video_process,
    .state_changed = on_video_state_changed,
};

int clippy_pipewire_video_start(int pw_fd, uint32_t node_id, int width, int height, int fps,
                                int bitrate_bps, int is_hevc, clippy_video_packet_cb cb,
                                void* user_data, void** out_stream) {
    if (!out_stream || pw_fd < 0 || width <= 0 || height <= 0) return -1;
    *out_stream = NULL;

    PipeWireVideoStream* s = (PipeWireVideoStream*)calloc(1, sizeof(PipeWireVideoStream));
    if (!s) return -2;

    s->width = width;
    s->height = height;
    s->fps = fps > 0 ? fps : 60;
    s->callback = cb;
    s->user_data = user_data;

    // 1. Initialize NVENC encoder
    int nv_res = nvenc_cuda_create(width, height, s->fps, bitrate_bps, is_hevc, &s->nvenc);
    if (nv_res != 0) {
        free(s);
        return -3; // NVENC init failure -> trigger fallback in C#
    }

    // 2. Initialize PipeWire
    pw_init(NULL, NULL);

    s->loop = pw_thread_loop_new("clippy-video-loop", NULL);
    if (!s->loop) {
        nvenc_cuda_destroy(s->nvenc);
        free(s);
        return -4;
    }

    if (pw_thread_loop_start(s->loop) < 0) {
        pw_thread_loop_destroy(s->loop);
        nvenc_cuda_destroy(s->nvenc);
        free(s);
        return -5;
    }

    pw_thread_loop_lock(s->loop);

    s->context = pw_context_new(pw_thread_loop_get_loop(s->loop), NULL, 0);
    if (!s->context) {
        pw_thread_loop_unlock(s->loop);
        clippy_pipewire_video_stop(s);
        return -6;
    }

    int fd = dup(pw_fd);
    if (fd < 0) {
        pw_thread_loop_unlock(s->loop);
        clippy_pipewire_video_stop(s);
        return -7;
    }

    s->core = pw_context_connect_fd(s->context, fd, NULL, 0);
    if (!s->core) {
        pw_thread_loop_unlock(s->loop);
        clippy_pipewire_video_stop(s);
        return -8;
    }

    // The portal names its stream by node id, which goes into pw_stream_connect. PW_KEY_TARGET_OBJECT
    // would look the same number up among the object serials, find another node or none, and win.
    struct pw_properties* props = pw_properties_new(
        PW_KEY_MEDIA_TYPE, "Video",
        PW_KEY_MEDIA_CATEGORY, "Capture",
        PW_KEY_MEDIA_ROLE, "Screen",
        NULL
    );

    s->stream = pw_stream_new(s->core, "Clippy Screen Capture", props);
    if (!s->stream) {
        pw_thread_loop_unlock(s->loop);
        clippy_pipewire_video_stop(s);
        return -9;
    }

    pw_stream_add_listener(s->stream, &s->stream_listener, &video_stream_events, s);

    // The rate has to be a range that includes 0/1. Compositors announce exactly that, for "whenever
    // something changes", and two fixed values that differ are no match. Reaching the wanted rate is
    // left to the throttle in on_video_process.
    uint8_t buffer[1024];
    struct spa_pod_builder b = SPA_POD_BUILDER_INIT(buffer, sizeof(buffer));
    const struct spa_pod* params[1];
    params[0] = spa_pod_builder_add_object(&b,
        SPA_TYPE_OBJECT_Format, SPA_PARAM_EnumFormat,
        SPA_FORMAT_mediaType, SPA_POD_Id(SPA_MEDIA_TYPE_video),
        SPA_FORMAT_mediaSubtype, SPA_POD_Id(SPA_MEDIA_SUBTYPE_raw),
        SPA_FORMAT_VIDEO_format, SPA_POD_CHOICE_ENUM_Id(3, SPA_VIDEO_FORMAT_BGRx, SPA_VIDEO_FORMAT_BGRx, SPA_VIDEO_FORMAT_BGRA),
        SPA_FORMAT_VIDEO_size, SPA_POD_Rectangle(&SPA_RECTANGLE(width, height)),
        SPA_FORMAT_VIDEO_framerate, SPA_POD_CHOICE_RANGE_Fraction(&SPA_FRACTION(s->fps, 1), &SPA_FRACTION(0, 1), &SPA_FRACTION(1000, 1)));

    int conn_res = pw_stream_connect(s->stream,
                                     PW_DIRECTION_INPUT,
                                     node_id,
                                     PW_STREAM_FLAG_AUTOCONNECT | PW_STREAM_FLAG_MAP_BUFFERS,
                                     params, 1);

    if (conn_res < 0) {
        pw_thread_loop_unlock(s->loop);
        clippy_pipewire_video_stop(s);
        return -9;
    }

    // About once per picture.
    s->repeat_timer = pw_loop_add_timer(pw_thread_loop_get_loop(s->loop), on_repeat_timer, s);
    if (s->repeat_timer) {
        struct timespec period = { .tv_sec = 0, .tv_nsec = 16000000 };
        pw_loop_update_timer(pw_thread_loop_get_loop(s->loop), s->repeat_timer, &period, &period, false);
    }

    // Connecting only starts the negotiation, and nothing that goes wrong from here on is an error of
    // the call above. So the outcome is awaited: the caller has other ways to capture and tries them
    // only when this returns a failure. The wait releases the lock, and the loop thread goes on. A stream
    // that runs without a picture is taken for a still screen whose compositor waits for a change.
    s->active = 1;
    s->starting = 1;
    while (s->active && s->pacing.last_picture == 0.0) {
        if (pw_thread_loop_timed_wait(s->loop, START_WAIT_SEC) != 0) break;
    }
    s->starting = 0;
    int alive = s->active && (s->pacing.last_picture > 0.0 ||
                              pw_stream_get_state(s->stream, NULL) == PW_STREAM_STATE_STREAMING);
    pw_thread_loop_unlock(s->loop);
    if (!alive) {
        clippy_pipewire_video_stop(s);
        return -10;
    }

    *out_stream = s;
    return 0;
}

int clippy_pipewire_video_get_sequence_params(void* stream, const uint8_t** out_params, uint32_t* out_size) {
    if (!stream || !out_params || !out_size) return -1;
    PipeWireVideoStream* s = (PipeWireVideoStream*)stream;
    return nvenc_cuda_get_sequence_params(s->nvenc, out_params, out_size);
}

void clippy_pipewire_video_stop(void* stream) {
    if (!stream) return;
    PipeWireVideoStream* s = (PipeWireVideoStream*)stream;

    if (s->loop) {
        pw_thread_loop_lock(s->loop);
        s->active = 0;
        if (s->repeat_timer) {
            pw_loop_destroy_source(pw_thread_loop_get_loop(s->loop), s->repeat_timer);
            s->repeat_timer = NULL;
        }
        if (s->stream) {
            pw_stream_destroy(s->stream);
            s->stream = NULL;
        }
        if (s->core) {
            pw_core_disconnect(s->core);
            s->core = NULL;
        }
        if (s->context) {
            pw_context_destroy(s->context);
            s->context = NULL;
        }
        pw_thread_loop_unlock(s->loop);
        pw_thread_loop_stop(s->loop);
        pw_thread_loop_destroy(s->loop);
        s->loop = NULL;
    }

    if (s->nvenc) {
        nvenc_cuda_destroy(s->nvenc);
        s->nvenc = NULL;
    }

    free(s);
}
