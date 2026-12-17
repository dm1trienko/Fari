#!/usr/bin/env python3
"""Build the pinned TinyASR cdylib and offline assets without rustup or global installs.

python Windows/Packaging/TinyASR.py --output .build/win/publish --source .build/win/source/vendor/tinyasr
Set FARI_ARCH=x86 for the 32-bit SSE2 build. Windows defaults to x64.
Add --test-kernel for i686 kernel tests on Windows or set FARI_TEST_WINE on macOS.
On Apple Silicon, --mac-native builds the same C ABI for managed integration tests.
"""
from __future__ import annotations

import argparse
import gzip
import hashlib
import os
from pathlib import Path
import platform
import re
import shutil
import subprocess
import tempfile

ROOT = Path(__file__).resolve().parents[2]
WORK = ROOT / ".build/win/qa-speech"
CACHE = WORK / "downloads"
VENDOR = ROOT / ".build/vendor"
RUST = "1.100.1"
DIST = "https://static.rust-lang.org/dist/2026-11-27"
WINDOWS = {"x64": "x86_64-pc-windows-gnullvm", "x86": "i686-pc-windows-gnullvm"}
MAC = "aarch64-apple-darwin"
LLVM = "20261215"
TINY = "58079749c5b6b7a42b5fba3a7d14f9e65af2baa1"
MINGW = "6bbf64ca2c67b4571e8bd46024f6cdfe2f9c4875"
COMPONENTS = {
    "rustc-aarch64-apple-darwin": "48a4996564c1abca4cc127fb6c4a074fa3f30a5a4e28541352410507dd994201",
    "rust-std-aarch64-apple-darwin": "8095a1b29a4ea8cc9233515a47aacc7708c2ff79a5b9b914242ce4dff1627b84",
    "rustc-x86_64-pc-windows-msvc": "89d7f3846c892f5c025dfbb8b9a0291895cf51c80441b9e9e4a1139b7218ea6c",
    "rust-std-x86_64-pc-windows-gnullvm": "3bb7db0c0ccd10dd6f4c4f15929d0a0f7552e6972a3957121c3252d69369d3d7",
    "rust-std-i686-pc-windows-gnullvm": "eaf7b6c082f95083fbd847c0bd9b0819706d86b90fc68024a509fae5c532c5c7",
}
WEIGHTS = {
    "en-ru-uk.tzf": "78ab8bfdf294829dcc804ec9403283bb9ce4e69483ea59812c49ea5934b7ee69",
    "silero_vad.onnx": "1a153a22f4509e292a94e67d6f9b85e8deb25b4988682b7e174c65279d8788e3",
}
SUFFIX = ".exe" if os.name == "nt" else ""


def digest(path: Path, blob: bool = False) -> str:
    h = hashlib.sha1(f"blob {path.stat().st_size}\0".encode()) if blob else hashlib.sha256()
    with path.open("rb") as file:
        for chunk in iter(lambda: file.read(1048576), b""):
            h.update(chunk)
    return h.hexdigest()


def fetch(url: str, name: str, checksum: str, candidates=(), blob=False) -> Path:
    target = CACHE / name
    for candidate in (*candidates, target):
        if candidate.is_file() and digest(candidate, blob) == checksum:
            return candidate
    target.parent.mkdir(parents=True, exist_ok=True)
    print(f"Downloading {name}", flush=True)
    with tempfile.TemporaryDirectory(dir=target.parent) as temp:
        part = Path(temp) / "download"
        subprocess.run(["curl" + SUFFIX, "-fLsS", "--proto", "=https", "--retry", "3",
                        "--max-time", "420", "-o", str(part), url], check=True)
        if digest(part, blob) != checksum:
            raise RuntimeError(f"Incorrect checksum for {name}")
        os.replace(part, target)
    return target


def unpack(archive: Path, directory: Path) -> None:
    # Only archives whose entire contents passed a pinned SHA-256 are unpacked.
    # The Windows runner already has Python 3.13. Extract the regular files in
    # its Rust and LLVM packages without relying on the host's tar.exe codecs.
    if SUFFIX:
        if archive.suffix == ".zip":
            shutil.unpack_archive(archive, directory)
        else:
            shutil.unpack_archive(archive, directory, filter="data")
        return
    subprocess.run(["tar" + SUFFIX, "-xf", str(archive), "-C", str(directory)], check=True)


