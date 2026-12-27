"""Summarize completed benchmark directories. Run capture-latency.py first.

python3 summarize-latency.py docs/latency-data/raw
Outputs numeric tables in raw/. Detail traces use their own QPC window.
The older native-return histograms have 1 ms buckets and a 1000 ms overflow.
"""
import csv
import json
import math
import runpy
import statistics
import sys
from collections import Counter
from datetime import datetime
from pathlib import Path


def read(path):
    with path.open(encoding="utf-8-sig", newline="") as stream:
        return list(csv.DictReader(stream))


def write(path, rows):
    if not rows:
        return
    with path.open("w", newline="", encoding="utf-8") as file:
        cols = dict.fromkeys(k for row in rows for k in row)
        writer = csv.DictWriter(file, cols, lineterminator="\n")
        writer.writeheader()
        for row in rows:
            writer.writerow({k: round(v, 5) if isinstance(v, float) else v for k, v in row.items()})


def delta(rows, key):
    return float(rows[-1][key]) - float(rows[0][key])


def utc(row):
    return datetime.fromisoformat(row["utc"]).timestamp()


def summarize(run, meta):
    control = meta.get("counters_off", False)
    series = read(run / ("allocations.csv" if control else "replay.csv"))
    samples = [s for s in series if float(s["elapsed"]) >= 200]
    duration = delta(samples, "elapsed")
    # Control has only allocation endpoints. Anchor its monitor to launch.
    zero = (datetime.fromisoformat(meta["start_utc"]).timestamp() if control
            else statistics.median(utc(s) - float(s["elapsed"]) for s in samples))
    monitor = [s for s in read(run / "monitor.csv") if 200 <= utc(s)-zero <= float(samples[-1]["elapsed"])]
    covered = sum(float(s["dt"]) for s in monitor)
    if min(duration, covered) < 120 or any(int(s["proc_id"]) != meta["target_pid"] for s in monitor):
        raise ValueError(f"{run}: insufficient steady samples or mismatched PID")
    row = dict(run=run.name, codec=meta["codec"], mode=meta["mode"], seconds=duration, monitor_s=covered,
               profile="off" if control else "trace" if meta.get("latency") else "basic",
               alloc_kib_s=delta(samples, "alloc_total") / duration / 1024,
               failures=meta["encode_failures"], clips=len(meta["mp4_bytes"]), media_mib=sum(meta["mp4_bytes"])/2**20,
               exe=meta["binary_sha256"], dll=meta["bridge_sha256"])
    for key in ("host_cpu_pct", "cpu_pct", "user_pct", "kernel_pct", "switches_s", "hard_faults_s",
                "ws_mb", "private_mb", "gpu_encode_pct", "all_encode_pct", "all_3d_pct", "board_gpu_pct"):
        if all(s[key] for s in monitor):
            row[key] = sum(float(s[key])*float(s["dt"]) for s in monitor) / covered
    if control:
        return row
    for key in ("received", "admitted", "skipped", "encoded", "repeated", "callbacks", "pause_ms"):
        row[key + "_s"] = delta(samples, key) / duration
    for key in ("spool_bytes", "spool_writes"):
        row[key] = int(series[-1][key])
    for key in ("allocated", "pool", "heap"):
        row[key + "_peak_mib"] = max(int(s[key]) for s in samples) / 2**20
    row["min_depth_s"] = min(float(s["video_depth"]) for s in samples)
    memory = [s for s in read(run / "memory.csv") if float(s["elapsed"]) >= 200]
    histogram = Counter()
    for s in memory[1:]:
        for token in s["gaps"].split():
            bucket, count = token.split(":")
            histogram[int(bucket)] += int(count)
    for p in (50, 95, 99, 99.9):
        remaining = math.ceil(histogram.total() * p / 100)
        for ms in sorted(histogram):
            remaining -= histogram[ms]
            if remaining <= 0:
                row[f"gap_p{p}"] = ms
                break
    row["gap_max"] = max(float(s["max_gap_ms"]) for s in memory[1:])
    for level in (50, 100, 250, 500):
        row[f"rounded_gt{level}_min"] = sum(n for ms, n in histogram.items() if ms > level) * 60 / duration
    return row


