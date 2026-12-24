"""Own and stop the process groups used by the native ARM64 smoke harness."""

import ctypes
from contextlib import contextmanager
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


def process_stat(pid):
    return Path(f"/proc/{pid}/stat").read_bytes().rsplit(b")", 1)[1].split()


@contextmanager
def owned_pidfd(pid, parent, started):
    # Pin first. A later stat of a recycled PID cannot redirect this fd.
    with os.fdopen(os.pidfd_open(pid), "rb") as identity:
        state, owner, *fields = process_stat(pid)
        if int(owner) != parent or int(fields[17]) != started or state in (b"Z", b"X"):
            raise ProcessLookupError("process identity changed")
        yield identity


def emergency_publish_stop(harness, supervisor, started, marker):
    # A paused supervisor still owns the apphost. Stop that exact child
    # through its fd, then let the supervisor drain its group and reap it.
    if os.getppid() != harness:
        return
    try:
        with owned_pidfd(supervisor, harness, started) as owner:
            try:
                pid, birth = map(int, Path(marker).read_bytes().split())
                with owned_pidfd(pid, supervisor, birth) as leader:
                    if select.select([owner], [], [], 0)[0]:
                        return
                    signal.pidfd_send_signal(leader.fileno(), signal.SIGKILL)
            finally:
                signal.pidfd_send_signal(owner.fileno(), signal.SIGCONT)
    except (OSError, ValueError):
        # The failure and held private evidence remain the caller's outcome
        # if the ownership chain cannot be proved or a task cannot be killed.
        pass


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
                    parent = process_stat(harness)[1]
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


def scan_children():
    owner = os.getpid()
    with os.scandir("/proc") as entries:
        for entry in entries:
            if entry.name.isascii() and entry.name.isdecimal():
                try:
                    if int(process_stat(entry.name)[1]) == owner:
                        yield int(entry.name)
                except (FileNotFoundError, ProcessLookupError, PermissionError):
                    continue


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


def report_fault(message):
    try:
        # Keep failed writes out of Python's shutdown-time stream flush.
        os.write(2, (message + "\n").encode("ascii"))
    except OSError:
        pass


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
    # The optional proc inventory is a prerequisite for launch. Keep the
    # regular proc listing as a recovery path if that inventory fails later.
    try:
        set(children())
    except (OSError, ValueError):
        report_fault("ARM64 process child inventory unavailable before launch")
        return 1
    leader = launch(command, cancel)
    failed = False
    if published_stop is not None:
        try:
            birth = int(process_stat(leader)[19])
            completion.with_suffix(".pid").write_text(f"{leader} {birth}\n", encoding="ascii")
        except OSError:
            failed = interrupted = True

    kill_at = stop_by = None
    terminated = set()
    adopted = set()
    inventory = children
    while True:
        # Preserve the leader, including as a zombie, until we finish using
        # its group ID. Only this process can reap these direct children.
        exited = leader is None or os.waitid(os.P_PID, leader, os.WEXITED | os.WNOHANG | os.WNOWAIT)
        snapshot_known = True
        try:
            orphans = set(inventory()) - {leader}
        except (OSError, ValueError):
            if inventory is children:
                inventory = scan_children
                failed = interrupted = True
                report_fault("ARM64 process child inventory failed during work")
                continue
            # Still stop and reap the known leader. ECHILD is required before
            # calling the cleanup complete when even the fallback is lost.
            snapshot_known = False
            orphans = set()
        # A failed snapshot cannot take away a child we already own.
        # Recheck direct-child ownership before signalling any retained PID.
        orphans.update(adopted)
        adopted.clear()
        for pid in orphans:
            try:
                running = not os.waitpid(pid, os.WNOHANG)[0]
            except ChildProcessError:
                # A proc snapshot cannot confer ownership.
                terminated.discard(pid)
                continue
            if not running:
                terminated.discard(pid)
            else:
                adopted.add(pid)
        # A child that exited during this pass may have adopted children of
        # its own. Only an empty snapshot after leader exit proves drainage.
        if exited and not orphans and (snapshot_known or stop_by is not None):
            if leader is not None:
                status = os.waitstatus_to_exitcode(os.waitpid(leader, 0)[1])
                leader = None
            try:
                pid, _ = os.waitpid(-1, os.WNOHANG)
                terminated.discard(pid)
            except ChildProcessError:
                if failed:
                    return 1
                return status if status >= 0 else 128 - status

        stopping = cancelling()
        stopping_publish = False
        if not stopping and kill_at is None and published_stop is not None:
            try:
                stopping_publish = published_stop.is_file()
            except OSError:
                failed = stopping = True
                report_fault("ARM64 publish stop marker could not be checked")
        now = time.monotonic()
        if kill_at is None and (exited or stopping or stopping_publish):
            if leader is not None:
                signal_workload(leader, signal.SIGTERM, group=True)
            kill_at = now + (45 if stopping_publish and not stopping else 3)
        if kill_at is not None and stopping:
            kill_at = min(kill_at, now + 3)
        if stop_by is not None and now >= stop_by:
            return None
        if kill_at is not None and now >= kill_at:
            if leader is not None:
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
    if mode == "stop-publish":
        emergency_publish_stop(int(harness), int(cancel), int(args[0]), args[1])
        return 0
    if mode == "stop-watchdog":
        if os.getppid() != int(harness):
            return 1
        try:
            with owned_pidfd(int(cancel), int(harness), int(args[0])) as identity:
                signal.pidfd_send_signal(identity.fileno(), signal.SIGKILL)
        except OSError:
            pass
        return 0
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
