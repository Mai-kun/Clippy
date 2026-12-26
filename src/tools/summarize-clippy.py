"""Recompute steady windows for benchmark-clippy.ps1 using only Python 3.11+."""
import csv
import json
import math
import statistics
import sys
from bisect import bisect_left
from collections import defaultdict
from datetime import datetime
from pathlib import Path

root = Path(sys.argv[1])
stats, threads, exports, activity, pauses = [], [], [], [], []


def read(path):
    with path.open(encoding="utf-8-sig", newline="") as stream:
        return list(csv.DictReader(stream))


def write(name, columns, rows):
    with (root / name).open("w", newline="", encoding="utf-8") as stream:
        writer = csv.writer(stream, lineterminator="\n")
        writer.writerow(columns.split())
        for row in rows:
            writer.writerow([round(x, 6) if isinstance(x, float) else x for x in row])


def utc(row):
    return datetime.fromisoformat(row["utc"]).timestamp()


def summarize(label, key, values):
    data = sorted(values)
    if data:
        stats.append([label, key, len(data), data[0], statistics.mean(data),
                      *(data[math.ceil(p * len(data)) - 1] for p in (.5, .95, .99)), data[-1]])


def by_activity(label, samples, monitor):
    # Descriptive strata only. A silent mouse doesn't imply a static image.
    times = list(map(utc, monitor))
    buckets = defaultdict(list)
    for a, b in zip(samples, samples[1:]):
        dt = float(b['elapsed']) - float(a['elapsed'])
        i = bisect_left(times, utc(b))
        closest = min(monitor[max(0, i-1):i+1], key=lambda s: abs(utc(s) - utc(b)))
        if abs(utc(closest) - utc(b)) > 0.6 or not 0.75 < dt < 1.25:
            continue
        rates = [(int(b[k]) - int(a[k])) / dt for k in ('received', 'admitted', 'repeated', 'encoded')]
        group = '0-5' if rates[0] <= 5 else '5-60' if rates[0] <= 60 else 'over60'
        buckets[group].append(rates + [float(closest[k]) if closest[k] else None for k in
                                       ('cpu_pct', 'host_cpu_pct', 'gpu_3d_pct', 'gpu_encode_pct', 'power_w', 'idle_ms')])
    for group, rows in sorted(buckets.items()):
        activity.append([label, group, len(rows), *(statistics.mean(v) if None not in v else '' for v in zip(*rows))])


def window(label, start, end, samples, monitor, per_thread, names, origin):
    selected = [s for s in monitor if start <= utc(s) - origin <= end]
    duration = utc(selected[-1]) - utc(selected[0])
    if duration < 120 or len({s['proc_id'] for s in selected}) != 1:
        raise ValueError(f"{label}: insufficient or inconsistent monitoring")
    print(f"{label}: {duration:.2f} s, {len(selected)} monitor samples")
    for key in selected[0]:
        if key not in ('utc', 't', 'proc_id'):
            summarize(label, key, [float(s[key]) for s in selected if s[key] != ''])

    groups = defaultdict(list)
    for t in per_thread:
        if start <= utc(t) - origin <= end:
            groups[t['tid']].append(t)
    for tid, group in groups.items():
        name, module = names.get(tid, ("", ""))
        threads.append([label, tid, name or group[-1]['name'], module, len(group),
                        *(sum(float(t[k]) for t in group) / len(selected)
                          for k in ('user_pct', 'kernel_pct', 'switches_s'))])

    if samples:
        chosen = [s for s in samples if start <= float(s['elapsed']) <= end]
        if float(chosen[-1]['elapsed']) - float(chosen[0]['elapsed']) < 120:
            raise ValueError(f"{label}: short capture")
        by_activity(label, chosen, selected)
        for key in chosen[0]:
            if key in ('utc', 'elapsed'):
                continue
            if key in ('payload', 'allocated', 'pool',
                       'pending', 'video_queue_peak', 'audio_queue_peak', 'heap', 'video_depth'):
                summarize(label, key, [float(s[key]) for s in chosen])
            else:
                def rate(a, b):
                    delta = float(b[key]) - float(a[key])
                    if delta < 0:
                        raise ValueError(f"{label}: {key} reset")
                    return delta / (float(b['elapsed']) - float(a['elapsed']))
                summarize(label, key + '_s', [rate(a, b) for a, b in zip(chosen, chosen[1:])])
                summarize(label, key + '_overall_s', [rate(chosen[0], chosen[-1])])


for meta in sorted(root.glob('*/run.json')):
    directory = meta.parent
    run = json.loads(meta.read_text(encoding="utf-8-sig"))
    if 'end_utc' not in run:
        print(f"Skipping incomplete {directory.name}")
        continue
    monitor = read(directory / 'monitor.csv')
    per_thread = read(directory / 'threads.csv') if run['target_pid'] else []
    names = {}
    for path in sorted(directory.glob('*-threads.csv')):
        for t in read(path):
            names[t['tid']] = t['description'], t['start_module']
    samples = []
    if run['mode'] == 'reference':
        origin = statistics.median(utc(m) - float(m['t']) for m in monitor)
        bounds = [(30, 155)]
    else:
        samples = read(directory / 'replay.csv')
        origin = statistics.median(utc(s) - float(s['elapsed']) for s in samples)
        # A delta can span multiple GCs. Include warmup and exports and retain timestamps.
        for a, b in zip(samples, samples[1:]):
            delta = float(b['pause_ms']) - float(a['pause_ms'])
            if delta > 0:
                nearest = min(monitor, key=lambda m: abs(utc(m) - utc(b)))
                pauses.append([directory.name, b['utc'], b['elapsed'], float(b['elapsed']) - float(a['elapsed']),
                               delta, *(int(b[k]) - int(a[k]) for k in ('gen0', 'gen1', 'gen2', 'encoded', 'callbacks')),
                               nearest['host_cpu_pct'] if abs(utc(nearest) - utc(b)) <= 0.6 else ''])
        bounds = [(200, 325)]
        if run['seconds'] >= 1800:
            bounds += [(800, 925), (1650, 1775), (200, 1775)]
        for row in read(directory / 'export.csv'):
            if row['stage'] == 'begin':
                begin = row
            if row['stage'] == 'trim':
                post = [s for s in monitor if utc(row) < utc(s) <= utc(row) + 10]
                exports.append([directory.name, row['seconds'], row['ms'],
                                *(int(row[k]) - int(begin[k]) for k in ('alloc_total', 'private')),
                                float(row['pause_ms']) - float(begin['pause_ms']),
                                *(sum(float(s[k]) * float(s['dt']) for s in post)
                                  for k in ('faults_s', 'hard_faults_s'))])
    for i, (start, end) in enumerate(bounds):
        name = directory.name if not i else f"{directory.name}-{start}-{end}"
        window(name, start, end, samples, monitor, per_thread, names, origin)

write('steady.csv', 'case metric n min mean p50 p95 p99 max', stats)
write('workers.csv', 'case tid description start_module n user_pct kernel_pct switches_s',
      sorted(threads, key=lambda t: (t[0], -t[-3] - t[-2])))
write('exports.csv', 'case seconds trim_ms allocated_delta private_delta gc_pause_ms faults_10s hard_10s', exports)
write('activity.csv', 'case received_fps_group n received admitted repeated encoded cpu_pct host_cpu_pct gpu_3d_pct gpu_encode_pct power_w idle_ms', activity)
write('gc.csv', 'case utc elapsed dt pause_ms gen0 gen1 gen2 encoded callbacks host_cpu_pct',
      sorted(pauses, key=lambda row: -row[4]))
