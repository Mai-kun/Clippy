# Contributing to Clippy

Thanks for your interest in improving Clippy! This document covers building the project
locally and running its self-tests before you send a change.

## Requirements

- **.NET 10 SDK**
- **Visual Studio 2022 Build Tools** with the **Desktop development with C++** components
  (needed to compile the native NVENC bridge and to link the Native AOT binary)
- Windows 10 (build 19041+) or Windows 11, x64

## Build

```powershell
# 1. Compile the C Direct-NVENC bridge (produces clippy_nvenc.dll)
src\native\build.cmd

# 2. Publish the native AOT binary
dotnet publish src/Clippy.csproj -c Release -r win-x64 -p:PublishAot=true -o publish
```

The self-contained build lands in `publish/`. The bridge DLL must exist **before** publish —
the project copies it into the output folder as part of the build.

For day-to-day development a plain `dotnet build` is enough and much faster than AOT.

## Self-tests

Run these from the publish (or build) output directory; every one must exit with code 0:

```powershell
.\Clippy.exe --smoke
.\Clippy.exe --test-parsers
.\Clippy.exe --test-ring
.\Clippy.exe --test-mp4
.\Clippy.exe --test-audio-timeline
.\Clippy.exe --test-card
.\Clippy.exe --test-config
.\Clippy.exe --test-nvenc-native   # needs an NVIDIA GPU
```

- `--smoke` is an end-to-end check of the whole pipeline — run it for any change.
- `--test-mp4` shells out to `ffprobe`, so make sure `ffmpeg`/`ffprobe` are on your `PATH`.
- `--test-nvenc-native` requires an NVIDIA GPU; skip it only if you genuinely cannot run it.

Every pull request is built on Windows and Linux, and all the flags above except `--smoke` and
`--test-nvenc-native` run there. Those two need real hardware, so please run them yourself.

## Guidelines

- Keep changes focused: one fix or feature per pull request.
- Match the existing code style and comment where the *why* is non-obvious.
- Describe what you tested in the pull request (which self-tests, with what result).

## What must stay compatible

Installed copies update themselves with the updater they already have, so a release has to suit
every version still in use. No test notices when one of these breaks:

- Never rename `Clippy-Setup.exe`, `Clippy-win-x64.zip`, `Clippy-linux-x64.tar.gz`, or the
  `Clippy.exe` / `Clippy` at the top level of the archives. Tags stay `vN.N.N`.
- `--updated` and `--restart-handoff` stay forever: old versions start the new one with them. A run
  flag that is retired stays in `IsRunOption` as an ignored one, or an update of a copy started with
  it prints the usage text instead of recording.
- `--help` exits with 0 and leaves a running recorder alone: the Linux updater runs it to see whether
  the new version starts at all.
- Never change the parameters of a function `clippy_nvenc.dll` or `libclippy_linux.so` already
  exports; add a new one. Portable copies updated by v1.7.0 or older keep their old DLL.
- Never change the type or the meaning of a key in `config.json`, and never nest one. Versions up to
  v1.8.1 drop every setting when a single value has an unexpected type.
- Ship nothing whose path starts with `clips` or `logs`: a portable or Linux copy never gets it, and
  `Clippy-Setup.exe` puts it over the user's own files.
- Keep `AppId` and the language name `russian` in `installer/clippy.iss`, or an update turns into a
  second installation or loses the language of the first one.

## Reporting bugs

Use the [bug report form](.github/ISSUE_TEMPLATE/bug_report.yml) and attach the files from
the `logs/` folder — they are usually enough to pinpoint the problem.
