"""Opt-in, offline Collector transport rehearsal. Empty requests carry no CameraAgent observations."""

import argparse
import os
from pathlib import Path
import sys
import tempfile
import uuid

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "scripts/lib"))
from cameraagent_silo_runtime import Commands, Docker, canonical, require
from installed_profiling import COLLECTOR, silo


CLIENT = "python@sha256:a9bee15510a364124aa24692899d269835683b883de42f7ebec8c293cf679ccb"
PROBE = """
import http.client, socket, ssl, sys, time

context = ssl.create_default_context(cafile='/probe.crt')
deadline = time.monotonic() + 10
for signal in ('metrics', 'traces', 'logs'):
    while True:
        try:
            client = http.client.HTTPSConnection('127.0.0.1', 4318, timeout=2, context=context)
            client.request('POST', '/v1/' + signal, b'', {'Content-Type':'application/x-protobuf'})
            reply = client.getresponse()
            if sys.argv[1] != 'ready' or reply.status != 200:
                raise SystemExit('unexpected receiver response')
            break
        except ConnectionRefusedError:
            if sys.argv[1] == 'refused':
                break
            if time.monotonic() >= deadline:
                raise
            time.sleep(.1)
        finally:
            client.close()
"""


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--docker-socket", type=Path, required=True)
    args = parser.parse_args()
    require(os.getuid() != 0, "run as an unprivileged user")
    os.umask(0o077)
    invocation = uuid.uuid4().hex
    prefix = "hvo244-" + invocation
    runner = Commands(90)
    with tempfile.TemporaryDirectory(prefix=prefix) as tmp:
        root = Path(tmp).resolve()
        config = root / "docker"
        config.mkdir()
        docker = Docker(runner, canonical(args.docker_socket), config, invocation, root)
        docker.require_fresh()
        cert = root / "tls.crt"
        key = root / "tls.key"
        # Only loopback in the probe's isolated network namespace can reach this receiver.
        runner.run(["openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "1",
                    "-subj", "/CN=localhost", "-addext", "subjectAltName=IP:127.0.0.1",
                    "-keyout", str(key), "-out", str(cert)])
        flags = ("--pull", "never", "--user", f"{os.getuid()}:{os.getgid()}", "--read-only",
                 "--cap-drop", "ALL", "--security-opt", "no-new-privileges", "--pids-limit", "64",
                 "--memory", "192m", "--cpus", "0.5", "--log-driver", "none")
        try:
            client = docker.create("container", prefix + "-probe", *flags, "--network", "none",
                                   "-v", f"{cert}:/probe.crt:ro", CLIENT, "python3", "-c", "import time; time.sleep(100)")
            docker.run("container", "start", client)
            source = silo.REPO / "docs/profiling/collector.yaml"
            receiver = docker.create("container", prefix + "-collector", *flags, "--network", "container:" + client,
                                     "-v", f"{cert}:/run/collector/tls.crt:ro", "-v", f"{key}:/run/collector/tls.key:ro",
                                     "-v", f"{source}:/config.yaml:ro", COLLECTOR, "--config=/config.yaml")
            for action, expected in (("start", "ready"), ("stop", "refused"), ("start", "ready")):
                for identity in (client, receiver):
                    require(docker.owns("container", docker.inspect("container", identity)), "lost ownership")
                docker.run("container", action, receiver)
                docker.run("exec", client, "python3", "-I", "-B", "-c", PROBE, expected, seconds=16)
                print("OTLP/HTTP metrics, traces and logs:", expected)
        finally:
            docker.cleanup()
            require(docker.inventory() == ([], []), "fixture cleanup incomplete")


if __name__ == "__main__":
    main()
