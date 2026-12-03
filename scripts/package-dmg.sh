#!/bin/bash
set -euo pipefail
# Build a publicly readable image inside a private staging directory.
umask 022

project=$(cd "$(dirname "$0")/.." && pwd)
cd "$project"
source scripts/app-name.sh
source scripts/ffmpeg-source.conf
/usr/bin/env -u TINYDICTATION_LOCAL_SIGN_IDENTITY scripts/build.sh "$@"

output_dir=${TINYDICTATION_OUTPUT_DIR:-"$project/dist"}
app="$output_dir/$APP_BUNDLE_NAME"
version=$(/usr/libexec/PlistBuddy -c 'Print CFBundleShortVersionString' "$app/Contents/Info.plist")
suffix=""
if [[ ${1:-} == --universal ]]; then
    suffix="-Universal"
fi
file="$APP_ARTIFACT_NAME-$version$suffix.dmg"
staging=$(mktemp -d "$output_dir/.dmg.XXXXXXXX")
mount_dir="$staging/mounted"
mounted=false
cleanup() {
    if $mounted; then
        if ! /usr/bin/hdiutil detach -quiet "$mount_dir"; then
            printf 'Could not detach the installer. Staging retained at %s\n' "$staging" >&2
            return
        fi
    fi
    /usr/bin/python3 - "$staging" <<'PY'
import shutil
import sys

shutil.rmtree(sys.argv[1])
PY
}
trap cleanup EXIT

if [[ -n ${FARI_NOTARY_PROFILE:-} ]]; then
    [[ ${TINYDICTATION_CODESIGN_IDENTITY:--} != - ]] || {
        printf 'App notarization requires a Developer ID signing identity.\n' >&2
        exit 1
    }
    notary_args=(--keychain-profile "$FARI_NOTARY_PROFILE")
    if [[ -n ${FARI_NOTARY_KEYCHAIN:-} ]]; then
        notary_args+=(--keychain "$FARI_NOTARY_KEYCHAIN")
    fi
    app_archive="$staging/$APP_ARTIFACT_NAME-app-notary.zip"
    /usr/bin/ditto -c -k --sequesterRsrc --keepParent "$app" "$app_archive"
    notary_result=$(/usr/bin/xcrun notarytool submit "$app_archive" "${notary_args[@]}" --wait --output-format json)
    if ! /usr/bin/jq -e '.status == "Accepted"' <<< "$notary_result" >/dev/null; then
        printf 'Apple did not accept the Fari app archive for notarization.\n' >&2
        /usr/bin/jq -r '"Notarization submission: " + (.id // "unknown")' <<< "$notary_result" >&2
        exit 1
    fi
    /usr/bin/xcrun stapler staple "$app" >&2
    /usr/bin/xcrun stapler validate "$app" >&2
fi

source="$staging/$APP_ARTIFACT_NAME-source"
image="$staging/image"
materials="$image/Материалы"
layout_cache="$project/.build/dmg-layout"
artwork="$source/Assets/Installer"
mkdir -p "$source/vendor/tinyasr" "$source/scripts" "$source/Runtime" "$artwork" "$materials" "$image/.background" "$image/.fseventsd" "$mount_dir"
# The read-only distribution volume never needs a local file-event journal.
touch "$image/.fseventsd/no_log"
for item in Package.swift Info.plist Signing.entitlements LICENSE TinyASR-NOTICE.txt Sources licenses; do
    /usr/bin/ditto --noextattr --norsrc "$project/$item" "$source/$item"
done
for public in docs .github/workflows; do
    if [[ -d "$project/$public" ]]; then
        mkdir -p "$source/$(dirname "$public")"
        /usr/bin/ditto --noextattr --norsrc "$project/$public" "$source/$public"
    fi
