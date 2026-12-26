# 📎 Clippy

**English | [Русский](README_RU.md)**

> **A featherweight, no-compromise instant replay recorder for Windows 10/11 and Linux (Wayland).**  
> A ShadowPlay and Medal replacement with none of the Electron bloat, none of the mandatory logins, and none of the background CPU tax.

[![GitHub Release](https://img.shields.io/github/v/release/Mai-kun/Clippy?style=flat-square&color=blue)](https://github.com/Mai-kun/Clippy/releases)
[![License: MIT](https://img.shields.io/badge/License-MIT-green.svg?style=flat-square)](LICENSE)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%20%2F%2011%20%26%20Linux%20Wayland%20x64-informational?style=flat-square)]()
[![Build](https://img.shields.io/badge/Runtime-Native%20AOT%20(.NET%2010)-purple?style=flat-square)]()

---

### 🎯 What makes Clippy different?

Most modern game recorders (Medal, Outplayed) are built on Electron: 300–500 MB installers, 1.5–2 GB of RAM, and precious frames stolen from your games. ShadowPlay drags in a separate NVIDIA stack, a forced login, and a pile of telemetry services.

**Clippy attacks the problem from the systems side:**

* 🚀 **0.2% CPU and 0-copy VRAM:** the desktop frame captured via `Windows.Graphics.Capture` goes straight into the NVENC chip in video-card memory — no hundreds of MB/s pumped through the CPU and PCIe.
* 📦 **Tiny footprint (~8 MB):** a fully native executable (Native AOT) with no .NET Runtime requirement. The release archive weighs about 4 MB.
* 🧠 **Two-tier hybrid buffer:** the freshest 32 seconds live in RAM, while the long 3-minute tail spills to an SSD cache — process memory stays pinned at ~50–120 MB.
* 🎬 **Hardware HEVC (H.265) out of the box:** a three-minute clip weighs 110–140 MB at the default 6 Mbps, and about half of that at 3 Mbps.
* 🎧 **Reference-grade A/V sync:** audio latency locked at -15…-20 ms with exactly 0.0 ms of drift at any recording length.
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

Once started, Clippy quietly appears in the system tray next to the clock. Launch any game — hit **F8** right after a spectacular moment to save the last 30 seconds, or **F9** for the last 3 minutes. What is recorded is your main display, the one Windows calls the primary monitor.

To quit: right-click the tray icon → **Exit**.

---

### Hotkeys

| Key | Action | Default duration |
|---|---|---|
| **F8** | save a short clip | 30 seconds |
| **F9** | save a long clip | 3 minutes |

Both keys are rebindable right from the tray context menu (F1–F12, NumPad 0–9) or via `config.json`. Hotkeys are global and work over fullscreen games.

On Windows the game receives the key as well, and it does not matter whether Shift, Ctrl or Alt is held. If F8 or F9 does something in your game (F9 is often quick load), pick another key in the tray. On Linux with X11 it is the other way round: the key reaches only Clippy.

**On Windows, if the game or its launcher runs as administrator, the hotkeys do nothing while it is in front**, without a sound or a card: Windows hides the keyboard from programs that do not have the same rights. Press Alt+Tab to get to another window and press F9 there, or save from the tray menu: the last three minutes are still in memory and on disk. Or start Clippy as administrator too; the autostart shortcut does not do that.

After a clip is saved, Clippy plays its short built-in sound and shows a save notification: by default a compact dark banner in the top-right corner in Medal / ShadowPlay style — it doesn't steal focus or swallow clicks (never interrupts the game), fades in, shows the length and size of the clip for a couple of seconds and softly fades out. Windows' own notification chime is muted, so you only hear Clippy's sound. A clip that could not be saved has a sound of its own, two falling notes, and the card gives the reason. The style is switchable in the tray (**Notifications** menu) or via `NotificationType` in `config.json`: `overlay` (in-game banner), `windows_toast` (plain system notification), or `none` (sound only; answers to a click in the tray menu and problems are still shown).

---

## Settings: `config.json`

Next to `Clippy.exe` (on Linux in `~/.local/share/Clippy`) you'll find `config.example.json` — a sample of every setting, with comments in Russian. Copy it to `config.json` for manual tuning. Clippy reads the file when it starts.

| Parameter | Default | Description |
|---|---|---|
| `OutputFolder` | `clips` | Folder for saved clips |
| `LogsFolder` | `logs` | Folder for the logs of ffmpeg. At startup only the 10 newest session logs are kept; no other file in the folder is touched. Clippy's own logs are always in `logs` next to the program |
| `ShortClipSeconds` | `30` | Short clip length (F8) |
| `LongClipSeconds` | `180` | Long clip length (F9) |
| `ShortClipHotkey` | `F8` | Short clip hotkey (`F1`–`F24`, `NumPad0`–`NumPad9`) |
| `LongClipHotkey` | `F9` | Long clip hotkey (`F1`–`F24`, `NumPad0`–`NumPad9`) |
| `PlaySoundNotification` | `true` | Play a sound when a clip is saved, and another one when it could not be |
| `CustomSoundPath` | `""` | Custom notification sound (`.wav`); empty or missing file = the sound built into `Clippy.exe` |
| `NotificationType` | `overlay` | Save notification style: `overlay` (Medal / ShadowPlay banner), `windows_toast` (system notification) or `none` (sound only) |
| `CheckForUpdates` | `true` | Ask GitHub for a newer version on startup, and every hour until it answers. Nothing is installed without a click |
| `VideoEncoder` | `nvenc_direct` | Encoder: `nvenc_direct` (0-copy VRAM) / `h264_nvenc` / `h264_qsv` (Intel) / `h264_amf` (AMD) / `libx264` (CPU). On Windows all but the first need ffmpeg, and the first is used when there is none. On Linux `libx264` is the CPU and every other value is NVENC |
| `VideoCodec` | `hevc` | Video codec: `hevc` (H.265, ~2× more efficient) / `h264` |
| `VideoBitrateMbps` | `6` | Target video bitrate in Mbps (2–50). The CPU encoder ignores it and keeps a constant quality |
| `MaxClipsFolderSizeGB` | `0` | Disk quota for clips in GB. `0` = unlimited (10 / 20 / 30 / 50) |
| `AudioEncoder` | `media_foundation` | Windows only. What encodes the sound: `media_foundation` (Windows' own AAC) / `ffmpeg` |
| `AudioDevice` | `default` | Which system output to capture: `default` (follows the system) or an exact device name/ID from the tray **Audio Device** menu |
| `IgnoreDiscord` | `true` | Windows only: leave Discord out of the recorded sound. While Discord runs, the rest is recorded from all outputs at once and `AudioDevice` has no effect |
| `RecordMicrophone` | `false` | Mix the microphone into the recorded sound |
| `MicrophoneDevice` | `default` | Which microphone: `default` (follows the system) or one from the tray **Microphone** menu |

### Disk-space guard

The clips folder is protected from filling your drive: **Clips Storage Limit** in the tray or `MaxClipsFolderSizeGB` in the config.

After every saved clip (and at startup) the clips are added up: once the total exceeds the quota, the oldest ones are permanently deleted, FIFO. Only clips made by Clippy are counted and deleted, recognised by their names (`clip_2026-10-10_21-14-33.mp4`, possibly with a `-2` at the end, plus the formats of older versions). Any other file in the folder, your own `*.mp4` videos included, is never touched, and neither is a clip you have renamed. By default the quota is off (`0`).

If you choose a limit or a folder in the tray and the clips already there are over the limit, Clippy names how many it would delete and how large they are. On Windows it asks first and deletes nothing unless you answer Yes. On Linux a card warns you: the clips go at the next save or start, so until then you can choose Unlimited again.

Clips are saved **strictly** when you ask for one, with a hotkey or from the tray menu. On exit (Exit in the tray menu) Clippy saves nothing extra and releases its resources immediately.

### Memory architecture and bitrate

Clippy continuously holds the last 190 seconds of history (310 when the long clip is set to 5 minutes) in a two-tier store:
1. **RAM head (Tier 1):** only the last 32 seconds of already-encoded video stream live in memory.
2. **Disk cache (Tier 2):** frames older than 32 seconds spill into temporary segments under `%TEMP%\Clippy\spool` (on Linux `~/.cache/Clippy/spool`). They are gone as soon as Clippy ends, even if it crashes or you sign out.

| `VideoBitrateMbps` | RAM head (32 s) usage |
|---|---|
| 12 | ~48 MB |
| 8 | ~32 MB |
| 6 (default) | ~24 MB |
| 4 | ~16 MB |

The short clip (F8, 30 s) is cut **100% from RAM in 0.001 seconds**. The long one (F9, 180 s) is stitched quickly from RAM plus the SSD cache. Total memory use stays at ~50–120 MB while recording; for the moment of saving, the size of the clip comes on top.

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

## System tray menu

Right-click the tray icon next to the clock for the menu. On Windows a double-click opens the clips folder, and the text under the mouse pointer says whether Clippy is recording and, if not, why; on Linux a left click saves a short clip.

| Menu item | What it does |
|---|---|
| **Save Last 30 Seconds (F8)**, **Save Last 3 Minutes (F9)** | save a clip without the hotkey; the rows show the lengths and keys you have set |
| **Open Clips Folder** | open the clips folder in your default file manager |
| **Open Last Clip** | play the freshest clip in your default player |
| **Select Clips Folder...** | pick the clips folder via the system dialog |
| **Select Screen / Monitor...** | Linux only: choose another screen to record |
| **Open Config** | open the settings file, `config.json`, in a text editor |
| **Short Clip Duration** | short clip length: 15 / 30 / 60 seconds |
| **Long Clip Duration** | long clip length: 1 / 2 / 3 / 5 minutes |
| **Video Bitrate** | bitrate: 2 to 50 Mbps; every row says how large a minute of clip gets |
| **Video Encoder** | encoder. Windows: `nvenc_direct` (0-copy VRAM), `h264_nvenc` or `libx264`. Linux: NVENC or the CPU. A row that needs ffmpeg is grey until there is one |
| **Video Codec** | codec: `HEVC (H.265)` or `H.264` |
| **Short Clip Hotkey** | independent hotkey (F1–F12, NumPad 0–9) |
| **Long Clip Hotkey** | independent hotkey (F1–F12, NumPad 0–9) |
| **Clips Storage Limit** | disk quota: Unlimited / 10 / 20 / 30 / 50 GB |
| **Notifications** | how a saved clip is announced: Game Overlay, Windows Toast (**System Notification** on Linux) or Sound Only; **Play Sound** turns the sound on or off |
| **Audio Device** | which system output to capture: Default (System) or any active device — for multi-device setups where the default is not what you hear |
| **Microphone** | **Record Microphone** mixes your voice into the clip, and the rows below choose which microphone |
| **Ignore Discord Sound** | Windows only, on by default: the people you talk to in Discord are not in the clip, and while Discord runs the rest is recorded from all outputs at once. Works for the Discord app, not for Discord in a browser. A game started from inside Discord is left out with it |
| **Start with System** | Linux only: start Clippy when you log in |
| **Open Logs Folder** | open the `logs` folder next to the program |
| **Check for Updates** | check GitHub for a new version and install it. Once one is known, the row reads **Update to v1.10.0** |
| **Restart** | soft-restart Clippy |
| **Exit** | quit safely |

Settings apply on the fly, except that a new bitrate, codec or encoder needs **Restart** on Windows. They are saved to `config.json` automatically. Only the value you changed is written: your comments and manual edits stay. If the file has a mistake that makes it unreadable, Clippy says so, runs on the defaults, and keeps your file as `config.json.bad` before writing a new one. A single value that cannot be used is reported at startup and its default is used until you correct it.

---

## System requirements

- **OS:** Windows 10 (build 19041+) or Windows 11, x64. For Linux see [above](#3-linux-clippy-linux-x64targz).
- **Runtime:** none — the binary is pure Native AOT, no .NET install needed.
- **GPU:** NVIDIA GeForce (GTX 900+ / GTX 10xx / RTX) for hardware Direct NVENC (0-copy VRAM), with driver **551.76** or newer (Linux: **550.54.14** or newer). On a Windows laptop that has integrated graphics as well, Clippy records on the NVIDIA GPU, which then stays switched on while Clippy runs. On AMD/Intel graphics the CPU encodes (x264, on Linux x265 for HEVC), which needs an external ffmpeg.
- **Bridge library:** `clippy_nvenc.dll` ships in the release and must sit next to `Clippy.exe`.
- **Audio:** no microphone needed (you can add yours in the tray) — recording captures the system output device (what you hear in your headphones or speakers), on Windows without Discord unless you turn **Ignore Discord Sound** off. Studio endpoints (24-bit / 48 kHz PCM) are converted to 16-bit before encoding, so high-end sound cards record with sound instead of silence.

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