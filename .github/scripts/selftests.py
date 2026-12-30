"""Strict gate for both managed CI builds and published Native AOT binaries."""

import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile


ROOT = Path(__file__).resolve().parents[2]
SUITES = ("parsers", "ring", "mp4", "audio-timeline", "card", "config")
MINIMUM = {
    "windows": (12, 39, 32, 3, 13, 38, 18),
    "linux": (12, 39, 32, 4, 9, 39, 31),
}


def check(suite, minimum, status, output):
    lines = output.splitlines()
    count = sum(line.startswith("[ OK ] ") for line in lines)
    title = "PARSER" if suite == "parsers" else suite.upper().replace("-", " ")
    summary = f"{title} SELFTEST: OK (passed={count}, failed=0, skipped=0)"
    if (status != 0 or count < minimum or not lines or lines[-1] != summary
            or sum(" SELFTEST: " in line for line in lines) != 1
            or any(line.startswith(("[FAIL]", "[SKIP]")) for line in lines)):
        raise SystemExit(f"--test-{suite} failed verification (exit {status}, {count} passes, minimum {minimum})")
    return count


def stage(folder, dest, platform):
    # Keep fixtures and temporary files out of the directory used for packaging.
    if platform == "windows":
        sys.path.insert(0, str(ROOT / "src/tools/isolated"))
        import run
        run.stage(folder, dest, False, None)
        bridge = "clippy_nvenc.dll"
    else:
        bridge = "libclippy_linux.so"
        for path in [*folder.glob("Clippy*"), folder / "config.example.json",
                     *(ROOT / "src/Tests").glob("mp4-selftest-*")]:
            if path.is_file():
                shutil.copy2(path, dest / path.name)
    # The Windows isolated runner copies the DLLs for managed builds only.
    shutil.copy2(folder / bridge, dest / bridge)


def main(folder):
    if os.environ.get("CLIPPY_REQUIRE_ALL_TESTS") != "1":
        raise SystemExit("Required verification needs CLIPPY_REQUIRE_ALL_TESTS=1")
    for tool in ("ffmpeg", "ffprobe"):
        subprocess.run([tool, "-version"], check=True, stdout=subprocess.DEVNULL)

    windows = sys.platform == "win32"
    platform = "windows" if windows else "linux"
    with tempfile.TemporaryDirectory(prefix="clippy-tests-") as tmp:
        # Spool tests create $TMPDIR/Clippy, also the Linux executable's name.
        dest = Path(tmp) / "app"
        dest.mkdir()
        stage(folder, dest, platform)
        exe = dest / ("Clippy.exe" if windows else "Clippy")
        env = dict(os.environ, TEMP=tmp, TMP=tmp, TMPDIR=tmp)
        if not windows:
            for key in ("DISPLAY", "WAYLAND_DISPLAY", "DBUS_SESSION_BUS_ADDRESS"):
                env.pop(key, None)
            env.update(HOME=tmp, XDG_RUNTIME_DIR=tmp, XDG_CONFIG_HOME=tmp,
                       XDG_DATA_HOME=tmp, XDG_CACHE_HOME=str(Path(tmp) / "cache"))
        total = 0
        for suite, minimum in zip((*SUITES, platform), MINIMUM[platform], strict=True):
            result = subprocess.run([exe, "--test-" + suite], cwd=dest, env=env, timeout=300,
                                    stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
                                    stderr=subprocess.STDOUT, encoding="utf-8", errors="replace",
                                    creationflags=subprocess.CREATE_NO_WINDOW if windows else 0)
            print(result.stdout, end="", flush=True)
            total += check(suite, minimum, result.returncode, result.stdout)
        print(f"{platform} passed={total}, failed=0, skipped=0")


if __name__ == "__main__":
    main(Path(sys.argv[1]).resolve(strict=True))
