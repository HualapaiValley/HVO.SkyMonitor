"""Exercise the real Bash and jq replay evidence contracts with disposable files."""

from copy import deepcopy
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest


SCRIPTS = Path(__file__).resolve().parents[2] / "scripts"
RECIPE_NODES = (
    "projected-scene", "calibration", "calibrated-preview", "rolling",
    "combined-preview", "quality", "cloud",
)
NODES = RECIPE_NODES + (
    "scene-presentation", "cloud-presentation", "environment-presentation",
    "overlay-manifest", "presentation-materializer", "storage", "telemetry",
)
REVISION = "a" * 40
DIRTY_HASH = "b" * 64
FINGERPRINT = f"{REVISION[:12]}-{DIRTY_HASH[:12]}"
RUN_ID = "20261202T010203Z-123"
IMAGE = "sha256:" + "c" * 64
IDENTITY = (FINGERPRINT, RUN_ID, REVISION, DIRTY_HASH, IMAGE)
MANIFEST = "run-manifest.json"


def sha256(path):
    return hashlib.sha256(path.read_bytes()).hexdigest().upper()


def write_json(path, value):
    path.write_text(json.dumps(value) + "\n", encoding="utf-8")


def read_json(path):
    return json.loads(path.read_bytes())


def inventory_entry(path, relative_path):
    return {"path": relative_path, "sha256": sha256(path), "bytes": path.stat().st_size}


def replay_evidence(profile):
    def uuid(digit):
        return f"{digit * 8}-{digit * 4}-{digit * 4}-{digit * 4}-{digit * 12}"

    def route(node, expected):
        return [expected if node in RECIPE_NODES else "Unknown"]

    reused = profile == "LocalRunner"
    replay = {
        "sourceCaptureId": uuid("1"), "primaryArtifactId": uuid("2"),
        "graphRevisionId": "canonical-v1", "liveExecutionId": uuid("3"),
        "liveExecution": {
            "executionId": uuid("3"),
            "nodes": [{"nodeId": node, "executionRoutes": route(node, "InProcess")}
                      for node in NODES],
        },
        "replay": {
            "executionId": uuid("5" if reused else "4"), "status": 2,
            "acceptedUtc": "2026-12-02T00:00:00Z", "startedUtc": "2026-12-02T00:00:01Z",
            "completedUtc": "2026-12-02T00:00:02Z", "startIntervalMilliseconds": 1000,
            "graphIntervalMilliseconds": 1000, "attemptCount": 1,
            "graphDefinitionIdentitySha256": "A" * 64, "sharedPlanIdentitySha256": "B" * 64,
            "localPlanIdentitySha256": "C" * 64,
            "nodes": [{"nodeId": node, "required": True, "status": "Completed", "outputs": 1,
                       "publishedOutputs": 0, "executionRoutes": route(node, profile)}
                      for node in NODES],
        },
    }
    if reused:
        replay.update(role="compare", readFrom="durable state", inProcessExecutionId=uuid("4"),
                      localRunnerExecutionId=uuid("5"), identity={
                          "comparedNodes": 14, "comparedOutputs": 14,
                          "outputs": {node: ["D" * 64] for node in NODES},
                      })
    else:
        replay.update(role="establish", captureCount=6, sourceCaptureSequence=6,
                      note="LocalRunner compares the same capture")
    return {
        "schemaVersion": "issue-719-replay-evidence-v2", "profile": profile,
        "declaredProfile": profile, "stateKey": "replay-719", "stateReused": reused,
        "result": {"passed": True}, "replay": replay,
    }


