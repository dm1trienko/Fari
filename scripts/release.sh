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
  scripts/release.sh prepare [vVERSION] [--dmg PATH | --build]
                             [--signing project | --signing developer-id | --ad-hoc]
                             [--notary-profile NAME] [--notes MARKDOWN]
  scripts/release.sh draft PREPARED_DIRECTORY [--target COMMIT_SHA] [--preview]

Prepare verifies an existing Universal DMG from dist or builds a fresh one.
The default stable mode uses the pinned Fari certificate. Developer ID mode
requires FARI_STABLE_SIGNING=developer-id and --notary-profile. Fresh Developer
ID builds staple the app before packing and staple the DMG before Sparkle signing.

The Sparkle key is read from the Fari login Keychain account by default.
GitHub Actions provides SPARKLE_PRIVATE_KEY as the exported base64 Sparkle seed.

Stable drafts require a pinned project certificate or notarized Developer ID.
An ad hoc build needs --preview and uploads only the DMG under a prerelease tag.
Nothing is published, overwritten, or moved.
HELP
}

staging=""
mounting=""
project_pin=""
cleanup() {
    if [[ -n $mounting ]] && ! /usr/bin/hdiutil detach -quiet "$mounting"; then
        printf 'The temporary release image is still mounted at %s.\n' "$mounting" >&2
        return
    fi
    if [[ -n $staging ]]; then /bin/rm -rf -- "$staging"; fi
}
trap cleanup EXIT

verify_developer_id() {
    local team=${FARI_DEVELOPER_TEAM_ID:-}
    local requirement='anchor apple generic and certificate leaf[field.1.2.840.113635.100.6.1.13] exists'
    if [[ -n $team ]]; then
        [[ $team =~ ^[A-Z0-9]{10}$ ]] || fail "Invalid FARI_DEVELOPER_TEAM_ID."
        requirement+=" and certificate leaf[subject.OU] = \"$team\""
    fi
    /usr/bin/codesign --verify --strict --all-architectures -R="$requirement" "$1"
}

require_stable_signing() {
    local signing=$1 channel=${FARI_STABLE_SIGNING:-project}
    [[ $channel == project || $channel == developer-id ]] || fail "Invalid FARI_STABLE_SIGNING."
    [[ $signing == "$channel" ]] || fail "Stable signing mode is $channel. Select it explicitly when it is not the default."
}

read_project_pin() {
    local pin="$project/scripts/fari-project-signer.sha256"
    [[ -f $pin ]] || fail "The pinned Fari certificate fingerprint file is missing."
    project_pin=$(< "$pin")
    [[ $project_pin =~ ^[0-9A-F]{64}$ ]] || fail "The Fari certificate pin must be one uppercase SHA-256 fingerprint."
    project_pin_lower=$(/usr/bin/tr 'A-F' 'a-f' <<< "$project_pin")
}

verify_project_certificate() {
    local target=$1 architecture=${2:-} der prefix="$staging/project-leaf."
    local args=()
    if [[ -n $architecture ]]; then args=(--arch "$architecture"); fi
    /bin/rm -f -- "$prefix"0
    /usr/bin/codesign --display ${args[@]+"${args[@]}"} --extract-certificates="$prefix" "$target" >/dev/null 2>&1 \
        || fail "Could not read the signing certificate for $target."
    [[ -f ${prefix}0 ]] || fail "Missing Fari signing certificate for $target."
    der=$(/usr/bin/shasum -a 256 "${prefix}0")
    if [[ ${der%% *} != "$project_pin_lower" ]]; then
        fail "The signature for $target does not use the pinned Fari certificate."
    fi
}

verify_project_requirement() {
    local target=$1 identifier=$2 architecture=${3:-} digest signature expected
    verify_project_certificate "$target" "$architecture"
    digest=$(/usr/bin/shasum "$staging/project-leaf.0")
    expected="designated => identifier \"$identifier\" and certificate leaf = H\"${digest%% *}\""
    local args=()
    if [[ -n $architecture ]]; then args=(--arch "$architecture"); fi
    signature=$(/usr/bin/codesign --display ${args[@]+"${args[@]}"} --requirements - "$target" 2>&1)
    if ! /usr/bin/grep -Fxq "$expected" <<< "$signature"; then
        fail "The designated requirement for $target does not pin the Fari identity."
    fi
}

verify_project_image() {
    /usr/bin/codesign --verify --strict "$1" || fail "Release DMG must be signed with the pinned Fari certificate."
    verify_project_requirement "$1" "local.eremey.fari.dmg"
}

