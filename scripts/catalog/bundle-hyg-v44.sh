#!/usr/bin/env bash
# The composed packager sources this file after loading its catalog library.
if [[ "${BASH_SOURCE[0]}" == "$0" ]]; then
    set -euo pipefail
    umask 022
    SCRIPT_DIR="$(CDPATH='' cd -P -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
    readonly SCRIPT_DIR
    # shellcheck source=scripts/catalog/hyg-v44-common.sh
    source "$SCRIPT_DIR/hyg-v44-common.sh"
fi

bundle_usage() {
    printf 'Usage: %s DATABASE OUTPUT_BUNDLE_DIRECTORY\n' "$0" >&2
}

bundle_resolve_path() {
    local remaining="$1" label="$2" result_variable="$3" component path=''
    [[ "$remaining" == /* ]] || remaining="${PWD%/}/$remaining"
    # Check each component before processing any subsequent "..". A link
    # hidden by normalization must still be rejected.
    while [[ -n "$remaining" ]]; do
        component="${remaining%%/*}"
        if [[ "$remaining" == */* ]]; then
            remaining="${remaining#*/}"
        else
            remaining=''
        fi
        case "$component" in
            ''|.) ;;
            ..) path="${path%/*}" ;;
            *)
                path="$path/$component"
                [[ ! -L "$path" ]] || hyg_fail "$label path contains a symbolic link: $path"
                [[ -z "$remaining" || ! -e "$path" || -d "$path" ]] ||
                    hyg_fail "$label path component is not a directory: $path"
                ;;
        esac
    done
    printf -v "$result_variable" '%s' "${path:-/}"
}

# Hash stdin so GNU sha256sum never escapes a backslash or newline in the
# filename. Keep the status of the tool before printing the normalized value.
hyg_sha256() {
    local result
    result="$(sha256sum < "$1")" || return "$?"
    result="${result%% *}"
    [[ "$result" =~ ^[0-9a-f]{64}$ ]] ||
        { hyg_fail "sha256sum did not report a SHA-256 digest"; return 1; }
    printf '%s\n' "$result"
}

hyg_file_length() {
    local length
    length="$(wc -c < "$1")" || return "$?"
    printf '%d\n' "$length"
}

hyg_verify_file() {
    local path="$1" expected_length="$2" expected_sha256="$3" label="$4" actual
    [[ -f "$path" && ! -L "$path" ]] || hyg_fail "$label is missing or is not a regular file: $path"
    actual="$(hyg_file_length "$path")" || return "$?"
    [[ "$actual" == "$expected_length" ]] || hyg_fail "$label byte length does not match its manifest"
    actual="$(hyg_sha256 "$path")" || return "$?"
    [[ "$actual" == "$expected_sha256" ]] || hyg_fail "$label SHA-256 does not match its manifest"
}

# The library also uses these queries in comparisons. Discard stdout from a
# failing SQLite invocation so partial results cannot satisfy a comparison.
hyg_json_query() {
    local quoted_manifest="${1//\'/\'\'}" result
    result="$(sqlite3 -batch -noheader ':memory:' \
        "WITH input(document) AS (SELECT CAST(readfile('$quoted_manifest') AS TEXT)) $2")" || return "$?"
    printf '%s\n' "$result"
}

hyg_validate_manifest_document() {
    local manifest="$1" length duplicate_count
    [[ -f "$manifest" && ! -L "$manifest" ]] ||
        { hyg_fail "bundle manifest is missing or is not a regular file: $manifest"; return 1; }
    # Empty output in an arithmetic comparison is zero in Bash.
    length="$(hyg_file_length "$manifest")" || return "$?"
    [[ "$length" -le "$HYG_MAXIMUM_MANIFEST_LENGTH" ]] ||
        { hyg_fail "bundle manifest exceeds the maximum byte length"; return 1; }
    [[ "$(hyg_json_query "$manifest" 'SELECT json_valid(document) FROM input;')" == 1 ]] ||
        { hyg_fail "bundle manifest is malformed JSON"; return 1; }
    duplicate_count="$(hyg_json_query "$manifest" "SELECT count(*) FROM (SELECT parent, key FROM input, json_tree(document) WHERE key IS NOT NULL GROUP BY parent, key HAVING count(*) > 1);")" ||
        return "$?"
    [[ "$duplicate_count" == 0 ]] || hyg_fail "bundle manifest contains duplicate properties"
}

