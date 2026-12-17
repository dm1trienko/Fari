#!/usr/bin/env python3
"""Check artifacts. Installer and Win32 exercises are restricted to disposable GitHub runners."""
from __future__ import annotations

import argparse
from contextlib import contextmanager
import hashlib
import json
import os
from pathlib import Path
import posixpath
import re
import subprocess
import sys
import tempfile
import time
import wave
import zipfile

from Bundle import VERSION, APP, RESOURCES, ROOT, SHARED, X64_RESOURCES, sha256
from Target import ARCH, validate_pe


def require(ok, message):
    if not ok:
        raise RuntimeError(message)


def artifacts(root: Path):
    prefix = "Fari-" + VERSION + "-"
    names = {prefix + kind for kind in (f"Setup-{ARCH}.exe", f"Windows-{ARCH}.zip", "Windows-source.zip", f"DeviceCheck-{ARCH}.zip")}
    manifest = (root / "SHA256.txt").read_text(encoding="utf-8").splitlines()
    require(len(manifest) == len(names), "Missing checksums")
    for line in manifest:
        digest, name = line.split("  ", 1)
        require(name in names and sha256(root / name) == digest, f"Unexpected artifact or hash: {name}")
        names.remove(name)
        if name.endswith(".exe"):
            # NSIS bootstrap is a 32-bit executable for both editions.
            with (root / name).open("rb") as stream:
                validate_pe(stream, name, "x86")
        if name.endswith(".zip"):
            with zipfile.ZipFile(root / name) as package:
                require(package.testzip() is None, "Damaged ZIP")
                files = set(package.namelist())
                require(len(package.namelist()) == len({file.casefold() for file in files}), "Duplicate name")
                for file in files:
                    path = Path(file)
                    require(not path.is_absolute() and not path.drive and not path.root and "\\" not in file
                            and ".." not in path.parts and ":" not in file, "Unsafe ZIP path")
                    if file.lower().endswith((".exe", ".dll")):
                        with package.open(file) as stream:
                            validate_pe(stream, file)
                if name.endswith(f"DeviceCheck-{ARCH}.zip"):
                    require("Fari-DeviceCheck/Fari.DeviceCheck.exe" in files, "Missing diagnostics")
                if name.endswith(f"Windows-{ARCH}.zip"):
                    if ARCH == "x86":
                        require(not any("Fari/" + item in files for item in X64_RESOURCES),
                                "x64 model resources leaked into x86")
                        require({file for file in files if file.startswith("Fari/Speech/")} ==
                                {"Fari/Speech/en-ru-uk.tzf", "Fari/Speech/silero_vad.onnx"},
                                "Expected only offline tinyASR assets on x86")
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
    return root / (prefix + f"Setup-{ARCH}.exe"), root / (prefix + f"Windows-{ARCH}.zip")


def check_source_archive(archive: Path, unpack: Path | None = None):
    """Verify every project source against the committed Git blob, even on a CRLF checkout."""
    entries = subprocess.check_output(
        ["git", "ls-tree", "-r", "-z", "HEAD", "--", "Windows", *SHARED], cwd=ROOT)
    expected = {}
    for row in entries.rstrip(b"\0").split(b"\0"):
        meta, name = row.split(b"\t", 1)
        expected[name.decode("utf-8")] = meta.split()[-1].decode("ascii")
    require(set(SHARED) <= expected.keys(), "Missing shared build inputs in Git")
    with zipfile.ZipFile(archive) as source:
        commit = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=ROOT).strip() + b"\n"
        require(source.read("Fari-source/SOURCE_REVISION") == commit, "Source revision differs from Git")
        # Only materialize verified project inputs, never arbitrary archive
        # entries or additional MSBuild targets next to the projects.
        if unpack:
            (unpack / "SOURCE_REVISION").write_bytes(commit)
        for path, digest in expected.items():
            contents = source.read("Fari-source/" + path)
            actual = hashlib.sha1(f"blob {len(contents)}\0".encode() + contents).hexdigest()
            require(actual == digest, "Source archive differs from Git: " + path)
            if unpack:
                target = unpack / path
                target.parent.mkdir(parents=True, exist_ok=True)
                target.write_bytes(contents)
        require(all(name.removeprefix("Fari-source/") in expected for name in source.namelist()
                    if name.startswith("Fari-source/Windows/")), "Untracked Windows source in package")
    print(f"PASS {len(expected)} packaged project files match their Git blobs", flush=True)


