"""Local Docker ownership and exact-version S3 reads for the disposable qualifier."""

from collections import deque
from contextlib import contextmanager, nullcontext
import datetime as dt
import fcntl
import hashlib
import hmac
import http.client
import io
import json
import os
from pathlib import Path
import re
import selectors
import signal
import stat
import subprocess
import sys
import threading
import time
from urllib.parse import quote, urlencode
import xml.etree.ElementTree as ET

ID = re.compile(r"[0-9a-f]{64}")
PIN = "sha256:c20d112390b9a9ce8c11b8af95ad35bcaa62f4759663c09c936cd8d2b511f329"
IMAGE = "docker.io/pgsty/silo@" + PIN
CHILDREN = {
    "amd64": (
        "sha256:6f48a60830eb101e19f955124914554d73c4a4721396d3d13d61634e1396eadf",
        "sha256:f8cec3d6c63585d664c035acecfacb92dc974ab70c1f57a528d5baa3c224e082",
    ),
    "arm64": (
        "sha256:dad2a4bc279f9095d9835398dda266abd4f2f7486d0cb66a071951f1e4a6791d",
        "sha256:66e09caa8c3e0e834de2202d9a4c45a9a0608f63ab2061a8f3953ae23fc135e7",
    ),
}
LABEL = "io.hvo.qualification.invocation"
INSTANCE_LABEL = "io.hvo.skymonitor.instance-id"
PROJECT_LABEL = "com.docker.compose.project"
SILO_MEMORY_LIMIT = 2**30
DOCKER_RESOURCES = {"container", "network", "image", "volume", "compose"}
DOCKER_VERBS = {"create", "events", "exec", "info", "inspect", "kill", "load", "logs", "ls", "ps", "pull",
                "restart", "rm", "run", "start", "stop", "up", "version"}
_SENSITIVE_LINE = re.compile(
    r"(?i)\b(?:[\w-]*(?:password|passwd|secret|token|credential|access[_-]?key|root[_-]?user|authorization)[\w-]*"
    r"|bearer|basic)[\"']?\s*(?:[=:]|\s)"
)


class QualificationError(Exception):
    pass


class S3StartupError(QualificationError):
    """A known temporary failure before an exact object can be read."""


def require(condition, message):
    if not condition:
        raise QualificationError(message)


def canonical(path, *, exists=True):
    path = Path(path)
    require(path.is_absolute() and path.resolve(strict=exists) == path, "path must be absolute and canonical")
    return path


def private(path, *, directory=True):
    info = path.lstat()
    shape = stat.S_ISDIR if directory else stat.S_ISREG
    require(shape(info.st_mode) and info.st_uid == os.getuid() and not info.st_mode & 0o077,
            "expected an owner-only directory or file")
    return path


def digest(path):
    with path.open("rb") as source:
        return hashlib.file_digest(source, "sha256").hexdigest()


def encode(value):
    return json.dumps(value, sort_keys=True, separators=(",", ":"), allow_nan=False)


def _reject_non_json_constant(token):
    raise ValueError(f"Non-standard JSON constant: {token}")


def sync_directory(path):
    fd = os.open(path, os.O_RDONLY | os.O_DIRECTORY)
    try:
        os.fsync(fd)
    finally:
        os.close(fd)


def create_file(path, content):
    with path.open("x", encoding="utf-8") as output:
        output.write(content)
        output.flush()
        os.fsync(output.fileno())
    sync_directory(path.parent)


def docker_failure(args, returncode, stderr):
    # Keep command names only. Arguments and stdin may contain credentials.
    prefix = args[1:3] if len(args) > 1 and args[1] in DOCKER_RESOURCES else args[1:2]
    verb = " ".join(word for word in prefix if word in DOCKER_RESOURCES or word in DOCKER_VERBS)
    message = f"docker {verb or 'command'} failed (exit {returncode})"
    # Docker and commands run by `exec` can echo env entries, signed URLs and login diagnostics.
    lines = []
    for line in stderr.splitlines():
        line = re.sub(r"\x1b\[[0-?]*[ -/]*[@-~]", "", line)
        if _SENSITIVE_LINE.search(line):
            lines.append("[redacted Docker stderr line]")
        else:
            line = re.sub(r"(https?://)[^\s/@]+@([^\s/]+)", r"\1[redacted]@\2", line)
            line = re.sub(r"(https?://[^\s?]+)\?[^\s]+", r"\1?[redacted]", line)
            lines.append("".join(character for character in line if character.isprintable()).strip())
    detail = "\n".join(lines).strip()
    return f"{message}: {detail[:4096]}" if detail else message


