# Only RAM export memory

The largest avoidable allocation in v1.16.0 was the second copy of the encoded tracks. At 20 Mbps the 180 s snapshot accounted for 433 of 447 MiB allocated by the export thread. The candidate reads selected packets directly until MP4 publication finishes. This changes neither the elementary streams nor the muxer.

## Lifetime and limits

Capture transfers a rented array to each StoredPacket. Only RAM rings share one monitor and a live array limit (1024 MiB by default). Under that monitor the exporter selects video from a keyframe and audio from that picture's timestamp. The two lists contain references. The muxer still has its own sample metadata and copies AAC payloads. The replay lock is released before muxing, free-space estimation, writing the same-directory part file and publishing without replacement.

One snapshot per shared budget can borrow packets. Each ring counts the FIFO prefix before its selected range and the remaining selected entries. Eviction or Clear returns unrelated arrays to the pool. Evicted selected arrays stay with the reader and become collectible when the last reference dies. This also handles equal timestamps and list compaction. Disposal disarms both ranges under the monitor and drops the references outside it. Both export paths use scoped disposal for errors and early exits. Generation checks still reject incompatible streams. An overlapping internal reader gets copies. The existing production export guard remains in place.

Live arrays plus evicted selected arrays are bounded by twice the configured replay limit, plus the separate 16 MiB spare pool, metadata and other process memory. The second term is at most the selected arrays at acquisition, including bucket slack. A stalled output can hold that much until it returns, even if capture clears both rings. A short export does not pin the rest of the history. No extra eviction charge was observed in the successful profiled saves. Tests force eviction, including a 1 MiB cross-track limit where exactly four selected 512-byte arrays survive and five other arrays return immediately. A separate test advances both rings over 4,000 times while holding a snapshot.

Hybrid transfers evictions to its disk writers, which independently release buffers. Its export keeps the existing copies. Queue bounds remain 16 MiB video and 1 MiB audio, 4096 packets per track including in-flight work. The five-second shared read deadline, 30-second recovery interval and one-second join per writer are unchanged.

## Reproduce the identical-input comparison

Use separate clean Windows source directories for v1.16.0 (`daa12e0`) and the candidate. In each, copy this revision's [developer probe](../src/tools/StorageBench.cs.in) to `src/StorageBench.cs`. Prepend `#define COPY_BASELINE` only for v1.16.0. Immediately after `platform.InitializeDpi();` in the temporary Program.cs add

```cs
if (args.Contains("--storage-bench")) return StorageBench.Run();
```

Publish each copy with .NET 10 Native AOT for win-x64 in Release mode. On this workstation the build command from each isolated project directory is

```powershell
C:/Users/Admin/AppData/Local/BuildMgr/buildmgr.exe run --agent codex dotnet publish src/Clippy.csproj -c Release -r win-x64 -p:PublishAot=true -o probe
probe/Clippy.exe --storage-bench | Select-String '^BENCH,' | Set-Content results.csv
```

Keep the two CSV files separate. Pair by mbps, seconds, limitMiB and run. Require equal live sizes, picture and audio counts, duration, file size and SHA-256. The fixtures are deterministic packet-shaped bytes, suitable for testing storage and muxing. Playback checks use real recordings. The probe and its sampler are excluded from shipped code.

The probe fills 190 s at 60 fps with two-second GOPs and 48 kHz ADTS, warms up publication and runs three saves per cell. It measures the export thread from selection through muxing, close, publication and pool trim. Hashing and deletion are outside the timer. Process private commit, working set and managed heap are sampled with a nominal 1 ms wait plus boundary samples. Peaks are lower bounds and include retained heap pages from preceding saves. These counters cannot isolate native allocations. A forced collection between cells belongs only to the probe.

### Results

Values below are medians, baseline → candidate. Memory in MiB. With three saves the nearest-rank P95 equals the maximum. All 15 pairs matched byte for byte in each of two series. The first series overlapped external compilation and is excluded from the table. The repeat had no compiler observed at the boundary checks. File cache and background load can still affect elapsed times.

| Mbps | Seconds | Snapshot allocation | Total allocation | Peak private | Peak WS | Peak managed | Total ms | Max ms |
|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| 6 | 30 | 22.16 → 0.025 | 24.36 → 2.22 | 201 → 165 | 202 → 170 | 184 → 152 | 81 → 37 | 81 → 37 |
| 6 | 180 | 132.96 → 0.147 | 146.13 → 13.31 | 315 → 178 | 322 → 184 | 302 → 163 | 484 → 232 | 509 → 233 |
| 20 | 30 | 72.24 → 0.025 | 74.43 → 2.22 | 617 → 494 | 620 → 500 | 572 → 482 | 182 → 131 | 191 → 159 |
| 20 | 180 | 433.42 → 0.147 | 446.58 → 13.31 | 978 → 509 | 983 → 513 | 956 → 495 | 1551 → 966 | 2854 → 1631 |

Live payload / allocated arrays were 138.85 / 145.74 MiB at 6 Mbps and 455.95 / 475.64 MiB at 20 Mbps for both builds. A separate 180 s request with a 64 MiB budget retained 60.13 MiB of arrays and produced the same 24.016 s shortened keyframe-aligned file. Total allocation fell from 59.64 to 1.86 MiB. Prior high-rate heap reservations make absolute process size in that cell a poor proxy for live history.

## Windows recorder