class ReplayReceiptTest(unittest.TestCase):
    def setUp(self):
        temp_base = Path(tempfile.gettempdir())
        self.root = Path(tempfile.mkdtemp(prefix="replay-receipts-")).resolve()
        self.addCleanup(shutil.rmtree, self.root)
        self.scratch = self.root / "scratch"
        self.scratch.mkdir()
        self.env = dict(os.environ, LC_ALL="C", BASH_ENV="/dev/null",
                        TMPDIR=str(temp_base / self.root.name / self.scratch.name))
        self.env.pop("REPLAY_EXPECTED_DIRTY_SHA256", None)

    def shell(self, body, *arguments, status=0):
        script = r'''
            scripts="$1"
            shift
            source "$scripts/lib/replay-receipts.sh"
            REPLAY_EVIDENCE_PROGRAM="$scripts/issue-719-replay-evidence.jq"
            REPLAY_PROFILE_GATE_PROGRAM="$scripts/issue-719-replay-profile-gate.jq"
            REPLAY_PAIR_PROGRAM="$scripts/issue-719-replay-pair.jq"
            REPLAY_FINAL_PROGRAM="$scripts/issue-719-replay-final.jq"
            IFS=$'\n\t'
        ''' + "\n" + body
        result = subprocess.run(
            ["bash", "--noprofile", "--norc", "-euo", "pipefail", "-c", script,
             "replay-receipts-test", str(SCRIPTS), *map(str, arguments)],
            stdin=subprocess.DEVNULL, capture_output=True, cwd=self.root, env=self.env, timeout=5,
        )
        self.assertEqual(status, result.returncode, f"{body}\n{result.stdout!r}\n{result.stderr!r}")
        return result.stdout

    def call(self, function, *arguments, ok=True, guarded=False, setup=""):
        body = f'{function} "$@"'
        if guarded:
            body += " || { rc=$?; printf 'caught\n'; exit \"$rc\"; }"
        stdout = self.shell(setup + "\n" + body, *arguments, status=0 if ok else 1)
        if guarded and not ok:
            self.assertTrue(stdout.endswith(b"caught\n"), stdout)
        return stdout

    def assert_no_pending(self):
        self.assertEqual([], list(self.scratch.iterdir()))
        self.assertEqual([], list(self.root.rglob("*.pending.*")))


