#!/usr/bin/env python3
"""Run a published hvo-sky as an operator would, on a terminal and without one (#1317).

hvo-sky is published without Terminal.Gui's syntax highlighting: TextMateSharp, its grammars and Onigwrap's native
Oniguruma (Directory.Build.targets, as for the installer). This shows the single file carries none of them and its
terminal interface still works: --version, `hvo-sky ui` without a terminal, which refuses with exit 2, and the
interface on a pseudo-terminal at 80 x 24 and 120 x 32 with no credentials, where it opens on System, not signed in,
and F10 leaves it (exit 0). No CameraAgent is needed and nothing is saved.

    python3 scripts/lib/published-hvo-sky-terminal.py PUBLISHED-HVO-SKY

scripts/release:assets runs it on the client it publishes for the machine it runs on.
"""

from __future__ import annotations

from contextlib import suppress
import errno
import fcntl
import os
from pathlib import Path
import pty
import re
import select
import signal
import stat
import struct
import subprocess
import sys
import tempfile
import termios
import time
from typing import NoReturn

LEFT_OUT = ("TextMateSharp.dll", "TextMateSharp.Grammars.dll", "Onigwrap.dll", "libonigwrap.so")
CARRIED = ("Terminal.Gui.dll", "Wcwidth.dll", "System.CommandLine.dll")
ESCAPES = re.compile(
    r"\x1b\[[0-?]*[ -/]*[@-~]"                # CSI, including colon-separated color parameters.
    r"|\x1b\][^\x07\x1b]*(?:\x07|\x1b\\|\x1b?\Z)"  # OSC, including a title split across reads.
    r"|\x1b[()][A-Za-z0-9]|\x1b[=>78]"
)
VERSION = re.compile(r"[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z.-]+)?\+[0-9A-Za-z.-]+")
F10 = b"\x1b[21~"
TIMEOUT_SECONDS = 60
KEY_DELAY_SECONDS = 0.5
POLL_SECONDS = 0.02
OUTPUT_LIMIT = 1024 * 1024
STOP_SIGNALS = (signal.SIGHUP, signal.SIGINT, signal.SIGTERM)
interrupted_by = None


class ProbeError(Exception):
    pass


class Interrupted(Exception):
    def __init__(self, signum: signal.Signals):
        self.signum = signum
        super().__init__(f"interrupted by {signum.name}")


def interrupt(signum: int, _frame) -> None:
    # Let the supervisor stop and reap its group before unwinding temporary state.
    global interrupted_by
    if interrupted_by is None:
        interrupted_by = signal.Signals(signum)


def check_interrupted() -> None:
    if interrupted_by is not None:
        raise Interrupted(interrupted_by)


def remaining_time(deadline: float, step: str) -> float:
    check_interrupted()
    remaining = deadline - time.monotonic()
    if remaining <= 0:
        raise ProbeError(f"{step} exceeded its deadline")
    return remaining


class Child:
    """Keep a child's group reserved until cleanup when the host supports a non-reaping wait."""

    def __init__(self, pid: int, process: subprocess.Popen | None = None):
        self.pid = pid
        self.process = process
        self.status = None
        self.owns_group = True

    def exited(self) -> bool:
        if self.status is not None:
            return True
        if self.owns_group and hasattr(os, "waitid"):
            try:
                result = os.waitid(os.P_PID, self.pid, os.WEXITED | os.WNOHANG | os.WNOWAIT)
                return result is not None and result.si_pid != 0
            except ChildProcessError:
                # A reaped child no longer reserves a process group. Let waitpid report its status.
                self.owns_group = False
        if self.process is not None:
            return self.process.poll() is not None
        pid, status = os.waitpid(self.pid, os.WNOHANG)
        if pid:
            self.status = status
        return bool(pid)

    def reap(self) -> int:
        if self.status is None and (self.process is None or self.process.returncode is None):
            # The PTY child may still be creating its session when cleanup starts.
            with suppress(ProcessLookupError):
                os.kill(self.pid, signal.SIGKILL)
        if self.owns_group:
            with suppress(ProcessLookupError):
                os.killpg(self.pid, signal.SIGKILL)
        if self.process is not None:
            return self.process.wait()
        if self.status is None:
            _, self.status = os.waitpid(self.pid, 0)
        return os.waitstatus_to_exitcode(self.status)


def fail(message: str) -> NoReturn:
    print(f"published-hvo-sky-terminal: {message}", file=sys.stderr)
    sys.exit(1)


def check_bundle(executable: str, label: str, carried: tuple[str, ...]) -> None:
    try:
        info = os.lstat(executable)
    except FileNotFoundError:
        raise ProbeError(f"{executable} is not an executable file") from None
    if not stat.S_ISREG(info.st_mode) or not os.access(executable, os.X_OK):
        raise ProbeError(f"{executable} is not an executable file")
    if info.st_size == 0:
        raise ProbeError(f"{executable} is empty")

    # A single-file bundle names each file it holds in its manifest.
    with open(executable, "rb") as stream:
        content = stream.read()
    for name in carried:
        if name.encode() not in content:
            raise ProbeError(f"{label} does not hold {name}, so its manifest cannot be read this way")
    held = [name for name in LEFT_OUT if name.encode() in content]
    if held:
        raise ProbeError(f"{label} holds {', '.join(held)}, which it leaves out")
    print(f"ok: {label} holds {', '.join(carried)} and none of {', '.join(LEFT_OUT)}")


