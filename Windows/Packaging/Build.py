#!/usr/bin/env python3
"""Locked Windows build (set FARI_ARCH=x86 for 32-bit Windows). Run from a checkout or unpacked source distribution."""
from __future__ import annotations

import argparse
import os
from pathlib import Path
import re
import subprocess

from Target import RID, validate_executable

WINDOWS = Path(__file__).resolve().parents[1]
ROOT = WINDOWS.parent
WORK = ROOT / ".build/win"
TESTS = "Tests/Fari.Tests.csproj"
DEVICE = "Tests/DeviceCheck/DeviceCheck.csproj"


def archived_revision() -> str | None:
    # A checkout gets this metadata from the SDK. Source distributions need
    # the same commit suffix on AssemblyInformationalVersion without .git.
    path = ROOT / "SOURCE_REVISION"
    if (ROOT / ".git").exists() or not path.exists():
        return None
    if path.is_symlink() or not path.is_file() or path.stat().st_size > 42:
        raise ValueError("Invalid SOURCE_REVISION")
    revision = path.read_text(encoding="ascii").strip()
    if not re.fullmatch(r"[a-f0-9]{40}", revision):
        raise ValueError("Invalid SOURCE_REVISION")
    return revision


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--resources", default=WORK / "resources", type=Path)
    parser.add_argument("--output", default=WORK / "release", type=Path)
    modes = parser.add_mutually_exclusive_group()
    modes.add_argument("--audio", action="store_true", help="publish the WASAPI and speech checks for the target")
    modes.add_argument("--test", action="store_true", help="run the target integration suite on Windows")
    parser.add_argument("--isolated", action="store_true", help="use a disposable tree and the caller's pinned SDK directory")
    args = parser.parse_args()
    output = args.output.resolve()
    output.mkdir(parents=True, exist_ok=True)
    env = dict(os.environ, DOTNET_NOLOGO="1", DOTNET_CLI_TELEMETRY_OPTOUT="1", AVALONIA_TELEMETRY_OPTOUT="1")
    if revision := archived_revision():
        env["SourceRevisionId"] = revision
    launch = WINDOWS
    if args.isolated:
        # A background SDK or package helper can inherit the working directory
        # even with build servers disabled. Start it outside the disposable
        # tree. Only the SDK selector is taken from the launch directory.
        launch = Path.cwd()
        if (launch / "global.json").read_bytes() != (WINDOWS / "global.json").read_bytes():
            parser.error("The SDK selector must match the source archive")
        env["MSBUILDDISABLENODEREUSE"] = "1"
    if args.test and os.name != "nt":
        parser.error("--test requires a Windows runner. See Windows/TESTING.md for cross-platform tests.")

    def invoke(*cmd) -> None:
        if args.isolated and cmd[:2] in (("dotnet", "restore"), ("dotnet", "build"), ("dotnet", "publish")):
            cmd = (*cmd[:2], str(WINDOWS / cmd[2]), *cmd[3:], "--disable-build-servers")
        print("+", *cmd, flush=True)
        subprocess.run(cmd, cwd=launch, env=env, check=True)

    invoke("dotnet", "--version")
    for project in (TESTS, DEVICE):
        invoke("dotnet", "restore", project, "--locked-mode")
    invoke("dotnet", "build", TESTS, "-c", "Release", "--no-restore", "-warnaserror")
    publish = [
        "-c", "Release", "--no-restore", f"-p:RuntimeIdentifier={RID}",
        "--self-contained", "true", "-p:PublishSingleFile=true", "-p:DebugType=None",
        "-p:DebugSymbols=false", "-warnaserror",
    ]
    projects = [(TESTS, "tests"), (DEVICE, "device")]
    if args.audio:
        quality = "Tests/SpeechQuality/SpeechQuality.csproj"
        invoke("dotnet", "restore", quality)
        projects.append((quality, "quality"))
    else:
        projects.extend([("Fari.csproj", "desktop"), ("Cli/Fari.Cli.csproj", "desktop")])
    for project, directory in projects:
        invoke("dotnet", "publish", project, *publish, "-o", str(output / directory))
    for directory in dict.fromkeys(folder for _, folder in projects):
        for binary in (output / directory).iterdir():
            if binary.suffix.lower() in {".dll", ".exe"}:
                validate_executable(binary)
    if args.test:
        env["FARI_SPEECH_DIR"] = str(args.resources.resolve(strict=True))
        for key, path in (("FARI_SNAPSHOTS", "shell"), ("FARI_STUDIO_SNAPSHOTS", "studio"),
                          ("FARI_FILE_SNAPSHOTS", "files")):
            env[key] = str(output / "screens" / path)
        invoke(str(output / "device/Fari.DeviceCheck.exe"), "--self-test")
        invoke(str(output / "tests/Fari.Tests.exe"))


if __name__ == "__main__":
    main()