class FileContracts(ReplayReceiptTest):
    def test_empty_cleanup_and_dash_paths(self):
        tracked = self.root / "-temp directory"
        tracked.mkdir()
        (tracked / "member").touch()
        self.shell(r'''
            replay_receipt_cleanup
            replay_receipt_remove || exit 22
            replay_receipt_track ''
            replay_receipt_track
            ((${#REPLAY_RECEIPT_TEMPORARIES[@]} == 0))
            replay_receipt_track '-temp directory' || exit 23
            replay_receipt_cleanup || exit 24
            replay_receipt_cleanup
        ''')
        self.assertFalse(tracked.exists())

    def test_cleanup_reports_failure_after_trying_remaining_paths(self):
        for guarded in (False, True):
            with self.subTest(guarded=guarded):
                cleared = self.root / "clear me"
                cleared.touch()
                self.call("replay_receipt_cleanup", ok=False, guarded=guarded, setup=r'''
                    replay_receipt_track blocked
                    replay_receipt_track 'clear me'
                    rm() {
                        [[ "$3" != blocked ]] || return 1
                        command rm "$@"
                    }
                ''')
                self.assertFalse(cleared.exists())

    def test_atomic_copy_preserves_bytes_for_unusual_paths(self):
        source = self.root / "-source \\ tab\tline\n雪"
        source.write_bytes(b"binary\x00contents\n")
        output = self.root / "-output with spaces"
        self.shell(r'''
            replay_snapshot_begin
            replay_snapshot_file "$1" snapshot
            replay_atomic_copy "$1" "$2" || exit 22
            [[ "${REPLAY_SNAPSHOT_SOURCES[*]}" == "$1" ]]
            replay_snapshot_sources_unchanged
        ''', source.name, output.name)
        self.assertEqual(source.read_bytes(), output.read_bytes())
        self.assert_no_pending()

    def test_copy_refuses_nonregular_sources_and_directory_destinations(self):
        # Match the symlink target name's length so an lstat size check alone would pass.
        (self.root / "regular").write_bytes(b"payload")
        (self.root / "link").symlink_to("regular")
        (self.root / "dangling").symlink_to("absent")
        (self.root / "directory").mkdir()
        (self.root / "directory-link").symlink_to("directory", target_is_directory=True)
        os.mkfifo(self.root / "pipe")
        cases = [(source, "output") for source in ("link", "dangling", "directory", "pipe")]
        cases.append(("regular", "directory"))
        for source, dest in cases:
            with self.subTest(source=source, dest=dest):
                self.call("replay_atomic_copy", source, dest, ok=False, guarded=True)
                self.assert_no_pending()
        self.assertFalse((self.root / "output").exists())
        self.call("replay_atomic_copy", "regular", "directory-link")
        self.assertFalse((self.root / "directory-link").is_symlink())
        self.assertEqual(b"payload", (self.root / "directory-link").read_bytes())
        self.assertEqual([], list((self.root / "directory").iterdir()))

    def test_atomic_copy_keeps_previous_output_on_fault_and_source_drift(self):
        source = self.root / "source"
        output = self.root / "output"
        faults = {
            "copy fails after writing": 'cp() { command cp "$@"; return 1; }',
            "checksum exits nonzero after printing":
                'sha256sum() { command sha256sum "$@"; return 1; }',
            "pending checksum fails": r'''
                cp() { command cp "$@" && touch copied; }
                sha256sum() {
                    [[ ! -e copied ]] || return 1
                    command sha256sum "$@"
                }
            ''',
            "same-length mutation": 'cp() { command cp "$@" && printf 456 > source; }',
            "new inode with same bytes": r'''
                cp() {
                    command cp "$@" && command cp source replacement &&
                        command mv -T -- replacement source
                }
            ''',
            "rename fails": 'mv() { return 1; }',
        }
        for name, fault in faults.items():
            for guarded in (False, True):
                with self.subTest(fault=name, guarded=guarded):
                    source.write_bytes(b"123")
                    output.write_bytes(b"previous")
                    (self.root / "copied").unlink(missing_ok=True)
                    self.call("replay_atomic_copy", source, output, ok=False, guarded=guarded,
                              setup=fault)
                    self.assertEqual(b"previous", output.read_bytes())
                    self.assert_no_pending()

    def test_exit_trap_removes_pending_copy_on_interruption(self):
        (self.root / "source").write_bytes(b"new")
        output = self.root / "output"
        output.write_bytes(b"previous")
        self.shell(r'''
            trap replay_receipt_cleanup EXIT
            trap 'exit 143' TERM
            mv() { kill -TERM "$$"; }
            replay_atomic_copy source output
        ''', status=143)
        self.assertEqual(b"previous", output.read_bytes())
        self.assert_no_pending()
        self.call("replay_atomic_copy", "source", "output")
        self.assertEqual(b"new", output.read_bytes())

    def test_snapshots_record_digest_size_and_detect_drift(self):
        source = self.root / "-source with \\ and\nnewline"
        source.write_bytes(b"123")
        for mutation in ('printf 456 > "$1"', 'printf 1234 > "$1"',
                         'cp -- "$1" replacement; mv -T -- replacement "$1"',
                         'rm -- "$1"; ln -s -- snapshot "$1"',
                         'sha256sum() { command sha256sum "$@"; return 1; }'):
            with self.subTest(mutation=mutation):
                self.shell(r'''
                    replay_snapshot_begin || exit 21
                    replay_snapshot_sources_unchanged
                    replay_snapshot_file "$1" snapshot || exit 22
                    [[ "$REPLAY_SNAPSHOT_SIZE" == 3 && "$REPLAY_SNAPSHOT_SHA256" == "$2" ]]
                    replay_snapshot_sources_unchanged || exit 23
                ''' + "\n" + mutation + r'''
                    replay_snapshot_sources_unchanged || exit 41
                ''', source.name, sha256(source).lower(), status=41)
                source.unlink()
                source.write_bytes(b"123")
                self.assertEqual(b"123", (self.root / "snapshot").read_bytes())

    def test_snapshot_refuses_bad_source_and_output_paths(self):
        (self.root / "regular").write_bytes(b"contents")
        (self.root / "directory").mkdir()
        (self.root / "link").symlink_to("regular")
        (self.root / "other").write_bytes(b"untouched")
        (self.root / "output-link").symlink_to("other")
        for source, output in (("directory", "copy"), ("link", "copy"),
                               ("directory/../regular", "copy"), ("regular", "directory"),
                               ("regular", "output-link")):
            with self.subTest(source=source, output=output):
                self.call("replay_snapshot_file", source, output, ok=False, guarded=True,
                          setup="replay_snapshot_begin")
        self.assertEqual(b"contents", (self.root / "regular").read_bytes())
        self.assertEqual(b"untouched", (self.root / "other").read_bytes())
        self.assertEqual([], list((self.root / "directory").iterdir()))
        self.assertTrue((self.root / "output-link").is_symlink())

    def test_tree_records_and_literal_exclusions(self):
        tree_root = self.root / "-tree [case]?* \\ end\n"
        tree_root.mkdir()
        (tree_root / "nested space").mkdir()
        names = ("-member", ".hidden", "nested space/literal\t\n雪\\[*]")
        for name in (*names, ".manifest.pending.a", "skip exact"):
            (tree_root / name).touch()
        for root in (tree_root.name + "/", str(tree_root)):
            with self.subTest(root=root):
                self.call("replay_snapshot_tree", root, "tree", f"{root}/.manifest.pending.a",
                          guarded=True)
                self.call("replay_regular_paths_from_tree", "tree", "paths", "skip exact")
                raw_tree = (self.root / "tree").read_bytes()
                self.assertEqual({"d nested space", "f skip exact", *("f " + name for name in names)},
                                 set(raw_tree.decode().rstrip("\0").split("\0")))
                self.assertEqual(sorted(names), (self.root / "paths").read_bytes()
                                 .decode().rstrip("\0").split("\0"))

    def test_tree_rejects_symlink_roots_and_nonregular_members(self):
        tree = self.root / "real"
        tree.mkdir()
        (self.root / "link").symlink_to("real", target_is_directory=True)
        for candidate in ("link", "link///", "link/.", "real/..", "absent"):
            with self.subTest(root=candidate):
                self.call("replay_snapshot_tree", candidate, "tree", ok=False, guarded=True)
        for entry in ("directory link", "file link", "fifo"):
            with self.subTest(entry=entry):
                path = tree / entry
                if entry == "fifo":
                    os.mkfifo(path)
                else:
                    path.symlink_to(self.root if entry == "directory link" else "absent")
                self.call("replay_snapshot_tree", tree, "tree", ok=False, guarded=True)
                path.unlink()

    def test_path_extraction_rejects_bad_records_and_write_failure(self):
        tree = self.root / "tree"
        (self.root / "directory").mkdir()
        for record in (b"f ../outside\0", b"d ./directory\0", b"f /absolute\0", b"f empty//part\0",
                       b"f \0", b"f\0", b"l nested\0", b"f truncated"):
            with self.subTest(record=record):
                tree.write_bytes(record)
                self.call("replay_regular_paths_from_tree", tree, "paths", ok=False, guarded=True)
        tree.write_bytes(b"")
        self.call("replay_regular_paths_from_tree", tree, "directory", ok=False, guarded=True)


