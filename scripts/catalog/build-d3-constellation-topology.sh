#!/usr/bin/env bash
set -euo pipefail

readonly VERSION="v0.7.32"
readonly LINES_SHA256="294f66bef5d5cf50b1e17f16d2efa1d97a15131612c68dd935adef6e7373e13c"
readonly STARS_SHA256="8e76cd774d38f8d232cfccfb0b72d6fba5832d36eeff1f514e46c25423e2ecb8"
readonly GENERATED_SHA256="70c253a00e0909ae0236dec0411afe837ebf8e493b2be7f84373b63c95c91621"
readonly BASE_URL="https://raw.githubusercontent.com/ofrohn/d3-celestial/$VERSION/data"

usage() {
  printf 'usage: %s OUTPUT_FILE\n' "$0" >&2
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

for command in curl jq mktemp mv realpath rm sha256sum sqlite3 sync; do
  command -v "$command" >/dev/null || { printf 'missing required command: %s\n' "$command" >&2; exit 1; }
done

# Resolve the parent only so an existing leaf symlink cannot redirect publication.
output_name="${1##*/}"
parent=.
[[ "$1" != */* ]] || parent="${1%/*}"
output_parent="$(realpath -m -- "${parent:-/}" && printf '.')"
output_parent="${output_parent%$'\n.'}"
[[ -d "$output_parent" && ! -L "$output_parent" ]] || { printf 'output parent is missing or unsafe: %s\n' "$output_parent" >&2; exit 1; }
output="${output_parent%/}/$output_name"
[[ -n "$output_name" && ! -L "$output" && ( ! -e "$output" || -f "$output" ) ]] ||
  { printf 'output is not a regular nonsymlink file: %s\n' "$output" >&2; exit 1; }

temporary_directory=""
cleanup() {
  if [[ -n "$temporary_directory" ]]; then
    rm -rf -- "$temporary_directory"
  fi
}
trap cleanup EXIT
trap 'exit 129' HUP
trap 'exit 130' INT
trap 'exit 143' TERM

# Keep the final rename on the output filesystem and use fixed names in the SQLite dot commands.
temporary_directory="$(mktemp -d -- "${output_parent%/}/.d3-topology.XXXXXX")"
CDPATH='' cd -P -- "$temporary_directory"

curl --disable --fail --location --proto '=https' --tlsv1.2 "$BASE_URL/constellations.lines.json" --output constellations.lines.json
curl --disable --fail --location --proto '=https' --tlsv1.2 "$BASE_URL/stars.14.json" --output stars.14.json
printf '%s  %s\n' "$LINES_SHA256" constellations.lines.json | sha256sum --check --status
printf '%s  %s\n' "$STARS_SHA256" stars.14.json | sha256sum --check --status

jq -r '.features[] | [.geometry.coordinates[0], .geometry.coordinates[1], .id] | @tsv' stars.14.json > stars.tsv
jq -r '
  .features[] as $feature |
  $feature.geometry.coordinates[] |
  . as $line |
  range(0; length - 1) as $index |
  [($feature.id | ascii_upcase), $line[$index][0], $line[$index][1],
   $line[$index + 1][0], $line[$index + 1][1]] |
  @tsv
' constellations.lines.json > segments.tsv

sqlite3 -batch -init /dev/null topology.sqlite <<'SQL'
.bail on
CREATE TABLE stars (longitude TEXT NOT NULL, latitude TEXT NOT NULL, hip TEXT NOT NULL);
CREATE UNIQUE INDEX stars_coordinates ON stars (longitude, latitude);
CREATE TABLE segments (
  constellation_id TEXT NOT NULL,
  from_longitude TEXT NOT NULL,
  from_latitude TEXT NOT NULL,
  to_longitude TEXT NOT NULL,
  to_latitude TEXT NOT NULL
);
.mode tabs
.import stars.tsv stars
.import segments.tsv segments
.output generated-topology.tsv
SELECT '# D3-Celestial v0.7.32; BSD-3-Clause; constellation,from-HIP,to-HIP';
SELECT s.constellation_id, f.hip, t.hip
FROM segments s
JOIN stars f ON f.longitude = s.from_longitude AND f.latitude = s.from_latitude
JOIN stars t ON t.longitude = s.to_longitude AND t.latitude = s.to_latitude
ORDER BY s.rowid;
.output stdout
SQL

segment_count="$(sqlite3 -batch -init /dev/null topology.sqlite 'SELECT count(*) FROM segments;')"
resolved_count="$(sqlite3 -batch -init /dev/null topology.sqlite "SELECT count(*) FROM segments s JOIN stars f ON f.longitude = s.from_longitude AND f.latitude = s.from_latitude JOIN stars t ON t.longitude = s.to_longitude AND t.latitude = s.to_latitude;")"
constellation_count="$(sqlite3 -batch -init /dev/null topology.sqlite 'SELECT count(DISTINCT constellation_id) FROM segments;')"
if [[ "$segment_count" != 743 || "$resolved_count" != 743 || "$constellation_count" != 88 ]]; then
  printf 'unexpected topology counts: %s constellations, %s segments, %s resolved\n' "$constellation_count" "$segment_count" "$resolved_count" >&2
  exit 1
fi
printf '%s  %s\n' "$GENERATED_SHA256" generated-topology.tsv | sha256sum --check --status
sync -f -- generated-topology.tsv
mv -Tf -- generated-topology.tsv "$output"
sync -f -- "$output_parent"

printf 'Generated %s constellations and %s segments: %s\n' "$constellation_count" "$segment_count" "$output"
