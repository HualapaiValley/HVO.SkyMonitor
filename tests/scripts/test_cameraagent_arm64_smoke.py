"""Exercise ARM64 harness evidence, Silo startup, and cleanup off-runner."""

from contextlib import suppress
import copy
import csv
import json
import os
from pathlib import Path
import secrets
import shutil
import signal
import subprocess
import sys
import tempfile
import time
from types import SimpleNamespace
import unittest
from unittest.mock import Mock, patch

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "scripts/lib"))

import cameraagent_arm64_smoke as smoke

HARNESS = (ROOT / "scripts/test:cameraagent-arm64-ci").read_text()


class EvidencePersistenceTests(unittest.TestCase):
    DOTNET = r'''#!/usr/bin/env bash
set -euo pipefail
[[ "$1" == test ]] || exit 0
[[ "$DOCKER_HOST" == unix:///tmp/hvo-no-docker.sock ]]
[[ "$HVO_PRODUCTION_CATALOG_BUNDLE" == "$FIXTURE/hyg" ]]
project="$2"
shift 2
progress=false
while (( $# )); do
    case "$1" in
        --results-directory) results="$2"; shift ;;
        --logger)
            case "$2" in
                trx\;LogFileName=*) trx_name="${2#*=}" ;;
                'console;verbosity=normal') progress=true ;;
            esac
            shift ;;
        --diag) diagnostic="$2"; shift ;;
    esac
    shift
done
[[ "$progress" == true ]]
trace="${diagnostic%.log}.host.fixture.log"
printf 'TpTrace Information: other diagnostic payload %s\n' "$SILO_TEST_SECRET" > "$trace"
printf '  Passed FinishedCase [5 ms]\n'
if [[ "$project" == */HVO.SkyMonitor.CameraAgent.AcceptanceTests.csproj ]]; then
    printf 'partial XML' > "$results/$trx_name"
    printf '%s\n' "$$" > "$FIXTURE/test.pid"
    printf 'TpTrace Verbose: 0 : 123, 4, 2026/12/07, 19:02:50.221, 42, testhost.dll, TestExecutionRecorder.RecordStart: Starting test: Fixture.Suite.RunningCase.\n' >> "$trace"
    printf 'TpTrace Verbose: 0 : 123, 5, 2026/12/07, 19:02:50.225, 43, testhost.dll, TestRequestHandler.SendData: sending data from testhost: {"MessageType":"TestExecution.StatsChange","Payload":{"ActiveTests":[{"FullyQualifiedName":"Fixture.Suite.RunningCase","DisplayName":"RunningCase (data row)","Other":"%s"}]}}\n' "$SILO_TEST_SECRET" >> "$trace"
    exec sleep 30
fi
outcome=Passed
[[ "$SCENARIO" != rejected-trx ]] || outcome=NotExecuted
printf '<TestRun><UnitTestResult testName="FinishedCase" outcome="%s" /></TestRun>\n' "$outcome" > "$results/$trx_name"
mkdir "$results/attachment"
printf 'test attachment\n' > "$results/attachment/case.txt"
[[ "$SCENARIO" != failed-process ]] || exit 23
'''

    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        self.runner_temp = self.root / "runner-temp"
        self.upload = self.root / "upload"
        scripts = self.root / "scripts"
        bin_dir = self.root / "bin"
        for directory in (self.runner_temp, self.upload, scripts, bin_dir, self.root / "hyg", self.root / "openngc"):
            directory.mkdir()
        (self.upload / "workflow-start.json").write_text('{"start":"sentinel"}\n')
        (scripts / "lib").symlink_to(ROOT / "scripts/lib", target_is_directory=True)
        self.executable(scripts / "test:linux-build-rids", "#!/usr/bin/env bash\nexit 0\n")
        self.executable(bin_dir / "dotnet", self.DOTNET)
        self.executable(bin_dir / "docker", "#!/usr/bin/env bash\nprintf 'fixture-daemon\\n'\n")
        self.executable(bin_dir / "git", "#!/usr/bin/env bash\nexit 0\n")
        self.executable(bin_dir / "grep", """#!/usr/bin/env bash
if [[ "$SCENARIO:$1" == scan-error:-R ]]; then exit 2; fi
exec /usr/bin/grep "$@"
""")
        self.secret = secrets.token_hex(24)
        self.env = {
            **os.environ, "PATH": f"{bin_dir}:{os.environ['PATH']}", "RUNNER_TEMP": str(self.runner_temp),
            "HVO_ARM64_RESULTS_ROOT": str(self.upload), "HVO_OPENNGC_CATALOG_BUNDLE": str(self.root / "openngc"),
            "GITHUB_RUN_ID": "artifact-test", "GITHUB_RUN_ATTEMPT": "1", "FIXTURE": str(self.root),
            "SILO_TEST_SECRET": self.secret,
        }
        # Run the real startup, sampler, build/test loop, and cleanup. A disposable
        # host fixture stands in for the native host and later smoke workload.
        tool_check = HARNESS.index("\nfor command in cc ")
        startup = HARNESS.index('\nupload_path=', tool_check)
        host_check = HARNESS.index('\nHOST_ARCH=', startup)
        projects = HARNESS.index('\nreadonly CAMERA_PROJECT=', host_check)
        publish = HARNESS.index('\nstart_phase publish\n', projects)
        self.harness = scripts / "test:cameraagent-arm64-ci"
        self.executable(self.harness, HARNESS[:tool_check] + HARNESS[startup:host_check] + r'''
DOCKER_ROOT="$TEMP_BASE"
sample_host >> "$HOST_SAMPLES" &
SAMPLER_PID=$!
mkdir -p "$SILO_ROOT/store-secrets"
printf '%s\n' "$SILO_TEST_SECRET" > "$SILO_ROOT/store-secrets/root-password"
printf 'unsanitized: %s\n' "$SILO_TEST_SECRET" > "$RESULTS/publish-smoke.log"
printf 'clean smoke evidence\n' > "$RESULTS/health.json"
printf 'must never overwrite live samples\n' > "$RESULTS/host-samples.csv"
''' + HARNESS[projects:publish])

    @staticmethod
    def executable(path, content):
        path.write_text(content)
        path.chmod(0o700)

    @property
    def first_trx(self):
        return self.upload / "unit-cameraagent/unit-cameraagent-arm64.trx"

    def launch(self, scenario, output):
        return subprocess.Popen(
            [str(self.harness), str(self.root / "hyg")], start_new_session=True,
            env={**self.env, "SCENARIO": scenario}, stdout=output, stderr=subprocess.STDOUT,
        )

    def check_retained_evidence(self):
        self.assertEqual((self.upload / "workflow-start.json").read_text(), '{"start":"sentinel"}\n')
        with (self.upload / "host-samples.csv").open() as samples:
            rows = list(csv.reader(samples))
        self.assertGreaterEqual(len(rows), 2, rows)
        self.assertEqual(rows[0][0], "timestamp_utc")
        self.assertTrue(all(len(row) == 9 for row in rows), rows)
        self.assertTrue(self.first_trx.is_file())
        with (self.upload / "phase-durations.csv").open() as timings:
            phases = dict(list(csv.reader(timings))[1:])
        for phase in ("preflight", "build", "unit-cameraagent"):
            self.assertGreaterEqual(int(phases[phase]), 0)
        for path in self.upload.rglob("*"):
            if path.is_file():
                self.assertNotIn(self.secret.encode(), path.read_bytes(), path)
        self.assertFalse((self.upload / "publish-smoke.log").exists())
        self.assertFalse(list(self.upload.rglob("vstest*.log")))
        self.assertFalse(list(self.upload.rglob(".*.trx.*")))
        return phases

    def test_sigint_sigterm_and_sigkill_during_the_second_project(self):
        for sig, scenario in ((signal.SIGINT, "scan-error"), (signal.SIGTERM, "secret"), (signal.SIGKILL, "secret")):
            with self.subTest(signal=sig.name):
                # Give each run a fresh upload and runner-temp directory.
                shutil.rmtree(self.upload)
                self.upload.mkdir()
                self.runner_temp.mkdir(exist_ok=True)
                (self.upload / "workflow-start.json").write_text('{"start":"sentinel"}\n')
                pid_file = self.root / "test.pid"
                pid_file.unlink(missing_ok=True)
                second = self.upload / "unit-cameraagent-acceptance"
                activity = second / "case-activity.log"
                output_path = self.root / "harness.log"
                with output_path.open("w") as output, self.launch(scenario, output) as process:
                    try:
                        deadline = time.monotonic() + 10
                        while (process.poll() is None and time.monotonic() < deadline
                               and not (activity.exists() and "RunningCase (data row)" in activity.read_text())):
                            time.sleep(0.02)
                        self.assertTrue(activity.exists() and "RunningCase (data row)" in activity.read_text(),
                                        output_path.read_text())
                        self.assertTrue(self.first_trx.exists())
                        self.assertFalse((second / "unit-cameraagent-acceptance-arm64.trx").exists())
                        if sig == signal.SIGKILL:
                            os.killpg(process.pid, sig)
                        else:
                            process.send_signal(sig)
                        self.assertEqual(process.wait(timeout=10), -sig if sig == signal.SIGKILL else 128 + sig,
                                         output_path.read_text())
                    finally:
                        if process.poll() is None:
                            os.killpg(process.pid, signal.SIGKILL)
                        if pid_file.exists():
                            with suppress(ProcessLookupError):
                                # The test workload has a separate session. Model the runner killing the tree.
                                os.killpg(os.getpgid(int(pid_file.read_text())), signal.SIGKILL)
                if sig == signal.SIGKILL:
                    self.assertFalse((self.upload / "cleanup.json").exists())
                else:
                    self.assertFalse((self.runner_temp / "hvo-arm64-artifact-test-1").exists())
                    self.assertTrue(json.loads((self.upload / "cleanup.json").read_text())["cleanupFailed"])
                shutil.rmtree(self.runner_temp)
                phases = self.check_retained_evidence()
                self.assertIn("Passed FinishedCase [5 ms]", (second / "progress.log").read_text())
                self.assertIn("Starting test: Fixture.Suite.RunningCase", activity.read_text())
                self.assertIn('Active test: ["Fixture.Suite.RunningCase", "RunningCase (data row)"]', activity.read_text())
                self.assertFalse((second / "unit-cameraagent-acceptance-arm64.trx").exists())
                self.assertEqual((self.upload / "health.json").exists(), sig == signal.SIGTERM)
                if sig != signal.SIGKILL:
                    self.assertGreaterEqual(int(phases[f"unit-cameraagent-acceptance-interrupted-{sig.name[3:]}"]), 0)
                else:
                    self.assertNotIn("unit-cameraagent-acceptance", phases)

    def test_trx_survives_nonzero_test_exit_and_validation_failure(self):
        for scenario, status, outcome in (("failed-process", 23, "Passed"), ("rejected-trx", 1, "NotExecuted")):
            with self.subTest(scenario=scenario):
                self.first_trx.unlink(missing_ok=True)
                output_path = self.root / "harness.log"
                with output_path.open("w") as output, self.launch(scenario, output) as process:
                    self.assertEqual(process.wait(timeout=10), status, output_path.read_text())
                self.assertIn(f'outcome="{outcome}"', self.first_trx.read_text())
                self.assertFalse((self.upload / "unit-cameraagent-acceptance").exists())
                attachment = self.first_trx.parent / "attachment/case.txt"
                self.assertEqual(attachment.read_text(), "test attachment\n")
                self.check_retained_evidence()

    def test_refuses_overlapping_upload_and_private_paths(self):
        private = self.runner_temp / "hvo-arm64-artifact-test-1"
        alias = self.root / "alias"
        alias.symlink_to(self.runner_temp, target_is_directory=True)
        for upload in (alias, alias / private.name / "upload"):
            with self.subTest(upload=upload):
                result = subprocess.run(
                    [str(self.harness), str(self.root / "hyg")],
                    env={**self.env, "HVO_ARM64_RESULTS_ROOT": str(upload)},
                    capture_output=True, text=True, timeout=10,
                )
                self.assertEqual(result.returncode, 1, result.stderr)
                self.assertIn("must use separate directory trees", result.stderr)
                self.assertFalse(private.exists())


