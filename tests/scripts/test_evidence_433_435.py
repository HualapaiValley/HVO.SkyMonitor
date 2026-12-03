"""Offline contracts for the three Release evidence runners."""

import datetime
import hashlib
import json
import os
from pathlib import Path
import shutil
import signal
import stat
import subprocess
import sys
import tempfile
import time
import unittest


ROOT = Path(__file__).resolve().parents[2]
ISSUES = (433, 434, 435)
SOLUTION = "HVO.SkyMonitor.v9.slnx"
PROCESSING = "tests/HVO.SkyMonitor.Processing.Tests"
CAMERA = "tests/HVO.SkyMonitor.CameraAgent.Tests"
PROJECTS = {
    433: f"{PROCESSING}/HVO.SkyMonitor.Processing.Tests.csproj",
    434: f"{CAMERA}/HVO.SkyMonitor.CameraAgent.Tests.csproj",
    435: f"{CAMERA}/HVO.SkyMonitor.CameraAgent.Tests.csproj",
}
FILTERS = {
    433: (
        "HVO.SkyMonitor.Processing.Tests.Issue433LayeredPresentationPerformanceTests."
        "FullResolutionSyntheticMono8OldAndLayeredPathsEvidence"
    ),
    434: (
        "HVO.SkyMonitor.CameraAgent.Tests.Capture.Processing.DurableCaptureProcessingTests."
        "Issue434OfflineGalleryGenerationCacheConcurrencyAndMaterializationEvidence"
    ),
    435: (
        "HVO.SkyMonitor.CameraAgent.Tests.Issue435ProjectedScenePerformanceTests."
        "W1ProjectedSceneStagePersistRetrieveAndReconciliationEvidence"
    ),
}
RESULT_STEMS = {
    433: "issue-433-layered-presentation-performance",
    434: "issue-434-layered-gallery-performance",
    435: "issue-435-projected-scene-performance",
}
LEGACY_PATHS = (
    "src/HVO.SkyMonitor.Imaging/AnnotationRenderer.cs",
    "src/HVO.SkyMonitor.Imaging/WeatherCloudOverlayRenderer.cs",
    "src/HVO.SkyMonitor.Processing/BuiltInProcessingRecipes.cs",
    "src/HVO.SkyMonitor.Processing/WeatherCloudOverlayRecipe.cs",
    "src/HVO.SkyMonitor.Imaging/PresentationLayerPayload.cs",
)
DIRTY = {
    433: "Claimable issue #433 evidence requires a completely clean tracked and untracked/unignored worktree.",
    434: "Issue #434 evidence requires a completely clean worktree.",
    435: "Claimable issue #435 evidence requires a completely clean tracked and untracked/unignored worktree.",
}
CANCEL_SIGNALS = (signal.SIGHUP, signal.SIGINT, signal.SIGTERM)
BUILD_FLAGS = ["--configuration", "Release", "--no-restore", "--no-incremental", "-warnaserror"]

# The child models only the CLI boundary. Git, jq and artifact hashing run for real.
DOTNET_STUB = """#!/usr/bin/env python3
import hashlib
import json
import os
from pathlib import Path
import signal
import subprocess
import sys
import time

issue = int(os.environ["FIXTURE_ISSUE"])
state = Path(os.environ["FIXTURE_STATE"])
mode = os.environ.get("FIXTURE_MODE", "")
phase = sys.argv[1]

def wait_for(name):
    end = time.monotonic() + 12
    while not (state / name).exists():
        if time.monotonic() >= end:
            sys.exit(96)
        time.sleep(.01)

if phase == "worker":
    def stop_worker(signum, frame):
        (state / "worker-stopped").touch()
        sys.exit(0)
    signal.signal(signal.SIGTERM, stop_worker)
    (state / "worker-ready").touch()
    wait_for("release")
    sys.exit(0)

def block_phase():
    with subprocess.Popen([sys.executable, __file__, "worker"], stdin=subprocess.DEVNULL) as worker:
        def stop_dotnet(signum, frame):
            worker.wait(timeout=5)
            if os.environ.get("FIXTURE_FORCE_KILL") != "1":
                sys.exit(143)
        signal.signal(signal.SIGTERM, stop_dotnet)
        wait_for("worker-ready")
        pid = state / "dotnet-pid"
        pid.write_text(str(os.getpid()), encoding="ascii")
        pid.rename(state / f"{phase}-ready")
        wait_for("release")

keys = (
    "HVO_EVIDENCE_TRIAL", "HVO_EVIDENCE_REVISION",
    f"HVO_ISSUE{issue}_EVIDENCE", f"HVO_ISSUE{issue}_EVIDENCE_ROOT",
    f"HVO_ISSUE{issue}_BUILD_RECEIPT", "HVO_ISSUE433_BASELINE", "HVO_ISSUE433_CANDIDATE",
    "HVO_ISSUE434_PRODUCT_COMMIT",
)
with (state / "dotnet.jsonl").open("a", encoding="utf-8") as log:
    log.write(json.dumps({
        "argv": sys.argv[1:], "cwd": str(Path.cwd()), "tmpdir": os.environ["TMPDIR"],
        "environment": {key: os.environ[key] for key in keys if key in os.environ},
    }) + "\\n")

if phase == os.environ.get("FIXTURE_FAIL_STEP") and phase != "test":
    sys.exit(37)
if phase == "--version":
    print(os.environ.get("FIXTURE_SDK", "10.0.402"))
elif phase == "build":
    if mode == "block-build":
        block_phase()
    if mode != "missing-output":
        output = Path(os.environ["FIXTURE_OUTPUT"])
        output.mkdir(parents=True, exist_ok=True)
        if mode != "empty-output":
            (output / "test assembly.dll").write_bytes(b"fixture assembly")
            (output / "runtimes").mkdir(exist_ok=True)
            name = {"unusual-output": "fixture\\\\é.bin", "newline-output": "fixture\\nname.bin"}.get(
                mode, "fixture.bin")
            (output / "runtimes" / name).write_bytes(b"fixture dependency")
    if mode == "dirty-build":
        Path("global.json").write_text("{}", encoding="utf-8")
elif phase == "test":
    # Model the .NET test host's working directory after logging the CLI invocation.
    os.chdir(os.environ["FIXTURE_OUTPUT"])
    revision = os.environ["HVO_EVIDENCE_REVISION"]
    trial = os.environ["HVO_EVIDENCE_TRIAL"]
    directory = Path(os.environ[f"HVO_ISSUE{issue}_EVIDENCE_ROOT"]) / revision / "trials" / trial
    path = directory / os.environ["FIXTURE_RESULT"]
    if mode == "missing-result":
        sys.exit(0)
    if mode == "linked-result":
        target = state / "external-result"
        target.write_text("keep", encoding="utf-8")
        path.symlink_to(target)
        sys.exit(0)
    if issue != 434:
        receipt = Path(os.environ[f"HVO_ISSUE{issue}_BUILD_RECEIPT"])
        receipt_hash = hashlib.sha256(receipt.read_bytes()).hexdigest().upper()
    if issue == 433:
        boundary = dict(medianWallMilliseconds=1, p95WallMilliseconds=2, cpuMillisecondsPerOperation=0,
                        allocatedBytesPerOperation=100, minimumRssBeforeBytes=5,
                        maximumRssAfterBytes=10, operationsPerSecond=50)
        data = dict(schemaVersion="issue-433-layered-presentation-performance-v1", issue=433,
                    provenance=dict(evidenceHead=revision, buildReceiptSha256=receipt_hash),
                    correctness=dict(warmupOutputLengthAndSha256Equality=True,
                                     measuredIterationOutputLengthAndSha256Equality=True,
                                     baseUnchangedEveryIteration=True),
                    boundaries={name: boundary.copy() for name in (
                        "oldAnnotation", "oldWeather", "oldEndToEnd",
                        "newPayloadConstructionAndSerialization", "newMaterialization", "newEndToEnd")})
    elif issue == 434:
        timing = dict(measurements=15, medianMilliseconds=1, p95Milliseconds=2,
                      maximumMilliseconds=3, allocatedBytesPerOperation=0)
        data = dict(schemaVersion="issue-434-layered-gallery-performance-v1", revision=revision, trial=trial,
                    svg=dict(deterministicAcrossUncachedRequests=True, bytes=3111, elementCount=25),
                    concurrency=dict(sharedSingleFlightResult=True, readers=8, milliseconds=2),
                    materialization=dict(replayConverged=True, ByteLength=1024,
                                         milliseconds=2, replayMilliseconds=1),
                    uncached=timing, cached=timing.copy())
    else:
        data = dict(schemaVersion="issue-435-projected-scene-performance-v2", issue=435,
                    provenance=dict(headCommit=revision, buildReceipt=dict(sha256=receipt_hash)),
                    workload=dict(trialId=trial), throughput=dict(uniqueEndToEndProductsPerSecond=50),
                    correctness=dict(restartEqualityAllMeasuredProducts=True, duplicatePublicationConvergence={
                        "rowCount": 1, "payloadPathCount": 1, "sidecarPathCount": 1}),
                    reconciliation=dict(finalBacklog=0, drainMilliseconds=1),
                    latencyMilliseconds={name: dict(median=1, p95=2) for name in (
                        "stage", "publicationFilesystemAndSqlite", "freshRetrieval", "endToEnd")})
    if "FIXTURE_MUTATION" in os.environ:
        fields, value = json.loads(os.environ["FIXTURE_MUTATION"])
        owner = data
        for field in fields[:-1]:
            owner = owner[field]
        owner[fields[-1]] = value
    with path.open("x", encoding="utf-8") as result:
        if mode == "empty-result":
            sys.exit(0)
        if mode in ("malformed-result", "block-test") or os.environ.get("FIXTURE_FAIL_STEP") == "test":
            result.write("{")
        else:
            document = json.dumps(data)
            if mode == "overflow-result":
                document = document.replace("Infinity", "1e500")
            result.write(document)
            if mode == "two-results":
                result.write("\\n" + document)
    if mode == "block-test":
        if issue == 435:
            (directory / "work").mkdir()
        block_phase()
        sys.exit(71)
    if os.environ.get("FIXTURE_FAIL_STEP") == "test":
        sys.exit(71)
    if issue != 434:
        print(f"Issue #{issue} evidence: {path.absolute()}")
elif phase not in ("clean", "restore"):
    sys.exit(97)
"""


