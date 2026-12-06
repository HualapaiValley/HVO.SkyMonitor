"""Run the coverage shell adapters with real local Git and jq and a fake dotnet."""

import copy
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest
import xml.etree.ElementTree as ET


ROOT = Path(__file__).resolve().parents[2]
COVERAGE = Path("scripts/coverage")
COMPONENTS = ("shared", "cameraagent", "delivery")
ARTIFACT_MANIFEST = "HVO.SkyMonitor.AgentCore/ArtifactManifestV2.cs"
SHARED_FILE = "HVO.SkyMonitor.Imaging/Fixture Filter.cs"
CAMERA_FILE = "HVO.SkyMonitor.CameraAgent.Common/CameraFixture.cs"
RELEASE_TOOL = "tools/HVO.SkyMonitor.Deployment.ReleaseTool/Program.cs"
COBERTURA = "<coverage><packages /></coverage>\n"

DOTNET_SHIM = r'''#!/usr/bin/env python3
import json
import os
from pathlib import Path
import sys
import xml.etree.ElementTree as ET

args = sys.argv[1:]
with Path(os.environ["FIXTURE_DOTNET_CALLS"]).open("a", encoding="utf-8") as calls:
    calls.write(json.dumps(args) + "\n")

if args[0] == "reportgenerator":
    if "-verbosity:Verbose" not in args:
        sys.exit("The pinned merger only emits parse receipts in verbose mode")
    status = int(os.environ.get("FIXTURE_MERGE_STATUS", "0"))
    if status:
        sys.exit(status)
    reports = next(arg.removeprefix("-reports:") for arg in args if arg.startswith("-reports:")).split(";")
    # ReportGenerator 5.5.11 emits receipts even when no parser recognizes the content.
    receipts = [str(Path(report).absolute()) for report in reports]
    if "FIXTURE_PARSE_RECEIPTS" in os.environ:
        receipts = json.loads(os.environ["FIXTURE_PARSE_RECEIPTS"])
    for index, report in enumerate(receipts, start=1):
        print(f"2026-12-02T11:20:31: Finished parsing '{report}' {index}/{len(reports)}")
    if "FIXTURE_MERGE_LOG" in os.environ:
        print(os.environ["FIXTURE_MERGE_LOG"])
    if "FIXTURE_OMIT_MERGED" not in os.environ:
        target = next(arg.removeprefix("-targetdir:") for arg in args if arg.startswith("-targetdir:"))
        # The pinned merger can write an output even when it skipped an input.
        content = os.environ.get("FIXTURE_MERGED_CONTENT", "<coverage><packages /></coverage>")
        (Path(target) / "Cobertura.xml").write_text(content, encoding="utf-8")
    sys.exit(0)

if args[0] != "run":
    sys.exit("Unexpected dotnet command")

def read(path, parser):
    try:
        return parser(Path(path))
    except (OSError, ValueError, ET.ParseError) as error:
        print(f"Fixture parser rejected {path}: {error}", file=sys.stderr)
        sys.exit(7)

payload = args[args.index("--") + 1:]
validate_reports = payload[0] == "--validate-reports"
if validate_reports:
    baseline, *reports = payload[1:]
else:
    baseline, report = payload[-2:]
    reports = [report]
read(baseline, lambda path: json.loads(path.read_text(encoding="utf-8")))
for report in reports:
    document = read(report, ET.parse)
    if validate_reports:
        src = Path(os.path.abspath(baseline)).parents[2] / "src"
        roots = {src, *(src / package.attrib["name"] for package in document.findall("./packages/package"))}
        if any(Path(source.text) not in roots for source in document.findall("./sources/source")):
            print(f"Fixture parser rejected {report}: invalid coverage source roots", file=sys.stderr)
            sys.exit(7)
if not validate_reports:
    sys.exit(int(os.environ.get("FIXTURE_GATE_STATUS", "0")))
'''


def baseline_name(component=None):
    return COVERAGE / ("baseline.json" if component is None else f"baseline.{component}.json")


