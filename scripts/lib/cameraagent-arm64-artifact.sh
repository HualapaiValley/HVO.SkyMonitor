#!/usr/bin/env bash
# Verify the hosted producer's archive before extracting or executing its contents.

set -euo pipefail

archive="$1" expected_sha="$2" producer_attempt="$3" head="$4" run="$5" attempt="$6" destination="$7"
if [[ ! "$expected_sha" =~ ^[0-9a-f]{64}$ || ! "$head" =~ ^[0-9a-f]{40}$ ||
    ! "$run" =~ ^[1-9][0-9]*$ || ! "$producer_attempt" =~ ^[1-9][0-9]{0,8}$ || ! "$attempt" =~ ^[1-9][0-9]{0,8}$ ]] ||
    (( producer_attempt > attempt )); then
    printf 'ARM64 payload requires a full SHA-256, commit, run ID and eligible producer attempt.\n' >&2
    exit 1
fi
actual_sha="$(sha256sum < "$archive")" || exit 1
if [[ "${actual_sha%% *}" != "$expected_sha" ]]; then
    printf 'ARM64 payload SHA-256 does not match the hosted job output.\n' >&2
    exit 1
fi
if ! tar -xOf "$archive" producer.json | jq -e -s --arg head "$head" --arg run "$run" --arg attempt "$producer_attempt" '
    length == 1 and (.[0] |
      .schemaVersion == "hvo-arm64-advisory-producer-v1" and
      .headSha == $head and .runId == $run and .producerAttempt == $attempt and
      .producerArchitecture == "aarch64" and .runnerEnvironment == "github-hosted" and
      .producerExecution == "virtualized-arm64" and .buildMode == "arm64-on-arm64" and
      .targetPlatform == "linux/arm64" and .imageTag == ("hvo-cameraagent-arm64-ci:" + $run + "-" + $attempt))
' >/dev/null; then
    printf 'ARM64 payload provenance does not match the hosted producer, workflow run and commit.\n' >&2
    exit 1
fi
mkdir -m 700 -- "$destination" || exit 1
tar -xf "$archive" --no-same-owner -C "$destination"
