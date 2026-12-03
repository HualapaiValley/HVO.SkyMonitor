#!/usr/bin/env bash
set -euo pipefail
umask 022

usage() {
    printf 'Usage: %s OUTPUT_DIRECTORY\n' "$0" >&2
}
case "${1-}" in
    -h|--help) usage; [[ $# == 1 ]] || exit 2; exit 0 ;;
    --) shift ;;
    -*) usage; exit 2 ;;
esac
[[ $# == 1 && -n "$1" ]] || { usage; exit 2; }

SCRIPT_DIR="$(CDPATH='' cd -P -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
readonly SCRIPT_DIR
# shellcheck source=scripts/catalog/hyg-v44-openngc-common.sh
source "$SCRIPT_DIR/hyg-v44-openngc-common.sh"
hyg_require_commands chmod cp find git mkdir mktemp mv rm sha256sum sort wc
hyg_openngc_begin_staging "$1" .openngc-fetch

# A caller such as a Git hook can export its own repository, index or command
# configuration. The fetch owns a fresh checkout and must use its local state.
unset GIT_DIR GIT_COMMON_DIR GIT_WORK_TREE GIT_IMPLICIT_WORK_TREE GIT_INDEX_FILE GIT_PREFIX \
    GIT_OBJECT_DIRECTORY GIT_ALTERNATE_OBJECT_DIRECTORIES GIT_SHALLOW_FILE GIT_GRAFT_FILE \
    GIT_NO_REPLACE_OBJECTS GIT_REPLACE_REF_BASE GIT_CONFIG GIT_CONFIG_PARAMETERS GIT_CONFIG_COUNT \
    GIT_TEMPLATE_DIR GIT_ALLOW_PROTOCOL
pinned_git() {
    GIT_CONFIG_GLOBAL=/dev/null GIT_CONFIG_SYSTEM=/dev/null GIT_CONFIG_NOSYSTEM=1 GIT_TERMINAL_PROMPT=0 \
        git -c protocol.allow=never -c protocol.https.allow=always -c advice.detachedHead=false "$@"
}
pinned_git init --quiet "$staging/checkout"
pinned_git -C "$staging/checkout" fetch --quiet --depth 1 "$OPENNGC_PROJECT_URL" "$OPENNGC_COMMIT"
fetched_commit="$(pinned_git -C "$staging/checkout" rev-parse --verify 'FETCH_HEAD^{commit}')"
[[ "$fetched_commit" == "$OPENNGC_COMMIT" ]] || hyg_fail 'unexpected source commit'
pinned_git -C "$staging/checkout" checkout --quiet --detach FETCH_HEAD
hygngc_stage_openngc_source "$staging/checkout" "$staging/verified"
chmod -R -- u+w "$staging/checkout"
rm -rf -- "$staging/checkout"
hyg_openngc_publish "$staging/verified" "$output"
rm -rf -- "$staging"
staging=''
printf 'Verified pinned public OpenNGC inputs.\n'
