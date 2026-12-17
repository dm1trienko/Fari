#!/usr/bin/env python3
"""Install the pinned portable compiler inside the disposable build tree."""
from pathlib import Path
import subprocess
import zipfile

from Installer import sha256

url = "https://downloads.sourceforge.net/project/nsis/NSIS%203/3.13/nsis-3.13.zip"
digest = "ba63dffc4410ee89193e1cb5a41989991bd77c61068da17e3156d136b7b0b3d8"
tools = Path(__file__).resolve().parents[2] / ".build/win/tools"
if __name__ == "__main__":
    tools.mkdir(parents=True, exist_ok=True)
    target = tools / "nsis-3.13.zip"
    if not target.is_file() or sha256(target) != digest:
        subprocess.run(["curl.exe", "-fLsS", "--proto", "=https", "--retry", "4", "--max-time", "180",
                        "-o", str(target), url], check=True)
    if sha256(target) != digest:
        raise RuntimeError("Invalid NSIS compiler archive")
    with zipfile.ZipFile(target) as package:
        package.extractall(tools)
    print(tools / "nsis-3.13/makensis.exe")
