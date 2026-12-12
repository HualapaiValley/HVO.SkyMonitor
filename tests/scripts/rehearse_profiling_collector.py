"""Opt-in, offline Collector transport rehearsal. Synthetic traffic only. No CameraAgent observations."""

import argparse
import os
from pathlib import Path
import sys
import tempfile
import uuid

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "scripts/lib"))
from cameraagent_silo_runtime import Commands, Docker, QualificationError, canonical, require
from installed_profiling_rehearsal import parse_sample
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


# These synthetic OTLP/JSON points exercise the Collector's actual filter,
# context extraction and projection in the same isolated loopback namespace.
# Return only its unlabelled witness gauges to the host parser.
WITNESS = """
import http.client, json, ssl, sys, time
case = sys.argv[1]
context = ssl.create_default_context(cafile='/probe.crt')
def attributes(values):
    return [dict(key=k, value=dict(stringValue=v)) for k, v in values.items()]
stamp = time.time_ns()
scope = 'HVO.SkyMonitor.CameraAgent.RawIngress'
metrics = []
for suffix, unit, amount in (('', '{capture}', 2), ('.bytes', 'By', 9416704)):
    point = dict(attributes=attributes({'root': 'primary'}), startTimeUnixNano=str(stamp-1000000),
                 timeUnixNano=str(stamp), asInt=str(amount))
    metrics.append(dict(name='camera_agent.ingress.committed'+suffix, unit=unit,
                        sum=dict(aggregationTemporality=2, isMonotonic=True, dataPoints=[point])))
resource = {'service.name': 'hvo-camera', 'hvo.profile': 'W1'}
if case == 'other':
    scope = 'unrelated'
    for metric in metrics:
        metric['name'] = 'unrelated.' + metric['name']
if case == 'scope': scope = 'unrelated'
if case == 'root': metrics[0]['sum']['dataPoints'][0]['attributes'] = attributes({'root': 'other'})
if case == 'unit': metrics[1]['unit'] = 'KiBy'
if case == 'sensor': resource['hvo.profile'] = 'W2'
if case == 'identity': resource['service.instance.id'] = 'conflicting'
if case == 'duplicate': metrics.append(metrics[0])
peer = '127.0.0.2' if case == 'peer' else '127.0.0.1'
body = dict(resourceMetrics=[dict(resource=dict(attributes=attributes(resource)),
                                  scopeMetrics=[dict(scope=dict(name=scope), metrics=metrics)])])
if case == 'conflict':
    body['resourceMetrics'][0]['resource']['attributes'].extend(attributes({'service.name': 'different'}))
client = http.client.HTTPSConnection('127.0.0.1', 4318, timeout=3, context=context, source_address=(peer, 0))
headers = {'Content-Type': 'application/json', 'x-hvo-probe': 'different' if case == 'probe' else 'synthetic'}
if case == 'headers': headers['X-Hvo-Probe'] = 'another'
client.request('POST', '/v1/metrics', json.dumps(body), headers)
if client.getresponse().status != 200: raise SystemExit('synthetic OTLP request failed')
client.close()
client = http.client.HTTPConnection('127.0.0.1', 8889, timeout=3)
client.request('GET', '/metrics')
response = client.getresponse()
data = response.read(16385)
if response.status != 200 or len(data) > 16384 or b'{' in data:
    raise SystemExit('unexpected witness response')
sys.stdout.buffer.write(data)
client.close()
"""


def check_witness(docker, client, case):
    body = docker.run("exec", client, "python3", "-I", "-B", "-c", WITNESS, case, seconds=8).encode()
    try:
        result = parse_sample(body, 4_708_352)
    except QualificationError:
        require(case not in ("other", "match"), "valid synthetic stream refused")
        return
    if case == "other":
        require(result is None, "unrelated traffic reached the witness")
    else:
        require(case == "match" and result and result.exports == 1 and result.frames == 2,
                "wrong stream passed the witness")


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
                                     "-e", "HVO244_CAMERA=W1", "-e", "HVO244_PEER=127.0.0.1",
                                     "-e", "HVO244_PROBE=synthetic",
                                     "-v", f"{cert}:/run/collector/tls.crt:ro", "-v", f"{key}:/run/collector/tls.key:ro",
                                     "-v", f"{source}:/config.yaml:ro", COLLECTOR, "--config=/config.yaml")
            for action, expected in (("start", "ready"), ("stop", "refused"), ("start", "ready")):
                for identity in (client, receiver):
                    require(docker.owns("container", docker.inspect("container", identity)), "lost ownership")
                docker.run("container", action, receiver)
                docker.run("exec", client, "python3", "-I", "-B", "-c", PROBE, expected, seconds=16)
                print("OTLP/HTTP metrics, traces and logs:", expected)
            check_witness(docker, client, "other")
            check_witness(docker, client, "match")
            for case in ("headers", "peer", "probe", "sensor", "identity", "conflict", "duplicate", "scope", "root", "unit"):
                require(docker.owns("container", docker.inspect("container", receiver)), "lost ownership")
                docker.run("container", "restart", receiver)
                docker.run("exec", client, "python3", "-I", "-B", "-c", PROBE, "ready", seconds=16)
                check_witness(docker, client, case)
            print("Synthetic ingress projection accepted the pair and rejected unrelated or ambiguous traffic.")
        finally:
            docker.cleanup()
            require(docker.inventory() == ([], []), "fixture cleanup incomplete")


if __name__ == "__main__":
    main()
