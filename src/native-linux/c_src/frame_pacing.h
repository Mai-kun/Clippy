#ifndef FRAME_PACING_H
#define FRAME_PACING_H

// Which pictures are taken, when one has to be a keyframe and when a still screen needs more copies of
// its last picture. Pure arithmetic on CLOCK_MONOTONIC seconds, with no PipeWire or NVENC in it.

// The encoder's own keyframe period counts pictures, so wherever they are missing keyframes end up far
// apart, and a clip can only start on one. From 30 fps on, which the repeats see to, that period (60
// pictures) comes first; this limit is the same 2 s the Windows encoder uses, because a shorter one
// visibly softens the image: the bit budget is per picture and a keyframe needs most of it.
#define MAX_IDR_INTERVAL_SEC 2.0

// What the repeats make up for at most, in one go, after nothing ran for a while.
#define LONGEST_CATCH_UP_SEC 0.25

// At 120 or 240 Hz a refresh falls exactly on the due time, and a jitter of microseconds would take now
// that one and now the next.
#define PACING_SLACK_SEC 0.002

typedef struct {
    double last_idr;     // 0 until the first keyframe
    double last_picture; // 0 until the first picture
    double next_due;     // when the next picture of the compositor may be taken
} FramePacing;

// Lets through as many pictures as arrive, but on average no more than one per period. Measured from
// the last admitted picture instead, a 144 Hz screen came out at 48 fps, because every wait was rounded
// up to a whole number of its refreshes. A picture that comes late leaves the next one up to one period
// of credit and never more, so a pause is not followed by a burst. The capture on Windows has the same
// rule in src/Capture/FrameLimiter.cs. A change here belongs there too.
static inline int frame_pacing_admit(FramePacing* p, double now, double period) {
    if (now < p->next_due - PACING_SLACK_SEC) return 0;
    p->next_due = p->next_due + period > now ? p->next_due + period : now;
    return 1;
}

static inline int frame_pacing_idr_due(const FramePacing* p, double now) {
    return now - p->last_idr >= MAX_IDR_INTERVAL_SEC;
}

// A compositor sends nothing while nothing changes, but NVENC grants bits per picture and not per second.
// What the screen does not deliver is budget lost, and keyframes too small to be sharp. So the last
// picture is encoded again from a gap of two periods on. Repeats and new pictures together then never
// exceed one per period, which is the rate NVENC is told, and content of 30 fps and up is left as it is.
//
// Gives the time of the next repeat, or 0 when none is due. The capture on Windows has the same rule in
// src/Capture/FrameRepeater.cs. A change here belongs there too.
static inline double frame_pacing_repeat_at(const FramePacing* p, double now, double period) {
    if (p->last_picture == 0.0 || now - p->last_picture < 2 * period) return 0.0;
    double next = p->last_picture + period;
    return next > now - LONGEST_CATCH_UP_SEC ? next : now - LONGEST_CATCH_UP_SEC;
}

static inline void frame_pacing_encoded(FramePacing* p, double now, int is_keyframe) {
    p->last_picture = now;
    if (is_keyframe) p->last_idr = now;
}

#endif // FRAME_PACING_H
