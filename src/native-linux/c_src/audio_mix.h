#ifndef AUDIO_MIX_H
#define AUDIO_MIX_H

#include <stdint.h>
#include <stddef.h>
#include <string.h>

// The microphone queue and the gap arithmetic of the audio capture, with no PipeWire in them.
// Counts are int16 values of interleaved 48 kHz stereo unless a name says frames.

#define AUDIO_RATE 48000
#define AUDIO_CHANNELS 2
#define AUDIO_FRAME_VALUES (1024 * AUDIO_CHANNELS) // one AAC frame

// Two of PipeWire's largest quanta (8192 frames): a whole one may arrive while the previous one is
// still waiting for the system sound.
#define MIC_FIFO_VALUES (16384 * AUDIO_CHANNELS)

// About 10 s of AAC frames, long enough for scheduling jitter to show up in the minimum.
#define MIC_TRIM_FRAMES 470

typedef struct {
    int16_t data[MIC_FIFO_VALUES];
    size_t head;
    size_t count;
    size_t spare;      // the least that was left over after a mix in the current window
    int window;
} MicFifo;

static inline void mic_fifo_drop(MicFifo* f, size_t values) {
    f->head = (f->head + values) % MIC_FIFO_VALUES;
    f->count -= values;
}

// Queues microphone samples. When nothing takes them (no system sound is arriving) the oldest go.
static inline void mic_fifo_push(MicFifo* f, const int16_t* pcm, size_t values) {
    if (values > MIC_FIFO_VALUES) {
        pcm += values - MIC_FIFO_VALUES;
        values = MIC_FIFO_VALUES;
    }
    if (f->count + values > MIC_FIFO_VALUES) mic_fifo_drop(f, f->count + values - MIC_FIFO_VALUES);

    size_t tail = (f->head + f->count) % MIC_FIFO_VALUES;
    size_t first = MIC_FIFO_VALUES - tail;
    if (first > values) first = values;
    memcpy(f->data + tail, pcm, first * sizeof(int16_t));
    memcpy(f->data, pcm + first, (values - first) * sizeof(int16_t));
    f->count += values;
}

// Adds one AAC frame of microphone to a frame of system sound that is about to be encoded. With less
// than a whole frame queued it adds nothing: the samples wait for the next one, so a late packet
// costs one hole instead of a hole in every frame. A silent or stalled microphone therefore leaves
// the system sound exactly as it came.
static inline void mic_fifo_mix(MicFifo* f, int16_t* pcm) {
    if (f->count < AUDIO_FRAME_VALUES) {
        f->spare = 0;
    } else {
        for (size_t i = 0; i < AUDIO_FRAME_VALUES; i++) {
            int32_t mixed = (int32_t)pcm[i] + f->data[(f->head + i) % MIC_FIFO_VALUES];
            if (mixed > 32767) mixed = 32767;
            if (mixed < -32768) mixed = -32768;
            pcm[i] = (int16_t)mixed;
        }
        mic_fifo_drop(f, AUDIO_FRAME_VALUES);
        if (f->window == 0 || f->count < f->spare) f->spare = f->count;
    }

    // Whatever stayed queued through the whole window is not covering any jitter, it only makes the
    // voice late: a backlog from before the system sound started, or a microphone whose own clock
    // runs a little fast.
    if (++f->window >= MIC_TRIM_FRAMES) {
        if (f->spare >= AUDIO_FRAME_VALUES) mic_fifo_drop(f, f->spare);
        f->window = 0;
        f->spare = 0;
    }
}

// How many frames of silence are owed before a packet that has just arrived. A packet carries the
// sound since the previous one, so its own length is not a gap: measured from arrival to arrival, a
// quantum of 2048 frames (42.7 ms) looked like a hole every single time.
static inline int64_t audio_missing_frames(int64_t since_last_packet_ns, int64_t packet_frames) {
    int64_t gap_ns = since_last_packet_ns - packet_frames * 1000000000LL / AUDIO_RATE;
    if (gap_ns <= 40000000LL) return 0;                 // scheduling jitter
    if (gap_ns > 1000000000LL) gap_ns = 1000000000LL;   // the managed clock steps over the rest
    return gap_ns * AUDIO_RATE / 1000000000LL;
}

#endif // AUDIO_MIX_H
