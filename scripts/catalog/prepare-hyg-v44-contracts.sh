#!/usr/bin/env bash
set -euo pipefail
umask 077

usage() {
    printf 'Usage: %s OUTPUT_DIRECTORY\n' "${0##*/}" >&2
}

case "${1-}" in
    --help|-h)
        [[ $# -eq 1 ]] || { usage; exit 2; }
        usage
        exit 0
        ;;
    --) shift ;;
    -*) usage; exit 2 ;;
esac
[[ $# -eq 1 && -n "$1" ]] || { usage; exit 2; }

SCRIPT_DIR="$(CDPATH='' cd -P -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
readonly SCRIPT_DIR
# shellcheck source=scripts/catalog/hyg-v44-common.sh
source "$SCRIPT_DIR/hyg-v44-common.sh"

output_argument="$1"
while [[ "$output_argument" == */ && "$output_argument" != / ]]; do
    output_argument="${output_argument%/}"
done
output_name="${output_argument##*/}"
parent=.
[[ "$output_argument" != */* ]] || parent="${output_argument%/*}"
# Preserve a trailing newline from realpath until the single-line output check.
output_parent="$(realpath -m -- "${parent:-/}" && printf '.')"
output_parent="${output_parent%$'\n.'}"
output="${output_parent%/}/$output_name"
[[ -n "$output_name" && "$output_name" != . && "$output_name" != .. && ! -e "$output" && ! -L "$output" ]] ||
    hyg_fail "contract bundle output must not already exist"
[[ -d "$output_parent" && ! -L "$output_parent" ]] ||
    hyg_fail "contract bundle output parent is not a safe directory: $output_parent"
[[ "$output" != *$'\n'* ]] || hyg_fail "contract bundle output path must not contain a newline"

output_created=false
cleanup() {
    if [[ "$output_created" == true ]]; then
        # The builder can leave a read-only bundle after it publishes.
        if [[ -d "$output" && ! -L "$output" ]]; then
            chmod -R -- u+w "$output" || true
        fi
        rm -rf -- "$output"
    fi
}
trap cleanup EXIT
trap 'exit 129' HUP
trap 'exit 130' INT
trap 'exit 143' TERM

mkdir -m 700 -- "$output"
output_created=true
"$SCRIPT_DIR/build-hyg-v44.sh" --fetch "$output/build" >&2
bundle="$output/build/$HYG44_PACKAGE_VERSION.bundle"
hyg44_validate_bundle "$bundle"
output_created=false
printf 'HVO_PRODUCTION_CATALOG_BUNDLE=%s\n' "$bundle"
