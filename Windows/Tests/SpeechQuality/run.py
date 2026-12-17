#!/usr/bin/env python3
"""Generate synthetic fixtures on macOS and compare tinyASR language modes."""
from __future__ import annotations

import argparse
import hashlib
import json
import os
from pathlib import Path
import platform
import plistlib
import re
import shutil
import statistics
import subprocess
import sys
import tempfile
import wave

HERE = Path(__file__).resolve().parent
PROJECT = HERE.parents[2]
SAMPLES = json.loads((HERE / "samples.json").read_text(encoding="utf-8"))
MAC = platform.system() == "Darwin"


def run(*args, **kwargs):
    subprocess.run([str(a) for a in args], check=True, **kwargs)


def find_ffmpeg(explicit):
    candidates = [explicit] if explicit else sorted((PROJECT / ".build/ffmpeg").glob("*/ffmpeg"))
    for file in candidates:
        file = Path(file).resolve()
        if file.is_file() and file.with_name("ffprobe").is_file() and subprocess.run(
            ["lipo", "-verify_arch", "arm64", file], capture_output=True
        ).returncode == 0:
            return file
    raise SystemExit("Pass --ffmpeg with a Mac arm64 ffmpeg and ffprobe in the same folder.")


def synthesize(directory, ffmpeg):
    directory.mkdir()
    voices = subprocess.check_output(["say", "-v", "?"], text=True)
    for item in SAMPLES:
        output = directory / (item["key"] + ".wav")
        if "parts" in item:
            with wave.open(str(output), "wb") as target:
                target.setparams((1, 2, 48000, 0, "NONE", "not compressed"))
                for i, key in enumerate(item["parts"]):
                    if i:
                        target.writeframes(bytes(round(48000 * item["pause"]) * 2))
                    with wave.open(str(directory / (key + ".wav")), "rb") as part:
                        target.writeframes(part.readframes(part.getnframes()))
            continue
        if not any(line.startswith(item["voice"] + " ") for line in voices.splitlines()):
            raise SystemExit("Missing local macOS voice " + item["voice"])
        command = ["say", "-v", item["voice"]]
        if "rate" in item:
            command.extend(["-r", item["rate"]])
        if item.get("aiff"):
            raw = output.with_suffix(".aiff")
            run(*command, "-o", raw, item["text"])
            run(ffmpeg, "-nostdin", "-loglevel", "error", "-i", raw,
                "-ar", 48000, "-ac", 1, "-c:a", "pcm_s16le", "-rf64", "auto", output)
        else:
            run(*command, "--file-format=WAVE", "--data-format=LEI16@48000", "-o", output, item["text"])


def validate(directory):
    durations = {}
    for item in SAMPLES:
        file = directory / (item["key"] + ".wav")
        with wave.open(str(file), "rb") as source:
            if source.getparams()[:3] != (1, 2, 48000) or source.getnframes() == 0:
                raise ValueError(f"Expected nonempty 48 kHz mono PCM16 at {file}")
            durations[item["key"]] = source.getnframes() / 48000
    return durations


def mac_comparison(work, directory, assets, ffmpeg):
    vendor = PROJECT / ".build/vendor/target/release"
    if not (vendor / "libtinyasr.a").exists():
        raise SystemExit("For the optional Swift comparison, first run scripts/prepare-engine.sh")
    package = work / "Probe.app/Contents"
    for folder in ("MacOS", "Resources", "Helpers"):
        (package / folder).mkdir(parents=True)
    with (package / "Info.plist").open("wb") as target:
        plistlib.dump({"CFBundleIdentifier": "local.fari.speechquality", "CFBundleExecutable": "Probe",
                       "CFBundlePackageType": "APPL"}, target)
    for name in ("en-ru-uk.tzf", "silero_vad.onnx"):
        (package / "Resources" / name).symlink_to(assets / "Speech" / name)
    for name in ("ffmpeg", "ffprobe"):
        (package / "Helpers" / name).symlink_to(ffmpeg.with_name(name))
    run("clang", "-O2", PROJECT / "Sources/MediaToolGuard/main.c", "-o", package / "Helpers/fari-media")
    files = ("Recognition AudioCapture DictationAudio DictationStorage FileTranscription TimedTranscription "
             "GigaModels GigaRecognition MediaAudioDecoder TranscriptHistory SpeakerDiarization SpeakerTimeline "
             "StyleRuntime RecorderModels RecorderMediaIntegrity RecorderSpeech RecorderSpeechTitle").split()
    sources = [PROJECT / "Sources/TinyDictation" / (name + ".swift") for name in files]
    exe = package / "MacOS/Probe"
    run("swiftc", "-target", "arm64-apple-macosx14.0", "-swift-version", "5", "-parse-as-library",
        "-I", PROJECT / "Sources/CTinyASR", "-L", vendor, "-ltinyasr", "-framework", "Security",
        *sources, HERE / "Probe.swift", "-o", exe)
    home = work / "swift-home"
    home.mkdir()
    with (work / "swift.jsonl").open("wb") as output:
        run(exe, *(directory / (item["key"] + ".wav") for item in SAMPLES),
            env=dict(os.environ, CFFIXED_USER_HOME=str(home)), stdout=output)


