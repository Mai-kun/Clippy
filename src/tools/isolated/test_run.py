"""No desktop, recorder, installer or Sandbox needed."""
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest.mock import patch
import xml.etree.ElementTree as ET

import run


class Isolation(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.payload = self.root / "a & b"
        self.payload.mkdir()
        self.report = {}
        self.calls = []

    def cli(self, *args, **kwargs):
        self.calls.append(args)
        match args[0]:
            case "list":
                return {"WindowsSandboxEnvironments": []}
            case "start":
                return {"Id": args[2]}
            case "exec":
                if args[4] == "ExistingLogin":
                    raise RuntimeError("no login")
                run.save(self.root / "guest/result.json", dict(complete=True, failed=["test"], unsupported=[]))
                return {"ExitCode": 0}
            case "stop":
                return {}
        self.fail(args)

    def test_only_owned_mappings(self):
        xml = ET.fromstring(run.config(self.payload, self.root / "guest"))
        folders = xml.findall(".//MappedFolder")
        self.assertEqual([(n.findtext("HostFolder"), n.findtext("ReadOnly")) for n in folders],
                         [(str(self.payload), "true"), (str(self.root / "guest"), "false")])
        self.assertEqual(xml.findtext("Networking"), "Disable")
        self.assertEqual(xml.findtext("ClipboardRedirection"), "Disable")
        self.assertIsNone(xml.find("LogonCommand"))

    def test_busy_or_unrecognized_inventory(self):
        for result in [{"WindowsSandboxEnvironments": [{"Id": "foreign"}]}, {}]:
            with patch.object(run, "wsb", return_value=result) as cli:
                with self.assertRaises(RuntimeError):
                    run.sandbox(self.payload, self.root, self.report, 1)
                cli.assert_called_once_with("list")

    def test_failure_retains_results_and_stops_only_own_id(self):
        with patch.object(run, "wsb", self.cli):
            self.assertEqual(run.sandbox(self.payload, self.root, self.report, 1), 1)
        self.assertEqual(self.calls[-1], ("stop", "--id", self.report["sandboxId"]))
        self.assertTrue((self.root / "guest/result.json").exists())
        self.assertEqual([a[0] for a in self.calls], ["list", "start", "exec", "exec", "stop"])

    def test_timeout_during_start_or_execution(self):
        for phase in ["start", "exec"]:
            def timeout(*args, **kwargs):
                if args[0] == phase:
                    raise subprocess.TimeoutExpired(phase, 1)
                return self.cli(*args, **kwargs)

            dest = self.root / phase
            dest.mkdir()
            with patch.object(run, "wsb", timeout), self.assertRaises(subprocess.TimeoutExpired):
                run.sandbox(self.payload, dest, self.report, 1)
            self.assertEqual(self.calls[-1], ("stop", "--id", self.report["sandboxId"]))

    def test_logic_has_no_desktop_flags(self):
        self.assertEqual(set(run.LOGIC), {"parsers", "ring", "mp4", "audio-timeline", "card", "config", "windows"})

    def test_guest_payload_excludes_user_files(self):
        source = self.root / "build"
        source.mkdir()
        for name in ("Clippy.exe", "config.example.json", "clippy_nvenc.dll",
                     "config.json", "secret.txt", "clip.mp4", "extra.dll"):
            (source / name).touch()
        copied = run.stage(source, self.payload, True, None)
        self.assertIn("guest.ps1", copied)
        self.assertFalse({"config.json", "secret.txt", "clip.mp4", "extra.dll"} & copied.keys())

    def test_upgrade_requires_two_distinct_installers_in_guest(self):
        baseline = self.root / "old.exe"
        upgrade = self.root / "new.exe"
        baseline.write_bytes(b"old")
        for guest, old in [(True, None), (True, baseline), (False, baseline)]:
            with self.assertRaises(ValueError):
                run.stage(self.root, self.payload, guest, old, upgrade)
        for name in ("Clippy.exe", "config.example.json", "clippy_nvenc.dll"):
            (self.root / name).touch()
        upgrade.write_bytes(b"old")
        with self.assertRaisesRegex(ValueError, "distinct installers"):
            run.stage(self.root, self.payload, True, baseline, upgrade)
        upgrade.write_bytes(b"candidate")
        with self.assertRaises(ValueError):
            run.stage(self.root, self.payload, False, baseline, upgrade)
        copied = run.stage(self.root, self.payload, True, baseline, upgrade)
        self.assertNotEqual(copied["setup.exe"], copied["upgrade.exe"])
        self.assertFalse(any(name.startswith("mp4-selftest-") for name in copied))

    def test_upgrade_requests_only_installer_probe_and_still_cleans_up(self):
        self.report["inputs"] = {"setup.exe": "old", "upgrade.exe": "new"}
        with patch.object(run, "wsb", self.cli):
            self.assertEqual(run.sandbox(self.payload, self.root, self.report, 1), 1)
        self.assertTrue(self.calls[-2][-1].endswith("guest.ps1 -UpgradeOnly"))
        self.assertEqual(self.calls[-1], ("stop", "--id", self.report["sandboxId"]))

    def test_cleanup_failure_is_visible(self):
        def stop_failed(*args, **kwargs):
            if args[0] == "stop":
                raise RuntimeError("stop failed")
            return self.cli(*args, **kwargs)

        with patch.object(run, "wsb", stop_failed), self.assertRaisesRegex(RuntimeError, "stop failed"):
            run.sandbox(self.payload, self.root, self.report, 1)
        self.assertEqual(self.report["cleanup"], "unconfirmed")

    def test_desktop_tools_require_opt_in(self):
        for name in ("flash-window", "beep-loop", "av-run", "benchmark-clippy", "run-latency"):
            script = (run.HERE.parent / (name + ".ps1")).read_text(encoding="utf-8-sig")
            self.assertIn("if (!$ApprovedDedicatedDesktop) { throw", script, name)
        for name in ("test-capture-output.py", "latency-source.cs.txt"):
            self.assertIn("--approved-dedicated-desktop", (run.HERE.parent / name).read_text(encoding="utf-8"))


if __name__ == "__main__":
    unittest.main()
