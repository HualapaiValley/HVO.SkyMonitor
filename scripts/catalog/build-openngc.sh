#!/usr/bin/env bash
set -euo pipefail
umask 022

usage() {
    printf 'Usage: %s --openngc-source PINNED_CHECKOUT OUTPUT_DIRECTORY\n' "$0" >&2
}
case "${1-}" in
    -h|--help) usage; [[ $# == 1 ]] || exit 2; exit 0 ;;
esac
[[ $# -ge 2 && "$1" == --openngc-source && -n "$2" && "$2" != -* ]] || { usage; exit 2; }
source_argument="$2"
shift 2
case "${1-}" in
    --) shift ;;
    -*) usage; exit 2 ;;
esac
[[ $# == 1 && -n "$1" ]] || { usage; exit 2; }

SCRIPT_DIR="$(CDPATH='' cd -P -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
readonly SCRIPT_DIR
# shellcheck source=scripts/catalog/hyg-v44-openngc-common.sh
source "$SCRIPT_DIR/hyg-v44-openngc-common.sh"
hyg_require_commands cat chmod cp find mkdir mktemp mv python3 realpath rm sha256sum sort sqlite3 sync wc
hyg_print_sqlite_identity
hyg_check_sqlite_version
hyg_openngc_operand "$source_argument"
source_root="$REPLY"
[[ -d "$source_root" && ! -L "$source_root" ]] || hyg_fail "OpenNGC source is missing or is not a directory: $source_root"
hyg_openngc_begin_staging "$1" .openngc

hygngc_stage_openngc_source "$source_root" "$staging/inputs"
database="$staging/openngc.sqlite"
sqlite3 -batch "$database" 'CREATE TABLE catalog_metadata (key TEXT PRIMARY KEY NOT NULL, value TEXT NOT NULL) WITHOUT ROWID;'
# The existing source transformation is independent of star tables. Retain exactly
# its facts/aliases/tombstones/outlines, then publish a standalone schema identity.
hygngc_compose_database "$staging/inputs" "$database"
expected=""
for transformation in "${HYGNGC_TRANSFORMATIONS[@]}"; do
    expected+="${expected:+$'\n'}$transformation"
done
hygngc_expect "$database" 'recorded transformations' "$expected" \
    "SELECT group_concat(id || '|' || count || '|' || subjects, char(10) ORDER BY ordinal) FROM build_transformations;"
hygngc_finish_database "$database"
sqlite3 -batch "$database" > /dev/null <<'SQL'
.bail on
PRAGMA secure_delete=ON;
INSERT INTO catalog_metadata VALUES
 ('name','OpenNGC v20260501'), ('catalog_version','v20260501'),
 ('schema_version','5'), ('preprocessing_version','6'),
 ('source_url','https://github.com/mattiaverga/OpenNGC'), ('license','CC BY-SA 4.0');
PRAGMA user_version=5;
VACUUM;
SQL
python3 "$SCRIPT_DIR/package-openngc.py" "$database" "$staging/bundle"
chmod -R -- u+w "$staging/inputs"
rm -rf -- "$staging/inputs"
rm -- "$database"
mv -- "$staging/bundle" "$staging/openngc-v20260501-p6-s5-r1.bundle"
sync -f -- "$staging"
hyg_openngc_publish "$staging" "$output"
staging=''
sync -f -- .
printf 'Built verified standalone OpenNGC bundle.\n'