_RUN_SIGNALS = (signal.SIGINT, signal.SIGTERM, signal.SIGHUP, signal.SIGALRM)
_active_run_signal_guard = None


class _RunSignalGuard:
    def __init__(self):
        self.handlers = {}
        self.pending = deque()
        self.defer_depth = 1
        self.active = True
        self.install_error = None

    def __call__(self, signum, frame):
        if not self.active:
            self.handlers[signum](signum, frame)
        elif self.defer_depth:
            self.pending.append((signum, frame))
        else:
            # Latch before calling code that can raise. Unwinding a failed
            # handshake or communicate must already be safe from another stop.
            self.defer_depth = 1
            self.handlers[signum](signum, frame)
            self.defer_depth = 0

    def replay(self, *, draining=False):
        first_error = None
        while self.pending:
            signum, frame = self.pending.popleft()
            try:
                if draining or self.defer_depth:
                    self.handlers[signum](signum, frame)
                else:
                    self(signum, frame)
            except BaseException as error:
                if not draining:
                    raise
                if first_error is None:
                    first_error = error
        if first_error is not None:
            raise first_error

    @contextmanager
    def interruptible(self, scope):
        with scope():
            previous = self.defer_depth
            try:
                if previous == 1:
                    self.replay()
                self.defer_depth = previous - 1
                if previous == 1:
                    # Catch a delivery latched as the first replay returned,
                    # before the store that made the window interruptible.
                    self.replay()
                yield
            finally:
                self.defer_depth = previous

    @contextmanager
    def defer(self):
        previous = self.defer_depth
        try:
            self.defer_depth = previous + 1
            yield
        except BaseException:
            # Keep a failing interruptible operation latched until its
            # window closes. A nested deferred section keeps its own depth.
            self.defer_depth = previous or 1
            raise
        else:
            if previous == 0:
                self.replay()
            self.defer_depth = previous
            if previous == 0:
                self.replay()


def _install_run_handlers(guard, action, index=0):
    if index == len(_RUN_SIGNALS):
        return action(guard)

    signum = _RUN_SIGNALS[index]
    previous = signal.getsignal(signum)
    if isinstance(previous, _RunSignalGuard) and not previous.active:
        previous = previous.handlers[signum]
    if not callable(previous):
        return _install_run_handlers(guard, action, index + 1)

    guard.handlers[signum] = previous
    # CPython checks pending signals before replacing a handler. Protect
    # each attempt with its successor, including the entry to the finally.
    # Four attempts cover up to three interruptions without a retry loop.
    try:
        try:
            try:
                try:
                    signal.signal(signum, guard)
                    return _install_run_handlers(guard, action, index + 1)
                except BaseException as error:
                    if guard.install_error is None:
                        guard.install_error = error
                    raise
                finally:
                    signal.signal(signum, previous)
            finally:
                if signal.getsignal(signum) is not previous:
                    signal.signal(signum, previous)
        finally:
            if signal.getsignal(signum) is not previous:
                signal.signal(signum, previous)
    finally:
        if signal.getsignal(signum) is not previous:
            signal.signal(signum, previous)


def _run_signal_guard(action):
    global _active_run_signal_guard
    if threading.current_thread() is not threading.main_thread():
        return action(_RunSignalGuard())
    if _active_run_signal_guard is not None:
        with _active_run_signal_guard.defer():
            return action(_active_run_signal_guard)

    guard = _RunSignalGuard()
    failure = None

    def invoke(guard):
        global _active_run_signal_guard
        nonlocal failure
        _active_run_signal_guard = guard
        try:
            return action(guard)
        except BaseException as error:
            failure = error

    try:
        result = _install_run_handlers(guard, invoke)
    except BaseException as error:
        if failure is None:
            failure = guard.install_error if guard.install_error is not None else error
    finally:
        # Even after exhausting restore attempts a remaining wrapper must
        # still deliver subsequent signals to the original handler.
        guard.active = False
        _active_run_signal_guard = None
    try:
        guard.replay(draining=True)
    except BaseException as error:
        if failure is None:
            failure = error
    if failure is not None:
        raise failure
    return result


