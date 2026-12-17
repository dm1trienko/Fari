#!/usr/bin/env python3
"""Stage Fari, compile Setup and produce checked source, portable and diagnostic archives."""
from __future__ import annotations

import argparse
import hashlib
import os
from pathlib import Path
import re
import shutil
import stat
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ET
import zipfile

from Build import archived_revision
from Installer import sha256
from Target import ARCH, RID, validate_executable

HERE = Path(__file__).resolve().parent
WINDOWS = HERE.parent
ROOT = WINDOWS.parent
WORK = ROOT / ".build/win"
VERSION = ET.parse(WINDOWS / "Directory.Build.props").findtext(".//Version")
SHARED = [
    ".gitattributes",
    "LICENSE", "scripts/ffmpeg-source.conf", "scripts/tinyasr-files.sha1", "scripts/giga-manifest.json",
    "Runtime/giga_worker.py", ".github/workflows/windows.yml", "licenses/Sherpa-Diarization-NOTICE.txt",
    "licenses/Silero-VAD-MIT.txt", "licenses/GigaAM-MIT.txt", "licenses/Rust-stdlib-COPYRIGHT.html",
]
# The library exchange test can be run on a Mac from a source archive made
# from a full checkout. A Windows-only CI staging tree has no Swift targets.
INTEROP = ["Sources/FariMCP/main.swift"] + [
    "Sources/TinyDictation/Recorder" + suffix + ".swift" for suffix in
    ("Models", "Tree", "Store", "Writer", "WriterClock", "WriterWAV", "OutputDSP", "Media", "MediaIntegrity")
]
RESOURCES = [
    "Media/ffmpeg.exe", "Media/ffprobe.exe", "tinyasr.dll",
    "Speech/silero_vad.onnx", "Speech/en-ru-uk.tzf",
    "licenses/FFmpeg-LGPL-2.1.txt", "licenses/FFmpeg-NOTICE.txt",
    "licenses/LLVM.txt", "licenses/MinGW-w64-COPYING.txt", "licenses/Rust-stdlib-COPYRIGHT.html",
    "licenses/Silero-VAD-MIT.txt", "licenses/TinyASR-GPL-3.0.txt", "licenses/TinyASR-NOTICE.txt",
    "licenses/TinyASR-README.md",
]
X64_RESOURCES = [
    "tinyasr-avx2.dll", "Speech/TinyGiga-runtime.json", "Speech/giga_worker.py",
    "Speech/giga-manifest.json", "licenses/GigaAM-MIT.txt",
]
if ARCH == "x64":
    RESOURCES += X64_RESOURCES
APP = ["Fari.exe", "Fari.Cli.exe", "av_libglesv2.dll", "libHarfBuzzSharp.dll", "libSkiaSharp.dll"]
EXCLUDE = {"obj", "bin", "local", "TestResults", "__pycache__", "node_modules"}
ALLOWED = {".cs", ".csproj", ".md", ".swift", ".props", ".sh", ".py", ".ps1", ".nsi"}
EXTRA = {
    "App/app.manifest", "App/Fari.ico", "Packaging/TinyGiga-runtime.json", "global.json",
    "Tests/SpeechQuality/samples.json", "Tests/SpeechQuality/switches.json",
}


def regular(path: Path) -> None:
    meta = path.lstat()
    if (not stat.S_ISREG(meta.st_mode) or path.is_symlink() or meta.st_size == 0
            or getattr(meta, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT):
        raise ValueError(f"Expected a non-empty regular file: {path}")


def copy(path: Path, dest: Path) -> None:
    regular(path)
    dest.parent.mkdir(parents=True, exist_ok=True)
    if path.suffix in {".sh", ".conf"}:
        # A Git for Windows checkout may use CRLF. Source ZIPs must remain
        # usable by the Bash media build on Linux and macOS.
        dest.write_bytes(path.read_bytes().replace(b"\r\n", b"\n"))
    else:
        shutil.copyfile(path, dest)


def windows_sources():
    for path in sorted(WINDOWS.rglob("*")):
        relative = path.relative_to(WINDOWS)
        if any(part in EXCLUDE or part.startswith(".") for part in relative.parts):
            continue
        if path.is_symlink():
            raise ValueError(f"Unexpected link in source tree: {path}")
        if path.is_dir():
            continue
        if (path.suffix in ALLOWED or relative.as_posix() in EXTRA or path.name.endswith(".lock.json")
                or (path.parent == HERE / "Notices" and path.suffix == ".txt")
                or (relative.parts[0] == "docs" and path.suffix == ".png")):
            yield path
        elif path.suffix not in {".user", ".log", ".pyc"}:
            raise ValueError(f"Unexpected file in Windows source tree: {relative}")


def copy_sources(dest: Path, shared=False) -> None:
    if dest == ROOT or WINDOWS in dest.parents or dest == WINDOWS:
        raise ValueError("Choose a separate staging directory")
    for path in windows_sources():
        copy(path, dest / path.relative_to(ROOT))
    if shared:
        for relative in SHARED:
            copy(ROOT / relative, dest / relative)


def write_source_revision(dest: Path) -> None:
    revision = archived_revision()
    if (ROOT / ".git").exists() and shutil.which("git"):
        changed = subprocess.check_output(
            ["git", "status", "--porcelain", "--", "Windows", *SHARED], cwd=ROOT)
        if not changed:
            revision = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=ROOT, text=True).strip()
    if revision:
        (dest / "SOURCE_REVISION").write_bytes((revision + "\n").encode("ascii"))


