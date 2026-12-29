# Linux export during Pause

The [extra HEVC Hybrid request](final-verification-118.md#exports-and-recovery)
was refused before the export reached the muxer. The F9 clip immediately
before it was published successfully. No loss of an accepted export was
reproduced. No recorder or muxer change was needed.

## What the original log establishes

In the Xvfb run, the tray pause request was logged at 297.74 s and the IPC
error at 297.75 s. These rounded times do not establish thread ordering.
The IPC response `ERR export failed, see the console` means
[`RunExport`](../src/Platform/LinuxPlatformBackend.cs#L878) obtained the slot
and `ExportClip` returned null. A busy slot, a stale trigger at entry or an
exception would have returned a different response.

The [snapshot checks](../src/Platform/LinuxPlatformBackend.cs#L957) establish
the acceptance boundary. The recorder takes the format and stream generation,
selects both tracks, validates the stream generation, checks the recording
generation again and checks the video source. A snapshot is tentative until
those checks succeed. The next call is [`ClipBuilder.Build`](../src/Muxing/ClipBuilder.cs).
It prints either a missing-keyframe message or an alignment line before
publication. Neither appears between the previous save and the IPC error.
The recorded path therefore stopped before acceptance. The old log cannot
distinguish which guard refused it or whether a provisional slice existed.
The IPC text is generic even when only the notification contains the reason.

## Deterministic check

Used a temporary managed Linux build of `b120c53` compiled through BuildMgr.
The probe ran under WSL with private namespaces, temporary storage and no
display. It reused HEVC and AAC packets from the successful F9 file, without
re-encoding. Each trial supplied 179 seconds of synthetic timestamps ending
just before the save, 10,740 video pictures and 8,391 AAC packets. The
180-second request crossed both Hybrid spool tails and the 32-second RAM head.
This tests export ownership independently of producer startup and GPU behavior.

The probe stopped the actual recorder or its disk worker at the points below.
Each case ran three times per applicable mode. For the Pause cases it advanced
the recording generation twice, checked fresh empty rings and new Hybrid
writers, then released the barrier. A separate format change exercised stream
and video spool invalidation before the ordinary lifecycle reset.

| Barrier or control | Hybrid | Only RAM | Result |
|---|---:|---:|---|
| Save before Pause | 3 | 3 | Published |
| Slot reserved, before export checks | 3 | 3 | Refused |
| Format selected, before slice | 3 | 3 | Refused |
| Video or audio disk read blocked | 6 | — | Refused while worker remained blocked |
| Both tracks selected, before final checks | 3 | 3 | Refused |
| Accepted, before mux | 3 | 3 | Published |
| Temporary file open, before write | 3 | 3 | Published |
| Temporary file closed, before rename | 3 | 3 | Published |
| Stream format changed before slice | 3 | 3 | Refused |

All 54 trials passed. The 24 Pause refusals sent a forced visual
`Clip Not Saved` payload with `Recording changed, try again`. The six format
resets reported `The screen capture is restarting`. The probe inspected the
presenter payload, without rendering it. No refusal created a final or partial
file. Stale triggers were also rejected after each cycle.

* The pending Hybrid read returned within the 1.5-second assertion while the
  disk worker was held. Stop marks the spool disposed and wakes waiters.
  A format reset instead increments the video spool generation. All old
  workers joined after release and new writers began at generation zero.
* A test ledger tracked pooled arrays and overwrote returned bytes. All
  selected payloads remained intact across retirement. Hybrid owned copies,
  while the retired RAM snapshot retained all 19,131 borrowed arrays outside
  the pool until disposal. Snapshot lists emptied and the export slot was
  released. No double return was observed.
* All 18 accepted transition saves matched the six controls. The final name
  stayed absent at both file barriers and no temporary files remained.
  All 24 MP4s had SHA-256
  `aa42be81e9e9cd92b7d1ea82b6693cd04d964cd913c6ee9615bfe5d5f9189f28`.
  The single distinct file decoded fully with FFmpeg `-xerror`. Both tracks
  began at zero with contiguous, strictly increasing timestamps. The first
  picture was a keyframe.

Local test code, logs, digest list and decode checks are under the ignored
`artifacts/isolated/export-pause/` directory. No test hooks were added to
the shipping binary.

## Permanent regression checks

`--test-linux` exercises the following cases with synthetic HEVC and AAC
packets covering 40 seconds. The recorder's stopwatch is stopped at zero
and timestamps run from −40 to 0 so no wall-clock sleep or capture device
is needed. Both tracks extend beyond the 32-second Hybrid RAM head.

* With a video or audio disk read held, a second request saw a busy slot.
  Pause woke the first request before the worker was released. The presenter
  received `Recording changed, try again`. Changing HEVC to H.264 and back
  during a video read instead reported `The screen capture is restarting`.
  All three refusals released the slot and left the directory empty.
* A regular file blocking the output directory caused a real write failure.
  The presenter identified the blocked path, the file survived and a retry
  to the original folder saved the replay. Both the write failure and the
  transition refusal can produce the same generic IPC error.
* For Hybrid and Only RAM, a normal recorder export established the control.
  The test retained a validated history snapshot through Pause and Resume,
  seeded new packets with different markers and checked stale trigger rejection.
  It then muxed and published the retained tracks directly. The resulting
  file matched the control byte for byte, with 41 samples per track.

The retained-snapshot test isolates storage lifetime. The earlier barrier
experiment covered a live recorder export suspended after final validation.
These synthetic samples test packet ownership and MP4 structure. The decode
results above apply to the real encoded fixture.
