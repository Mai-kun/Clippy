"""Windows regression probe for a blocked stdout consumer.

python test-capture-output.py BIN SOURCE.EXE NEW_RUN_DIR [--pause 3] [--verify]
Run only on a test desktop. No tray, audio, hotkeys or retained media.
"""
import argparse
import ctypes
from ctypes import wintypes
import json
import msvcrt
import os
from pathlib import Path
import runpy
import shutil
import subprocess
import tempfile
import time


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--approved-dedicated-desktop", action="store_true", required=True,
                        help="Requires separate approval for a dedicated test desktop")
    parser.add_argument("bin", type=Path)
    parser.add_argument("source", type=Path)
    parser.add_argument("out", type=Path)
    parser.add_argument("--pause", type=float, default=3)
    parser.add_argument("--verify", action="store_true", help="Require a blocked reader and continued frame output")
    args = parser.parse_args()
    if not 0 <= args.pause <= 5 or (args.verify and args.pause < 2):
        parser.error("Use a bounded 0–5 second pause")
    output = args.out.resolve()
    output.mkdir(parents=True)
    with tempfile.TemporaryDirectory(prefix="clippy-output-") as directory:
        run = Path(directory)
        for file in ("Clippy.exe", "clippy_nvenc.dll"):
            shutil.copyfile(args.bin / file, run / file)
        exe = run / "Clippy.exe"
        image = exe.read_bytes()
        if not all(s.encode("utf-16le") in image for s in ("--profile-replay", "capture.bin")):
            raise ValueError("Requires a trace-capable build")
        (run / "config.json").write_text(json.dumps(dict(
            BufferStorageMode="ram_only", MaxBufferMemoryMB=1024, ShortClipSeconds=30, LongClipSeconds=180,
            VideoEncoder="nvenc_direct", VideoCodec="hevc", VideoBitrateMbps=6,
            OutputFolder=str(run / "clips"), LogsFolder=str(run / "logs"), RecordMicrophone=False,
            CheckForUpdates=False, MaxClipsFolderSizeGB=0, NotificationType="none",
            PlaySoundNotification=False)), encoding="utf-8")
        env = dict(os.environ, TEMP=directory, TMP=directory, CLIPPY_PROFILE="1", CLIPPY_LATENCY="1")
        pattern = subprocess.Popen([args.source.resolve(), "animated", "28", output / "source.csv",
                                    "--approved-dedicated-desktop"])
        try:
            time.sleep(1)
            if pattern.poll() is not None:
                raise RuntimeError("Source failed")
            # Use a synchronous pipe with a small requested quota. The actual
            # quota can be larger. Record the observed bytes before resuming.
            kernel = ctypes.WinDLL("kernel32", use_last_error=True)
            rd, wr = wintypes.HANDLE(), wintypes.HANDLE()
            if not kernel.CreatePipe(ctypes.byref(rd), ctypes.byref(wr), None, 1024):
                raise ctypes.WinError(ctypes.get_last_error())
            with os.fdopen(msvcrt.open_osfhandle(rd.value, os.O_RDONLY | os.O_BINARY), "rb", 0) as reader, \
                    os.fdopen(msvcrt.open_osfhandle(wr.value, os.O_WRONLY | os.O_BINARY), "wb", 0) as writer, \
                    (output / "native.log").open("wb") as errors:
                child = subprocess.Popen([exe, "--record", "24", "--debug", "--profile-replay"],
                                         env=env, cwd=run, stdout=writer, stderr=errors,
                                         creationflags=subprocess.CREATE_NO_WINDOW)
                writer.close()
                try:
                    for line in reader:
                        if line.startswith(b"[sample] "):
                            break
                    available = wintypes.DWORD()
                    start = time.monotonic()
                    last, changed = 0, start
                    if args.pause:
                        while time.monotonic() - start < 14:
                            if not kernel.PeekNamedPipe(rd, None, 0, None, ctypes.byref(available), None):
                                raise ctypes.WinError(ctypes.get_last_error())
                            now = time.monotonic()
                            if available.value != last:
                                last, changed = available.value, now
                            if last and now - changed >= args.pause:
                                break
                            time.sleep(.05)
                    result = dict(pid=child.pid, pause_s=args.pause, bytes_queued=last,
                                  unread_s=time.monotonic()-start, unchanged_s=time.monotonic()-changed)
                finally:
                    # Resume reading even if the quota measurement failed.
                    reader.read()
                    child.wait()
                if child.returncode:
                    raise RuntimeError(f"Clippy exited {child.returncode}")
                shutil.copyfile(run / "capture.bin", output / "capture.bin")
                (output / "probe.json").write_text(json.dumps(result), encoding="utf-8")
                print(result)
        finally:
            if pattern.wait():
                raise RuntimeError("Source failed")
    if args.verify:
        analyze = runpy.run_path(str(Path(__file__).with_name("capture-latency.py")))["analyze"]
        with (output / "capture.bin").open("rb") as stream:
            stats, gaps, _ = analyze(stream, 0)
        if stats["lost"] or stats["stage_ms"]["SampleReplay"]["max"] < 1000:
            raise RuntimeError("Tracing incomplete or stdout did not stall the health timer")
        if stats["fps"] < 30 or any(g["gap_ms"] > 1000 for g in gaps):
            raise RuntimeError("Recording stalled during the reader test")


if __name__ == "__main__":
    main()