class _CommandProcess(subprocess.Popen):
    """Use Popen's pipe setup and communication with a bounded POSIX exec handshake."""

    def __init__(self, deadline, timeout, interruptible, defer):
        self.returncode = None
        self.pid = None
        self._pidfd = None
        self._observed_returncode = None
        self.stdin = self.stdout = self.stderr = None
        self.deadline = deadline
        self.timeout = timeout
        self.interruptible = interruptible
        self.defer = defer

    def launch(self, args, *, env, cwd, data, log, docker):
        super().__init__(
            args, env=env, cwd=cwd, stdin=subprocess.PIPE if data is not None else subprocess.DEVNULL,
            stdout=subprocess.PIPE if log is None else log,
            stderr=subprocess.PIPE if docker else subprocess.DEVNULL if log is None else log,
            text=True, start_new_session=True)

    def remaining(self):
        remaining = self.deadline - time.monotonic()
        if remaining <= 0:
            raise subprocess.TimeoutExpired(self.args, self.timeout)
        return remaining

    def _execute_child(self, args, executable, preexec_fn, close_fds, pass_fds, cwd, env,
                       startupinfo, creationflags, shell, p2cread, p2cwrite, c2pread, c2pwrite,
                       errread, errwrite, restore_signals, gid, gids, uid, umask,
                       start_new_session, process_group):
        # Commands passes an argument vector and uses CPython's POSIX fork/exec
        # primitive. Disable vfork so the parent gets the PID even if the
        # child stalls before setsid or exec. No Python hook runs in the child.
        sys.audit("subprocess.Popen", args[0], args, cwd, env)
        program = os.fsencode(args[0])
        search = ((program,) if os.path.dirname(program) else
                  tuple(os.path.join(os.fsencode(directory), program) for directory in os.get_exec_path(env)))
        environment = None
        if env is not None:
            environment = []
            for key, value in env.items():
                key = os.fsencode(key)
                if b"=" in key:
                    raise ValueError("illegal environment variable name")
                environment.append(key + b"=" + os.fsencode(value))

        # CPython 3.14 removed the explicit vfork flag. On Linux, requesting
        # the existing group ID disables vfork without changing credentials.
        fork_options = (False,) if sys.version_info < (3, 14) else ()
        if not fork_options and sys.platform == "linux":
            real, effective, saved = os.getresgid()
            require(real == effective == saved, "bounded command launch needs matching group IDs")
            gid = effective

        # Commands owns cancellation. Popen's courtesy wait on SIGINT could
        # reap a leader before Commands has killed the remaining group.
        self._sigint_wait_secs = -1
        error_read = None
        try:
            error_read, error_write = os.pipe()
            try:
                if error_write < 3:
                    replacement = fcntl.fcntl(error_write, fcntl.F_DUPFD_CLOEXEC, 3)
                    os.close(error_write)
                    error_write = replacement
                self.pid = subprocess._fork_exec(
                    args, search, close_fds, (error_write,), cwd, environment,
                    p2cread, p2cwrite, c2pread, c2pwrite, errread, errwrite,
                    error_read, error_write, restore_signals, start_new_session,
                    process_group, gid, gids, uid, umask, None, *fork_options)
                # Finish handing the close-on-exec descriptor to FileIO
                # before replaying any stop.
                self._pidfd = io.FileIO("command pidfd", opener=lambda *_: os.pidfd_open(self.pid, 0))
                self._child_created = True
            finally:
                os.close(error_write)
            self._close_pipe_fds(p2cread, p2cwrite, c2pread, c2pwrite, errread, errwrite)

            # Only fd/PID registration is deferred. EOF means exec closed the
            # close-on-exec pipe, or the child died. A payload reports failure.
            payload = bytearray()
            with self.interruptible(), selectors.PollSelector() as selector:
                selector.register(error_read, selectors.EVENT_READ)
                while len(payload) <= 50000:
                    if not selector.select(self.remaining()):
                        continue
                    chunk = os.read(error_read, 50001 - len(payload))
                    if not chunk:
                        break
                    payload.extend(chunk)
        finally:
            if error_read is not None:
                os.close(error_read)
        if payload:
            self._raise_exec_error(payload, cwd)

    def _raise_exec_error(self, payload, cwd):
        # CPython's child reports exception name, hex errno and failure stage.
        try:
            kind, code, stage = payload.split(b":", 2)
            error = int(code, 16)
        except ValueError:
            raise subprocess.SubprocessError("invalid child exec error") from None
        if error:
            path = self.args[0]
            if stage.startswith(b"noexec"):
                path = cwd if stage == b"noexec:chdir" else None
            raise OSError(error, os.strerror(error), path)
        if kind == b"ValueError":
            raise ValueError(os.fsdecode(stage))
        raise subprocess.SubprocessError(os.fsdecode(stage))

    def _waitid(self, flags):
        if self._pidfd is None:
            # Registration failed after fork. Only a waitable child of this
            # process may be signaled, and only while its PID is unreaped.
            return os.waitid(os.P_PID, self.pid, os.WEXITED | flags)
        return os.waitid(os.P_PIDFD, self._pidfd.fileno(), os.WEXITED | flags)

    def _publish_exit(self):
        # ECHILD after our own interrupted reap must retain the saved status.
        # Without an observation (e.g. SIGCHLD ignored) follow Popen's default.
        self.returncode = 0 if self._observed_returncode is None else self._observed_returncode
        if self._pidfd is not None:
            self._pidfd.close()

    def _wait_for_exit(self, flags=0):
        try:
            info = self._waitid(os.WNOWAIT | flags)
        except ChildProcessError:
            self._publish_exit()
            return False
        if info is None:
            return False
        self._observed_returncode = info.si_status if info.si_code == os.CLD_EXITED else -info.si_status
        return True

    def _reap_observed(self):
        # Keep the observation across an exception after the kernel reaps.
        with self.defer():
            try:
                self._waitid(os.WNOHANG)
            except ChildProcessError:
                pass
            self._publish_exit()

    def _try_wait(self, wait_flags):
        # Popen holds _waitpid_lock and expects a waitpid-format status.
        if self.returncode is None and self._wait_for_exit(wait_flags):
            self._reap_observed()
        code = self.returncode
        if code is None:
            return 0, 0
        return self.pid, code << 8 if code >= 0 else -code

    def _internal_poll(self, _deadstate=None):
        # Popen.poll and Popen.__del__ bypass _try_wait by default.
        if self.returncode is None:
            with self.defer():
                if self._waitpid_lock.acquire(False):
                    try:
                        if self.returncode is None:
                            self._try_wait(os.WNOHANG)
                    except OSError:
                        if _deadstate is not None:
                            return _deadstate
                        raise
                    finally:
                        self._waitpid_lock.release()
        return self.returncode

    def _wait(self, timeout):
        # Use the same protected nonblocking lock handoff for poll and wait.
        # Sleep outside it so a live child cannot defer a stop indefinitely.
        if timeout is not None and timeout < 0 and self.returncode is None:
            # Popen calls _wait even when its SIGINT grace period is zero.
            raise subprocess.TimeoutExpired(self.args, timeout)
        end = None if timeout is None else time.monotonic() + timeout
        delay = 0.0005
        while self._internal_poll() is None:
            delay = min(delay * 2, 0.05)
            if end is not None:
                remaining = end - time.monotonic()
                if remaining <= 0:
                    raise subprocess.TimeoutExpired(self.args, timeout)
                time.sleep(min(delay, remaining))
            else:
                time.sleep(delay)
        return self.returncode

    def terminate_and_reap(self):
        if self.pid is None:
            return
        with self.defer(), self._waitpid_lock:
            if self.returncode is not None:
                return
            exited = self._wait_for_exit(os.WNOHANG)
            if self.returncode is not None:  # ECHILD, including an interrupted reap
                return
            if not exited:
                self._kill_group()
                try:
                    if self._pidfd is None:
                        os.kill(self.pid, signal.SIGKILL)
                    else:
                        signal.pidfd_send_signal(self._pidfd.fileno(), signal.SIGKILL)
                except ProcessLookupError:
                    pass
                if not self._wait_for_exit():
                    return
            # An exited leader still pins its group until reaped. Kill any
            # pipe holders, including helpers started during the direct kill.
            self._kill_group()
            self._reap_observed()

    def _kill_group(self):
        try:
            os.killpg(self.pid, signal.SIGKILL)
        except (ProcessLookupError, PermissionError):
            pass

    def close_pipes(self):
        if self.returncode is not None and self._pidfd is not None:
            self._pidfd.close()
        for stream in (self.stdin, self.stdout, self.stderr):
            if stream is not None and not stream.closed:
                stream.close()


