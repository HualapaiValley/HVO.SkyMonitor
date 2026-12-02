"""Collect a bounded, allowlisted diagnostic bundle for a local CameraAgent."""

import argparse
from contextlib import contextmanager
from dataclasses import dataclass
from datetime import datetime, timezone
import errno
import hashlib
import json
import math
import os
from pathlib import Path, PurePosixPath
import re
import shutil
import signal
import stat
import subprocess
import sys
import tempfile
import time
from typing import Optional


IS_LINUX = sys.platform == "linux"
PROC = Path("/proc")
CGROUP = Path("/sys/fs/cgroup")
APP = b"HVO.SkyMonitor.CameraAgent"
ARTIFACTS = {"linux": "linux.json", "counters": "runtime.json"}
MANIFEST = "profile-manifest.json"
MANIFEST_RESERVE = 2048
MAX_KERNEL_FILE = 65536
DEADLINE_MARGIN = 10
TOOL_MARGIN = 5
COUNTER_INTERVAL = 2
COUNTERS = {
    "dotnet.process.cpu.time": "s",
    "dotnet.process.memory.working_set": "By",
    "dotnet.gc.heap.total_allocated": "By",
    "dotnet.gc.collections": "{collection}",
    "dotnet.gc.last_collection.heap.size": "By",
    "dotnet.gc.pause.time": "s",
    "dotnet.thread_pool.thread.count": "{thread}",
    "dotnet.thread_pool.queue.length": "{work_item}",
    "dotnet.monitor.lock_contentions": "{contention}",
}
COUNTER_DIMENSIONS = {
    "dotnet.process.cpu.time": ("cpu.mode", ("user", "system")),
    "dotnet.gc.collections": ("gc.heap.generation", ("gen0", "gen1", "gen2")),
    "dotnet.gc.last_collection.heap.size": ("gc.heap.generation", ("gen0", "gen1", "gen2", "loh", "poh")),
}
ISO_TIME = re.compile(r"([0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2})"
                      r"(?:\.([0-9]{1,7}))?(Z|[+-][0-9]{2}:[0-9]{2})")


class ProfileError(Exception):
    """The message can be shown without exposing inputs from the target."""


class PrivateArgumentParser(argparse.ArgumentParser):
    def error(self, _message):
        super().error("invalid arguments. See --help for allowed options and bounds.")


def decimal(value, minimum, maximum):
    if re.fullmatch(r"[1-9][0-9]{0,9}", value) and minimum <= int(value) <= maximum:
        return int(value)
    raise argparse.ArgumentTypeError("integer out of bounds")


def container_selector(value):
    if re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9_.-]{0,127}", value):
        return value
    raise argparse.ArgumentTypeError("expected a local Docker container name or ID")


def arguments(argv):
    parser = PrivateArgumentParser(
        prog="profile:cameraagent", allow_abbrev=False,
        description="Collect local CameraAgent resource snapshots or allowlisted .NET runtime counters.",
    )
    parser.add_argument("--mode", choices=ARTIFACTS, required=True)
    target = parser.add_mutually_exclusive_group(required=True)
    target.add_argument("--pid", type=lambda value: decimal(value, 1, 2147483647))
    target.add_argument("--container", type=container_selector,
                        help="initial CameraAgent process in a local Docker container")
    parser.add_argument("--duration", type=lambda value: decimal(value, 5, 60), default=30,
                        metavar="SECONDS", help="observation window, 5–60 seconds (default 30)")
    parser.add_argument("--max-bytes", type=lambda value: decimal(value, 16384, 1048576), default=1048576,
                        metavar="BYTES", help="total bundle limit, 16384–1048576 bytes (default 1048576)")
    parser.add_argument("--output-dir", help="existing private diagnostic directory with mode 0700")
    parser.add_argument("--dry-run", action="store_true", help="print the plan without checking the target or writing files")
    args = parser.parse_args(argv)
    if not args.dry_run and not args.output_dir:
        parser.exit(2, "profile:cameraagent: live capture requires --output-dir.\n")
    return args


def plan(args):
    # Keep user-supplied paths, container names and command lines out of both manifests.
    return {
        "schema": "cameraagent-profile-v1",
        "status": "planned",
        "mode": args.mode,
        "target": {"kind": "container" if args.container else "pid"},
        "limits": {
            "duration_seconds": args.duration,
            "max_bytes": args.max_bytes,
            "deadline_seconds": args.duration + DEADLINE_MARGIN,
        },
        "artifact": {"name": ARTIFACTS[args.mode]},
    }


