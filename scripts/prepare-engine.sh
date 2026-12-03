#!/bin/bash
set -euo pipefail

project=$(cd "$(dirname "$0")/.." && pwd)
vendor="$project/.build/vendor"
rust_version=1.100.1
rust_date=2026-11-27
rust_target=aarch64-apple-darwin
toolchain="$vendor/rust-$rust_version"
tinyasr_commit=58079749c5b6b7a42b5fba3a7d14f9e65af2baa1
intel_target=x86_64-apple-darwin

if [[ $# -gt 1 || ( $# -eq 1 && $1 != --universal ) ]]; then
    printf '%s\n' 'Usage: scripts/prepare-engine.sh [--universal]' >&2
    exit 2
fi

if [[ $(uname -m) != arm64 || $(uname -s) != Darwin ]]; then
    printf '%s\n' 'This build uses the pinned Apple Silicon macOS toolchain.' >&2
    exit 1
fi

mkdir -p "$vendor/downloads" "$vendor/source" "$vendor/models" "$toolchain"

fetch_rust_component() {
    local component=$1 checksum=$2 target=${3:-$rust_target} name archive
    name="$component-$rust_version-$target"
    archive="$vendor/downloads/$name.tar.xz"
    if [[ ! -f $archive ]] || [[ $(shasum -a 256 "$archive" | cut -d ' ' -f 1) != "$checksum" ]]; then
        printf 'Downloading %s\n' "$name"
        curl -fLSs --retry 3 --max-time 240 -o "$archive.part" \
            "https://static.rust-lang.org/dist/$rust_date/$name.tar.xz"
        if [[ $(shasum -a 256 "$archive.part" | cut -d ' ' -f 1) != "$checksum" ]]; then
            printf 'Checksum mismatch for %s\n' "$name" >&2
            exit 1
        fi
        mv -f "$archive.part" "$archive"
    fi
}

install_rust_component() {
    local name="$1-$rust_version-$2" unpack
    unpack=$(mktemp -d "$vendor/downloads/.unpack.XXXXXXXX")
    local result=0
    if tar -xf "$vendor/downloads/$name.tar.xz" -C "$unpack"; then
        bash "$unpack/$name/install.sh" --prefix="$toolchain" --disable-ldconfig || result=$?
    else
        result=$?
    fi
    /usr/bin/python3 - "$unpack" <<'PY_CLEANUP'
import shutil
import sys

shutil.rmtree(sys.argv[1])
PY_CLEANUP
    return "$result"
}

prepare_toolchain() {
    local component
    if [[ -f $toolchain/.ready ]] && [[ -x $toolchain/bin/cargo ]] && [[ -x $toolchain/bin/rustc ]]; then
        return
    fi

    fetch_rust_component rustc 48a4996564c1abca4cc127fb6c4a074fa3f30a5a4e28541352410507dd994201 &
    local compiler_pid=$!
    fetch_rust_component rust-std 8095a1b29a4ea8cc9233515a47aacc7708c2ff79a5b9b914242ce4dff1627b84 &
    local std_pid=$!
    fetch_rust_component cargo cac3f5071773bce283547d7077c6503762d416f30eaf6cfdb0fca7664bd1887f &
    local cargo_pid=$!
    local failed=0
    wait "$compiler_pid" || failed=1
    wait "$std_pid" || failed=1
    wait "$cargo_pid" || failed=1
    ((failed == 0)) || return 1

    for component in rustc rust-std cargo; do
        install_rust_component "$component" "$rust_target"
    done
    "$toolchain/bin/rustc" --version
    touch "$toolchain/.ready"
}

prepare_source() {
    local checksum relative_path local_path shipped_path
    while read -r checksum relative_path; do
        local_path="$vendor/source/$relative_path"
        if [[ -f $local_path ]] && [[ $(git hash-object --no-filters "$local_path") == "$checksum" ]]; then
            continue
        fi
        mkdir -p "$(dirname "$local_path")"
        shipped_path="$project/vendor/tinyasr/$relative_path"
        if [[ -f $shipped_path ]]; then
            cp "$shipped_path" "$local_path.part"
        else
            curl -fLSs --retry 3 --max-time 120 -o "$local_path.part" \
                "https://raw.githubusercontent.com/dkaraush/tinyasr/$tinyasr_commit/$relative_path"
        fi
        if [[ $(git hash-object --no-filters "$local_path.part") != "$checksum" ]]; then
            printf 'Git blob mismatch for %s\n' "$relative_path" >&2
            exit 1
        fi
        mv -f "$local_path.part" "$local_path"
    done < "$project/scripts/tinyasr-files.sha1"

    local model
    for model in en-ru-uk.tzf silero_vad.onnx; do
        if [[ ! -f $vendor/models/$model || $vendor/source/models/$model.gz -nt $vendor/models/$model ]]; then
            gzip -dc "$vendor/source/models/$model.gz" > "$vendor/models/$model.part"
            mv -f "$vendor/models/$model.part" "$vendor/models/$model"
        fi
    done
}

prepare_toolchain &
toolchain_pid=$!
prepare_source &
source_pid=$!
failed=0
wait "$toolchain_pid" || failed=1
wait "$source_pid" || failed=1
((failed == 0)) || exit 1

export RUSTC="$toolchain/bin/rustc"
export CARGO_HOME="$vendor/cargo-home"
export CARGO_TARGET_DIR="$vendor/target"
export MACOSX_DEPLOYMENT_TARGET=14.0
cargo_options=(--manifest-path "$vendor/source/Cargo.toml" --offline --release --features c-api)
"$toolchain/bin/cargo" build "${cargo_options[@]}"

if [[ ${1:-} == --universal ]]; then
    if ! compgen -G "$toolchain/lib/rustlib/$intel_target/lib/libstd-*.rlib" > /dev/null; then
        fetch_rust_component rust-std c3e882195d02fc6af0444a67e2929431f041d867ca1018a853acb61052108c4c "$intel_target"
        install_rust_component rust-std "$intel_target"
    fi
    "$toolchain/bin/cargo" build "${cargo_options[@]}" --target "$intel_target"
fi
