"""Offline contracts for the package-audit wrapper and the compiled auditor."""

from datetime import datetime, timedelta, timezone
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import time
import unittest
from zoneinfo import ZoneInfo


REPO = Path(__file__).resolve().parents[2]
WRAPPER = Path("scripts/package:audit")
PROJECT = Path("scripts/package-audit/HVO.SkyMonitor.PackageAudit.csproj")
ALLOWLIST = PROJECT.with_name("allowlist.json")
SOURCE_PROJECT = "src/Sample App/App.csproj"
TEST_PROJECT = "tests/Sample.Tests/Sample.Tests.csproj"
MISSING = object()

DOTNET_STUB = r"""#!/usr/bin/env python3
import json
import os
from pathlib import Path
import sys
import time

args = sys.argv[1:]
run = os.environ['AUDIT_RUN']
failure = os.environ['AUDIT_FAIL']
with open(os.environ['AUDIT_CALLS'], 'a', encoding='utf-8') as calls:
    print(json.dumps({'cwd': os.getcwd(), 'args': args}), file=calls)

if args[:2] == ['package', 'list']:
    report = 'vulnerable' if '--vulnerable' in args else 'deprecated'
    if report == 'deprecated' and os.environ['AUDIT_PAUSE']:
        barrier = Path(os.environ['AUDIT_PAUSE'])
        (barrier / 'ready').touch()
        deadline = time.monotonic() + 15
        while not (barrier / 'resume').exists():
            if time.monotonic() >= deadline:
                sys.exit('Timed out waiting to finish the first report pair')
            time.sleep(0.01)
    if failure == report:
        print('{"projects": [')
        sys.exit({'vulnerable': 41, 'deprecated': 42}[report])
    print(json.dumps({'version': 1, 'projects': [], 'report': report, 'run': run}))
elif args[:1] == ['run']:
    for report, filename in zip(('vulnerable', 'deprecated'), args[-3:-1]):
        data = json.loads(Path(filename).read_text(encoding='utf-8'))
        if (data['report'], data['run']) != (report, run):
            sys.exit('Audit received reports from different runs')
    if failure == 'audit':
        print('stub audit failed', file=sys.stderr)
        sys.exit(43)
    print('stub audit passed')
else:
    sys.exit(f'Unexpected dotnet arguments: {args!r}')
"""