done
for script in scripts/*; do
    if [[ -f $script ]]; then
        /usr/bin/ditto --noextattr --norsrc "$script" "$source/$script"
    fi
done
/usr/bin/install -m 644 Runtime/giga_worker.py "$source/Runtime/"
/usr/bin/install -m 644 Assets/Glong.png "$source/Assets/"
for item in README.md DESIGN.md RELEASING.md .gitignore; do
    if [[ -f $project/$item ]]; then
        /usr/bin/install -m 644 "$project/$item" "$source/$item"
    fi
done
while read -r checksum relative_path; do
    upstream="$project/.build/vendor/source/$relative_path"
    if [[ $(git hash-object --no-filters "$upstream") != "$checksum" ]]; then
        printf 'Git blob mismatch for %s\n' "$relative_path" >&2
        exit 1
    fi
    mkdir -p "$source/vendor/tinyasr/$(dirname "$relative_path")"
    /usr/bin/install -m 644 "$upstream" "$source/vendor/tinyasr/$relative_path"
done < scripts/tinyasr-files.sha1
ffmpeg_archive="ffmpeg-$FFMPEG_VERSION.tar.xz"
ffmpeg_source="$project/.build/ffmpeg/downloads/$ffmpeg_archive"
if [[ $(/usr/bin/shasum -a 256 "$ffmpeg_source" | /usr/bin/awk '{print $1}') != "$FFMPEG_SHA256" ]]; then
    printf 'Checksum mismatch for %s\n' "$ffmpeg_archive" >&2
    exit 1
fi
mkdir -p "$source/vendor/ffmpeg"
/usr/bin/install -m 644 "$ffmpeg_source" "$source/vendor/ffmpeg/"
/usr/bin/install -m 644 "$app/Contents/Resources/FFmpeg-LGPL-2.1.txt" "$source/licenses/"
sparkle_license="$app/Contents/Resources/Sparkle-LICENSE.txt"
if [[ -f $sparkle_license ]]; then
    /usr/bin/install -m 644 "$sparkle_license" "$source/licenses/"
    /usr/bin/install -m 644 "$sparkle_license" "$materials/"
elif [[ -d "$app/Contents/Frameworks/Sparkle.framework" ]]; then
    printf 'Missing license for the bundled Sparkle framework.\n' >&2
    exit 1
fi

/usr/bin/python3 scripts/dmg-layout.py --prepare "$layout_cache" "$source/vendor/dmg-layout"
/usr/bin/swift scripts/make-dmg-artwork.swift "$artwork" "$APP_DISPLAY_NAME" "$materials"
/usr/bin/tiffutil -cathidpicheck "$artwork/background.png" "$artwork/background@2x.png" -out "$image/.background/Fari.tiff"

printf '%s|%s\n' "$APP_DISPLAY_NAME" "$APP_ARTIFACT_NAME" > "$source/scripts/release-brand.conf"
/usr/bin/find "$source" -type f -name .DS_Store -delete
/usr/bin/ditto -c -k --norsrc --keepParent "$source" "$materials/$APP_ARTIFACT_NAME-source.zip"
/usr/bin/ditto --noacl "$app" "$image/$APP_BUNDLE_NAME"
ln -s /Applications "$image/Applications"
architecture='чипом Apple'
if [[ ${1:-} == --universal ]]; then
    architecture='процессором Intel или чипом Apple'
fi
/usr/bin/python3 - "$APP_DISPLAY_NAME" "$architecture" "$materials/Начало работы.txt" <<'PY_README'
import sys
from pathlib import Path

name, architecture, destination = sys.argv[1:]
guide = Path("scripts/first-launch.txt").read_text(encoding="utf-8")
Path(destination).write_text(guide.replace("__APP_NAME__", name).replace("__ARCHITECTURE__", architecture), encoding="utf-8")
PY_README
/usr/bin/install -m 644 LICENSE "$materials/LICENSE.txt"
/usr/bin/install -m 644 TinyASR-NOTICE.txt "$materials/TinyASR-NOTICE.txt"
/usr/bin/install -m 644 "$app/Contents/Resources/FFmpeg-LGPL-2.1.txt" licenses/FFmpeg-NOTICE.txt "$materials/"

writable="$staging/layout.dmg"
/usr/bin/hdiutil create -quiet -fs HFS+ -volname "$APP_DISPLAY_NAME" -srcfolder "$image" -format UDRW "$writable"
/usr/bin/hdiutil attach -quiet -noautoopen -nobrowse -owners off -mountpoint "$mount_dir" "$writable"
mounted=true
/usr/bin/python3 scripts/dmg-layout.py "$layout_cache" "$mount_dir" "$APP_DISPLAY_NAME"
/usr/bin/hdiutil detach -quiet "$mount_dir"
mounted=false
/usr/bin/hdiutil convert -quiet "$writable" -format UDZO -imagekey zlib-level=9 -o "$staging/$file"
/bin/chmod 0644 "$staging/$file"
if [[ -n ${FARI_PROJECT_SIGN_IDENTITY:-} ]]; then
    source scripts/project-signing.sh
    configure_fari_project_signing
    bundle_id=$(/usr/libexec/PlistBuddy -c 'Print CFBundleIdentifier' "$app/Contents/Info.plist")
    fari_project_sign "$staging/$file" "$bundle_id.dmg"
    fari_project_verify "$staging/$file" "$bundle_id.dmg"
elif [[ ${TINYDICTATION_CODESIGN_IDENTITY:--} != - ]]; then
    /usr/bin/codesign --force --sign "$TINYDICTATION_CODESIGN_IDENTITY" --timestamp "$staging/$file"
fi
/usr/bin/hdiutil verify -quiet "$staging/$file"
mv -f "$staging/$file" "$output_dir/$file"
printf '%s\n' "$output_dir/$file"
