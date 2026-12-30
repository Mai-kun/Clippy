# CI and platform maintenance after v1.18.2

## Scope and baseline

The [project audit](project-audit-1.18.0.md#10-cicd-and-release-infrastructure)
identified drifting test prerequisites, old JavaScript actions, mutable media
tools and package checks that existed only outside the repository. By
[v1.18.2](https://github.com/Mai-kun/Clippy/releases/tag/v1.18.2) the application
already reported mutually exclusive PASS, FAIL and SKIP outcomes. Release
verification required every check. Ordinary Windows CI still skipped seven
ffprobe checks, and ordinary Linux CI allowed a missing prerequisite to skip a test.

This work keeps v1.18.2, its updater, installer identity and application code.
The [CI workflow](../.github/workflows/ci.yml) still runs for pull requests and
pushes to main. The [release workflow](../.github/workflows/release.yml) still
builds on manual dispatch and pushes of v-prefixed tags. Only a tag push can
publish, after both platform jobs succeed. Only the publication job can write
repository contents. A successful main CI run remains a separate pre-tag check.

## Action versions

The [Node 20 migration](https://github.blog/changelog/2025-09-19-deprecation-of-node-20-on-github-actions-runners/)
affected five actions. Each workflow now pins an upstream commit with a version
comment. The five JavaScript manifests declare Node 24. The Rust action is
composite. The pinned action revision still selects the stable Rust channel.

| Action | Previous | Selected upstream version |
|---|---|---|
| actions/checkout | v4 | [v7.0.1](https://github.com/actions/checkout/releases/tag/v7.0.1) |
| actions/setup-dotnet | v4 | [v6.1.0](https://github.com/actions/setup-dotnet/releases/tag/v6.1.0) |
| actions/upload-artifact | v4 | [v7.0.2](https://github.com/actions/upload-artifact/releases/tag/v7.0.2) |
| actions/download-artifact | v4 | [v8.0.2](https://github.com/actions/download-artifact/releases/tag/v8.0.2) |
| softprops/action-gh-release | v2 | [v3.1.1](https://github.com/softprops/action-gh-release/releases/tag/v3.1.1) |
| dtolnay/rust-toolchain | stable | [e3de266](https://github.com/dtolnay/rust-toolchain/tree/e3de266d830a87de7ef0d2a8fd0427848d6e58f1) |

The selected manifests accept the inputs used here. Both workflows passed
actionlint 1.7.12. The hosted runs below produced no Node.js deprecation
warnings. No runtime override or additional third-party action was added.

## Required tests and tools

Both workflows set `CLIPPY_REQUIRE_ALL_TESTS=1` on all application verification
steps. [The shared runner](../.github/scripts/selftests.py) checks for both
media executables, stages a private copy with its native bridge and fixtures,
and runs seven suites. It requires a successful exit, no FAIL or SKIP lines,
one matching final summary and enough individual passes in **each** suite.
The existing optional developer commands retain their normal skip policy.

| Platform | Parsers | Ring | MP4 | Timeline | Card | Config | Platform-specific | Total |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| Windows | 12 | 38 | 32 | 3 | 13 | 33 | 14 | 145 |
| Linux | 12 | 38 | 32 | 4 | 9 | 35 | 27 | 157 |

These are minimum counts. When adding mandatory tests, update the corresponding
minimum so a future deletion cannot hide behind an increase in another suite.
CI also runs the isolation tests and infrastructure unit tests.

### Windows

[Provisioning](../.github/scripts/setup-ffmpeg.ps1) uses the [Gyan distribution
listed by FFmpeg](https://ffmpeg.org/download.html) and its [9.1 Essentials
archive](https://github.com/GyanD/codexffmpeg/releases/tag/9.1). The old moving
URL had previously returned HTTP 503. Each job now downloads once, with up to
three transient retries, a 15-second connection timeout, a 120-second limit
per attempt and a 240-second retry window. A digest mismatch stops before
extraction. Both executables must report the selected version before PATH is
exported. Neither tool is bundled.

Update the version and SHA-256 together after comparing the [vendor
checksum](https://www.gyan.dev/ffmpeg/builds/) and GitHub asset digest. The
live local download matched both and took about 29 seconds. Both tools read
the AAC fixture. Injected transport and digest failures stopped provisioning.
No cache was added because the single historical hosted download took four seconds.

### Linux

[Ubuntu setup](../.github/scripts/setup-linux.sh) installs the distribution's
FFmpeg package, PipeWire and FDK headers, D-Bus, Xvfb, X11 libraries including
Xtst and Xft, fontconfig and DejaVu. AOT also needs clang and zlib headers.
APT has bounded acquisition retries and timeouts. Checks include version output,
libx264 and libx265 availability, library loading and readable regular and bold
Sans fonts. The local rehearsal used `--check-only` and FFmpeg/ffprobe
6.1.1-3ubuntu5. No host packages were installed.

The overlay test previously skipped once when the card was not ready within
three seconds. The cause remains unproven. Resolving both fonts before tests
removes a missing-font ambiguity without extending the deadline. The tests
already start their own Xvfb with `-displayfd` and exercise server restart.
Local runs used isolated process, network and mount namespaces with a private
temporary filesystem. Both managed and AOT runs passed and left no Xvfb or
D-Bus process in the test namespace. This covers virtual X11 only.

## Compiler warnings and build inputs

- The Windows diagnostic publish used `-p:TrimmerSingleWarn=false`. The
  [IL2104 summary](https://learn.microsoft.com/en-us/dotnet/core/deploying/trimming/trim-warnings/il2104)
  expanded to IL2067 in `GetTargetVtbl` and IL2072 in `RegisterFromReflection`.
  The [SharpGen.Runtime reflection path](https://github.com/SharpGenTools/SharpGenTools/blob/6990bcafe124a4c22515ad19cee5a081da8db67b/SharpGen.Runtime/TypeDataStorage.cs#L81-L166)
  passes types whose field and property preservation annotations do not meet
  the requirements of `GetSourceVtblFromReflection`. Vortice 3.8.3 brings in
  SharpGen.Runtime 2.4.2-beta transitively. No runtime failure was demonstrated.
  Keep the detailed warnings visible. No package upgrade or blanket suppression.
- Linux CA1416 concerned Unix permissions in `LinuxHotkeyService` and
  `LinuxUserFolder`. The neutral net10.0 target lacked [platform metadata](https://learn.microsoft.com/en-us/dotnet/standard/analyzers/platform-compat-analyzer).
  Linux runtime identifiers now emit an assembly-level
  `SupportedOSPlatform("linux")`. This was verified in generated assembly
  metadata. Both Linux builds completed without the two warnings. Windows
  and builds without a Linux runtime identifier keep their existing metadata.
- Build logs now identify the checkout, .NET SDK, MSVC toolset, Windows SDK,
  Rust, Cargo, C compiler and Linux AOT clang. Inno Setup already prints its
  compiler version. The local rehearsal used .NET 10.0.405, MSVC 14.44.35207,
  Windows SDK 10.0.26100.0, Rust/Cargo 1.100.1, GCC 13.3 and clang 18.1.
- Cargo uses its lock file and `--locked`. The project specifies NAudio.Wasapi
  3.1.0 and Vortice 3.8.3. NuGet transitive resolution, .NET 10.0.x, stable
  Rust, hosted images, OS packages and Chocolatey Inno Setup can change.
  Archive timestamps and toolchains also vary. Hashes identify a given build.
  Byte-identical reproducibility across builds has not been established.

## Package verification and rehearsal

[The verifier](../.github/scripts/verify-package.py) runs in read-only build
jobs before artifact upload. It checks project, installer and updater versions,
the Inno AppId, established asset names, PE/ELF architecture, native bridges,
the embedded Windows commit, updater version, exact payloads, licences,
example config, LF shell scripts and executable bits. It compares packaged
bytes with the publish directory and prints SHA-256 per asset. Windows uses
one staging tree for Inno and the ZIP. Linux sets 0755 for programs and scripts
and 0644 for documentation and config. Download digest mismatches fail the
publication job. That job also logs the assembled hashes, checks for an unused
tag and disables asset overwrites.

Manual dispatch on a branch builds the same
packages and skips publication. The local dry run used isolated paths under
`artifacts/ci-maint/`. The Windows input snapshot used the v1.18.2 source
revision explicitly because it was staged outside a Git checkout. Inno Setup
6.7.0 compiled the installer. Local ZIP creation used Windows tar under BuildMgr,
while GitHub uses Compress-Archive. The extracted installer and portable
payload each matched the six tested files by hash. The eight-file Linux archive
matched the published binaries and checkout scripts. Installation, help and
reinstallation passed in a private home with systemd unavailable, preserving
configuration and a clip sentinel.

BuildMgr rejected a standalone invocation of the Windows archive verifier.
Its CLI remains unverified locally. Component tests and independent comparisons
of extracted files passed. Hosted verification checks the staged Windows
payload and setup metadata. Comparing the actual extracted Inno payload also
requires an unpacked directory supplied via `--extracted`. No new installer
extractor was added to CI.

## Historical workflow durations

Seconds from the [v1.18.2 main CI](https://github.com/Mai-kun/Clippy/actions/runs/52636382881)
and [tag workflow](https://github.com/Mai-kun/Clippy/actions/runs/52636872192)
job timestamps. Total elapsed time from the first job start was 129 seconds
for CI and 176 seconds for release. Platform jobs overlap. Initial queue time
is excluded.

| Job | Job total | .NET setup | OS or media setup | Rust setup | Bridge | Build or AOT | Tests | Packaging |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| CI Windows | 108 | 3 | — | — | 11 | 41 | 40 | — |
| CI Linux | 129 | 12 | 20 | 11 | 3 | 25 | 53 | — |
| Release Windows | 158 | 3 | 4 | — | 25 | 61 | 39 | 5 |
| Release Linux | 139 | 8 | 19 | 11 | 10 | 34 | 48 | 1 |

Windows Inno provisioning added five seconds. Publication took eleven seconds.
The old Windows CI time includes seven skipped checks.

## Local verdict and limits

Both managed and Native AOT verification covered the same 302 checks with zero
final failures and skips. The first isolated Linux attempt caught a test harness
collision between the executable and the spool directory at `$TMPDIR/Clippy`.
The runner now stages binaries in an app subdirectory. A regression test covers
the layout. No storage code or test assertion changed.

Physical Wayland, PipeWire, GPU and desktop testing were outside the
maintenance scope.

## Hosted integration on 30 December 2026

**GO for infrastructure integration.** All eight commits reached main by
fast-forward. The [push CI run](https://github.com/Mai-kun/Clippy/actions/runs/52661958710)
and [manual branch rehearsal](https://github.com/Mai-kun/Clippy/actions/runs/52661988087)
both succeeded at [`54e4576`](https://github.com/Mai-kun/Clippy/commit/54e45769ad90a9d22cf53e97fb5bcfb877461d3c).
All four build jobs rebuilt their native bridges, set
`CLIPPY_REQUIRE_ALL_TESTS=1` and passed the seven suites at the counts above.
Individual result lines agreed with the suite summaries.

| Hosted run | Windows passes | Linux passes | Total passes | Failures | Mandatory skips |
|---|---:|---:|---:|---:|---:|
| Managed CI | 145 | 157 | 302 | 0 | 0 |
| Native AOT rehearsal | 145 | 157 | 302 | 0 | 0 |

CI also passed 10 isolation and 10 infrastructure tests. Both Windows jobs
verified the pinned archive digest and reported FFmpeg and ffprobe 9.1
Essentials. Provisioning took four seconds per job. All 32 MP4 checks ran,
including the seven previously skipped. Both Linux jobs reported FFmpeg and
ffprobe 6.1.1-3ubuntu5, resolved DejaVu Sans regular and bold, and passed the
X11 library checks. D-Bus, libx264, libx265, hotkey and overlay tests ran,
including X server restart.

Runner 2.338.2 reported no annotations on the four build jobs. The logs
retained the two SharpGen trimming warnings and showed no CA1416 warnings.
Checkout, SDK setup and artifact upload ran on the hosted runners. The
download and release action manifests were verified statically. Their job
correctly skipped on branch dispatch, as did the tag-only version check.

The [Windows verifier CLI](https://github.com/Mai-kun/Clippy/actions/runs/52661988087/job/162972327704)
passed its six-file check on the hosted runner. The [Linux verifier](https://github.com/Mai-kun/Clippy/actions/runs/52661988087/job/162972328155)
passed its eight-file check. Both downloaded Actions archives matched their
GitHub digests and originating run and commit. All three enclosed package
hashes matched the verifier logs. The ZIP embedded the expected revision,
and all six extracted Inno files matched the ZIP byte for byte. The installer
retained its AppId and version. Linux scripts matched the LF checkout blobs
and had mode 0755. These were workflow artifacts only. The public v1.18.2
release ID, tag target, notes and three asset IDs, sizes and digests remained unchanged.

### Duration comparison

Seconds measured from job timestamps, excluding initial queue time. The
Native AOT comparison ends when both build jobs finish, excluding the gap
and publication job in the historical tag run.

| Scope | v1.18.2 baseline | Integration run | Change |
|---|---:|---:|---:|
| CI Windows | 108 | 122 | +14 |
| CI Linux | 129 | 120 | −9 |
| CI elapsed | 129 | 123 | −6 |
| Native AOT Windows | 158 | 154 | −4 |
| Native AOT Linux | 139 | 171 | +32 |
| Both Native AOT builds elapsed | 158 | 172 | +14 |

The largest observed increases in the Linux rehearsal were prerequisite
setup (19 to 37 seconds) and bridge compilation (10 to 18 seconds).
These are individual runs with different runner conditions and expanded
Windows CI coverage. They do not establish a performance trend.
