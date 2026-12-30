"""Check local monitor qualification exports with FFmpeg and ffprobe.

Run python check-monitor-clips.py RUN_DIR. Supply clips/*.mp4 and events.csv
with filename,codec,seconds,marker. Use h264 or hevc, expected available seconds
and marker 0 for red, 1 for green, or -1 when no marker was shown. Test markers
cover a 20×20 square at (8,8) in capture pixels. Only validation.csv is written.
The script neither starts recording nor removes input files.
"""
import csv
import json
import subprocess
import sys
from pathlib import Path

FIELDS = ("filename codec seconds marker actual_codec width height video_packets audio_packets "
          "video_duration audio_duration first_keyframe monotonic video_max_gap_ms "
          "audio_max_step_error_ms shortened_padding_steps drift_steps audio_discontinuities start_skew_ms end_skew_ms "
          "decoded_frames red_frames green_frames decode_ok failures").split()


def verify(path, row):
    failures = []

    def require(ok, label):
        if not ok:
            failures.append(label)

    probe = subprocess.run([
        "ffprobe", "-v", "error", "-show_entries",
        "stream=index,codec_type,codec_name,start_time,duration,width,height,sample_rate:"
        "packet=stream_index,pts,dts,pts_time,flags,size", "-of", "json", str(path)],
        capture_output=True, timeout=180, check=True)
    require(not probe.stderr, "probe-errors")
    data = json.loads(probe.stdout)
    streams = {s["codec_type"]: s for s in data["streams"]}
    v = streams["video"]
    a = streams.get("audio")
    tracks = [v, a] if a else [v]
    vp, ap = [[p for p in data["packets"] if s and p["stream_index"] == s["index"]]
              for s in (v, a)]
    row.update(actual_codec=v["codec_name"], width=v["width"], height=v["height"],
               video_packets=len(vp), audio_packets=len(ap))
    require(len(data["streams"]) == len(tracks), "extra-tracks")
    require(v["codec_name"] == row["codec"].lower().replace(".", ""), "codec")
    require(bool(a and a["codec_name"] == "aac" and ap), "missing-aac")
    row["first_keyframe"] = bool(vp and "K" in vp[0]["flags"])
    row["monotonic"] = all(int(i[k]) < int(j[k]) for packets in (vp, ap)
                           for i, j in zip(packets, packets[1:]) for k in ("pts", "dts"))
    require(row["first_keyframe"], "first-keyframe")
    require(row["monotonic"], "timestamp-order")

    def steps(packets):
        return [float(j["pts_time"]) - float(i["pts_time"]) for i, j in zip(packets, packets[1:])]

    row["video_max_gap_ms"] = round(1000 * max(steps(vp), default=0), 3)
    start = float(v["start_time"])
    duration = float(v["duration"])
    row["video_duration"] = duration
    requested = float(row["seconds"])
    # Allow a preceding GOP and the last-frame boundary. Report actual values even on failures.
    require(requested - 0.5 <= duration <= requested + 4, "duration")
    if a and ap:
        step = 1024 / int(a["sample_rate"])
        deltas = steps(ap)
        errors = [abs(delta - step) for delta in deltas]
        # ClipBuilder.AddSilence prepends six-byte AAC silence blocks at zero.
        # Its last padding block can be shorter than a full frame at the join.
        pad = 0
        while pad < len(ap) and int(ap[pad]["size"]) == 6:
            pad += 1
        shortened = int(0 < pad < len(ap) and 0 < deltas[pad-1] < step - 0.001)
        # AudioTimeline.FollowDrift shifts a run by exactly 5 ms. Allow only
        # timestamp rounding around that value and account separately for padding.
        drift = sum(abs(err - 0.005) <= 0.0000011 for i, err in enumerate(errors)
                    if not (shortened and i == pad - 1))
        skew = start - float(a["start_time"])
        end = skew + duration - float(a["duration"])
        row.update(audio_duration=a["duration"], start_skew_ms=round(skew * 1000, 3),
                   end_skew_ms=round(end * 1000, 3),
                   audio_max_step_error_ms=round(1000 * max(errors, default=0), 3),
                   shortened_padding_steps=shortened,
                   drift_steps=drift,
                   audio_discontinuities=sum(err > 0.001 for err in errors) - shortened - drift)
        require(not row["audio_discontinuities"], "aac-cadence")
        require(abs(skew) <= 0.05 and abs(end) <= 0.25, "av-boundaries")

    # Decode all pictures, reducing the test patch to one pixel in memory.
    # Decode the entire audio track to the null muxer in the same pass.
    cmd = ["ffmpeg", "-nostdin", "-v", "error", "-xerror", "-threads", "2",
           "-filter_threads", "2", "-i", str(path), "-map", "0:v:0",
           "-vf", "crop=10:10:13:13:exact=1,scale=1:1:flags=area,format=rgb24",
           "-fps_mode", "passthrough", "-enc_time_base", "demux", "-threads", "2",
           "-f", "rawvideo", "pipe:1"]
    if a:
        cmd += ["-map", "0:a:0", "-f", "null", "-"]
    result = subprocess.run(cmd, capture_output=True, timeout=600)
    b = result.stdout
    row["decoded_frames"] = len(b) // 3
    row["decode_ok"] = result.returncode == 0 and not result.stderr and len(b) == len(vp) * 3 and bool(vp)
    require(row["decode_ok"], "decode")
    red = green = 0
    for r, g, blue in zip(b[::3], b[1::3], b[2::3]):
        red += r >= 190 and max(g, blue) <= 65
        green += g >= 190 and max(r, blue) <= 65
    row.update(red_frames=red, green_frames=green)
    marker = int(row["marker"])
    if marker in (0, 1):
        require((red, green)[marker] > 0, "marker-missing")
        require((green, red)[marker] == 0, "opposite-color")
    else:
        require(marker == -1, "invalid-marker")
    row["failures"] = "|".join(failures)


def main(folder):
    with (folder / "events.csv").open(encoding="utf-8-sig", newline="") as f:
        events = list(csv.DictReader(f))
    files = {f.name: f for f in (folder / "clips").glob("*.mp4")}
    expected = {e["filename"] for e in events}
    bad = not events or len(events) != len(expected) or expected != files.keys()
    if bad:
        print("Manifest mismatch", len(events), "events", len(files), "files")
    events.extend(dict(filename=name, marker="-1", codec="", seconds="0") for name in files.keys() - expected)
    with (folder / "validation.csv").open("w", encoding="utf-8", newline="") as f:
        out = csv.DictWriter(f, fieldnames=FIELDS, extrasaction="ignore")
        out.writeheader()
        for row in events:
            try:
                verify(files[row["filename"]], row)
            except Exception as exc:
                row["failures"] = type(exc).__name__
            out.writerow(row)
            f.flush()
            print(row["filename"], row["failures"] or "OK", flush=True)
            bad |= bool(row["failures"])
    return int(bad)


if __name__ == "__main__":
    sys.exit(main(Path(sys.argv[1])))
