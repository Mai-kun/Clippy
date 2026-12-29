# Non-intrusive verification

This policy applies from the v1.18 development cycle onward. Leave all working displays,
focus, input, display settings, installed copies and personal configuration alone. Never
launch a desktop generator on the workstation as a fallback. No driver, optional feature,
elevation, reboot or new Clippy runtime dependency is part of this workflow.

## Pick the least intrusive class

| Class | Where to run | Coverage and limits |
|---|---|---|
| Logic and self-tests | Private temporary profile, no visible desktop required | `--test-parsers`, `--test-ring`, `--test-mp4`, `--test-audio-timeline`, `--test-card`, `--test-config`, platform-specific `--test-windows` or `--test-linux`. Use encoded fixtures or synthetic packets for StorageBench, mux, loss, pause and snapshot tests. Analyze existing recordings and traces offline. |
| Native UI, installer and updates | Disposable Windows Sandbox or an isolated desktop lab | Hidden HMENU construction is also safe in logic tests. Real popup navigation, placement, themes, hotkeys and Explorer integration require an interactive guest. Use guest-only silent install, reinstall, removal and updater fixtures. |
| Capture integration | Isolated guest with working WGC, audio and graphics, or a separately approved isolated rig | `--smoke`, `--test-nvenc-native`, `--capture`, `--record`, A/V markers, real pause, export and fault recovery. Keep marker, config, spools and clips inside the test environment. Verify backend per clip and decode after capture. |
| Physical GPU benchmarks | Separately approved dedicated hardware only | Latency, idle/active/paused counters, power, gaming impact, throughput and 60-minute mixed lifecycle. Serialize runs, keep builds and heavy decodes out of the measurement interval. |

## Windows launcher

Use Python 3.10+ and PowerShell 7 on the developer host. Build trusted binaries on
the host. Keep installers out of the build directory. From a project checkout on the
managed Windows workstation, run the following stages separately.

```powershell
python src/tools/isolated/run.py audit
python -m unittest discover -s src/tools/isolated -v

$mgr = 'C:/Users/Admin/AppData/Local/BuildMgr/buildmgr.exe'
& $mgr run --agent codex cmd.exe /d /c src\native\build.cmd
& $mgr run --agent codex dotnet publish src/Clippy.csproj -c Release -r win-x64 -p:PublishAot=true -o artifacts/isolated-aot

python src/tools/isolated/run.py logic --bin artifacts/isolated-aot
python src/tools/isolated/run.py sandbox --bin artifacts/isolated-aot --timeout 540
```

Check the exit code after each step. Reuse an up-to-date native bridge. CI can use the
managed Windows output for `logic`. For installer coverage append `--installer PATH` to
`sandbox` and record the precise installer version and hash. Feed only trusted local
builds to this harness. The guest account may be SYSTEM. Do not double-click the XML
template or open the generated configuration.

### Rehearse a Windows binary upgrade

Use the published installer as the baseline and a separate test-only Inno installer
made from exactly the AOT directory passed to the launcher. Inspect the directory
first. The installer includes files recursively. Do not include an active profile,
personal files or an installed recorder. For a managed local packaging step, use
BuildMgr with ISCC, the project's unchanged `installer/clippy.iss`, an absolute
`/DPublishDir`, a private output directory and a distinct test filename.

```powershell
python src/tools/isolated/run.py sandbox --bin artifacts/isolated-aot `
    --installer artifacts/published-v1.17.0/assets/Clippy-Setup.exe `
    --upgrade-installer artifacts/isolated/upgrade-rehearsal-075de93.exe
```

This mode runs only the installer rehearsal. It rejects identical installers,
requires a different installed executable after replacement, checks it against
the staged build, and compares bridge, example, saved config and sentinel bytes.
Inside the guest the installed binary receives an intentionally out-of-range
recording duration. The expected rejection must reflect the configured bitrate,
so `configRead: 1` with that diagnostic means the candidate read the file before
capture. Uninstall must preserve the test data. Review the two file versions in
the guest report before claiming a cross-version upgrade. This check bypasses
online discovery, update download and handoff from a running process.

### Execution and cleanup

* `audit` reads Windows, firmware, hypervisor, optional feature, Sandbox package,
  CLI, adapters, connected devices, primary display and bounds. Check both snapshots.
  The controller refresh rate is not a measurement of every panel.
* `logic` copies program files and MP4 fixtures into a new temporary directory,
  redirects TEMP/TMP and logs each allowlisted test. Deep timing tests require
  ffprobe on PATH. The test binary never receives a default recording command.
