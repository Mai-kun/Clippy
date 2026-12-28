# Windows idle capture measurements for v1.15.0

The Windows direct NVENC path now repeats the held picture at a target of 30 fps after one second without a fresh WGC picture. Every new picture resets that decision before admission. The 60 fps limiter, 16 ms timer, NVENC settings, 60-picture GOP and two-second IDR safeguard are unchanged. Linux and the Windows FFmpeg path do not use this policy.

A repeat still goes through NVENC. In the static v1.14.0 samples almost all encoded pictures were repeats. Stopping repeats altogether would starve per-picture rate control and delay random access. At 30 fps, 60 pictures still fit in about two seconds. A cursor, clock or small update can keep delivery active. The recorder does no pixel comparisons or readbacks for idle detection.

## Protocol

Windows 11 build 26300, Ryzen 5 2600, GTX 1660 SUPER, driver 32.0.16.1088. One physical 1920×1080 display tested at 144 Hz. Direct HEVC at 6 Mbps with system audio, 60 fps ceiling, Only RAM, 1024 MiB limit. Recording used isolated copies and the existing replay profile. Off means no recorder process. Source and monitoring stayed enabled.

Three interleaved series used orders Off/A/B, B/Off/A, A/B/Off. A was the published v1.14.0 portable binary. B was a private Native AOT probe with the same native bridge and the proposed repeat period, WGC at 1 ms. The production implementation in 0069a53 was then tested separately. The probe switches are absent from production.

Each 280 s trial used an opaque fullscreen version of the latency source with a seeded 12 px tile pattern. After 228 s on the source clock the center 640×360 region moved at a target 60 fps with a counter and a flash. Start the source about three seconds before the recorder. Request a 30 s clip at 217 s and a 180 s clip at 237 s. Measure seconds [193,215) and [245,272) on the capture clock after filling the 190 s history. Use watch-clippy.ps1 at 1 Hz with PID 0 for Off, otherwise the recorder PID. Align by UTC and elapsed time. Values below are medians of three per-run means weighted by sample duration, or differences of cumulative replay counters over elapsed time.

| Static scene | Off | A | B |
|---|---:|---:|---:|
| Encoded / repeated pictures per second | — | 60.04 / 60.00 | 31.34 / 31.29 |
| Process GPU 3D / Copy / Video Encode (%) | — | 8.32 / 0 / 10.69 | 5.76 / 0 / 5.54 |
| Process CPU total / user / kernel (% machine) | — | 0.598 / 0.343 / 0.249 | 0.462 / 0.266 / 0.195 |
| Context switches/s | — | 676 | 583 |
| Private / working set (MiB) | — | 244 / 188 | 201 / 149 |
| Dedicated / shared GPU memory (MiB) | — | 72.8 / 20.0 | 81.3 / 20.5 |
| Board GPU utilization (%) | 24.9 | 27.1 | 22.3 |
| Board power (W) | 36.30 | 36.97 | 36.45 |
| P0 share (%) with remaining time in P2 | 13.7 | 72.7 | 18.2 |
| Graphics / memory clock (MHz) | 1155 / 6828 | 1155 / 6946 | 1223 / 6837 |
| Temperature (°C) | 53.4 | 54.2 | 53.6 |

A Video Encode samples averaged 10.69, 10.91 and 10.67%. B averaged 5.54, 6.38 and 5.34%. B2 included other WGC updates (5.43/s) and reached 38.87 encoded fps. Under sustained inactivity the hourly test settled at 30.0 fps. The timer still checked about 62 times per second. System load and clocks varied. These observations support less encoding work during inactivity. They do not establish a wattage reduction or a general CPU or memory improvement.

## Motion and capture intervals

A separate instrumented Windows build changed only the requested WGC interval on a running session. After 200 s of motion, each block lasted 30 s with samples from seconds 3–29. Order was 1, 8, 4, 12, 6, 16, 10 ms and then the reverse. All seven readbacks matched. Results are received non-null pictures and admitted pictures per second. The source delivered about 90–116 updates/s depending on load.