class Commands:
    """Run commands with one timeout for launch and communication."""

    def __init__(self, seconds, *, command_scope=None):
        self.deadline = time.monotonic() + seconds
        self.command_scope = command_scope

    def run(self, args, *, env=None, data=None, cwd=None, seconds=30, log=None):
        start = time.monotonic()
        require(self.deadline > start, "command deadline elapsed")
        timeout = min(seconds, self.deadline - start)
        deadline = start + timeout
        docker = Path(args[0]).name == "docker"
        scope = self.command_scope() if self.command_scope is not None else nullcontext((nullcontext, nullcontext))

        def execute(guard):
            failure = None
            try:
                with scope as (scope_interruptible, _):
                    def interruptible():
                        return guard.interruptible(scope_interruptible)

                    child = _CommandProcess(deadline, timeout, interruptible, guard.defer)
                    try:
                        child.launch(args, env=env, cwd=cwd, data=data, log=log, docker=docker)
                        with interruptible():
                            try:
                                result, stderr = child.communicate(data, timeout=child.remaining())
                            except BaseException as error:
                                # Save the operation's failure before leaving the
                                # interruptible window and entering owned cleanup.
                                failure = error
                    except BaseException as error:
                        if failure is None:
                            failure = error
                    finally:
                        try:
                            if child.pid is not None and child.returncode is None:
                                child.terminate_and_reap()
                        finally:
                            child.close_pipes()
                    if failure is None:
                        if child.returncode:
                            raise QualificationError(docker_failure(args, child.returncode, stderr) if docker else
                                                     f"{Path(args[0]).name} command failed (exit {child.returncode})")
                        return result
            except BaseException:
                # A scoped stop can also raise as the command scope exits.
                # Preserve the failure that already ended the operation.
                if failure is None:
                    raise
            if isinstance(failure, subprocess.TimeoutExpired):
                failure.timeout = timeout
            try:
                raise failure
            finally:
                failure = None

        return _run_signal_guard(execute)


