#!/bin/bash
set +x +a
set -euo pipefail

project=$(cd "$(dirname "$0")/.." && pwd)
cd "$project"
source scripts/app-name.sh
repository=dm1trienko/Fari
release_url="https://github.com/$repository/releases"
format="$project/scripts/release-feed.py"
python=/usr/bin/python3
plistbuddy=/usr/libexec/PlistBuddy
sparkle_account=Fari
unset signing_seed
signing_seed=${SPARKLE_PRIVATE_KEY:-}
unset SPARKLE_PRIVATE_KEY

fail() { printf '%s\n' "$*" >&2; exit 1; }

usage() {
    cat <<'HELP'
Usage:
  scripts/release.sh prepare [vVERSION] [--dmg PATH | --build] [--ad-hoc]
                             [--notary-profile NAME] [--notes MARKDOWN]
  scripts/release.sh draft PREPARED_DIRECTORY [--target COMMIT_SHA]

Prepare verifies an existing Universal DMG from dist or builds a fresh one.
Developer ID is required unless --ad-hoc is explicit. Optional notarization
uses an existing notarytool Keychain profile and happens before Sparkle signing.

The Sparkle key is read from the Fari login Keychain account by default.
GitHub Actions provides SPARKLE_PRIVATE_KEY as the exported base64 Sparkle seed.

Draft uploads the prepared DMG and appcast.xml to dm1trienko/Fari. It never
publishes a release, replaces an asset, or moves an existing tag.
HELP
}

staging=""
mounting=""
cleanup() {
    if [[ -n $mounting ]] && ! /usr/bin/hdiutil detach -quiet "$mounting"; then
        printf 'The temporary release image is still mounted at %s.\n' "$mounting" >&2
        return
    fi
    if [[ -n $staging ]]; then /bin/rm -rf -- "$staging"; fi
}
trap cleanup EXIT

verify_developer_id() {
    /usr/bin/codesign --verify --strict \
        -R='anchor apple generic and certificate leaf[field.1.2.840.113635.100.6.1.13] exists' "$1"
}

verified_sparkle() {
    [[ -x $project/scripts/prepare-sparkle.sh ]] || fail "Sparkle bootstrap is missing."
    "$project/scripts/prepare-sparkle.sh"
}

run_signer() {
    if [[ -z $signing_seed ]]; then
        "$@" --account "$sparkle_account" >&2
    else
        # Sparkle's own diagnostics can include malformed key input. Keep all
        # seed-mode output out of logs, and provide the seed on stdin each time.
        if ! printf '%s\n' "$signing_seed" | \
            (cd "$staging"; "$@" --ed-key-file -) >/dev/null 2>&1; then
            fail "Sparkle signing or verification failed. Check the key and release archive."
        fi
    fi
}

validate_seed() {
    local public_key=$1
    if [[ -z $signing_seed ]]; then
        local keychain_public
        keychain_public=$("$sparkle/bin/generate_keys" --account "$sparkle_account" -p) \
            || fail "The Fari Sparkle key could not be opened in the login Keychain."
        [[ $keychain_public == "$public_key" ]] || fail "The Fari Keychain key does not match the app's public key."
    else
        # Use CryptoKit only to derive the public key in memory. Never print
        # diagnostics containing the private seed or write it to a key file.
        if ! printf '%s\n' "$signing_seed" | /usr/bin/swift -e '
            import Foundation
            import CryptoKit
            guard let input = readLine(), let seed = Data(base64Encoded: input),
                  seed.count == 32, let key = try? Curve25519.Signing.PrivateKey(rawRepresentation: seed),
                  key.publicKey.rawRepresentation.base64EncodedString() == CommandLine.arguments.last else { exit(1) }
        ' "$public_key" >/dev/null 2>&1; then
            fail "SPARKLE_PRIVATE_KEY is not the 32-byte Sparkle seed matching the app's public key."
        fi
    fi
}