def digest(data):
    return hashlib.sha256(data).hexdigest()


def reset_child_signals():
    for interrupt in CANCEL_SIGNALS:
        signal.signal(interrupt, signal.SIG_DFL)
    signal.pthread_sigmask(signal.SIG_UNBLOCK, CANCEL_SIGNALS)


class Fixture:
    """Give each invocation a closed PATH and a fresh local Git history."""

    def __init__(self, directory, issue, product_paths=()):
        self.directory = directory
        self.issue = issue
        self.repo = self.directory / "repo with spaces"
        self.tools = self.directory / "tools"
        self.tmp = (self.directory / "temporary files").resolve()
        self.tmp_link = self.directory / "temporary alias"
        self.tmp_link.symlink_to(self.tmp, target_is_directory=True)
        self.outside = self.directory / "outside"
        self.evidence = self.directory / "evidence files"
        self.runner_name = f"evidence:issue-{issue}"
        self.runner = self.repo / "scripts" / self.runner_name
        self.project = self.repo / PROJECTS[issue]
        self.output = self.project.parent / "bin" / "Release" / "net10.0"
        self.result_name = f"{RESULT_STEMS[issue]}.json"
        self.receipt_name = f"issue-{issue}-build-receipt.json"
        for path in (self.repo, self.tools, self.tmp, self.outside):
            path.mkdir()
        self.env = {
            "PATH": str(self.tools),
            "TMPDIR": str(self.tmp),
            "LC_ALL": "C",
            "CDPATH": str(self.outside),
            "PYTHONWARNINGS": os.environ.get("PYTHONWARNINGS", ""),
            "GIT_CONFIG_NOSYSTEM": "1",
            "GIT_CONFIG_GLOBAL": os.devnull,
            "GIT_ATTR_NOSYSTEM": "1",
            "GIT_AUTHOR_NAME": "Evidence Fixture",
            "GIT_COMMITTER_NAME": "Evidence Fixture",
            "GIT_AUTHOR_EMAIL": "fixture@example.invalid",
            "GIT_COMMITTER_EMAIL": "fixture@example.invalid",
            "FIXTURE_ISSUE": str(issue),
            "FIXTURE_STATE": str(self.directory),
            "FIXTURE_OUTPUT": str(self.output),
            "FIXTURE_RESULT": self.result_name,
            f"HVO_ISSUE{issue}_EVIDENCE_ROOT": str(self.evidence),
            "HVO_EVIDENCE_TRIAL": "contract_1",
        }
        for tool in ("bash", "cat", "cut", "date", "dirname", "find", "git", "jq", "ln",
                     "mkdir", "perl", "readlink", "rm", "rmdir", "sha256sum", "shasum",
                     "sleep", "sort", "stat", "tr", "wc"):
            executable = shutil.which(tool)
            if executable:
                (self.tools / tool).symlink_to(Path(executable).resolve())
        for tool in ("git", "jq", "bash"):
            if not (self.tools / tool).is_file():
                raise RuntimeError(f"{tool} is required by the offline contract tests.")
        (self.tools / "python3").symlink_to(Path(sys.executable).resolve())
        self.write_executable(self.tools / "dotnet", DOTNET_STUB)
        self.git_tool = (self.tools / "git").resolve()

        self.git("init", "-q", "--template=")
        self.write(".gitignore", "bin/\nobj/\n/TestResults/\n/-relative evidence/\n")
        self.write("global.json", '{"sdk":{"version":"10.0.402"}}\n')
        self.write("Directory.Build.props")
        self.write("Directory.Packages.props")
        self.write(SOLUTION)
        self.write(PROJECTS[433])
        self.write(PROJECTS[435])
        for name in LEGACY_PATHS:
            self.write(name)
        for component in ("AgentCore", "Astronomy", "CameraAgent.Common", "CameraAgent"):
            self.write(f"src/HVO.SkyMonitor.{component}/source with spaces.cs")
        self.write("tests/HVO.SkyMonitor.Imaging.Tests/source.cs")
        self.write("tests/HVO.SkyMonitor.CameraAgent.AcceptanceTests/source.cs")
        self.baseline = self.commit("baseline")
        self.git("update-ref", "refs/remotes/origin/main", self.baseline)
        self.git("tag", "fixture-baseline")
        self.write("src/HVO.SkyMonitor.CameraAgent/product.cs", "changed product\n")
        for path in product_paths:
            self.write(path, "changed product\n")
        self.product = self.commit("product")
        self.git("tag", "fixture-product")
        self.runner.parent.mkdir()
        shutil.copy2(ROOT / "scripts" / self.runner_name, self.runner)
        if issue != 434:
            self.write(f"docs/validation/issue-{issue}-runtime-signals.json")
        if issue == 433:
            self.write(f"{PROCESSING}/Issue433LayeredPresentationPerformanceTests.cs")
            self.env.update(HVO_ISSUE433_BASELINE="refs/tags/fixture-baseline",
                            HVO_ISSUE433_CANDIDATE="refs/tags/fixture-product")
        if issue == 434:
            self.env["HVO_ISSUE434_PRODUCT_COMMIT"] = "refs/tags/fixture-product"
        self.head = self.commit("evidence")

    def git_bytes(self, *args):
        result = subprocess.run([self.git_tool, *args], cwd=self.repo, env=self.env,
                                stdin=subprocess.DEVNULL, capture_output=True, check=True, timeout=5)
        return result.stdout

    def git(self, *args):
        return self.git_bytes(*args).decode().rstrip("\n")

    def commit(self, label):
        self.git("add", "-A")
        self.git("commit", "-qm", label)
        return self.git("rev-parse", "HEAD")

    def write(self, relative, data="fixture\n"):
        path = self.repo / relative
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(data, encoding="utf-8")

    @staticmethod
    def write_executable(path, source):
        path.write_text(source, encoding="utf-8")
        path.chmod(0o755)

    def proxy(self, tool, body):
        path = self.tools / tool
        if path.is_symlink():
            self.env[f"REAL_{tool.upper()}"] = str(path.resolve())
            path.unlink()
        self.write_executable(path, "#!/usr/bin/env bash\nset -euo pipefail\n" + body + "\n")

    def run(self, *args, runner=None, cwd=None):
        return subprocess.run([runner or self.runner, *args], cwd=cwd or self.repo, env=self.env,
                              stdin=subprocess.DEVNULL, text=True, capture_output=True, timeout=8,
                              preexec_fn=reset_child_signals)

    def start(self, *, umask=-1):
        return subprocess.Popen([self.runner], cwd=self.repo, env=self.env, stdin=subprocess.DEVNULL,
                                stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True,
                                start_new_session=True, preexec_fn=reset_child_signals, umask=umask)

    def trial(self, name=None):
        return self.evidence / self.head / "trials" / (name or self.env["HVO_EVIDENCE_TRIAL"])

    def calls(self):
        log = self.directory / "dotnet.jsonl"
        return [json.loads(line) for line in log.read_text(encoding="utf-8").splitlines()] if log.exists() else []