def silo_cgroup_memory(item, *, proc=Path("/proc"), cgroups=Path("/sys/fs/cgroup")):
    pid = item["State"]["Pid"]
    if pid <= 0:
        return None
    identity = item["Id"]
    require(ID.fullmatch(identity) is not None, "invalid Silo container ID")
    try:
        membership = (proc / str(pid) / "cgroup").read_text().splitlines()
        paths = [Path(line.removeprefix("0::")) for line in membership if line.startswith("0::/")]
        require(len(paths) == 1 and paths[0].name in (identity, f"docker-{identity}.scope") and
                ".." not in paths[0].parts, "Silo process has no matching cgroup v2 membership")
        path = cgroups / paths[0].relative_to("/")
        generation = path.stat().st_ino
        stats = dict(line.split() for line in (path / "memory.stat").read_text().splitlines())
        events = {key: int(value) for key, value in
                  (line.split() for line in (path / "memory.events").read_text().splitlines())}
        limit = (path / "memory.max").read_text().strip()
        require(limit == str(SILO_MEMORY_LIMIT) and item["HostConfig"]["Memory"] == SILO_MEMORY_LIMIT,
                "Silo did not retain the shipped 1 GiB memory limit")
        current = int((path / "memory.current").read_text())
        if path.stat().st_ino != generation:
            return None
        require({"oom", "oom_kill"} <= events.keys(), "Silo cgroup did not expose OOM event counters")
        return {"containerId": identity, "cgroupInode": generation, "limitBytes": SILO_MEMORY_LIMIT,
                "currentBytes": current, "anonymousBytes": int(stats["anon"]), "fileBytes": int(stats["file"]),
                "fileDirtyBytes": int(stats["file_dirty"]), "fileWritebackBytes": int(stats["file_writeback"]),
                "events": events, "containerOomKilled": item["State"]["OOMKilled"]}
    except (FileNotFoundError, ProcessLookupError):
        # A container exit may remove this generation between Docker inspection and sampling.
        return None


