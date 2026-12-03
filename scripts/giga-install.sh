#!/bin/bash
# GigaAM is optional and its runtime is private to Fari.
set -Eeuo pipefail
umask 077

if [[ $# != 2 || ( "$1" != gigaam-v4 && "$1" != gigaam-multilingual-v2 ) || "$2" != /* ]]; then
    printf '%s\n' '{"message":"Не удалось начать установку GigaAM.","fraction":null,"error":true}'
    exit 2
fi

model="$1"
root="$2"
resources="$(cd -- "$(/usr/bin/dirname -- "$0")" && pwd -P)"
architecture="$(/usr/bin/uname -m)"
uv_version="0.13.10"
python_version="3.11.15"

case "$architecture" in
    arm64)
        triple="aarch64-apple-darwin"
        archive_sha="e419bf07533bdbf48795fc793601c834dd79db57a8c49ce8e25cfe3a8639958d"
        binary_sha="4ff271e49765b1d8ed72cfbf720401941efccac6b2997ce87bb05ee790312ab3"
        ;;
    x86_64)
        triple="x86_64-apple-darwin"
        archive_sha="153e03197588204c04fc4c81cc4bafbfa4280222a385e4ee36a87aeec0ae63b4"
        binary_sha="4ae0c9d36977fe47218549301930c4f7f9cf6706a9a30d75ad23ed496769d589"
        ;;
    *)
        printf '%s\n' '{"message":"Эта архитектура Mac не поддерживается моделями GigaAM.","fraction":null,"error":true}'
        exit 1
        ;;
esac

runtime="$root/runtime-$architecture"
uv="$runtime/tools/uv-$uv_version"
package="uv-$triple"
staging=""
stage="папку для модели"

cleanup() {
    if [[ -n "$staging" ]]; then /bin/rm -rf -- "$staging"; fi
}

failed() {
    printf '{"message":"Не удалось подготовить %s. Проверь интернет, свободное место и повтори установку.","fraction":null,"error":true}\n' "$stage"
}

sha256() {
    /usr/bin/shasum -a 256 -- "$1" | /usr/bin/awk '{ print $1 }'
}

isolated() {
    /usr/bin/env -i HOME="$HOME" PATH="/usr/bin:/bin:/usr/sbin:/sbin" TMPDIR="${TMPDIR:-/tmp}" \
        LANG="en_US.UTF-8" LC_ALL="en_US.UTF-8" \
        UV_PYTHON_INSTALL_DIR="$runtime/python" UV_CACHE_DIR="$runtime/cache" \
        UV_NO_CONFIG=1 UV_SYSTEM_CERTS=1 UV_NO_PROGRESS=1 UV_PYTHON_DOWNLOADS=manual "$@"
}

trap cleanup EXIT
trap failed ERR
trap 'exit 130' INT
trap 'exit 143' TERM
/bin/mkdir -p "$runtime/tools"

stage="проверенный загрузчик uv"
if [[ ! -x "$uv" ]] || [[ "$(sha256 "$uv")" != "$binary_sha" ]]; then
    printf '%s\n' '{"message":"Загружаю установщик Python","fraction":null}'
    staging="$(/usr/bin/mktemp -d "$runtime/.setup.XXXXXXXX")"
    archive="$staging/uv.tar.gz"
    /usr/bin/curl -q --fail --silent --show-error --location --retry 2 --connect-timeout 25 --max-time 180 \
        --proto '=https' --proto-redir '=https' --output "$archive" \
        "https://releases.astral.sh/github/uv/releases/download/$uv_version/$package.tar.gz"
    if [[ "$(sha256 "$archive")" != "$archive_sha" ]]; then
        failed
        exit 1
    fi
    /usr/bin/tar -xzf "$archive" -C "$staging" "$package/uv"
    if [[ "$(sha256 "$staging/$package/uv")" != "$binary_sha" ]]; then
        failed
        exit 1
    fi
    /bin/mv -f -- "$staging/$package/uv" "$uv"
fi

stage="локальный Python"
printf '%s\n' '{"message":"Проверяю локальный Python","fraction":null}'
isolated "$uv" python install --no-bin --managed-python "$python_version" >&2
python="$(isolated "$uv" python find --managed-python "$python_version")"
if [[ "$python" != "$runtime/python/"* || ! -x "$python" ]]; then
    failed
    exit 1
fi

# Python emits its own error and progress lines. Avoid a duplicate shell error on its exit.
trap - ERR
isolated "$python" -I -u "$resources/giga-install.py" "$model" "$root" --uv "$uv" --runtime "$runtime"
