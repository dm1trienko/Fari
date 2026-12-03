#!/bin/bash
set -euo pipefail

project=$(cd "$(dirname "$0")/.." && pwd)
cd "$project"
source scripts/ffmpeg-source.conf

if [[ $# -gt 1 || ( $# -eq 1 && $1 != --universal ) ]]; then
    printf '%s\n' 'Usage: scripts/prepare-ffmpeg.sh [--universal]' >&2
    exit 2
fi

cache="$project/.build/ffmpeg"
filename="ffmpeg-$FFMPEG_VERSION.tar.xz"
archive="$cache/downloads/$filename"
shipped_archive="$project/vendor/ffmpeg/$filename"
sdk=$(/usr/bin/xcrun --sdk macosx --show-sdk-path)
stamp=$(printf '%s\n' "$FFMPEG_SHA256" "${1:-arm64}" "$sdk" "$(/usr/bin/clang --version)" \
    "$(/usr/bin/shasum -a 256 "$0" | /usr/bin/awk '{print $1}')" | /usr/bin/shasum -a 256 | /usr/bin/awk '{print $1}')
artifacts="$cache/$stamp"
valid_archive() {
    [[ -f $1 && $(/usr/bin/shasum -a 256 "$1" | /usr/bin/awk '{print $1}') == "$FFMPEG_SHA256" ]]
}

mkdir -p "$cache/downloads"
if [[ ! -x $artifacts/ffmpeg || ! -x $artifacts/ffprobe ]] || ! valid_archive "$archive"; then
    work=$(mktemp -d "$cache/.compile.XXXXXXXX")
    cleanup() {
        /usr/bin/python3 - "$work" <<'PY'
import shutil
import sys

shutil.rmtree(sys.argv[1])
PY
    }
    trap cleanup EXIT

    if ! valid_archive "$archive"; then
        if [[ -f $shipped_archive ]]; then
            /bin/cp "$shipped_archive" "$work/$filename"
        else
            /usr/bin/curl -fSLs --retry 3 --max-time 180 -o "$work/$filename" "$FFMPEG_SOURCE_URL"
        fi
        if ! valid_archive "$work/$filename"; then
            printf 'Checksum mismatch for %s\n' "$filename" >&2
            exit 1
        fi
        /bin/mv -f "$work/$filename" "$archive"
    fi

    /usr/bin/tar -xf "$archive" -C "$work"
    upstream="$work/ffmpeg-$FFMPEG_VERSION"
    jobs=$(/usr/sbin/sysctl -n hw.logicalcpu)
    (( jobs > 10 )) && jobs=10
    if [[ ${1:-} == --universal ]]; then
        jobs=$(( (jobs + 1) / 2 ))
    fi

    compile() (
        target=$1
        arch=$target
        if [[ $target == arm64 ]]; then arch=aarch64; fi
        mkdir "$work/$target"
        cd "$work/$target"
        "$upstream/configure" \
            --arch="$arch" --target-os=darwin --enable-cross-compile --sysroot="$sdk" \
            --cc=/usr/bin/clang --host-cc=/usr/bin/clang \
            --extra-cflags="-arch $target -mmacosx-version-min=14.0" \
            --extra-ldflags="-arch $target -mmacosx-version-min=14.0" \
            --extra-libs=-liconv --disable-autodetect --enable-zlib --enable-bzlib --enable-iconv \
            --enable-static --disable-shared --disable-gpl --disable-nonfree --disable-version3 \
            --disable-doc --disable-debug --disable-ffplay --disable-avdevice --disable-hwaccels \
            --disable-network --disable-protocols --enable-protocol=file,fd,pipe \
            --disable-encoders --enable-encoder=pcm_f32le,pcm_s16le \
            --disable-muxers --enable-muxer=pcm_f32le,pcm_s16le,wav,null \
            --disable-filters --enable-filter=abuffer,abuffersink,aformat,anull,aresample,atrim,asetpts,concat,format,null,scale,trim \
            --disable-x86asm > configure.log 2>&1 || { cat configure.log >&2; exit 1; }
        /usr/bin/make -j "$jobs" ffmpeg ffprobe > make.log 2>&1 || { /usr/bin/tail -100 make.log >&2; exit 1; }
    )

    compile arm64 &
    arm_pid=$!
    intel_pid=
    if [[ ${1:-} == --universal ]]; then
        compile x86_64 &
        intel_pid=$!
    fi
    failed=0
    wait "$arm_pid" || failed=1
    if [[ -n $intel_pid ]]; then wait "$intel_pid" || failed=1; fi
    (( failed == 0 )) || exit 1

    mkdir "$work/artifacts"
    for binary in ffmpeg ffprobe; do
        if [[ ${1:-} == --universal ]]; then
            /usr/bin/lipo -create "$work/arm64/$binary" "$work/x86_64/$binary" -output "$work/artifacts/$binary"
        else
            /usr/bin/install -m 755 "$work/arm64/$binary" "$work/artifacts/$binary"
        fi
    done
    /usr/bin/install -m 644 "$upstream/COPYING.LGPLv2.1" "$work/artifacts/FFmpeg-LGPL-2.1.txt"
    # A parallel build of the same configuration may have published these exact artifacts first.
    /usr/bin/python3 - "$work/artifacts" "$artifacts" <<'PY'
import os
import sys

try:
    os.rename(sys.argv[1], sys.argv[2])
except OSError:
    if not os.path.isfile(os.path.join(sys.argv[2], "FFmpeg-LGPL-2.1.txt")):
        raise
PY
fi

printf '%s\n' "$artifacts"
