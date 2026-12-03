#!/usr/bin/env python3
"""Exercise the same PCM and JSONL protocol as Fari with a known 16 kHz WAV."""

import argparse
import json
from pathlib import Path
import subprocess
import sys
import threading
import time
import wave


def check(args):
    with wave.open(str(args.wav), "rb") as wav:
        if (wav.getframerate(), wav.getnchannels(), wav.getsampwidth()) != (16000, 1, 2):
            raise ValueError("Expected a 16 kHz, mono, signed PCM16 WAV")
        duration = wav.getnframes() / wav.getframerate()
        command = [
            str(args.python), "-u", str(args.worker), "--model-dir", str(args.model_dir),
            "--language", args.language, "--mode", args.mode,
        ]
        start = time.monotonic()
        with subprocess.Popen(command, stdin=subprocess.PIPE, stdout=subprocess.PIPE) as process:
            try:
                first = json.loads(process.stdout.readline())
                if first != {"ready": True}:
                    raise RuntimeError(f"Worker did not become ready: {first}")
                ready = time.monotonic()
                got_partial = threading.Event()
                partial_before_eof = threading.Event()

                def write_audio():
                    try:
                        while block := wav.readframes(1_603):
                            process.stdin.write(block)
                        process.stdin.flush()
                        # A real partial must arrive while the microphone pipe remains open.
                        if got_partial.wait(timeout=10):
                            partial_before_eof.set()
                    except (BrokenPipeError, OSError):
                        pass
                    finally:
                        process.stdin.close()

                writer = threading.Thread(target=write_audio, daemon=True)
                writer.start()
                final = None
                first_partial = None
                for line in process.stdout:
                    event = json.loads(line.decode())
                    if "error" in event:
                        raise RuntimeError(event["error"])
                    if event.get("partial") and first_partial is None:
                        first_partial = time.monotonic() - ready
                        got_partial.set()
                    if "final" in event:
                        final = event["final"]
                writer.join(timeout=12)
                if process.wait(timeout=10) != 0 or final is None:
                    raise RuntimeError("Worker exited without a final transcript")
                if first_partial is None or not partial_before_eof.is_set() or not final:
                    raise RuntimeError("Expected a live partial and a final transcript")
                if args.expect and args.expect.casefold() not in final.casefold():
                    raise RuntimeError(f"Missing {args.expect!r} in {final!r}")
                print(json.dumps({
                    "seconds": round(duration, 2), "startup": round(ready - start, 2),
                    "first_partial": round(first_partial, 2),
                    "processing": round(time.monotonic() - ready, 2), "final": final,
                }, ensure_ascii=False))
            finally:
                if process.poll() is None:
                    process.terminate()


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--python", type=Path, default=sys.executable)
    parser.add_argument("--worker", type=Path,
                        default=Path(__file__).resolve().parents[1] / "Runtime" / "giga_worker.py")
    parser.add_argument("--model-dir", type=Path, required=True)
    parser.add_argument("--wav", type=Path, required=True)
    parser.add_argument("--language", default="auto")
    parser.add_argument("--mode", choices=["live", "file"], default="live")
    parser.add_argument("--expect")
    check(parser.parse_args())
