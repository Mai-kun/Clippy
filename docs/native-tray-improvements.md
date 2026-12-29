# Clippy v1.18.0 development report

See the [final verification follow-up](final-verification-118.md) for updated capture, upgrade and MP4 evidence.

**Release decision — NO-GO.** The working source targets the next release. Version
metadata stays at 1.17.0 pending real desktop and hardware verification. No release
packages, tag, push or publication. See the [isolation policy and guest results](testing-infrastructure.md).

## Baseline and scope

Before implementation the checked-out main, origin/main and peeled v1.17.0 tag
agreed on `fa952d837546efbdc2fb1fbfe1f889bc9a7f8acb`. The tree was clean.

The baseline already offered configurable short and long replay keys and durations,
folders, last clip playback, quota and replay storage, bitrate, codec and encoder,
audio device and microphone, notification style and sound, dynamic update actions,
restart and exit. It used Win32 HMENU and a native notification icon on Windows,
StatusNotifierItem and D-Bus Menu on Linux. Windows already had Discord exclusion.
Linux already had portal screen selection and autostart. The existing overlay,
system notification, configuration, folder selection and update paths remain in use.

Windows already had WGC, D3D11, direct NVENC and FFmpeg options, health checks,
recovery backoff, adaptive repeats and a 60 FPS ceiling. Linux had the portal,
PipeWire, native bridge, GStreamer and X11 fallback. Both used the same storage
and MP4 code. This work retains the icon, native drawing, settings format,
Only RAM default, Hybrid opt-in, packet pool limits and clip quota policy. No new
application package, service, persistent theme watcher or UI framework.

## Native menus

Both platforms expose the following top level, in order. Durations, shortcuts and
the update action follow the current settings and update state.

```text
Recording — 3:10 available
─────────────────────────────
Save Last 30 Seconds (F8)
Save Last 3 Minutes (F9)
Pause Recording
─────────────────────────────
Open Clips Folder
Open Last Clip
─────────────────────────────
Replay Settings           >
Video Settings            >
Audio Settings            >
Hotkeys                   >
Notifications             >
Advanced                  >
─────────────────────────────
Check for Updates
Restart
Exit
```

| Group | Windows | Linux |
|---|---|---|
| Replay Settings | Short Clip Duration, Long Clip Duration, Buffer Storage, Clips Storage Limit | Same |
| Video Settings | Video Bitrate, Video Codec, Video Encoder | Same plus Select Screen / Monitor |
| Audio Settings | Audio Device, Microphone, Ignore Discord Sound | Audio Device, Microphone |
| Hotkeys | Short Clip Hotkey, Long Clip Hotkey | Same |
| Notifications | Existing overlay, toast, sound-only and sound options | Existing desktop equivalents |
| Advanced | Open Config, Select Clips Folder, Open Logs Folder, Copy Diagnostics | Open Config, Select Clips Folder, Open Logs Folder, Start with System |

Windows still opens the clips folder on double-click. Linux activation still saves
the short replay. Linux panels control how the status row and tooltip appear.
Windows builds a menu only on demand. The native tooltip uses the same health
observation. Windows diagnostics are generated only on request. The text includes
version, Windows version, capture type, status, storage and startup video preferences.
It omits paths, device strings, credentials and process data. Encoder preference
does not prove actual backend use. Memory ownership follows the
[Win32 clipboard contract](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-setclipboarddata).

## Recording contract

* Pause is an explicit command. It retires the current generation, refuses new
  exports, stops video and audio, retires replay writers and clears live history.
  The menu reports stopping while teardown runs. Neither scheduled recovery nor a
  duplicate pause click can turn capture back on. Tray, update and hotkey handling
  remain available. A timed recording cannot be paused from the tray.
* A borrowed snapshot retained through publication stays valid even after its
  packets leave the live ring. A request still acquiring a snapshot can fail
  when capture changes. Pause does not acquire the export slot or wait for
  unrelated output I/O. Old drains and delayed requests cannot populate a new ring.
* Resume creates fresh rings and a clean recovery state. Pending restart settings
  stay pending. Pause is not persisted. No default key was added. Save actions are
  disabled while paused or buffering. A refused key reports why. A shorter
  decodable suffix can be saved and the notification compares rounded durations.
* Status distinguishes buffering, recording, stopping, paused, recovering,
  unavailable and degraded Hybrid. Windows reuses its half-second health timer.
  Linux uses the recorder's stop wait with a one-second timeout when a tray exists
  and coalesces D-Bus updates. A fresh encoder alone cannot establish readiness.
* Availability measures from the first usable keyframe to the latest encoded
  timestamp. Ring and spool metadata account for eviction and known gaps on
  either track. Degradation can reduce the result to the RAM tail. Missing or
  late sound follows the existing video-only export policy. The label floors
  seconds and reports less than a second separately. A request can still lose
  history to concurrent eviction or a disk failure after this observation.

## Appearance and configuration

