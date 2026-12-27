"""python3 capture-latency.py RUN [--after 200]

Two passes over capture.bin. Record order is publication order, e.g. a lock
owner may appear after two frames, an overlapping waiter, or a drain boundary.
Only gaps over 50 ms, waits over 1 ms, failed timer probe timestamps and
histograms survive the first pass.
Times are QPC unless explicitly in 100 ns units (GC, SystemRelativeTime).
Overlapping spans include descheduling. Never sum them to assign a cause.
--after selects by interval end, including whole gaps straddling the cutoff.
In waits.csv the largest overlapping holder is identified, overlap_ms sums
all measured holders. In stalls.csv the longest sync hold and wait may be
unrelated. A quiet input interval cannot distinguish WGC dispatch from a
static source. GC samples at completion do not place a pause within a gap.
"""
import argparse
from bisect import bisect_left, bisect_right
from collections import Counter, defaultdict
import csv
import json
import math
from pathlib import Path
from struct import Struct


ENTRY = Struct("<ii6q")
OPS = ("", "Wgc", "Repeat", "Health", "RecoverClose", "RecoverOpen", "Audio",
       "Shutdown", "VideoPush", "AudioPush", "Snapshot")
STAGES = {12: "FetchAndHoldFrame", 14: "Texture", 15: "PushTexture", 16: "LogFrameTiming",
          17: "SampleReplay", 18: "ExportMark", 19: "RestartPipeline", 23: "Drain"}
EXPORT = ("Slice", "Build", "Write", "Cleanup")
THRESHOLDS = (1, 5, 16, 50, 100, 250, 500, 1000)


def records(stream):
    stream.seek(ENTRY.size)
    while block := stream.read(ENTRY.size * 16384):
        for event in ENTRY.iter_unpack(block):
            if event[0] == -1:
                return
            yield event


class Distribution:
    def __init__(self):
        self.buckets = Counter()
        self.above = Counter()
        self.maximum = 0

    def add(self, ms):
        self.maximum = max(self.maximum, ms)
        # 1 us bins up to 100 ms, then 0.1 ms. Thresholds use unrounded times.
        self.buckets[round(ms, 3 if ms <= 100 else 1)] += 1
        for level in THRESHOLDS:
            if ms <= level:
                break
            self.above[level] += 1

    def result(self, seconds):
        n = self.buckets.total()
        ranks = {k: math.ceil(n * p / 1000) for k, p in
                 (("p50", 500), ("p95", 950), ("p99", 990), ("p999", 999))}
        result = dict(n=n, max=self.maximum if n else None)
        count = 0
        for value, amount in sorted(self.buckets.items()):
            count += amount
            for name, rank in ranks.items():
                if count >= rank:
                    result.setdefault(name, value)
        result["gt_ms"] = {level: self.above[level] for level in THRESHOLDS}
        result["per_min"] = {level: 60 * amount / seconds for level, amount in result["gt_ms"].items()}
        return result


def gate(kind, b):
    return "sync" if kind < 8 else ("shared", "video", "audio")[b]


def stall(previous, current, zero, hz, cutoff):
    _, tid, start, end, pause, g0, g1, g2 = current
    _, _, _, begin, last_pause, last0, last1, last2 = previous
    return dict(begin_qpc=begin, end_qpc=end, tid=tid, pre_window=begin < cutoff,
                begin_s=(begin-zero)/hz, end_s=(end-zero)/hz, gap_ms=(end-begin)*1000/hz,
                gc_ms=(pause-last_pause)/10000, gen0=g0-last0, gen1=g1-last1, gen2=g2-last2,
                wgc_callbacks=0, received=0, admitted=0, skipped=0, input="", output="", source_age_ms="",
                max_fetch_hold_ms=0, repeat_checks=0, repeat_busy=0, sync_wait_ms=0, sync_waiter="", sync_hold_ms=0,
                sync_owner="", video_wait_ms=0, snapshot_hold_ms=0, copy_ms=0, texture_ms=0,
                push_ms=(end-start)*1000/hz, after_native_ms="", encode_ms=0, lock_ms=0,
                lock_cycles="", attempts=0, register_ms=0, map_ms=0, unlock_ms=0, unmap_ms=0,
                unregister_ms=0, submit_qpc="", ready_qpc="", log_ms=0, sample_ms=0, drain_ms=0,
                export="", export_mark_ms=0, recovery_ms=0, restart_ms=0)