def rust_component(component: str, triple: str, stage: Path) -> Path:
    directory = f"{component}-{RUST}-{triple}"
    name = directory + ".tar.xz"
    archive = fetch(f"{DIST}/{name}", name, COMPONENTS[f"{component}-{triple}"], [VENDOR / "downloads" / name])
    unpack(archive, stage)
    return stage / directory / ("rustc" if component == "rustc" else f"rust-std-{triple}")


def llvm_mingw(stage: Path) -> Path:
    if SUFFIX:
        package, checksum = "x86_64.zip", "3a8a99a53ba23f48e8f9c41214e3170a97aeb1b0b7d9dd2eb4e2c514669a2797"
    else:
        package, checksum = "macos-universal.tar.xz", "b4351e7d29b9b0a706802a29e9006b0c617e06608d8d781d521d463c783bf46c"
    name = f"llvm-mingw-{LLVM}-ucrt-{package}"
    archive = fetch(f"https://github.com/mstorsjo/llvm-mingw/releases/download/{LLVM}/{name}", name, checksum)
    unpack(archive, stage)
    return stage / name.split(".")[0]


def sources(destination: Path) -> None:
    index = (ROOT / "scripts/tinyasr-files.sha1").read_bytes().replace(b"\r\n", b"\n")
    if hashlib.sha256(index).hexdigest() != "0195517d26b59c193639fd5bf20dfbfbb2dba130a11c10b4ba25769d7fe02ca8":
        raise RuntimeError("Unexpected revision of the TinyASR source manifest")
    for line in index.decode().splitlines():
        checksum, relative = line.split()
        candidate = fetch(f"https://raw.githubusercontent.com/dkaraush/tinyasr/{TINY}/{relative}",
                          f"tinyasr/{TINY}/{relative}", checksum,
                          [ROOT / "vendor/tinyasr" / relative, VENDOR / "source" / relative], blob=True)
        path = destination / relative
        path.parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(candidate, path)


def verify_dll(llvm: Path, path: Path, arch: str) -> None:
    tool = llvm / "bin" / ("llvm-readobj" + SUFFIX)
    report = subprocess.check_output([str(tool), "--file-headers", "--coff-exports", "--coff-imports", str(path)], text=True)
    machine, magic = {"x86": ("I386 (0x14C)", "0x10B"), "x64": ("AMD64 (0x8664)", "0x20B")}[arch]
    if (f"Machine: IMAGE_FILE_MACHINE_{machine}" not in report or f"Magic: {magic}" not in report
            or "IMAGE_FILE_DLL (0x2000)" not in report):
        raise RuntimeError(f"Expected a Windows {arch} DLL at {path}")
    names = set(re.findall(r"^\s*Name: (\S+)", report, re.MULTILINE))
    exports = set(re.findall(r"^Export \{[^}]*?\bName: (\S+)", report, re.MULTILINE))
    required = {"tinyasr_" + name for name in (
        "version", "load", "free", "lang", "lang_count", "set_threads", "set_parallel_for", "chunk_ms",
        "session_new", "session_free", "session_push", "session_finish", "session_lang",
        "file_new", "file_next", "file_lang", "file_free", "file_progress"
    )}
    if not required.issubset(exports):
        raise RuntimeError(f"TinyASR {arch} export validation failed. Missing {sorted(required - exports)}")
    for name in names:
        dll = name.lower()
        if dll.endswith(".dll") and not dll.startswith("api-ms-win-") and dll not in {"kernel32.dll", "ntdll.dll"}:
            raise RuntimeError(f"Unexpected runtime dependency {name}")


