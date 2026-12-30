from pathlib import Path
import unittest
from unittest.mock import patch

import selftests


class StrictGateTests(unittest.TestCase):
    log = "[ OK ] first\n[ OK ] second\nRING SELFTEST: OK (passed=2, failed=0, skipped=0)\n"

    def test_more_checks_are_allowed(self):
        self.assertEqual(selftests.check("ring", 1, 0, self.log), 2)

    def test_zero_exit_is_insufficient(self):
        for log in ("", "[SKIP] missing tool\n" + self.log, "[FAIL] broken\n" + self.log,
                    self.log.replace("RING", "CARD"), self.log.replace("passed=2", "passed=3"),
                    self.log.replace("skipped=0", "skipped=1"), self.log + self.log):
            with self.subTest(log=log), self.assertRaises(SystemExit):
                selftests.check("ring", 2, 0, log)

    def test_short_suite_or_bad_exit_fails(self):
        for minimum, status in [(3, 0), (2, 1)]:
            with self.subTest(minimum=minimum), self.assertRaises(SystemExit):
                selftests.check("ring", minimum, status, self.log)

    @patch.dict("os.environ", {}, clear=True)
    def test_missing_strict_flag_fails_before_launch(self):
        with self.assertRaisesRegex(SystemExit, "CLIPPY_REQUIRE_ALL_TESTS"):
            selftests.main(None)

    @patch.dict("os.environ", CLIPPY_REQUIRE_ALL_TESTS="1")
    @patch.object(selftests.sys, "platform", "linux")
    @patch.object(selftests, "stage")
    @patch.object(selftests.subprocess, "run")
    def test_linux_executable_and_spool_have_distinct_paths(self, run, stage):
        def launch(command, **kwargs):
            if "env" in kwargs:
                root = Path(kwargs["env"]["TMPDIR"])
                self.assertNotEqual(command[0], root / "Clippy")
                raise StopIteration

        run.side_effect = launch
        with self.assertRaises(StopIteration):
            selftests.main(None)