class Docker:
    def __init__(self, command, socket, config, invocation, root, instance=None):
        self.command = command
        socket = canonical(socket)
        require(stat.S_ISSOCK(socket.stat().st_mode), "Docker must use a local Unix socket")
        self.env = {key: value for key, value in os.environ.items()
                    if not key.startswith(("DOCKER_", "COMPOSE_")) and key != "BUILDX_BUILDER"}
        self.env.update(DOCKER_CONFIG=str(config), DOCKER_HOST=f"unix://{socket}")
        self.invocation = invocation
        self.instance = instance
        self.project = "hvo-skymonitor-" + instance.replace("-", "") if instance else None
        self.root = root
        self.ids = {"container": set(), "network": set()}
        self.names = {"container": set(), "network": set()}
        if instance:
            self.names["container"].update((self.project, self.project + "-silo", self.project + "-replay"))
            self.names["network"].update((self.project + "_default", self.project + "_silo"))

    def run(self, *args, data=None, seconds=30):
        return self.command.run(["docker", *args], env=self.env, data=data, seconds=seconds)

    @staticmethod
    def arch(name):
        return {"x86_64": "amd64", "aarch64": "arm64"}.get(name, name)

    def native_arch(self):
        info = json.loads(self.run("info", "--format", "{{json .}}"))
        arch = self.arch(os.uname().machine)
        require(os.uname().sysname == info["OSType"].capitalize() == "Linux" and
                arch in CHILDREN and self.arch(info["Architecture"]) == arch,
                "the host and local Docker daemon must use the same supported Linux architecture")
        return arch

    def listing(self, kind):
        flags = ["--all"] if kind == "container" else []
        output = self.run(kind, "ls", *flags, "--no-trunc", "--quiet")
        items = output.splitlines()
        require(all(ID.fullmatch(item) for item in items) and len(set(items)) == len(items),
                "Docker inventory did not return unique full IDs")
        return items

    def inspect(self, kind, identity, *, seconds=30):
        output = self.run(kind, "inspect", identity, seconds=seconds)
        try:
            value = json.loads(output, parse_constant=_reject_non_json_constant)
        except (json.JSONDecodeError, ValueError) as error:
            raise QualificationError("Docker inspection returned malformed JSON") from error
        require(isinstance(value, list) and len(value) == 1 and isinstance(value[0], dict) and
                value[0].get("Id") == identity,
                "Docker inspection did not return the requested ID")
        return value[0]

    def inspect_if_present(self, kind, identity):
        try:
            return self.inspect(kind, identity)
        except QualificationError:
            if identity in self.listing(kind):
                raise
            return None

    def labels(self, kind, item):
        return (item["Config"]["Labels"] if kind == "container" else item["Labels"]) or {}

    def owns(self, kind, item):
        labels = self.labels(kind, item)
        if labels.get(LABEL) == self.invocation:
            return True
        if self.instance is None:
            return False
        if kind == "network":
            return labels.get(PROJECT_LABEL) == self.project and item["Name"] in self.names[kind]
        if labels.get(INSTANCE_LABEL) != self.instance:
            return False
        return labels.get(PROJECT_LABEL) == self.project or labels.get("io.hvo.skymonitor.component") == "SiloProbe"

    def inventory(self, *, check_mounts=False):
        owned = []
        foreign = []
        for kind in self.ids:
            for identity in self.listing(kind):
                item = self.inspect_if_present(kind, identity)
                if item is None:
                    continue
                name = item["Name"].lstrip("/")
                if self.owns(kind, item):
                    owned.append((kind, identity))
                elif identity in self.ids[kind] or name in self.names[kind]:
                    foreign.append((kind, identity))
                elif check_mounts and kind == "container":
                    for mount in item["Mounts"]:
                        source = mount.get("Source") or ""
                        if not source.strip():
                            continue
                        source = Path(source).resolve()
                        require(not (source == self.root or source in self.root.parents or self.root in source.parents),
                                "an existing container has an overlapping mount")
        return owned, foreign

    def require_retired_instance(self):
        owned, foreign = self.inventory(check_mounts=True)
        names = {self.project + suffix for suffix in ("", "-silo", "-replay")}
        for kind, identity in owned + foreign:
            if kind != "container":
                continue
            item = self.inspect_if_present(kind, identity)
            if item is None:
                continue
            labels = self.labels(kind, item)
            managed_service = (labels.get(INSTANCE_LABEL) == self.instance and labels.get(PROJECT_LABEL) == self.project
                               and labels.get("com.docker.compose.service") in ("cameraagent", "silo", "replay-runner"))
            require(item["Name"].lstrip("/") not in names and not managed_service,
                    "previous CameraAgent or Silo container survived retirement")

    def require_fresh(self):
        owned, foreign = self.inventory(check_mounts=True)
        require(not owned and not foreign, "Docker resources already occupy the reserved identity or names")

    def create(self, kind, name, *args):
        self.names[kind].add(name)
        self.require_name_free(kind, name)
        flags = ["--name", name] if kind == "container" else []
        identity = self.run(kind, "create", "--label", f"{LABEL}={self.invocation}",
                            *flags, *args, *([name] if kind == "network" else [])).strip()
        require(ID.fullmatch(identity), "Docker create did not return a full ID")
        self.ids[kind].add(identity)
        item = self.inspect(kind, identity)
        require(item["Name"].lstrip("/") == name and self.labels(kind, item).get(LABEL) == self.invocation,
                "created resource did not read back with its invocation label")
        return identity

    def require_name_free(self, kind, name):
        for identity in self.listing(kind):
            item = self.inspect_if_present(kind, identity)
            require(item is None or item["Name"].lstrip("/") != name, "reserved Docker name is already in use")

    def cleanup(self):
        self.command = Commands(120)
        owned, _ = self.inventory()
        for kind, identity in owned:
            item = self.inspect_if_present(kind, identity)
            if item is not None and self.owns(kind, item):
                flags = ["--force"] if kind == "container" else []
                try:
                    self.run(kind, "rm", *flags, identity)
                except QualificationError:
                    if identity in self.listing(kind):
                        raise
        owned, foreign = self.inventory()
        require(not owned and not foreign, "final Docker inventory is not empty for this invocation")


