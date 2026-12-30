"""Verify Clippy release assets without executing or extracting their contents."""

import argparse
import gzip
import hashlib
import re
import stat
import subprocess
import tarfile
import xml.etree.ElementTree as ET
import zipfile
from pathlib import Path


ROOT = Path(__file__).resolve().parents[2]
SETUP = "Clippy-Setup.exe"
ZIP = "Clippy-win-x64.zip"
TAR = "Clippy-linux-x64.tar.gz"
APP_ID = "AppId={{7C4B1D2E-9F3A-4A5B-8C6D-1E2F3A4B5C6D}"
COMMON = {"LICENSE", "THIRD-PARTY-NOTICES.md", "config.example.json"}
NOTICES = "THIRD-PARTY-NOTICES-DOTNET.txt"
WINDOWS = COMMON | {NOTICES, "Clippy.exe", "clippy_nvenc.dll"}
SCRIPTS = {"install.sh", "uninstall.sh"}
LINUX = COMMON | SCRIPTS | {NOTICES, "Clippy", "libclippy_linux.so"}


def require(ok, message):
    if not ok:
        raise ValueError(message)


def release_version():
    version = ET.parse(ROOT / "src/Clippy.csproj").findtext("./PropertyGroup/Version")
    require(version and re.fullmatch(r"\d+\.\d+\.\d+", version), "Invalid project version")
    updater = (ROOT / "src/Services/UpdateService.cs").read_text(encoding="utf-8")
    for key, value in {"CurrentVersion": "v" + version, "AssetSetup": SETUP,
                       "AssetPortable": ZIP, "AssetLinux": TAR}.items():
        require(f'const string {key} = "{value}";' in updater, f"Updater mismatch for {key}")
    installer = (ROOT / "installer/clippy.iss").read_text(encoding="utf-8")
    require(APP_ID in installer.splitlines(), "Installer AppId changed")
    require(f'#define PublishVersion "{version}"' in installer, "Installer version mismatch")
    return version


def manifest(names, expected):
    require(sorted(names) == sorted(expected), f"Wrong file list or duplicate entries: {names}")


def check_pe(name, data, version=None):
    offset = int.from_bytes(data[60:64], "little")
    require(data.startswith(b"MZ") and data[offset:offset+4] == b"PE\0\0", f"Invalid PE: {name}")
    # The Inno installer itself can be 32-bit even when the payload is x64.
    if name != SETUP:
        require(data[offset+4:offset+6] == b"\x64\x86", f"Expected AMD64 PE: {name}")
    if version:
        # Inno pads the ProductVersion string with spaces in the version resource.
        field = ("ProductVersion\0" + version).encode("utf-16le")
        require(re.search(re.escape(field) + rb"(?: \x00)*\x00\x00", data),
                f"Expected ProductVersion {version} in {name}")


def compare_windows(folder, files):
    manifest([p.name for p in folder.iterdir()], WINDOWS)
    for name, data in files.items():
        require((folder / name).read_bytes() == data, f"ZIP differs from {folder / name}")


def windows(args, version, commit):
    check_pe(SETUP, (args.assets / SETUP).read_bytes(), version)
    with zipfile.ZipFile(args.assets / ZIP) as archive:
        manifest(archive.namelist(), WINDOWS)
        for info in archive.infolist():
            require(not stat.S_ISLNK(info.external_attr >> 16), f"ZIP link: {info.filename}")
        files = {name: archive.read(name) for name in WINDOWS}  # Also checks CRCs.
    check_pe("Clippy.exe", files["Clippy.exe"], f"{version}+{commit}")
    check_pe("clippy_nvenc.dll", files["clippy_nvenc.dll"])
    if args.publish:
        compare_windows(args.publish, files)
    if args.extracted:
        script = (args.extracted / "install_script.iss").read_bytes().splitlines()
        require(APP_ID.encode() in script and f"AppVersion={version}".encode() in script,
                "Extracted installer AppId or version mismatch")
        compare_windows(args.extracted / "{app}", files)
    return files


def linux(args):
    files = {}
    with gzip.open(args.assets / TAR) as stream, tarfile.open(fileobj=stream, mode="r:") as archive:
        for member in archive:
            if member.isdir() and member.name == ".":
                continue
            name = member.name.removeprefix("./")
            require(member.isfile() and name in LINUX and name not in files,
                    f"Unexpected tar entry: {member.name}")
            if name in SCRIPTS or name in {"Clippy", "libclippy_linux.so"}:
                require(member.mode & 0o111 == 0o111, f"Missing executable mode: {name}")
            files[name] = archive.extractfile(member).read()
        stream.read()  # Read through the gzip trailer to validate its checksum.
    manifest(list(files), LINUX)
    for name in SCRIPTS:
        require(b"\r" not in files[name] and files[name] == (ROOT / "installer/linux" / name).read_bytes(),
                f"Expected LF script from checkout: {name}")
    for name in ("Clippy", "libclippy_linux.so"):
        data = files[name]
        require(data.startswith(b"\x7fELF\x02\x01") and data[18:20] == b"\x3e\0",
                f"Expected x86-64 ELF: {name}")
    if args.publish:
        for name in LINUX - SCRIPTS:
            require(files[name] == (args.publish / name).read_bytes(), f"Tar differs from publish: {name}")
    return files


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("platform", choices=("windows", "linux"))
    parser.add_argument("assets", type=Path, help="directory containing release assets")
    parser.add_argument("--publish", type=Path, help="compare packaged bytes to the publish directory")
    parser.add_argument("--extracted", type=Path, help="also check a Windows installer unpacked by innounp")
    parser.add_argument("--commit", help="expected full Windows build commit (default HEAD)")
    args = parser.parse_args()
    version = release_version()
    if args.platform == "windows":
        commit = args.commit or subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=ROOT, text=True).strip()
        require(re.fullmatch("[a-f0-9]{40}", commit), "Expected full commit SHA")
        files, binary, assets = windows(args, version, commit), "Clippy.exe", (SETUP, ZIP)
    else:
        if args.extracted or args.commit:
            parser.error("--extracted and --commit only apply to Windows")
        files, binary, assets = linux(args), "Clippy", (TAR,)
    require(("v" + version).encode("utf-16le") in files[binary], f"Missing updater version in {binary}")
    require(files[NOTICES], "Missing .NET notices")
    for name in COMMON:
        require(files[name].replace(b"\r\n", b"\n") == (ROOT / name).read_bytes().replace(b"\r\n", b"\n"),
                f"Package differs from checkout: {name}")
    print(f"Verified {args.platform} v{version}, {len(files)} payload files")
    for name in assets:
        print(f"{hashlib.sha256((args.assets / name).read_bytes()).hexdigest()}  {name}")


if __name__ == "__main__":
    main()