class WrapperTests(unittest.TestCase):
    def setUp(self):
        workspace = tempfile.TemporaryDirectory(prefix="pa-wrapper-")
        self.addCleanup(workspace.cleanup)
        self.root = Path(workspace.name).resolve()
        self.repo = self.root / "isolated repo"
        self.wrapper = self.repo / WRAPPER
        self.wrapper.parent.mkdir(parents=True)
        shutil.copy2(REPO / WRAPPER, self.wrapper)
        self.caller = self.root / "caller"
        self.caller.mkdir()
        self.bin = self.root / "bin"
        self.bin.mkdir()
        dotnet = self.bin / "dotnet"
        dotnet.write_text(DOTNET_STUB, encoding="utf-8")
        dotnet.chmod(0o755)
        self.calls = self.root / "calls.jsonl"
        self.env = dict(os.environ, PATH=f"{self.bin}{os.pathsep}{os.environ['PATH']}",
                        CDPATH="", AUDIT_CALLS=str(self.calls), AUDIT_RUN="default",
                        AUDIT_FAIL="", AUDIT_PAUSE="")

    def command(self, *args, script=None):
        return [str(script or self.wrapper), *map(str, args)]

    def run_wrapper(self, *args, cwd=None, script=None, **env):
        return subprocess.run(self.command(*args, script=script), cwd=cwd or self.caller,
                              env=self.env | env, capture_output=True, text=True, timeout=20)

    def invocations(self):
        return [json.loads(line) for line in self.calls.read_text(encoding="utf-8").splitlines()]

    def assert_reports(self, output, run="default"):
        self.assertEqual(sorted(path.name for path in output.iterdir()),
                         ["deprecated.json", "vulnerable.json"])
        for kind in ("deprecated", "vulnerable"):
            with self.subTest(report=kind):
                report = json.loads((output / f"{kind}.json").read_text(encoding="utf-8"))
                self.assertEqual((report["report"], report["run"]), (kind, run))

    def assert_commands(self, output):
        vulnerable, deprecated, audit = self.invocations()
        for call, kind in ((vulnerable, "vulnerable"), (deprecated, "deprecated")):
            self.assertEqual(call["args"], [
                "package", "list", "--project", str(self.repo / "HVO.SkyMonitor.v9.slnx"),
                f"--{kind}", "--include-transitive", "--format", "json", "--output-version", "1", "--no-restore",
            ])
        for call in (vulnerable, deprecated, audit):
            self.assertEqual(call["cwd"], str(self.repo))
        self.assertEqual(audit["args"][:6],
                         ["run", "--project", str(self.repo / PROJECT), "--configuration", "Release", "--"])
        vulnerable_input, deprecated_input, allowlist = map(Path, audit["args"][6:])
        self.assertEqual(vulnerable_input.name, "vulnerable.json")
        self.assertEqual(deprecated_input.name, "deprecated.json")
        self.assertEqual(vulnerable_input.parent, deprecated_input.parent)
        self.assertEqual(vulnerable_input.parent.parent, output)
        self.assertEqual(allowlist, self.repo / ALLOWLIST)

    def test_default_output_and_pinned_sdk_working_directory(self):
        result = self.run_wrapper()
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(result.stdout, "stub audit passed\n")
        output = self.repo / "TestResults/package-audit"
        self.assert_reports(output)
        self.assert_commands(output)

    def test_custom_output_accepts_absolute_and_caller_relative_paths(self):
        for argument in ("-relative results [1]", self.root / "absolute results"):
            with self.subTest(argument=argument):
                self.calls.unlink(missing_ok=True)
                result = self.run_wrapper(argument)
                self.assertEqual(result.returncode, 0, result.stderr)
                output = self.caller / argument
                self.assert_reports(output)
                self.assert_commands(output)

    def test_empty_argument_uses_default_output(self):
        result = self.run_wrapper("")
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assert_reports(self.repo / "TestResults/package-audit")

    def test_excess_arguments_fail_before_running_dotnet(self):
        output = self.root / "unused"
        result = self.run_wrapper(output, "unexpected")
        self.assertEqual(result.returncode, 2, result.stderr)
        self.assertIn("Usage:", result.stderr)
        self.assertFalse(self.calls.exists())
        self.assertFalse(output.exists())

    def test_cdpath_does_not_change_the_checkout(self):
        decoy = self.root / "decoy"
        (decoy / "scripts").mkdir(parents=True)
        output = self.root / "reports"
        result = self.run_wrapper(output, cwd=self.repo, script=WRAPPER, CDPATH=str(decoy))
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assert_reports(output)
        self.assert_commands(output)

    def test_invocation_through_symlink_uses_the_real_checkout(self):
        alias = self.caller / "audit shortcut"
        alias.symlink_to(self.wrapper)
        output = self.root / "reports"
        result = self.run_wrapper(output, script=alias)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assert_commands(output)

    def test_collector_failures_propagate_without_publishing_partial_reports(self):
        for stage, status, count in (("vulnerable", 41, 1), ("deprecated", 42, 2)):
            for existing in (False, True):
                with self.subTest(stage=stage, existing=existing):
                    self.calls.unlink(missing_ok=True)
                    output = self.root / f"{stage}-{existing}"
                    previous = {}
                    if existing:
                        output.mkdir()
                        previous = {"vulnerable.json": "old vulnerable\n", "deprecated.json": "old deprecated\n"}
                        for name, content in previous.items():
                            (output / name).write_text(content, encoding="utf-8")
                    result = self.run_wrapper(output, AUDIT_FAIL=stage)
                    self.assertEqual(result.returncode, status, result.stderr)
                    self.assertIn(f"{stage} report (exit {status})", result.stderr)
                    self.assertEqual(result.stdout, "")
                    self.assertEqual(len(self.invocations()), count)
                    self.assertEqual({p.name: p.read_text(encoding="utf-8") for p in output.iterdir()}, previous)

    def test_auditor_failure_propagates_and_keeps_both_reports(self):
        output = self.root / "reports"
        result = self.run_wrapper(output, AUDIT_FAIL="audit")
        self.assertEqual(result.returncode, 43, result.stderr)
        self.assertIn("stub audit failed", result.stderr)
        self.assertEqual(result.stdout, "")
        self.assert_reports(output)

    def test_report_publication_replaces_symlinks_without_touching_targets(self):
        file_target = self.root / "existing"
        file_target.write_text("keep this", encoding="utf-8")
        directory_target = self.root / "existing directory"
        directory_target.mkdir()
        for target in (file_target, directory_target):
            with self.subTest(target=target):
                output = self.root / f"reports-{target.name}"
                output.mkdir()
                for report_name in ("vulnerable.json", "deprecated.json"):
                    (output / report_name).symlink_to(target)
                result = self.run_wrapper(output)
                self.assertEqual(result.returncode, 0, result.stderr)
                self.assertEqual(file_target.read_text(encoding="utf-8"), "keep this")
                self.assertEqual(list(directory_target.iterdir()), [])
                self.assertFalse(any(path.is_symlink() for path in output.iterdir()))
                self.assert_reports(output)

    def test_blocked_destination_preserves_the_previous_report_and_suppresses_success(self):
        output = self.root / "reports"
        (output / "deprecated.json").mkdir(parents=True)
        (output / "vulnerable.json").write_text("previous report", encoding="utf-8")
        result = self.run_wrapper(output)
        self.assertEqual(result.returncode, 1, result.stderr)
        self.assertIn("report destination is a directory", result.stderr)
        self.assertIn("deprecated.json", result.stderr)
        self.assertEqual(result.stdout, "")
        self.assertEqual((output / "vulnerable.json").read_text(encoding="utf-8"), "previous report")
        self.assertEqual(sorted(path.name for path in output.iterdir()), ["deprecated.json", "vulnerable.json"])

    def test_overlapping_runs_read_their_own_report_pairs(self):
        output = self.root / "reports"
        with subprocess.Popen(self.command(output), cwd=self.caller, stdout=subprocess.PIPE,
                              stderr=subprocess.PIPE, text=True,
                              env=self.env | {"AUDIT_PAUSE": str(self.root), "AUDIT_RUN": "first"}) as first:
            try:
                deadline = time.monotonic() + 10
                while not (self.root / "ready").exists():
                    self.assertIsNone(first.poll(), "first audit exited before the pause")
                    self.assertLess(time.monotonic(), deadline, "first audit did not reach the pause")
                    time.sleep(0.01)
                second = self.run_wrapper(output, AUDIT_RUN="second")
                self.assertEqual(second.returncode, 0, second.stderr)
            finally:
                (self.root / "resume").touch()
                stdout, stderr = first.communicate(timeout=20)
        self.assertEqual(first.returncode, 0, stderr)
        self.assertEqual(stdout, "stub audit passed\n")
        self.assert_reports(output, run="first")

    def test_publication_holds_the_output_directory_lock(self):
        # Observe the lock from the rename boundary, without timing a race between writers.
        mv = self.bin / "mv"
        mv.write_text("#!" + sys.executable + "\n" + """
import fcntl
import os
from pathlib import Path
import sys

source, directory = map(Path, sys.argv[-2:])
fd = os.open(directory, os.O_RDONLY)
try:
    fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
except BlockingIOError:
    os.close(fd)
else:
    sys.exit('No writer lock while publishing package reports')
with open(os.environ['AUDIT_RENAMES'], 'a', encoding='utf-8') as log:
    print(source.name, file=log)
os.execv(os.environ['AUDIT_MV'], sys.argv)
""", encoding="utf-8")
        mv.chmod(0o755)
        output = self.root / "reports"
        output.mkdir()
        for report_name in ("vulnerable.json", "deprecated.json"):
            (output / report_name).write_text("previous report", encoding="utf-8")
        renames = self.root / "renames"
        result = self.run_wrapper(output, AUDIT_MV=shutil.which("mv"), AUDIT_RENAMES=str(renames))
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assert_reports(output)
        self.assertTrue(renames.exists(), "published reports bypassed the locked rename")
        self.assertCountEqual(renames.read_text(encoding="utf-8").splitlines(), ["vulnerable.json", "deprecated.json"])


