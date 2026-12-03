#!/bin/bash
set -euo pipefail

project=$(cd "$(dirname "$0")/.." && pwd)
source "$project/scripts/sparkle-source.conf"

cache="$project/.build/sparkle"
filename="Sparkle-$SPARKLE_VERSION.tar.xz"
archive="$cache/vendor/$filename"
distribution="$cache/$SPARKLE_VERSION-$SPARKLE_SHA256"
framework="$distribution/Sparkle.framework"

verify_archive() {
    [[ -f $1 && $(/usr/bin/shasum -a 256 "$1" | /usr/bin/awk '{print $1}') == "$SPARKLE_SHA256" ]]
}

mkdir -p "$cache/vendor"
if ! verify_archive "$archive" || [[ ! -f $distribution/.verified ]]; then
    work=$(mktemp -d "$cache/.prepare.XXXXXXXX")
    trap '/usr/bin/python3 -c "import shutil, sys; shutil.rmtree(sys.argv[1])" "$work"' EXIT
    if ! verify_archive "$archive"; then
        /usr/bin/curl -fSLs --retry 3 --max-time 120 -o "$work/$filename" "$SPARKLE_SOURCE_URL"
        if ! verify_archive "$work/$filename"; then
            printf 'Checksum mismatch for %s\n' "$filename" >&2
            exit 1
        fi
        /bin/mv -f "$work/$filename" "$archive"
    fi

    mkdir "$work/distribution"
    /usr/bin/tar -xf "$archive" -C "$work/distribution" ./Sparkle.framework ./bin ./LICENSE
    /usr/bin/touch "$work/distribution/.verified"
    /usr/bin/python3 - "$work/distribution" "$distribution" <<'PY'
import os
import sys

try:
    os.rename(sys.argv[1], sys.argv[2])
except OSError:
    if not os.path.isfile(os.path.join(sys.argv[2], ".verified")):
        raise
PY
fi

verify_universal() {
    local slices
    slices=" $(/usr/bin/lipo -archs "$1") "
    if [[ $slices != *" arm64 "* || $slices != *" x86_64 "* ]]; then
        printf 'Sparkle artifact is missing a required architecture: %s\n' "$1" >&2
        exit 1
    fi
}

# Match the cached release tools and framework executables to the verified archive.
/usr/bin/python3 - "$archive" "$distribution" <<'PY'
from pathlib import Path
import sys
import tarfile

archive, destination = sys.argv[1:]
root = Path(destination)
with tarfile.open(archive, "r|xz") as source:
    for member in source:
        path = member.name.removeprefix("./")
        if not member.isfile() or not member.mode & 0o111:
            continue
        if not path.startswith(("bin/", "Sparkle.framework/")):
            continue
        archived = source.extractfile(member)
        if archived is None or archived.read() != (root / path).read_bytes():
            raise SystemExit(f"Sparkle artifact differs from the verified release: {path}")
PY

verify_universal "$framework/Versions/B/Sparkle"
for tool in generate_keys sign_update generate_appcast BinaryDelta; do
    verify_universal "$distribution/bin/$tool"
    /usr/bin/codesign --verify --strict --all-architectures "$distribution/bin/$tool"
done
/usr/bin/codesign --verify --strict --all-architectures "$framework/Versions/B/Autoupdate"
/usr/bin/codesign --verify --strict --deep --all-architectures "$framework/Versions/B/Updater.app"
/usr/bin/codesign --verify --strict --deep --all-architectures "$framework"

printf '%s\n' "$distribution"
