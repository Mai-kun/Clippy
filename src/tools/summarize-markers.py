"""Audit one analyze-markers.py JSONL per run against the retained file manifest.

python3 summarize-markers.py [--coherent] RUN [RUN ...] > markers.csv
"""
import argparse
import csv
import json
from pathlib import Path
import statistics
import sys


def clips(run, coherent):
    meta = json.loads((run / "run.json").read_text(encoding="utf-8-sig"))
    report = "coherent.jsonl" if coherent else "markers.jsonl"
    records = (run / report).read_text(encoding="utf-8-sig").splitlines()
    files = sorted((run / "clips").glob("*.mp4"))
    if not files or [p.stat().st_size for p in files] != meta["mp4_bytes"]:
        raise ValueError(f"{run}: file manifest mismatch")
    for i, (path, line) in enumerate(zip(files, records, strict=True)):
        data = json.loads(line)
        if data.get("coherent", False) != coherent:
            raise ValueError(f"{path}: wrong detector")
        video, audio = data["video_track"], data["audio_track"]
        if (Path(data["path"]).name != path.name or video["codec_name"] != meta["codec"]
                or audio["codec_name"] != "aac"):
            raise ValueError(f"{path}: wrong file or codec")
        offsets = [pair["offset"] for pair in data["pairs"]]
        start, middle, end = data["thirds_median"]
        complete = None not in (start, middle, end)
        if not complete:
            print(f"{path}: incomplete marker coverage", file=sys.stderr)
        # Compare both tracks to the same whole number of source periods.
        # A clipped or missed onset must not count as a 5 s drift.
        span_error = {}
        if complete:
            first, last = data["pairs"][0], data["pairs"][-1]
            grid = 5000 * round((last["video"] - first["video"]) / 5000)
            for track in ("video", "audio"):
                span_error[track] = round(last[track] - first[track] - grid, 3)
        # Compare the immediately adjacent marker pair on either side of a
        # presentation gap. Count a marker interval once even with many gaps.
        across = [abs(b["offset"] - a["offset"]) for a, b in zip(data["pairs"], data["pairs"][1:])
                  if b["video"] - a["video"] < 7500 and any(
                      a["video"] <= left and right <= b["video"] for left, right in data["video_gaps_over_50"])]
        yield dict(run=run.name, clip=i+1, requested_s=30 if i % 2 == 0 else 180,
                   codec=meta["codec"], width=video["width"], height=video["height"],
                   duration_ms=data["duration"], frames=data["frames"], aac_ms=data["aac_packet"],
                   track_start_ms=data["start_ms"], track_end_ms=data["end_ms"],
                   pairs=len(offsets), span_ms=data["span"], first_ms=start, middle_ms=middle, last_ms=end,
                   median_ms=round(statistics.median(offsets), 3) if offsets else None,
                   min_ms=min(offsets, default=None), max_ms=max(offsets, default=None),
                   complete=complete, endpoint_delta_ms=data["last_minus_first"] if complete else None,
                   video_grid_error_ms=span_error.get("video"), audio_grid_error_ms=span_error.get("audio"),
                   thirds_delta_ms=round(end-start, 3) if complete else None, across_gap_intervals=len(across),
                   max_across_gap_ms=round(max(across), 3) if across else None,
                   unpaired_video=len(data["unpaired_video"]), unpaired_audio=len(data["unpaired_audio"]),
                   missing_periods=len(data["marker_holes"]), gaps=len(data["video_gaps_over_50"]),
                   **{"pts_p" + k: v for k, v in data["pts_delta_ms"].items()})


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--coherent", action="store_true")
    parser.add_argument("runs", type=Path, nargs="+")
    args = parser.parse_args()
    rows = [row for run in args.runs for row in clips(run, args.coherent)]
    writer = csv.DictWriter(sys.stdout, rows[0], lineterminator="\n")
    writer.writeheader()
    writer.writerows(rows)
