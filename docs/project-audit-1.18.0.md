# Clippy project audit · v1.11.0 through v1.18.0

**30 December 2026** · Audited [v1.18.0](https://github.com/Mai-kun/Clippy/releases/tag/v1.18.0) at `0f6829a4ae1021691f8400a8f80d58f1f45735d0`. The workspace was clean and matched `origin/main` at entry. All measurements below describe the tagged code, published artifacts or named historical experiments. Ten specialists contributed to the review using Git history, saved test logs, offline benchmark analysis and read-only package inspection. No recording, new benchmark, install, build or desktop interaction was needed.

## 1. Executive summary

**Close the original roadmap. Make the next stage a small reliability and maintenance pass.** The most consequential improvements are recoverable recording, bounded replay storage, far less temporary copying during Only RAM export, and a real Pause that releases producers. The native tray exposes the state needed to use those features. A new UI, encoder architecture or performance campaign has no demonstrated payoff.

- The strongest controlled result is a 180-second, 20 Mbps synthetic export. Median export-thread allocation fell from 446.58 to 13.31 MiB with identical output. Live ring memory was unchanged.
- Windows AAC teardown now releases the native allocations retained across restarts. The separate GPU process counter still diverges from DXGI and adapter totals. Leave that counter discrepancy alone.
- The x64 executables grew about 3.3% each. Tests and tools account for 69.8% of the measured source growth. No new required runtime package was identified.
- The release ran 294 checks across two native targets without reported skips. The largest uncertainty is real hardware and desktop behavior during transitions. There are also specific code and reporting defects worth addressing before optional controls.

**Start with three changes.** Stage the full graphics device replacement before swapping fields, respect the Linux timed-recording hotkey flag, and prevent skipped prerequisites from producing green release results. See the [findings](#12-confirmed-defects-and-technical-debt) and [prioritized backlog](#13-prioritized-future-backlog).

## 2. Completed roadmap

[Tag comparison](https://github.com/Mai-kun/Clippy/compare/v1.11.0...v1.18.0) · 115 commits after the baseline, 165 changed files, 14,686 insertions and 1,217 deletions across the repository. Counts use consecutive tag ranges, including release and evidence commits. The last 37 include the original 36 and the final notes-only commit.

| Tag | Commit | New commits | Delivered outcome |
|---|---|---:|---|
| 1.11.0 | `6481135` | — | Baseline with Windows microphone mixing and Discord exclusion. Hybrid kept the newest 32 seconds in memory and older history on disk. |
| 1.12.0 | `9bdcde5` | 1 | Only RAM became the default with a shared 1,024 MiB replay budget. Hybrid remained selectable. |
| 1.13.0 | `f0bf5c9` | 44 | Removed compulsory Windows post-save full GC, finalizer wait and working-set eviction. Moved RAM payload copies outside the shared lock. Added latency, memory, A/V and encoder diagnostics. |
| 1.14.0 | `c7194c4` | 19 | Bounded Hybrid queues and reads, kept continuous keyframe-aligned history after gaps, rejected incompatible snapshots, added complete-file space checks, atomic publication, stalled-output recovery, shutdown limits and Linux script packaging fixes. |
| 1.15.0 | `6c721aa` | 5 | Windows Direct NVENC targets 30 repeats/s after one second without fresh WGC pictures. Fresh input restores normal pacing immediately. |
| 1.16.0 | `daa12e0` | 4 | Vectorized Windows PCM peak scanning with scalar fallback. Preserved audio samples, clocks and limiter behavior. |
| 1.17.0 | `fa952d8` | 5 | Borrowed selected Only RAM packet arrays through MP4 publication. Kept Hybrid copies and added eviction, reset and failed-write tests. |
| 1.18.0 | `0f6829a` | 37 | Pause and fresh generations, usable history and shortened-save feedback, grouped native menus, Windows diagnostics and theme fallback, bounded Linux probes. Fixed tray heap corruption (`5330314`) and AAC retention (`9489ce0`). |

The [v1.13 verification record](release-verification-v1.13.0.md) and [v1.18 evidence](final-verification-118.md) include intermediate failures. The original unexplained process exits could not be tied conclusively to the reproduced tray defect. The [Linux audio onset](audio-resume-118.md) and [Pause during export](export-pause-118.md) investigations added regressions for expected padding and request refusal. They did not establish new recorder failures.

## 3. Cumulative performance comparison

Each row names its own control. Improvements apply to the stated workload and stage.

| Comparison | Evidence and result | What changed for users |
|---|---|---|
| [1.12 storage modes](performance-baseline.md), instrumented Windows | Only RAM 0 vs Hybrid 105.92 logical spool writes/s and 249,565 bytes/s in Hybrid. Private commit means 225.9 vs 175.0 MiB. | Memory can replace temporary replay writes. The process can still write logs and saved clips. |
| [1.12 behavior → 1.13](gc-memory-optimization.md), Only RAM | 30 control and 42 final Windows saves. Median cleanup 80.87 → 7.35 ms. Median additional GC pause time during cleanup 52.76 → 0 ms. | Removed a repeatable post-save interruption. Natural collections remain possible. |
| [1.13 snapshot locking](capture-latency-synchronization.md) | Video push waited 91.584–262.884 ms in six long control exports. Maximum wait in 12 candidate saves was 0.235 ms. Payload copying still took up to 325.766 ms. | Capture could continue during the copy. These waits are only one part of save latency. |
| [1.14 → 1.15 pacing probe](idle-v1.15.0.md), Direct HEVC, Only RAM | Three interleaved series on a GTX 1660 SUPER. Static median output 60.04 → 31.34 pictures/s, Video Encode 10.69% → 5.54%. Motion 59.85 → 59.74 pictures/s. | Less duplicate encoding during inactivity. No established wattage or gaming FPS gain. |
| [1.15 → 1.16 peak scan](cpu-audio-memory-optimization.md), isolated operation | 960 floats, three process medians spanning 1.692–1.953 → 0.437–0.507 µs per scan. 50,364 paired live scans agreed. | A cheaper level calculation. Whole-recorder CPU varied with load. |
| [1.16 → 1.17](storage-export-optimization.md), real Windows HEVC Only RAM, 6 Mbps, 180 s | Median process allocation during save 164.2 → 15.5 MiB. Median 610 → 494 ms, maximum 633 → 4,007 ms. Hybrid H.264 allocation 148.0 → 154.6 MiB. | The RAM allocation benefit survived real capture. Slow publication and Hybrid copy costs remain. |
| [1.18 recording → paused](final-verification-118.md#resource-observations), ordinary HEVC Hybrid activity | Mean CPU across logical CPUs 0.640% → 0.005%, context switches 751 → 47/s. Both producers stopped. GPU engines read zero in 83 available paused samples. | Pause cuts ongoing work and discards history. The first pause lacked GPU samples. |

### Identical encoded inputs

The [storage probe](../src/tools/StorageBench.cs.in) isolated Only RAM selection through publication. The clean repeat used 190 seconds of packet-shaped fixtures, three saves per cell. All 15 pairs matched duration, counts, file length and SHA-256, including a separate 64 MiB cap case that yielded the same shortened 24.016-second clip. The table shows medians for v1.16 versus the v1.17 candidate. Peaks are sampled process values. Allocation is per export thread.

| Mbps | Requested s | Allocation MiB | Peak private MiB | Elapsed ms |
|---:|---:|---:|---:|---:|
| 6 | 30 | 24.36 → 2.22 | 201 → 165 | 81 → 37 |
| 6 | 180 | 146.13 → 13.31 | 315 → 178 | 484 → 232 |
| 20 | 30 | 74.43 → 2.22 | 617 → 494 | 182 → 131 |
| 20 | 180 | 446.58 → 13.31 | 978 → 509 | 1,551 → 966 |

At 20 Mbps, live arrays stayed at 475.64 MiB. The snapshot alone went from 433.42 to 0.147 MiB allocated. The improvement comes from avoiding a second encoded payload. Sample metadata and AAC copies still cost memory.

## 4. Limits of comparison

| Release | Default and closest evidence | Valid conclusion |
|---|---|---|
| 1.11 | Hybrid. The historical screenshot reports 1.0% CPU and 1,623 switches/s with unknown sampling and workload. | No matched Only RAM baseline exists. The screenshot cannot serve as a controlled Hybrid baseline either. |
| 1.17 | Only RAM. An hour of scripted HEVC idle and motion at 6 Mbps produced 12 short and 12 long saves with zero spool writes. | Sustained RAM recording and publication worked in that trial. |
| 1.18 | Only RAM remains default. The hour used **Hybrid**, ordinary desktop activity, ten saves and three pauses. The 100-cycle follow-up used H.264 Only RAM. | These answer endurance and teardown questions separately. The hour preceded the final AAC fix. |

Even matching storage modes cannot remove differences in content, codec, background load, tracing, export cadence and host scheduling. The [1.12 baseline](performance-data/steady.csv) had another recorder on the same GPU. Synthetic bytes test storage and muxing. Real decodes establish media validity. A three-save maximum is a weak tail estimate. Process allocation, private commit, working set, logical writes and physical I/O measure different things. GC time can overlap a lock wait.

There is no defensible v1.11 → v1.17 → v1.18 estimate for total CPU, GPU time, input latency, peak memory, energy, SSD wear or game frame times. Do not add the percentages or extrapolate pause savings to active recording.

## 5. Architecture and code quality

| Boundary | What works | Maintenance consequence |
|---|---|---|
| Capture and interop | [Windows](../src/Capture/ScreenCapture.cs) owns the WGC frame pool, held picture, D3D11 resources and synchronous NVENC or FFmpeg encoder. [Linux](../src/Platform/LinuxPlatformBackend.cs) coordinates portal, PipeWire/native and process fallbacks. | Recovery, callbacks and timers converge in large owners. Keep the platform boundaries. Test partial initialization and teardown at those boundaries. |
| Audio | Windows supervises WASAPI, microphone mixing, conversion and AAC drain. Linux has its own source, clock and encoder handling. | Source changes can insert silence even when AAC drops nothing. Measure endpoint timestamps and encoded continuity separately. |
| Lifecycle and tray | [RecordingStatus](../src/Capture/RecordingStatus.cs) and tray settings share meaning. Windows uses native HMENU and Linux uses StatusNotifierItem and D-Bus Menu. | Keep command eligibility tied to current generation and decodable history. Preserve stale-click rejection. Linux and Windows need different event loops. |
| Replay and export | [RingBuffer](../src/Storage/RingBuffer.cs), [DiskSpooler](../src/Storage/DiskSpooler.cs), [ClipBuilder](../src/Muxing/ClipBuilder.cs), track alignment and [Mp4Writer](../src/Muxing/Mp4Writer.cs) share policy across both targets. | Keep the capture lock out of disk publication. A shared test for pause, timeout and failed publication is cheaper than merging both lifecycle implementations. |
| Settings and services | [ClippyConfig](../src/Config/ClippyConfig.cs) centralizes validation. Quota, updates and notification dispatch share contracts. | Preserve flat keys, existing types and explicit Hybrid selection. Distinguish pending restart settings from effective settings. |

**Complexity assessment.** The largest non-test C# files include ScreenCapture (1,669 lines), LinuxPlatformBackend (1,378), TrayIcon (1,357) and LinuxTrayIcon (1,331). Size concentrates review work. The platform owners repeat parts of history policy, save result handling and cleanup. Windows requests an optimized Gen1 during periodic maintenance. Linux still requests blocking compacting Gen2, waits for finalizers and calls `malloc_trim` after export. Measure Linux before changing its policy. Extract a pure calculation only if contract tests establish identical behavior. No general ownership framework or confirmed dead subsystem warrants removal.

### Diagnostics and isolation

- Keep [ReplayProfile](../src/Capture/ReplayProfile.cs), bounded capture traces, native NVENC timing, offline summaries, synthetic storage fixtures and the [isolated launcher](../src/tools/isolated/run.py). They distinguish stalls, queue pressure and media correctness. `--profile-replay` selects isolated mode, `--without-counters` suppresses managed sampling, `CLIPPY_LATENCY=1` also requires profiling, and native `CLIPPY_PROFILE=1` is independent.
- Normal recording avoids the lazy gap histograms and sample output. Flag checks and fields remain. Counter-on/off observations under unequal host load do not isolate disabled-path cost. Keep only evidence-backed counters on the hot path.
- Self-tests are callable from the published executable so they exercise Native AOT trimming. MP4 fixtures, the storage probe and external scripts stay outside release payloads. Test code in a binary and active production work are different measures.
- The [benchmark launcher](../src/tools/benchmark-clippy.ps1) has unbounded child waits and positional CSV dependencies. Bound waiting on the test-owned child and preserve its directory while active. Exercise parsers against small saved rows. Preserve the dedicated-desktop restrictions. No tool was removed.

## 6. Source and binary size

### Source in the tagged trees

Physical lines including comments and blank lines from `git archive <tag> src`. Count all C#, C, header and Rust files except the vendored NVIDIA `nvEncodeAPI.h`. Count all files under `src/tools` except `.gitattributes` once as tools, including scripts and source templates. Exclude media, project metadata, installers and workflows. The subtotal outside Tests and tools includes embedded instrumentation and Rust build source. It is an approximation of production source.

| Component | 1.11 | 1.17 | 1.18 | Change since 1.11 |
|---|---:|---:|---:|---:|
| Capture | 4,204 | 4,491 | 4,792 | +588 |
| Encoders | 2,167 | 2,217 | 2,300 | +133 |
| Storage | 934 | 1,388 | 1,477 | +543 |
| Muxing | 1,582 | 1,645 | 1,645 | +63 |
| Platform | 10,692 | 10,867 | 11,200 | +508 |
| UI | 3,182 | 3,226 | 3,414 | +232 |
| Config | 688 | 697 | 701 | +13 |
| Services | 1,539 | 1,578 | 1,584 | +45 |
| Program.cs | 433 | 435 | 435 | +2 |
| Windows native | 517 | 655 | 655 | +138 |
| Linux native | 1,830 | 1,830 | 1,830 | 0 |
| **Outside Tests and tools** | **27,768** | **29,029** | **30,033** | **+2,265** |
| Tests | 6,882 | 8,059 | 8,968 | +2,086 |
| Tools | 590 | 3,178 | 3,743 | +3,153 |
| **Total** | **35,240** | **40,266** | **42,744** | **+7,504** |

The subtotal grew 8.16%, compared with 21.29% overall. Storage grew 58% from a small base as it acquired queue bounds, fault recovery and packet lifetime rules. Review those invariants closely. Cutting the tests to reduce the line count would remove useful protection.

### Official releases, bytes

Compared [1.11](https://github.com/Mai-kun/Clippy/releases/tag/v1.11.0), [1.17](https://github.com/Mai-kun/Clippy/releases/tag/v1.17.0) and [1.18](https://github.com/Mai-kun/Clippy/releases/tag/v1.18.0). Each asset size and SHA-256 matched its saved GitHub metadata. Archive sizes use the downloaded files. Member sizes are uncompressed. Local development packages were excluded.

| File | 1.11 | 1.17 | 1.18 | Δ since 1.11 |
|---|---:|---:|---:|---:|
| Clippy.exe | 11,043,328 | 11,309,568 | 11,403,264 | +3.26% |
| clippy_nvenc.dll | 145,408 | 147,456 | 147,456 | +1.41% |
| Clippy-win-x64.zip | 5,024,486 | 5,148,153 | 5,190,539 | +3.30% |
| Clippy-Setup.exe | 5,541,379 | 5,626,412 | 5,653,314 | +2.02% |
| Clippy (Linux) | 9,972,216 | 10,199,912 | 10,299,768 | +3.28% |
| libclippy_linux.so | 466,008 | 466,008 | 466,008 | 0% |
| Clippy-linux-x64.tar.gz | 4,889,054 | 5,003,358 | 5,050,590 | +3.30% |

The Windows executable gained 359,936 bytes and Linux gained 327,552. Both contain new lifecycle behavior and additional tests. Embedded code, compiler versions, trimming and compression prevent attribution of each byte from line counts. Both endpoints retain six Windows and eight Linux payload files.

## 7. Dependency audit

- The endpoint [project file](../src/Clippy.csproj) diff adds version metadata only. Direct Windows references remain NAudio.Wasapi 3.1.0 and Vortice Direct3D11, DirectX, DXGI and MediaFoundation 3.8.3. Native AOT avoids a separate .NET runtime installation.
- [Linux native source](../src/native-linux/Cargo.toml) and the Cargo lockfile are unchanged. Rust uses `cc` for builds and has no ordinary crate dependencies. The endpoint Linux bridge binaries are byte-identical.
- Windows PE library import sets and Linux ELF needed-library sets agree across endpoints. Static inspection cannot inventory dynamic discovery. Windows still needs suitable graphics and audio support. The optional theme path dynamically resolves system uxtheme exports. Linux still depends on desktop facilities, PipeWire and capable drivers for the native path. Optional codecs, GStreamer, FFmpeg and desktop helpers depend on the chosen route. FFprobe serves verification.
- No new required UI toolkit, bundled codec suite, runtime service or general-purpose dependency was found. Keep alternate backends until their supported configurations are deliberately retired.

## 8. Memory and resource ownership

**Contracts to preserve**

1. Each live packet owns a rented array. Only RAM charges allocated array capacity across both tracks, including bucket slack. Its 1,024 MiB default is a live replay limit. The spare [packet pool](../src/Storage/PacketBufferPool.cs) has a separate 16 MiB ceiling.
2. One reader per shared budget can borrow the selected range. Eviction or Clear must keep those arrays out of reuse. Disposing the snapshot releases protection and drops references. A stalled save can retain up to another budget of detached arrays for that generation, plus metadata and other process memory. An overlapping internal reader can fall back to copies. Never describe this as a process-wide memory cap.
3. Hybrid keeps a 32-second RAM head and sends evictions to writer-owned queues. Each writer limits pending work including in-flight packets to 4,096 entries and 16 MiB video or 1 MiB audio. Reads share a five-second deadline. Gaps restrict export to a continuous decodable suffix. A wait deadline cannot cancel an in-flight disk operation.
4. [Windows Pause](../src/Capture/ScreenCapture.Recording.cs) invalidates stale work and retires audio before waiting on video. Callbacks and held frames must retire before the associated capture resources. NVENC must release mapped and registered inputs, buffers and session before device teardown. The 100 ms lock attempt allows FFmpeg cancellation. The subsequent lock wait can still depend on a synchronous native call returning.
5. A pending request may be refused if Pause invalidates its generation before snapshot validation. Once accepted, its protected snapshot can publish the original tracks during Pause. Resume starts empty. MP4 publication uses a same-directory temporary file and a final non-replacing rename. Shutdown's export-slot deadline limits waiting, with separate cleanup obligations.

**Resolved retention.** The [AAC worker](../src/Encoders/MfAudioEncoder.cs) keeps ownership through final drain even when its caller stops waiting. It shuts down the activated object and releases the transform and activation. Candidate enumeration storage, unused entries and media types are released. A wrapper becoming unreachable alone would not demonstrate native cleanup.

[Matched diagnostics](final-verification-118.md#windows-recording-resource-lifetime) used five warm-ups, 30 measured cycles and 600 ms after shutdown. Private commit growth in MiB/cycle went from +9.30 to +0.06 for WASAPI plus AAC and +8.56 to −0.02 for the full recorder. The original 1.8 s assertion subsequently stopped at cycle 70 while video was buffering. The follow-up allowed 3.5 s, completed 100 measured cycles, found the two large allocations once in each live sample and never after Pause, and settled at 36.04 MiB private commit after 60 s. The last 50 cycles had a −0.28 MiB/cycle slope.

**Separate GPU observation.** WGC alone reproduced the process dedicated counter steps. After settling, that counter showed 885.94 MiB for 105 starts while DXGI local and non-local usage were zero and total dedicated adapter usage was below the first pause. The evidence supports a reporting discrepancy. It does not identify a specific driver or Windows defect. Reopen only if process commit, DXGI, adapter usage or resource counts show corroborating sustained growth. The partial device replacement risk below has no demonstrated link to these counters.

## 9. Test coverage and reliability

Recounted the self-test step in the [tag workflow](https://github.com/Mai-kun/Clippy/actions/runs/52610906725), by suite boundaries, checking skip and failure lines separately.

| Suite | Windows AOT | Linux AOT |
|---|---:|---:|
| Parsers | 12 | 12 |
| Ring and storage | 38 | 38 |
| MP4 and ffprobe | 32 | 32 |
| Audio timeline | 3 | 4 |
| Notification card | 13 | 9 |
| Configuration, tray and updates | 32 | 34 |
| Platform-specific | 10 | 25 |
| **Passed** | **140** | **154** |
| Reported skips / failures | 0 / 0 | 0 / 0 |

294 executions yielded 176 distinct labels, 118 shared across targets. Labels can contain multiple assertions. The 30 AAC retirements and 500 HMENU lifetimes are nested checks. Keep cross-target repetition because AOT trimming, filesystem behavior and interop differ. No line or branch coverage percentage was measured.

| Evidence level | Established | Boundary |
|---|---|---|
| Deterministic and injected | [Ring tests](../src/Tests/RingBufferSelfTest.cs) cover eviction, reset, borrowing and spool faults. MP4 tests check timing, mutations and failed publication. Config tests cover defaults, migration, update selection and rollback. | [Windows Pause tests](../src/Tests/WindowsPauseSelfTest.cs) use substitute encoders. Add a held export through shutdown and a failed native wrapper replacement. |
| Native components | [Audio tests](../src/Tests/AudioPipelineSelfTest.cs) use simulated endpoints with real AAC. [Tray tests](../src/Tests/TraySelfTest.cs) read real hidden menus, grouping, checked and disabled state and command behavior. USER stayed at 1 and GDI at 0 across 500 builds. | Device timing, physical endpoint loss and visible popup rendering or navigation remain open. |
| Virtual Linux | [WSL, Xvfb and a null sink](final-verification-118.md#virtual-linux-capture) exercised FFmpeg fallback, D-Bus actions, process recovery and 29 full decodes. Both X11 cases ran in the hosted release. | The virtual recording omitted the native bridge. Compiling it and exercising X11 cannot establish Wayland portal, PipeWire or Linux GPU recording. |
| Windows hardware and test copies | [Previous runs](final-verification-118.md#windows-recording-and-export) used WGC, Direct NVENC, WASAPI, H.264 and HEVC with RAM and Hybrid, 23 decodes and an hour of recording. Six later controlled exports decoded with resumed tone onset 6.25–18.63 ms. The published Windows executable also started, recorded and exited cleanly in isolation. | Tone input was synthetic. Simulated device loss does not reproduce physical removal. Hardware stress and forced transitions used test copies. The published executable received a short startup check. |

The most valuable new coverage targets failures **between** steps already tested separately. Exercise a wrapper exception followed by retry, an audio source change during capture, an accepted save crossing shutdown, and stale requests arriving after recovery. Keep independent decode and timestamp checks since successful process exit alone misses incorrect files.

## 10. CI/CD and release infrastructure

- [Main CI](https://github.com/Mai-kun/Clippy/actions/runs/52610425703) built both targets and native bridges. The Windows job ran ten isolation tests and the application suite. Seven ffprobe-dependent assertions were skipped there. [Release](../.github/workflows/release.yml) acquired ffprobe and exercised them. Both Linux X11 cases skipped in one local environment ran on hosted CI and release.
- The release job alone has publication permission. It depends on both build jobs and checks filenames and unused release tags. Branch dispatch rehearses the builds without publishing. Main CI was checked before this tag, but the tag workflow has no dependency on that result.
- **Test gate weakness.** [LinuxSelfTest.Check](../src/Tests/LinuxSelfTest.cs) can print OK for a null result after a missing prerequisite printed SKIP. The Windows AAC group can also skip nested tests. A zero exit code cannot prove required capabilities ran. Require explicit outcomes, assert Xvfb, libXtst, ffprobe and Windows AAC availability on release runners, and fail unexpected skips. Keep ordinary local skips honest.
- **Toolchain upkeep.** Saved job annotations identify Node 20 actions being forced onto Node 24, including checkout, setup-dotnet, artifact upload/download and release publication. Follow [GitHub's migration guidance](https://github.blog/changelog/2025-09-19-deprecation-of-node-20-on-github-actions-runners/). Update action families in small changes and rehearse via dispatch. Review Windows IL2104 and Linux CA1416 at their sources. Avoid blanket warning suppression.
- **External inputs.** The Windows FFmpeg essentials URL follows a moving build with no pinned digest. Prefer a versioned archive, verified checksum and bounded transport retries. Keep Cargo locked. Record resolved Rust, .NET and Inno versions before deciding where tighter pinning pays off.
- **Provenance.** The [published release](https://github.com/Mai-kun/Clippy/releases/tag/v1.18.0) matched the tagged workflow and GitHub asset digests byte for byte. Extracted setup files matched the ZIP. Linux scripts matched Git blobs with LF endings and executable modes. Separately built local packages had different hashes. This verifies consistency with Actions, without proving reproducible builds or independent signatures.
- **Updater compatibility.** The three stable names are `Clippy-Setup.exe`, `Clippy-win-x64.zip` and `Clippy-linux-x64.tar.gz`. The [updater](../src/Services/UpdateService.cs) selects by platform and installation type and checks a supplied SHA-256. Publication verified Latest, the installer identity, v1.17 → v1.18 portable payload replacement with settings and saved-file sentinels, and isolated Linux installation with XDG autostart. Live installer handoff, automatic relaunch and systemd user activation remain unverified.

Preserve a small version of the local publication verifier in the repository in a future tooling change. Check the project, updater and installer versions together, exact six/eight-file payload inventories, script modes and LF before publishing. Compare downloaded bytes against the originating workflow and public digests afterward. This would replace repeated one-off scripts and guard the Windows wildcard packaging step.

## 11. Documentation and product usability

The [English](../README.md) and [Russian](../README_RU.md) guides and [example configuration](../config.example.json) agree on Only RAM, the shared 1,024 MiB live limit, 30/180-second saves and `TrayTheme: system`. Keep the explanations of Hybrid, keyframes, temporary export memory, shortened clips, fresh history after Resume and native settings groups.

- Correct the fixed −15 to −20 ms latency and exact zero-drift promises in both introductions. [Marker measurements](storage-export-optimization.md) found first-to-last-third drift estimates from −44.17 to +38.19 ms in 12 fully covered clips. These estimates include source and endpoint behavior. Describe capture-clock alignment and report measured ranges with conditions. Remove unsourced competitor resource comparisons.
- Describe XDG autostart alongside systemd in both Linux quick starts. Clarify that `NotificationType: none` suppresses ordinary visual feedback. [Important warnings and direct replies](../src/Services/NotificationCenter.cs) can still appear.
- Keep `TrayTheme` configuration-only. The [Windows implementation](../src/UI/WindowsMenuTheme.cs) checks a build allowlist, contrast status and optional exports. Build 26300 keeps native defaults. High or unknown contrast state also falls back. Linux rendering belongs to the desktop.
- Keep the [historical lock map](capture-locks.md) as historical evidence. Point readers from older gate decisions to the final conclusions and published run. Prefer one maintained ownership description with links from milestone reports over duplicating current rules in every report.

## 12. Confirmed defects and technical debt

Severity describes potential consequence. Benefit and implementation risk concern the **next proposed step**. H, M and L mean high, medium and low. **Direct** means source, tagged artifacts or explicit tests. **Observed** means a measured symptom whose cause may be uncertain. **Gap** means a scenario lacks adequate evidence. No confirmed open release-blocking recording regression emerged.

| Finding | Severity | Benefit | Risk | Evidence and scope |
|---|:---:|:---:|:---:|---|
| D1 · Partial D3D11 replacement | H | H | M | Direct control-flow defect. [RestoreCapture](../src/Capture/ScreenCapture.cs#L1136-L1150) writes device and context fields before [WinRT wrapping](../src/Capture/CaptureInterop.cs#L119-L130) can throw. The exception bypasses old device/context disposal and leaves a mixed set. Frequency and retained bytes unmeasured. |
| D2 · Timed Linux hotkey mismatch | M | M | M | Direct source discrepancy. [Program](../src/Program.cs#L345-L348) supplies the opt-in flag. [Linux Run](../src/Platform/LinuxPlatformBackend.cs#L215-L216) always starts [all listeners](../src/Platform/LinuxHotkeyService.cs#L68-L75). Actual key conflicts depend on the session. |
| D3 · Skips can look successful | M | H | L | Direct local skip/OK evidence and release exit-code checks. Published tag logs were clean. |
| D4 · Profile gaps cross generations | M | M | L | Direct source. [Timing.Last](../src/Capture/ReplayProfile.cs#L12-L48) survives sampling. A first picture after interruption can include the pause in an interval. This affects diagnostic tails, not MP4 timestamps. |
| D5 · User guidance overstates guarantees | M | M | L | Direct conflicts in section 11. No timing correction is justified by contradictory prose. |
| D6 · Release inputs and verification drift | M | H | L–M | Direct workflow and annotation evidence. Mutable tools, wildcard contents and local-only verification create maintenance work. |
| D7 · Audio source transition | M | H | L | Observed 43,735 padded sample frames over 17 gaps of 41–90 ms. Only the first coincided with [Discord exclusion switching](cpu-audio-memory-optimization.md). No encoder drops. See the [v1.18.2 controlled comparison](discord-audio-reliability.md). |
| D8 · Long waits and recovery races | H | H | M | Observed historical stalls plus gaps in rare fault tests. [GC evidence](gc-memory-optimization.md) includes a 692.806 ms natural pause and a separate 2,695 ms gap without GC progress. A session maximum for NVENC cannot explain a specific gap without time correlation. |

## 13. Prioritized future backlog

Priorities order work within each available environment. A high consequence with missing evidence calls for a test first. Effort is small (S), medium (M) or large (L). Ratings in the last column are **benefit / risk / effort** for the listed step.

| Priority | Work and completion criterion | Basis | B / R / E |
|---|---|---|---|
| P1 · implement | D1. Inject failure creating the replacement wrapper. Stage the complete device set locally, clean failed candidates, swap only on success and verify a clean retry and shutdown. | Direct | H / M / M |
| P1 · implement | D2. Gate Linux key listeners on the requested option. Cover timed runs with and without hotkeys and preserve IPC, signals and normal tray behavior. | Direct | M / M / M |
| P1 · implement | D3 and D5 in separate changes. Make a missing required capability fail release validation. Align both guides and the example with real behavior. | Direct | H / L / S |
| P1 · verify | Real Linux Wayland, portal, PipeWire and GPU capture. Verify actual backend and audio, both storage modes, pause, recovery and full MP4 decode with timestamp checks on a suitable host. | Gap | H / L / L |
| P1 · verify | D7. Compare controlled audio before, during and after Discord source switches. Track endpoint format, timestamps, padding and decoded onset with a fixed-source control. | Observed | H / L / M |
| P1 · verify | D8. Inject stalled publication through shutdown and check that no partial becomes visible. Separately exercise physical display and audio endpoint loss. Require renewed producer output, [preservation of compatible history](../src/Capture/ScreenCapture.cs#L1198-L1241) and rejection of stale callbacks or incompatible snapshots. | Gap | H / M / M–L |
| P2 · maintain | D6. Migrate GitHub Actions, stabilize FFmpeg acquisition and track the package verifier in separate reviews. Require a successful no-publication rehearsal. | Direct | H / L–M / M |
| P2 · verify | Native Windows menu navigation, DPI, rendering, contrast and theme fallback on representative builds. Preserve system rendering whenever support is uncertain. | Gap | M / L / M |
| P2 · verify | Live installed upgrade, updater restart and rollback in an approved disposable environment. Verify settings, saved clips, autostart and a single restarted recorder. Include Linux systemd activation separately. | Gap | H / M / M |
| P2 · measure on trigger | D4 and D8. Separate steady frames from transitions in profiler output. For recurrent stalls correlate GC, scheduling, lock ownership, NVENC and file publication on one clock. Bound developer harness waits. | Direct + observed | M / L / M |
| P3 · defer | Gaming performance. Only benchmark with repeatable gameplay, recorder-off controls, matched codec, storage and frame pacing, and frame-time tails. | Gap | M / L / L |
| P3 · defer | Windows monitor selection and Hybrid spool location. Require evidence of demand, stable display identity across removal, and clear path ownership, free-space and cleanup behavior respectively. | Gap | M / M / M–L |
| P3 · defer | Configurable FPS, resolution scaling and quality presets. First establish a use case and cost bounds for GPU conversion, cadence, GOP, bitrate and A/V consistency. | Gap | M / H / L |
| P3 · defer | Separate audio tracks and AV1. Require a clear workflow, hardware availability, timestamp and mux support, fallback behavior and playback compatibility tests. | Gap | M / H / L |
| Reject for this product | Native menu icons, custom-rendered menus, dashboards and galleries. No demonstrated recording or usability gain warrants a second presentation path or more handle ownership. | Product fit | L / M / M |

**Keep rejected experiments off the active roadmap.** A generic memory ownership framework would obscure the specific packet and COM lifetimes. Retain the synchronous NVENC path unless [correlated evidence](nvenc-async.md) shows blocking on active input that warrants an async queue and new shutdown semantics. [Hybrid batching](storage-export-optimization.md) only reduced calls materially in a model that also added delay. Further idle reductions risk rate control and keyframe access. WGC requests of 4–6 ms showed no consistent advantage and 16 ms admitted only 47.78–47.93 pictures/s in the [interval trial](idle-v1.15.0.md). Keep the existing pacing.

## 14. Recommended next development stage

Start with the three testable failure paths D1–D3 and the D5 wording corrections. Keep fixes independently reviewable with a failing regression first. Use the existing device-free suites and release rehearsal. Reserve dedicated hardware time for the P1 gaps as it becomes available. Do not make a new feature depend on an unverified performance claim.

Exit this stage when failed device creation leaves a coherent owner set, Linux timed recording obeys its switches, release skips are explicit and the user guides match measured behavior. Reassess the hardware evidence before expanding scope. Existing long-run measurements remain useful unless a change affects their recording path.

## 15. Audit change record

The only tracked audit change is this report, in `docs(audit): review Clippy v1.11.0 through v1.18.0`. The audited code remains `0f6829a`. No application, test, workflow, installer, version or release changes are part of the audit.
