"""Own and stop the process groups used by the native ARM64 smoke harness."""

import ctypes
import os
from pathlib import Path
import select
import signal
import sys
import time


def cancelled(cancel):
    # A newly opened FIFO can return EOF without reporting POLLHUP if its
    # writer closed before this reader was opened.
    try:
        return not os.read(cancel.fileno(), 1)
    except BlockingIOError:
        return False


def watch_parent(harness, wrapper, cancel):
    with os.fdopen(os.pidfd_open(harness), "rb") as harness_fd:
        if os.getppid() != harness or cancelled(cancel):
            return
        wrapped = select.poll()
        wrapped.register(cancel, select.POLLHUP)
        try:
            wrapper_fd = os.pidfd_open(wrapper)
        except ProcessLookupError:
            wrapper_fd = None
        if wrapper_fd is not None:
            try:
                wrapped.register(wrapper_fd, select.POLLIN)
                while os.getppid() == harness:
                    # Reparenting is still observable if the original PID
                    # was recycled before we could open its descriptor.
                    parent = Path(f"/proc/{harness}/stat").read_bytes().rsplit(b")", 1)[1].split()[1]
                    if int(parent) != wrapper or cancelled(cancel) or wrapped.poll(200):
                        break
            finally:
                os.close(wrapper_fd)
        stopped = select.poll()
        stopped.register(cancel, select.POLLHUP)
        stopped.register(harness_fd, select.POLLIN)
        if not cancelled(cancel) and not stopped.poll(0):
            signal.pidfd_send_signal(harness_fd.fileno(), signal.SIGTERM)
            # Remain observable until the harness acknowledges shutdown.
            stopped.poll()


def children():
    return map(int, Path("/proc/thread-self/children").read_bytes().split())


def signal_workload(pid, sig, *, group=False):
    try:
        if group and os.getpgid(pid) == pid:
            os.killpg(pid, sig)
        else:
            os.kill(pid, sig)
    except ProcessLookupError:
        pass


def launch(command, cancel):
    # Fork returns the owned PID before setsid or exec can block. A failed
    # exec has the same shell status as any other terminal child.
    supervisor = os.getpid()
    pid = os.fork()
    if pid == 0:
        try:
            for sig in (signal.SIGTERM, signal.SIGINT, signal.SIGPIPE, signal.SIGXFSZ):
                signal.signal(sig, signal.SIG_DFL)
            os.setsid()
            if os.getppid() != supervisor or cancelled(cancel):
                os._exit(143)
            os.execvp(command[0], command)
        except FileNotFoundError:
            os._exit(127)
        except (OSError, ValueError):
            os._exit(126)
        finally:
            os._exit(126)
    return pid


def supervise(harness, cancel, completion, published_stop, command):
    interrupted = False

    def interrupt(_signum, _frame):
        nonlocal interrupted
        interrupted = True

    def cancelling():
        return interrupted or os.getppid() != harness or cancelled(cancel)

    signal.signal(signal.SIGINT, interrupt)
    signal.signal(signal.SIGTERM, interrupt)
    if cancelling():
        return 143

    # Stay alive when the step group is killed. As a subreaper, retain
    # separate-session orphans (such as Silo's Docker CLI) as direct children.
    os.setsid()
    libc = ctypes.CDLL(None, use_errno=True)
    if libc.prctl(36, 1, 0, 0, 0) != 0:  # PR_SET_CHILD_SUBREAPER
        raise OSError(ctypes.get_errno(), "could not become a child subreaper")
    leader = launch(command, cancel)
    publish_setup_failed = False
    if published_stop is not None:
        try:
            completion.with_suffix(".pid").write_text(f"{leader}\n", encoding="ascii")
        except OSError:
            publish_setup_failed = interrupted = True

    kill_at = stop_by = None
    terminated = set()
    while True:
        # Preserve the leader, including as a zombie, until we finish using
        # its group ID. Only this process can reap these direct children.
        exited = os.waitid(os.P_PID, leader, os.WEXITED | os.WNOHANG | os.WNOWAIT)
        orphans = set(children()) - {leader}
        adopted = set()
        for pid in orphans:
            if os.waitpid(pid, os.WNOHANG)[0]:
                terminated.discard(pid)
            else:
                adopted.add(pid)
        # A child that exited during this pass may have adopted children of
        # its own. Only an empty snapshot after leader exit proves drainage.
        if exited and not orphans:
            status = os.waitstatus_to_exitcode(os.waitpid(leader, 0)[1])
            if publish_setup_failed:
                return 1
            return status if status >= 0 else 128 - status

        stopping = cancelling()
        stopping_publish = published_stop is not None and published_stop.is_file()
        now = time.monotonic()
        if kill_at is None and (exited or stopping or stopping_publish):
            signal_workload(leader, signal.SIGTERM, group=True)
            kill_at = now + (45 if stopping_publish and not stopping else 3)
        if kill_at is not None and stopping:
            kill_at = min(kill_at, now + 3)
        if stop_by is not None and now >= stop_by:
            return None
        if kill_at is not None and now >= kill_at:
            signal_workload(leader, signal.SIGKILL, group=True)
            for pid in adopted:
                signal_workload(pid, signal.SIGKILL)
            if stop_by is None:
                stop_by = now + 1
        elif kill_at is not None:
            for pid in adopted - terminated:
                signal_workload(pid, signal.SIGTERM)
            terminated.update(adopted)
        time.sleep(0.1)


def main():
    mode, harness, cancel, *args = sys.argv[1:]
    with os.fdopen(os.open(cancel, os.O_RDONLY | os.O_NONBLOCK), "rb") as cancel_fd:
        if mode == "watch":
            watch_parent(int(harness), int(args[0]), cancel_fd)
            return 0
        completion, published_stop, *command = args
        status = supervise(int(harness), cancel_fd, Path(completion),
                           Path(published_stop) if published_stop else None, command)
        if status is None:
            return 1
        Path(completion).write_text(f"{status}\n", encoding="ascii")
        return status


if __name__ == "__main__":
    sys.exit(main())
