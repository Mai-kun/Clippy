# Windows audio peak measurement and recording checks

The candidate changes one read-only operation in AudioCapture. It finds the largest absolute float in each system, microphone and output block for the level report. The limiter, gain, channel conversion, audio clock, queue and AAC encoder still receive the same samples. The SIMD path reduces separate lane maxima, then consumes the scalar tail. The scalar path also handles short spans and machines without hardware acceleration. Tests cover every peak position up to three vectors plus one, silence, values above full scale, infinity and NaN.

## Isolated cost

Windows 11 x64, Ryzen 5 2600, .NET 10 Native AOT, four float lanes in this build. A temporary copy compared the scalar function from 6c721aa and the new function on the same buffers. Three process starts, four batches per length per implementation per process, 20,000 calls per batch. Times in microseconds per scan are medians within each process.

| Floats | Scalar | Vector |
| --- | --- | --- |
| 960 | 1.692 / 1.953 / 1.916 | 0.437 / 0.507 / 0.496 |
| 3840 | 6.757 / 7.416 / 7.513 | 1.693 / 1.821 / 1.901 |

For reproduction, copy the two methods into a disposable Windows build as Scalar and Candidate. Call this code before recording, publish in Release with Native AOT, and run the already built executable three times. Timing order is fixed per length. The sum keeps results observable. The live probe also compared every scalar and vector result on 50,364 input buffers, including output scans. All matched.

```csharp
var random = new Random(123);
foreach (int length in new[] {960,3840,3840,960,960,3840,3840,960})
{
    var buf = new float[length];
    for (int i = 0; i < length; i++) buf[i] = random.NextSingle() * 2 - 1;
    float sum = 0;
    for (int j = 0; j < 2; j++)
    {
        bool scalar = (j == 0) == (length == 960);
        var t = Stopwatch.GetTimestamp();
        for (int i = 0; i < 20000; i++)
        {
            buf[0] = i / 20000f;
            sum += scalar ? Scalar(buf) : Candidate(buf);
        }
        Console.WriteLine($"{length} {scalar} {Stopwatch.GetElapsedTime(t).TotalMicroseconds/20000:F4} {sum}");
    }
}
```

## Attribution

The private P1 build used same-thread deltas of GC.GetAllocatedBytesForCurrentThread and Stopwatch timestamps on synchronous calls. It accumulated ten-second blocks and checked the candidate inside both peak scans. Parent timings include child probes. The figures below are medians of block averages. Console flushes, scheduling and instrumentation can affect wall times. No allocation stacks or ETW scheduling traces were collected.

| Scope | Managed bytes per call | µs per call |
| --- | ---: | ---: |
| Candidate peak scan | 0 | 1.02 |
| Read gain | 0 | 0.12 |
| Limit | 0 | 3.98 |
| Rent, copy and queue PCM | 0 | 7.58 |
| Prepare PCM for MFT | 0 | 16.09 |
| Feed AAC frame, including input | 48 | 22.02 |
| ProcessInput | 0 | 4.88 |
| Drain, including packet storage | 690 | 147.94 |
| Successful ProcessOutput | 24 | 136.76 |
| Fetch WGC frame and replace previous frame | 400 | 140.61 |
| Parse and store encoded picture, including payload | 8078 | 25.41 |

Packet arrays dominate allocation during history fill and content changes. Subtracting pool misses alone cannot identify individual wrapper allocations. The amount attributed to parsing includes retained video. Each AAC frame uses an input sample and buffer plus an output sample and buffer, roughly 47 pairs per second. Native buffer capacity is outside these managed counters. The worker observed up to 49 items remaining after a packet, below its 512 limit. The two early requests for more input did not recur in the sampled blocks. One drain took 246 ms while the maximum successful ProcessOutput took 9.3 ms. No evidence justified changing COM lifetimes, scratch storage, exception handling or wakeups. The probe ran under background load and is excluded from process comparisons.

## Capture protocol

GTX 1660 SUPER, 1920×1080 at 144 Hz, Direct NVENC 6 Mbps at 60 fps, Media Foundation AAC-LC stereo 48 kHz at 192 kbps. The initial virtual cable delivered eight float channels. Only RAM had a 1024 MiB limit. Isolated portable copies used the published v1.15.0 bridge on both sides. A was the published executable. B contained the change in 02c2918. Use the existing replay profile and watch-clippy.ps1 with thread CSV and NoGpu. Align monitor UTC to replay elapsed time. Start the v1.15 fullscreen latency workload about three seconds before the recorder, with five-second audio markers, seeded tiles and a moving 640×360 region at 60 fps starting at source second 205. Run `--record 265 --audio --debug --profile-replay --export-at=235 --export-dur=30` with CLIPPY_PROFILE and CLIPPY_LATENCY set to 1. The second export starts 20 seconds later.

Order A2 B2 B3 A3 A4 B4. Use [193,199) for idle and [207,232) for motion. Both follow the 190-second fill. The initial A1 full-screen redraw pilot overlapped unrelated compilation and is excluded. External workloads also affected later trials, including compiler activity in B4. The table gives descriptive medians of three trials per binary. Host load differed in every pair. The sole speed claim concerns the isolated peak function.

