"""Off-host contract checks for the qualification tool."""

import datetime as dt
import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import Mock, patch

from cameraagent_silo_evidence import CADENCE, FORMAT, Ledger, WEEK, Witness, fixture, report, verify_publication, witness_lines
from cameraagent_silo_qualification import arguments, pressure_mount, restore_selection, verified_release
from cameraagent_silo_runtime import CHILDREN, Docker, PIN, QualificationError, check_silo


class FixtureTests(unittest.TestCase):
    def test_full_fixture_is_two_camera_seven_day_utc_cadence(self):
        rows = list(fixture(1))
        self.assertEqual(2 * 30240, len(rows))
        for camera in ("mono", "color"):
            selected = [r for r in rows if r["camera"] == camera]
            self.assertEqual(list(range(WEEK)), [r["slot"] for r in selected])
            starts = [dt.datetime.fromisoformat(r["utc"]) for r in selected]
            self.assertTrue(all((b - a).total_seconds() == CADENCE for a, b in zip(starts, starts[1:])))
            self.assertEqual(7, len({start.date() for start in starts}))
            self.assertTrue(all(start.utcoffset() == dt.timedelta(0) for start in starts))
            self.assertGreater(len({r["roles"] for r in selected}), 1)
            self.assertLess(len({r["dependency"] for r in selected}), len(selected))

    def test_smoke_fixture_uses_canonical_slots_and_covers_every_day(self):
        scaled = list(fixture(0.0002))
        self.assertEqual(scaled, list(fixture(0.0002)))
        self.assertEqual(7, len({row["utc"][:10] for row in scaled}))
        full = list(fixture(1))
        self.assertTrue(all(row == full[2 * row["slot"] + (row["camera"] == "color")] for row in scaled))


class EvidenceTests(unittest.TestCase):
    def test_ledger_fsync_and_exclusive_create(self):
        with tempfile.TemporaryDirectory() as parent, patch("cameraagent_silo_evidence.os.fsync") as sync:
            path = Path(parent) / "witness.jsonl"
            ledger = Ledger(path)
            try:
                ledger.write({"format": FORMAT, "kind": "header"})
                self.assertGreaterEqual(sync.call_count, 2)
            finally:
                ledger.close()
            self.assertEqual([{"format": FORMAT, "kind": "header"}], list(witness_lines(path)))
            with self.assertRaises(FileExistsError):
                Ledger(path)
            with path.open("a") as output:
                output.write('{"kind":"publication"')
            with self.assertRaisesRegex(QualificationError, "truncated"):
                list(witness_lines(path))

    def test_witness_chain_refuses_middle_record_omission(self):
        with tempfile.TemporaryDirectory() as parent:
            path = Path(parent) / "witness.jsonl"
            chain = Witness(Ledger(path))
            try:
                for ordinal in range(3):
                    chain.write({"value": ordinal})
            finally:
                chain.close()
            self.assertEqual([{"value": ordinal} for ordinal in range(3)], list(Witness.events(path)))
            records = path.read_text().splitlines(keepends=True)
            path.write_text(records[0] + records[2])
            with self.assertRaisesRegex(QualificationError, "sequence or digest chain"):
                list(Witness.events(path))

    def test_missing_and_failed_evidence_never_recommends_adoption(self):
        with tempfile.TemporaryDirectory() as parent:
            root = Path(parent)
            report(root, "release", "arm64", {"commit": "a" * 40},
                   {"admissionMisses": 1, "publicationP95Seconds": 5}, {"clean-local": "pass"})
            document = json.loads((root / "report.json").read_text())
            self.assertEqual("qualification-incomplete", document["decision"])
            self.assertEqual("fail", document["budgets"]["admissionMisses"]["status"])
            self.assertEqual("pass", document["budgets"]["publicationP95Seconds"]["status"])
            self.assertEqual("missing", document["budgets"]["publicationP99Seconds"]["status"])
            self.assertEqual("missing", document["scenarios"]["power-loss"])
            self.assertNotIn(str(root), (root / "report.md").read_text())


class ExactReadTests(unittest.TestCase):
    def setUp(self):
        self.s3 = Mock(bucket="disposable-bucket")
        checksum = "a" * 64

        def locator(key, version):
            return {"bucket": self.s3.bucket, "key": key, "versionId": version}

        self.manifest = dict(locator=locator("m/group/r1.json", "manifest-version"), length=3, sha256=checksum)
        self.member = dict(locator=locator("p/full/raw", "raw-version"), length=5, sha256=checksum, required=True)
        self.record = {"type": "publish", "groupId": "g", "revisionId": "r1", "groupKind": "capture",
                       "manifest": self.manifest, "members": [self.member]}
        self.row = {"groupId": "g", "revisionId": "r1", "groupKind": "capture", "generation": 1,
                    "sequence": 2, "ordinal": 0,
                    "segment": {**locator("j/g000001/000000000002.json", "segment-version"), "sha256": checksum},
                    "objects": [{**obj["locator"], "length": obj["length"], "sha256": obj["sha256"]}
                                for obj in (self.manifest, self.member)]}
        self.segment = {"generation": 1, "sequence": 2, "records": [self.record]}
        self.s3.verify.side_effect = [(8, self.segment), (3, {"groupId": "g", "revisionId": "r1"}), (5, None)]

    def test_verifies_commit_manifest_and_original_member(self):
        self.assertEqual(16, verify_publication(self.s3, self.row))
        self.assertEqual(["segment-version", "manifest-version", "raw-version"],
                         [call.args[0]["versionId"] for call in self.s3.verify.call_args_list])

    def test_detects_missing_member_or_version_substitution(self):
        self.row["objects"][1]["versionId"] = "later-version"
        with self.assertRaisesRegex(QualificationError, "committed exact locators"):
            verify_publication(self.s3, self.row)
        self.assertEqual(1, self.s3.verify.call_count)

    def test_detects_partial_group(self):
        self.row["objects"].pop()
        with self.assertRaisesRegex(QualificationError, "committed exact locators"):
            verify_publication(self.s3, self.row)

    def test_refuses_a_locator_outside_the_bound_bucket(self):
        self.row["objects"][0]["bucket"] = "unrelated-bucket"
        with self.assertRaisesRegex(QualificationError, "invalid exact locator"):
            verify_publication(self.s3, self.row)
        self.s3.verify.assert_not_called()


