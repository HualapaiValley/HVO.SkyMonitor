"""Offline contracts for the compiled category audit and its VSTest interface."""

import itertools
import json
import os
from pathlib import Path
import shutil
import signal
import stat
import subprocess
import tempfile
import unittest
import uuid
import xml.etree.ElementTree as ET


ROOT = Path(__file__).resolve().parents[2]
SOLUTION = "HVO.SkyMonitor.v9.slnx"
UNIT = "Fixture.Unit.Tests"
ACCEPTANCE = "Fixture.Acceptance.Tests"
CAMERA_AGENT = "HVO.SkyMonitor.CameraAgent.Tests"
USAGE = ("Usage: hvo-test-category-audit [--emit-matrix | --emit-cameraagent-discovery | "
         "--emit-unit-discovery PROJECT | --emit-project-discovery PROJECT]\n")
CATEGORIES = ("Unit", "Integration", "Manual", "Soak", "External", "Hardware", "Performance")
RESET_SIGNALS = (signal.SIGHUP, signal.SIGINT, signal.SIGTERM)

DOTNET_FIXTURE = """#!/usr/bin/env -S python3 -P -B
from pathlib import Path
import shutil
import sys

assert len(sys.argv) == 10
assert sys.argv[1] == "test"
assert sys.argv[3:9] == ["--no-build", "--no-restore", "--configuration",
                          "Release", "--list-tests", "--diag"]
assert sys.stdin.read() == ""
project = Path(sys.argv[2])
assert project == Path("tests", project.stem, project.name) and project.is_file()
diag = Path(sys.argv[9])
diag.with_suffix(".host.fixture.diag").touch()
if project.with_suffix(".failure").exists():
    print("fixture discovery output")
    print("fixture discovery error", file=sys.stderr)
    sys.exit(7)
fixture = project.with_suffix(".fixture")
if fixture.exists():
    shutil.copyfile(fixture, diag)
"""


def reset_child_signals():
    for signum in RESET_SIGNALS:
        signal.signal(signum, signal.SIG_DFL)
    signal.pthread_sigmask(signal.SIG_UNBLOCK, RESET_SIGNALS)


def run(command, *, cwd, env, timeout=30):
    with subprocess.Popen(
        command, cwd=cwd, env=env, stdin=subprocess.DEVNULL, encoding="utf-8",
        preexec_fn=reset_child_signals, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
        start_new_session=True,
    ) as process:
        try:
            stdout, stderr = process.communicate(timeout=timeout)
        except subprocess.TimeoutExpired:
            # The group may still contain VSTest children after its leader exits.
            try:
                os.killpg(process.pid, signal.SIGKILL)
            except ProcessLookupError:
                pass
            raise
    return subprocess.CompletedProcess(command, process.returncode, stdout, stderr)


def isolated_environment(scratch):
    env = os.environ.copy()
    for key in ("DOTNET_HOST_PATH", "GITHUB_STEP_SUMMARY", "PYTHONPATH"):
        env.pop(key, None)
    for key in ("HOME", "TMPDIR", "XDG_DATA_HOME", "XDG_CONFIG_HOME", "XDG_CACHE_HOME",
                "DOTNET_CLI_HOME", "NUGET_PACKAGES", "NUGET_HTTP_CACHE_PATH",
                "NUGET_PLUGINS_CACHE_PATH", "NUGET_SCRATCH"):
        directory = scratch / key.lower()
        directory.mkdir(mode=0o700)
        env[key] = str(directory)
    env.update(
        TEMP=env["TMPDIR"], TMP=env["TMPDIR"], MSBUILDDISABLENODEREUSE="1",
        DOTNET_GENERATE_ASPNET_CERTIFICATE="0", DOTNET_CLI_TELEMETRY_OPTOUT="1",
        DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE="true", DOTNET_NOLOGO="1",
    )
    return env