@contextmanager
def temporary_build_tree():
    # Windows releases transient PE and current-directory handles
    # asynchronously. Only retry known, temporary sharing errors; a real
    # cleanup failure still fails CI. Never stop unrelated build servers.
    work = tempfile.TemporaryDirectory(prefix="Fari-")
    try:
        yield Path(work.name)
    finally:
        deadline = time.monotonic() + 15
        while True:
            try:
                work.cleanup()
                break
            except OSError as error:
                if getattr(error, "winerror", None) not in {5, 32, 145} or time.monotonic() >= deadline:
                    raise
                time.sleep(0.25)


def check_rebuild(root: Path):
    """Rebuild the .NET payload without a checkout and compare the shipped PE files."""
    prefix = "Fari-" + VERSION + "-"
    with temporary_build_tree() as work:
        src = work / "Сборка Fari"
        src.mkdir()
        check_source_archive(root / (prefix + "Windows-source.zip"), src)
        env = os.environ.copy()
        env.pop("SourceRevisionId", None)
        # Keep every tool's inherited working directory outside the temporary
        # tree. The script, absolute project paths and release output all live
        # under src. Build.py verifies the launch directory's SDK pin.
        subprocess.run([sys.executable, "-B", str(src / "Windows/Packaging/Build.py"), "--isolated"],
                       env=env, cwd=ROOT / "Windows", check=True)
        release = src / ".build/win/release"
        count = 0
        for suffix, directory, folder in (("Windows", "desktop", "Fari"), ("DeviceCheck", "device", "Fari-DeviceCheck")):
            with zipfile.ZipFile(root / (prefix + suffix + f"-{ARCH}.zip")) as package:
                for file in sorted((release / directory).iterdir()):
                    if file.suffix.lower() not in {".exe", ".dll"}:
                        continue
                    expected = hashlib.sha256(package.read(folder + "/" + file.name)).hexdigest()
                    require(sha256(file) == expected, "Source rebuild differs: " + file.name)
                    count += 1
        require(count == 6, "Expected the desktop, CLI, diagnostics and three native dependencies")
        print(f"PASS {count} identical application files rebuilt from the source ZIP without Git", flush=True)
    print("PASS temporary source tree released and removed")


def check_packages(location: Path, portable: Path):
    with zipfile.ZipFile(portable) as package:
        for name in package.namelist():
            require(sha256(location / name[len("Fari/"):]) == hashlib.sha256(package.read(name)).hexdigest(),
                    "Installer contents differ: " + name)


