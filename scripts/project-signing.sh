# Shared by the build and DMG packager. The key stays in the explicitly selected keychain.

configure_fari_project_signing() {
    fari_project_identity=${FARI_PROJECT_SIGN_IDENTITY:-}
    fari_project_keychain=${FARI_PROJECT_SIGNER_KEYCHAIN:-}
    if [[ -z $fari_project_identity && -z $fari_project_keychain ]]; then return 0; fi
    if [[ ! $fari_project_identity =~ ^[0-9A-Fa-f]{40}$ || $fari_project_keychain != /* || ! -f $fari_project_keychain ]]; then
        printf '%s\n' 'Project signing requires a SHA-1 identity selector and an absolute keychain file path.' >&2
        return 1
    fi
    if [[ -n ${TINYDICTATION_LOCAL_SIGN_IDENTITY:-} || ${TINYDICTATION_CODESIGN_IDENTITY:--} != - ]]; then
        printf '%s\n' 'Project signing cannot be combined with Apple Development or Developer ID signing.' >&2
        return 1
    fi
    fari_project_pin=$(/bin/cat "$project/scripts/fari-project-signer.sha256") || return 1
    if [[ ! $fari_project_pin =~ ^[0-9A-F]{64}$ ]]; then
        printf '%s\n' 'Invalid SHA-256 pin for the Fari project certificate.' >&2
        return 1
    fi
    fari_project_identity=$(printf '%s' "$fari_project_identity" | /usr/bin/tr 'a-f' 'A-F')
    fari_project_lower_identity=$(printf '%s' "$fari_project_identity" | /usr/bin/tr 'A-F' 'a-f')
    if ! /usr/bin/security find-certificate -a -p "$fari_project_keychain" | /usr/bin/python3 -c '
import base64
import hashlib
import re
import sys

selector, pin = sys.argv[1:]
certs = re.findall(rb"-----BEGIN CERTIFICATE-----\s*(.*?)\s*-----END CERTIFICATE-----", sys.stdin.buffer.read(), re.S)
for cert in certs:
    der = base64.b64decode(cert)
    if hashlib.sha1(der).hexdigest().upper() == selector and hashlib.sha256(der).hexdigest().upper() == pin:
        sys.exit(0)
sys.exit(1)
' "$fari_project_identity" "$fari_project_pin"; then
        printf '%s\n' 'The project signing identity does not match the pinned Fari certificate.' >&2
        return 1
    fi
}

fari_project_sign() {
    local target=$1 identifier=$2
    shift 2
    /usr/bin/codesign --force --sign "$fari_project_identity" --keychain "$fari_project_keychain" \
        --timestamp=none --identifier "$identifier" "$@" "$target"
}

fari_project_verify() (
    set -euo pipefail
    target=$1
    identifier=$2
    shift 2
    [[ $identifier =~ ^[A-Za-z0-9][A-Za-z0-9._-]*$ ]]
    if [[ $# -eq 0 ]]; then set -- ''; fi
    proof=$(/usr/bin/mktemp -d "${TMPDIR:-/tmp}/fari-signature.XXXXXXXX")
    trap '/bin/rm -rf -- "$proof"' EXIT
    pin_lower=$(printf '%s' "$fari_project_pin" | /usr/bin/tr 'A-F' 'a-f')
    /usr/bin/codesign --verify --strict --all-architectures \
        -R="identifier \"$identifier\" and certificate leaf = H\"$fari_project_identity\"" "$target"
    for architecture in "$@"; do
        arch_args=()
        if [[ -n $architecture ]]; then arch_args=(--architecture "$architecture"); fi
        prefix="$proof/leaf-${architecture:-disk-image}"
        /usr/bin/codesign --display ${arch_args[@]+"${arch_args[@]}"} --extract-certificates="$prefix" "$target" 2>/dev/null
        leaf_sha=$(/usr/bin/shasum -a 256 "$prefix"0 | /usr/bin/awk '{ print $1 }')
        designated=$(/usr/bin/codesign --display ${arch_args[@]+"${arch_args[@]}"} -r- "$target" 2>/dev/null)
        # Compare the embedded requirement, not just a requirement evaluated against this one binary.
        expected="designated => identifier \"$identifier\" and certificate leaf = H\"$fari_project_lower_identity\""
        expected_upper="designated => identifier \"$identifier\" and certificate leaf = H\"$fari_project_identity\""
        if [[ $leaf_sha != "$pin_lower" || ( $designated != "$expected" && $designated != "$expected_upper" ) ]]; then
            printf 'Unexpected project certificate or designated requirement: %s (%s)\n' "$target" "${architecture:-disk image}" >&2
            exit 1
        fi
    done
)