def vendor_sources(args, dest: Path) -> None:
    index = (ROOT / "scripts/tinyasr-files.sha1").read_text(encoding="utf-8")
    for line in index.splitlines():
        checksum, relative = line.split()
        if Path(relative).is_absolute() or ".." in Path(relative).parts:
            raise ValueError("Invalid vendor path")
        src = args.tiny_source / relative
        target = dest / "vendor/tinyasr" / relative
        copy(src, target)
        data = target.read_bytes()
        if hashlib.sha1(f"blob {len(data)}\0".encode() + data).hexdigest() != checksum:
            raise ValueError(f"Unexpected TinyASR source: {relative}")
    config = (ROOT / "scripts/ffmpeg-source.conf").read_text(encoding="utf-8")
    values = dict(line.split("=", 1) for line in config.splitlines() if "=" in line)
    archive = "ffmpeg-" + values["FFMPEG_VERSION"] + ".tar.xz"
    target = dest / "vendor/ffmpeg" / archive
    copy(args.media_source / archive, target)
    if sha256(target) != values["FFMPEG_SHA256"]:
        raise ValueError("Unexpected FFmpeg archive")


def dependencies(runtime: Path, dest: Path) -> None:
    for label in ("LICENSE.TXT", "THIRD-PARTY-NOTICES.TXT"):
        copy(runtime / label, dest / "licenses/DotNet" / label)
    copy(ROOT / "LICENSE", dest / "LICENSE.txt")
    for notice in (HERE / "Notices").glob("*.txt"):
        target = dest / "licenses/Notices" / notice.name
        copy(notice, target)
        if ARCH == "x86" and notice.name in {"NOTICE.txt", "SOURCES.txt"}:
            target.write_bytes(target.read_bytes().replace(b"Windows x64", b"Windows x86")
                               .replace(b"Runtime.win-x64", b"Runtime.win-x86"))
    regular(dest / "licenses/Notices/NOTICE.txt")


def stage_apps(args, main: Path, device: Path) -> None:
    xml = ET.parse(WINDOWS / "App/app.manifest")
    if xml.find("{urn:schemas-microsoft-com:asm.v1}assemblyIdentity").attrib["version"] != VERSION + ".0":
        raise ValueError("Outdated app manifest version")
    for name in APP:
        copy(args.release / "desktop" / name, main / name)
    for name in RESOURCES:
        copy(args.resources / name, main / name)
    # Keep the upstream license reference usable with the descriptive
    # filename in this package. The vendor source tree stays byte-for-byte.
    upstream = main / "licenses/TinyASR-README.md"
    upstream.write_bytes(upstream.read_bytes().replace(b"](LICENSE)", b"](TinyASR-GPL-3.0.txt)"))
    for label in ("README.md", "TESTING.md", "BUILD.md"):
        copy(WINDOWS / label, main / label)
    for label in ("record", "source-check", "graph", "history"):
        copy(WINDOWS / f"docs/{label}.png", main / f"docs/{label}.png")
    copy(WINDOWS / "Cli/README.md", main / "Cli/README.md")
    copy(WINDOWS / "Tests/DeviceCheck/README.md", device / "README.md")
    copy(args.release / "device/Fari.DeviceCheck.exe", device / "Fari.DeviceCheck.exe")
    for name in (main, device):
        dependencies(args.runtime, name)
        for file in name.rglob("*"):
            if file.suffix.lower() in {".dll", ".exe"}:
                validate_executable(file)
    if ARCH == "x86":
        return
    notice = "licenses/Sherpa-Diarization-NOTICE.txt"
    text = (ROOT / notice).read_text(encoding="utf-8").replace("SpeakerDiarization.swift", "SpeakerService.cs")
    (main / notice).write_bytes(text.encode("utf-8"))


