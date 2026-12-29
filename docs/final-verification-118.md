# Clippy v1.18.0 final verification

The [resource lifetime investigation](#windows-recording-resource-lifetime)
supersedes the memory findings and gate assessments from earlier runs.
The [Windows crash investigation](#windows-crash-investigation) covers the
native tray fix and endurance evidence. The original verification used
`075de93dd6a0e8146296a28a9c69664709599f1a`.

## Evidence scope

The [development report](native-tray-improvements.md) covers the original audit,
menu structure, device-free self-tests and [draft release notes](native-tray-improvements.md#draft-release-notes).
The [isolation workflow](testing-infrastructure.md) covers the guest launcher,
safety checks and the previous disconnected capture attempt. The results here
supplement those runs.

The checked binaries matched the earlier Native AOT evidence by SHA-256.

| Verification input | SHA-256 |
|---|---|
| Windows x64 | `afdb5732496341940c25b8ae23137e7617704cdd040cd2d2434aea911f7bf8ae` |
| Linux x64 | `66983c3de9ae241c41f2d8c1932fd87bbb023cf36179d1222d3df1d2b9b26f2f` |
| Linux native bridge | `dbf66f190538e258da733de38bac99eb0a8a6415c43befca7fcf36a6032ee4ea` |

Both previous builds passed seven self-test suites each. Reused the results for
unchanged code. A cached developer copy of ffprobe 9.1 was available outside the
normal Windows PATH. Reran the Windows MP4 suite through the isolated launcher
with that tool on the child process PATH. All 32 checks passed without skips,
including PTS mutation tests, AAC and HEVC. The four output fixtures matched the
previously decoded Linux files byte for byte. The earlier HEVC fixture has
B-frames with decode-order timestamps. The separate no-B-frame control decoded
without the timestamp warnings. No production muxing changes.

## Windows and display isolation

The [Microsoft Sandbox CLI documentation](https://learn.microsoft.com/en-us/windows/security/application-security/application-isolation/windows-sandbox/windows-sandbox-cli)
and installed help distinguish System from ExistingLogin. Connecting opens an
RDP window. [LogonCommand](https://learn.microsoft.com/en-us/windows/security/application-security/application-isolation/windows-sandbox/windows-sandbox-configure-using-wsb-file)
runs after sign-in. No supported invisible interactive login was found.

* ExistingLogin again returned 0x80070520 on a fresh Sandbox. The upgrade probe
  ran as System in session 0. No connect, minimization or post-login disconnect.
* The previous session 0 probe lacked Explorer and a taskbar. D3D11 and synthetic
  H.264 and HEVC NVENC tests passed there. WGC reported a missing service and
  WASAPI found no loopback endpoint. No interactive comparison was possible.
  The absence of a shell explains the missing tray. Its causal role in the
  WGC and audio failures remains unknown.
* No additional virtual display or suitable configured VM was identified.
  Attaching a dummy plug or installing a driver on the workstation would change
  topology. Capture selects the primary again after recovery. Keep the workstation
  unchanged.

### Window capture feasibility

[CreateForWindow](https://learn.microsoft.com/en-us/windows/win32/api/windows.graphics.capture.interop/nf-windows-graphics-capture-interop-igraphicscaptureiteminterop-createforwindow)
is already declared in CaptureInterop. An HWND-derived GraphicsCaptureItem could
feed the existing frame pool and D3D11/encoder path. ScreenCapture.Recover
obtains the primary monitor, and health checks track primary-monitor changes.
A one-time substitution could capture unrelated desktop contents on retry or
resume. No existing test-only path pins the item's identity across every restart
and stops on destruction. The session 0 WGC failure precedes item selection.

No host window was created. Unfocused, partly obscured, fully obscured and
minimized states remain unverified. [Microsoft's sample](https://github.com/microsoft/Windows.UI.Composition-Win32-Samples/blob/master/cpp/ScreenCaptureforHWND/README.md)
excludes minimized windows from capture. Fresh changing markers are necessary
because a keep-alive frame can be a repeated picture. Window targeting also
does not isolate system audio. The experiment stopped without changing production.

### Theme and native UI

The candidate's existing native tests covered theme values, invalid and missing
configuration, compatibility branches and HMENU lifetime. The previous five
warmups and 500 creation/destruction cycles measured GDI 0 → 0 and USER 1 → 1.
No menu was displayed during those cycles.

A separate throwaway copy of WindowsMenuTheme substituted build, contrast
state and export lookup results, and rejected any attempt to call the ordinals.
All 18 combinations fell back safely. Each of system, light and dark was tested
against build 26300, high contrast, unknown contrast, and a simulated missing
ordinal 135, 136 or both. The latter cases released the library once. This
fault injection checks fallback logic only. It does not validate native dark
rendering. The actual build 26300 stays on standard native menus. Optional forced
dark is not a release gate. Live menu usability still needs observation.

## Upgrade rehearsal

* Windows Sandbox used the published v1.17.0 Setup and a private Inno build
  packaged through BuildMgr with the original installer script. Checked distinct
  old and new executable hashes and the exact installed candidate, NVENC DLL
  and config example. A pre-theme file with explicit Hybrid and F6/F7 and a
  renamed sentinel survived upgrade and removal byte for byte. The binary read
  the seeded 20 Mbps value and rejected an overlong duration before capture.
  Install, replacement and removal returned zero. All ten launcher tests passed.
* Linux used the published v1.17.0 archive and the candidate binaries with
  the LF, mode 100755 installation scripts. A private profile, PID and mount
  namespaces and private /tmp protected legacy IPC. The XDG route ran with
  systemctl disabled. The new executable and bridge matched. Quota enforcement
  removed only a sparse test clip above the configured limit. A real renamed
  MP4, config and portal token retained identical hashes through uninstall.
* Both rehearsals replaced different binaries. Version metadata remains 1.17.0.
  They do not prove online discovery, a versioned 1.18 upgrade, live updater
  handoff or a running systemd service restart.

## Virtual Linux capture

Ubuntu 24.04 in WSL ran the unchanged Native AOT executable in private user,
mount, PID and network namespaces with a private /tmp, HOME, session bus,
Xvfb at 320×180 and a PulseAudio null sink. Test-only Ubuntu utilities were
unpacked locally with package hash checks. No system installation. Each case
had a dedicated X server, audio server, test profile and artifact directory.
Only the private X server received test F8/F9 events. The Rust bridge was
intentionally omitted from these capture copies to exercise the Linux FFmpeg
fallback. Video used x11grab and libx264 or libx265 at a requested 60 FPS.
Audio used the private monitor source and AAC. No host microphone or speaker.

A test StatusNotifierWatcher registered the live tray. D-Bus Menu calls read
the actual grouped layout and dispatched Pause, Resume and Exit. Pausing
disabled save rows and changed the tooltip to Paused. Both FFmpeg child PIDs
disappeared, the server's recording stream count fell to zero, and F8/F9 and
IPC refused saves. Resume created new PIDs and showed Buffering followed by
less than one second available. The generator changed color and tone with
each generation. No panel rendered the menu. Physical GPU, PipeWire, real
desktop appearance, placement, DPI, navigation and screenshots remain untested.

### Resource samples

Each cell gives active → paused for two approximately eight-second windows.
CPU milliseconds are user + kernel, summed for Clippy and its capture children.
RSS sums process resident sets, which may double count shared pages. Context
switches are the approximate change across live task counters. Counts of
threads and open file descriptors are end-of-window observations.

| Software path | CPU ms | Context switches | RSS KiB | Threads | FDs |
|---|---|---|---|---|---|
| H.264 RAM | 730+340 → 20+40 | 11226 → 449 | 137936 → 33664 | 39 → 14 | 34 → 21 |
| H.264 Hybrid | 860+280 → 40+20 | 12020 → 617 | 137776 → 33304 | 42 → 15 | 37 → 18 |
| HEVC RAM | 2330+470 → 20+20 | 22070 → 469 | 148084 → 32996 | 42 → 14 | 34 → 16 |
| HEVC Hybrid | 2440+600 → 30+30 | 20992 → 552 | 149492 → 33508 | 45 → 14 | 37 → 18 |

These isolated software workloads overlapped. Use the observations to confirm
producer shutdown only. They are unsuitable for native performance comparisons.
GPU engines, Windows handles, private commit, power and gaming impact remain
unmeasured.

### Exports and recovery

All four cases saved a short partial replay immediately after a new start, then
exercised more pause/resume cycles and both configured hotkeys. Durations below
are video track seconds from ffprobe. The initial keyframe can precede the
requested boundary. The last column is an additional 180-second request racing
pause, separate from the F9 result.

| Software path | Partial | F8 | F9 | Extra transition request |
|---|---:|---:|---:|---|
| H.264 RAM | 4.027 | 30.901 | 180.103 | 180.368 |
| H.264 Hybrid | 4.032 | 30.634 | 180.820 | 180.087 |
| HEVC RAM | 4.022 | 30.599 | 180.819 | 180.086 |
| HEVC Hybrid | 4.023 | 30.566 | 180.753 | ERR, no file |

* H.264 Hybrid and HEVC RAM covered eight publications with inotify. Each
  closed its private .part before a matching move to the final name. In
  each race the harness requested pause at .part creation and export succeeded.
  The HEVC Hybrid IPC request returned a generic error just after pause with
  no partial file left. The result is consistent with the generation check
  during snapshot acquisition. No log proves the exact refusal or that a
  borrowed snapshot had already been accepted. The [subsequent export
  investigation](export-pause-118.md) established a pre-acceptance refusal
  from the absence of the muxer's entry messages.
* In the HEVC Hybrid case a test-owned regular file blocked creation of the
  spool directory. The audio writer reported I/O failure and the label changed
  to Hybrid degraded with 31 seconds available. Clearing the fault allowed
  disk writes again. The label stayed degraded during refill, then returned
  to Recording and the long export succeeded. An initial harness assertion
  counted filenames and failed because Linux unlinks open spool segments.
  The completed rerun measured test-owned open file descriptors instead.
* One additional H.264 RAM run lasted 639.91 seconds with 38 pauses, 37 resumes,
  12 MP4s and a clean tray exit while paused. A test killed its own x11grab process
  and immediately requested pause. No producer restarted during the subsequent
  12-second wait. Paused samples ranged from 31,964 to 34,884 KiB RSS, 14 to 16
  threads and 14 to 27 open descriptors. These are short virtualized observations,
  not a 60-minute native endurance result.
* After recording ended, all 29 MP4s from these runs and the two preliminary
  trials decoded completely. Checks counted 89,529 pictures, 1,510 keyframes
  and 69,485 AAC packets. Every file began on a keyframe, PTS and DTS increased
  strictly on each track and AAC packet boundaries were contiguous. Maximum
  absolute end-time skew was 31.11 ms. Color markers and quarter-second
  tone checks found no prior-generation markers. This sampling does not prove
  frame-exact A/V synchronization.
* The four main partial clips had 0.775–0.811 seconds between the first picture
  and first captured audio. The existing aligner inserts leading silence.
  One preliminary clip had about two seconds of silence. In that clip the
  last silence packet occupied 122 microseconds. The initial 8 kHz analysis
  conversion warned about a repeated output timestamp. Rechecking at native
  48 kHz with the source time base and sampling PCM offline avoided the
  conversion warning. No timestamp rewrites were made to the files. No whole
  silent quarter-second was found after tone onset or in any full-length clip.

## Decision and remaining environment

Independent source review and the new evidence do not establish interactive
Windows usability or real WGC/WASAPI lifecycle behavior. Release remains blocked.
Use a dedicated Windows machine with an active Explorer session, a working
primary display or already connected dummy plug, NVIDIA GPU and audio output.
Verify live tray actions, recording, recovery, both storage modes, actual NVENC
backend, pause and accepted exports, audio start timing, full decode and the
60-minute mixed native run there. Keep its desktop separate from the workstation.

The pre- and post-run host inventory matched, and the launcher confirmed guest
shutdown. No visible host client, test window, host input, display changes,
system features, installed Clippy changes or new runtime dependencies were
required. No continuous host focus telemetry was collected. The version bump,
release rebuilds and package checks await release-critical evidence.

## Application regression follow-up

The [audio repeat](audio-resume-118.md#regression-coverage) and [export
tests](export-pause-118.md#permanent-regression-checks) confirmed the earlier
findings. The changes in `16ae8b6` and `bfc4ed1` cover tests and evidence.
Recorder startup, replay storage, muxing, native tray code and configuration
remain unchanged.

Both x64 Release builds succeeded through BuildMgr. Windows Native AOT
reported the SharpGen.Runtime trimming warning IL2104. The managed Linux
cross-build reported CA1416 for two existing Unix file-mode calls.
The Linux suites ran in the private WSL environment with the existing
native bridge. The tone repeat used the earlier Linux AOT build without
the bridge to exercise the FFmpeg fallback.

| Device-free suite | Windows | Linux |
|---|---:|---:|
| Parsers | 12 | 12 |
| Ring | 38 | 38 |
| MP4 with ffprobe | 32 | 32 |
| Audio timeline | 3 | 4 |
| Card | 13 | 9 |
| Config | 32 | 34 |
| Platform | 10 | 25 |
| **Passed** | **140** | **154** |

No reported skips. The Linux platform suite was rerun after adding the
write-failure control. All ten mocked launcher tests passed. No Windows
desktop interaction or Sandbox run was performed. Hidden native menu
construction and destruction again left GDI at 0 and USER at 1.

Older profiles without `TrayTheme` use `system`. Invalid theme values fall
back to `system` and produce a diagnostic. The native menu stays on its
standard path for unknown Windows builds, high or unknown contrast state,
or missing theme exports. The config tests cover preservation of explicit
Hybrid mode, hotkeys, comments and unknown fields. No migration is required.

## Windows crash investigation

The three reported launches of `24a50b4` reached WASAPI and the ten-second
video progress check. No exit code, error log or matching Windows crash report
identified their final action. An isolated copy started with the original
`Start-Test.ps1`, registered F6/F7 and recorded for about 91 seconds until
requested to exit. The first supervisor misparsed inherited stdout after exit.
The launcher and recorder both returned zero.

On Windows build 26300 the previous tray theme code queried high contrast
before checking the build. A traced probe terminated inside the second
`LocalFree` of a scheme returned by `SPI_GETHIGHCONTRAST`. A separate Native AOT
probe of the original method also exited with heap corruption `0xC0000374`
on call two. The popup path is the only production caller. This reproduces a
fatal defect, though the original process exits cannot be attributed conclusively.

Fix `5330314` checks the allowlist first and reads the WinRT high-contrast
flag without handling a native scheme pointer. The fixed Native AOT probe
read the flag and returned native fallback for 150 calls covering system,
light and dark. The Windows suite also exercises that fallback on 26300 and
verifies that unsupported builds skip the query. Two starts through the same
launcher with the fixed executable recorded successfully and exited zero
on request. The native menu test kept GDI at 0 and USER at 1 over 500 cycles.

### Windows recording and export

Four 205-second runs of the fixed Native AOT executable used the isolated
replay profiler and ordinary desktop activity. Session logs confirmed WGC,
Direct NVENC at 1920 × 1080 and 60 fps, and WASAPI loopback with AAC.
H.264 and HEVC each produced 30- and 180-second exports in Only RAM and
Hybrid. Neither RAM run wrote to the spool.

Separate Native AOT test copies called the recorder directly, without desktop
input. These tests disabled notification presentation and used the profiler
without a tray or hotkeys. The HEVC Hybrid run completed 3,600 seconds with
three 50-second pauses, ten saves and a clean exit. A simulated device loss
caused Recovering, a replacement NVENC session and a return to Recording.
An accepted 180-second save paused after snapshot validation and before writing.
It published one complete file. Requests made while paused created none.
A separate H.264 Only RAM run completed twelve resumes and exited while paused.
Its accepted save protected 10,940,416 bytes of evicted packets through Pause.

All 23 Windows files decoded fully after measurements ended. Every temporary
file was renamed to its final MP4. No partials remained. The 94,638 video
and 73,902 audio packets had strictly increasing PTS and DTS per track,
initial video keyframes, zero starts and contiguous AAC packet boundaries.
Maximum absolute end skew was 79.465 ms. Nine short saves lasted 30.00–30.98 s
and seven long saves 180.00–180.99 s. The seven early saves lasted 3.60–3.72 s
or 8.30–8.55 s. All six early post-Resume cuts began after their corresponding
Resume on both capture clocks. Only two files exceeded the decoder's silence
floor. No controlled Windows content markers established audible onset or
frame-exact synchronization. Test recordings were deleted after validation.

### Resource observations

The 3,598 one-second samples included 3,385 steady recording and 126 steady
paused intervals. The table gives process means, excluding startup, transitions,
recovery and shutdown. CPU is a share of all logical CPUs. Switch counts are
lower bounds. Ordinary activity varied throughout the run.

| Metric | Recording | Paused |
|---|---:|---:|
| User / kernel CPU | 0.272% / 0.368% | 0.001% / 0.004% |
| Context switches/s | 751 | 47 |
| Private commit / working set, MiB | 196.3 / 111.5 | 168.9 / 120.7 |
| Threads / handles | 24.7 / 628.7 | 17.6 / 507.9 |
| GPU 3D / Video Encode | 19.33% / 10.31% | 0% / 0% in 83 available samples |

Recording averaged 59.91 video and 46.88 audio packets/s, 10,178,231 ring
bytes, 4,935,157 cached pool bytes and 104 Hybrid writes/s. The p95 encode
interval was 22 ms. Total GC pause time was 1.674 s. Pausing stopped internal
sampling. Producer references cleared, frame counters stayed fixed, rings
and cache emptied, and external process write counters stayed zero. The first
pause had no GPU engine counters. No controlled performance comparison was made.

The rapid test showed dedicated GPU counter growth from 83.83 to 185.13 MiB.
An additional diagnostic copy forced collection and waited for finalizers
after each pause. Six cycles encoded normally, six skipped frame submission,
and six also skipped texture acquisition. Across all 18 cycles the tracked
managed wrappers became unreachable and DXGI local usage returned to zero.
The Windows dedicated counter still increased 8.4375 MiB per cycle and
private commit rose from about 88 to 218 MiB. The source of that growth
remains unresolved. No forced collections were added to production.

### Builds and remaining gates

Both x64 Native AOT builds and the locked release Rust bridge built through
BuildMgr. Windows reported IL2104 and Linux two CA1416 warnings. All seven
suites per platform exited zero. Windows had 140 passes, plus successful
device smoke and native NVENC tests. Linux had 152 passes and two X11 skips
for hotkeys and overlay despite their subsequent OK lines. Ten isolation
harness tests passed. The Linux test archive matched its eight staged files.
The isolated 440 Hz test decoded four clips with three resumes. The measured
onset followed the timing padding by 21.1–21.3 ms. Hybrid failure recovery,
snapshot ownership, failed-write cleanup and configuration compatibility passed.

Release remains blocked by unexplained memory growth and incomplete interactive
tray coverage, including rendering on supported builds, high contrast and
navigation. Physical display and audio endpoint loss, controlled Windows A/V
markers, live Linux PipeWire capture and cross-version upgrade and handoff
remain unverified. No release package was produced.

## Windows recording resource lifetime

The follow-up to the 18-cycle diagnostic found two independent effects.
Clippy retained the Windows Media Foundation AAC encoder across recording
generations. Starting Windows Graphics Capture (WGC) also increased the
per-process dedicated GPU counter, even in a process with no audio encoder.

### Method

Separate Native AOT test copies ran on Windows build 26300 with a GeForce
GTX 1660 SUPER. Each case used a fresh process, five warm-up cycles and 30
measured cycles. Samples were taken 600 ms after each shutdown. Component
tests held resources for at least 350 ms from cycle start. The full recorder
used WGC, Direct NVENC H.264, Only RAM and WASAPI loopback. Matched runs
sampled recording at 1.8 s, then called the actual Pause and Resume paths.
No forced collections, working set trims or process restarts between cycles.

The table reports least-squares slopes of process private commit in MiB per
cycle. Small slopes over 30 cycles include ordinary allocator and scheduling
variation. The graphics controls did not use AAC.

| Component | Before | After AAC fix |
|---|---:|---:|
| Idle control | +0.02 | |
| D3D11 device and immediate context | −0.003 | |
| Device, texture and view | +0.09 | |
| WinRT device wrapper | +0.07 | |
| Capture item alone | +0.01 | |
| Frame pool | +0.06 | |
| Unstarted session | −0.04 | |
| Session started without callbacks or frame acquisition | +0.05 | |
| WGC with one acquired frame (600 ms minimum) | +0.21 | |
| Direct NVENC open and close | +0.25 | |
| Direct NVENC with synthetic frames | −0.01 | |
| WASAPI alone | +0.11 | |
| AAC encoder without input | +0.64 | +0.08 |
| WASAPI and AAC without video | +9.30 | +0.06 |
| Full recording, matched first 30 cycles | +8.56 | −0.02 |

### Native ownership

WASAPI with AAC alone grew from 68.02 to 338.30 MiB of private commit.
The private working set grew from 64.34 to 333.69 MiB. With the fix the
respective ranges from first to last sample were 13.43 to 15.57 MiB and
9.35 to 12.10 MiB. Before the fix each streamed generation left two private
regions with 7,077,888 and 1,298,432 committed bytes. All 35 pairs including
warm-up remained after a further 15 s paused in the full recorder. The
managed heap slope was only +0.011 MiB per cycle in that run.

The previous code disposed the transform wrapper but left its activation
object alive. [MFTEnumEx](https://learn.microsoft.com/en-us/windows/win32/api/mfapi/nf-mfapi-mftenumex)
transfers the list and each activation reference to the caller.
[IMFActivate](https://learn.microsoft.com/en-us/windows/win32/api/mfobjects/nf-mfobjects-imfactivate-shutdownobject)
also requires shutdown of the activated object. The encoder now owns the
successful activation through worker shutdown, including a slow drain.
Failed candidates and unused entries are released, the original array is
freed, and selected and rejected media types are disposed. The regression
test detected the retained activation on the old path. It checks release,
continuous timestamps, tone onset and refusal of late packets over 30 real
AAC generations.

In the matched post-fix run all 69 completed measurements showed one pair
while live and none after Pause. The test stopped when its fixed 1.8 s
assertion saw Buffering with 80 audio packets and no video on cycle 70.
This was a test failure and gives no evidence about when that frame would
have arrived. A separate 100-cycle run allowed 3.5 s before checking both
producers and paused for an additional 60 s at the end.

### Full stress run and counter validation

All 105 sessions including warm-up reached Recording with video and audio.
Each new recording advanced the generation by two across Pause and Resume.
The previously retained pair appeared exactly once in all 100 live samples
and zero times in all paused and settling samples. The rings held 0.67–2.13
MiB live. Replay and packet pool byte counts were zero on every pause.
The recorder shut down cleanly.

| Metric, MiB unless noted | First pause | Pause 100 | After another 60 s |
|---|---:|---:|---:|
| Private commit | 175.96 | 192.18 | 36.04 |
| Private working set | 66.23 | 80.81 | 23.25 |
| Estimated managed heap | 7.18 | 7.30 | 5.01 |
| Process handles / threads | 551 / 26 | 570 / 22 | 445 / 9 |
| DXGI local / non-local | 32.17 / 8.17 | 23.73 / 8.17 | 0 / 0 |
| Process dedicated counter | 126.04 | 961.39 | 885.94 |
| Adapter dedicated / shared | 2421.54 / 184.42 | 2502.73 / 201.01 | 2321.87 / 257.14 |

Private commit varied from 147.35 to 241.96 MiB. Its slope was +0.17 MiB
per cycle over 100 cycles and −0.28 over the last 50. Total working set
ranged from 102.24 to 140.48 MiB and settled at 57.61 MiB. The managed heap
stayed between 4.50 and 10.28 MiB. These measurements support bounded
usage in the tested workload. The exact owner of every transient allocation
was not measured.

The meter matched the D3D11 adapter LUID to DXGI node 0 and to the process
and adapter performance counters on physical adapter 0. WGC start alone,
without acquiring a frame, took the process dedicated counter from 8.44 to
143.44 MiB with zero DXGI usage after each stop. The D3D11 and NVENC
controls did not reproduce this. In the full run the process counter grew
by 8.48 MiB per cycle. Its settled value was exactly 105 × 8.4375 MiB
despite zero DXGI usage and lower total dedicated adapter usage than at
the first pause. Adapter totals include other activity.

The excess is consistent with per-process accounting drift associated with
WGC start. There was no matching sustained increase in resident GPU usage.
[Microsoft documents a similar counter issue](https://learn.microsoft.com/en-us/troubleshoot/windows-client/performance/gpu-process-memory-counters-report-wrong-value).
The test cannot attribute the discrepancy to a particular Windows or driver
implementation. It does establish that the private commit leak occurred
independently, even with no graphics device in the audio path.

With one frame acquired per session, the WGC-only process counter increased
by exactly 8.4375 MiB per cycle, finishing at 295.31 MiB for 35 starts.
Private commit settled to 19.65 MiB and both DXGI segments to zero. The
D3D11 debug layer and VMMap were unavailable. No driver change or
system-wide tracing was needed.

### Recording and regression checks after the fix

The Windows Native AOT build passed 140 checks across seven suites, including
the 30 AAC generations and 500 native HMENU lifetimes. GDI stayed at zero
and USER at one. The native theme fallback and menu state checks ran without
automating the desktop. Visual popup navigation, forced themes and a real
high-contrast desktop remain unverified.

An isolated recorder used the existing paced PCM tone source in place of
WASAPI, with real WGC, Direct NVENC, Media Foundation and MP4 output.
H.264 Only RAM and HEVC Hybrid each produced a startup export and two
post-Resume exports. In both cases the first save paused after snapshot
validation and before writing. All six MP4s fully decoded with initial
keyframes, zero starts, strictly increasing PTS and DTS, contiguous AAC
and the four expected frequencies. No partials remained. The capture
clocks excluded pre-Resume packets on all four resumed saves.

The first audible sample above the test threshold occurred at 11.45 and
61.44 ms on startup and 6.25–18.63 ms after Resume, within 10 ms of the
audio packet offset from video. Maximum absolute end skew was 79.68 ms.
This checks recorder timing independently of physical endpoint latency.
All six files were removed after validation. The separate 100-cycle run
used actual WASAPI. The earlier codec and storage matrix, 23 decodes and
hour-long recording stand because the fix only changes AAC ownership
and teardown.