def check_no_saves(config: str) -> None:
    home = os.path.dirname(config)
    if not home:
        if os.path.lexists(config):
            raise ProbeError(f"the probe saved something without being asked to: {config}")
        return
    with os.scandir(home) as entries:
        saved = sorted(entry.name for entry in entries
                       if entry.name != "bundle" or not entry.is_dir(follow_symlinks=False))
    if saved:
        raise ProbeError(f"the probe saved something without being asked to: {', '.join(saved)}")


def run_command(executable: str, arguments: tuple[str, ...], environment: dict[str, str],
                timeout: float) -> subprocess.CompletedProcess[str]:
    check_interrupted()
    step = " ".join(arguments)
    deadline = time.monotonic() + timeout
    # Files allow a bounded wait even if a descendant retains either output descriptor.
    with tempfile.TemporaryFile() as stdout, tempfile.TemporaryFile() as stderr:
        with subprocess.Popen([executable, *arguments], env=environment, cwd=environment["HOME"],
                              stdin=subprocess.DEVNULL, stdout=stdout, stderr=stderr,
                              start_new_session=True) as process:
            child = Child(process.pid, process)
            try:
                while not child.exited():
                    if max(os.fstat(stdout.fileno()).st_size, os.fstat(stderr.fileno()).st_size) > OUTPUT_LIMIT:
                        raise ProbeError(f"{step} exceeded {OUTPUT_LIMIT} bytes of output")
                    time.sleep(min(POLL_SECONDS, remaining_time(deadline, step)))
                remaining_time(deadline, step)
            finally:
                code = child.reap()
        stdout.seek(0)
        stderr.seek(0)
        output = stdout.read(OUTPUT_LIMIT + 1)
        errors = stderr.read(OUTPUT_LIMIT + 1)
    if max(len(output), len(errors)) > OUTPUT_LIMIT:
        raise ProbeError(f"{step} exceeded {OUTPUT_LIMIT} bytes of output")
    try:
        return subprocess.CompletedProcess(arguments, code, output.decode("utf-8"), errors.decode("utf-8"))
    except UnicodeDecodeError:
        raise ProbeError(f"{step} produced invalid UTF-8") from None


def check_no_terminal(executable: str, arguments: tuple[str, ...], environment: dict[str, str], timeout: float,
                      diagnostic: str) -> None:
    result = run_command(executable, arguments, environment, timeout)
    if result.returncode != 2 or diagnostic not in result.stderr or result.stdout:
        raise ProbeError(f"without a terminal, {' '.join(arguments)} exited {result.returncode}: "
                         f"stderr={result.stderr[:300]!r}, stdout={result.stdout[:300]!r}")


def read_terminal(terminal: int, wait: float) -> bytes | None:
    ready, _, _ = select.select([terminal], [], [], wait)
    if not ready:
        return None
    try:
        return os.read(terminal, 65536)
    except OSError as error:
        if error.errno == errno.EIO:  # Linux reports closure of the slave as EIO on the master.
            return b""
        raise


def drain_terminal(terminal: int, output: bytearray, deadline: float, step: str) -> None:
    while chunk := read_terminal(terminal, 0):
        remaining_time(deadline, step)
        output.extend(chunk)
        if len(output) > OUTPUT_LIMIT:
            raise ProbeError(f"{step} exceeded {OUTPUT_LIMIT} bytes of output")


