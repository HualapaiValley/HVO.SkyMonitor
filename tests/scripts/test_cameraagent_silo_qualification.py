"""Off-host contract checks for the qualification tool."""

import datetime as dt
import json
import os
from pathlib import Path
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import Mock, call, patch

import cameraagent_silo_qualification as qualification
from cameraagent_silo_evidence import CADENCE, FORMAT, Ledger, WEEK, Witness, fixture, report, verify_publication, witness_lines
from cameraagent_silo_qualification import arguments, pressure_mount, restore_selection, verified_release
from cameraagent_silo_runtime import CHILDREN, Docker, PIN, QualificationError, S3, check_silo, create_file, digest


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


class StartupTests(unittest.TestCase):
    def test_s3_retries_initialization_503_and_closes_each_connection(self):
        store = S3("localhost", 9000, "fixture", "example", "secret")
        early = Mock(status=503)
        early.read.return_value = b"<Error><Code>XMinioServerNotInitialized</Code></Error>"
        ready = Mock(status=200)
        ready.read.return_value = b""
        ready.getheader.return_value = "version"
        first, second = Mock(), Mock()
        with patch.object(store, "open", side_effect=[(first, early), (second, ready)]) as request, \
                patch("cameraagent_silo_runtime.time.sleep") as sleep:
            self.assertEqual((b"", "version"), store.request("PUT", "sample", body=b"bytes"))
        self.assertEqual([call("PUT", "sample", body=b"bytes")] * 2, request.call_args_list)
        sleep.assert_called_once_with(.25)
        first.close.assert_called_once()
        second.close.assert_called_once()

    def test_s3_does_not_retry_other_503s(self):
        store = S3("localhost", 9000, "fixture", "example", "secret")
        response = Mock(status=503)
        response.read.return_value = b"<Error><Code>SlowDown</Code></Error>"
        with patch.object(store, "open", return_value=(Mock(), response)) as request, \
                self.assertRaisesRegex(QualificationError, "HTTP 503"):
            store.request("PUT", "sample", body=b"bytes")
        request.assert_called_once()

    def test_store_waits_on_minio_readiness(self):
        client = Mock()
        client.getresponse.side_effect = [Mock(status=503), Mock(status=200)]
        with patch.object(qualification.http.client, "HTTPConnection", return_value=client), \
                patch.object(qualification.time, "sleep"):
            qualification.wait_store("localhost", 9000)
        self.assertEqual([call("GET", "/minio/health/ready")] * 2, client.request.call_args_list)
        self.assertEqual(2, client.close.call_count)

    def test_agent_waits_for_local_silo_health_even_when_first_boot_is_queryable(self):
        with tempfile.TemporaryDirectory() as parent:
            agent = qualification.Agent(Path(parent), 1, "token", Mock())
            agent.catalog.parent.mkdir()
            agent.catalog.touch()
            health = lambda state: json.dumps({"checks": [{"name": "silo-storage", "status": state}]})
            with patch.object(agent, "api", side_effect=[
                (200, '{"version":1}'), (503, health("Unhealthy")),
                (200, '{"version":1}'), (503, health("Healthy")),
            ]), patch.object(qualification.time, "sleep") as sleep:
                self.assertEqual({"version": 1}, qualification.retry(agent.ready, 5, "not ready"))
            sleep.assert_called_once()

    def test_first_resume_retries_only_transient_failure(self):
        agent = Mock()
        agent.api.side_effect = [(503, b""), (409, b"refused")]
        route = qualification.LIFECYCLE + "/first-resume"
        payload = {"expectedVersion": 2, "firstBootId": "fixture"}
        with patch.object(qualification.time, "sleep"):
            self.assertEqual((409, b"refused"), qualification.startup_post(agent, route, payload))
        self.assertEqual([call(route, method="POST", payload=payload, bounded=5)] * 2, agent.api.call_args_list)

    def test_restore_plan_retries_after_restart(self):
        agent = Mock()
        plans = [{"page": {"position": i}, "next": {"position": 2} if i == 1 else None,
                  "publications": [{"groupId": str(i), "revisionId": "1"}],
                  "selectionSha256": "selection", "availabilitySha256": "availability"} for i in (1, 2)]
        batches = [dict(state="complete", availabilityChanged=False, next=plan["next"], objects=[
            dict(version={"tier": "local"}, bytes=5)]) for plan in plans]
        agent.api.side_effect = [(503, b""), (200, json.dumps(plans[0])), (200, json.dumps(batches[0])),
                                 (503, b""), (200, json.dumps(plans[0])),
                                 (200, json.dumps(plans[1])), (200, json.dumps(batches[1]))]
        restart = Mock()
        with patch.object(qualification.time, "sleep"):
            result = restore_selection(agent, {"captureId": "fixture"}, after_page=restart)
        restart.assert_called_once()
        self.assertEqual((2, 10), (result["pages"], result["verifiedBytes"]))


