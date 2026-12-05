#!/usr/bin/env bash
set -euo pipefail
umask 022

readonly SQLITE_VERSION=3.45.1
readonly SQLITE_ARCHIVE=sqlite-autoconf-3450100.tar.gz
readonly SQLITE_SOURCE_URL="https://www.sqlite.org/2024/$SQLITE_ARCHIVE"
readonly SQLITE_SOURCE_LENGTH=3232682
readonly SQLITE_SOURCE_SHA256=cd9c27841b7a5932c9897651e20b86c701dd740556989b01ca596fcfa3d49a0a
readonly INSTALL_ROOT=/usr/local/lib/hvo/sqlite-$SQLITE_VERSION
readonly COMMAND_LINK=/usr/local/bin/sqlite3
readonly JSON_PROBE="SELECT json_extract('{\"ready\":true}', '$.ready');"

usage() {
    cat >&2 <<USAGE
Usage: $0 (--source ARCHIVE | --fetch)

Installs the pinned SQLite $SQLITE_VERSION CLI without replacing the operating
system SQLite library. --source performs no network I/O. --fetch explicitly
downloads the checksum-pinned source archive over HTTPS.
USAGE
}

fail() {
    printf 'sqlite installer error: %s\n' "$*" >&2
    exit 1
}

require_safe_directory() {
    local directory="$1" identity owner mode
    [[ -d "$directory" && ! -L "$directory" ]] ||
        fail "install directory is not a physical directory: $directory"
    identity="$(stat -c '%u %a' -- "$directory")"
    IFS=' ' read -r owner mode <<< "$identity"
    [[ "$owner" == 0 && "$mode" =~ ^[0-7]{1,4}$ ]] && (( (8#$mode & 0022) == 0 )) ||
        fail "install directory is not root-owned or is group- or world-writable: $directory"
}

ensure_install_parent() {
    local directory="$1" parent
    if [[ "$directory" != / ]]; then
        parent="${directory%/*}"
        ensure_install_parent "${parent:-/}"
        if [[ ! -e "$directory" && ! -L "$directory" ]]; then
            mkdir -m 0755 -- "$directory" 2>/dev/null || [[ -d "$directory" && ! -L "$directory" ]] ||
                fail "cannot create install directory: $directory"
        fi
    fi
    require_safe_directory "$directory"
}

check_command_link() {
    [[ ! -e "$COMMAND_LINK" || -L "$COMMAND_LINK" ]] ||
        fail "refusing to replace non-symlink command: $COMMAND_LINK"
}

case "${1-}" in
    --source)
        # An option-shaped filename can be spelled with an explicit ./ prefix.
        [[ $# -eq 2 && -n "$2" && "$2" != --* && "$2" != -h ]] || { usage; exit 2; }
        source_file="$2"
        ;;
    --fetch)
        [[ $# -eq 1 ]] || { usage; exit 2; }
        source_file=""
        ;;
    --help|-h)
        [[ $# -eq 1 ]] || { usage; exit 2; }
        usage
        exit 0
        ;;
    *) usage; exit 2 ;;
esac

[[ $EUID -eq 0 ]] || fail "run as root to install beneath /usr/local"
for required in cc chmod install ln make mkdir mktemp mv nproc readlink realpath rm sha256sum stat tar wc; do
    command -v "$required" >/dev/null || fail "missing required command: $required"
done
if [[ -z "$source_file" ]]; then
    command -v curl >/dev/null || fail "missing required command: curl"
else
    [[ -f "$source_file" && ! -L "$source_file" ]] || fail "source is not a regular nonsymlink file: $source_file"
fi
check_command_link

work=""
install_staging=""
cleanup() {
    local status=$?
    if [[ -n "$work" ]]; then
        rm -rf -- "$work" || { [[ "$status" -ne 0 ]] || status=1; }
    fi
    if [[ -n "$install_staging" ]]; then
        rm -rf -- "$install_staging" || { [[ "$status" -ne 0 ]] || status=1; }
    fi
    exit "$status"
}
trap cleanup EXIT
trap 'exit 129' HUP
trap 'exit 130' INT
trap 'exit 143' TERM

work_parent="$(realpath -e -- "${TMPDIR:-/tmp}" && printf '.')"
work_parent="${work_parent%$'\n.'}"
[[ "$work_parent" == /* && -d "$work_parent" && ! -L "$work_parent" ]] ||
    fail "temporary directory is missing or unsafe: $work_parent"
work="$(mktemp -d -- "$work_parent/hvo-sqlite-install.XXXXXX")"
archive="$work/$SQLITE_ARCHIVE"
if [[ -z "$source_file" ]]; then
    curl --disable --fail --location --proto '=https' --tlsv1.2 --connect-timeout 30 --max-time 180 \
        --max-redirs 5 --max-filesize "$SQLITE_SOURCE_LENGTH" "$SQLITE_SOURCE_URL" --output "$archive"
else
    install -m 0600 -- "$source_file" "$archive"
fi

[[ -f "$archive" && ! -L "$archive" ]] || fail "source archive is not a regular nonsymlink file"
archive_length="$(wc -c < "$archive")"
[[ "$archive_length" =~ ^[[:blank:]]*"$SQLITE_SOURCE_LENGTH"[[:blank:]]*$ ]] || fail "source archive length mismatch"
archive_hash="$(sha256sum < "$archive")"
[[ "${archive_hash%% *}" == "$SQLITE_SOURCE_SHA256" ]] || fail "source archive SHA-256 mismatch"

mkdir -- "$work/source" "$work/prefix"
tar -xzf "$archive" -C "$work/source" --strip-components=1
(
    CDPATH='' cd -P -- "$work/source"
    ./configure \
      --prefix="$work/prefix" \
      --disable-shared \
      --enable-static \
      --enable-static-shell \
      --disable-readline \
      --disable-editline \
      --disable-dynamic-extensions \
      CFLAGS='-O2'
    jobs="$(nproc)"
    [[ "$jobs" =~ ^[1-9][0-9]*$ ]] || fail "nproc did not report a positive job count"
    make -j"$jobs" sqlite3
)

built="$work/source/sqlite3"
[[ -f "$built" && ! -L "$built" && -x "$built" ]] || fail "build did not produce sqlite3"
actual_version="$("$built" --version)"
[[ "${actual_version%% *}" == "$SQLITE_VERSION" ]] || fail "built CLI version mismatch"
json_result="$("$built" -batch -init /dev/null ':memory:' "$JSON_PROBE")"
[[ "$json_result" == 1 ]] || fail "built CLI lacks required JSON support"

install_parent="${INSTALL_ROOT%/*}"
ensure_install_parent "$install_parent"
ensure_install_parent "${COMMAND_LINK%/*}"
if [[ -e "$INSTALL_ROOT" || -L "$INSTALL_ROOT" ]]; then
    installed="$INSTALL_ROOT/bin/sqlite3"
    [[ -d "$INSTALL_ROOT" && ! -L "$INSTALL_ROOT" && -d "$INSTALL_ROOT/bin" && ! -L "$INSTALL_ROOT/bin" && \
       -f "$installed" && ! -L "$installed" && -x "$installed" && \
       -f "$INSTALL_ROOT/source.sha256" && ! -L "$INSTALL_ROOT/source.sha256" ]] || \
      fail "existing install root is not a valid physical installation: $INSTALL_ROOT"
    require_safe_directory "$INSTALL_ROOT"
    require_safe_directory "$INSTALL_ROOT/bin"
    installed_owner="$(stat -c '%u' -- "$installed")"
    [[ "$installed_owner" == 0 ]] || fail "existing SQLite CLI is not owned by root"
    installed_mode="$(stat -c '%a' -- "$installed")"
    [[ "$installed_mode" =~ ^[0-7]{1,4}$ ]] && (( (8#$installed_mode & 0022) == 0 )) ||
        fail "existing SQLite CLI is group- or world-writable"
    # Verify the existing executable before invoking it with root privileges.
    installed_sha256="$(sha256sum < "$installed")"
    installed_sha256="${installed_sha256%% *}"
    built_sha256="$(sha256sum < "$built")"
    [[ "$installed_sha256" =~ ^[0-9a-f]{64}$ && "$installed_sha256" == "${built_sha256%% *}" ]] || \
      fail "existing SQLite CLI differs from the checksum-verified source build"
    [[ "$(<"$INSTALL_ROOT/source.sha256")" == "$SQLITE_SOURCE_SHA256  $SQLITE_ARCHIVE" ]] || \
      fail "existing install has the wrong source identity"
    installed_version="$("$installed" --version)"
    [[ "${installed_version%% *}" == "$SQLITE_VERSION" ]] || fail "existing install has the wrong version"
    json_result="$("$installed" -batch -init /dev/null ':memory:' "$JSON_PROBE")"
    [[ "$json_result" == 1 ]] || fail "existing install lacks required JSON support"
else
    install_staging="$(mktemp -d -- "$install_parent/.sqlite-$SQLITE_VERSION.XXXXXX")"
    mkdir -m 0755 -- "$install_staging/bin"
    install -m 0755 -- "$built" "$install_staging/bin/sqlite3"
    printf '%s  %s\n' "$SQLITE_SOURCE_SHA256" "$SQLITE_ARCHIVE" > "$install_staging/source.sha256"
    chmod -- 0644 "$install_staging/source.sha256"
    chmod -- 0755 "$install_staging"
    mv -Tn -- "$install_staging" "$INSTALL_ROOT"
    [[ ! -e "$install_staging" ]] || fail "install root appeared during installation: $INSTALL_ROOT"
    install_staging=""
fi
chmod -- 0755 "$INSTALL_ROOT" "$INSTALL_ROOT/bin"

check_command_link
if [[ -L "$COMMAND_LINK" ]]; then
    ln -sfnT -- "$INSTALL_ROOT/bin/sqlite3" "$COMMAND_LINK"
else
    ln -sT -- "$INSTALL_ROOT/bin/sqlite3" "$COMMAND_LINK"
fi
link_target="$(readlink -f -- "$COMMAND_LINK")"
[[ "$link_target" == "$INSTALL_ROOT/bin/sqlite3" ]] || fail "command link verification failed"
actual_version="$("$COMMAND_LINK" --version)"
[[ "${actual_version%% *}" == "$SQLITE_VERSION" ]] || fail "installed CLI version verification failed"

printf 'SQLite %s CLI installed at %s.\n' "$SQLITE_VERSION" "$INSTALL_ROOT/bin/sqlite3"
