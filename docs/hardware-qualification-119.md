# Clippy v1.19.0 Windows hardware qualification

30 December 2026 · Binary candidate `139c93cadfacfd4067b052060c46eaf3511ba14f` · Public baseline v1.18.2

**NO-GO for publication pending the official Windows package check.** The live recording qualification passed. Independent review reached the same release decision after checking the final supplemental run. No production defect or additional material blocker was confirmed. The only tracked changes after the candidate are offline diagnostics and documentation. No push, tag or publication occurred.

## Test boundary

Windows 11 Pro build 26300, GeForce GTX 1660 SUPER, driver 32.0.16.1088, two physical 1920×1080 displays. The tests used isolated portable directories and ordinary desktop activity. No display configuration changes, injected input, forced device events, installed-instance updates or live conversation tests. All test MP4s were local and removed after validation.

The comparison used unmodified release executables. The automated transitions used a separate Native AOT build from the candidate sources with developer-only hooks. These called the recording methods directly, sampled DXGI, locked replay profiling during replacement, counted native closes, injected selected failures and delayed an accepted export until source replacement. The test sink substituted a generated tone for live float samples before AAC, retaining packet lengths and WASAPI timestamps. Microphone capture was off and Discord exclusion was on. These hooks are absent from all release packages.

## Monitor and recovery evidence

| Exercise | Observation | Boundary |
|---|---|---|
| Automatic and explicit recording | Native enumeration found two distinct interface paths. WGC started on primary, then selected each display explicitly. Both decoded at 1920×1080. | No physical primary reassignment. |
| Independent target check | Small, non-activating red and green patches on separate monitors. All 298 primary frames then all 191 secondary frames in the first H.264 proof matched. The reverse HEVC proof matched 274 secondary then 246 primary frames. | Continuous markers in short proofs only. Long proofs used brief markers. |
| Generation change | The old ring emptied, its generation was refused, and recording resumed with a different ring. A 30 s request just after the switch yielded 4.062 s of new content. Snapshots accepted before the switch still exported the original source. | Programmatic selection applied the config and restart path. The native HMENU was not driven with input. |
| Unavailable monitor | An unknown ID left no selected monitor, WGC session or video packets. Hiding enumeration for the selected ID stopped capture. Restoring it resumed that same ID. | Simulated topology on real capture hardware. Driver or connector changes may change an interface path. Ambiguous clones lack unique targets. |
| WGC interruption | Closed the running capture session during an accepted export. A replacement produced packets. Replayed retired frame and close callbacks had no effect. | Controlled session close, no physical GPU reset. |
| D3D11 and AAC | Injected device wrapping and audio encoder startup failures. The graphics retry restored recording after about 17 s. Failed audio resources cleared, video continued and audio returned after about 30 s. | Fault injection with real replacement pipelines. |
| WASAPI | Stopped the live endpoint recorder and observed packet production return. The hour also observed a transition to process-tree exclusion and subsequent filtered starts. No reported queue drops. | No sound-card removal, acoustic exclusion measurement or real default-device switch. |
| Pause and shutdown | Paused export was refused. Simulated suspend and resume left intentional Pause in effect. 105 accelerated live Pause/Resume cycles checked release of the session, frame pool, callbacks, retained frame, graphics devices, encoders, audio and rings, then renewed packet production. | Shutdown precedence and physical topology variants were covered by deterministic tests. No real sleep or unplug. |

Both saved display paths were used to start fresh processes. The first restart proved the secondary target, switched back and completed three exports before a diagnostic-only cast to the endpoint recorder failed on the process-excluding recorder. The corrected helper supported both classes. Its rerun passed the full sequence including filtered WASAPI stop and return, graphics retry and audio retry. The supplemental run independently started on the saved primary path.

## Measured comparison

One 185 s run per version, automatic primary, HEVC, 6 Mbps, Only RAM, WASAPI, no exports. The table uses elapsed seconds 5–180, with about 170 s of fully contained process-counter intervals. Context switches are lower bounds from visible threads. CPU percentages are normalized over 12 logical processors. Memory is in MiB.

