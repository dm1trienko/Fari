#!/usr/bin/env python3
"""Check artifacts. Installer and Win32 exercises are restricted to disposable GitHub runners."""
from __future__ import annotations

import argparse
import hashlib
import json
import os
from pathlib import Path
import posixpath
import re
import subprocess
import tempfile
import time
import zipfile

from Bundle import VERSION, APP, RESOURCES, ROOT, sha256


def require(ok, message):
    if not ok:
        raise RuntimeError(message)


def artifacts(root: Path):
    prefix = "Fari-" + VERSION + "-"
    names = {prefix + kind for kind in ("Setup-x64.exe", "Windows-x64.zip", "Windows-source.zip", "DeviceCheck-x64.zip")}
    manifest = (root / "SHA256.txt").read_text(encoding="utf-8").splitlines()
    require(len(manifest) == len(names), "Missing checksums")
    for line in manifest:
        digest, name = line.split("  ", 1)
        require(name in names and sha256(root / name) == digest, f"Unexpected artifact or hash: {name}")
        names.remove(name)
        if name.endswith(".zip"):
            with zipfile.ZipFile(root / name) as package:
                require(package.testzip() is None, "Damaged ZIP")
                files = set(package.namelist())
                require(len(package.namelist()) == len({file.casefold() for file in files}), "Duplicate name")
                for file in files:
                    path = Path(file)
                    require(not path.is_absolute() and not path.drive and not path.root and "\\" not in file
                            and ".." not in path.parts and ":" not in file, "Unsafe ZIP path")
                if name.endswith("Windows-x64.zip"):
                    require(all("Fari/" + entry in files for entry in APP + RESOURCES), "Incomplete portable build")
                    for guide in (p for p in files if p.endswith(".md")):
                        for item in re.findall(r"\]\(([^)]+)\)", package.read(guide).decode("utf-8")):
                            if item.startswith(("http:", "https:", "#", "fari:")):
                                continue
                            path = posixpath.join(posixpath.dirname(guide), item.split("#", 1)[0])
                            require(posixpath.normpath(path) in files, f"Missing file in {guide}: {item}")
                    require(not any(f.endswith((".pdb", ".cs", ".wav", ".key", ".pfx", ".sqlite")) for f in files),
                            "Unexpected content in portable distribution")
                if name.endswith("Windows-source.zip"):
                    require(all("Fari-source/" + entry in files for entry in
                                ("Windows/Fari.csproj", "Windows/Tests/Fari.Tests.lock.json",
                                 ".github/workflows/windows.yml", "Windows/Packaging/Installer.nsi",
                                 "vendor/tinyasr/src/lib.rs", "Runtime/giga_worker.py")), "Incomplete sources")
                    require(any(f.startswith("Fari-source/vendor/ffmpeg/ffmpeg-") for f in files), "Missing FFmpeg")
                    require(not any(f.endswith((".dll", ".exe", ".pdb", ".pfx", ".wav", ".sqlite", ".key"))
                                    for f in files), "Unexpected content in source archive")
        print("Verified", name)
    return root / (prefix + "Setup-x64.exe"), root / (prefix + "Windows-x64.zip")


def check_packages(location: Path, portable: Path):
    with zipfile.ZipFile(portable) as package:
        for name in package.namelist():
            require(sha256(location / name[len("Fari/"):]) == hashlib.sha256(package.read(name)).hexdigest(),
                    "Installer contents differ: " + name)


def check_cli(cli):
    def call(*args, stdin=None):
        output = subprocess.run([str(cli), *args], input=stdin, check=True, stdout=subprocess.PIPE,
                                text=True, encoding="utf-8", timeout=60)
        return output.stdout.strip()

    require(call("--version").endswith(VERSION), "Wrong CLI version")
    models = json.loads(call("list-models"))["models"]
    require([m["id"] for m in models if m["installed"]] == ["tiny"], "Missing offline model")
    requests = [
        {"id": 1, "method": "initialize", "params": {"protocolVersion": "2025-06-18", "capabilities": {},
                                                       "clientInfo": {"name": "setup-check", "version": VERSION}}},
        {"method": "notifications/initialized"},
        {"id": 2, "method": "tools/list", "params": {}},
    ]
    feed = "".join(json.dumps(dict(j, jsonrpc="2.0")) + "\n" for j in requests)
    replies = [json.loads(row) for row in call("--mcp", "--no-history", stdin=feed).splitlines()]
    tools = {item["name"] for item in replies[-1]["result"]["tools"]}
    require({"list_models", "transcribe_file", "list_recordings"} <= tools, "MCP tools are missing")
    print("CLI and MCP passed")


def runner_test(setup: Path, portable: Path) -> None:
    require(os.name == "nt" and os.environ.get("GITHUB_ACTIONS") == "true"
            and os.environ.get("RUNNER_ENVIRONMENT") == "github-hosted",
            "Use a fresh GitHub-hosted Windows runner only.")
    import winreg
    base = Path(os.environ["LOCALAPPDATA"])
    location = base / "Programs/Fari"
    data = base / "Fari"
    require(not location.exists() and not data.exists(), "Existing installation or user data found, stopping")
    key = r"Software\Microsoft\Windows\CurrentVersion\Uninstall\Fari"

    def run(*cmd):
        subprocess.run(cmd, check=True, timeout=240)

    with tempfile.TemporaryDirectory() as work:
        with zipfile.ZipFile(portable) as package:
            package.extractall(work)
        check_cli(Path(work) / "Fari/Fari.Cli.exe")
    run(setup, "/S")
    check_packages(location, portable)
    with winreg.OpenKey(winreg.HKEY_CURRENT_USER, key) as entry:
        require(winreg.QueryValueEx(entry, "DisplayVersion")[0] == VERSION, "Bad installed version")
    check_cli(location / "Fari.Cli.exe")
    run(location / "Fari.exe", "--smoke-test")
    data.mkdir(exist_ok=True)
    sentinel = data / "retained.txt"
    sentinel.write_bytes(b"synthetic")
    run(setup, "/S")
    check_packages(location, portable)
    require(sentinel.read_bytes() == b"synthetic", "Upgrade removed user data")
    run(location / "Uninstall.exe", "/S")
    # NSIS removes its original uninstaller before the copied worker finishes
    # retiring the other components. Await the entire isolated install directory.
    until = time.monotonic() + 120
    while location.exists() and time.monotonic() < until:
        time.sleep(0.25)
    require(not location.exists(), "The isolated installation was not fully removed")
    require(sentinel.read_bytes() == b"synthetic", "Uninstall removed user data")
    try:
        winreg.OpenKey(winreg.HKEY_CURRENT_USER, key).Close()
    except FileNotFoundError:
        pass
    else:
        raise RuntimeError("Uninstall registry entry survived")
    print("Windows install, startup, upgrade, uninstall and data preservation passed")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", type=Path, default=ROOT / ("dist/windows-" + VERSION))
    parser.add_argument("--runner-test", action="store_true", help="disposable GitHub-hosted runner only")
    args = parser.parse_args()
    pair = artifacts(args.output.resolve())
    if args.runner_test:
        runner_test(*pair)


if __name__ == "__main__":
    main()