def baseline_for(*sources):
    return {
        "aggregate": {"line": 0.80, "branch": 0.70, "tolerancePercentagePoints": 0.10},
        "files": {source: {"line": 0.85, "branch": 0.75} for source in sources},
    }


class ScriptFixture(unittest.TestCase):
    def setUp(self):
        self.scratch = Path(tempfile.mkdtemp(prefix="coverage-contract-")).resolve()
        self.addCleanup(shutil.rmtree, self.scratch)
        self.repo = self.scratch / "fixture repo"
        (self.repo / COVERAGE).mkdir(parents=True)
        self.caller = self.scratch / "outside repo"
        self.caller.mkdir()
        self.bin = self.scratch / "bin"
        self.bin.mkdir()
        for name in ("bash", "dirname", "git", "jq", "mktemp", "python3", "rm", "tee"):
            binary = shutil.which(name)
            self.assertIsNotNone(binary, f"The coverage contract suite requires {name}")
            (self.bin / name).symlink_to(Path(binary).resolve())
        self.env = {
            "PATH": str(self.bin),
            "TMPDIR": tempfile.gettempdir(),
            "LC_ALL": "C",
            "GIT_ALLOW_PROTOCOL": "",
            "GIT_CONFIG_NOSYSTEM": "1",
            "GIT_CONFIG_GLOBAL": os.devnull,
            "GIT_AUTHOR_NAME": "Coverage Fixture",
            "GIT_AUTHOR_EMAIL": "fixture@example.invalid",
            "GIT_AUTHOR_DATE": "2000-01-01T00:00:00Z",
            "GIT_COMMITTER_NAME": "Coverage Fixture",
            "GIT_COMMITTER_EMAIL": "fixture@example.invalid",
            "GIT_COMMITTER_DATE": "2000-01-01T00:00:00Z",
        }

    def copy_scripts(self, *names):
        for name in names:
            shutil.copy2(ROOT / "scripts" / name, self.repo / "scripts" / name)

    def write_json(self, name, value):
        (self.repo / name).write_text(json.dumps(value) + "\n", encoding="utf-8")

    def run_script(self, name, *args, **overrides):
        return subprocess.run(
            [self.repo / "scripts" / name, *args], cwd=self.caller, env=self.env | overrides,
            capture_output=True, text=True, timeout=20,
        )

    def assert_result(self, result, status, message=None):
        output = result.stdout + result.stderr
        self.assertEqual(result.returncode, status, output)
        if message is not None:
            self.assertIn(message, output)


