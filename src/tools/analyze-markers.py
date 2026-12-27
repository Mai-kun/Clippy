"""Compare latency-source.cs.txt flashes and tones in direct NVENC exports.

python3 analyze-markers.py [--fullscreen] run/clips [other.mp4 ...] > markers.jsonl
python3 analyze-markers.py --self-test

All times in ms. Positive offset = audio later. Report the first visible frame
and 10 ms tone window. Compare against source clock/flush error separately
(latency-source-check.py). Neither scan-out nor speaker latency is calibrated.
Periodic markers cannot detect a shift of exactly five seconds. Both streams
are decoded fully and checked against the demuxed timelines.
"""
import argparse
import array
import bisect
import json
import math
import statistics
import subprocess
import sys
from operator import mul
from pathlib import Path


def probe(path, stream, entries):
    return json.loads(subprocess.check_output([
        "ffprobe", "-v", "error", "-select_streams", stream, "-show_entries",
        "stream=duration,sample_rate,start_time,codec_name,width,height:" + entries, "-of", "json", str(path)]))


def decode(path, *args):
    return subprocess.check_output([
        "ffmpeg", "-nostdin", "-v", "error", "-xerror", "-threads", "2",
        "-filter_threads", "1", "-i", str(path), *args, "-"])


def timestamps(items):
    pts = [round(1000 * float(row["pts_time"]), 3) for row in items]
    if not pts or any(a >= b for a, b in zip(pts, pts[1:])):
        raise ValueError("Missing or non-monotonic presentation timestamps")
    return pts


def packets(info):
    rows = info["packets"]
    pts = timestamps(rows)
    if any(float(a["dts_time"]) >= float(b["dts_time"]) for a, b in zip(rows, rows[1:])):
        raise ValueError("Non-monotonic decoding timestamps")
    return pts


def video(path, fullscreen):
    # No B frames in the direct capture pipeline. Require one decoded image
    # per ordered packet. Never infer VFR presentation times from a nominal FPS.
    info = probe(path, "v:0", "packet=pts_time,dts_time")
    pts = packets(info)
    origin = "(iw-64)/2:(ih-48)/2" if fullscreen else "iw-352:156"
    pixels = decode(path, "-map", "0:v:0", "-vf", f"crop=64:48:{origin},scale=8:6,format=gray",
                    "-fps_mode", "passthrough", "-enc_time_base:v", "demux", "-f", "rawvideo")
    if len(pixels) != 48 * len(pts):
        raise ValueError("Video decode and packet counts disagree")
    luma = [sum(pixels[i:i+48]) / 48 for i in range(0, len(pixels), 48)]
    # A flash already active at the cut has no observable onset.
    flashes = [i for i in range(1, len(pts)) if luma[i-1] < 60 and luma[i] > 200]
    return pts, flashes, info["streams"][0]


def tones(samples, rate):
    # One DFT bin over ten full cycles. Reject broadband sounds, quiet
    # quantization noise and hits too short/long for a 100 ms pulse.
    n = rate // 100
    phase = [2 * math.pi * 1000 * i / rate for i in range(n)]
    sine, cosine = list(map(math.sin, phase)), list(map(math.cos, phase))
    start = None
    for i in range(0, len(samples) - n + 1, n):
        window = samples[i:i+n]
        energy = sum(x*x for x in window)
        hit = False
        if energy > n * 4**2:
            real = sum(map(mul, cosine, window))
            imag = sum(map(mul, sine, window))
            hit = 2 * (real**2 + imag**2) > 0.5 * n * energy
        if hit and start is None:
            start = i
        if not hit and start is not None:
            if start and 6*n <= i-start <= 14*n:
                yield start
            start = None


def coherent_tones(samples, rate):
    """Matched 100 ms bursts for loopback mixed with other desktop audio.

    At 1 kHz each 10 ms block spans ten cycles. An uninterrupted marker
    has the same complex phase across all ten blocks. Require a local peak,
    consistent phase and much weaker projections on BOTH sides of the burst.
    No flash positions or knowledge of the pairing result enter this test.
    """
    n = rate // 100
    phase = [2 * math.pi * 1000 * i / rate for i in range(n)]
    sine, cosine = list(map(math.sin, phase)), list(map(math.cos, phase))
    bins = []
    for i in range(0, len(samples)-n+1, n):
        w = samples[i:i+n]
        bins.append(complex(sum(map(mul, cosine, w)), sum(map(mul, sine, w))) * 2 / n)
    peaks = []
    for i in range(5, len(bins)-14):
        window = bins[i:i+10]
        amplitude = abs(sum(window)) / 10
        if amplitude < 8 or amplitude**2 < .7 * sum(abs(x)**2 for x in window) / 10:
            continue
        if max(abs(sum(bins[i-5:i])), abs(sum(bins[i+10:i+15]))) / 5 > amplitude / 3:
            continue
        if peaks and i - peaks[-1][0] < 15:
            if peaks[-1][1] >= amplitude:
                continue
            peaks.pop()
        peaks.append((i, amplitude))
    return [i*n for i, _ in peaks]


