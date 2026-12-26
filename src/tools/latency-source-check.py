"""python3 latency-source-check.py path/to/source.csv [more.csv ...]

Check source cadence separately from encoder output. 'clock' is sampled before
painting. 'flush' uses a stopwatch started after waveOutWrite. Neither measures
display scan-out or the audio endpoint's latency. The differences show delays
on the generator side and cannot calibrate those two unknowns away.
"""
import csv
import itertools
import json
import math
import sys


def distribution(values):
    if not values:
        return None
    values.sort()
    return {f'p{q}': round(values[math.ceil(q / 100 * len(values)) - 1], 3)
            for q in (50, 95, 99, 100)}


def check(path):
    periods = []
    clocks = []
    flushes = []
    last_marker = None
    with open(path, newline='', encoding='utf-8-sig') as file:
        reader = csv.DictReader(file)
        first = next(reader)
        if first['mode'] == 'static' and int(first['frame']) == 0:
            return dict(path=path, mode='static', hz=int(first['hz']))
        last_frame = -1
        last_flush = None
        first_flush = float(first['flush_ms'])
        for row in itertools.chain([first], reader):
            frame = int(row['frame'])
            flush = float(row['flush_ms'])
            if frame <= last_frame or (last_flush is not None and flush < last_flush):
                raise ValueError(f'{path} non-monotonic row {reader.line_num}')
            if last_flush is not None:
                periods.append(flush - last_flush)
            last_frame, last_flush = frame, flush
            marker = frame // 300
            if row['flash'] == '1' and marker != last_marker:
                onset = 5000 * marker + 2000
                clocks.append(float(row['clock_ms']) - onset)
                flushes.append(flush - onset)
                last_marker = marker
    duration = last_flush - first_flush
    if duration <= 0:
        raise ValueError(f'{path} no advancing frame clock')
    return dict(path=path, mode=first['mode'], hz=int(first['hz']),
                geometry=[int(first[k]) for k in ('x', 'y', 'w', 'h')],
                duration_s=round(duration / 1000, 3),
                fps=round(1000 * len(periods) / duration, 3),
                skipped=last_frame - int(first['frame']) - len(periods),
                intervals_ms=distribution(periods), markers=len(clocks),
                marker_clock_late_ms=distribution(clocks),
                marker_flush_minus_nominal_ms=distribution(flushes))


if __name__ == '__main__':
    for path in sys.argv[1:]:
        print(json.dumps(check(path)))