class InstalledFixtureTests(unittest.TestCase):
    instance = "12345678-1234-1234-1234-123456789abc"

    def installed_files(self, root):
        instance = qualification.deployment_paths(root, self.instance)
        (instance / "config/secrets").mkdir(parents=True)
        (instance / "state/raw").mkdir(parents=True)
        create_file(instance / "config/camera-module.json", "{}")
        setting = instance / "config/secrets/CameraAgent__ConfigFilePath"
        create_file(setting, qualification.INSTALLER_CAMERA_PATH)
        return instance, setting

    def setUp(self):
        parent = tempfile.TemporaryDirectory()
        self.addCleanup(parent.cleanup)
        self.root = Path(parent.name)
        self.source, self.setting = self.installed_files(self.root)
        self.config = self.root / "input.json"
        # The qualifier uses an owner-only umask in main.
        prior = os.umask(0o077)
        self.addCleanup(os.umask, prior)
        for path in (self.setting, self.source / "config/camera-module.json"):
            path.chmod(0o600)
        create_file(self.config, json.dumps({
            "module": {"type": "VirtualSky"}, "centeredExposure": {"executionVersion": "cameraagent-centered-exposure-v1"},
            "schedule": {"setpointProfiles": [{"captureInterval": "00:00:20"}]},
            "rig": {"sensor": {"pixelFormat": "BayerRggb16"}},
        }, indent=2))
        self.docker = Mock()
        self.docker.owns.return_value = True

    def test_fixture_digest_is_from_the_installed_centered_configuration(self):
        result = qualification.installed_camera_fixture(self.config, self.source, self.docker, "primary")
        destination = self.source / qualification.FIXTURE_CAMERA_FILE
        self.assertEqual({"cameraFixtureSha256": digest(destination), "cameraPixelFormat": "BayerRggb16"}, result)
        self.assertEqual(json.loads(self.config.read_text()), json.loads(destination.read_text()))
        self.assertEqual(qualification.FIXTURE_CAMERA_PATH, self.setting.read_text())
        self.assertEqual("{}", (self.source / "config/camera-module.json").read_text())
        self.docker.run.assert_called_once_with("container", "stop", "primary", seconds=60)

    def test_replacement_verifies_installer_configuration_then_resumes_the_same_fixture(self):
        source = self.root / "p"
        workspace = self.root / "replacement"
        target = workspace / "p"
        (source / "catalogs").mkdir()
        retirement = source / "retirement"
        retirement.mkdir()
        fixture = qualification.installed_camera_fixture(self.config, self.source, self.docker, "primary")
        self.docker.reset_mock()
        self.docker.run.return_value = "disposable-daemon"
        self.docker.inventory.return_value = ([], [])
        agent, restored, evidence = Mock(), Mock(), Mock()
        restored.ready.return_value = {"inForce": True, "resumed": False}
        steps = []

        def run_installer(_runner, _docker, _executable, args, _log, *, read):
            command = args[0]
            steps.append(command)
            if command == "backup":
                self.assertEqual(qualification.INSTALLER_CAMERA_PATH, self.setting.read_text())
                self.docker.run.assert_not_called()
                backup = source / "operations/backups/cameraagents" / self.instance / "fixture.tar.gz"
                backup.parent.mkdir(parents=True)
                create_file(backup, "fixture backup")
                create_file(backup.parent / "archived-camera-path", self.setting.read_text())
                receipt = backup.with_name(backup.name + ".json")
                create_file(receipt, "{}")
                return {"backup": {"archive": backup.name, "path": str(backup), "archiveSha256": digest(backup),
                                   "archiveBytes": 14}, "warnings": [{"code": "silo-backup-receipt",
                                   "message": "Keep receipt SHA-256 " + digest(receipt)}]}
            if command == "silo-verify-backup":
                return {"archiveSha256": digest(backup_path)}
            if command == "silo-stage-recovery":
                return {"state": "restoring"}
            if command == "silo-retire-primary":
                self.docker.run.assert_any_call("container", "start", "primary")
                agent.ready.assert_called_once()
                self.assertEqual(qualification.FIXTURE_CAMERA_PATH, self.setting.read_text())
                return {"retirementDirectory": str(retirement), "retirementSha256": "a" * 64,
                        "admissionsAfterCutoff": 0}
            target_instance = target / "cameraagents" / self.instance
            target_setting = target_instance / "config/secrets/CameraAgent__ConfigFilePath"
            if command == "silo-activate-recovery":
                self.installed_files(workspace)
                archive_setting = backup_path.parent / "archived-camera-path"
                target_setting.write_text(archive_setting.read_text())
                self.assertEqual(qualification.INSTALLER_CAMERA_PATH, target_setting.read_text())
                return {"state": "resume-ready"}
            self.assertEqual("first-resume", command)
            self.assertEqual(qualification.FIXTURE_CAMERA_PATH, target_setting.read_text())
            self.assertEqual(fixture["cameraFixtureSha256"], digest(target_instance / qualification.FIXTURE_CAMERA_FILE))
            restored.ready.assert_called_once()

        backup_path = source / "operations/backups/cameraagents" / self.instance / "fixture.tar.gz"
        with patch.multiple(qualification, installer=Mock(side_effect=run_installer),
                            installed_application=Mock(side_effect=["primary", "primary", "replacement"]),
                            installed_agent=Mock(return_value=(restored, None, None, None)),
                            read_sql=Mock(return_value=[{"cursor": 3}]), admissions=Mock(return_value=[{}]),
                            verify_publication=Mock()):
            qualification.replacement_restore(Mock(), self.docker, self.root, "amd64",
                                              {"instance": self.instance, "source": fixture}, agent, {}, evidence)
        self.assertEqual(["backup", "silo-verify-backup", "silo-stage-recovery", "silo-retire-primary",
                          "silo-activate-recovery", "first-resume"], steps)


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

    def test_inventory_ignores_blank_tmpfs_source_and_still_rejects_real_overlap(self):
        docker = Docker.__new__(Docker)
        docker.root = Path.cwd() / "fixture"
        docker.ids = {"container": set()}
        docker.names = {"container": set()}
        docker.instance = None
        docker.invocation = "fixture"
        docker.listing = Mock(return_value=["foreign"])
        mounts = [{"Source": ""}, {"Source": "  "}]
        docker.inspect = Mock(return_value={"Name": "/foreign", "Config": {"Labels": None}, "Mounts": mounts})
        self.assertEqual(([], []), docker.inventory(check_mounts=True))
        mounts.append({"Source": str(docker.root.parent)})
        with self.assertRaisesRegex(QualificationError, "overlapping mount"):
            docker.inventory(check_mounts=True)

    def test_cleanup_continues_if_ephemeral_container_disappeared_after_inventory(self):
        docker = Docker.__new__(Docker)
        docker.invocation = "fixture"
        docker.instance = None
        docker.ids = {"container": set(), "network": set()}
        docker.names = {"container": set(), "network": set()}
        labels = {"io.hvo.qualification.invocation": "fixture"}
        container = {"Name": "/fixture", "Config": {"Labels": labels}}
        network = {"Name": "fixture", "Labels": labels}
        docker.listing = Mock(side_effect=[["probe", "app"], ["network"], ["app"], [], []])
        docker.inspect = Mock(side_effect=[container, container, network,
                                          QualificationError("already gone"), container, network])
        docker.run = Mock()
        docker.cleanup()
        self.assertEqual([call("container", "rm", "--force", "app"), call("network", "rm", "network")],
                         docker.run.call_args_list)

    def test_credentials_are_scrubbed_even_if_docker_cleanup_fails(self):
        with tempfile.TemporaryDirectory() as parent:
            root = Path(parent)
            docker = Mock()
            docker.cleanup.side_effect = QualificationError("Docker unavailable")
            for directory in ("docker", "mono/store-secrets", "color/settings", "compression-off/store-secrets",
                              "p/cameraagents/instance/config/secrets", "replacement/p/operations/backups"):
                path = root / directory
                path.mkdir(parents=True)
                (path / "private").touch()
            (root / "retained-data").touch()
            with self.assertRaisesRegex(QualificationError, "Docker unavailable"):
                qualification.cleanup_run(docker, root, "instance")
            self.assertEqual([root / "retained-data"], list(root.rglob("retained-data")))
            self.assertEqual([], list(root.rglob("private")))


