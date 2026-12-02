#!/usr/bin/env bash

declare -a REPLAY_RECEIPT_TEMPORARIES=()

replay_receipt_track() {
    [[ -n "${1:-}" ]] || return 0
    REPLAY_RECEIPT_TEMPORARIES+=("$1")
}

replay_receipt_remove() {
    [[ -n "${1:-}" ]] || return 0
    rm -rf -- "$1"
}

replay_receipt_cleanup() {
    local path status=0
    for path in "${REPLAY_RECEIPT_TEMPORARIES[@]}"; do
        replay_receipt_remove "$path" || status=1
    done
    return "$status"
}

replay_atomic_copy() {
    local source="$1" output_file="$2" pending_file
    pending_file="$(mktemp -- "${output_file}.pending.XXXXXX")" || return 1
    replay_receipt_track "$pending_file"
    # The copy owns its staging file and must leave the caller's snapshot set intact.
    if ! (replay_snapshot_begin; replay_snapshot_file "$source" "$pending_file") ||
        ! mv -T -- "$pending_file" "$output_file"; then
        replay_receipt_remove "$pending_file"
        return 1
    fi
}

replay_file_sha256() {
    local checksum
    # Hash stdin so the sum contains no escaped filename and can be parsed without IFS.
    checksum="$(sha256sum < "$1")" || return 1
    printf '%s\n' "${checksum%% *}"
}

# Call replay_snapshot_begin before collecting a related set of files. Every source is
# rechecked immediately before publication so the generated receipt binds the bytes jq read.
replay_snapshot_begin() {
    REPLAY_SNAPSHOT_SOURCES=()
    REPLAY_SNAPSHOT_IDENTITIES=()
    REPLAY_SNAPSHOT_BYTES=()
    REPLAY_SNAPSHOT_HASHES=()
}

