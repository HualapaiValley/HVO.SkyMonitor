"""Offline contracts for the issue 246 baseline command and its Release assembly."""

import hashlib
import json
import os
from pathlib import Path
import subprocess
import tempfile
import unittest


ROOT = Path(__file__).resolve().parents[2]
WRAPPER = Path("scripts/issue-246:validate-baseline")
RUNNER = Path("scripts/test:issue-246-baseline-validator")
PROJECT = ROOT / "scripts/issue-246-baseline/HVO.SkyMonitor.Issue246BaselineValidator.csproj"
SUMMARY = "baseline-five-trial-summary.json"
MANIFEST = "baseline-five-trial-manifest.json"
EVIDENCE = "central-artifact-retention-evidence.json"
SOURCE_HEAD = "909b8e50ad9ccfbaf6bcd0ecb9ff5773b556195c"
PRODUCTION = "f72da9adcace56f207f69a6aa370cecdc7dc13ad"
HARNESS = "91F8706553B6B178E23FF5712F17828F99C68903001FC65B954BC41B8D26BE19"
FIXTURE_ENVIRONMENT = {
    "OperatingSystem": "Fixture Linux", "Framework": ".NET fixture", "Architecture": "Arm64", "ProcessorCount": 4,
    "ServerGc": False, "Configuration": "Release", "CpuModel": "Fixture CPU", "TotalMemoryBytes": 8 * 1024**3,
    "PinnedSdkVersion": "10.0.402", "ExecutingSdkVersion": "10.0.402", "DockerServerVersion": "28.0",
    "SqlServerImage": "sql@fixture", "MinioImage": "minio@fixture",
    "EnvironmentFingerprintSha256": "1F4C349B0966844C89235763B6F48D66DA9CEDD3A208F5CA7DB42D8B05373A96",
}
WORKLOAD = "05ADB4D0C05976C4E6908252B6CA88CB8E95FA7A6B65AAF83EF407B06952ED99"
REVIEWED_SUMMARY = "6C398B69A6D2DB9C0C804DFFD9965C0C39A6D36BE4174B95080159F7D74A8C96"


# The original harness hashes the indented JSON slice of Workload, including the
# System.Text.Json escape for '+'. This is its public workload, with no trial timings.
WORKLOAD_DESCRIPTION = {
    "Id": "W2/reduced-issue-specific-W4",
    "Dimensions": "3096x2080",
    "PixelFormat": "RGGB16 deterministic byte-equivalent payload; not a rendered VirtualSky frame",
    "PayloadBytes": 12_879_360,
    "PayloadSha256": "054AB9B92C65290B869893B8CF16EA4B3DC6A094878AE35A63CDEF7D425A1643",
    "PayloadAlgorithm": "byte[i] = ((i * 31 + 29) % 251)",
    "WarmupOperations": 5,
    "MeasuredOperationsPerLevel": 30,
    "OperationUnit": "total distinct artifact releases per concurrency level",
    "ConcurrencyLevels": [1, 4, 8],
    "DeleteDelaysMilliseconds": [0, 250, 2000],
    "DelayedOperations": 8,
    "InitialBacklog": 0,
    "ArrivalRate": 0,
    "SqlSamplingTargetIntervalMilliseconds": 10,
    "PercentileMethod": "nearest-rank over 30 independent measured releases after five warmups",
    "MeasuredBoundary": ("ICentralArtifactRetentionService.ReleaseAsync including object-lock wait, "
                         "SQL reference checks/mutation, MinIO DELETE and commit"),
    "ExcludedBoundary": ("fixture startup, SQL/MinIO seeding, pre-run GET checksum validation, "
                         "final verification and cleanup"),
}


def write_json(path, value):
    text = json.dumps(value, indent=2).replace("+", r"\u002B")
    path.write_text(text, encoding="utf-8")


def file_record(path, directory):
    data = path.read_bytes()
    return {"Name": path.relative_to(directory).as_posix(), "ByteLength": len(data),
            "Sha256": hashlib.sha256(data).hexdigest().upper()}


def read_json(path):
    return json.loads(path.read_bytes())