@contextmanager
def bounded_capture(seconds):
    """Cancel the foreground collection and give private staging time to unwind."""
    signals = (signal.SIGINT, signal.SIGTERM, signal.SIGALRM)

    def cancel(signum, _frame):
        signal.setitimer(signal.ITIMER_REAL, 0)
        for sig in signals:
            signal.signal(sig, signal.SIG_IGN)
        if signum == signal.SIGALRM:
            raise ProfileError("capture exceeded its deadline")
        raise ProfileError("capture interrupted")

    previous = {sig: signal.signal(sig, cancel) for sig in signals}
    old_umask = os.umask(0o077)
    try:
        signal.setitimer(signal.ITIMER_REAL, seconds)
        yield
    finally:
        signal.setitimer(signal.ITIMER_REAL, 0)
        os.umask(old_umask)
        for sig, handler in previous.items():
            signal.signal(sig, handler)


def tool_environment(*extra):
    environment = {"PATH": os.environ.get("PATH", os.defpath), "LC_ALL": "C"}
    environment.update({key: os.environ[key] for key in extra if key in os.environ})
    return environment


def check_export(path, file_limit, optional=False):
    try:
        metadata = path.lstat()
    except FileNotFoundError:
        if optional:
            return
        raise ProfileError("diagnostic tool did not produce an export") from None
    if not stat.S_ISREG(metadata.st_mode) or metadata.st_nlink != 1:
        raise ProfileError("unexpected counter export file")
    if metadata.st_size > file_limit:
        raise ProfileError("counter export exceeded its byte limit")


def wait_for_tool(child, timeout, watch_file, file_limit):
    if watch_file is None:
        return child.wait(timeout=timeout)
    deadline = time.monotonic() + timeout
    while True:
        check_export(watch_file, file_limit, optional=True)
        remaining = deadline - time.monotonic()
        if remaining <= 0:
            raise ProfileError("diagnostic tool exceeded its deadline")
        try:
            return child.wait(timeout=min(remaining, 0.1))
        except subprocess.TimeoutExpired:
            continue


def run_tool(command, timeout, file_limit, cwd, environment, stdout=subprocess.DEVNULL, watch_file=None):
    limiter, executable = map(shutil.which, ("prlimit", command[0]))
    if not limiter or not executable:
        raise ProfileError(f"install prlimit and the approved {command[0]} tool before collecting")
    limits = ["--core=0:0"]
    if watch_file is None:
        limits.append(f"--fsize={file_limit}:{file_limit}")
    # CoreCLR also uses file-backed executable mappings. Watch the private export
    # on the diagnostic volume instead of applying RLIMIT_FSIZE to the runtime.
    child = subprocess.Popen(
        [os.path.abspath(limiter), *limits, "--", os.path.abspath(executable), *command[1:]],
        cwd=cwd, env=environment, stdin=subprocess.DEVNULL, stdout=stdout, stderr=subprocess.DEVNULL,
        start_new_session=True,
    )
    try:
        try:
            status = wait_for_tool(child, timeout, watch_file, file_limit)
        except subprocess.TimeoutExpired:
            raise ProfileError("diagnostic tool exceeded its deadline") from None
    except BaseException:
        # The process group contains the collector, never the target.
        try:
            os.killpg(child.pid, signal.SIGKILL)
            child.wait(timeout=1)
        except (ProcessLookupError, subprocess.TimeoutExpired):
            pass
        raise
    if status != 0:
        raise ProfileError(f"{command[0]} diagnostic tool failed or reached its byte limit")


def local_container(container, staging):
    with tempfile.TemporaryDirectory(dir=staging) as config, tempfile.TemporaryFile(dir=staging) as reply:
        run_tool(
            ["docker", "--host", "unix:///var/run/docker.sock", "--config", config,
             "inspect", "--type", "container", "--format", "{{.Id}} {{.State.Pid}}", "--", container],
            3, 512, staging, tool_environment(), stdout=reply,
        )
        reply.seek(0)
        fields = re.fullmatch(rb"([0-9a-f]{64}) ([1-9][0-9]{0,9})\n", reply.read(513))
    if not fields or int(fields[2]) > 2147483647:
        raise ProfileError("local Docker did not return a running container PID")
    return int(fields[2]), fields[1].decode("ascii")


