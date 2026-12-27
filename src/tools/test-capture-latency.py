"""Synthetic trace tests. No Windows, native bridge or capture device required."""
from io import BytesIO
from pathlib import Path
import runpy
from struct import pack
import unittest


analyze = runpy.run_path(str(Path(__file__).with_name("capture-latency.py")))["analyze"]


def event(kind, tid, start, end, a=0, b=0, c=0, d=0):
    return pack("<ii6q", kind, tid, start, end, a, b, c, d)


HEADER = event(0, 1, 1000, 1000, 1000, 0, 1)
FOOTER = event(-1, 1, 2000, 2000)


class Latency(unittest.TestCase):
    def test_owner_across_cutoff_and_post_storage_gap(self):
        trace = BytesIO(HEADER +
            event(24, 2, 1060, 1060) +
            event(15, 2, 1050, 1070, 100000, 1) +
            event(18, 8, 1180, 1181, 0, 180) +
            event(2, 3, 1071, 1230, 1071) +
            event(12, 4, 1231, 1232, 1200 * 10000) +
            event(13, 4, 1232, 1232, 1) +
            event(20, 4, 1233, 1260, 1259, 2, 23, 100) +
            event(21, 4, 1233, 1260, 0, 1, 0, 0) +
            event(22, 4, 1233, 1260, 0, 1) +
            event(24, 4, 1261, 1261) +
            event(2, 5, 1262, 1262) +  # missed TryEnter is not a wait
            event(11, 8, 1211, 1289, 100, 1) +
            event(8, 4, 1265, 1291, 1290, 1) +
            event(10, 8, 1210, 1290, 1210, 1) +  # published after waiter
            event(9, 6, 1265, 1290, 1265, 2) +  # separate Hybrid gate
            event(18, 8, 1290, 1291, 1, 180) +
            event(15, 4, 1233, 1320, 250000, 2, 1) +
            event(1, 4, 1120, 1321, 1230) +
            event(24, 4, 1369, 1369) +
            event(15, 4, 1350, 1370, 250000, 2, 1) + FOOTER)
        summary, gaps, waits = analyze(trace, .2)
        self.assertEqual(len(gaps), 1)  # exactly 50 ms excluded
        self.assertTrue(gaps[0]["pre_window"])
        self.assertEqual(summary["gap_ms"]["gt_ms"][250], 0)
        self.assertEqual(summary["gap_ms"]["gt_ms"][100], 1)
        self.assertEqual(summary["gap_ms"]["per_min"][50], 75)
        self.assertEqual(summary["gap_ms"]["p999"], 250)
        self.assertEqual(summary["native_gap_ms"]["max"], 201)
        self.assertEqual(summary["locks"]["Repeat"]["busy"], 1)
        self.assertEqual(summary["busy_during"], {"Wgc": 1})
        self.assertEqual(summary["outputs_by_lock"], {"Wgc": 1})
        self.assertEqual(summary["locks"]["Repeat"]["wait_ms"]["n"], 1)
        self.assertEqual(summary["locks"]["Wgc"]["hold_ms"]["max"], 91)
        self.assertEqual([(w["operation"], w["owner"], w["overlap_ms"]) for w in waits],
                         [("Wgc", "Repeat", 110), ("VideoPush", "Snapshot", 25)])
        for field, expected in dict(output="Wgc", tid=4, source_age_ms=32, input="admitted",
                                    gc_ms=15, gen1=1, lock_ms=23, lock_cycles=100, attempts=1,
                                    after_native_ms=59, sync_wait_ms=110, copy_ms=78, max_fetch_hold_ms=1,
                                    export="180s/Slice", repeat_busy=1).items():
            self.assertEqual(gaps[0][field], expected, field)

    def test_quiet_input_and_intentional_skip(self):
        trace = BytesIO(HEADER + event(15, 1, 1001, 1002) +
                        event(13, 1, 1031, 1031, 0) + event(15, 1, 1070, 1080) +
                        event(15, 1, 1700, 1710) + FOOTER)
        summary, gaps, waits = analyze(trace, 0)
        self.assertEqual(summary["counts"]["skipped"], 1)
        self.assertEqual([g["input"] for g in gaps], ["limiter_skip", "no_callback_observed"])
        self.assertFalse(waits)

    def test_slow_fetch_and_disposal_before_a_limiter_skip(self):
        trace = BytesIO(HEADER + event(15, 1, 1001, 1002) +
                        event(12, 1, 1010, 1111) + event(13, 1, 1111, 1111, 0) +
                        event(12, 1, 1112, 1113) + event(13, 1, 1113, 1113, 1) +
                        event(15, 1, 1114, 1118) + FOOTER)
        summary, gaps, _ = analyze(trace, 0)
        self.assertEqual(summary["stage_ms"]["FetchAndHoldFrame"]["max"], 101)
        self.assertEqual(gaps[0]["max_fetch_hold_ms"], 101)
        self.assertEqual(gaps[0]["skipped"], 1)

    def test_invalid_or_lost(self):
        for data in (HEADER + FOOTER[:-1], HEADER, HEADER + event(1, 3, 1100, 1111, 999) + FOOTER):
            with self.assertRaises(ValueError):
                analyze(BytesIO(data), 0)
        result, _, _ = analyze(BytesIO(HEADER + event(-1, 1, 2000, 2000, 123)), 0)
        self.assertEqual(result["lost"], 123)


if __name__ == "__main__":
    unittest.main()
