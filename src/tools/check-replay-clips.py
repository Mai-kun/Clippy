"""Validate retained benchmark-clippy.ps1 stress exports using ffprobe and ffmpeg."""
import csv
import json
import subprocess
import sys
from pathlib import Path


def check(path, codec, seconds):
    info = json.loads(subprocess.check_output([
        "ffprobe", "-v", "error", "-show_entries",
        "stream=index,codec_type,codec_name,start_time,duration,width,height:packet=stream_index,pts,dts",
        "-of", "json", str(path)]))
    streams = {s["codec_type"]: s for s in info["streams"]}
    video, audio = streams["video"], streams["audio"]
    valid = (video["codec_name"] == codec and audio["codec_name"] == "aac")
    counts = []
    for track in (video, audio):
        packets = [p for p in info["packets"] if p["stream_index"] == track["index"]]
        counts.append(len(packets))
        # The direct recorder produces no reordered pictures.
        valid &= bool(packets) and all(a[key] < b[key] for key in ("dts", "pts")
                                       for a, b in zip(packets, packets[1:]))
    start = float(video["start_time"]) - float(audio["start_time"])
    duration = float(video["duration"])
    end = start + duration - float(audio["duration"])
    # Preserve the input time base. The null muxer's default FPS grid can
    # otherwise collapse distinct VFR timestamps into duplicate output DTS.
    decoded = subprocess.run(["ffmpeg", "-nostdin", "-v", "error", "-xerror", "-threads", "2",
                              "-i", str(path), "-map", "0:v", "-map", "0:a",
                              "-fps_mode:v", "passthrough", "-enc_time_base:v", "demux", "-f", "null", "-"],
                             stderr=subprocess.PIPE)
    if decoded.stderr:
        print(decoded.stderr.decode(errors="replace")[:500], file=sys.stderr)
    return [seconds, video["codec_name"], video["width"], video["height"], duration,
            *counts, round(start * 1000, 3), round(end * 1000, 3), valid,
            decoded.returncode == 0 and not decoded.stderr]


root = Path(sys.argv[1])
failed = False
with (root / "clips.csv").open("w", newline="", encoding="utf-8") as output:
    writer = csv.writer(output, lineterminator="\n")
    writer.writerow("case export seconds codec width height duration video_packets audio_packets "
                    "start_skew_ms end_skew_ms codec_and_pts_dts_ok decode_ok".split())
    for directory in sys.argv[2:]:
        run = root / directory
        meta = json.loads((run / "run.json").read_text(encoding="utf-8-sig"))
        files = sorted((run / "clips").glob("*.mp4"))
        if not files or [p.stat().st_size for p in files] != meta["mp4_bytes"]:
            raise ValueError(f"{directory}: unexpected files or sizes")
        for i, path in enumerate(files):
            values = check(path, meta["codec"], 30 if i % 2 == 0 else 180)
            writer.writerow([directory, i + 1, *values])
            output.flush()
            failed |= not all(values[-2:])
sys.exit(int(failed))
