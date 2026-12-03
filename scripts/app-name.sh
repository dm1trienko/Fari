# Sourced by the build and packaging scripts. The name to the right of |
# is used in filenames intended for sharing.
default_brand='Fari|Fari'
if [[ -f $project/scripts/release-brand.conf ]]; then
    IFS= read -r default_brand < "$project/scripts/release-brand.conf"
fi
app_brand=${TINYDICTATION_BRAND:-$default_brand}
APP_DISPLAY_NAME=${app_brand%%|*}
APP_ARTIFACT_NAME=${app_brand#*|}
if [[ $app_brand != *'|'* || -z $APP_DISPLAY_NAME || $APP_DISPLAY_NAME == *[/:]* ||
      $APP_DISPLAY_NAME == *$'\n'* || $APP_DISPLAY_NAME == *$'\r'* ||
      ! $APP_ARTIFACT_NAME =~ ^[A-Za-z0-9][A-Za-z0-9-]*$ ]]; then
    printf '%s\n' "Use TINYDICTATION_BRAND='Display Name|Latin-Filename'." >&2
    exit 2
fi
APP_BUNDLE_NAME="$APP_DISPLAY_NAME.app"
