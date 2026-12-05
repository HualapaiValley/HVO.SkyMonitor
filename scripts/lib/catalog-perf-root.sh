#!/usr/bin/env bash
# Shape validation for HVO_CATALOG_PERF_ROOT, shared by the acceptance campaigns that mount it.
#
# The installed catalog tree carries two levels that both exist, are both readable directories, and both look
# plausible to someone reading either contract on its own:
#
#   .../catalogs/hyg-v44-production                 <- the root; holds "current" beside "versions/"
#   .../catalogs/hyg-v44-production/versions/...    <- one version directory
#
# The campaigns mount the root, because the container resolves a "current" pointer that lives in it. The
# Deployment CLI installer bundle variable takes the version directory and refuses "current" outright. Passing
# the version directory here used to satisfy a -d test and then fail five minutes later inside the container,
# as an unhandled "Catalog current pointer is missing" that surfaced as a login-endpoint timeout.
#
# One coupling to know about before pinning a package version. The pointer requirement holds only in the
# pointer mode. CatalogSnapshotResolver.Resolve reads "current" only when ExpectedPackageVersion is null;
# set Catalog:RequiredPackageVersion and it takes ReadExactVersion and never looks at the pointer, so a root
# with no pointer is entirely acceptable to the container while this check refuses it. That is the one
# direction in which this check can be wrong, and it is unreachable today: nothing under deploy/ sets
# Catalog__RequiredPackageVersion, and the only code that does is the Deployment CLI, which does not read
# HVO_CATALOG_PERF_ROOT at all. A future campaign that pins a version has to relax this check rather than
# satisfy it, because a pointerless root would then be correct rather than a mistake.

