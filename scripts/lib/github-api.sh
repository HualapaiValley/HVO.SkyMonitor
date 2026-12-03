# shellcheck shell=bash
# Strict GitHub API reads for the release and pre-release scripts. It needs gh and jq.
#
#   github_api_read [--absent-ok] <what> <shape> <path> [gh api arguments...]
#
# Reads <path> with gh api --include and prints the body only when the read is certain: gh exited 0, GitHub answered
# 200, the body is exactly one JSON document, and the jq expression <shape> holds for all of it. With --absent-ok,
# GitHub's own 404 (gh failing, a 404 status line, and one JSON object with a string message) returns
# GITHUB_API_ABSENT and prints nothing. Anything else is not an answer: it prints "::error::cannot read <what>
# (<reason>)" with gh's own message and returns 1. That is another status, a 404 that is not GitHub's, a 200 that gh
# still failed (an answer cut short), no answer at all, an empty, invalid or repeated body, or a body of another shape.
#
#   github_api_read_list <what> <element-shape> <path> [gh api arguments...]
#
# Reads every page of a list, 100 entries a page, each page strictly as above: one array of at most 100 elements, each
# satisfying <element-shape>. It stops at the first short page and prints the entries as one array. It never relies on
# gh api --paginate, whose pages arrive as several JSON documents. A full hundredth page fails the read.
#
#   github_api_read_releases <repository>
#
# Every release of <repository> the token can see (drafts too, with a token that can write), as one array whose every
# element has a string tag_name and boolean draft and prerelease.

GITHUB_API_ABSENT=3