class ProfileContracts(ReplayReceiptTest):
    def setUp(self):
        super().setUp()
        self.evidence = self.root / "in-process evidence.json"
        self.local_evidence = self.root / "local-runner evidence.json"
        write_json(self.evidence, replay_evidence("InProcess"))
        write_json(self.local_evidence, replay_evidence("LocalRunner"))
        self.receipt = self.root / "in-process receipt.json"
        self.local_receipt = self.root / "local-runner receipt.json"
        self.pair = self.root / "pair.json"
        self.final = self.root / "final.json"
        self.in_path = "replay-inprocess/evidence/issue-719-replay-InProcess.json"
        self.local_path = "replay-localrunner/evidence/issue-719-replay-LocalRunner.json"
        self.in_args = ("replay-inprocess", "InProcess", "false", self.in_path, "6")
        self.local_args = ("replay-localrunner", "LocalRunner", "true", self.local_path, "6")
        self.pair_args = (self.evidence, self.local_evidence, self.receipt, self.local_receipt)

    def emit_profiles(self):
        self.call("replay_profile_post_test_gate", self.evidence, self.receipt, *self.in_args)
        self.call("emit_replay_profile_receipt", self.local_evidence, self.local_receipt,
                  *self.local_args, guarded=True)

    def test_profile_round_trip_preserves_receipt_schema(self):
        self.emit_profiles()
        validator = "scripts/issue-719-replay-evidence.jq"
        for evidence, receipt, args in ((self.evidence, self.receipt, self.in_args),
                                        (self.local_evidence, self.local_receipt, self.local_args)):
            self.call("verify_replay_profile_receipt", receipt, evidence, *args, guarded=True)
            trial, profile, reused, path, _ = args
            self.assertEqual({
                "schemaVersion": "issue-719-replay-profile-gate-v1", "stateKey": "replay-719",
                "trial": trial, "replayProfile": profile, "stateReused": json.loads(reused),
                "evidence": path, "evidenceSha256": sha256(evidence), "passed": True,
                "validator": validator, "validatorSha256": sha256(SCRIPTS.parent / validator),
            }, read_json(receipt))
        self.assert_no_pending()

    def test_profile_refuses_tampered_fields_members_and_capture_count(self):
        self.emit_profiles()
        receipt = read_json(self.receipt)
        variants = [dict(receipt, **updates) for updates in (
            {"evidenceSha256": "0" * 64}, {"validatorSha256": "0" * 64}, {"trial": "other"},
            {"stateReused": True}, {"evidence": "other.json"}, {"bytes": self.evidence.stat().st_size},
        )]
        variants.append({key: value for key, value in receipt.items() if key != "validator"})
        for index, variant in enumerate(variants):
            with self.subTest(variant=index):
                write_json(self.receipt, variant)
                self.call("verify_replay_profile_receipt", self.receipt, self.evidence,
                          *self.in_args, ok=False, guarded=True)
        write_json(self.receipt, receipt)
        self.call("verify_replay_profile_receipt", self.receipt, self.evidence, *self.in_args[:-1],
                  "7", ok=False)
        for path in (self.receipt, self.evidence):
            with self.subTest(path=path.name):
                backup = path.rename(path.with_suffix(".backup"))
                self.call("verify_replay_profile_receipt", self.receipt, self.evidence,
                          *self.in_args, ok=False)
                path.symlink_to(backup)
                self.call("verify_replay_profile_receipt", self.receipt, self.evidence,
                          *self.in_args, ok=False, guarded=True)
                backup.replace(path)
        self.evidence.write_bytes(self.evidence.read_bytes() + b"\n")
        self.call("verify_replay_profile_receipt", self.receipt, self.evidence, *self.in_args,
                  ok=False, guarded=True)
        self.assert_no_pending()

    def test_profile_refuses_document_streams_and_cleans_failed_post_gate(self):
        self.emit_profiles()
        evidence = self.evidence.read_bytes()
        receipt = self.receipt.read_bytes()
        self.receipt.write_bytes(b'{"passed":false}\n' + receipt)
        self.call("verify_replay_profile_receipt", self.receipt, self.evidence, *self.in_args,
                  ok=False, guarded=True)
        self.evidence.write_bytes(evidence + evidence)
        self.call("emit_replay_profile_receipt", self.evidence, self.receipt, *self.in_args,
                  ok=False)
        invalid = replay_evidence("InProcess")
        invalid["replay"]["replay"]["nodes"] = []
        write_json(self.evidence, invalid)
        forged_receipt = json.loads(receipt)
        forged_receipt["evidenceSha256"] = sha256(self.evidence)
        write_json(self.receipt, forged_receipt)
        self.call("verify_replay_profile_receipt", self.receipt, self.evidence, *self.in_args,
                  ok=False, guarded=True)
        self.call("replay_profile_post_test_gate", self.evidence, self.receipt, *self.in_args,
                  ok=False, guarded=True)
        self.assertFalse(self.receipt.exists())
        self.assert_no_pending()

    def test_profile_refuses_evidence_drift_after_jq_reads_snapshot(self):
        self.receipt.write_bytes(b"previous\n")
        self.call("emit_replay_profile_receipt", self.evidence, self.receipt, *self.in_args,
                  ok=False, guarded=True, setup=r'''
                      evidence_source="$1"
                      jq() {
                          command jq "$@" || return 1
                          if [[ "$2" == -f ]]; then
                              printf '\n' >> "$evidence_source"
                          fi
                      }
                  ''')
        self.assertEqual(b"previous\n", self.receipt.read_bytes())
        self.assert_no_pending()

    def test_pair_and_final_hash_the_original_evidence_and_receipts(self):
        self.emit_profiles()
        self.call("emit_replay_pair_summary", *self.pair_args, self.pair, guarded=True)
        self.call("emit_replay_final_summary", *self.pair_args, self.pair, self.final)
        bindings = {
            "inProcessEvidence": {"path": self.in_path, "sha256": sha256(self.evidence)},
            "localRunnerEvidence": {"path": self.local_path, "sha256": sha256(self.local_evidence)},
            "inProcessProfileGate": {"path": "replay-inprocess/evidence/replay-profile-gate.json",
                                     "sha256": sha256(self.receipt)},
            "localRunnerProfileGate": {"path": "replay-localrunner/evidence/replay-profile-gate.json",
                                       "sha256": sha256(self.local_receipt)},
        }
        self.assertEqual({**bindings, "passed": True, "stateKey": "replay-719",
                          "schemaVersion": "issue-719-replay-pair-v2", "bindings": dict.fromkeys((
                              "graphDefinitionIdentity", "graphRevisionId", "inProcessExecutionId",
                              "liveExecutionId", "localPlanIdentity", "localRunnerExecutionId",
                              "primaryArtifactId", "sharedPlanIdentity", "sourceCaptureId",
                          ), True)}, read_json(self.pair))
        bindings["replayPair"] = {"path": "replay-pair-summary.json", "sha256": sha256(self.pair)}
        self.assertEqual({"schemaVersion": "issue-719-replay-final-v1", "stateKey": "replay-719",
                          "passed": True, "bindings": bindings}, read_json(self.final))
        self.assert_no_pending()

    def test_pair_refuses_corrupt_incomplete_and_mismatched_inputs(self):
        self.emit_profiles()
        gate = self.local_receipt.read_bytes()
        for contents in (None, b"{truncated", b"{}\n", gate + gate,
                         json.dumps(dict(json.loads(gate), evidenceSha256="0" * 64)).encode()):
            with self.subTest(contents=contents):
                self.pair.write_bytes(b"previous")
                if contents is None:
                    self.local_receipt.unlink()
                else:
                    self.local_receipt.write_bytes(contents)
                self.call("emit_replay_pair_summary", *self.pair_args, self.pair,
                          ok=False, guarded=True)
                self.assertEqual(b"previous", self.pair.read_bytes())
        # Both profiles still validate independently. Only their cross-profile identity differs.
        control = read_json(self.local_evidence)
        control["replay"]["graphRevisionId"] = "different-but-valid"
        write_json(self.local_evidence, control)
        self.call("replay_profile_post_test_gate", self.local_evidence, self.local_receipt,
                  *self.local_args, guarded=True)
        self.call("emit_replay_pair_summary", *self.pair_args, self.pair, ok=False)
        # A receipt with a refreshed digest must still bind semantically complete evidence.
        control["replay"]["graphRevisionId"] = "canonical-v1"
        del control["replay"]["replay"]["nodes"]
        write_json(self.local_evidence, control)
        write_json(self.local_receipt, dict(json.loads(gate), evidenceSha256=sha256(self.local_evidence)))
        self.call("emit_replay_pair_summary", *self.pair_args, self.pair, ok=False, guarded=True)
        self.assertEqual(b"previous", self.pair.read_bytes())
        self.assert_no_pending()

    def test_final_refuses_forged_or_unbound_pair(self):
        self.emit_profiles()
        self.call("emit_replay_pair_summary", *self.pair_args, self.pair)
        self.call("emit_replay_final_summary", *self.pair_args, self.pair, self.final, guarded=True)
        original_final = self.final.read_bytes()
        original = read_json(self.pair)
        for value in (False, "true", 1):
            with self.subTest(binding=value):
                altered = deepcopy(original)
                altered["bindings"]["sourceCaptureId"] = value
                write_json(self.pair, altered)
                self.call("emit_replay_final_summary", *self.pair_args, self.pair, self.final,
                          ok=False, guarded=True)
        altered = deepcopy(original)
        altered["localRunnerEvidence"]["sha256"] = "0" * 64
        write_json(self.pair, altered)
        self.call("emit_replay_final_summary", *self.pair_args, self.pair, self.final, ok=False)
        evidence = read_json(self.local_evidence)
        evidence["replay"]["graphRevisionId"] = "different-but-valid"
        write_json(self.local_evidence, evidence)
        self.call("emit_replay_profile_receipt", self.local_evidence, self.local_receipt, *self.local_args)
        original["localRunnerEvidence"]["sha256"] = sha256(self.local_evidence)
        original["localRunnerProfileGate"]["sha256"] = sha256(self.local_receipt)
        write_json(self.pair, original)
        self.call("emit_replay_final_summary", *self.pair_args, self.pair, self.final,
                  ok=False, guarded=True)
        self.assertEqual(original_final, self.final.read_bytes())
        self.assert_no_pending()