def setUpModule():
    global scratch, audit_env, audit_command
    parent = Path(tempfile.gettempdir()).resolve(strict=True)
    workspace = tempfile.TemporaryDirectory(prefix="hvo-category-audit-", dir=parent)
    unittest.addModuleCleanup(workspace.cleanup)
    scratch = Path(workspace.name)
    audit_env = isolated_environment(scratch)
    dotnet = shutil.which("dotnet")
    if dotnet is None:
        raise RuntimeError("The pinned .NET SDK is required to build the category audit.")

    artifacts = scratch / "artifacts"
    result = run(
        [ROOT / "scripts/test:test-category-audit", "--build-audit", artifacts],
        cwd=ROOT, env=audit_env, timeout=600,
    )
    if result.returncode != 0:
        raise RuntimeError(f"Category audit Release build failed.\n{result.stdout}{result.stderr}")
    audit_command = [Path(dotnet).absolute(), artifacts / "tool/HVO.SkyMonitor.TestCategoryAudit.dll"]


def message(kind, payload):
    data = json.dumps({"MessageType": kind, "Payload": payload})
    return f"TpTrace Verbose: Received message: {data}\n"


class DiscoveryAudit(unittest.TestCase):
    def setUp(self):
        self.root = Path(self.enterContext(tempfile.TemporaryDirectory(dir=scratch)))
        self.ids = itertools.count(1)
        self.tests = self.root / "tests"
        self.tests.mkdir()
        self.inventory = self.tests / "unit-test-projects.json"
        self.solution = self.root / SOLUTION
        self.summary = self.root / "summary.md"
        mock_dotnet = self.root / "dotnet fixture"
        mock_dotnet.write_text(DOTNET_FIXTURE, encoding="utf-8")
        mock_dotnet.chmod(0o700)
        self.env = audit_env | {
            "DOTNET_HOST_PATH": str(mock_dotnet),
            "GITHUB_STEP_SUMMARY": str(self.summary),
        }
        self.projects = [UNIT, ACCEPTANCE]
        for project in self.projects:
            self.add_project(project)
        self.write_solution(self.projects)
        self.write_inventory([UNIT])
        self.write_discovery(UNIT, [self.case(UNIT, "Unit")])
        self.write_discovery(ACCEPTANCE, [self.case(ACCEPTANCE, "Integration")])

    def project_path(self, project):
        return self.tests / project / f"{project}.csproj"

    def assembly(self, project):
        return self.project_path(project).parent / "bin/Release/net10.0" / f"{project}.dll"

    def add_project(self, project):
        path = self.project_path(project)
        path.parent.mkdir()
        path.write_text("<Project />", encoding="utf-8")
        assembly = self.assembly(project)
        assembly.parent.mkdir(parents=True)
        assembly.touch()

    def write_solution(self, projects):
        paths = (self.project_path(project).relative_to(self.root).as_posix() for project in projects)
        items = "".join(f'<Project Path="{path}" />' for path in paths)
        self.solution.write_text(f"<Solution>{items}</Solution>", encoding="utf-8")

    def write_inventory(self, projects):
        self.inventory.write_text(json.dumps(projects), encoding="utf-8")

    def case(self, project, *categories, name="Fixture.Tests.Cases", traits=(), case_id=None):
        properties = [{"Key": {"Id": "MSTestDiscoverer.TestCategory"}, "Value": list(categories)}]
        if traits:
            properties.append({
                "Key": {"Id": "TestObject.Traits"},
                "Value": [{"Key": key, "Value": value} for key, value in traits],
            })
        return {
            "Id": str(case_id or uuid.UUID(int=next(self.ids))),
            "FullyQualifiedName": name,
            "Source": str(self.assembly(project)),
            "Properties": properties,
        }

    def diagnostic(self, project):
        return self.project_path(project).with_suffix(".fixture")

    def write_discovery(self, project, cases, *, complete=True, **overrides):
        lines = [
            "TpTrace Verbose: plain diagnostic line\n",
            message("TestSession.Message", {"Message": "not a discovery event"}),
            message("TestDiscovery.TestFound", cases[:-1]),
        ]
        if complete:
            payload = {
                "TotalTests": len(cases),
                "IsAborted": False,
                "FullyDiscoveredSources": [str(self.assembly(project))],
                "PartiallyDiscoveredSources": [],
                "NotDiscoveredSources": [],
                "SkippedDiscoverySources": [],
                "LastDiscoveredTests": cases[-1:],
            }
            lines.append(message("TestDiscovery.Completed", payload | overrides))
        self.diagnostic(project).write_text("".join(lines), encoding="utf-8")

    def audit(self, *args, cwd=None, **env):
        environment = self.env | env
        result = run([*audit_command, *args], cwd=cwd or self.root, env=environment)
        self.assertEqual(list(Path(environment["TMPDIR"]).glob("hvo-test-discovery-*")), [])
        return result

    def assert_failed(self, result):
        self.assertEqual(result.returncode, 1, result)
        self.assertEqual(result.stdout, "")
        self.assertTrue(result.stderr.startswith("Test category audit failed:"), result)
        self.assertNotIn("Unhandled exception", result.stderr)
        self.assertNotIn("\n   at ", result.stderr)
        self.assertFalse(self.summary.exists())

    def assert_rejected(self, reason, *args, **kwargs):
        result = self.audit(*args, **kwargs)
        self.assert_failed(result)
        self.assertIn(reason, result.stderr)

    def assert_success(self, result):
        self.assertEqual(result.returncode, 0, result)
        self.assertEqual(result.stderr, "")

    def test_report_and_matrix_preserve_order_counts_and_summary(self):
        # Data rows can share a method name. Repeated copies of the same
        # category in discovery still describe a single category for that case.
        self.write_discovery(UNIT, [
            self.case(UNIT, "Unit", "Unit"), self.case(UNIT, "Unit"), self.case(UNIT, "Manual"),
        ])
        self.write_discovery(ACCEPTANCE, [
            self.case(ACCEPTANCE, category) for category in CATEGORIES
            if category not in ("Unit", "Manual")
        ])
        source = self.project_path(UNIT).with_suffix(".cs")
        source.write_text(
            """[TestClass, TestCategory("Unit"), TestProperty("Area", "Fixture.Area")]
class Fixture
{
    [TestMethod, DataRow(typeof(string)), DataRow(typeof(int))]
    public void Sample(Type value) {}
}
[TestClass]
class ManualFixture
{
    [TestMethod]
    [Microsoft.VisualStudio.TestTools.UnitTesting.TestCategoryAttribute(
        "Manual")]
    public void Check() {}
}
""", encoding="utf-8-sig",
        )
        for name in ("bin", "obj"):
            excluded = source.parent / name
            excluded.mkdir(exist_ok=True)
            (excluded / "Not.A.Project.csproj").touch()
            (excluded / "Generated.cs").write_text('[TestCategory("Typo")]', encoding="utf-8")

        original = self.inventory.read_bytes()
        expected = (
            "### Discovered test cases\n\n"
            "| Assembly | Unit | Integration | Manual | Soak | External | Hardware | Performance | Total |\n"
            "| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |\n"
            f"| {ACCEPTANCE} | 0 | 1 | 0 | 1 | 1 | 1 | 1 | 5 |\n"
            f"| {UNIT} | 2 | 0 | 1 | 0 | 0 | 0 | 0 | 3 |\n"
            "| **Total** | 2 | 1 | 1 | 1 | 1 | 1 | 1 | 8 |\n\n"
        )
        for cwd in (self.root, source.parent):
            result = self.audit(cwd=cwd)
            self.assert_success(result)
            self.assertEqual(result.stdout, expected)
        self.assertEqual(self.summary.read_text(encoding="utf-8"), expected * 2)
        self.assertEqual(self.inventory.read_bytes(), original)
        matrix = self.audit("--emit-matrix")
        self.assert_success(matrix)
        rows = [(ACCEPTANCE, (0, 1, 0, 1, 1, 1, 1)), (UNIT, (2, 0, 1, 0, 0, 0, 0))]
        self.assertEqual(matrix.stdout, "".join(
            f"{category}\ttests/{project}/{project}.csproj\t{count}\n"
            for project, counts in rows for category, count in zip(CATEGORIES, counts, strict=True)
        ))
        self.assertEqual(self.summary.read_text(encoding="utf-8"), expected * 2)

    def test_help_and_usage_do_not_require_a_checkout(self):
        outside = scratch / "outside"
        outside.mkdir()
        help_result = self.audit("--help", cwd=outside)
        self.assert_success(help_result)
        self.assertEqual(help_result.stdout, USAGE)
        for args in (
            ("--unknown",), ("--root",), ("missing",), ("--emit-matrix=1",),
            ("--emit-matrix", "--emit-matrix"),
            ("--emit-cameraagent-discovery", "--emit-cameraagent-discovery"),
            ("--emit-matrix", "--emit-cameraagent-discovery"), ("--help", "--emit-matrix"),
            ("--emit-unit-discovery",), ("--emit-project-discovery",),
        ):
            with self.subTest(args=args):
                result = self.audit(*args, cwd=outside)
                self.assertEqual((result.returncode, result.stdout, result.stderr), (2, "", USAGE))
        self.assert_rejected("Unable to locate the repository root.", cwd=outside)

    def test_missing_or_wrong_type_paths(self):
        self.solution.unlink()
        self.assert_rejected("Unable to locate the repository root.")
        self.solution.mkdir()
        self.assert_rejected("Solution path is not a file")
        self.solution.rmdir()
        self.write_solution(self.projects)
        moved = self.tests.rename(self.root / "moved")
        self.assert_rejected(str(self.tests))
        self.tests.touch()
        self.assert_rejected(str(self.tests))
        self.tests.unlink()
        moved.rename(self.tests)
        self.inventory.unlink()
        self.assert_rejected(str(self.inventory))

    def test_symlinked_checkout_alias_resolves_to_physical_root(self):
        alias = self.root / "alias"
        alias.symlink_to(self.root, target_is_directory=True)
        self.assert_success(self.audit("--emit-matrix", cwd=alias / "tests" / UNIT))

    def test_discovery_allows_symlinked_tmpdir_and_ancestor(self):
        parent = self.root / "physical"
        parent.mkdir()
        directory = parent / "tmp"
        directory.mkdir()
        leaf_alias = self.root / "tmp alias"
        leaf_alias.symlink_to(directory, target_is_directory=True)
        parent_alias = self.root / "parent alias"
        parent_alias.symlink_to(parent, target_is_directory=True)

        for path in (leaf_alias, parent_alias / directory.name):
            with self.subTest(tmpdir=path):
                self.assert_success(self.audit("--emit-matrix", TMPDIR=str(path)))
                self.assertEqual(list(directory.iterdir()), [])

    def test_symbolic_links_in_audit_inputs_are_rejected(self):
        source = self.project_path(UNIT).with_suffix(".cs")
        source.write_text('[TestCategory("Unit")]', encoding="utf-8")
        nested = source.parent / "nested"
        nested.mkdir()
        outside = self.root / "linked target"
        assembly = self.assembly(ACCEPTANCE)
        for path in (
            self.solution, self.tests, self.inventory, self.project_path(UNIT), source, nested,
            assembly, assembly.parent, assembly.parent.parent, assembly.parent.parent.parent,
        ):
            with self.subTest(path=path.relative_to(self.root)):
                is_directory = path.is_dir()
                path.rename(outside)
                path.symlink_to(outside, target_is_directory=is_directory)
                try:
                    self.assert_rejected(f"Symbolic link in audit inputs: {path}")
                finally:
                    path.unlink()
                    outside.rename(path)

        source.unlink()
        source.symlink_to(self.root / "missing.cs")
        self.assert_rejected(f"Symbolic link in audit inputs: {source}")

    @unittest.skipIf(os.geteuid() == 0, "Permission checks require an unprivileged user.")
    def test_unreadable_source_and_directory_fail_cleanly(self):
        source = self.project_path(UNIT).with_suffix(".cs")
        source.write_text('[TestCategory("Unit")]', encoding="utf-8")
        for path, mode in ((source, 0o600), (source.parent, 0o700)):
            with self.subTest(path=path):
                path.chmod(0)
                try:
                    self.assert_rejected(str(path))
                finally:
                    path.chmod(mode)

    def test_invalid_source_encoding_fails_with_path(self):
        source = self.project_path(UNIT).with_suffix(".cs")
        for bom in (b"", b"\xef\xbb\xbf"):
            with self.subTest(bom=bom):
                source.write_bytes(bom + b'[TestCategory("Uni\xfft")]')
                self.assert_rejected(f"Invalid source encoding in {source.relative_to(self.root)}.")

    def test_source_rules_reject_invalid_and_deferred_categories(self):
        source = self.project_path(UNIT).with_suffix(".cs")
        for code, reason in (
            ('[TestCategory("Acceptance")]', "unknown test category 'Acceptance'"),
            ('[TestCategory("unit")]', "unknown test category 'unit'"),
            ('[TestCategory("")]', "test category must use a literal value"),
            ('[TestCategory(nameof(Unit))]', "test category must use a literal value"),
            ('[TestCategory("Un" + "it")]', "test category must use a literal value"),
            ('[DynamicData(nameof(Rows))]', "test data source that static discovery cannot expand"),
            ('[TestMethod, Microsoft.VisualStudio.TestTools.UnitTesting.DynamicDataAttribute(',
             "test data source that static discovery cannot expand"),
            ('class Rows : ITestDataSource {}', "test data source that static discovery cannot expand"),
            ('class Rows : Other, DynamicDataAttribute {}', "test data source that static discovery cannot expand"),
        ):
            with self.subTest(code=code):
                source.write_text(code, encoding="utf-8")
                self.assert_rejected(reason)

    def test_unterminated_category_with_long_whitespace_does_not_stall_the_scan(self):
        source = self.project_path(UNIT).with_suffix(".cs")
        source.write_text("[TestCategory(" + " " * 32_768 + "\n[DynamicData(", encoding="utf-8")
        self.assert_rejected("test data source that static discovery cannot expand")

    def test_uppercase_cs_extension_is_scanned(self):
        source = self.project_path(UNIT).with_suffix(".CS")
        source.write_text('[TestCategory("Typo")]', encoding="utf-8")
        self.assert_rejected(f"unknown test category 'Typo' in {source.relative_to(self.root)}")

    def test_source_scan_walks_directories_in_ordinal_order(self):
        project = self.project_path(UNIT).parent
        paths = ["z-lower/B.cs", "Upper/Z.cs", "a-lower/Inner/C.cs", "Zed/A.cs", "Bigger/A.cs", "aX/B.cs", "A_/C.cs"]
        for path in paths:
            source = project / path
            source.parent.mkdir(parents=True)
            source.write_bytes(b"\xff")

        # Decoding fails at the first invalid source, before the final diagnostic sort.
        for path in sorted(paths):
            self.assert_rejected(f"Invalid source encoding in tests/{UNIT}/{path}.")
            (project / path).unlink()

    def test_discovered_category_rules_and_deterministic_diagnostics(self):
        cases = [
            self.case(UNIT, "Unit", "Integration", name="Z.Multiple"),
            self.case(UNIT, name="M.Missing"),
            self.case(UNIT, "Unit", "Typo", name="A.Unknown"),
            self.case(UNIT, "Unit"),
        ]
        expected = (
            "Test category audit failed:\n"
            f"- {UNIT}: multiply categorized test Z.Multiple: Unit, Integration\n"
            f"- {UNIT}: uncategorized test M.Missing\n"
            f"- {UNIT}: unknown test category on A.Unknown: Typo\n"
            f"- unknown test category 'AlphaTypo' in tests/{UNIT}/A.cs\n"
            f"- unknown test category 'ZedTypo' in tests/{UNIT}/Z.cs\n"
        )
        for name, category in (("Z", "ZedTypo"), ("A", "AlphaTypo")):
            self.project_path(UNIT).with_name(f"{name}.cs").write_text(
                f'[TestCategory("{category}")]', encoding="utf-8",
            )
        for ordered in (cases, list(reversed(cases))):
            self.write_discovery(UNIT, ordered)
            result = self.audit("--emit-matrix")
            self.assert_failed(result)
            self.assertEqual(result.stderr, expected)

    def test_project_path_and_solution_inventory_are_closed(self):
        for path in (
            self.tests / "NoDots" / "NoDots.csproj",
            self.tests / "misplaced" / "Valid.Other.Tests.csproj",
        ):
            with self.subTest(path=path):
                path.parent.mkdir(exist_ok=True)
                path.touch()
                self.assert_rejected(f"Invalid or ambiguous test project path: {path.relative_to(self.root)}")
                path.unlink()

        for projects in ([UNIT], [UNIT, ACCEPTANCE, ACCEPTANCE], [*self.projects, "Missing.Tests"]):
            with self.subTest(projects=projects):
                self.write_solution(projects)
                self.assert_rejected("Test projects and solution inventory differ")
        self.solution.write_text("<Solution>", encoding="utf-8")
        self.assert_failed(self.audit())
        self.write_solution([])
        for project in self.projects:
            self.project_path(project).unlink()
        self.assert_rejected("Test projects and solution inventory differ")

    def test_solution_inventory_mismatch_sorts_extra_paths(self):
        extras = ["Zed.Tests", "Alpha.Tests", "Middle.Tests"]
        self.write_solution([*self.projects, *extras])
        result = self.audit()
        self.assert_failed(result)
        extra_paths = ", ".join(f"tests/{project}/{project}.csproj" for project in sorted(extras))
        self.assertEqual(
            result.stderr,
            f"Test category audit failed: Test projects and solution inventory differ (missing: ; extra: {extra_paths}).\n",
        )

    def test_unit_membership_inventory_is_closed_and_matches_discovery(self):
        for entries in (None, []):
            with self.subTest(entries=entries):
                self.write_inventory(entries)
                self.assert_rejected("tests/unit-test-projects.json must list the Unit-bearing test projects.")
        for entries in ([UNIT, UNIT], ["Missing.Tests"], [None]):
            with self.subTest(entries=entries):
                self.write_inventory(entries)
                self.assert_rejected("Invalid, duplicate, or unknown project")
        self.inventory.write_text("[", encoding="utf-8")
        self.assert_failed(self.audit())
        self.write_inventory([UNIT, ACCEPTANCE])
        self.assert_rejected(f"{ACCEPTANCE}: Unit discovery disagrees with membership")
        self.write_inventory([ACCEPTANCE])
        self.assert_rejected(f"{UNIT}: Unit discovery disagrees with membership")

    def test_missing_assembly_discovery_host_or_diagnostic_fails(self):
        self.assembly(ACCEPTANCE).unlink()
        self.assert_rejected(f"Release assembly missing for {ACCEPTANCE}.")
        self.assembly(ACCEPTANCE).touch()
        self.assert_rejected(str(self.root / "missing host"), DOTNET_HOST_PATH=str(self.root / "missing host"))
        self.diagnostic(ACCEPTANCE).unlink()
        self.assert_rejected("discovery.diag")

    def test_discovery_exit_preserves_stdout_and_stderr_in_diagnostic(self):
        self.project_path(ACCEPTANCE).with_suffix(".failure").touch()
        self.assert_rejected(
            f"Test discovery failed for '{ACCEPTANCE}'.\nfixture discovery output\n\nfixture discovery error\n",
        )

    def test_summary_write_failure_does_not_publish_a_success_table(self):
        self.assert_rejected(str(self.root), GITHUB_STEP_SUMMARY=str(self.root))

    def test_discovery_requires_complete_unambiguous_terminal_receipt(self):
        case = self.case(UNIT, "Unit")
        for options, reason in (
            ({"complete": False}, "reported no total"),
            ({"IsAborted": True}, "Incomplete or ambiguous VSTest discovery"),
            ({"FullyDiscoveredSources": []}, "Incomplete or ambiguous VSTest discovery"),
            ({"FullyDiscoveredSources": [str(self.assembly(ACCEPTANCE))]}, "Incomplete or ambiguous VSTest discovery"),
            ({"FullyDiscoveredSources": [str(self.assembly(UNIT))] * 2}, "Incomplete or ambiguous VSTest discovery"),
            ({"PartiallyDiscoveredSources": ["other.dll"]}, "Incomplete or ambiguous VSTest discovery"),
            ({"NotDiscoveredSources": ["other.dll"]}, "Incomplete or ambiguous VSTest discovery"),
            ({"SkippedDiscoverySources": ["other.dll"]}, "Incomplete or ambiguous VSTest discovery"),
            ({"TotalTests": 2}, "reported 2 and yielded 1 unique cases"),
            ({"TotalTests": 0}, "reported 0 and yielded 1 unique cases"),
            ({"TotalTests": -1}, "reported -1 and yielded 1 unique cases"),
            ({"TotalTests": 2**31}, "reported an invalid test count"),
            ({"TotalTests": "1"}, "reported an invalid test count"),
        ):
            with self.subTest(options=options):
                self.write_discovery(UNIT, [case], **options)
                self.assert_rejected(reason)
        self.write_discovery(UNIT, [], LastDiscoveredTests=None)
        self.assert_rejected("reported 0 and yielded 0 unique cases")
        # A final null batch is valid when every case arrived before completion.
        self.write_discovery(UNIT, [case], LastDiscoveredTests=None)
        diagnostic = self.diagnostic(UNIT)
        terminal = message("TestDiscovery.TestFound", [case]) + diagnostic.read_text(encoding="utf-8")
        diagnostic.write_text(terminal, encoding="utf-8")
        self.assert_success(self.audit("--emit-matrix"))
        for late in (terminal.splitlines(keepends=True)[-1], message("TestDiscovery.TestFound", [])):
            with self.subTest(late=late):
                diagnostic.write_text(terminal + late, encoding="utf-8")
                self.assert_rejected("Incomplete or ambiguous VSTest discovery")

    def test_invalid_case_identity_and_assembly_are_rejected(self):
        case = self.case(UNIT, "Unit")
        for changes in (
            {"Id": str(uuid.UUID(int=0))}, {"Id": "not-a-guid"}, {"Id": None},
            {"FullyQualifiedName": " \t"}, {"FullyQualifiedName": None},
            {"Source": str(self.assembly(ACCEPTANCE))},
        ):
            with self.subTest(changes=changes):
                self.write_discovery(UNIT, [case | changes])
                self.assert_rejected("case without a stable identity or with an unexpected assembly")
        for key in ("Id", "FullyQualifiedName"):
            with self.subTest(missing=key):
                self.write_discovery(UNIT, [{k: v for k, v in case.items() if k != key}])
                self.assert_rejected("case without a stable identity or with an unexpected assembly")
        self.write_discovery(UNIT, [case, case])
        self.assert_rejected("reused case ID")

    def test_malformed_discovery_payloads_fail_without_a_stack_trace(self):
        case = self.case(UNIT, "Unit")
        for content in (
            "TpTrace Verbose: Received message: {\n",
            message("TestDiscovery.TestFound", {"not": "an array"}),
            message("TestDiscovery.TestFound", [case | {"Properties": None}]),
            message("TestDiscovery.TestFound", [case | {"Properties": [{"Key": {}}]}]),
        ):
            with self.subTest(content=content):
                self.diagnostic(UNIT).write_text(content, encoding="utf-8")
                self.assert_failed(self.audit())
        self.write_discovery(UNIT, [self.case(UNIT, None)])
        self.assert_rejected("null test category")

    def test_cameraagent_mode_emits_sorted_ids_and_preserves_area_traits(self):
        mode = "--emit-cameraagent-discovery"
        self.assert_rejected(f"{CAMERA_AGENT} is missing from the Unit project inventory.", mode)
        self.add_project(CAMERA_AGENT)
        self.write_solution([*self.projects, CAMERA_AGENT])
        self.write_inventory([UNIT, CAMERA_AGENT])

        ids = [uuid.UUID(int=index) for index in (10, 11, 12, 13)]
        self.write_discovery(CAMERA_AGENT, [
            self.case(CAMERA_AGENT, "Unit", name="Camera.Beta", case_id=ids[3],
                      traits=(("Area", "Modules.VirtualSky"),)),
            self.case(CAMERA_AGENT, "Unit", "Unit", name="Camera.Alpha", case_id=ids[0],
                      traits=(("Owner", "Ignored"), ("Area", "Capture.Processing"))),
            self.case(CAMERA_AGENT, "Performance", name="Camera.Perf", case_id=ids[2],
                      traits=(("Area", "Capture.Zed"), ("Area", "Capture.Alpha"))),
            self.case(CAMERA_AGENT, "Unit", name="Camera.NoArea", case_id=ids[1]),
        ])
        # CameraAgent mode supplies discovery to the v1 Unit caller, which owns
        # Area validation. It does not audit the other projects or scan sources.
        self.assembly(ACCEPTANCE).unlink()
        self.project_path(CAMERA_AGENT).with_suffix(".cs").write_text(
            '[TestCategory("Invalid")]', encoding="utf-8",
        )
        result = self.audit(mode)
        self.assert_success(result)
        self.assertFalse(self.summary.exists())
        self.assertEqual(json.loads(result.stdout), [
            {"Id": str(ids[0]), "Name": "Camera.Alpha", "Categories": ["Unit"], "Areas": ["Capture.Processing"]},
            {"Id": str(ids[1]), "Name": "Camera.NoArea", "Categories": ["Unit"], "Areas": []},
            {"Id": str(ids[2]), "Name": "Camera.Perf", "Categories": ["Performance"],
             "Areas": ["Capture.Zed", "Capture.Alpha"]},
            {"Id": str(ids[3]), "Name": "Camera.Beta", "Categories": ["Unit"], "Areas": ["Modules.VirtualSky"]},
        ])

        self.write_discovery(CAMERA_AGENT, [self.case(CAMERA_AGENT, "Unit", traits=(("Area", None),))])
        self.assert_rejected("null Area trait", mode)
        self.assembly(CAMERA_AGENT).unlink()
        self.assert_rejected(f"Release assembly missing for {CAMERA_AGENT}.", mode)

    def test_named_discovery_preserves_unit_membership_boundary(self):
        result = self.audit("--emit-project-discovery", ACCEPTANCE)
        self.assert_success(result)
        self.assertIn(["Integration"], [case["Categories"] for case in json.loads(result.stdout)])
        self.assert_rejected(f"{ACCEPTANCE} is missing from the Unit project inventory.",
                             "--emit-unit-discovery", ACCEPTANCE)
        self.assert_rejected("Fixture.Unknown.Tests is missing from the solution test projects.",
                             "--emit-project-discovery", "Fixture.Unknown.Tests")
        result = self.audit("--emit-unit-discovery", UNIT)
        self.assert_success(result)
        self.assertIn(["Unit"], [case["Categories"] for case in json.loads(result.stdout)])


