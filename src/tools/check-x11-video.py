"""Exercise Clippy's FFmpeg X11 fallback in a private virtual display.

Run python3 src/tools/check-x11-video.py <linux-x64 build or publish directory>
on a Linux test host with Xvfb, xrandr, xsetroot and FFmpeg 6+ with libx264
and libx265. For a managed build set DOTNET_ROOT. No desktop session is needed.
The child uses only the test X server and cannot discover a session portal.
"""
import json
import os
from pathlib import Path
import re
import select
import shutil
import subprocess as sp
import sys
import tempfile


def validate(movie, output, fps, codec, env, log):
    data = sp.check_output([
        "ffprobe", "-v", "error", "-select_streams", "v", "-show_entries",
        "stream=codec_name,width,height,duration,bit_rate:packet=pts,dts,pts_time,flags",
        "-of", "json", movie], env=env)
    meta = json.loads(data)
    stream, = meta["streams"]
    packets = meta["packets"]
    assert stream["codec_name"] == codec and f"{stream['width']}x{stream['height']}" == output, stream
    assert "K" in packets[0]["flags"]
    for field in ("pts", "dts"):
        assert all(a[field] < b[field] for a, b in zip(packets, packets[1:])), field

    # Keep the exported time base. A CFR null output rounds close variable
    # timestamps to one tick and can report duplicate DTS during a clean decode.
    decoded = sp.run([
        "ffmpeg", "-nostdin", "-v", "error", "-xerror", "-threads", "2", "-i", movie,
        "-fps_mode", "passthrough", "-enc_time_base", "demux", "-f", "null", "-"],
        check=True, env=env, capture_output=True)
    assert not decoded.stderr, decoded.stderr
    stamps = [float(p["pts_time"]) for p in packets]
    duration = float(stream["duration"])
    first, last = map(float, re.search(rb"video slice \[([\d.]+) \.\. ([\d.]+)\]", log).groups())
    assert abs(duration - (last - first)) < 0.1
    initial = sum(t < 0.1 for t in stamps)
    average = len(packets) / duration
    print(output, codec, fps, "fps target,", len(packets), "frames,",
          round(duration, 3), "s,", movie.stat().st_size, "bytes,",
          round(average, 2), "fps,", initial, "frames in first 100 ms", flush=True)
    # A late stdout reader used to assign a 700 ms backlog to the
    # first few milliseconds. Leave sufficient slack for scheduling jitter.
    assert initial <= fps / 4, stamps[:initial]
    assert 4 <= duration <= 8 and 0.7 * fps <= average <= 1.08 * fps


def test(source, geometry, output, resolution, fps, codec, storage):
    with tempfile.TemporaryDirectory(prefix="clippy-x11-") as work:
        root = Path(work)
        run = root / "app"
        run.mkdir()
        for f in [*source.glob("Clippy*"), source / "libclippy_linux.so"]:
            if f.is_file():
                shutil.copy2(f, run / f.name)

        # Select x11grab even when the host happens to have GStreamer.
        tools = root / "tools"
        tools.mkdir()
        for name in ("ffmpeg", "ffprobe", "xrandr"):
            (tools / name).symlink_to(shutil.which(name))
        env = dict(os.environ, HOME=work, TMPDIR=work, XDG_RUNTIME_DIR=work, XDG_CONFIG_HOME=work,
                   XDG_DATA_HOME=work, XDG_CACHE_HOME=work, XDG_SESSION_TYPE="x11",
                   DBUS_SESSION_BUS_ADDRESS=f"unix:path={work}/no-session",
                   DBUS_SYSTEM_BUS_ADDRESS=f"unix:path={work}/no-system",
                   PIPEWIRE_RUNTIME_DIR=work, PULSE_SERVER=f"unix:{work}/no-pulse")
        for key in ("DISPLAY", "WAYLAND_DISPLAY", "XAUTHORITY"):
            env.pop(key, None)
        cfg = dict(OutputFolder=str(run / "clips"), LogsFolder=str(run / "logs"),
                   BufferStorageMode=storage, VideoEncoder="libx264", VideoCodec=codec,
                   VideoFrameRate=fps, VideoResolution=resolution, VideoBitrateMbps=11,
                   RecordMicrophone=False, CheckForUpdates=False, PlaySoundNotification=False,
                   NotificationType="none")
        (run / "config.json").write_text(json.dumps(cfg))

        print(geometry, resolution, storage, flush=True)
        display = sp.Popen(["Xvfb", "-displayfd", "1", "-screen", "0", geometry + "x24",
                            "-nolisten", "tcp", "-noreset"], env=env, cwd=work, stdout=sp.PIPE)
        try:
            assert select.select([display.stdout], [], [], 15)[0] and display.poll() is None
            env["DISPLAY"] = ":" + str(int(display.stdout.readline()))
            sp.run(["xsetroot", "-mod", "9", "7", "-fg", "#EDA359", "-bg", "#004C70"],
                   env=env, cwd=work, check=True)
            env["PATH"] = str(tools)
            result = sp.run([run / "Clippy", "--record", "6", "--debug"],
                            cwd=run, env=env, timeout=32, stdout=sp.PIPE, stderr=sp.STDOUT)
            assert result.returncode == 0 and b"via x11grab" in result.stdout, result.stdout
            movie, = (run / "clips").glob("*.mp4")
            validate(movie, output, fps, codec, env, result.stdout)
        finally:
            if display.poll() is None:
                display.terminate()
            display.wait(timeout=10)


if __name__ == "__main__":
    if not __debug__:
        raise RuntimeError("Run without -O so validation is enabled")
    folder = Path(sys.argv[1]).resolve()
    # Load FFmpeg before the recorder starts its short wall-clock timeout.
    encoders = sp.check_output(["ffmpeg", "-hide_banner", "-encoders"])
    assert b"libx264" in encoders and b"libx265" in encoders
    test(folder, "1280x720", "854x480", "480p", 30, "h264", "ram_only")
    test(folder, "640x360", "640x360", "1080p", 60, "hevc", "hybrid")
    test(folder, "900x1600", "720x1280", "720p", 30, "h264", "hybrid")
    test(folder, "1920x810", "1280x540", "720p", 30, "hevc", "ram_only")
    test(folder, "961x541", "960x540", "native", 30, "h264", "ram_only")