def check_silo(item, arch, *, sync="on"):
    manifest, config = CHILDREN[arch]
    descriptor = item.get("ImageManifestDescriptor") or {}
    if descriptor:
        image_ok = (item["Image"] in (PIN, manifest) and descriptor["digest"] == manifest and
                    descriptor["platform"]["architecture"] == arch and descriptor["platform"]["os"] == "linux")
    else:
        image_ok = item["Image"] == config
    require(image_ok, "running Silo is not the pinned native image")
    require(f"MINIO_FS_OSYNC={sync}" in item["Config"]["Env"] and not item["HostConfig"]["PortBindings"],
            "Silo sync or private listener contract differs")
    networks = list(item["NetworkSettings"]["Networks"].values())
    require(len(networks) == 1 and networks[0]["NetworkID"], "Silo must join exactly one private network")
    return {"indexDigest": PIN, "manifestDigest": manifest, "configDigest": config, "osync": sync}, networks[0]


def retry(action, seconds, message, *, process=None, interval=0.2):
    deadline = time.monotonic() + seconds
    while time.monotonic() < deadline:
        if process is not None:
            require(process.poll() is None, "the local CameraAgent process exited")
        try:
            result = action()
        except (OSError, http.client.HTTPException):
            result = None
        if result:
            return result
        remaining = deadline - time.monotonic()
        if remaining <= 0:
            break
        time.sleep(min(interval, remaining))
    raise QualificationError(message)