def report(*projects):
    return {"version": 1, "parameters": "--include-transitive --format json --output-version 1",
            "sources": ["https://example.invalid/nuget"], "projects": list(projects)}


def package_report(package, kind="topLevelPackages", path=SOURCE_PROJECT, framework="net10.0"):
    return report({"path": path, "frameworks": [{"framework": framework, kind: [package]}]})


def deprecation():
    return {"id": "Legacy.Lib", "requestedVersion": "2.4.6", "resolvedVersion": "2.4.6",
            "deprecationReasons": ["Legacy", "CriticalBugs"],
            "alternativePackage": {"id": "Replacement.Lib", "versionRange": ">= 3.0.0"}}


def advisory(severity):
    return {"severity": severity, "advisoryurl": f"https://example.invalid/advisory/{severity.lower()}"}


def utc_today():
    return datetime.now(timezone.utc).date()


def exception(**fields):
    return {"id": "Legacy.Lib", "version": "2.4.6", "framework": "net10.0", "dependencyType": "TopLevel",
            "projects": [SOURCE_PROJECT], "deprecationReasons": ["CriticalBugs", "Legacy"],
            "alternativePackage": "Replacement.Lib|>= 3.0.0", "reason": "Reviewed fixture exception.",
            "expiresOn": (utc_today() + timedelta(days=30)).isoformat()} | fields


class AuditorTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        workspace = tempfile.TemporaryDirectory(prefix="pa-build-")
        cls.addClassCleanup(workspace.cleanup)
        root = Path(workspace.name).resolve()
        feed = root / "empty-feed"
        feed.mkdir()
        # Build for the SDK host so the repository's publish RIDs do not pull extra runtime packs.
        env = dict(os.environ, MSBUILDDISABLENODEREUSE="1", DOTNET_CLI_TELEMETRY_OPTOUT="1",
                   DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE="true")
        result = subprocess.run([
            "dotnet", "build", str(PROJECT),
            "-c", "Release", "--output", str(root / "out"), "--artifacts-path", str(root / "artifacts"),
            "--source", str(feed), f"-p:RestorePackagesPath={root / 'packages'}", "-p:NuGetAudit=false",
            "-p:RuntimeIdentifier=", "-p:RuntimeIdentifiers=", "-p:UseAppHost=true",
            "--disable-build-servers", "-warnaserror",
        ], cwd=REPO, env=env, capture_output=True, text=True, timeout=300)
        if result.returncode != 0:
            raise RuntimeError(f"Offline Release build failed ({result.returncode}):\n{result.stdout}{result.stderr}")
        cls.binary = root / "out" / PROJECT.stem

    def setUp(self):
        workspace = tempfile.TemporaryDirectory(prefix="pa-inputs-")
        self.addCleanup(workspace.cleanup)
        self.root = Path(workspace.name).resolve()

    def execute(self, args, **env):
        return subprocess.run([self.binary, *args], cwd=self.root, env=os.environ | env,
                              capture_output=True, text=True, timeout=15)

    def audit(self, vulnerable=None, deprecated=None, allowlist=None, *, allowlist_path=None, **env):
        inputs = {"vulnerable": report() if vulnerable is None else vulnerable,
                  "deprecated": report() if deprecated is None else deprecated,
                  "allowlist": [] if allowlist is None else allowlist}
        paths = []
        for name, value in inputs.items():
            path = self.root / f"{name}.json"
            if name == "allowlist" and allowlist_path is not None:
                path = allowlist_path
            elif value is MISSING:
                path.unlink(missing_ok=True)
            elif isinstance(value, bytes):
                path.write_bytes(value)
            else:
                path.write_text(json.dumps(value), encoding="utf-8")
            paths.append(path)
        return self.execute(paths, **env)

    def assert_outcome(self, result, status, *diagnostics):
        self.assertEqual(result.returncode, status, f"{result.stdout}\n{result.stderr}")
        if status == 0:
            self.assertIn("Package audit passed:", result.stdout)
            self.assertEqual(result.stderr, "")
        else:
            self.assertEqual(result.stdout, "")
            self.assertNotIn("Unhandled exception", result.stderr)
        for diagnostic in diagnostics:
            self.assertIn(diagnostic, result.stderr)

    def assert_invalid(self, result, input_name, *diagnostics):
        self.assert_outcome(result, 2, "Package audit failed:", f"{input_name}.json", *diagnostics)

    def test_clean_reports_allow_nugets_empty_and_omitted_sections(self):
        clean = report({"path": SOURCE_PROJECT}, {"path": TEST_PROJECT, "frameworks": [
            {"framework": "net10.0", "topLevelPackages": [], "transitivePackages": []},
            {"framework": "net9.0"},
        ]}) | {"problems": []}
        result = self.audit(vulnerable=clean, deprecated={"projects": []})
        self.assert_outcome(result, 0)
        self.assertIn("0 exact deprecated package occurrences reviewed", result.stdout)

    def test_checked_in_allowlist_parses_with_the_real_auditor(self):
        result = self.audit(allowlist_path=REPO / ALLOWLIST)
        if result.returncode == 1:
            # An active exception can be stale against these empty offline reports.
            self.assert_outcome(result, 1, "Package audit failed:", "stale allowlist entry")
            for line in result.stderr.splitlines()[1:]:
                self.assertTrue(line.startswith("- stale allowlist entry "), line)
        else:
            self.assert_outcome(result, 0)

    def test_vulnerabilities_block_at_every_severity_even_with_a_matching_deprecation_exception(self):
        direct = {"id": "Legacy.Lib", "requestedVersion": "2.4.6", "resolvedVersion": "2.4.6",
                  "vulnerabilities": [advisory("Low"), advisory("Moderate")]}
        transitive = {"id": "Vulnerable.Transitive", "resolvedVersion": "1.0.0",
                      "vulnerabilities": [advisory("High"), advisory("Critical")]}
        vulnerable = report({"path": SOURCE_PROJECT, "frameworks": [
            {"framework": "net10.0", "topLevelPackages": [direct]},
            {"framework": "net9.0", "topLevelPackages": [direct]},
        ]}, {"path": TEST_PROJECT, "frameworks": [{"framework": "net10.0", "transitivePackages": [transitive]}]})
        result = self.audit(vulnerable=vulnerable, deprecated=package_report(deprecation()), allowlist=[exception()])
        self.assert_outcome(result, 1, "TopLevel package Legacy.Lib", "Transitive package Vulnerable.Transitive",
                            f"{SOURCE_PROJECT} (net10.0)", f"{SOURCE_PROJECT} (net9.0)", TEST_PROJECT)
        for severity in ("Low", "Moderate", "High", "Critical"):
            self.assertIn(f"{severity} ({advisory(severity)['advisoryurl']})", result.stderr)

    def test_deprecation_matching_covers_projects_dependency_types_reasons_and_replacements(self):
        direct = package_report(deprecation(), path=r"C:\checkout\src\Sample App\App.csproj")
        transitive = {"id": "Legacy.Transitive", "resolvedVersion": "1.2.3", "deprecationReasons": ["Other"]}
        # A checkout directory named src must not take precedence over the project tree.
        direct["projects"] += package_report(transitive, "transitivePackages", f"/home/src/checkout/{TEST_PROJECT}")["projects"]
        unreviewed = self.audit(deprecated=direct)
        self.assert_outcome(unreviewed, 1, f"deprecated TopLevel package Legacy.Lib 2.4.6 in {SOURCE_PROJECT}",
                            f"deprecated Transitive package Legacy.Transitive 1.2.3 in {TEST_PROJECT}",
                            "CriticalBugs, Legacy", "alternative: Replacement.Lib|>= 3.0.0", "Other")
        explicit_null = exception(id="legacy.transitive", version="1.2.3", projects=[TEST_PROJECT],
                                  dependencyType="Transitive", deprecationReasons=["Other"], alternativePackage=None)
        omitted = dict(explicit_null)
        del omitted["alternativePackage"]
        for without_alternative in (explicit_null, omitted):
            with self.subTest(entry=without_alternative):
                result = self.audit(deprecated=direct, allowlist=[exception(id="legacy.lib"), without_alternative])
                self.assert_outcome(result, 0)
                self.assertIn("2 exact deprecated package occurrences reviewed", result.stdout)

    def test_case_insensitive_allowlist_field_names_remain_valid(self):
        upper_keys = {name.upper(): value for name, value in exception().items()}
        self.assert_outcome(self.audit(deprecated=package_report(deprecation()), allowlist=[upper_keys]), 0)

    def test_all_other_allowlist_scope_fields_are_exact(self):
        for field, value in (("id", "Legacy.Lib.Other"), ("version", "2.4.6.0"), ("framework", "NET10.0"),
                             ("dependencyType", "Transitive"), ("projects", [SOURCE_PROJECT.upper()]),
                             ("deprecationReasons", ["Legacy"]), ("deprecationReasons", ["Legacy", "criticalbugs"]),
                             ("alternativePackage", None), ("alternativePackage", "replacement.lib|>= 3.0.0"),
                             ("alternativePackage", "Replacement.Lib|>= 3.1.0")):
            with self.subTest(field=field, value=value):
                result = self.audit(deprecated=package_report(deprecation()), allowlist=[exception(**{field: value})])
                self.assert_outcome(result, 1, "deprecated TopLevel package Legacy.Lib", "stale allowlist entry")

    def test_allowlist_expiry_is_inclusive_in_utc(self):
        deprecated = package_report(deprecation())
        # Put local time on a different date and retry if either date rolls over.
        for _ in range(2):
            now = datetime.now(timezone.utc)
            today = now.date()
            tz, hours = ("Etc/GMT+12", -12) if now.hour < 12 else ("Etc/GMT-12", 12)
            zone = ZoneInfo(tz)
            local = now.astimezone(zone)
            self.assertEqual(local.utcoffset(), timedelta(hours=hours))
            self.assertNotEqual(local.date(), today)
            same_day = self.audit(deprecated=deprecated, allowlist=[exception(expiresOn=today.isoformat())], TZ=tz)
            expired = (today - timedelta(days=1)).isoformat()
            past = self.audit(deprecated=deprecated, allowlist=[exception(expiresOn=expired)], TZ=tz)
            after = datetime.now(timezone.utc)
            if after.date() == today and after.astimezone(zone).date() == local.date():
                self.assert_outcome(same_day, 0)
                self.assert_outcome(past, 1, f"expired on {expired}")
                return
        self.fail("UTC or local date changed during both expiry checks")

    def test_invalid_expiry_and_blank_review_reason_fail(self):
        for date in ("2026-02-30", "2099-1-01", "2099-01-01T00:00:00Z", ""):
            with self.subTest(date=date):
                result = self.audit(deprecated=package_report(deprecation()), allowlist=[exception(expiresOn=date)])
                self.assert_outcome(result, 1, "invalid expiry")
        result = self.audit(deprecated=package_report(deprecation()), allowlist=[exception(reason=" \t")])
        self.assert_outcome(result, 1, "has no review reason")

    def test_each_allowlisted_project_must_still_report_the_finding(self):
        deprecated = package_report(deprecation())
        combined = report(*deprecated["projects"], *package_report(deprecation(), path=TEST_PROJECT)["projects"])
        entry = exception(projects=[SOURCE_PROJECT, TEST_PROJECT])
        self.assert_outcome(self.audit(deprecated=combined, allowlist=[entry]), 0)
        result = self.audit(deprecated=deprecated, allowlist=[entry])
        self.assert_outcome(result, 1, f"stale allowlist entry Legacy.Lib 2.4.6 for {TEST_PROJECT}")
        self.assertNotIn(f"for {SOURCE_PROJECT} is no longer reported", result.stderr)
        self.assert_outcome(self.audit(allowlist=[exception()]), 1, "stale allowlist entry")

    def test_duplicate_and_overlapping_allowlist_entries_are_diagnosed(self):
        for duplicate in (exception(), exception(id="legacy.lib", projects=[SOURCE_PROJECT, TEST_PROJECT])):
            with self.subTest(duplicate=duplicate):
                result = self.audit(deprecated=package_report(deprecation()), allowlist=[exception(), duplicate])
                self.assert_outcome(result, 1, "duplicate allowlist entries for deprecated TopLevel package Legacy.Lib")

    def test_wrong_argument_count_prints_usage(self):
        for count in (0, 1, 2, 4):
            with self.subTest(count=count):
                self.assert_outcome(self.execute(["unused.json"] * count), 2, "Usage: package-audit")

    def test_missing_and_malformed_inputs_give_file_specific_errors(self):
        for name in ("vulnerable", "deprecated", "allowlist"):
            for data in (MISSING, b"", b'{"truncated": [', b"null", b'"not a report"'):
                with self.subTest(name=name, data=data):
                    self.assert_invalid(self.audit(**{name: data}), name)
        for name in ("vulnerable", "deprecated"):
            self.assert_invalid(self.audit(**{name: []}), name, "object")
        self.assert_invalid(self.audit(allowlist={}), "allowlist")

    def test_invalid_unicode_in_reports_fails_as_input_error(self):
        invalid_utf8 = b'{"projects":[{"path":"\xff"}]}'
        for data in (invalid_utf8, b"\xef\xbb\xbf" + invalid_utf8, br'{"projects":[{"path":"\uD800"}]}'):
            with self.subTest(data=data):
                self.assert_invalid(self.audit(vulnerable=data), "vulnerable")
        self.assert_outcome(self.audit(vulnerable=b'\xef\xbb\xbf{"projects":[]}'), 0)

    def test_reports_with_nuget_problems_fail_even_when_project_list_is_empty(self):
        for name, level, message in (("vulnerable", "warning", "Audit source has no vulnerability data."),
                                     ("deprecated", "error", "The project could not be read.")):
            with self.subTest(name=name):
                data = report() | {"problems": [{"level": level, "text": message}]}
                self.assert_invalid(self.audit(**{name: data}), name, f"NuGet reported {level}: {message}")

    def test_invalid_report_versions_and_duplicate_json_properties_fail(self):
        for version in (2, "1", None):
            with self.subTest(version=version):
                self.assert_invalid(self.audit(vulnerable=report() | {"version": version}), "vulnerable",
                                    "report version")
        duplicate = b'{"version":1,"projects":[{}],"projects":[]}'
        self.assert_invalid(self.audit(vulnerable=duplicate), "vulnerable", "projects")

    def test_unexpected_properties_cannot_hide_findings_in_omitted_sections(self):
        for data, field in ((report() | {"frameworks": []}, "frameworks"),
                            (report({"path": SOURCE_PROJECT, "framworks": []}), "framworks"),
                            (report({"path": SOURCE_PROJECT, "frameworks": [
                                {"framework": "net10.0", "topLevelPackage": [deprecation()]},
                            ]}), "topLevelPackage")):
            with self.subTest(field=field):
                self.assert_invalid(self.audit(deprecated=data), "deprecated", f"Unexpected property '{field}'")

    def test_report_arrays_and_identifiers_must_have_the_expected_shape(self):
        framework = {"framework": "net10.0"}
        for data, field in (({"version": 1}, "projects"), (report() | {"projects": None}, "projects"),
                            (report() | {"projects": {}}, "projects"), (report() | {"problems": None}, "problems"),
                            (report(None), "path"), (report({}), "path"), (report({"path": None}), "path"),
                            (report({"path": "  "}), "path"),
                            (report({"path": SOURCE_PROJECT, "frameworks": None}), "frameworks"),
                            (report({"path": SOURCE_PROJECT, "frameworks": [None]}), "framework"),
                            (report({"path": SOURCE_PROJECT, "frameworks": [{"framework": None}]}), "framework"),
                            (report({"path": SOURCE_PROJECT, "frameworks": [framework | {"topLevelPackages": None}]}),
                             "topLevelPackages"),
                            (report({"path": SOURCE_PROJECT, "frameworks": [framework | {"transitivePackages": {}}]}),
                             "transitivePackages")):
            with self.subTest(data=data):
                self.assert_invalid(self.audit(deprecated=data), "deprecated", field)

    def test_reported_packages_require_id_version_and_non_empty_typed_details(self):
        for name, detail, package, invalid_items in (
            ("deprecated", "deprecationReasons", deprecation(), ([None], [True], [" "])),
            ("vulnerable", "vulnerabilities", {"id": "Example", "resolvedVersion": "1.0.0",
                                               "vulnerabilities": [advisory("High")]},
             ([None], ["High"], [{"severity": None}], [{"severity": "High"}])),
        ):
            for field, values in (("id", (MISSING, None, " ")), ("resolvedVersion", (MISSING, None, False)),
                                  (detail, (MISSING, None, [], {}, "Legacy", *invalid_items))):
                for value in values:
                    with self.subTest(name=name, field=field, value=value):
                        row = dict(package)
                        if value is MISSING:
                            del row[field]
                        else:
                            row[field] = value
                        result = self.audit(**{name: package_report(row, "transitivePackages")})
                        self.assert_invalid(result, name)

    def test_alternative_package_object_requires_an_id_and_version_range(self):
        for alternative in (None, [], {}, {"id": "Replacement.Lib"},
                            {"id": None, "versionRange": ">= 3.0.0"}):
            with self.subTest(alternative=alternative):
                data = package_report(deprecation() | {"alternativePackage": alternative})
                self.assert_invalid(self.audit(deprecated=data), "deprecated")

    def test_allowlist_rejects_null_and_missing_required_fields(self):
        self.assert_invalid(self.audit(allowlist=[None]), "allowlist", "must be an object")
        for field in exception().keys() - {"alternativePackage"}:
            for value in (MISSING, None):
                with self.subTest(field=field, value=value):
                    entry = exception()
                    if value is MISSING:
                        del entry[field]
                    else:
                        entry[field] = value
                    self.assert_invalid(self.audit(allowlist=[entry]), "allowlist")

    def test_allowlist_rejects_empty_or_invalid_scope_fields(self):
        for field, value in (("id", ""), ("version", " \t"), ("framework", " "),
                             ("dependencyType", "toplevel"), ("projects", []), ("projects", {}),
                             ("projects", [None]), ("projects", [" "]), ("projects", [SOURCE_PROJECT, SOURCE_PROJECT]),
                             ("deprecationReasons", []), ("deprecationReasons", [None]), ("deprecationReasons", [" "]),
                             ("alternativePackage", []), ("kind", "vulnerability"), ("severity", "Low")):
            with self.subTest(field=field, value=value):
                self.assert_invalid(self.audit(allowlist=[exception(**{field: value})]), "allowlist")

    def test_allowlist_rejects_repeated_json_fields_even_with_different_casing(self):
        for field in ("id", "ID"):
            with self.subTest(field=field):
                duplicate = f'[{json.dumps(exception())[:-1]}, "{field}": "Legacy.Lib"}}]'.encode()
                result = self.audit(deprecated=package_report(deprecation()), allowlist=duplicate)
                self.assert_invalid(result, "allowlist")


if __name__ == "__main__":
    unittest.main()