def check_cli(cli, recording: Path, voice: Path):
    def call(*args, stdin=None):
        output = subprocess.run([str(cli), *args], input=stdin, check=True, stdout=subprocess.PIPE,
                                text=True, encoding="utf-8", timeout=60)
        return output.stdout.strip()

    require(call("--version").endswith(VERSION), "Wrong CLI version")
    models = json.loads(call("list-models"))["models"]
    require([m["id"] for m in models if m["installed"]] == ["tiny"], "Missing offline model")
    if ARCH == "x86":
        require([m["id"] for m in models] == ["tiny"] and models[0]["selected"], "Unexpected x86 model selection")
        help_text = call("--help")
        require("--speakers" not in help_text and "giga" not in help_text.lower(), "x64 options in x86 CLI help")
        for option in (["--model", "giga"], ["--model", "gigaam-multilingual-v2"], ["--speakers"]):
            failure = subprocess.run([cli, "transcribe", recording, *option, "--no-history"],
                                     capture_output=True, timeout=15)
            require(failure.returncode == 2 and not failure.stdout, "Unsupported x86 option accepted")
        print("PASS x86 tinyASR-only CLI, unsupported options rejected before processing", flush=True)
    digest = sha256(recording)
    requests = [
        {"id": 1, "method": "initialize", "params": {"protocolVersion": "2025-06-18", "capabilities": {},
                                                       "clientInfo": {"name": "setup-check", "version": VERSION}}},
        {"method": "notifications/initialized"},
        {"id": 2, "method": "tools/list", "params": {}},
        {"id": 3, "method": "tools/call",
         "params": {"name": "transcribe_file", "arguments": {"path": str(recording), "model": "tiny"}}},
    ]
    feed = "".join(json.dumps(dict(j, jsonrpc="2.0")) + "\n" for j in requests)
    replies = [json.loads(row) for row in call("--mcp", "--no-history", stdin=feed).splitlines()]
    results = {reply["id"]: reply["result"] for reply in replies}
    tools = {item["name"] for item in results[2]["tools"]}
    require({"list_models", "transcribe_file", "list_recordings"} <= tools, "MCP tools are missing")
    mcp = results[3]["structuredContent"]
    require(not results[3].get("isError") and mcp["model"] == "tiny" and len(mcp["text"].split()) >= 3,
            "The shipped MCP server did not transcribe the fixture")
    with wave.open(str(recording), "rb") as wav:
        duration = wav.getnframes() / wav.getframerate()
    result = json.loads(call("transcribe", str(recording), "--model", "tiny", "--no-history"))
    require(result["model"] == "tiny" and len(result["text"].split()) >= 3 and result["phrases"],
            "The shipped CLI did not recognize the synthetic fixture")
    require(result["text"] == mcp["text"], "The shipped CLI and MCP disagreed about the same input")
    require(all(0 <= p["start"] <= p["end"] <= duration + 0.001 for p in result["phrases"]),
            "A phrase is outside the input recording")
    require(sha256(recording) == digest, "Transcription modified the input")
    print("CLI, MCP, synthetic speech from a Unicode path and timestamps passed", flush=True)

    # A WAV alone does not exercise the bundled demuxer and Opus decoder.
    # Test the actual program in both the ZIP and the installed directory.
    digest = sha256(voice)
    with wave.open(str(ROOT / ".build/win/russian.wav"), "rb") as wav:
        duration = wav.getnframes() / wav.getframerate()
    result = json.loads(call("transcribe", str(voice), "--model", "tiny", "--language", "ru",
                             "--output", "json", "--no-history"))
    words = result["text"].lower()
    markers = ("планиру", "поезд", "билет", "покупа", "завтра")
    require(result["model"] == "tiny" and all(word in words for word in markers),
            "The shipped CLI lost the control words in a compressed voice message")
    phrases = result["phrases"]
    require(phrases and all(p["text"].strip() and 0 <= p["start"] < p["end"] <= duration + .01 for p in phrases),
            "Invalid timestamps for a compressed voice message")
    require(sha256(voice) == digest, "Transcription modified the Ogg Opus input")
    print("PASS Ogg Opus voice message, tinyASR 5/5, JSON timestamps and unchanged input", flush=True)


def directory_hashes(root: Path):
    return {p.relative_to(root).as_posix(): sha256(p) for p in root.rglob("*") if p.is_file()}


