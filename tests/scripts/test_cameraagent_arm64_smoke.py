"""Exercise Silo startup and cleanup contracts without a Docker daemon or ARM64 host."""

import copy
import json
import os
from pathlib import Path
import secrets
import subprocess
import sys
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import Mock, patch

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "scripts/lib"))

import cameraagent_arm64_smoke as smoke

HARNESS = (ROOT / "scripts/test:cameraagent-arm64-ci").read_text()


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

mkdir -p "$RESULTS" "$FIXTURE"/{container,image,network} "$SILO_ROOT/store-secrets"
touch "$FIXTURE/network/unlabelled-bridge"
printf '%s\n' "$RUN_KEY" > "$FIXTURE/network/silo-bridge"
if [[ "$SCENARIO" != partial && "$SCENARIO" != stale ]]; then
    printf '%s\n' "$RUN_KEY" | tee "$FIXTURE/container/silo" "$FIXTURE/container/camera" > "$FIXTURE/image/agent"
fi
printf '%s' "$SILO_TEST_SECRET" > "$SILO_ROOT/store-secrets/root-password"
if [[ "$SCENARIO" == secret ]]; then
    printf '%s\n' "$SILO_TEST_SECRET" > "$RESULTS/leak.log"
fi
printf 'header\n1,2,3,4,5,6,7,8,9\n' > "$RESULTS/host-samples.csv"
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
