"""One local GigaAM stream. Read mono PCM16LE at 16 kHz, write UTF-8 JSON Lines."""

import argparse
import importlib.util
import json
import os
import platform
import select
from pathlib import Path
import sys
import threading
import time
import warnings


def send(key, value):
    print(json.dumps({key: value}, ensure_ascii=False), flush=True)


def watch_owner(pid):
    if pid != os.getppid() or pid <= 1:
        os._exit(1)

    def monitor():
        while os.getppid() == pid:
            time.sleep(0.1)
        # Stop even during model warmup, before PCM reads can notice the app's exit.
        os._exit(1)

    threading.Thread(target=monitor, daemon=True).start()


def open_stream(directory, language, context_ms):
    # The installer verifies the pinned upstream module and weights before publication.
    # Load from the supplied directory directly, including both SentencePiece tokenizers.
    os.environ["HF_HUB_OFFLINE"] = "1"
    os.environ["TRANSFORMERS_OFFLINE"] = "1"
    os.environ["HF_HUB_DISABLE_TELEMETRY"] = "1"
    os.environ.setdefault("PYTORCH_ENABLE_MPS_FALLBACK", "1")
    import torch

    torch.set_num_threads(min(4, os.cpu_count() or 1))
    torch.set_num_interop_threads(1)
    directory = directory.resolve(strict=True)
    config = json.loads((directory / "config.json").read_text(encoding="utf-8"))
    conditioning = config["cfg"].get("language_conditioning")
    supported = conditioning["languages"] if conditioning else ["ru", "en"]
    if language != "auto" and language not in supported:
        raise ValueError(f"Эта модель не поддерживает язык «{language}».")

    spec = importlib.util.spec_from_file_location("fari_gigaam", directory / "modeling_gigaam.py")
    module = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = module
    spec.loader.exec_module(module)
    # Earlier Metal releases calculate this encoder differently from the CPU.
    # The pinned 2.11 runtime was tested on both checkpoints; Intel stays on CPU.
    use_metal = (platform.machine() == "arm64" and torch.__version__.split("+")[0] == "2.11.0"
                 and torch.backends.mps.is_available())
    model = module.GigaAMModel.from_pretrained(
        str(directory), local_files_only=True, use_safetensors=True, device="cpu"
    ).eval()
    # The bilingual model detects Russian and English without a language embedding.
    stream_args = dict(future_context_ms=context_ms, language=language if conditioning else None)
    if use_metal:
        try:
            model.to("mps")
            stream = model.create_stream(**stream_args)
            # Compile the encoder's initial Metal kernels before the hotkey is pressed.
            # Reset all audio and decoder state before accepting real microphone samples.
            warnings.filterwarnings("ignore", message="An output with one or more elements was resized.*",
                                    category=UserWarning, module=r"torch\.functional")
            stream.transcribe_partial(torch.zeros(10400))
            stream.flush()
            stream.reset_state()
            return stream
        except (RuntimeError, NotImplementedError):
            model.to("cpu")
            torch.mps.empty_cache()
    return model.create_stream(**stream_args)


def transcribe(stream, source, live):
    import torch

    # A 640 ms encoder block needs 64 mel frames; the 20 ms window overlaps its
    # neighbor by 10 ms. Include that overlap in the first read to avoid waiting
    # another 640 ms for the first complete block.
    packet_bytes = 20480 if live else 64000
    text = ""
    heard_audio = False
    with torch.inference_mode():
        while True:
            packet = source.read(packet_bytes + (320 if not heard_audio else 0))
            if not packet:
                break
            if live and select.select([source], [], [], 0)[0]:
                # If recognition fell behind, process already-buffered speech together.
                # read1 returns immediately and the cap bounds the encoder's working set.
                packet += source.read1(3 * packet_bytes)
            if len(packet) % 2:
                packet += source.read(1)
                if len(packet) % 2:
                    raise ValueError("Неполный отсчет PCM в конце аудиозаписи.")
            if not heard_audio and len(packet) < 640:
                break
            heard_audio = True
            # Apple Silicon and Intel use little endian. Reuse an owned mutable buffer.
            audio = torch.frombuffer(bytearray(packet), dtype=torch.int16).float().div_(32768)
            delta = stream.transcribe_partial(audio)["e2e"].text
            if delta:
                text += delta
                send("partial", text)
        if heard_audio:
            text += stream.flush()["e2e"].text
    send("final", text.strip())


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--model-dir", type=Path, required=True)
    parser.add_argument("--language", default="auto")
    parser.add_argument("--mode", required=True, choices=["live", "file"])
    parser.add_argument("--owner-pid", type=int)
    args = parser.parse_args()
    if args.owner_pid is not None:
        watch_owner(args.owner_pid)
    # Both shipped checkpoints support the 640 ms streaming context. On Apple CPUs it
    # avoids the per-block cost of 160 ms encoding. Files can group several blocks.
    stream = open_stream(args.model_dir, args.language, 640)
    send("ready", True)
    transcribe(stream, sys.stdin.buffer, args.mode == "live")


if __name__ == "__main__":
    try:
        main()
    except BrokenPipeError:
        # The app stopped reading after a cancellation.
        sys.exit(0)
    except Exception as error:
        send("error", str(error) or type(error).__name__)
        sys.exit(1)