def check_rollback(setup: Path, location: Path, registration, sentinel: Path) -> None:
    # Called only by runner_test after proving that we own this fresh install.
    import ctypes
    before = directory_hashes(location)
    entry = registration()

    def rejected(label, expected=7):
        error = subprocess.run([setup, "/S"], timeout=240, check=False).returncode
        require(error == expected, f"{label}: expected {expected}, received {error}")
        require(entry == registration() and sentinel.read_bytes() == b"synthetic",
                f"{label}: changed the previous registration or user data")

    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel.CreateMutexW.argtypes = [ctypes.c_void_p, ctypes.c_int, ctypes.c_wchar_p]
    kernel.CreateMutexW.restype = ctypes.c_void_p
    kernel.CloseHandle.argtypes = [ctypes.c_void_p]
    mutex = kernel.CreateMutexW(None, False, r"Local\Fari.Desktop.Instance")
    require(mutex, "Could not create the instance mutex")
    try:
        require(ctypes.get_last_error() != 183, "Another application instance is still running")
        rejected("Existing instance", 5)
    finally:
        kernel.CloseHandle(mutex)
    require(directory_hashes(location) == before, "Setup touched files while the app was active")
    print("PASS installer refusal while the application mutex is held", flush=True)

    # An open file near the end of the manifest denies FILE_SHARE_DELETE. The
    # older files already moved by the installer must all be put back.
    with (location / "tinyasr.dll").open("rb"):
        rejected("Locked DLL")
    require(directory_hashes(location) == before, "A locked-file rollback lost installed bytes")
    print("PASS rollback after a sharing violation", flush=True)

    # Leave an edited file in place, rejecting an in-place replacement.
    readme = location / "README.md"
    original = readme.read_bytes()
    readme.write_bytes(b"locally edited documentation")
    edited = directory_hashes(location)
    rejected("Edited documentation")
    require(directory_hashes(location) == edited, "Rollback overwrote the edited file or lost a previous file")
    readme.write_bytes(original)
    print("PASS rollback on a modified file with the old installation intact", flush=True)

    # A junction needs no developer mode. Test the actual reparse point on
    # NTFS with a private destination and never remove the target recursively.
    docs = location / "docs"
    saved = location / "docs.original"
    with tempfile.TemporaryDirectory() as work:
        external = Path(work)
        (external / "keep.txt").write_bytes(b"outside")
        docs.rename(saved)
        try:
            subprocess.run(["cmd.exe", "/d", "/c", "mklink", "/J", str(docs), str(external)],
                           check=True, stdout=subprocess.DEVNULL, timeout=15)
            require(docs.is_junction(), "Could not create the junction fixture")
            rejected("Redirected directory")
            require(docs.is_junction() and directory_hashes(external) == {"keep.txt": hashlib.sha256(b"outside").hexdigest()},
                    "Setup modified a redirected destination")
        finally:
            if docs.is_junction():
                docs.rmdir()
            saved.rename(docs)
    require(directory_hashes(location) == before, "Setup left an incomplete previous version")
    print("PASS junction refusal and preserved installation manifest", flush=True)