class ScopeTests(unittest.TestCase):
    def test_no_local_power_loss_and_smoke_scale_is_bounded(self):
        smoke = ["--root", "/fixture", "--output", "/evidence", "--local-build", "--smoke"]
        self.assertTrue(arguments(smoke).smoke)
        for extra in (["--phase", "arm", "--witness", "-", "--fault-window", "staging"],
                      ["--scale", "nan"], ["--scale", "0"], ["--scale", "2"], ["--max-seconds", "1"]):
            with self.subTest(extra=extra), self.assertRaises(QualificationError):
                arguments([*smoke, *extra])

    def test_native_child_and_sync_are_both_required(self):
        for arch, (manifest, config) in CHILDREN.items():
            image = {"Image": PIN, "ImageManifestDescriptor": {"digest": manifest,
                     "platform": {"architecture": arch, "os": "linux"}},
                     "Config": {"Env": ["MINIO_FS_OSYNC=on"]}, "HostConfig": {"PortBindings": None},
                     "NetworkSettings": {"Networks": {"private": {"NetworkID": "network"}}}}
            self.assertEqual(config, check_silo(image, arch)[0]["configDigest"])
            image["ImageManifestDescriptor"]["platform"]["architecture"] = "unknown"
            with self.assertRaisesRegex(QualificationError, "pinned native"):
                check_silo(image, arch)
            image["ImageManifestDescriptor"] = None
            image["Image"] = config
            image["Config"]["Env"] = ["MINIO_FS_OSYNC=off"]
            with self.assertRaisesRegex(QualificationError, "sync"):
                check_silo(image, arch)

    def test_cleanup_refuses_foreign_reserved_name_and_does_not_remove_it(self):
        docker = Docker.__new__(Docker)
        owned = "a" * 64
        foreign = "b" * 64
        docker.instance = None
        docker.invocation = "c" * 32
        docker.ids = {"container": {owned}, "network": set()}
        docker.names = {"container": {"fixture-a", "fixture-b"}, "network": set()}
        docker.listing = Mock(side_effect=[[owned, foreign], [], [foreign], []])
        items = {owned: {"Name": "/fixture-a", "Config": {"Labels": {"io.hvo.qualification.invocation": docker.invocation}}},
                 foreign: {"Name": "/fixture-b", "Config": {"Labels": None}}}
        docker.inspect = Mock(side_effect=lambda kind, identity: items[identity])
        docker.run = Mock()
        with self.assertRaisesRegex(QualificationError, "final Docker inventory"):
            docker.cleanup()
        docker.run.assert_called_once_with("container", "rm", "--force", owned)


class RestoreTests(unittest.TestCase):
    def test_refuses_batch_with_changed_availability(self):
        agent = Mock()
        plan = {"page": {"position": 1}, "next": None, "publications": [{"groupId": "a", "revisionId": "1"}],
                "selectionSha256": "1", "availabilitySha256": "2"}
        agent.api.side_effect = [(200, json.dumps(plan)), (200, json.dumps({
            "state": "complete", "availabilityChanged": True, "next": None, "objects": [],
        }))]
        with self.assertRaisesRegex(QualificationError, "planned availability"):
            restore_selection(agent, {"captureId": "a"})

    def test_refuses_pressure_filler_on_ordinary_parent(self):
        with tempfile.TemporaryDirectory() as parent:
            runner = Mock()
            runner.run.return_value = "/"
            with self.assertRaisesRegex(QualificationError, "dedicated ext4"):
                pressure_mount(runner, Path(parent) / "new")


class ReleaseTests(unittest.TestCase):
    def test_checksum_path_traversal_is_refused_before_attestation_or_install(self):
        with tempfile.TemporaryDirectory() as parent:
            root = Path(parent)
            release = root / "staged"
            release.mkdir()
            scratch = root / "scratch"
            scratch.mkdir()
            (release / "SHA256SUMS").write_text("a" * 64 + "  ../release.json\n")
            runner = Mock()
            with self.assertRaisesRegex(QualificationError, "invalid release checksum list"):
                verified_release(release, runner, "arm64", scratch)
            runner.run.assert_not_called()

    def test_checksum_mismatch_is_refused_before_attestation_or_install(self):
        with tempfile.TemporaryDirectory() as parent:
            root = Path(parent)
            release = root / "staged"
            release.mkdir()
            scratch = root / "scratch"
            scratch.mkdir()
            (release / "SHA256SUMS").write_text("a" * 64 + "  release.json\n")
            (release / "release.json").write_text("{}")
            runner = Mock()
            with self.assertRaisesRegex(QualificationError, "SHA-256 mismatch"):
                verified_release(release, runner, "amd64", scratch)
            runner.run.assert_not_called()


if __name__ == "__main__":
    unittest.main()