| Metric | v1.18.2 | v1.19.0 |
|---|---:|---:|
| User / kernel seconds | 6.36 / 7.11 | 5.92 / 6.64 |
| CPU / switches per second | 0.660% / 670 | 0.616% / 581 |
| GPU encode / 3D / copy % | 10.11 / 8.57 / 0 | 10.39 / 4.78 / 0 |
| Process dedicated / shared peaks | 81.25 / 20.53 | 81.25 / 20.53 |
| Private commit peak | 195.72 | 223.47 |
| Working set / private working set peaks | 145.25 / 101.13 | 173.64 / 129.48 |
| Replay storage peak | 48.29 | 76.15 |
| Managed allocations per second / GC pause ms | 0.731 / 95.07 | 0.870 / 87.07 |
| Peak handles / threads | 595 / 29 | 596 / 30 |
| Arrivals / encoded / repeats per second | 136.24 / 60.00 / 0.01 | 128.33 / 59.37 / 3.15 |
| Profiled gap p99 / maximum ms | 27 / 45.42 | 31 / 72.01 |

The candidate used 27.75 MiB more peak commit while storing 27.86 MiB more replay data. Allocations, repeats and gap maxima increased. CPU and total GC pause time fell. Different desktop activity limits attribution. This comparison shows no clear material regression and cannot establish equivalent frame pacing under an identical workload. Stock executables did not expose per-adapter DXGI counters.

## Hour of live HEVC Hybrid recording

The process ran for 3,600.46 s including quiet and active periods, the interruptions above, monitor switches and 23 exports. The last cumulative sample showed 245,664 arrivals, 169,321 encodes and 57,939 repeats. Idle optimization and intentional downtime lower the average. Profiled p99 gap was 48 ms and the maximum was 17.416 s during injected graphics recovery.

* Across 719 process samples, user and kernel times were 118.36 and 153.55 s, CPU averaged 0.630%, and visible threads made at least 2,292,749 context switches. GPU encode, 3D and copy averaged 8.08%, 5.30% and 0.002%.
* Peak private commit was 352.64 MiB. Working set reached 240.35 MiB, private working set 192.63 MiB. Managed allocations totaled 2,663,955,848 bytes with 1,859.54 ms of cumulative GC pauses. The maximum sampled live managed heap was 129.35 MiB.
* Peak sampled replay allocation was 22.03 MiB and the packet pool peaked at 13.57 MiB. Positive spool-counter deltas across generations yielded approximately 627.72 MiB and 292,394 writes. Sampling can miss work near resets. Peak observed video and audio queue high-water marks were 1,231,872 and 24,064 bytes.
* 120 NVENC opens matched 120 closes. Handles peaked at 771 and threads at 42. The accelerated window peaked at 673 sampled handles. Later comparable windows had 655–675 median handles. No sustained staircase like a lost handle per cycle appeared. The earlier synthetic Hybrid peak of 943 had also fallen to 410.
* GPU process dedicated accounting rose from about 73 to 1,094 MiB. Shared memory peaked at 26.25 MiB. On the recorder adapter, DXGI local and non-local peaks were 85.30 and 22.80 MiB. Later local medians remained 61.57 or 70.00 MiB by display with about 20 MiB non-local. These independent readings and balanced sessions do not support interpreting the process counter alone as leaked VRAM. See the [earlier audit](project-audit-1.18.0.md).

### Private commit investigation

The earlier synthetic Only RAM test grew from 5.23 to 10.23 MiB over 512 cycles. In the hour, same-secondary late-window median commit rose from 168.53 to 230.70 MiB, while managed live bytes rose from 10.50 to 12.57 MiB. Intermediate samples fell back below 190 MiB after reaching 227 MiB. Live managed bytes alone do not account for that profile.

A separate HEVC Hybrid run recorded GC commitment and fragmentation without forcing collection. Five successive 180 s exports began after 185 s. Across the first export, private commit rose from 181.5 to 276.8 MiB while GC commitment rose from 41.7 to 134.9 MiB. After the fifth, GC still held 118.5 MiB committed with 22.0 MiB of managed data and 46.7 MiB reported fragmented at the last collection. A further 110 Pause/Resume cycles brought the combined total to 215. The supplemental run peaked at 354.27 MiB, fell to 173.3 MiB and ended at 182.9 MiB. Handles peaked at 801 and settled near 700 versus 613 before cycling. All 112 NVENC sessions closed.

