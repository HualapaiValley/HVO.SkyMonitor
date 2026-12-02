"""Offline contracts for both published-binary probes, using real terminals and process groups."""

from concurrent.futures import ThreadPoolExecutor
import errno
import fcntl
import json
import os
from pathlib import Path
import signal
import subprocess
import sys
import tempfile
import time
import unittest


HELPERS = Path(__file__).resolve().parents[2] / "scripts" / "lib"
SKY = "published-hvo-sky-terminal"
INSTALLER = "published-installer-terminal"
TARGETS = (SKY, INSTALLER)
COMMON_MARKERS = ("Terminal.Gui.dll", "Wcwidth.dll")
FORBIDDEN_MARKERS = ("TextMateSharp.dll", "TextMateSharp.Grammars.dll", "Onigwrap.dll", "libonigwrap.so")
SIGNALS = (signal.SIGHUP, signal.SIGINT, signal.SIGTERM)

# Load the real entry point with a short deadline for fault cases. Keep production timeout and CLI parsing separate.
SHORT_RUN = """
import errno, os, runpy, sys, time
import fcntl, termios
helper = sys.argv.pop(1)
main = runpy.run_path(helper)["main"]
main.__globals__["TIMEOUT_SECONDS"] = 0.75
main.__globals__["KEY_DELAY_SECONDS"] = 0.06
mode = os.environ["PROBE_FIXTURE_MODE"]
if mode == "size-at-start":
    parent = os.getpid()
    ioctl = fcntl.ioctl
    def delay_parent_resize(fd, request, *args):
        if os.getpid() == parent and request == termios.TIOCSWINSZ:
            time.sleep(0.2)
        return ioctl(fd, request, *args)
    fcntl.ioctl = delay_parent_resize
if mode == "injected-read-error":
    parent = os.getpid()
    read = os.read
    def break_terminal_read(fd, count):
        if os.getpid() == parent and os.isatty(fd):
            raise OSError(errno.EBADF, "injected PTY read failure")
        return read(fd, count)
    os.read = break_terminal_read
main()
"""

