#!/usr/bin/env bash

# The two HYG builders use the same path, staging, and publication rules.
catalog_usage_error() {
    usage
    exit 2
}

catalog_operand() {
    local path="$1"

    [[ "/$path/" != */../* ]] || hyg_fail "path contains a '..' component: $path"
    [[ "$path" != *$'\n'* ]] || hyg_fail "path contains a newline"
    # Normalize trailing slashes and '/.' without following a symlink at the leaf.
    # The sentinel keeps command substitution from trimming a newline in the resolved name.
    path="$(realpath -ms -- "$path" && printf '.')"
    path="${path%$'\n.'}"
    [[ "$path" != *$'\n'* ]] || hyg_fail "path contains a newline"
    [[ ! -L "$path" ]] || hyg_fail "path is a symbolic link: $path"
    printf '%s\n' "$path"
}

catalog_cleanup() {
    local status="$1" staging="$2" building="$3" child="$4"
    trap - EXIT
    trap '' HUP INT TERM
    if [[ "$building" == true && -n "$child" ]]; then
        # All tool descendants belong to this build's job, including the nested bundler.
        kill -KILL -- "-$child" 2>/dev/null || true
        wait "$child" 2>/dev/null || true
    fi
    if [[ -n "$staging" && -d "$staging" && ! -L "$staging" ]]; then
        chmod -R u+w -- "$staging" 2>/dev/null || true
        rm -rf -- "$staging" || true
    fi
    exit "$status"
}

catalog_run_tool() {
    local status=0
    command "$@" || status=$?
    if (( status != 0 )); then
        printf '%s %s\n' "$status" "$1" >> "$CATALOG_BUILD_TOOL_FAILURE"
    fi
    return "$status"
}

catalog_phase() {
    "$@"
    [[ ! -s "$CATALOG_BUILD_TOOL_FAILURE" ]]
}

catalog_publish_build() {
    local output_argument="$1" prefix="$2" title="$3" bundle="$4"
    shift 4
    local output parent status=0 tool

    # Bash can unwind function locals before running an errexit-driven EXIT trap.
    catalog_staging=""
    catalog_building=false
    trap 'catalog_cleanup "$?" "$catalog_staging" "$catalog_building" "${!:-}"' EXIT
    output="$(catalog_operand "$output_argument")"
    [[ "$output" != / ]] || hyg_fail "refusing root as the output directory"
    [[ ! -e "$output" && ! -L "$output" ]] || hyg_fail "output directory already exists: $output"

    parent="${output%/*}"
    mkdir -p -- "${parent:-/}"
    parent="$(realpath -e -- "${parent:-/}" && printf '.')"
    parent="${parent%$'\n.'}"
    output="${parent%/}/${output##*/}"
    [[ "$output" != *$'\n'* ]] || hyg_fail "output path contains a newline"
    [[ ! -e "$output" && ! -L "$output" ]] || hyg_fail "output directory already exists: $output"

    # Finish allocation before handling a group signal so the EXIT trap knows the pathname.
    catalog_staging="$(trap '' HUP INT TERM; exec mktemp -d -- "${parent%/}/$prefix.XXXXXX")"
    local staging="$catalog_staging"
    local failure="$staging/.tool-failure"

    # A foreground command defers Bash signal traps. Wait on a separate job so canceling
    # the builder can stop the entire build before removing its private staging directory.
    set -m
    catalog_building=true
    (
        set +m

        # The shared validators and bundlers sometimes consume stdout inside a test or
        # translate a failed command into a validation error. Retain the tool's status.
        export CATALOG_BUILD_TOOL_FAILURE="$failure"
        # The sourced libraries and the child bundler call these functions by name.
        # shellcheck disable=SC2317
        {
            sha256sum() { catalog_run_tool sha256sum "$@"; }
            sqlite3() { catalog_run_tool sqlite3 "$@"; }
            wc() { catalog_run_tool wc "$@"; }
            cat() { catalog_run_tool cat "$@"; }
            cmp() { catalog_run_tool cmp "$@"; }
        }
        export -f catalog_run_tool sha256sum sqlite3 wc cat cmp

        catalog_phase "$@" "$staging"
        sync -f -- "$staging"
        # Same-parent rename. Older GNU mv can return zero when it skips an existing target.
        mv -nT -- "$staging" "$output"
        [[ ! -e "$staging" && ! -L "$staging" ]] || hyg_fail "output directory already exists: $output"
        sync -f -- "$parent"
    ) &
    set +m
    wait "$!" || status=$?
    catalog_building=false
    if [[ -s "$failure" ]]; then
        IFS=' ' read -r status tool < "$failure"
        printf 'catalog error: %s exited with status %s\n' "$tool" "$status" >&2
    fi
    (( status == 0 )) || exit "$status"
    trap - EXIT

    printf 'Built deterministic %s artifacts: %s\n' "$title" "$output"
    printf 'Installable bundle: %s\n' "$output/$bundle"
}

usage() {
    command cat >&2 <<USAGE
Usage: $0 (--source COMPRESSED_FILE | --fetch) OUTPUT_DIRECTORY

--source uses an existing compressed HYG 4.4 input and performs no network I/O.
--fetch explicitly downloads the pinned compressed input over HTTPS.
Install the resulting bundle with the deployment CLI catalog install command.
USAGE
}

build_hyg44() {
    local source_file="$1" fetch="$2" staging="$3"
    local compressed="$staging/hyg_v44.csv.gz" csv="$staging/hyg_v44.csv"
    local database="$staging/$HYG44_DATABASE_FILE"

    if [[ "$fetch" == true ]]; then
        printf 'Fetching explicitly requested pinned HYG 4.4 source: %s\n' "$HYG44_SOURCE_URL"
        curl --fail --location --proto '=https' --tlsv1.2 --output "$compressed" -- "$HYG44_SOURCE_URL"
    else
        cp -P -- "$source_file" "$compressed"
    fi
    catalog_phase hyg_verify_file "$compressed" "$HYG44_COMPRESSED_LENGTH" "$HYG44_COMPRESSED_SHA256" "compressed HYG source"
    gzip --decompress --stdout -- "$compressed" > "$csv"
    catalog_phase hyg_verify_file "$csv" "$HYG44_DECOMPRESSED_LENGTH" "$HYG44_DECOMPRESSED_SHA256" "decompressed HYG source"

    hyg44_build_database "$csv" "$database"
    catalog_phase hyg44_validate_database "$database"
    catalog_phase "$SCRIPT_DIR/bundle-hyg-v44.sh" "$database" "$staging/$HYG44_PACKAGE_VERSION.bundle"
    chmod 0444 -- "$compressed" "$csv" "$database"
    sync -f -- "$compressed"
    sync -f -- "$csv"
    sync -f -- "$database"
}

hyg44_main() {
    set -euo pipefail
    shopt -s inherit_errexit
    umask 022
    trap 'exit 129' HUP
    trap 'exit 130' INT
    trap 'exit 143' TERM

    local script_parent
    script_parent="$(dirname -- "${BASH_SOURCE[0]}")"
    SCRIPT_DIR="$(CDPATH='' cd -P -- "$script_parent" && pwd -P)"
    readonly SCRIPT_DIR
    # shellcheck source=scripts/catalog/hyg-v44-common.sh
    source "$SCRIPT_DIR/hyg-v44-common.sh"

    if [[ $# -eq 1 && ( "$1" == --help || "$1" == -h ) ]]; then
        usage
        return 0
    fi

    local source_file="" fetch=false output_argument=""
    while (( $# > 0 )); do
        case "$1" in
            --source)
                [[ $# -ge 2 && -n "$2" && "$2" != -* && -z "$source_file" && "$fetch" == false ]] || catalog_usage_error
                source_file="$2"
                shift 2
                ;;
            --fetch)
                [[ "$fetch" == false && -z "$source_file" ]] || catalog_usage_error
                fetch=true
                shift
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
    [[ $# -eq 0 && -n "$output_argument" && ( -n "$source_file" || "$fetch" == true ) ]] || catalog_usage_error

    hyg_require_commands chmod cp gzip mkdir mktemp mv realpath rm sha256sum sqlite3 sync wc
    # Keep the identity line first, including when the version gate rejects the tool.
    hyg_print_sqlite_identity
    hyg_check_sqlite_version
    if [[ "$fetch" == true ]]; then
        hyg_require_commands curl
    else
        source_file="$(catalog_operand "$source_file")"
        [[ -f "$source_file" ]] || hyg_fail "source is missing or is not a regular file: $source_file"
    fi

    catalog_publish_build "$output_argument" .hyg-build "HYG 4.4" "$HYG44_PACKAGE_VERSION.bundle" \
        build_hyg44 "$source_file" "$fetch"
}

if [[ "${BASH_SOURCE[0]}" == "$0" ]]; then
    hyg44_main "$@"
fi