def run_terminal(executable: str, arguments: tuple[str, ...], environment: dict[str, str], columns: int, rows: int,
                 *, markers: tuple[str, ...], page: str, key: bytes, key_name: str, expected_code: int,
                 timeout: float, key_delay: float, closing_text: str = "") -> None:
    check_interrupted()
    step = f"{page} at {columns} x {rows}"
    deadline = time.monotonic() + timeout
    pid, terminal = pty.fork()
    if pid == 0:
        try:
            for sig in (*STOP_SIGNALS, signal.SIGPIPE):
                signal.signal(sig, signal.SIG_DFL)
            # Size the slave before exec, so the application cannot observe an uninitialized terminal.
            fcntl.ioctl(0, termios.TIOCSWINSZ, struct.pack("HHHH", rows, columns, 0, 0))
            os.chdir(environment["HOME"])
            os.execve(executable, [executable, *arguments], environment)
        except OSError as error:
            os.write(2, f"could not start {executable}: {error}\n".encode("utf-8", "replace"))
        finally:
            os._exit(127)

    child = Child(pid)
    output = bytearray()
    terminal_open = True
    shown = False
    sent_at = None
    try:
        while True:
            wait = min(POLL_SECONDS, remaining_time(deadline, step))
            if terminal_open:
                chunk = read_terminal(terminal, wait)
                if chunk == b"":
                    terminal_open = False
                elif chunk:
                    output.extend(chunk)
                    if len(output) > OUTPUT_LIMIT:
                        raise ProbeError(f"{step} exceeded {OUTPUT_LIMIT} bytes of output")
                    if not shown:
                        screen = ESCAPES.sub("", output.decode("utf-8", "replace"))
                        shown = all(marker in screen for marker in markers)
                        if shown:
                            time.sleep(min(key_delay, remaining_time(deadline, step)))
                            remaining_time(deadline, step)
                            if closing_text:
                                # Only output prompted by the quit key can prove the cancellation.
                                drain_terminal(terminal, output, deadline, step)
                            if child.exited():
                                break
                            os.write(terminal, key)
                            sent_at = len(output)
            else:
                time.sleep(wait)
            if child.exited():
                break

        remaining_time(deadline, step)
        # A successful exit can precede reading its last output. Only drain immediately available bytes.
        if terminal_open and (sent_at is None or closing_text):
            drain_terminal(terminal, output, deadline, step)
    finally:
        try:
            code = child.reap()
        finally:
            os.close(terminal)
    check_interrupted()
    if sent_at is None:
        screen = ESCAPES.sub("", output.decode("utf-8", "replace"))
        raise ProbeError(f"{step} exited {code} before {key_name} could be sent: {screen[-300:]!r}")
    if code != expected_code:
        raise ProbeError(f"{key_name} on {step} exited {code} (expected {expected_code})")
    if closing_text and closing_text not in ESCAPES.sub("", output[sent_at:].decode("utf-8", "replace")):
        raise ProbeError(f"{key_name} on {step} did not print {closing_text!r}")


def check_ui(client: str, environment: dict[str, str], columns: int, rows: int, config: str) -> None:
    try:
        run_terminal(client, ("ui",), environment, columns, rows,
                     markers=("HVO SKYMONITOR", "[NOT SIGNED IN]", "CAMERAAGENT", "F10 Quit"),
                     page="the System page", key=F10, key_name="F10", expected_code=0,
                     timeout=TIMEOUT_SECONDS, key_delay=KEY_DELAY_SECONDS)
        check_no_saves(config)
    except ProbeError as error:
        fail(str(error))
    print(f"ok: the interface opens on System, not signed in, at {columns} x {rows}, and F10 leaves it (exit 0)")


def verify(tag: str, label: str, carried: tuple[str, ...], checks, *, drop: tuple[str, ...] = ()) -> None:
    name = f"published-{tag}-terminal"
    if len(sys.argv) != 2:
        print(f"Usage: {name}.py PUBLISHED-{tag.upper()}", file=sys.stderr)
        sys.exit(2)
    global interrupted_by
    interrupted_by = None
    previous = {sig: signal.signal(sig, interrupt) for sig in STOP_SIGNALS}
    previous[signal.SIGCHLD] = signal.signal(signal.SIGCHLD, signal.SIG_DFL)
    try:
        executable = os.path.abspath(sys.argv[1])
        check_bundle(executable, label, carried)
        check_interrupted()
        temp_root = Path(tempfile.gettempdir()).resolve()
        with tempfile.TemporaryDirectory(dir=temp_root, prefix=f"hvo-published-{tag.removeprefix('hvo-')}-") as home:
            config = os.path.join(home, ".config")
            environment = {key: value for key, value in os.environ.items() if key not in ("NO_COLOR", "HVO_TERMINAL", *drop)}
            environment.update(HOME=home, XDG_CONFIG_HOME=config,
                               DOTNET_BUNDLE_EXTRACT_BASE_DIR=os.path.join(home, "bundle"),
                               TERM="xterm-256color", COLORTERM="truecolor", LANG="C.UTF-8", LC_ALL="C.UTF-8")
            checks(executable, environment, config)
        check_interrupted()
    except Interrupted as error:
        print(f"{name}: {error}", file=sys.stderr)
        sys.exit(128 + error.signum)
    except (OSError, ProbeError) as error:
        print(f"{name}: {error}", file=sys.stderr)
        sys.exit(1)
    finally:
        for sig, handler in previous.items():
            signal.signal(sig, handler)


def check_client(client: str, environment: dict[str, str], config: str) -> None:
    result = run_command(client, ("--version",), environment, TIMEOUT_SECONDS)
    version = result.stdout.strip()
    if result.returncode != 0 or not VERSION.fullmatch(version):
        raise ProbeError(f"--version exited {result.returncode}: {result.stdout[:200]}{result.stderr[:200]}")
    check_no_saves(config)
    print(f"ok: --version prints {version} (exit 0)")
    check_no_terminal(client, ("ui",), environment, TIMEOUT_SECONDS, "needs a terminal")
    check_no_saves(config)
    print("ok: without a terminal hvo-sky ui opens nothing and says why (exit 2)")
    for columns, rows in ((80, 24), (120, 32)):
        check_ui(client, environment, columns, rows, config)


def main() -> None:
    verify("hvo-sky", "hvo-sky", CARRIED, check_client, drop=("HVO_SKY_URL", "HVO_SKY_API_KEY"))


if __name__ == "__main__":
    main()