def archive(folder: Path, out: Path) -> None:
    seen = set()
    with zipfile.ZipFile(out, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=7) as package:
        # Path's native sort order differs between Windows and Unix.
        for path in sorted(folder.rglob("*"), key=lambda p: p.relative_to(folder).as_posix()):
            if path.is_dir():
                continue
            regular(path)
            name = path.relative_to(folder.parent).as_posix()
            if name.casefold() in seen:
                raise ValueError(f"Duplicate path: {name}")
            seen.add(name.casefold())
            entry = zipfile.ZipInfo(name)
            entry.create_system = 3
            mode = 0o755 if path.suffix in (".sh", ".exe") else 0o644
            entry.external_attr = (stat.S_IFREG | mode) << 16
            entry.compress_type = zipfile.ZIP_STORED if path.suffix in (".gz", ".xz", ".png") else zipfile.ZIP_DEFLATED
            with package.open(entry, "w") as stream, path.open("rb") as source:
                shutil.copyfileobj(source, stream, length=1048576)
    with zipfile.ZipFile(out) as package:
        if len(package.namelist()) != len(seen) or package.testzip() is not None:
            raise ValueError(f"Archive verification failed: {out.name}")
    print(f"Verified {out.name} · {len(seen)} files", flush=True)


def make(args) -> None:
    out = args.output.resolve()
    out.mkdir(parents=True, exist_ok=True)
    if out == WINDOWS or WINDOWS in out.parents or not re.fullmatch(r"\d+\.\d+\.\d+", VERSION):
        raise ValueError("Check the output directory and application version.")
    with tempfile.TemporaryDirectory(prefix="stage-", dir=out) as temp:
        base = Path(temp)
        main, device, source = base / "Fari", base / "Fari-DeviceCheck", base / "Fari-source"
        copy_sources(source, shared=True)
        write_source_revision(source)
        if (ROOT / "Sources/TinyDictation/RecorderModels.swift").is_file():
            for relative in INTEROP:
                copy(ROOT / relative, source / relative)
        vendor_sources(args, source)
        stage_apps(args, main, device)
        artifacts = []
        prefix = "Fari-" + VERSION + "-"
        for contents, suffix in ((main, f"Windows-{ARCH}.zip"), (device, f"DeviceCheck-{ARCH}.zip"),
                                 (source, "Windows-source.zip")):
            target = base / (prefix + suffix)
            archive(contents, target)
            artifacts.append(target)
        installer = base / (prefix + f"Setup-{ARCH}.exe")
        command = [sys.executable, str(HERE / "Installer.py"), "--input", str(main),
                   "--output", str(installer), "--version", VERSION]
        if args.makensis:
            command.extend(["--makensis", str(args.makensis.resolve())])
        subprocess.run(command, check=True)
        artifacts.append(installer)
        hashes = base / "SHA256.txt"
        hashes.write_bytes("".join(f"{sha256(f)}  {f.name}\n" for f in artifacts).encode())
        for file in artifacts + [hashes]:
            os.replace(file, out / file.name)
        print(f"Ready: {out}")


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--resources", type=Path, default=WORK / "resources")
    parser.add_argument("--release", type=Path, default=WORK / "release")
    parser.add_argument("--tiny-source", type=Path, default=WORK / "source/vendor/tinyasr")
    parser.add_argument("--media-source", type=Path, default=WORK / "media")
    cache = Path(os.environ.get("NUGET_PACKAGES", Path.home() / ".nuget/packages"))
    parser.add_argument("--runtime", type=Path, default=cache / f"microsoft.netcore.app.runtime.{RID}/10.0.16")
    parser.add_argument("--output", type=Path, default=ROOT / ("dist/windows-" + VERSION))
    parser.add_argument("--makensis", type=Path)
    parser.add_argument("--copy-windows-source", type=Path, help="copy only Windows sources for a unified source archive")
    parser.add_argument("--copy-build-source", type=Path, help="stage the Windows build inputs without vendor downloads")
    args = parser.parse_args()
    if args.copy_windows_source:
        copy_sources(args.copy_windows_source.resolve())
    elif args.copy_build_source:
        copy_sources(args.copy_build_source.resolve(), shared=True)
    else:
        make(args)


if __name__ == "__main__":
    main()