class PolicyTests(ScriptFixture):
    def setUp(self):
        super().setUp()
        self.copy_scripts("coverage:policy", "coverage:component", "coverage/policy.json")
        self.base = {
            None: baseline_for(ARTIFACT_MANIFEST, SHARED_FILE, RELEASE_TOOL),
            "shared": baseline_for(ARTIFACT_MANIFEST, SHARED_FILE),
            "cameraagent": baseline_for(CAMERA_FILE),
            "delivery": baseline_for(RELEASE_TOOL),
        }
        self.base[None]["files"][RELEASE_TOOL]["developmentV1LocalOnlyReason"] = "Catalog fixture"
        self.base["shared"]["files"][ARTIFACT_MANIFEST].update(
            branch=0.70, belowAggregateReason="Branch is covered by the full rollup",
        )
        self.base["shared"]["files"][SHARED_FILE].update(line=0.90, branch=0.80)
        for component, baseline in self.base.items():
            self.write_json(baseline_name(component), baseline)
        for path in (ARTIFACT_MANIFEST, SHARED_FILE, CAMERA_FILE, RELEASE_TOOL):
            source = self.repo / (path if path.startswith("tools/") else f"src/{path}")
            source.parent.mkdir(parents=True, exist_ok=True)
            source.touch()
        self.git("init", "--quiet", "--template=", "--initial-branch=candidate")
        self.base_commit = self.commit("Original coverage floors")
        self.set_target("development/v1", self.base_commit)
        self.set_target("main", self.base_commit)

    def git(self, *args):
        result = subprocess.run(
            ["git", *args], cwd=self.repo, env=self.env, capture_output=True, text=True, timeout=10,
        )
        self.assertEqual(result.returncode, 0, result.stderr)
        return result.stdout.strip()

    def commit(self, message):
        self.git("add", "--all")
        self.git("commit", "--quiet", "--allow-empty", "-m", message)
        return self.git("rev-parse", "HEAD")

    def set_target(self, branch, commit):
        self.git("update-ref", f"refs/remotes/origin/{branch}", commit)

    def policy(self, *args):
        return self.run_script("coverage:policy", *args)

    def assert_pr(self, status, message, branch="development/v1"):
        self.assert_result(self.policy("pull_request", branch), status, message)

    def test_invalid_invocations_are_usage_errors(self):
        for args in ((), ("", ""), ("pull_requset", ""), ("--development-v1",),
                     ("pull_request",), ("pull_request", ""), ("push", "main"),
                     ("schedule", "development/v1"), ("pull_request", "main", "extra")):
            with self.subTest(args=args):
                self.assert_result(self.policy(*args), 2, "Usage:")

    def test_non_pr_events_validate_without_a_merge_target(self):
        self.git("update-ref", "-d", "refs/remotes/origin/development/v1")
        self.git("update-ref", "-d", "refs/remotes/origin/main")
        for args in (("push",), ("push", ""), ("merge_group", ""),
                     ("workflow_dispatch", ""), ("workflow_call", ""), ("schedule", "")):
            with self.subTest(args=args):
                self.assert_result(self.policy(*args), 0, "validated 4 baselines")

    def test_unchanged_baselines_checked_even_on_an_empty_pr_diff(self):
        self.commit("Empty candidate commit")
        self.assertEqual(self.git("diff", "--name-only", self.base_commit, "HEAD"), "")
        for branch in ("development/v1", "main"):
            with self.subTest(branch=branch):
                self.assert_pr(0, f"satisfies policy against origin/{branch}", branch)

    def test_higher_floors_and_narrower_tolerances_are_allowed(self):
        for component, baseline in self.base.items():
            raised = copy.deepcopy(baseline)
            raised["aggregate"].update(line=0.82, branch=0.72, tolerancePercentagePoints=0.05)
            for floor in raised["files"].values():
                floor["line"] += 0.01
                floor["branch"] += 0.01
            self.write_json(baseline_name(component), raised)
        self.assert_pr(0, "accepted 4 baselines")

    def test_both_branch_profiles_reject_lower_aggregate_rates_and_wider_tolerance(self):
        for branch in ("development/v1", "main"):
            for component in (None, *COMPONENTS):
                for key, value in (("line", 0.79), ("branch", 0.69), ("tolerancePercentagePoints", 0.11)):
                    with self.subTest(branch=branch, component=component, key=key):
                        baseline = copy.deepcopy(self.base[component])
                        baseline["aggregate"][key] = value
                        name = baseline_name(component)
                        self.write_json(name, baseline)
                        self.assert_pr(1, f"{name} is weaker than origin/{branch}", branch)
                        self.write_json(name, self.base[component])

    def test_per_file_regressions_are_compared_independently(self):
        for component, floors in ((None, {"line": 0.84, "branch": 0.74}),
                                  ("shared", {"line": 0.89, "branch": 0.79})):
            for key, value in floors.items():
                with self.subTest(component=component, key=key):
                    baseline = copy.deepcopy(self.base[component])
                    baseline["files"][SHARED_FILE][key] = value
                    name = baseline_name(component)
                    self.write_json(name, baseline)
                    self.assert_pr(1, f"{name} is weaker")
                    self.write_json(name, self.base[component])

    def test_removing_file_floors_cannot_pass_by_removing_both_copies(self):
        for component in (None, "shared"):
            baseline = copy.deepcopy(self.base[component])
            del baseline["files"][SHARED_FILE]
            self.write_json(baseline_name(component), baseline)
        self.assert_pr(1, f"{baseline_name()} is weaker")

    def test_removing_a_component_only_floor_is_a_regression(self):
        baseline = baseline_for()
        self.write_json(baseline_name("cameraagent"), baseline)
        self.assert_pr(1, f"{baseline_name('cameraagent')} is weaker")

    def test_missing_baselines_fail_even_on_non_pr_events(self):
        for component in (None, *COMPONENTS):
            with self.subTest(component=component):
                name = baseline_name(component)
                (self.repo / name).unlink()
                message = "Coverage baseline is malformed" if component is None else f"Coverage component {component} has no baseline"
                self.assert_result(self.policy("merge_group", ""), 1, message)
                self.write_json(name, self.base[component])

    def test_component_inventory_failure_does_not_accept_partial_output(self):
        inventory = self.repo / "scripts/coverage:component"
        inventory.write_text("#!/usr/bin/env bash\nprintf '%s\\n' shared delivery\nexit 17\n", encoding="utf-8")
        (self.repo / baseline_name("cameraagent")).unlink()
        self.assert_pr(1, "Could not list coverage components")

    def test_empty_component_inventory_fails_closed(self):
        inventory = self.repo / "scripts/coverage:component"
        inventory.write_text("#!/usr/bin/env bash\nexit 0\n", encoding="utf-8")
        self.assert_result(self.policy("push", ""), 1, "No coverage component was listed")

    def test_invalid_candidate_json_fails_before_any_pr_comparison(self):
        name = baseline_name("cameraagent")
        valid = json.dumps(self.base["cameraagent"])
        for value in ("", "{", "[]", valid + "\n" + valid, valid.replace('0.7', '"low"', 1)):
            with self.subTest(value=value):
                (self.repo / name).write_text(value, encoding="utf-8")
                self.assert_result(self.policy("push", ""), 1, f"Coverage baseline is malformed: {name}")

    def test_missing_or_invalid_policy_json_fails_closed(self):
        policy = self.repo / COVERAGE / "policy.json"
        valid = policy.read_text(encoding="utf-8")
        policy.unlink()
        self.assert_result(self.policy("push", ""), 1, "Malformed retired-source coverage policy")
        for value in ("{", "{}", valid + valid):
            with self.subTest(value=value):
                policy.write_text(value, encoding="utf-8")
                self.assert_result(self.policy("push", ""), 1, "Malformed retired-source coverage policy")

    def test_component_coverage_must_match_canonical_file_floors(self):
        baseline = copy.deepcopy(self.base["shared"])
        baseline["files"][SHARED_FILE].update(line=0.84, belowAggregateReason="Unapproved exception")
        self.write_json(baseline_name("shared"), baseline)
        self.assert_result(self.policy("push", ""), 1, f"must enforce the aggregate floor for {SHARED_FILE}")

    def test_an_approved_component_exception_requires_a_real_reason(self):
        baseline = copy.deepcopy(self.base["shared"])
        baseline["files"][ARTIFACT_MANIFEST]["belowAggregateReason"] = " \t"
        self.write_json(baseline_name("shared"), baseline)
        self.assert_result(self.policy("push", ""), 1, f"must enforce the aggregate floor for {ARTIFACT_MANIFEST}")

    def test_unauthorized_v1_exclusion_is_rejected_on_both_target_branches(self):
        baseline = copy.deepcopy(self.base[None])
        baseline["files"][SHARED_FILE]["developmentV1LocalOnlyReason"] = "Unapproved exception"
        self.write_json(baseline_name(), baseline)
        for branch in ("development/v1", "main"):
            with self.subTest(branch=branch):
                self.assert_pr(1, "Coverage baseline is malformed", branch)

    def test_target_lookup_requires_a_remote_tracking_branch(self):
        self.git("tag", "origin/local-tag", self.base_commit)
        self.git("tag", "refs/remotes/origin/qualified-tag", self.base_commit)
        self.git("branch", "origin/local-branch", self.base_commit)
        blob = self.git("rev-parse", f"HEAD:{baseline_name()}")
        self.set_target("not-a-commit", blob)
        for ref in ("missing", "local-tag", "qualified-tag", "local-branch", "not-a-commit", self.base_commit):
            with self.subTest(ref=ref):
                self.assert_pr(1, f"Merge target origin/{ref} is unavailable", ref)

    def test_comparison_uses_target_tip_and_rejects_revision_expressions(self):
        baseline = copy.deepcopy(self.base[None])
        baseline["aggregate"]["line"] = 0.83
        self.write_json(baseline_name(), baseline)
        self.set_target("development/v1", self.commit("Target raises floor"))
        self.git("checkout", "--quiet", "--detach", self.base_commit)
        self.assert_pr(1, f"{baseline_name()} is weaker")
        self.assert_pr(2, "Invalid merge target branch", "development/v1~1")

    def test_missing_target_aggregate_baseline_is_not_a_new_baseline(self):
        name = baseline_name()
        (self.repo / name).unlink()
        self.set_target("main", self.commit("Target missing aggregate baseline"))
        self.write_json(name, self.base[None])
        self.assert_pr(1, "Merge target origin/main has no aggregate coverage baseline", "main")

    def test_genuinely_new_component_baseline_does_not_require_a_prior_floor(self):
        name = baseline_name("cameraagent")
        (self.repo / name).unlink()
        self.set_target("main", self.commit("Target predates CameraAgent baseline"))
        self.write_json(name, self.base["cameraagent"])
        self.assert_pr(0, f"New coverage baseline introduced by this pull request: {name}", "main")

    def test_unreadable_target_blob_cannot_be_treated_as_a_new_component_baseline(self):
        name = baseline_name("cameraagent")
        blob = self.git("rev-parse", f"{self.base_commit}:{name}")
        (self.repo / ".git/objects" / blob[:2] / blob[2:]).unlink()
        self.assert_pr(1, f"Cannot read the merge-target coverage baseline {name}")

    def test_malformed_target_baselines_are_never_used_for_comparison(self):
        for component in (None, "cameraagent"):
            name = baseline_name(component)
            valid = json.dumps(self.base[component])
            for value in ("", "{", valid + "\n" + valid, valid.replace('0.1', '"loose"', 1)):
                with self.subTest(component=component, value=value):
                    (self.repo / name).write_text(value, encoding="utf-8")
                    self.set_target("main", self.commit("Target contains a broken baseline"))
                    self.write_json(name, self.base[component])
                    self.assert_pr(1, f"Merge-target coverage baseline is malformed: {name}", "main")


