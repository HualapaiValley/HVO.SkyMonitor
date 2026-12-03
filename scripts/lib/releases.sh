# shellcheck shell=bash
# Which release is the newest final release (install contract section 3, #1310), sourced by scripts/release:publish and
# scripts/release:tag-latest so publishing a release and moving the image's latest tag decide alike. It needs jq.
#
#   release_newest_final <releases>
#
# The version, X.Y.Z, of the highest published final release in <releases>, a JSON array of releases as
# github_api_read_releases (scripts/lib/github-api.sh) prints them: neither a draft nor a pre-release, with a tag
# vX.Y.Z. It prints nothing when there is none. Versions compare as numbers, so 1.10.0 is newer than 1.9.0.
#
#   release_is_newer <version> <newest>
#
# Whether the final version X.Y.Z <version> is newer than <newest>, the output of release_newest_final: true when
# <newest> is empty.

# Use the same grammar and ordering for selecting and comparing versions.
# With no leading zeros, digit count then digit text compares each component
# exactly, including on jq builds that store numbers as doubles.
_release_version_jq() {
    local filter="$1"
    shift
    jq "$@" '
        def final_version: test("\\A(0|[1-9][0-9]*)(\\.(0|[1-9][0-9]*)){2}\\z");
        def version_key: split(".") | map([length, .]);
    '"$filter"
}

release_newest_final() {
    [[ $# == 1 ]] || return 1
    _release_version_jq '
        if length != 1 or (.[0] | type != "array" or any(.[];
            type != "object" or (.tag_name | type != "string") or
            (.draft | type != "boolean") or (.prerelease | type != "boolean")))
        then error("expected one array of releases") else .[0] end
        | map(select(.draft == false and .prerelease == false) | .tag_name
              | select(startswith("v")) | ltrimstr("v") | select(final_version))
        | max_by(version_key) // ""' -rs <<<"$1"
}

release_is_newer() {
    [[ $# == 2 ]] || return 1
    # The two variables in the filter are jq's --arg bindings.
    # shellcheck disable=SC2016
    _release_version_jq '
        ($version | final_version) and
        ($newest == "" or (($newest | final_version) and
            (($version | version_key) > ($newest | version_key))))' \
        -en --arg version "$1" --arg newest "$2" >/dev/null
}