class RecoveryTests(unittest.TestCase):
    def test_promotion_between_sql_reads_is_rechecked(self):
        agent = Mock()
        record = dict(state="visible", generation=1, sequence=2, record_index=0)
        reads = [[{"state": "recorded"}], [record], [{"state": "visible"}],
                 [{"state": "visible"}], [record], [{"state": "visible"}]]
        with patch.object(qualification, "read_sql", side_effect=reads) as sql, \
                patch.object(qualification.time, "sleep"):
            self.assertEqual(record, qualification.reconciled_publication(agent, ("group", "revision"), committed=True))
        self.assertEqual([agent.publisher, agent.catalog, agent.publisher] * 2, [c.args[0] for c in sql.call_args_list])

    def test_partial_exposure_and_disappeared_recorded_group_fail_closed(self):
        agent = Mock()
        for publisher, catalog, committed in (
            ([{"state": "recorded"}], [{"state": "visible"}], True),
            ([], [], True),
        ):
            with self.subTest(publisher=publisher, catalog=catalog), \
                    patch.object(qualification, "read_sql", side_effect=[publisher, catalog, publisher]), \
                    patch.object(qualification.time, "monotonic", side_effect=[0, 0, 60]), \
                    patch.object(qualification.time, "sleep"), \
                    self.assertRaisesRegex(QualificationError, "did not reconcile"):
                qualification.reconciled_publication(agent, ("group", "revision"), committed=committed)

    def test_verify_waits_for_readiness_before_opening_witness(self):
        agent = Mock()
        agent.ready.side_effect = [None, {"seeded": True}]
        with patch.object(qualification, "private", side_effect=QualificationError("witness opened")) as witness, \
                patch.object(qualification, "canonical"), patch.object(qualification.time, "sleep"), \
                self.assertRaisesRegex(QualificationError, "witness opened"):
            qualification.verify(agent, {}, SimpleNamespace(witness="fixture"), Mock(), 0, {})
        self.assertEqual(2, agent.ready.call_count)
        witness.assert_called_once()

    def test_semantic_readiness_reads_cutoff_after_stopping_writer(self):
        with tempfile.TemporaryDirectory() as parent:
            root = Path(parent)
            setting = root / "p/cameraagents/instance/config/secrets/CameraAgent__Silo__SecretKey"
            setting.parent.mkdir(parents=True)
            create_file(setting, "original")
            setting.chmod(0o600)
            agent, docker = Mock(), Mock()
            agent.api.side_effect = [(200, b""), (503, '{"checks":[{"name":"silo-storage","status":"Unhealthy"}]}')]

            def read_cursor(*args):
                docker.run.assert_called_once_with("container", "stop", "app", seconds=60)
                return [{"cursor": 41}]

            with patch.object(qualification, "read_sql", side_effect=read_cursor), \
                    patch.object(qualification, "admissions", side_effect=[[], [{}]]) as admissions:
                qualification.semantic_readiness(agent, docker, "app", root, {"instance": "instance"}, Mock())
            self.assertEqual([call(agent.admissions, 41)] * 2, admissions.call_args_list)
            self.assertEqual("original", setting.read_text())

    def test_archive_cold_boot_waits_through_worker_initialization(self):
        with tempfile.TemporaryDirectory() as parent:
            archive = qualification.Archive.__new__(qualification.Archive)
            archive.control = Path(parent)
            archive.wait = Mock()
            archive.receipt = Mock(return_value={"receiptVersionId": "v1", "receiptSha256": "a" * 64})
            archive.status = Mock(side_effect=[{"state": state} for state in ("disabled", "disabled", "pending", "blocked")])
            with patch.multiple(qualification, read_sql=Mock(return_value=[{"cursor": 1}]),
                                admissions=Mock(return_value=[{}]), verify_publication=Mock(),
                                restore_selection=Mock(return_value={"verifiedBytes": 1})), \
                    patch.object(qualification.time, "sleep"):
                archive.cold_boot(Mock(), Mock(), "app", Mock(), {"groupId": "a" * 32})
            self.assertEqual([call("disconnected"), call("reconnected")], archive.wait.call_args_list)
            self.assertEqual(4, archive.status.call_count)

    def test_week_capture_deadline_has_headroom_but_respects_command_deadline(self):
        agent, docker = Mock(), Mock()
        elapsed = WEEK * CADENCE + 61
        agent.sample.side_effect = RuntimeError("still sampling")
        docker.command.deadline = elapsed + 100
        with patch.object(qualification.time, "monotonic", side_effect=[0, 0, elapsed]), \
                self.assertRaisesRegex(RuntimeError, "still sampling"):
            qualification.measure_trial(agent, docker, "silo", 0, Mock(), WEEK, CADENCE)
        docker.command.deadline = elapsed - 1
        with patch.object(qualification.time, "monotonic", side_effect=[0, 0, elapsed]), \
                self.assertRaisesRegex(QualificationError, "publication target"):
            qualification.measure_trial(agent, docker, "silo", 0, Mock(), WEEK, CADENCE)