def runner_test(setup: Path, portable: Path) -> None:
    require(os.name == "nt" and os.environ.get("GITHUB_ACTIONS") == "true"
            and os.environ.get("RUNNER_ENVIRONMENT") == "github-hosted",
            "Use a fresh GitHub-hosted Windows runner only.")
    import ctypes
    import winreg
    base = Path(os.environ["LOCALAPPDATA"])
    location = base / "Programs/Fari"
    data = base / "Fari"
    require(not location.exists() and not data.exists(), "Existing installation or user data found, stopping")
    key = r"Software\Microsoft\Windows\CurrentVersion\Uninstall\Fari"

    def shortcut(csidl):
        target = ctypes.create_unicode_buffer(260)
        require(ctypes.windll.shell32.SHGetFolderPathW(None, csidl, None, 0, target) == 0,
                "Could not resolve a shortcut folder")
        return Path(target.value) / "Fari.lnk"

    menu = shortcut(0x02)
    desktop = shortcut(0x10)
    require(not menu.exists() and not desktop.exists(), "Existing shortcuts found")

    def registration():
        with winreg.OpenKey(winreg.HKEY_CURRENT_USER, key) as entry:
            return {k: winreg.QueryValueEx(entry, k)[0] for k in
                    ("DisplayVersion", "InstallLocation", "FariManifest", "FariUninstaller", "UninstallString")}

    def run(*cmd):
        subprocess.run(cmd, check=True, timeout=240)

    def uninstall():
        # NSIS returns control to the caller before its temporary worker
        # finishes. Wait for ARP deletion and mutex release, including when
        # an unmanaged file keeps the original installation folder alive.
        kernel = ctypes.WinDLL("kernel32", use_last_error=True)
        kernel.OpenMutexW.argtypes = [ctypes.c_uint32, ctypes.c_int, ctypes.c_wchar_p]
        kernel.OpenMutexW.restype = ctypes.c_void_p
        kernel.CloseHandle.argtypes = [ctypes.c_void_p]
        run(location / "Uninstall.exe", "/S")
        until = time.monotonic() + 120
        while time.monotonic() < until:
            try:
                winreg.OpenKey(winreg.HKEY_CURRENT_USER, key).Close()
            except FileNotFoundError:
                handle = kernel.OpenMutexW(0x00100000, False, r"Local\Fari.Desktop.Instance")
                if handle:
                    kernel.CloseHandle(handle)
                elif ctypes.get_last_error() == 2:  # ERROR_FILE_NOT_FOUND
                    return
                else:
                    raise ctypes.WinError(ctypes.get_last_error())
            time.sleep(0.25)
        raise RuntimeError("The uninstall worker did not finish")

    with tempfile.TemporaryDirectory() as work:
        folder = Path(work) / f"Проверка ({ARCH})"
        folder.mkdir()
        recording = folder / "Проверка голоса #1.wav"
        recording.write_bytes((ROOT / ".build/win/fixture.wav").read_bytes())
        voice = folder / "Голосовое сообщение № 1.ogg"
        data_ogg = (ROOT / ".build/win/voice.ogg").read_bytes()
        require(data_ogg.startswith(b"OggS") and b"OpusHead" in data_ogg[:64], "Expected an Ogg Opus fixture")
        voice.write_bytes(data_ogg)
        with zipfile.ZipFile(portable) as package:
            package.extractall(folder)
        check_cli(folder / "Fari/Fari.Cli.exe", recording, voice)
        run(folder / "Fari/Fari.exe", "--smoke-test")
        require(not location.exists() and not desktop.exists() and not menu.exists(),
                "Portable startup unexpectedly installed the application")
        print("PASS portable startup from a Unicode folder", flush=True)
        run(setup, "/S")
        check_packages(location, portable)
        require(registration()["DisplayVersion"] == VERSION, "Bad installed version")
        with winreg.OpenKey(winreg.HKEY_CURRENT_USER, key) as entry:
            for link, value in ((menu, "FariMenuLink"), (desktop, "FariDesktopLink")):
                require(link.is_file() and winreg.QueryValueEx(entry, value)[0].lower() == sha256(link),
                        "Missing or unrecognized shortcut: " + value)
        check_cli(location / "Fari.Cli.exe", recording, voice)
    run(location / "Fari.exe", "--smoke-test")
    data.mkdir(exist_ok=True)
    sentinel = data / "retained.txt"
    sentinel.write_bytes(b"synthetic")
    keep = location / "docs" / "personal.txt"
    keep.write_bytes(b"unmanaged")
    desktop.write_bytes(b"user-edited shortcut")
    check_rollback(setup, location, registration, sentinel)
    run(setup, "/S")
    check_packages(location, portable)
    require(sentinel.read_bytes() == b"synthetic", "Upgrade removed user data")
    require(keep.read_bytes() == b"unmanaged" and desktop.read_bytes() == b"user-edited shortcut",
            "Upgrade changed an unmanaged file or a custom shortcut")
    uninstall()
    require(directory_hashes(location) == {"docs/personal.txt": hashlib.sha256(b"unmanaged").hexdigest()},
            "Uninstall changed an unmanaged file or retained a managed file")
    require(not menu.exists() and desktop.read_bytes() == b"user-edited shortcut",
            "Uninstall did not distinguish original and changed shortcuts")
    require(sentinel.read_bytes() == b"synthetic", "User data removed during partial cleanup")
    require(subprocess.run([setup, "/S"], timeout=240, check=False).returncode == 6 and
            keep.read_bytes() == b"unmanaged", "Fresh setup did not refuse a populated folder")
    keep.unlink()
    keep.parent.rmdir()
    desktop.unlink()
    run(setup, "/S")
    check_packages(location, portable)
    print("PASS shortcut ownership, preserved unrelated files and safe reinstall", flush=True)
    uninstall()
    require(not location.exists(), "The isolated installation was not fully removed")
    require(not desktop.exists() and not menu.exists(), "Original shortcuts survived uninstall")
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
    parser.add_argument("--rebuild", action="store_true", help="compare a source rebuild with the checkout and ZIPs")
    args = parser.parse_args()
    pair = artifacts(args.output.resolve())
    if args.rebuild:
        check_rebuild(args.output.resolve())
    elif args.runner_test:
        check_source_archive(args.output / f"Fari-{VERSION}-Windows-source.zip")
    if args.runner_test:
        runner_test(*pair)


if __name__ == "__main__":
    main()
