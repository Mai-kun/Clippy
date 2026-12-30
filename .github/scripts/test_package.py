"""Regression cases for release metadata and payload checks."""

import io
import runpy
import tarfile
import tempfile
import unittest
from pathlib import Path
from types import SimpleNamespace


verify = runpy.run_path(str(Path(__file__).with_name("verify-package.py")))


class PackageTests(unittest.TestCase):
    def test_project_installer_and_updater_agree(self):
        verify["release_version"]()

    def test_extra_missing_or_duplicate_files_fail(self):
        expected = verify["WINDOWS"]
        for names in [list(expected) + ["config.json"], list(expected - {"clippy_nvenc.dll"}),
                      list(expected) + ["Clippy.exe"]]:
            with self.assertRaises(ValueError):
                verify["manifest"](names, expected)

    def test_wrong_machine_or_build_commit_fails(self):
        version = "1.2.3+" + "a" * 40
        header = b"MZ".ljust(60, b"\0") + (64).to_bytes(4, "little") + b"PE\0\0"
        resource = f"ProductVersion\0{version}\0".encode("utf-16le")
        verify["check_pe"]("Clippy.exe", header + b"\x64\x86" + resource, version)
        with self.assertRaisesRegex(ValueError, "AMD64"):
            verify["check_pe"]("Clippy.exe", header + b"\x4c\x01" + resource, version)
        with self.assertRaisesRegex(ValueError, "ProductVersion"):
            verify["check_pe"]("Clippy.exe", header + b"\x64\x86" + resource, version[:-1] + "b")

    def test_same_names_but_different_bridge_fails(self):
        with tempfile.TemporaryDirectory() as tmp:
            folder = Path(tmp)
            files = {name: b"expected" for name in verify["WINDOWS"]}
            for name, data in files.items():
                (folder / name).write_bytes(data)
            (folder / "clippy_nvenc.dll").write_bytes(b"other")
            with self.assertRaisesRegex(ValueError, "clippy_nvenc.dll"):
                verify["compare_windows"](folder, files)

    def test_linux_scripts_require_execute_bits_and_lf(self):
        with tempfile.TemporaryDirectory() as tmp:
            args = SimpleNamespace(assets=Path(tmp), publish=None)
            for mode, crlf, error in [(0o644, False, "executable"), (0o755, True, "LF")]:
                with tarfile.open(args.assets / verify["TAR"], "w:gz") as archive:
                    for name in verify["LINUX"]:
                        entry = tarfile.TarInfo(name)
                        entry.mode = mode if name == "install.sh" else 0o755
                        data = b"fixture"
                        if name in verify["SCRIPTS"]:
                            data = (verify["ROOT"] / "installer/linux" / name).read_bytes()
                            if crlf:
                                data = data.replace(b"\n", b"\r\n")
                        entry.size = len(data)
                        archive.addfile(entry, io.BytesIO(data))
                with self.assertRaisesRegex(ValueError, error):
                    verify["linux"](args)


if __name__ == "__main__":
    unittest.main()
