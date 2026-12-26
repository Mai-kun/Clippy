"""python3.11 summarize-memory.py DIRECTORY containing one subdirectory per capture.

summary.csv covers seconds 200–350 and, for longer stress runs, 200–end.
events.csv contains each export. Sample timestamps are interval ends.
"""
import csv
import math
import statistics
import sys
from collections import Counter
from datetime import datetime
from itertools import pairwise
from pathlib import Path

MIB = 1024 ** 2


def read(path):
    with path.open(encoding="utf-8-sig", newline="") as stream:
        return list(csv.DictReader(stream))


def write(path, rows):
    with path.open("w", newline="", encoding="utf-8") as stream:
        if rows:
            writer = csv.DictWriter(stream, fieldnames=rows[0], lineterminator="\n")
            writer.writeheader()
            for row in rows:
                writer.writerow({k: round(v, 5) if isinstance(v, float) else v for k, v in row.items()})


def utc(row):
    return datetime.fromisoformat(row["utc"]).timestamp()


def delta(rows, key):
    return float(rows[-1][key]) - float(rows[0][key])


def percentile(histogram, p):
    rank = math.ceil(p * histogram.total())
    for value, n in sorted(histogram.items()):
        rank -= n
        if rank <= 0:
            return value


def summary(case, replay, memory, monitor, origin, end):
    samples = [s for s in replay if 200 <= float(s["elapsed"]) <= end]
    duration = delta(samples, "elapsed")
    ticks = [s for s in monitor if 200 <= utc(s) - origin <= end]
    covered = sum(float(s["dt"]) for s in ticks)
    if duration < 120 or covered < 120 or len({s["proc_id"] for s in ticks}) != 1:
        raise ValueError(f"{case}: incomplete steady window")
    row = dict(case=case, replay_s=duration, monitor_s=covered)
    for key in ("host_cpu_pct", "cpu_pct", "user_pct", "kernel_pct", "switches_s",
                "faults_s", "hard_faults_s", "write_bytes_s", "ws_mb", "private_mb",
                "private_ws_mb", "virtual_mb"):
        row[key] = sum(float(s[key]) * float(s["dt"]) for s in ticks) / covered
    row["soft_faults_s"] = row["faults_s"] - row["hard_faults_s"]
    for key in ("ws_mb", "private_mb"):
        row[key + "_max"] = max(float(s[key]) for s in ticks)
    for key in ("received", "admitted", "skipped", "encoded", "repeated", "callbacks",
                "audio_packets", "spool_bytes", "spool_writes", "pause_ms"):
        row[key + "_s"] = delta(samples, key) / duration
    row["alloc_kib_s"] = delta(samples, "alloc_total") / duration / 1024
    for key in ("gen0", "gen1", "gen2"):
        row[key] = int(delta(samples, key))
    for key in ("payload", "allocated", "pool", "heap"):
        sizes = [int(s[key]) / MIB for s in samples]
        row[key + "_mib"] = statistics.mean(sizes)
        row[key + "_max_mib"] = max(sizes)
    row["depth_min_s"] = min(float(s["video_depth"]) for s in samples)

    profile = [s for s in memory if 200 <= float(s["elapsed"]) <= end]
    for key in ("rents", "hits", "small", "medium", "big", "large_alloc", "very_large_alloc",
                "returns", "cached_returns"):
        row[key] = int(delta(profile, key))
    row["hit_pct"] = 100 * row["hits"] / row["rents"] if row["rents"] else None
    row["new_array_kib_s"] = delta(profile, "new_bytes") / delta(profile, "elapsed") / 1024
    gaps = Counter()
    pauses = Counter()
    # GCMemoryInfo describes only the latest completed GC. Ignore repeats and
    # don't attribute its pauses to the first sample of a new window.
    seen = {0, int(profile[0]["index"])}
    for s in profile[1:]:
        for item in s["gaps"].split():
            ms, count = item.split(":")
            gaps[int(ms)] += int(count)
        index = int(s["index"])
        if index not in seen:
            seen.add(index)
            for key in ("pause1_ms", "pause2_ms"):
                if float(s[key]) > 0:
                    pauses[float(s[key])] += 1
    for name, hist in (("gap", gaps), ("observed_pause", pauses)):
        row[name + "_n"] = hist.total()
        for p in (50, 95, 99):
            row[f"{name}_p{p}_ms"] = percentile(hist, p / 100)
    row["gap_max_ms"] = max(float(s["max_gap_ms"]) for s in profile[1:])
    row["observed_pause_max_ms"] = max(pauses, default=None)
    return row


def exports(case, stages, memory, monitor):
    group = {}
    for s in stages:
        if s["stage"] in group:
            raise ValueError(f"{case}: incomplete export")
        group[s["stage"]] = s
        if s["stage"] != "trim":
            continue
        begin, finish = utc(group["begin"]), utc(s)
        row = dict(case=case, utc=group["begin"]["utc"], seconds=s["seconds"])
        for key in ("snapshot", "file", "trim"):
            row[key + "_ms"] = float(group[key]["ms"])
        row["cleanup_ms"] = row["trim_ms"] - row["file_ms"]
        row["gc_delta_ms"] = float(s["pause_ms"]) - float(group["begin"]["pause_ms"])
        row["cleanup_pause_delta_ms"] = float(s["pause_ms"]) - float(group["file"]["pause_ms"])
        for key in ("ws", "private"):
            row[key + "_max_mib"] = max(int(mark[key]) for mark in group.values()) / MIB
        # A fault sample ending just after trim can include export work. Report
        # actual coverage so truncated tails don't masquerade as low fault counts.
        post = [t for t in monitor if finish < utc(t) <= finish + 10]
        row["post_s"] = sum(float(t["dt"]) for t in post)
        for key in ("faults", "hard_faults"):
            row[key + "_10s"] = round(sum(float(t[key + "_s"]) * float(t["dt"]) for t in post)) if post else None
        intervals = [(utc(a), utc(b), float(b["max_gap_ms"])) for a, b in pairwise(memory)]
        row["export_interval_gap_ms"] = max((g for a, b, g in intervals if a < finish and b >= begin), default=None)
        row["post_gap_ms"] = max((g for a, b, g in intervals if finish < b <= finish + 10), default=None)
        yield row
        group.clear()
    if group:
        raise ValueError(f"{case}: missing final trim marker")


root = Path(sys.argv[1])
runs, events = [], []
for path in sorted(root.glob("*/memory.csv")):
    directory = path.parent
    replay = read(directory / "replay.csv")
    monitor = read(directory / "monitor.csv")
    memory = read(path)
    origin = statistics.median(utc(s) - float(s["elapsed"]) for s in memory)
    runs.append(summary(directory.name, replay, memory, monitor, origin, 350))
    end = float(replay[-1]["elapsed"])
    if end > 400:
        runs.append(summary(directory.name + "-all", replay, memory, monitor, origin, end))
    events.extend(exports(directory.name, read(directory / "export.csv"), memory, monitor))
if not runs:
    sys.exit("No capture directories with memory.csv")
write(root / "summary.csv", runs)
write(root / "events.csv", events)