| ms | Received forward / reverse | Admitted forward / reverse |
|---:|---:|---:|
| 1 | 101.87 / 100.47 | 59.88 / 59.94 |
| 4 | 96.79 / 92.76 | 59.83 / 59.98 |
| 6 | 97.16 / 114.31 | 59.96 / 59.91 |
| 8 | 67.54 / 67.21 | 58.97 / 58.77 |
| 10 | 67.79 / 69.49 | 59.02 / 59.49 |
| 12 | 68.33 / 67.61 | 59.21 / 59.13 |
| 16 | 47.78 / 47.93 | 47.78 / 47.93 |

The 4 and 6 ms choices gave no consistent reduction in callbacks and GPU work. Longer intervals cost real pictures. Keep 1 ms and the existing unsupported-API fallback. Other refresh rates through 360 Hz were simulated in the limiter tests only.

For the three motion windows, encoded FPS medians were 59.85 and 59.74. Process GPU 3D medians were 8.87 and 11.02%, Video Encode 10.84 and 10.89%, CPU 0.762 and 0.699%. The raw 3D difference is inconclusive. A2 reached 99.94% host CPU. A3/B3 at 69/66% host CPU and similar clocks measured 11.40/11.01% 3D and 10.91/11.00% Video Encode. Their encoded interval P50/P95/P99/P99.9/max histograms in ms were 15/24/28/32/87 and 15/24/29/44/50. Background work prevented a clean system-wide comparison.

Generator cadence from DwmFlush intervals was 59.95 / 59.96 / 59.83 fps for Off/A/B. The reciprocal of the mean slowest 1% of intervals was 34.06 / 34.80 / 31.85 fps. The windows had zero to one interval over 50 ms. This was a GDI workload. No game, GPU-bound benchmark or PresentMon result is claimed.

A follow-up with continuous motion used the published bridge on both sides. The 180 s files averaged 59.796 and 59.806 fps. Median audio marker offsets were +65.8 and +62.2 ms with changes between first and last thirds of −2.1 and −3.5 ms. Source flush lateness P95 was 39.8 and 51.3 ms. Concurrent 24 fps video playback also ran. The GPU clock changed from 1159 to 1954 MHz in the motion comparison, so the board power readings were excluded.

## Correctness

- Aligned static text keyframes reached median luma PSNR 49.29 dB in both sets. External screen changes invalidated some whole-image comparisons. For a moving 640×96 tile strip, matching the best source position in a 150 ms window for 120 pictures gave median luma PSNR 41.41 and 42.86 dB during continuous motion. This checks for gross degradation only.
- After more than three minutes idle the probe captured the first flash in all three trials, 24.69–26.36 ms from pre-draw QPC to recorded PTS. This includes rendering and is not end-to-end latency. A one-refresh flash lasting about 7 ms was missed in a stock trial and once in the candidate hour. The first changed area appeared at 31.3 and 31.5 ms. Another transition in the hour had an obscured target. Four additional isolated transitions after more than 30 s idle with the change held for at least one recording period were all visible within 26–33 ms.
- The one-hour H.264 Hybrid run completed 12 cycles with 225 seconds of static content followed by 75 seconds of motion. All 24 requested saves decoded. The 3593 process samples showed private commit of 145–235 MiB, 23–30 threads and 594–627 handles. No sustained growth was observed. The longest logged interval was 203 ms. Spool peaks were 2.93 MiB video and 47.5 KiB audio. A separate spool obstruction test recovered on both tracks. Only RAM had zero spool writes.
- Full decoding and packet inspection covered 48 captures across the baseline, probes and production candidate. PTS/DTS were monotonic and sync flags matched NALs. Two 30 s saves reported a last PTS of 29.967 s with 900 pictures and a full 30 s in the sample timing table. The usual one-sample timing convention remains unchanged.
- Windows Native AOT, Linux Native AOT in WSL and the Rust bridge were checked. Real Linux PipeWire/GPU capture, physical device loss, display changes and actual game performance remain unverified.
