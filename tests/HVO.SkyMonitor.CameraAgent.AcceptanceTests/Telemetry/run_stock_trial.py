"""Run one matched CameraAgent overhead trial with the qualification harness's disposable Silo."""

import argparse
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import uuid

REPO = Path(__file__).resolve().parents[3]
sys.path.insert(0, str(REPO / "scripts/lib"))
from cameraagent_silo_qualification import STATE, bootstrap, local_store
from cameraagent_silo_runtime import Commands, Docker, create_file, encode


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("workload", choices=("W1", "W2"))
    parser.add_argument("arm", choices=("Disabled", "Baseline", "Enabled", "Refused"))
    parser.add_argument("results", type=Path)
    parser.add_argument("--observer-control", action="store_true", help="omit per-frame resource sampling")
    args = parser.parse_args()
    row = args.workload + args.arm
    results = args.results.resolve()
    results.mkdir(parents=True, exist_ok=False)
    invocation = uuid.uuid4().hex
    with tempfile.TemporaryDirectory(prefix="t244-") as scratch:
        root = Path(scratch)
        config = root / "docker-config"
        config.mkdir()
        docker = Docker(Commands(900), Path("/var/run/docker.sock").resolve(strict=True), config, invocation, root)
        docker.require_fresh()
        try:
            container, host, access, secret, _ = local_store(docker, root, docker.native_arch(), "telemetry-" + invocation)
            writer, store, binding = bootstrap(docker, container, host, str(uuid.uuid4()), access, secret)
            path = root / "settings.json"
            create_file(path, encode({"CameraAgent": {"Silo": {
                "Endpoint": f"http://{host}:9000", "StateContract": STATE, "StorageBindingId": binding,
                "StoreId": store, "Bucket": writer.bucket, "WriterGeneration": 1,
                "AccessKey": writer.access, "SecretKey": writer.secret
            }}}))
            env = dict(os.environ, HVO_244_SILO_SETTINGS=str(path),
                       HVO_244_OBSERVER_CONTROL="1" if args.observer_control else "0")
            subprocess.run(["dotnet", "test", str(Path(__file__).resolve().parents[1]), "--no-build",
                            "-c", "Release", "--filter", "Name=" + row, "--logger", f"trx;LogFileName={row}.trx",
                            "--results-directory", str(results)], env=env, check=True, timeout=660)
            if len(list(results.rglob(f"{args.workload}-{args.arm}.json"))) != 1:
                raise RuntimeError("The selected test did not produce exactly one measurement.")
        finally:
            docker.cleanup()


if __name__ == "__main__":
    main()
