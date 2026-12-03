#!/usr/bin/env python3
"""Install pinned, verified GigaAM snapshots and their private Fari runtime."""

import argparse
import fcntl
import hashlib
import json
import os
from pathlib import Path
import platform
import subprocess
import sys
import tempfile
import time
from urllib.parse import quote


MANIFEST = Path(__file__).with_name("giga-manifest.json")


def report(message, fraction=None, *, error=False):
    payload = {"message": message, "fraction": fraction}
    if error:
        payload["error"] = True
    print(json.dumps(payload, ensure_ascii=False), flush=True)


def file_size(path):
    try:
        return path.stat().st_size
    except FileNotFoundError:
        return 0


def matches_file(path, entry):
    if not path.is_file() or file_size(path) != entry["size"]:
        return False
    with path.open("rb") as handle:
        return hashlib.file_digest(handle, "sha256").hexdigest() == entry["sha256"]


def atomic_json(path, content):
    with tempfile.NamedTemporaryFile(mode="w", encoding="utf-8", dir=path.parent, delete=False) as handle:
        temporary = Path(handle.name)
        json.dump(content, handle, ensure_ascii=False)
        handle.write("\n")
    try:
        os.replace(temporary, path)
    finally:
        temporary.unlink(missing_ok=True)


def download(url, part, entry, progress):
    size = entry["size"]
    message = ""
    for attempt in range(4):
        offset = file_size(part)
        if offset == size and matches_file(part, entry):
            return
        if offset >= size:
            part.unlink(missing_ok=True)
            offset = 0
        request = ["/usr/bin/curl", "-q", "--fail", "--silent", "--show-error", "--location",
                   "--proto", "=https", "--proto-redir", "=https", "--connect-timeout", "25",
                   "--speed-time", "90", "--speed-limit", "1024", "--output", str(part)]
        if offset:
            request.extend(["--continue-at", "-"])
        # Re-fetch the short-lived Hugging Face CDN redirect on every attempt.
        request.append(f"{url}?download=true&fari={int(time.time() * 1000)}")
        with tempfile.TemporaryFile() as log:
            child = subprocess.Popen(request, stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=log)
            last_report = 0.0
            while child.poll() is None:
                current = time.monotonic()
                if current - last_report >= 0.75:
                    progress(min(file_size(part), size))
                    last_report = current
                time.sleep(0.25)
            log.seek(0)
            message = log.read().decode("utf-8", "replace").strip()
        if child.returncode == 0 and matches_file(part, entry):
            return
        if child.returncode in (33, 36) and offset:
            # This server did not honor continuation, so retry this file from the beginning.
            part.unlink(missing_ok=True)
        if child.returncode == 0:
            message = "контрольная сумма скачанного файла не совпала"
            part.unlink(missing_ok=True)
        if attempt != 3:
            time.sleep(2 ** attempt)
    if message:
        print(message, file=sys.stderr, flush=True)
    raise RuntimeError(f'Не удалось скачать или проверить {entry["name"]}. Проверь интернет и повтори установку.')


def install_snapshot(root, model_id, snapshot):
    directory = root / "models" / model_id
    directory.mkdir(parents=True, exist_ok=True)
    ready = directory / "ready.json"
    files = snapshot["files"]
    total = sum(entry["size"] for entry in files)
    completed = 0
    for entry in files:
        path = directory / entry["name"]
        if not matches_file(path, entry):
            ready.unlink(missing_ok=True)
            part = path.with_suffix(path.suffix + ".part")
            url = f'https://huggingface.co/{snapshot["repository"]}/resolve/{snapshot["revision"]}/{quote(entry["name"])}'

            def show(current):
                loaded = completed + current
                report(f"Загружаю модель · {loaded // (1000 * 1000)} из {total // (1000 * 1000)} МБ",
                       0.48 + 0.50 * loaded / total)

            show(min(file_size(part), entry["size"]))
            download(url, part, entry, show)
            os.replace(part, path)
        completed += entry["size"]
    atomic_json(ready, {"schema": 1, "model": model_id, "revision": snapshot["revision"]})


