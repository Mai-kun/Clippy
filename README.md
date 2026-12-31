# 📎 Clippy

**English | [Русский](README_RU.md)**

> **A featherweight, no-compromise instant replay recorder for Windows 10/11 and Linux (Wayland).**  
> An alternative to ShadowPlay and Medal without a required account.

[![GitHub Release](https://img.shields.io/github/v/release/Mai-kun/Clippy?style=flat-square&color=blue)](https://github.com/Mai-kun/Clippy/releases)
[![License: MIT](https://img.shields.io/badge/License-MIT-green.svg?style=flat-square)](LICENSE)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%20%2F%2011%20%26%20Linux%20Wayland%20x64-informational?style=flat-square)]()
[![Build](https://img.shields.io/badge/Runtime-Native%20AOT%20(.NET%2010)-purple?style=flat-square)]()

---

### 🎯 What makes Clippy different?

Most modern game recorders (Medal, Outplayed) are built on Electron: 300–500 MB installers, 1.5–2 GB of RAM, and precious frames stolen from your games. ShadowPlay drags in a separate NVIDIA stack, a forced login, and a pile of telemetry services.

**Clippy attacks the problem from the systems side:**

* 🚀 **Direct NVENC on Windows** — Clippy passes the desktop texture from `Windows.Graphics.Capture` to NVENC in GPU memory.
* **Idle recording on Windows** — After one second without new desktop frames, Direct NVENC targets half the selected rate (30 repeats per second at 60 FPS, 15 at 30 FPS). The first new frame restores normal pacing. [Earlier measurements at 60 FPS](docs/idle-v1.15.0.md)
* **Audio levels on Windows** — Clippy uses SIMD when available to measure peak levels without modifying the audio samples. [CPU, audio and memory measurements](docs/cpu-audio-memory-optimization.md)
* 📦 **Tiny footprint (~8 MB):** a fully native executable (Native AOT) with no .NET Runtime requirement. The release archive weighs about 4 MB.
* 🧠 **Only RAM by default.** Clippy keeps replay history in memory without writing temporary video or audio files. Choose **Hybrid (RAM + SSD)** in the tray to use less RAM.
* 🎬 **Hardware HEVC (H.265) out of the box:** a three-minute clip weighs 110–140 MB at the default 6 Mbps, and about half of that at 3 Mbps.
* 🎧 **Audio and video sync.** Clippy uses capture timestamps to align each audio track to the clip’s first video keyframe. The offset can vary by device and change over time. Switching audio sources can cause a brief gap.
* 🪟 **Clean background start:** no flickering black console windows — Clippy boots straight into the system tray, runs on hotkeys (F8 / F9) and announces a saved clip with a small card.

---

## Quick start

Three simple ways to install:

### 1. Installer (`Clippy-Setup.exe`)
Grab `Clippy-Setup.exe` from the [releases page](https://github.com/Mai-kun/Clippy/releases). No admin rights needed: it installs to `AppData\Local\Programs\Clippy`, adds a Start menu shortcut, offers optional startup with Windows and supports one-click silent updates.

### 2. Portable (`Clippy-win-x64.zip`)
Unzip anywhere and run `Clippy.exe`.

### 3. Linux (`Clippy-linux-x64.tar.gz`)
Unpack the archive and run `./install.sh`. No sudo needed: it installs to `~/.local/share/Clippy`, symlinks `~/.local/bin/clippy`, adds the icon to the application menu and sets up autostart via `systemd --user`. To remove it, run `~/.local/share/Clippy/uninstall.sh`; your clips and settings stay.

- **System:** the release is built on Ubuntu 24.04 (glibc 2.39), and an older system may not run it. The built-in capture and hardware encoder need `libpipewire-0.3`; without it, and for encoding on the CPU, Clippy uses `gst-launch-1.0` and `ffmpeg`. `libfdk-aac` 2 is optional: without it `ffmpeg` encodes the sound. `pactl` lists the sound devices for the tray menu, and `zenity` or `kdialog` lets you choose a folder there.
- **Wayland:** works on KDE Plasma, Niri, Hyprland and other compositors — capture goes through the XDG ScreenCast Portal + PipeWire. On the first start your desktop asks which screen to share. The answer is remembered; **Select Screen / Monitor...** in the tray menu asks again.
- **Hardware encoding:** NVIDIA NVENC inside the Clippy process, through CUDA. If that does not start, GStreamer's `nvh265enc` / `nvh264enc` take over.
- **Tray icon:** a `StatusNotifierItem` in the system tray (left click saves a short clip, right click opens the menu). GNOME shows it only with the AppIndicator extension.
- **Hotkeys:** a desktop with the global shortcuts portal, such as KDE Plasma, asks once whether Clippy may use F8/F9. On X11, and in games that run through XWayland, they work at once. Anywhere else, bind `clippy --save-short` and `clippy --save-long` in your compositor's shortcut settings. The last resort is the `input` group (`sudo usermod -aG input $USER`, then log in again): Clippy then reads the keyboard directly, but so can every other program you run. `sudo gpasswd -d $USER input` takes you out again.
- **Logs:** `journalctl --user -u clippy` shows what the recorder printed.

> `ffmpeg.exe` is **not** required: direct access to the NVENC chip (`clippy_nvenc.dll`) plus Windows Media Foundation for system-audio encoding make Clippy fully self-contained. Only without NVENC (e.g. AMD/Intel GPUs) does it need ffmpeg: drop `ffmpeg.exe` next to the exe or put it on your PATH.

Once started, Clippy quietly appears in the system tray next to the clock. Launch any game — hit **F8** right after a spectacular moment to save the last 30 seconds, or **F9** for the last 3 minutes. Clippy records the primary Windows display by default. Choose another in **Video Settings → Monitor**.

To quit: right-click the tray icon → **Exit**.

---

### Hotkeys

| Key | Action | Default duration |
|---|---|---|
| **F8** | save a short clip | 30 seconds |
| **F9** | save a long clip | 3 minutes |

Both keys are rebindable right from the tray context menu (F1–F12, NumPad 0–9) or via `config.json`. Hotkeys are global and work over fullscreen games.

On Windows the game receives the key as well, and it does not matter whether Shift, Ctrl or Alt is held. If F8 or F9 does something in your game (F9 is often quick load), pick another key in the tray. On Linux with X11 it is the other way round: the key reaches only Clippy.

**On Windows, if the game or its launcher runs as administrator, the hotkeys do nothing while it is in front**, without a sound or a card. Windows hides the keyboard from programs that do not have the same rights. Press Alt+Tab to get to another window and press F9 there, or save from the tray menu. Clippy keeps recording in the meantime. You can also start Clippy as administrator. The autostart shortcut does not do that.

After a clip is saved, Clippy plays its short built-in sound and shows a save notification: by default a compact dark banner in the top-right corner in Medal / ShadowPlay style — it doesn't steal focus or swallow clicks (never interrupts the game), fades in, shows the length and size of the clip for a couple of seconds and softly fades out. Windows' own notification chime is muted, so you only hear Clippy's sound. A clip that could not be saved has a sound of its own, two falling notes, and the card gives the reason. The style is switchable in the tray (**Notifications** menu) or via `NotificationType` in `config.json`: `overlay` (in-game banner), `windows_toast` (plain system notification), or `none` (sound only; answers to a click in the tray menu and problems are still shown).

---

## Settings: `config.json`

Next to `Clippy.exe` (on Linux in `~/.local/share/Clippy`) you'll find `config.example.json` — a sample of every setting, with comments in Russian. Edit your existing `config.json` or copy the example if the file is missing. Clippy reads the file when it starts.

| Parameter | Default | Description |
|---|---|---|
| `OutputFolder` | `clips` | Folder for saved clips |
| `LogsFolder` | `logs` | Folder for the logs of ffmpeg. At startup only the 10 newest session logs are kept; no other file in the folder is touched. Clippy's own logs are always in `logs` next to the program |
| `TrayTheme` | `system` | Config only. After **Restart**, Windows requests the system (`system`), light (`light`) or dark (`dark`) menu appearance. High contrast and unsupported builds, including Windows 11 build 26300 and later, keep native defaults. The Linux desktop controls rendering. |
| `TrayMenuIcons` | `true` | Set to `false` in config.json and choose **Restart** to hide menu icons. Windows omits them in high contrast or if contrast detection fails. Linux panels may hide or restyle them. The Clippy tray icon stays the same. |
| `TrayMenuAnimations` | `false` | On Windows, Clippy requests no animation for the root popup. [TPM_NOANIMATION](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-trackpopupmenuex) still applies when menu fading is enabled. Set to `true` and restart to restore system behavior. Nested submenu animation was not independently verified. |
| `BufferStorageMode` | `ram_only` | Replay storage, either `ram_only` or `hybrid` |
| `MaxBufferMemoryMB` | `1024` | Shared video and audio buffer limit in MiB for Only RAM (1–4096) |
| `ShortClipSeconds` | `30` | Short clip length (F8), greater than 0 and up to 1800 seconds |
| `LongClipSeconds` | `180` | Long clip length (F9), greater than 0 and up to 1800 seconds |
| `ShortClipHotkey` | `F8` | Short clip hotkey (`F1`–`F24`, `NumPad0`–`NumPad9`) |
| `LongClipHotkey` | `F9` | Long clip hotkey (`F1`–`F24`, `NumPad0`–`NumPad9`) |
| `PlaySoundNotification` | `true` | Play a sound when a clip is saved, and another one when it could not be |
| `CustomSoundPath` | `""` | Custom notification sound (`.wav`); empty or missing file = the sound built into `Clippy.exe` |
| `NotificationType` | `overlay` | Save notification style: `overlay` (Medal / ShadowPlay banner), `windows_toast` (system notification) or `none` (sound only) |
| `CheckForUpdates` | `true` | Ask GitHub for a newer version on startup, and every hour until it answers. Nothing is installed without a click |
| `WindowsMonitor` | `""` | Windows only. Empty or missing follows the primary display. The tray saves a specific monitor’s device interface path here. |
| `VideoEncoder` | `nvenc_direct` | Encoder: `nvenc_direct` (0-copy VRAM) / `h264_nvenc` / `h264_qsv` (Intel) / `h264_amf` (AMD) / `libx264` (CPU). On Windows all but the first need ffmpeg, and the first is used when there is none. On Linux `libx264` is the CPU and every other value is NVENC |
| `VideoCodec` | `hevc` | Video codec: `hevc` (H.265, ~2× more efficient) / `h264` |
| `VideoFrameRate` | `60` | Recording target in FPS. Choose `30` or `60` |
| `VideoResolution` | `native` | Output bounds. Choose `native`, `1080p`, `900p`, `720p` or `480p` |
| `VideoBitrateMbps` | `6` | Hardware video target in Mbps (2–50). CPU encoding keeps CRF 20 |
| `MaxClipsFolderSizeGB` | `0` | Disk quota for clips in GB. `0` = unlimited (10 / 20 / 30 / 50) |
| `AudioMode` | `mixed` | One AAC mix (`mixed`) or separate system and microphone tracks (`separate`). Apply with **Restart**. |
| `AudioEncoder` | `media_foundation` | Windows only. What encodes the sound: `media_foundation` (Windows' own AAC) / `ffmpeg` |
| `AudioDevice` | `default` | Which system output to capture: `default` (follows the system) or an exact device name/ID from the tray **Audio Device** menu |
| `IgnoreDiscord` | `true` | On Windows, exclude one detected Discord desktop process and its children. While filtering, Windows supplies sound from all outputs together and ignores `AudioDevice` |
| `RecordMicrophone` | `false` | Enable microphone capture in either audio mode |
| `MicrophoneDevice` | `default` | Which microphone: `default` (follows the system) or one from the tray **Microphone** menu |

### Disk-space guard

Before writing a clip, Clippy checks the destination for enough space to hold the video, audio and MP4 metadata plus 1 MiB. If the drive cannot report free space, Clippy tries the save. Space can still run out during a write. Capture continues after a failed save. Free up space and retry while the moment is still in the buffer.

Clippy writes a unique `.part` file in the clips folder, closes it, then renames it to `.mp4` without overwriting an existing file. Only a completed clip gets a save confirmation. This protects against partial MP4s, but power loss can still cost data. On Linux the filesystem must support `renameat2` with `RENAME_NOREPLACE`. On the first save after startup or a folder change, Clippy tries to remove abandoned `.clippy-export-<GUID>.part` files older than 24 hours.

**Clips Storage Limit** (`MaxClipsFolderSizeGB`) is off by default (`0`). At startup and after a successful save, Clippy permanently deletes the oldest clips over the limit. The quota counts only MP4s matching Clippy's current or legacy naming patterns, such as `clip_2026-10-10_21-14-33.mp4` or its `-2` variant. To keep a clip outside the quota, give it a different name such as `final-round.mp4`. Unfinished files do not count.

If you choose a limit or a folder in the tray and the clips already there are over the limit, Clippy names how many it would delete and how large they are. On Windows it asks first and deletes nothing unless you answer Yes. On Linux a card warns you: the clips go at the next save or start, so until then you can choose Unlimited again.

In tray mode, Clippy saves clips on request. **Exit** waits up to 60 seconds for an active export and saves no extra clip.

### Replay storage and memory

Clippy aims to keep **190 seconds** of encoded video and audio. That gives the three-minute clip an extra 10 seconds to find a starting keyframe. A longer clip or `--record` run extends the target, so a five-minute clip gets 310 seconds.

* **Only RAM (Default)** keeps the replay in memory. Clippy starts no spool writers and creates no replay files. The OS may still use the Windows pagefile or Linux swap. Settings, logs and saved MP4s still go to disk. New installations and older configs with a missing or invalid `BufferStorageMode` use this mode.
* **Hybrid (RAM + SSD)** keeps about 32 seconds in memory and writes older packets to temporary files in `%TEMP%\Clippy\spool` on Windows or normally `~/.cache/Clippy/spool` on Linux. An explicit `hybrid` setting survives updates.

Choose **Buffer Storage** in the tray, then **Restart** to apply the change. The menu shows which mode is active and which will take effect after restart. **Save any replay you want to keep first.** Restart clears unsaved history.

In Only RAM, `MaxBufferMemoryMB` limits the allocated video and audio packet buffers together. At 6 Mbps, 190 seconds of video alone is about 143 MB before audio and allocation overhead. If the limit is reached, Clippy drops the oldest data up to a decodable keyframe and warns once per session. Clips and `--record` output can be shorter. Clippy never switches to disk automatically.

**Reduced Replay History** means Hybrid is using a shorter continuous recording. Capture continues in RAM if a queue fills or the disk fails. A save waits up to five seconds for older replay data across all tracks. Writing the MP4 itself can take longer. If the older data is unavailable, Clippy uses the recent history in RAM, starting at a keyframe. Without a usable keyframe the save fails. Try again after a few seconds.

Hybrid queues up to 16 MiB of video and 1 MiB of audio. Each queue holds up to 4,096 packets including the write in progress. With two audio queues, each gets half the audio allowance (512 KiB and 2,048 packets). After a replay disk error, Clippy waits for 30 seconds of recording before trying to write new packets. The history fills again without changing your storage setting.

Total process memory also includes the encoders, up to 16 MiB of reusable packet buffers and temporary export data. Only RAM reads the selected packets directly during export. If capture evicts them before the save finishes, those buffers stay in memory until the export releases them. A stalled save can hold up to one additional replay limit of packet arrays. [Export memory measurements](docs/storage-export-optimization.md)

### Audio tracks

Open **Audio Settings → Audio Mode**. **Mixed (Default)** keeps the current behavior, including for older configurations. Clippy records system sound and mixes in your voice if **Microphone → Record Microphone** is on. Choose **Separate Tracks** for editing. The check mark shows your saved choice. Save any replay you want to keep before choosing **Restart** to apply a mode change. In Separate Tracks, turning microphone recording on or off also starts fresh replay history.

Separate Tracks writes a single MP4 with **System Audio** as the default track when available and **Microphone** as a second track when enabled and present. Many players play only one track at a time. Use the player's audio track selector to switch, or mix the tracks in a compatible editor to hear both. Clippy adds no extra mix. A source that supplied no packets is omitted. When a source drops out, the clip may contain a gap or silence. Windows Discord exclusion applies only to system sound. A physical microphone can still pick up speakers.

On Linux, a separate microphone track requires `pactl` and FFmpeg with PulseAudio input support. Select a microphone input in the tray. Output monitors are excluded from microphone selection. The system track and video can continue while Clippy retries an unavailable microphone.

### Video quality

Open **Video Settings → Quality Preset** to set all three values together. A preset leaves your codec, encoder, monitor, audio, replay settings, hotkeys and clip folder alone. **Only RAM** remains the default.

| Preset | Resolution | Frame rate | Hardware bitrate |
|---|---|---:|---:|
| Performance | 720p | 30 FPS | 3 Mbps |
| Balanced (default) | Native | 60 FPS | 6 Mbps |
| Quality | Native | 60 FPS | 12 Mbps |
| Custom | Last manual combination | | |

You can change **Resolution**, **Frame Rate** or **Video Bitrate** separately. An exact match selects the corresponding preset automatically. Other combinations show **Custom**. When you leave Custom through the tray, Clippy remembers one combination in `LastCustomVideo`. Custom becomes available once you have used a manual combination. Upgrading keeps your existing bitrate. Missing resolution and frame rate settings mean Native and 60 FPS.

Save any replay you want to keep before switching. **Windows** marks saved changes with **(after Restart)**. Choose **Restart** once to apply them and start a fresh history. **Linux** restarts the video pipeline when you apply a change, or uses the settings when you resume. A change to frame rate or output size starts new video history. Exports that already own a snapshot can finish.

**Native** keeps the capture size, rounded down to even dimensions when needed. The other options fit the full picture within 1920×1080, 1600×900, 1280×720 or 854×480. Portrait sources use the same bounds rotated. Clippy keeps the aspect ratio within even-pixel rounding and never enlarges a smaller source. For example, 2560×1080 at 720p gives 1280×540. Actual frame timing depends on desktop activity and encoder load. Lowering FPS reduces the number of frames processed.

Windows scales on the GPU with D3D11. If scaling is unavailable, choose Native and restart. On Linux, resizing PipeWire video requires GStreamer with `videoscale`. The in-process CUDA path handles unchanged dimensions. Direct X11 capture can also resize through FFmpeg. CPU encoding uses CRF 20, so Balanced and Quality produce the same CPU settings. Actual bitrate and clip size vary with content.

### HEVC (H.265) codec efficiency

The `VideoCodec` parameter in the config (and the **Video Codec** tray menu) switches between `hevc` (H.265, default) and classic `h264`. On Windows it applies to `nvenc_direct`; the ffmpeg encoders always write H.264.

Measured on a real 1080p@53fps recording:

| Codec & bitrate | Short clip (F8, 30 s) | Long clip (F9, 180 s) |
|---|---|---|
| H.264, 6 Mbps | 20.4 MB | 120.3 MB |
| HEVC, 6 Mbps | 18.4 MB | 109.3 MB |
| **HEVC, 3 Mbps** | **10.9 MB** | **60.9 MB** |

At 3 Mbps a three-minute HEVC clip takes only **~60 MB** while keeping the picture clear in fast scenes.

A plain Windows PC may not play HEVC clips, and that includes the PC of a friend you send one to: the built-in players need the **HEVC Video Extensions** from the Microsoft Store. Without them, use a player that brings its own decoder, such as VLC, or switch **Video Codec** to H.264.

---

## Windows monitor selection and recovery

In **Video Settings → Monitor**, **Primary Monitor (Automatic)** follows changes to the primary display. Choose a named display to keep recording that one across restarts. If it disappears, the menu marks the saved choice unavailable. Clippy retries that display and never switches to another on its own. You can choose another display at any time.

Windows can assign a different device path after a port or driver change. If the saved choice stays unavailable, select the monitor again. Mirrored displays that share a capture source cannot be selected individually.

After Windows reports sleep and wake, Clippy reopens previously active capture and leaves a paused recorder paused. A wake, monitor switch or capture size change starts fresh replay history for video and audio. Saves that already have a snapshot can finish. Clippy retries failed audio devices independently of video. When Discord filtering is required but unavailable, system audio stays off until filtering recovers.

Recovery depends on notifications and drivers. Physical sleep, unplugging a display or audio device, and a GPU reset remain unverified. Simulated failures cannot establish how a particular device will recover.

## System tray menu

Pausing preserves saved clips. If Clippy has already taken a snapshot for a save, it can finish writing the file while paused.

Right-click the tray icon. The first row shows recording health and the replay time you can save. Windows also shows this in the icon tooltip. Double-click on Windows to open the clips folder. Left-click on Linux to save a short clip.

**Pause Recording** stops video and audio and clears replay history. **Resume Recording** starts fresh. Restarting Clippy also starts recording. The save keys (F8 and F9 by default) cannot save while paused or before new history is ready. If only part of the requested replay is available, Clippy saves it and shows the actual and requested durations.

Use **Replay Settings** for durations and storage, **Video Settings** and **Audio Settings** for capture, and **Hotkeys** and **Notifications** for feedback and controls. **Advanced** contains the config file, folders and platform-specific actions.

| Menu item | What it does |
|---|---|
| **Save Last 30 Seconds (F8)**, **Save Last 3 Minutes (F9)** | save a clip without the hotkey; the rows show the lengths and keys you have set |
| **Open Clips Folder** | open the clips folder in your default file manager |
| **Open Last Clip** | play the freshest clip in your default player |
| **Select Clips Folder...** | pick the clips folder via the system dialog |
| **Video Settings → Monitor** | Windows only. Follow the primary display or select one monitor by name and resolution |
| **Select Screen / Monitor...** | Linux only: choose another screen to record |
| **Copy Diagnostics** | Windows only. Copy recording status and startup preferences without paths or device names |
| **Open Config** | open the settings file, `config.json`, in a text editor |
| **Short Clip Duration** | short clip length: 15 / 30 / 60 seconds |
| **Long Clip Duration** | long clip length: 1 / 2 / 3 / 5 minutes |
| **Buffer Storage** | choose **Only RAM (Default)** or **Hybrid (RAM + SSD)**, then select **Restart** |
| **Quality Preset** | apply Performance, Balanced or Quality, or restore Custom |
| **Resolution** | keep Native or fit the picture within the selected bounds |
| **Frame Rate** | target 30 or 60 FPS |
| **Video Bitrate** | target 2 to 50 Mbps on hardware. Each row estimates the size of one minute of video |
| **Video Encoder** | encoder. Windows: `nvenc_direct` (0-copy VRAM), `h264_nvenc` or `libx264`. Linux: NVENC or the CPU. A row that needs ffmpeg is grey until there is one |
| **Video Codec** | codec: `HEVC (H.265)` or `H.264` |
| **Short Clip Hotkey** | independent hotkey (F1–F12, NumPad 0–9) |
| **Long Clip Hotkey** | independent hotkey (F1–F12, NumPad 0–9) |
| **Clips Storage Limit** | disk quota: Unlimited / 10 / 20 / 30 / 50 GB |
| **Notifications** | how a saved clip is announced: Game Overlay, Windows Toast (**System Notification** on Linux) or Sound Only; **Play Sound** turns the sound on or off |
| **Audio Device** | which system output to capture: Default (System) or any active device — for multi-device setups where the default is not what you hear |
| **Audio Mode** | select **Mixed (Default)** or **Separate Tracks**, then choose **Restart** |
| **Microphone** | **Record Microphone** enables voice capture. Use the rows below to select a microphone |
| **Ignore Discord Sound** | On by default on Windows. Clippy checks for Discord every two seconds. Audio captured before detection stays in replay history. A game launched as a child of Discord is also excluded. Browser audio and other Discord process trees can still be recorded |
| **Start with System** | Linux only: start Clippy when you log in |
| **Open Logs Folder** | open the `logs` folder next to the program |
| **Check for Updates** | check GitHub for a new version and install it. When available, the row shows the version, e.g. **Update to v1.19.0** |
| **Restart** | soft-restart Clippy |
| **Exit** | quit safely |

Most settings apply immediately. **Buffer Storage** requires **Restart** on both platforms. On Windows a new resolution, frame rate, bitrate, codec or encoder also requires **Restart**. Clippy saves changes to `config.json` automatically and keeps your comments and manual edits. If the file has a mistake that makes it unreadable, Clippy says so, runs on the defaults, and keeps your file as `config.json.bad` before writing a new one. A single value that cannot be used is reported at startup and its default is used until you correct it.

---

## System requirements

- **OS:** Windows 10 (build 19041+) or Windows 11, x64. For Linux see [above](#3-linux-clippy-linux-x64targz).
- **Runtime:** none — the binary is pure Native AOT, no .NET install needed.
- **GPU:** NVIDIA GeForce (GTX 900+ / GTX 10xx / RTX) for hardware Direct NVENC (0-copy VRAM), with driver **551.76** or newer (Linux: **550.54.14** or newer). On a Windows laptop that has integrated graphics as well, Clippy records on the NVIDIA GPU, which then stays switched on while Clippy runs. On AMD/Intel graphics the CPU encodes (x264, on Linux x265 for HEVC), which needs an external ffmpeg.
- **Bridge library:** `clippy_nvenc.dll` ships in the release and must sit next to `Clippy.exe`.
- **Audio** comes from system output. You can enable a separate microphone input in the tray. On Windows, switching sources can briefly interrupt system sound. If Clippy cannot check for Discord or start the required exclusion stream, it pauses system audio and retries automatically. Video and the microphone can continue. Studio endpoints (24-bit / 48 kHz PCM) are converted to 16-bit before encoding.

---

## Command-line keys

Day to day you just click the shortcut. For automation and diagnostics:

| Flag | Purpose |
|---|---|
| `--console`, `--debug` | launch with a console window for the live log |
| `--help`, `-h`, `--usage` | print help |
| `--record [seconds]` | record video to a file for a fixed duration, 30 minutes at most (less above 16 Mbit/s) |
| `--audio` | enable system audio for `--record` |
| `--hotkeys` | enable hotkey handling for `--record` |
| `--tray`, `--minimized` | show the tray icon during `--record`; a normal start always has it |
| `--encoder=NAME` | override the video encoder for this run (Windows) |
| `--export-at=S` `--export-dur=S` | automatically cut a clip during a test recording |
| `--save-short`, `--save-long` | have the running Clippy save a clip (Linux), for shortcuts of your own |
| `--stop` | quit the running Clippy (Linux) |
| `--smoke` | checks devices, tray, config, updates and sound one by one, without recording (Windows) |
| `--test-parsers`, `--test-ring`, `--test-mp4`, `--test-audio-timeline`, `--test-card`, `--test-config` | built-in self-tests for containers, the buffer, audio time stamps, the notification card, and settings with the tray menu, quota, logs and updates |
| `--test-linux` | built-in self-test of the Linux recorder: what it does after a failure (Linux) |
| `--test-windows` | the part of `--smoke` that needs no device: the way of the sound from a device to the clip, updates and exit (Windows) |
| `--test-nvenc-native` | 30-frame hardware test through direct NVENC in VRAM (Windows) |

---

## Building from source

You need the .NET 10 SDK and Visual Studio 2022 Build Tools with the C++ components (for the native bridge and the Native AOT link step):

```powershell
# 1. Compile the C Direct-NVENC bridge
src\native\build.cmd

# 2. Publish the native binary
dotnet publish src/Clippy.csproj -c Release -r win-x64 -p:PublishAot=true -o publish
```

The finished self-contained build lands in `publish/`. See [CONTRIBUTING.md](CONTRIBUTING.md) for the full workflow.

---

## License

Distributed under the permissive [MIT](LICENSE) license.
