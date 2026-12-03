#!/bin/bash
set -euo pipefail
# The signer uses a private umask. The staging root stays private via mktemp.
umask 022

project=$(cd "$(dirname "$0")/.." && pwd)
cd "$project"
source scripts/app-name.sh
source scripts/project-signing.sh
configure_fari_project_signing

local_identity=${TINYDICTATION_LOCAL_SIGN_IDENTITY:-}
distribution_identity=${TINYDICTATION_CODESIGN_IDENTITY:--}
default_output="$project/dist"
if [[ -n $local_identity ]]; then
    if [[ $distribution_identity != - ]]; then
        printf '%s\n' 'Choose either local or distribution signing.' >&2
        exit 2
    fi
    default_output="$project/.build/installed-release"
fi

scripts/prepare-engine.sh "$@"
ffmpeg_tools=$(scripts/prepare-ffmpeg.sh "$@")
sparkle_distribution=
sparkle_flags=()
if [[ -z $local_identity ]]; then
    sparkle_distribution=$(scripts/prepare-sparkle.sh)
    sparkle_flags=(-F "$sparkle_distribution" -framework Sparkle -Xlinker -rpath -Xlinker '@executable_path/../Frameworks')
fi

output_dir=${TINYDICTATION_OUTPUT_DIR:-"$default_output"}
destination="$output_dir/$APP_BUNDLE_NAME"
mkdir -p "$output_dir"
staging=$(mktemp -d "$output_dir/.bundle.XXXXXXXX")
cleanup() {
    if [[ -e $staging/Previous.app && ! -e $destination ]]; then
        if ! mv "$staging/Previous.app" "$destination"; then
            printf 'Previous app remains at %s/Previous.app\n' "$staging" >&2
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

bundle="$staging/$APP_BUNDLE_NAME"
content="$bundle/Contents"
mkdir -p "$content/MacOS" "$content/Helpers" "$content/Resources"

entry_flags=()
if [[ ! -f Sources/TinyDictation/main.swift ]]; then
    entry_flags+=(-parse-as-library)
fi
compile_app() {
    local target=$1 library_dir=$2 output=$3
    /usr/bin/swiftc -O -whole-module-optimization -swift-version 5 \
        -target "$target-apple-macosx14.0" -module-name TinyDictation \
        ${entry_flags[@]+"${entry_flags[@]}"} \
        -I Sources/CTinyASR -L "$library_dir" -ltinyasr -framework Security -Xlinker -S \
        ${sparkle_flags[@]+"${sparkle_flags[@]}"} \
        Sources/TinyDictation/*.swift -o "$output"
}

compile_mcp() {
    local target=$1 output=$2
    /usr/bin/swiftc -O -swift-version 5 -target "$target-apple-macosx14.0" -module-name FariMCP \
        Sources/FariMCP/main.swift -o "$output"
}

compile_media_guard() {
    local target=$1 output=$2
    /usr/bin/clang -O2 -Wall -Wextra -target "$target-apple-macosx14.0" \
        Sources/MediaToolGuard/main.c -o "$output"
}

compile_slice() {
    local target=$1 library_dir=$2
    compile_app "$target" "$library_dir" "$staging/TinyDictation-$target" &&
        compile_mcp "$target" "$staging/fari-mcp-$target" &&
        compile_media_guard "$target" "$staging/fari-media-$target"
}

if [[ ${1:-} == --universal ]]; then
    compile_slice arm64 .build/vendor/target/release &
    arm_pid=$!
    compile_slice x86_64 .build/vendor/target/x86_64-apple-darwin/release &
    intel_pid=$!
    failed=0
    wait "$arm_pid" || failed=1
    wait "$intel_pid" || failed=1
    ((failed == 0)) || exit 1
    /usr/bin/lipo -create "$staging/TinyDictation-arm64" "$staging/TinyDictation-x86_64" \
        -output "$content/MacOS/TinyDictation"
    for binary in fari-mcp fari-media; do
        /usr/bin/lipo -create "$staging/$binary-arm64" "$staging/$binary-x86_64" \
            -output "$content/Helpers/$binary"
    done
else
    compile_app arm64 .build/vendor/target/release "$content/MacOS/TinyDictation"
    compile_mcp arm64 "$content/Helpers/fari-mcp"
    compile_media_guard arm64 "$content/Helpers/fari-media"
fi
/usr/bin/install -m 755 "$ffmpeg_tools/ffmpeg" "$ffmpeg_tools/ffprobe" "$content/Helpers/"

/usr/bin/install -m 644 Info.plist "$content/Info.plist"
/usr/bin/plutil -replace CFBundleDisplayName -string "$APP_DISPLAY_NAME" "$content/Info.plist"
/usr/bin/plutil -replace CFBundleName -string "$APP_DISPLAY_NAME" "$content/Info.plist"
bundle_id=$(/usr/libexec/PlistBuddy -c 'Print CFBundleIdentifier' "$content/Info.plist")
if [[ -n $local_identity ]]; then
    bundle_id="$bundle_id.dev"
    /usr/bin/plutil -replace CFBundleIdentifier -string "$bundle_id" "$content/Info.plist"
    for key in SUFeedURL SUPublicEDKey SUVerifyUpdateBeforeExtraction SURequireSignedFeed \
        SUSignedFeedFailureExpirationInterval SUEnableAutomaticChecks SUAllowsAutomaticUpdates SUAutomaticallyUpdate; do
        /usr/bin/plutil -remove "$key" "$content/Info.plist"
    done
else
    mkdir "$content/Frameworks"
    /usr/bin/ditto --noacl "$sparkle_distribution/Sparkle.framework" "$content/Frameworks/Sparkle.framework"
    if ! /usr/bin/cmp -s "$sparkle_distribution/LICENSE" licenses/Sparkle-LICENSE.txt; then
        printf '%s\n' 'The packaged Sparkle license differs from the verified distribution.' >&2
        exit 1
    fi
    /usr/bin/install -m 644 licenses/Sparkle-LICENSE.txt "$content/Resources/"
fi
/usr/bin/swift scripts/make-icon.swift "$staging/AppIcon.iconset"
/usr/bin/iconutil -c icns "$staging/AppIcon.iconset" -o "$content/Resources/AppIcon.icns"
/usr/bin/install -m 644 Assets/Glong.png "$content/Resources/"
/usr/bin/install -m 644 .build/vendor/models/en-ru-uk.tzf .build/vendor/models/silero_vad.onnx "$content/Resources/"
/usr/bin/install -m 644 .build/vendor/source/LICENSE "$content/Resources/tinyASR-LICENSE.txt"
/usr/bin/install -m 644 TinyASR-NOTICE.txt "$content/Resources/TinyASR-NOTICE.txt"
/usr/bin/install -m 644 licenses/Silero-VAD-MIT.txt licenses/Rust-stdlib-COPYRIGHT.html "$content/Resources/"
/usr/bin/install -m 644 licenses/Sherpa-Diarization-NOTICE.txt "$content/Resources/"
/usr/bin/install -m 644 "$ffmpeg_tools/FFmpeg-LGPL-2.1.txt" licenses/FFmpeg-NOTICE.txt "$content/Resources/"

mkdir -p "$content/Resources/Giga" "$content/Resources/Runtime"
/usr/bin/install -m 755 scripts/giga-install.sh "$content/Resources/Giga/"
/usr/bin/install -m 644 scripts/giga-install.py scripts/giga-manifest.json licenses/GigaAM-MIT.txt "$content/Resources/Giga/"
/usr/bin/install -m 644 Runtime/giga_worker.py "$content/Resources/Runtime/"

helpers=(fari-mcp fari-media ffmpeg ffprobe)
project_architectures=(arm64)
if [[ ${1:-} == --universal ]]; then project_architectures+=(x86_64); fi
if [[ -n $sparkle_distribution ]]; then
    sparkle="$content/Frameworks/Sparkle.framework"
    sparkle_components="$sparkle/Versions/B"
    if [[ -n $fari_project_identity ]]; then
        sparkle_targets=("$sparkle_components/XPCServices/Installer.xpc" "$sparkle_components/XPCServices/Downloader.xpc"
                         "$sparkle_components/Autoupdate" "$sparkle_components/Updater.app" "$sparkle")
        sparkle_identifiers=(org.sparkle-project.InstallerLauncher org.sparkle-project.DownloaderService
                             org.sparkle-project.Autoupdate org.sparkle-project.Sparkle.Updater org.sparkle-project.Sparkle)
        for index in "${!sparkle_targets[@]}"; do
            component_flags=()
            if [[ $index == 1 ]]; then component_flags+=(--preserve-metadata=entitlements); fi
            fari_project_sign "${sparkle_targets[index]}" "${sparkle_identifiers[index]}" ${component_flags[@]+"${component_flags[@]}"}
            fari_project_verify "${sparkle_targets[index]}" "${sparkle_identifiers[index]}" "${project_architectures[@]}"
        done
    else
        sparkle_sign=(/usr/bin/codesign --force --sign "$distribution_identity" --options runtime)
        if [[ $distribution_identity == - ]]; then
            sparkle_sign+=(--timestamp=none)
        else
            sparkle_sign+=(--timestamp)
        fi
        "${sparkle_sign[@]}" "$sparkle_components/XPCServices/Installer.xpc"
        "${sparkle_sign[@]}" --preserve-metadata=entitlements "$sparkle_components/XPCServices/Downloader.xpc"
        "${sparkle_sign[@]}" "$sparkle_components/Autoupdate"
        "${sparkle_sign[@]}" "$sparkle_components/Updater.app"
        "${sparkle_sign[@]}" "$sparkle"
    fi
    /usr/bin/codesign --verify --strict --deep --all-architectures "$sparkle"
fi
if [[ -n $fari_project_identity ]]; then
    # Project certificates do not have the Team ID required by hardened library validation.
    for binary in "${helpers[@]}"; do
        helper_id="$bundle_id.${binary#fari-}"
        fari_project_sign "$content/Helpers/$binary" "$helper_id"
        fari_project_verify "$content/Helpers/$binary" "$helper_id" "${project_architectures[@]}"
    done
    fari_project_sign "$bundle" "$bundle_id" --entitlements Signing.entitlements
    fari_project_verify "$bundle" "$bundle_id" "${project_architectures[@]}"
elif [[ -n $local_identity ]]; then
    local_sign=(/usr/bin/codesign --force --sign "$local_identity" --timestamp=none --options runtime)
    "${local_sign[@]}" --identifier "$bundle_id.mcp" "$content/Helpers/fari-mcp"
    team=$(/usr/bin/codesign -d --verbose=4 "$content/Helpers/fari-mcp" 2>&1 | /usr/bin/sed -n 's/^TeamIdentifier=//p')
    if [[ ! $team =~ ^[A-Z0-9]{10}$ ]]; then
        printf '%s\n' 'Local signing requires an Apple code signing identity with a team.' >&2
        exit 1
    fi
    # Keep macOS permissions tied to the Apple team and bundle identifier across builds.
    team_anchor="anchor apple generic and certificate leaf[subject.OU] = \"$team\" and certificate 1[field.1.2.840.113635.100.6.2.1]"
    for binary in "${helpers[@]}"; do
        helper_id="$bundle_id.${binary#fari-}"
        "${local_sign[@]}" --identifier "$helper_id" \
            --requirements "=designated => identifier \"$helper_id\" and $team_anchor" "$content/Helpers/$binary"
    done
    "${local_sign[@]}" --entitlements Signing.entitlements \
        --requirements "=designated => identifier \"$bundle_id\" and $team_anchor" "$bundle"
elif [[ $distribution_identity == - ]]; then
    for binary in "${helpers[@]}"; do
        /usr/bin/codesign --force --sign - --timestamp=none \
            --identifier "$bundle_id.${binary#fari-}" "$content/Helpers/$binary"
    done
    /usr/bin/codesign --force --sign - --timestamp=none "$bundle"
else
    for binary in "${helpers[@]}"; do
        /usr/bin/codesign --force --sign "$distribution_identity" --timestamp --options runtime \
            --identifier "$bundle_id.${binary#fari-}" "$content/Helpers/$binary"
    done
    /usr/bin/codesign --force --sign "$distribution_identity" --timestamp --options runtime \
        --entitlements Signing.entitlements "$bundle"
fi

# ditto may preserve owner-only modes. Leave framework symlinks untouched.
/usr/bin/find -P "$bundle" -type d -exec /bin/chmod 0755 {} +
/usr/bin/find -P "$bundle" -type f \( -perm -0100 -o -perm -0010 -o -perm -0001 -o -name '*.dylib' \) \
    -exec /bin/chmod 0755 {} +
/usr/bin/find -P "$bundle" -type f ! -perm -0100 -exec /bin/chmod 0644 {} +

for binary in "${helpers[@]}"; do
    /usr/bin/codesign --verify --strict --all-architectures "$content/Helpers/$binary"
done
/usr/bin/codesign --verify --strict --deep --all-architectures "$bundle"

if [[ -e $destination ]]; then
    mv "$destination" "$staging/Previous.app"
fi
mv "$bundle" "$destination"
printf '%s\n' "$destination"