def worst_gaps(run, trace):
    # Keep the largest stall in each phase and every stall above 100 ms.
    # Counters are for the containing external sample, not the gap itself.
    source = run / "whole" if (run / "whole/stalls.csv").exists() else run
    stalls = read(source / "stalls.csv")
    worst = {}
    for s in stalls:
        warm = float(s["end_s"]) < 200
        if warm not in worst or float(s["gap_ms"]) > float(worst[warm]["gap_ms"]):
            worst[warm] = s
    selected = [s for s in stalls if s in worst.values() or float(s["gap_ms"]) > 100]
    monitor = read(run / "monitor.csv")
    origin = (trace["utc_ticks"] - 621355968000000000) / 10**7
    for s in selected:
        when = origin + float(s["end_s"])
        s["counter_utc"] = ""
        for sample in monitor:
            if 0 <= utc(sample)-when < float(sample["dt"]):
                s["counter_utc"] = sample["utc"]
                for key in ("host_cpu_pct", "cpu_pct", "switches_s", "hard_faults_s", "gpu_encode_pct"):
                    s[key] = sample[key]
                break
    with (run / "threads.csv").open(newline="", encoding="utf-8-sig") as file:
        lookup = {(s["counter_utc"], s["tid"]): [] for s in selected}
        for s in selected:
            lookup[s["counter_utc"], s["tid"]].append(s)
        for sample in csv.DictReader(file):
            for s in lookup.get((sample["utc"], sample["tid"]), ()):
                for key in ("switches_s", "user_pct", "kernel_pct"):
                    s["thread_" + key] = sample[key]
    return [dict(run=run.name, **s) for s in selected]


def pipe_probe(path, trace):
    """Keep global stalls separate from the longest health output interval."""
    run = path.parent
    with (run / "capture.bin").open("rb") as stream:
        stats, gaps, _ = trace["analyze"](stream, 0)
        if stats["lost"]:
            raise ValueError(f"{run}: incomplete trace")
        first, last = max(((e[2], e[3]) for e in trace["records"](stream) if e[0] == 17),
                          key=lambda times: times[1]-times[0])
        frames = [e[3] for e in trace["records"](stream) if e[0] == 15 and first <= e[3] <= last]
    hz, zero = stats["frequency"], stats["zero_qpc"]
    stages = stats["stage_ms"]
    edges = [first, *frames, last]
    row = dict(run=run.name, **json.loads(path.read_text()), lost=stats["lost"], fps=stats["fps"],
               gap_max=stats["gap_ms"]["max"], over_1000=stats["gap_ms"]["gt_ms"][1000],
               wgc_max=stats["locks"]["Wgc"]["hold_ms"]["max"], log_max=stages["LogFrameTiming"]["max"],
               sample_max=stages["SampleReplay"]["max"], drain_max=stages["Drain"]["max"],
               sample_start_s=(first-zero)/hz, sample_end_s=(last-zero)/hz, frames_inside=len(frames),
               longest_quiet_ms=1000*max(b-a for a, b in zip(edges, edges[1:]))/hz)
    if gaps:
        worst = max(gaps, key=lambda g: g["gap_ms"])
        for key in ("begin_s", "end_s", "log_ms", "sample_ms", "sync_hold_ms", "sync_owner",
                    "encode_ms", "lock_ms", "gc_ms", "repeat_busy", "repeat_checks"):
            row["at_max_" + key] = worst[key]
    return row


def main(root):
    runs, calls, detail, exports, rare = [], [], [], [], []
    waits = []
    for path in sorted(root.glob("*/run.json")):
        run = path.parent
        meta = json.loads(path.read_text(encoding="utf-8-sig"))
        if not meta.get("sessions") or not (run / "nvenc.csv").exists():
            print("No completed session:", run.name, file=sys.stderr)
            continue
        if meta["seconds"] >= 330:
            runs.append(summarize(run, meta))
        calls.extend(dict(run=run.name, **s) for s in read(run / "nvenc.csv"))
        exports.extend(dict(run=run.name, **s) for s in read(run / "export.csv"))
        if not meta.get("latency"):
            continue
        trace = json.loads((run / "latency.json").read_text())
        if trace["lost"] or "Lock" not in trace["stage_ms"]:
            raise ValueError(f"{run}: incomplete trace or incompatible bridge")
        rare.extend(worst_gaps(run, trace))
        for wait in read(run / "waits.csv"):
            if wait["operation"] == "VideoPush" or float(wait["wait_ms"]) > 50:
                waits.append(dict(run=run.name, after=trace["after_s"], hz=trace["frequency"],
                                  zero_qpc=trace["zero_qpc"], **wait))
        def append(name, stats):
            row = dict(run=run.name, after=trace["after_s"], seconds=trace["window_s"], stage=name)
            row.update({k: v for k, v in stats.items() if not isinstance(v, dict)})
            for key, value in stats["gt_ms"].items():
                row["gt" + key] = value
                row["gt" + key + "_min"] = stats["per_min"][key]
            detail.append(row)
        append("Gap", trace["gap_ms"])
        for op, stats in trace["locks"].items():
            append(op + "Wait", stats["wait_ms"])
            append(op + "Hold", stats["hold_ms"])
        for stage, stats in trace["stage_ms"].items():
            append(stage, stats)
    for name, rows in (("runs", runs), ("calls", calls), ("detail", detail), ("exports", exports),
                       ("rare", rare), ("waits", waits)):
        write(root / (name + ".csv"), rows)
    trace = runpy.run_path(str(Path(__file__).with_name("capture-latency.py")))
    write(root / "pipe.csv", [pipe_probe(p, trace) for p in sorted(root.glob("*/probe.json"))])


if __name__ == "__main__":
    main(Path(sys.argv[1]))
