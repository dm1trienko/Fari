#!/usr/bin/env bash
# Build the same Windows tools on macOS and Linux. Only local audio/video files.
set -euo pipefail
root="$(cd "$(dirname "$0")/../.." && pwd)"
cd "$root"
. scripts/ffmpeg-source.conf
out="${1:?Pass the destination directory}"
case "${FARI_ARCH:-x64}" in
    x64) cpu=x86_64 ;;
    x86) cpu=i686 ;;
    *) echo "Use FARI_ARCH=x86 or x64" >&2; exit 1 ;;
esac
prefix="$cpu-w64-mingw32-"
mkdir -p "$out"/{Media,licenses}
out=$(cd "$out" && pwd)
cache="$root/.build/win/media"
mkdir -p "$cache"
cd "$cache"
digest() {
    if command -v sha256sum >/dev/null; then sha256sum "$1"; else shasum -a 256 "$1"; fi | cut -d' ' -f1
}
fetch() {
    local url="$1" file="$2" hash="$3"
    if [ ! -f "$file" ] || [ "$(digest "$file")" != "$hash" ]; then
        curl --fail --location --silent --show-error --retry 4 --max-time 600 -o "$file.part" "$url"
        test "$(digest "$file.part")" = "$hash" || { echo "Checksum mismatch for $file" >&2; exit 1; }
        mv "$file.part" "$file"
    fi
}
case "$(uname -s)-$(uname -m)" in
    Darwin-*) tool=macos-universal; sha=b4351e7d29b9b0a706802a29e9006b0c617e06608d8d781d521d463c783bf46c ;;
    Linux-x86_64) tool=ubuntu-22.04-x86_64; sha=7f4e94c4c3a22644d55d161c15c3c0cb4aae2373a83af87e460bb8c0af7058be ;;
    *) echo "Use a macOS or Linux x64 build host" >&2; exit 1 ;;
esac
llvm="llvm-mingw-20261215-ucrt-$tool"
fetch "https://github.com/mstorsjo/llvm-mingw/releases/download/20261215/$llvm.tar.xz" "$llvm.tar.xz" "$sha"
archive="ffmpeg-$FFMPEG_VERSION.tar.xz"
if [ -f "$root/vendor/ffmpeg/$archive" ]; then
    test "$(digest "$root/vendor/ffmpeg/$archive")" = "$FFMPEG_SHA256" || { echo "Invalid FFmpeg source" >&2; exit 1; }
    cp "$root/vendor/ffmpeg/$archive" "$archive"
fi
fetch "$FFMPEG_SOURCE_URL" "$archive" "$FFMPEG_SHA256"
if [ ! -x "$llvm/bin/${prefix}clang" ]; then tar -xf "$llvm.tar.xz"; fi
if [ ! -x "ffmpeg-$FFMPEG_VERSION/configure" ]; then tar -xf "ffmpeg-$FFMPEG_VERSION.tar.xz"; fi
export PATH="$cache/$llvm/bin:$PATH"
mkdir -p "build-$cpu"
cd "build-$cpu"
src="$cache/ffmpeg-$FFMPEG_VERSION"
flags=(
    --arch="$cpu" --target-os=mingw32 --enable-cross-compile --cross-prefix="$prefix"
    --cc="${prefix}clang" --cxx="${prefix}clang++"
    --extra-ldflags=-Wl,--no-insert-timestamp
    --disable-autodetect --enable-static --disable-shared --disable-nonfree --disable-gpl --disable-version3
    --disable-network --disable-doc --disable-debug --disable-avdevice --disable-ffplay --disable-x86asm
    --disable-hwaccels --disable-everything --disable-iconv --enable-protocol=file,pipe,fd
    --enable-demuxer=avi,wav,w64,mov,matroska,mp3,ogg,flac,aiff,asf,asf_o,mpegps,mpegts,aac,ac3,eac3,amr,caf,ape,mpc,mpc8,tta,wv,au,flv,dts,pcm_s16le,pcm_f32le
    --enable-parser=aac,aac_latm,ac3,dca,flac,mpegaudio,opus,vorbis
    --enable-decoder=aac,aac_latm,ac3,eac3,alac,amrnb,amrwb,ape,dca,flac,mp1,mp2,mp3,mp3float,opus,vorbis,speex,wavpack,wmav1,wmav2,wmapro,wmalossless,wmavoice,mpc7,mpc8,tta,qdm2,nellymoser
    --enable-decoder=pcm_f32le,pcm_f32be,pcm_f64le,pcm_f64be,pcm_s8,pcm_u8,pcm_s16le,pcm_s16be,pcm_s24le,pcm_s24be,pcm_s32le,pcm_s32be,pcm_alaw,pcm_mulaw,adpcm_ima_wav,adpcm_ima_qt,adpcm_ms
    --enable-encoder=aac,flac,pcm_f32le,pcm_s16le --enable-muxer=wav,flac,mp4,ipod,mov,pcm_f32le,pcm_s16le,null
    --enable-filter=abuffer,abuffersink,anull,aresample,aformat,atrim,asetpts,pan,volume,concat,format,null,scale,trim
)
"$src/configure" "${flags[@]}" >configure.log 2>&1 || { tail -50 configure.log; exit 1; }
make -j"${FARI_BUILD_JOBS:-4}" ffmpeg.exe ffprobe.exe >build.log 2>&1 || { tail -60 build.log; exit 1; }
for name in ffmpeg ffprobe; do
    "${prefix}strip" "$name.exe" -o "$out/Media/$name.exe"
    test -s "$out/Media/$name.exe"
done
cp "$src/COPYING.LGPLv2.1" "$out/licenses/FFmpeg-LGPL-2.1.txt"
{
    printf 'FFmpeg %s\n%s\nSHA256 %s\n' "$FFMPEG_VERSION" "$FFMPEG_SOURCE_URL" "$FFMPEG_SHA256"
    printf 'Unmodified FFmpeg, built as standalone programs. Rebuild or replace Media/ffmpeg.exe and Media/ffprobe.exe.\n'
    printf 'Configuration: %s\n' "${flags[*]}"
} > "$out/licenses/FFmpeg-NOTICE.txt"
echo "Prepared Windows media tools."