def correlate(row, event, hz):
    """Intersections with (begin, end]. Native times are whole calls returning in that interval."""
    kind, tid, start, end, a, b, c, d = event
    left, right = row["begin_qpc"], row["end_qpc"]
    ms = 1000 / hz
    if kind <= 10:
        if kind == 1 and left < start <= right:
            row["wgc_callbacks"] += 1
        if kind == 2 and left < start <= right:
            row["repeat_checks"] += 1
            row["repeat_busy"] += int(not a)
        if not a:
            return
        wait = max(0, min(a, right)-max(start, left)) * ms
        hold = max(0, min(end, right)-max(a, left)) * ms
        if kind < 8:
            if wait > row["sync_wait_ms"]:
                row["sync_wait_ms"], row["sync_waiter"] = wait, f"{OPS[kind]}/{tid}"
            if hold > row["sync_hold_ms"]:
                row["sync_hold_ms"], row["sync_owner"] = hold, f"{OPS[kind]}/{tid}"
            if a <= right <= end and tid == row["tid"]:
                row["output"] = OPS[kind]
            if kind in (4, 5):
                row["recovery_ms"] += hold
        elif kind == 8:
            row["video_wait_ms"] += wait
        elif kind == 10:
            row["snapshot_hold_ms"] += hold
    elif kind in (11, 14, 16, 17, 18, 19, 23):
        field = {11: "copy", 14: "texture", 16: "log", 17: "sample", 18: "export_mark",
                 19: "restart", 23: "drain"}[kind]
        row[field + "_ms"] += (min(end, right)-max(start, left)) * ms
    elif end <= right:
        if kind == 12:
            # A successful fetch includes disposing the preceding held frame.
            # A subsequent limiter skip must not erase a slower fetch.
            row["max_fetch_hold_ms"] = max(row["max_fetch_hold_ms"], (end - max(start, left)) * ms)
            row["received"] += 1
            row["source_age_ms"] = (end - a * hz / 10_000_000) * ms
        elif kind == 13:
            row["admitted" if a else "skipped"] += 1
        elif kind == 20:
            row["encode_ms"] += b * ms
            if c * ms >= row["lock_ms"]:
                row.update(lock_ms=c*ms, lock_cycles=d, submit_qpc=start, ready_qpc=a)
        elif kind == 21:
            row["register_ms"] += a * ms
            row["map_ms"] += b * ms
            row["unlock_ms"] += c * ms
            row["unmap_ms"] += d * ms
        elif kind == 22:
            row["unregister_ms"] += a * ms
            row["attempts"] += b
        elif kind == 24 and tid == row["tid"]:
            row["after_native_ms"] = (right-end) * ms


def details(stream, gaps, waits, failed_probes, hz):
    # Each wait is joined to all measured holders of the SAME gate. No overlap
    # is also meaningful (thread scheduling, an uninstrumented ring access...).
    waits.sort(key=lambda item: item["requested"])
    starts = [item["requested"] for item in waits]
    longest = max((item["acquired"] - item["requested"] for item in waits), default=0)
    ends = [row["end_qpc"] for row in gaps]
    failed_probes.sort()
    busy_during = Counter()
    mark = None
    for event in records(stream):
        kind, tid, start, end, a, b, c, d = event
        if kind < 8 and a and failed_probes:
            # Owner at the timestamp *before* a failed TryEnter. Release and
            # scheduling races can leave some busy probes without an owner.
            n = bisect_left(failed_probes, end) - bisect_left(failed_probes, a)
            if n:
                busy_during[OPS[kind]] += n
        if kind <= 10 and a and waits:
            for i in range(bisect_left(starts, a-longest), bisect_left(starts, end)):
                wait = waits[i]
                if wait["acquired"] <= a or wait["gate"] != gate(kind, b) or tid == wait["tid"]:
                    continue
                overlap = min(end, wait["acquired"]) - max(a, wait["requested"])
                wait["overlap_ms"] += overlap * 1000 / hz
                if overlap > wait["largest_ticks"]:
                    wait.update(owner=OPS[kind], owner_tid=tid, owner_acquired=a,
                                owner_released=end, largest_ticks=overlap)
        if kind == 18:
            if mark and mark[0] + 1 == a:
                for i in range(bisect_right(ends, mark[1]), len(gaps)):
                    if gaps[i]["begin_qpc"] >= start:
                        break
                    gaps[i]["export"] += f"{b}s/{EXPORT[mark[0]]} "
            mark = a, end
        if not gaps or kind == 15:
            continue
        # A failed NVENC call before submission can have a null SubmitAt.
        for i in range(bisect_left(ends, start or end), len(gaps)):
            row = gaps[i]
            if row["begin_qpc"] >= end:
                break
            correlate(row, event, hz)
    for row in gaps:
        row["export"] = row["export"].strip()
        row["input"] = ("admitted" if row["admitted"] else "limiter_skip" if row["skipped"]
                        else "received" if row["received"] else "callback" if row["wgc_callbacks"]
                        else "no_callback_observed")
    return busy_during


