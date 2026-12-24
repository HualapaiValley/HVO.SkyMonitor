"""Own and stop the process groups used by the native ARM64 smoke harness."""

import ctypes
import os
from pathlib import Path
import select
import signal
import subprocess
import sys
import time


def process_state(pid):
    # comm is parenthesized and may itself contain spaces or closing parentheses.
    state, parent, group, *_ = Path(f"/proc/{pid}/stat").read_bytes().rsplit(b")", 1)[1].split()
    return state, int(parent), int(group)


def watch_parent(harness, wrapper, cancel):
    harness_fd = os.pidfd_open(harness)
    try:
        if os.getppid() != harness:
            return
        try:
            wrapper_fd = os.pidfd_open(wrapper)
        except ProcessLookupError:
            wrapper_fd = None
        if wrapper_fd is not None:
            try:
                poll = select.poll()
                poll.register(wrapper_fd, select.POLLIN)
                while not cancel.exists():
                    state, parent, _ = process_state(harness)
                    if state == b"Z":
                        return
                    if parent != wrapper or poll.poll(200):
                        break
            finally:
                os.close(wrapper_fd)
        if not cancel.exists():
            signal.pidfd_send_signal(harness_fd, signal.SIGTERM)
    except (ProcessLookupError, FileNotFoundError):
        pass
    finally:
        os.close(harness_fd)


def group_is_live(group):
    with os.scandir("/proc") as entries:
        for entry in entries:
            if entry.name.isdecimal():
                try:
                    state, _, pgid = process_state(entry.name)
                except (ProcessLookupError, FileNotFoundError, PermissionError):
                    continue
                if pgid == group and state not in (b"Z", b"X"):
                    return True
    return False


def signal_group(group, sig):
    try:
        os.killpg(group, sig)
    except ProcessLookupError:
        pass


def reap_children():
    # The leader is already reaped. Any remaining children were adopted by
    # this subreaper and must have stopped before the evidence is collected.
    while True:
        try:
            if os.waitpid(-1, os.WNOHANG)[0] == 0:
                return False
        except ChildProcessError:
            return True


def supervise(harness, cancel, completion, published_stop, command):
    interrupted = False

    def interrupt(_signum, _frame):
        nonlocal interrupted
        interrupted = True

    def cancelling():
        return interrupted or os.getppid() != harness or cancel.exists()

    signal.signal(signal.SIGINT, interrupt)
    signal.signal(signal.SIGTERM, interrupt)
    if cancelling():
        return 143

    # Survive signals to the step group long enough to stop our own group.
    os.setsid()
    # PR_SET_CHILD_SUBREAPER keeps orphaned workload descendants available for
    # reaping here, even when the workload leader exits before shutdown.
    libc = ctypes.CDLL(None, use_errno=True)
    if libc.prctl(36, 1, 0, 0, 0) != 0:
        raise OSError(ctypes.get_errno(), "could not become a child subreaper")
    try:
        child = subprocess.Popen(command, start_new_session=True)
    except FileNotFoundError:
        return 127
    except OSError:
        return 126

    publish_setup_failed = False
    if published_stop is not None:
        try:
            completion.with_suffix(".pid").write_text(f"{child.pid}\n", encoding="ascii")
        except OSError:
            publish_setup_failed = interrupted = True

    kill_at = None
    stop_by = None
    while True:
        # Keep the dead leader unreaped until signalling is over. Its PID
        # reserves the group ID, including while only descendants remain.
        exited = os.waitid(os.P_PID, child.pid, os.WEXITED | os.WNOHANG | os.WNOWAIT)
        cancelled = cancelling()
        stopping_publish = published_stop is not None and published_stop.exists()
        if exited and not group_is_live(child.pid):
            status = child.wait()
            if not reap_children():
                return None
            if publish_setup_failed:
                return 1
            return status if status >= 0 else 128 - status

        now = time.monotonic()
        if kill_at is None and (exited or cancelled or stopping_publish):
            signal_group(child.pid, signal.SIGTERM)
            kill_at = now + (45 if stopping_publish and not cancelled else 3)
        if kill_at is not None and cancelled:
            kill_at = min(kill_at, now + 3)
        if stop_by is not None and now >= stop_by:
            return None
        if kill_at is not None and now >= kill_at:
            signal_group(child.pid, signal.SIGKILL)
            if stop_by is None:
                stop_by = now + 1
        time.sleep(0.1)


def main():
    mode, harness, cancel, *args = sys.argv[1:]
    if mode == "watch":
        watch_parent(int(harness), int(args[0]), Path(cancel))
        return 0
    completion, published_stop, *command = args
    status = supervise(int(harness), Path(cancel), Path(completion),
                       Path(published_stop) if published_stop else None, command)
    if status is None:
        return 1
    Path(completion).write_text(f"{status}\n", encoding="ascii")
    return status


if __name__ == "__main__":
    sys.exit(main())