FIXTURE = r"""
import fcntl
import json
import os
from pathlib import Path
import signal
import sys
import time
import tty

root = Path(os.environ["PROBE_FIXTURE_ROOT"])
mode = os.environ["PROBE_FIXTURE_MODE"]
home = Path(os.environ["HOME"])
config = Path(os.environ["XDG_CONFIG_HOME"])
bundle = Path(os.environ["DOTNET_BUNDLE_EXTRACT_BASE_DIR"])
banner_arg = "--help" if installer else "--version"
operation = ["cameraagent", "install"] if installer else ["ui"]
args = sys.argv[1:]
terminal = tuple(os.isatty(fd) for fd in (0, 1, 2))
assert terminal in ((False, False, False), (True, True, True)), terminal
assert signal.getsignal(signal.SIGHUP) == signal.SIG_DFL
stage = "banner" if args == [banner_arg] else "terminal" if terminal[0] else "redirected"
assert args == ([banner_arg] if stage == "banner" else operation), args
size = list(os.get_terminal_size(0)) if terminal[0] else None


def event(**details):
    with (root / "events").open("a") as report:
        print(json.dumps(details), file=report)


def hold_lock(name):
    fd = os.open(root / name, os.O_WRONLY | os.O_CREAT, 0o600)
    fcntl.flock(fd, fcntl.LOCK_EX)
    return fd


event(stage=stage, args=args, size=size, home=str(home), config=str(config), bundle=str(bundle),
      cwd=os.getcwd(), term=os.environ["TERM"], color=os.environ["COLORTERM"],
      no_color=os.getenv("NO_COLOR"), override=os.getenv("HVO_TERMINAL"),
      url=os.getenv("HVO_SKY_URL"), api_key=os.getenv("HVO_SKY_API_KEY"))
assert home.is_dir() and home.parent.resolve() == root
assert config == home / ".config" and bundle == home / "bundle"
assert os.getenv("NO_COLOR") is None and os.getenv("HVO_TERMINAL") is None
if not installer:
    assert os.getenv("HVO_SKY_URL") is None and os.getenv("HVO_SKY_API_KEY") is None


def fork_sleeper():
    assert os.getpid() == os.getpgrp()
    hold_lock("leader.lock")
    read, write = os.pipe()
    child = os.fork()
    if child == 0:
        os.close(read)
        for sig in (signal.SIGHUP, signal.SIGINT, signal.SIGTERM):
            signal.signal(sig, signal.SIG_IGN)
        hold_lock("descendant.lock")
        event(pid=os.getpid(), group=os.getpgrp(), lock="descendant.lock")
        # A descendant may close the terminal and pipes without exiting.
        if mode in ("closed-terminal", "descendant-only"):
            for fd in (0, 1, 2):
                os.close(fd)
        os.write(write, b"R")
        os.close(write)
        while True:
            signal.pause()
    os.close(write)
    assert os.read(read, 1) == b"R"
    os.close(read)
    event(pid=os.getpid(), group=os.getpgrp(), lock="leader.lock")


if stage == "banner":
    if mode == "banner-hang":
        fork_sleeper()
        while True:
            signal.pause()
    if mode == "banner-descendant":
        fork_sleeper()
    if mode == "bad-banner":
        print("Usage: hvo-sky-installer" if installer else "unexpected + output")
    elif mode == "invalid-utf8":
        os.write(1, b"\xff\xfe\n")
    else:
        print("Usage: hvo-sky-install <command> [options]" if installer else "1.2.3-dev.1+abc123")
    if mode == "long-banner":
        sys.stdout.write("x" * (1024 * 1024))
    if mode == "banner-save":
        (home / "unexpected").touch()
    if mode == "readonly-save":
        config.mkdir()
        (config / "unexpected").touch()
        config.chmod(0o500)
    # Extraction by the .NET host is allowed in its dedicated location.
    (bundle / "synthetic").mkdir(parents=True, exist_ok=True)
    (bundle / "synthetic" / "native.so").touch()
    sys.exit(7 if mode == "banner-exit" else 0)

if stage == "redirected":
    diagnostic = "--friendly-name is required." if installer else "'hvo-sky ui' needs a terminal for its input and output"
    print(diagnostic, file=sys.stdout if mode == "diagnostic-on-stdout" else sys.stderr)
    if mode == "redirected-output":
        print("unexpected prompt")
    if mode == "redirected-save":
        config.mkdir()
        (config / "unrelated.json").touch()
    if mode == "broken-pty-exec":
        Path(__file__).unlink()
    if mode == "bad-interpreter":
        Path(__file__).write_text("#!/no/such/interpreter\n")
    sys.exit(0 if mode == "redirected-exit" else 2)

tty.setraw(0)
assert size in ([80, 24], [120, 32]), size
if mode == "no-screen":
    fork_sleeper()
    while True:
        signal.pause()
if mode in ("pty-hang", "closed-terminal", "signal", "injected-read-error") or (
        mode == "descendant-only" and size == [80, 24]):
    fork_sleeper()

title = b"HVO SKYMONITOR INSTALLER" if installer else b"HVO SKYMONITOR"
rest = b" CAMERA STEP 1 OF 3" if installer else b" [NOT SIGNED IN] CAMERAAGENT F10 Quit"
escape = b"\x1b[38:2::1:2:3m" if mode == "extended-ansi" else b"\x1b[32m"
if mode == "osc-only-page":
    os.write(1, b"\x1b]0;" + title + rest)
    time.sleep(0.03)
    os.write(1, b"\x07")
else:
    os.write(1, b"\x1b[?1049h" + title[:7] + escape[:5])
    if mode == "extended-ansi":
        time.sleep(0.01)
    os.write(1, escape[5:] + title[7:] + b"\x1b[0m" + rest)
if mode == "early-exit":
    if installer:
        os.write(2, b"\nCancelled: nothing was changed.\n")
    time.sleep(0.02)
    sys.exit(130 if installer else 0)
if mode == "early-cancellation":
    time.sleep(0.02)
    os.write(2, b"Cancelled: nothing was changed.\n")

key = b"\x1b" if installer else b"\x1b[21~"
received = b""
while len(received) < len(key):
    received += os.read(0, len(key) - len(received))
assert received == key, received
event(key=received.hex(), size=size)

if mode in ("pty-hang", "closed-terminal", "signal"):
    if mode == "closed-terminal":
        for fd in (0, 1, 2):
            os.close(fd)
    while True:
        signal.pause()
if mode == "home-save":
    (home / "unexpected").touch()
if mode == "config-save":
    (config / "hvo-sky").mkdir(parents=True)
if mode == "dangling-save":
    config.mkdir()
    (config / "hvo-sky").symlink_to(config / "absent")
if mode == "crash":
    os.kill(os.getpid(), signal.SIGKILL)
if installer and mode == "osc-only-cancel":
    os.write(2, b"\x1b]0;Cancelled\x1b\\")
elif installer and mode not in ("no-cancellation", "early-cancellation"):
    os.write(2, b"\n\x1b[1mCancelled\x1b[0m: nothing was changed.\n")
sys.exit(5 if mode == "terminal-exit" else 130 if installer else 0)
"""