Set `"TrayTheme": "system"`, `"light"` or `"dark"` in config.json and choose
**Restart**. Missing and invalid values fall back to system. No theme selector.
Linux uses desktop rendering. The Windows menu still uses CreatePopupMenu,
AppendMenuW, TrackPopupMenuEx and DestroyMenu. A temporary process preference is
restored before command dispatch. The
[undocumented uxtheme exports](https://github.com/ysc3839/win32-darkmode/blob/master/win32-darkmode/DarkMode.h)
are resolved dynamically by ordinal on an explicit build allowlist. Missing exports,
unknown builds and enabled or indeterminate
[high contrast](https://learn.microsoft.com/en-us/windows/win32/api/winuser/ns-winuser-highcontrastw)
leave standard native rendering in place. The host build 26300 takes that fallback.
The build list is a compatibility guard, not a list of visually tested systems.

## Verification and release gates

| Evidence | Outcome |
|---|---|
| Windows x64 | Managed tests and Native AOT publish succeeded. Seven device-free suites exited 0. No local ffprobe, so deep MP4 checks skipped here. SharpGen.Runtime emitted IL2104. |
| Linux x64 | Rust bridge and Native AOT built in WSL. Device-free suites include private D-Bus and Xvfb tests. Two CA1416 platform warnings. WSL reported unavailable user systemd session. No real desktop or PipeWire claim. |
| Resource lifetime | Five warmups and 500 HMENU build/destroy cycles. Windows GDI 0 → 0, USER 1 → 1. No popup tracking, theme activation or real keyboard navigation in this check. |
| Configuration and actions | Missing, invalid and normalized themes, previous settings, pending restart, unchanged settings, menu layout and disabled commands, redaction, duplicate clicks and save feedback exercised by self-tests. |
| Recording regression | Synthetic encoders and packets, generation changes, blocked producer and export slot, retired snapshot, empty and partial replay, paused health checks, recovery and shutdown. Tests cannot establish live driver behavior. |
| Storage and mux | Synthetic ring eviction, keyframes, Hybrid writer deadlines, degradation, reset, recovery, snapshot and atomic output tests passed. Linux ffprobe checked H.264 and HEVC fixtures and audio timing. Renamed clips stayed outside automatic cleanup. |
| Installation | Sandbox tested the published 1.17 installer. WSL tested user-local XDG install, reinstall and removal in disposable HOME, preserving test config, token and clip. systemctl and uninstall's stop command stubbed to protect shared services and legacy IPC. Linux scripts tracked with LF and mode 100755. |
| Review | Independent source review found blocked producers, teardown ownership and stale command risks. Follow-up review closed the reported source findings through b9215b0. |
| Real UI | Pending light/dark screenshots, high contrast, DPI, placement, activation, checkmarks, icons, clipboard, hotkeys and repeated visible openings on interactive systems. No substitute screenshots. |
| Hardware and endurance | No approved isolated rig. Live WGC, PipeWire, audio stop, recovery, 30/180-second exports, real pause A/V boundaries, full decode and the 60-minute mixed lifecycle remain open. |
| Release | Pending cross-version upgrade, actual service restart and updater handoff, final versioning and package checks. No v1.18.0 Setup, ZIP or tarball sizes or checksums exist. |

### Synthetic file decode

The final Native AOT runs logged 133 successful check lines on Windows and 150
on Linux. Windows logged one ffprobe availability skip and seven dependent skips.
All seven suites per platform returned zero. WSL lacked gst-launch-1.0 and used
the fallback in the intentionally missing-display test.

FFmpeg decoded four Linux fixture MP4s. Frame counts matched the sample counts
for three H.264 tracks (90 each), one HEVC track (11) and one AAC track (131).
Packet DTS increased strictly on every track. Decoding to the null muxer initially
reported repeated timestamps. Passing through timestamps at microsecond precision
cleared the H.264 warnings. The existing HEVC container fixture contains B-frames
but assigns times in decode order. It produced two non-monotonic output timestamp
warnings even at high precision. A private copy re-encoded with B-frames disabled
passed the MP4 suite and decoded all 11 frames without those warnings. Production
encoders disable B-frames. The checked-in fixture and muxer are unchanged.
These checks do not substitute for decoding live exports.

### Active versus paused measurements

| Counter | Active | Paused |
|---|---|---|
| User/kernel CPU and context switches | Unmeasured | Unmeasured |
| GPU Video Encode and 3D | Unmeasured | Unmeasured |
| Working set, private commit, threads and handles | Unmeasured | Unmeasured |
| Spool writes and recording overhead with tray closed | Unmeasured | Unmeasured |

On a separately approved isolated rig compare matched active, idle, paused and
resumed windows with the v1.17 baseline. Record the encoder from session logs.
Exercise H.264 and HEVC in Only RAM and Hybrid, 60 FPS, idle-to-active transitions,
sleep, display recovery, storage faults, outstanding exports and repeated pauses
over at least 60 minutes. Check for no producer activity while paused and no
background spool writes in Only RAM. Verify fresh video and audio markers after
resume, atomic file visibility and complete decoding after recording stops.
The local BuildMgr hook rejected the separate latency test script. No latency
result is claimed.

### Deferred options

* Keep native text-only items. Bitmap contrast, checkmark spacing and DPI across
  actual light, dark and high-contrast popups need interactive evidence.
* Leave FPS and native resolution unchanged. Changing only a menu value would
  leave pacing, repeats, timestamps and GOP timing inconsistent. No validated
  hardware scaling path or 30 FPS end-to-end run was available. No presets.
* Windows keeps primary-display capture. Safe selection needs stable identities
  through removal and recovery. Linux keeps its existing picker.
* No alternate spool path until ownership, permission failures and cleanup of
  arbitrary directories can be guaranteed. No Linux clipboard dependency.

## Draft release notes

- Pause recording from the tray and resume with a fresh replay. Save shortcuts
  explain when a replay is unavailable.
- Check recording status and available replay time at the top of the menu.
  A saved clip shorter than requested shows both durations.
- Find replay, video, audio, hotkeys and notification settings in native submenus.
- Windows can request a light or dark native menu through TrayTheme and copy
  a compact diagnostic summary from Advanced. The desktop may retain its own theme.
- Existing storage choices, hotkeys, clip folders and saved recordings carry over.
