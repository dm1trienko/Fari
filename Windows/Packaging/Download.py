"""HTTPS build inputs. Never cache or unpack a partial download."""
import os
from pathlib import Path
import subprocess
import tempfile
import time
from typing import Callable


def download(url: str, target: Path, verify: Callable[[Path], bool], timeout: int = 420) -> None:
    target.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=target.parent) as temp:
        # curl.exe itself can exit with 0xC0000005 on a hosted Windows image.
        # Its internal --retry cannot recover from that. Restart the process
        # with a fresh file. A checksum mismatch is a hard failure.
        for attempt in range(3):
            part = Path(temp) / f"part-{attempt}"
            result = subprocess.run([
                "curl.exe" if os.name == "nt" else "curl", "--disable", "-fLsS",
                "--proto", "=https", "--proto-redir", "=https", "--connect-timeout", "30",
                "--max-time", str(timeout), "-o", str(part), url
            ])
            if result.returncode == 0:
                if not part.is_file() or not verify(part):
                    raise RuntimeError(f"Incorrect checksum for {target.name}")
                os.replace(part, target)
                return
            if attempt == 2:
                result.check_returncode()
            print(f"Download of {target.name} failed ({result.returncode}), retrying in a new process.", flush=True)
            time.sleep(2 ** (attempt + 1))