class ManifestContracts(ReplayReceiptTest):
    def setUp(self):
        super().setUp()
        self.run_root = self.root / "-run [1]? \\ with\nspace"
        self.run_root.mkdir()
        (self.run_root / "sub directory").mkdir()
        self.member = self.run_root / "sub directory" / "-log\t\n雪\\[*]"
        self.member.write_bytes(b"abc\x00xyz")
        (self.run_root / ".hidden").touch()
        self.relative_member = self.member.relative_to(self.run_root).as_posix()
        self.manifest = self.run_root / MANIFEST

    def publish(self):
        self.call("publish_replay_run_manifest", self.run_root.name, *IDENTITY, guarded=True)

    def test_manifest_emission_and_atomic_publication_round_trip(self):
        rows = [inventory_entry(self.member, self.relative_member),
                inventory_entry(self.run_root / ".hidden", ".hidden")]
        inventory = self.root / "-rows.jsonl"
        inventory.write_text("".join(json.dumps(row) + "\n" for row in rows), encoding="utf-8")
        self.call("emit_replay_run_manifest", inventory.name, "-standalone.json", *IDENTITY,
                  guarded=True)
        self.publish()
        self.call("verify_replay_run_manifest", self.run_root, self.relative_member, ".hidden")
        expected = {
            "schemaVersion": "issue-211-run-manifest-v1", "worktreeFingerprint": FINGERPRINT,
            "runId": RUN_ID, "revision": REVISION, "dirtyStateSha256": DIRTY_HASH.upper(),
            "cameraImage": IMAGE, "excludedSelf": MANIFEST, "totalBytes": self.member.stat().st_size,
            "retainedOutputs": list(reversed(rows)),
        }
        self.assertEqual(expected, read_json(self.manifest))
        self.assertEqual(expected, read_json(self.root / "-standalone.json"))
        previous_inode = self.manifest.stat().st_ino
        previous_bytes = self.manifest.read_bytes()
        self.publish()
        self.assertNotEqual(previous_inode, self.manifest.stat().st_ino)
        self.assertEqual(previous_bytes, self.manifest.read_bytes())
        self.assert_no_pending()

    def test_empty_manifest_and_legacy_identity_round_trip(self):
        empty = self.root / "empty"
        empty.mkdir()
        self.call("publish_replay_run_manifest", empty, "fixture", "fixture", "fixture", DIRTY_HASH,
                  "fixture")
        self.call("verify_replay_run_manifest", empty, guarded=True)
        manifest = read_json(empty / MANIFEST)
        self.assertEqual([], manifest["retainedOutputs"])
        self.assertEqual(0, manifest["totalBytes"])
        self.assert_no_pending()

    def test_manifest_emitter_refuses_malformed_or_unsafe_inventory(self):
        row = inventory_entry(self.member, self.relative_member)
        cases = {
            "missing path": [{key: val for key, val in row.items() if key != "path"}],
            "extra field": [dict(row, extra=True)],
            "duplicate path": [row, row],
            "bad hash": [dict(row, sha256="bad")],
            "newline in hash": [dict(row, sha256=row["sha256"] + "\n")],
            "fractional bytes": [dict(row, bytes=0.5)],
            "negative bytes": [dict(row, bytes=-1)],
        }
        cases.update({path: [dict(row, path=path)] for path in (
            "/absolute", "../outside", "nested/../member", "./member", "nested//member",
            "", "nested/", "nul\0byte", MANIFEST,
        )})
        inventory = self.root / "rows.jsonl"
        output = self.root / "output"
        for name, rows in cases.items():
            with self.subTest(case=name):
                output.write_bytes(b"previous")
                inventory.write_text("".join(json.dumps(item) + "\n" for item in rows), encoding="utf-8")
                self.call("emit_replay_run_manifest", inventory, output, *IDENTITY, ok=False, guarded=True)
                self.assertEqual(b"previous", output.read_bytes())
        inventory.write_bytes(b"{truncated\n")
        self.call("emit_replay_run_manifest", inventory, output, *IDENTITY, ok=False)
        inventory.write_text(json.dumps(dict(row, bytes=float("inf"))), encoding="utf-8")
        self.call("emit_replay_run_manifest", inventory, output, *IDENTITY, ok=False, guarded=True)
        self.assert_no_pending()

    def test_manifests_refuse_tampered_identity_and_members(self):
        self.publish()
        original = read_json(self.manifest)
        for field, value, expected in (
            ("dirtyStateSha256", "bad", ""), ("dirtyStateSha256", "A" * 64, ""),
            ("dirtyStateSha256", DIRTY_HASH[:-1].upper() + "A", DIRTY_HASH),
            ("revision", "d" * 40, ""), ("runId", "", ""),
            ("worktreeFingerprint", "d" * 12 + "-" + DIRTY_HASH[:12], ""),
            ("totalBytes", original["totalBytes"] + 1, ""),
        ):
            with self.subTest(field=field, value=value):
                write_json(self.manifest, dict(original, **{field: value}))
                self.env["REPLAY_EXPECTED_DIRTY_SHA256"] = expected
                self.call("verify_replay_run_manifest", self.run_root, ok=False, guarded=True)
        self.env.pop("REPLAY_EXPECTED_DIRTY_SHA256")
        hidden, row = original["retainedOutputs"]
        for members in ([row], [hidden, row, row], [hidden, dict(row, sha256="0" * 64)],
                        [hidden, dict(row, bytes=row["bytes"] + 1)],
                        [hidden, dict(row, path="missing")], [hidden, dict(row, path="../outside")],
                        [hidden, dict(row, path="/outside")]):
            with self.subTest(members=members):
                write_json(self.manifest, dict(original, retainedOutputs=members,
                                              totalBytes=sum(member["bytes"] for member in members)))
                self.call("verify_replay_run_manifest", self.run_root, ok=False, guarded=True)
        write_json(self.manifest, original)
        self.env["REPLAY_EXPECTED_DIRTY_SHA256"] = DIRTY_HASH
        self.call("verify_replay_run_manifest", self.run_root, ".hidden", guarded=True)
        self.call("verify_replay_run_manifest", self.run_root, "absent", ok=False)
        self.assert_no_pending()

    def test_verifier_refuses_tree_changes_and_symlink_members(self):
        self.publish()
        before = self.member.read_bytes()
        self.member.write_bytes(b"f" * len(before))
        self.call("verify_replay_run_manifest", self.run_root, ok=False, guarded=True)
        self.member.unlink()
        self.call("verify_replay_run_manifest", self.run_root, ok=False)
        external = self.root / "outside"
        external.write_bytes(before)
        self.member.symlink_to(external)
        self.call("verify_replay_run_manifest", self.run_root, ok=False, guarded=True)
        self.member.unlink()
        self.member.write_bytes(before)
        extra = self.run_root / "extra"
        extra.touch()
        self.call("verify_replay_run_manifest", self.run_root, ok=False)
        extra.unlink()
        self.call("verify_replay_run_manifest", self.run_root, self.member, ok=False)
        backup = self.manifest.rename(self.root / "manifest backup")
        self.manifest.symlink_to(backup)
        self.call("verify_replay_run_manifest", self.run_root, ok=False, guarded=True)
        self.call("publish_replay_run_manifest", self.run_root, *IDENTITY, ok=False, guarded=True)
        self.assertTrue(self.manifest.is_symlink())
        self.assert_no_pending()

    def test_publish_refuses_a_symlink_root_and_keeps_previous_manifest_on_drift(self):
        self.publish()
        manifest = self.manifest.read_bytes()
        (self.root / "link").symlink_to(self.run_root, target_is_directory=True)
        self.call("publish_replay_run_manifest", "link", *IDENTITY, ok=False, guarded=True)
        self.assertEqual(manifest, self.manifest.read_bytes())
        self.call("publish_replay_run_manifest", self.run_root, *IDENTITY, ok=False, guarded=True,
                  setup=r'''
                      run_root="$1"
                      cp() {
                          command cp "$@" || return 1
                          if [[ "${@: -1}" == */.run-manifest.json.pending.* ]]; then
                              touch -- "$run_root/late arrival"
                          fi
                      }
                  ''')
        self.assertEqual(manifest, self.manifest.read_bytes())
        self.assert_no_pending()
        (self.run_root / "late arrival").unlink()
        self.call("publish_replay_run_manifest", self.run_root, *IDENTITY, ok=False, guarded=True,
                  setup=r'''
                      run_root="$1"
                      cmp() {
                          command cmp "$@" || return 1
                          if [[ "${@: -1}" == */tree.after ]]; then
                              for pending in "$run_root"/.run-manifest.json.pending.*; do
                                  printf 'corrupted' > "$pending" || return 1
                              done
                          fi
                      }
                  ''')
        self.assertEqual(manifest, self.manifest.read_bytes())
        self.assert_no_pending()
        self.call("verify_replay_run_manifest", self.run_root, self.relative_member)

    def test_verify_refuses_drift_after_comparing_manifests(self):
        self.publish()
        self.call("verify_replay_run_manifest", self.run_root, ok=False, guarded=True, setup=r'''
            run_root="$1"
            cmp() {
                command cmp "$@" || return 1
                if [[ "${@: -1}" == */actual-inventory.json ]]; then
                    printf 'changed' > "$run_root/.hidden"
                fi
            }
        ''')
        self.assert_no_pending()

    def test_manifest_paths_must_round_trip_through_json(self):
        self.publish()
        old_manifest = self.manifest.read_bytes()
        invalid_name = self.run_root / os.fsdecode(b"logging-\xff.txt")
        invalid_name.write_bytes(b"published bytes")
        self.call("publish_replay_run_manifest", self.run_root, *IDENTITY, ok=False, guarded=True)
        self.assertEqual(old_manifest, self.manifest.read_bytes())

        forged = read_json(self.manifest)
        forged["retainedOutputs"].append(inventory_entry(invalid_name, "logging-\ufffd.txt"))
        forged["totalBytes"] += invalid_name.stat().st_size
        write_json(self.manifest, forged)
        self.call("verify_replay_run_manifest", self.run_root, ok=False, guarded=True)
        self.assert_no_pending()