class EvidenceContracts(unittest.TestCase):
    def fixture(self, issue, product_paths=()):
        private = Path(tempfile.mkdtemp(prefix="evidence contract ")).resolve()
        self.addCleanup(shutil.rmtree, private)
        return Fixture(private, issue, product_paths)

    def assert_exit(self, result, status, diagnostic=""):
        self.assertEqual((result.returncode, result.stderr), (status, diagnostic), result.stdout)

    def assert_no_trial(self, fixture):
        self.assertFalse(fixture.trial().exists())
        self.assertEqual(list(fixture.tmp.iterdir()), [])

    def assert_artifacts(self, fixture, names, trial=None):
        expected = sorted(names)
        self.assertEqual(sorted(path.name for path in (trial or fixture.trial()).iterdir()), expected)
        self.assertEqual(list(fixture.tmp.iterdir()), [])

    def expected_calls(self, issue):
        project = PROJECTS[issue]
        build = [
            ["clean", SOLUTION, "--configuration", "Release"],
            ["restore", SOLUTION if issue == 433 else project],
        ] if issue != 434 else []
        build += [["build", SOLUTION if issue == 433 else project, *BUILD_FLAGS], ["--version"]]
        options = ["--configuration", "Release", "--no-build"] if issue == 434 else [
            "--no-build", "--configuration", "Release"]
        return build + [["test", project, *options, "--filter", f"FullyQualifiedName={FILTERS[issue]}"]]

    def assert_receipt(self, fixture, trial):
        issue = fixture.issue
        received = json.loads((trial / fixture.receipt_name).read_bytes())
        build_started = received.pop("buildStartedUtc")
        build_completed = received.pop("buildCompletedUtc")
        for timestamp in (build_started, build_completed):
            self.assertRegex(timestamp, r"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\.\d{3}Z$")
        self.assertLess(datetime.datetime.fromisoformat(build_started.replace("Z", "+00:00")),
                        datetime.datetime.fromisoformat(build_completed.replace("Z", "+00:00")))

        paths = fixture.git_bytes("ls-files", "-z").decode().strip("\0").split("\0")
        roots = {
            433: ("AgentCore", "Astronomy", "Imaging", "Processing"),
            434: ("CameraAgent", "CameraAgent.Common"),
            435: ("AgentCore", "Astronomy", "Processing", "CameraAgent", "CameraAgent.Common"),
        }[issue]
        source_prefixes = tuple(f"src/HVO.SkyMonitor.{name}/" for name in roots)
        if issue == 433:
            source_prefixes += (f"{PROCESSING}/", "tests/HVO.SkyMonitor.Imaging.Tests/")
        else:
            source_prefixes += (f"{CAMERA}/",)
        if issue == 434:
            source_prefixes += ("tests/HVO.SkyMonitor.CameraAgent.AcceptanceTests/",)
        fixed_sources = [f"scripts/{fixture.runner_name}", "global.json",
                         "Directory.Build.props", "Directory.Packages.props"]
        if issue != 434:
            fixed_sources.append(f"docs/validation/issue-{issue}-runtime-signals.json")
        if issue == 433:
            fixed_sources.append(SOLUTION)
        sources = [p for p in paths if p in fixed_sources or p.startswith(source_prefixes)]

        def inventory(base, names):
            manifest = []
            for relative in sorted(names):
                content = (base / relative).read_bytes()
                size = "" if issue == 434 else f"{len(content)}\t"
                manifest.append(f"{relative}\t{size}{digest(content).upper()}\n")
            return digest("".join(manifest).encode()).upper()

        def diff(start, end):
            return digest(fixture.git_bytes("diff", "--binary", f"{start}...{end}")).upper()

        expected = dict(schemaVersion=f"issue-{issue}-build-receipt-v1", trial=trial.name,
                        sdkVersion="10.0.402", configuration="Release", project=PROJECTS[issue])
        if issue == 433:
            proofs = []
            for path in LEGACY_PATHS:
                blob = fixture.git("rev-parse", f"{fixture.baseline}:{path}")
                proofs.append(dict(path=path, baselineBlob=blob, candidateProductBlob=blob,
                                   evidenceHeadBlob=blob, identical=True))
            expected.update(
                evidenceHead=fixture.head, evidenceHeadTree=fixture.git("rev-parse", "HEAD^{tree}"),
                candidateProductCommit=fixture.product,
                candidateProductTree=fixture.git("rev-parse", f"{fixture.product}^{{tree}}"),
                baselineCommit=fixture.baseline, baselineTree=fixture.git("rev-parse", f"{fixture.baseline}^{{tree}}"),
                baselineToCandidateProductDiffSha256=diff(fixture.baseline, fixture.product),
                candidateToEvidenceHarnessDiffSha256=diff(fixture.product, fixture.head),
                measuredSourceInventoryFileCount=len(sources), measuredSourceInventorySha256=inventory(fixture.repo, sources),
                legacyBlobProofs=proofs,
            )
        elif issue == 434:
            expected.update(
                evidenceHead=fixture.head, evidenceTree=fixture.git("rev-parse", "HEAD^{tree}"),
                productCommit=fixture.product, productTree=fixture.git("rev-parse", f"{fixture.product}^{{tree}}"),
                harnessDiffSha256=diff(fixture.product, fixture.head),
                sourceInventorySha256=inventory(fixture.repo, sources), sourceInventoryFileCount=len(sources),
            )
        else:
            command = " && ".join("dotnet " + " ".join(call) for call in self.expected_calls(issue)[:3])
            expected.update(
                headCommit=fixture.head, headTree=fixture.git("rev-parse", "HEAD^{tree}"), mergeBase=fixture.baseline,
                sourceDiffSha256=diff(fixture.baseline, fixture.head),
                measuredSourceTreeSha256=inventory(fixture.repo, sources), measuredSourceFileCount=len(sources),
                command=command, outputDirectory=str(fixture.output),
            )
        if issue != 434:
            outputs = [p.relative_to(fixture.output).as_posix() for p in fixture.output.rglob("*") if p.is_file()]
            self.assertEqual(len(outputs), 2)
            expected.update(runtimeOutputFileCount=2, runtimeOutputSetSha256=inventory(fixture.output, outputs))
        self.assertEqual(received, expected)

    def assert_success(self, fixture, result, trial=None, printed_trial=None):
        issue = fixture.issue
        trial = trial or fixture.trial()
        self.assert_exit(result, 0)
        self.assert_artifacts(fixture, [fixture.receipt_name, fixture.result_name], trial=trial)
        self.assert_receipt(fixture, trial)
        data = json.loads((trial / fixture.result_name).read_bytes())
        version = 2 if issue == 435 else 1
        self.assertEqual(data["schemaVersion"], f"{RESULT_STEMS[issue]}-v{version}")
        if issue == 434:
            self.assertEqual((data["revision"], data["trial"]), (fixture.head, trial.name))
            self.assertEqual(result.stdout, f"{printed_trial or trial}\n")
        else:
            self.assertEqual(result.stdout, f"Issue #{issue} evidence: {trial / fixture.result_name}\n")
        calls = fixture.calls()
        self.assertEqual([call["argv"] for call in calls], self.expected_calls(issue))
        self.assertEqual([call["cwd"] for call in calls], [str(fixture.repo)] * len(calls))
        self.assertEqual([call["tmpdir"] for call in calls], [fixture.env["TMPDIR"]] * len(calls))
        binding = calls[-1]["environment"]
        root_key = f"HVO_ISSUE{issue}_EVIDENCE_ROOT"
        self.assertEqual(binding[root_key], str(fixture.evidence))
        self.assertEqual(binding[f"HVO_ISSUE{issue}_EVIDENCE"], "1")
        self.assertEqual(binding["HVO_EVIDENCE_REVISION"], fixture.head)
        self.assertEqual(binding["HVO_EVIDENCE_TRIAL"], trial.name)
        if issue != 434:
            self.assertEqual(binding[f"HVO_ISSUE{issue}_BUILD_RECEIPT"], str(trial / fixture.receipt_name))
        if issue == 433:
            self.assertEqual(binding["HVO_ISSUE433_BASELINE"], fixture.baseline)
            self.assertEqual(binding["HVO_ISSUE433_CANDIDATE"], fixture.product)
        self.assertEqual(fixture.git("status", "--porcelain", "--untracked-files=all"), "")

    def test_help_and_rejected_arguments_from_outside_git(self):
        for issue in ISSUES:
            fixture = self.fixture(issue)
            env_help = {
                433: ", HVO_ISSUE433_BASELINE, HVO_ISSUE433_CANDIDATE",
                434: ", HVO_ISSUE434_PRODUCT_COMMIT",
                435: "",
            }[issue]
            usage = (f"Usage: scripts/{fixture.runner_name} [-h|--help]\n"
                     "Run the Release evidence test from a clean checkout.\n"
                     "Optional environment settings (empty values use defaults)\n"
                     "  HVO_EVIDENCE_REVISION, HVO_EVIDENCE_TRIAL\n"
                     f"  HVO_ISSUE{issue}_EVIDENCE_ROOT{env_help}\n")
            for option in ("--help", "-h"):
                with self.subTest(issue=issue, option=option):
                    result = fixture.run(option, cwd=fixture.outside)
                    self.assert_exit(result, 0)
                    self.assertEqual(result.stdout, usage)
            for args in (("--unknown",), ("--trial",), ("--trial", ""), ("--help", "--help"),
                         ("-h", "unexpected"), ("--",), ("",), ("unexpected",)):
                with self.subTest(issue=issue, args=args):
                    result = fixture.run(*args, cwd=fixture.outside)
                    self.assert_exit(result, 2, f"Issue #{issue}: expected no arguments or a single --help.\n")
                    self.assertEqual(result.stdout, "")
            self.assertEqual(fixture.calls(), [])
            self.assert_no_trial(fixture)

    def test_release_calls_and_artifacts_via_linked_checkout_and_tmp(self):
        for issue in ISSUES:
            with self.subTest(issue=issue):
                fixture = self.fixture(issue)
                checkout_alias = fixture.outside / "checkout alias"
                checkout_alias.symlink_to(fixture.repo, target_is_directory=True)
                launch = fixture.outside / "launch evidence"
                launch.symlink_to(Path(checkout_alias.name) / "scripts" / fixture.runner_name)
                fixture.evidence.mkdir()
                evidence_alias = fixture.outside / "evidence alias"
                evidence_alias.symlink_to(fixture.evidence, target_is_directory=True)
                fixture.evidence = evidence_alias
                fixture.env[f"HVO_ISSUE{issue}_EVIDENCE_ROOT"] = str(evidence_alias)
                fixture.env["TMPDIR"] = str(fixture.tmp_link)
                fixture.env["HVO_EVIDENCE_TRIAL"] = "Ab_9-" + "z" * 59
                self.assert_success(fixture, fixture.run(runner=launch, cwd=fixture.outside))

    def test_bsd_tool_fallbacks_and_default_environment(self):
        for issue in ISSUES:
            with self.subTest(issue=issue):
                fixture = self.fixture(issue)
                fixture.env.update(HVO_EVIDENCE_TRIAL="", HVO_EVIDENCE_REVISION="")
                fixture.evidence = fixture.repo / "TestResults" / f"issue-{issue}"
                fixture.env[f"HVO_ISSUE{issue}_EVIDENCE_ROOT"] = ""
                (fixture.tools / "sha256sum").unlink(missing_ok=True)
                fixture.proxy("date", "printf '%s' '20260101T123456%3NZ'")
                result = fixture.run()
                self.assert_exit(result, 0)
                trials = list((fixture.evidence / fixture.head / "trials").iterdir())
                self.assertEqual(len(trials), 1)
                self.assertRegex(trials[0].name, r"^\d{8}T\d{9}Z-\d+$")
                self.assert_success(fixture, result, trials[0])

    def test_relative_invocation_passes_absolute_paths_to_test_host(self):
        for issue in ISSUES:
            with self.subTest(issue=issue):
                fixture = self.fixture(issue)
                relative = Path("-relative evidence")
                fixture.env[f"HVO_ISSUE{issue}_EVIDENCE_ROOT"] = str(relative)
                fixture.evidence = fixture.repo / relative
                result = fixture.run(fixture.runner_name, runner=fixture.tools / "bash", cwd=fixture.runner.parent)
                self.assert_success(fixture, result, printed_trial=fixture.trial().relative_to(fixture.repo))

    def test_worktree_revision_and_trial_preflight(self):
        for issue in ISSUES:
            with self.subTest(issue=issue):
                fixture = self.fixture(issue)
                for trial in ("bad trial", "../escape", "é", "x" * 65, "a\tb", "a\nb"):
                    with self.subTest(trial=trial):
                        fixture.env["HVO_EVIDENCE_TRIAL"] = trial
                        self.assert_exit(fixture.run(), 1, "HVO_EVIDENCE_TRIAL is invalid.\n")
                fixture.env["HVO_EVIDENCE_TRIAL"] = "contract_1"
                fixture.env["HVO_EVIDENCE_REVISION"] = fixture.baseline
                label = "HEAD" if issue == 435 else "evidence HEAD"
                self.assert_exit(fixture.run(), 1, f"HVO_EVIDENCE_REVISION must equal {label}.\n")
                del fixture.env["HVO_EVIDENCE_REVISION"]
                fixture.write("stray file")
                self.assert_exit(fixture.run(), 1, DIRTY[issue] + "\n")
                (fixture.repo / "stray file").unlink()
                fixture.write("global.json", "{}")
                self.assert_exit(fixture.run(), 1, DIRTY[issue] + "\n")
                self.assertEqual(fixture.calls(), [])
                self.assert_no_trial(fixture)

    def test_issue_435_requires_global_json(self):
        fixture = self.fixture(435)
        (fixture.repo / "global.json").unlink()
        fixture.head = fixture.commit("missing SDK pin")
        self.assert_exit(fixture.run(), 1, "global.json is missing.\n")
        self.assertEqual(fixture.calls(), [])
        self.assert_no_trial(fixture)

    def test_product_binding_refuses_wrong_parent_nonancestor_and_extra_paths(self):
        for issue, key in ((433, "HVO_ISSUE433_CANDIDATE"), (434, "HVO_ISSUE434_PRODUCT_COMMIT")):
            with self.subTest(issue=issue):
                fixture = self.fixture(issue)
                if issue == 433:
                    fixture.env["HVO_ISSUE433_BASELINE"] = fixture.product
                    self.assert_exit(fixture.run(), 1, "Issue #433 candidate product parent must exactly equal "
                                     f"baseline {fixture.product}; actual {fixture.baseline}.\n")
                    fixture.env["HVO_ISSUE433_BASELINE"] = fixture.baseline
                product_tree = fixture.git("rev-parse", f"{fixture.product}^{{tree}}")
                side = fixture.git("commit-tree", product_tree, "-p", fixture.baseline, "-m", "side product")
                product_ref = fixture.env[key]
                fixture.env[key] = side
                label = "candidate product" if issue == 433 else "product commit"
                self.assert_exit(fixture.run(), 1, f"Issue #{issue} {label} must be an ancestor of evidence HEAD.\n")
                fixture.env[key] = product_ref
                fixture.write("unexpected")
                fixture.head = fixture.commit("unrelated path")
                binding = "the three issue #433 evidence files" if issue == 433 else "the issue #434 runner binding"
                self.assert_exit(fixture.run(), 1, f"Candidate-to-evidence diff must contain exactly {binding}.\n")
                self.assertEqual(fixture.calls(), [])
                self.assert_no_trial(fixture)

    def test_evidence_path_allowlists_reject_correct_count_with_wrong_path(self):
        for issue in (433, 434):
            with self.subTest(issue=issue):
                fixture = self.fixture(issue)
                if issue == 433:
                    (fixture.repo / PROCESSING / "Issue433LayeredPresentationPerformanceTests.cs").unlink()
                else:
                    # Keep the runner available to execute without counting it in the evidence diff.
                    fixture.git("rm", "--cached", f"scripts/{fixture.runner_name}")
                    fixture.write(".git/info/exclude", f"/scripts/{fixture.runner_name}\n")
                unexpected = "src/HVO.SkyMonitor.Processing/unexpected.cs"
                fixture.write(unexpected)
                fixture.head = fixture.commit("replace approved evidence path")
                self.assert_exit(fixture.run(), 1, f"Unexpected candidate-to-evidence path: {unexpected}\n")
                self.assertEqual(fixture.calls(), [])
                self.assert_no_trial(fixture)

    def test_issue_433_rejects_changed_legacy_source_blob(self):
        path = LEGACY_PATHS[0]
        fixture = self.fixture(433, product_paths=(path,))
        self.assert_exit(fixture.run(), 1, f"Legacy source blob changed: {path}\n")
        self.assertEqual(fixture.calls(), [])
        self.assert_no_trial(fixture)

    def test_revision_options_are_terminated_before_resolving_commit(self):
        for issue, key in ((433, "HVO_ISSUE433_BASELINE"), (433, "HVO_ISSUE433_CANDIDATE"),
                           (434, "HVO_ISSUE434_PRODUCT_COMMIT")):
            with self.subTest(issue=issue, variable=key):
                fixture = self.fixture(issue)
                fixture.env[key] = "--all"
                fixture.proxy("git", """
if [[ "$1" == rev-parse && "$2" == --verify ]]; then
  printf '%s\\0' "$@" > "$FIXTURE_STATE/revision-args"
fi
exec "$REAL_GIT" "$@"
""")
                result = fixture.run()
                self.assertEqual(result.returncode, 128, result.stderr)
                self.assertTrue(result.stderr.endswith(f"Issue #{issue}: git rev-parse failed (exit 128).\n"),
                                result.stderr)
                self.assertEqual((fixture.directory / "revision-args").read_bytes(),
                                 b"rev-parse\0--verify\0--end-of-options\0--all^{commit}\0")
                self.assertEqual(fixture.calls(), [])
                self.assert_no_trial(fixture)

    def test_merge_base_errors_propagate_instead_of_reporting_nonancestor(self):
        for issue in (433, 434):
            with self.subTest(issue=issue):
                fixture = self.fixture(issue)
                fixture.proxy("git", """
if [[ "$1" == merge-base && "$2" == --is-ancestor ]]; then exit 37; fi
exec "$REAL_GIT" "$@"
""")
                self.assert_exit(fixture.run(), 37, f"Issue #{issue}: git merge-base failed (exit 37).\n")
                self.assertEqual(fixture.calls(), [])
                self.assert_no_trial(fixture)

    def test_failed_git_status_and_partial_diff_fail_closed(self):
        for issue in ISSUES:
            with self.subTest(issue=issue):
                fixture = self.fixture(issue)
                fixture.proxy("git", 'if [[ "$1" == status ]]; then exit 37; fi\nexec "$REAL_GIT" "$@"')
                self.assert_exit(fixture.run(), 37, f"Issue #{issue}: git status failed (exit 37).\n")
                self.assertEqual(fixture.calls(), [])
                self.assert_no_trial(fixture)
                if issue != 435:
                    fixture.proxy("git", """
if [[ "$1" == diff && "$2" == --name-only ]]; then
  "$REAL_GIT" "$@"
  exit 39
fi
exec "$REAL_GIT" "$@"
""")
                    self.assert_exit(fixture.run(), 39, f"Issue #{issue}: git diff failed (exit 39).\n")
                    self.assertEqual(fixture.calls(), [])
                    self.assert_no_trial(fixture)

    def test_inventory_tool_failure_does_not_publish(self):
        for issue in ISSUES:
            for script, output, expected in (
                ("sha256sum", "exit 44", (44, f"Issue #{issue}: sha256sum failed (exit 44).\n")),
                ("sha256sum", "exit 0", (1, f"Issue #{issue}: invalid SHA-256 output.\n")),
                ("git", 'if [[ "$1" == ls-files ]]; then "$REAL_GIT" "$@"; exit 39; fi\nexec "$REAL_GIT" "$@"',
                 (39, f"Issue #{issue}: git ls-files failed (exit 39).\n")),
            ):
                with self.subTest(issue=issue, tool=script, status=expected[0]):
                    fixture = self.fixture(issue)
                    fixture.proxy(script, output)
                    self.assert_exit(fixture.run(), *expected)
                    self.assertNotIn("test", [call["argv"][0] for call in fixture.calls()])
                    self.assert_no_trial(fixture)

    def test_inventory_uses_literal_paths_and_c_collation_with_ascii_trial_names(self):
        locales = subprocess.run(["locale", "-a"], check=True, text=True, capture_output=True, timeout=5).stdout
        utf8 = next((name for name in locales.splitlines() if name.lower().replace("-", "") == "en_us.utf8"), None)
        for issue in ISSUES:
            with self.subTest(issue=issue):
                source = "src/HVO.SkyMonitor.Processing" if issue == 433 else "src/HVO.SkyMonitor.CameraAgent"
                fixture = self.fixture(issue, product_paths=(f"{source}/Z track é\\literal.cs", f"{source}/a track.cs"))
                fixture.env["LC_ALL"] = utf8 or "POSIX"
                if utf8 is None:
                    fixture.proxy("sort", """
if [[ "$LC_ALL" != C ]]; then set -- -f "$@"; fi
exec "$REAL_SORT" "$@"
""")
                for trial in ("café", "A９"):
                    with self.subTest(trial=trial):
                        fixture.env["HVO_EVIDENCE_TRIAL"] = trial
                        self.assert_exit(fixture.run(), 1, "HVO_EVIDENCE_TRIAL is invalid.\n")
                        self.assert_no_trial(fixture)
                self.assertEqual(fixture.calls(), [])
                fixture.env["HVO_EVIDENCE_TRIAL"] = "ASCII_9-trial"
                fixture.env["FIXTURE_MODE"] = "unusual-output"
                self.assert_success(fixture, fixture.run())

    def test_inventory_rejects_record_separators(self):
        for issue in ISSUES:
            source = "src/HVO.SkyMonitor.Processing" if issue == 433 else "src/HVO.SkyMonitor.CameraAgent"
            for separator in ("\t", "\n"):
                with self.subTest(issue=issue, separator=separator):
                    fixture = self.fixture(issue, product_paths=(f"{source}/split{separator}name.cs",))
                    self.assert_exit(fixture.run(), 1, "Unsupported inventory path.\n")
                    self.assert_no_trial(fixture)
        for issue in (433, 435):
            with self.subTest(issue=issue, mode="newline-output"):
                fixture = self.fixture(issue)
                fixture.env["FIXTURE_MODE"] = "newline-output"
                self.assert_exit(fixture.run(), 1, "Unsupported inventory path.\n")
                self.assert_no_trial(fixture)

    def test_build_step_errors_and_dirty_build_preserve_no_partial_receipt(self):
        for issue in ISSUES:
            phases = [call[0] for call in self.expected_calls(issue)[:-1]]
            for index, phase in enumerate(phases):
                with self.subTest(issue=issue, phase=phase):
                    fixture = self.fixture(issue)
                    fixture.env["FIXTURE_FAIL_STEP"] = phase
                    self.assert_exit(fixture.run(), 37, f"Issue #{issue}: dotnet {phase} failed (exit 37).\n")
                    self.assertEqual([call["argv"][0] for call in fixture.calls()], phases[:index + 1])
                    self.assert_no_trial(fixture)
            for mode, diagnostic in (
                ("dirty-build", "Worktree changed during the evidence build." if issue == 434
                 else "Worktree changed during evidence build."),
                ("invalid-sdk", f"Issue #{issue}: invalid .NET SDK version."),
                ("status-error", f"Issue #{issue}: git status failed (exit 37)."),
            ):
                with self.subTest(issue=issue, mode=mode):
                    fixture = self.fixture(issue)
                    fixture.env["FIXTURE_MODE"] = mode
                    if mode == "invalid-sdk":
                        fixture.env["FIXTURE_SDK"] = ""
                    if mode == "status-error":
                        fixture.proxy("git", """
if [[ "$1" == status && -e "$FIXTURE_STATE/dotnet.jsonl" ]]; then exit 37; fi
exec "$REAL_GIT" "$@"
""")
                    self.assert_exit(fixture.run(), 37 if mode == "status-error" else 1, diagnostic + "\n")
                    self.assertEqual([call["argv"][0] for call in fixture.calls()], phases)
                    self.assert_no_trial(fixture)

    def test_missing_empty_and_failed_release_inventory(self):
        for issue in (433, 435):
            for mode, diagnostic in (("missing-output", "Release output is missing"),
                                     ("empty-output", "Release output inventory is empty")):
                with self.subTest(issue=issue, mode=mode):
                    fixture = self.fixture(issue)
                    fixture.env["FIXTURE_MODE"] = mode
                    self.assert_exit(fixture.run(), 1, f"{diagnostic}: {fixture.output}\n")
                    self.assert_no_trial(fixture)
            with self.subTest(issue=issue, mode="failed-find"):
                fixture = self.fixture(issue)
                fixture.proxy("find", '"$REAL_FIND" "$@"\nexit 38')
                self.assert_exit(fixture.run(), 38, f"Issue #{issue}: find . failed (exit 38).\n")
                self.assert_no_trial(fixture)

    def test_receipt_publication_never_leaves_partial_output(self):
        for issue in ISSUES:
            for action, status, diagnostic in (
                ("printf '{'; exit 42", 42, f"Issue #{issue}: jq -n failed (exit 42)."),
                ("exit 0", 1, f"Issue #{issue}: build receipt is empty."),
            ):
                with self.subTest(issue=issue, jq_action=action):
                    fixture = self.fixture(issue)
                    fixture.proxy("jq", f"""
if [[ "$1" == -n ]]; then {action}; fi
exec "$REAL_JQ" "$@"
""")
                    self.assert_exit(fixture.run(), status, diagnostic + "\n")
                    self.assert_no_trial(fixture)
            with self.subTest(issue=issue, tool="ln"):
                fixture = self.fixture(issue)
                fixture.proxy("ln", f"""
jq -e '.schemaVersion == "issue-{issue}-build-receipt-v1"' "$2" >/dev/null
[[ ! -e "$3/{fixture.receipt_name}" ]]
exit 46
""")
                diagnostic = f"Issue #{issue}: ln -- failed (exit 46).\n"
                self.assert_exit(fixture.run(), 46, diagnostic)
                self.assert_no_trial(fixture)

    def test_failed_test_keeps_receipt_and_removes_partial_result(self):
        for issue in ISSUES:
            with self.subTest(issue=issue):
                fixture = self.fixture(issue)
                fixture.env["FIXTURE_FAIL_STEP"] = "test"
                self.assert_exit(fixture.run(), 71, f"Issue #{issue}: dotnet test failed (exit 71).\n")
                self.assert_artifacts(fixture, [fixture.receipt_name])
                self.assert_receipt(fixture, fixture.trial())

    def test_failed_build_releases_trial_for_retry(self):
        for issue in ISSUES:
            with self.subTest(issue=issue):
                fixture = self.fixture(issue)
                fixture.env["FIXTURE_FAIL_STEP"] = "build"
                self.assert_exit(fixture.run(), 37, f"Issue #{issue}: dotnet build failed (exit 37).\n")
                self.assert_no_trial(fixture)
                del fixture.env["FIXTURE_FAIL_STEP"]
                (fixture.directory / "dotnet.jsonl").unlink()
                self.assert_success(fixture, fixture.run())

    def test_missing_empty_linked_malformed_and_multiple_results(self):
        for issue in ISSUES:
            for mode in ("missing-result", "empty-result", "linked-result", "malformed-result", "two-results"):
                with self.subTest(issue=issue, mode=mode):
                    fixture = self.fixture(issue)
                    fixture.env["FIXTURE_MODE"] = mode
                    diagnostic = f"Issue #{issue} performance result is missing.\n"
                    status = 1
                    if mode in ("malformed-result", "two-results"):
                        diagnostic = f"Issue #{issue} performance result is invalid: {fixture.trial() / fixture.result_name}\n"
                    if mode == "malformed-result":
                        # Keep jq's parse-error status, which differs between jq releases.
                        bad_json = fixture.directory / "parse-error.json"
                        bad_json.write_text("{", encoding="utf-8")
                        parsed = subprocess.run([fixture.tools / "jq", "-e", ".", bad_json],
                                                stdin=subprocess.DEVNULL, capture_output=True, timeout=5)
                        self.assertEqual(parsed.stdout, b"")
                        self.assertTrue(parsed.stderr.startswith(b"jq: parse error:"))
                        status = parsed.returncode
                    self.assert_exit(fixture.run(), status, diagnostic)
                    self.assert_artifacts(fixture, [fixture.receipt_name])
                    if mode == "linked-result":
                        self.assertEqual((fixture.directory / "external-result").read_bytes(), b"keep")

    def test_invalid_json_bindings_correctness_and_measurements(self):
        invalid_fields = {
            433: (
                (("provenance", "evidenceHead"), "0" * 40),
                (("provenance", "buildReceiptSha256"), "0" * 64),
                (("correctness", "baseUnchangedEveryIteration"), False),
                (("boundaries", "oldEndToEnd", "medianWallMilliseconds"), 3),
                (("boundaries", "oldEndToEnd", "operationsPerSecond"), 0),
            ),
            434: (
                (("revision",), "0" * 40),
                (("trial",), "unbound"),
                (("concurrency", "sharedSingleFlightResult"), False),
                (("uncached", "measurements"), 1.5),
                (("cached", "measurements"), 0),
                (("svg", "bytes"), 0),
                (("svg", "elementCount"), 1.5),
                (("concurrency", "readers"), 1.5),
                (("materialization", "ByteLength"), 1.5),
                (("cached", "medianMilliseconds"), 3),
                (("cached", "p95Milliseconds"), 4),
            ),
            435: (
                (("provenance", "headCommit"), "0" * 40),
                (("provenance", "buildReceipt", "sha256"), "0" * 64),
                (("workload", "trialId"), "unbound"),
                (("correctness", "restartEqualityAllMeasuredProducts"), False),
                (("correctness", "duplicatePublicationConvergence", "rowCount"), 2),
                (("correctness", "duplicatePublicationConvergence", "payloadPathCount"), 2),
                (("correctness", "duplicatePublicationConvergence", "sidecarPathCount"), 2),
                (("reconciliation", "finalBacklog"), 1),
                (("latencyMilliseconds", "endToEnd", "median"), 3),
                (("throughput", "uniqueEndToEndProductsPerSecond"), 0),
            ),
        }
        for issue, fields in invalid_fields.items():
            mutations = [(("schemaVersion",), "wrong-schema"), *fields]
            for path, value in mutations:
                with self.subTest(issue=issue, path=path, value=value):
                    fixture = self.fixture(issue)
                    fixture.env["FIXTURE_MUTATION"] = json.dumps((path, value))
                    self.assert_invalid_result(fixture)

    def test_rejects_invalid_numeric_measurements(self):
        for issue, measurement, unbounded_measurement in (
            (433, ("boundaries", "oldEndToEnd", "allocatedBytesPerOperation"), None),
            (434, ("cached", "p95Milliseconds"), ("cached", "allocatedBytesPerOperation")),
            (435, ("throughput", "uniqueEndToEndProductsPerSecond"), ("reconciliation", "drainMilliseconds")),
        ):
            cases = [(measurement, value, "") for value in (-1, "1", float("nan"))]
            # An upper bound or ordering rule would reject infinity independently of isfinite.
            cases.extend((unbounded_measurement or measurement, float("inf"), mode)
                         for mode in ("", "overflow-result"))
            for path, value, mode in cases:
                with self.subTest(issue=issue, path=path, value=value, mode=mode):
                    fixture = self.fixture(issue)
                    fixture.env.update(FIXTURE_MUTATION=json.dumps((path, value)), FIXTURE_MODE=mode)
                    self.assert_invalid_result(fixture)

    def assert_invalid_result(self, fixture):
        path = fixture.trial() / fixture.result_name
        self.assert_exit(fixture.run(), 1, f"Issue #{fixture.issue} performance result is invalid: {path}\n")
        self.assert_artifacts(fixture, [fixture.receipt_name])

    def test_trial_directory_refuses_symlinks_and_regular_files(self):
        for issue in ISSUES:
            for symlink in (False, True):
                with self.subTest(issue=issue, symlink=symlink):
                    fixture = self.fixture(issue)
                    trial = fixture.trial()
                    trial.parent.mkdir(parents=True)
                    if symlink:
                        target = fixture.directory / "existing trial"
                        target.mkdir()
                        sentinel = target / "keep"
                        trial.symlink_to(target, target_is_directory=True)
                    else:
                        sentinel = trial
                    sentinel.write_bytes(b"existing")
                    self.assert_exit(fixture.run(), 1, f"Issue #{issue}: cannot create trial directory: {trial}\n")
                    self.assertEqual(fixture.calls(), [])
                    self.assertEqual(sentinel.read_bytes(), b"existing")
                    if symlink:
                        self.assertEqual(trial.readlink(), target)
                        self.assertEqual(list(target.iterdir()), [sentinel])
                    self.assertEqual(list(fixture.tmp.iterdir()), [])

    def test_create_only_rejects_existing_and_dangling_artifacts(self):
        for issue in ISSUES:
            for member in ("receipt", "result"):
                with self.subTest(issue=issue, member=member):
                    fixture = self.fixture(issue)
                    trial = fixture.trial()
                    trial.mkdir(parents=True)
                    path = trial / getattr(fixture, f"{member}_name")
                    path.symlink_to(fixture.directory / "absent target")
                    if issue == 435:
                        label = "Build receipt" if member == "receipt" else "Performance result"
                        diagnosis = f"{label} already exists: {path}"
                    else:
                        label = "trial" if issue == 433 else "evidence"
                        diagnosis = f"Issue #{issue} {label} is create-only: {trial}"
                    self.assert_exit(fixture.run(), 1, diagnosis + "\n")
                    self.assert_artifacts(fixture, [path.name])
                    self.assertEqual(os.readlink(path), str(fixture.directory / "absent target"))
                    path.unlink()
                    path.write_bytes(b"prior artifact")
                    self.assert_exit(fixture.run(), 1, diagnosis + "\n")
                    self.assertEqual(path.read_bytes(), b"prior artifact")
                    self.assert_artifacts(fixture, [path.name])
                    self.assertEqual(fixture.calls(), [])

    def test_issue_435_clean_refuses_linked_ancestors_and_preserves_targets(self):
        for component in ("bin", "bin/Release", "obj", "obj/Release"):
            with self.subTest(component=component):
                fixture = self.fixture(435)
                link = fixture.project.parent / component
                link.parent.mkdir(parents=True, exist_ok=True)
                outside = fixture.directory / "external build path"
                sentinel = outside / ("Release/keep" if "/" not in component else "keep")
                sentinel.parent.mkdir(parents=True)
                sentinel.write_bytes(b"outside")
                link.symlink_to(outside, target_is_directory=True)
                fixture.write(".git/info/exclude", f"/{link.relative_to(fixture.repo).as_posix()}\n")
                other_component = "obj" if component.startswith("bin") else "bin"
                other_release = fixture.project.parent / other_component / "Release"
                other_release.mkdir(parents=True)
                (other_release / "keep").write_bytes(b"inside")
                self.assertEqual(fixture.git("status", "--porcelain", "--untracked-files=all"), "")
                self.assert_exit(fixture.run(), 1, f"Refusing symlinked clean path: {link}\n")
                self.assertEqual(os.readlink(link), str(outside))
                self.assertEqual(sentinel.read_bytes(), b"outside")
                self.assertEqual((other_release / "keep").read_bytes(), b"inside")
                self.assertEqual(fixture.calls(), [])
                self.assert_no_trial(fixture)

    def test_issue_435_clean_removes_only_release_and_refuses_prior_work(self):
        fixture = self.fixture(435)
        work = fixture.trial() / "work"
        work.mkdir(parents=True)
        (work / "keep").write_bytes(b"prior work")
        self.assert_exit(fixture.run(), 1, f"Evidence work path already exists: {work}\n")
        self.assertEqual((work / "keep").read_bytes(), b"prior work")
        self.assertEqual(fixture.calls(), [])
        fixture.env["HVO_EVIDENCE_TRIAL"] = "different_trial"
        bin_directory = fixture.project.parent / "bin"
        obj_directory = fixture.project.parent / "obj"
        for directory in (bin_directory, obj_directory):
            for configuration in ("Debug", "Release"):
                path = directory / configuration
                path.mkdir(parents=True)
                (path / "keep").write_bytes(b"stale output")
        self.assert_success(fixture, fixture.run())
        for directory in (bin_directory, obj_directory):
            self.assertFalse((directory / "Release" / "keep").exists())
            self.assertEqual((directory / "Debug" / "keep").read_bytes(), b"stale output")
        self.assertEqual((work / "keep").read_bytes(), b"prior work")

    def wait_for_child(self, fixture, process, marker):
        deadline = time.monotonic() + 5
        while not (fixture.directory / marker).exists():
            if process.poll() is not None or time.monotonic() >= deadline:
                self.fail(f"Evidence child did not reach {marker}.")
            time.sleep(.01)

    def test_concurrent_run_preserves_reserved_trial(self):
        for issue in ISSUES:
            with self.subTest(issue=issue):
                fixture = self.fixture(issue)
                fixture.env["FIXTURE_MODE"] = "block-build"
                with fixture.start(umask=0) as first:
                    try:
                        self.wait_for_child(fixture, first, "build-ready")
                        reservation = fixture.trial() / ".evidence-run"
                        self.assertEqual(stat.S_IMODE(reservation.stat().st_mode), 0o700)
                        before = fixture.calls()
                        del fixture.env["FIXTURE_MODE"]
                        second = fixture.run()
                        self.assert_exit(second, 1, f"Issue #{issue} trial is already running: {fixture.trial()}\n")
                        self.assertEqual(fixture.calls(), before)
                    finally:
                        (fixture.directory / "release").touch()
                        stdout, stderr = first.communicate(timeout=5)
                self.assert_success(fixture, subprocess.CompletedProcess(first.args, first.returncode, stdout, stderr))

    def test_cancellation_stops_process_group_and_cleans_trial(self):
        for issue in ISSUES:
            for phase in ("build", "test"):
                for interrupt in CANCEL_SIGNALS:
                    with self.subTest(issue=issue, phase=phase, interrupt=interrupt.name):
                        fixture = self.fixture(issue)
                        fixture.env["FIXTURE_MODE"] = f"block-{phase}"
                        # Keep the dotnet process alive after TERM so the runner must escalate.
                        if interrupt == signal.SIGTERM:
                            fixture.env["FIXTURE_FORCE_KILL"] = "1"
                        self.assert_cancellation(fixture, phase, interrupt)

    def assert_cancellation(self, fixture, phase, interrupt):
        marker = f"{phase}-ready"
        with fixture.start() as process:
            try:
                self.wait_for_child(fixture, process, marker)
                dotnet_pid = int((fixture.directory / marker).read_text(encoding="ascii"))
                self.assertEqual(os.getpgid(dotnet_pid), dotnet_pid)
                self.assertEqual((fixture.trial() / fixture.result_name).is_file(), phase == "test")
                process.send_signal(interrupt)
                try:
                    stdout, stderr = process.communicate(timeout=4)
                except subprocess.TimeoutExpired:
                    self.fail(f"Runner or worker remained active for 4 seconds after {interrupt.name}.")
                cancelled = subprocess.CompletedProcess(process.args, process.returncode, stdout, stderr)
                self.assert_exit(cancelled, 128 + interrupt.value,
                                 f"Issue #{fixture.issue} evidence interrupted by {interrupt.name[3:]}.\n")
                self.assertEqual(stdout, "")
                self.assertEqual((fixture.directory / "worker-stopped").read_bytes(), b"")
                with self.assertRaises(ProcessLookupError):
                    os.killpg(dotnet_pid, 0)
                if phase == "build":
                    self.assert_no_trial(fixture)
                else:
                    self.assert_artifacts(fixture, [fixture.receipt_name])
                    self.assert_receipt(fixture, fixture.trial())
            finally:
                (fixture.directory / "release").touch()
                process.communicate(timeout=5)


if __name__ == "__main__":
    unittest.main()