def trial_measurements(trial, setting, delayed):
    # Distinct rows catch trial/scenario swaps. Nonconstant, reversed durations
    # distinguish nearest-rank p50/p95 from a mean, interpolation or file order.
    count = 8 if delayed else 30
    offset = trial * 10 + setting
    times = [offset + i for i in range(count, 0, -1)]
    median, p95 = offset + count // 2, offset + (8 if delayed else 29)
    operations = [{"Ordinal": i, "Outcome": "Released", "DurationMilliseconds": value}
                  for i, value in enumerate(times)]
    sql = {"PeakAttributedSqlSessions": 4, "PeakActiveRequests": 2, "PeakOpenTransactionSessions": 2,
           "PeakSessionApplicationLocks": 1, "PeakBlockedRequests": 1, "PeakActiveTransactionLogBytes": 100,
           "EffectiveMedianIntervalMilliseconds": 10.5, "ObservedBatchApplicationLockOccupancyMilliseconds": 32}
    transactions = {"Committed": count, "SuccessfullyStarted": count, "RolledBack": 0, "Failed": 0,
                    "CommittedDurationMilliseconds": [t + 1 for t in times]}
    store = {"Deletes": count, "Requests": count, "RequestEntityBytes": 0, "ResponseEntityBytes": 0,
             "UnknownRequestEntityLengths": 0, "UnknownResponseEntityLengths": 0,
             "DeleteDurationMilliseconds": [t + 2 for t in times]}
    logical_bytes = count * WORKLOAD_DESCRIPTION["PayloadBytes"]
    raw = {"Sql": sql, "Protocol": {"EfCommands": 6 * count, "SqlTransactions": transactions, "ObjectStore": store},
           "LogicalObjectBytesRemoved": logical_bytes}
    row = {**sql, "Trial": trial, "EfCommands": 6 * count, "TransactionsCommitted": count,
           "MinioDeletes": count, "MinioDeleteP50Milliseconds": median + 2,
           "MinioDeleteP95Milliseconds": p95 + 2, "LogicalObjectBytesRemoved": logical_bytes}
    row["EffectiveSamplingIntervalMilliseconds"] = row.pop("EffectiveMedianIntervalMilliseconds")
    if delayed:
        raw.update(ConfiguredDelayMilliseconds=setting, Operations=operations,
                   BlockedWriters=[{"Ordinal": i, "TimedOut": False, "ElapsedMilliseconds": t + 3,
                                    "SqlObservation": {"BlockerIsAttributedRetentionSession": True}}
                                   for i, t in enumerate(times)])
        row.update(DelayMilliseconds=setting, OperationP50Milliseconds=median, WriterP50Milliseconds=median + 3,
                   TransactionP50Milliseconds=median + 1, AttributedBlockedWriterObservations=count,
                   TransactionsRolledBackOrFailed=0)
    else:
        direct = {"Concurrency": setting, "P50Milliseconds": median, "P95Milliseconds": p95,
                  "MaximumMilliseconds": offset + count, "OperationsPerSecond": 8.75}
        raw.update(direct, Samples=operations, Resources={"AllocatedBytes": 100, "ProcessCpuMilliseconds": 15.5,
                   "PeakObservedWorkingSetBytes": 110, "WorkingSetStartBytes": 100, "WorkingSetEndBytes": 93},
                   DatabaseGlobalLogCapacityBefore={"UsedLogSpaceBytes": 104},
                   DatabaseGlobalLogCapacityAfter={"UsedLogSpaceBytes": 101})
        row.update(direct, AllocatedBytes=100, ProcessCpuMilliseconds=15.5, PeakObservedWorkingSetBytes=110,
                   PeakWorkingSetAboveStartBytes=10, WorkingSetEndMinusStartBytes=-7, GlobalDatabaseLogUsedDeltaBytes=-3,
                   TransactionsSuccessfullyStarted=count, TransactionsRolledBack=0, TransactionsFailed=0,
                   TransactionP95Milliseconds=p95 + 1, MinioRequests=count, UnknownEntityLengths=0,
                   RequestEntityBytes=0, ResponseEntityBytes=0)
    return raw, row