class SiloStartupTests(unittest.TestCase):
    def test_bootstraps_two_private_writers_with_their_own_routes(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            output = root / "evidence"
            output.mkdir()
            writers = [SimpleNamespace(bucket=f"bucket-{index}", access=secrets.token_hex(12),
                                       secret=secrets.token_hex(24)) for index in range(2)]
            host, service = "172.18.0.2", "internal-silo"
            old_umask = os.umask(0o077)
            try:
                with patch.object(smoke, "SmokeDocker") as docker, patch.object(smoke, "private_bridge") as bridge, \
                     patch.object(smoke, "local_store", return_value=("silo-id", host, "admin", "password", {})) as store, \
                     patch.object(smoke, "bootstrap", side_effect=[(writer, "store", "binding") for writer in writers]) as boot:
                    smoke.prepare_silo("run", service, root / "silo", root / "host", root / "container", output)
            finally:
                os.umask(old_umask)
            docker.return_value.run.assert_called_once_with(
                "pull", "--platform", f"linux/{smoke.Docker.arch(os.uname().machine)}", smoke.IMAGE, seconds=120)
            self.assertEqual(store.call_args.args[-1], service)
            bridge.assert_called_once_with(docker.return_value, service, ("silo-id",))
            self.assertEqual(boot.call_count, 2)
            self.assertNotEqual(boot.call_args_list[0].args[3], boot.call_args_list[1].args[3])
            for folder, endpoint, writer in zip(("host", "container"), (host, service), writers, strict=True):
                settings = root / folder
                self.assertEqual(settings.stat().st_mode & 0o777, 0o700)
                values = {item.name.removeprefix(smoke.SETTINGS): item.read_text() for item in settings.iterdir()}
                self.assertEqual(values, {"StateContract": smoke.STATE, "Endpoint": f"http://{endpoint}:9000",
                                          "Bucket": writer.bucket, "StoreId": "store", "StorageBindingId": "binding",
                                          "WriterGeneration": "1", "AccessKey": writer.access, "SecretKey": writer.secret})
                self.assertTrue(all(item.stat().st_mode & 0o777 == 0o600 for item in settings.iterdir()))
                self.assertNotIn(writer.secret, (output / "silo-runtime.json").read_text())
            self.assertNotIn(host, (output / "silo-runtime.json").read_text())

    def test_refuses_public_ports_noninternal_networks_and_unexpected_peers(self):
        service = "internal-silo"
        base = {"Id": "bridge-id", "Driver": "bridge", "Internal": True, "Containers": {"silo": {}, "camera": {}}}
        endpoints = {service: {"NetworkID": "bridge-id"}}
        container = {"HostConfig": {"PortBindings": None, "PublishAllPorts": False},
                     "NetworkSettings": {"Networks": endpoints}}
        for fault in (None, "external", "published", "second-network", "foreign-peer"):
            with self.subTest(fault=fault):
                network = copy.deepcopy(base)
                camera = copy.deepcopy(container) | {"Id": "camera"}
                if fault == "external":
                    network["Internal"] = False
                elif fault == "published":
                    camera["HostConfig"]["PortBindings"] = {"8080/tcp": [{"HostPort": "8080"}]}
                elif fault == "second-network":
                    camera["NetworkSettings"]["Networks"]["outside"] = {"NetworkID": "outside-id"}
                elif fault == "foreign-peer":
                    network["Containers"]["foreign"] = {}
                docker = Mock()
                docker.inspect.side_effect = [network, container | {"Id": "silo"}, camera]
                if fault is None:
                    smoke.private_bridge(docker, service, (service, "camera"))
                else:
                    with self.assertRaises(smoke.QualificationError):
                        smoke.private_bridge(docker, service, (service, "camera"))

    def test_cameraagent_launches_use_separate_key_per_file_directories(self):
        setup, publish = HARNESS.split('exec env \\\n', 1)
        publish, container = publish.split('timeout 60 docker run --detach', 1)
        self.assertIn('prepare "$RUN_KEY" "$SILO_NETWORK"', setup)
        self.assertIn('HVO_KEY_PER_FILE_DIRECTORY="$PUBLISH_SILO_SETTINGS"', publish)
        self.assertIn('ASPNETCORE_URLS=http://127.0.0.1:0', publish)
        self.assertIn('grep -Fq "$SILO_READY_SIGNAL"', publish)
        self.assertIn('--network "$SILO_NETWORK"', container)
        self.assertIn('source=$CONTAINER_SILO_SETTINGS,target=/run/hvo-silo-settings,readonly', container)
        self.assertIn('--env HVO_KEY_PER_FILE_DIRECTORY=/run/hvo-silo-settings', container)
        self.assertIn('"silo-storage"', container)
        self.assertNotIn("options.storageRoot", HARNESS)


class CleanupTests(unittest.TestCase):
    # Exercise the real trap and cleanup functions while modelling a Docker daemon's label inventories.
    FIXTURE = r'''
timeout() { shift; "$@"; }
docker() {
    local kind="$1" action="$2" resource label
    local last="${@: -1}"
    case "$action" in
        ls)
            [[ "$SCENARIO:$kind" != inventory-error:network ]] || return 5
            for resource in "$FIXTURE/$kind/"*; do
                [[ -f "$resource" ]] || continue
                label="$(<"$resource")"
                [[ -n "$label" ]] || continue
                case "$last" in
                    "label=$OWNERSHIP_LABEL_KEY=$label"|"label=$OWNERSHIP_LABEL_KEY")
                        printf '%s\n' "${resource##*/}"
                        ;;
                esac
            done
            ;;
        inspect)
            [[ -f "$FIXTURE/$kind/$last" ]] || return 1
            if [[ "$SCENARIO:$kind" == ownership-mismatch:network ]]; then
                printf 'other-run\n'
            else
                cat "$FIXTURE/$kind/$last"
            fi
            ;;
        rm)
            printf '%s %s\n' "$kind" "$last" >> "$FIXTURE/removed"
            rm "$FIXTURE/$kind/$last"
            ;;
        *) return 9 ;;
    esac
}

mkdir -p "$RESULTS" "$UPLOAD_RESULTS" "$FIXTURE"/{container,image,network} "$SILO_ROOT/store-secrets"
touch "$FIXTURE/network/unlabelled-bridge"
printf '%s\n' "$RUN_KEY" > "$FIXTURE/network/silo-bridge"
if [[ "$SCENARIO" != partial && "$SCENARIO" != stale ]]; then
    printf '%s\n' "$RUN_KEY" | tee "$FIXTURE/container/silo" "$FIXTURE/container/camera" > "$FIXTURE/image/agent"
fi
printf '%s' "$SILO_TEST_SECRET" > "$SILO_ROOT/store-secrets/root-password"
if [[ "$SCENARIO" == secret ]]; then
    printf '%s\n' "$SILO_TEST_SECRET" > "$RESULTS/leak.log"
fi
printf 'header\n1,2,3,4,5,6,7,8,9\n' > "$HOST_SAMPLES"
(:) &
SAMPLER_PID=$!
trap cleanup EXIT
trap 'exit 143' TERM
if [[ "$SCENARIO" == stale ]]; then
    require_clean_docker_inventory
fi
DOCKER_RESOURCES_ACTIVE=true
case "$SCENARIO" in
    cancel) kill -TERM "$$" ;;
    partial) exit 23 ;;
esac
'''

    def run_cleanup(self, scenario):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            prefix = HARNESS[:HARNESS.index('\nif [[ $# -ne 1')]
            prefix = prefix.replace('SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"',
                                    'SCRIPT_DIR="$TEST_SCRIPTS"')
            fixture = root / "fixture"
            results = root / "results"
            env = {**os.environ, "RUNNER_TEMP": directory, "TEST_SCRIPTS": str(ROOT / "scripts"),
                   "HVO_ARM64_RESULTS_ROOT": str(results), "GITHUB_RUN_ID": "fixture", "GITHUB_RUN_ATTEMPT": "1",
                   "FIXTURE": str(fixture), "SCENARIO": scenario, "SILO_TEST_SECRET": secrets.token_hex(24)}
            process = subprocess.run(["bash", "-c", prefix + "\n" + self.FIXTURE],
                                     env=env, capture_output=True, text=True, timeout=10)
            self.assertFalse((root / "hvo-arm64-fixture-1").exists(), process.stderr)
            self.assertFalse((results / "leak.log").exists())
            self.assertTrue((fixture / "network/unlabelled-bridge").exists())
            removed = fixture / "removed"
            return process.returncode, json.loads((results / "cleanup.json").read_text()), \
                removed.read_text().splitlines() if removed.exists() else []

    def test_success_failure_and_cancel_remove_only_owned_resources(self):
        for scenario, expected in (("success", 0), ("partial", 23), ("cancel", 143), ("secret", 1)):
            with self.subTest(scenario=scenario):
                code, evidence, removed = self.run_cleanup(scenario)
                self.assertEqual(code, expected)
                self.assertEqual(evidence, {"exitCode": expected, "cleanupFailed": scenario == "secret",
                                            "remainingContainers": 0, "remainingImages": 0, "remainingNetworks": 0})
                self.assertEqual(removed[-1], "network silo-bridge")
                self.assertEqual(set(removed[:-1]), set() if scenario == "partial"
                                 else {"container camera", "container silo", "image agent"})

    def test_stale_or_unverifiable_network_fails_closed(self):
        for scenario, count in (("stale", -1), ("ownership-mismatch", 1), ("inventory-error", -1)):
            with self.subTest(scenario=scenario):
                code, evidence, removed = self.run_cleanup(scenario)
                self.assertEqual(code, 1)
                self.assertEqual(evidence["remainingNetworks"], count)
                self.assertNotIn("network silo-bridge", removed)
                if scenario == "stale":
                    self.assertEqual(removed, [])
                else:
                    self.assertTrue(evidence["cleanupFailed"])


if __name__ == "__main__":
    unittest.main(verbosity=2)
