# Windows Discord audio transitions in v1.18.2

## What the historical run measured

The [v1.16.0 endurance run](cpu-audio-memory-optimization.md) logged one change
from eight-channel endpoint capture to stereo process loopback. A 41 ms gap
appeared at 1268.706 s. The next gap was at 1618.054 s, over five minutes later.
The 17 gaps of 41–90 ms totalled 43,735 padded sample frames at 48 kHz
(911.15 ms) across the hour. The encoder reported zero drops. The log lacks
paired source and receiver timestamps for those gaps. It cannot establish how
much of that total came from activation, scheduling or the recorder.

## What changed

The system audio supervisor used to keep the previous source during activation
and revert to endpoint capture after five failed attempts. Either could include
the process being excluded. A failed process snapshot also looked like an exit.
Clippy now checks the selected source on delivery, rejects superseded activations
and suspends system audio if the required source is unavailable. It reports the
outage and retries with the existing backoff, capped at ten seconds between
attempts. A successful packet resets the warning. The microphone runs separately.

Windows can deliver packets before the recorder's start call returns. When no
compatible sender is active, the starting recorder can deliver immediately.
During an ordinary device switch a compatible previous sender keeps delivering
until the new recorder starts. Only one sender can supply the sink at a time.
Retired recorders are released outside callback locks. The encoder, format
conversion, process-loopback timestamp correction and gap compensation are unchanged.

## Controlled comparison with v1.18.1

The Windows self-tests under `--test-windows` force early delivery and failed
activation using synthetic endpoints. Both regressions failed on `e08927a`.
A separate isolated comparison used the same recorder interfaces with a
600 Hz tone, 48 kHz PCM in 10 ms packets, eight channels to stereo and back,
Windows Media Foundation AAC and the project's encoded video fixtures.
The last endpoint packet began at 790 ms and ended at 800 ms. The replacement
sent its first five packets before returning from start.

| Case | First replacement PCM | First PCM at sink, old → new | Silent frames inserted, old → new | Decoded gap, old → new |
|---|---:|---:|---:|---:|
| H.264, Only RAM, fixed source | — | continuous | 0 → 0 | 0 → 0 ms |
| H.264, Only RAM, switch | 800 ms | 850 → 800 ms | 2,400 → 0 | 50 → 0 ms |
| HEVC, Hybrid, switch | 800 ms | 850 → 800 ms | 2,400 → 0 | 50 → 0 ms |
| HEVC, Hybrid, 60 ms input gap | 860 ms | 910 → 860 ms | 5,280 → 2,880 | 110 → 60 ms |

All six MP4s per build decoded fully, including two exports taken during
activation. Both streams began at timestamp zero. Audio timestamps advanced
by 1,024 samples per AAC frame. The tone began at 10 ms using 5 ms detection
windows. Audio ended 25.33 ms after video in every fixture. The new H.264
switch file matched the fixed-source control byte for byte. The short fixtures
measure relative timing and packet continuity only.

Across 36 synthetic changes including process restarts, one source remained
active after each handoff. After five refusals the baseline accepted an
incompatible packet. The candidate rejected it after seven refusals, recovered
and released all 38 recorders exactly once. At changes 12, 24 and 36 it held
333 handles and 10 threads, with private commit of 39.9, 39.6 and 39.4 MiB.
The managed heap estimate rose from 11.4 to 11.9 MiB over those samples.
Shutdown left zero sources and nine process threads. AAC resources were
released in each case. This short run cannot establish long-term memory or CPU cost.

## Limits

Detection polls every two seconds and selects one desktop process tree
(Discord, then PTB, then Canary). Earlier audio stays in history. Other
trees, browser audio and microphone input remain outside the exclusion.
Child processes of the selected application are also excluded. Filtering
combines all outputs until Clippy returns to the selected endpoint.
Real activation delays, physical routing, live conversations and long-term
drift were outside the controlled test. A source that supplies no PCM can
still leave an audible gap.