* `sandbox` requires the existing Windows Sandbox feature and the
  [Sandbox CLI](https://learn.microsoft.com/en-in/windows/security/application-security/application-isolation/windows-sandbox/windows-sandbox-cli).
  The launcher refuses a busy or unrecognized inventory, creates its own UUID and
  uses start, exec and stop. It never uses connect. It tries ExistingLogin, then
  records the reason for using the noninteractive System account inside the same guest.
  A failure never dispatches a host capture command.
* The [Sandbox configuration](https://learn.microsoft.com/en-us/windows/security/threat-protection/windows-sandbox/windows-sandbox-configure-using-wsb-file)
  enables vGPU and disables networking, clipboard, printer, microphone and camera
  redirection. Only the staged payload maps read-only. Only a new guest results
  directory maps writable. The script works on a private copy, writes its own config
  and draws a small changing marker in the guest. The WGC check needs different
  sampled pixel values. A running generator alone proves nothing about capture.
* Each invocation prints its directory under `artifacts/isolated/<id>/`. Inspect
  `report.json`, the input hashes, stdout/stderr logs and, for completed guest scripts,
  `guest/result.json`. Treat artifacts as private, especially installer logs,
  recordings and diagnostic errors. Do not commit raw outputs.
* Exit 0 means the selected suite completed without a failing test. Review explicit
  skips. Exit 1 means a failure, timeout, inventory change or unconfirmed cleanup.
  Exit 2 means blocked or incomplete coverage. `hardware` always returns 2.
  The guest suite cannot certify interactive or physical performance gates.
* The timeout covers each host self-test or the guest execution phase. CLI setup
  and stop have separate deadlines. A finally block stops only the UUID recorded
  before start. Temporary payloads are removed, results retained. After a hard kill
  or unconfirmed cleanup, check `wsb.exe list --raw` against that report. Never stop
  other IDs. A later run refuses an occupied Sandbox.

Linux CI uses the Linux flag set and the Rust bridge. For WSL tests, isolate HOME,
TMPDIR, XDG cache/config/runtime/data, audio and D-Bus endpoints. Unset the inherited
DISPLAY and WAYLAND_DISPLAY. Only private Xvfb instances may receive synthetic events.
Copy `src/Tests/mp4-selftest-*` next to the executable. Never run uninstall against a
shared session. Even with private HOME, legacy IPC can target `/tmp/clippy-ipc.sock`.

## Verification record

Windows 11 Pro 26H2 build 26300.10251 had hardware virtualization and the hypervisor
enabled, Sandbox installed, client 0.8.114.0 and a functioning wsb CLI. One NVIDIA
GeForce GTX 1660 SUPER (32.0.16.1088) and two physical displays were present. The
primary was 1920×1080 at (0,0), the second 1920×1080 at (−1920,0). Before and after
inventories matched. No client window, host generator, focus or input API, display
change, host installation or interaction with user windows was needed. Focus and
panel use were not continuously instrumented.

| Disconnected-from-start guest probe | Observed result |
|---|---|
| Desktop | ExistingLogin failed with 0x80070520. Session 0 had a 1024×768 screen, no Explorer or taskbar. The generator drew frames. |
| Config and device-free Windows tests | Passed. Native menu construction, settings, callback tests and portable updater replace/rollback fixtures ran. |
| Interactive tray, appearance, keyboard and hotkeys | Unsupported in this session. A smoke-test taskbar skip is not a pass. No screenshots. |
| Installer | Published v1.17.0 installer succeeded on silent install, same-version reinstall with config preserved, and removal. Cross-version upgrade, online update and interactive restart remain open. |
| D3D11 and native bridge | Hardware device created in guest. clippy_nvenc.dll v2, NVENC API 12.2, synthetic textures. H.264 1280×720 and HEVC 1280×720 and 3840×2160 each encoded 30/30 frames and passed NAL parsing. Virtualized results only. |
| Sound | WASAPI loopback failed with 0x80070490. Smoke exited 1. No microphone redirection. |
| WGC and real clips | WGC IsSupported raised a missing-service error. Capture and both recording attempts exited 255. No verified marker changes, actual capture backend, playable clip, A/V sync or live pause result. |
| Cleanup | A forced one-second execution timeout and failed capability runs stopped their own guest. Inventory returned empty. Eight launcher tests also cover foreign instances, staging, timeout and unconfirmed stop. |

A client that was minimized or disconnected after interactive logon is a separate
experiment. Neither state was tested because connecting could put a window on a
working monitor. On an approved isolated machine run the same marker and export
checks before and after each transition. Compare the changes in captured pixels,
timestamps, decoded audio and durations with a connected control.

## No silent hardware fallback

No supported virtual monitor was present. A solution such as the
[Parsec virtual display driver](https://support.parsec.app/hc/en-us/articles/32381178803604-VDD-Overview-Prerequisites-and-Installation)
would require installation and separate approval. Windows capture currently selects
the primary monitor again on recovery. A safe virtual route requires explicit target
identity for capture, recovery and generator placement, and refusal on target loss.
Never promote a virtual panel to primary or rearrange the user's monitors.

Report the missing capability and obtain permission for a dedicated rig first.
Legacy Windows generators, benchmark and latency scripts require
`-ApprovedDedicatedDesktop` or `--approved-dedicated-desktop` as appropriate.
That flag records an operator decision. It does not isolate a workstation.
Use a test-owned recorder and profile. Never use a user's installed copy.
Build the source separately. Run measurements directly. If a local hook refuses
a measurement, report the conflict. Do not route the measurement through a build manager.