def make_bundle(directory):
    summary = {"Schema": "hvo-issue-246-five-trial-summary-v1", "Issue": 246,
               "Phase": "baseline", "SourceHead": SOURCE_HEAD, "ProductionRevision": PRODUCTION,
               "HarnessSha256": HARNESS, "EnvironmentFingerprintSha256": FIXTURE_ENVIRONMENT["EnvironmentFingerprintSha256"],
               "WorkloadSha256": WORKLOAD, "TrialCount": 5,
               "Performance": [{"Concurrency": n, "Trials": []} for n in (1, 4, 8)],
               "DelayedDelete": [{"DelayMilliseconds": n, "Trials": []} for n in (0, 250, 2000)]}
    members = []
    for trial in range(1, 6):
        run_id = f"trial-{trial}"
        trial_dir = directory / run_id
        trial_dir.mkdir()
        source = {"Head": SOURCE_HEAD, "RequestedRevision": "HEAD", "Trial": trial,
                  "RunId": run_id, "Dirty": False, "Claimability": "clean-source-attributed-review-required"}
        report = {"Schema": "hvo-issue-246-central-artifact-retention-evidence-v1", "Issue": 246, "Phase": "baseline",
                  "Source": source, "ProductionRevision": PRODUCTION, "HarnessSha256": HARNESS,
                  "Environment": FIXTURE_ENVIRONMENT, "Workload": WORKLOAD_DESCRIPTION,
                  "Correctness": {"ExactPreDeleteLengthAndSha256": True, "DistinctObjectsPerOperation": True,
                                  "FinalSqlState": "Expired/retention.expired", "FinalObjectState": "absent"}}
        for group, key in (("Performance", "Concurrency"), ("DelayedDelete", "DelayMilliseconds")):
            report[group] = []
            for scenario in summary[group]:
                raw, row = trial_measurements(trial, scenario[key], group == "DelayedDelete")
                report[group].append(raw)
                scenario["Trials"].append(row)
        evidence = trial_dir / EVIDENCE
        write_json(evidence, report)
        receipt = trial_dir / "manifest.json"
        write_json(receipt, {"Schema": "hvo-issue-246-evidence-manifest-v1", "Source": source,
                             "Files": [file_record(evidence, trial_dir)]})
        members.extend([file_record(evidence, directory), file_record(receipt, directory)])
    write_json(directory / SUMMARY, summary)
    write_json(directory / MANIFEST, {"Schema": "hvo-issue-246-five-trial-manifest-v1", "Source": source,
                                      "Files": [file_record(directory / SUMMARY, directory), *members]})


def refresh_outer_record(directory, path):
    manifest = read_json(directory / MANIFEST)
    record = file_record(path, directory)
    for member in manifest["Files"]:
        if member["Name"] == record["Name"]:
            member.update(record)
            break
    else:
        raise AssertionError(f"Fixture has no entry for {path}")
    write_json(directory / MANIFEST, manifest)


def invoke(*args, cwd=ROOT, env=None):
    return subprocess.run(args, cwd=cwd, env=env, capture_output=True, text=True, timeout=20)


