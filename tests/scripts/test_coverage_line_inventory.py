"""Offline contracts for regenerating the v1 pin from original Unit results."""

from copy import deepcopy
import hashlib
import json
import os
from pathlib import Path
import shutil
import stat
import subprocess
import tempfile
import unittest
import xml.etree.ElementTree as ET


REPO = Path(__file__).resolve().parents[2]
SCRIPT = Path("scripts/coverage:line-inventory")
TRX_NAMESPACE = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"
ALPHA, BETA = "Fixture.Alpha", "Fixture.Beta"
ALPHA_FILE, BETA_FILE = f"{ALPHA}/Engine.cs", f"{BETA}/Engine.cs"
FIRST, SECOND = "First.Tests", "Second.Tests"
FLOOR = {"line": 0.95, "branch": 0.90}
SDK, COLLECTOR = "10.0.402", "10.1.0"
SETTINGS = b"<RunSettings />\n"


def sha256(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def line(number, *, hits=1, total=0, conditions=()):
    entry = ET.Element("line", number=str(number), hits=str(hits), branch=str(total > 0).lower())
    if total:
        entry.set("condition-coverage", f"{100 * hits}% ({total * hits}/{total})")
    if conditions:
        container = ET.SubElement(entry, "conditions")
        for condition in conditions:
            ET.SubElement(container, "condition", number=condition, type="jump", coverage=f"{100 * hits}%")
    return entry


def covered_class(name, filename, lines, *, methods=None):
    entry = ET.Element("class", name=name, filename=str(filename))
    ET.SubElement(entry, "lines").extend(lines)
    container = ET.SubElement(entry, "methods")
    for index, rows in enumerate([lines] if methods is None else methods):
        method = ET.SubElement(container, "method", name=f"Run{index}", signature="()")
        ET.SubElement(method, "lines").extend(deepcopy(rows))
    return entry


class LineInventoryTests(unittest.TestCase):
    def setUp(self):
        scratch = Path(self.enterContext(tempfile.TemporaryDirectory(prefix="li-")))
        self.repo = scratch / "fixture repo"
        self.results = scratch / "Unit results"
        self.output = scratch / "generated" / "inventory.json"
        self.results.mkdir()
        (self.repo / "scripts/coverage").mkdir(parents=True)
        (self.repo / "tests").mkdir()
        shutil.copy2(REPO / SCRIPT, self.repo / SCRIPT)
        self.set_floors({ALPHA_FILE: FLOOR})
        self.write_source(ALPHA_FILE)
        self.write_json("global.json", {"sdk": {"version": SDK}})
        (self.repo / "Directory.Packages.props").write_text(
            f'<Project><ItemGroup><PackageVersion Include="coverlet.collector" Version="{COLLECTOR}" />'
            "</ItemGroup></Project>", encoding="utf-8",
        )
        (self.repo / "tests/coverage.runsettings").write_bytes(SETTINGS)
        self.set_projects({FIRST: (ALPHA,)})

    def write_json(self, path, data):
        (self.repo / path).write_text(json.dumps(data), encoding="utf-8")

    def set_floors(self, floors, *, retired=()):
        self.write_json("scripts/coverage/baseline.json", {"files": floors})
        self.write_json("scripts/coverage/policy.json", {"retiredSourcePaths": retired})

    def write_source(self, path):
        source = self.repo / (path if path.startswith("tools/") else f"src/{path}")
        source.parent.mkdir(parents=True, exist_ok=True)
        source.write_bytes(f"// Fixture source for {path}\n".encode("utf-8"))
        return source

    def set_projects(self, projects):
        self.write_json("tests/unit-test-projects.json", list(projects))
        self.assemblies = {}
        for project, owners in projects.items():
            project_dir = self.repo / "tests" / project
            assembly = project_dir / "bin/Release/net10.0" / f"{project}.dll"
            assembly.parent.mkdir(parents=True, exist_ok=True)
            (project_dir / f"{project}.csproj").touch()
            # Only the assembly path and runtime dependency metadata are needed.
            assembly.touch()
            self.assemblies[project] = assembly
            target = ".NETCoreApp,Version=v10.0"
            self.write_json(assembly.with_suffix(".deps.json"), {
                "runtimeTarget": {"name": target},
                "targets": {target: {
                    f"{owner}/1.0.0": {"runtime": {f"{owner}.dll": {}}} for owner in owners
                }},
            })

    def cobertura(self, packages=None):
        if packages is None:
            packages = {ALPHA: [covered_class("Fixture.Engine", "Engine.cs", [line(4)])]}
        coverage = ET.Element("coverage")
        sources = ET.SubElement(coverage, "sources")
        if any(packages.values()):
            ET.SubElement(sources, "source").text = f"{self.repo / 'src'}/"
        package_list = ET.SubElement(coverage, "packages")
        for owner, entries in packages.items():
            package = ET.SubElement(package_list, "package", name=owner)
            ET.SubElement(package, "classes").extend(entries)
        emitted = {(entry.get("filename"), row.get("number"))
                   for entry in coverage.findall("packages/package/classes/class")
                   for row in entry.findall("lines/line")}
        coverage.set("lines-valid", str(len(emitted)))
        return coverage

    def collection(self, document=None, *, project=FIRST, report_dir=None):
        document = self.cobertura() if document is None else document
        report = self.results / (report_dir or project) / "coverage.cobertura.xml"
        report.parent.mkdir(exist_ok=True)
        payload = document if isinstance(document, bytes) else ET.tostring(document, encoding="utf-8")
        report.write_bytes(payload)

        deployment = f"{project}-deployment"
        href = "computer/coverage.cobertura.xml"
        attachment = self.results / deployment / "In" / href
        attachment.parent.mkdir(parents=True, exist_ok=True)
        attachment.write_bytes(payload)
        trx = self.results / f"{project}.trx"
        run = ET.Element("TestRun", xmlns=TRX_NAMESPACE)
        ET.SubElement(ET.SubElement(run, "TestSettings"), "Deployment", runDeploymentRoot=deployment)
        test = ET.SubElement(ET.SubElement(run, "TestDefinitions"), "UnitTest")
        ET.SubElement(test, "TestMethod", codeBase=str(self.assemblies[project]))
        summary = ET.SubElement(run, "ResultSummary")
        collector = ET.SubElement(ET.SubElement(summary, "CollectorDataEntries"), "Collector",
                                  collectorDisplayName="XPlat code coverage")
        uri = ET.SubElement(ET.SubElement(collector, "UriAttachments"), "UriAttachment")
        ET.SubElement(uri, "A", href=href)
        ET.ElementTree(run).write(trx, encoding="utf-8")
        return report, trx, attachment

    def run_inventory(self, args=None, *, cwd=None, hash_seed="1"):
        return subprocess.run(
            [str(self.repo / SCRIPT), *(args if args is not None else (self.results, self.output))],
            cwd=cwd or self.repo, env={**os.environ, "PYTHONHASHSEED": hash_seed},
            capture_output=True, encoding="utf-8", timeout=10, check=False,
        )

    def assert_rejected(self, diagnostic, args=None):
        result = self.run_inventory(args)
        try:
            self.assertEqual(result.returncode, 1, result.stdout + result.stderr)
            self.assertIn(diagnostic, result.stderr)
            self.assertFalse(self.output.exists())
        finally:
            self.output.unlink(missing_ok=True)

    def read_inventory(self, **kwargs):
        result = self.run_inventory(**kwargs)
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        return self.output.read_bytes()

    def test_requires_two_nonempty_arguments(self):
        self.collection()
        for args in ((), (self.results,), (self.results, self.output, "extra"),
                     ("", self.output), (self.results, "")):
            with self.subTest(args=args):
                self.output.unlink(missing_ok=True)
                result = self.run_inventory(args, cwd=self.results)
                self.assertEqual(result.returncode, 2, result.stdout + result.stderr)
                self.assertIn("Usage: scripts/coverage:line-inventory", result.stderr)
                self.assertFalse(self.output.exists())

    def test_missing_or_non_directory_results_path(self):
        missing = self.results / "missing"
        regular_file = self.results / "file"
        regular_file.touch()
        for path in (missing, regular_file):
            with self.subTest(path=path):
                self.assert_rejected(f"Unit results directory does not exist: {path}", (path, self.output))

    def test_empty_or_surplus_report_count(self):
        self.assert_rejected("Expected 1 fresh Unit reports, found 0")
        report, _, _ = self.collection()
        extra = self.results / "extra" / report.name
        extra.parent.mkdir()
        shutil.copy2(report, extra)
        self.assert_rejected("Expected 1 fresh Unit reports, found 2")

    def test_unreadable_report(self):
        report, _, _ = self.collection()
        report.unlink()
        # A directory in place of a file fails even on hosts that run as root.
        report.mkdir()
        self.assert_rejected(f"Cannot read {report}")

    def test_malformed_or_wrong_format_coverage_xml(self):
        for xml, reason in ((b"<coverage><packages>", "Malformed XML"),
                            (b"<results><packages /></results>", "Not a Cobertura report")):
            with self.subTest(xml=xml):
                report, _, _ = self.collection(xml)
                self.assert_rejected(f"{reason}: {report}")

    def test_empty_active_floor_selection(self):
        self.set_floors({ALPHA_FILE: FLOOR}, retired=(ALPHA_FILE,))
        (self.repo / "src" / ALPHA_FILE).unlink()
        self.collection(self.cobertura({}))
        self.assert_rejected("No active source floors")

    def test_missing_nonretired_source(self):
        (self.repo / "src" / ALPHA_FILE).unlink()
        self.collection()
        self.assert_rejected(f"Missing non-retired source: {ALPHA_FILE}")

    def test_active_tools_floor_requires_explicit_support(self):
        path = "tools/Fixture.Tool/Program.cs"
        self.set_floors({path: FLOOR})
        self.write_source(path)
        self.collection()
        self.assert_rejected(f"Extend the Unit inventory before adding tools floor {path}")

    def test_inventory_schema_aggregation_and_byte_reproducibility(self):
        retired = f"{BETA}/Retired.cs"
        local = "tools/Fixture.Local/Program.cs"
        self.set_floors({local: {**FLOOR, "developmentV1LocalOnlyReason": "Fixture catalog"},
                         BETA_FILE: FLOOR, retired: FLOOR, ALPHA_FILE: FLOOR}, retired=(retired,))
        self.write_source(BETA_FILE)
        self.write_source(local)
        self.set_projects({SECOND: (ALPHA,), FIRST: (BETA, ALPHA)})

        def report(filename, *, include_beta, hits, reverse):
            def alpha_lines(numbers):
                condition_ids = ("2", "10") if reverse else ("10", "2")
                return [
                    line(number, hits=hits, total=2, conditions=condition_ids)
                    if number in (2, 12) else line(number, hits=hits)
                    for number in sorted(numbers, reverse=reverse)
                ]

            first = alpha_lines(range(1, 13))
            second = alpha_lines(range(10, 20))
            entries = [
                covered_class("Fixture.First", filename, first, methods=[first, first[5:]]),
                covered_class("Fixture.Second", filename, second),
                covered_class("Fixture.Nonfloor", "Other.cs", [line(30)]),
            ]
            packages = {ALPHA: entries[::-1] if reverse else entries}
            if include_beta:
                packages[BETA] = [covered_class("Fixture.Beta.Engine", BETA_FILE, [line(7)])]
            return self.cobertura(dict(reversed(list(packages.items()))) if reverse else packages)

        self.collection(report("Engine.cs", include_beta=True, hits=1, reverse=True), report_dir="z")
        self.collection(report(ALPHA_FILE, include_beta=False, hits=0, reverse=False), project=SECOND, report_dir="a")
        first_bytes = self.read_inventory()
        first = json.loads(first_bytes)
        self.assertEqual(first, {
            "schemaVersion": 2, "sdkVersion": SDK, "collectorVersion": COLLECTOR,
            "settingsSha256": hashlib.sha256(SETTINGS).hexdigest(),
            "files": {
                ALPHA_FILE: {
                    "sourceSha256": sha256(self.repo / "src" / ALPHA_FILE),
                    "lines": list(range(1, 20)),
                    "branches": {"2": {"total": 2, "conditions": ["10", "2"]},
                                 "12": {"total": 2, "conditions": ["10", "2"]}},
                },
                BETA_FILE: {"sourceSha256": sha256(self.repo / "src" / BETA_FILE),
                            "lines": [7], "branches": {}},
            },
        })
        self.assertEqual(list(first["files"]), [ALPHA_FILE, BETA_FILE])
        self.assertEqual(list(first["files"][ALPHA_FILE]["branches"]), ["2", "12"])
        self.assertTrue(first_bytes.endswith(b"\n"))

        absolute = self.repo / "src" / ALPHA_FILE
        self.collection(report(absolute, include_beta=True, hits=0, reverse=False), report_dir="a")
        self.collection(report(ALPHA_FILE, include_beta=False, hits=1, reverse=True), project=SECOND, report_dir="z")
        self.assertEqual(self.read_inventory(hash_seed="217"), first_bytes)

    def test_project_source_root_and_relative_cli_paths(self):
        document = self.cobertura()
        document.find("sources/source").text = str(self.repo / "src" / ALPHA)
        self.collection(document)
        cwd = self.results.parent
        data = self.read_inventory(args=(self.results.relative_to(cwd), self.output.relative_to(cwd)), cwd=cwd)
        self.assertEqual(json.loads(data)["files"][ALPHA_FILE]["lines"], [4])

    def test_rejects_paths_outside_canonical_source_coordinates(self):
        filenames = (
            (str(self.repo / "src-other" / ALPHA_FILE), "Out-of-tree coverage filename"),
            (f"/outside/src/{ALPHA_FILE}", "Out-of-tree coverage filename"),
            (f"C:/outside/src/{ALPHA_FILE}", "Non-canonical coverage filename"),
            (r"C:\outside\src\Fixture.Alpha\Engine.cs", "Non-canonical coverage filename"),
            ("C:Engine.cs", "Non-canonical coverage filename"),
            (r"Fixture.Alpha\Other.cs", "Non-canonical coverage filename"),
            (f"{ALPHA}//Engine.cs", "Non-canonical coverage filename"),
            (f"./{ALPHA_FILE}", "Non-canonical coverage filename"),
            (f"../{ALPHA_FILE}", "Non-canonical coverage filename"),
            (f"{ALPHA_FILE}/", "Non-canonical coverage filename"),
            (" ", "Non-canonical coverage filename"),
        )
        for filename, diagnostic in filenames:
            with self.subTest(filename=filename):
                document = self.cobertura()
                # Keep the valid floor so filtering the bad entry would appear to succeed.
                bogus = covered_class("Fixture.Bogus", filename, [line(9)])
                document.find("packages/package/classes").append(bogus)
                document.set("lines-valid", "2")
                self.collection(document)
                self.assert_rejected(diagnostic)

    def test_active_source_cannot_be_a_symlink_outside_the_repo(self):
        source = self.repo / "src" / ALPHA_FILE
        outside = self.results / "Outside.cs"
        source.rename(outside)
        source.symlink_to(outside)
        self.collection()
        self.assert_rejected(f"Floor source escapes repository src: {ALPHA_FILE}")

    def test_duplicate_report_bytes_require_distinct_unit_attachments(self):
        self.set_projects({FIRST: (ALPHA,), SECOND: (ALPHA,), "Empty.Tests": ()})
        first, _, _ = self.collection(report_dir="b")
        second, trx, _ = self.collection(project=SECOND, report_dir="a")
        self.collection(self.cobertura({}), project="Empty.Tests")
        self.assertEqual(first.read_bytes(), second.read_bytes())
        result = self.read_inventory()
        self.assertEqual(json.loads(result)["files"][ALPHA_FILE]["lines"], [4])

        trx.write_bytes(trx.read_bytes().replace(b"Second.Tests-deployment", b"First.Tests-deployment"))
        self.output.unlink()
        self.assert_rejected("Repeated Unit coverage attachment")

    def test_report_must_match_its_original_attachment(self):
        report, _, _ = self.collection()
        report.write_bytes(report.read_bytes() + b"\n")
        self.assert_rejected("No matching original coverage report")

    def test_attachment_cannot_escape_results(self):
        _, _, attachment = self.collection()
        outside = self.results.parent / "outside.xml"
        attachment.rename(outside)
        attachment.symlink_to(outside)
        self.assert_rejected("Attachment escapes result root")

    def test_trx_inventory_must_be_complete_and_unique(self):
        _, trx, _ = self.collection()
        content = trx.read_bytes()
        trx.unlink()
        self.assert_rejected("Incomplete Unit/TRX/original-report identities")
        trx.write_bytes(content)
        (self.results / "duplicate.trx").write_bytes(content)
        self.assert_rejected("Unexpected/repeated Unit project")

    def test_malformed_trx_cannot_masquerade_as_a_collected_result(self):
        _, trx, _ = self.collection()
        content = trx.read_bytes()
        deployment = b'<Deployment runDeploymentRoot="First.Tests-deployment" />'
        for broken, diagnostic in (
            (b"<TestRun", f"Malformed XML: {trx}"),
            (content.replace(b"TestRun", b"Other"), "Not a Unit TRX run"),
            (content.replace(deployment, deployment * 2), "Expected one Unit deployment"),
            (content.replace(b"href=", b"ignored="), "Expected one XPlat attachment"),
        ):
            with self.subTest(diagnostic=diagnostic):
                trx.write_bytes(broken)
                self.assert_rejected(diagnostic)

    def test_trx_requires_existing_release_test_assembly(self):
        self.collection()
        self.assemblies[FIRST].unlink()
        self.assert_rejected("Unexpected/repeated Unit project")

    def test_empty_or_missing_class_and_method_inventories(self):
        for document, diagnostic in (
            (self.cobertura({}), "Missing/unexpected contributing floor sources"),
            (self.cobertura({ALPHA: [covered_class("Fixture.Engine", "Engine.cs", [])]}),
             "Incomplete/different class and method line inventories"),
            (self.cobertura({ALPHA: [covered_class("Fixture.Engine", "Engine.cs", [line(4)], methods=[[line(8)]])]}),
             "Incomplete/different class and method line inventories"),
        ):
            with self.subTest(coverage=ET.tostring(document)):
                self.collection(document)
                self.assert_rejected(diagnostic)

    def test_duplicate_line_shape_must_agree_inside_each_report(self):
        entries = [covered_class("Fixture.First", "Engine.cs", [line(4, total=2)]),
                   covered_class("Fixture.Second", ALPHA_FILE, [line(4, total=4)])]
        self.collection(self.cobertura({ALPHA: entries}))
        self.assert_rejected(f"Conflicting branch shapes for {ALPHA_FILE}:4")

    def test_contributors_must_agree_on_lines_and_branches(self):
        self.set_projects({FIRST: (ALPHA,), SECOND: (ALPHA,)})
        self.collection(self.cobertura({ALPHA: [covered_class("Fixture.Engine", "Engine.cs", [line(4, total=2)])]}))
        for row in (line(5, total=2), line(4, total=4), line(4, total=2, conditions=("8",))):
            with self.subTest(line=row.attrib, conditions=ET.tostring(row)):
                self.collection(self.cobertura({ALPHA: [covered_class("Fixture.Engine", "Engine.cs", [row])]}),
                                project=SECOND)
                self.assert_rejected(f"Missing or inconsistent contributing reports for {ALPHA_FILE}")
        self.collection(self.cobertura({}), project=SECOND)
        self.assert_rejected("Missing/unexpected contributing floor sources")

    def test_report_must_retain_floor_assembly_ownership(self):
        entry = covered_class("Fixture.Engine", self.repo / "src" / ALPHA_FILE, [line(4)])
        self.collection(self.cobertura({BETA: [entry]}))
        self.assert_rejected(f"Coverage package '{BETA}' does not own floor source {ALPHA_FILE}")

    def test_report_cannot_include_merger_ignored_class_coordinates(self):
        document = self.cobertura()
        package = document.find("packages/package")
        ET.SubElement(package, "ignored").append(deepcopy(package.find("classes/class")))
        self.collection(document)
        self.assert_rejected("class records outside merger-consumed coordinates")

    def test_report_requires_merger_metadata_and_declared_line_count(self):
        for node, key, value, diagnostic in (
            ("packages/package", "name", " ", "invalid or duplicate package names"),
            (".//method", "name", "", "missing method name"),
            (".", "lines-valid", None, "inconsistent emitted line inventory"),
            (".", "lines-valid", "2", "inconsistent emitted line inventory"),
        ):
            with self.subTest(node=node, key=key, value=value):
                document = self.cobertura()
                document.find(".//class").set("filename", str(self.repo / "src" / ALPHA_FILE))
                entry = document.find(node)
                if value is None:
                    entry.attrib.pop(key)
                else:
                    entry.set(key, value)
                self.collection(document)
                self.assert_rejected(diagnostic)

    def test_package_name_cannot_expand_allowed_source_roots(self):
        for name in (ALPHA, "../outside"):
            with self.subTest(package=name):
                document = self.cobertura()
                ET.SubElement(ET.SubElement(document.find("packages"), "package", name=name), "classes")
                ET.SubElement(document.find("sources"), "source").text = f"{self.repo / 'src'}/{name}"
                self.collection(document)
                self.assert_rejected("invalid or duplicate package names")

    def test_report_rejects_noncanonical_source_roots(self):
        for value in (None, "", "/unrelated/src/", f"{self.repo / 'src'}//"):
            with self.subTest(source=value):
                document = self.cobertura()
                if value is None:
                    document.remove(document.find("sources"))
                else:
                    document.find("sources/source").text = value
                self.collection(document)
                self.assert_rejected("invalid coverage source roots")

    def test_line_and_branch_attributes_must_be_valid(self):
        for key, value, diagnostic in (
            ("number", "0", "Invalid line number"),
            ("number", "-2", "Invalid line number"),
            ("number", "2_147", "Invalid line number"),
            ("number", "2147483648", "Invalid line number"),
            ("hits", None, "Invalid line hits"),
            ("hits", "-1", "Invalid line hits"),
            ("hits", "9223372036854775808", "Invalid line hits"),
            ("branch", None, "Invalid branch structure"),
            ("branch", "false", "Invalid branch structure"),
            ("condition-coverage", None, "Invalid branch structure"),
            ("condition-coverage", "100% (3/2)", "Invalid condition-coverage"),
            ("condition-coverage", "0% (0/2147483648)", "Invalid condition-coverage"),
            ("condition-coverage", "100% (2/2) (0/2)", "Invalid condition-coverage"),
            ("condition-coverage", "not a count", "Invalid condition-coverage"),
        ):
            with self.subTest(attribute=key, value=value):
                record = line(4, total=2)
                if value is None:
                    record.attrib.pop(key)
                else:
                    record.set(key, value)
                entry = covered_class("Fixture.Engine", "Engine.cs", [record])
                self.collection(self.cobertura({ALPHA: [entry]}))
                self.assert_rejected(diagnostic)

    def test_branch_condition_metadata_must_be_canonical(self):
        for ids in ((" ",), ("1", "1")):
            with self.subTest(conditions=ids):
                record = line(4, total=2, conditions=ids)
                self.collection(self.cobertura({ALPHA: [covered_class("Fixture.Engine", "Engine.cs", [record])]}))
                self.assert_rejected("Invalid branch structure")

        for coverage in ("NaN%", "101%", "5_0%", None):
            with self.subTest(coverage=coverage):
                record = line(4, total=2, conditions=("1",))
                condition = record.find("conditions/condition")
                if coverage is None:
                    condition.attrib.pop("coverage")
                else:
                    condition.set("coverage", coverage)
                self.collection(self.cobertura({ALPHA: [covered_class("Fixture.Engine", "Engine.cs", [record])]}))
                self.assert_rejected("Invalid condition coverage")

        record = line(4, total=2, conditions=("1",))
        ET.SubElement(ET.SubElement(record, "conditions"), "condition", number="2", coverage="100%")
        self.collection(self.cobertura({ALPHA: [covered_class("Fixture.Engine", "Engine.cs", [record])]}))
        self.assert_rejected("Invalid branch structure")

    def test_nonfloor_entries_still_require_valid_metadata(self):
        floor = covered_class("Fixture.Engine", "Engine.cs", [line(4)])
        nonfloor = covered_class("Fixture.Other", "Other.cs", [line(5, hits=-1)])
        self.collection(self.cobertura({ALPHA: [floor, nonfloor]}))
        self.assert_rejected("Invalid line hits '-1' for Other.cs")

    def test_toolchain_versions_must_be_present_and_unambiguous(self):
        self.collection()
        props = self.repo / "Directory.Packages.props"
        original = props.read_text(encoding="utf-8")
        for packages in ('<PackageVersion Include="coverlet.collector" />',
                         '<PackageVersion Include="coverlet.collector" Version="1.0.0" />' * 2):
            with self.subTest(packages=packages):
                props.write_text(f"<Project><ItemGroup>{packages}</ItemGroup></Project>", encoding="utf-8")
                self.assert_rejected("Expected one version for coverlet.collector")
        props.write_text(original, encoding="utf-8")
        for sdk in ({"version": None}, {}):
            with self.subTest(sdk=sdk):
                self.write_json("global.json", {"sdk": sdk})
                self.assert_rejected("Missing SDK version in")

    def test_failure_preserves_existing_inventory(self):
        self.collection(b"<coverage><packages>")
        self.output.parent.mkdir()
        original = b'{"previous": true}\n'
        self.output.write_bytes(original)
        result = self.run_inventory()
        self.assertEqual(result.returncode, 1, result.stdout + result.stderr)
        self.assertEqual(self.output.read_bytes(), original)
        self.assertEqual(list(self.output.parent.iterdir()), [self.output])

    def test_success_atomically_replaces_existing_inventory(self):
        self.collection()
        self.output.parent.mkdir()
        original = b'{"previous": true}\n'
        self.output.write_bytes(original)
        self.output.chmod(0o640)
        with self.output.open("rb") as reader:
            self.assertEqual(json.loads(self.read_inventory())["files"][ALPHA_FILE]["lines"], [4])
            self.assertEqual(reader.read(), original)
        self.assertEqual(stat.S_IMODE(self.output.stat().st_mode), 0o640)
        self.assertEqual(list(self.output.parent.iterdir()), [self.output])

    def test_failed_publish_cleans_up_staged_file(self):
        self.collection()
        self.output.mkdir(parents=True)
        sentinel = self.output / "keep"
        sentinel.touch()
        result = self.run_inventory()
        self.assertEqual(result.returncode, 1, result.stdout + result.stderr)
        self.assertIn(f"Cannot write inventory {self.output}", result.stderr)
        self.assertEqual(list(self.output.parent.iterdir()), [self.output])
        self.assertEqual(list(self.output.iterdir()), [sentinel])


class CheckedInInventoryTests(unittest.TestCase):
    def test_checked_in_pin_matches_baseline_schema_and_sources(self):
        coverage = REPO / "scripts/coverage"
        baseline_path = coverage / "baseline.json"
        inventory_path = coverage / "development-v1-lines.json"
        if not baseline_path.is_file() or not inventory_path.is_file():
            self.skipTest("This checkout has no baseline and pinned inventory pair")

        def read_json(path):
            return json.loads(path.read_text(encoding="utf-8"))

        baseline = read_json(baseline_path)
        retired = set(read_json(coverage / "policy.json")["retiredSourcePaths"])
        active = set()
        for path, floor in baseline["files"].items():
            source = REPO / (path if path.startswith("tools/") else f"src/{path}")
            if not source.is_file():
                self.assertIn(path, retired)
            elif "developmentV1LocalOnlyReason" not in floor:
                active.add(path)

        pin = read_json(inventory_path)
        self.assertEqual(set(pin), {"schemaVersion", "sdkVersion", "collectorVersion", "settingsSha256", "files"})
        self.assertIs(type(pin["schemaVersion"]), int)
        self.assertEqual(pin["schemaVersion"], 2)
        self.assertEqual(pin["sdkVersion"], read_json(REPO / "global.json")["sdk"]["version"])
        collector = ET.parse(REPO / "Directory.Packages.props").find(".//PackageVersion[@Include='coverlet.collector']")
        self.assertEqual(pin["collectorVersion"], collector.get("Version"))
        self.assertEqual(pin["settingsSha256"], sha256(REPO / "tests/coverage.runsettings"))
        self.assertTrue(active)
        self.assertIsInstance(pin["files"], dict)
        self.assertEqual(set(pin["files"]), active)
        for path, item in pin["files"].items():
            with self.subTest(path=path):
                self.assertEqual(set(item), {"sourceSha256", "lines", "branches"})
                self.assertEqual(item["sourceSha256"], sha256(REPO / "src" / path))
                lines = item["lines"]
                self.assertIsInstance(lines, list)
                self.assertTrue(lines)
                self.assertTrue(all(type(number) is int and 0 < number <= 2**31 - 1 for number in lines))
                self.assertEqual(lines, sorted(set(lines)))
                self.assertIsInstance(item["branches"], dict)
                line_keys = {str(number) for number in lines}
                for number, branch in item["branches"].items():
                    self.assertIn(number, line_keys)
                    self.assertEqual(set(branch), {"total", "conditions"})
                    self.assertIs(type(branch["total"]), int)
                    self.assertTrue(0 < branch["total"] <= 2**31 - 1)
                    conditions = branch["conditions"]
                    self.assertIsInstance(conditions, list)
                    self.assertTrue(all(isinstance(value, str) and value.strip() for value in conditions))
                    self.assertEqual(len(conditions), len(set(conditions)))


if __name__ == "__main__":
    unittest.main()