# One private directory per public read, including all the pages of a list.
# Keep traps in a subshell so a sourced caller retains its own cleanup policy.
_github_api_with_workdir() (
    local reader="$1" work cleanup pending=0 parent="${TMPDIR:-/tmp}"
    local hup int term
    shift
    set +C  # Subsequent pages reuse the private answer, error and body files.
    [[ "$parent" == /* ]] || parent="./$parent"
    # Keep signals the caller explicitly ignored disabled in both phases.
    hup="$(trap -p HUP)"
    int="$(trap -p INT)"
    term="$(trap -p TERM)"
    # Defer cancellation until mktemp delivers the name and cleanup owns it.
    [[ "$hup" == "trap -- '' SIGHUP" ]] || trap 'pending=129' HUP
    [[ "$int" == "trap -- '' SIGINT" ]] || trap 'pending=130' INT
    [[ "$term" == "trap -- '' SIGTERM" ]] || trap 'pending=143' TERM
    work="$(trap '' HUP INT TERM; exec mktemp -d "$parent/github-api.XXXXXXXXXX")" || return 1
    if [[ "${work%/*}" != "$parent" || "${work##*/}" != github-api.?????????? || ! -d "$work" || -L "$work" ]]; then
        printf '::error::mktemp did not return a private GitHub API directory\n' >&2
        return 1
    fi
    # Bash 3.2 can unwind function locals before running EXIT. Bind the actual
    # path now, shell-quoted, and let removal finish even on a second signal.
    printf -v cleanup 'trap "" HUP INT TERM; rm -rf -- %q || exit 1' "$work"
    # shellcheck disable=SC2064
    trap "$cleanup" EXIT
    [[ "$hup" == "trap -- '' SIGHUP" ]] || trap 'exit 129' HUP
    [[ "$int" == "trap -- '' SIGINT" ]] || trap 'exit 130' INT
    [[ "$term" == "trap -- '' SIGTERM" ]] || trap 'exit 143' TERM
    ((pending == 0)) || exit "$pending"
    "$reader" "$work" "$@"
)

github_api_read() {
    local absent_ok=0
    if [[ "${1:-}" == --absent-ok ]]; then
        absent_ok=1
        shift
    fi
    if [[ $# -lt 3 || -z "$3" || "$3" == -* ]]; then
        printf '::error::usage: github_api_read [--absent-ok] <what> <shape> <path> [gh api arguments...]\n' >&2
        return 1
    fi
    _github_api_with_workdir _github_api_read "$absent_ok" "$@"
}

_github_api_read() {
    local work="$1" absent_ok="$2" what="$3" shape="$4" path="$5"
    shift 5
    local exit_status=0 code="" documents="" reason="" result=1 errors status
    local http_status='^HTTP/[0-9]+(\.[0-9]+)? ([0-9]{3})( .*)?$'
    # The exit status is kept: gh can fail after printing a complete-looking 200, and that is not an answer.
    gh api --include "$path" "$@" >"$work/answer" 2>"$work/errors" </dev/null || exit_status=$?
    # --include prints the status line, the headers and a blank line before the body.
    if IFS= read -r status <"$work/answer" && [[ "${status%$'\r'}" =~ $http_status ]]; then
        code="${BASH_REMATCH[2]}"
        # jq -s rejects an invalid body and counts the documents, so an empty or repeated body is not one answer.
        if LC_ALL=C sed -E $'1,/^\r?$/d' "$work/answer" >"$work/body"; then
            documents="$(jq -s 'length' "$work/body" 2>/dev/null)" || documents=""
        fi
    fi
    if [[ -z "$code" ]]; then
        reason="no answer from GitHub"
    elif [[ "$code" == 404 && "$exit_status" != 0 && "$documents" == 1 ]] &&
        jq -e 'type == "object" and (.message | type == "string")' "$work/body" >/dev/null 2>&1; then
        if [[ "$absent_ok" == 1 ]]; then
            result="$GITHUB_API_ABSENT"
        else
            reason=404
        fi
    elif [[ "$code" != 200 ]]; then
        reason="$code"
    elif [[ "$exit_status" != 0 ]]; then
        reason="200, but gh failed"
    elif [[ "$documents" != 1 ]]; then
        reason="200, but not one JSON document"
    # Leading whitespace keeps the supplied jq program in the filter position, including unary minus.
    elif ! jq -e " $shape" "$work/body" >/dev/null 2>&1; then
        reason="200, but not the expected answer"
    elif cat "$work/body"; then
        result=0
    else
        reason="the answer could not be passed on"
    fi
    if [[ -n "$reason" ]]; then
        errors="$(tr -s '\r\n' '  ' <"$work/errors" | sed 's/ *$//' | cut -c 1-300)"
        printf '::error::cannot read %s (%s)%s\n' "$what" "$reason" "${errors:+: $errors}" >&2
    fi
    return "$result"
}

github_api_read_list() {
    if [[ $# -lt 3 || -z "$3" || "$3" == -* ]]; then
        printf '::error::usage: github_api_read_list <what> <element-shape> <path> [gh api arguments...]\n' >&2
        return 1
    fi
    _github_api_with_workdir _github_api_read_pages "$@"
}

_github_api_read_pages() {
    local work="$1" what="$2" element="$3" path="$4"
    shift 4
    local page=1 page_file count separator='?'
    local -a pages=()
    [[ "$path" != *\?* ]] || separator='&'
    while :; do
        page_file="$work/page.$page"
        _github_api_read "$work" 0 "$what" "type == \"array\" and length <= 100 and all(.[]; $element)" \
            "$path${separator}per_page=100&page=$page" "$@" >"$page_file" || return 1
        pages+=("$page_file")
        if ! count="$(jq 'length' "$page_file")" || [[ -z "$count" ]]; then
            printf '::error::cannot read %s (its page could not be counted)\n' "$what" >&2
            return 1
        fi
        if ((count < 100)); then
            if jq -s 'add // []' "${pages[@]}" >"$work/list" && cat "$work/list"; then
                return 0
            fi
            printf '::error::cannot read %s (its pages could not be joined)\n' "$what" >&2
            return 1
        fi
        if ((page >= 100)); then
            printf '::error::cannot read %s (more than 100 pages of 100)\n' "$what" >&2
            return 1
        fi
        page=$((page + 1))
    done
}

github_api_read_releases() {
    if [[ $# -ne 1 ]]; then
        printf '::error::usage: github_api_read_releases <repository>\n' >&2
        return 1
    fi
    github_api_read_list "the releases of $1" \
        'type == "object" and (.tag_name | type == "string") and (.draft | type == "boolean") and (.prerelease | type == "boolean")' \
        "repos/$1/releases"
}