def audio(path, coherent=False):
    info = probe(path, "a:0", "packet=pts_time,dts_time")
    packets(info)
    frames = probe(path, "a:0", "frame=pts_time,nb_samples")["frames"]
    pts = timestamps(frames)
    rate = int(info["streams"][0]["sample_rate"])
    samples = array.array("h")
    samples.frombytes(decode(path, "-map", "0:a:0", "-ac", "1", "-f", "s16le"))
    if sys.byteorder == "big":
        samples.byteswap()
    starts = [0]
    for frame in frames:
        starts.append(starts[-1] + int(frame["nb_samples"]))
    if starts[-1] != len(samples):
        raise ValueError("Audio decode and frame sample counts disagree")
    # Account for non-zero starts and discontinuities in the AAC timeline.
    beeps = []
    for onset in (coherent_tones if coherent else tones)(samples, rate):
        index = bisect.bisect_right(starts, onset) - 1
        beeps.append(round(pts[index] + 1000 * (onset - starts[index]) / rate, 3))
    return beeps, round(1024000 / rate, 3), info["streams"][0]


def report(pts, flashes, duration, beeps):
    # Require reciprocal uniqueness. A missing marker never shifts later pairs.
    possible = [(i, t) for i in flashes for t in beeps if abs(pts[i]-t) < 2000]
    pairs = []
    for i, t in possible:
        if sum(j == i or b == t for j, b in possible) == 1:
            pairs.append(dict(video=pts[i], audio=t, offset=round(t-pts[i], 3),
                              preceding_frame=round(pts[i]-pts[i-1], 3)))
    thirds = [[], [], []]
    for p in pairs:
        thirds[min(2, int(3 * (p["video"]-pts[0]) / duration))].append(p["offset"])
    medians = [round(statistics.median(values), 3) if values else None for values in thirds]
    gaps = [[a, b] for a, b in zip(pts, pts[1:]) if round(b-a, 3) > 50]
    # A missing flash AND tone leaves neither track with an unpaired onset.
    # Retain holes in the 5 s grid so endpoint drift alone cannot hide them.
    holes = [[a["video"], b["video"]] for a, b in zip(pairs, pairs[1:])
             if b["video"] - a["video"] > 7500]
    return dict(duration=duration, pairs=pairs, thirds_median=medians,
                span=round(pairs[-1]["video"]-pairs[0]["video"], 3) if pairs else 0,
                last_minus_first=round(pairs[-1]["offset"]-pairs[0]["offset"], 3)
                if len(pairs) > 1 else None,
                unpaired_video=[pts[i] for i in flashes if not any(p["video"] == pts[i] for p in pairs)],
                unpaired_audio=[t for t in beeps if not any(p["audio"] == t for p in pairs)],
                marker_holes=holes, video_gaps_over_50=gaps)


def self_test():
    rate = 48000
    silence = [0] * 480

    def signal(freq):
        return [int(100 * math.sin(2 * math.pi * freq * i / rate)) for i in range(4800)]

    pcm = silence + signal(1000) + silence + signal(1500) + silence
    assert list(tones(pcm, rate)) == [480]
    mixed = [x + 3*y for x, y in zip(signal(1000), signal(1500))]
    assert coherent_tones(silence*10 + mixed + silence*10, rate) == [4800]
    assert not coherent_tones(signal(1000)*5, rate)
    assert not coherent_tones(silence*10 + signal(1500) + silence*10, rate)
    result = report([0, 20, 200, 220, 5200, 10200, 15200], [2, 4, 5, 6],
                    16000, [250, 10190, 10220, 15210])
    assert result["thirds_median"] == [50, None, 10]
    assert result["last_minus_first"] == -40 and result["span"] == 15000
    assert result["unpaired_audio"] == [10190, 10220]
    assert result["unpaired_video"] == [5200, 10200]
    assert result["video_gaps_over_50"][0] == [20, 200]
    assert result["marker_holes"] == [[200, 15200]]
    print("Marker self-test passed")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--fullscreen", action="store_true")
    parser.add_argument("--coherent", action="store_true", help="Check phase across the full 100 ms tone")
    parser.add_argument("--self-test", action="store_true")
    parser.add_argument("paths", nargs="*", type=Path)
    args = parser.parse_args()
    if args.self_test:
        return self_test()
    paths = [p for arg in args.paths for p in (sorted(arg.glob("*.mp4")) if arg.is_dir() else [arg])]
    if not paths:
        parser.error("Provide at least one clip")
    incomplete = False
    for path in paths:
        beeps, aac, sound = audio(path, args.coherent)
        pts, flashes, picture = video(path, args.fullscreen)
        duration = 1000 * float(picture["duration"])
        start = 1000 * (float(picture["start_time"]) - float(sound["start_time"]))
        end = start + duration - 1000 * float(sound["duration"])
        gaps = sorted(b-a for a, b in zip(pts, pts[1:]))
        distribution = {str(p): round(gaps[math.ceil(p * len(gaps)/100)-1], 3)
                        for p in (50, 95, 99, 99.9, 100)} if gaps else {}
        result = report(pts, flashes, round(duration, 3), beeps)
        print(json.dumps(dict(path=str(path), coherent=args.coherent, aac_packet=aac, video_track=picture, audio_track=sound,
                              start_ms=round(start, 3), end_ms=round(end, 3), frames=len(pts),
                              pts_delta_ms=distribution, **result)), flush=True)
        incomplete |= None in result["thirds_median"]
    return int(incomplete)


if __name__ == "__main__":
    sys.exit(main())
