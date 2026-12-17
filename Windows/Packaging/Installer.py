#!/usr/bin/env python3
"""Build a per-user Windows setup from an already published x64 portable tree."""

import argparse
import hashlib
import os
from pathlib import Path
import re
import shutil
import stat
import struct
import subprocess
import tempfile

HERE = Path(__file__).resolve().parent
RESERVED = {"uninstall.exe", ".fari-package.sha256"}
ENTRIES = ("Fari.exe", "Fari.Cli.exe")


def sha256(path):
    digest = hashlib.sha256()
    with path.open("rb") as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest()


def compiler(value):
    binary = "makensis.exe" if os.name == "nt" else "makensis"
    if value:
        path = Path(value)
        if path.is_dir():
            path /= binary
        found = shutil.which(os.fspath(path))
    else:
        found = shutil.which(binary)
        if not found and os.name == "nt":
            for key in ("ProgramFiles(x86)", "ProgramFiles"):
                candidate = Path(os.environ.get(key, "")) / "NSIS" / binary
                if candidate.is_file():
                    found = candidate
                    break
    if not found:
        raise ValueError("NSIS 3 is required. Specify --makensis with the path to its compiler.")
    return Path(found).resolve()


def quoted(path):
    value = os.fspath(path)
    if any(ord(c) < 32 or c == '"' for c in value) or any(t in value for t in ("${", "$%", "$(")):
        raise ValueError(f"Path cannot be represented safely in NSIS: {value!r}")
    return value.replace("$", "$$")


def validate_executable(path):
    if not path.is_file():
        raise ValueError(f"Missing published executable: {path.name}")
    with path.open("rb") as stream:
        header = stream.read(64)
        if len(header) == 64 and header.startswith(b"MZ"):
            stream.seek(struct.unpack_from("<I", header, 60)[0])
            if stream.read(6) == b"PE\0\0\x64\x86":
                return
    raise ValueError(f"Expected a Windows x64 executable: {path.name}")


def payload(source, stage, version):
    """Emit the same explicit file list for extraction and ownership checks."""
    seen, files = set(), []
    for path in source.rglob("*"):
        rel = path.relative_to(source)
        name = str(rel.as_posix()).replace("/", "\\")
        attrs = path.lstat()
        if path.is_symlink() or getattr(attrs, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT:
            raise ValueError(f"Symlinks and reparse points are not distributable: {rel}")
        if (re.search(r'[<>:"/\\|?*\x00-\x1f]', path.name) or path.name.endswith((" ", "."))
                or re.fullmatch(r"CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9]", path.name.split(".")[0], re.I)
                or name.casefold() in RESERVED or name.casefold() in seen):
            raise ValueError(f"Unsafe or duplicate Windows path: {rel}")
        seen.add(name.casefold())
        if stat.S_ISDIR(attrs.st_mode):
            continue
        if not stat.S_ISREG(attrs.st_mode):
            raise ValueError(f"Not a regular file: {rel}")
        files.append((name, path, attrs.st_size))

    for entry in ENTRIES:
        validate_executable(source / entry)

    files.sort(key=lambda f: f[0].casefold())
    total = sum(size for _, _, size in files)
    longest = max(len(name.encode("utf-16le")) // 2 for name, _, _ in files)
    if total >= 2**31 or longest > 240:
        raise ValueError("Payload exceeds NSIS size or path limits.")

    manifest = stage / "package.sha256"
    lines = []
    commands = []
    previous = None
    for name, path, _ in files:
        lines.append(f"{sha256(path)}\t{name}\r\n")
        directory, _, leaf = name.rpartition("\\")
        if directory != previous:
            dest = "$Workspace\\new" + ("\\" + quoted(directory) if directory else "")
            commands.append(f'  SetOutPath "{dest}"')
            previous = directory
        commands.append(f'  File "/oname={quoted(leaf)}" "{quoted(path)}"')

    manifest.write_bytes("".join(lines).encode("utf-16le"))
    include = [
        f'!define FARI_VERSION "{version}"',
        f'!define FARI_DIGEST "{sha256(manifest)}"',
        f"!define FARI_SIZE {(total + 1023) // 1024}",
        f"!define FARI_NEED_MB {(total + 4096 * len(files) + 1048575) // 1048576 + 8}",
        f"!define FARI_LONGEST {max(longest, 24)}",
        "!macro ExtractPayload", *commands, "!macroend", "",
    ]
    (stage / "payload.nsh").write_text("\n".join(include), encoding="utf-8-sig")
    return len(files), total


def build(args):
    if not re.fullmatch(r"(?:0|[1-9][0-9]{0,4})(?:\.(?:0|[1-9][0-9]{0,4})){2}", args.version):
        raise ValueError("Use a three-part numeric version, for example 0.10.2.")
    if any(int(part) > 65535 for part in args.version.split(".")):
        raise ValueError("Version fields cannot exceed 65535.")
    source = args.input.resolve(strict=True)
    target = args.output.absolute()
    if not source.is_dir() or target.suffix.lower() != ".exe" or target.is_symlink():
        raise ValueError("Use a published directory and a regular .exe output path.")
    if source in target.resolve().parents:
        raise ValueError("Place the installer outside the published directory.")
    tool = compiler(args.makensis)
    env = os.environ.copy()
    nsisdir = tool.parent.parent / "share" / "nsis"
    if nsisdir.is_dir():
        env.setdefault("NSISDIR", os.fspath(nsisdir))
    target.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(prefix="fari-nsis-", dir=target.parent) as temp:
        stage = Path(temp)
        count, total = payload(source, stage, args.version)
        shutil.copyfile(HERE.parent / "App" / "Fari.ico", stage / "Fari.ico")
        script = (HERE / "Installer.nsi").read_text(encoding="utf-8-sig")
        (stage / "Installer.nsi").write_text(script, encoding="utf-8-sig")
        switch = "/" if os.name == "nt" else "-"
        subprocess.run([str(tool), switch + "V2", switch + "WX", "Installer.nsi"],
                       cwd=stage, env=env, check=True)
        os.replace(stage / "FariPackage.exe", target)
    print(f"Fari {args.version}: {count} files, {total:,} bytes -> {target}")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--input", type=Path, required=True, help="published portable directory")
    parser.add_argument("--output", type=Path, required=True, help="destination .exe")
    parser.add_argument("--version", required=True, help="numeric release version, for example 0.10.2")
    parser.add_argument("--makensis", help="makensis executable or its containing directory")
    args = parser.parse_args()
    try:
        build(args)
    except (OSError, ValueError, subprocess.CalledProcessError) as error:
        parser.exit(1, f"Could not build Fari Setup: {error}\n")


if __name__ == "__main__":
    main()