def read_limited(path, limit=MAX_KERNEL_FILE, optional=False):
    try:
        with path.open("rb") as source:
            data = source.read(limit + 1)
    except OSError as error:
        if optional and (isinstance(error, (FileNotFoundError, PermissionError)) or
                         error.errno in (errno.EOPNOTSUPP, errno.ENODATA, errno.ENOSYS)):
            return b""
        raise
    if len(data) > limit:
        raise ProfileError("diagnostic input reached its byte limit")
    return data


def process_stat(proc):
    # Fields after the final ') ' exclude the command name, which can contain parentheses.
    fields = read_limited(proc / "stat").rpartition(b") ")[2].split()
    try:
        return int(fields[19]), {"user": int(fields[11]), "system": int(fields[12])}
    except (IndexError, ValueError):
        raise ProfileError("could not verify the target process identity") from None


@dataclass(frozen=True)
class Target:
    pid: int
    start_ticks: int
    cgroup: Optional[PurePosixPath]


def identify(pid):
    proc = PROC / str(pid)
    try:
        start_ticks, _ = process_stat(proc)
        if proc.stat().st_uid != os.geteuid():
            raise ProfileError("run the helper as the target process user")
        executable = os.fsencode(os.readlink(proc / "exe")).rsplit(b"/", 1)[-1]
        if executable == b"dotnet":
            # Only the first application argument participates in identification.
            with (proc / "cmdline").open("rb") as source:
                fields = source.read(4096).split(b"\0", 2)
            if len(fields) == 3 and fields[1].rsplit(b"/", 1)[-1] == APP + b".dll":
                executable = APP
        if executable != APP:
            raise ProfileError("target is not the CameraAgent executable or its dotnet entrypoint")
        membership = read_limited(proc / "cgroup", optional=True)
        cgroup = next((os.fsdecode(line[3:]) for line in membership.split(b"\n") if line.startswith(b"0::")), "")
        if not cgroup.startswith("/") or cgroup.startswith("//") or ".." in cgroup.split("/"):
            cgroup = ""
        if start_ticks != process_stat(proc)[0]:
            raise ProfileError("target changed during capture")
    except (FileNotFoundError, PermissionError):
        raise ProfileError("could not verify the local CameraAgent process") from None
    return Target(pid, start_ticks, PurePosixPath(cgroup) if cgroup else None)


def verify_target(target):
    if identify(target.pid) != target:
        raise ProfileError("target changed during capture")


def integers(data, keys, separator, suffix=b""):
    values = {}
    for line in data.splitlines():
        key, _, value = line.partition(separator)
        value = value.strip()
        if key in keys and value.endswith(suffix):
            number = value[:len(value) - len(suffix)]
            if re.fullmatch(rb"[0-9]{1,20}", number):
                values[key.decode("ascii")] = int(number)
    return values


def pressure(directory, suffix=""):
    output = {}
    for resource in ("cpu", "memory", "io"):
        totals = {}
        for line in read_limited(directory / f"{resource}{suffix}", optional=True).splitlines():
            kind, _, fields = line.partition(b" ")
            if kind in (b"some", b"full"):
                total = integers(fields.replace(b" ", b"\n"), (b"total",), b"=")
                if total:
                    totals[kind.decode("ascii")] = total["total"]
        if totals:
            output[resource] = totals
    return output