| Metric | A idle | B idle | A motion | B motion |
| --- | ---: | ---: | ---: | ---: |
| Host CPU % | 30.4 | 53.2 | 50.1 | 62.0 |
| Process CPU % | 0.282 | 0.391 | 0.672 | 0.667 |
| User / kernel % | .152 / .109 | .282 / .108 | .297 / .245 | .354 / .313 |
| MFT CPU % / switches per s | .130 / 101 | .174 / 136 | .161 / 162 | .219 / 262 |
| WASAPI CPU % / switches per s | .022 / 101 | .065 / 102 | .068 / 108 | .047 / 103 |
| Total switches per s | 403 | 444 | 590 | 658 |
| Faults / hard faults per s | 372 / 0 | 474 / 0 | 696 / .16 | 730 / .24 |
| Private / working set MiB | 200 / 147 | 199 / 147 | 223 / 169 | 221 / 167 |
| Managed KiB/s | 170 | 108 | 1488 | 1478 |
| New packet arrays KiB/s | 146 | 81 | 1041 | 1027 |
| Pool hit % | 88.7 | 90.4 | 46.8 | 48.0 |
| WASAPI buffers/s | 199 | 200 | 199 | 198 |
| Encoded fps | 31.14 | 29.97 | 59.91 | 59.81 |
| Repeated fps | 30.00 | 29.97 | 0 | 0 |
| P50 / P95 / P99 / P99.9 interval ms | 31/47/48/62 | 32/47/50/64 | 15/23/28/33 | 15/23/28/36 |

Medians are independent. Switch counts do not directly measure wakeups. The static window is short. One B3 motion interval exceeded 50 ms (51.843 ms), none exceeded 100 ms. Median times through MP4 publication were 75 / 198 ms for A and 63 / 200 ms for B (30 / 180 seconds). AH and BH used continuous motion and H.264 Hybrid with the same audio settings, 59.96 and 59.99 fps during the motion window. Short additional tests enabled the microphone and disabled the tone generator separately. The mono 48 kHz physical input opened but reported silence. The mixed path ran with system tones. Non-silent microphone mixing was exercised with synthetic input in the Windows tests.

## One-hour run and GC

HEVC Only RAM, continuous rendered audio with periodic tones, twelve five-minute cycles with motion starting at second 115, stress exports at 210 and 230. All 24 completed. Median publication times were 96 and 428 ms. Median repeat rate in cycle seconds 18–105 was 30.83/s. Motion in seconds 128–202 averaged 59.82 fps by the median of the cycle rates. The maximum retained ring was 186.6 MiB, spare pool 16 MiB, spool writes zero. Five-minute median thread counts ranged from 22 to 25. Handles stepped up around the audio source switch then settled. Private memory averaged 353 and 352 MiB in seconds 360–650 and 3260–3550. No sustained growth was observed.

At 1268.7 seconds Discord exclusion switched the source to two-channel process loopback. The existing converter retained the original encoder input format. The timeline inserted 43,735 silent sample frames across 17 gaps of 41–90 ms starting at that switch. The encoder reported zero dropped samples and 168,731 AAC frames. The 2-frame difference from complete input blocks was also present on v1.15.0. Queue depth was sampled separately in P1. The endurance run monitored packet progression and sample accounting. The switch and external system load prevent treating the hour as a controlled CPU comparison.

After warmup, rounded histogram bins exceeded 50/100/250/500/1000 ms 878/7/0/0/0 times. The worst interval of 133.564 ms shared a sampling window with a compacting Gen2 pause of 118.532 ms at second 2841. Sampled pauses across the hour had P50/P95/P99 of 1.55/14.69/61.96 ms, deduplicating the latest completed GC by index. Sampling misses collections. The full cumulative pause counter ended at 3975 ms and generation counters at 946/493/214 (nested). No evidence isolates a trigger for the historic 693–873 ms pauses. Existing [maintenance comparisons](gc-memory-optimization.md) and this run gave no reason to remove the 120-second maintenance, change latency modes or alter Linux cleanup. No new trim variant was benchmarked.

## A/V checks

Use ffprobe packet timestamps and flags, compare sync flags with H.264 IDR or HEVC IRAP units and decode both tracks with ffmpeg -xerror. Count one decoded picture per video packet and 1024 decoded samples per AAC packet per channel. Match the central 160×90 flash to the coherent tone detector from src/tools/analyze-markers.py. Offsets include the output endpoint, the generator's draw and flush time and AAC delay. The detector bins audio in 10 ms windows.

All six HEVC mixed trials captured the white marker at the first transition. Source submission to recorded PTS was 26.5–32.6 ms for A and 25.3–53.7 ms for B. The 30-second clip median offsets across trials were +64.3 and +68.1 ms. The 180-second mixed exports contain static periods without regular flashes, so the detector's incomplete-coverage warnings preclude whole-clip drift estimates. In the 180-second continuous H.264 pair, offsets were +55.2 and +70.2 ms. Last minus first third was −2.3 and +4.2 ms. The audio marker grid was intact on both. Some tones lacked a paired detected flash. A single pair cannot establish a change in sync.

All 46 files decoded completely, with 219,309 pictures and 206,775 AAC frames. All passed timestamp and keyframe checks. The 18 long mixed clips had incomplete visual marker coverage by design. All twelve transitions in long endurance exports contained the initial flash (24.2–28.9 ms from source submission to PTS).

During endurance the median offsets by clip changed from about +60 ms to about −40 ms across the source switch. A follow-up recorded both executables with Discord exclusion already active, each for 49 seconds with a 30-second export at 40 seconds. Median offsets were −35.7 ms on the published baseline and −37.7 ms on the candidate. The offset appears sensitive to the capture path. The follow-up did not reproduce the switch itself. No audio timing adjustments were made.

Raw logs, isolated builds, decoder JSONL and rejected trials remain outside Git under `artifacts/verify116`. The first full-frame pilot and P1 used a more expensive redraw than the comparison workload. No new gaming or power measurements were made.
