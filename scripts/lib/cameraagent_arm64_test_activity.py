"""Keep case activity while VSTest's full diagnostic logs stay private."""

from contextlib import suppress
import json
from pathlib import Path
import signal
import subprocess
import sys
import time


def write_all(activity, data):
    remaining = memoryview(data)
    while remaining:
        written = activity.write(remaining)
        if not written:
            raise OSError("could not write test activity")
        remaining = remaining[written:]


def drain_activity(trace_dir, activity, offsets):
    markers = (
        b"TestExecutionRecorder.RecordStart: Starting test: ",
        b"TestExecutionRecorder.RecordEnd: test: ",
    )
    stats_prefix = b"TestRequestHandler.SendData: sending data from testhost: "
    stats_message = b'"MessageType":"TestExecution.StatsChange"'
    for path in sorted(trace_dir.glob("vstest.host.*.log")):
        with path.open("rb") as trace:
            trace.seek(offsets.get(path, 0))
            while line := trace.readline():
                if not line.endswith(b"\n"):
                    break
                offsets[path] = trace.tell()
                if not line.startswith(b"TpTrace Verbose: "):
                    continue
                fields = line.split(b", ", 6)
                if len(fields) != 7:
                    continue
                message = fields[-1]
                if message.startswith(markers):
                    write_all(activity, line)
                elif message.startswith(stats_prefix) and stats_message in message:
                    # The start event has the method name. Keep only the
                    # identities from ActiveTests, which supplies data rows.
                    try:
                        event = json.loads(message[len(stats_prefix):])
                    except ValueError:
                        continue
                    payload = event.get("Payload") if isinstance(event, dict) else None
                    cases = payload.get("ActiveTests") if isinstance(payload, dict) else None
                    if not isinstance(cases, list):
                        continue
                    for case in cases:
                        if isinstance(case, dict) and "FullyQualifiedName" in case and "DisplayName" in case:
                            identity = json.dumps([case["FullyQualifiedName"], case["DisplayName"]]).encode()
                            write_all(activity, b", ".join([*fields[:-1], b"Active test: " + identity]) + b"\n")


def run_with_activity(trace_dir, activity_path, command):
    offsets = {}
    interrupted = None

    def interrupt(signum, _frame):
        nonlocal interrupted
        if interrupted is None:
            interrupted = signum

    signal.signal(signal.SIGINT, interrupt)
    signal.signal(signal.SIGTERM, interrupt)
    with activity_path.open("ab", buffering=0) as activity:
        test = subprocess.Popen(command)
        try:
            while interrupted is None and test.poll() is None:
                drain_activity(trace_dir, activity, offsets)
                time.sleep(0.2)
        finally:
            if test.poll() is None:
                test.terminate()
                try:
                    test.wait(timeout=1)
                except subprocess.TimeoutExpired:
                    test.kill()
                    # The harness still owns the process group. Preserve the
                    # last activity even if the killed process is slow to exit.
                    with suppress(subprocess.TimeoutExpired):
                        test.wait(timeout=1)
        drain_activity(trace_dir, activity, offsets)
    if interrupted is not None:
        return 128 + interrupted
    status = test.returncode
    return status if status >= 0 else 128 - status


if __name__ == "__main__":
    trace_dir, activity_path, *command = sys.argv[1:]
    sys.exit(run_with_activity(Path(trace_dir), Path(activity_path), command))
