"""Verify Clippy exports of deterministic 440 Hz system and 880 Hz microphone tones.

Run python check-audio-tracks.py RUN_DIR. Supply clips/*.mp4 and events.csv with
filename,codec,seconds,mode,mic. Use h264/hevc, available seconds, mixed/separate
and 0/1 for mic. An optional system column defaults to 1. Only validation.csv is
written. Decode every stream locally. Report stream boundaries and tone coverage,
not A/V marker latency (continuous tones cannot establish that).
"""
import csv
import json
import math
import subprocess
import sys
from array import array
from operator import mul
from pathlib import Path


TRACK = ("name default rate packets duration start_skew_ms end_skew_ms padding_frames "
         "max_step_error_ms drift_steps discontinuities decoded_s windows "
         "hz440_windows hz880_windows hz440_dbfs hz880_dbfs isolation_db").split()
FIELDS = ("filename codec seconds mode mic system bytes actual_codec width height video_packets "
          "video_duration video_max_gap_ms first_keyframe monotonic decoded_frames audio_tracks "
          "relative_end_ms failures").split() + [f"a{i}_{key}" for i in (0, 1) for key in TRACK]
RATE = 8000
WINDOW = RATE // 10  # 100 ms spans whole cycles of both tones.
BINS = {}
for hz in (440, 880):
    phases = [2 * math.pi * hz * k / RATE for k in range(WINDOW)]
    BINS[hz] = (list(map(math.sin, phases)), list(map(math.cos, phases)))


def decode(path, stream, *args):
    result = subprocess.run([
        "ffmpeg", "-nostdin", "-v", "error", "-xerror", "-threads", "2",
        "-filter_threads", "2", "-i", str(path), "-map", f"0:{stream}", *args],
        capture_output=True, check=True, timeout=600)
    if result.stderr:
        raise ValueError(f"decode-{stream}")
    return result.stdout


def tones(raw, expected, stats, require):
    # Test the louder channel at each frequency to avoid cancelling anti-phase leakage.
    pcm = array("h")
    pcm.frombytes(raw)
    if sys.byteorder == "big":
        pcm.byteswap()
    count = len(pcm) // (2 * WINDOW)
    stats.update(windows=count, decoded_s=round(len(pcm) / (2 * RATE), 4))
    require(count >= 2, "short-pcm")
    power = {}
    for hz, (sine, cosine) in BINS.items():
        hits = 0
        energy = 0
        for i in range(0, count * 2 * WINDOW, 2 * WINDOW):
            channels = (pcm[i+c:i+2*WINDOW:2] for c in (0, 1))
            peak = max(math.hypot(sum(map(mul, sine, x)), sum(map(mul, cosine, x)))
                       for x in channels) * 2 / (32768 * WINDOW)
            hits += peak > 0.001  # -60 dBFS
            energy += peak * peak
        power[hz] = energy / max(1, count)
        stats[f"hz{hz}_windows"] = hits
        stats[f"hz{hz}_dbfs"] = round(10 * math.log10(max(power[hz], 1e-12)), 2)
        if hz in expected:
            require(hits >= max(2, 0.75 * count), f"missing-{hz}")
    if len(expected) == 1:
        wanted = expected[0]
        ratio = power[wanted] / max(power[1320 - wanted], 1e-12)
        stats["isolation_db"] = round(10 * math.log10(max(ratio, 1e-12)), 2)
        require(ratio >= 1000, "source-leakage")  # at least 30 dB rejection


def steps(packets):
    return [float(j["pts_time"]) - float(i["pts_time"]) for i, j in zip(packets, packets[1:])]


