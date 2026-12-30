#!/usr/bin/env bash
# Shared Ubuntu runner prerequisites. --check-only never installs packages.
set -euo pipefail

packages=(libpipewire-0.3-dev libfdk-aac-dev ffmpeg dbus-daemon xvfb
          libx11-6 libxtst6 libxft2 libxext6 libxinerama1 fontconfig fonts-dejavu-core)
tools=(ffmpeg ffprobe dbus-daemon Xvfb fc-match python3)
install=true
for arg in "$@"; do
    case "$arg" in
        --aot) packages+=(clang zlib1g-dev); tools+=(clang) ;;
        --check-only) install=false ;;
        *) echo "Unexpected option $arg" >&2; exit 2 ;;
    esac
done

if "$install"; then
    apt=(sudo apt-get -o Acquire::Retries=3 -o Acquire::https::Timeout=30 -o Acquire::http::Timeout=30)
    "${apt[@]}" -o APT::Update::Error-Mode=any update
    "${apt[@]}" install -y --no-install-recommends "${packages[@]}"
    dpkg-query -W "${packages[@]}"
fi

for tool in "${tools[@]}"; do
    command -v "$tool" || { echo "Missing required tool $tool" >&2; exit 1; }
done
for tool in ffmpeg ffprobe; do
    version=$("$tool" -version)
    [[ $version == "$tool version "?* ]] || { echo "Cannot identify $tool" >&2; exit 1; }
    echo "${version%%$'\n'*}"
done
encoders=$(ffmpeg -hide_banner -encoders)
for codec in libx264 libx265; do
    grep -qw "$codec" <<<"$encoders" || { echo "Missing FFmpeg encoder $codec" >&2; exit 1; }
done

# Fail before the timing-sensitive Xvfb tests if X11 or the overlay fonts are
# unavailable. Resolve both faces ahead of the first Xft request.
python3 - <<'PY'
import ctypes
for name in ("libX11.so.6", "libXtst.so.6", "libXft.so.2", "libXext.so.6", "libXinerama.so.1"):
    ctypes.CDLL(name)
PY
for face in Sans Sans:bold; do
    font=$(fc-match --format '%{file}' "$face")
    [[ -s "$font" && -r "$font" ]] || { echo "Missing readable font for $face" >&2; exit 1; }
    echo "$face -> $font"
done