def tokens(text):
    return re.findall(r"[^\W_]+(?:['’]\w+)?", text.lower().replace("ё", "е"))


def errors(ref, actual):
    previous = list(range(len(actual) + 1))
    for i, source in enumerate(ref, 1):
        next_row = [i]
        for j, target in enumerate(actual, 1):
            next_row.append(min(previous[j] + 1, next_row[-1] + 1, previous[j - 1] + (source != target)))
        previous = next_row
    return previous[-1]


def report(paths, durations):
    refs = {item["key"]: tokens(item["text"]) for item in SAMPLES}
    results = {}
    for path in paths:
        for line in path.read_text(encoding="utf-8-sig").splitlines():
            row = json.loads(line)
            key, mode = row["sample"], row["mode"]
            table = results.setdefault(mode, {})
            if key in table:
                raise ValueError(f"Duplicate row {mode}/{key}")
            table[key] = (errors(refs[key], tokens(row["result"])), row["ms"] / 1000 / durations[key])
    if not results:
        raise ValueError("No transcripts")
    for group in ("ru", "en", "mix", "uk", "ru+en+mix", "switch"):
        keys = [item["key"] for item in SAMPLES if item["group"] in group.split("+")]
        for mode, rows in results.items():
            present = [k for k in keys if k in rows]
            if not present:
                continue
            if len(present) != len(keys):
                raise ValueError(f"Incomplete run for {mode}/{group}")
            distance = sum(rows[k][0] for k in keys)
            count = sum(len(refs[k]) for k in keys)
            ratio = statistics.median(rows[k][1] for k in keys)
            print(f"{group:10} {mode:11} n={len(keys):2}  {distance:3}/{count:3}  "
                  f"WER={distance / count:5.1%}  median RTF={ratio:.3f}")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--work", type=Path, default=PROJECT / ".build/win/speech-quality")
    parser.add_argument("--assets", type=Path, help="directory produced by TinyASR.py for this host")
    parser.add_argument("--ffmpeg", type=Path)
    parser.add_argument("--corpus", type=Path, help="reuse a generated wav directory")
    parser.add_argument("--swift", action="store_true", help="also use the macOS Swift transcription path")
    parser.add_argument("--stress", action="store_true", help="add 20 rapid switches, reported separately")
    parser.add_argument("--modes", nargs="+", help="subset of auto auto-ru ru ru,en:4 ru,en ru,en:12 live uk")
    parser.add_argument("--report", nargs="+", type=Path, help="only score existing JSONL logs, with --corpus")
    args = parser.parse_args()
    if args.stress:
        SAMPLES.extend(json.loads((HERE / "switches.json").read_text(encoding="utf-8")))
    if args.report:
        if not args.corpus:
            parser.error("--report requires --corpus")
        report(args.report, validate(args.corpus))
        return
    if not MAC and (not args.corpus or args.swift):
        parser.error("Use --corpus on Windows. The Swift comparison needs macOS.")
    args.work.mkdir(exist_ok=True, parents=True)
    work = Path(tempfile.mkdtemp(prefix="run-", dir=args.work.resolve()))
    print("Output", work, flush=True)
    directory = args.corpus.resolve() if args.corpus else work / "wav"
    if not args.corpus:
        synthesize(directory, find_ffmpeg(args.ffmpeg))
    durations = validate(directory)
    with (work / "wav.sha256").open("w", encoding="utf-8") as log:
        for key in durations:
            path = directory / (key + ".wav")
            print(hashlib.sha256(path.read_bytes()).hexdigest(), path.name, file=log)
    assets = args.assets.resolve() if args.assets else work / "assets"
    if not args.assets:
        run(sys.executable, PROJECT / "Windows/Packaging/TinyASR.py", "--output", assets,
            *(["--mac-native"] if MAC else []))
    artifacts = work / "artifacts"
    project = HERE / "SpeechQuality.csproj"
    intermediate = f"-p:BaseIntermediateOutputPath={artifacts / 'obj'}{os.sep}"
    if os.name == "nt":
        arch = os.environ.get("FARI_ARCH", "x64")
        if arch not in ("x86", "x64"):
            parser.error("Use FARI_ARCH=x86 or x64")
        run("dotnet", "publish", project, "-r", f"win-{arch}", "--self-contained", "true",
            "-c", "Release", intermediate, "-o", artifacts / "quality", cwd=HERE)
        runner = [artifacts / "quality/SpeechQuality.exe"]
    else:
        run("dotnet", "build", project, "-c", "Release", "--artifacts-path", artifacts, intermediate)
        runner = ["dotnet", artifacts / "bin/SpeechQuality/release/SpeechQuality.dll"]
    logs = [work / "managed.jsonl"]
    with logs[0].open("wb") as output:
        run(*runner, assets, directory,
            *(["--stress"] if args.stress else []), *(args.modes or []), stdout=output)
    if args.swift:
        mac_comparison(work, directory, assets, find_ffmpeg(args.ffmpeg))
        logs.append(work / "swift.jsonl")
    report(logs, durations)


if __name__ == "__main__":
    main()
