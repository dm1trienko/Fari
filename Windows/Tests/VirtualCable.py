"""Coordinate the recorder and independent tone generators on a disposable Windows VM."""
from contextlib import contextmanager
import os
from pathlib import Path
import subprocess
import uuid


@contextmanager
def child(args, **environment):
    with subprocess.Popen(args, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                          text=True, encoding="utf-8", errors="replace",
                          env={**os.environ, **environment}) as process:
        try:
            yield process
        finally:
            if process.poll() is None:
                try:
                    process.stdin.close()
                except BrokenPipeError:
                    pass
                try:
                    process.wait(timeout=10)
                except subprocess.TimeoutExpired:
                    process.kill()


def send(process, command):
    process.stdin.write(command + "\n")
    process.stdin.flush()


def wait_for(process, expected):
    for line in process.stdout:
        print(line.rstrip(), flush=True)
        if line.strip() == expected:
            return
    raise RuntimeError(f"Child exited before {expected}")


def record(capture, player, selected=None, *, endpoint=None, live=None):
    target = {"FARI_CABLE_TEST_PID": str(selected.pid)} if selected is not None else {}
    if endpoint is not None:
        target["FARI_TEST_ENDPOINT"] = endpoint
    with child([capture, "--test-cable"], **target) as recorder:
        wait_for(recorder, "CABLE_READY")
        if selected is not None:
            send(selected, "PLAY")
            wait_for(selected, "DONE")
            send(recorder, "MARK")
            wait_for(recorder, "MARKED")
        if live is None:
            subprocess.run([player, "--test-app"], timeout=45, check=True)
        else:
            send(live, "PLAY")
            wait_for(live, "DONE")
        send(recorder, "STOP")
        for line in recorder.stdout:
            print(line.rstrip(), flush=True)
        if recorder.wait(timeout=20):
            raise RuntimeError("The recorded audio did not pass verification")


def main():
    if (os.name != "nt" or os.getenv("RUNNER_ENVIRONMENT") != "github-hosted"
            or os.getenv("GITHUB_ACTIONS") != "true" or os.getenv("GITHUB_JOB") != "audio"):
        raise RuntimeError("Only the GitHub-hosted audio job may run this check")
    target = Path(os.environ["GITHUB_WORKSPACE"]) / ".build/win/release"
    capture = target / "tests/Fari.Tests.exe"
    player = target / "device/Fari.DeviceCheck.exe"
    subprocess.run([capture, "--probe-endpoints"], timeout=45, check=True)
    # Verify both a fresh start and reopening the same endpoints. Both must pass.
    for iteration in (1, 2):
        print(f"Virtual cable recording {iteration}/2", flush=True)
        record(capture, player)

    # Exercise both Windows 10 paths on the hosted VM. These are endpoint
    # captures, not a claim that the hosted OS itself is Windows 10.
    failed_modes = []
    for mode in ("events", "polling"):
        print(f"Windows 10 endpoint capture ({mode})", flush=True)
        try:
            if mode == "events":
                record(capture, player, endpoint=mode)
            else:
                nonce = uuid.uuid4().hex
                with child([player, "--test-app", "--internal-render"], FARI_DEVICECHECK_PIPE=nonce) as live:
                    send(live, nonce)
                    wait_for(live, "READY")
                    record(capture, player, endpoint=mode, live=live)
                    live.stdin.close()
                    if live.wait(timeout=10):
                        raise RuntimeError("The endpoint renderer did not stop cleanly")
        except RuntimeError as error:
            print(f"Endpoint capture failed ({mode}): {error}", flush=True)
            failed_modes.append(mode)

    print("Three tracks with a selected application and a second independent renderer", flush=True)
    nonce = uuid.uuid4().hex
    with child([player, "--test-app", "--internal-render"], FARI_DEVICECHECK_PIPE=nonce) as selected:
        send(selected, nonce)
        wait_for(selected, "READY")
        record(capture, player, selected)
        selected.stdin.close()
        if selected.wait(timeout=10):
            raise RuntimeError("The selected renderer did not stop cleanly")

    # Pass a known utterance through real application capture and the cable.
    # Shut down the speaker before running the language model on both WAVs.
    print("Record and transcribe a Russian conversation", flush=True)
    with child([capture, "--play-cable-speech"]) as speaker:
        wait_for(speaker, "SPEECH_READY")
        with child([capture, "--test-cable"], FARI_CABLE_TEST_PID=str(speaker.pid),
                   FARI_CABLE_SPEECH="1") as recorder:
            wait_for(recorder, "CALL_OPEN_INPUT")
            send(speaker, "OPEN")
            wait_for(recorder, "CABLE_READY")
            send(speaker, "PLAY")
            wait_for(speaker, "SPEECH_DONE")
            send(recorder, "STOP")
            wait_for(recorder, "SPEECH_CLOSED")
            speaker.stdin.close()
            if speaker.wait(timeout=10):
                raise RuntimeError("The speech renderer did not stop cleanly")
            for line in recorder.stdout:
                print(line.rstrip(), flush=True)
            if recorder.wait(timeout=20):
                raise RuntimeError("The saved conversation failed transcription checks")

    if failed_modes:
        raise RuntimeError(f"Failed Windows 10 WASAPI endpoint modes: {failed_modes}")


if __name__ == "__main__":
    main()