Published v1.16.0 portable and a local Native AOT candidate used the same Direct NVENC bridge, 1920×1080 at 60 fps, stereo 48 kHz AAC and the isolated replay profiler with capture tracing. The HEVC source switched from idle to animation at 115 s. H.264 Hybrid used animation throughout. After filling history, six requests were scheduled to alternate 30 and 180 s at 205, 225, 255, 275, 305 and 325 s. Process allocation deltas include concurrent capture. Private commit was sampled with a 5 ms target around saves plus phase boundary readings.

External builds and high background CPU affected these runs, including the repeated baseline. The table reports medians of three saves in the interleaved series, including the median of per-save private peaks. The last column gives the maximum elapsed time. File contents vary with pacing and motion. Use the identical-input series for attribution. No general CPU, FPS or disk speed claim follows from these recordings.

| Mode / target | Seconds | Total allocated MiB | Peak private MiB | Median ms | Max ms |
|---|---:|---:|---:|---:|---:|
| RAM HEVC 6 | 30 | 25.8 → 2.7 | 456 → 325 | 141 → 129 | 162 → 174 |
| RAM HEVC 6 | 180 | 164.2 → 15.5 | 500 → 344 | 610 → 494 | 633 → 4007 |
| RAM HEVC 20 | 30 | 45.2 → 2.8 | 426 → 405 | 772 → 140 | 2223 → 153 |
| RAM HEVC 20 | 180 | 243.8 → 15.5 | 653 → 433 | 658 → 579 | 2049 → 1288 |
| Hybrid H.264 6 | 30 | 23.5 → 26.1 | 269 → 265 | 98 → 74 | 127 → 123 |
| Hybrid H.264 6 | 180 | 148.0 → 154.6 | 332 → 341 | 549 → 450 | 1170 → 562 |

The candidate's 4007 ms outlier included 3885 ms between mux preparation and file publication. Snapshot gate holds peaked at 0.50 and 0.69 ms in the two RAM runs. Worst video push waits were 0.57 and 0.20 ms. Frame interval P95/P99 over mixed activity was 37/50 and 35/51 ms respectively, versus 35/53 and 34/51 ms. At 20 Mbps the candidate encoded 56.4 fps before the first save (130–200 s) and 56.3 during the export series (202–335 s). Baseline recorded 59.5 in both windows. Host CPU averaged 82/81% versus 67/70%. The difference predates export and the workloads are unsuitable for a causal timing comparison.

### Hybrid decision

Hybrid recorded 31,664 / 32,491 logical spool writes for 231,110,574 / 242,877,018 bytes. Candidate queue peaks were 1.15 MiB video and about 0.01 MiB audio. Process user/kernel CPU was 0.47/0.45% and 0.38/0.42% respectively with different host load. Physical I/O and queue residence were not isolated.

An offline model grouped the final candidate long clip's samples by track in PTS order until the next sample reached the time limit or exceeded the byte limit. One sample approximates one write. At 64, 128 and 256 KiB a 4 ms window still gave 10,623 video and 8,438 audio calls. At 10 ms it gave 9,925, 9,925 and 9,895 video calls and unchanged audio calls. At 20 ms video fell to 6,652, 6,652 and 6,539 while adding about 15 ms mean modelled video delay and 20 ms audio delay. Actual evictions can arrive in bursts. This model establishes no end-to-end benefit for a copying batch or vectored writer. Keep the existing per-packet write and sequence publication rules.

## Endurance and correctness

The one-hour Windows HEVC Only RAM run at 6 Mbps alternated idle and animated content every five-minute cycle with continuous audio. All 12 short and 12 long saves completed. Median / maximum export time was 74 / 166 ms and 184 / 304 ms respectively. The final profiler sample reported 175,078 encoded pictures, 42,888 repeats, zero spool writes and 189.77 s of history. History stayed at least 188 s deep after warm-up. Final audio accounting reported zero dropped samples. Mixed frame intervals were 18/37/50/65 ms at P50/P95/P99/P99.9, with a 149.54 ms maximum. The worst snapshot gate hold was 13.17 ms.

Peak ring arrays reached 184.67 MiB, spare pool 16 MiB and managed heap 221.68 MiB. Ten-minute private commit medians were 306, 334, 325, 337, 350 and 329 MiB. Threads ranged from 21 to 31 and handles from 597 to 632, ending at 23 and 609. No sustained growth was observed. Hybrid failure and recovery were exercised by fault injection separately from endurance.

After capture, FFprobe and full FFmpeg decoding checked all 78 real clips, including 18 from the original high-load baseline. All 448,229 pictures and 386,098 AAC frames decoded. Both timelines were monotonic, direct video PTS equalled DTS, initial random access and NAL sync flags agreed, and sample counts matched. Candidate video durations ranged from 30.06 to 30.96 s and 180.00 to 181.86 s with keyframe preroll. No unfinished part files remained.

Median signed A/V marker offsets for the paired runs were −56 → −49 ms (RAM 6), −37 → −34 ms (RAM 20) and −59 → −44 ms (Hybrid). These include source and endpoint timing. Median first-to-last-third drift for the 12 fully covered endurance clips was +2.44 ms, ranging from −44.17 to +38.19 ms. Eighteen clips had static openings without complete marker coverage. Eight of twelve endurance transitions had a measurable flash (median 28.46 ms from generator timestamp to captured PTS). Four had no reliable latency estimate. Five-second periodic markers cannot exclude a whole-period shift. No synchronization correction was made.

Both platforms ran the shared tests for stalled writers and readers, resets, queued bytes, timeouts, recovery, failed publication, quota protection and packet lifetime. Linux validation used WSL and Xvfb. Real PipeWire, Linux GPU capture and physical Linux desktop audio remain untested. Raw logs, traces and recordings stay outside Git under `artifacts/verify117/`.