def verify(path, row):
    failures = []

    def require(ok, label):
        if not ok:
            failures.append(label)

    system, mic = int(row.get("system", 1)), int(row["mic"])
    separate = row["mode"] == "separate"
    require(row["mode"] in ("separate", "mixed") and system in (0, 1) and mic in (0, 1), "manifest")
    layout = []
    if system:
        layout.append(("System Audio", [440]))
    if mic:
        layout.append(("Microphone", [880]))
    if not separate and layout:
        layout = [("SoundHandler", [hz for _, freqs in layout for hz in freqs])]

    probe = subprocess.run([
        "ffprobe", "-v", "error", "-show_entries",
        "stream=index,id,codec_type,codec_name,start_time,duration,width,height,sample_rate,channels,"
        "extradata_size:stream_tags=handler_name:stream_disposition=default:packet=stream_index,pts,dts,"
        "pts_time,flags,size", "-of", "json", str(path)], capture_output=True, timeout=180, check=True)
    require(not probe.stderr, "probe-errors")
    data = json.loads(probe.stdout)
    streams = data["streams"]
    video, *audio = streams
    require([s["codec_type"] for s in streams] == ["video"] + ["audio"] * len(layout), "layout")
    require(all(int(s["id"], 0) == i+1 for i, s in enumerate(streams)), "track-id")
    packets = [[p for p in data["packets"] if p["stream_index"] == s["index"]] for s in streams]
    vp = packets[0]
    start = float(video["start_time"])
    duration = float(video["duration"])
    row.update(system=system, bytes=path.stat().st_size, actual_codec=video["codec_name"],
               width=video["width"], height=video["height"], video_packets=len(vp),
               video_duration=duration, video_max_gap_ms=round(1000 * max(steps(vp), default=0), 3),
               first_keyframe=bool(vp and "K" in vp[0]["flags"]), audio_tracks=len(audio))
    require(video["codec_name"] == row["codec"], "codec")
    require(row["first_keyframe"], "first-keyframe")
    row["monotonic"] = all(track and all(int(a[k]) < int(b[k]) for k in ("pts", "dts")
                                         for a, b in zip(track, track[1:])) for track in packets)
    require(row["monotonic"], "timestamp-order")
    # Include the preceding keyframe and allow for the last frame boundary.
    require(float(row["seconds"]) - .5 <= duration <= float(row["seconds"]) + 4, "duration")
    progress = decode(path, video["index"], "-progress", "pipe:1", "-fps_mode", "passthrough",
                      "-enc_time_base", "demux", "-f", "null", "-")
    row["decoded_frames"] = int([s[6:] for s in progress.splitlines() if s.startswith(b"frame=")][-1])
    require(row["decoded_frames"] == len(vp), "video-frame-count")

    ends = []
    for i, track in enumerate(audio):
        ap = packets[i+1]
        rate = int(track["sample_rate"])
        step = 1024 / rate
        length = float(track["duration"])
        skew = float(track["start_time"]) - start
        ends.append(skew + length - duration)
        stats = dict(name=track["tags"]["handler_name"], default=track["disposition"]["default"],
                     packets=len(ap), rate=rate, duration=length, start_skew_ms=round(skew * 1000, 3),
                     end_skew_ms=round(ends[-1] * 1000, 3))

        def check(ok, label):
            require(ok, f"a{i}-{label}")

        check(track["codec_name"] == "aac" and track["channels"] == 2 and
              track.get("extradata_size", 0) >= 2, "aac-config")
        check(stats["default"] == int(i == 0), "default")
        check(abs(skew) <= .05 and abs(ends[-1]) <= .25, "av-boundaries")
        # ClipBuilder prepends six-byte AAC silence blocks. The last may be partial.
        pad = 0
        while pad < len(ap) and int(ap[pad]["size"]) == 6:
            pad += 1
        errors = [delta - step for delta in steps(ap)]
        drift = gaps = 0
        for j, error in enumerate(errors):
            if abs(error) <= .0000011 or (j == pad-1 and error < 0):
                continue
            if abs(abs(error) - .005) <= .0000011:  # AudioTimeline.FollowDrift
                drift += 1
            else:
                gaps += 1
        stats.update(padding_frames=pad, max_step_error_ms=round(max(map(abs, errors), default=0)*1000, 3),
                     drift_steps=drift, discontinuities=gaps)
        check(not gaps, "aac-cadence")
        raw = decode(path, track["index"], "-ar", str(RATE), "-ac", "2", "-f", "s16le", "pipe:1")
        name, frequencies = layout[i] if i < len(layout) else ("", [])
        check(stats["name"] == name, "name")
        tones(raw, frequencies, stats, check)
        check(abs(stats["decoded_s"] - len(ap)*step) <= 2*step, "aac-decode-length")
        row.update({f"a{i}_{key}": val for key, val in stats.items()})
    if len(ends) == 2:
        row["relative_end_ms"] = round((ends[1] - ends[0]) * 1000, 3)
    row["failures"] = "|".join(failures)


def main(folder):
    with (folder / "events.csv").open(encoding="utf-8-sig", newline="") as f:
        events = list(csv.DictReader(f))
    files = {f.name: f for f in (folder / "clips").glob("*.mp4")}
    expected = {e["filename"] for e in events}
    bad = not events or len(events) != len(expected) or expected != files.keys()
    if bad:
        print("Manifest mismatch", len(events), "events", len(files), "files")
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