def checked_run(command, failure):
    result = subprocess.run(command, stdin=subprocess.DEVNULL, stdout=sys.stderr)
    if result.returncode:
        raise RuntimeError(failure)


def install_runtime(uv, runtime, manifests):
    architecture = platform.machine()
    spec = manifests.get(architecture)
    if spec is None:
        raise RuntimeError("Эта архитектура Mac не поддерживается моделями GigaAM.")
    lines = spec["requirements"]
    content = "\n".join(lines) + "\n"
    if hashlib.sha256(content.encode("utf-8")).hexdigest() != spec["requirements_sha256"]:
        raise RuntimeError("Список пакетов GigaAM поврежден. Переустанови приложение Fari.")
    version = ".".join(str(part) for part in sys.version_info[:3])
    receipt = {"schema": 1, "python": version, "architecture": architecture,
               "requirements_sha256": spec["requirements_sha256"]}
    ready = runtime / "ready.json"
    env = runtime / "venv"
    python = env / "bin" / "python"
    try:
        if os.access(python, os.X_OK) and json.loads(ready.read_text()) == receipt:
            report("Локальные пакеты GigaAM готовы", 0.46)
            return
    except (OSError, ValueError):
        pass
    ready.unlink(missing_ok=True)

    report("Готовлю отдельное окружение GigaAM", 0.12)
    checked_run([uv, "venv", "--allow-existing", "--python", sys.executable, env],
                "Не удалось подготовить локальный Python для GigaAM.")
    failure = "Не удалось установить пакеты GigaAM. Проверь интернет, свободное место и повтори установку."
    pip = [uv, "pip"]
    with tempfile.TemporaryDirectory(prefix=".requirements.", dir=runtime) as temporary:
        bootstrap = Path(temporary) / "build.txt"
        requirements = Path(temporary) / "requirements.txt"
        # OmegaConf's only source distribution is the pure-Python ANTLR runtime. Pin its build tools too.
        bootstrap.write_text("\n".join(line for line in lines if line.startswith(("setuptools==", "wheel=="))) + "\n")
        requirements.write_text(content, encoding="utf-8")
        report("Загружаю пакеты Python для GigaAM", 0.23)
        checked_run([*pip, "install", "--python", python, "--no-deps", "--require-hashes", "-r", bootstrap], failure)
        checked_run([*pip, "sync", "--python", python, "--no-build-isolation", "--require-hashes", requirements], failure)
    report("Проверяю пакеты распознавания", 0.42)
    checked_run([*pip, "check", "--python", python], failure)
    checked_run([python, "-I", "-c",
                 "import numpy, omegaconf, sentencepiece, soundfile, torch, torchaudio, transformers, safetensors, tqdm"],
                "Пакеты GigaAM установились, но не запускаются на этом Mac.")
    atomic_json(ready, receipt)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("model")
    parser.add_argument("root", type=Path)
    parser.add_argument("--uv", type=Path, help=argparse.SUPPRESS)
    parser.add_argument("--runtime", type=Path, help=argparse.SUPPRESS)
    parser.add_argument("--weights-only", action="store_true", help=argparse.SUPPRESS)
    args = parser.parse_args()
    try:
        manifest = json.loads(MANIFEST.read_text(encoding="utf-8"))
        if args.model not in ("gigaam-v4", "gigaam-multilingual-v2"):
            raise RuntimeError("Неизвестная модель распознавания.")
        if not args.weights_only and (args.uv is None or args.runtime is None):
            raise RuntimeError("Установщик окружения Python не передан.")
        args.root.mkdir(parents=True, exist_ok=True)
        # Serializes writes even across separate running copies of Fari.
        with (args.root / ".install.lock").open("a") as lock:
            try:
                fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
            except BlockingIOError:
                report("Жду завершения другой установки GigaAM")
                fcntl.flock(lock, fcntl.LOCK_EX)
            if not args.weights_only:
                install_runtime(args.uv, args.runtime, manifest["_runtime"])
            install_snapshot(args.root, args.model, manifest[args.model])
        report("Модель установлена", 1)
    except (OSError, RuntimeError) as error:
        report(str(error), error=True)
        sys.exit(1)


if __name__ == "__main__":
    main()