# Fails with an exit-2 diagnostic unless the path is the installed catalog root the container can resolve.
# Deliberately shape-only: the reviewed-database identity check belongs to the campaign that pins a package
# version, and a campaign that only mounts the tree must not be made to pin one.
assert_catalog_perf_root_shape() {
    local root physical_root logical_root root_prefix pointer target resolved databases link_component
    # Match IsValidVersion's ASCII ranges regardless of the caller's collation.
    local LC_ALL=C

    # Guard against cd "" using the working directory and nounset aborting on a missing argument.
    if [[ -z "${1:-}" ]]; then
        printf 'HVO_CATALOG_PERF_ROOT must name a directory this process can enter, and was empty or unset.\n' >&2
        return 2
    fi
    root="$1"
    if [[ "$root" != /* ]]; then
        root="./$root"
    fi
    # The relative anchor makes names such as "-" literal. The markers preserve trailing newlines from pwd.
    if ! physical_root="$(CDPATH='' cd -P -- "$root" 2>/dev/null && pwd -P && printf '.')"; then
        printf 'HVO_CATALOG_PERF_ROOT must name a directory this process can enter: %s\n' "$1" >&2
        return 2
    fi
    # cp traverses links physically while .NET normalizes ".." lexically. POSIX mode makes cd -L
    # report a failure when the logical directory cannot be entered.
    if ! logical_root="$(set -o posix && CDPATH='' cd -L -- "$root" 2>/dev/null && pwd -P && printf '.')" ||
        [[ "$logical_root" != "$physical_root" ]]; then
        printf 'HVO_CATALOG_PERF_ROOT path %s is ambiguous because it combines a symbolic link with "..". Use a path without "..".\n' \
            "$1" >&2
        return 2
    fi
    root="${physical_root%$'\n.'}"
    root_prefix="${root%/}/"
    pointer="${root_prefix}current"
    if [[ ! -L "$pointer" ]]; then
        printf 'HVO_CATALOG_PERF_ROOT must be the installed catalog root holding the "current" pointer, not a version directory: %s\n' "$root" >&2
        if [[ "$root" == */versions/* ]]; then
            printf 'That path is a version directory. The root this variable takes is %s.\n' "${root%/versions/*}" >&2
        fi
        printf 'The Deployment CLI installer bundle variable takes the version directory; this one takes the root above it.\n' >&2
        return 2
    fi
    # Keep the link text intact so a trailing newline is rejected by the version grammar.
    if ! target="$(readlink -n "$pointer" && printf '.')"; then
        printf 'Unable to read the "current" pointer at %s.\n' "$pointer" >&2
        return 2
    fi
    target="${target%.}"
    # Two checks on the target, because they catch different escapes and neither subsumes the other. This one is
    # textual: the pointer must name a single directory under versions/, which is the only thing CatalogInstaller
    # ever writes there. It refuses a pointer into a nested path or into a sibling of versions/, both of which
    # resolve inside the root and so pass the check below. Adopted from the independent implementation on #822,
    # which caught these two and not the one below; the cross-probe recording that is in the PR ledger.
    # The segment must start with a letter or digit, which is what the container's version validator requires. A
    # bare "?" here admits "versions/.", whose single dot satisfies the pattern, is not a link, resolves to
    # versions/ inside the root, and counts one database on a single-version root. The container refuses it twice,
    # in the contained-path check and again in version validation, so this admitted a root the container rejects.
    # The first character is not the whole rule. IsValidVersion also constrains every remaining character to an
    # ASCII alphanumeric or . _ + - so a name like "1.0 0" passes a first-character-only pattern, is not a link,
    # resolves inside the root and counts one database. The third clause tests the segment after versions/ for any
    # character outside that set. The prefix is stripped first because the slash itself is outside the set.
    if [[ "$target" != versions/[A-Za-z0-9]* || "$target" == */*/* || "${target#versions/}" == *[!A-Za-z0-9._+-]* ]]; then
        printf 'The "current" pointer in %s must target versions/PACKAGE_VERSION; it targets %s.\n' \
            "$root" "$target" >&2
        return 2
    fi
    # The container applies a stronger rule than containment, and this precondition has to match it rather than
    # approximate it. ReadPointer calls EnsureDirectoryIsNotLink on the versions directory and again on the
    # snapshot directory, so no component of the resolved path may be a link, whatever it points at. Containment
    # alone admits a link whose target stays inside the root: it resolves under the root, both count scopes pass,
    # and nothing below fires, so this function returns success on a root the container then refuses. That is the
    # original failure mode intact, an unhandled pointer error surfacing minutes later at an unrelated endpoint,
    # which is exactly what this file exists to refuse first. Two shapes reach it, a linked version directory and
    # a linked versions/, and a superset check against the container contract found them and nothing else.
    #
    # The "current" pointer is deliberately not checked here. It is a link by design and the container reads it
    # as one; it is validated above as a pointer, not as a path component.
    for link_component in "${root_prefix}versions" "$root_prefix$target"; do
        if [[ -L "$link_component" ]]; then
            printf 'No directory on the resolved catalog path may be a symbolic link, and %s is one. The container refuses this root whatever the link targets, including a target that stays inside the root.\n' \
                "$link_component" >&2
            return 2
        fi
    done
    resolved="$(cd -P "$root_prefix$target" 2>/dev/null && pwd -P)" || resolved=''
    if [[ -z "$resolved" || "$resolved" != "$root_prefix"* ]]; then
        printf 'The "current" pointer in %s must resolve to a directory inside the same root; it points at %s.\n' \
            "$root" "$target" >&2
        return 2
    fi
    # Scoped to the version "current" resolves to, not to the whole root. A root that has taken an upgrade
    # legitimately holds more than one version, and it does not get there by the pointer moving. The installer does
    # not repoint "current": EnsureLegacyCurrentPointer returns early when the link already exists and is the only
    # place in src that creates it, so selection is a configuration write. A second install adds a version directory
    # and leaves the pointer where it was, collection is a separate step that refuses to remove a referenced version,
    # and rollback needs the outgoing version still on disk to have anything to roll back to. Counting across the root rejected every such root, and every root holding a
    # ".gc-" tombstone, which is the ordinary state of an installation that has been upgraded once. What this check is
    # for is that the directory the container opens is unambiguous, and that is the resolved version alone.
    # Emit one marker per regular file or symlink with a .sqlite name. The precision in %.0s discards the
    # pathname so an embedded newline cannot change the count. Partial results from a failed walk are unusable.
    if ! databases="$(find "$resolved" -name '*.sqlite' \
        \( -type f -exec printf 'f%.0s' {} + -o -type l -exec printf 'l%.0s' {} + \))"; then
        printf 'Unable to inspect catalog databases in %s.\n' "$resolved" >&2
        return 2
    fi
    if [[ "$databases" != f ]]; then
        printf 'The catalog version %s that "current" resolves to must contain exactly one catalog database as a regular file, with no .sqlite symbolic links.\n' \
            "$resolved" >&2
        return 2
    fi
}
