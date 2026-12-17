#!/usr/bin/env python3
"""Locked Windows x64 build. Run from a checkout or unpacked source distribution."""
from __future__ import annotations

import argparse
import os
from pathlib import Path
import subprocess

WINDOWS = Path(__file__).resolve().parents[1]
ROOT = WINDOWS.parent
WORK = ROOT / ".build/win"
TESTS = "Tests/Fari.Tests.csproj"
DEVICE = "Tests/DeviceCheck/DeviceCheck.csproj"


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--resources", default=WORK / "resources", type=Path)
    parser.add_argument("--output", default=WORK / "release", type=Path)
    parser.add_argument("--test", action="store_true", help="run the x64 integration suite on Windows")
    args = parser.parse_args()
    output = args.output.resolve()
    output.mkdir(parents=True, exist_ok=True)
    env = dict(os.environ, DOTNET_NOLOGO="1", DOTNET_CLI_TELEMETRY_OPTOUT="1")
    if args.test and os.name != "nt":
        parser.error("--test requires a Windows runner. See Windows/TESTING.md for cross-platform tests.")

    def invoke(*cmd) -> None:
        print("+", *cmd, flush=True)
        subprocess.run(cmd, cwd=WINDOWS, env=env, check=True)

    invoke("dotnet", "--version")
    for project in (TESTS, DEVICE):
        invoke("dotnet", "restore", project, "--locked-mode")
    invoke("dotnet", "build", TESTS, "-c", "Release", "--no-restore", "-warnaserror")
    publish = [
        "-c", "Release", "--no-restore", "-p:RuntimeIdentifier=win-x64",
        "--self-contained", "true", "-p:PublishSingleFile=true", "-p:DebugType=None",
        "-p:DebugSymbols=false", "-warnaserror",
    ]
    for project, directory in ((TESTS, "tests"), (DEVICE, "device"), ("Fari.csproj", "desktop"),
                               ("Cli/Fari.Cli.csproj", "desktop")):
        invoke("dotnet", "publish", project, *publish, "-o", str(output / directory))
    if args.test:
        env["FARI_SPEECH_DIR"] = str(args.resources.resolve(strict=True))
        for key, path in (("FARI_SNAPSHOTS", "shell"), ("FARI_STUDIO_SNAPSHOTS", "studio"),
                          ("FARI_FILE_SNAPSHOTS", "files")):
            env[key] = str(output / "screens" / path)
        invoke(str(output / "device/Fari.DeviceCheck.exe"), "--self-test")
        invoke(str(output / "tests/Fari.Tests.exe"))


if __name__ == "__main__":
    main()