@unittest.skipUnless(os.environ.get("HVO_TEST_CATEGORY_AUDIT_LIVE") == "1",
                     "Set HVO_TEST_CATEGORY_AUDIT_LIVE=1 to run discovery on a local Release build.")
class LiveRepositoryAudit(unittest.TestCase):
    def test_existing_release_build_audits_the_live_repository(self):
        paths = [project.attrib["Path"] for project in ET.parse(ROOT / SOLUTION).iter("Project")
                 if project.attrib["Path"].startswith("tests/")]
        self.assertTrue(paths, "The live solution must contain test projects.")
        missing = [path for path in paths
                   if not (ROOT / Path(path).parent / "bin/Release/net10.0" / f"{Path(path).stem}.dll").is_file()]
        self.assertFalse(missing, f"Build {SOLUTION} in Release before live discovery. Missing projects: {missing}")

        result = run(audit_command, cwd=ROOT, env=audit_env, timeout=240)
        self.assertEqual((result.returncode, result.stderr), (0, ""), result)
        rows = [line.split(" | ")[0].removeprefix("| ") for line in result.stdout.splitlines()[4:-2]]
        self.assertEqual(rows, sorted(Path(path).stem for path in paths))
        self.assertRegex(result.stdout, r"\| \*\*Total\*\* \| [1-9]\d* \|")


class HarnessContracts(unittest.TestCase):
    def test_runner_resolves_symlinked_scripts_directory(self):
        alias = scratch / "scripts alias"
        alias.symlink_to(ROOT / "scripts", target_is_directory=True)
        result = run([alias / "test:test-category-audit", "--help"], cwd=scratch, env=audit_env)
        self.assertEqual(result.returncode, 0, result)
        self.assertEqual(result.stderr, "")
        self.assertIn("usage:", result.stdout)
        self.assertIn("test_test_category_audit.py", result.stdout)

    def test_build_output_is_private_and_children_handle_signals(self):
        for directory in (scratch, audit_command[1].parent):
            self.assertEqual(stat.S_IMODE(directory.stat().st_mode), 0o700)
        for signum in RESET_SIGNALS:
            with self.subTest(signal=signum.name):
                result = run(
                    ["bash", "-c", 'if read -r; then exit 9; fi; kill "-$1" "$$"', "bash", str(signum)],
                    cwd=scratch, env=audit_env,
                )
                self.assertEqual(result.returncode, -signum, result)


if __name__ == "__main__":
    unittest.main()