class S3:
    STARTUP_CODES = {"SlowDown", "ServiceUnavailable", "XMinioServerNotInitialized", "XMinioIAMNotInitialized"}
    INITIALIZING_CODES = {"XMinioServerNotInitialized", "XMinioIAMNotInitialized"}

    def __init__(self, host, port, bucket, access, secret, *, tls_context=None):
        self.host = host
        self.port = port
        self.bucket = bucket
        self.access = access
        self.secret = secret
        self.tls_context = tls_context

    def open(self, method, key, *, version=None, body=b"", content_type=None, query=None, timeout=10):
        stamp = dt.datetime.now(dt.timezone.utc).strftime("%Y%m%dT%H%M%SZ")
        scope = f"{stamp[:8]}/us-east-1/s3/aws4_request"
        payload_hash = hashlib.sha256(body).hexdigest()
        path = quote(f"/{self.bucket}/{key}", safe="/")
        if not key:
            path = path.rstrip("/")
        query = dict(query or {})
        if version is not None:
            query["versionId"] = version
        if method == "VERSION":
            query["versioning"] = ""
        query = urlencode(sorted(query.items()), quote_via=quote)
        method = "PUT" if method == "VERSION" else method
        host = f"[{self.host}]" if ":" in self.host else self.host
        headers = {"host": f"{host}:{self.port}", "x-amz-content-sha256": payload_hash, "x-amz-date": stamp}
        if content_type is not None:
            headers["content-type"] = content_type
        headers = dict(sorted(headers.items()))
        signed = ";".join(headers)
        canonical_headers = "".join(f"{key}:{value}\n" for key, value in headers.items())
        request = f"{method}\n{path}\n{query}\n{canonical_headers}\n{signed}\n{payload_hash}"
        message = f"AWS4-HMAC-SHA256\n{stamp}\n{scope}\n{hashlib.sha256(request.encode()).hexdigest()}"
        signing_key = ("AWS4" + self.secret).encode()
        for part in scope.split("/"):
            signing_key = hmac.digest(signing_key, part.encode(), "sha256")
        signature = hmac.digest(signing_key, message.encode(), "sha256").hex()
        headers["authorization"] = f"AWS4-HMAC-SHA256 Credential={self.access}/{scope}, SignedHeaders={signed}, Signature={signature}"
        if self.tls_context is None:
            connection = http.client.HTTPConnection(self.host, self.port, timeout=timeout)
        else:
            connection = http.client.HTTPSConnection(self.host, self.port, timeout=timeout, context=self.tls_context)
        try:
            connection.request(method, path + ("?" + query if query else ""), body=body, headers=headers)
            return connection, connection.getresponse()
        except BaseException:
            connection.close()
            raise

    def request(self, method, key="", *, limit=16 * 1024 * 1024, **kwargs):
        for delay in (0.25, 0.5, 1, 2, 4, 4, 4, None):
            connection, response = self.open(method, key, **kwargs)
            try:
                initializing = False
                if response.status == 503 and delay is not None:
                    initializing = self.error_code(response) in self.INITIALIZING_CODES
                if not initializing:
                    require(response.status in (200, 201, 204), f"Silo {method} returned HTTP {response.status}")
                    payload = response.read(limit + 1)
                    require(len(payload) <= limit, "Silo response exceeded its length bound")
                    return payload, response.getheader("x-amz-version-id")
            finally:
                connection.close()
            time.sleep(delay)

    def object_versions(self, key):
        body, _ = self.request("GET", query={"prefix": key, "versions": ""})
        try:
            listing = ET.fromstring(body)
        except ET.ParseError:
            raise QualificationError("Silo exact-key version enumeration was invalid") from None
        require(listing.findtext("{*}IsTruncated") == "false", "Silo exact-key version enumeration was truncated")
        return {item.findtext("{*}VersionId") for item in listing
                if item.tag.rsplit("}", 1)[-1] in ("Version", "DeleteMarker") and item.findtext("{*}Key") == key}

    def verify(self, locator, *, document=False, recovery_deadline=None):
        require(locator["bucket"] == self.bucket, "publication names a different bucket")
        while True:
            try:
                return self._verify_exact(locator, document)
            except S3StartupError:
                if recovery_deadline is None or (remaining := recovery_deadline - time.monotonic()) <= 0:
                    raise
                time.sleep(min(0.2, remaining))
                if time.monotonic() >= recovery_deadline:
                    raise

    def bucket_ready(self, timeout):
        connection, response = self.open("GET", "", query={"versioning": ""}, timeout=timeout)
        try:
            if response.status == 200:
                payload = response.read(4097)
                require(len(payload) <= 4096, "Silo bucket versioning readiness exceeded its response bound")
                try:
                    versioning = ET.fromstring(payload)
                except ET.ParseError:
                    raise QualificationError("Silo bucket versioning readiness returned invalid XML") from None
                require(versioning.findtext("{*}Status") == "Enabled", "Silo bucket versioning is not enabled")
                return True
            code = self.error_code(response)
            if self.is_starting(response.status, code):
                return False
            raise QualificationError(f"Silo bucket readiness returned HTTP {response.status} s3Code={code!r}")
        finally:
            connection.close()

    @classmethod
    def is_starting(cls, status, code):
        return (status == 503 and code is None or
                status in (429, 500, 503) and code in cls.STARTUP_CODES)

    @staticmethod
    def error_code(response):
        """Read a bounded S3 error body, falling back to the response headers."""
        header = response.getheader("x-minio-error-code") or response.getheader("x-amz-error-code")
        try:
            body = response.read(8192)
            code = ET.fromstring(body).findtext("{*}Code") if body else None
        except (OSError, http.client.HTTPException, ET.ParseError):
            code = None
        return code or header

    def _verify_exact(self, locator, document):
        key, version = locator["key"], locator["versionId"]
        witness = f"Silo exact read key={key!r} requestedVersionId={version!r}"
        try:
            connection, response = self.open("GET", key, version=version)
        except (ConnectionError, TimeoutError) as error:
            raise S3StartupError(f"{witness} HTTP=unavailable s3Code=None returnedVersionId=None "
                                 f"({type(error).__name__})") from None
        try:
            status = response.status
            returned = response.getheader("x-amz-version-id")
            code = self.error_code(response) if status != 200 else (
                response.getheader("x-minio-error-code") or response.getheader("x-amz-error-code"))
            detail = f"{witness} HTTP={status} s3Code={code!r} returnedVersionId={returned!r}"
            if status != 200 or returned != version:
                if self.is_starting(status, code):
                    raise S3StartupError(detail)
                raise QualificationError(detail)
            hasher = hashlib.sha256()
            size = 0
            content = bytearray()
            try:
                for block in iter(lambda: response.read(1024 * 1024), b""):
                    size += len(block)
                    require(size <= locator.get("length", 16 * 1024 * 1024),
                            f"{detail}: object exceeds its committed length bound")
                    hasher.update(block)
                    if document:
                        content.extend(block)
            except (TimeoutError, ConnectionError, http.client.IncompleteRead) as error:
                raise S3StartupError(f"{detail} ({type(error).__name__})") from None
            require(hasher.hexdigest() == locator["sha256"] and size == locator.get("length", size),
                    f"{detail}: unequal SHA-256 or length")
            return (size, json.loads(content) if document else None)
        finally:
            connection.close()