def analyze(stream, after):
    size = stream.seek(0, 2)
    if size < 2 * ENTRY.size or size % ENTRY.size:
        raise ValueError("partial capture record")
    stream.seek(0)
    kind, _, zero, _, hz, utc, version, _ = ENTRY.unpack(stream.read(ENTRY.size))
    if kind != 0 or version != 1 or hz <= 0:
        raise ValueError("unknown capture format")
    stream.seek(-ENTRY.size, 2)
    kind, _, stop, _, lost, *_ = ENTRY.unpack(stream.read(ENTRY.size))
    if kind != -1:
        raise ValueError("incomplete trace (no footer)")
    cutoff = zero + round(after * hz)
    seconds = (stop - cutoff) / hz
    if after < 0 or seconds <= 0:
        raise ValueError("invalid measurement window")

    ms = 1000 / hz
    timings = defaultdict(Distribution)
    busy, counts = Counter(), Counter()
    waits, gaps, failed_probes = [], [], []
    pending = Counter()
    outputs = Counter()
    previous = {}
    for event in records(stream):
        kind, tid, start, end, a, b, c, d = event
        if kind in (15, 24):
            prior = previous.get(kind)
            previous[kind] = event
            if prior and end >= cutoff:
                delta = end - prior[3]
                if delta < 0:
                    raise ValueError("unordered serialized frame completions")
                timings["Gap" if kind == 15 else "NativeGap"].add(delta * ms)
                if kind == 15 and delta * 1000 > 50 * hz:
                    gaps.append(stall(prior, event, zero, hz, cutoff))
        if end < cutoff:
            continue
        if 1 <= kind <= 10:
            op = OPS[kind]
            if not a:
                busy[op] += 1
                if kind == 2:
                    failed_probes.append(start)
                continue
            # Serialized completions precede their enclosing lock record on
            # the same thread. One timer invocation can repeat several frames.
            if kind < 8 and tid in pending:
                outputs[op] += pending.pop(tid)
            if not start <= a <= end:
                raise ValueError("invalid acquisition time")
            timings[op + "Wait"].add((a-start) * ms)
            timings[op + "Hold"].add((end-a) * ms)
            if (a-start) * 1000 > hz:
                waits.append(dict(operation=op, tid=tid, gate=gate(kind, b), requested=start, acquired=a,
                                  released=end, wait_ms=(a-start)*ms, hold_ms=(end-a)*ms, owner="", owner_tid="",
                                  owner_acquired="", owner_released="", overlap_ms=0, largest_ticks=0))
        elif kind in STAGES:
            timings[STAGES[kind]].add((end-start) * ms)
            if kind == 12:
                counts["received"] += 1
                timings["SourceToFetch"].add((end - a * hz / 10_000_000) * ms)
            if kind == 15:
                counts["completed"] += 1
                pending[tid] += 1
                if 24 in previous and previous[24][3] >= start:
                    timings["AfterNative"].add((end-previous[24][3]) * ms)
        elif kind == 11:
            timings["CopyVideo" if b == 1 else "CopyAudio"].add((end-start) * ms)
        elif kind == 13:
            counts["admitted" if a else "skipped"] += 1
        elif kind == 20:
            timings["Encode"].add(b * ms)
            timings["Lock"].add(c * ms)
            if a:
                timings["SubmitToReady"].add((a-start) * ms)
            else:
                counts["not_ready"] += 1
        elif kind == 21:
            for name, value in zip(("Register", "Map", "Unlock", "Unmap"), (a, b, c, d)):
                if value:
                    timings[name].add(value * ms)
        elif kind == 22:
            if a:
                timings["Unregister"].add(a * ms)
            counts["retries"] += max(0, b-1)
        elif kind != 24:
            raise ValueError(f"unknown trace event {kind}")

    locks = {}
    for op in OPS[1:]:
        if op + "Wait" in timings or busy[op]:
            locks[op] = dict(wait_ms=timings.pop(op+"Wait", Distribution()).result(seconds),
                             hold_ms=timings.pop(op+"Hold", Distribution()).result(seconds), busy=busy[op])
    summary = dict(zero_qpc=zero, utc_ticks=utc, frequency=hz, after_s=after, window_s=seconds,
                   lost=lost, counts=counts, fps=counts["completed"]/seconds, locks=locks,
                   gap_ms=timings.pop("Gap", Distribution()).result(seconds),
                   native_gap_ms=timings.pop("NativeGap", Distribution()).result(seconds),
                   stage_ms={key: dist.result(seconds) for key, dist in timings.items()})
    summary["outputs_by_lock"] = outputs
    summary["busy_during"] = details(stream, gaps, waits, failed_probes, hz)
    return summary, gaps, waits


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("run", type=Path)
    parser.add_argument("--after", type=float, default=0)
    parser.add_argument("--out", type=Path, help="Separate directory for an additional window")
    args = parser.parse_args()
    out = args.out or args.run
    out.mkdir(parents=True, exist_ok=True)
    with (args.run / "capture.bin").open("rb") as stream:
        summary, gaps, waits = analyze(stream, args.after)
    (out / "latency.json").write_text(json.dumps(summary, indent=2) + "\n", encoding="utf-8")
    for name, rows in (("stalls", gaps), ("waits", waits)):
        with (out / (name + ".csv")).open("w", newline="", encoding="utf-8") as file:
            if rows:
                writer = csv.DictWriter(file, fieldnames=rows[0], lineterminator="\n")
                writer.writeheader()
                writer.writerows(rows)
    if summary["lost"]:
        raise SystemExit(f"WARNING: {summary['lost']} dropped records. Discard comparisons.")


if __name__ == "__main__":
    main()
