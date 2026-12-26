#ifndef FRAME_PACING_H
#define FRAME_PACING_H

// Which pictures are taken, when one has to be a keyframe and when a still screen needs one more copy
// of its last picture. Pure arithmetic on CLOCK_MONOTONIC seconds, with no PipeWire or NVENC in it.

// The encoder's own keyframe period counts pictures, so on a screen that delivers a few of them per
// second keyframes end up minutes apart, and a clip can only start on one. Above 30 fps that period
// (60 pictures) comes first; this limit is the same 2 s the Windows encoder uses, because a shorter
// one visibly softens a still image: the bit budget is per picture and a keyframe needs most of it.
#define MAX_IDR_INTERVAL_SEC 2.0

// A compositor sends nothing while nothing changes. gst's keepalive-time=1000 is the same second.
#define KEEPALIVE_SEC 1.0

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

static inline int frame_pacing_keepalive_due(const FramePacing* p, double now) {
    return p->last_picture > 0.0 && now - p->last_picture >= KEEPALIVE_SEC;
}

static inline void frame_pacing_encoded(FramePacing* p, double now, int is_keyframe) {
    p->last_picture = now;
    if (is_keyframe) p->last_idr = now;
}

#endif // FRAME_PACING_H
