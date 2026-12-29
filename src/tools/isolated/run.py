"""Windows developer tests. Never connects a desktop or adopts a running sandbox."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import time
import uuid
import xml.etree.ElementTree as ET

HERE = Path(__file__).resolve().parent
SRC = HERE.parents[1]
LOGIC = ("parsers", "ring", "mp4", "audio-timeline", "card", "config", "windows")


def save(path, data):
    path.write_text(json.dumps(data, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")


def invoke(command, timeout=90, **kwargs):
    return subprocess.run(command, stdin=subprocess.DEVNULL, timeout=timeout,
                          creationflags=subprocess.CREATE_NO_WINDOW, **kwargs)


def audit():
    return json.loads(invoke(["pwsh.exe", "-NoProfile", "-NonInteractive", "-File", HERE / "audit.ps1"],
                             capture_output=True, check=True).stdout)


def stage(folder, dest, sandbox, installer, upgrade_installer=None):
    if upgrade_installer and not (sandbox and installer and installer.is_file() and upgrade_installer.is_file()):
        raise ValueError("Upgrade rehearsal requires Sandbox and two existing installers")
    files = [folder / "Clippy.exe", folder / "config.example.json"]
    managed = (folder / "Clippy.dll").exists()
    if managed:
        if sandbox:
            raise ValueError("Sandbox needs a win-x64 Native AOT publish")
        files.extend(folder.glob("*.dll"))
        files += [folder / "Clippy.deps.json", folder / "Clippy.runtimeconfig.json"]
    elif sandbox:
        files += [folder / "clippy_nvenc.dll"]
    if not upgrade_installer:
        files.extend((SRC / "Tests").glob("mp4-selftest-*"))
    for file in files:
        shutil.copyfile(file, dest / file.name)
    if sandbox:
        shutil.copyfile(HERE / "guest.ps1", dest / "guest.ps1")
        if installer:
            shutil.copyfile(installer, dest / "setup.exe")
        if upgrade_installer:
            shutil.copyfile(upgrade_installer, dest / "upgrade.exe")
    hashes = {f.name: hashlib.sha256(f.read_bytes()).hexdigest() for f in dest.iterdir()}
    if upgrade_installer and hashes["setup.exe"] == hashes["upgrade.exe"]:
        raise ValueError("Upgrade rehearsal requires distinct installers")
    return hashes


def logic(payload, run, report, timeout):
    temp = payload / "temp"
    temp.mkdir()
    tests = report["tests"] = {}
    for test in LOGIC:
        log = run / (test + ".log")
        with log.open("wb") as stream:
            result = invoke([payload / "Clippy.exe", "--test-" + test], timeout,
                            env=dict(os.environ, TEMP=str(temp), TMP=str(temp)), cwd=payload,
                            stdout=stream, stderr=subprocess.STDOUT)
        output = log.read_text(encoding="utf-8", errors="replace")
        tests[test] = dict(exit=result.returncode, skips=[line for line in output.splitlines() if "[SKIP]" in line])
        if result.returncode:
            print(output, flush=True)
        print(test, tests[test], flush=True)
    return 1 if any(t["exit"] for t in tests.values()) else 0


def config(payload, guest):
    root = ET.parse(HERE / "sandbox.wsb")
    for node, folder in zip(root.findall(".//HostFolder"), [payload, guest], strict=True):
        node.text = str(folder)
    return ET.tostring(root.getroot(), encoding="unicode")


def wsb(*args, timeout=90):
    p = invoke(["wsb.exe", *args, "--raw"], timeout, capture_output=True)
    if p.returncode:
        raise RuntimeError((p.stderr or p.stdout).decode(errors="replace").strip() or f"wsb {args[0]} failed")
    return json.loads(p.stdout or b"{}")


def sandbox(payload, run, report, timeout):
    if wsb("list").get("WindowsSandboxEnvironments") != []:
        raise RuntimeError("Sandbox busy or unknown inventory. Refusing to attach.")
    guest = run / "guest"
    guest.mkdir()
    xml = config(payload, guest)
    (run / "settings.wsb").write_text(xml, encoding="utf-8")
    # Preallocate a unique ID so even a timed-out start can be cleaned up.
    owner = report["sandboxId"] = str(uuid.uuid4())
    save(run / "report.json", report)
    try:
        if wsb("start", "--id", owner, "--config", xml).get("Id") != owner:
            raise RuntimeError("Unexpected Sandbox ID")
        command = ["exec", "--id", owner, "--run-as"]
        try:
            wsb(*command, "ExistingLogin", "--command", "cmd.exe /d /c exit 0")
            report["interactive"] = True
        except RuntimeError as error:
            report["interactive"] = False
            report["loginError"] = str(error)
        mode = "ExistingLogin" if report["interactive"] else "System"
        script = r"powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File C:\ClippyInput\guest.ps1"
        if "upgrade.exe" in report.get("inputs", {}):
            script += " -UpgradeOnly"
        deadline = time.monotonic() + timeout
        result = wsb(*command, mode, "--command", script, timeout=timeout)
        if result.get("ExitCode") not in (0, None):
            raise RuntimeError(f"Guest script failed: {result}")
        marker = guest / "result.json"
        while not marker.exists():
            if time.monotonic() >= deadline:
                raise TimeoutError("Guest result missing")
            time.sleep(.25)
        results = json.loads(marker.read_text(encoding="utf-8-sig"))
        report["guest"] = results
        if results.get("complete") is not True or results.get("failed"):
            return 1
        return 2 if results["unsupported"] else 0
    finally:
        report["cleanup"] = "unconfirmed"
        wsb("stop", "--id", owner)
        report["cleanup"] = "stopped"


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("suite", choices=["audit", "logic", "sandbox", "hardware"])
    parser.add_argument("--bin", type=Path, help="trusted local build output")
    parser.add_argument("--installer", type=Path, help="optional trusted Inno installer, Sandbox only")
    parser.add_argument("--upgrade-installer", type=Path,
                        help="only rehearse a silent upgrade from --installer to this trusted Inno build")
    parser.add_argument("--timeout", type=int, default=300)
    args = parser.parse_args()
    if args.timeout <= 0 or (args.suite in ("logic", "sandbox") and not args.bin):
        parser.error("Use a positive timeout and provide --bin for logic/sandbox")
    if args.upgrade_installer and (args.suite != "sandbox" or not args.installer):
        parser.error("--upgrade-installer requires sandbox with --installer")
    run = SRC.parent / "artifacts" / "isolated" / uuid.uuid4().hex
    run.mkdir(parents=True)
    print(run, flush=True)
    report = dict(suite=args.suite, exit=1)
    try:
        if args.suite == "hardware":
            report["blocked"] = "Requires separate approval and an isolated physical test machine"
            report["exit"] = 2
        elif args.suite == "audit":
            report["host"] = audit()
            report["exit"] = 0
        else:
            guest = args.suite == "sandbox"
            if guest:
                report["before"] = host = audit()
                if not host["wsb"] or not host["sandboxFeature"]:
                    report["blocked"] = "Windows Sandbox feature or wsb CLI missing"
                    report["exit"] = 2
            if "blocked" not in report:
                with tempfile.TemporaryDirectory(dir=run) as staging:
                    payload = Path(staging)
                    report["inputs"] = stage(args.bin.resolve(), payload, guest, args.installer, args.upgrade_installer)
                    runner = sandbox if guest else logic
                    report["exit"] = runner(payload, run, report, args.timeout)
    except Exception as error:
        report.update(exit=1, error=str(error))
    finally:
        if "before" in report:
            try:
                report["after"] = audit()
                if report["before"] != report["after"]:
                    report.update(exit=1, error="Host inventory changed during test")
            except Exception as error:
                report.update(exit=1, auditError=str(error))
        save(run / "report.json", report)
        print(json.dumps(report, indent=2))
    return report["exit"]


if __name__ == "__main__":
    sys.exit(main())