bundle_require_new_output() {
    [[ ! -e "$1" && ! -L "$1" ]] || hyg_fail "output bundle already exists: $bundle_output"
}

bundle_prepare() {
    local topology_source
    case "${1-}" in
        -h|--help)
            bundle_usage
            if [[ $# -eq 1 ]]; then exit 0; fi
            exit 2
            ;;
        --) shift ;;
        *)
            if [[ "${1-}" == -* || "${2-}" == -* ]]; then
                bundle_usage
                exit 2
            fi
            ;;
    esac
    if [[ $# -ne 2 || -z "$1" || -z "$2" ]]; then
        bundle_usage
        exit 2
    fi

    hyg_require_commands cat chmod cp mkdir mktemp mv realpath rm sha256sum sqlite3 sync wc
    hyg_check_sqlite_version
    bundle_repo_root="$(CDPATH='' cd -P -- "$SCRIPT_DIR/../.." && printf '%s/.' "$PWD")"
    bundle_repo_root="${bundle_repo_root%/.}"
    CDPATH='' cd -P -- .
    bundle_resolve_path "$1" database bundle_database
    bundle_database="$(realpath -s -- "$1" && printf '.')"
    bundle_database="${bundle_database%$'\n.'}"
    bundle_output=''
    bundle_resolve_path "$2" 'output bundle' bundle_output
    bundle_require_new_output "$bundle_output"
    bundle_output_parent="${bundle_output%/*}"
    bundle_output_parent="${bundle_output_parent:-/}"
    bundle_destination="./${bundle_output##*/}"

    topology_source="$bundle_repo_root/src/HVO.SkyMonitor.Astronomy/Data/d3-celestial-v0.7.32-topology.tsv"
    hyg_verify_file "$topology_source" "$HYG_TOPOLOGY_LENGTH" "$HYG_TOPOLOGY_SHA256" "embedded constellation topology"
}

bundle_cleanup() {
    local status="$1"
    trap - EXIT
    trap '' HUP INT TERM
    if [[ -n "$staging" ]]; then
        if [[ -d "$staging" && ! -L "$staging" ]]; then
            chmod u+w -- "$staging" 2>/dev/null || true
        fi
        rm -rf -- "$staging" || true
    fi
    exit "$status"
}

bundle_stage() {
    local interrupted=0 status=0
    bundle_resolve_path "$bundle_output" 'output bundle' bundle_output
    mkdir -p -- "$bundle_output_parent"
    CDPATH='' cd -P -- "$bundle_output_parent"
    [[ "$PWD" == "$bundle_output_parent" ]] || hyg_fail "output parent is not a safe directory: $bundle_output_parent"
    bundle_require_new_output "$bundle_destination"

    staging=''
    trap 'bundle_cleanup "$?"' EXIT
    # Let mktemp report the directory it created before acting on cancellation.
    trap 'interrupted=129' HUP
    trap 'interrupted=130' INT
    trap 'interrupted=143' TERM
    staging="$(trap '' HUP INT TERM; mktemp -d -- "./$1.XXXXXX")" || status=$?
    trap 'trap "" HUP INT TERM; exit 129' HUP
    trap 'trap "" HUP INT TERM; exit 130' INT
    trap 'trap "" HUP INT TERM; exit 143' TERM
    (( interrupted == 0 )) || exit "$interrupted"
    (( status == 0 )) || return "$status"
}

bundle_publish() {
    local name="$1" manifest_sha256 file move_status=0 move_diagnostic
    shift
    manifest_sha256="$(hyg_sha256 "$staging/$HYG_MANIFEST_FILE")"
    for file in "$HYG_MANIFEST_FILE" "$@"; do
        chmod 0444 -- "$staging/$file"
        sync -f -- "$staging/$file"
    done
    chmod 0555 -- "$staging"
    sync -f -- "$staging"

    # Keep both operands relative to the same opened parent. A concurrent
    # publisher can win, even between the existence check and the rename.
    bundle_resolve_path "$bundle_output" 'output bundle' bundle_output
    [[ . -ef "$bundle_output_parent" ]] || hyg_fail "output parent is not a safe directory: $bundle_output_parent"
    move_diagnostic="$(mv -T -n -- "$staging" "$bundle_destination" 2>&1)" || move_status=$?
    if [[ -e "$staging" || -L "$staging" ]]; then
        bundle_require_new_output "$bundle_destination"
        if (( move_status == 0 )); then
            hyg_fail "could not publish output bundle: $bundle_output"
        fi
    fi
    if [[ -n "$move_diagnostic" ]]; then
        printf '%s\n' "$move_diagnostic" >&2
    fi
    (( move_status == 0 )) || return "$move_status"

    staging=''
    sync -f -- .
    trap - EXIT HUP INT TERM
    printf 'Created verified %s production bundle: %s\n' "$name" "$bundle_output"
    printf 'Manifest SHA-256: %s\n' "$manifest_sha256"
}

bundle_hyg44() {
    local license_length license_sha256 attribution_length attribution_sha256
    bundle_prepare "$@"
    hyg44_validate_database "$bundle_database"

    bundle_stage .hyg-bundle
    cp -- "$bundle_database" "$staging/$HYG44_DATABASE_FILE"
    cp -- "$bundle_repo_root/docs/catalog/hyg-v44-license.md" "$staging/$HYG_LICENSE_FILE"
    cp -- "$bundle_repo_root/docs/catalog/hyg-v44-attribution.md" "$staging/$HYG_ATTRIBUTION_FILE"

    license_length="$(hyg_file_length "$staging/$HYG_LICENSE_FILE")"
    license_sha256="$(hyg_sha256 "$staging/$HYG_LICENSE_FILE")"
    attribution_length="$(hyg_file_length "$staging/$HYG_ATTRIBUTION_FILE")"
    attribution_sha256="$(hyg_sha256 "$staging/$HYG_ATTRIBUTION_FILE")"

    cat > "$staging/$HYG_MANIFEST_FILE" <<JSON
{
  "manifestVersion": 2,
  "package": {
    "kind": "production",
    "version": "$HYG44_PACKAGE_VERSION"
  },
  "catalog": {
    "id": "$HYG44_CATALOG_ID",
    "name": "$HYG44_CATALOG_NAME",
    "version": "$HYG44_CATALOG_VERSION"
  },
  "source": {
    "projectUrl": "$HYG44_SOURCE_PROJECT_URL",
    "downloadUrl": "$HYG44_SOURCE_URL",
    "oid": "$HYG44_SOURCE_OID",
    "compressed": {
      "sha256": "$HYG44_COMPRESSED_SHA256",
      "length": $HYG44_COMPRESSED_LENGTH
    },
    "decompressed": {
      "sha256": "$HYG44_DECOMPRESSED_SHA256",
      "length": $HYG44_DECOMPRESSED_LENGTH
    }
  },
  "schemaVersion": "$HYG44_SCHEMA_VERSION",
  "preprocessingVersion": "$HYG44_PREPROCESSING_VERSION",
  "serializer": {
    "name": "sqlite3",
    "version": "$HYG_REQUIRED_SQLITE_VERSION"
  },
  "database": {
    "relativePath": "$HYG44_DATABASE_FILE",
    "sha256": "$HYG44_DATABASE_SHA256",
    "length": $HYG44_DATABASE_LENGTH,
    "rowCount": $HYG44_EXPECTED_ROWS,
    "solCount": 0,
    "requiredColumn": "hipparcos_id"
  },
  "license": {
    "identifier": "$HYG44_LICENSE_IDENTIFIER",
    "url": "$HYG44_LICENSE_URL",
    "file": {
      "relativePath": "$HYG_LICENSE_FILE",
      "sha256": "$license_sha256",
      "length": $license_length
    },
    "attribution": {
      "relativePath": "$HYG_ATTRIBUTION_FILE",
      "sha256": "$attribution_sha256",
      "length": $attribution_length
    }
  },
  "topology": {
    "identity": "$HYG_TOPOLOGY_VERSION",
    "sha256": "$HYG_TOPOLOGY_SHA256",
    "constellationCount": 88,
    "segmentCount": 743
  }
}
JSON

    hyg44_validate_bundle "$staging"
    bundle_publish 'HYG 4.4' "$HYG44_DATABASE_FILE" "$HYG_LICENSE_FILE" "$HYG_ATTRIBUTION_FILE"
}

if [[ "${BASH_SOURCE[0]}" == "$0" ]]; then
    bundle_hyg44 "$@"
fi