def cgroup_snapshot(target):
    if target.cgroup is None or not (CGROUP / "cgroup.controllers").is_file():
        return None
    group = CGROUP / target.cgroup.relative_to("/")
    if not group.is_dir():
        return None
    cpu = read_limited(group / "cpu.max", optional=True).split()
    cpu_max = None
    if len(cpu) == 2 and re.fullmatch(rb"(max|[0-9]{1,20}) [0-9]{1,20}", b" ".join(cpu)):
        cpu_max = {"quota_usec": None if cpu[0] == b"max" else int(cpu[0]), "period_usec": int(cpu[1])}
    output = {"cpu.max": cpu_max}
    for name in ("memory.current", "memory.max"):
        raw = read_limited(group / name, optional=True).strip()
        if re.fullmatch(rb"[0-9]{1,20}", raw):
            output[name] = int(raw)
        elif name == "memory.max" and raw == b"max":
            output[name] = None
    for name, keys in (
        ("cpu.stat", (b"usage_usec", b"user_usec", b"system_usec", b"nr_periods", b"nr_throttled", b"throttled_usec")),
        ("memory.events", (b"low", b"high", b"max", b"oom", b"oom_kill")),
    ):
        output[name] = integers(read_limited(group / name, optional=True), keys, b" ")
    io_totals = {}
    for line in read_limited(group / "io.stat", optional=True).splitlines():
        device, _, fields = line.partition(b" ")
        if re.fullmatch(rb"[0-9]{1,10}:[0-9]{1,10}", device):
            for key, value in integers(fields.replace(b" ", b"\n"), (b"rbytes", b"wbytes", b"rios", b"wios"), b"=").items():
                io_totals[key] = io_totals.get(key, 0) + value
    output["io.stat"] = io_totals
    output.update({f"{resource}.pressure": totals for resource, totals in pressure(group, ".pressure").items()})
    return output


def linux_samples(target, duration):
    started = time.monotonic()
    proc = PROC / str(target.pid)
    samples = []
    for offset in (0, duration):
        if offset:
            time.sleep(max(0, started + offset - time.monotonic()))
        verify_target(target)
        status = read_limited(proc / "status")
        rss = (b"VmRSS", b"VmHWM", b"RssAnon", b"RssFile", b"RssShmem")
        snapshot = {
            "elapsed_seconds": round(time.monotonic() - started, 3),
            "proc": {
                "status": {**integers(status, rss, b":", b" kB"), **integers(status, (b"Threads",), b":")},
                "cpu_ticks": process_stat(proc)[1],
                "io": integers(read_limited(proc / "io", optional=True),
                               (b"read_bytes", b"write_bytes", b"rchar", b"wchar", b"syscr", b"syscw"), b":"),
            },
            "cgroup_v2": cgroup_snapshot(target),
            "system_pressure": pressure(PROC / "pressure"),
        }
        verify_target(target)
        samples.append(snapshot)
    return {"samples": samples}


def utc_text(timestamp):
    return timestamp.astimezone(timezone.utc).isoformat().replace("+00:00", "Z")


def runtime_time(value):
    match = ISO_TIME.fullmatch(value) if isinstance(value, str) else None
    if not match:
        return None
    fraction = (match[2] or "")[:6].ljust(6, "0")
    offset = "+00:00" if match[3] == "Z" else match[3]
    try:
        return utc_text(datetime.fromisoformat(f"{match[1]}.{fraction}{offset}"))
    except (ValueError, OverflowError):
        return None


def runtime_samples(raw):
    try:
        events = json.loads(raw)["Events"]
    except (ValueError, TypeError, KeyError, RecursionError):
        raise ProfileError("counter export could not be decoded") from None
    if not isinstance(events, list):
        raise ProfileError("unexpected counter export format")
    samples = []
    value_limit = 2**64
    for event in events:
        if not isinstance(event, dict) or event.get("provider") != "System.Runtime":
            continue
        display, kind, value = event.get("name"), event.get("counterType"), event.get("value")
        if not isinstance(display, str) or kind not in ("Metric", "Rate"):
            continue
        name, _, suffix = display.partition(" ")
        if name not in COUNTERS:
            continue
        unit = COUNTERS[name]
        expected_suffix = f"({unit} / {COUNTER_INTERVAL} sec)" if kind == "Rate" else f"({unit})"
        if display != name and suffix != expected_suffix:
            continue
        minimum = -value_limit if kind == "Rate" else 0
        if type(value) not in (int, float) or not minimum <= value <= value_limit or not math.isfinite(value):
            continue
        utc = runtime_time(event.get("timestamp"))
        tags = event.get("tags", "")
        if utc is None or not isinstance(tags, str) or event.get("meterTags") or event.get("instrumentTags"):
            continue
        sample = {"utc": utc, "name": name, "type": kind, "value": value}
        dimension = COUNTER_DIMENSIONS.get(name)
        if dimension:
            key, _, series = tags.partition("=")
            if key != dimension[0] or series not in dimension[1]:
                continue
            sample["series"] = series
        elif tags:
            continue
        samples.append(sample)
    if not samples:
        raise ProfileError("counter export contained no allowlisted samples")
    return samples


