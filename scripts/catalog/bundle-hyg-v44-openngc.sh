#!/usr/bin/env bash
set -euo pipefail
umask 022

SCRIPT_DIR="$(CDPATH='' cd -P -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
readonly SCRIPT_DIR
# shellcheck source=scripts/catalog/hyg-v44-openngc-common.sh
source "$SCRIPT_DIR/hyg-v44-openngc-common.sh"
# shellcheck source=scripts/catalog/bundle-hyg-v44.sh
source "$SCRIPT_DIR/bundle-hyg-v44.sh"

bundle_prepare "$@"
hyg_require_commands cmp
license_source="$bundle_repo_root/docs/catalog/hyg-v44-openngc-license.md"
attribution_source="$bundle_repo_root/docs/catalog/hyg-v44-openngc-attribution.md"
hyg_verify_file "$license_source" "$HYGNGC_LICENSE_LENGTH" "$HYGNGC_LICENSE_SHA256" "composed catalog license source"
hyg_verify_file "$attribution_source" "$HYGNGC_ATTRIBUTION_LENGTH" "$HYGNGC_ATTRIBUTION_SHA256" "composed catalog attribution source"
hygngc_validate_database "$bundle_database"

bundle_stage .hyg-openngc-bundle
cp -- "$bundle_database" "$staging/$HYGNGC_DATABASE_FILE"
cp -- "$license_source" "$staging/$HYGNGC_LICENSE_FILE"
cp -- "$attribution_source" "$staging/$HYGNGC_ATTRIBUTION_FILE"
hygngc_manifest_document > "$staging/$HYG_MANIFEST_FILE"

hygngc_validate_bundle "$staging"
bundle_publish 'HYG 4.4 + OpenNGC' "$HYGNGC_DATABASE_FILE" "$HYGNGC_LICENSE_FILE" "$HYGNGC_ATTRIBUTION_FILE"