replay_snapshot_file() {
    local source="$1" snapshot="$2"
    local pre_identity pre_bytes pre_hash snapshot_bytes snapshot_hash
    local post_identity post_bytes post_hash

    [[ -f "$source" && ! -L "$source" && "/$source/" != */../* ]] || return 1
    [[ ! -L "$snapshot" && ( ! -e "$snapshot" || -f "$snapshot" ) ]] || return 1
    pre_identity="$(stat --format='%d:%i' -- "$source")" || return 1
    pre_bytes="$(stat --format='%s' -- "$source")" || return 1
    pre_hash="$(replay_file_sha256 "$source")" || return 1
    cp -T -- "$source" "$snapshot" || return 1
    snapshot_bytes="$(stat --format='%s' -- "$snapshot")" || return 1
    snapshot_hash="$(replay_file_sha256 "$snapshot")" || return 1
    [[ -f "$source" && ! -L "$source" ]] || return 1
    post_hash="$(replay_file_sha256 "$source")" || return 1
    post_identity="$(stat --format='%d:%i' -- "$source")" || return 1
    post_bytes="$(stat --format='%s' -- "$source")" || return 1

    [[ -f "$source" && ! -L "$source" &&
        "$snapshot_bytes" == "$pre_bytes" && "$snapshot_hash" == "$pre_hash" &&
        "$post_identity" == "$pre_identity" && "$post_bytes" == "$pre_bytes" &&
        "$post_hash" == "$pre_hash" ]] || return 1

    REPLAY_SNAPSHOT_SOURCES+=("$source")
    REPLAY_SNAPSHOT_IDENTITIES+=("$pre_identity")
    REPLAY_SNAPSHOT_BYTES+=("$pre_bytes")
    REPLAY_SNAPSHOT_HASHES+=("$pre_hash")
    REPLAY_SNAPSHOT_SHA256="$pre_hash"
    REPLAY_SNAPSHOT_SIZE="$pre_bytes"
}

replay_snapshot_sources_unchanged() {
    local index source identity bytes hash
    for index in "${!REPLAY_SNAPSHOT_SOURCES[@]}"; do
        source="${REPLAY_SNAPSHOT_SOURCES[$index]}"
        [[ -f "$source" && ! -L "$source" ]] || return 1
        hash="$(replay_file_sha256 "$source")" || return 1
        identity="$(stat --format='%d:%i' -- "$source")" || return 1
        bytes="$(stat --format='%s' -- "$source")" || return 1
        [[ -f "$source" && ! -L "$source" &&
            "$identity" == "${REPLAY_SNAPSHOT_IDENTITIES[$index]}" &&
            "$bytes" == "${REPLAY_SNAPSHOT_BYTES[$index]}" &&
            "$hash" == "${REPLAY_SNAPSHOT_HASHES[$index]}" ]] || return 1
    done
}

replay_snapshot_tree() {
    local root="$1" output="$2" excluded_pending="${3:-}" entry
    [[ "/$root/" != */../* && -d "$root" ]] || return 1
    # Strip trailing slashes and dot components without resolving symlinks. The
    # sentinel preserves roots and excluded paths whose names end in newlines.
    root="$(realpath -ms -- "$root" && printf .)" || return 1
    root="${root%$'\n.'}"
    [[ -d "$root" && ! -L "$root" ]] || return 1
    if [[ -n "$excluded_pending" ]]; then
        excluded_pending="$(realpath -ms -- "$excluded_pending" && printf .)" || return 1
        excluded_pending="${excluded_pending%$'\n.'}"
    fi
    find "$root" -mindepth 1 -printf '%y %P\0' |
        while IFS= read -r -d '' entry; do
            [[ "$entry" == 'd '* || "$entry" == 'f '* ]] || return 1
            if [[ "$entry" == 'f '* && "${root%/}/${entry:2}" == "$excluded_pending" ]]; then
                continue
            fi
            printf '%s\0' "$entry" || return 1
        done | sort -z > "$output"
}

replay_regular_paths_from_tree() {
    local tree="$1" output="$2" excluded_path="${3:-}" entry path
    [[ -f "$tree" && ! -L "$tree" ]] || return 1
    while :; do
        if ! IFS= read -r -d '' entry; then
            [[ -z "$entry" ]] || return 1
            return 0
        fi
        [[ "$entry" == 'd '* || "$entry" == 'f '* ]] || return 1
        path="${entry:2}"
        [[ -n "$path" && "/$path/" != *//* && "/$path/" != */./* && "/$path/" != */../* ]] \
            || return 1
        if [[ "$entry" == 'f '* && "$path" != "$excluded_path" ]]; then
            printf '%s\0' "$path" || return 1
        fi
    done < "$tree" > "$output"
}

emit_replay_profile_receipt() {
    local evidence_file="$1" output_file="$2" trial="$3" replay_profile="$4"
    local state_reused="$5" evidence_path="$6" measured_capture_count="$7"
    local temporary pending_file evidence_sha validator_sha
    temporary="$(mktemp -d)" || return 1
    replay_receipt_track "$temporary"
    pending_file="$(mktemp -- "${output_file}.pending.XXXXXX")" \
        || { replay_receipt_remove "$temporary"; return 1; }
    replay_receipt_track "$pending_file"
    replay_snapshot_begin
    replay_snapshot_file "$evidence_file" "$temporary/evidence.json" \
        || { replay_receipt_remove "$temporary"; replay_receipt_remove "$pending_file"; return 1; }
    evidence_sha="$REPLAY_SNAPSHOT_SHA256"
    replay_snapshot_file "$REPLAY_EVIDENCE_PROGRAM" "$temporary/validator.jq" \
        || { replay_receipt_remove "$temporary"; replay_receipt_remove "$pending_file"; return 1; }
    validator_sha="$REPLAY_SNAPSHOT_SHA256"

    if ! jq --exit-status --slurp 'length == 1' "$temporary/evidence.json" >/dev/null ||
        ! jq --exit-status -f "$temporary/validator.jq" \
        --arg trial "$trial" \
        --arg replayProfile "$replay_profile" \
        --arg stateKey replay-719 \
        --argjson stateReused "$state_reused" \
        --argjson measuredCaptureCount "$measured_capture_count" \
        --arg evidencePath "$evidence_path" \
        --arg evidenceSha256 "$evidence_sha" \
        --arg validatorPath 'scripts/issue-719-replay-evidence.jq' \
        --arg validatorSha256 "$validator_sha" \
        "$temporary/evidence.json" > "$pending_file" ||
        ! replay_snapshot_sources_unchanged; then
        replay_receipt_remove "$temporary"
        replay_receipt_remove "$pending_file"
        return 1
    fi
    mv -T -- "$pending_file" "$output_file" \
        || { replay_receipt_remove "$temporary"; replay_receipt_remove "$pending_file"; return 1; }
    replay_receipt_remove "$temporary"
}

replay_profile_post_test_gate() {
    local evidence_file="$1" output_file="$2" trial="$3" replay_profile="$4"
    local state_reused="$5" evidence_path="$6" measured_capture_count="$7"
    if ! emit_replay_profile_receipt "$evidence_file" "$output_file" "$trial" \
            "$replay_profile" "$state_reused" "$evidence_path" "$measured_capture_count" ||
        ! verify_replay_profile_receipt "$output_file" "$evidence_file" "$trial" \
            "$replay_profile" "$state_reused" "$evidence_path" "$measured_capture_count"; then
        rm -f -- "$output_file"
        return 1
    fi
}

replay_check_profile_snapshots() {
    local directory="$1" name="$2" trial="$3" profile="$4" reused="$5"
    local evidence_path="$6" evidence_sha="$7" validator_sha="$8" measured_capture_count="${9-}"
    local evidence="$directory/$name-evidence.json" receipt="$directory/$name-gate.json"

    jq --exit-status --null-input --slurpfile evidence "$evidence" --slurpfile receipt "$receipt" \
        '($evidence | length) == 1 and ($receipt | length) == 1' >/dev/null || return 1
    # Aggregation revalidates the receipt's evidence without a separate count argument.
    # The profile gate has already compared the recorded count to the campaign's count.
    if (($# == 8)); then
        measured_capture_count=0
        if [[ "$profile" == InProcess ]]; then
            measured_capture_count="$(jq --exit-status '.replay.captureCount |
                select(type == "number" and (isnan | not) and (isinfinite | not) and . >= 0 and . == floor)' \
                "$evidence")" \
                || return 1
        fi
    fi

    jq --exit-status -f "$directory/evidence-validator.jq" \
        --arg replayProfile "$profile" --arg stateKey replay-719 \
        --argjson stateReused "$reused" --argjson measuredCaptureCount "$measured_capture_count" \
        "$evidence" >/dev/null || return 1
    jq --exit-status -f "$directory/profile-validator.jq" \
        --arg trial "$trial" --arg replayProfile "$profile" --arg stateKey replay-719 \
        --argjson stateReused "$reused" --arg evidencePath "$evidence_path" \
        --arg evidenceSha256 "$evidence_sha" --arg validatorPath scripts/issue-719-replay-evidence.jq \
        --arg validatorSha256 "$validator_sha" "$receipt" >/dev/null
}

verify_replay_profile_receipt() {
    local receipt="$1" evidence="$2" trial="$3" profile="$4" reused="$5" evidence_path="$6"
    local measured_capture_count="$7" temporary evidence_sha validator_sha
    temporary="$(mktemp -d)" || return 1
    replay_receipt_track "$temporary"
    replay_snapshot_begin
    replay_snapshot_file "$receipt" "$temporary/profile-gate.json" \
        || { replay_receipt_remove "$temporary"; return 1; }
    replay_snapshot_file "$evidence" "$temporary/profile-evidence.json" \
        || { replay_receipt_remove "$temporary"; return 1; }
    evidence_sha="$REPLAY_SNAPSHOT_SHA256"
    replay_snapshot_file "$REPLAY_EVIDENCE_PROGRAM" "$temporary/evidence-validator.jq" \
        || { replay_receipt_remove "$temporary"; return 1; }
    validator_sha="$REPLAY_SNAPSHOT_SHA256"
    replay_snapshot_file "$REPLAY_PROFILE_GATE_PROGRAM" "$temporary/profile-validator.jq" \
        || { replay_receipt_remove "$temporary"; return 1; }

    if ! replay_check_profile_snapshots "$temporary" profile "$trial" "$profile" "$reused" \
            "$evidence_path" "$evidence_sha" "$validator_sha" "$measured_capture_count" ||
        ! replay_snapshot_sources_unchanged; then
        replay_receipt_remove "$temporary"
        return 1
    fi
    replay_receipt_remove "$temporary"
}

emit_replay_pair_summary() {
    replay_emit_summary "$5" "$1" "$2" "$3" "$4"
}

emit_replay_final_summary() {
    replay_emit_summary "$6" "$1" "$2" "$3" "$4" "$5"
}

replay_emit_summary() {
    local output_file="$1" in_process_evidence="$2" local_runner_evidence="$3"
    local in_process_gate="$4" local_runner_gate="$5" pair="${6-}"
    local temporary pending_file pair_sha validator_sha
    local in_process_evidence_sha local_runner_evidence_sha in_process_gate_sha local_runner_gate_sha
    local in_process_path='replay-inprocess/evidence/issue-719-replay-InProcess.json'
    local local_runner_path='replay-localrunner/evidence/issue-719-replay-LocalRunner.json'
    temporary="$(mktemp -d)" || return 1
    replay_receipt_track "$temporary"
    pending_file="$(mktemp -- "${output_file}.pending.XXXXXX")" \
        || { replay_receipt_remove "$temporary"; return 1; }
    replay_receipt_track "$pending_file"
    replay_snapshot_begin
    replay_snapshot_file "$in_process_evidence" "$temporary/in-process-evidence.json" \
        || { replay_receipt_remove "$temporary"; replay_receipt_remove "$pending_file"; return 1; }
    in_process_evidence_sha="$REPLAY_SNAPSHOT_SHA256"
    replay_snapshot_file "$local_runner_evidence" "$temporary/local-runner-evidence.json" \
        || { replay_receipt_remove "$temporary"; replay_receipt_remove "$pending_file"; return 1; }
    local_runner_evidence_sha="$REPLAY_SNAPSHOT_SHA256"
    replay_snapshot_file "$in_process_gate" "$temporary/in-process-gate.json" \
        || { replay_receipt_remove "$temporary"; replay_receipt_remove "$pending_file"; return 1; }
    in_process_gate_sha="$REPLAY_SNAPSHOT_SHA256"
    replay_snapshot_file "$local_runner_gate" "$temporary/local-runner-gate.json" \
        || { replay_receipt_remove "$temporary"; replay_receipt_remove "$pending_file"; return 1; }
    local_runner_gate_sha="$REPLAY_SNAPSHOT_SHA256"
    replay_snapshot_file "$REPLAY_EVIDENCE_PROGRAM" "$temporary/evidence-validator.jq" \
        || { replay_receipt_remove "$temporary"; replay_receipt_remove "$pending_file"; return 1; }
    validator_sha="$REPLAY_SNAPSHOT_SHA256"
    replay_snapshot_file "$REPLAY_PROFILE_GATE_PROGRAM" "$temporary/profile-validator.jq" \
        || { replay_receipt_remove "$temporary"; replay_receipt_remove "$pending_file"; return 1; }
    replay_snapshot_file "$REPLAY_PAIR_PROGRAM" "$temporary/pair-validator.jq" \
        || { replay_receipt_remove "$temporary"; replay_receipt_remove "$pending_file"; return 1; }
    if (($# == 6)); then
        replay_snapshot_file "$pair" "$temporary/pair.json" \
            || { replay_receipt_remove "$temporary"; replay_receipt_remove "$pending_file"; return 1; }
        pair_sha="$REPLAY_SNAPSHOT_SHA256"
        replay_snapshot_file "$REPLAY_FINAL_PROGRAM" "$temporary/final-validator.jq" \
            || { replay_receipt_remove "$temporary"; replay_receipt_remove "$pending_file"; return 1; }
    fi

    local -a gate_args=(
        --arg stateKey replay-719
        --arg inProcessGatePath 'replay-inprocess/evidence/replay-profile-gate.json'
        --arg inProcessGateSha256 "$in_process_gate_sha"
        --arg localRunnerGatePath 'replay-localrunner/evidence/replay-profile-gate.json'
        --arg localRunnerGateSha256 "$local_runner_gate_sha"
    )
    if ! replay_check_profile_snapshots "$temporary" in-process replay-inprocess InProcess false \
            "$in_process_path" "$in_process_evidence_sha" "$validator_sha" ||
        ! replay_check_profile_snapshots "$temporary" local-runner replay-localrunner LocalRunner true \
            "$local_runner_path" "$local_runner_evidence_sha" "$validator_sha" ||
        ! jq -n -f "$temporary/pair-validator.jq" \
            --slurpfile inProcess "$temporary/in-process-evidence.json" \
            --slurpfile localRunner "$temporary/local-runner-evidence.json" \
            --arg inProcessPath "$in_process_path" --arg inProcessSha256 "$in_process_evidence_sha" \
            --arg localRunnerPath "$local_runner_path" --arg localRunnerSha256 "$local_runner_evidence_sha" \
            "${gate_args[@]}" > "$pending_file"; then
        replay_receipt_remove "$temporary"
        replay_receipt_remove "$pending_file"
        return 1
    fi

    # Recompute the pair from the same frozen inputs before trusting its bindings.
    if (($# == 6)); then
        if ! jq --exit-status --null-input --slurpfile expected "$pending_file" \
                --slurpfile actual "$temporary/pair.json" '$actual == $expected' >/dev/null ||
            ! jq -n -f "$temporary/final-validator.jq" \
                --slurpfile inProcessEvidence "$temporary/in-process-evidence.json" \
                --slurpfile localRunnerEvidence "$temporary/local-runner-evidence.json" \
                --slurpfile inProcessGate "$temporary/in-process-gate.json" \
                --slurpfile localRunnerGate "$temporary/local-runner-gate.json" \
                --slurpfile pair "$temporary/pair.json" \
                --arg inProcessEvidencePath "$in_process_path" \
                --arg inProcessEvidenceSha256 "$in_process_evidence_sha" \
                --arg localRunnerEvidencePath "$local_runner_path" \
                --arg localRunnerEvidenceSha256 "$local_runner_evidence_sha" \
                --arg pairPath replay-pair-summary.json --arg pairSha256 "$pair_sha" \
                --arg validatorPath 'scripts/issue-719-replay-evidence.jq' \
                --arg validatorSha256 "$validator_sha" "${gate_args[@]}" > "$pending_file"; then
            replay_receipt_remove "$temporary"
            replay_receipt_remove "$pending_file"
            return 1
        fi
    fi

    if ! jq --exit-status --slurp 'length == 1 and .[0].passed == true' < "$pending_file" >/dev/null ||
        ! replay_snapshot_sources_unchanged || ! mv -T -- "$pending_file" "$output_file"; then
        replay_receipt_remove "$temporary"
        replay_receipt_remove "$pending_file"
        return 1
    fi
    replay_receipt_remove "$temporary"
}

replay_validate_run_manifest() {
    local manifest="$1" expected_dirty_sha256="${2-}"
    jq --exit-status --slurp --arg expectedDirtySha256 "$expected_dirty_sha256" '
      def sha256: type == "string" and test("^[0-9A-F]{64}\\z");
      def byte_count: type == "number" and (isnan | not) and (isinfinite | not) and . >= 0 and . == floor;
      def member_path:
        type == "string" and index("\u0000") == null and . != "run-manifest.json" and
        (split("/") | length > 0 and all(.[]; length > 0 and . != "." and . != ".."));
      def git_revision: test("^[0-9a-fA-F]{40}([0-9a-fA-F]{24})?\\z");
      def worktree_identity:
        if (.revision | git_revision) or (.worktreeFingerprint | test("^[a-fA-F0-9]{12}-[a-fA-F0-9]{12}\\z")) then
          (.revision | git_revision) and
          (.worktreeFingerprint | ascii_downcase) ==
            ((.revision[:12] + "-" + .dirtyStateSha256[:12]) | ascii_downcase)
        else true end;

      length == 1 and (.[0] |
        type == "object" and
        (keys | sort) == (["cameraImage", "dirtyStateSha256", "excludedSelf", "retainedOutputs",
          "revision", "runId", "schemaVersion", "totalBytes", "worktreeFingerprint"] | sort) and
        .schemaVersion == "issue-211-run-manifest-v1" and .excludedSelf == "run-manifest.json" and
        (.worktreeFingerprint | type == "string" and length > 0) and
        (.runId | type == "string" and length > 0) and
        (.revision | type == "string" and length > 0) and
        (.dirtyStateSha256 | sha256) and
        ($expectedDirtySha256 == "" or .dirtyStateSha256 == ($expectedDirtySha256 | ascii_upcase)) and
        worktree_identity and
        (.cameraImage | type == "string" and length > 0) and
        (.retainedOutputs | type == "array") and
        all(.retainedOutputs[]; type == "object" and
          (keys | sort) == ["bytes", "path", "sha256"] and
          (.path | member_path) and (.bytes | byte_count) and (.sha256 | sha256)) and
        ([.retainedOutputs[].path] | unique | length) == (.retainedOutputs | length) and
        (.totalBytes | byte_count) and .totalBytes == ([.retainedOutputs[].bytes] | add // 0)
      )
    ' < "$manifest" >/dev/null
}

emit_replay_run_manifest() {
    local inventory="$1" output_file="$2" fingerprint="$3" run_id="$4"
    local revision="$5" dirty_sha256="$6" camera_image="$7" pending_file
    [[ -f "$inventory" && ! -L "$inventory" ]] || return 1
    pending_file="$(mktemp -- "${output_file}.pending.XXXXXX")" || return 1
    replay_receipt_track "$pending_file"
    if ! jq -s \
        --arg fingerprint "$fingerprint" --arg runId "$run_id" \
        --arg revision "$revision" --arg dirtyStateSha256 "$dirty_sha256" \
        --arg cameraImage "$camera_image" '
          if any(.[]; .bytes | type == "number" and (isnan or isinfinite)) then
            error("run manifest inventory has a non-finite byte count")
          else . end |
          {
            schemaVersion: "issue-211-run-manifest-v1",
            worktreeFingerprint: $fingerprint,
            runId: $runId,
            revision: $revision,
            dirtyStateSha256: ($dirtyStateSha256 | ascii_upcase),
            cameraImage: $cameraImage,
            excludedSelf: "run-manifest.json",
            retainedOutputs: sort_by(.path),
            totalBytes: (map(.bytes) | add // 0)
          }
        ' < "$inventory" > "$pending_file" ||
        ! replay_validate_run_manifest "$pending_file" ||
        ! mv -T -- "$pending_file" "$output_file"; then
        replay_receipt_remove "$pending_file"
        return 1
    fi
}

replay_snapshot_inventory() {
    local root="$1" temporary="$2" path index=0
    replay_regular_paths_from_tree "$temporary/tree.before" "$temporary/paths.before" run-manifest.json \
        || return 1
    : > "$temporary/inventory.jsonl" || return 1
    while IFS= read -r -d '' path; do
        replay_snapshot_file "$root/$path" "$temporary/output-$index" || return 1
        jq -cn --arg path "$path" --arg sha256 "$REPLAY_SNAPSHOT_SHA256" \
            --argjson bytes "$REPLAY_SNAPSHOT_SIZE" \
            '{path: $path, bytes: $bytes, sha256: ($sha256 | ascii_upcase)}' \
            >> "$temporary/inventory.jsonl" || return 1
        index=$((index + 1))
    done < "$temporary/paths.before" || return 1

    # jq replaces invalid UTF-8 in arguments. Every recorded path must name the actual file.
    jq --join-output '.path, "\u0000"' "$temporary/inventory.jsonl" |
        cmp --silent "$temporary/paths.before" -
}

publish_replay_run_manifest() {
    local root="$1" fingerprint="$2" run_id="$3" revision="$4"
    local dirty_sha256="$5" camera_image="$6" temporary pending_file
    temporary="$(mktemp -d)" || return 1
    replay_receipt_track "$temporary"
    replay_snapshot_begin
    if ! replay_snapshot_tree "$root" "$temporary/tree.before" ||
        ! replay_snapshot_inventory "$root" "$temporary" ||
        ! emit_replay_run_manifest "$temporary/inventory.jsonl" "$temporary/run-manifest.json" \
            "$fingerprint" "$run_id" "$revision" "$dirty_sha256" "$camera_image"; then
        replay_receipt_remove "$temporary"
        return 1
    fi
    pending_file="$(mktemp -- "$root/.run-manifest.json.pending.XXXXXX")" \
        || { replay_receipt_remove "$temporary"; return 1; }
    replay_receipt_track "$pending_file"
    if ! cp -T -- "$temporary/run-manifest.json" "$pending_file" ||
        ! replay_snapshot_tree "$root" "$temporary/tree.after" "$pending_file" ||
        ! cmp --silent "$temporary/tree.before" "$temporary/tree.after" ||
        ! replay_snapshot_sources_unchanged ||
        [[ ! -f "$pending_file" || -L "$pending_file" ]] ||
        ! cmp --silent -- "$temporary/run-manifest.json" "$pending_file" ||
        ! mv -T -- "$pending_file" "$root/run-manifest.json"; then
        replay_receipt_remove "$pending_file"
        replay_receipt_remove "$temporary"
        return 1
    fi
    replay_receipt_remove "$temporary"
}

verify_replay_run_manifest() {
    local root="$1"
    shift
    local temporary manifest_snapshot path
    temporary="$(mktemp -d)" || return 1
    replay_receipt_track "$temporary"
    manifest_snapshot="$temporary/run-manifest.json"
    replay_snapshot_begin
    # The campaign can supply the full expected dirty-state hash independently of the manifest.
    if ! replay_snapshot_tree "$root" "$temporary/tree.before" ||
        ! replay_snapshot_file "$root/run-manifest.json" "$manifest_snapshot" ||
        ! replay_validate_run_manifest "$manifest_snapshot" "${REPLAY_EXPECTED_DIRTY_SHA256-}" ||
        ! replay_snapshot_inventory "$root" "$temporary" ||
        ! jq -cS '.retainedOutputs | sort_by(.path)' "$manifest_snapshot" > "$temporary/manifest-inventory.json" ||
        ! jq -scS 'sort_by(.path)' "$temporary/inventory.jsonl" > "$temporary/actual-inventory.json" ||
        ! cmp --silent "$temporary/manifest-inventory.json" "$temporary/actual-inventory.json"; then
        replay_receipt_remove "$temporary"
        return 1
    fi

    for path in "$@"; do
        jq --exit-status --arg path "$path" \
            '[.retainedOutputs[] | select(.path == $path)] | length == 1' \
            "$manifest_snapshot" >/dev/null \
            || { replay_receipt_remove "$temporary"; return 1; }
    done
    if ! replay_snapshot_sources_unchanged ||
        ! replay_snapshot_tree "$root" "$temporary/tree.after" ||
        ! cmp --silent "$temporary/tree.before" "$temporary/tree.after" ||
        ! replay_snapshot_sources_unchanged; then
        replay_receipt_remove "$temporary"
        return 1
    fi
    replay_receipt_remove "$temporary"
}