class PressureTests(unittest.TestCase):
    def test_pressure_accepts_204_and_reports_exact_pinned_and_expired_availability(self):
        with tempfile.TemporaryDirectory() as parent:
            root = Path(parent)
            pinned = {"artifactId": "a" * 32, "revision": "raw"}
            expired = {"artifactId": "b" * 32, "revision": "raw", "captureId": "c" * 32}
            key = "p/full/bb/" + "b" * 64
            agent, docker, evidence = Mock(), Mock(), Mock()
            agent.s3.bucket = "fixture"
            source = root / "p/cameraagents/instance/silo"
            (source / "fixture" / key).mkdir(parents=True)
            create_file(source / "fixture" / key / "xl.meta", "fixture blocks")
            agent.s3.object_versions.return_value = {"version"}

            def api(route, *, method, payload, bounded=None):
                if route.endswith(("/pin", "/policy")):
                    self.assertEqual("PUT", method)
                    return 204, b""
                if route.endswith("/preview"):
                    self.assertTrue(payload["underPressure"])
                    return 200, json.dumps([{"roles": ["raw"], "decision": "expire-role", "key": key, "version": "version"}])
                is_expired = payload["selection"]["captureId"].replace("-", "") == expired["captureId"]
                role = expired if is_expired else pinned
                return 200, json.dumps({"objects": [{"state": "policy-expired" if is_expired else "transfer-ready",
                    "inputs": [{"id": role["artifactId"], "revision": "raw", "role": "raw"}]}]})

            agent.api.side_effect = api
            target = 10 * 2**30 - 128 * 2**20
            usage = [(20 * 2**30, 0, target + 4096), SimpleNamespace(free=target)]

            def reclaim(*args):
                create_file(source / "unrelated-growth", "bookkeeping grew")
                return 4096, 4096

            with patch.multiple(qualification, read_sql=Mock(side_effect=[[pinned], [expired], [{"cursor": 1}]]),
                                admissions=Mock(return_value=[{}]), pressure_reclamation=Mock(side_effect=reclaim),
                                verify_publication=Mock()), patch.object(qualification.shutil, "disk_usage", side_effect=usage), \
                    patch.object(qualification.os, "posix_fallocate"):
                result, metrics = qualification.pressure_trial(
                    agent, docker, "app", "silo", root, {"instance": "instance"}, None,
                    SimpleNamespace(pressure="disabled", max_fill_mib=1), evidence,
                    {"groupId": "d" * 32, "revisionId": "raw-1"})
            self.assertEqual("pass", result)
            self.assertEqual({"reclaimedFractionWithin600Seconds": 1}, metrics)
            pressure = evidence.write.call_args.args[0]
            self.assertEqual(expired["captureId"], pressure["policyExpiredCapture"])
            self.assertLess(pressure["siloNetReclaimedBytes"], 0)
            self.assertFalse((root / "pressure-allocation").exists())
            agent.s3.object_versions.assert_called_once_with(key)
            plans = [c.kwargs["payload"]["selection"]["purpose"] for c in agent.api.call_args_list
                     if c.args[0].endswith("/plan")]
            self.assertEqual(["All", "Display", "All", "Display"], plans)

    def test_physical_reclamation_waits_until_moved_blocks_leave_trash(self):
        with tempfile.TemporaryDirectory() as parent:
            root = Path(parent)
            trash = root / ".minio.sys/tmp/.trash"
            trash.mkdir(parents=True)
            key = "p/full/fixture"
            original = root / "bucket" / key
            original.mkdir(parents=True)
            create_file(original / "part.1", "still allocated")
            allocated = qualification.allocated_bytes(original)
            times = iter((0, 0, 1, 1, 2, 2))
            moved = trash / "version"
            step = Mock(side_effect=[lambda: original.rename(moved), lambda: qualification.shutil.rmtree(moved)])
            with patch.object(qualification.time, "monotonic", side_effect=times), \
                    patch.object(qualification.time, "sleep", side_effect=lambda _: step()()) as sleep:
                self.assertEqual((allocated, allocated),
                                 qualification.pressure_reclamation(root, "bucket", {key: allocated}, 0))
            self.assertEqual(2, sleep.call_count)

    def test_admission_gap_feeds_the_report_budget(self):
        with tempfile.TemporaryDirectory() as parent, patch.object(qualification, "read_sql",
                side_effect=[[{"started": 0, "committed": 100}, {"started": 40000, "committed": 40100}], []]):
            position = {"generation": 1, "sequence": 1}
            metrics = qualification.capture_metrics(Mock(), CADENCE, position, position)
            root = Path(parent)
            report(root, "release", "amd64", {}, metrics, {})
            budget = json.loads((root / "report.json").read_text())["budgets"]["admissionMisses"]
        self.assertEqual((1, "fail"), (budget["value"], budget["status"]))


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