prepare() {
    local tag="" supplied_dmg="" notes="" notary_profile="" force_build=false signing=developer-id
    if [[ ${1:-} == v* ]]; then tag=$1; shift; fi
    while (( $# )); do
        case "$1" in
            --build) force_build=true; shift ;;
            --ad-hoc) signing=ad-hoc; shift ;;
            --dmg|--notes|--notary-profile)
                [[ $# -ge 2 && -n $2 ]] || fail "Missing value for $1."
                case "$1" in
                    --dmg) supplied_dmg=$2 ;;
                    --notes) notes=$2 ;;
                    --notary-profile) notary_profile=$2 ;;
                esac
                shift 2 ;;
            *) fail "Unknown prepare argument: $1" ;;
        esac
    done
    if [[ $force_build == true && -n $supplied_dmg ]]; then fail "Choose --build or --dmg."; fi
    if [[ $signing == ad-hoc && -n $notary_profile ]]; then fail "Notarization requires Developer ID."; fi
    if [[ -n $notes && ! -f $notes ]]; then fail "Release notes file was not found."; fi

    local version image destination output supplied source_commit=""
    version=$("$plistbuddy" -c 'Print CFBundleShortVersionString' "$project/Info.plist")
    [[ $version =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || fail "Use a three-part release version."
    tag=${tag:-v$version}
    [[ $tag == "v$version" ]] || fail "Tag $tag does not match version $version in Info.plist."
    [[ $APP_DISPLAY_NAME == Fari && $APP_ARTIFACT_NAME == Fari ]] || fail "The public release channel is for Fari."
    image="$APP_ARTIFACT_NAME-$version-Universal.dmg"
    output=${FARI_RELEASE_OUTPUT_DIR:-"$project/dist"}
    /bin/mkdir -p "$output"
    output=$(cd "$output" && pwd)
    destination="$output/release-$tag"
    [[ ! -e $destination ]] || fail "Prepared release already exists at $destination."
    staging=$(mktemp -d "$output/.release.XXXXXXXX")
    local assets="$staging/assets" build="$staging/build" mount="$staging/mount"
    /bin/mkdir -p "$assets" "$mount"

    if git -C "$project" rev-parse --verify HEAD >/dev/null 2>&1; then
        if git -C "$project" diff --quiet HEAD -- && [[ -z $(git -C "$project" status --porcelain --untracked-files=normal) ]]; then
            source_commit=$(git -C "$project" rev-parse HEAD)
        fi
    fi
    supplied=${supplied_dmg:-"${TINYDICTATION_OUTPUT_DIR:-$project/dist}/$image"}
    if [[ $force_build == true || ( -z $supplied_dmg && ! -f $supplied ) ]]; then
        local identity=${TINYDICTATION_CODESIGN_IDENTITY:--}
        if [[ $signing == ad-hoc ]]; then
            identity=-
        elif [[ $identity == - ]]; then
            fail "Set TINYDICTATION_CODESIGN_IDENTITY for a Developer ID build or use --ad-hoc."
        fi
        TINYDICTATION_CODESIGN_IDENTITY="$identity" TINYDICTATION_OUTPUT_DIR="$build" \
            "$project/scripts/package-dmg.sh" --universal >&2
        supplied="$build/$image"
    fi
    [[ -f $supplied ]] || fail "Could not find release DMG $supplied."

    local archive="$assets/$image" app="$mount/$APP_BUNDLE_NAME" info executable architectures
    /bin/cp "$supplied" "$archive"
    /usr/bin/hdiutil verify -quiet "$archive"
    if [[ $signing == developer-id ]]; then verify_developer_id "$archive"; fi
    /usr/bin/hdiutil attach -quiet -readonly -nobrowse -noautoopen -mountpoint "$mount" "$archive"
    mounting="$mount"
    info="$app/Contents/Info.plist"
    [[ -f $info && -d $app/Contents/Frameworks/Sparkle.framework ]] || fail "DMG does not contain a Sparkle-enabled Fari.app. Build again."
    /usr/bin/codesign --verify --strict --deep --all-architectures "$app"
    if [[ $signing == developer-id ]]; then verify_developer_id "$app"; fi
    executable=$("$plistbuddy" -c 'Print CFBundleExecutable' "$info")
    architectures=$(/usr/bin/lipo -archs "$app/Contents/MacOS/$executable")
    [[ " $architectures " == *" arm64 "* && " $architectures " == *" x86_64 "* ]] \
        || fail "Fari.app must contain both Apple Silicon and Intel slices."
    "$python" "$format" metadata "$info" "$project/Info.plist" "$tag" "$image" "$source_commit" "$signing" > "$assets/release.json"
    local public_key
    public_key=$("$plistbuddy" -c 'Print SUPublicEDKey' "$info")
    /usr/bin/hdiutil detach -quiet "$mount"
    mounting=""

    if [[ -n $notary_profile ]]; then
        /usr/bin/xcrun notarytool submit "$archive" --keychain-profile "$notary_profile" --wait >&2
        /usr/bin/xcrun stapler staple "$archive" >&2
        /usr/bin/xcrun stapler validate "$archive" >&2
        verify_developer_id "$archive"
    fi

    sparkle=$(verified_sparkle)
    validate_seed "$public_key"
    if [[ -n $notes ]]; then /bin/cp "$notes" "$assets/${image%.dmg}.md"; fi
    run_signer "$sparkle/bin/generate_appcast" \
        --download-url-prefix "$release_url/download/$tag/" \
        --link "$release_url/tag/$tag" --full-release-notes-url "$release_url" \
        --maximum-deltas 0 --embed-release-notes -o "$assets/appcast.xml" "$assets"
    local signature
    signature=$("$python" "$format" signature "$assets")
    run_signer "$sparkle/bin/sign_update" --verify "$archive" "$signature"
    run_signer "$sparkle/bin/sign_update" --verify "$assets/appcast.xml"
    if [[ -n $notes ]]; then /bin/mv "$assets/${image%.dmg}.md" "$assets/notes.md"; fi
    "$python" "$format" seal "$assets"
    /bin/mv "$assets" "$destination"
    printf '%s\n' "$destination"
}

draft() {
    (( $# >= 1 )) || fail "Provide a prepared release directory."
    local assets target="" metadata tag version image existing source_commit remote_tag commit verified_tag=false
    assets=$(cd "$1" && pwd) || fail "Prepared release directory not found."
    shift
    if (( $# )); then
        [[ $# == 2 && $1 == --target ]] || fail "Use --target with a complete commit SHA."
        target=$2
    fi
    command -v gh >/dev/null 2>&1 || fail "Install and sign in to the GitHub CLI."
    metadata=$("$python" "$format" verify "$assets")
    IFS=$'\t' read -r tag version image < <(/usr/bin/jq -r '[.tag, .version, .archive] | @tsv' <<< "$metadata")
    source_commit=$(/usr/bin/jq -r '.sourceCommit' <<< "$metadata")
    target=${target:-$source_commit}
    [[ $target =~ ^[a-f0-9]{40}$ ]] || fail "Use --target with the complete GitHub commit SHA for these assets."
    [[ -z $source_commit || $target == "$source_commit" ]] || fail "Target does not match the prepared source commit."
    commit=$(gh api "repos/$repository/commits/$target" --jq .sha)
    [[ $target == "$commit" ]] || fail "Target commit could not be verified."

    remote_tag=$(gh api "repos/$repository/git/matching-refs/tags/$tag" \
        --jq ".[] | select(.ref == \"refs/tags/$tag\") | .ref")
    if [[ -n $remote_tag ]]; then
        commit=$(gh api "repos/$repository/commits/$tag" --jq .sha)
        [[ $target == "$commit" ]] || fail "Existing tag $tag points to a different commit."
        verified_tag=true
    fi

    staging=$(mktemp -d "${TMPDIR:-/tmp}/fari-draft.XXXXXXXX")
    local published latest
    published=$(gh release list --repo "$repository" --exclude-drafts --exclude-pre-releases --limit 1 --json tagName --jq length)
    if (( published > 0 )); then
        latest=$(gh release view --repo "$repository" --json tagName,assets)
        local latest_tag
        latest_tag=$(/usr/bin/jq -r '.tagName' <<< "$latest")
        [[ $latest_tag != "$tag" ]] || fail "Release $tag is already published."
        if /usr/bin/jq -e '.assets | any(.name == "appcast.xml")' <<< "$latest" >/dev/null; then
            gh release download "$latest_tag" --repo "$repository" --pattern appcast.xml --dir "$staging"
            "$python" "$format" newer "$assets" "$staging/appcast.xml"
        fi
    fi

    if existing=$(gh release view "$tag" --repo "$repository" --json isDraft,assets,targetCommitish 2>/dev/null); then
        /usr/bin/jq -e '.isDraft' <<< "$existing" >/dev/null || fail "Release $tag is already published."
        if [[ $verified_tag == false ]]; then
            [[ $(/usr/bin/jq -r '.targetCommitish' <<< "$existing") == "$target" ]] \
                || fail "The existing draft targets a different commit."
        fi
        local name
        for name in "$image" appcast.xml; do
            if /usr/bin/jq -e --arg name "$name" '.assets | any(.name == $name)' <<< "$existing" >/dev/null; then
                /bin/mkdir -p "$staging/existing"
                gh release download "$tag" --repo "$repository" --pattern "$name" --dir "$staging/existing"
                /usr/bin/cmp -s "$assets/$name" "$staging/existing/$name" \
                    || fail "Draft asset $name differs from the prepared data. Review the draft before replacing it."
            else
                gh release upload "$tag" "$assets/$name" --repo "$repository"
            fi
        done
        gh release view "$tag" --repo "$repository" --json url --jq .url
    else
        local args=(--repo "$repository" --title "Fari $version" --draft)
        if [[ $verified_tag == true ]]; then args+=(--verify-tag)
        else args+=(--target "$target"); fi
        if [[ -f $assets/notes.md ]]; then args+=(--notes-file "$assets/notes.md")
        else args+=(--generate-notes); fi
        gh release create "$tag" "$assets/$image" "$assets/appcast.xml" "${args[@]}"
    fi
}

case "${1:-}" in
    prepare) shift; prepare "$@" ;;
    draft) shift; draft "$@" ;;
    -h|--help|"") usage ;;
    *) fail "Unknown command. Run scripts/release.sh --help." ;;
esac