def build(stage: Path, output: Path, native: bool, source: Path | None, arch: str,
          test_kernel: bool = False) -> None:
    host = "x86_64-pc-windows-msvc" if SUFFIX else MAC
    target = MAC if native else WINDOWS[arch]
    x86 = not native and arch == "x86"
    if x86 and any((output / item).exists() for item in (
        "tinyasr-avx2.dll", "Speech/TinyGiga-runtime.json", "Speech/giga-manifest.json",
        "Speech/giga_worker.py", "licenses/GigaAM-MIT.txt"
    )):
        raise RuntimeError("The x86 output contains x64-only assets. Use a separate output directory.")
    compiler = rust_component("rustc", host, stage) / "bin" / ("rustc" + SUFFIX)
    sysroot = rust_component("rust-std", target, stage)
    src = stage / "tinyasr"
    sources(src)
    if source:
        shutil.copytree(src, source, dirs_exist_ok=True)
    if x86:
        # Keep the original vendor files verifiable in the source archive.
        # Only the temporary compiler input uses the i686 kernel.
        if __package__:
            from . import TinyX86
        else:
            import TinyX86
        TinyX86.prepare(src)
    output.mkdir(parents=True, exist_ok=True)
    licenses = output / "licenses"
    licenses.mkdir(exist_ok=True)
    resources = output / "Speech"
    resources.mkdir(exist_ok=True)
    env = os.environ.copy()
    # The pinned crate is dependency-free. Build it as a cdylib without
    # patching Cargo.toml or modifying the Mac vendor tree.
    flags = ["--edition=2024", "--crate-name=tinyasr", "--crate-type=cdylib", "--cfg", 'feature="c-api"',
             "--cfg", 'feature="std"', "-C", "opt-level=3", "-C", "lto=thin", "-C", "codegen-units=1",
             "-C", "panic=abort", "--target", target, "--sysroot", str(sysroot)]
    if native:
        env["MACOSX_DEPLOYMENT_TARGET"] = "14.0"
        binary = stage / "libtinyasr.dylib"
    else:
        binary = stage / "tinyasr.dll"
        llvm = llvm_mingw(stage)
        env["PATH"] = str(llvm / "bin") + os.pathsep + env["PATH"]
        # The pinned i686 target enables SSE and SSE2. Use its baseline
        # without requiring later instruction sets, even on a modern host.
        cpu = target.split("-")[0]
        flags += ["-C", "strip=symbols", "-C", f"linker={cpu}-w64-mingw32-clang" + SUFFIX,
                  "-C", "link-arg=-Wl,--no-insert-timestamp"]
        if SUFFIX:
            # rustc embeds the source names of panic sites. Use the same
            # separators as the Mac cross-build so Windows emits the same DLL.
            for file in sorted((src / "src").rglob("*.rs")):
                relative = file.relative_to(src)
                flags.append(f"--remap-path-prefix={relative}={relative.as_posix()}")
        shutil.copyfile(llvm / "LICENSE.TXT", licenses / "LLVM.txt")
        notice = fetch(f"https://raw.githubusercontent.com/mingw-w64/mingw-w64/{MINGW}/COPYING",
                       "MinGW-w64-COPYING.txt", "99a69660981156c21336fdb5661f89341b013c94e4bf9e1c7467b4745718397f")
        shutil.copyfile(notice, licenses / notice.name)
    subprocess.run([str(compiler), *flags, "-o", str(binary), "src/lib.rs"], cwd=src, env=env, check=True)
    if not native:
        verify_dll(llvm, binary, arch)
    if x86 and test_kernel:
        TinyX86.test_kernel(src, compiler, flags, env)
    if not native and not x86:
        # Keep the generic x64 binary intact. Select no machine-specific
        # instruction other than AVX2 and its prerequisites. Avoid native
        # CPU flags so cross-builds and Windows builds use the same target.
        accelerated = stage / "tinyasr-avx2.dll"
        subprocess.run([str(compiler), *flags, "-C", "target-feature=+avx2",
                        "-o", str(accelerated), "src/lib.rs"], cwd=src, env=env, check=True)
        verify_dll(llvm, accelerated, arch)
        shutil.copyfile(accelerated, output / accelerated.name)
        print(f"{accelerated.name}: {digest(accelerated)} ({target})")
    shutil.copyfile(binary, output / binary.name)
    for name, checksum in WEIGHTS.items():
        data = gzip.decompress((src / "models" / (name + ".gz")).read_bytes())
        if hashlib.sha256(data).hexdigest() != checksum:
            raise RuntimeError(f"Incorrect weight checksum for {name}")
        (resources / name).write_bytes(data)
    # No optional model is fetched at build time. The UI can install either
    # pinned snapshot later. Normalize Git-for-Windows CRLF before verification.
    optional_assets = () if x86 else (
        ("Windows/Packaging/TinyGiga-runtime.json", "78fe63a9520fcd70047f89b83b6429ce638f95ad9c7767d118e811e6e150b2a5"),
        ("scripts/giga-manifest.json", "215f3900fa000dee97b258691a9e725555693b918ab786a955e0b4745a6a93fa"),
        ("Runtime/giga_worker.py", "8b65650ac0d23c1e911627b8e3460651f50ede909ca72f935db5f82faf6f95c8"),
    )
    for relative, checksum in optional_assets:
        data = (ROOT / relative).read_bytes().replace(b"\r\n", b"\n")
        if hashlib.sha256(data).hexdigest() != checksum:
            raise RuntimeError(f"Unexpected revision of {relative}")
        (resources / Path(relative).name).write_bytes(data)
    notices = ["Rust-stdlib-COPYRIGHT.html", "Silero-VAD-MIT.txt"]
    if not x86:
        notices.append("GigaAM-MIT.txt")
    for name in notices:
        (licenses / name).write_bytes((ROOT / "licenses" / name).read_bytes().replace(b"\r\n", b"\n"))
    shutil.copyfile(src / "LICENSE", licenses / "TinyASR-GPL-3.0.txt")
    shutil.copyfile(src / "README.md", licenses / "TinyASR-README.md")
    notice_text = (
        f"tinyASR and bundled models, GPL-3.0-or-later\nhttps://github.com/dkaraush/tinyasr/tree/{TINY}\n"
        "Training data: ESPnet YODAS v3, CC BY 3.0, https://huggingface.co/datasets/espnet/yodas3\n"
        "Voice activity detection: Silero VAD (MIT). See accompanying notices.\n"
        f"Rust {RUST}, LLVM-MinGW {LLVM}, mingw-w64 {MINGW}.\n"
        "Source distribution: vendor/tinyasr and Windows/Packaging/TinyASR.py in the Fari source archive.\n")
    if x86:
        notice_text += (
            "Fari modified src/kernels.rs on 2026-12-17 for i686 SSE2 (GPL-3.0-or-later).\n"
            "The complete modification is in Windows/Packaging/TinyX86.py in the source archive.\n")
    (licenses / "TinyASR-NOTICE.txt").write_bytes(notice_text.encode("utf-8"))
    print(f"{binary.name}: {digest(binary)} ({target})")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--source", type=Path, help="copy the pinned engine source and compressed models here")
    parser.add_argument("--mac-native", action="store_true", help="native Apple Silicon integration tests only")
    parser.add_argument("--test-kernel", action="store_true", help="run the i686 kernel tests before packaging")
    args = parser.parse_args()
    mac = platform.system() == "Darwin" and platform.machine() == "arm64"
    if not mac and (args.mac_native or not SUFFIX or platform.machine().lower() not in ("amd64", "x86_64")):
        parser.error("Use Windows x64 or Apple Silicon macOS")
    arch = "x64" if args.mac_native else os.environ.get("FARI_ARCH", "x64").strip().lower()
    if arch not in WINDOWS:
        parser.error("FARI_ARCH must be x64 or x86")
    if args.test_kernel and arch != "x86":
        parser.error("--test-kernel requires the FARI_ARCH=x86 Windows target")
    if args.test_kernel and mac and not os.environ.get("FARI_TEST_WINE"):
        parser.error("Set FARI_TEST_WINE to the Wine executable for --test-kernel on macOS")
    CACHE.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(prefix="stage-", dir=WORK) as tmp:
        build(Path(tmp), args.output.resolve(), args.mac_native, args.source.resolve() if args.source else None,
              arch, args.test_kernel)


if __name__ == "__main__":
    main()
