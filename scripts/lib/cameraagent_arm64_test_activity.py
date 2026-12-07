"""Keep case activity while VSTest's full diagnostic logs stay private."""

import json
from pathlib import Path
import subprocess
import sys
import time


def run_with_activity(trace_dir, activity_path, command):
    offsets = {}
    markers = (
        b"TestExecutionRecorder.RecordStart: Starting test: ",
        b"TestExecutionRecorder.RecordEnd: test: ",
    )
    stats_prefix = b"TestRequestHandler.SendData: sending data from testhost: "
    stats_message = b'"MessageType":"TestExecution.StatsChange"'
    with activity_path.open("ab", buffering=0) as activity, subprocess.Popen(command) as test:
        while True:
            status = test.poll()
            for path in trace_dir.glob("vstest.host.*.log"):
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
                            activity.write(line)
                        elif message.startswith(stats_prefix) and stats_message in message:
                            # Record only identities. The VSTest start event has
                            # the method name, and ActiveTests supplies data rows.
                            try:
                                payload = json.loads(message[len(stats_prefix):]).get("Payload") or {}
                            except ValueError:
                                continue
                            for case in payload.get("ActiveTests") or []:
                                if isinstance(case, dict) and "FullyQualifiedName" in case and "DisplayName" in case:
                                    identity = json.dumps([case["FullyQualifiedName"], case["DisplayName"]]).encode()
                                    activity.write(b", ".join([*fields[:-1], b"Active test: " + identity]) + b"\n")
            if status is not None:
                return status if status >= 0 else 128 - status
            time.sleep(0.2)


if __name__ == "__main__":
    trace_dir, activity_path, *command = sys.argv[1:]
    sys.exit(run_with_activity(Path(trace_dir), Path(activity_path), command))
