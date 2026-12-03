#!/usr/bin/env python3
"""Write a portable, fixed-position Finder view on an already mounted HFS+ release image."""

import ctypes
import hashlib
import os
import struct
import shutil
import pathlib
import subprocess
import sys
import tempfile

WHEELS = (
    ("ds_store-1.3.1-py3-none-any.whl", "fbacbb0bd5193ab3e66e5a47fff63619f15e374ffbec8ae29744251a6c8f05b5",
     "https://files.pythonhosted.org/packages/47/bf/b1c10362a0d670ee8ae086d92c3ab795fca2a927e4ff25e7cd15224d3863/"),
    ("mac_alias-2.2.2-py3-none-any.whl", "504ab8ac546f35bbd75ad014d6ad977c426660aa721f2cd3acf3dc2f664141bd",
     "https://files.pythonhosted.org/packages/39/a1/4136777ed6a56df83e7c748ad28892f0672cbbcdc3b3d15a57df6ba72443/"),
)


def dependencies(cache):
    cache.mkdir(parents=True, exist_ok=True)
    for name, digest, base in WHEELS:
        wheel = cache / name
        shipped = pathlib.Path(__file__).resolve().parents[1] / "vendor" / "dmg-layout" / name
        if not wheel.exists() and shipped.is_file():
            shutil.copyfile(shipped, wheel)
        if not wheel.exists():
            with tempfile.NamedTemporaryFile(dir=cache) as download:
                subprocess.run(["/usr/bin/curl", "--fail", "--silent", "--show-error", "--location",
                                "--retry", "3", base + name, "-o", download.name], check=True)
                payload = pathlib.Path(download.name).read_bytes()
                if hashlib.sha256(payload).hexdigest() != digest:
                    raise ValueError(f"Unverified layout dependency {name}")
                with tempfile.NamedTemporaryFile(dir=cache, delete=False) as staged:
                    staged.write(payload)
                pathlib.Path(staged.name).replace(wheel)
        if hashlib.sha256(wheel.read_bytes()).hexdigest() != digest:
            raise ValueError(f"Invalid cached layout dependency {wheel}")
        sys.path.insert(0, str(wheel))


def open_volume_root(root):
    # HFS+ stores the directory to open in Finder in big-endian finderInfo[2] (Apple TN1150).
    # Read and preserve every other volume word. Unlike bless --openfolder this works on Apple silicon.
    from mac_alias import osx

    if not root.is_mount() or root.stat().st_ino != 2 or not (root / ".background" / "Fari.tiff").is_file():
        raise ValueError("Expected the mounted installer volume")
    attr = osx.attrlist()
    attr.bitmapcount = 5
    attr.commonattr = osx.ATTR_CMN_FNDRINFO
    attr.volattr = osx.ATTR_VOL_INFO
    system = ctypes.CDLL("/usr/lib/libSystem.B.dylib", use_errno=True)
    spec = ctypes.byref(attr)
    path = os.fsencode(root)
    info = ctypes.create_string_buffer(36)
    if system.getattrlist(path, spec, info, len(info), 0):
        raise OSError(ctypes.get_errno(), "Cannot read Finder volume metadata")
    words = bytearray(info.raw[4:36])
    struct.pack_into(">I", words, 8, 2)
    if system.setattrlist(path, spec, bytes(words), len(words), 0):
        raise OSError(ctypes.get_errno(), "Cannot set Finder's open folder")
    if system.getattrlist(path, spec, info, len(info), 0) or info.raw[4:] != words:
        raise OSError("Incorrect Finder open-folder metadata")


def write_layout(root, brand):
    from ds_store import DSStore
    from mac_alias import Alias

    background = root / ".background" / "Fari.tiff"
    alias = Alias.for_file(str(background))
    # Finder also consults the standard volume path when converting Carbon aliases to bookmarks.
    # Retain the actual HFS identifiers, replace only the packager's private mount location.
    alias.volume.posix_path = "/Volumes/" + brand
    with DSStore.open(str(root / ".DS_Store"), "w+") as database:
        database["."]["vSrn"] = ("long", 1)
        database["."]["icvl"] = ("type", b"icnv")
        database["."]["bwsp"] = {
            "WindowBounds": "{{125, 125}, {660, 440}}", "ShowToolbar": False, "ShowStatusBar": False,
            "ShowPathbar": False, "ShowSidebar": False, "ContainerShowSidebar": False,
            "PreviewPaneVisibility": False, "ShowTabView": False, "SidebarWidth": 0,
        }
        database["."]["icvp"] = {
            "viewOptionsVersion": 1, "backgroundType": 2, "backgroundImageAlias": alias.to_bytes(),
            "backgroundColorRed": 0.1, "backgroundColorGreen": 0.12, "backgroundColorBlue": 0.12,
            "arrangeBy": "none", "showIconPreview": False, "labelOnBottom": True, "showItemInfo": False,
            "textSize": 13.0, "iconSize": 90.0, "gridOffsetX": 0.0, "gridOffsetY": 0.0,
            "gridSpacing": 100.0, "scrollPositionX": 0.0, "scrollPositionY": 0.0,
        }
        for name, point in [(brand + ".app", (165, 174)), ("Applications", (495, 174)), ("Материалы", (559, 298))]:
            database[name]["Iloc"] = point


if __name__ == "__main__":
    if sys.argv[1] == "--prepare":
        cache, output = map(pathlib.Path, sys.argv[2:])
        dependencies(cache)
        output.mkdir(parents=True, exist_ok=True)
        for name, _, _ in WHEELS:
            shutil.copyfile(cache / name, output / name)
    else:
        cache, mount, brand = sys.argv[1:]
        dependencies(pathlib.Path(cache))
        write_layout(pathlib.Path(mount), brand)
        open_volume_root(pathlib.Path(mount))