verify_project_binary() {
    local binary=$1 architectures=$2 architecture
    /usr/bin/codesign --verify --strict --all-architectures "$binary"
    for architecture in $architectures; do
        verify_project_certificate "$binary" "$architecture"
    done
}

verify_stable_bundle() {
    local signing=$1 app=$2 binary format architectures architecture executable identifier
    /usr/bin/codesign --verify --strict --deep --all-architectures "$app"
    if [[ $signing == developer-id ]]; then
        verify_developer_id "$app"
    else
        executable=$("$plistbuddy" -c 'Print CFBundleExecutable' "$app/Contents/Info.plist")
        identifier=$("$plistbuddy" -c 'Print CFBundleIdentifier' "$project/Info.plist")
        architectures=$(/usr/bin/lipo -archs "$app/Contents/MacOS/$executable")
        for architecture in $architectures; do
            verify_project_requirement "$app" "$identifier" "$architecture"
        done
    fi
    while IFS= read -r -d '' binary; do
        format=$(/usr/bin/file -b "$binary")
        if [[ $format != *Mach-O* ]]; then continue; fi
        if [[ $signing == developer-id ]]; then
            verify_developer_id "$binary"
        else
            architectures=$(/usr/bin/lipo -archs "$binary")
            verify_project_binary "$binary" "$architectures"
        fi
    done < <(/usr/bin/find "$app/Contents" -type f -print0)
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
    local tag="" supplied_dmg="" notes="" notary_profile="" force_build=false signing=project mode_selected=false
    if [[ ${1:-} == v* ]]; then tag=$1; shift; fi
    while (( $# )); do
        case "$1" in
            --build) force_build=true; shift ;;
            --signing|--ad-hoc)
                [[ $mode_selected == false ]] || fail "Only one signing mode can be selected."
                mode_selected=true
                if [[ $1 == --ad-hoc ]]; then
                    signing=ad-hoc
                    shift
                else
                    [[ ${2:-} == project || ${2:-} == developer-id ]] || fail "Use --signing project or --signing developer-id."
                    signing=$2
                    shift 2
                fi
                ;;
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
    if [[ $signing != ad-hoc ]]; then require_stable_signing "$signing"; fi
    case "$signing" in
        project) read_project_pin ;;
        developer-id) [[ -n $notary_profile ]] || fail "Developer ID releases require --notary-profile." ;;
    esac
    if [[ $signing != developer-id && -n $notary_profile ]]; then fail "Notarization requires Developer ID."; fi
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
        local project_identity="" project_keychain=""
        case "$signing" in
            ad-hoc) identity=- ;;
            project)
                identity=-
                project_identity=${FARI_PROJECT_SIGN_IDENTITY:-}
                project_keychain=${FARI_PROJECT_SIGNER_KEYCHAIN:-}
                [[ $project_identity =~ ^[0-9A-Fa-f]{40}$ ]] \
                    || fail "Set FARI_PROJECT_SIGN_IDENTITY to the pinned certificate's SHA-1 identity selector."
                [[ $project_keychain == /* && -f $project_keychain ]] \
                    || fail "Set FARI_PROJECT_SIGNER_KEYCHAIN to the absolute path of the unlocked Fari keychain."
                ;;
            developer-id)
                [[ $identity != - ]] || fail "Set TINYDICTATION_CODESIGN_IDENTITY for the Developer ID build."
                ;;
        esac
        FARI_NOTARY_PROFILE="$notary_profile" TINYDICTATION_CODESIGN_IDENTITY="$identity" \
            FARI_PROJECT_SIGN_IDENTITY="$project_identity" FARI_PROJECT_SIGNER_KEYCHAIN="$project_keychain" \
            TINYDICTATION_OUTPUT_DIR="$build" \
                "$project/scripts/package-dmg.sh" --universal >&2
        supplied="$build/$image"
    fi
    [[ -f $supplied ]] || fail "Could not find release DMG $supplied."

    local archive="$assets/$image" app="$mount/$APP_BUNDLE_NAME" info executable architectures
    /bin/cp "$supplied" "$archive"
    /usr/bin/hdiutil verify -quiet "$archive"
    case "$signing" in
        project) verify_project_image "$archive" ;;
        developer-id) verify_developer_id "$archive" ;;
    esac
    /usr/bin/hdiutil attach -quiet -readonly -nobrowse -noautoopen -mountpoint "$mount" "$archive"
    mounting="$mount"
    info="$app/Contents/Info.plist"
    [[ -f $info && -d $app/Contents/Frameworks/Sparkle.framework ]] || fail "DMG does not contain a Sparkle-enabled Fari.app. Build again."
    if [[ $signing == ad-hoc ]]; then
        /usr/bin/codesign --verify --strict --deep --all-architectures "$app"
    else
        verify_stable_bundle "$signing" "$app"
    fi
    if [[ -n $notary_profile ]]; then
        /usr/bin/xcrun stapler validate "$app" >&2 \
            || fail "The app inside the DMG must already be stapled. Use prepare --build --notary-profile."
    fi
    executable=$("$plistbuddy" -c 'Print CFBundleExecutable' "$info")
    architectures=$(/usr/bin/lipo -archs "$app/Contents/MacOS/$executable")
    [[ " $architectures " == *" arm64 "* && " $architectures " == *" x86_64 "* ]] \
        || fail "Fari.app must contain both Apple Silicon and Intel slices."
    "$python" "$format" metadata "$info" "$project/Info.plist" "$tag" "$image" "$source_commit" "$signing" "${project_pin:-}" > "$assets/release.json"
    local public_key
    public_key=$("$plistbuddy" -c 'Print SUPublicEDKey' "$info")
    /usr/bin/hdiutil detach -quiet "$mount"
    mounting=""

    if [[ -n $notary_profile ]]; then
        local notary_args=(--keychain-profile "$notary_profile") notary_result
        if [[ -n ${FARI_NOTARY_KEYCHAIN:-} ]]; then
            notary_args+=(--keychain "$FARI_NOTARY_KEYCHAIN")
        fi
        notary_result=$(/usr/bin/xcrun notarytool submit "$archive" "${notary_args[@]}" --wait --output-format json)
        if ! /usr/bin/jq -e '.status == "Accepted"' <<< "$notary_result" >/dev/null; then
            /usr/bin/jq -r '"Notarization submission: " + (.id // "unknown")' <<< "$notary_result" >&2
            fail "Apple did not accept the release DMG for notarization."
        fi
        /usr/bin/xcrun stapler staple "$archive" >&2
        /usr/bin/xcrun stapler validate "$archive" >&2
        verify_developer_id "$archive"
        /usr/bin/hdiutil verify -quiet "$archive"
    fi

    sparkle=$(verified_sparkle)
    validate_seed "$public_key"
    local prepared_notes="$assets/${image%.dmg}.md"
    if [[ -n $notes ]]; then /bin/cp "$notes" "$prepared_notes"; fi
    if [[ $signing == project ]]; then
        printf '\n\nDMG и приложение подписаны постоянным сертификатом Fari. У этой сборки нет нотариализации Apple, поэтому при первом запуске macOS может попросить подтверждение в «Конфиденциальность и безопасность».\n' >> "$prepared_notes"
    fi
    run_signer "$sparkle/bin/generate_appcast" \
        --download-url-prefix "$release_url/download/$tag/" \
        --link "$release_url/tag/$tag" --full-release-notes-url "$release_url" \
        --maximum-deltas 0 --embed-release-notes -o "$assets/appcast.xml" "$assets"
    local signature
    signature=$("$python" "$format" signature "$assets")
    run_signer "$sparkle/bin/sign_update" --verify "$archive" "$signature"
    run_signer "$sparkle/bin/sign_update" --verify "$assets/appcast.xml"
    if [[ -f $prepared_notes ]]; then /bin/mv "$prepared_notes" "$assets/notes.md"; fi
    "$python" "$format" seal "$assets"
    /bin/mv "$assets" "$destination"
    printf '%s\n' "$destination"
}

draft() {
    (( $# >= 1 )) || fail "Provide a prepared release directory."
    local assets target="" metadata tag version image signing existing source_commit remote_tag commit verified_tag=false preview=false
    assets=$(cd "$1" && pwd) || fail "Prepared release directory not found."
    shift
    while (( $# )); do
        case "$1" in
            --target)
                [[ $# -ge 2 && -n $2 ]] || fail "Use --target with a complete commit SHA."
                target=$2
                shift 2 ;;
            --preview)
                preview=true
                shift ;;
            *) fail "Unknown draft argument: $1" ;;
        esac
    done
    metadata=$("$python" "$format" verify "$assets")
    IFS=$'\t' read -r tag version image signing < <(/usr/bin/jq -r '[.tag, .version, .archive, .signing] | @tsv' <<< "$metadata")
    local uploads=("$image")
    if [[ $preview == true ]]; then
        [[ $signing == ad-hoc ]] || fail "Use --preview only for an ad hoc build."
        tag+="-preview"
    else
        [[ $signing != ad-hoc ]] || fail "An ad hoc build can only be uploaded with --preview."
        require_stable_signing "$signing"
        if [[ $signing == project ]]; then
            read_project_pin
            [[ $(/usr/bin/jq -r '.projectSignerSHA256' <<< "$metadata") == "$project_pin" ]] \
                || fail "The prepared release records a different Fari certificate."
        fi
        uploads+=(appcast.xml)
    fi
    source_commit=$(/usr/bin/jq -r '.sourceCommit' <<< "$metadata")
    target=${target:-$source_commit}
    [[ $target =~ ^[a-f0-9]{40}$ ]] || fail "Use --target with the complete GitHub commit SHA for these assets."
    [[ -z $source_commit || $target == "$source_commit" ]] || fail "Target does not match the prepared source commit."
    command -v gh >/dev/null 2>&1 || fail "Install and sign in to the GitHub CLI."

    staging=$(mktemp -d "${TMPDIR:-/tmp}/fari-draft.XXXXXXXX")
    if [[ $preview == false ]]; then
        local archive="$assets/$image" mount="$staging/mount"
        if [[ $signing == project ]]; then
            verify_project_image "$archive"
        else
            verify_developer_id "$archive"
            /usr/bin/xcrun stapler validate "$archive" >&2
        fi
        /bin/mkdir -p "$mount"
        /usr/bin/hdiutil attach -quiet -readonly -nobrowse -noautoopen -mountpoint "$mount" "$archive"
        mounting="$mount"
        verify_stable_bundle "$signing" "$mount/$APP_BUNDLE_NAME"
        if [[ $signing == developer-id ]]; then
            /usr/bin/xcrun stapler validate "$mount/$APP_BUNDLE_NAME" >&2
        fi
        /usr/bin/hdiutil detach -quiet "$mount"
        mounting=""
    fi

    commit=$(gh api "repos/$repository/commits/$target" --jq .sha)
    [[ $target == "$commit" ]] || fail "Target commit could not be verified."

    remote_tag=$(gh api "repos/$repository/git/matching-refs/tags/$tag" \
        --jq ".[] | select(.ref == \"refs/tags/$tag\") | .ref")
    if [[ -n $remote_tag ]]; then
        commit=$(gh api "repos/$repository/commits/$tag" --jq .sha)
        [[ $target == "$commit" ]] || fail "Existing tag $tag points to a different commit."
        verified_tag=true
    fi

    local published latest
    if [[ $preview == false ]]; then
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
    fi

    if existing=$(gh release view "$tag" --repo "$repository" --json isDraft,isPrerelease,assets,targetCommitish 2>/dev/null); then
        /usr/bin/jq -e '.isDraft' <<< "$existing" >/dev/null || fail "Release $tag is already published."
        /usr/bin/jq -e --argjson preview "$preview" '.isPrerelease == $preview' <<< "$existing" >/dev/null \
            || fail "Existing draft has a different release channel."
        if [[ $preview == true ]] && /usr/bin/jq -e '.assets | any(.name == "appcast.xml")' <<< "$existing" >/dev/null; then
            fail "A preview draft must not contain appcast.xml."
        fi
        if [[ $verified_tag == false ]]; then
            [[ $(/usr/bin/jq -r '.targetCommitish' <<< "$existing") == "$target" ]] \
                || fail "The existing draft targets a different commit."
        fi
        local name
        for name in "${uploads[@]}"; do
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
        if [[ $preview == true ]]; then args+=(--prerelease --latest=false); fi
        if [[ $verified_tag == true ]]; then args+=(--verify-tag)
        else args+=(--target "$target"); fi
        if [[ -f $assets/notes.md ]]; then args+=(--notes-file "$assets/notes.md")
        else args+=(--generate-notes); fi
        local files=() name
        for name in "${uploads[@]}"; do files+=("$assets/$name"); done
        gh release create "$tag" "${files[@]}" "${args[@]}"
    fi
}

case "${1:-}" in
    prepare) shift; prepare "$@" ;;
    draft) shift; draft "$@" ;;
    -h|--help|"") usage ;;
    *) fail "Unknown command. Run scripts/release.sh --help." ;;
esac
