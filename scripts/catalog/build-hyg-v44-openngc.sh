#!/usr/bin/env bash
set -euo pipefail
shopt -s inherit_errexit
umask 022
trap 'exit 129' HUP
trap 'exit 130' INT
trap 'exit 143' TERM

script_parent="$(dirname -- "${BASH_SOURCE[0]}")"
SCRIPT_DIR="$(CDPATH='' cd -P -- "$script_parent" && pwd -P)"
readonly SCRIPT_DIR
# shellcheck source=scripts/catalog/build-hyg-v44.sh
source "$SCRIPT_DIR/build-hyg-v44.sh"
# shellcheck source=scripts/catalog/hyg-v44-openngc-common.sh
source "$SCRIPT_DIR/hyg-v44-openngc-common.sh"

usage() {
    command cat >&2 <<USAGE
Usage: $0 --hyg-bundle BUNDLE_DIRECTORY --openngc-source CHECKOUT_DIRECTORY OUTPUT_DIRECTORY

--hyg-bundle names a verified $HYG44_PACKAGE_VERSION bundle; its database becomes the unchanged stars component.
--openngc-source names an OpenNGC checkout at $OPENNGC_COMMIT; only the pinned files are read.
The build performs no network I/O. Install the resulting bundle with the deployment CLI catalog install command.
USAGE
}

if [[ $# -eq 1 && ( "$1" == --help || "$1" == -h ) ]]; then
    usage
    exit 0
fi

hyg_bundle=""
openngc_source=""
output_argument=""
while (( $# > 0 )); do
    case "$1" in
        --hyg-bundle)
            [[ $# -ge 2 && -n "$2" && "$2" != -* && -z "$hyg_bundle" ]] || catalog_usage_error
            hyg_bundle="$2"
            shift 2
            ;;
        --openngc-source)
            [[ $# -ge 2 && -n "$2" && "$2" != -* && -z "$openngc_source" ]] || catalog_usage_error
            openngc_source="$2"
            shift 2
            ;;
        --)
            shift
            if [[ $# -eq 1 && -z "$output_argument" && "$1" != -* ]]; then
                output_argument="$1"
                shift
            fi
            break
            ;;
        -*) catalog_usage_error ;;
        *)
            [[ -n "$1" && -z "$output_argument" ]] || catalog_usage_error
            output_argument="$1"
            shift
            ;;
    esac
done
[[ $# -eq 0 && -n "$output_argument" && -n "$hyg_bundle" && -n "$openngc_source" ]] || catalog_usage_error

hyg_require_commands cat chmod cmp cp find mkdir mktemp mv realpath rm sha256sum sort sqlite3 sync wc
# Keep the identity line first, including when the version gate rejects the tool.
hyg_print_sqlite_identity
hyg_check_sqlite_version

hyg_bundle="$(catalog_operand "$hyg_bundle")"
openngc_source="$(catalog_operand "$openngc_source")"

build_hygngc() {
    local staging="$1"
    local stars="$staging/stars-input.sqlite" openngc="$staging/openngc"
    local database="$staging/$HYGNGC_DATABASE_FILE" length sha256

    # The stars component is the approved HYG 4.4 package database, byte for byte.
    catalog_phase hyg44_validate_bundle "$hyg_bundle"
    cp -- "$hyg_bundle/$HYG44_DATABASE_FILE" "$stars"
    catalog_phase hyg44_validate_database "$stars"
    catalog_phase hygngc_stage_openngc_source "$openngc_source" "$openngc"

    cp -- "$stars" "$database"
    chmod 0644 -- "$database"
    catalog_phase hygngc_compose_database "$openngc" "$database"
    catalog_phase hygngc_validate_composition "$database" "$stars"
    hygngc_finish_database "$database"
    length="$(hyg_file_length "$database")"
    sha256="$(hyg_sha256 "$database")"
    printf 'Composed database: %s bytes, SHA-256 %s\n' "$length" "$sha256"

    catalog_phase hygngc_validate_database "$database"
    catalog_phase "$SCRIPT_DIR/bundle-hyg-v44-openngc.sh" "$database" "$staging/$HYGNGC_PACKAGE_VERSION.bundle"
    chmod -R u+w -- "$openngc"
    rm -rf -- "$openngc"
    rm -f -- "$stars" "$database"
}

catalog_publish_build "$output_argument" .hyg-openngc-build "HYG 4.4 + OpenNGC" "$HYGNGC_PACKAGE_VERSION.bundle" build_hygngc