def same_diagnostic_namespace(target):
    return all((PROC / "self" / "ns" / kind).samefile(PROC / str(target.pid) / "ns" / kind)
               for kind in ("pid", "mnt"))


def collect_runtime(target, args, staging):
    if not same_diagnostic_namespace(target):
        raise ProfileError("counters require the target PID and mount namespaces")
    limit = args.max_bytes - MANIFEST_RESERVE
    with tempfile.TemporaryDirectory(dir=staging) as work:
        directory = Path(work)
        raw = directory / "raw-runtime.json"
        provider = "System.Runtime[" + ",".join(COUNTERS) + "]"
        duration = f"00:{args.duration // 60:02d}:{args.duration % 60:02d}"
        verify_target(target)
        run_tool(
            ["dotnet-counters", "collect", "--process-id", str(target.pid), "--counters", provider,
             "--refresh-interval", str(COUNTER_INTERVAL), "--maxHistograms", "1", "--maxTimeSeries", "64",
             "--resume-runtime:false", "--duration", duration, "--format", "json", "--output", raw.name],
            args.duration + TOOL_MARGIN, limit, directory,
            tool_environment("TMPDIR", "DOTNET_ROOT", "DOTNET_ROOT_ARM64", "DOTNET_ROOT_X64"),
            watch_file=raw,
        )
        verify_target(target)
        check_export(raw, limit)
        return {"refresh_interval_seconds": COUNTER_INTERVAL, "samples": runtime_samples(read_limited(raw, limit))}


def private_parent(path):
    parent = Path(path)
    info = parent.lstat()
    if not stat.S_ISDIR(info.st_mode) or info.st_uid != os.geteuid() or stat.S_IMODE(info.st_mode) != 0o700:
        raise ProfileError("output directory must be owned by the operator, mode 0700, and a real directory")
    return parent.resolve(strict=True)


def json_bytes(value, indent=None):
    return (json.dumps(value, indent=indent, allow_nan=False) + "\n").encode("utf-8")


def capture(args):
    if not IS_LINUX:
        raise ProfileError("live capture requires Linux. Use --dry-run to plan off-host")
    manifest = plan(args)
    with bounded_capture(manifest["limits"]["deadline_seconds"]):
        parent = private_parent(args.output_dir)
        with tempfile.TemporaryDirectory(prefix=".cameraagent-", dir=parent) as work:
            staging = Path(work)
            pid, container_id = local_container(args.container, staging) if args.container else (args.pid, None)
            target = identify(pid)
            if container_id and (target.cgroup is None or not
                                 {container_id, f"docker-{container_id}.scope"}.intersection(target.cgroup.parts)):
                raise ProfileError("local container PID did not match its cgroup")
            started = datetime.now(timezone.utc)
            if args.mode == "linux":
                data = linux_samples(target, args.duration)
            else:
                data = collect_runtime(target, args, staging)
            payload = json_bytes(data)
            final = staging.with_name(staging.name[1:])
            manifest.update(
                status="complete", bundle=final.name, started_utc=utc_text(started),
                finished_utc=utc_text(datetime.now(timezone.utc)),
            )
            manifest["target"].update(pid=pid, start_ticks=target.start_ticks)
            manifest["artifact"].update(bytes=len(payload), sha256=hashlib.sha256(payload).hexdigest())
            metadata = json_bytes(manifest, indent=2)
            if len(payload) + len(metadata) > args.max_bytes:
                raise ProfileError("profile bundle exceeded its byte limit")
            if final.exists() or final.is_symlink():
                raise ProfileError("profile bundle name is already in use")
            (staging / manifest["artifact"]["name"]).write_bytes(payload)
            (staging / MANIFEST).write_bytes(metadata)
            staging.rename(final)
    return manifest


def main(argv=None):
    args = arguments(argv)
    try:
        manifest = plan(args) if args.dry_run else capture(args)
    except ProfileError as error:
        print(f"CameraAgent profiling stopped. {error}.", file=sys.stderr)
        return 1
    except OSError:
        print("CameraAgent profiling stopped. Check local target access and the private output volume.", file=sys.stderr)
        return 1
    print(json_bytes(manifest, indent=2).decode("utf-8"), end="")
    return 0


if __name__ == "__main__":
    sys.exit(main())