def restore_signals():
    for sig in SIGNALS:
        signal.signal(sig, signal.SIG_DFL)


class PublishedTerminalHelperTests(unittest.TestCase):
    def make_case(self, target, mode="normal", markers=None):
        scratch = tempfile.TemporaryDirectory()
        self.addCleanup(scratch.cleanup)
        root = Path(scratch.name).resolve()
        self.addCleanup(self.clean_groups, root)
        executable = root / "published fixture"
        if markers is None:
            markers = COMMON_MARKERS + (("System.CommandLine.dll",) if target == SKY else ())
        executable.write_text("#!/usr/bin/env python3\n"
                              f"installer = {target == INSTALLER}\n"
                              "# " + " ".join(markers) + "\n" + FIXTURE, encoding="utf-8")
        executable.chmod(0o700)
        env = dict(os.environ, TMPDIR=scratch.name, PROBE_FIXTURE_ROOT=str(root), PROBE_FIXTURE_MODE=mode,
                   HOME=str(root / "outside-home"), XDG_CONFIG_HOME=str(root / "outside-config"),
                   DOTNET_BUNDLE_EXTRACT_BASE_DIR=str(root / "outside-bundle"), TERM="dumb",
                   HVO_TERMINAL="plain", NO_COLOR="1", HVO_SKY_URL="https://unused.example",
                   HVO_SKY_API_KEY="offline-canary")
        return root, executable, env

    @staticmethod
    def events(root):
        path = root / "events"
        if not path.exists():
            return []
        with path.open(encoding="utf-8") as report:
            return [json.loads(line) for line in report if line.endswith("\n")]

    @staticmethod
    def lock_held(path):
        with path.open() as lock:
            try:
                fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
            except OSError as error:
                if error.errno not in (errno.EACCES, errno.EAGAIN):
                    raise
                return True
            return False

    @classmethod
    def clean_groups(cls, root):
        groups = {entry["group"] for entry in cls.events(root)
                  if "lock" in entry and cls.lock_held(root / entry["lock"])}
        for group in groups:
            try:
                os.killpg(group, signal.SIGKILL)
            except ProcessLookupError:
                pass

    def launch(self, target, env, *args, short=False, reset_signals=False):
        helper = str(HELPERS / f"{target}.py")
        command = [sys.executable, "-B", "-c", SHORT_RUN] if short else [sys.executable, "-B"]
        return subprocess.Popen([*command, helper, *args], env=env,
                                stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                                text=True, start_new_session=True,
                                preexec_fn=restore_signals if reset_signals else None)

    def finish(self, child, root, timeout=2.5):
        try:
            stdout, stderr = child.communicate(timeout=timeout)
        except subprocess.TimeoutExpired:
            child.kill()
            self.clean_groups(root)
            stdout, stderr = child.communicate(timeout=2)
            self.fail(f"probe did not finish within {timeout}s: {stdout[:500]}\n{stderr[:500]}")
        self.assertFalse(list(root.glob("hvo-published-*")), "probe left a temporary home")
        return subprocess.CompletedProcess(child.args, child.returncode, stdout, stderr)

    def run_probe(self, target, root, env, *args, short=False):
        with self.launch(target, env, *args, short=short) as child:
            return self.finish(child, root, timeout=2.5 if short else 4)

    def run_fixtures(self, cases, *, short=True):
        runs = []
        with ThreadPoolExecutor(max_workers=4) as pool:
            for target, mode in cases:
                root, executable, env = self.make_case(target, mode)
                result = pool.submit(self.run_probe, target, root, env, executable, short=short)
                runs.append((target, mode, root, executable, result))
        return runs

    def assert_failure(self, result, target, message):
        self.assertEqual(result.returncode, 1, f"{result.stdout[:500]}\n{result.stderr[:500]}")
        self.assertIn(f"{target}:", result.stderr)
        self.assertIn(message, result.stderr)
        self.assertNotIn("Traceback", result.stderr)
        self.assertNotIn("120 x 32", result.stdout)

    def assert_group_stopped(self, root):
        members = [event for event in self.events(root) if "lock" in event]
        self.assertEqual({event["lock"] for event in members}, {"leader.lock", "descendant.lock"})
        deadline = time.monotonic() + 0.5
        while time.monotonic() < deadline and any(self.lock_held(root / e["lock"]) for e in members):
            time.sleep(0.01)
        for member in members:
            self.assertFalse(self.lock_held(root / member["lock"]), f"process {member['pid']} still running")
        leader = next(e["pid"] for e in members if e["lock"] == "leader.lock")
        with self.assertRaises(ProcessLookupError):
            os.kill(leader, 0)

    def test_direct_cli_contract_and_isolation(self):
        runs = self.run_fixtures(((target, "normal") for target in TARGETS), short=False)
        for target, _, root, executable, completed in runs:
            with self.subTest(target=target):
                result = completed.result()
                self.assertEqual(result.returncode, 0, result)
                self.assertEqual(result.stderr, "")
                for text in ("exit 2", "80 x 24", "120 x 32"):
                    self.assertIn(text, result.stdout)
                if target == SKY:
                    self.assertIn("--version prints 1.2.3-dev.1+abc123 (exit 0)", result.stdout)
                    self.assertIn("F10 leaves it (exit 0)", result.stdout)
                else:
                    self.assertIn("--help prints the usage (exit 0)", result.stdout)
                    self.assertIn("Esc leaves it with nothing saved (exit 130)", result.stdout)
                events = self.events(root)
                stages = [e for e in events if "stage" in e]
                self.assertEqual([e["stage"] for e in stages], ["banner", "redirected", "terminal", "terminal"])
                homes = {e["home"] for e in stages}
                self.assertEqual(len(homes), 1)
                for stage in stages:
                    self.assertEqual(Path(stage["home"]).resolve().parent, root)
                    self.assertEqual(stage["cwd"], stage["home"])
                    self.assertEqual((stage["term"], stage["color"]), ("xterm-256color", "truecolor"))
                self.assertEqual({p.name for p in root.iterdir()}, {executable.name, "events"})
                key = "1b5b32317e" if target == SKY else "1b"
                self.assertEqual([e for e in events if "key" in e],
                                 [{"key": key, "size": [80, 24]}, {"key": key, "size": [120, 32]}])

    def test_cli_arguments_and_binary_types(self):
        for target in TARGETS:
            root, executable, env = self.make_case(target)
            for args in ((), (executable, executable)):
                with self.subTest(target=target, args=args):
                    result = self.run_probe(target, root, env, *args)
                    self.assertEqual(result.returncode, 2, result)
                    self.assertEqual(result.stdout, "")
                    self.assertIn(f"Usage: {target}.py", result.stderr)
            directory, unreadable, empty, symlink = (root / name for name in ("dir", "not-executable", "empty", "link"))
            directory.mkdir()
            unreadable.write_bytes(executable.read_bytes())
            unreadable.chmod(0o600)
            empty.touch(mode=0o700)
            symlink.symlink_to(executable)
            fifo = root / "pipe"
            os.mkfifo(fifo, 0o700)
            for path, message in ((root / "missing", "not an executable file"),
                                  (directory, "not an executable file"),
                                  (unreadable, "not an executable file"),
                                  (empty, "empty"), (symlink, "not an executable file"), (fifo, "not an executable file")):
                with self.subTest(target=target, path=path.name):
                    self.assert_failure(self.run_probe(target, root, env, path, short=True), target, message)
                    self.assertEqual(self.events(root), [])

    def test_bundle_markers(self):
        for target in TARGETS:
            markers = COMMON_MARKERS + (("System.CommandLine.dll",) if target == SKY else ())
            variants = [(tuple(name for name in markers if name != omitted), omitted) for omitted in markers]
            variants += [(markers + (forbidden,), forbidden) for forbidden in FORBIDDEN_MARKERS]
            for content, message in variants:
                with self.subTest(target=target, marker=message):
                    root, executable, env = self.make_case(target, markers=content)
                    self.assert_failure(self.run_probe(target, root, env, executable), target, message)
                    self.assertEqual(self.events(root), [])

    def test_banner_and_non_terminal_reject_wrong_exit_or_output(self):
        for target in TARGETS:
            banner = "--version" if target == SKY else "--help"
            for mode, message in (("bad-banner", banner), ("invalid-utf8", "UTF-8"), ("banner-exit", "exited 7"),
                                  ("long-banner", "bytes of output"),
                                  ("diagnostic-on-stdout", "without a terminal"), ("redirected-output", "unexpected prompt"),
                                  ("redirected-exit", "exited 0")):
                with self.subTest(target=target, mode=mode):
                    root, executable, env = self.make_case(target, mode)
                    self.assert_failure(self.run_probe(target, root, env, executable, short=True), target, message)
                    self.assertFalse(any(e.get("stage") == "terminal" for e in self.events(root)))

    def test_terminal_has_correct_size_before_exec_and_strips_ansi(self):
        modes = ("size-at-start", "extended-ansi")
        for target, mode, root, _, completed in self.run_fixtures((target, mode) for target in TARGETS for mode in modes):
            with self.subTest(target=target, mode=mode):
                result = completed.result()
                self.assertEqual(result.returncode, 0, result)
                self.assertEqual([e["size"] for e in self.events(root) if "key" in e], [[80, 24], [120, 32]])

    def test_ansi_title_cannot_substitute_for_the_screen(self):
        runs = self.run_fixtures((target, "osc-only-page") for target in TARGETS)
        for target, _, root, _, completed in runs:
            with self.subTest(target=target):
                self.assert_failure(completed.result(), target, "deadline")
                self.assertFalse(any("key" in e for e in self.events(root)))

    def test_terminal_rejects_wrong_status_missing_key_or_cancellation(self):
        cases = {(target, mode): message for target in TARGETS for mode, message in (
            ("terminal-exit", "exited 5"), ("early-exit", "before"), ("crash", "exited -9"),
            ("broken-pty-exec", "No such file or directory"), ("bad-interpreter", "No such file or directory"))}
        cases.update({(INSTALLER, mode): "Cancelled" for mode in
                      ("no-cancellation", "early-cancellation", "osc-only-cancel")})
        for target, mode, _, _, completed in self.run_fixtures(cases):
            with self.subTest(target=target, mode=mode):
                self.assert_failure(completed.result(), target, cases[target, mode])

    def test_zero_save_is_checked_after_each_invocation(self):
        modes = {"banner-save": 1, "readonly-save": 1, "redirected-save": 2,
                 "home-save": 3, "config-save": 3, "dangling-save": 3}
        for target, mode, root, _, completed in self.run_fixtures((target, mode) for target in TARGETS for mode in modes):
            with self.subTest(target=target, mode=mode):
                self.assert_failure(completed.result(), target, "saved")
                stages = [e["stage"] for e in self.events(root) if "stage" in e]
                self.assertEqual(stages, ["banner", "redirected", "terminal"][:modes[mode]])

    def test_pty_io_fault_is_reported(self):
        for target in TARGETS:
            with self.subTest(target=target):
                root, executable, env = self.make_case(target, "injected-read-error")
                result = self.run_probe(target, root, env, executable, short=True)
                self.assert_group_stopped(root)
                self.assert_failure(result, target, "injected PTY read failure")

    def test_deadlines_reap_leader_and_kill_descendants(self):
        modes = ("banner-hang", "no-screen", "pty-hang", "closed-terminal")
        runs = self.run_fixtures((target, mode) for target in TARGETS for mode in modes)
        for target, mode, root, _, completed in runs:
            with self.subTest(target=target, mode=mode):
                result = completed.result()
                self.assert_group_stopped(root)
                self.assert_failure(result, target, "deadline")

    def test_normal_exit_cleans_up_descendants(self):
        modes = ("banner-descendant", "descendant-only")
        runs = self.run_fixtures((target, mode) for target in TARGETS for mode in modes)
        for target, mode, root, _, completed in runs:
            with self.subTest(target=target, mode=mode):
                result = completed.result()
                self.assert_group_stopped(root)
                self.assertEqual(result.returncode, 0, result)

    def test_external_signals_end_probe_and_reap_child_group(self):
        for target in TARGETS:
            cases = [(sig, "signal") for sig in SIGNALS] + [(signal.SIGTERM, "banner-hang")]
            for sig, mode in cases:
                with self.subTest(target=target, signal=sig.name, mode=mode):
                    root, executable, env = self.make_case(target, mode)
                    with self.launch(target, env, executable, short=True, reset_signals=True) as child:
                        try:
                            deadline = time.monotonic() + 3
                            while time.monotonic() < deadline and child.poll() is None:
                                if any(e.get("lock") == "leader.lock" for e in self.events(root)):
                                    break
                                time.sleep(0.01)
                            else:
                                self.fail("fixture did not enter the interactive probe")
                            child.send_signal(sig)
                            result = self.finish(child, root)
                        finally:
                            if child.poll() is None:
                                child.kill()
                    self.assert_group_stopped(root)
                    self.assertEqual(result.returncode, 128 + sig, result)
                    self.assertIn(sig.name, result.stderr)
                    self.assertNotIn("Traceback", result.stderr)


if __name__ == "__main__":
    unittest.main()