class WrapperTests(unittest.TestCase):
    def setUp(self):
        workspace = tempfile.TemporaryDirectory()
        self.addCleanup(workspace.cleanup)
        root = Path(workspace.name).resolve()
        (root / "decoy/scripts").mkdir(parents=True)
        self.cwd_log = root / "cwd"
        self.env = dict(os.environ, PATH=f"{root}{os.pathsep}{os.environ['PATH']}",
                        CDPATH=str(root / "decoy"), STUB_CWD=str(self.cwd_log), useapphost="true")
        for command in ("dotnet", "python3"):
            stub = root / command
            stub.write_text("#!/bin/sh\npwd -P > \"$STUB_CWD\"\nprintf '%s\\0' \"$@\"\nexit 37\n", encoding="utf-8")
            stub.chmod(0o755)

    def test_forwards_exact_project_and_literal_arguments_under_cdpath(self):
        args = ("./-summary with spaces.json", "evidence/[trial]* manifest.json")
        for wrapper in (WRAPPER, ROOT / WRAPPER):
            with self.subTest(wrapper=wrapper):
                result = invoke(wrapper, *args, env=self.env)
                self.assertEqual(result.returncode, 37, result.stderr)
                self.assertEqual(result.stdout.split("\0"), [
                    "run", "--project", str(PROJECT), "--configuration", "Release",
                    "-p:UseAppHost=false", "-p:RuntimeIdentifier=", "-p:RuntimeIdentifiers=", "--", *args, "",
                ])
                self.assertEqual(result.stderr, "")
                self.assertEqual(self.cwd_log.read_text().rstrip("\n"), str(ROOT))

    def test_usage_rejects_count_empty_and_options_before_dotnet(self):
        for args in ((), ("one",), ("a", "b", "c"), ("", "b"), ("a", ""),
                     ("--project", "b"), ("a", "-c"), ("-", "b"), ("a", "--")):
            with self.subTest(args=args):
                result = invoke(WRAPPER, *args, env=self.env)
                self.assertEqual(result.returncode, 2, result.stderr)
                self.assertIn("Usage:", result.stderr)
                self.assertEqual(result.stdout, "")
                self.assertFalse(self.cwd_log.exists())

    def test_contract_runner_forwards_unittest_options_under_cdpath(self):
        result = invoke(RUNNER, "-v", "WrapperTests", env=self.env)
        self.assertEqual(result.returncode, 37, result.stderr)
        self.assertEqual(result.stdout.split("\0"), ["-B", str(Path(__file__).resolve()), "-v", "WrapperTests", ""])


class ValidatorTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        workspace = tempfile.TemporaryDirectory()
        cls.addClassCleanup(workspace.cleanup)
        root = Path(workspace.name).resolve()
        packages = root / "empty-feed"
        packages.mkdir()
        output = root / "out"
        build = subprocess.run(
            ["dotnet", "build", str(PROJECT), "-c", "Release", "-m:4", "-warnaserror",
             "--artifacts-path", str(root / "artifacts"), "--output", str(output),
             "-p:RuntimeIdentifier=", "-p:RuntimeIdentifiers=",
             f"-p:RestoreSources={packages}", "-p:NuGetAudit=false"],
            cwd=ROOT, env=dict(os.environ, MSBUILDDISABLENODEREUSE="1"),
            stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, timeout=180,
        )
        if build.returncode:
            raise RuntimeError(build.stdout)
        cls.dll = output / PROJECT.with_suffix(".dll").name
        apphost = output / PROJECT.stem
        cls.command = [apphost] if apphost.exists() else ["dotnet", cls.dll]

    def setUp(self):
        workspace = tempfile.TemporaryDirectory()
        self.addCleanup(workspace.cleanup)
        self.root = Path(workspace.name).resolve()
        self.summary = self.root / SUMMARY
        self.manifest = self.root / MANIFEST

    def run_validator(self, *args):
        return invoke(*self.command, *args, cwd=self.root)

    def assert_refusal(self, result, code, diagnostic):
        self.assertEqual(result.returncode, code, result.stderr)
        payload = result.stderr
        if code == 1:
            prefix = "Issue #246 baseline validation failed: "
            self.assertTrue(payload.startswith(prefix), payload)
            payload = payload.removeprefix(prefix)
        self.assertIn(diagnostic.lower(), payload.lower())
        self.assertNotIn("Unhandled exception", result.stderr)
        self.assertEqual(result.stdout, "")

    def test_binary_usage(self):
        for args in ((), ("one",), ("a", "b", "c"), ("", "b"), ("a", ""),
                     ("--project", "b"), ("a", "--")):
            with self.subTest(args=args):
                self.assert_refusal(self.run_validator(*args), 2, "usage:")

    def test_managed_assembly_entry_point_runs(self):
        self.assert_refusal(invoke("dotnet", self.dll, cwd=self.root), 2, "usage:")

    def test_missing_inputs_and_directories(self):
        for path in (self.summary, self.manifest):
            with self.subTest(path=path.name):
                other = self.manifest if path == self.summary else self.summary
                other.write_text("{}", encoding="utf-8")
                self.assert_refusal(self.run_validator(self.summary, self.manifest), 2, path.name)
                path.mkdir()
                self.assert_refusal(self.run_validator(self.summary, self.manifest), 2, path.name)
                path.rmdir()
                other.unlink()

    def check_bundle(self, diagnostic):
        result = self.run_validator(self.summary, self.manifest)
        self.assertNotIn("Reviewed baseline mismatch", result.stderr)
        self.assertNotIn(REVIEWED_SUMMARY, result.stderr)
        self.assert_refusal(result, 1, diagnostic)

    def test_complete_synthetic_bundle_stops_at_reviewed_summary_digest(self):
        make_bundle(self.root)
        # All membership, length, hash and provenance checks precede this last gate.
        # The historical summary is not distributed with the repository.
        self.assert_refusal(self.run_validator(self.summary, self.manifest), 1, REVIEWED_SUMMARY)
        manifest = read_json(self.manifest)
        manifest["Files"].reverse()
        for record in manifest["Files"]:
            record["Sha256"] = record["Sha256"].lower()
        write_json(self.manifest, manifest)
        self.assert_refusal(self.run_validator(self.summary, self.manifest), 1, REVIEWED_SUMMARY)

    def test_summary_schema_phase_and_identity_pins(self):
        make_bundle(self.root)
        original = read_json(self.summary)
        for key, value, diagnostic in (
            ("Schema", original["Schema"].upper(), "Schema"),
            ("Issue", 247, "Baseline Issue must equal 246"),
            ("Phase", "BASELINE", "Phase"),
            ("SourceHead", "0" * 40, "Baseline SourceHead mismatch"),
            ("ProductionRevision", "0" * 40, "Baseline ProductionRevision mismatch"),
            ("HarnessSha256", "0" * 64, "Baseline HarnessSha256 mismatch"),
            ("EnvironmentFingerprintSha256", "0" * 64, "Baseline EnvironmentFingerprintSha256 mismatch"),
            ("WorkloadSha256", None, "Missing or invalid baseline property 'WorkloadSha256'"),
            ("WorkloadSha256", "0" * 64, "Baseline WorkloadSha256 mismatch"),
        ):
            with self.subTest(key=key, value=value):
                write_json(self.summary, dict(original, **{key: value}))
                refresh_outer_record(self.root, self.summary)
                self.check_bundle(diagnostic)

    def test_trial_count_is_exact_integer_five(self):
        make_bundle(self.root)
        original = read_json(self.summary)
        for count in (0, -1, 4, 6, 2**64, 5.5, None, "5", "Infinity", True):
            with self.subTest(count=count):
                write_json(self.summary, dict(original, TrialCount=count))
                self.check_bundle("TrialCount")
        del original["TrialCount"]
        write_json(self.summary, original)
        self.check_bundle("TrialCount")

    def test_empty_malformed_duplicate_and_non_object_json(self):
        make_bundle(self.root)
        for path in (self.summary, self.manifest):
            original = path.read_bytes()
            for invalid in (b"", b"{", b'null', b'[]', b'{"a":1,"a":2}', b'{"n":NaN}',
                            b'{"n":Infinity}', b'{"n":-Infinity}', b'{"v":"\xff"}'):
                with self.subTest(path=path.name, invalid=invalid):
                    path.write_bytes(invalid)
                    self.check_bundle(path.name)
            path.write_bytes(original)

    def test_manifest_schema_source_and_files_shape(self):
        make_bundle(self.root)
        original = read_json(self.manifest)
        for key, value, diagnostic in (("Schema", original["Schema"].upper(), "Schema"), ("Source", None, "Source"),
                                       ("Source", {"Head": "a" * 40}, "Head"), ("Files", {}, "Files"),
                                       ("Files", None, "Files"), ("Source", dict(original["Source"], Trial=6), "Trial"),
                                       ("Source", dict(original["Source"], Dirty=True), "Source")):
            with self.subTest(key=key, value=value):
                write_json(self.manifest, dict(original, **{key: value}))
                self.check_bundle(diagnostic)
        for key in ("Schema", "Source", "Files"):
            with self.subTest(missing=key):
                write_json(self.manifest, {name: value for name, value in original.items() if name != key})
                self.check_bundle(key)
        write_json(self.manifest, dict(original, Fiels=[]))
        self.check_bundle("Fiels")

    def test_exact_distinct_manifest_members_and_no_traversal(self):
        make_bundle(self.root)
        original = read_json(self.manifest)
        records = original["Files"]
        for name in ("trial-0/manifest.json", "trial-6/manifest.json", "trial-01/manifest.json",
                     "TRIAL-1/manifest.json", "../outside", str(self.summary), "./" + SUMMARY,
                     "trial-1/../" + SUMMARY, "trial-1\\manifest.json", ""):
            with self.subTest(name=name):
                changed = [dict(records[0], Name=name), *records[1:]]
                write_json(self.manifest, dict(original, Files=changed))
                self.check_bundle("member")
        for changed in (records[:-1], records + [records[-1]], records[1:] + [records[1]],
                        records + [dict(records[0], Name="extra.json")]):
            with self.subTest(names=[item["Name"] for item in changed]):
                write_json(self.manifest, dict(original, Files=changed))
                self.check_bundle("member")

    def test_file_record_fields_lengths_and_hashes(self):
        make_bundle(self.root)
        original = read_json(self.manifest)
        record = original["Files"][0]
        cases = [(field, dict(record, **{field: value})) for field, value in (
            ("Name", None), ("Sha256", None), ("Sha256", 42), ("Sha256", "0" * 64),
            ("Sha256", "zz"), ("ByteLength", 0), ("ByteLength", -1),
            ("ByteLength", 2**63), ("ByteLength", 1.25), ("ByteLength", "1"),
            ("ByteLength", "NaN"), ("ByteLength", None), ("Extra", "unexpected"))]
        cases.extend((key, {k: v for k, v in record.items() if k != key}) for key in record)
        for field, changed in cases:
            with self.subTest(field=field, record=changed):
                write_json(self.manifest, dict(original, Files=[changed, *original["Files"][1:]]))
                self.check_bundle(field)

    def test_duplicate_property_cannot_shadow_the_reviewed_value(self):
        make_bundle(self.root)
        original = self.manifest.read_text(encoding="utf-8")
        for key in ("Schema", "Head", "ByteLength", "Sha256", "Name"):
            with self.subTest(key=key):
                self.manifest.write_text(original.replace(f'"{key}":', f'"{key}": null, "{key}":', 1),
                                         encoding="utf-8")
                self.check_bundle(self.manifest.name)

    def test_summary_must_be_the_named_local_member(self):
        make_bundle(self.root)
        copy = self.root / "elsewhere" / SUMMARY
        copy.parent.mkdir()
        copy.write_bytes(self.summary.read_bytes())
        alias_member = self.root / "trial-1/manifest.json"
        alias_member.write_bytes(self.summary.read_bytes())
        for path in (copy, alias_member):
            with self.subTest(path=path):
                self.assert_refusal(self.run_validator(path, self.manifest), 1, SUMMARY)

    def test_missing_empty_directory_and_tampered_trial_files(self):
        make_bundle(self.root)
        path = self.root / "trial-2" / EVIDENCE
        original = path.read_bytes()
        path.unlink()
        self.check_bundle(path.name)
        path.mkdir()
        self.check_bundle(path.name)
        path.rmdir()
        for value in (b"", original[:-1], b"X" + original[1:]):
            with self.subTest(length=len(value)):
                path.write_bytes(value)
                self.check_bundle(path.name)
        # Change only the first property's indentation to exercise the digest check alone.
        reindented = original.replace(b"{\n  ", b"{\n\t ", 1)
        self.assertNotEqual(reindented, original)
        self.assertEqual(len(reindented), len(original))
        self.assertEqual(json.loads(reindented), json.loads(original))
        path.write_bytes(reindented)
        self.check_bundle(f"Sha256 mismatch for trial-2/{EVIDENCE}")

    def test_links_at_inputs_trial_members_and_ancestors(self):
        bundle = self.root / "bundle"
        bundle.mkdir()
        make_bundle(bundle)
        summary, manifest = bundle / SUMMARY, bundle / MANIFEST
        for path in (summary, manifest, bundle / "trial-2" / EVIDENCE,
                     bundle / "trial-3/manifest.json", bundle / "trial-4"):
            with self.subTest(path=path):
                outside = self.root / "outside"
                path.rename(outside)
                path.symlink_to(outside, target_is_directory=outside.is_dir())
                try:
                    self.assert_refusal(self.run_validator(summary, manifest), 1, "link")
                finally:
                    path.unlink()
                    outside.rename(path)
        alias = self.root / "alias"
        alias.symlink_to(bundle, target_is_directory=True)
        self.assert_refusal(self.run_validator(alias / SUMMARY, alias / MANIFEST), 1, "link")

    def test_rehashed_trial_manifest_must_describe_its_sibling(self):
        make_bundle(self.root)
        path = self.root / "trial-2/manifest.json"
        original = read_json(path)
        record = original["Files"][0]
        for key, value, diagnostic in (
            ("Schema", "other-manifest", "Schema"), ("Source", {"Head": SOURCE_HEAD}, "Source"),
            ("Files", [], "member"), ("Files", [record, record], "member"),
            ("Files", [dict(record, Name="../trial-1/" + EVIDENCE)], "member"),
            ("Files", [dict(record, Sha256="0" * 64)], "Sha256"),
            ("Files", [dict(record, ByteLength=record["ByteLength"] + 1)], "ByteLength")
        ):
            with self.subTest(key=key, value=value):
                write_json(path, dict(original, **{key: value}))
                refresh_outer_record(self.root, path)
                self.check_bundle(diagnostic)

    def test_trial_identity_and_workload_after_both_manifests_are_rehashed(self):
        make_bundle(self.root)
        trial_dir = self.root / "trial-3"
        path, receipt = trial_dir / EVIDENCE, trial_dir / "manifest.json"
        original, original_receipt = read_json(path), read_json(receipt)
        for key, value, diagnostic in (
            ("Schema", "wrong", "Schema"), ("Phase", "after", "Phase"),
            ("Issue", 247, "Baseline Issue must equal 246"),
            ("ProductionRevision", SOURCE_HEAD, "ProductionRevision"),
            ("HarnessSha256", "F" * 64, "HarnessSha256"),
            ("Environment", {"EnvironmentFingerprintSha256": "0" * 64}, "EnvironmentFingerprintSha256"),
            ("Environment", dict(FIXTURE_ENVIRONMENT, CpuModel="different CPU"), "EnvironmentFingerprintSha256"),
            ("Environment", dict(FIXTURE_ENVIRONMENT, TotalMemoryBytes=1025), "TotalMemoryBytes"),
            ("Environment", dict(FIXTURE_ENVIRONMENT, ServerGc="False"), "ServerGc"),
            ("Workload", dict(WORKLOAD_DESCRIPTION, PayloadBytes=-1), "Workload"),
            ("Source", dict(original["Source"], Trial=2, RunId="trial-2"), "Source.Trial must match"),
            ("Source", dict(original["Source"], Trial=2), "Source.Trial must match"),
            ("Source", dict(original["Source"], Trial=2**65), "Baseline property 'Trial' must be an Int64 integer"),
            ("Source", dict(original["Source"], Head=PRODUCTION), "Head"),
            ("Source", dict(original["Source"], RequestedRevision=" "), "RequestedRevision"),
            ("Source", dict(original["Source"], Dirty=True), "Dirty"),
            ("Source", dict(original["Source"], RunId="trial-1"), "RunId"),
            ("Source", dict(original["Source"], Claimability="development"), "Claimability"),
            ("Correctness", dict(original["Correctness"], FinalObjectState="present"), "FinalObjectState"),
        ):
            with self.subTest(key=key, value=value):
                write_json(path, dict(original, **{key: value}))
                write_json(receipt, dict(original_receipt, Source=value if key == "Source" else original["Source"],
                                         Files=[file_record(path, trial_dir)]))
                refresh_outer_record(self.root, path)
                refresh_outer_record(self.root, receipt)
                self.check_bundle(diagnostic)

    def test_rehashed_measurements_must_match_the_published_trial(self):
        make_bundle(self.root)
        trial_dir = self.root / "trial-4"
        path, receipt = trial_dir / EVIDENCE, trial_dir / "manifest.json"
        original = path.read_bytes()
        cases = (
            ("Performance", (0, "Resources", "AllocatedBytes"), -1, "AllocatedBytes"),
            ("Performance", (0, "Resources", "WorkingSetEndBytes"), 99, "WorkingSetEndMinusStartBytes"),
            ("Performance", (0, "Samples", 0, "DurationMilliseconds"), "Infinity", "DurationMilliseconds"),
            ("Performance", (0, "Protocol", "ObjectStore", "UnknownResponseEntityLengths"), 2**63, "UnknownResponseEntityLengths"),
            ("Performance", (0, "Protocol", "ObjectStore", "Deletes"), 29, "'Deletes'"),
            ("Performance", (0, "Concurrency"), 4, "Concurrency"),
            ("Performance", (0, "OperationsPerSecond"), 1.5, "OperationsPerSecond"),
            ("Performance", (0, "Samples"), [], "Samples"),
            ("DelayedDelete", (0, "BlockedWriters", 0, "TimedOut"), True, "TimedOut"),
            ("DelayedDelete", (0, "BlockedWriters", 0, "SqlObservation", "BlockerIsAttributedRetentionSession"),
             False, "an attributed retention session"),
            ("DelayedDelete", (0, "BlockedWriters", 0, "Ordinal"), 1, "Ordinal"),
            ("DelayedDelete", (0, "Operations", 0, "Outcome"), "Held", "Outcome"),
            ("DelayedDelete", (0, "Sql", "PeakBlockedRequests"), 0, "PeakBlockedRequests"),
            ("DelayedDelete", (0, "Protocol", "ObjectStore", "Deletes"), 7, "'Deletes'"),
            ("DelayedDelete", (0, "Protocol", "SqlTransactions", "CommittedDurationMilliseconds"), [], "CommittedDurationMilliseconds"),
        )
        for group, keys, value, diagnostic in cases:
            with self.subTest(group=group, keys=keys):
                report = json.loads(original)
                current = report[group]
                for key in keys[:-1]:
                    current = current[key]
                current[keys[-1]] = value
                write_json(path, report)
                manifest = read_json(receipt)
                manifest["Files"] = [file_record(path, trial_dir)]
                write_json(receipt, manifest)
                refresh_outer_record(self.root, path)
                refresh_outer_record(self.root, receipt)
                self.check_bundle(diagnostic)

    def test_every_summary_trial_field_must_match_raw_evidence(self):
        make_bundle(self.root)
        original = self.summary.read_bytes()
        summary = json.loads(original)
        for group, setting in (("Performance", "Concurrency"), ("DelayedDelete", "DelayMilliseconds")):
            for scenario_index, scenario in enumerate(summary[group]):
                for trial_index, row in enumerate(scenario["Trials"]):
                    for key, value in row.items():
                        with self.subTest(group=group, setting=scenario[setting], trial=row["Trial"], field=key):
                            changed = json.loads(original)
                            changed[group][scenario_index]["Trials"][trial_index][key] = value + 1
                            write_json(self.summary, changed)
                            refresh_outer_record(self.root, self.summary)
                            self.check_bundle("Trial=" if key == "Trial" else f"'{key}'")

    def test_duplicate_missing_or_nonfinite_summary_measurements(self):
        make_bundle(self.root)
        original = self.summary.read_bytes()
        for group, key, value, diagnostic in (("Performance", "Trial", 2, "Trial"),
                                              ("DelayedDelete", "Trial", 0, "Trial"),
                                              ("Performance", "P95Milliseconds", "NaN", "P95Milliseconds"),
                                              ("Performance", "P95Milliseconds", "overflow", "P95Milliseconds")):
            with self.subTest(group=group, value=value):
                summary = json.loads(original)
                summary[group][0]["Trials"][0][key] = value
                write_json(self.summary, summary)
                if value == "overflow":
                    self.summary.write_bytes(self.summary.read_bytes().replace(b'"overflow"', b"1e999"))
                refresh_outer_record(self.root, self.summary)
                self.check_bundle(diagnostic)

    def test_malformed_trial_json_with_matching_outer_hashes(self):
        make_bundle(self.root)
        for name in ("trial-1/manifest.json", "trial-1/" + EVIDENCE):
            path = self.root / name
            original = path.read_bytes()
            path.write_bytes(b"{bad json")
            refresh_outer_record(self.root, path)
            self.check_bundle(path.name)
            path.write_bytes(original)
            refresh_outer_record(self.root, path)


if __name__ == "__main__":
    unittest.main()
