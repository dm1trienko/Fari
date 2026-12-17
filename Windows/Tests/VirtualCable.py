"""Coordinate the recorder and independent tone generator on an isolated Windows runner."""
import os
from pathlib import Path
import subprocess


def main():
    if (os.name != "nt" or os.getenv("RUNNER_ENVIRONMENT") != "github-hosted"
            or os.getenv("GITHUB_ACTIONS") != "true" or os.getenv("GITHUB_JOB") != "audio"):
        raise RuntimeError("Only the GitHub-hosted audio job may run this check")
    tests = Path(__file__).resolve().parent
    target = Path("bin/Release/net10.0")
    capture = tests / target / "Fari.Tests.exe"
    player = tests / "DeviceCheck" / target / "Fari.DeviceCheck.exe"
    with subprocess.Popen([capture, "--test-cable"], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                          text=True, encoding="utf-8", errors="replace") as recorder:
        try:
            for line in recorder.stdout:
                print(line.rstrip(), flush=True)
                if line.strip() == "CABLE_READY":
                    break
            else:
                raise RuntimeError("Two-track capture failed to start")
            subprocess.run([player, "--test-app"], timeout=45, check=True)
            recorder.stdin.write("STOP\n")
            recorder.stdin.flush()
            for line in recorder.stdout:
                print(line.rstrip(), flush=True)
            if recorder.wait(timeout=20):
                raise RuntimeError("The recorded audio did not pass verification")
        finally:
            if recorder.poll() is None:
                recorder.stdin.close()
                try:
                    recorder.wait(timeout=10)
                except subprocess.TimeoutExpired:
                    recorder.kill()


if __name__ == "__main__":
    # Verify both a fresh start and reopening the same endpoints. Both must pass.
    for iteration in (1, 2):
        print(f"Virtual cable recording {iteration}/2", flush=True)
        main()
