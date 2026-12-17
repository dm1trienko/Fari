#!/usr/bin/env python3
"""Install both architectures in turn, using only this workflow's packages and synthetic audio."""
import json
import os
from pathlib import Path
import subprocess
import sys
import time
import zipfile

from Verify import ROOT, VERSION, check_packages, directory_hashes, require, sha256


def main():
    require(os.name == "nt" and os.environ.get("RUNNER_ENVIRONMENT") == "github-hosted"
            and os.environ.get("GITHUB_ACTIONS") == "true" and os.environ.get("GITHUB_JOB") == "upgrade",
            "The upgrade test requires a fresh GitHub-hosted Windows job.")
    base = Path(os.environ["LOCALAPPDATA"])
    app, data = base / "Programs/Fari", base / "Fari"
    require(not app.exists() and not data.exists(), "Existing installation or user data found")
    packages = ROOT / "dist"
    sample = packages / "windows-media-x86/russian.wav"
    digest = sha256(sample)
    for arch in ("x64", "x86"):
        folder = packages / f"Fari-Windows-{arch}"
        subprocess.run([sys.executable, "-B", Path(__file__).with_name("Verify.py"), "--output", folder],
                       check=True, env={**os.environ, "FARI_ARCH": arch}, timeout=180)

    data.mkdir()
    settings = data / "settings.json"
    settings.write_text(json.dumps({"model": "gigaMultilingual", "autoSpeakers": True, "language": "ru"}),
                        encoding="utf-8")
    retained = directory_hashes(data)

    def cli(*args):
        return json.loads(subprocess.check_output([app / "Fari.Cli.exe", *args], timeout=120))

    def preserved():
        require(sha256(sample) == digest and all(sha256(data / name) == value for name, value in retained.items()),
                "Existing audio, settings or transcripts changed")

    for index, arch in enumerate(("x64", "x86", "x64"), 1):
        folder = packages / f"Fari-Windows-{arch}"
        portable = folder / f"Fari-{VERSION}-Windows-{arch}.zip"
        subprocess.run([folder / f"Fari-{VERSION}-Setup-{arch}.exe", "/S"], check=True, timeout=240)
        check_packages(app, portable)
        with zipfile.ZipFile(portable) as package:
            expected = {p.removeprefix("Fari/") for p in package.namelist()}
        require(set(directory_hashes(app)) == expected | {"Uninstall.exe", ".fari-package.sha256"},
                "Another architecture left files in the installation")
        subprocess.run([app / "Fari.exe", "--smoke-test"], check=True, timeout=120)
        models = cli("list-models")["models"]
        supported = {"tiny"} if arch == "x86" else {"tiny", "giga", "gigaMultilingual"}
        selected = "tiny" if arch == "x86" else "gigaMultilingual"
        require({m["id"] for m in models} == supported and [m["id"] for m in models if m["selected"]] == [selected],
                "The installed edition lost a preference or offered incompatible models")
        # On x86 default selection must work despite the saved x64-only choice.
        options = [] if arch == "x86" else ["--model", "tiny"]
        result = cli("transcribe", sample, *options)
        require(result["model"] == "tiny" and len(result["text"].split()) >= 5, "Speech recognition failed")
        preserved()
        current = directory_hashes(data)
        rows = [p for p in current.keys() - retained.keys() if p.startswith("Transcripts/") and p.endswith(".json")]
        require(len(rows) == 1 and json.loads((data / rows[0]).read_bytes())["text"] == result["text"],
                "Expected one new saved transcript for this architecture")
        retained = current
        print(f"PASS install {index} ({arch}), {len(expected)} packaged files, {index} transcripts, selected={selected}",
              flush=True)

    subprocess.run([app / "Uninstall.exe", "/S"], check=True, timeout=120)
    deadline = time.monotonic() + 120
    while app.exists() and time.monotonic() < deadline:
        time.sleep(0.25)
    require(not app.exists(), "Mixed upgrade left an installation behind")
    preserved()
    print("PASS x64 to x86 to x64 and uninstall preserved audio, transcripts and model preferences")


if __name__ == "__main__":
    main()
