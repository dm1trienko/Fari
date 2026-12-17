"""One Windows target for publishing, packaging, diagnostics and verification."""
import os
from pathlib import Path
import struct

ARCH = os.environ.get("FARI_ARCH", "x64")
if ARCH not in ("x86", "x64"):
    raise ValueError("Set FARI_ARCH to x86 or x64")
RID = f"win-{ARCH}"


def validate_pe(stream, name, arch=ARCH):
    """Check both the COFF machine and the optional header of every shipped binary."""
    header = stream.read(64)
    if len(header) == 64 and header.startswith(b"MZ"):
        offset = struct.unpack_from("<I", header, 60)[0]
        if 64 <= offset <= 1024 * 1024:
            stream.seek(offset)
            pe = stream.read(26)
            if len(pe) == 26 and pe.startswith(b"PE\0\0"):
                machine = struct.unpack_from("<H", pe, 4)[0]
                magic = struct.unpack_from("<H", pe, 24)[0]
                if (machine, magic) == {"x86": (0x014C, 0x010B), "x64": (0x8664, 0x020B)}[arch]:
                    return
    raise ValueError(f"Expected a Windows {arch} executable: {name}")


def validate_executable(path: Path):
    if not path.is_file():
        raise ValueError(f"Missing published executable: {path.name}")
    with path.open("rb") as stream:
        validate_pe(stream, path.name)