This reproduced substantial temporary growth and showed how committed heap space can outlast export data. It does not establish the exact cause of the hour's late baseline shift or the old synthetic rise. No sustained per-cycle leak was demonstrated. Longer comparisons should track GC commitment and handles alongside live allocations.

## Decoded export matrix

Observed video seconds for the marked 30 s and 180 s requests. The encoder can include a preceding GOP. The hour supplied the HEVC Hybrid row and also included a separate automatic-primary 180.675 s proof.

| Codec and storage | Explicit primary 30 / 180 | Explicit secondary 30 / 180 |
|---|---:|---:|
| H.264 Only RAM | 30.131 / 180.147 | 30.068 / 180.084 |
| H.264 Hybrid | 30.082 / 180.140 | 30.353 / 180.254 |
| HEVC Only RAM | 30.096 / 180.112 | 30.724 / 180.827 |
| HEVC Hybrid | 30.735 / 180.765 | 31.260 / 180.321 |

The [offline checker](../src/tools/check-monitor-clips.py) uses ffprobe packet timestamps and full FFmpeg decoding with errors fatal. It checks matching frame counts, first keyframes, strictly increasing PTS and DTS per track, AAC cadence, duration within −0.5 to +4 s of available history, start skew within 50 ms and end skew within 250 ms. Only a marker color count is retained from decoded pictures. All marked exports contained the intended color and zero opposite-color frames. The deterministic clip tests cover atomic publication races. Live runs verified complete final files and cleanup.

Across eight instrumented runs, including the three valid exports before the helper failure, 49 files fully decoded with initial keyframes and monotonic timestamps. They contained 249,360 video frames and 219,534 AAC packets. The 16 short requests yielded 30.068–31.568 s and the 23 long requests 180.015–181.288 s. Ten short transition probes yielded 4.062–5.285 s. Start skew was zero, video minus audio end skew ranged from −35.310 to +111.305 ms, and the maximum video packet interval was 86.58 ms. No audio queue drops were reported. Test recording and spool directories were empty after cleanup.

The initial checker returned failure for six exports from the hour. The saved per-clip packet histograms account for all 37 flagged steps. Each was consistent with a ±5 ms `AudioTimeline.FollowDrift` adjustment within 1 µs rounding. One clip contained 23 shortened steps and ended with 4.826 ms skew. Every other post-padding interval was 21,333 or 21,334 µs at 48 kHz. The revised diagnostic reports drift separately from the shorter initial AAC padding join. The original hour result was reconciled using the histograms, without a second decode of deleted media. The release self-tests were unchanged. Container timestamps and a generated tone cannot establish frame-exact live A/V sync.

## Release checks

* Reran the versioned Native AOT binaries with `CLIPPY_REQUIRE_ALL_TESTS=1`. Windows passed 149 and Linux passed 159 with zero failures and skips. The isolated Linux suite used virtual X11 under WSL and left no Xvfb or D-Bus processes. Physical Wayland, PipeWire and Linux device recovery remain unverified.
* Reused the successful candidate Native AOT builds and native bridge evidence. Windows used the MSVC bridge and live Direct NVENC. SharpGen trimming warnings remain. Linux source comparison, bridge linkage and exports, and the eight-file Linux archive check including bytes, LF and modes passed. Both sets of Python infrastructure tests passed 10/10.
* Installer and ZIP payloads matched the six published files. Installer identity, version and updater names were unchanged as required. The Windows executable embeds the candidate commit and has SHA-256 `9ee57f3715c1075df101c9c6c077c536e47fea6e21187ba9902718f19403782b`. The bridge hash is `4120761cf471bbb575d3db4dca601d4cef6335d1c5d791763c895ade12143f25`.
* An initially busy Sandbox was left untouched. With empty inventory, the isolated installer-only v1.18.2 → v1.19.0 rehearsal passed install, upgrade, binary hash, config and clip preservation and uninstall. The guest stopped. The portable ZIP rehearsal exercised the old updater's backup and copy commands, preserved Hybrid, F6/F7, logs and clips, and read the custom 20 Mbps setting. No network update was attempted.
* The BuildMgr pre-tool hook rejected the standalone Windows package verifier for unsupported shell syntax. No bypass or hosted release was attempted. Independent comparisons and an upgrade rehearsal passed, but the official Windows verifier has no successful result. A separate optional synthetic diagnostic command was also denied. Real exports exercised the diagnostic.