class EnforceTests(ScriptFixture):
    def setUp(self):
        super().setUp()
        self.copy_scripts("coverage:enforce", "coverage/HVO.SkyMonitor.CoverageGate.csproj")
        self.write_json(baseline_name(), baseline_for(SHARED_FILE))
        self.baseline = str(self.repo / baseline_name())
        self.report = self.write_report("./-canonical ; [report].xml")
        self.raw = self.write_coverlet_report("raw first.xml")
        self.calls_file = self.scratch / "dotnet.jsonl"
        self.env["FIXTURE_DOTNET_CALLS"] = str(self.calls_file)
        shim = self.bin / "dotnet"
        shim.write_text(DOTNET_SHIM, encoding="utf-8")
        shim.chmod(0o700)

    def write_report(self, path, content=COBERTURA):
        (self.caller / path).write_text(content, encoding="utf-8")
        return path

    def write_coverlet_report(self, path, *, include_tools=False):
        coverage = ET.Element("coverage")
        sources = ET.SubElement(coverage, "sources")
        packages = ET.SubElement(coverage, "packages")
        roots = (".", "src", "tools") if include_tools else ("src",)
        filenames = (f"src/{SHARED_FILE}", RELEASE_TOOL) if include_tools else (SHARED_FILE,)
        for root in roots:
            ET.SubElement(sources, "source").text = f"{self.repo / root}/"
        for filename in filenames:
            assembly = Path(filename).parent.name
            package = ET.SubElement(packages, "package", name=assembly)
            entry = ET.SubElement(ET.SubElement(package, "classes"), "class", name=f"{assembly}.Fixture", filename=filename)
            ET.SubElement(entry, "methods")
            ET.SubElement(ET.SubElement(entry, "lines"), "line", number="1", hits="1", branch="false")
        return self.write_report(path, ET.tostring(coverage, encoding="unicode"))

    def enforce(self, *args, **overrides):
        self.calls_file.unlink(missing_ok=True)
        return self.run_script("coverage:enforce", *args, **overrides)

    def calls(self):
        if not self.calls_file.exists():
            return []
        return [json.loads(line) for line in self.calls_file.read_text(encoding="utf-8").splitlines()]

    def gate_call(self, *args):
        project = self.repo / COVERAGE / "HVO.SkyMonitor.CoverageGate.csproj"
        return ["run", "--project", str(project), "--disable-build-servers", "-p:UseSharedCompilation=false", "--", *args]

    def test_missing_arguments_are_usage_errors(self):
        for args, message in (
            ((), "Pass every expected Cobertura report"),
            (("--development-v1",), "Pass every expected Cobertura report"),
            (("--baseline",), "--baseline requires a coverage baseline file"),
            (("--baseline", "", self.raw), "--baseline requires a coverage baseline file"),
            (("--baseline", self.baseline), "Pass every expected Cobertura report"),
            (("--merged",), "--merged requires exactly one"),
            (("--merged", self.report, self.raw), "--merged requires exactly one"),
            (("--merged", ""), "--merged requires exactly one"),
            (("",), "Expected a Cobertura report path"),
        ):
            with self.subTest(args=args):
                self.assert_result(self.enforce(*args), 2, message)
                self.assertEqual(self.calls(), [])

    def test_unknown_or_misplaced_flags_do_not_reach_dotnet(self):
        for args, message in (
            (("--unknown", self.raw), "Unexpected coverage argument: --unknown"),
            ((self.raw, "--development-v1"), "Unexpected coverage argument: --development-v1"),
            (("--development-v1", "--development-v1", self.raw), "Unexpected coverage argument: --development-v1"),
            (("--baseline", "--merged", self.report), "--baseline requires a coverage baseline file"),
            (("--merged", "--unknown"), "--merged requires exactly one"),
            (("--skip-deployment-cli", "--merged", self.report), "only supported with --development-v1"),
        ):
            with self.subTest(args=args):
                self.assert_result(self.enforce(*args), 2, message)
                self.assertEqual(self.calls(), [])

    def test_full_merged_invocation_keeps_literal_paths_from_the_caller(self):
        self.assert_result(self.enforce("--merged", self.report), 0)
        self.assertEqual(self.calls(), [self.gate_call(self.baseline, self.report)])

    def test_v1_merged_forwarding_with_skip_and_a_relative_baseline(self):
        baseline = "component baseline.json"
        shutil.copyfile(self.baseline, self.caller / baseline)
        result = self.enforce("--development-v1", "--skip-deployment-cli", "--baseline", baseline,
                              "--merged", self.report)
        self.assert_result(result, 0)
        self.assertEqual(self.calls(), [self.gate_call("--development-v1", "--skip-deployment-cli", baseline, self.report)])

    def test_missing_or_non_file_inputs_stop_before_dotnet(self):
        (self.caller / "directory.xml").mkdir()
        for args, message in (
            (("--baseline", "missing.json", "--merged", self.report), "Coverage baseline is missing: missing.json"),
            (("--merged", "missing.xml"), "Coverage report is missing: missing.xml"),
            ((self.raw, "missing.xml"), "Coverage report is missing: missing.xml"),
            ((self.raw, "directory.xml"), "Coverage report is missing: directory.xml"),
        ):
            with self.subTest(args=args):
                self.assert_result(self.enforce(*args), 2, message)
                self.assertEqual(self.calls(), [])
        Path(self.baseline).unlink()
        self.assert_result(self.enforce("--merged", self.report), 2, "Coverage baseline is missing")
        self.assertEqual(self.calls(), [])

    def test_corrupt_baseline_is_rejected_by_the_gate(self):
        Path(self.baseline).write_text("{", encoding="utf-8")
        self.assert_result(self.enforce("--merged", self.report), 7, f"Fixture parser rejected {self.baseline}")
        self.assertEqual(self.calls(), [self.gate_call(self.baseline, self.report)])

    def test_corrupt_merged_report_is_rejected_by_the_gate(self):
        self.write_report(self.report, "<coverage>")
        self.assert_result(self.enforce("--development-v1", "--merged", self.report), 7,
                           f"Fixture parser rejected {self.report}")
        self.assertEqual(self.calls(), [self.gate_call("--development-v1", self.baseline, self.report)])

    def assert_invalid_raw_report(self, content):
        report = "invalid report.xml"
        (self.caller / report).write_bytes(content)
        for profile in ((), ("--development-v1",)):
            with self.subTest(profile=profile):
                result = self.enforce(*profile, self.raw, report)
                self.assert_result(result, 1, f"Invalid Cobertura report '{report}'")
                self.assertEqual(self.calls(), [])

    def test_empty_raw_report_is_rejected_before_dotnet(self):
        self.assert_invalid_raw_report(b"")

    def test_foreign_xml_raw_report_is_rejected_before_dotnet(self):
        for content in (b"<foo/>", b"<foo><packages/></foo>"):
            with self.subTest(content=content):
                self.assert_invalid_raw_report(content)

    def test_binary_raw_report_is_rejected_before_dotnet(self):
        self.assert_invalid_raw_report(b"\xa3\x00\xc7\xe1\x04\xff")

    def test_truncated_raw_report_is_rejected_before_dotnet(self):
        self.assert_invalid_raw_report(b"<coverage><packages />")

    def test_non_utf8_raw_report_is_rejected_before_dotnet(self):
        for encoding in ("utf-16", "utf-16-le", "iso-8859-1"):
            with self.subTest(encoding=encoding):
                xml = f'<?xml version="1.0" encoding="{encoding}"?>\n<!-- café -->{COBERTURA}'
                self.assert_invalid_raw_report(xml.encode(encoding))

    def test_raw_report_requires_exactly_one_direct_packages_element(self):
        for children in ("", "<packages /><packages />", "<wrapper><packages /></wrapper>"):
            with self.subTest(children=children):
                self.assert_invalid_raw_report(f"<coverage>{children}</coverage>".encode("utf-8"))

    def test_duplicate_raw_report_paths_are_rejected_before_dotnet(self):
        alias = "raw alias.xml"
        (self.caller / alias).symlink_to(self.raw)
        (self.caller / "sub").mkdir()
        for path in (self.raw, f"./{self.raw}", alias, f"sub/../{self.raw}", str(self.caller / self.raw)):
            with self.subTest(path=path):
                self.assert_result(self.enforce(self.raw, path), 2, f"Duplicate report path: {path}")
                self.assertEqual(self.calls(), [])

    def test_ambiguous_raw_report_paths_are_rejected_before_dotnet(self):
        for name in ('report;other.xml', 'report,other.xml', 'report"quoted".xml', 'report*.xml', 'report?.xml',
                     'report[.xml', 'report].xml', 'report{.xml', 'report}.xml', ' report.xml', 'report.xml ',
                     'report\nextra.xml', 'report\tpart.xml', 'report\x01part.xml'):
            with self.subTest(name=name):
                report = self.write_report(name)
                self.assert_result(self.enforce(self.raw, report), 2, "cannot be passed literally to ReportGenerator")
                self.assertEqual(self.calls(), [])

    def merge_directory(self, merge_call):
        self.assertEqual(merge_call[0], "reportgenerator")
        target = Path(merge_call[2].removeprefix("-targetdir:"))
        self.assertEqual(target.parent, Path(self.env["TMPDIR"]))
        self.assertTrue(target.name.startswith("tmp."))
        self.addCleanup(shutil.rmtree, target, ignore_errors=True)
        return target

    def test_raw_merge_validates_each_report_and_preserves_quoting(self):
        second = self.write_coverlet_report("second 'report'.xml")
        self.assert_result(self.enforce("--development-v1", self.raw, second), 0)
        validation, merge, gate = self.calls()
        target = self.merge_directory(merge)
        self.assertEqual(validation, self.gate_call("--validate-reports", self.baseline, self.raw, second))
        self.assertEqual(merge, ["reportgenerator", f"-reports:{self.raw};{second}", f"-targetdir:{target}",
                                 "-reporttypes:Cobertura", "-verbosity:Verbose"])
        self.assertEqual(gate, self.gate_call("--development-v1", self.baseline, str(target / "Cobertura.xml")))
        self.assertFalse(target.exists())

    def test_full_raw_merge_accepts_repository_src_and_tools_roots(self):
        mixed = self.write_coverlet_report("mixed roots.xml", include_tools=True)
        self.assert_result(self.enforce(self.raw, mixed), 0, "parsed all 2 expected reports")
        merge, gate = self.calls()
        target = self.merge_directory(merge)
        self.assertEqual(gate, self.gate_call(self.baseline, str(target / "Cobertura.xml")))
        self.assertFalse(target.exists())

    def test_v1_raw_merge_still_rejects_source_roots_outside_src(self):
        mixed = self.write_coverlet_report("mixed roots.xml", include_tools=True)
        self.assert_result(
            self.enforce("--development-v1", self.raw, mixed), 7,
            f"Fixture parser rejected {mixed}: invalid coverage source roots",
        )
        self.assertEqual(self.calls(), [self.gate_call("--validate-reports", self.baseline, self.raw, mixed)])

    def test_raw_receipts_must_match_every_path_and_count_exactly(self):
        second = self.write_report("second.xml")
        first_path = str(self.caller / self.raw)
        second_path = str(self.caller / second)
        other_path = str(self.scratch / second)
        for receipts in ([first_path], [first_path, other_path], [first_path, first_path],
                         [first_path, second_path, second_path], []):
            with self.subTest(receipts=receipts):
                result = self.enforce(self.raw, second, FIXTURE_PARSE_RECEIPTS=json.dumps(receipts))
                self.assert_result(result, 1, "ReportGenerator input integrity failed")
                merge, = self.calls()
                self.assertFalse(self.merge_directory(merge).exists())

    def test_raw_merge_rejects_logged_errors_even_with_all_receipts(self):
        error = "2026-12-02T11:20:31: Error during reading report"
        result = self.enforce(self.raw, FIXTURE_MERGE_LOG=error)
        self.assert_result(result, 1, "ReportGenerator input integrity failed")
        self.assertIn(f"errors={[error]}; missing=[]; unexpected=[]", result.stderr)
        merge, = self.calls()
        self.assertFalse(self.merge_directory(merge).exists())

    def test_reportgenerator_failure_propagates_and_cleans_up_without_enforcing(self):
        self.assert_result(self.enforce(self.raw, FIXTURE_MERGE_STATUS="19"), 19)
        merge, = self.calls()
        self.assertFalse(self.merge_directory(merge).exists())

    def test_successful_merge_requires_non_empty_cobertura_output(self):
        for overrides in ({"FIXTURE_OMIT_MERGED": "1"}, {"FIXTURE_MERGED_CONTENT": ""}):
            with self.subTest(overrides=overrides):
                result = self.enforce(self.raw, **overrides)
                self.assert_result(result, 1, "ReportGenerator did not produce a non-empty Cobertura report")
                merge, = self.calls()
                self.assertFalse(self.merge_directory(merge).exists())

    def test_enforcement_failure_propagates_and_cleans_up_after_merge(self):
        self.assert_result(self.enforce(self.raw, FIXTURE_GATE_STATUS="23"), 23)
        merge, gate = self.calls()
        target = self.merge_directory(merge)
        self.assertEqual(gate, self.gate_call(self.baseline, str(target / "Cobertura.xml")))
        self.assertFalse(target.exists())


if __name__ == "__main__":
    unittest.main()
